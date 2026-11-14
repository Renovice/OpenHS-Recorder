using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;

namespace HsRecorder;

// Gameplay timeline ("ch":"fx"): what the client does between packets, on the same millisecond clock ("ms") and frame
// counter ("f") as the packet lines. Answers "how long does the client animate each server block, when does it accept
// input again, how fast does the server answer a click" — the data needed to make our server's games feel like live.
//
// Events (field "ev"):
//   input : mdown/mup (left mouse), grab/drop (hand card), click_board (minion/hero), net_response (client decided an
//           option), end_turn_click, cancel, send_option (option/sub/target/pos), send_choices
//   server: hist (PowerHistory batch received, n = entries), opts (AllOptions received), choices, opt_rejected, meta
//           (HistMetaData: type/data, e.g. SLUSH_TIME, DAMAGE, TARGET)
//   anim  : tl_start/tl_end (PowerTaskList processing = animation of one server block: id, block type, source, tasks),
//           spell (Spell state change: name, from→to, task list, source), spell_done, splat (damage number), splat_anim,
//           zc_local (client-predicted zone move), zc_server (server zone changes queued), zc_done, layout/layout_done
//   state : busy, mode (option/target/sub/choice mode), turn, turn_events/turn_events_done, endturn_btn
//   frames: hitch (frame > 50 ms), frames (5 s summary: count/avg/max), timescale (HsMod speed changes)
// Entities are written as "<id>:<cardId>". No player names are logged.
// Writing happens on a background thread so the recorder does not slow the frames it measures.
internal static class Timeline
{
    private static readonly ConcurrentQueue<string> queue = new ConcurrentQueue<string>();
    private static Thread flusher;
    private static int budget = 600_000; // lines per session; protects disk if something loops
    private static bool budgetNoticeWritten;

