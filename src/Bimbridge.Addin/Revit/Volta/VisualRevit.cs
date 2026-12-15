// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Bimbridge.Engine.Volta;
using Bimbridge.Protocol;
using Wire = Autodesk.Revit.DB.Electrical.Wire;

namespace Bimbridge.Addin.Revit.Volta
{
    /// <summary>Scope §2 on the Revit side: collect boxes in the view's 2D frame, decide in the engine, move annotations.</summary>
    public static class VisualRevit
    {
        public static List<VisualQc.Item> Collect(Document doc, View v, ICollection<BuiltInCategory> expected, int max = 20000)
        {
            var items = new List<VisualQc.Item>();
            var visible = new HashSet<long>();
            foreach (var e in new FilteredElementCollector(doc, v.Id).WhereElementIsNotElementType())
            {
                if (items.Count >= max) break;
                if (e is View || e.Category == null) continue;
                var b = VoltaKit.ViewBox(e, v);
                if (b == null) continue;
                visible.Add(Ids.ToLong(e.Id));
                var it = new VisualQc.Item { Id = VoltaKit.Id(e), Box = b.Value, Kind = KindOf(e) };
                switch (e)
                {
                    case IndependentTag tag:
                    {
                        try
                        {
                            var hostId = tag.GetTaggedLocalElementIds().FirstOrDefault();
                            if (hostId != null && hostId != ElementId.InvalidElementId)
                            {
                                it.Host = VoltaKit.Id(hostId);
                                var hb = VoltaKit.ViewBox(doc.GetElement(hostId), v);
                                if (hb != null) it.HostAt = new[] { hb.Value.Cx, hb.Value.Cy };
                            }
                        }
                        catch (Exception) { }
                        break;
                    }
                    case TextNote tn: it.Text = tn.Text; break;
                    case Wire w:
                    {
                        var segs = new List<double[]>();
                        for (var i = 0; i + 1 < w.NumberOfVertices; i++) { var a = VoltaKit.ViewPt(w.GetVertex(i), v); var c = VoltaKit.ViewPt(w.GetVertex(i + 1), v); segs.Add(new[] { a[0], a[1], c[0], c[1] }); }
                        it.Segments = segs.ToArray();
                        break;
                    }
                    case CurveElement ce when ce.GeometryCurve != null:
                    {
                        var a = VoltaKit.ViewPt(ce.GeometryCurve.GetEndPoint(0), v); var c = VoltaKit.ViewPt(ce.GeometryCurve.GetEndPoint(1), v);
                        it.Segments = new[] { new[] { a[0], a[1], c[0], c[1] } };
                        break;
                    }
                }
                items.Add(it);
            }
            // hidden on purpose or by accident: expected categories present in the crop but not visible
            if (expected != null && expected.Count > 0 && v.CropBoxActive)
            {
                var crop = v.CropBox; var t = crop.Transform;
                var min = t.OfPoint(crop.Min); var maxp = t.OfPoint(crop.Max);
                var outline = new Outline(new XYZ(Math.Min(min.X, maxp.X), Math.Min(min.Y, maxp.Y), -1e4), new XYZ(Math.Max(min.X, maxp.X), Math.Max(min.Y, maxp.Y), 1e4));
                var filter = new ElementMulticategoryFilter(expected.ToList());
                foreach (var e in new FilteredElementCollector(doc).WherePasses(filter).WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(outline)))
                {
                    if (visible.Contains(Ids.ToLong(e.Id))) continue;
                    if (v.GenLevel != null && e.LevelId != ElementId.InvalidElementId && e.LevelId != v.GenLevel.Id) continue; // other floors are not "hidden"
                    var bb = e.get_BoundingBox(null);
                    if (bb == null) continue;
                    items.Add(new VisualQc.Item { Id = VoltaKit.Id(e), Kind = "model", Visible = false, Expected = true, HiddenBy = WhyHidden(doc, v, e), Box = new Box2(bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y) });
                }
            }
            return items;
        }

