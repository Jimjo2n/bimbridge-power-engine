// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Bimbridge.Engine.Volta;

namespace Bimbridge.Addin.Revit.Volta
{
    /// <summary>Scope §7 on the Revit side: sheet layout, dimensions to instance centres, host elevations, live legends.</summary>
    public static class DocsRevit
    {
        // ------------------------------------------------------------------ 7.1 sheet layout

        public static Dictionary<string, object> SheetLayout(VoltaContext c)
        {
            var sheet = c.View("sheet") as ViewSheet ?? throw new ArgumentException("sheet= must be a sheet");
            const double k = VoltaKit.MmPerFoot; // sheet feet → paper mm
            var o = sheet.Outline;
            var paper = new Box2(o.Min.U * k, o.Min.V * k, o.Max.U * k, o.Max.V * k);
            var blocked = new List<Box2>();
            var tb = new FilteredElementCollector(c.Doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).FirstElement();
            if (tb != null && c.B("preserve_titleblock", true))
            {
                var zone = c.S("titleblock_zone");
                if (zone != null) blocked.Add(Box2.FromObject(Bimbridge.Protocol.Json.Parse(zone)));
                else
                {
                    // the title strip: the right 18 % (or bottom 15 % on portrait sheets), unless titleblock_zone= says otherwise
                    var tbb = VoltaKit.Box(tb, sheet); var b = tbb.HasValue ? tbb.Value.Scale(k) : paper;
                    paper = b;
                    blocked.Add(b.W >= b.H ? new Box2(b.MaxX - b.W * c.N("titleblock_ratio", 0.18), b.MinY, b.MaxX, b.MaxY) : new Box2(b.MinX, b.MinY, b.MaxX, b.MinY + b.H * 0.15));
                }
            }
            var vps = new FilteredElementCollector(c.Doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>().ToList();
            var fixedIds = new HashSet<string>(c.L("keep"));
            var views = new List<SheetDocs.Vp>();
            var scales = c.L("scales").Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToList();
            foreach (var vp in vps)
            {
                var ol = vp.GetBoxOutline();
                var b = new Box2(ol.MinimumPoint.X * k, ol.MinimumPoint.Y * k, ol.MaximumPoint.X * k, ol.MaximumPoint.Y * k);
                if (fixedIds.Contains(VoltaKit.Id(vp)) || vp.Pinned) { blocked.Add(b); continue; }
                var view = (View)c.Doc.GetElement(vp.ViewId);
                views.Add(new SheetDocs.Vp { Id = VoltaKit.Id(vp), W = b.W, H = b.H, Scale = view.Scale, TitleW = Math.Min(b.W, view.Name.Length * 2.2), Scales = c.B("optimize", true) ? scales : null });
            }
            var r = SheetDocs.Layout(paper, c.N("margin", 10), blocked, views, c.N("gap", 6));
            if (!c.Apply) return r;
            long moved = 0;
            var (ok, log) = VoltaKit.Tx(c.Doc, "sheet.layout", () =>
            {
                foreach (Dictionary<string, object> p in (List<object>)r["placements"])
                {
                    var vp = (Viewport)c.Doc.GetElement(VoltaKit.ToId((string)p["id"]));
                    var view = (View)c.Doc.GetElement(vp.ViewId);
                    var sc = Convert.ToInt32(p["scale"], CultureInfo.InvariantCulture);
                    if (sc != view.Scale) { try { view.Scale = sc; } catch (Exception ex) { c.Warnings.Add(view.Name + ": scale controlled by template (" + ex.Message + ")"); } }
                    var ctr = (List<object>)p["center_mm"];
                    var target = new XYZ(Convert.ToDouble(ctr[0], CultureInfo.InvariantCulture) / k, Convert.ToDouble(ctr[1], CultureInfo.InvariantCulture) / k, 0);
                    // box centre includes the title; place so the outline lands where planned
                    var ol = vp.GetBoxOutline(); var cur = (ol.MinimumPoint + ol.MaximumPoint) / 2;
                    vp.SetBoxCenter(vp.GetBoxCenter() + (target - cur));
                    moved++;
                }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, moved)) r[kv.Key] = kv.Value;
            return r;
        }

        // ------------------------------------------------------------------ 7.2 automatic dimensions

        public static Dictionary<string, object> AutoDimension(VoltaContext c)
        {
            var v = c.View();
            var cats = VoltaKit.Categories(c.L("category").Count > 0 ? c.L("category") : new List<string> { "ElectricalFixtures" }, c.Doc).ToList();
            var els = new FilteredElementCollector(c.Doc, v.Id).WherePasses(new ElementMulticategoryFilter(cats)).WhereElementIsNotElementType().OfType<FamilyInstance>().ToList();
            if (c.A.ContainsKey("ids")) { var keep = new HashSet<long>(c.Ids().Select(Ids.ToLong)); els = els.Where(e => keep.Contains(Ids.ToLong(e.Id))).ToList(); }
            var mode = (c.S("mode") ?? "continuous").ToLowerInvariant();
            var baseline = (c.S("baseline") ?? "finished_wall").ToLowerInvariant();
            // group elements by host wall (or by row along X when unhosted)
            var groups = els.GroupBy(e => e.Host != null ? VoltaKit.Id(e.Host) : "row:" + Math.Round(((e.Location as LocationPoint)?.Point.Y ?? 0) * 2) / 2).ToList();
            var chains = new List<object>(); var plans = new List<(List<Reference> refs, Line line, string group)>();
            foreach (var g in groups)
            {
                var list = g.ToList();
                var host = list[0].Host as Wall;
                XYZ dir;
                if (host != null && host.Location is LocationCurve lc && lc.Curve is Line wl) dir = wl.Direction;
                else dir = XYZ.BasisX;
                var refs = new List<(string id, double pos, Reference r)>();
                foreach (var e in list)
                {
                    var pt = (e.Location as LocationPoint)?.Point; if (pt == null) continue;
                    var rr = e.GetReferences(Math.Abs(dir.DotProduct(e.HandOrientation)) > 0.7 ? FamilyInstanceReferenceType.CenterLeftRight : FamilyInstanceReferenceType.CenterFrontBack).FirstOrDefault();
                    if (rr == null) { c.Warnings.Add(VoltaKit.Id(e) + ": family has no centre reference plane"); continue; }
                    refs.Add((VoltaKit.Id(e), pt.DotProduct(dir), rr));
                }
                if (refs.Count == 0) continue;
                var bases = new List<(string id, double pos, Reference r)>();
                if (baseline == "grid")
                    foreach (var gr in new FilteredElementCollector(c.Doc, v.Id).OfClass(typeof(Grid)).Cast<Grid>())
                        if (gr.Curve is Line gl && Math.Abs(gl.Direction.DotProduct(dir)) < 0.1) bases.Add(("grid " + gr.Name, gl.Origin.DotProduct(dir), new Reference(gr)));
                if (baseline == "finished_wall" || baseline == "wall")
                    foreach (var w in new FilteredElementCollector(c.Doc, v.Id).OfClass(typeof(Wall)).Cast<Wall>())
                    {
                        if (!(w.Location is LocationCurve wc) || !(wc.Curve is Line wl2) || Math.Abs(wl2.Direction.DotProduct(dir)) > 0.1) continue;
                        foreach (var side in new[] { ShellLayerType.Interior, ShellLayerType.Exterior })
                            foreach (var fr in HostObjectUtils.GetSideFaces(w, side))
                                if (w.GetGeometryObjectFromReference(fr) is PlanarFace pf && Math.Abs(pf.FaceNormal.DotProduct(dir)) > 0.99) bases.Add(("wall " + VoltaKit.Id(w), pf.Origin.DotProduct(dir), fr));
                    }
                // the nearest reference on each side of the group, so the chain starts at the finished face or grid
                var lo = refs.Min(x => x.pos); var hi = refs.Max(x => x.pos);
                var keepBases = bases.Where(b => b.pos <= lo).OrderByDescending(b => b.pos).Take(1).Concat(bases.Where(b => b.pos >= hi).OrderBy(b => b.pos).Take(1)).ToList();
                var plan = SheetDocs.DimensionChains(refs.Select(x => (x.id, x.pos)).ToList(), keepBases.Select(x => (x.id, x.pos)).ToList(), mode, v.Scale);
                plan["group"] = g.Key; plan["elements"] = (long)refs.Count; plan["references"] = keepBases.Select(b => (object)b.id).ToList();
                chains.Add(plan);
                var all = keepBases.Select(b => b.r).Concat(refs.Select(x => x.r)).ToList();
                var p0 = (list[0].Location as LocationPoint).Point;
                var off = (host != null && host.Location is LocationCurve lc2 && lc2.Curve is Line wl3) ? wl3.Direction.CrossProduct(XYZ.BasisZ).Normalize() * (c.N("offset_mm", 8) * v.Scale / VoltaKit.MmPerFoot) : XYZ.BasisY * (c.N("offset_mm", 8) * v.Scale / VoltaKit.MmPerFoot);
                var ln = Line.CreateBound(p0 + off - dir * 1000, p0 + off + dir * 1000);
                plans.Add((all, ln, g.Key));
            }
            var r = new Dictionary<string, object> { ["chains"] = chains, ["groups"] = (long)chains.Count, ["mode"] = mode, ["baseline"] = baseline };
            if (!c.Apply) return r;
            long made = 0;
            var color = c.S("color");
            var (ok, log) = VoltaKit.Tx(c.Doc, "dimension.auto", () =>
            {
                DimensionType dt = null;
                if (color != null)
                {
                    var name = "VOLTA " + color.ToUpperInvariant();
                    dt = new FilteredElementCollector(c.Doc).OfClass(typeof(DimensionType)).Cast<DimensionType>().FirstOrDefault(x => x.Name == name);
                    if (dt == null)
                    {
                        var seed = new FilteredElementCollector(c.Doc).OfClass(typeof(DimensionType)).Cast<DimensionType>().FirstOrDefault(x => x.StyleType == DimensionStyleType.Linear);
                        if (seed != null)
                        {
                            dt = (DimensionType)seed.Duplicate(name);
                            var rgb = Standards.Rgb(color);
                            dt.get_Parameter(BuiltInParameter.LINE_COLOR)?.Set(rgb[0] + (rgb[1] << 8) + (rgb[2] << 16));
                        }
                    }
                }
                foreach (var (refs, line, group) in plans)
                {
                    if (mode == "baseline" || mode == "cumulative")
                    {
                        for (var i = 1; i < refs.Count; i++) { var ra = new ReferenceArray(); ra.Append(refs[0]); ra.Append(refs[i]); var d = c.Doc.Create.NewDimension(v, line, ra); if (dt != null) d.DimensionType = dt; made++; }
                    }
                    else if (mode == "independent")
                    {
                        for (var i = 1; i < refs.Count; i++) { var ra = new ReferenceArray(); ra.Append(refs[0]); ra.Append(refs[i]); var d = c.Doc.Create.NewDimension(v, line, ra); if (dt != null) d.DimensionType = dt; made++; }
                    }
                    else
                    {
                        var ra = new ReferenceArray(); foreach (var rf in refs) ra.Append(rf);
                        var d = c.Doc.Create.NewDimension(v, line, ra); if (dt != null) d.DimensionType = dt; made++;
                    }
                }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, made)) r[kv.Key] = kv.Value;
            r["next"] = "visual.audit view=" + v.Name + " checks=overlap to confirm the texts do not overlap at print scale";
            return r;
        }

        // ------------------------------------------------------------------ 7.3 elevations from hosting

        public static Dictionary<string, object> HostSections(VoltaContext c)
        {
            var ids = c.Ids();
            if (ids.Count == 0) throw new ArgumentException("ids= or $selection of hosted elements");
            var items = new List<SheetDocs.Hosted>(); var els = new Dictionary<string, FamilyInstance>();
            foreach (var id in ids)
            {
                if (!(c.Doc.GetElement(id) is FamilyInstance fi) || !(fi.Location is LocationPoint lp)) continue;
                var n = fi.FacingOrientation;
                if (fi.HostFace != null && fi.Host != null)
                    try { if (fi.Host.GetGeometryObjectFromReference(fi.HostFace) is PlanarFace pf) n = pf.FaceNormal; } catch (Exception) { }
                items.Add(new SheetDocs.Hosted { Id = VoltaKit.Id(fi), Host = fi.Host != null ? VoltaKit.Id(fi.Host) : "free", At = new[] { lp.Point.X, lp.Point.Y, lp.Point.Z }, Normal = new[] { n.X, n.Y, n.Z } });
                els[VoltaKit.Id(fi)] = fi;
            }
            var groups = SheetDocs.HostSections(items, c.N("margin", 1.5), c.N("depth", 3), c.N("height", 10));
            var r = new Dictionary<string, object> { ["sections"] = groups.Cast<object>().ToList(), ["count"] = (long)groups.Count };
            if (!c.Apply) return r;
            var made = new List<object>();
            var (ok, log) = VoltaKit.Tx(c.Doc, "section.generate", () =>
            {
                var vft = new FilteredElementCollector(c.Doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(x => x.ViewFamily == ViewFamily.Section);
                foreach (var g in groups)
                {
                    var members = ((List<object>)g["members"]).Cast<string>().Select(id => els[id]).ToList();
                    var nList = (List<object>)g["view_direction"]; var n = new XYZ(-Convert.ToDouble(nList[0], CultureInfo.InvariantCulture), -Convert.ToDouble(nList[1], CultureInfo.InvariantCulture), 0).Normalize();
                    var up = XYZ.BasisZ; var right = up.CrossProduct(n).Normalize();
                    var pts = members.Select(m => ((LocationPoint)m.Location).Point).ToList();
                    var along = pts.Select(p => p.DotProduct(right)).ToList(); var into = pts.Select(p => p.DotProduct(n)).ToList();
                    var levelZ = members.Select(m => (c.Doc.GetElement(m.LevelId) as Level)?.Elevation ?? 0).DefaultIfEmpty(0).Min();
                    var margin = c.N("margin", 1.5);
                    var mid = (along.Min() + along.Max()) / 2; var face = into.Max();
                    var origin = right * mid + n * (face + 1.0) + up * levelZ;
                    var t = Transform.Identity; t.Origin = origin; t.BasisX = right; t.BasisY = up; t.BasisZ = n;
                    var halfW = (along.Max() - along.Min()) / 2 + margin;
                    var box = new BoundingBoxXYZ { Transform = t, Min = new XYZ(-halfW, -0.5, -(1.0 + c.N("depth", 3))), Max = new XYZ(halfW, Math.Max(c.N("height", 10), pts.Max(p => p.Z) - levelZ + margin), 0) };
                    var sec = ViewSection.CreateSection(c.Doc, vft.Id, box);
                    try { sec.Name = Unique(c.Doc, (string)g["name_hint"]); } catch (Exception) { }
                    try { sec.Scale = (int)c.N("scale", 25); } catch (Exception) { }
                    var tags = 0;
                    if (c.B("tag", true))
                        foreach (var m in members)
                            try { IndependentTag.Create(c.Doc, sec.Id, new Reference(m), true, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, ((LocationPoint)m.Location).Point + up * 0.75); tags++; } catch (Exception) { }
                    made.Add(new Dictionary<string, object> { ["view"] = VoltaKit.Id(sec), ["name"] = sec.Name, ["members"] = (long)members.Count, ["tags"] = (long)tags });
                }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, made.Count)) r[kv.Key] = kv.Value;
            r["created"] = made;
            if (c.B("dimension", true)) r["next"] = "dimension.auto view=<each created view> baseline=finished_wall mode=continuous apply=true";
            r["linked_architecture"] = c.B("include_linked_architecture", true) ? "linked models are visible in sections by default; set the link's display in the view template if hidden" : "off";
            return r;
        }

        private static string Unique(Document doc, string name)
        {
            var names = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name), StringComparer.OrdinalIgnoreCase);
            if (!names.Contains(name)) return name;
            for (var i = 2; ; i++) if (!names.Contains(name + " (" + i + ")")) return name + " (" + i + ")";
        }

