// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Bimbridge.Protocol;

namespace Bimbridge.Engine
{
    /// <summary>One Revit transaction (or its undo/redo) in the change history of a project.</summary>
    public sealed class ChangeEntry
    {
        public const string OpCommit = "commit", OpUndo = "undo", OpRedo = "redo";
        public const string User = "user";

        /// <summary>Sequence within the project (unique across sessions: continues from the file).</summary>
        public long Seq;
        public DateTime Utc;
        /// <summary>Last time a merged repeat happened (Count &gt; 1).</summary>
        public DateTime LastUtc;
        /// <summary>"user" or "ai:&lt;agent&gt;".</summary>
        public string Source;
        public string Op = OpCommit;
        /// <summary>Transaction name(s) as Revit reports them.</summary>
        public string Action;
        /// <summary>For undo/redo: Seq of the entry it reverted or restored (0 = unknown, older session).</summary>
        public long Target;
        public string View;
        public long ViewId;
        public List<long> Added = new List<long>(), Modified = new List<long>(), Deleted = new List<long>();
        /// <summary>Real counts (the id lists are capped).</summary>
        public int AddedCount, ModifiedCount, DeletedCount;
        /// <summary>Category → elements (first ids only, enough to describe the change).</summary>
        public Dictionary<string, int> Categories = new Dictionary<string, int>(StringComparer.Ordinal);
        /// <summary>Identical repeats merged into this line (for example nudging the same element several times).</summary>
        public int Count = 1;
        /// <summary>Resolved when reading: a later undo reverted it (and no redo restored it).</summary>
        public bool Undone;

        public bool IsAi => Source != null && Source.StartsWith("ai", StringComparison.Ordinal);
        public string Agent => IsAi ? (Source.Length > 3 ? Source.Substring(3) : "AI") : "User";
    }

    /// <summary>Which changes a report or the clouds use.</summary>
    public enum ChangeScope { Ai, User, All }

    /// <summary>
    /// Durable, per-project change history (2.5): every transaction, by any AI agent or by the user, with timestamp.
    /// Feeds the three Log buttons (.md for AI agents), Paint changes (one revision cloud per element) and Go to changes.
    ///
    /// Cheap by design, because it runs inside DocumentChanged:
    /// - Record only appends to a memory buffer (no disk, no Revit API); a background flush writes JSONL every few seconds.
    /// - Ids are capped per entry; geometry and parameter values are never stored.
    /// - An identical repeat (same source, transaction and elements, a few seconds apart) merges into the previous line.
    /// - Ctrl+Z is one short line that points to what it undid; nothing is copied again.
    /// </summary>
    public sealed class ChangeHistory : IDisposable
    {
        public const int MaxIdsPerList = 2000;
        public static readonly TimeSpan MergeGap = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(5);
        /// <summary>Entries kept in memory per project to resolve undo/redo and merges (this Revit session only).</summary>
        public const int SessionWindow = 4000;

        private sealed class Project
        {
            public long NextSeq = -1;
            public readonly List<ChangeEntry> Session = new List<ChangeEntry>();
            public readonly List<ChangeEntry> Pending = new List<ChangeEntry>();
            /// <summary>AI elements still alive (net of deletes and undos), for the ribbon counter. null = not computed.</summary>
            public HashSet<long> AiAlive;
        }

        private readonly object _lock = new object();
        private readonly Dictionary<string, Project> _projects = new Dictionary<string, Project>(StringComparer.Ordinal);
        private readonly string _dir;
        private readonly Func<DateTime> _now;
        private readonly System.Threading.Timer _timer;
        public Action<string> Log = _ => { };

        public ChangeHistory(string dir, Func<DateTime> now = null, bool autoFlush = true)
        {
            _dir = dir;
            _now = now ?? (() => DateTime.UtcNow);
            if (autoFlush) _timer = new System.Threading.Timer(_ => SafeFlush(), null, FlushEvery, FlushEvery);
        }

        public string PathOf(string project) => Path.Combine(_dir, project + ".jsonl");

