// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Bimbridge.Engine.Volta;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit.Volta
{
    /// <summary>Everything a Volta verb needs on the Revit thread.</summary>
    public sealed class VoltaContext
    {
        public readonly UIApplication App;
        public readonly Document Doc;
        public readonly IDictionary<string, object> A;
        public readonly bool Apply;
        public readonly string Verb;
        public readonly DocumentTracker Tracker;
        public bool Differences;
        public readonly List<string> Warnings = new List<string>();

        public VoltaContext(UIApplication app, Document doc, IDictionary<string, object> a, bool apply, string verb, DocumentTracker tracker)
        { App = app; Doc = doc; A = a ?? new Dictionary<string, object>(); Apply = apply; Verb = verb; Tracker = tracker; }

        public string DocKey => DocRegistry.Instance.IdOf(Doc) ?? Doc.PathName ?? Doc.Title;
        public long Revision => Tracker?.For(Doc)?.Rev ?? 0;

        public string S(string k, string def = null) => V.S(A, k, def);
        public double N(string k, double def = 0) => V.N(A, k, def);
        public bool B(string k, bool def = false) => V.B(A, k, def);
        public List<string> L(string k) => V.Strs(A, k);

        public View View(string key = "view", bool required = true)
        {
            var s = S(key);
            if (s == null) { if (!required) return null; return Doc.ActiveView ?? throw new ArgumentException(key + "= required"); }
            return VoltaKit.FindView(Doc, s) ?? throw new ArgumentException("view not found: " + s);
        }

        /// <summary>ids= list, or $selection resolved against this document.</summary>
        public List<ElementId> Ids(string key = "ids")
        {
            var raw = A.TryGetValue(key, out var v) ? v : null;
            if (raw is string s && s.StartsWith("$", StringComparison.Ordinal))
            {
                var (sel, err, stale) = NamedSelections.Shared.Resolve(s, DocKey, Revision);
                if (err != null) throw new ArgumentException(err);
                if (stale) Warnings.Add(s + " was saved at revision " + sel.Revision + "; the document changed since (ids may be outdated)");
                return sel.Ids.Select(x => Revit.Ids.ToId(long.Parse(x, CultureInfo.InvariantCulture))).ToList();
            }
            return V.Strs(A, key).Select(x => Revit.Ids.ToId(long.Parse(x, CultureInfo.InvariantCulture))).ToList();
        }
    }

    public static class VoltaKit
    {
        public const double MmPerFoot = 304.8;

        public static View FindView(Document doc, string s)
        {
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && doc.GetElement(Ids.ToId(id)) is View v0) return v0;
            var all = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
            return all.FirstOrDefault(x => x is ViewSheet sh && string.Equals(sh.SheetNumber, s, StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault(x => string.Equals(x.Name, s, StringComparison.OrdinalIgnoreCase));
        }

        public static Box2? Box(Element e, View v)
        {
            BoundingBoxXYZ bb = null;
            try { bb = e.get_BoundingBox(v); } catch (Exception) { }
            if (bb == null) return null;
            var t = bb.Transform ?? Transform.Identity;
            var p0 = t.OfPoint(bb.Min); var p1 = t.OfPoint(bb.Max);
            return new Box2(p0.X, p0.Y, p1.X, p1.Y);
        }

        /// <summary>Box in the view's own 2D frame (right/up), so sections and elevations work as well as plans.</summary>
        public static Box2? ViewBox(Element e, View v)
        {
            BoundingBoxXYZ bb = null;
            try { bb = e.get_BoundingBox(v); } catch (Exception) { }
            if (bb == null) return null;
            var t = bb.Transform ?? Transform.Identity;
            var pts = new List<XYZ>();
            foreach (var x in new[] { bb.Min.X, bb.Max.X }) foreach (var y in new[] { bb.Min.Y, bb.Max.Y }) foreach (var z in new[] { bb.Min.Z, bb.Max.Z }) pts.Add(t.OfPoint(new XYZ(x, y, z)));
            var r = v.RightDirection; var u = v.UpDirection;
            var xs = pts.Select(p => p.DotProduct(r)).ToList(); var ys = pts.Select(p => p.DotProduct(u)).ToList();
            return new Box2(xs.Min(), ys.Min(), xs.Max(), ys.Max());
        }

        public static double[] ViewPt(XYZ p, View v) => new[] { p.DotProduct(v.RightDirection), p.DotProduct(v.UpDirection) };
        public static XYZ FromViewPt(double x, double y, View v, double depth) => v.RightDirection * x + v.UpDirection * y + v.ViewDirection * depth;

        /// <summary>Runs <paramref name="body"/> in one BIMBRIDGE transaction with the failure log; rolls back on error.</summary>
        public static (bool committed, FailureLog log) Tx(Document doc, string name, Action body)
        {
            var log = new FailureLog();
            using (var t = new Transaction(doc, DocumentTracker.TransactionPrefix + " " + name))
            {
                t.Start();
                FailureLog.Attach(t, log);
                try { body(); }
                catch { if (t.HasStarted() && !t.HasEnded()) t.RollBack(); throw; }
                var st = t.Commit();
                return (st == TransactionStatus.Committed, log);
            }
        }

        public static Dictionary<string, object> Receipt(bool committed, FailureLog log, long changed, string claimedState = null)
        {
            var d = new Dictionary<string, object>
            {
                ["state"] = committed ? ExecState.Committed : ExecState.RolledBack, ["changed"] = changed,
                ["warnings"] = log?.Warnings.Take(20).Cast<object>().ToList() ?? new List<object>(), ["errors"] = log?.Errors.Take(20).Cast<object>().ToList() ?? new List<object>(),
            };
            return d;
        }

        public static string Id(Element e) => e == null ? null : Ids.ToLong(e.Id).ToString(CultureInfo.InvariantCulture);
        public static string Id(ElementId id) => Ids.ToLong(id).ToString(CultureInfo.InvariantCulture);
        public static ElementId ToId(string s) => Ids.ToId(long.Parse(s, CultureInfo.InvariantCulture));

        public static IEnumerable<BuiltInCategory> Categories(IEnumerable<string> names, Document doc)
        {
            foreach (var n in names)
            {
                if (Enum.TryParse<BuiltInCategory>(n.StartsWith("OST_", StringComparison.Ordinal) ? n : "OST_" + n.Replace(" ", ""), true, out var bic)) { yield return bic; continue; }
                foreach (Category c in doc.Settings.Categories)
                    if (string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase)) { yield return (BuiltInCategory)(int)Ids.ToLong(c.Id); break; }
            }
        }

        public static string Hex(Color c) => c == null || !c.IsValid ? null : "#" + c.Red.ToString("X2") + c.Green.ToString("X2") + c.Blue.ToString("X2");

        /// <summary>Visible plan geometry of an element as segments (view coordinates), used for contours and symbols.</summary>
        public static List<double[]> ViewSegments(Element e, View v, int max = 400)
        {
            var res = new List<double[]>();
            GeometryElement ge;
            try { ge = e.get_Geometry(new Options { View = v, ComputeReferences = false }); } catch (Exception) { return res; }
            if (ge == null) return res;
            void Walk(GeometryElement g, Transform t)
            {
                foreach (var o in g)
                {
                    if (res.Count >= max) return;
                    switch (o)
                    {
                        case GeometryInstance gi: Walk(gi.GetInstanceGeometry(), Transform.Identity); break;
                        case Curve c:
                            var pts = c is Line ? new List<XYZ> { c.GetEndPoint(0), c.GetEndPoint(1) } : c.Tessellate().ToList();
                            for (var i = 0; i + 1 < pts.Count; i++) { var a = ViewPt(pts[i], v); var b = ViewPt(pts[i + 1], v); res.Add(new[] { a[0], a[1], b[0], b[1] }); }
                            break;
                        case Solid s when s.Volume > 0:
                            foreach (Edge ed in s.Edges) { var tp = ed.Tessellate(); for (var i = 0; i + 1 < tp.Count && res.Count < max; i++) { var a = ViewPt(tp[i], v); var b = ViewPt(tp[i + 1], v); res.Add(new[] { a[0], a[1], b[0], b[1] }); } }
                            break;
                    }
                }
            }
            Walk(ge, Transform.Identity);
            return res;
        }

        /// <summary>Convex hull of segment endpoints (Andrew's monotone chain): the visible contour of a symbol.</summary>
        public static List<double[]> Hull(IEnumerable<double[]> segs)
        {
            var pts = segs.SelectMany(s => new[] { new[] { s[0], s[1] }, new[] { s[2], s[3] } }).GroupBy(p => (Math.Round(p[0], 6), Math.Round(p[1], 6))).Select(g => g.First()).OrderBy(p => p[0]).ThenBy(p => p[1]).ToList();
            if (pts.Count < 3) return pts;
            double Cross(double[] o, double[] a, double[] b) => (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0]);
            var lower = new List<double[]>(); foreach (var p in pts) { while (lower.Count >= 2 && Cross(lower[lower.Count - 2], lower[lower.Count - 1], p) <= 0) lower.RemoveAt(lower.Count - 1); lower.Add(p); }
            var upper = new List<double[]>(); for (var i = pts.Count - 1; i >= 0; i--) { var p = pts[i]; while (upper.Count >= 2 && Cross(upper[upper.Count - 2], upper[upper.Count - 1], p) <= 0) upper.RemoveAt(upper.Count - 1); upper.Add(p); }
            lower.RemoveAt(lower.Count - 1); upper.RemoveAt(upper.Count - 1);
            return lower.Concat(upper).ToList();
        }

        public static List<Dictionary<string, object>> Dicts(IDictionary<string, object> a, string key)
        {
            if (!a.TryGetValue(key, out var v) || v == null) return new List<Dictionary<string, object>>();
            if (v is string s) v = Json.Parse(s);
            return (v as IEnumerable<object>)?.OfType<Dictionary<string, object>>().ToList() ?? new List<Dictionary<string, object>>();
        }
    }
}