    public static int Install(Harmony harmony, Func<Type, string, string, int, string, string, int> patch, out int expected)
    {
        var hooks = new (string type, string method, int args, string pre, string post)[]
        {
            // server data arriving at the game layer
            ("GameState", "OnPowerHistory", 1, nameof(OnPowerHistory), null),
            ("GameState", "OnAllOptions", 1, nameof(OnAllOptions), null),
            ("GameState", "OnEntityChoices", 1, nameof(OnEntityChoices), null),
            ("GameState", "OnOptionRejected", 1, nameof(OnOptionRejected), null),
            ("PowerProcessor", "OnMetaData", 1, nameof(OnMetaData), null),
            // client decisions
            ("GameState", "SendOption", 0, nameof(OnSendOption), null),
            ("GameState", "SendChoices", 0, nameof(OnSendChoices), null),
            ("GameState", "SetBusy", 1, nameof(OnSetBusy), null),
            ("GameState", "EnterMainOptionMode", 0, nameof(OnMainOptionMode), null),
            ("GameState", "EnterOptionTargetMode", 1, nameof(OnTargetMode), null),
            ("GameState", "EnterSubOptionMode", 0, nameof(OnSubOptionMode), null),
            ("GameState", "EnterChoiceMode", 1, nameof(OnChoiceMode), null),
            ("GameState", "ClearResponseMode", 0, nameof(OnClearResponseMode), null),
            ("GameState", "OnTurnChanged", 2, nameof(OnTurnChanged), null),
            // input
            ("InputManager", "HandleLeftMouseDown", 0, nameof(OnMouseDown), null),
            ("InputManager", "HandleLeftMouseUp", 0, nameof(OnMouseUp), null),
            ("InputManager", "GrabCard", 1, null, nameof(OnGrabCard)),
            ("InputManager", "DropHeldCard", 1, nameof(OnDropHeldCardPre), nameof(OnDropHeldCardPost)),
            ("InputManager", "HandleClickOnCardInBattlefield", 2, nameof(OnClickBoard), null),
            ("InputManager", "DoNetworkResponse", 3, null, nameof(OnNetworkResponse)),
            ("InputManager", "DoEndTurnButton", 0, nameof(OnEndTurnClick), null),
            ("InputManager", "CancelOption", 1, nameof(OnCancelOption), null),
            // animation of server blocks
            ("PowerTaskList", "SetProcessStartTime", 0, null, nameof(OnTaskListStart)),
            ("PowerTaskList", "SetProcessEndTime", 0, null, nameof(OnTaskListEnd)),
            ("Spell", "ChangeState", 1, nameof(OnSpellChangeState), null),
            ("Spell", "OnSpellFinished", 0, nameof(OnSpellFinished), null),
            ("DamageSplatSpell", "SetDamage", 1, nameof(OnSplatDamage), null),
            ("DamageSplatSpell", "DoSplatAnims", 0, nameof(OnSplatAnims), null),
            ("ZoneMgr", "AddServerZoneChanges", 5, null, nameof(OnServerZoneChanges)),
            ("ZoneMgr", "AddLocalZoneChange", 6, null, nameof(OnLocalZoneChange)),
            ("ZoneChangeList", "Finish", 0, nameof(OnZoneChangeListDone), null),
            ("Zone", "UpdateLayoutFinished", 0, nameof(OnLayoutDone), null),
            // turn flow
            ("TurnStartManager", "BeginPlayingTurnEvents", 0, nameof(OnTurnEvents), null),
            ("EndTurnButton", "OnTurnStartManagerFinished", 0, nameof(OnTurnEventsDone), null),
            ("EndTurnButton", "SetButtonState", 1, nameof(OnEndTurnButtonState), null),
        };
        int ok = 0;
        expected = hooks.Length;
        foreach (var h in hooks) ok += patch(typeof(Timeline), h.type, h.method, h.args, h.pre, h.post);

        // Zone.UpdateLayout is virtual: patch the base and every override (hand, play, deck, secret, ...).
        Type zone = AccessTools.TypeByName("Zone");
        if (zone != null)
        {
            var layoutHook = new HarmonyMethod(typeof(Timeline).GetMethod(nameof(OnLayout), BindingFlags.Static | BindingFlags.NonPublic));
            foreach (Type t in AccessTools.GetTypesFromAssembly(zone.Assembly))
            {
                if (t != zone && !t.IsSubclassOf(zone)) continue;
                MethodInfo m = t.GetMethod("UpdateLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (m == null || m.IsAbstract) continue;
                expected++;
                try { harmony.Patch(m, prefix: layoutHook); ok++; }
                catch (Exception e) { Plugin.Fail("fx_layout_" + t.Name, e); }
            }
        }

        flusher = new Thread(FlushLoop) { IsBackground = true, Name = "HsRecorder-Timeline" };
        flusher.Start();
        return ok;
    }

    // ---------- per-frame (called from Plugin.Update) ----------

    private static float lastTimeScale = -1;
    private static int frameCount;
    private static double frameSum, frameMax;
    private static double nextSummaryMs = 5000;

    public static void Tick()
    {
        try
        {
            Plugin.Frame = UnityEngine.Time.frameCount;
            float scale = UnityEngine.Time.timeScale;
            if (scale != lastTimeScale)
            {
                Emit("timescale", $"\"scale\":{F(scale)},\"was\":{F(lastTimeScale)}");
                lastTimeScale = scale;
            }
            double dt = UnityEngine.Time.unscaledDeltaTime * 1000.0;
            frameCount++;
            frameSum += dt;
            if (dt > frameMax) frameMax = dt;
            if (dt > 50) Emit("hitch", $"\"dt\":{F(dt)}");
            if (Plugin.Clock.Elapsed.TotalMilliseconds >= nextSummaryMs)
            {
                Emit("frames", $"\"n\":{frameCount},\"avg\":{F(frameSum / Math.Max(1, frameCount))},\"max\":{F(frameMax)}");
                frameCount = 0; frameSum = 0; frameMax = 0;
                nextSummaryMs = Plugin.Clock.Elapsed.TotalMilliseconds + 5000;
            }
        }
        catch (Exception e) { Plugin.Fail("fx_tick", e); }
    }

    // ---------- server data ----------

    private static void OnPowerHistory(object[] __args) => Safe("hist", () => $"\"n\":{Count(__args[0])}");

    private static void OnAllOptions(object[] __args) => Safe("opts", () =>
    {
        object options = __args[0];
        return $"\"id\":{Num(Member(options, "ID"))},\"n\":{Count(FirstList(options))}";
    });

    private static void OnEntityChoices(object[] __args) => Safe("choices", () =>
    {
        object c = __args[0];
        return $"\"id\":{Num(Member(c, "ID"))},\"type\":{Str(Member(c, "ChoiceType"))},\"n\":{Count(Member(c, "Entities"))}";
    });

    private static void OnOptionRejected(object[] __args) => Safe("opt_rejected", () => $"\"option\":{Num(__args[0])}");

    private static void OnMetaData(object[] __args) => Safe("meta", () =>
    {
        object m = __args[0];
        return $"\"type\":{Str(Member(m, "MetaType"))},\"data\":{Num(Member(m, "Data"))},\"info\":{Count(Member(m, "Info"))}";
    });

    // ---------- client decisions / modes ----------

    private static void OnSendOption(object __instance) => Safe("send_option", () =>
        $"\"option\":{Num(Call(__instance, "GetSelectedOption"))},\"sub\":{Num(Call(__instance, "GetSelectedSubOption"))}" +
        $",\"target\":{Num(Call(__instance, "GetSelectedOptionTarget"))},\"pos\":{Num(Call(__instance, "GetSelectedOptionPosition"))}");

    private static void OnSendChoices() => Safe("send_choices", () => "");
    private static void OnSetBusy(object[] __args) => Safe("busy", () => $"\"busy\":{Bool(__args[0])}");
    private static void OnMainOptionMode() => Safe("mode", () => "\"mode\":\"main\"");
    private static void OnTargetMode(object[] __args) => Safe("mode", () => $"\"mode\":\"target\",\"src\":{Ent(__args[0])}");
    private static void OnSubOptionMode() => Safe("mode", () => "\"mode\":\"sub\"");
    private static void OnChoiceMode() => Safe("mode", () => "\"mode\":\"choice\"");
    private static void OnClearResponseMode() => Safe("mode", () => "\"mode\":\"clear\"");
    private static void OnTurnChanged(object[] __args) => Safe("turn", () => $"\"from\":{Num(__args[0])},\"to\":{Num(__args[1])}");

    // ---------- input ----------

    private static void OnMouseDown() => Safe("mdown", () => "");
    private static void OnMouseUp() => Safe("mup", () => "");
    private static void OnGrabCard(object __instance) => Safe("grab", () => $"\"card\":{Ent(CardEntity(Call(__instance, "GetHeldCard")))}");

    private static void OnDropHeldCardPre(object __instance, object[] __args, out object __state)
    {
        __state = null;
        try { __state = CardEntity(Call(__instance, "GetHeldCard")); } catch { }
    }

    private static void OnDropHeldCardPost(object[] __args, bool __result, object __state) =>
        Safe("drop", () => $"\"card\":{Ent(__state)},\"cancelled\":{Bool(__args[0])},\"ok\":{Bool(__result)}");

    private static void OnClickBoard(object[] __args) => Safe("click_board", () => $"\"ent\":{Ent(__args[0])}");
    private static void OnNetworkResponse(object[] __args, bool __result) => Safe("net_response", () => $"\"ent\":{Ent(__args[0])},\"ok\":{Bool(__result)}");
    private static void OnEndTurnClick() => Safe("end_turn_click", () => "");
    private static void OnCancelOption(object[] __args) => Safe("cancel", () => $"\"timeout\":{Bool(__args[0])}");

    // ---------- animation ----------

    private static readonly Dictionary<object, double> taskListStart = new Dictionary<object, double>();

    private static void OnTaskListStart(object __instance) => Safe("tl_start", () =>
    {
        lock (taskListStart) taskListStart[__instance] = Plugin.Clock.Elapsed.TotalMilliseconds;
        return TaskList(__instance);
    });

    private static void OnTaskListEnd(object __instance) => Safe("tl_end", () =>
    {
        string took = "null";
        lock (taskListStart)
            if (taskListStart.TryGetValue(__instance, out double start))
            {
                took = F(Plugin.Clock.Elapsed.TotalMilliseconds - start);
                taskListStart.Remove(__instance);
            }
        return TaskList(__instance) + ",\"took\":" + took;
    });

    private static string TaskList(object tl)
    {
        object blockStart = Call(tl, "GetBlockStart");
        object parent = Call(tl, "GetParent");
        return $"\"id\":{Num(Call(tl, "GetId"))},\"block\":{Str(Call(tl, "GetBlockType"))},\"src\":{Ent(CallArgs(tl, "GetSourceEntity", false))}" +
               $",\"target\":{(blockStart == null ? "null" : Num(Member(blockStart, "Target")))},\"parent\":{(parent == null ? "null" : Num(Call(parent, "GetId")))}" +
               $",\"tasks\":{Count(Member(tl, "m_tasks"))},\"blockStart\":{Bool(Call(tl, "IsStartOfBlock"))},\"blockEnd\":{Bool(Call(tl, "IsEndOfBlock"))}";
    }

    private static void OnSpellChangeState(object __instance, object[] __args) => Safe("spell", () =>
    {
        object tl = Call(__instance, "GetPowerTaskList");
        return $"\"name\":{Str(ObjectName(__instance))},\"type\":{Str(Call(__instance, "GetSpellType"))}" +
               $",\"from\":{Str(Call(__instance, "GetActiveState"))},\"to\":{Str(__args[0])}" +
               $",\"tl\":{(tl == null ? "null" : Num(Call(tl, "GetId")))},\"src\":{Ent(CardEntity(Call(__instance, "GetSourceCard")))}";
    });

    private static void OnSpellFinished(object __instance) => Safe("spell_done", () =>
        $"\"name\":{Str(ObjectName(__instance))},\"src\":{Ent(CardEntity(Call(__instance, "GetSourceCard")))}");

    private static void OnSplatDamage(object __instance, object[] __args) => Safe("splat", () =>
        $"\"dmg\":{Num(__args[0])},\"src\":{Ent(CardEntity(Call(__instance, "GetSourceCard")))}");

    private static void OnSplatAnims(object __instance) => Safe("splat_anim", () =>
        $"\"dmg\":{Num(Call(__instance, "GetDamage"))},\"src\":{Ent(CardEntity(Call(__instance, "GetSourceCard")))}");

    private static void OnServerZoneChanges(object __result, object[] __args) => Safe("zc_server", () =>
        $"\"id\":{Num(Member(__result, "m_id"))},\"tl\":{(__args[0] == null ? "null" : Num(Call(__args[0], "GetId")))},\"from\":{Num(__args[1])},\"to\":{Num(__args[2])}");

    // AddLocalZoneChange(Card triggerCard, Zone destinationZone, TAG_ZONE destinationZoneTag, int destinationPos, callback, userData)
    private static void OnLocalZoneChange(object __result, object[] __args) => Safe("zc_local", () =>
        $"\"id\":{Num(Member(__result, "m_id"))},\"card\":{Ent(CardEntity(__args[0]))},\"zone\":{Str(__args[2])},\"pos\":{Num(__args[3])}");

    private static void OnZoneChangeListDone(object __instance) => Safe("zc_done", () =>
        $"\"id\":{Num(Member(__instance, "m_id"))},\"local\":{Bool(Call(__instance, "IsLocal"))},\"changes\":{Count(Call(__instance, "GetChanges"))}");

    // Hand layout is refreshed on hover too; one line per zone per frame is enough.
    private static readonly Dictionary<object, int> lastLayoutFrame = new Dictionary<object, int>();
    // UpdateLayoutFinished runs every frame; only the first call after a layout is logged (with its duration).
    private static readonly Dictionary<object, double> pendingLayout = new Dictionary<object, double>();

    private static void OnLayout(object __instance)
    {
        try
        {
            lock (lastLayoutFrame)
            {
                if (lastLayoutFrame.TryGetValue(__instance, out int f) && f == Plugin.Frame) return;
                lastLayoutFrame[__instance] = Plugin.Frame;
                if (!pendingLayout.ContainsKey(__instance)) pendingLayout[__instance] = Plugin.Clock.Elapsed.TotalMilliseconds;
            }
            Emit("layout", $"\"zone\":{Str(__instance.ToString())},\"cards\":{Num(Call(__instance, "GetCardCount"))}");
        }
        catch (Exception e) { Plugin.Fail("fx_layout", e); }
    }

    private static void OnLayoutDone(object __instance)
    {
        try
        {
            double started;
            lock (lastLayoutFrame)
            {
                if (!pendingLayout.TryGetValue(__instance, out started)) return;
                pendingLayout.Remove(__instance);
            }
            Emit("layout_done", $"\"zone\":{Str(__instance.ToString())},\"took\":{F(Plugin.Clock.Elapsed.TotalMilliseconds - started)}");
        }
        catch (Exception e) { Plugin.Fail("fx_layout_done", e); }
    }

    // ---------- turn flow ----------

    private static void OnTurnEvents() => Safe("turn_events", () => "");
    private static void OnTurnEventsDone() => Safe("turn_events_done", () => "");
    private static void OnEndTurnButtonState(object[] __args) => Safe("endturn_btn", () => $"\"state\":{Str(__args[0])}");

    // ---------- output ----------

    private static void Safe(string ev, Func<string> fields)
    {
        try { Emit(ev, fields()); }
        catch (Exception e) { Plugin.Fail("fx_" + ev, e); }
    }

    private static void Emit(string ev, string fields)
    {
        if (Interlocked.Decrement(ref budget) < 0)
        {
            if (!budgetNoticeWritten) { budgetNoticeWritten = true; Plugin.WriteMeta("fx_budget_exhausted", ""); }
            return;
        }
        var sb = new StringBuilder(96 + fields.Length);
        sb.Append("{\"seq\":").Append(Plugin.NextSeq())
          .Append(",\"ms\":").Append(Plugin.Ms())
          .Append(",\"f\":").Append(Plugin.Frame)
          .Append(",\"ch\":\"fx\",\"ev\":\"").Append(ev).Append('"');
        if (fields.Length > 0) sb.Append(',').Append(fields);
        queue.Enqueue(sb.Append('}').ToString());
    }

    private static void FlushLoop()
    {
        while (true)
        {
            Thread.Sleep(100);
            Drain();
        }
    }

    public static void Drain()
    {
        if (queue.IsEmpty) return;
        var lines = new List<string>(256);
        while (queue.TryDequeue(out string line)) lines.Add(line);
        Plugin.WriteLines(lines);
    }

    // ---------- reflection helpers (cached, silent) ----------

    private static readonly Dictionary<(Type, string, int), MethodInfo> methods = new Dictionary<(Type, string, int), MethodInfo>();

    private static object Call(object obj, string name) => CallArgs(obj, name);

    private static object CallArgs(object obj, string name, params object[] args)
    {
        if (obj == null) return null;
        Type t = obj.GetType();
        MethodInfo m;
        lock (methods)
        {
            if (!methods.TryGetValue((t, name, args.Length), out m))
            {
                m = FindMethod(t, name, args.Length);
                methods[(t, name, args.Length)] = m;
            }
        }
        if (m == null) return null;
        try { return m.Invoke(obj, args); }
        catch (TargetInvocationException) { return null; }
    }

    private static MethodInfo FindMethod(Type t, string name, int argCount)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (Type cur = t; cur != null; cur = cur.BaseType)
            foreach (MethodInfo m in cur.GetMethods(flags))
                if (m.Name == name && m.GetParameters().Length == argCount && !m.IsGenericMethodDefinition) return m;
        return null;
    }