        /// <summary>Short, stable project id (BB-XXXX) from a stable seed such as the Project Information UniqueId.</summary>
        public static string ShortId(string seed)
        {
            const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"; // Crockford: no I, L, O, U
            byte[] h;
            using (var sha = SHA256.Create()) h = sha.ComputeHash(Encoding.UTF8.GetBytes(seed ?? ""));
            var v = ((uint)h[0] << 24) | ((uint)h[1] << 16) | ((uint)h[2] << 8) | h[3];
            var sb = new StringBuilder("BB-");
            for (var i = 0; i < 4; i++) { sb.Append(alphabet[(int)(v >> 27)]); v <<= 5; }
            return sb.ToString();
        }

        private Project P(string project)
        {
            if (!_projects.TryGetValue(project, out var p)) _projects[project] = p = new Project();
            if (p.NextSeq < 0) p.NextSeq = LastSeqOnDisk(project) + 1;
            return p;
        }

        private long LastSeqOnDisk(string project)
        {
            try
            {
                var path = PathOf(project);
                if (!File.Exists(path)) return 0;
                // Read only the tail: the last complete line carries the highest seq.
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var len = Math.Min(fs.Length, 64 * 1024);
                    fs.Seek(-len, SeekOrigin.End);
                    var buf = new byte[len];
                    var read = fs.Read(buf, 0, (int)len);
                    var lines = Encoding.UTF8.GetString(buf, 0, read).Split('\n');
                    for (var i = lines.Length - 1; i >= 0; i--)
                    {
                        var e = Parse(lines[i]);
                        if (e != null) return e.Seq;
                    }
                }
            }
            catch (Exception ex) { Log("Change history: " + ex.Message); }
            return 0;
        }

        /// <summary>
        /// Records one transaction. op: commit, undo or redo. Never throws, never touches the disk.
        /// categories: element category per id, for the first ids only (the caller decides how many to look up).
        /// </summary>
        public void Record(string project, string source, string op, string action, IEnumerable<long> added, IEnumerable<long> modified,
            IEnumerable<long> deleted, string view = null, long viewId = 0, IDictionary<long, string> categories = null)
        {
            if (string.IsNullOrEmpty(project)) return;
            try
            {
                var e = new ChangeEntry { Source = source ?? ChangeEntry.User, Op = op ?? ChangeEntry.OpCommit, Action = action ?? "", View = view, ViewId = viewId };
                Fill(e.Added, added, out e.AddedCount);
                Fill(e.Modified, modified, out e.ModifiedCount);
                Fill(e.Deleted, deleted, out e.DeletedCount);
                if (categories != null)
                    foreach (var c in categories.Values) { var k = string.IsNullOrEmpty(c) ? "Other" : c; e.Categories[k] = e.Categories.TryGetValue(k, out var n) ? n + 1 : 1; }
                lock (_lock)
                {
                    var p = P(project);
                    var now = _now();
                    e.Utc = e.LastUtc = now;
                    if (e.Op == ChangeEntry.OpCommit && TryMerge(p, e, now)) return;
                    if (e.Op != ChangeEntry.OpCommit)
                    {
                        // Undo/redo: one short line pointing to the entry; its element lists are not copied again.
                        var wantUndone = e.Op == ChangeEntry.OpRedo;
                        var target = p.Session.LastOrDefault(x => x.Op == ChangeEntry.OpCommit && x.Undone == wantUndone && x.Action == e.Action);
                        if (target != null)
                        {
                            target.Undone = !wantUndone;
                            e.Target = target.Seq;
                            e.Added.Clear(); e.Modified.Clear(); e.Deleted.Clear(); e.Categories.Clear();
                        }
                    }
                    e.Seq = p.NextSeq++;
                    p.Session.Add(e);
                    if (p.Session.Count > SessionWindow) p.Session.RemoveRange(0, p.Session.Count - SessionWindow);
                    p.Pending.Add(e);
                    // Keep the counter incremental for plain commits; an undo/redo recomputes it once from the file.
                    if (p.AiAlive != null && e.Op == ChangeEntry.OpCommit)
                    {
                        foreach (var id in e.Deleted) p.AiAlive.Remove(id);
                        if (e.IsAi) { foreach (var id in e.Added) p.AiAlive.Add(id); foreach (var id in e.Modified) p.AiAlive.Add(id); }
                    }
                    else p.AiAlive = null;
                }
            }
            catch (Exception ex) { Log("Change history: " + ex.Message); }
        }

