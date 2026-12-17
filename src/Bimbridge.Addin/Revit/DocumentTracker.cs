// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Bimbridge.Engine;

namespace Bimbridge.Addin.Revit
{
    /// <summary>
    /// Per-document version registry (section 5.3). Subscribes ONCE per Revit session
    /// to cheap events, instead of 10 events per call like pyRevit (D2).
    /// Attributes each change: transactions with prefix "BIMBRIDGE" → the session that was writing;
    /// any other (operator by hand, Undo, another add-in) → "user".
    /// </summary>
    public sealed class DocumentTracker
    {
        public const string TransactionPrefix = Bimbridge.Protocol.Brand.TransactionPrefix;

        private readonly object _lock = new object();
        private readonly Dictionary<string, VersionRegistry> _docs = new Dictionary<string, VersionRegistry>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Session that is writing right now (set by the write runner, phase 3).</summary>
        public volatile string CurrentWriter;

        /// <summary>Prefix of temporary changes that undo themselves (capture with highlighting): they do not count as model changes.</summary>
        public const string TemporaryPrefix = TransactionPrefix + " temporary";

        private int _suspended;

        /// <summary>While the block lasts, change events are ignored (temporary changes rolled back in the same slice).</summary>
        public IDisposable Suspend()
        {
            System.Threading.Interlocked.Increment(ref _suspended);
            return new Resume(this);
        }

        private sealed class Resume : IDisposable
        {
            private DocumentTracker _t;
            public Resume(DocumentTracker t) { _t = t; }
            public void Dispose()
            {
                var t = System.Threading.Interlocked.Exchange(ref _t, null);
                if (t != null) System.Threading.Interlocked.Decrement(ref t._suspended);
            }
        }

        public static string KeyOf(Document doc)
        {
            if (doc == null) return null;
            // 0.6.0: durable key (cloud GUID, normalized path, or "nuevo:instancia#n" when unsaved). Never the title.
            return DocRegistry.Instance.IdentityOf(doc)?.Key;
        }

        /// <summary>Revision registry key: the handle of this opening (survives Save As within the same opening).</summary>
        private static string RegKey(Document doc) => doc == null ? null : DocRegistry.Instance.IdOf(doc);

        /// <summary>Key of the Change Lens ledger (same as the revision registry: this opening of the document).</summary>
        public static string LedgerKey(Document doc) => RegKey(doc);

        /// <summary>Change Lens: what each AI execution touched, to paint it in the active view.</summary>
        public readonly ChangeLedger Changes = new ChangeLedger();

        /// <summary>2.5: durable per-project history (AI and user) behind the Log buttons, the clouds and Go to changes.</summary>
        public readonly ChangeHistory History = new ChangeHistory(Home.Sub("changes"));

        /// <summary>Active view, refreshed on Idling (the change event has no UI access). Only used for the document it belongs to.</summary>
        public volatile string ActiveViewDoc, ActiveViewName;
        public long ActiveViewId;

        /// <summary>Elements whose category is looked up per transaction (enough to describe it; the rest are counted).</summary>
        public const int CategoryLookups = 200;

        private readonly Dictionary<string, string> _projectIds = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// Short project id (BB-XXXX) shown by "Copy project ID" and used as the history file name. Seeded with the Project
        /// Information UniqueId, so it survives Save As, moving the file and syncing; families use their title.
        /// </summary>
        public string ProjectIdOf(Document doc)
        {
            var reg = RegKey(doc);
            if (reg == null) return null;
            lock (_lock) if (_projectIds.TryGetValue(reg, out var known)) return known;
            string seed;
            try { seed = doc.IsFamilyDocument ? "family|" + doc.Title : doc.ProjectInformation?.UniqueId ?? doc.Title; }
            catch (Exception) { seed = doc.Title; }
            var id = ChangeHistory.ShortId(seed);
            lock (_lock) _projectIds[reg] = id;
            return id;
        }