        public static string KindOf(Element e)
        {
            switch (e)
            {
                case IndependentTag _: return "tag";
                case TextNote _: return "text";
                case Dimension _: return "dim";
                case Wire _: return "wire";
                case CurveElement _: return "line";
                case FamilyInstance fi when fi.Category != null && (fi.Category.CategoryType == CategoryType.Annotation): return "note";
                case FamilyInstance _: return "symbol";
                default: return e.Category?.CategoryType == CategoryType.Annotation ? "note" : "model";
            }
        }

        public static string WhyHidden(Document doc, View v, Element e)
        {
            try
            {
                if (e.IsHidden(v)) return "element hidden in view";
                if (e.Category != null && v.GetCategoryHidden(e.Category.Id)) return "category hidden";
                if (doc.IsWorkshared && v.GetWorksetVisibility(e.WorksetId) == WorksetVisibility.Hidden) return "workset hidden";
                foreach (var fid in v.GetFilters())
                    if (!v.GetFilterVisibility(fid) && doc.GetElement(fid) is ParameterFilterElement pf && pf.GetElementFilter() is ElementFilter ef && ef.PassesFilter(doc, e.Id)) return "filter: " + pf.Name;
                var phase = v.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
                if (phase != null && phase != ElementId.InvalidElementId && e.CreatedPhaseId != ElementId.InvalidElementId && e.CreatedPhaseId != null)
                {
                    var status = e.GetPhaseStatus(phase);
                    if (status == ElementOnPhaseStatus.Future) return "phase (created later)";
                    if (status == ElementOnPhaseStatus.Demolished) return "phase (demolished)";
                }
                return "view range / crop / detail level";
            }
            catch (Exception) { return "unknown"; }
        }

        public static Dictionary<string, object> Audit(VoltaContext c)
        {
            var v = c.View();
            var exp = VoltaKit.Categories(c.L("expect"), c.Doc).ToList();
            var items = Collect(c.Doc, v, exp);
            var o = new VisualQc.Options { Scale = c.N("scale", v.Scale), PrintMode = c.B("print_mode", true), MinClearanceMm = c.N("minimum_clearance", 0) };
            var checks = c.L("checks"); if (checks.Count > 0) o.Checks = new HashSet<string>(checks);
            if (v.CropBoxActive) o.Crop = CropBox(v);
            List<string> exported = null;
            var texts = c.L("exported_texts");
            if (texts.Count > 0)
            {
                var set = new HashSet<string>(texts.Select(Norm));
                exported = items.Where(i => i.Visible && (i.Text == null || set.Contains(Norm(i.Text)))).Select(i => i.Id).ToList();
                foreach (var i in items.Where(i => i.Kind == "tag")) { var txt = TagText(c.Doc, i.Id); if (txt != null && !set.Contains(Norm(txt))) exported.Remove(i.Id); }
            }
            var r = VisualQc.Audit(items, o, exported);
            r["view"] = v.Name; r["view_id"] = Ids.ToLong(v.Id);
            if (exported == null) r["export_check"] = "pass exported_texts= (texts read from the exported PDF) to compare screen vs export";
            return r;
        }

        private static string Norm(string s) => (s ?? "").Trim().Replace("\r", " ").Replace("\n", " ").ToLowerInvariant();
        private static string TagText(Document d, string id) { try { return (d.GetElement(VoltaKit.ToId(id)) as IndependentTag)?.TagText; } catch (Exception) { return null; } }

        public static Box2 CropBox(View v)
        {
            var cb = v.CropBox; var t = cb.Transform;
            var pts = new[] { t.OfPoint(cb.Min), t.OfPoint(cb.Max), t.OfPoint(new XYZ(cb.Min.X, cb.Max.Y, cb.Min.Z)), t.OfPoint(new XYZ(cb.Max.X, cb.Min.Y, cb.Min.Z)) }.Select(p => VoltaKit.ViewPt(p, v)).ToList();
            return new Box2(pts.Min(p => p[0]), pts.Min(p => p[1]), pts.Max(p => p[0]), pts.Max(p => p[1]));
        }