        private static void Fill(List<long> list, IEnumerable<long> ids, out int count)
        {
            count = 0;
            if (ids == null) return;
            foreach (var id in ids) { if (count < MaxIdsPerList) list.Add(id); count++; }
        }

        /// <summary>Same source, same transaction, same elements, only modified, close in time, not yet on disk: one line with Count+1.</summary>
        private static bool TryMerge(Project p, ChangeEntry e, DateTime now)
        {
            if (p.Pending.Count == 0 || e.AddedCount > 0 || e.DeletedCount > 0 || e.ModifiedCount == 0) return false;
            var last = p.Pending[p.Pending.Count - 1];
            if (last.Op != ChangeEntry.OpCommit || last.Undone || last.Source != e.Source || last.Action != e.Action) return false;
            if (last.AddedCount > 0 || last.DeletedCount > 0 || last.ModifiedCount != e.ModifiedCount) return false;
            if (now - last.LastUtc > MergeGap) return false;
            if (!last.Modified.SequenceEqual(e.Modified)) return false;
            last.Count++;
            last.LastUtc = now;
            return true;
        }

        private void SafeFlush() { try { FlushAll(); } catch (Exception ex) { Log("Change history flush: " + ex.Message); } }

        /// <summary>Writes every pending entry (and undo flags that changed) to disk. Background thread or before a report.</summary>
        public void FlushAll()
        {
            List<KeyValuePair<string, List<ChangeEntry>>> work;
            lock (_lock)
            {
                work = _projects.Where(kv => kv.Value.Pending.Count > 0)
                    .Select(kv => new KeyValuePair<string, List<ChangeEntry>>(kv.Key, kv.Value.Pending.ToList())).ToList();
                foreach (var kv in _projects) kv.Value.Pending.Clear();
            }
            if (work.Count == 0) return;
            Directory.CreateDirectory(_dir);
            foreach (var kv in work)
            {
                var sb = new StringBuilder();
                foreach (var e in kv.Value) sb.Append(Serialize(e)).Append('\n');
                File.AppendAllText(PathOf(kv.Key), sb.ToString(), new UTF8Encoding(false));
            }
        }

        /// <summary>Every entry of the project since it started (disk + this session), with Undone resolved.</summary>
        public List<ChangeEntry> Load(string project)
        {
            FlushAll();
            return ReadFile(PathOf(project));
        }