        public VersionRegistry For(Document doc)
        {
            var key = RegKey(doc);
            if (key == null) return null;
            lock (_lock)
            {
                if (!_docs.TryGetValue(key, out var reg))
                {
                    reg = new VersionRegistry();
                    _docs[key] = reg;
                }
                return reg;
            }
        }

        public void Attach(Autodesk.Revit.ApplicationServices.ControlledApplication app)
        {
            app.DocumentChanged += OnChanged;
            app.DocumentClosing += OnClosing;
            app.DocumentSynchronizedWithCentral += OnSynced;
            app.DocumentOpened += OnOpened;
            app.DocumentCreated += OnCreated;
            app.DocumentSaved += OnSaved;
            app.DocumentSavedAs += OnSavedAs;
        }

        private void OnOpened(object sender, DocumentOpenedEventArgs e) { try { DocRegistry.Instance.Touch(e.Document); } catch (Exception) { } }
        private void OnCreated(object sender, DocumentCreatedEventArgs e) { try { DocRegistry.Instance.Touch(e.Document); } catch (Exception) { } }

        /// <summary>Last time each document was saved in this session (doc guardar verifies with this and with the file).</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> LastSavedUtc =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> LastSyncedUtc =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private void OnSaved(object sender, DocumentSavedEventArgs e)
        {
            try
            {
                if (e.Status == Autodesk.Revit.DB.Events.RevitAPIEventStatus.Succeeded)
                {
                    LastSavedUtc[DocRegistry.Instance.IdOf(e.Document)] = DateTime.UtcNow;
                    Saved?.Invoke(e.Document, false);
                }
            }
            catch (Exception) { }
        }

        /// <summary>Save As changed the durable key (old, new): the journal moves the operations.</summary>
        public event Action<string, string> DocumentRekeyed;

        /// <summary>A document was saved (bool = Save As). Tasks use it as persistence evidence.</summary>
        public event Action<Document, bool> Saved;

        /// <summary>A document was synchronized with central.</summary>
        public event Action<Document> Synced;

        private void OnSavedAs(object sender, DocumentSavedAsEventArgs e)
        {
            try
            {
                if (e.Status == Autodesk.Revit.DB.Events.RevitAPIEventStatus.Succeeded)
                {
                    LastSavedUtc[DocRegistry.Instance.IdOf(e.Document)] = DateTime.UtcNow;
                    var change = DocRegistry.Instance.Reidentify(e.Document);
                    if (change != null) DocumentRekeyed?.Invoke(change.Item1, change.Item2);
                }
                DocRegistry.Instance.Touch(e.Document);
                Saved?.Invoke(e.Document, true);
            }
            catch (Exception) { }
        }

        public void Detach(Autodesk.Revit.ApplicationServices.ControlledApplication app)
        {
            app.DocumentChanged -= OnChanged;
            app.DocumentClosing -= OnClosing;
            app.DocumentSynchronizedWithCentral -= OnSynced;
            app.DocumentOpened -= OnOpened;
            app.DocumentCreated -= OnCreated;
            app.DocumentSaved -= OnSaved;
            app.DocumentSavedAs -= OnSavedAs;
        }

        private void OnChanged(object sender, DocumentChangedEventArgs e)
        {
            try
            {
                if (System.Threading.Volatile.Read(ref _suspended) > 0) return;
                var doc = e.GetDocument();
                // Since 0.5.0 families too: their changes count for conflicts and for "what changed".
                if (doc == null) return;
                var names = e.GetTransactionNames();
                // Temporary changes already rolled back (or their rollback): they do not touch rev or sets.
                if (names != null && names.Count > 0 && names.All(Bimbridge.Protocol.Brand.IsTemporaryTransaction)) return;
                var ours = names != null && names.Any(Bimbridge.Protocol.Brand.IsOwnTransaction);
                var author = ours ? (CurrentWriter ?? VersionRegistry.HumanAuthor) : VersionRegistry.HumanAuthor;
                For(doc).Record(
                    e.GetAddedElementIds().Select(Ids.ToLong),
                    e.GetModifiedElementIds().Select(Ids.ToLong),
                    e.GetDeletedElementIds().Select(Ids.ToLong),
                    author);
                RecordHistory(doc, e, names, ours);
                if (ours)
                    Changes.Record(RegKey(doc), e.GetAddedElementIds().Select(Ids.ToLong), e.GetModifiedElementIds().Select(Ids.ToLong),
                        e.GetDeletedElementIds().Select(Ids.ToLong), CurrentWriter);
                // 2.0 Volta: incremental cache invalidation (only the entries that read what changed)
                try { Volta.CacheHook.OnChanged(doc, e); } catch (Exception) { }
            }
            catch (Exception)
            {
                // Never let an exception escape inside a Revit event.
            }
        }

