// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Bimbridge.Addin.Revit;
using Bimbridge.Engine;

namespace Bimbridge.Addin.Ui
{
    /// <summary>
    /// 2.5 Change Lens with revision clouds: Paint draws ONE magenta cloud around each element the AI created or modified
    /// (read from the project's change history, net of deletes and undos), however many times it changed. Each cloud
    /// carries the id of the element it surrounds in its Comments, so pressing Paint again only adds the missing ones
    /// (and refits a cloud whose element moved); nothing is lost. Unpaint deletes only BIMBRIDGE clouds; the history is
    /// untouched, so Paint can redraw them at any time. Clouds belong to the dedicated revision "BIMBRIDGE - AI changes".
    /// </summary>
    internal static class ChangeClouds
    {
        public const string RevisionName = "BIMBRIDGE - AI changes";
        public const string Mark = "BIMBRIDGE#";
        public static readonly Color Magenta = new Color(0xE0, 0x00, 0xFF);
        // Temporary prefix: the change tracker ignores these transactions, so clouds never become "changes" themselves.
        private const string PaintTx = DocumentTracker.TemporaryPrefix + " Change Lens clouds";
        private const string UnpaintTx = DocumentTracker.TemporaryPrefix + " Change Lens remove clouds";

        public static bool Supports(View v) =>
            v != null && !v.IsTemplate && !(v is View3D) && !(v is ViewSheet) && !(v is ViewSchedule) &&
            v.ViewType != ViewType.Legend && v.ViewType != ViewType.Report && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser;

        public static Result Paint(UIApplication app)
        {
            var uidoc = app.ActiveUIDocument;
            var doc = uidoc?.Document;
            if (doc == null) { TaskDialog.Show("BIMBRIDGE", "Open a model first."); return Result.Cancelled; }
            if (doc.IsFamilyDocument) { TaskDialog.Show("BIMBRIDGE", "Revision clouds exist only in projects. Open the project model."); return Result.Cancelled; }
            var view = doc.ActiveView;
            if (view is View3D) return ChangeLens.Paint(app); // clouds cannot be drawn in 3D: color, as before
            if (!Supports(view))
            {
                TaskDialog.Show("BIMBRIDGE", "Open a plan, ceiling plan, section, elevation or detail view and press Paint changes again. " +
                    "On a sheet, open the view from its viewport.");
                return Result.Cancelled;
            }

            var history = Runtime.Tracker.History;
            var project = Runtime.Tracker.ProjectIdOf(doc);
            var targets = ChangeHistory.AiTargets(history.Load(project));
            // Only what this view shows: one cheap filtered collector, never a per-element visibility test.
            var ids = targets.Keys.Select(Ids.ToId).Where(id => id != ElementId.InvalidElementId).ToList();
            var visible = ids.Count == 0 ? new HashSet<long>() :
                new HashSet<long>(new FilteredElementCollector(doc, view.Id).WherePasses(new ElementIdSetFilter(ids))
                    .WhereElementIsNotElementType().ToElementIds().Select(Ids.ToLong));
            var existing = Existing(doc, view);
            if (visible.Count == 0 && existing.Count == 0)
            {
                TaskDialog.Show("BIMBRIDGE", targets.Count == 0
                    ? "No AI changes recorded in this project yet."
                    : "None of the " + targets.Count + " elements the AI changed is visible in this view.");
                return Result.Cancelled;
            }

            int added = 0, refit = 0, kept = 0, removed = 0, failed = 0;
            using (var t = new Transaction(doc, PaintTx))
            {
                t.Start();
                var rev = EnsureRevision(doc);
                var ogs = new OverrideGraphicSettings();
                ogs.SetProjectionLineColor(Magenta);
                ogs.SetProjectionLineWeight(5);
                foreach (var kv in existing)
                {
                    // Clouds for elements that no longer qualify (deleted, undone) go away; the rest are checked below.
                    if (visible.Contains(kv.Key)) continue;
                    doc.Delete(kv.Value.Id); removed++;
                }
                foreach (var id in visible)
                {
                    var el = doc.GetElement(Ids.ToId(id));
                    var rect = Rect(el, view);
                    if (rect == null) { failed++; continue; }
                    var sig = Signature(rect);
                    if (existing.TryGetValue(id, out var cloud))
                    {
                        if (CommentOf(cloud) == Mark + id + "#" + sig) { kept++; continue; }
                        doc.Delete(cloud.Id); refit++;
                    }
                    try
                    {
                        var rc = RevisionCloud.Create(doc, view, rev, Curves(rect, view));
                        rc.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(Mark + id + "#" + sig);
                        view.SetElementOverrides(rc.Id, ogs);
                        if (!existing.ContainsKey(id)) added++;
                    }
                    catch (Exception) { failed++; }
                }
                if (t.Commit() != TransactionStatus.Committed) { TaskDialog.Show("BIMBRIDGE", "Revit did not accept the revision clouds in this view."); return Result.Failed; }
            }
            Runtime.MarkDirty();
            var parts = new List<string>();
            if (added > 0) parts.Add(added + " new");
            if (refit > 0) parts.Add(refit + " refitted (element moved)");
            if (kept > 0) parts.Add(kept + " already there");
            if (removed > 0) parts.Add(removed + " removed (element deleted or undone)");
            if (failed > 0) parts.Add(failed + " could not be drawn");
            if (added == 0 && refit == 0 && removed == 0 && failed == 0) return Result.Succeeded; // nothing new: stay quiet
            TaskDialog.Show("BIMBRIDGE", "Revision clouds: " + string.Join(", ", parts) + ".");
            return Result.Succeeded;
        }

