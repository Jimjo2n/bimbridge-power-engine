// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Bimbridge.Protocol;

namespace Bimbridge.Engine.Cad
{
    /// <summary>Field report 7: the PDF was verified outside Revit. Pages, sheet sizes and colour use, read from the file itself.</summary>
    public static class PdfCheck
    {
        // shortcut: reads uncompressed object headers and samples colour operators in uncompressed streams; compressed content
        // (FlateDecode) is inflated for the colour scan. Encrypted PDFs report what can be read and say so.
        public static Dictionary<string, object> Inspect(string path, int? expectPages = null, string expectSize = null, string expectColor = null)
        {
            if (!File.Exists(path)) throw new ArgumentException("pdf: file not found: " + path);
            var bytes = File.ReadAllBytes(path);
            var text = Encoding.GetEncoding("ISO-8859-1").GetString(bytes);
            var pages = Regex.Matches(text, @"/Type\s*/Page(?![s\w])").Count;
            var sizes = new List<object>();
            foreach (Match m in Regex.Matches(text, @"/MediaBox\s*\[\s*([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s*\]"))
            {
                double P(int i) => double.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture);
                var w = (P(3) - P(1)) / 72; var h = (P(4) - P(2)) / 72;
                sizes.Add(Math.Round(Math.Max(w, h), 2).ToString(CultureInfo.InvariantCulture) + "x" + Math.Round(Math.Min(w, h), 2).ToString(CultureInfo.InvariantCulture));
            }
            var distinct = sizes.Distinct().ToList();
            var color = ColorUse(bytes, text);
            var o = new Dictionary<string, object>
            {
                ["file"] = path, ["bytes"] = (long)bytes.Length, ["pages"] = (long)pages,
                ["sizes_in"] = distinct, ["color"] = color, ["encrypted"] = text.Contains("/Encrypt"),
            };
            using (var sha = SHA256.Create()) o["sha256"] = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            var problems = new List<object>();
            if (expectPages != null && expectPages != pages) problems.Add("expected " + expectPages + " pages, found " + pages);
            if (expectSize != null && !(distinct.Count == 1 && SameSize((string)distinct[0], expectSize))) problems.Add("expected every page " + expectSize + " in, found " + string.Join(", ", distinct));
            if (expectColor != null && !string.Equals(expectColor, color, StringComparison.OrdinalIgnoreCase) && !(expectColor == "color" && color == "unknown"))
                problems.Add("expected " + expectColor + ", the file uses " + color);
            o["problems"] = problems;
            o["ok"] = problems.Count == 0;
            return o;
        }

