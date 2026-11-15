using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenHSRecorder
{
    /// <summary>
    /// Packs the recordings to send: the recorder's sessions (BepInEx\HsRecorder\session-*.jsonl) and each game log folder's Power.log,
    /// with every BattleTag (yours, opponents', friends') and every Battle.net account id replaced by a placeholder.
    /// Placeholders keep the exact byte length, so the recorded network messages stay valid.
    /// Only new recordings are packed (sent ones are listed in BepInEx\HsRecorder\openhs-sent.txt) unless "everything" is asked.
    /// </summary>
    internal static class Packer
    {
        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591); // one char per byte: regexes over raw bytes
        // a BattleTag: a name (no spaces, brackets, quotes, '=' or '#'), '#', 3-6 digits
        private static readonly Regex Tag = new Regex(@"(?<![^\s\[\]=""',:{(])([^\s\[\]=#""',:{}()<>|\\/]{2,36})#(\d{3,6})(?!\d)", RegexOptions.Compiled);
        private static readonly Regex AccountLo = new Regex(@"\blo=(\d{4,20})\b", RegexOptions.Compiled);
        private static readonly Regex B64Field = new Regex(@"""(b64|hdr)"":""([A-Za-z0-9+/=]*)""", RegexOptions.Compiled);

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

            // 1. every BattleTag and account id in them
            var tags = new HashSet<string>(StringComparer.Ordinal);
            var accounts = new HashSet<ulong>();
            foreach (string p in powerLogs)
                foreach (string line in File.ReadLines(p))
                    Collect(line, tags, accounts);
            foreach (string s in sessions)
                foreach (string line in File.ReadLines(s))
                {
                    Collect(line, tags, accounts);
                    foreach (Match m in B64Field.Matches(line))
                        CollectBinary(Decode(m.Groups[2].Value), tags);
                }
            var tagMap = BuildTagMap(tags);
            var idMap = accounts.Where(a => Varint(a).Length >= 3).ToDictionary(a => a, a => FakeId(a));
            log($"Hiding {tagMap.Count} BattleTags and {idMap.Count} account ids.");

            // 2. the zip, with every file cleaned
            string desktop = outDir ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string zipPath = Path.Combine(desktop, $"OpenHS-recordings-{DateTime.Now:yyyyMMdd-HHmm}.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (string s in sessions)
                    Write(zip, Path.GetFileName(s), File.ReadLines(s).Select(l => CleanJsonLine(l, tagMap, idMap)));
                foreach (string p in powerLogs)
                    Write(zip, "logs/" + Path.GetFileName(Path.GetDirectoryName(p)) + "/Power.log", File.ReadLines(p).Select(l => CleanText(l, tagMap, idMap)));
                Write(zip, "README.txt", new[]
                {
                    "OpenHS recordings, packed by OpenHS Recorder.",
                    "BattleTags and Battle.net account ids were replaced by placeholders (same length).",
                    $"{sessions.Count} recordings, {powerLogs.Count} game logs, packed {DateTime.Now:yyyy-MM-dd HH:mm}.",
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

        // A BattleTag inside a recorded message: a protobuf string comes right after its length byte (a control byte), so no
        // "what's before" rule; the name is any bytes but control bytes, spaces and separators (UTF-8: non-English names too).
        private static readonly Regex BinaryTag = new Regex(@"[^\x00-\x20\[\]=#""',:{}()<>|\\/]{2,48}#\d{3,6}(?!\d)", RegexOptions.Compiled);

        private static void CollectBinary(byte[] message, HashSet<string> tags)
        {
            if (message.Length == 0) return;
            foreach (Match m in BinaryTag.Matches(Latin1.GetString(message)))
            {
                string tag = Encoding.UTF8.GetString(Latin1.GetBytes(m.Value)); // the bytes as the UTF-8 text they are
                if (tag.IndexOf('�') < 0) tags.Add(tag);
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

        private static string Letters(int n)
        {
            string s = "";
            do { s = (char)('A' + n % 26) + s; n = n / 26 - 1; } while (n >= 0);
            return s;
        }

        private static string CleanText(string line, Dictionary<string, string> tags, Dictionary<ulong, ulong> ids)
        {
            if (tags.Count > 0) line = Tag.Replace(line, m => tags.TryGetValue(m.Value, out string r) ? r : m.Value);
            if (ids.Count > 0)
                line = AccountLo.Replace(line, m => ulong.TryParse(m.Groups[1].Value, out ulong id) && ids.TryGetValue(id, out ulong r)
                    ? "lo=" + r : m.Value);
            return line;
        }

        private static string CleanJsonLine(string line, Dictionary<string, string> tags, Dictionary<ulong, ulong> ids)
        {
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
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            foreach (string line in lines) writer.WriteLine(line);
        }
    }
}
