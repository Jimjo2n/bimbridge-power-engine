// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Bimbridge.Addin.Revit;
using Bimbridge.Engine;

namespace Bimbridge.Addin.Ui
{
    /// <summary>
    /// Change Lens: paints in the ACTIVE view what the AI created (green) and modified (amber), one execution per press,
    /// and restores each element's previous overrides on Unpaint. No views, worksets, parameters or elements are created;
    /// only per-element view overrides change, in a transaction the change tracker ignores.
    /// </summary>
    internal static class ChangeLens
    {
        public static readonly Color Added = new Color(0x00, 0xE6, 0x76);
        public static readonly Color Modified = new Color(0xFF, 0xB3, 0x00);

        /// <summary>Overrides each element had before being painted, per run (session memory).</summary>
        private static readonly Dictionary<int, Dictionary<long, OverrideGraphicSettings>> _saved =
            new Dictionary<int, Dictionary<long, OverrideGraphicSettings>>();

        private const string PaintTx = DocumentTracker.TemporaryPrefix + " Change Lens paint";
        private const string UnpaintTx = DocumentTracker.TemporaryPrefix + " Change Lens unpaint";

        public static Result Paint(UIApplication app)
        {
            var uidoc = app.ActiveUIDocument;
            var doc = uidoc?.Document;
            if (doc == null) { TaskDialog.Show("BIMBRIDGE", "Open a model first."); return Result.Cancelled; }
            var ledger = Runtime.Tracker.Changes;
            var key = DocumentTracker.LedgerKey(doc);
            var run = ledger.NextToPaint(key);
            if (run == null) { TaskDialog.Show("BIMBRIDGE", "Nothing new to paint: every AI change in this model is already painted."); return Result.Cancelled; }
            var view = doc.ActiveView;
            if (view == null || !view.AreGraphicsOverridesAllowed())
            {
                TaskDialog.Show("BIMBRIDGE", "This view does not allow graphic overrides (for example a sheet or schedule). Open a plan, section or 3D view and press Paint again.");
                return Result.Cancelled;
            }

            var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(f => f.GetFillPattern().IsSolidFill)?.Id ?? ElementId.InvalidElementId;
            var saved = new Dictionary<long, OverrideGraphicSettings>();
            using (var t = new Transaction(doc, PaintTx))
            {
                t.Start();
                foreach (var (id, color) in run.Added.Select(i => (i, Added)).Concat(run.Modified.Select(i => (i, Modified))))
                {
                    var eid = Ids.ToId(id);
                    var el = doc.GetElement(eid);
                    if (el == null || el is View || el is ElementType || el.ViewSpecific && el.OwnerViewId != view.Id) continue;
                    try
                    {
                        saved[id] = view.GetElementOverrides(eid);
                        view.SetElementOverrides(eid, Overrides(color, solid));
                    }
                    catch (Exception) { saved.Remove(id); /* element cannot take overrides here */ }
                }
                if (saved.Count == 0) { t.RollBack(); }
                else if (t.Commit() != TransactionStatus.Committed) { TaskDialog.Show("BIMBRIDGE", "Revit did not accept the overrides in this view."); return Result.Failed; }
            }
            _saved[run.Seq] = saved;
            ledger.MarkPainted(key, run.Seq, Ids.ToLong(view.Id));
            Runtime.MarkDirty();
            if (saved.Count == 0)
                TaskDialog.Show("BIMBRIDGE", "Change \"" + run.Label + "\": none of its elements can be painted in this view" +
                    (run.Deleted.Count > 0 ? " (" + run.Deleted.Count + " deleted)." : "."));
            return Result.Succeeded;
        }

        public static Result Unpaint(UIApplication app)
        {
            var doc = app.ActiveUIDocument?.Document;
            if (doc == null) return Result.Cancelled;
            var ledger = Runtime.Tracker.Changes;
            var key = DocumentTracker.LedgerKey(doc);
            var run = ledger.LastPainted(key);
            if (run == null) { TaskDialog.Show("BIMBRIDGE", "Nothing painted to remove."); return Result.Cancelled; }
            var view = run.PaintedView.HasValue ? doc.GetElement(Ids.ToId(run.PaintedView.Value)) as View : null;
            if (view != null && _saved.TryGetValue(run.Seq, out var saved) && saved.Count > 0)
            {
                using (var t = new Transaction(doc, UnpaintTx))
                {
                    t.Start();
                    foreach (var kv in saved)
                    {
                        var eid = Ids.ToId(kv.Key);
                        if (doc.GetElement(eid) == null) continue;
                        try { view.SetElementOverrides(eid, kv.Value); } catch (Exception) { }
                    }
                    if (t.Commit() != TransactionStatus.Committed) { TaskDialog.Show("BIMBRIDGE", "Revit did not accept removing the overrides."); return Result.Failed; }
                }
            }
            _saved.Remove(run.Seq);
            ledger.MarkPainted(key, run.Seq, null);
            Runtime.MarkDirty();
            return Result.Succeeded;
        }

        private static OverrideGraphicSettings Overrides(Color c, ElementId solid)
        {
            var o = new OverrideGraphicSettings();
            o.SetProjectionLineColor(c);
            o.SetCutLineColor(c);
            if (solid != ElementId.InvalidElementId)
            {
                o.SetSurfaceForegroundPatternId(solid);
                o.SetSurfaceForegroundPatternColor(c);
                o.SetCutForegroundPatternId(solid);
                o.SetCutForegroundPatternColor(c);
            }
            return o;
        }
    }

    /// <summary>Paint changes: one revision cloud per AI-changed element in the active view (2.5); 3D views keep the colors.</summary>
    [Transaction(TransactionMode.Manual)]
    public sealed class PaintChangesCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            if (!Guard.Ready()) return Result.Cancelled;
            var r = ChangeClouds.Paint(data.Application);
            Runtime.OnIdling(data.Application);
            return r;
        }
    }

    /// <summary>Unpaint: removes the BIMBRIDGE clouds of the active view (in 3D, the colors of the last painted execution).</summary>
    [Transaction(TransactionMode.Manual)]
    public sealed class UnpaintChangesCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            if (!Guard.Ready()) return Result.Cancelled;
            var r = ChangeClouds.Unpaint(data.Application);
            Runtime.OnIdling(data.Application);
            return r;
        }
    }
}