    private static object Member(object obj, string name) => obj == null ? null : Plugin.MemberOf(obj, name);

    // Network.Options keeps its option list in the first IList member.
    private static object FirstList(object obj)
    {
        if (obj == null) return null;
        foreach (PropertyInfo p in obj.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
            if (typeof(IList).IsAssignableFrom(p.PropertyType) && p.GetIndexParameters().Length == 0) return p.GetValue(obj, null);
        foreach (FieldInfo f in obj.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            if (typeof(IList).IsAssignableFrom(f.FieldType)) return f.GetValue(obj);
        return null;
    }

    private static object CardEntity(object card) => card == null ? null : Call(card, "GetEntity");

    // "<entity id>:<card id>" (card id empty for hidden cards and game/player entities).
    private static string Ent(object entity)
    {
        if (entity == null) return "null";
        object id = Call(entity, "GetEntityId");
        string cardId = Call(entity, "GetCardId") as string;
        return Str($"{id}:{cardId}");
    }

    private static string ObjectName(object unityObject)
    {
        try { return (unityObject as UnityEngine.Object)?.name; } catch { return null; }
    }

    private static int Count(object list) => list is ICollection c ? c.Count : -1;
    private static string Num(object v) => v == null ? "null" : Convert.ToString(v is Enum ? Convert.ToInt64(v) : v, CultureInfo.InvariantCulture);
    private static string Bool(object v) => v is bool b ? (b ? "true" : "false") : "null";
    private static string Str(object v) => v == null ? "null" : Plugin.JsonString(v.ToString());
    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
