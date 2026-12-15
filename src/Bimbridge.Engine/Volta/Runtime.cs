// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Bimbridge.Protocol;

namespace Bimbridge.Engine.Volta
{
    // ====================================================================== §8.1 incremental cache

    /// <summary>
    /// Per-document query cache. Entries remember which element ids, categories and types they read; Revit's DocumentChanged
    /// event feeds <see cref="Invalidate"/>, which drops only the affected entries and propagates through type → instance and
    /// link → host dependencies. A revision counter lets the agent ask "what changed since my last query".
    /// </summary>
    public sealed class DocCache
    {
        public sealed class Entry
        {
            public string Key; public object Value; public long Revision; public DateTime Utc;
            public HashSet<long> Elements = new HashSet<long>(); public HashSet<string> Categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<long> Types = new HashSet<long>(); public bool DependsOnLinks; public string Digest;
        }

        private readonly ConcurrentDictionary<string, Entry> _entries = new ConcurrentDictionary<string, Entry>();
        private readonly ConcurrentDictionary<long, long> _typeOf = new ConcurrentDictionary<long, long>(); // instance → type
        private readonly List<(long rev, long[] changed, long[] deleted, string[] cats)> _log = new List<(long, long[], long[], string[])>();
        private long _rev;
        public long Hits, Misses, Invalidations;
        public string Doc { get; }
        public long Revision => System.Threading.Interlocked.Read(ref _rev);
        public DocCache(string doc) { Doc = doc; }

        public bool TryGet(string key, out Entry e)
        {
            if (_entries.TryGetValue(key, out e)) { System.Threading.Interlocked.Increment(ref Hits); return true; }
            System.Threading.Interlocked.Increment(ref Misses); return false;
        }

        public Entry Put(string key, object value, IEnumerable<long> elements = null, IEnumerable<string> categories = null, IEnumerable<long> types = null, bool links = false, IDictionary<long, long> typeOf = null)
        {
            var e = new Entry { Key = key, Value = value, Revision = Revision, Utc = DateTime.UtcNow, DependsOnLinks = links, Digest = Digest(value) };
            if (elements != null) e.Elements.UnionWith(elements);
            if (categories != null) e.Categories.UnionWith(categories);
            if (types != null) e.Types.UnionWith(types);
            if (typeOf != null) foreach (var kv in typeOf) _typeOf[kv.Key] = kv.Value;
            _entries[key] = e;
            return e;
        }

        /// <summary>Drops the entries a modification touches. Returns the keys dropped.</summary>
        public List<string> Invalidate(ICollection<long> modified, ICollection<long> deleted, ICollection<long> added, ICollection<string> categories, bool linksChanged = false, ICollection<long> typesChanged = null)
        {
            var rev = System.Threading.Interlocked.Increment(ref _rev);
            var touched = new HashSet<long>((modified ?? new long[0]).Concat(deleted ?? new long[0]));
            var types = new HashSet<long>(typesChanged ?? new long[0]);
            // a modified type invalidates every entry that read one of its instances
            foreach (var t in touched) if (_typeOf.Values.Contains(t)) types.Add(t);
            var cats = new HashSet<string>(categories ?? new string[0], StringComparer.OrdinalIgnoreCase);
            var dropped = new List<string>();
            foreach (var kv in _entries)
            {
                var e = kv.Value;
                var hit = e.Elements.Overlaps(touched) || e.Categories.Overlaps(cats) || e.Types.Overlaps(types) || (linksChanged && e.DependsOnLinks)
                          || (types.Count > 0 && e.Elements.Any(id => _typeOf.TryGetValue(id, out var ty) && types.Contains(ty)))
                          || ((added?.Count ?? 0) > 0 && e.Categories.Count > 0 && e.Categories.Overlaps(cats));
                if (hit && _entries.TryRemove(kv.Key, out _)) dropped.Add(kv.Key);
            }
            lock (_log)
            {
                _log.Add((rev, touched.ToArray(), (deleted ?? new long[0]).ToArray(), cats.ToArray()));
                if (_log.Count > 2000) _log.RemoveRange(0, _log.Count - 2000);
            }
            System.Threading.Interlocked.Add(ref Invalidations, dropped.Count);
            return dropped;
        }

