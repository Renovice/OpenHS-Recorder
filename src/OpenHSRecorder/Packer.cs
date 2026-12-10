using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenHSRecorder
{
    /// <summary>
    /// Packs the recordings to send: the recorder's sessions (BepInEx\HsRecorder\session-*.jsonl) and each game log folder's Power.log,
    /// scrubbing BattleTags (including bare player names in Power.log), Battle.net account ids, sensitive JSON/social BGS fields,
    /// local user paths, emails, and absolute wall-clock timestamps (rebased to a shared pack origin to preserve exact relative timings).
    /// BattleTag and varint replacements walk protobuf wire fields and preserve exact byte lengths so recorded messages stay valid.
    /// Only new recordings are packed (sent ones are listed in BepInEx\HsRecorder\openhs-sent.txt) unless "everything" is asked.
    /// </summary>
    internal static class Packer
    {
        private static readonly Encoding Utf8Strict = new UTF8Encoding(false, true);
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly DateTime RebaseEpoch = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTimeOffset ZipEpoch = new DateTimeOffset(2000, 1, 2, 0, 0, 0, TimeSpan.Zero);

        // a BattleTag: a name (no control bytes, spaces, brackets, quotes, '=' or '#'), '#', 3-8 ASCII digits
        private static readonly Regex Tag = new Regex(@"(?<![^\s\[\]=""',:{(])([^\x00-\x20\[\]=#""',:{}()<>|\\/]{2,36})#([0-9]{3,8})(?![0-9])", RegexOptions.Compiled);
        // Blizzard BattleTag names are 2-12 letters/digits + '#' + 3-8 ASCII digits (capped at <= 45 UTF-8 bytes so a nested protobuf length byte <= 0x2D can never match [\p{L}\p{N}]).
        private static readonly Regex StrictWholeBattleTag = new Regex(@"^[\p{L}\p{N}]{2,12}#[0-9]{3,8}$", RegexOptions.Compiled);
        private static readonly Regex AccountLo = new Regex(@"\blo=(\d{4,20})\b", RegexOptions.Compiled);
        private static readonly Regex PowerLogTime = new Regex(@"^([A-Z]\s+)(\d{2}:\d{2}:\d{2}\.\d+)", RegexOptions.Compiled);
        private static readonly Regex PowerLogFolderStamp = new Regex(@"Hearthstone_(\d{4})_(\d{2})_(\d{2})_(\d{2})_(\d{2})_(\d{2})", RegexOptions.Compiled);
        private static readonly Regex PowerLogPlayerName = new Regex(@"\bPlayerName=([^\r\n,\]]+)", RegexOptions.Compiled);
        private static readonly Regex PowerLogNamedField = new Regex(@"(\b(?:PlayerName|entityName|Entity|entity|name)=)([^\s,\[\]=]+)", RegexOptions.Compiled);
        private static readonly Regex EmailPattern = new Regex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled);
        private static readonly Regex UserPathWithSep = new Regex(@"([A-Za-z]:\\Users\\|/Users/|/home/)[^\\/\r\n""<>|]+(?=[\\/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex UserPathBare = new Regex(@"([A-Za-z]:\\Users\\|/Users/|/home/)[^\\/\r\n""<>|,\]]+?(?=\s+\w+=|[\r\n""<>|,\]]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Personal/social BGS RPC services not needed to rebuild Hearthstone gameplay/cards/animations.
        private static readonly string[] SensitiveBgsWords =
        {
            "friend", "whisper", "chat", "recentplayer", "account", "club", "voice", "block", "report"
        };

        private static readonly HashSet<string> AccountIdJsonKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "accountId", "bnetId", "battleNetId", "gameAccountId"
        };

        private static readonly HashSet<string> SensitiveJsonKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "email", "emailAddress", "phone", "phoneNumber",
            "firstName", "lastName", "fullName", "realName", "givenName", "surname",
            "address", "streetAddress", "postalCode", "zipCode", "billingAddress",
            "ipAddress", "accountId", "bnetId", "battleNetId", "gameAccountId",
            "orderId", "externalTransactionId", "transactionId", "paymentMethod", "cardNumber"
        };

        private static readonly HashSet<string> SystemPlayerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "The Innkeeper", "UNKNOWN HUMAN PLAYER", "UNKNOWN ENTITY", "GameEntity"
        };

        public static string RecordingsDir(string game) => Path.Combine(game, "BepInEx", "HsRecorder");

        public static string Pack(string game, bool everything, Action<string> log, string outDir = null)
        {
            string dir = RecordingsDir(game);
            if (!Directory.Exists(dir)) throw new InvalidOperationException("No recordings yet: install the recorder, then play some games first.");
            string sentFile = Path.Combine(dir, "openhs-sent.txt");
            var sent = new HashSet<string>(File.Exists(sentFile) ? File.ReadAllLines(sentFile) : new string[0], StringComparer.OrdinalIgnoreCase);

            var sessions = Directory.GetFiles(dir, "session-*.jsonl").Where(f => everything || !sent.Contains(Path.GetFileName(f))).OrderBy(f => f, StringComparer.Ordinal).ToList();
            var powerLogs = new List<string>();
            foreach (string logs in new[] { Path.Combine(dir, "logs"), Path.Combine(game, "Logs") })
                if (Directory.Exists(logs))
                    foreach (string folder in Directory.GetDirectories(logs, "Hearthstone_*").OrderBy(f => f, StringComparer.Ordinal))
                    {
                        string power = Path.Combine(folder, "Power.log");
                        string key = "logs/" + Path.GetFileName(folder);
                        if (File.Exists(power) && (everything || !sent.Contains(key)) && !powerLogs.Any(p => Path.GetFileName(Path.GetDirectoryName(p)) == Path.GetFileName(folder)))
                            powerLogs.Add(power);
                    }
            if (sessions.Count == 0 && powerLogs.Count == 0) throw new InvalidOperationException("Nothing new to send since the last pack.");
            log($"Packing {sessions.Count} recordings and {powerLogs.Count} game logs...");

            // 1. Collect BattleTags, bare player names, account ids, and shared UTC pack origin.
            // Scan sessions first so their unambiguous UTC timestamps can disambiguate DST-ambiguous Power.log start times.
            var tags = new HashSet<string>(StringComparer.Ordinal);
            var bareNames = new HashSet<string>(StringComparer.Ordinal);
            var accounts = new HashSet<ulong>();
            var sessionStartsUtc = new List<DateTime>();
            DateTime? packOriginUtc = null;

            foreach (string s in sessions)
            {
                bool sawFirstTime = false;
                foreach (string line in File.ReadLines(s))
                {
                    if (JsonCodec.TryParse(line, out object parsed) && parsed is JsonObject obj)
                    {
                        if (!sawFirstTime && TryParseIsoUtc(obj.GetString("t"), out DateTime utc))
                        {
                            sawFirstTime = true;
                            sessionStartsUtc.Add(utc);
                            if (packOriginUtc == null || utc < packOriginUtc.Value) packOriginUtc = utc;
                        }
                        CollectFromSessionObject(obj, tags, accounts);
                    }
                    else
                    {
                        CollectText(line, tags, accounts);
                    }
                }
            }

            foreach (string p in powerLogs)
            {
                DateTime? folderDate = TryParsePowerLogFolderDate(p);
                bool sawFirstTime = false;
                foreach (string line in File.ReadLines(p))
                {
                    CollectText(line, tags, accounts);
                    CollectPowerLogPlayerNames(line, bareNames);
                    if (!sawFirstTime && folderDate != null && TryParsePowerLogTime(line, out TimeSpan tod))
                    {
                        sawFirstTime = true;
                        DateTime utc = ResolvePowerLogStartUtc(folderDate.Value, tod, sessionStartsUtc);
                        if (packOriginUtc == null || utc < packOriginUtc.Value) packOriginUtc = utc;
                    }
                }
            }

            var tagMap = BuildTagMap(tags);
            var bareNameMap = BuildBareNameMap(tagMap, bareNames);
            var idMap = accounts.Where(a => Varint(a).Length >= 3).ToDictionary(a => a, a => FakeId(a));
            log($"Hiding {tagMap.Count} BattleTags, {bareNameMap.Count} player names and {idMap.Count} account ids.");

            // 2. Write cleaned zip with anonymous entry names, shared-origin rebased timestamps, and timestamp-free filename
            string desktop = outDir ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string zipPath = NextAvailableZipPath(desktop);
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                for (int i = 0; i < sessions.Count; i++)
                    Write(zip, $"session-{i + 1:D3}.jsonl", CleanSessionLines(File.ReadLines(sessions[i]), tagMap, idMap, packOriginUtc));
                for (int i = 0; i < powerLogs.Count; i++)
                    Write(zip, $"logs/game-{i + 1:D3}/Power.log", CleanPowerLogLines(powerLogs[i], File.ReadLines(powerLogs[i]), tagMap, bareNameMap, idMap, packOriginUtc, sessionStartsUtc));
                Write(zip, "README.txt", new[]
                {
                    "OpenHS recordings, packed by OpenHS Recorder.",
                    "BattleTags, bare player names, Battle.net account ids, sensitive JSON/social RPC payloads, emails, local paths and absolute timestamps were scrubbed.",
                    $"{sessions.Count} recordings, {powerLogs.Count} game logs.",
                });
            }

            // 3. Remember what was sent (keyed by original on-disk names)
            File.AppendAllLines(sentFile, sessions.Select(Path.GetFileName)
                .Concat(powerLogs.Select(p => "logs/" + Path.GetFileName(Path.GetDirectoryName(p)))));
            log($"Done: {zipPath} ({new FileInfo(zipPath).Length / (1024 * 1024.0):0.0} MB)");
            return zipPath;
        }

        private static string NextAvailableZipPath(string directory)
        {
            string candidate = Path.Combine(directory, "OpenHS-recordings.zip");
            if (!File.Exists(candidate)) return candidate;
            for (int n = 2; n < 10000; n++)
            {
                candidate = Path.Combine(directory, $"OpenHS-recordings-{n}.zip");
                if (!File.Exists(candidate)) return candidate;
            }
            return Path.Combine(directory, $"OpenHS-recordings-{Guid.NewGuid():N}.zip");
        }

        private static void CollectText(string text, HashSet<string> tags, HashSet<ulong> accounts)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (Match m in Tag.Matches(text)) tags.Add(m.Value);
            foreach (Match m in AccountLo.Matches(text))
                if (ulong.TryParse(m.Groups[1].Value, out ulong id) && id != 0) accounts.Add(id);
        }

        private static void CollectFromSessionObject(JsonObject obj, HashSet<string> tags, HashSet<ulong> accounts)
        {
            string ch = obj.GetString("ch");
            foreach (var kv in obj.Properties)
            {
                if (kv.Key == "b64" || kv.Key == "hdr")
                {
                    if (kv.Value is string b64 && b64.Length > 0)
                        CollectProtobufBattleTags(Decode(b64), tags);
                }
                else if (kv.Key == "json" && ch == "json" && kv.Value is string innerRaw)
                {
                    if (JsonCodec.TryParse(innerRaw, out object innerVal))
                        CollectFromJsonValue(innerVal, tags, accounts);
                    else
                        CollectText(innerRaw, tags, accounts);
                }
                else if (kv.Value is string s)
                {
                    CollectText(s, tags, accounts);
                }
            }
        }

        private static void CollectFromJsonValue(object val, HashSet<string> tags, HashSet<ulong> accounts)
        {
            if (val is string s)
            {
                CollectText(s, tags, accounts);
            }
            else if (val is JsonObject obj)
            {
                foreach (var kv in obj.Properties)
                {
                    if (AccountIdJsonKeys.Contains(kv.Key))
                    {
                        string raw = kv.Value is JsonRawNumber rn ? rn.Raw : kv.Value as string;
                        if (raw != null && ulong.TryParse(raw.Trim(), out ulong id) && id != 0)
                            accounts.Add(id);
                    }
                    CollectFromJsonValue(kv.Value, tags, accounts);
                }
            }
            else if (val is List<object> arr)
            {
                foreach (object item in arr) CollectFromJsonValue(item, tags, accounts);
            }
        }

        private static void CollectPowerLogPlayerNames(string line, HashSet<string> bareNames)
        {
            foreach (Match m in PowerLogPlayerName.Matches(line))
            {
                string raw = m.Groups[1].Value.Trim();
                if (raw.Length < 2 || SystemPlayerNames.Contains(raw)) continue;
                int hash = raw.LastIndexOf('#');
                string bare = hash > 0 ? raw.Substring(0, hash) : raw;
                if (bare.Length >= 2 && !SystemPlayerNames.Contains(bare)) bareNames.Add(bare);
            }
        }

        /// <summary>Each tag -> "Player" + a letter code, padded or cut to the same byte length; the digits become zeros.</summary>
        private static Dictionary<string, string> BuildTagMap(IEnumerable<string> tags)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            int i = 0;
            foreach (string tag in tags.OrderBy(t => t, StringComparer.Ordinal))
            {
                int hash = tag.LastIndexOf('#');
                int nameBytes = Encoding.UTF8.GetByteCount(tag.Substring(0, hash)); // the name as bytes (UTF-8 in messages)
                string code = "Player" + Letters(i++);
                string name = code.Length >= nameBytes ? code.Substring(0, nameBytes) : code + new string('x', nameBytes - code.Length);
                map[tag] = name + "#" + new string('0', tag.Length - hash - 1);
            }
            return map;
        }

        /// <summary>Maps bare display names (BattleTag prefixes and Power.log PlayerName values) to consistent placeholders.</summary>
        private static Dictionary<string, string> BuildBareNameMap(Dictionary<string, string> tagMap, IEnumerable<string> bareNames)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in tagMap)
            {
                int kHash = kv.Key.LastIndexOf('#');
                int vHash = kv.Value.LastIndexOf('#');
                if (kHash > 0 && vHash > 0)
                {
                    string bareKey = kv.Key.Substring(0, kHash);
                    if (!map.ContainsKey(bareKey)) map[bareKey] = kv.Value.Substring(0, vHash);
                }
            }
            int extra = tagMap.Count;
            foreach (string name in bareNames.OrderBy(n => n, StringComparer.Ordinal))
                if (!map.ContainsKey(name)) map[name] = "Player" + Letters(extra++);
            return map;
        }

        private static string Letters(int n)
        {
            string s = "";
            do { s = (char)('A' + n % 26) + s; n = n / 26 - 1; } while (n >= 0);
            return s;
        }

        // ---------- timestamp helpers ----------

        private static bool TryParseIsoUtc(string s, out DateTime utc)
        {
            if (!string.IsNullOrEmpty(s) && DateTime.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc))
                return true;
            utc = default;
            return false;
        }

        private static DateTime? TryParsePowerLogFolderDate(string powerLogPath)
        {
            string folder = Path.GetFileName(Path.GetDirectoryName(powerLogPath)) ?? "";
            Match m = PowerLogFolderStamp.Match(folder);
            if (!m.Success) return null;
            if (int.TryParse(m.Groups[1].Value, out int y) &&
                int.TryParse(m.Groups[2].Value, out int mo) &&
                int.TryParse(m.Groups[3].Value, out int d) &&
                int.TryParse(m.Groups[4].Value, out int hh) &&
                int.TryParse(m.Groups[5].Value, out int mm) &&
                int.TryParse(m.Groups[6].Value, out int ss))
            {
                try { return new DateTime(y, mo, d, hh, mm, ss, DateTimeKind.Local); }
                catch { return null; }
            }
            return null;
        }

        private static bool TryParsePowerLogTime(string line, out TimeSpan tod)
        {
            Match m = PowerLogTime.Match(line);
            if (m.Success && TimeSpan.TryParse(m.Groups[2].Value, CultureInfo.InvariantCulture, out tod))
                return true;
            tod = default;
            return false;
        }

        private static DateTime ResolvePowerLogStartUtc(DateTime folderLocal, TimeSpan firstLineTod, IList<DateTime> sessionStartsUtc = null)
        {
            DateTime candidate = folderLocal.Date + firstLineTod;
            // If folder was created just before midnight (e.g. 23:59:59) and first Power.log line landed at 00:00:01
            if (folderLocal.TimeOfDay - firstLineTod > TimeSpan.FromHours(12))
                candidate = candidate.AddDays(1);
            TimeZoneInfo tz = TimeZoneInfo.Local;
            if (tz.IsInvalidTime(candidate))
                candidate = candidate.AddHours(1);
            if (tz.IsAmbiguousTime(candidate))
            {
                TimeSpan[] offsets = tz.GetAmbiguousTimeOffsets(candidate);
                // If we have session UTC anchors, pick the ambiguous offset nearest to any session start;
                // otherwise prefer the larger (daylight/earlier-UTC) offset rather than standard time.
                if (sessionStartsUtc != null && sessionStartsUtc.Count > 0)
                {
                    DateTime best = DateTime.SpecifyKind(candidate - offsets[0], DateTimeKind.Utc);
                    TimeSpan bestDist = TimeSpan.MaxValue;
                    foreach (TimeSpan offset in offsets)
                    {
                        DateTime utc = DateTime.SpecifyKind(candidate - offset, DateTimeKind.Utc);
                        foreach (DateTime anchor in sessionStartsUtc)
                        {
                            TimeSpan dist = (utc - anchor).Duration();
                            if (dist < bestDist)
                            {
                                bestDist = dist;
                                best = utc;
                            }
                        }
                    }
                    return best;
                }
                TimeSpan maxOffset = offsets.Max();
                return DateTime.SpecifyKind(candidate - maxOffset, DateTimeKind.Utc);
            }
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(candidate, DateTimeKind.Unspecified), tz);
        }

        private static DateTime LocalToUtcNearest(DateTime unspecifiedLocal, DateTime referenceUtc)
        {
            TimeZoneInfo tz = TimeZoneInfo.Local;
            if (tz.IsInvalidTime(unspecifiedLocal))
                unspecifiedLocal = unspecifiedLocal.AddHours(1);
            if (tz.IsAmbiguousTime(unspecifiedLocal))
            {
                DateTime best = DateTime.SpecifyKind(unspecifiedLocal, DateTimeKind.Local).ToUniversalTime();
                TimeSpan bestDist = TimeSpan.MaxValue;
                foreach (TimeSpan offset in tz.GetAmbiguousTimeOffsets(unspecifiedLocal))
                {
                    DateTime utc = DateTime.SpecifyKind(unspecifiedLocal - offset, DateTimeKind.Utc);
                    TimeSpan dist = (utc - referenceUtc).Duration();
                    if (dist < bestDist || (dist == bestDist && utc >= referenceUtc))
                    {
                        bestDist = dist;
                        best = utc;
                    }
                }
                return best;
            }
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(unspecifiedLocal, DateTimeKind.Unspecified), tz);
        }

        private static DateTime ResolveNextPowerLogUtc(DateTime watermarkUtc, TimeSpan tod)
        {
            DateTime watermarkLocal = TimeZoneInfo.ConvertTimeFromUtc(watermarkUtc, TimeZoneInfo.Local);
            DateTime baseDate = watermarkLocal.Date;
            DateTime best = watermarkUtc;
            TimeSpan bestDist = TimeSpan.MaxValue;
            for (int dayDelta = -1; dayDelta <= 1; dayDelta++)
            {
                DateTime candLocal = baseDate.AddDays(dayDelta) + tod;
                DateTime candUtc = LocalToUtcNearest(candLocal, watermarkUtc);
                TimeSpan dist = (candUtc - watermarkUtc).Duration();
                if (dist < bestDist || (dist == bestDist && candUtc >= watermarkUtc))
                {
                    bestDist = dist;
                    best = candUtc;
                }
            }
            return best;
        }

        // ---------- Power.log & session cleaning ----------

        private static IEnumerable<string> CleanPowerLogLines(
            string powerLogPath,
            IEnumerable<string> lines,
            Dictionary<string, string> tags,
            Dictionary<string, string> bareNames,
            Dictionary<ulong, ulong> ids,
            DateTime? packOriginUtc,
            IList<DateTime> sessionStartsUtc = null)
        {
            DateTime? folderLocal = TryParsePowerLogFolderDate(powerLogPath);
            DateTime? watermarkUtc = null;
            DateTime? originUtc = packOriginUtc;

            foreach (string rawLine in lines)
            {
                string line = rawLine;
                Match tm = PowerLogTime.Match(line);
                if (tm.Success && TimeSpan.TryParse(tm.Groups[2].Value, CultureInfo.InvariantCulture, out TimeSpan cur))
                {
                    DateTime lineUtc;
                    if (watermarkUtc == null)
                    {
                        DateTime anchorLocal = folderLocal ?? new DateTime(2000, 1, 2, 0, 0, 0, DateTimeKind.Local);
                        lineUtc = ResolvePowerLogStartUtc(anchorLocal, cur, sessionStartsUtc);
                        watermarkUtc = lineUtc;
                        if (folderLocal == null || originUtc == null) originUtc = lineUtc;
                    }
                    else
                    {
                        lineUtc = ResolveNextPowerLogUtc(watermarkUtc.Value, cur);
                        if (lineUtc > watermarkUtc.Value) watermarkUtc = lineUtc;
                    }

                    TimeSpan rel = lineUtc - originUtc.Value;
                    if (rel < TimeSpan.Zero) rel = TimeSpan.Zero;
                    string formatted = string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}.{3:0000000}",
                        (int)rel.TotalHours, rel.Minutes, rel.Seconds, (int)(rel.Ticks % TimeSpan.TicksPerSecond));
                    line = tm.Groups[1].Value + formatted + line.Substring(tm.Length);
                }

                line = CleanDecodedText(line, tags, ids);
                if (bareNames.Count > 0)
                {
                    line = PowerLogNamedField.Replace(line, m =>
                    {
                        string val = m.Groups[2].Value;
                        return bareNames.TryGetValue(val, out string rep) ? m.Groups[1].Value + rep : m.Value;
                    });
                }
                yield return line;
            }
        }

        private static IEnumerable<string> CleanSessionLines(
            IEnumerable<string> lines,
            Dictionary<string, string> tags,
            Dictionary<ulong, ulong> ids,
            DateTime? packOriginUtc)
        {
            DateTime? origin = packOriginUtc;
            foreach (string rawLine in lines)
            {
                if (JsonCodec.TryParse(rawLine, out object parsed) && parsed is JsonObject obj)
                {
                    if (TryParseIsoUtc(obj.GetString("t"), out DateTime utc))
                    {
                        origin ??= utc;
                        TimeSpan delta = utc - origin.Value;
                        if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
                        obj.Set("t", (RebaseEpoch + delta).ToString("o", CultureInfo.InvariantCulture));
                    }
                    CleanSessionObject(obj, tags, ids);
                    yield return JsonCodec.Serialize(obj);
                }
                else
                {
                    yield return CleanDecodedText(rawLine, tags, ids);
                }
            }
        }

        private static void CleanSessionObject(JsonObject obj, Dictionary<string, string> tags, Dictionary<ulong, ulong> ids)
        {
            string ch = obj.GetString("ch");
            bool redactBgs = ch == "bgs" && IsSensitiveBgsObject(obj);
            if (redactBgs)
            {
                obj.Set("redacted", true);
                obj.Set("len", new JsonRawNumber("0"));
                obj.Set("b64", "");
            }

            for (int i = 0; i < obj.Properties.Count; i++)
            {
                var kv = obj.Properties[i];
                if (kv.Key == "t") continue;
                if (kv.Key == "b64" || kv.Key == "hdr")
                {
                    if (kv.Value is string b64 && b64.Length > 0)
                    {
                        byte[] bytes = Decode(b64);
                        if (bytes.Length > 0 && ScrubProtobuf(bytes, tags, ids))
                            obj.Properties[i] = new KeyValuePair<string, object>(kv.Key, Convert.ToBase64String(bytes));
                    }
                }
                else if (kv.Key == "json" && ch == "json" && kv.Value is string innerRaw)
                {
                    if (JsonCodec.TryParse(innerRaw, out object innerVal))
                    {
                        object cleaned = ScrubJsonValue(innerVal, tags, ids);
                        obj.Properties[i] = new KeyValuePair<string, object>(kv.Key, JsonCodec.Serialize(cleaned));
                    }
                    else
                    {
                        // Fail closed: malformed/oversized inner JSON (e.g. broken escapes) could otherwise leak sensitive fields.
                        obj.Properties[i] = new KeyValuePair<string, object>(kv.Key, "\"<redacted>\"");
                    }
                }
                else if (kv.Value is string s)
                {
                    obj.Properties[i] = new KeyValuePair<string, object>(kv.Key, CleanDecodedText(s, tags, ids));
                }
            }
        }

        private static bool IsSensitiveBgsObject(JsonObject obj)
        {
            foreach (string key in new[] { "msg", "req" })
            {
                string val = obj.GetString(key);
                if (string.IsNullOrEmpty(val)) continue;
                string lower = val.ToLowerInvariant();
                foreach (string word in SensitiveBgsWords)
                    if (lower.Contains(word)) return true;
            }
            return false;
        }

        private static object ScrubJsonValue(object val, Dictionary<string, string> tags, Dictionary<ulong, ulong> ids)
        {
            if (val is string s) return CleanDecodedText(s, tags, ids);
            if (val is JsonObject obj)
            {
                for (int i = 0; i < obj.Properties.Count; i++)
                {
                    var kv = obj.Properties[i];
                    if (SensitiveJsonKeys.Contains(kv.Key))
                    {
                        object replacement = kv.Value is JsonRawNumber ? (object)new JsonRawNumber("0") : "<redacted>";
                        obj.Properties[i] = new KeyValuePair<string, object>(kv.Key, replacement);
                    }
                    else
                    {
                        obj.Properties[i] = new KeyValuePair<string, object>(kv.Key, ScrubJsonValue(kv.Value, tags, ids));
                    }
                }
                return obj;
            }
            if (val is List<object> arr)
            {
                for (int i = 0; i < arr.Count; i++)
                    arr[i] = ScrubJsonValue(arr[i], tags, ids);
                return arr;
            }
            return val;
        }

        private static string CleanDecodedText(string text, Dictionary<string, string> tags, Dictionary<ulong, ulong> ids)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (tags.Count > 0) text = Tag.Replace(text, m => tags.TryGetValue(m.Value, out string r) ? r : m.Value);
            if (ids.Count > 0)
                text = AccountLo.Replace(text, m => ulong.TryParse(m.Groups[1].Value, out ulong id) && ids.TryGetValue(id, out ulong r)
                    ? "lo=" + r : m.Value);
            text = EmailPattern.Replace(text, "<email>");
            text = UserPathWithSep.Replace(text, "$1<user>");
            text = UserPathBare.Replace(text, "$1<user>");
            return text;
        }

        // ---------- Protobuf wire-format walker ----------
        // Walks real wire fields so length prefixes and field tags are never mistaken for BattleTags or account IDs.

        private static void CollectProtobufBattleTags(byte[] bytes, HashSet<string> tags)
        {
            if (bytes == null || bytes.Length == 0) return;
            TryCollectProtoSlice(bytes, 0, bytes.Length, tags, 0);
        }

        private const ulong MaxProtoFieldNumber = 0x1FFFFFFFUL;

        private static bool TryCollectProtoSlice(byte[] buf, int start, int end, HashSet<string> tags, int depth)
        {
            if (depth > 24 || start >= end) return false;
            int pos = start;
            var found = new List<string>();
            while (pos < end)
            {
                if (!TryReadVarint(buf, ref pos, end, out ulong key)) return false;
                ulong fieldNum = key >> 3;
                int wireType = (int)(key & 0x7);
                if (fieldNum == 0 || fieldNum > MaxProtoFieldNumber) return false;

                switch (wireType)
                {
                    case 0: // varint
                        if (!TryReadVarint(buf, ref pos, end, out _)) return false;
                        break;
                    case 1: // 64-bit
                        if (pos + 8 > end) return false;
                        pos += 8;
                        break;
                    case 2: // length-delimited: whole-string BattleTag first (avoids false wire parses like "Anna#1234" = field 8 fixed64), then nested message, then substring text
                        if (!TryReadVarint(buf, ref pos, end, out ulong lenU) || lenU > (ulong)(end - pos)) return false;
                        int len = (int)lenU;
                        int sliceStart = pos;
                        pos += len;
                        if (len > 0)
                        {
                            if (TryMatchWholeBattleTag(buf, sliceStart, len, out string wholeTag))
                            {
                                found.Add(wholeTag);
                            }
                            else if (!TryCollectProtoSlice(buf, sliceStart, sliceStart + len, found, depth + 1))
                            {
                                if (TryDecodeCleanUtf8Text(buf, sliceStart, len, out string str))
                                    foreach (Match m in Tag.Matches(str)) found.Add(m.Value);
                            }
                        }
                        break;
                    case 5: // 32-bit
                        if (pos + 4 > end) return false;
                        pos += 4;
                        break;
                    default:
                        return false;
                }
            }
            foreach (string t in found) tags.Add(t);
            return true;
        }

        private static bool TryCollectProtoSlice(byte[] buf, int start, int end, List<string> sink, int depth)
        {
            var local = new HashSet<string>(StringComparer.Ordinal);
            if (!TryCollectProtoSlice(buf, start, end, local, depth)) return false;
            sink.AddRange(local);
            return true;
        }

        private static bool ScrubProtobuf(byte[] bytes, Dictionary<string, string> tags, Dictionary<ulong, ulong> ids)
        {
            if (bytes == null || bytes.Length == 0 || (tags.Count == 0 && ids.Count == 0)) return false;
            byte[] copy = (byte[])bytes.Clone();
            bool modified = false;
            if (!TryScrubProtoSlice(copy, 0, copy.Length, tags, ids, 0, ref modified) || !modified)
                return false;
            Buffer.BlockCopy(copy, 0, bytes, 0, bytes.Length);
            return true;
        }

        private static bool TryScrubProtoSlice(
            byte[] buf, int start, int end,
            Dictionary<string, string> tags,
            Dictionary<ulong, ulong> ids,
            int depth,
            ref bool modified)
        {
            if (depth > 24 || start >= end) return false;
            int pos = start;
            while (pos < end)
            {
                if (!TryReadVarint(buf, ref pos, end, out ulong key)) return false;
                ulong fieldNum = key >> 3;
                int wireType = (int)(key & 0x7);
                if (fieldNum == 0 || fieldNum > MaxProtoFieldNumber) return false;

                switch (wireType)
                {
                    case 0: // varint field value (never a field tag or length prefix)
                        int valStart = pos;
                        if (!TryReadVarint(buf, ref pos, end, out ulong val)) return false;
                        if (ids.TryGetValue(val, out ulong fake))
                        {
                            byte[] enc = Varint(fake);
                            if (enc.Length == pos - valStart)
                            {
                                Buffer.BlockCopy(enc, 0, buf, valStart, enc.Length);
                                modified = true;
                            }
                        }
                        break;
                    case 1:
                        if (pos + 8 > end) return false;
                        pos += 8;
                        break;
                    case 2: // length-delimited: whole-string BattleTag first (avoids false wire parses like "Anna#1234"), then nested message, then substring text
                        if (!TryReadVarint(buf, ref pos, end, out ulong lenU) || lenU > (ulong)(end - pos)) return false;
                        int len = (int)lenU;
                        int sliceStart = pos;
                        pos += len;
                        if (len == 0) break;

                        if (tags.Count > 0 && TryMatchWholeBattleTag(buf, sliceStart, len, out string wholeTag))
                        {
                            if (tags.TryGetValue(wholeTag, out string rep))
                            {
                                byte[] enc = Utf8NoBom.GetBytes(rep);
                                if (enc.Length == len)
                                {
                                    Buffer.BlockCopy(enc, 0, buf, sliceStart, len);
                                    modified = true;
                                }
                            }
                            break;
                        }

                        byte[] nested = new byte[len];
                        Buffer.BlockCopy(buf, sliceStart, nested, 0, len);
                        bool nestedMod = false;
                        if (TryScrubProtoSlice(nested, 0, len, tags, ids, depth + 1, ref nestedMod))
                        {
                            if (nestedMod)
                            {
                                Buffer.BlockCopy(nested, 0, buf, sliceStart, len);
                                modified = true;
                            }
                        }
                        else if (tags.Count > 0 && TryDecodeCleanUtf8Text(buf, sliceStart, len, out string str))
                        {
                            string cleaned = Tag.Replace(str, m => tags.TryGetValue(m.Value, out string r) ? r : m.Value);
                            if (!string.Equals(cleaned, str, StringComparison.Ordinal))
                            {
                                byte[] enc = Utf8NoBom.GetBytes(cleaned);
                                if (enc.Length == len)
                                {
                                    Buffer.BlockCopy(enc, 0, buf, sliceStart, len);
                                    modified = true;
                                }
                            }
                        }
                        break;
                    case 5:
                        if (pos + 4 > end) return false;
                        pos += 4;
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool TryReadVarint(byte[] buf, ref int pos, int end, out ulong value)
        {
            value = 0;
            int shift = 0;
            while (pos < end)
            {
                byte b = buf[pos++];
                if (shift == 63)
                {
                    // 10th byte of a 64-bit protobuf varint must be 0 or 1 with no continuation bit.
                    if (b > 1) return false;
                    value |= (ulong)b << 63;
                    return true;
                }
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
            }
            return false;
        }

        private static bool TryMatchWholeBattleTag(byte[] buf, int offset, int count, out string tag)
        {
            tag = null;
            if (count > 45) return false;
            if (!TryDecodeCleanUtf8Text(buf, offset, count, out string str)) return false;
            if (!StrictWholeBattleTag.IsMatch(str)) return false;
            tag = str;
            return true;
        }

        private static bool TryDecodeCleanUtf8Text(byte[] buf, int offset, int count, out string s)
        {
            try
            {
                s = Utf8Strict.GetString(buf, offset, count);
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c < 0x20 && c != '\t' && c != '\r' && c != '\n')
                    {
                        s = null;
                        return false;
                    }
                }
                return true;
            }
            catch (DecoderFallbackException)
            {
                s = null;
                return false;
            }
        }

        private static byte[] Decode(string b64)
        {
            try { return Convert.FromBase64String(b64); } catch { return new byte[0]; }
        }

        private static byte[] Varint(ulong v)
        {
            var bytes = new List<byte>();
            do { byte b = (byte)(v & 0x7F); v >>= 7; if (v != 0) b |= 0x80; bytes.Add(b); } while (v != 0);
            return bytes.ToArray();
        }

        /// <summary>An id whose varint has the same length as <paramref name="real"/>'s (2^(7(n-1)): n bytes).</summary>
        private static ulong FakeId(ulong real)
        {
            int n = Varint(real).Length;
            ulong fake = 1UL << (7 * (n - 1));
            return fake == real ? fake + 1 : fake;
        }

        private static void Write(ZipArchive zip, string name, IEnumerable<string> lines)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = ZipEpoch;
            using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
            foreach (string line in lines) writer.WriteLine(line);
        }

        // ---------- Minimal zero-dependency JSON codec (.NET Framework 4.8 compatible) ----------

        private sealed class JsonRawNumber
        {
            public readonly string Raw;
            public JsonRawNumber(string raw) { Raw = raw; }
        }

        private sealed class JsonObject
        {
            public readonly List<KeyValuePair<string, object>> Properties = new List<KeyValuePair<string, object>>();

            public string GetString(string key)
            {
                for (int i = 0; i < Properties.Count; i++)
                    if (Properties[i].Key == key) return Properties[i].Value as string;
                return null;
            }

            public void Set(string key, object value)
            {
                for (int i = 0; i < Properties.Count; i++)
                    if (Properties[i].Key == key) { Properties[i] = new KeyValuePair<string, object>(key, value); return; }
                Properties.Add(new KeyValuePair<string, object>(key, value));
            }
        }

        private static class JsonCodec
        {
            private const int MaxDepth = 64;

            public static bool TryParse(string text, out object result)
            {
                result = null;
                if (string.IsNullOrEmpty(text)) return false;
                int pos = 0;
                if (!ParseValue(text, ref pos, 0, out object val)) return false;
                SkipWs(text, ref pos);
                if (pos != text.Length) return false;
                result = val;
                return true;
            }

            private static void SkipWs(string s, ref int pos)
            {
                while (pos < s.Length && (s[pos] == ' ' || s[pos] == '\t' || s[pos] == '\r' || s[pos] == '\n')) pos++;
            }

            private static bool ParseValue(string s, ref int pos, int depth, out object val)
            {
                val = null;
                if (depth > MaxDepth) return false;
                SkipWs(s, ref pos);
                if (pos >= s.Length) return false;
                char c = s[pos];
                if (c == '{') return ParseObject(s, ref pos, depth + 1, out val);
                if (c == '[') return ParseArray(s, ref pos, depth + 1, out val);
                if (c == '"')
                {
                    if (!ParseString(s, ref pos, out string str)) return false;
                    val = str;
                    return true;
                }
                if (c == 't' && pos + 4 <= s.Length && string.CompareOrdinal(s, pos, "true", 0, 4) == 0) { pos += 4; val = true; return true; }
                if (c == 'f' && pos + 5 <= s.Length && string.CompareOrdinal(s, pos, "false", 0, 5) == 0) { pos += 5; val = false; return true; }
                if (c == 'n' && pos + 4 <= s.Length && string.CompareOrdinal(s, pos, "null", 0, 4) == 0) { pos += 4; val = null; return true; }
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(s, ref pos, out val);
                return false;
            }

            private static bool ParseObject(string s, ref int pos, int depth, out object val)
            {
                val = null;
                if (depth > MaxDepth) return false;
                pos++; // '{'
                var obj = new JsonObject();
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == '}') { pos++; val = obj; return true; }
                while (pos < s.Length)
                {
                    SkipWs(s, ref pos);
                    if (pos >= s.Length || s[pos] != '"' || !ParseString(s, ref pos, out string key)) return false;
                    SkipWs(s, ref pos);
                    if (pos >= s.Length || s[pos] != ':') return false;
                    pos++;
                    if (!ParseValue(s, ref pos, depth, out object propVal)) return false;
                    obj.Properties.Add(new KeyValuePair<string, object>(key, propVal));
                    SkipWs(s, ref pos);
                    if (pos >= s.Length) return false;
                    if (s[pos] == '}') { pos++; val = obj; return true; }
                    if (s[pos] != ',') return false;
                    pos++;
                }
                return false;
            }

            private static bool ParseArray(string s, ref int pos, int depth, out object val)
            {
                val = null;
                if (depth > MaxDepth) return false;
                pos++; // '['
                var list = new List<object>();
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == ']') { pos++; val = list; return true; }
                while (pos < s.Length)
                {
                    if (!ParseValue(s, ref pos, depth, out object item)) return false;
                    list.Add(item);
                    SkipWs(s, ref pos);
                    if (pos >= s.Length) return false;
                    if (s[pos] == ']') { pos++; val = list; return true; }
                    if (s[pos] != ',') return false;
                    pos++;
                }
                return false;
            }

            private static bool IsHexDigit(char c) =>
                (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

            private static bool ParseString(string s, ref int pos, out string val)
            {
                val = null;
                pos++; // '"'
                var sb = new StringBuilder();
                while (pos < s.Length)
                {
                    char c = s[pos++];
                    if (c == '"') { val = sb.ToString(); return true; }
                    if (c < 0x20) return false;
                    if (c == '\\')
                    {
                        if (pos >= s.Length) return false;
                        char esc = s[pos++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (pos + 4 > s.Length) return false;
                                if (!IsHexDigit(s[pos]) || !IsHexDigit(s[pos + 1]) || !IsHexDigit(s[pos + 2]) || !IsHexDigit(s[pos + 3]))
                                    return false;
                                ushort code = ushort.Parse(s.Substring(pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                                sb.Append((char)code);
                                pos += 4;
                                break;
                            default:
                                return false;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return false;
            }

            private static bool ParseNumber(string s, ref int pos, out object val)
            {
                int start = pos;
                if (s[pos] == '-') pos++;
                if (pos >= s.Length || s[pos] < '0' || s[pos] > '9') { val = null; return false; }
                if (s[pos] == '0') pos++;
                else while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
                if (pos < s.Length && s[pos] == '.')
                {
                    pos++;
                    if (pos >= s.Length || s[pos] < '0' || s[pos] > '9') { val = null; return false; }
                    while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
                }
                if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
                {
                    pos++;
                    if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                    if (pos >= s.Length || s[pos] < '0' || s[pos] > '9') { val = null; return false; }
                    while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
                }
                val = new JsonRawNumber(s.Substring(start, pos - start));
                return true;
            }

            public static string Serialize(object val)
            {
                var sb = new StringBuilder();
                WriteValue(sb, val);
                return sb.ToString();
            }

            private static void WriteValue(StringBuilder sb, object val)
            {
                switch (val)
                {
                    case null:
                        sb.Append("null");
                        break;
                    case bool b:
                        sb.Append(b ? "true" : "false");
                        break;
                    case JsonRawNumber n:
                        sb.Append(n.Raw);
                        break;
                    case string s:
                        WriteString(sb, s);
                        break;
                    case JsonObject obj:
                        sb.Append('{');
                        for (int i = 0; i < obj.Properties.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            WriteString(sb, obj.Properties[i].Key);
                            sb.Append(':');
                            WriteValue(sb, obj.Properties[i].Value);
                        }
                        sb.Append('}');
                        break;
                    case List<object> arr:
                        sb.Append('[');
                        for (int i = 0; i < arr.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            WriteValue(sb, arr[i]);
                        }
                        sb.Append(']');
                        break;
                    default:
                        WriteString(sb, val.ToString());
                        break;
                }
            }

            private static void WriteString(StringBuilder sb, string s)
            {
                sb.Append('"');
                foreach (char c in s)
                {
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20 || char.IsSurrogate(c)) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                            else sb.Append(c);
                            break;
                    }
                }
                sb.Append('"');
            }
        }
    }
}
