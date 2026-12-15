// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Bimbridge.Engine.Volta;

namespace Bimbridge.Addin.Revit.Volta
{
    public static partial class VoltaRegistry
    {
        static partial void RegisterStandardsImpl()
        {
            VoltaDispatch.Register("standards.snapshot", c => StandardsRevit.Snapshot(c.Doc));
            VoltaDispatch.Register("standards.audit", StandardsRevit.Audit);
            VoltaDispatch.Register("standards.apply", StandardsRevit.Apply);
        }
        static partial void RegisterGeometryImpl()
        {
            foreach (var (verb, checks) in new[] { ("geometry.host_audit", "host"), ("geometry.orientation_audit", "orientation"), ("geometry.clearance", "clearance"), ("geometry.embedding", "embedding"), ("geometry.inspect", "") })
                VoltaDispatch.Register(verb, c => GeometryRevit.Inspect(c, checks));
            VoltaDispatch.Register("geometry.clash", GeometryRevit.ClashOp);
            VoltaDispatch.Register("clash.show", GeometryRevit.Show);
        }
    }

    /// <summary>Scope §12 on the live model: snapshot → engine audit; apply only category line colors and missing worksets (reversible, one transaction).</summary>
    public static class StandardsRevit
    {
        private static Dictionary<string, object> Profile(VoltaContext c)
        {
            var name = c.S("profile");
            var p = name != null ? Standards.Store.Default().Load(name, c.S("version")) : null;
            if (p == null && c.S("yaml") != null) p = Standards.ParseYaml(c.S("yaml"));
            if (p == null) throw new ArgumentException("profile=<stored name> or yaml=<text> required");
            return p;
        }