        /// <summary>Changes since a revision the agent saw: modified/deleted ids and categories (compact, for "only the differences").</summary>
        public Dictionary<string, object> ChangesSince(long since)
        {
            lock (_log)
            {
                var rows = _log.Where(l => l.rev > since).ToList();
                var oldest = _log.Count > 0 ? _log[0].rev : Revision + 1;
                return new Dictionary<string, object>
                {
                    ["since"] = since, ["revision"] = Revision, ["complete"] = since >= oldest - 1,
                    ["modified"] = rows.SelectMany(r => r.changed).Distinct().Take(2000).Select(x => (object)x).ToList(),
                    ["deleted"] = rows.SelectMany(r => r.deleted).Distinct().Take(2000).Select(x => (object)x).ToList(),
                    ["categories"] = rows.SelectMany(r => r.cats).Distinct().Cast<object>().ToList(),
                };
            }
        }

        public Dictionary<string, object> Status() => new Dictionary<string, object>
        {
            ["doc"] = Doc, ["revision"] = Revision, ["entries"] = (long)_entries.Count, ["hits"] = Hits, ["misses"] = Misses, ["invalidated"] = Invalidations,
            ["hit_rate_pct"] = Hits + Misses > 0 ? V.R(100.0 * Hits / (Hits + Misses), 1) : 0.0,
            ["keys"] = _entries.Keys.OrderBy(k => k).Take(50).Cast<object>().ToList(),
        };

        public void Clear() { _entries.Clear(); }