        public static Dictionary<string, object> Resolve(VoltaContext c)
        {
            var v = c.View();
            var items = Collect(c.Doc, v, null);
            var clearance = c.N("minimum_clearance", 1.5);
            var r = VisualQc.Resolve(items, c.N("scale", v.Scale), clearance, c.B("preserve_model", true));
            if (!c.Apply) return r;
            var moves = ((List<object>)r["moves"]).Cast<Dictionary<string, object>>().ToList();
            long changed = 0;
            var (ok, log) = VoltaKit.Tx(c.Doc, "visual.resolve", () =>
            {
                foreach (var m in moves)
                {
                    var e = c.Doc.GetElement(VoltaKit.ToId((string)m["id"]));
                    var d = v.RightDirection * (double)m["dx_ft"] + v.UpDirection * (double)m["dy_ft"];
                    if (e is IndependentTag tag)
                    {
                        if ((bool)m["leader"] && !tag.HasLeader) tag.HasLeader = true;
                        tag.TagHeadPosition = tag.TagHeadPosition + d;
                    }
                    else ElementTransformUtils.MoveElement(c.Doc, e.Id, d);
                    changed++;
                }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, changed)) r[kv.Key] = kv.Value;
            return r;
        }

        // ------------------------------------------------------------------ snapshots and comparison

        private static string SnapDir => Path.Combine(VoltaPaths.Root, "snapshots");

