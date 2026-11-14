using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace HsRecorder;

// Records every raw packet the client exchanges with the game server and the lobby (util) service.
// One JSONL file per launch in BepInEx/HsRecorder/. Observes only: prefixes/postfixes never change arguments or results.
//
// Line format: {"seq":n,"t":"<utc iso>","ch":"game|util","dir":"in|out","type":<packet id>,"ctx":<context>,"sys":"<util system>","len":n,"b64":"<raw body>"}
//   game in  : body of a decoded-able game packet (PowerHistory, Options, EntityChoices, ...) as sent by the server
//   game out : body the client sent (ChooseOption, ChooseEntities, ...), 8-byte type/length header stripped
//   util in  : lobby packet body (e.g. GameSaveDataResponse, DeckContents, adventure/dungeon state)
//   util out : RpcMessage bytes the client sent to the lobby (RpcHeader.Type + body)
//   bgs in/out: Battle.net RPC messages (matchmaking, game handoff, presence, util wrapper...): "hdr" = bgs Header,
//               "b64" = message body, "msg" = body type. Auth/logon/credential/token messages keep only the header ("redacted":true).
//   json in/out: commerce/shop and other JsonUtility traffic (catalog, shop pages, balances, orders); token-like values masked.
//   http     : every UnityWebRequest (meta "http"): url, status, content type; response body saved as a file in
//              http-<session>/ ("file"). Never saved: oauth.* (tokens) and telemetry hosts. Query kept only on CDN hosts.
//   fx       : gameplay timeline (input, animations, zone moves, frame hitches) - see Timeline.cs.
// Also copies the client's text log folders (Logs/Hearthstone_<date>) to HsRecorder/logs/ at launch and quit.
// Every line carries "ms" (milliseconds since session start, high-resolution) and "f" (Unity frame) so packets and
// timeline events can be ordered and timed against each other.
[BepInPlugin(Guid, "HsRecorder", Version)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string Guid = "local.hs.recorder";
    public const string Version = "1.7.0";

    private static ManualLogSource log;
    private static StreamWriter writer;
    private static readonly object writeLock = new object();
    private static long seq;
    private Harmony harmony;

    internal static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    internal static volatile int Frame;
    private static bool timeline;

    internal static string Ms() => Clock.Elapsed.TotalMilliseconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    internal static long NextSeq() => Interlocked.Increment(ref seq);

    private void Awake()
    {
        log = Logger;
        string dir = Path.Combine(Paths.BepInExRootPath, "HsRecorder");
        Directory.CreateDirectory(dir);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string path = Path.Combine(dir, $"session-{stamp}.jsonl");
        httpDir = Path.Combine(dir, $"http-{stamp}");
        writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
        WriteMeta("session_start", $"\"game_version\":{Json(UnityEngine.Application.version)},\"recorder\":\"{Version}\"");

        // Each hook group can be switched off in BepInEx/config/local.hs.recorder.cfg without rebuilding.
        bool hookGame = Config.Bind("Hooks", "GamePackets", true, "Game server packets (PowerHistory, options, choices).").Value;
        bool hookUtil = Config.Bind("Hooks", "UtilPackets", true, "Lobby/util packets (collection, decks, save data, adventure state).").Value;
        bool hookBgs = Config.Bind("Hooks", "BattleNetRpc", true, "Battle.net RPC messages (matchmaking, game handoff, presence). Auth messages are redacted.").Value;
        bool hookJson = Config.Bind("Hooks", "Json", true, "JsonUtility traffic incl. shop/commerce catalog, pages, balances.").Value;
        bool hookHttp = Config.Bind("Hooks", "Http", true, "UnityWebRequest URL/status + response bodies saved to http-<session>/ (images, content JSON). oauth/telemetry never saved.").Value;
        timeline = Config.Bind("Hooks", "GameplayTimeline", true, "Gameplay timeline: input, server-block animation start/end, spells, damage numbers, zone moves, frame hitches (ch \"fx\").").Value;
        exportDbf = Config.Bind("Export", "Dbf", true,"Once per client version: dump every GameDbf table (cards, scenarios, wings, adventures...) to HsRecorder/dbf-<version>/.").Value;
        recorderDir = dir;
        saveTextLogs = Config.Bind("Export", "TextLogs", true, "Copy the client's Logs/Hearthstone_<date> folders (Power.log...) to HsRecorder/logs/ at launch and quit, before the client's 6-folder rotation deletes them.").Value;
        if (saveTextLogs) new Thread(() => SaveTextLogs("launch")) { IsBackground = true, Name = "HsRecorder text logs" }.Start();

        harmony = new Harmony(Guid);
        int ok = 0, expected = 0;
        if (hookGame)
        {
            expected += 2;
            ok += Patch("Networking.QueueDispatcher", "OnPacketReceived", 2, prefix: nameof(GameInPrefix));
            ok += Patch("Networking.QueueDispatcher", "EncodePacket", 2, postfix: nameof(GameOutPostfix));
        }
        if (hookUtil)
        {
            expected += 2;
            ok += Patch("Networking.ConnectAPI", "DecodeAndProcessPacket", 1, prefix: nameof(UtilInPrefix));
            ok += Patch("Blizzard.GameService.SDK.Client.Integration.BattleNetCSharp", "SendUtilPacket", 4, prefix: nameof(UtilOutPrefix));
        }
        if (hookBgs)
        {
            // Message-level hooks only. Patching the byte-level SerializeMessage/ProcessMessage (Span/ReadOnlySequence)
            // broke Battle.net login on this Mono build (2026-09-29), so those are deliberately not used.
            expected += 3;
            const string rpc = "Blizzard.GameService.SDK.Async.RPC.Implementation.RPCConnectionAsync";
            ok += Patch(rpc, "SendMessageInternalAsync", 1, prefix: nameof(BgsOutPrefix));
            ok += Patch(rpc, "UpdateOutboundContextWithStatus", 2, prefix: nameof(BgsResponsePrefix));
            ok += Patch(rpc, "OnInboundRequestReceived", 2, prefix: nameof(BgsInboundRequestPrefix));
        }
        if (hookJson)
        {
            expected += 2;
            ok += Patch("UnityEngine.JsonUtility", "FromJson", 2, prefix: nameof(JsonInPrefix));
            ok += Patch("UnityEngine.JsonUtility", "ToJson", 2, postfix: nameof(JsonOutPostfix));
        }
        if (hookHttp)
        {
            expected += 1;
            ok += Patch("UnityEngine.Networking.UnityWebRequest", "SendWebRequest", 0, postfix: nameof(HttpSendPostfix));
        }
        if (timeline)
        {
            ok += Timeline.Install(harmony, PatchFor, out int timelineExpected);
            expected += timelineExpected;
        }
        WriteMeta("patches", $"\"ok\":{ok},\"expected\":{expected}");
        log.LogInfo($"HsRecorder: {ok}/{expected} hooks active, writing {path}");
    }

    // ---------- one-time DBF export ----------

    private static bool exportDbf;
    private static string recorderDir;
    private bool dbfExportStarted;
    private float nextDbfPoll;
    private PropertyInfo gameDbfIsLoaded;

    private void Update()
    {
        if (timeline) Timeline.Tick();
        if (!exportDbf || dbfExportStarted || UnityEngine.Time.realtimeSinceStartup < nextDbfPoll) return;
        nextDbfPoll = UnityEngine.Time.realtimeSinceStartup + 2f;
        try
        {
            gameDbfIsLoaded ??= AccessTools.TypeByName("GameDbf")?.GetProperty("IsLoaded", BindingFlags.Public | BindingFlags.Static);
            if (gameDbfIsLoaded == null || !(bool)gameDbfIsLoaded.GetValue(null, null)) return;
            dbfExportStarted = true;
            string version = ClientVersion();
            string outDir = Path.Combine(recorderDir, "dbf-" + version);
            string manifestPath = Path.Combine(outDir, "manifest.json");
            // an export by an older exporter (format < DbfFormat) or of other card data (a hotfix keeps the version but
            // replaces Data/Win/dbf.unity3d: DataStamp) is redone
            string stamp = DataStamp();
            if (File.Exists(manifestPath) && File.ReadAllText(manifestPath) is string had &&
                had.Contains($"\"format\":{DbfFormat}") && had.Contains($"\"data\":{Json(stamp)}"))
            {
                WriteMeta("dbf_export_skipped", $"\"version\":{Json(version)},\"reason\":\"already exported\"");
                return;
            }
            WriteMeta("dbf_export_start", $"\"version\":{Json(version)}");
            // Records are immutable after load; reading them off the main thread avoids a frame hitch.
            new Thread(() => ExportDbf(outDir, version)) { IsBackground = true, Name = "HsRecorder-DbfExport" }.Start();
        }
        catch (Exception e) { dbfExportStarted = true; Fail("dbf_export", e); }
    }

    private static string ClientVersion()
    {
        try
        {
            object v = AccessTools.Method(AccessTools.TypeByName("Network"), "ProductVersion")?.Invoke(null, null);
            if (v is string s && s.Length > 0) return s;
        }
        catch { }
        return "unknown-" + DateTime.Now.ToString("yyyyMMdd");
    }

    /// <summary>The export format: 2 = also the private [SerializeField] fields (2026-10-02); 3 = also EventMap.json and
    /// the card data's stamp (2026-10-04).</summary>
    private const int DbfFormat = 3;

    /// <summary>Which card data the client loaded: Data/Win/dbf.unity3d's size and time (a hotfix keeps the version).</summary>
    private static string DataStamp()
    {
        try
        {
            var f = new FileInfo(Path.Combine(Paths.GameRootPath, "Data", "Win", "dbf.unity3d"));
            return f.Exists ? $"{f.Length}-{f.LastWriteTimeUtc:yyyyMMddHHmmss}" : "none";
        }
        catch { return "none"; }
    }

    /// <summary>The client's special-event name map (DbfShared.GetEventMap(): the bundle's EventMap.asset plus the names the
    /// DBF load numbered on the fly) as Server/data's EventMap.json: {"table","currentId","count","records":[{Name,ID,Enum?}]}.
    /// The DBF tables store events by these numbers; they change per build.</summary>
    private static int WriteEventMap(string path)
    {
        object map = AccessTools.Method(AccessTools.TypeByName("DbfShared"), "GetEventMap")?.Invoke(null, null);
        if (map == null) return 0;
        var keys = (List<string>)map.GetType().GetProperty("Keys").GetValue(map, null);
        var values = (List<int>)map.GetType().GetProperty("Values").GetValue(map, null);
        int current = (int)map.GetType().GetProperty("CurrentId").GetValue(map, null);
        Type timing = AccessTools.TypeByName("EventTimingType");
        var sb = new StringBuilder();
        sb.Append("{\"table\":\"EventMap\",\"currentId\":").Append(current).Append(",\"count\":").Append(keys.Count).Append(",\"records\":[");
        for (int i = 0; i < keys.Count && i < values.Count; i++)
        {
            string member = timing != null && Enum.IsDefined(timing, values[i]) ? Enum.GetName(timing, values[i]) : null;
            sb.Append(i == 0 ? "" : ",").Append("{\"Name\":").Append(Json(keys[i])).Append(",\"ID\":").Append(values[i]);
            if (member != null) sb.Append(",\"Enum\":").Append(Json(member));
            sb.Append('}');
        }
        File.WriteAllText(path, sb.Append("]}").ToString(), new UTF8Encoding(false));
        return keys.Count;
    }

    private static void ExportDbf(string outDir, string version)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var manifest = new StringBuilder();
        int tables = 0, failed = 0;
        long totalRecords = 0;
        try
        {
            Directory.CreateDirectory(outDir);
            Type gameDbf = AccessTools.TypeByName("GameDbf");
            foreach (FieldInfo field in gameDbf.GetFields(BindingFlags.Public | BindingFlags.Static)
                         .Where(f => f.FieldType.IsGenericType && f.FieldType.Name.StartsWith("Dbf")))
            {
                try
                {
                    object dbf = field.GetValue(null);
                    if (dbf == null) continue;
                    var records = (System.Collections.IList)dbf.GetType().GetMethod("GetRecords", Type.EmptyTypes).Invoke(dbf, null);
                    int n = WriteTable(Path.Combine(outDir, field.Name + ".json"), field.Name, records);
                    tables++;
                    totalRecords += n;
                    manifest.Append(manifest.Length == 0 ? "" : ",").Append($"{Json(field.Name)}:{n}");
                }
                catch (Exception e)
                {
                    failed++;
                    WriteMeta("dbf_table_failed", $"\"table\":{Json(field.Name)},\"error\":{Json((e.InnerException ?? e).Message)}");
                }
            }
            int events = 0;
            try { events = WriteEventMap(Path.Combine(outDir, "EventMap.json")); }
            catch (Exception e) { failed++; WriteMeta("dbf_table_failed", $"\"table\":\"EventMap\",\"error\":{Json((e.InnerException ?? e).Message)}"); }
            File.WriteAllText(Path.Combine(outDir, "manifest.json"),
                $"{{\"version\":{Json(version)},\"data\":{Json(DataStamp())},\"events\":{events},\"format\":{DbfFormat},\"exported\":\"{DateTime.UtcNow:o}\",\"tables\":{tables},\"failed\":{failed},\"records\":{totalRecords},\"seconds\":{sw.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)},\"counts\":{{{manifest}}}}}");
            WriteMeta("dbf_export_done", $"\"version\":{Json(version)},\"tables\":{tables},\"failed\":{failed},\"records\":{totalRecords},\"seconds\":{sw.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}");
            log.LogInfo($"HsRecorder: DBF export {tables} tables / {totalRecords} records in {sw.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}s -> {outDir}");
        }
        catch (Exception e) { Fail("dbf_export", e); }
    }

    // One JSON document per table: {"table":..,"count":..,"records":[{prop:value,...},...]}; defaults/nulls omitted.
    // Public properties, plus the private [SerializeField] m_ fields no property exposes (e.g. ReplacementsWhenPlayed's
    // m_primaryCardId / m_spawnWhenPlayedCardId: 35 tables exported only their IDs before), named like the properties
    // ("m_spawnWhenPlayedCardId" -> "SpawnWhenPlayedCardId").
    private static int WriteTable(string path, string table, System.Collections.IList records)
    {
        PropertyInfo[] props = null;
        FieldInfo[] fields = null;
        using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        w.Write($"{{\"table\":{Json(table)},\"count\":{records.Count},\"records\":[");
        for (int i = 0; i < records.Count; i++)
        {
            object rec = records[i];
            props ??= rec.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetIndexParameters().Length == 0 && p.CanRead).ToArray();
            if (fields == null)
            {
                var named = new HashSet<string>(props.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
                fields = AllInstanceFields(rec.GetType())
                    .Where(f => !f.IsPublic && f.Name.StartsWith("m_") && f.GetCustomAttributes(true).Any(a => a.GetType().Name == "SerializeField")
                                && !named.Contains(FieldName(f)))
                    .ToArray();
            }
            w.Write(i == 0 ? "\n{" : ",\n{");
            bool first = true;
            foreach (PropertyInfo p in props)
            {
                object v;
                try { v = p.GetValue(rec, null); } catch { continue; }
                string json = DbfValueJson(v);
                if (json == null) continue;
                w.Write(first ? "" : ",");
                w.Write(Json(p.Name));
                w.Write(':');
                w.Write(json);
                first = false;
            }
            foreach (FieldInfo f in fields)
            {
                object v;
                try { v = f.GetValue(rec); } catch { continue; }
                string json = DbfValueJson(v);
                if (json == null) continue;
                w.Write(first ? "" : ",");
                w.Write(Json(FieldName(f)));
                w.Write(':');
                w.Write(json);
                first = false;
            }
            w.Write('}');
        }
        w.Write("\n]}");
        return records.Count;
    }

    private static string FieldName(FieldInfo f) => f.Name.Length > 2 ? char.ToUpperInvariant(f.Name[2]) + f.Name.Substring(3) : f.Name;

    // a record's fields, its base classes' included (DbfRecord keeps m_ID)
    private static IEnumerable<FieldInfo> AllInstanceFields(Type t)
    {
        for (; t != null && t != typeof(object); t = t.BaseType)
            foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                yield return f;
    }

    private static string DbfValueJson(object v)
    {
        switch (v)
        {
            case null: return null;
            case string s: return s.Length == 0 ? null : Json(s);
            case bool b: return b ? "true" : null;
            case Enum e: return Json(e.ToString());
            case float f: return f == 0 ? null : f.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            case double d: return d == 0 ? null : d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            case IConvertible c when v.GetType().IsPrimitive:
                string num = c.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return num == "0" ? null : num;
        }
        Type t = v.GetType();
        if (t.Name == "DbfLocValue")
        {
            string s = t.GetMethod("GetString", Type.EmptyTypes)?.Invoke(v, null) as string;
            return string.IsNullOrEmpty(s) ? null : Json(s);
        }
        if (v is System.Collections.IEnumerable list && !(v is string))
        {
            var parts = new List<string>();
            foreach (object item in list) parts.Add(DbfValueJson(item) ?? "null");
            return parts.Count == 0 ? null : "[" + string.Join(",", parts) + "]";
        }
        if (t.Name.EndsWith("DbfRecord")) // nested record reference: keep only its ID
        {
            object id = t.GetProperty("ID")?.GetValue(v, null);
            return id == null ? null : Convert.ToString(id, System.Globalization.CultureInfo.InvariantCulture);
        }
        return Json(v.ToString());
    }

    // ---------- client text logs ----------
    // The client keeps only its newest 6 Logs/Hearthstone_<date> folders (hard-coded in Log.BuildRuntimeLogConfig) and
    // deletes the rest at launch. Every folder is copied to HsRecorder/logs/<folder>/ at launch (background) and again
    // at quit, so each one is saved before it can rotate out. Only new or grown files are copied.

    private static bool saveTextLogs;
    private static int textLogsSaved;

    private static void SaveTextLogs(string why)
    {
        try
        {
            string logs = Path.Combine(Paths.GameRootPath, "Logs");
            if (!Directory.Exists(logs)) return;
            string archive = Path.Combine(recorderDir, "logs");
            int files = 0;
            foreach (string folder in Directory.GetDirectories(logs, "Hearthstone_*"))
            {
                string dest = Path.Combine(archive, Path.GetFileName(folder));
                foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                {
                    string target = Path.Combine(dest, file.Substring(folder.Length + 1));
                    var source = new FileInfo(file);
                    var have = new FileInfo(target);
                    if (have.Exists && have.Length == source.Length) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    // the running session's logs are open in the client: read them shared
                    using (var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var to = new FileStream(target, FileMode.Create, FileAccess.Write))
                        from.CopyTo(to);
                    files++;
                }
            }
            Interlocked.Add(ref textLogsSaved, files);
            WriteMeta("text_logs_saved", $"\"when\":{Json(why)},\"files\":{files}");
        }
        catch (Exception e)
        {
            log?.LogWarning($"HsRecorder: saving the client's text logs failed: {e.Message}");
        }
    }

    private void OnApplicationQuit() => Close();
    private void OnDestroy() => Close();

    private void Close()
    {
        if (timeline) Timeline.Drain();
        if (saveTextLogs)
        {
            saveTextLogs = false; // once (quit and destroy both come here)
            SaveTextLogs("quit");
        }
        lock (writeLock)
        {
            if (writer == null) return;
            WriteMetaUnlocked("session_end", "");
            writer.Dispose();
            writer = null;
        }
    }

    private int Patch(string typeName, string method, int argCount, string prefix = null, string postfix = null) =>
        PatchFor(typeof(Plugin), typeName, method, argCount, prefix, postfix);

    // Hook methods live on hookType (Plugin or Timeline) as private static methods.
    private int PatchFor(Type hookType, string typeName, string method, int argCount, string prefix, string postfix)
    {
        Type type = AccessTools.TypeByName(typeName);
        MethodInfo target = type?.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == method && m.GetParameters().Length == argCount && !m.IsGenericMethodDefinition);
        if (target == null)
        {
            WriteMeta("patch_missing", $"\"target\":{Json(typeName + "." + method)}");
            log.LogWarning($"HsRecorder: hook target missing {typeName}.{method}/{argCount}");
            return 0;
        }
        try
        {
            harmony.Patch(target,
                prefix == null ? null : new HarmonyMethod(hookType.GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)),
                postfix == null ? null : new HarmonyMethod(hookType.GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic)));
            return 1;
        }
        catch (Exception e)
        {
            WriteMeta("patch_failed", $"\"target\":{Json(typeName + "." + method)},\"error\":{Json(e.Message)}");
            log.LogError($"HsRecorder: failed to hook {typeName}.{method}: {e.Message}");
            return 0;
        }
    }

    // QueueDispatcher.OnPacketReceived(IPacket packet, Action onComplete)
    private static void GameInPrefix(object[] __args)
    {
        try
        {
            object packet = __args[0];
            if (packet == null) return;
            WritePacket("game", "in", ToInt(Member(packet, "packetType", "PacketType", "Type")), 0, null, Member(packet, "body", "Body") as byte[]);
        }
        catch (Exception e) { Fail("game_in", e); }
    }

    // QueueDispatcher.EncodePacket(int packetType, IProtoBuf Body) -> [type:4][len:4][body]
    private static void GameOutPostfix(object[] __args, byte[] __result)
    {
        try
        {
            if (__result == null || __result.Length < 8) return;
            byte[] body = new byte[__result.Length - 8];
            Buffer.BlockCopy(__result, 8, body, 0, body.Length);
            WritePacket("game", "out", ToInt(__args[0]), 0, null, body);
        }
        catch (Exception e) { Fail("game_out", e); }
    }

    // ConnectAPI.DecodeAndProcessPacket(PegasusPacket packet); Body is still the raw byte[] here.
    private static void UtilInPrefix(object[] __args)
    {
        try
        {
            object packet = __args[0];
            if (packet == null) return;
            WritePacket("util", "in", ToInt(Member(packet, "Type", "type")), ToInt(Member(packet, "Context", "context")), null, Member(packet, "Body", "body") as byte[]);
        }
        catch (Exception e) { Fail("util_in", e); }
    }

    // BattleNetCSharp.SendUtilPacket(UtilSystemId systemId, byte[] bytes, int context, ulong route)
    private static void UtilOutPrefix(object[] __args)
    {
        try
        {
            WritePacket("util", "out", -1, ToInt(__args[2]), __args[0]?.ToString(), __args[1] as byte[]);
        }
        catch (Exception e) { Fail("util_out", e); }
    }

    // RPCConnectionAsync.SendMessageInternalAsync(RPCContextAsyncBase context): every outbound request/notification.
    private static void BgsOutPrefix(object[] __args)
    {
        try
        {
            object ctx = __args[0];
            if (ctx == null) return;
            object request = Member(ctx, "RequestMessage");
            WriteBgs("out", "request", Member(ctx, "Header"), request, request?.GetType().FullName, null);
        }
        catch (Exception e) { Fail("bgs_out", e); }
    }

    // RPCConnectionAsync.UpdateOutboundContextWithStatus(OutboundRPCContextBase context, in RPCStatus status):
    // the server's response to one of our requests (header = our request header, token-correlated).
    private static void BgsResponsePrefix(object[] __args)
    {
        try
        {
            object ctx = __args[0];
            if (ctx == null) return;
            object response = Member(ctx, "ResponseMessage");
            string requestName = Member(ctx, "RequestMessageName") as string;
            WriteBgs("in", "response", Member(ctx, "Header"), response,
                response?.GetType().FullName ?? "", __args[1]?.ToString(), requestName);
        }
        catch (Exception e) { Fail("bgs_response", e); }
    }

    // RPCConnectionAsync.OnInboundRequestReceived(Header wireHeader, IMessage message): server-initiated
    // (matchmaking/queue notifications, game handoff, presence, util notifications...).
    private static void BgsInboundRequestPrefix(object[] __args)
    {
        try { WriteBgs("in", "request", __args[0], __args[1], __args[1]?.GetType().FullName, null); }
        catch (Exception e) { Fail("bgs_in", e); }
    }

    // JsonUtility.FromJson(string json, Type type): commerce responses (catalog, shop pages, balances, orders) arrive here.
    private static void JsonInPrefix(object[] __args)
    {
        try { WriteJson("in", (__args[1] as Type)?.FullName, __args[0] as string); }
        catch (Exception e) { Fail("json_in", e); }
    }

    // JsonUtility.ToJson(object obj, bool prettyPrint): commerce requests leave as JSON.
    private static void JsonOutPostfix(object[] __args, string __result)
    {
        try { WriteJson("out", __args[0]?.GetType().FullName, __result); }
        catch (Exception e) { Fail("json_out", e); }
    }

    private static string httpDir;
    private static readonly string[] HttpNeverSaveHosts = { "oauth.", "telemetry" };
    private static readonly string[] HttpKeepQueryHosts = { "blz-contentstack.com", "blzstatic", "akamaized.net" };
    private const int HttpMaxBodyBytes = 64 * 1024 * 1024;

    // UnityWebRequest.SendWebRequest(): our completion callback is registered before the caller's await,
    // so it runs before game code can dispose the download handler.
    private static void HttpSendPostfix(UnityEngine.Networking.UnityWebRequest __instance, UnityEngine.Networking.UnityWebRequestAsyncOperation __result)
    {
        try
        {
            if (__instance == null || __result == null) return;
            var req = __instance;
            if (ownRefetches.Contains(req)) return; // our own CDN re-download; saved by its own callback
            string url = req.url ?? ""; // read now: fire-and-forget requests (telemetry) are disposed before completion
            __result.completed += _ => SaveHttp(req, url);
        }
        catch (Exception e) { Fail("http_send", e); }
    }

    private static readonly System.Collections.Generic.HashSet<UnityEngine.Networking.UnityWebRequest> ownRefetches =
        new System.Collections.Generic.HashSet<UnityEngine.Networking.UnityWebRequest>();

    // Texture handlers decode natively and keep no raw bytes, so public CDN images are fetched once more (same URL
    // incl. query) with a buffer handler and saved byte-for-byte. Only for HttpKeepQueryHosts (public, no auth).
    private static void RefetchCdn(string fullUrl, string host)
    {
        var again = UnityEngine.Networking.UnityWebRequest.Get(fullUrl);
        ownRefetches.Add(again);
        again.SendWebRequest().completed += _ =>
        {
            try
            {
                byte[] data = again.downloadHandler?.data;
                string ctype = SafeHeader(again, "Content-Type");
                string file = null;
                if (again.responseCode == 200 && data != null && data.Length > 0 && data.Length <= HttpMaxBodyBytes)
                {
                    Directory.CreateDirectory(httpDir);
                    file = $"{Interlocked.Increment(ref httpFileSeq):D5}_{Sanitize(host)}{GuessExtension(ctype, fullUrl)}";
                    File.WriteAllBytes(Path.Combine(httpDir, file), data);
                }
                WriteMeta("http_refetch", $"\"url\":{Json(fullUrl)},\"status\":{again.responseCode},\"ctype\":{Json(ctype)},\"size\":{data?.Length ?? -1},\"file\":{Json(file)}");
            }
            catch (Exception e) { Fail("http_refetch", e); }
            finally { ownRefetches.Remove(again); again.Dispose(); }
        };
    }

    private static void SaveHttp(UnityEngine.Networking.UnityWebRequest req, string url)
    {
        try
        {
            string fullUrl = url;
            string host = "";
            try { host = new Uri(url).Host; } catch { }
            string hostLower = host.ToLowerInvariant();
            if (!HttpKeepQueryHosts.Any(hostLower.Contains))
            {
                int q = url.IndexOf('?');
                if (q >= 0) url = url.Substring(0, q) + "?<dropped>";
            }
            bool neverSave = HttpNeverSaveHosts.Any(hostLower.Contains);
            long status = -1;
            string contentType = "";
            try { status = req.responseCode; contentType = SafeHeader(req, "Content-Type"); }
            catch { neverSave = true; } // request already disposed by its owner (fire-and-forget)

            string file = null;
            int size = -1;
            UnityEngine.Networking.DownloadHandler handler = null;
            if (!neverSave) { try { handler = req.downloadHandler; } catch { } }
            if (handler != null)
            {
                byte[] data = null;
                try { data = handler.data; } catch { } // file/assetbundle handlers expose no data
                bool keepQueryHost = HttpKeepQueryHosts.Any(hostLower.Contains);
                if ((data == null || data.Length == 0) && status == 200 && keepQueryHost)
                    RefetchCdn(fullUrl, host);
                if (data != null && data.Length > 0 && data.Length <= HttpMaxBodyBytes)
                {
                    size = data.Length;
                    if (IsTextual(contentType, url))
                    {
                        string text = Encoding.UTF8.GetString(data);
                        text = SecretJsonValue.Replace(text, m => m.Groups[1].Value + "\"<redacted>\"");
                        data = Encoding.UTF8.GetBytes(text);
                    }
                    Directory.CreateDirectory(httpDir);
                    file = $"{Interlocked.Increment(ref httpFileSeq):D5}_{Sanitize(host)}{GuessExtension(contentType, url)}";
                    File.WriteAllBytes(Path.Combine(httpDir, file), data);
                }
            }
            WriteMeta("http", $"\"url\":{Json(url)},\"status\":{status},\"ctype\":{Json(contentType)}"
                + $",\"size\":{size},\"file\":{Json(file)}" + (neverSave ? ",\"body\":\"not_saved\"" : ""));
        }
        catch (Exception e) { Fail("http_save", e); }
    }

    private static long httpFileSeq;

    private static string SafeHeader(UnityEngine.Networking.UnityWebRequest req, string name)
    {
        try { return req.GetResponseHeader(name) ?? ""; } catch { return ""; }
    }

    private static bool IsTextual(string contentType, string url)
    {
        string c = (contentType ?? "").ToLowerInvariant();
        return c.Contains("json") || c.StartsWith("text/") || c.Contains("xml") || c.Contains("javascript")
            || url.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    private static string GuessExtension(string contentType, string url)
    {
        string c = (contentType ?? "").ToLowerInvariant();
        if (c.Contains("png")) return ".png";
        if (c.Contains("jpeg") || c.Contains("jpg")) return ".jpg";
        if (c.Contains("webp")) return ".webp";
        if (c.Contains("gif")) return ".gif";
        if (c.Contains("json")) return ".json";
        if (c.Contains("html")) return ".html";
        if (c.StartsWith("text/")) return ".txt";
        try
        {
            string ext = Path.GetExtension(new Uri(url.Replace("?<dropped>", "")).AbsolutePath);
            if (!string.IsNullOrEmpty(ext) && ext.Length <= 6) return ext;
        }
        catch { }
        return ".bin";
    }

    private static string Sanitize(string s)
    {
        if (string.IsNullOrEmpty(s)) return "nohost";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '_');
        return sb.ToString();
    }

    // "getaccountinforesponse": carries e-mail, full name, phone number and birth date (personal data, not needed).
    private static readonly string[] SecretTypeWords = { "authentication", "logon", "credential", "token", "sso", "password", "ticket", "getaccountinforesponse" };

    private static bool IsSecretType(string typeName)
    {
        if (typeName == null) return false;
        string t = typeName.ToLowerInvariant();
        return SecretTypeWords.Any(t.Contains);
    }

    // bgs line: "kind" request|response, "msg" body type, "req" (responses) original request type,
    // "hdr" = serialized bgs Header (service hash/id, method id, token, status), "b64" = serialized body.
    private static void WriteBgs(string dir, string kind, object header, object body, string msg, string status, string requestName = null)
    {
        bool redact = IsSecretType(msg) || IsSecretType(requestName);
        byte[] hdr = ProtoBytes(header);
        byte[] bytes = redact ? null : ProtoBytes(body);
        var sb = new StringBuilder(128 + (bytes?.Length ?? 0) * 4 / 3);
        sb.Append("{\"seq\":").Append(Interlocked.Increment(ref seq))
          .Append(",\"t\":\"").Append(DateTime.UtcNow.ToString("o")).Append('"')
          .Append(",\"ms\":").Append(Ms()).Append(",\"f\":").Append(Frame)
          .Append(",\"ch\":\"bgs\",\"dir\":\"").Append(dir).Append('"')
          .Append(",\"kind\":\"").Append(kind).Append('"')
          .Append(",\"msg\":").Append(Json(msg ?? ""));
        if (requestName != null) sb.Append(",\"req\":").Append(Json(requestName));
        if (status != null) sb.Append(",\"status\":").Append(Json(status));
        if (redact) sb.Append(",\"redacted\":true");
        sb.Append(",\"hdr\":\"").Append(hdr == null ? "" : Convert.ToBase64String(hdr)).Append('"')
          .Append(",\"len\":").Append(bytes?.Length ?? -1)
          .Append(",\"b64\":\"").Append(bytes == null ? "" : Convert.ToBase64String(bytes)).Append("\"}");
        WriteLine(sb.ToString());
    }

    private static MethodInfo protoToByteArray;

    // Google.Protobuf MessageExtensions.ToByteArray(IMessage), resolved from the message's own protobuf assembly.
    private static byte[] ProtoBytes(object message)
    {
        if (message == null) return null;
        if (protoToByteArray == null)
        {
            Type iMessage = message.GetType().GetInterfaces().First(i => i.FullName == "Google.Protobuf.IMessage");
            protoToByteArray = iMessage.Assembly.GetType("Google.Protobuf.MessageExtensions")
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "ToByteArray" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == iMessage);
        }
        return protoToByteArray.Invoke(null, new[] { message }) as byte[];
    }

    private static readonly System.Collections.Generic.Dictionary<string, int> jsonCounts = new System.Collections.Generic.Dictionary<string, int>();
    private const int NonCommerceJsonCap = 300; // per type per session; commerce is never capped

    private static readonly System.Text.RegularExpressions.Regex SecretJsonValue = new System.Text.RegularExpressions.Regex(
        "(\"[^\"]*(?:token|sso|password|credential|ticket|secret|bearer|authorization)[^\"]*\"\\s*:\\s*)\"[^\"]*\"",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static void WriteJson(string dir, string type, string json)
    {
        if (json == null) return;
        bool commerce = type != null && type.StartsWith("com.blizzard.commerce", StringComparison.Ordinal);
        if (!commerce)
        {
            string key = dir + ":" + (type ?? "?");
            lock (jsonCounts)
            {
                jsonCounts.TryGetValue(key, out int n);
                if (n >= NonCommerceJsonCap) return;
                jsonCounts[key] = n + 1;
            }
        }
        string masked = SecretJsonValue.Replace(json, m => m.Groups[1].Value + "\"<redacted>\"");
        // paginationToken is a harmless cursor the shop needs for paging; keep it readable.
        masked = masked.Replace("\"paginationToken\":\"<redacted>\"", "\"paginationToken\":\"<cursor>\"");
        var sb = new StringBuilder(96 + masked.Length);
        sb.Append("{\"seq\":").Append(Interlocked.Increment(ref seq))
          .Append(",\"t\":\"").Append(DateTime.UtcNow.ToString("o")).Append('"')
          .Append(",\"ms\":").Append(Ms()).Append(",\"f\":").Append(Frame)
          .Append(",\"ch\":\"json\",\"dir\":\"").Append(dir).Append('"')
          .Append(",\"msg\":").Append(Json(type ?? ""))
          .Append(",\"len\":").Append(json.Length)
          .Append(",\"json\":").Append(Json(masked)).Append('}');
        WriteLine(sb.ToString());
    }


    private static void WritePacket(string ch, string dir, int type, int ctx, string sys, byte[] body)
    {
        var sb = new StringBuilder(64 + (body?.Length ?? 0) * 4 / 3);
        sb.Append("{\"seq\":").Append(Interlocked.Increment(ref seq))
          .Append(",\"t\":\"").Append(DateTime.UtcNow.ToString("o")).Append('"')
          .Append(",\"ms\":").Append(Ms()).Append(",\"f\":").Append(Frame)
          .Append(",\"ch\":\"").Append(ch).Append("\",\"dir\":\"").Append(dir).Append('"')
          .Append(",\"type\":").Append(type).Append(",\"ctx\":").Append(ctx);
        if (sys != null) sb.Append(",\"sys\":").Append(Json(sys));
        sb.Append(",\"len\":").Append(body?.Length ?? -1)
          .Append(",\"b64\":\"").Append(body == null ? "" : Convert.ToBase64String(body)).Append("\"}");
        WriteLine(sb.ToString());
    }

    internal static void WriteMeta(string evt, string extraFields)
    {
        lock (writeLock) WriteMetaUnlocked(evt, extraFields);
    }

    private static void WriteMetaUnlocked(string evt, string extraFields)
    {
        if (writer == null) return;
        string extra = string.IsNullOrEmpty(extraFields) ? "" : "," + extraFields;
        writer.WriteLine($"{{\"seq\":{Interlocked.Increment(ref seq)},\"t\":\"{DateTime.UtcNow:o}\",\"ms\":{Ms()},\"f\":{Frame},\"meta\":\"{evt}\"{extra}}}");
        writer.Flush();
    }

    // Batched write for the timeline's background thread: one lock and one flush per batch.
    internal static void WriteLines(List<string> lines)
    {
        lock (writeLock)
        {
            if (writer == null) return;
            foreach (string line in lines) writer.WriteLine(line);
            writer.Flush();
        }
    }

    internal static object MemberOf(object obj, string name) => Member(obj, name);
    internal static string JsonString(string s) => Json(s);

    private static void WriteLine(string line)
    {
        lock (writeLock)
        {
            if (writer == null) return;
            writer.WriteLine(line);
            writer.Flush(); // survive crashes / force-closes
        }
    }

    private static int failures;
    private static readonly HashSet<string> failedWhere = new HashSet<string>();

    // Each failing hook is reported once (first error), at most 100 distinct hooks per session.
    internal static void Fail(string where, Exception e)
    {
        lock (failedWhere)
            if (!failedWhere.Add(where)) return;
        if (Interlocked.Increment(ref failures) <= 100)
            WriteMeta("record_error", $"\"where\":\"{where}\",\"error\":{Json(e.GetType().Name + ": " + e.Message)}");
    }

    private static readonly System.Collections.Generic.Dictionary<(Type, string), Func<object, object>> memberCache =
        new System.Collections.Generic.Dictionary<(Type, string), Func<object, object>>();

    // Field-or-property read by name, searched up the type hierarchy, cached, and silent (AccessTools.Field logs
    // a HarmonyX warning on every miss, which flooded LogOutput.log once per BGS message).
    private static object Member(object obj, params string[] names)
    {
        Type t = obj.GetType();
        foreach (string n in names)
        {
            Func<object, object> getter;
            lock (memberCache)
            {
                if (!memberCache.TryGetValue((t, n), out getter))
                {
                    getter = FindGetter(t, n);
                    memberCache[(t, n)] = getter;
                }
            }
            if (getter != null) return getter(obj);
        }
        return null;
    }

    private static Func<object, object> FindGetter(Type t, string name)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (Type cur = t; cur != null; cur = cur.BaseType)
        {
            FieldInfo f = cur.GetField(name, flags);
            if (f != null) return o => f.GetValue(o);
            PropertyInfo p = cur.GetProperty(name, flags);
            MethodInfo get = p?.GetGetMethod(true);
            // Some context types throw from abstract-member overrides (e.g. inbound Echo reply contexts); treat as absent.
            if (get != null) return o => { try { return get.Invoke(o, null); } catch (TargetInvocationException) { return null; } };
        }
        return null;
    }

    private static int ToInt(object v)
    {
        if (v == null) return -1;
        try { return Convert.ToInt32(v); } catch { return -1; }
    }

    private static string Json(string s)
    {
        if (s == null) return "null";
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