        public static Result Unpaint(UIApplication app)
        {
            var doc = app.ActiveUIDocument?.Document;
            if (doc == null) return Result.Cancelled;
            var view = doc.ActiveView;
            if (view is View3D) return ChangeLens.Unpaint(app);
            if (!Supports(view)) { TaskDialog.Show("BIMBRIDGE", "Open the view that has the clouds and press Unpaint again."); return Result.Cancelled; }
            var existing = Existing(doc, view);
            if (existing.Count == 0) { TaskDialog.Show("BIMBRIDGE", "No BIMBRIDGE clouds in this view."); return Result.Cancelled; }
            using (var t = new Transaction(doc, UnpaintTx))
            {
                t.Start();
                doc.Delete(existing.Values.Select(c => c.Id).ToList());
                // With no BIMBRIDGE cloud left anywhere, the revision goes too, so it leaves the sheets' revision schedules.
                var rev = Find(doc);
                if (rev != null && !new FilteredElementCollector(doc).OfClass(typeof(RevisionCloud)).Cast<RevisionCloud>().Any(c => c.RevisionId == rev.Id)
                    && Revision.GetAllRevisionIds(doc).Count > 1)
                {
                    try { doc.Delete(rev.Id); } catch (Exception) { }
                }
                if (t.Commit() != TransactionStatus.Committed) { TaskDialog.Show("BIMBRIDGE", "Revit did not accept removing the clouds."); return Result.Failed; }
            }
            Runtime.MarkDirty();
            return Result.Succeeded;
        }

        /// <summary>BIMBRIDGE clouds of this view, by the element id they surround.</summary>
        private static Dictionary<long, RevisionCloud> Existing(Document doc, View view)
        {
            var map = new Dictionary<long, RevisionCloud>();
            foreach (var c in new FilteredElementCollector(doc, view.Id).OfClass(typeof(RevisionCloud)).Cast<RevisionCloud>())
            {
                if (c.OwnerViewId != view.Id) continue;
                var s = CommentOf(c);
                if (s == null || !s.StartsWith(Mark, StringComparison.Ordinal)) continue;
                var rest = s.Substring(Mark.Length);
                var cut = rest.IndexOf('#');
                if (long.TryParse(cut < 0 ? rest : rest.Substring(0, cut), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) map[id] = c;
            }
            return map;
        }

        private static string CommentOf(Element e) => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();

        private static Revision Find(Document doc) =>
            Revision.GetAllRevisionIds(doc).Select(id => doc.GetElement(id) as Revision).FirstOrDefault(r => r != null && r.Description == RevisionName && !r.Issued);

        private static ElementId EnsureRevision(Document doc)
        {
            var r = Find(doc);
            if (r != null) return r.Id;
            r = Revision.Create(doc);
            r.Description = RevisionName;
            r.IssuedBy = "BIMBRIDGE";
            r.Visibility = RevisionVisibility.CloudAndTagVisible;
            return r.Id;
        }

        /// <summary>Element box in the view's plane coordinates (right, up), padded by about 3/16" of paper.</summary>
        private static double[] Rect(Element el, View view)
        {
            var bb = el?.get_BoundingBox(view) ?? el?.get_BoundingBox(null);
            if (bb == null) return null;
            var o = view.Origin; var r = view.RightDirection; var u = view.UpDirection;
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (var px in new[] { bb.Min.X, bb.Max.X })
                foreach (var py in new[] { bb.Min.Y, bb.Max.Y })
                    foreach (var pz in new[] { bb.Min.Z, bb.Max.Z })
                    {
                        var p = bb.Transform.OfPoint(new XYZ(px, py, pz)) - o;
                        var a = p.DotProduct(r); var b = p.DotProduct(u);
                        x0 = Math.Min(x0, a); x1 = Math.Max(x1, a); y0 = Math.Min(y0, b); y1 = Math.Max(y1, b);
                    }
            var pad = Math.Max(1, view.Scale) * (3.0 / 16.0) / 12.0;
            return new[] { x0 - pad, y0 - pad, x1 + pad, y1 + pad };
        }

        /// <summary>Rounded to 1/32" so a cloud is refitted only when its element really moved.</summary>
        private static string Signature(double[] q) =>
            string.Join(",", q.Select(v => Math.Round(v * 384).ToString(CultureInfo.InvariantCulture)));

        /// <summary>Clockwise rectangle (Revit puts the cloud bumps outside clockwise curves).</summary>
        private static IList<Curve> Curves(double[] q, View view)
        {
            var o = view.Origin; var r = view.RightDirection; var u = view.UpDirection;
            XYZ P(double a, double b) => o + r * a + u * b;
            var tl = P(q[0], q[3]); var tr = P(q[2], q[3]); var br = P(q[2], q[1]); var bl = P(q[0], q[1]);
            return new List<Curve> { Line.CreateBound(tl, tr), Line.CreateBound(tr, br), Line.CreateBound(br, bl), Line.CreateBound(bl, tl) };
        }
    }
}