        public static List<VisualQc.Snap> Snapshot(Document doc, View v)
        {
            var views = v is ViewSheet sh ? new[] { (View)sh }.Concat(sh.GetAllPlacedViews().Select(id => doc.GetElement(id) as View).Where(x => x != null)) : new[] { v };
            var res = new List<VisualQc.Snap>();
            foreach (var view in views)
                foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType())
                {
                    if (e is View) continue;
                    var b = VoltaKit.ViewBox(e, view); if (b == null) continue;
                    string text = e is TextNote tn ? tn.Text : e is IndependentTag tg ? SafeTagText(tg) : null;
                    var typeId = e.GetTypeId();
                    res.Add(new VisualQc.Snap { Key = e.UniqueId, Kind = VisualRevit.KindOf(e), Text = text, Box = b.Value, Hash = (typeId != null ? Ids.ToLong(typeId).ToString() : "") + "|" + text });
                }
            return res;
        }

        private static string SafeTagText(IndependentTag t) { try { return t.TagText; } catch (Exception) { return null; } }

        public static Dictionary<string, object> SaveSnapshot(VoltaContext c)
        {
            var v = c.S("sheet") != null ? c.View("sheet") : c.View();
            var name = c.S("name") ?? (v.Name + "_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
            var snap = Snapshot(c.Doc, v);
            Directory.CreateDirectory(SnapDir);
            var path = Path.Combine(SnapDir, Safe(c.DocKey) + "__" + Safe(name) + ".json");
            File.WriteAllText(path, Json.Write(new Dictionary<string, object>
            {
                ["view"] = Ids.ToLong(v.Id), ["name"] = name, ["utc"] = DateTime.UtcNow.ToString("o"),
                ["items"] = snap.Select(s => (object)new Dictionary<string, object> { ["k"] = s.Key, ["t"] = s.Kind, ["x"] = s.Text, ["b"] = s.Box.ToList(5), ["h"] = s.Hash }).ToList(),
            }));
            return new Dictionary<string, object> { ["snapshot"] = name, ["items"] = (long)snap.Count, ["view"] = v.Name };
        }

        private static List<VisualQc.Snap> LoadSnap(VoltaContext c, string name)
        {
            var path = Path.Combine(SnapDir, Safe(c.DocKey) + "__" + Safe(name) + ".json");
            if (!File.Exists(path)) throw new ArgumentException("snapshot not found: " + name + " (visual.snapshot name=" + name + " first)");
            var d = (Dictionary<string, object>)Json.Parse(File.ReadAllText(path));
            return ((List<object>)d["items"]).Cast<Dictionary<string, object>>().Select(x => new VisualQc.Snap { Key = (string)x["k"], Kind = x["t"] as string, Text = x["x"] as string, Box = Box2.FromObject(x["b"]), Hash = x["h"] as string }).ToList();
        }

        public static Dictionary<string, object> Compare(VoltaContext c)
        {
            var a = LoadSnap(c, c.S("a") ?? throw new ArgumentException("a=<snapshot> required"));
            var bName = c.S("b") ?? "now";
            var v = c.S("sheet") != null ? c.View("sheet") : c.View();
            var b = bName == "now" ? Snapshot(c.Doc, v) : LoadSnap(c, bName);
            var expected = c.A.ContainsKey("expected") ? c.Ids("expected").Select(id => c.Doc.GetElement(id)?.UniqueId).Where(x => x != null).ToList() : null;
            var r = VisualQc.Compare(a, b, c.N("tolerance", 0.01), expected);
            if (c.Apply && c.B("overlay", true) && !(v is ViewSheet))
            {
                ElementId dup = null;
                var (ok, log) = VoltaKit.Tx(c.Doc, "visual.compare overlay", () =>
                {
                    dup = v.Duplicate(ViewDuplicateOption.WithDetailing);
                    var nv = (View)c.Doc.GetElement(dup);
                    try { nv.Name = "VOLTA COMPARE - " + v.Name + " - " + DateTime.Now.ToString("yyyyMMdd HHmm"); } catch (Exception) { }
                    try { nv.ViewTemplateId = ElementId.InvalidElementId; } catch (Exception) { }
                    var byUid = new FilteredElementCollector(c.Doc, dup).WhereElementIsNotElementType().ToElements().GroupBy(e => e.UniqueId).ToDictionary(g => g.Key, g => g.First());
                    void Paint(IEnumerable<string> uids, string cls)
                    {
                        var rgb = VisualQc.OverlayColors[cls];
                        var ogs = new OverrideGraphicSettings().SetProjectionLineColor(new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]));
                        if (cls == "unchanged") ogs.SetHalftone(true);
                        foreach (var u in uids) if (byUid.TryGetValue(u, out var e)) nv.SetElementOverrides(e.Id, ogs);
                    }
                    Paint(((List<object>)r["added"]).Cast<string>(), "added");
                    Paint(((List<object>)r["moved"]).Cast<Dictionary<string, object>>().Select(x => (string)x["key"]), "moved");
                    Paint(((List<object>)r["changed"]).Cast<Dictionary<string, object>>().Select(x => (string)x["key"]), "changed");
                    var touched = new HashSet<string>(((List<object>)r["added"]).Cast<string>().Concat(((List<object>)r["moved"]).Cast<Dictionary<string, object>>().Select(x => (string)x["key"])).Concat(((List<object>)r["changed"]).Cast<Dictionary<string, object>>().Select(x => (string)x["key"])));
                    Paint(byUid.Keys.Where(k => !touched.Contains(k)), "unchanged");
                    // removed elements no longer exist: their outlines are drawn in red detail lines
                    var red = new OverrideGraphicSettings().SetProjectionLineColor(new Color(224, 27, 36));
                    var removed = new HashSet<string>(((List<object>)r["removed"]).Cast<string>());
                    foreach (var s in a.Where(x => removed.Contains(x.Key)))
                    {
                        var p = new[] { VoltaKit.FromViewPt(s.Box.MinX, s.Box.MinY, nv, 0), VoltaKit.FromViewPt(s.Box.MaxX, s.Box.MinY, nv, 0), VoltaKit.FromViewPt(s.Box.MaxX, s.Box.MaxY, nv, 0), VoltaKit.FromViewPt(s.Box.MinX, s.Box.MaxY, nv, 0) };
                        for (var i = 0; i < 4; i++)
                        {
                            var p0 = ProjectToView(p[i], nv); var p1 = ProjectToView(p[(i + 1) % 4], nv);
                            if (p0.DistanceTo(p1) < c.Doc.Application.ShortCurveTolerance) continue;
                            var dl = c.Doc.Create.NewDetailCurve(nv, Line.CreateBound(p0, p1));
                            nv.SetElementOverrides(dl.Id, red);
                        }
                    }
                });
                r["overlay_view"] = dup != null ? (object)Ids.ToLong(dup) : null;
                r["overlay_state"] = ok ? ExecState.Committed : ExecState.RolledBack;
            }
            return r;
        }

        private static XYZ ProjectToView(XYZ p, View v)
        {
            var o = v.Origin; var n = v.ViewDirection;
            return p - n * (p - o).DotProduct(n);
        }

        private static string Safe(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "x", @"[^\w\-.]+", "_");
    }
}