        /// <summary>Reads a history file without an instance (the bridge, for handoff). Lags the add-in by up to one flush.</summary>
        public static List<ChangeEntry> ReadFile(string path)
        {
            var list = new List<ChangeEntry>();
            if (File.Exists(path))
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null) { var e = Parse(line); if (e != null) list.Add(e); }
                }
            }
            return Resolve(list);
        }

        /// <summary>Applies undo/redo lines in order: an undo marks its target as undone, a redo clears it.</summary>
        public static List<ChangeEntry> Resolve(List<ChangeEntry> list)
        {
            var bySeq = new Dictionary<long, ChangeEntry>();
            foreach (var e in list)
            {
                if (e.Op == ChangeEntry.OpCommit) { e.Undone = false; bySeq[e.Seq] = e; continue; }
                if (e.Target != 0 && bySeq.TryGetValue(e.Target, out var t)) t.Undone = e.Op == ChangeEntry.OpUndo;
            }
            return list;
        }

        /// <summary>
        /// Elements the AI created or modified that still exist, net of deletes and undos: one per element, however many times
        /// it changed. Value = time of its latest AI change. Paint changes draws one cloud for each.
        /// </summary>
        public static Dictionary<long, DateTime> AiTargets(IEnumerable<ChangeEntry> entries)
        {
            var alive = new Dictionary<long, DateTime>();
            foreach (var e in entries)
            {
                if (e.Op != ChangeEntry.OpCommit || e.Undone) continue;
                // A delete by anyone removes the element; only AI changes add targets.
                foreach (var id in e.Deleted) alive.Remove(id);
                if (!e.IsAi) continue;
                foreach (var id in e.Added) alive[id] = e.LastUtc;
                foreach (var id in e.Modified) alive[id] = e.LastUtc;
            }
            return alive;
        }

        /// <summary>Number of AI-changed elements still alive (ribbon counter). Cached until the next change.</summary>
        public int AiCount(string project)
        {
            if (string.IsNullOrEmpty(project)) return 0;
            lock (_lock)
            {
                var p = P(project);
                if (p.AiAlive != null) return p.AiAlive.Count;
            }
            List<ChangeEntry> all;
            try { all = Load(project); } catch (Exception ex) { Log("Change history: " + ex.Message); return 0; }
            var set = new HashSet<long>(AiTargets(all).Keys);
            lock (_lock) P(project).AiAlive = set;
            return set.Count;
        }

        /// <summary>The n-th latest AI commit that is not undone (0 = latest). Go to changes walks back with n.</summary>
        public static ChangeEntry LatestAi(IList<ChangeEntry> entries, int n)
        {
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                var e = entries[i];
                if (e.Op != ChangeEntry.OpCommit || e.Undone || !e.IsAi || e.AddedCount + e.ModifiedCount == 0) continue;
                if (n-- == 0) return e;
            }
            return null;
        }

        // ---- JSONL (short keys: the file grows with the project) ----

        internal static string Serialize(ChangeEntry e)
        {
            var d = new Dictionary<string, object>
            {
                ["s"] = e.Seq,
                ["t"] = e.Utc.ToString("o", CultureInfo.InvariantCulture),
                ["by"] = e.Source,
                ["a"] = e.Action,
            };
            if (e.Op != ChangeEntry.OpCommit) { d["op"] = e.Op; if (e.Target != 0) d["of"] = e.Target; }
            if (e.Count > 1) { d["n"] = (long)e.Count; d["t2"] = e.LastUtc.ToString("o", CultureInfo.InvariantCulture); }
            if (!string.IsNullOrEmpty(e.View)) { d["v"] = e.View; d["vi"] = e.ViewId; }
            void Ids(string k, List<long> ids, int count)
            {
                if (count == 0) return;
                d[k] = ids.Select(x => (object)x).ToList();
                if (count != ids.Count) d[k + "#"] = (long)count;
            }
            Ids("+", e.Added, e.AddedCount);
            Ids("~", e.Modified, e.ModifiedCount);
            Ids("-", e.Deleted, e.DeletedCount);
            if (e.Categories.Count > 0) d["c"] = e.Categories.ToDictionary(kv => kv.Key, kv => (object)(long)kv.Value);
            return Json.Write(d);
        }

        internal static ChangeEntry Parse(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            try
            {
                if (!(Json.Parse(line) is Dictionary<string, object> d)) return null;
                var e = new ChangeEntry
                {
                    Seq = L(d, "s"),
                    Source = S(d, "by") ?? ChangeEntry.User,
                    Action = S(d, "a") ?? "",
                    Op = S(d, "op") ?? ChangeEntry.OpCommit,
                    Target = L(d, "of"),
                    View = S(d, "v"),
                    ViewId = L(d, "vi"),
                    Count = Math.Max(1, (int)L(d, "n")),
                };
                e.Utc = T(S(d, "t"));
                e.LastUtc = S(d, "t2") != null ? T(S(d, "t2")) : e.Utc;
                e.AddedCount = Read(d, "+", e.Added);
                e.ModifiedCount = Read(d, "~", e.Modified);
                e.DeletedCount = Read(d, "-", e.Deleted);
                if (d.TryGetValue("c", out var c) && c is Dictionary<string, object> cd)
                    foreach (var kv in cd) e.Categories[kv.Key] = (int)Convert.ToInt64(kv.Value, CultureInfo.InvariantCulture);
                return e;
            }
            catch (Exception) { return null; } // a torn last line (Revit closed mid-write) is skipped
        }

        private static int Read(Dictionary<string, object> d, string k, List<long> into)
        {
            if (d.TryGetValue(k, out var v) && v is IEnumerable<object> arr)
                foreach (var x in arr) into.Add(Convert.ToInt64(x, CultureInfo.InvariantCulture));
            var n = L(d, k + "#");
            return n > 0 ? (int)n : into.Count;
        }

        private static string S(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) ? v as string : null;
        private static long L(Dictionary<string, object> d, string k) =>
            d.TryGetValue(k, out var v) && v != null ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
        private static DateTime T(string s) =>
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : DateTime.MinValue;

        public void Dispose()
        {
            _timer?.Dispose();
            SafeFlush();
        }
    }
}