        public static string Digest(object value)
        {
            try { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Json.Write(value))), 0, 8).Replace("-", "").ToLowerInvariant(); }
            catch (Exception) { return null; }
        }

        private static readonly ConcurrentDictionary<string, DocCache> All = new ConcurrentDictionary<string, DocCache>();
        public static DocCache For(string doc) => All.GetOrAdd(doc ?? "", d => new DocCache(d));
        public static IEnumerable<DocCache> Caches => All.Values;
        public static void Forget(string doc) => All.TryRemove(doc ?? "", out _);
    }

    /// <summary>§8.4 — geometry extracted once per symbol and visibility state, reused for every instance through its transform.</summary>
    public sealed class SymbolGeometryCache
    {
        public sealed class Geo { public List<double[]> Segments = new List<double[]>(); public Box2 Box; public double Radius; }
        private readonly ConcurrentDictionary<string, Geo> _geo = new ConcurrentDictionary<string, Geo>();
        public long Extractions, Reuses;
        public static string Key(long symbolId, string visibilityState, string shapeParamsHash) => symbolId + "|" + (visibilityState ?? "") + "|" + (shapeParamsHash ?? "");
        public Geo GetOrAdd(string key, Func<Geo> extract)
        {
            if (_geo.TryGetValue(key, out var g)) { System.Threading.Interlocked.Increment(ref Reuses); return g; }
            System.Threading.Interlocked.Increment(ref Extractions);
            return _geo.GetOrAdd(key, _ => extract());
        }
        /// <summary>Invalidate a symbol when a parameter that changes its shape changed.</summary>
        public int InvalidateSymbol(long symbolId)
        {
            var n = 0; foreach (var k in _geo.Keys.Where(k => k.StartsWith(symbolId + "|", StringComparison.Ordinal)).ToList()) if (_geo.TryRemove(k, out _)) n++;
            return n;
        }
        /// <summary>Instance geometry = symbol geometry rotated and moved (2D plan transform).</summary>
        public static List<double[]> Place(Geo g, double x, double y, double rotation, bool mirrored = false)
        {
            var c = Math.Cos(rotation); var s = Math.Sin(rotation);
            double[] T(double px, double py) { if (mirrored) px = -px; return new[] { c * px - s * py + x, s * px + c * py + y }; }
            return g.Segments.Select(q => { var a = T(q[0], q[1]); var b = T(q[2], q[3]); return new[] { a[0], a[1], b[0], b[1] }; }).ToList();
        }
    }

    // ====================================================================== §8.2 batch operations

    public sealed class BatchSpec
    {
        public string Transaction = "single";     // single | per_item | chunk
        public int ChunkSize = 50;
        public string Regenerate = "end";         // end | each | never
        public string FailureMode = "rollback";   // rollback | continue | stop
        public static BatchSpec From(IDictionary<string, object> a)
        {
            var s = new BatchSpec();
            var t = (V.S(a, "transaction") ?? "single").ToLowerInvariant();
            if (t.StartsWith("chunk", StringComparison.Ordinal)) { s.Transaction = "chunk"; var m = Regex.Match(t, @"\d+"); if (m.Success) s.ChunkSize = int.Parse(m.Value, CultureInfo.InvariantCulture); }
            else if (t == "per_item" || t == "single") s.Transaction = t;
            else throw new ArgumentException("transaction must be single, per_item or chunk:N");
            s.Regenerate = (V.S(a, "regenerate") ?? "end").ToLowerInvariant();
            if (!new[] { "end", "each", "never" }.Contains(s.Regenerate)) throw new ArgumentException("regenerate must be end, each or never");
            s.FailureMode = (V.S(a, "failure_mode") ?? "rollback").ToLowerInvariant();
            if (!new[] { "rollback", "continue", "stop" }.Contains(s.FailureMode)) throw new ArgumentException("failure_mode must be rollback, continue or stop");
            if (s.Transaction == "single" && s.FailureMode == "continue") s.FailureMode = "rollback"; // a single transaction cannot keep half
            return s;
        }
        public Dictionary<string, object> ToDict() => new Dictionary<string, object> { ["transaction"] = Transaction == "chunk" ? "chunk:" + ChunkSize : Transaction, ["regenerate"] = Regenerate, ["failure_mode"] = FailureMode };

        /// <summary>Groups of item indexes, one transaction each.</summary>
        public List<List<int>> Units(int count)
        {
            var size = Transaction == "single" ? Math.Max(1, count) : Transaction == "per_item" ? 1 : Math.Max(1, ChunkSize);
            var o = new List<List<int>>();
            for (var i = 0; i < count; i += size) o.Add(Enumerable.Range(i, Math.Min(size, count - i)).ToList());
            return o;
        }
    }

    /// <summary>
    /// Pure batch executor: the Revit side gives one delegate per unit (open transaction → apply items → commit/rollback) so the
    /// policy (unit size, regeneration, failure handling) and the receipt are the same for create/update/connect/annotate/validate.
    /// </summary>
    public static class BatchRunner
    {
        public sealed class UnitResult { public bool Committed; public List<(int index, string error)> Failures = new List<(int, string)>(); public int Applied; }

        public static Dictionary<string, object> Run(string kind, BatchSpec spec, int count, Func<List<int>, bool, UnitResult> runUnit, Action<int, int, string> progress = null)
        {
            var units = spec.Units(count);
            long committed = 0, rolledBack = 0, applied = 0; var failures = new List<object>();
            var stopped = false; var done = 0;
            foreach (var u in units)
            {
                var r = runUnit(u, spec.FailureMode == "continue");
                done += u.Count;
                progress?.Invoke(done, count, kind);
                foreach (var f in r.Failures) failures.Add(new Dictionary<string, object> { ["index"] = (long)f.index, ["error"] = f.error });
                if (r.Committed) { committed++; applied += r.Applied; } else rolledBack++;
                if (r.Failures.Count > 0 && spec.FailureMode != "continue") { stopped = true; break; }
            }
            var state = rolledBack == 0 && !stopped ? ExecState.Committed : committed == 0 ? ExecState.RolledBack : ExecState.PartiallyCommitted;
            return new Dictionary<string, object>
            {
                ["batch"] = kind, ["state"] = state, ["items"] = (long)count, ["applied"] = applied, ["units"] = (long)units.Count, ["units_committed"] = committed,
                ["units_rolled_back"] = rolledBack, ["failures"] = failures.Take(100).ToList(), ["stopped_early"] = stopped, ["policy"] = spec.ToDict(),
            };
        }
    }

    // ====================================================================== §10.1 execution states and verified receipts

    public static class ExecState
    {
        public const string Validated = "validated", Previewed = "previewed", Committed = "committed", RolledBack = "rolled_back",
            PartiallyCommitted = "partially_committed", Saved = "saved", Synchronized = "synchronized", Published = "published", Unknown = "unknown";
        public static readonly string[] All = { Validated, Previewed, Committed, RolledBack, PartiallyCommitted, Saved, Synchronized, Published, Unknown };
        public static readonly IReadOnlyDictionary<string, string> Meaning = new Dictionary<string, string>
        {
            [Validated] = "operation validated", [Previewed] = "simulation completed", [Committed] = "transaction committed", [RolledBack] = "changes reverted",
            [PartiallyCommitted] = "partial changes persist", [Saved] = "document saved", [Synchronized] = "changes sent to central", [Published] = "version published to the cloud", [Unknown] = "result pending verification",
        };
    }

    /// <summary>
    /// A receipt is decided by what the document looks like afterwards, not by what the code claimed. Example (2026): code said
    /// "applied" after TransactionGroup.RollBack(); the check below sees the originals untouched and reports rolled_back.
    /// </summary>
    public static class VerifiedReceipt
    {
        public sealed class PostCondition { public string Id; public string Kind; public bool Holds; public string Detail; }

        /// <param name="claimed">what the operation reported</param>
        /// <param name="groupOutcome">"assimilated", "committed", "rolled_back" or null — the real TransactionGroup/Transaction status</param>
        /// <param name="docChanged">document change counter moved between before/after (null = unknown)</param>
        public static Dictionary<string, object> Decide(string claimed, string groupOutcome, bool? docChanged, IList<PostCondition> post, bool? saved = null, bool? synced = null, bool? published = null)
        {
            string state;
            var holds = post?.Count(p => p.Holds) ?? 0; var total = post?.Count ?? 0;
            var reasons = new List<object>();
            if (groupOutcome == "rolled_back" || groupOutcome == "RolledBack")
            {
                state = docChanged == true && holds > 0 ? ExecState.PartiallyCommitted : ExecState.RolledBack;
                if (claimed == ExecState.Committed || claimed == "applied") reasons.Add("code claimed applied but the group was rolled back; document checked");
            }
            else if (total > 0)
            {
                if (holds == total) state = ExecState.Committed;
                else if (holds == 0) state = docChanged == false ? ExecState.RolledBack : ExecState.Unknown;
                else state = ExecState.PartiallyCommitted;
            }
            else if (docChanged == false && (claimed == ExecState.Committed || claimed == "applied")) { state = ExecState.Unknown; reasons.Add("claimed applied but the document did not change"); }
            else if (claimed != null && ExecState.All.Contains(claimed)) state = claimed;
            else state = ExecState.Unknown;
            if (state == ExecState.Committed && saved == true) state = ExecState.Saved;
            if (state == ExecState.Saved && synced == true) state = ExecState.Synchronized;
            if (state == ExecState.Synchronized && published == true) state = ExecState.Published;
            var failed = post?.Where(p => !p.Holds).Select(p => (object)new Dictionary<string, object> { ["id"] = p.Id, ["check"] = p.Kind, ["detail"] = p.Detail }).Take(50).ToList() ?? new List<object>();
            return new Dictionary<string, object>
            {
                ["state"] = state, ["meaning"] = ExecState.Meaning[state], ["claimed"] = claimed, ["post_conditions"] = (long)total, ["post_conditions_hold"] = (long)holds,
                ["failed_post_conditions"] = failed, ["reasons"] = reasons, ["safe_to_retry"] = state == ExecState.RolledBack,
            };
        }
    }

    // ====================================================================== §10.2 dialogs and blocking states

    public static class DialogPolicy
    {
        public sealed class Diagnosis { public string Status = "ok"; public string Reason; public List<string> Conflicts = new List<string>(); public List<string> Actions = new List<string>(); public string Detail; }

        /// <summary>Classifies a dialog (id/title/message) or a UI state into a concrete reason with the actions that are available.</summary>
        public static Diagnosis Classify(string dialogId, string title, string message, string activeCommand = null, bool editMode = false, bool busy = false, bool pendingProcesses = false)
        {
            var d = new Diagnosis();
            var t = ((dialogId ?? "") + " " + (title ?? "") + " " + (message ?? "")).ToLowerInvariant();
            if (t.Contains("duplicate types") || t.Contains("duplicatetypes") || t.Contains("tipos duplicados"))
            {
                d.Status = "blocked"; d.Reason = "DuplicateTypes"; d.Actions.AddRange(new[] { "use_destination_types", "cancel" });
                foreach (Match m in Regex.Matches(message ?? "", @"^\s*(.+?)\s*$", RegexOptions.Multiline)) { var v = m.Groups[1].Value; if (v.Length > 0 && v.Length < 120 && !v.EndsWith(":") && !v.ToLowerInvariant().Contains("duplicate")) d.Conflicts.Add(v); }
            }
            else if (t.Contains("sheet number is empty") || t.Contains("número de plano") && t.Contains("vac")) { d.Status = "blocked"; d.Reason = "SheetNumberEmpty"; d.Actions.AddRange(new[] { "assign_number", "cancel" }); }
            else if (t.Contains("cannot be placed") || t.Contains("placement")) { d.Status = "blocked"; d.Reason = "ActivePlacement"; d.Actions.AddRange(new[] { "finish_placement", "cancel_command" }); }
            else if (t.Contains("ok to overwrite") || t.Contains("overwrite")) { d.Status = "blocked"; d.Reason = "OverwriteConfirmation"; d.Actions.AddRange(new[] { "overwrite", "keep", "cancel" }); }
            else if (t.Contains("elements were deleted") || t.Contains("delete")) { d.Status = "blocked"; d.Reason = "DeletionWarning"; d.Actions.AddRange(new[] { "accept_deletion", "cancel" }); }
            else if (!string.IsNullOrEmpty(dialogId) || !string.IsNullOrEmpty(title)) { d.Status = "blocked"; d.Reason = "Dialog"; d.Detail = title ?? dialogId; d.Actions.AddRange(new[] { "cancel", "show_to_user" }); }
            else if (editMode) { d.Status = "blocked"; d.Reason = "EditMode"; d.Detail = activeCommand; d.Actions.AddRange(new[] { "finish_edit", "cancel_edit" }); }
            else if (!string.IsNullOrEmpty(activeCommand)) { d.Status = "blocked"; d.Reason = "ActiveCommand"; d.Detail = activeCommand; d.Actions.AddRange(new[] { "wait", "cancel_command" }); }
            else if (pendingProcesses) { d.Status = "waiting"; d.Reason = "PendingProcesses"; d.Actions.Add("wait"); }
            else if (busy) { d.Status = "waiting"; d.Reason = "RevitBusy"; d.Actions.Add("wait"); }
            return d;
        }

        public static Dictionary<string, object> ToDict(Diagnosis d) => V.O(("status", d.Status), ("reason", d.Reason), ("conflicts", d.Conflicts.Count > 0 ? d.Conflicts.Cast<object>().ToList() : null),
            ("available_actions", d.Actions.Cast<object>().ToList()), ("detail", d.Detail));

        /// <summary>Configured policy: failure severity → resolution. Warnings are only accepted when listed (never "accept all").</summary>
        public sealed class FailureRules
        {
            public string DuplicateTypes = "use_destination_types";   // or cancel
            public HashSet<string> AcceptWarnings = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OverlappingLines", "DuplicateInstances" };
            public bool ResolveErrors;  // false: an error rolls back
            public static FailureRules From(IDictionary<string, object> d)
            {
                var r = new FailureRules();
                if (d == null) return r;
                r.DuplicateTypes = V.S(d, "duplicate_types") ?? r.DuplicateTypes;
                var w = V.Strs(d, "accept_warnings"); if (w.Count > 0) r.AcceptWarnings = new HashSet<string>(w, StringComparer.OrdinalIgnoreCase);
                r.ResolveErrors = V.B(d, "resolve_errors");
                return r;
            }
            public string Decide(string failureKey, bool isWarning) => isWarning ? (AcceptWarnings.Contains(failureKey) ? "delete_warning" : "keep_and_report") : ResolveErrors ? "resolve_default" : "rollback";
        }
    }

    // ====================================================================== §10.3 checkpoints

    public sealed class CheckpointStore
    {
        private readonly string _dir;
        public CheckpointStore(string dir) { _dir = dir; }
        public static CheckpointStore Default() => new CheckpointStore(Path.Combine(VoltaPaths.Root, "checkpoints"));

        /// <summary>Records a checkpoint: element fingerprints (id → hash), the journal position and, when given, a backup copy path.</summary>
        public Dictionary<string, object> Create(string name, string docKey, IDictionary<string, string> fingerprints, long journalPosition, string backupPath, bool workshared)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException("checkpoint name must be a plain name");
            Directory.CreateDirectory(_dir);
            var cp = new Dictionary<string, object>
            {
                ["name"] = name, ["doc"] = docKey, ["created_utc"] = DateTime.UtcNow.ToString("o"), ["journal_position"] = journalPosition, ["backup"] = backupPath, ["workshared"] = workshared,
                ["elements"] = (long)fingerprints.Count, ["fingerprints"] = fingerprints.ToDictionary(kv => kv.Key, kv => (object)kv.Value),
                ["restore_modes"] = workshared ? new List<object> { "element_restore", "journal_undo" } : new List<object> { "backup_file", "element_restore", "journal_undo" },
            };
            File.WriteAllText(PathOf(docKey, name), Json.Write(cp));
            return cp.Where(kv => kv.Key != "fingerprints").ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        public Dictionary<string, object> Load(string docKey, string name)
        {
            var p = PathOf(docKey, name);
            return File.Exists(p) ? Json.Parse(File.ReadAllText(p)) as Dictionary<string, object> : null;
        }

        public List<object> List(string docKey) =>
            Directory.Exists(_dir) ? Directory.GetFiles(_dir, Safe(docKey) + "__*.json").Select(f => { var d = Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>; return (object)new Dictionary<string, object> { ["name"] = d?["name"], ["created_utc"] = d?["created_utc"], ["elements"] = d?["elements"] }; }).ToList() : new List<object>();

        /// <summary>Current fingerprints vs a checkpoint: what to delete (added since), recreate (deleted since) or revert (modified).</summary>
        public static Dictionary<string, object> Compare(Dictionary<string, object> checkpoint, IDictionary<string, string> now)
        {
            var before = (checkpoint["fingerprints"] as Dictionary<string, object>) ?? new Dictionary<string, object>();
            var added = now.Keys.Where(k => !before.ContainsKey(k)).ToList();
            var deleted = before.Keys.Where(k => !now.ContainsKey(k)).ToList();
            var modified = now.Where(kv => before.TryGetValue(kv.Key, out var h) && (string)h != kv.Value).Select(kv => kv.Key).ToList();
            return new Dictionary<string, object>
            {
                ["checkpoint"] = checkpoint["name"], ["added_since"] = added.Cast<object>().ToList(), ["deleted_since"] = deleted.Cast<object>().ToList(), ["modified_since"] = modified.Cast<object>().ToList(),
                ["unchanged"] = (long)(now.Count - added.Count - modified.Count), ["clean"] = added.Count + deleted.Count + modified.Count == 0,
                ["restore_plan"] = new Dictionary<string, object> { ["delete"] = (long)added.Count, ["recreate"] = (long)deleted.Count, ["revert"] = (long)modified.Count,
                    ["note"] = deleted.Count > 0 ? "deleted elements need the backup copy or journal undo; element restore cannot recreate them" : "element restore can revert parameters and positions" },
            };
        }

        private string PathOf(string docKey, string name) => Path.Combine(_dir, Safe(docKey) + "__" + Safe(name) + ".json");
        private static string Safe(string s) => Regex.Replace(s ?? "doc", @"[^\w\-.]+", "_");
    }

    // ====================================================================== §9.1 named selections, §9.3 recipes, §15.3 metrics

    /// <summary>Named selections ($lighting, $panels …) bound to a document identity and revision so stale references are caught.</summary>
    public sealed class NamedSelections
    {
        public sealed class Sel { public string Name, Doc, Kind; public long Revision; public List<string> Ids = new List<string>(); public string Query; public DateTime Utc; }
        private readonly ConcurrentDictionary<string, Sel> _s = new ConcurrentDictionary<string, Sel>(StringComparer.OrdinalIgnoreCase);
        public static readonly NamedSelections Shared = new NamedSelections();

        public Sel Put(string name, string doc, long revision, IEnumerable<string> ids, string kind = "elements", string query = null)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("selection name required");
            name = name.TrimStart('$');
            var s = new Sel { Name = name, Doc = doc, Revision = revision, Ids = ids.ToList(), Kind = kind, Query = query, Utc = DateTime.UtcNow };
            _s[doc + "|" + name] = s;
            return s;
        }

        /// <summary>Resolves "$name" for a document. Stale when the document changed in the categories since (the caller re-runs the query when one was stored).</summary>
        public (Sel sel, string error, bool stale) Resolve(string reference, string doc, long currentRevision, Func<Sel, bool> touchedSince = null)
        {
            var name = (reference ?? "").TrimStart('$');
            if (!_s.TryGetValue(doc + "|" + name, out var s))
            {
                var other = _s.Values.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                return (null, other != null ? "$" + name + " belongs to another document (" + other.Doc + ")" : "unknown selection $" + name, false);
            }
            var stale = currentRevision > s.Revision && (touchedSince?.Invoke(s) ?? true);
            return (s, null, stale);
        }

        public List<object> List(string doc) => _s.Values.Where(s => doc == null || s.Doc == doc).OrderBy(s => s.Name).Select(s => (object)new Dictionary<string, object>
        { ["name"] = "$" + s.Name, ["kind"] = s.Kind, ["count"] = (long)s.Ids.Count, ["revision"] = s.Revision, ["requery"] = s.Query != null }).ToList();
    }

    /// <summary>
    /// Reviewed, versioned recipes (scope §9.3). A recipe saved by the agent is "draft" until a person marks it reviewed; only
    /// reviewed versions run without confirmation. Each version is immutable (content hash); run picks the latest reviewed one.
    /// </summary>
    public sealed class VersionedRecipes
    {
        private readonly string _dir;
        public VersionedRecipes(string dir) { _dir = dir; }
        public static VersionedRecipes Default() => new VersionedRecipes(Path.Combine(VoltaPaths.Root, "recipes"));

        public Dictionary<string, object> Save(string name, string code, string description, string author, string area = null)
        {
            var safe = Safe(name);
            var hash = Hash(code);
            var dir = Path.Combine(_dir, safe); Directory.CreateDirectory(dir);
            var existing = Versions(name);
            var same = existing.FirstOrDefault(v => (string)v["hash"] == hash);
            if (same != null) return new Dictionary<string, object>(same) { ["unchanged"] = true };
            var ver = existing.Count == 0 ? 1 : existing.Max(v => (int)Geom2.D(v["version"])) + 1;
            File.WriteAllText(Path.Combine(dir, "v" + ver + ".cs"), code);
            var meta = new Dictionary<string, object> { ["name"] = safe, ["version"] = (long)ver, ["hash"] = hash, ["status"] = "draft", ["description"] = description, ["author"] = author, ["area"] = area, ["saved_utc"] = DateTime.UtcNow.ToString("o") };
            File.WriteAllText(Path.Combine(dir, "v" + ver + ".json"), Json.Write(meta));
            return meta;
        }

        public Dictionary<string, object> Review(string name, int version, string reviewer, bool approve, string note = null)
        {
            var p = Path.Combine(_dir, Safe(name), "v" + version + ".json");
            if (!File.Exists(p)) throw new ArgumentException("no version " + version + " of " + name);
            var meta = (Dictionary<string, object>)Json.Parse(File.ReadAllText(p));
            var code = File.ReadAllText(Path.ChangeExtension(p, ".cs"));
            if (Hash(code) != (string)meta["hash"]) throw new InvalidOperationException("recipe file changed after saving; save it again");
            meta["status"] = approve ? "reviewed" : "rejected"; meta["reviewer"] = reviewer; meta["reviewed_utc"] = DateTime.UtcNow.ToString("o"); if (note != null) meta["review_note"] = note;
            File.WriteAllText(p, Json.Write(meta));
            return meta;
        }

        public List<Dictionary<string, object>> Versions(string name)
        {
            var dir = Path.Combine(_dir, Safe(name));
            if (!Directory.Exists(dir)) return new List<Dictionary<string, object>>();
            return Directory.GetFiles(dir, "v*.json").Select(f => Json.Parse(File.ReadAllText(f)) as Dictionary<string, object>).Where(d => d != null).OrderBy(d => Geom2.D(d["version"])).ToList();
        }

        /// <summary>Code to run: an explicit version, or the latest reviewed one. Drafts need allow_draft.</summary>
        public (string code, Dictionary<string, object> meta, string error) Resolve(string name, int? version, bool allowDraft)
        {
            var vs = Versions(name);
            if (vs.Count == 0) return (null, null, "no recipe " + name);
            var pick = version.HasValue ? vs.FirstOrDefault(v => (int)Geom2.D(v["version"]) == version.Value) : vs.LastOrDefault(v => (string)v["status"] == "reviewed") ?? (allowDraft ? vs.Last() : null);
            if (pick == null) return (null, null, version.HasValue ? "no version " + version : "no reviewed version of " + name + "; review it or pass allow_draft=true");
            if ((string)pick["status"] != "reviewed" && !allowDraft) return (null, pick, "version " + pick["version"] + " is " + pick["status"] + "; review it or pass allow_draft=true");
            var code = File.ReadAllText(Path.Combine(_dir, Safe(name), "v" + Geom2.D(pick["version"]).ToString(CultureInfo.InvariantCulture) + ".cs"));
            if (Hash(code) != (string)pick["hash"]) return (null, pick, "recipe file was modified after saving");
            return (code, pick, null);
        }

        public List<object> List() => Directory.Exists(_dir) ? Directory.GetDirectories(_dir).Select(d =>
        {
            var vs = Versions(Path.GetFileName(d));
            var last = vs.LastOrDefault();
            return (object)new Dictionary<string, object> { ["name"] = Path.GetFileName(d), ["versions"] = (long)vs.Count, ["latest"] = last?["version"], ["latest_reviewed"] = vs.LastOrDefault(v => (string)v["status"] == "reviewed")?["version"], ["area"] = last?["area"], ["description"] = last?["description"] };
        }).ToList() : new List<object>();

        private static string Safe(string s) { var x = Regex.Replace(s ?? "", @"[^\w\-]+", "_"); if (x.Length == 0) throw new ArgumentException("recipe name required"); return x; }
        public static string Hash(string code) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(code.Replace("\r\n", "\n")))).Replace("-", "").ToLowerInvariant(); }
    }

    /// <summary>§15.3 — metrics per acceptance run: duration, MCP calls, tokens, regenerations, memory, manual interventions, errors found vs fixed.</summary>
    public sealed class RunMetrics
    {
        public string Name; public DateTime Start = DateTime.UtcNow; public DateTime? End;
        public long McpCalls, TokensIn, TokensOut, Regenerations, ManualInterventions, ErrorsDetected, ErrorsCorrected, PeakMemoryBytes;
        public List<string> RemainingDifferences = new List<string>();
        private static readonly ConcurrentDictionary<string, RunMetrics> Runs = new ConcurrentDictionary<string, RunMetrics>(StringComparer.OrdinalIgnoreCase);
        public static RunMetrics Begin(string name) { var r = new RunMetrics { Name = name }; Runs[name] = r; return r; }
        public static RunMetrics Get(string name) => Runs.TryGetValue(name ?? "", out var r) ? r : null;
        public static IEnumerable<RunMetrics> Active => Runs.Values.Where(r => r.End == null);
        public void Call(long tokensIn, long tokensOut) { System.Threading.Interlocked.Increment(ref McpCalls); System.Threading.Interlocked.Add(ref TokensIn, tokensIn); System.Threading.Interlocked.Add(ref TokensOut, tokensOut); }
        public Dictionary<string, object> Finish(string folder = null)
        {
            End = End ?? DateTime.UtcNow;
            var d = new Dictionary<string, object>
            {
                ["run"] = Name, ["duration_s"] = V.R((End.Value - Start).TotalSeconds, 1), ["mcp_calls"] = McpCalls, ["tokens_in"] = TokensIn, ["tokens_out"] = TokensOut,
                ["regenerations"] = Regenerations, ["peak_memory_mb"] = V.R(PeakMemoryBytes / 1048576.0, 1), ["manual_interventions"] = ManualInterventions,
                ["errors_detected"] = ErrorsDetected, ["errors_corrected"] = ErrorsCorrected, ["remaining_differences"] = RemainingDifferences.Cast<object>().ToList(),
            };
            if (folder != null) { Directory.CreateDirectory(folder); File.AppendAllText(Path.Combine(folder, "acceptance_runs.jsonl"), Json.Write(d) + "\n"); }
            return d;
        }
    }
}