        public static Dictionary<string, object> Snapshot(Document doc)
        {
            var cats = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (Category cat in doc.Settings.Categories)
            {
                var col = cat.LineColor;
                cats[cat.Name] = new Dictionary<string, object> { ["rgb"] = col != null && col.IsValid ? new List<object> { (long)col.Red, (long)col.Green, (long)col.Blue } : null };
            }
            List<object> Names<T>(Func<T, bool> where = null) where T : Element => new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>().Where(e => where == null || where(e)).Select(e => (object)e.Name).Distinct().ToList();
            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser)
                .Take(2000).Select(v => (object)new Dictionary<string, object> { ["name"] = v.Name, ["template"] = v.ViewTemplateId == ElementId.InvalidElementId ? null : doc.GetElement(v.ViewTemplateId)?.Name }).ToList();
            var ws = doc.IsWorkshared ? new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).Select(w => (object)w.Name).ToList() : new List<object>();
            var tb = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType().Cast<FamilySymbol>().Select(s => (object)(s.FamilyName + ":" + s.Name)).ToList();
            var tags = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().Where(f => f.FamilyCategory != null && f.FamilyCategory.CategoryType == CategoryType.Annotation && f.FamilyCategory.Name.EndsWith("Tags", StringComparison.OrdinalIgnoreCase)).Select(f => (object)f.Name).ToList();
            var sp = new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Select(e => (object)e.Name).ToList();
            return new Dictionary<string, object>
            {
                ["categories"] = cats, ["views"] = views, ["view_templates"] = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.IsTemplate).Select(v => (object)v.Name).ToList(),
                ["filters"] = Names<ParameterFilterElement>(), ["worksets"] = ws, ["titleblocks"] = tb, ["tags"] = tags, ["shared_parameters"] = sp,
            };
        }

        public static Dictionary<string, object> Audit(VoltaContext c)
        {
            var r = Standards.Audit(Profile(c), Snapshot(c.Doc));
            r["note"] = "export settings and family detail levels are audited only when supplied (export=, families= from family.enrich)";
            return r;
        }

        public static Dictionary<string, object> Apply(VoltaContext c)
        {
            var p = Profile(c); var doc = c.Doc;
            var plan = new List<object>();
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["electrical"] = "Electrical Fixtures", ["titles"] = "Title Blocks", ["revisions"] = "Revision Clouds", ["dimensions"] = "Dimensions", ["cables"] = "Wires", ["cable_trays"] = "Cable Trays" };
            if (p.TryGetValue("category_map", out var cm) && cm is Dictionary<string, object> cmd) foreach (var kv in cmd) map[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
            var colors = new List<(Category cat, Color col)>();
            if (p.TryGetValue("graphics", out var g) && g is Dictionary<string, object> gd)
                foreach (var kv in gd)
                {
                    var name = map.TryGetValue(kv.Key, out var m) ? m : kv.Key;
                    if (name.StartsWith("link:")) { plan.Add(new Dictionary<string, object> { ["skip"] = kv.Key, ["why"] = "linked model graphics are set per view template" }); continue; }
                    Category cat = null; foreach (Category x in doc.Settings.Categories) if (string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) { cat = x; break; }
                    if (cat == null) { plan.Add(new Dictionary<string, object> { ["skip"] = name, ["why"] = "category not found" }); continue; }
                    var rgb = Standards.Rgb((string)kv.Value); var col = new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
                    if (VoltaKit.Hex(cat.LineColor) == ((string)kv.Value).ToUpperInvariant()) continue;
                    colors.Add((cat, col)); plan.Add(new Dictionary<string, object> { ["category"] = name, ["from"] = VoltaKit.Hex(cat.LineColor), ["to"] = kv.Value });
                }
            var wsMissing = new List<string>();
            if (doc.IsWorkshared && p.TryGetValue("worksets", out var w) && w is IList<object> wl)
            {
                var have = new HashSet<string>(new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var n in wl.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).Where(n => !have.Contains(n))) { wsMissing.Add(n); plan.Add(new Dictionary<string, object> { ["create_workset"] = n }); }
            }
            var res = new Dictionary<string, object> { ["plan"] = plan, ["not_applied_by_design"] = new List<object> { "view templates", "filters", "titleblocks", "tags", "shared parameters", "export settings" } };
            if (!c.Apply) { c.Differences = plan.Count > 0; return res; }
            var (ok, log) = VoltaKit.Tx(doc, "standards.apply", () =>
            {
                foreach (var (cat, col) in colors) cat.LineColor = col;
                foreach (var n in wsMissing) Workset.Create(doc, n);
            });
            res["receipt"] = VoltaKit.Receipt(ok, log, colors.Count + wsMissing.Count);
            return res;
        }
    }

    /// <summary>Scope §13: collects boxes/host/facing/connectors from Revit and runs Geometry3D.</summary>
    public static class GeometryRevit
    {
        private static List<object> B(BoundingBoxXYZ b) => new List<object> { b.Min.X, b.Min.Y, b.Min.Z, b.Max.X, b.Max.Y, b.Max.Z };

        private static List<Element> Targets(VoltaContext c)
        {
            var ids = c.Ids();
            if (ids.Count > 0) return ids.Select(c.Doc.GetElement).Where(e => e != null).ToList();
            var cats = VoltaKit.Categories(c.L("categories").Count > 0 ? c.L("categories") : new List<string> { "Electrical Fixtures", "Lighting Fixtures", "Lighting Devices", "Electrical Equipment" }, c.Doc).ToList();
            var col = new FilteredElementCollector(c.Doc).WhereElementIsNotElementType().WherePasses(new ElementMulticategoryFilter(cats));
            return col.Take((int)c.N("max", 5000)).ToList();
        }

        public static Geometry3D.El ToEl(Element e, Document doc)
        {
            var bb = e.get_BoundingBox(null); if (bb == null) return null;
            var d = new Dictionary<string, object> { ["id"] = VoltaKit.Id(e), ["category"] = e.Category?.Name, ["box"] = B(bb) };
            if (e is FamilyInstance fi)
            {
                var cat = e.Category?.Name ?? "";
                d["kind"] = cat.Contains("Lighting") ? "luminaire" : cat.Contains("Equipment") ? "panel" : (fi.Symbol?.Family?.Name ?? "").IndexOf("switch", StringComparison.OrdinalIgnoreCase) >= 0 ? "switch" : "receptacle";
                if (fi.Host != null)
                {
                    d["host"] = VoltaKit.Id(fi.Host);
                    var hb = fi.Host.get_BoundingBox(null); if (hb != null) d["host_box"] = B(hb);
                }
                try { var f = fi.FacingOrientation; d["facing"] = new List<object> { f.X, f.Y, f.Z }; } catch { }
                try
                {
                    var r = fi.HostFace;
                    if (r != null && fi.Host != null && fi.Location is LocationPoint lp && fi.Host.GetGeometryObjectFromReference(r) is Face face)
                    {
                        var pr = face.Project(lp.Point);
                        if (pr != null) { var n = face.ComputeNormal(pr.UVPoint); d["host_normal"] = new List<object> { n.X, n.Y, n.Z }; d["host_distance"] = (lp.Point - pr.XYZPoint).DotProduct(n); }
                    }
                }
                catch { }
                var cm = fi.MEPModel?.ConnectorManager;
                if (cm != null) d["connectors"] = cm.Connectors.Cast<Connector>().Select(x => (object)new List<object> { x.Origin.X, x.Origin.Y, x.Origin.Z }).ToList();
                if (fi.Location is LocationPoint lp2) d["rotation"] = lp2.Rotation * 180 / Math.PI;
                if (d["kind"] as string == "luminaire") d["upside"] = fi.FacingFlipped && fi.HandFlipped;
            }
            return Geometry3D.El.From(d);
        }

        public static Dictionary<string, object> Inspect(VoltaContext c, string check)
        {
            var els = Targets(c).Select(e => ToEl(e, c.Doc)).Where(x => x != null).ToList();
            var obs = ObstacleEls(c, els);
            var checks = string.IsNullOrEmpty(check) ? c.L("checks") : new List<string> { check };
            return Geometry3D.Inspect(els, obs, checks, c.N("tol_ft", 0.01));
        }

        private static List<Geometry3D.El> ObstacleEls(VoltaContext c, List<Geometry3D.El> els)
        {
            if (els.Count == 0) return new List<Geometry3D.El>();
            var cats = VoltaKit.Categories(c.L("obstacles").Count > 0 ? c.L("obstacles") : new List<string> { "Structural Framing", "Ducts", "Pipes", "Cable Trays", "Conduits", "Structural Columns" }, c.Doc).ToList();
            var mn = new XYZ(els.Min(e => e.Box.X0) - 5, els.Min(e => e.Box.Y0) - 5, els.Min(e => e.Box.Z0) - 5);
            var mx = new XYZ(els.Max(e => e.Box.X1) + 5, els.Max(e => e.Box.Y1) + 5, els.Max(e => e.Box.Z1) + 5);
            var q = new FilteredElementCollector(c.Doc).WhereElementIsNotElementType().WherePasses(new ElementMulticategoryFilter(cats)).WherePasses(new BoundingBoxIntersectsFilter(new Outline(mn, mx)));
            return q.Take(20000).Select(e => ToEl(e, c.Doc)).Where(x => x != null).ToList();
        }

        public static Dictionary<string, object> ClashOp(VoltaContext c)
        {
            var a = Targets(c).Select(e => ToEl(e, c.Doc)).Where(x => x != null).ToList();
            var hits = Geometry3D.Clash(a, ObstacleEls(c, a), c.N("tol_ft", 0.01), c.B("hard", true), c.B("clearance", true));
            return new Dictionary<string, object> { ["total"] = hits.Count, ["clashes"] = hits.Take(200).Cast<object>().ToList() };
        }

        /// <summary>clash.show: cropped 3D view with a section box around the issue and the elements selected.</summary>
        public static Dictionary<string, object> Show(VoltaContext c)
        {
            var ids = c.Ids(); var doc = c.Doc;
            var els = ids.Select(doc.GetElement).Where(e => e?.get_BoundingBox(null) != null).ToList();
            if (els.Count == 0) throw new ArgumentException("ids= of the elements in the issue required");
            var bbs = els.Select(e => e.get_BoundingBox(null)).ToList();
            var box = new Geometry3D.Box3(bbs.Min(b => b.Min.X), bbs.Min(b => b.Min.Y), bbs.Min(b => b.Min.Z), bbs.Max(b => b.Max.X), bbs.Max(b => b.Max.Y), bbs.Max(b => b.Max.Z));
            var ctx = Geometry3D.IssueBox(box, c.N("context_ft", 3));
            var res = new Dictionary<string, object> { ["box"] = ctx.ToList() };
            if (!c.Apply) return res;
            View3D view = null;
            var (ok, log) = VoltaKit.Tx(doc, "clash.show", () =>
            {
                var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(t => t.ViewFamily == ViewFamily.ThreeDimensional);
                view = View3D.CreateIsometric(doc, vft.Id);
                try { view.Name = "VOLTA ISSUE " + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture); } catch { }
                view.SetSectionBox(new BoundingBoxXYZ { Min = new XYZ(ctx.X0, ctx.Y0, ctx.Z0), Max = new XYZ(ctx.X1, ctx.Y1, ctx.Z1) });
                view.IsSectionBoxActive = true;
            });
            res["receipt"] = VoltaKit.Receipt(ok, log, 1);
            if (ok && view != null)
            {
                res["view"] = VoltaKit.Id(view);
                if (c.B("open", true)) try { c.App.ActiveUIDocument.RequestViewChange(view); c.App.ActiveUIDocument.Selection.SetElementIds(ids); } catch (Exception ex) { c.Warnings.Add("could not open view: " + ex.Message); }
            }
            return res;
        }
    }
}
