// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine
{
    /// <summary>One AI execution: what it created, modified and deleted, and whether it is painted.</summary>
    public sealed class ChangeRun
    {
        public int Seq;
        public string Label;
        public DateTime Utc;
        public readonly HashSet<long> Added = new HashSet<long>();
        public readonly HashSet<long> Modified = new HashSet<long>();
        public readonly HashSet<long> Deleted = new HashSet<long>();
        /// <summary>Painted in this view (element id), or null when not painted.</summary>
        public long? PaintedView;
        public bool IsEmpty => Added.Count == 0 && Modified.Count == 0 && Deleted.Count == 0;
    }

    /// <summary>
    /// Change Lens: remembers, per document, the elements each AI execution touched, so the ribbon can
    /// paint them in the active view (oldest unpainted run first, one per press) and unpaint them
    /// (newest painted first). Only the AI's own transactions are recorded. Nothing is persisted:
    /// overrides are a view setting and the ledger lives for the Revit session.
    /// </summary>
    public sealed class ChangeLedger
    {
        public const int MaxRunsPerDocument = 50;
        /// <summary>Changes outside an explicit run (exec, tasks) join the previous implicit run within this gap.</summary>
        public static readonly TimeSpan ImplicitGap = TimeSpan.FromSeconds(3);

        private sealed class DocState
        {
            public readonly List<ChangeRun> Runs = new List<ChangeRun>();
            public ChangeRun Open;          // explicit run (plan apply)
            public ChangeRun Implicit;      // last implicit run, still joinable
            public DateTime ImplicitLast;
        }

        private readonly object _lock = new object();
        private readonly Dictionary<string, DocState> _docs = new Dictionary<string, DocState>(StringComparer.OrdinalIgnoreCase);
        private int _seq;
        private readonly Func<DateTime> _now;

        public ChangeLedger(Func<DateTime> now = null) { _now = now ?? (() => DateTime.UtcNow); }

        /// <summary>Raised when the number of runs or their painted state changes (ribbon refresh).</summary>
        public event Action Changed;

        private DocState State(string doc)
        {
            if (!_docs.TryGetValue(doc, out var s)) _docs[doc] = s = new DocState();
            return s;
        }

        /// <summary>Starts an explicit run (one approved plan). Changes until EndRun belong to it.</summary>
        public void BeginRun(string doc, string label)
        {
            if (doc == null) return;
            lock (_lock)
            {
                var s = State(doc);
                s.Open = new ChangeRun { Seq = ++_seq, Label = label, Utc = _now() };
                s.Implicit = null;
            }
        }

        /// <summary>Closes the explicit run. keep=false (trial, rollback, failure) forgets it.</summary>
        public void EndRun(string doc, bool keep)
        {
            if (doc == null) return;
            bool raised;
            lock (_lock)
            {
                var s = State(doc);
                var run = s.Open;
                s.Open = null;
                raised = keep && run != null && !run.IsEmpty;
                if (raised) Push(s, run);
            }
            if (raised) Changed?.Invoke();
        }

        /// <summary>Records one AI transaction. Deleted wins over added/modified; added wins over modified.</summary>
        public void Record(string doc, IEnumerable<long> added, IEnumerable<long> modified, IEnumerable<long> deleted, string label = null)
        {
            if (doc == null) return;
            bool raised = false;
            lock (_lock)
            {
                var s = State(doc);
                var now = _now();
                var run = s.Open;
                if (run == null)
                {
                    if (s.Implicit != null && now - s.ImplicitLast <= ImplicitGap && s.Runs.Contains(s.Implicit)) run = s.Implicit;
                    else { run = new ChangeRun { Seq = ++_seq, Label = label ?? "AI change", Utc = now }; s.Implicit = run; raised = true; }
                    s.ImplicitLast = now;
                }
                foreach (var id in added ?? Enumerable.Empty<long>()) { run.Added.Add(id); run.Modified.Remove(id); }
                foreach (var id in modified ?? Enumerable.Empty<long>()) if (!run.Added.Contains(id)) run.Modified.Add(id);
                foreach (var id in deleted ?? Enumerable.Empty<long>())
                {
                    var wasNew = run.Added.Remove(id);
                    run.Modified.Remove(id);
                    if (!wasNew) run.Deleted.Add(id);
                }
                if (raised) { if (run.IsEmpty) { s.Implicit = null; raised = false; } else Push(s, run); }
            }
            if (raised) Changed?.Invoke();
        }

        private static void Push(DocState s, ChangeRun run)
        {
            s.Runs.Add(run);
            // Drop the oldest unpainted runs first; painted ones must stay so they can be unpainted.
            while (s.Runs.Count > MaxRunsPerDocument)
            {
                var victim = s.Runs.FirstOrDefault(r => r.PaintedView == null) ?? s.Runs[0];
                s.Runs.Remove(victim);
            }
        }

        /// <summary>Oldest run that is not painted yet (the next press of Paint).</summary>
        public ChangeRun NextToPaint(string doc)
        {
            if (doc == null) return null;
            lock (_lock) return _docs.TryGetValue(doc, out var s) ? s.Runs.FirstOrDefault(r => r.PaintedView == null) : null;
        }

        /// <summary>Newest painted run (the next press of Unpaint).</summary>
        public ChangeRun LastPainted(string doc)
        {
            if (doc == null) return null;
            lock (_lock) return _docs.TryGetValue(doc, out var s) ? s.Runs.LastOrDefault(r => r.PaintedView != null) : null;
        }

        public void MarkPainted(string doc, int seq, long? view)
        {
            lock (_lock)
            {
                if (doc == null || !_docs.TryGetValue(doc, out var s)) return;
                var run = s.Runs.FirstOrDefault(r => r.Seq == seq);
                if (run == null) return;
                run.PaintedView = view;
                // Unpainted runs are done: they leave the ledger so Paint moves on.
                if (view == null) s.Runs.Remove(run);
            }
            Changed?.Invoke();
        }

        public int Unpainted(string doc)
        {
            if (doc == null) return 0;
            lock (_lock) return _docs.TryGetValue(doc, out var s) ? s.Runs.Count(r => r.PaintedView == null) : 0;
        }

        public int Painted(string doc)
        {
            if (doc == null) return 0;
            lock (_lock) return _docs.TryGetValue(doc, out var s) ? s.Runs.Count(r => r.PaintedView != null) : 0;
        }

        /// <summary>Document closed or Save As re-keyed: forget it.</summary>
        public void Forget(string doc)
        {
            if (doc == null) return;
            lock (_lock) _docs.Remove(doc);
            Changed?.Invoke();
        }
    }
}
