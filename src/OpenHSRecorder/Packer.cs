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
    /// local user paths, emails, and absolute wall-clock timestamps (rebased to preserve exact relative timings).
    /// BattleTag and varint replacements keep the exact byte length, so recorded protobuf messages stay valid.
    /// Only new recordings are packed (sent ones are listed in BepInEx\HsRecorder\openhs-sent.txt) unless "everything" is asked.
    /// </summary>
    internal static class Packer
    {
        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591); // one char per byte: regexes over raw bytes
        private static readonly DateTime RebaseEpoch = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTimeOffset ZipEpoch = new DateTimeOffset(2000, 1, 2, 0, 0, 0, TimeSpan.Zero);

        // a BattleTag: a name (no spaces, brackets, quotes, '=' or '#'), '#', 3-8 digits
        private static readonly Regex Tag = new Regex(@"(?<![^\s\[\]=""',:{(])([^\s\[\]=#""',:{}()<>|\\/]{2,36})#(\d{3,8})(?!\d)", RegexOptions.Compiled);
        private static readonly Regex AccountLo = new Regex(@"\blo=(\d{4,20})\b", RegexOptions.Compiled);
        private static readonly Regex B64Field = new Regex(@"""(b64|hdr)"":""([A-Za-z0-9+/=]*)""", RegexOptions.Compiled);
        private static readonly Regex IsoTimeField = new Regex(@"""t"":""([^""]+)""", RegexOptions.Compiled);
        private static readonly Regex PowerLogTime = new Regex(@"^([A-Z]\s+)(\d{2}:\d{2}:\d{2}\.\d+)", RegexOptions.Compiled);
        private static readonly Regex PowerLogPlayerName = new Regex(@"\bPlayerName=([^\r\n,\]]+)", RegexOptions.Compiled);
        private static readonly Regex PowerLogNamedField = new Regex(@"(\b(?:PlayerName|entityName|Entity|entity|name)=)([^\s,\]]+)", RegexOptions.Compiled);
        private static readonly Regex BgsMsgOrReq = new Regex(@"""(?:msg|req)"":""([^""]*)""", RegexOptions.Compiled);
        private static readonly Regex BgsLenField = new Regex(@"""len"":-?\d+", RegexOptions.Compiled);
        private static readonly Regex BgsBodyField = new Regex(@"""b64"":""[A-Za-z0-9+/=]*""", RegexOptions.Compiled);
        private static readonly Regex JsonAccountId = new Regex(@"\\?""(?:accountId|bnetId|battleNetId|gameAccountId)\\?""\s*:\s*(?:\\?"")?(\d{4,20})(?:\\?"")?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex EscapedJsonSensitiveString = new Regex(
            @"(\\""(?:email|emailAddress|phone|phoneNumber|firstName|lastName|fullName|realName|givenName|surname|address|streetAddress|postalCode|zipCode|ipAddress|accountId|bnetId|battleNetId|gameAccountId|orderId|externalTransactionId|transactionId|paymentMethod|cardNumber|billingAddress)\\""\s*:\s*)\\""(?:\\\\.|[^""\\]|\\[^""])*\\""",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex EscapedJsonSensitiveNumber = new Regex(
            @"(\\""(?:accountId|bnetId|battleNetId|gameAccountId|orderId|transactionId)\\""\s*:\s*)\d+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex EmailPattern = new Regex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled);
        private static readonly Regex UserPathPattern = new Regex(@"([A-Za-z]:\\{1,2}Users\\{1,2}|/Users/|/home/)[^\\/\s""'<>|]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Personal/social BGS RPC services not needed to rebuild Hearthstone gameplay/cards/animations.
        private static readonly string[] SensitiveBgsWords =
        {
            "friend", "whisper", "chat", "recentplayer", "account", "club", "voice", "block", "report"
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

            var sessions = Directory.GetFiles(dir, "session-*.jsonl").Where(f => everything || !sent.Contains(Path.GetFileName(f))).OrderBy(f => f).ToList();
            var powerLogs = new List<string>();
            foreach (string logs in new[] { Path.Combine(dir, "logs"), Path.Combine(game, "Logs") })
                if (Directory.Exists(logs))
                    foreach (string folder in Directory.GetDirectories(logs, "Hearthstone_*"))
                    {
                        string power = Path.Combine(folder, "Power.log");
                        string key = "logs/" + Path.GetFileName(folder);
                        if (File.Exists(power) && (everything || !sent.Contains(key)) && !powerLogs.Any(p => Path.GetFileName(Path.GetDirectoryName(p)) == Path.GetFileName(folder)))
                            powerLogs.Add(power);
                    }
            if (sessions.Count == 0 && powerLogs.Count == 0) throw new InvalidOperationException("Nothing new to send since the last pack.");
            log($"Packing {sessions.Count} recordings and {powerLogs.Count} game logs...");

            // 1. every BattleTag, bare player name and account id in them
            var tags = new HashSet<string>(StringComparer.Ordinal);
            var bareNames = new HashSet<string>(StringComparer.Ordinal);
            var accounts = new HashSet<ulong>();
            foreach (string p in powerLogs)
                foreach (string line in File.ReadLines(p))
                {
                    Collect(line, tags, accounts);
                    CollectPowerLogPlayerNames(line, bareNames);
                }
            foreach (string s in sessions)
                foreach (string line in File.ReadLines(s))
                {
                    Collect(line, tags, accounts);
                    CollectJsonAccountIds(line, accounts);
                    foreach (Match m in B64Field.Matches(line))
                        CollectBinary(Decode(m.Groups[2].Value), tags);
                }
            var tagMap = BuildTagMap(tags);
            var bareNameMap = BuildBareNameMap(tagMap, bareNames);
            var idMap = accounts.Where(a => Varint(a).Length >= 3).ToDictionary(a => a, a => FakeId(a));
            log($"Hiding {tagMap.Count} BattleTags, {bareNameMap.Count} player names and {idMap.Count} account ids.");

            // 2. the zip, with every file cleaned and anonymous entry names / rebased timestamps
            string desktop = outDir ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string zipPath = Path.Combine(desktop, $"OpenHS-recordings-{DateTime.Now:yyyyMMdd-HHmm}.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                for (int i = 0; i < sessions.Count; i++)
                    Write(zip, $"session-{i + 1:D3}.jsonl", CleanSessionLines(File.ReadLines(sessions[i]), tagMap, idMap));
                for (int i = 0; i < powerLogs.Count; i++)
                    Write(zip, $"logs/game-{i + 1:D3}/Power.log", CleanPowerLogLines(File.ReadLines(powerLogs[i]), tagMap, bareNameMap, idMap));
                Write(zip, "README.txt", new[]
                {
                    "OpenHS recordings, packed by OpenHS Recorder.",
                    "BattleTags, bare player names, Battle.net account ids, sensitive JSON/social RPC payloads, emails, local paths and absolute timestamps were scrubbed.",
                    $"{sessions.Count} recordings, {powerLogs.Count} game logs.",
                });
            }

            // 3. remember what was sent
            File.AppendAllLines(sentFile, sessions.Select(Path.GetFileName)
                .Concat(powerLogs.Select(p => "logs/" + Path.GetFileName(Path.GetDirectoryName(p)))));
            log($"Done: {zipPath} ({new FileInfo(zipPath).Length / (1024 * 1024.0):0.0} MB)");
            return zipPath;
        }

        private static void Collect(string text, HashSet<string> tags, HashSet<ulong> accounts)
        {
            foreach (Match m in Tag.Matches(text)) tags.Add(m.Value);
            foreach (Match m in AccountLo.Matches(text))
                if (ulong.TryParse(m.Groups[1].Value, out ulong id) && id != 0) accounts.Add(id);
        }

        private static void CollectJsonAccountIds(string line, HashSet<ulong> accounts)
        {
            if (line.IndexOf("\"ch\":\"json\"", StringComparison.Ordinal) < 0) return;
            foreach (Match m in JsonAccountId.Matches(line))
                if (ulong.TryParse(m.Groups[1].Value, out ulong id) && id != 0) accounts.Add(id);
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

        // A BattleTag inside a recorded message: a protobuf string comes right after its length byte (a control byte), so no
        // "what's before" rule; the name is any bytes but control bytes, spaces and separators (UTF-8: non-English names too).
        private static readonly Regex BinaryTag = new Regex(@"[^\x00-\x20\[\]=#""',:{}()<>|\\/]{2,48}#\d{3,8}(?!\d)", RegexOptions.Compiled);

        private static void CollectBinary(byte[] message, HashSet<string> tags)
        {
            if (message.Length == 0) return;
            foreach (Match m in BinaryTag.Matches(Latin1.GetString(message)))
            {
                string tag = Encoding.UTF8.GetString(Latin1.GetBytes(m.Value)); // the bytes as the UTF-8 text they are
                if (tag.IndexOf('\uFFFD') < 0) tags.Add(tag);
            }
        }

        /// <summary>Each tag → "Player" + a letter code, padded or cut to the same byte length; the digits become zeros.</summary>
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

        private static IEnumerable<string> CleanPowerLogLines(
            IEnumerable<string> lines,
            Dictionary<string, string> tags,
            Dictionary<string, string> bareNames,
            Dictionary<ulong, ulong> ids)
        {
            TimeSpan? firstTime = null;
            TimeSpan prevRaw = TimeSpan.Zero;
            int dayOffset = 0;
            foreach (string rawLine in lines)
            {
                string line = rawLine;
                Match tm = PowerLogTime.Match(line);
                if (tm.Success && TimeSpan.TryParse(tm.Groups[2].Value, CultureInfo.InvariantCulture, out TimeSpan cur))
                {
                    if (firstTime == null)
                    {
                        firstTime = cur;
                    }
                    else if (cur < prevRaw)
                    {
                        dayOffset++; // session crossed midnight
                    }
                    prevRaw = cur;
                    TimeSpan rel = (cur - firstTime.Value) + TimeSpan.FromDays(dayOffset);
                    if (rel < TimeSpan.Zero) rel = TimeSpan.Zero;
                    string formatted = string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}.{3:0000000}",
                        (int)rel.TotalHours, rel.Minutes, rel.Seconds, (int)(rel.Ticks % TimeSpan.TicksPerSecond));
                    line = tm.Groups[1].Value + formatted + line.Substring(tm.Length);
                }
                line = CleanText(line, tags, ids);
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
            Dictionary<ulong, ulong> ids)
        {
            DateTime? firstUtc = null;
            foreach (string rawLine in lines)
            {
                string line = rawLine;
                Match tm = IsoTimeField.Match(line);
                if (tm.Success && DateTime.TryParse(tm.Groups[1].Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime utc))
                {
                    firstUtc ??= utc;
                    TimeSpan delta = utc - firstUtc.Value;
                    if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
                    string rebased = (RebaseEpoch + delta).ToString("o", CultureInfo.InvariantCulture);
                    line = line.Substring(0, tm.Groups[1].Index) + rebased + line.Substring(tm.Groups[1].Index + tm.Groups[1].Length);
                }
                yield return CleanJsonLine(line, tags, ids);
            }
        }

        private static string CleanText(string line, Dictionary<string, string> tags, Dictionary<ulong, ulong> ids)
        {
            if (tags.Count > 0) line = Tag.Replace(line, m => tags.TryGetValue(m.Value, out string r) ? r : m.Value);
            if (ids.Count > 0)
                line = AccountLo.Replace(line, m => ulong.TryParse(m.Groups[1].Value, out ulong id) && ids.TryGetValue(id, out ulong r)
                    ? "lo=" + r : m.Value);
            line = EmailPattern.Replace(line, "<email>");
            line = UserPathPattern.Replace(line, "$1<user>");
            return line;
        }

        private static bool IsSensitiveBgsLine(string line)
        {
            if (line.IndexOf("\"ch\":\"bgs\"", StringComparison.Ordinal) < 0) return false;
            foreach (Match m in BgsMsgOrReq.Matches(line))
            {
                string val = m.Groups[1].Value.ToLowerInvariant();
                foreach (string word in SensitiveBgsWords)
                    if (val.Contains(word)) return true;
            }
            return false;
        }

        private static string RedactBgsPayload(string line)
        {
            // Keep hdr/msg/req/status/timing intact; drop only the base64 social/account body.
            line = BgsLenField.Replace(line, "\"len\":0");
            line = BgsBodyField.Replace(line, "\"b64\":\"\"");
            if (line.IndexOf("\"redacted\":true", StringComparison.Ordinal) < 0)
            {
                int pos = line.IndexOf("\"hdr\":", StringComparison.Ordinal);
                if (pos > 0) line = line.Insert(pos, "\"redacted\":true,");
            }
            return line;
        }

        private static string RedactSensitiveJson(string line)
        {
            if (line.IndexOf("\"ch\":\"json\"", StringComparison.Ordinal) < 0) return line;
            // The recorded JSON payload sits inside the outer "json":"..." string (escaped quotes \").
            int start = line.IndexOf("\"json\":\"", StringComparison.Ordinal);
            if (start < 0) return line;
            int contentStart = start + 8;
            int contentEnd = line.LastIndexOf("\"}", StringComparison.Ordinal);
            if (contentEnd <= contentStart) return line;
            string escaped = line.Substring(contentStart, contentEnd - contentStart);
            string cleaned = EscapedJsonSensitiveString.Replace(escaped, "$1\\\"<redacted>\\\"");
            cleaned = EscapedJsonSensitiveNumber.Replace(cleaned, "${1}0");
            cleaned = EmailPattern.Replace(cleaned, "<email>");
            if (cleaned == escaped) return line;
            return line.Substring(0, contentStart) + cleaned + line.Substring(contentEnd);
        }

        private static string CleanJsonLine(string line, Dictionary<string, string> tags, Dictionary<ulong, ulong> ids)
        {
            if (IsSensitiveBgsLine(line))
                line = RedactBgsPayload(line);

            line = B64Field.Replace(line, m =>
            {
                byte[] bytes = Decode(m.Groups[2].Value);
                if (bytes.Length == 0) return m.Value;
                string raw = Latin1.GetString(bytes);
                // names in messages are UTF-8: compare as UTF-8 bytes seen through Latin-1
                foreach (var kv in tags)
                {
                    string from = Latin1.GetString(Encoding.UTF8.GetBytes(kv.Key)), to = Latin1.GetString(Encoding.UTF8.GetBytes(kv.Value));
                    if (from.Length == to.Length) raw = raw.Replace(from, to);
                }
                foreach (var kv in ids)
                {
                    string from = Latin1.GetString(Varint(kv.Key)), to = Latin1.GetString(Varint(kv.Value));
                    if (from.Length == to.Length) raw = raw.Replace(from, to);
                }
                return $"\"{m.Groups[1].Value}\":\"{Convert.ToBase64String(Latin1.GetBytes(raw))}\"";
            });
            line = RedactSensitiveJson(line);
            return CleanText(line, tags, ids);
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
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            foreach (string line in lines) writer.WriteLine(line);
        }
    }
}