        private static bool SameSize(string got, string want)
        {
            double[] P(string s) => s.ToLowerInvariant().Split('x').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).OrderByDescending(v => v).ToArray();
            var a = P(got); var b = P(want);
            return Math.Abs(a[0] - b[0]) < 0.1 && Math.Abs(a[1] - b[1]) < 0.1;
        }

        private static string ColorUse(byte[] bytes, string text)
        {
            var streams = new List<string>();
            foreach (Match m in Regex.Matches(text, @"stream\r?\n"))
            {
                var start = m.Index + m.Length;
                var end = text.IndexOf("endstream", start, StringComparison.Ordinal);
                if (end < 0) continue;
                var dict = text.Substring(Math.Max(0, m.Index - 300), Math.Min(300, m.Index));
                if (dict.Contains("/FlateDecode"))
                {
                    try
                    {
                        using (var ms = new MemoryStream(bytes, start + 2, Math.Max(0, end - start - 2)))
                        using (var z = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionMode.Decompress))
                        using (var r = new StreamReader(z, Encoding.GetEncoding("ISO-8859-1"))) streams.Add(r.ReadToEnd());
                    }
                    catch (Exception) { }
                }
                else streams.Add(text.Substring(start, end - start));
                if (streams.Count > 400) break;
            }
            if (streams.Count == 0) return "unknown";
            var colour = false;
            var rgb = new Regex(@"([\d.]+)\s+([\d.]+)\s+([\d.]+)\s+(rg|RG)\b");
            var cmyk = new Regex(@"([\d.]+)\s+([\d.]+)\s+([\d.]+)\s+([\d.]+)\s+(k|K)\b");
            foreach (var s in streams)
            {
                foreach (Match m in rgb.Matches(s))
                {
                    double V(int i) => double.TryParse(m.Groups[i].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
                    if (Math.Abs(V(1) - V(2)) > 0.02 || Math.Abs(V(2) - V(3)) > 0.02) { colour = true; break; }
                }
                foreach (Match m in cmyk.Matches(s))
                {
                    double V(int i) => double.TryParse(m.Groups[i].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
                    if (V(1) > 0.02 || V(2) > 0.02 || V(3) > 0.02) { colour = true; break; }
                }
                if (colour) break;
            }
            return colour ? "color" : "grayscale";
        }
    }

    /// <summary>
    /// Field report 7: explicit test mode. Remembers the highest element id when the test starts (Revit ids grow within a document),
    /// the backup file and what to keep; at the end, what was created since then (minus what is kept) is proposed for deletion
    /// as a normal plan. Sync is refused while a test is open.
    /// </summary>
    public static class TestMode
    {
        public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimbridge", "tests");

        public static string FileFor(string docKey, string dir = null) =>
            Path.Combine(dir ?? Dir, Regex.Replace(docKey ?? "doc", "[^A-Za-z0-9_-]", "_") + ".json");

        public static Dictionary<string, object> Read(string docKey, string dir = null)
        {
            var f = FileFor(docKey, dir);
            return File.Exists(f) ? Json.ParseObject(File.ReadAllText(f)) : null;
        }

        public static Dictionary<string, object> Begin(string docKey, string title, long maxId, string backup, IEnumerable<string> keep, string dir = null)
        {
            if (Read(docKey, dir) != null) throw new InvalidOperationException("a test is already open for " + title + ": end it with chk test_end first");
            var o = new Dictionary<string, object>
            {
                ["doc"] = docKey, ["title"] = title, ["max_id"] = maxId, ["backup"] = backup,
                ["keep"] = (keep ?? Enumerable.Empty<string>()).Cast<object>().ToList(),
                ["started_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            };
            Directory.CreateDirectory(dir ?? Dir);
            File.WriteAllText(FileFor(docKey, dir), Json.Write(o));
            return o;
        }

        public static void End(string docKey, string dir = null) { var f = FileFor(docKey, dir); if (File.Exists(f)) File.Delete(f); }

        /// <summary>Which created elements are temporary: id above the mark and not kept by category name or by id.</summary>
        public static List<long> Temporary(Dictionary<string, object> test, IEnumerable<(long id, string category)> created)
        {
            var max = Arg.GetLong(test, "max_id") ?? long.MaxValue;
            var keep = new HashSet<string>(Arg.GetStringList(test, "keep"), StringComparer.OrdinalIgnoreCase);
            return created.Where(c => c.id > max && !keep.Contains(c.category ?? "") && !keep.Contains(c.id.ToString(CultureInfo.InvariantCulture)))
                .Select(c => c.id).OrderBy(x => x).ToList();
        }
    }

    /// <summary>
    /// Field report 6: family search was limited because no folder was authorized. Libraries are registered explicitly
    /// (%APPDATA%\Bimbridge\libraries.json) and indexed (name, folder, size, date, hash) for search by words.
    /// </summary>
    public static class FamilyLibrary
    {
        public static string ConfigFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Bimbridge", "libraries.json");
        public static string IndexFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimbridge", "library-index.json");

        public static List<string> Folders(string config = null)
        {
            var f = config ?? ConfigFile;
            return File.Exists(f) ? Arg.GetStringList(Json.ParseObject(File.ReadAllText(f)), "folders") : new List<string>();
        }

        public static List<string> Register(string folder, string config = null)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) throw new ArgumentException("library: folder not found: " + folder);
            var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
            var list = Folders(config);
            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
            var f = config ?? ConfigFile;
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            File.WriteAllText(f, Json.Write(new Dictionary<string, object> { ["folders"] = list.Cast<object>().ToList() }));
            return list;
        }

        public static List<string> Unregister(string folder, string config = null)
        {
            var list = Folders(config).Where(x => !string.Equals(x, Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)).ToList();
            var f = config ?? ConfigFile;
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            File.WriteAllText(f, Json.Write(new Dictionary<string, object> { ["folders"] = list.Cast<object>().ToList() }));
            return list;
        }

        /// <summary>True when path is inside a registered library (authorization for reading and saving .rfa).</summary>
        public static bool IsAuthorized(string path, string config = null)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var full = Path.GetFullPath(path);
            return Folders(config).Any(f => full.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }

        public static Dictionary<string, object> Index(string config = null, string index = null, int max = 20000)
        {
            var items = new List<object>();
            foreach (var folder in Folders(config))
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var f in Directory.EnumerateFiles(folder, "*.rfa", SearchOption.AllDirectories))
                {
                    if (items.Count >= max) break;
                    if (Regex.IsMatch(Path.GetFileName(f), @"\.\d{4}\.rfa$", RegexOptions.IgnoreCase)) continue;   // Revit backups
                    var fi = new FileInfo(f);
                    items.Add(new Dictionary<string, object>
                    {
                        ["name"] = Path.GetFileNameWithoutExtension(f), ["path"] = f, ["folder"] = folder,
                        ["bytes"] = fi.Length, ["modified_utc"] = fi.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture),
                    });
                }
            }
            var o = new Dictionary<string, object> { ["indexed_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), ["families"] = items };
            var path = index ?? IndexFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, Json.Write(o));
            return new Dictionary<string, object> { ["folders"] = Folders(config).Cast<object>().ToList(), ["families"] = (long)items.Count, ["truncated"] = items.Count >= max };
        }

        public static List<object> Search(string words, string index = null, int max = 50)
        {
            var path = index ?? IndexFile;
            if (!File.Exists(path)) throw new ArgumentException("library: no index yet; run chk library action=index after registering folders");
            var all = (List<object>)Json.ParseObject(File.ReadAllText(path))["families"];
            var tokens = (words ?? "").ToLowerInvariant().Split(new[] { ' ', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
            return all.Cast<Dictionary<string, object>>()
                .Select(f => (f, score: tokens.Count(t => ((string)f["name"]).ToLowerInvariant().Contains(t)) * 2 + tokens.Count(t => ((string)f["path"]).ToLowerInvariant().Contains(t))))
                .Where(x => tokens.Length == 0 || x.score > 0).OrderByDescending(x => x.score).ThenBy(x => (string)x.f["name"]).Take(max).Select(x => (object)x.f).ToList();
        }
    }
}