        // ------------------------------------------------------------------ 7.4 legends

        private static readonly string[] DefaultFields = { "Description", "Manufacturer", "Model", "Wattage", "Voltage", "Width", "Height", "Depth" };

        private static List<IDictionary<string, object>> UsedInstances(Document doc, View v, List<string> fields, out Dictionary<string, FamilyInstance> sample)
        {
            sample = new Dictionary<string, FamilyInstance>();
            var list = new List<IDictionary<string, object>>();
            foreach (var fi in new FilteredElementCollector(doc, v.Id).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
            {
                if (fi.Category == null || fi.Category.CategoryType != CategoryType.Model) continue;
                var d = new Dictionary<string, object> { ["family"] = fi.Symbol.FamilyName, ["type"] = fi.Symbol.Name, ["category"] = fi.Category.Name, ["type_id"] = VoltaKit.Id(fi.Symbol) };
                foreach (var f in fields)
                {
                    var p = fi.LookupParameter(f) ?? fi.Symbol.LookupParameter(f);
                    if (p == null) continue;
                    d[f] = p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
                }
                list.Add(d);
                var key = fi.Symbol.FamilyName + " : " + fi.Symbol.Name;
                if (!sample.ContainsKey(key)) sample[key] = fi;
            }
            return list;
        }

        public static Dictionary<string, object> Legend(VoltaContext c)
        {
            var src = c.View("source_view");
            var fields = c.L("fields"); if (fields.Count == 0) fields = DefaultFields.ToList();
            var inst = UsedInstances(c.Doc, src, fields, out var sample);
            var r = SheetDocs.Legend(inst, fields);
            r["source_view"] = src.Name;
            if (!c.Apply) return r;
            var name = c.S("name") ?? "LEGEND - " + src.Name;
            ViewDrafting dv = null; long drawn = 0;
            var (ok, log) = VoltaKit.Tx(c.Doc, "legend.generate", () =>
            {
                dv = new FilteredElementCollector(c.Doc).OfClass(typeof(ViewDrafting)).Cast<ViewDrafting>().FirstOrDefault(x => x.Name == name);
                if (dv != null)
                {
                    // update: the legend is rebuilt from the current representation of each family
                    var old = new FilteredElementCollector(c.Doc, dv.Id).WhereElementIsNotElementType().Where(e => !(e is View)).Select(e => e.Id).ToList();
                    if (old.Count > 0) c.Doc.Delete(old);
                }
                else
                {
                    var vft = new FilteredElementCollector(c.Doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().First(x => x.ViewFamily == ViewFamily.Drafting);
                    dv = ViewDrafting.Create(c.Doc, vft.Id); dv.Name = name;
                }
                dv.Scale = src.Scale;
                var paper = src.Scale / VoltaKit.MmPerFoot;       // 1 mm on paper in feet
                var rowH = c.N("row_mm", 14) * paper; var symW = c.N("symbol_mm", 18) * paper;
                var colW = fields.Select(f => c.N("column_mm", 38) * paper).ToList();
                var textType = new FilteredElementCollector(c.Doc).OfClass(typeof(TextNoteType)).FirstElementId();
                var y = 0.0;
                void Text(double x, double yy, string s) { if (!string.IsNullOrEmpty(s)) TextNote.Create(c.Doc, dv.Id, new XYZ(x, yy, 0), s, textType); }
                Text(0, y, "SYMBOL"); var hx = symW + 2 * paper; Text(hx, y, "TYPE"); hx += 50 * paper;
                foreach (var (f, w) in fields.Zip(colW, (a, b) => (a, b))) { Text(hx, y, f.ToUpperInvariant()); hx += w; }
                Text(hx, y, "QTY");
                y -= rowH;
                foreach (Dictionary<string, object> row in (List<object>)r["rows"])
                {
                    var key = (string)row["family_type"];
                    if (sample.TryGetValue(key, out var fi))
                    {
                        var segs = VoltaKit.ViewSegments(fi, src, 300);
                        if (segs.Count > 0)
                        {
                            var bx = Box2.Union(segs.Select(s => new Box2(s[0], s[1], s[2], s[3])));
                            var sc = Math.Min(1.0, Math.Min(symW / Math.Max(bx.W, 1e-6), rowH * 0.8 / Math.Max(bx.H, 1e-6)));
                            foreach (var s in segs)
                            {
                                var p0 = new XYZ((s[0] - bx.Cx) * sc + symW / 2, (s[1] - bx.Cy) * sc + y + rowH / 2, 0);
                                var p1 = new XYZ((s[2] - bx.Cx) * sc + symW / 2, (s[3] - bx.Cy) * sc + y + rowH / 2, 0);
                                if (p0.DistanceTo(p1) > c.Doc.Application.ShortCurveTolerance) { c.Doc.Create.NewDetailCurve(dv, Line.CreateBound(p0, p1)); drawn++; }
                            }
                        }
                    }
                    var x = symW + 2 * paper; Text(x, y + rowH / 2, key); x += 50 * paper;
                    foreach (var (f, w) in fields.Zip(colW, (a, b) => (a, b))) { Text(x, y + rowH / 2, row.TryGetValue(f, out var val) ? Convert.ToString(val, CultureInfo.InvariantCulture) : ""); x += w; }
                    Text(x, y + rowH / 2, Convert.ToString(row["count"], CultureInfo.InvariantCulture));
                    y -= rowH;
                }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, drawn)) r[kv.Key] = kv.Value;
            if (dv != null) { r["legend_view"] = VoltaKit.Id(dv); r["legend_name"] = name; }
            r["update"] = "run legend.generate again after changing a family: the legend view is rebuilt from the current symbols";
            return r;
        }

        public static Dictionary<string, object> LegendCheck(VoltaContext c)
        {
            var src = c.View("source_view");
            var leg = c.View("legend_view");
            var plan = UsedInstances(c.Doc, src, new List<string>(), out _).Select(d => (string)d["family"] + " : " + (string)d["type"]).Distinct().ToList();
            var texts = new FilteredElementCollector(c.Doc, leg.Id).OfClass(typeof(TextNote)).Cast<TextNote>().Select(t => t.Text.Trim()).ToList();
            var comps = new FilteredElementCollector(c.Doc, leg.Id).WhereElementIsNotElementType().Where(e => e.Category != null && e.Category.Id.Equals(new ElementId(BuiltInCategory.OST_LegendComponents)))
                .Select(e => c.Doc.GetElement(e.get_Parameter(BuiltInParameter.LEGEND_COMPONENT)?.AsElementId() ?? ElementId.InvalidElementId) as FamilySymbol).Where(s => s != null).Select(s => s.FamilyName + " : " + s.Name);
            var legendTypes = texts.Where(t => t.Contains(" : ")).Concat(comps).Distinct().ToList();
            return SheetDocs.LegendCheck(plan, legendTypes);
        }
    }
}