        /// <summary>Appends the transaction to the project history (memory only; flushed in the background).</summary>
        private void RecordHistory(Document doc, DocumentChangedEventArgs e, ICollection<string> names, bool ours)
        {
            try
            {
                var op = e.Operation;
                string kind;
                if (op == UndoOperation.TransactionCommitted) kind = ChangeEntry.OpCommit;
                else if (op == UndoOperation.TransactionUndone) kind = ChangeEntry.OpUndo;
                else if (op == UndoOperation.TransactionRedone) kind = ChangeEntry.OpRedo;
                else return; // rolled back: nothing happened
                var project = ProjectIdOf(doc);
                // Undo/redo is always pressed by the person, even when it reverts an AI transaction.
                var source = ours && kind == ChangeEntry.OpCommit ? "ai:" + (CurrentWriter ?? "agent") : ChangeEntry.User;
                var added = e.GetAddedElementIds();
                var modified = e.GetModifiedElementIds();
                Dictionary<long, string> cats = null;
                if (kind == ChangeEntry.OpCommit)
                {
                    cats = new Dictionary<long, string>();
                    foreach (var id in added.Concat(modified))
                    {
                        if (cats.Count >= CategoryLookups) break;
                        var el = doc.GetElement(id);
                        if (el == null || el is ElementType || el is View) continue;
                        cats[Ids.ToLong(id)] = el.Category?.Name;
                    }
                }
                var docReg = RegKey(doc);
                var onActive = docReg != null && docReg == ActiveViewDoc;
                History.Record(project, source, kind, names == null ? "" : string.Join(" + ", names),
                    added.Select(Ids.ToLong), modified.Select(Ids.ToLong), e.GetDeletedElementIds().Select(Ids.ToLong),
                    onActive ? ActiveViewName : null, onActive ? System.Threading.Interlocked.Read(ref ActiveViewId) : 0, cats);
            }
            catch (Exception) { }
        }

        private void OnSynced(object sender, DocumentSynchronizedWithCentralEventArgs e)
        {
            try
            {
                // A Sync can bring changes from other users without per-element detail: as a precaution,
                // everything known is marked as touched (section 9.4).
                For(e.Document)?.BumpAll(VersionRegistry.HumanAuthor);
                if (e.Status == Autodesk.Revit.DB.Events.RevitAPIEventStatus.Succeeded)
                {
                    LastSyncedUtc[DocRegistry.Instance.IdOf(e.Document)] = DateTime.UtcNow;
                    Synced?.Invoke(e.Document);
                }
            }
            catch (Exception) { }
        }

        private void OnClosing(object sender, DocumentClosingEventArgs e)
        {
            try
            {
                var key = KeyOf(e.Document);
                if (key == null) return;
                lock (_lock) _docs.Remove(RegKey(e.Document));
                Changes.Forget(RegKey(e.Document));
                try { History.FlushAll(); } catch (Exception) { }
                var handle = DocRegistry.Instance.Forget(e.Document);
                DocumentClosed?.Invoke(key);
                if (handle != null) DocumentHandleClosed?.Invoke(handle);
            }
            catch (Exception) { }
        }

        /// <summary>To invalidate that document's sets and plans.</summary>
        public event Action<string> DocumentClosed;

        /// <summary>Handle dN of the document that closed (to delete its sets in all sessions).</summary>
        public event Action<string> DocumentHandleClosed;
    }
}
