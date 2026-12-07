// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Structure;
using Bimbridge.Engine;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit.Writes
{
    /// <summary>
    /// 1.0: planning of the project-management operations. Offline validation lives in Engine.ProjectOps; here names, views,
    /// categories and parameters are resolved against the model. Purge and color by parameter reuse the delete and
    /// view_override entries, so they are applied and verified by the same code.
    /// </summary>
    internal static partial class PlanBuilder
    {
        private static void AddNew(Collector c, string show, Dictionary<string, object> t) =>
            c.Add(new PlanEntry { Id = 0, Key = "new", Before = "", After = show, Show = show, Target = t });

        private static List<ElementId> Cats(BuildContext ctx, OpSpec op) =>
            Arg.GetStringList(op.Args, "cats").Select(n => WriteKit.CategoryByName(ctx.Doc, n)?.Id ?? throw new QueryException(op.Kind + ": unknown category '" + n + "'")).ToList();

        private static void WorksetCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            if (!ctx.Doc.IsWorkshared) throw new QueryException("workset_create: the model is not workshared (doc action=enable_worksharing first)");
            var name = Arg.GetString(op.Args, "name").Trim();
            var taken = !WorksetTable.IsWorksetNameUnique(ctx.Doc, name);
            if (taken || !ctx.NewNames.Add("workset:" + name)) throw new QueryException("workset_create: workset already exists: '" + name + "'");
            AddNew(c, "workset " + name, new Dictionary<string, object> { ["name"] = name });
        }

        private static void ViewTemplateCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var r = KeyRef(op, "view");
            if (r > 0) throw new QueryException("view_template_create: create the template from a view that already exists");
            var v = ctx.Model.FindView(op.Args["view"], op.Kind, allowSheet: false);
            if (!v.IsTemplate && !CanTemplate(v)) throw new QueryException("view_template_create: a " + v.ViewType + " view cannot become a template");
            var name = Arg.GetString(op.Args, "name")?.Trim();
            if (name != null && (ctx.Model.Views.Any(x => x.IsTemplate && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) || !ctx.NewNames.Add("template:" + name)))
                throw new QueryException("view_template_create: template already exists: '" + name + "'");
            var t = new Dictionary<string, object> { ["view"] = Ids.ToLong(v.Id) };
            if (name != null) t["name"] = name;
            AddNew(c, "view template " + (name ?? "(automatic name)") + " from " + v.Name, t);
        }

        private static bool CanTemplate(View v)
        {
            try { return v.IsViewValidForTemplateCreation(); } catch (Exception) { return false; }
        }

        private static void ViewFilterCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var a = op.Args;
            var name = Arg.GetString(a, "name").Trim();
            var exists = new FilteredElementCollector(ctx.Doc).OfClass(typeof(ParameterFilterElement)).Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
            if (exists || !ctx.NewNames.Add("filter:" + name)) throw new QueryException("view_filter_create: filter already exists: '" + name + "'");
            var cats = Cats(ctx, op);
            var param = FilterParam(ctx.Doc, cats, Arg.GetString(a, "param"));
            var t = new Dictionary<string, object>
            {
                ["name"] = name, ["cats"] = cats.Select(x => (object)Ids.ToLong(x)).ToList(), ["param"] = Ids.ToLong(param), ["rule"] = ProjectOps.Rule(a),
            };
            if (a.TryGetValue("value", out var val)) t["value"] = val;
            var views = new List<object>();
            foreach (var vs in Arg.GetStringList(a, "views"))
            {
                var v = ctx.Model.Views.FirstOrDefault(x => x.IsTemplate && string.Equals(x.Name, vs, StringComparison.OrdinalIgnoreCase)) ?? ctx.Model.FindView(vs, op.Kind, allowSheet: false);
                if (!v.AreGraphicsOverridesAllowed()) throw new QueryException("view_filter_create: " + v.Name + " does not accept filters");
                views.Add(Ids.ToLong(v.Id));
            }
            if (views.Count > 0) t["views"] = views;
            var color = Arg.GetString(a, "color");
            if (color != null) t["color"] = "#" + color.Trim().TrimStart('#').ToUpperInvariant();
            if (a.ContainsKey("hide")) t["hide"] = Arg.GetBool(a, "hide") ?? true;
            AddNew(c, "filter " + name + ": " + Arg.GetString(a, "param") + " " + t["rule"] + (t.ContainsKey("value") ? " " + Convert.ToString(t["value"], CultureInfo.InvariantCulture) : "") +
                      (views.Count > 0 ? " on " + views.Count + " view(s)" : ""), t);
        }

        /// <summary>Filterable parameter common to the categories, by its visible name.</summary>
        internal static ElementId FilterParam(Document doc, ICollection<ElementId> cats, string name)
        {
            var ids = ParameterFilterUtilities.GetFilterableParametersInCommon(doc, cats);
            var names = new List<string>();
            foreach (var id in ids)
            {
                var n = ParamName(doc, id);
                if (string.Equals(n, (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) return id;
                if (n != null) names.Add(n);
            }
            throw new QueryException("view_filter_create: '" + name + "' is not filterable for those categories. Some valid ones: " + string.Join(", ", names.OrderBy(x => x).Take(25)));
        }

        internal static string ParamName(Document doc, ElementId id)
        {
            var v = Ids.ToLong(id);
            if (v < 0)
            {
                try { return LabelUtils.GetLabelFor((BuiltInParameter)(int)v); } catch (Exception) { return null; }
            }
            return (doc.GetElement(id) as ParameterElement)?.Name;
        }

        private static void RevisionCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var t = new Dictionary<string, object> { ["description"] = Arg.GetString(op.Args, "description").Trim() };
            foreach (var k in new[] { "date", "issued_by", "issued_to" })
                if (Arg.GetString(op.Args, k) is string v) t[k] = v;
            AddNew(c, "revision \"" + t["description"] + "\"" + (t.ContainsKey("date") ? " " + t["date"] : ""), t);
        }

        private static void PurgeOp(BuildContext ctx, OpSpec op, Collector c)
        {
#if REVIT2024_OR_GREATER
            var unused = ctx.Doc.GetUnusedElements(new HashSet<ElementId>());
            var cats = Arg.GetStringList(op.Args, "cats").Count > 0 ? new HashSet<ElementId>(Cats(ctx, op)) : null;
            var ids = unused.Where(id => cats == null || (ctx.Doc.GetElement(id)?.Category is Category cat && cats.Contains(cat.Id))).Select(Ids.ToLong).ToList();
            if (ids.Count == 0) { c.Note("purge: nothing unused" + (cats != null ? " in those categories" : "")); return; }
            Delete(ctx, op, ids, c);
            c.Note("purge: like Revit's Purge Unused, one pass; run it again to remove what this pass leaves unused");
#else
            throw new QueryException("purge: needs Revit 2024 or later (Document.GetUnusedElements)");
#endif
        }

        private static void ColorByParamOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var view = ctx.Model.FindView(op.Args["view"], op.Kind, allowSheet: false);
            var cats = Cats(ctx, op);
            var pname = Arg.GetString(op.Args, "param");
            var byValue = new Dictionary<string, List<long>>(StringComparer.Ordinal);
            foreach (var e in new FilteredElementCollector(ctx.Doc, view.Id).WherePasses(new ElementMulticategoryFilter(cats)).WhereElementIsNotElementType())
            {
                var p = e.LookupParameter(pname) ?? ctx.Doc.GetElement(e.GetTypeId())?.LookupParameter(pname);
                var v = p == null ? "(no parameter)" : (p.AsValueString() ?? p.AsString() ?? "");
                if (v.Length == 0) v = "(empty)";
                if (!byValue.TryGetValue(v, out var l)) byValue[v] = l = new List<long>();
                l.Add(Ids.ToLong(e.Id));
            }
            if (byValue.Count == 0) throw new QueryException("color_by_param: no element of those categories is visible in " + view.Name);
            var colors = ProjectOps.AssignColors(byValue.Keys, ProjectOps.Palette(op.Args));
            foreach (var kv in byValue.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var sub = new OpSpec { Kind = "view_override", Index = op.Index };
                sub.Args["view"] = Ids.ToLong(view.Id);
                sub.Args["color"] = colors[kv.Key];
                ViewOverride(ctx, sub, kv.Value, c);
            }
            c.Note("color_by_param: " + string.Join("; ", colors.OrderBy(k => k.Key, StringComparer.Ordinal).Take(40).Select(k => k.Key + " = " + k.Value + " (" + byValue[k.Key].Count + ")")));
        }

        private static void SharedParamBindOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var name = Arg.GetString(op.Args, "name").Trim();
            var cats = Cats(ctx, op);
            if (cats.Any(id => !(Category.GetCategory(ctx.Doc, id)?.AllowsBoundParameters ?? false)))
                throw new QueryException("shared_param_bind: some category does not accept parameters");
            var instance = Arg.GetBool(op.Args, "instance") ?? true;
            var it = ctx.Doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext())
                if (string.Equals(it.Key.Name, name, StringComparison.OrdinalIgnoreCase))
                    throw new QueryException("shared_param_bind: the project already has a parameter named '" + name + "'");
            var t = new Dictionary<string, object>
            {
                ["name"] = name, ["dt"] = Arg.GetString(op.Args, "data_type").Trim().ToLowerInvariant(), ["cats"] = cats.Select(x => (object)Ids.ToLong(x)).ToList(),
                ["instance"] = instance, ["group"] = Arg.GetString(op.Args, "group")?.Trim() ?? "BIMBRIDGE",
            };
            AddNew(c, (instance ? "instance" : "type") + " shared parameter " + name + " (" + t["dt"] + ") on " + cats.Count + " categor" + (cats.Count == 1 ? "y" : "ies"), t);
        }

        private static void SheetDuplicateOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
#if REVIT2023_OR_GREATER
            var mode = (Arg.GetString(op.Args, "views") ?? "none").Trim().ToLowerInvariant();
            var taken = new HashSet<string>(ctx.Model.Sheets.Select(s => s.SheetNumber), StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids.Distinct())
            {
                if (!(ctx.Doc.GetElement(Ids.ToId(id)) is ViewSheet sh)) { c.Skip("is not a sheet", id); continue; }
                var number = ProjectOps.NextSheetNumber(sh.SheetNumber, Arg.GetString(op.Args, "suffix"), taken);
                taken.Add(number);
                AddNew(c, "sheet " + number + " - " + sh.Name + " (copy of " + sh.SheetNumber + (mode == "none" ? "" : ", views " + mode) + ")",
                    new Dictionary<string, object> { ["src"] = id, ["mode"] = mode, ["number"] = number });
            }
#else
            throw new QueryException("sheet_duplicate: needs Revit 2023 or later (ViewSheet.Duplicate)");
#endif
        }

        private static void ViewportAlignOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var reference = ctx.Model.FindSheet(op.Args["reference"], op.Kind);
            var refVp = SingleViewport(ctx.Doc, reference) ?? throw new QueryException("viewport_align: the reference sheet must have exactly one viewport");
            var center = refVp.GetBoxCenter();
            foreach (var id in ids.Distinct())
            {
                if (!(ctx.Doc.GetElement(Ids.ToId(id)) is ViewSheet sh)) { c.Skip("is not a sheet", id); continue; }
                if (sh.Id == reference.Id) continue;
                var vp = SingleViewport(ctx.Doc, sh);
                if (vp == null) { c.Skip("does not have exactly one viewport", id); continue; }
                c.Add(new PlanEntry { Id = Ids.ToLong(vp.Id), Key = "vp_center", Before = WriteKit.Xyz(vp.GetBoxCenter()), After = WriteKit.Xyz(center), Target = WriteKit.List(center) });
            }
        }

        internal static Viewport SingleViewport(Document doc, ViewSheet sh)
        {
            var vps = sh.GetAllViewports();
            return vps.Count == 1 ? doc.GetElement(vps.First()) as Viewport : null;
        }

        private static void StructuralCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var kind = Arg.GetString(op.Args, "kind").Trim().ToLowerInvariant();
            var cat = kind == "beam" || kind == "brace" ? BuiltInCategory.OST_StructuralFraming : kind == "column" ? BuiltInCategory.OST_StructuralColumns : BuiltInCategory.OST_StructuralFoundation;
            var sym = (FamilySymbol)ctx.Model.FindType(Arg.GetString(op.Args, "type"), op.Kind, x => x is FamilySymbol fs && fs.Category != null && Ids.ToLong(fs.Category.Id) == (long)cat, kind + " family types");
            var lvl = ctx.Model.FindLevel(Arg.GetString(op.Args, "level"), op.Kind);
            Level top = null;
            if (op.Args.ContainsKey("top_level"))
            {
                top = ctx.Model.FindLevel(Arg.GetString(op.Args, "top_level"), op.Kind + " top_level");
                if (top.Elevation <= lvl.Elevation) throw new QueryException("structural_create: top_level must be above " + lvl.Name);
            }
            var pts = OpCatalog.Points(op.Args["points"], op.Kind + " points", 1, ModelOps.MaxLoopVertices, true);
            var linear = kind == "beam" || kind == "brace";
            foreach (var p in linear ? new List<List<double[]>> { pts } : pts.Select(x => new List<double[]> { x }).ToList())
            {
                var t = new Dictionary<string, object> { ["kind"] = kind, ["sym"] = Ids.ToLong(sym.Id), ["level"] = Ids.ToLong(lvl.Id), ["pts"] = Pts(p.Select(x => x.Length == 3 ? x : new[] { x[0], x[1], lvl.Elevation })) };
                if (top != null) t["top_level"] = Ids.ToLong(top.Id);
                AddNew(c, kind + " " + sym.FamilyName + ": " + sym.Name + " at " + string.Join(" → ", p.Select(Draw2D.From)), t);
            }
        }

        private static void RailingCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var lvl = ctx.Model.FindLevel(Arg.GetString(op.Args, "level"), op.Kind);
            var tn = Arg.GetString(op.Args, "type");
            var rt = tn != null ? ctx.Model.FindType(tn, op.Kind, x => x is RailingType, "railing types").Id : ctx.Doc.GetDefaultElementTypeId(ElementTypeGroup.RailingsTypeForStairs);
            if (rt == null || rt == ElementId.InvalidElementId) throw new QueryException("railing_create: specify type (the model has no default railing type)");
            var p = OpCatalog.Points(op.Args["points"], op.Kind + " points", 2, ModelOps.MaxWallSegments + 1, false);
            AddNew(c, "railing " + ctx.Doc.GetElement(rt).Name + " on " + lvl.Name + " (" + (p.Count - 1) + " segments)",
                new Dictionary<string, object> { ["rtype"] = Ids.ToLong(rt), ["level"] = Ids.ToLong(lvl.Id), ["pts"] = Pts(p) });
        }

        private static void RoofCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var lvl = ctx.Model.FindLevel(Arg.GetString(op.Args, "level"), op.Kind);
            var tn = Arg.GetString(op.Args, "type");
            var rt = tn != null ? ctx.Model.FindType(tn, op.Kind, x => x is RoofType, "roof types").Id : DefaultType(ctx, ElementTypeGroup.RoofType, op.Kind);
            var t = new Dictionary<string, object> { ["rtype"] = Ids.ToLong(rt), ["level"] = Ids.ToLong(lvl.Id), ["pts"] = Pts(OpCatalog.Points(op.Args["points"], op.Kind + " points", 3, ModelOps.MaxLoopVertices, false)) };
            var slope = OpCatalog.Number(op.Args, "slope", op.Kind);
            if (slope > 0) t["slope"] = slope.Value;
            AddNew(c, "roof " + ctx.Doc.GetElement(rt).Name + " on " + lvl.Name + (slope > 0 ? " slope " + slope : " flat"), t);
        }

        private static void CableTrayCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var lvl = ctx.Model.FindLevel(Arg.GetString(op.Args, "level"), op.Kind);
            var tn = Arg.GetString(op.Args, "type");
            ElementType ct;
            if (tn != null) ct = ctx.Model.FindType(tn, op.Kind, x => x is CableTrayType, "cable tray types");
            else
            {
                var pool = ctx.Model.Types.Where(x => x is CableTrayType).ToList();
                if (pool.Count != 1) throw new QueryException("cable_tray_create: there are " + pool.Count + " cable tray types; specify type (" + string.Join(" | ", pool.Take(6).Select(x => x.FamilyName + ": " + x.Name)) + ")");
                ct = pool[0];
            }
            var a = OpCatalog.Point(op.Args["start"], op.Kind + " start", true);
            var b = OpCatalog.Point(op.Args["end"], op.Kind + " end", true);
            var t = new Dictionary<string, object> { ["a"] = WriteKit.List(a), ["b"] = WriteKit.List(b), ["level"] = Ids.ToLong(lvl.Id), ["ctype"] = Ids.ToLong(ct.Id) };
            foreach (var k in new[] { "width", "height" }) if (OpCatalog.Length(op.Args, k, op.Kind) is double v) t[k] = v;
            AddNew(c, "cable tray " + ct.Name + " from " + Draw2D.From(a) + " to " + Draw2D.From(b), t);
        }

        internal static Connector FindConnector(Document doc, long id, int index)
        {
            var e = doc.GetElement(Ids.ToId(id));
            var cm = (e as MEPCurve)?.ConnectorManager ?? (e as FamilyInstance)?.MEPModel?.ConnectorManager;
            if (cm == null) return null;
            foreach (Connector x in cm.Connectors) if (x.Id == index) return x;
            return null;
        }

        private static void MepConnectOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var ends = new[] { "a", "b" }.Select(k =>
            {
                var (id, idx) = ProjectOps.Terminal(op.Args, k, op.Kind);
                var cn = FindConnector(ctx.Doc, id, idx) ?? throw new QueryException("mep_connect: " + id + " has no connector " + idx);
                if (cn.IsConnected) throw new QueryException("mep_connect: connector " + idx + " of " + id + " is already connected");
                return (id, idx, cn);
            }).ToList();
            if (op.Args.ContainsKey("c"))
            {
                var (cid, cidx) = ProjectOps.Terminal(op.Args, "c", op.Kind);
                var cc = FindConnector(ctx.Doc, cid, cidx) ?? throw new QueryException("mep_connect: " + cid + " has no connector " + cidx);
                if (cc.IsConnected) throw new QueryException("mep_connect: connector " + cidx + " of " + cid + " is already connected");
                AddNew(c, "tee between " + ends[0].id + ", " + ends[1].id + " and " + cid, new Dictionary<string, object>
                {
                    ["a"] = ends[0].id, ["ac"] = (long)ends[0].idx, ["b"] = ends[1].id, ["bc"] = (long)ends[1].idx, ["c"] = cid, ["cc"] = (long)cidx, ["tee"] = true,
                });
                return;
            }
            if (ends[0].id == ends[1].id) throw new QueryException("mep_connect: a and b are the same element");
            if (ends[0].cn.Domain != ends[1].cn.Domain) throw new QueryException("mep_connect: the connectors belong to different domains (" + ends[0].cn.Domain + " / " + ends[1].cn.Domain + ")");
            var elbow = ctx.Doc.GetElement(Ids.ToId(ends[0].id)) is MEPCurve && ctx.Doc.GetElement(Ids.ToId(ends[1].id)) is MEPCurve;
            AddNew(c, (elbow ? "elbow between " : "connect ") + ends[0].id + ":" + ends[0].idx + " and " + ends[1].id + ":" + ends[1].idx,
                new Dictionary<string, object> { ["a"] = ends[0].id, ["ac"] = (long)ends[0].idx, ["b"] = ends[1].id, ["bc"] = (long)ends[1].idx, ["elbow"] = elbow });
        }

        private static void CopyFromDocOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var handle = Arg.GetString(op.Args, "source").Trim();
            var src = SourceDoc(ctx.Doc, handle) ?? throw new QueryException("copy_from_doc: source '" + handle + "' is not an open document (see docs)");
            if (src.Equals(ctx.Doc)) throw new QueryException("copy_from_doc: source is this same document; use copy");
            var missing = ids.Where(id => src.GetElement(Ids.ToId(id)) == null).ToList();
            if (missing.Count > 0) throw new QueryException("copy_from_doc: do not exist in " + src.Title + ": " + string.Join(", ", missing.Take(10)));
            var t = new Dictionary<string, object> { ["source"] = handle, ["ids"] = ids.Select(x => (object)x).ToList() };
            if (op.Args.ContainsKey("offset")) t["offset"] = WriteKit.List(OpCatalog.Point(op.Args["offset"], op.Kind + " offset", true).Concat(new[] { 0.0 }).Take(3).ToArray());
            AddNew(c, "copy " + ids.Count + " element(s) from " + src.Title, t);
        }

        internal static Document SourceDoc(Document current, string handle)
        {
            foreach (Document d in current.Application.Documents)
                if (string.Equals(DocRegistry.Instance.IdOf(d), handle, StringComparison.OrdinalIgnoreCase)) return d;
            return null;
        }

        // ---------------- 1.0 block 2 ----------------

        private static void NamedNew(BuildContext ctx, OpSpec op, Collector c, string kind, bool taken, Dictionary<string, object> t, string show)
        {
            var name = WriteKit.S(t, "name");
            if (taken || !ctx.NewNames.Add(kind + ":" + name)) throw new QueryException(op.Kind + ": '" + name + "' already exists");
            AddNew(c, show, t);
        }

        private static Dictionary<string, object> WithColor(OpSpec op, Dictionary<string, object> t)
        {
            if (Arg.GetString(op.Args, "color") is string col) t["color"] = "#" + col.Trim().TrimStart('#').ToUpperInvariant();
            foreach (var k in new[] { "transparency", "weight" })
                if (OpCatalog.Number(op.Args, k, op.Kind) is double v) t[k] = (long)Math.Round(v);
            return t;
        }

        private static void MaterialCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var name = Arg.GetString(op.Args, "name").Trim();
            var taken = new FilteredElementCollector(ctx.Doc).OfClass(typeof(Material)).Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            NamedNew(ctx, op, c, "material", taken, WithColor(op, new Dictionary<string, object> { ["name"] = name }), "material " + name);
        }

        private static void TypeDuplicateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var src = ctx.Model.FindType(Arg.GetString(op.Args, "type"), op.Kind);
            var name = Arg.GetString(op.Args, "name").Trim();
            var taken = ctx.Model.Types.Any(x => x.GetType() == src.GetType() && x.FamilyName == src.FamilyName && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            NamedNew(ctx, op, c, "type:" + src.FamilyName, taken, new Dictionary<string, object> { ["src"] = Ids.ToLong(src.Id), ["name"] = name }, "type " + src.FamilyName + ": " + name + " (copy of " + src.Name + ")");
        }

        private static void AssemblyCreateOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var first = ids.Select(i => ctx.Doc.GetElement(Ids.ToId(i))).FirstOrDefault(e => e?.Category != null) ?? throw new QueryException("assembly_create: no valid element in ids");
            var t = new Dictionary<string, object> { ["ids"] = ids.Select(x => (object)x).ToList(), ["cat"] = Ids.ToLong(first.Category.Id) };
            if (Arg.GetString(op.Args, "name") is string n) t["name"] = n.Trim();
            AddNew(c, "assembly " + (WriteKit.S(t, "name") ?? "(automatic name)") + " of " + ids.Count + " element(s)", t);
        }

        private static void PartsCreateOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var ok = ids.Where(i => PartUtils.AreElementsValidForCreateParts(ctx.Doc, new List<ElementId> { Ids.ToId(i) })).ToList();
            foreach (var bad in ids.Except(ok)) c.Skip("cannot be divided into parts", bad);
            if (ok.Count > 0) AddNew(c, "parts of " + ok.Count + " element(s)", new Dictionary<string, object> { ["ids"] = ok.Select(x => (object)x).ToList() });
        }

        private static void CurtainGridAddOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var u = Arg.GetString(op.Args, "direction").Trim().ToLowerInvariant() == "u";
            var offs = ((List<object>)op.Args["offsets"]).Select(x => { Lengths.TryFeet(x, out var f, out _); return (object)f; }).ToList();
            foreach (var id in ids.Distinct())
            {
                if (!(ctx.Doc.GetElement(Ids.ToId(id)) is Wall w) || w.CurtainGrid == null) { c.Skip("is not a curtain wall", id); continue; }
                AddNew(c, offs.Count + " " + (u ? "horizontal" : "vertical") + " grid line(s) on curtain wall " + id, new Dictionary<string, object> { ["wall"] = id, ["u"] = u, ["offs"] = offs });
            }
        }

        private static void WallSweepCreateOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var reveal = (Arg.GetString(op.Args, "kind") ?? "sweep").Trim().ToLowerInvariant() == "reveal";
            var st = ctx.Model.FindType(Arg.GetString(op.Args, "type"), op.Kind, x => x.Category != null && Ids.ToLong(x.Category.Id) == (long)(reveal ? BuiltInCategory.OST_Reveals : BuiltInCategory.OST_Cornices), reveal ? "reveal types" : "wall sweep types");
            foreach (var id in ids.Distinct())
            {
                if (!(ctx.Doc.GetElement(Ids.ToId(id)) is Wall)) { c.Skip("is not a wall", id); continue; }
                AddNew(c, (reveal ? "reveal " : "sweep ") + st.Name + " on wall " + id, new Dictionary<string, object>
                {
                    ["wall"] = id, ["stype"] = Ids.ToLong(st.Id), ["reveal"] = reveal, ["vertical"] = Arg.GetBool(op.Args, "vertical") == true, ["offset"] = OpCatalog.Length(op.Args, "offset", op.Kind) ?? 0.0,
                });
            }
        }

        private static void FloorFromRoomOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var ft = ctx.Model.FindType(Arg.GetString(op.Args, "type"), op.Kind, x => x is FloorType, "floor types");
            foreach (var id in ids.Distinct())
            {
                if (!(ctx.Doc.GetElement(Ids.ToId(id)) is Room r) || r.Area <= 0) { c.Skip("is not a placed, bounded room", id); continue; }
                AddNew(c, "floor " + ft.Name + " in room " + r.Number + " " + r.Name, new Dictionary<string, object>
                {
                    ["room"] = id, ["stype"] = Ids.ToLong(ft.Id), ["level"] = Ids.ToLong(r.LevelId), ["offset"] = OpCatalog.Length(op.Args, "offset", op.Kind) ?? 0.0,
                });
            }
        }

        private static void ToposolidCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
#if REVIT2024_OR_GREATER
            var lvl = ctx.Model.FindLevel(Arg.GetString(op.Args, "level"), op.Kind);
            var tn = Arg.GetString(op.Args, "type");
            var tt = tn != null ? ctx.Model.FindType(tn, op.Kind, x => x is ToposolidType, "toposolid types").Id
                : ctx.Model.Types.FirstOrDefault(x => x is ToposolidType)?.Id ?? throw new QueryException("toposolid_create: the model has no toposolid type");
            var pts = OpCatalog.Points(op.Args["points"], op.Kind + " points", 3, 10000, true);
            AddNew(c, "toposolid of " + pts.Count + " points on " + lvl.Name, new Dictionary<string, object> { ["ttype"] = Ids.ToLong(tt), ["level"] = Ids.ToLong(lvl.Id), ["pts"] = Pts(pts) });
#else
            throw new QueryException("toposolid_create: needs Revit 2024 or later");
#endif
        }

        private static void TextReplaceOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var find = Arg.GetString(op.Args, "find");
            var repl = Arg.GetString(op.Args, "replace") ?? "";
            var cmp = Arg.GetBool(op.Args, "case") == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var views = Arg.GetStringList(op.Args, "views").Select(v => ctx.Model.FindView(v, op.Kind).Id).ToList();
            IEnumerable<Element> notes = views.Count == 0 ? new FilteredElementCollector(ctx.Doc).OfClass(typeof(TextNote))
                : views.SelectMany(v => new FilteredElementCollector(ctx.Doc, v).OfClass(typeof(TextNote)).ToElements());
            foreach (TextNote n in notes.Cast<TextNote>().GroupBy(x => x.Id).Select(g => g.First()))
            {
                var before = n.Text;
                var after = ProjectOps.ReplaceAll(before, find, repl, cmp);
                if (after == before) continue;
                c.Add(new PlanEntry { Id = Ids.ToLong(n.Id), Key = "text", Before = before, After = after, Target = after });
            }
            if (c.Added == 0) c.Note("text_replace: no text note contains '" + find + "'");
        }

        private static void SheetLayoutOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var sheet = ctx.Model.FindSheet(op.Args["sheet"], op.Kind);
            var tb = new FilteredElementCollector(ctx.Doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).FirstElement()?.get_BoundingBox(sheet)
                     ?? throw new QueryException("sheet_layout: the sheet has no titleblock to lay out inside");
            var views = Arg.GetStringList(op.Args, "views").Select(v => ctx.Model.FindView(v, op.Kind, allowSheet: false)).ToList();
            var sizes = views.Select(v => { var o = v.Outline; return new[] { o.Max.U - o.Min.U, o.Max.V - o.Min.V }; }).ToList();
            var gap = (OpCatalog.Number(op.Args, "gap", op.Kind) ?? 0.5) / 12.0;
            var centers = ProjectOps.Pack(sizes, tb.Min.X, tb.Min.Y, tb.Max.X, tb.Max.Y, gap);
            for (var i = 0; i < views.Count; i++)
            {
                if (centers[i] == null) throw new QueryException("sheet_layout: " + views[i].Name + " does not fit on " + sheet.SheetNumber + " after the previous views");
                var sub = new OpSpec { Kind = "sheet_place", Index = op.Index };
                sub.Args["sheet"] = Ids.ToLong(sheet.Id);
                sub.Args["view"] = Ids.ToLong(views[i].Id);
                sub.Args["point"] = new List<object> { centers[i][0], centers[i][1] };
                if (op.Args.ContainsKey("viewport_type")) sub.Args["viewport_type"] = op.Args["viewport_type"];
                SheetPlace(ctx, sub, c);
            }
        }

        private static void UnitsSetOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var (spec, unit) = ProjectOps.UnitKey(Arg.GetString(op.Args, "spec"), Arg.GetString(op.Args, "unit"));
            var t = new Dictionary<string, object> { ["spec"] = spec, ["unit"] = unit };
            if (OpCatalog.Number(op.Args, "accuracy", op.Kind) is double a) t["accuracy"] = a;
            AddNew(c, "project units: " + spec + " in " + unit + (t.ContainsKey("accuracy") ? " (accuracy " + t["accuracy"] + ")" : ""), t);
        }

        private static void LineStyleCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var name = Arg.GetString(op.Args, "name").Trim();
            var lines = ctx.Doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            NamedNew(ctx, op, c, "linestyle", lines.SubCategories.Contains(name), WithColor(op, new Dictionary<string, object> { ["name"] = name }), "line style " + name);
        }

        private static void MepRouteOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var ends = new[] { "from", "to" }.Select(k =>
            {
                var (id, idx) = ProjectOps.Terminal(op.Args, k, op.Kind);
                var cn = FindConnector(ctx.Doc, id, idx) ?? throw new QueryException("mep_route: " + id + " has no connector " + idx);
                if (cn.IsConnected) throw new QueryException("mep_route: connector " + idx + " of " + id + " is already connected");
                return (id, idx, cn);
            }).ToList();
            var dom = ends[0].cn.Domain;
            if (dom != Domain.DomainPiping && dom != Domain.DomainHvac) throw new QueryException("mep_route: only piping and duct connectors (" + dom + ")");
            if (ends[1].cn.Domain != dom) throw new QueryException("mep_route: from and to are different domains");
            var duct = dom == Domain.DomainHvac;
            var owner = ctx.Doc.GetElement(Ids.ToId(ends[0].id));
            ElementId ct;
            if (Arg.GetString(op.Args, "type") is string tn) ct = ctx.Model.FindType(tn, op.Kind, x => duct ? x is Autodesk.Revit.DB.Mechanical.DuctType : x is Autodesk.Revit.DB.Plumbing.PipeType, duct ? "duct types" : "pipe types").Id;
            else ct = (owner as MEPCurve)?.GetTypeId() ?? ctx.Model.Types.FirstOrDefault(x => duct ? x is Autodesk.Revit.DB.Mechanical.DuctType : x is Autodesk.Revit.DB.Plumbing.PipeType)?.Id
                 ?? throw new QueryException("mep_route: no " + (duct ? "duct" : "pipe") + " type in the model");
            var sys = ends[0].cn.MEPSystem?.GetTypeId() ?? ends[1].cn.MEPSystem?.GetTypeId();
            if (sys == null || sys == ElementId.InvalidElementId)
                sys = ctx.Model.Types.FirstOrDefault(x => duct ? x is Autodesk.Revit.DB.Mechanical.MechanicalSystemType : x is Autodesk.Revit.DB.Plumbing.PipingSystemType)?.Id ?? throw new QueryException("mep_route: no system type");
            var lvl = Arg.GetString(op.Args, "level") is string ln ? ctx.Model.FindLevel(ln, op.Kind) : WriteKit.LevelOf(ctx.Doc, owner) ?? ctx.Model.Levels.First();
            var path = ProjectOps.OrthogonalPath(Arr(ends[0].cn.Origin), Arr(ends[1].cn.Origin));
            AddNew(c, (duct ? "duct" : "pipe") + " run " + ends[0].id + " → " + ends[1].id + " (" + (path.Count - 1) + " segments)", new Dictionary<string, object>
            {
                ["duct"] = duct, ["ctype"] = Ids.ToLong(ct), ["sys"] = Ids.ToLong(sys), ["level"] = Ids.ToLong(lvl.Id), ["pts"] = Pts(path),
                ["a"] = ends[0].id, ["ac"] = (long)ends[0].idx, ["b"] = ends[1].id, ["bc"] = (long)ends[1].idx,
            });
        }

        private static double[] Arr(XYZ p) => new[] { p.X, p.Y, p.Z };

        private static void PlaceGridOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var spacing = OpCatalog.Length(op.Args, "spacing", op.Kind).Value;
            var margin = OpCatalog.Length(op.Args, "margin", op.Kind) ?? spacing / 2;
            foreach (var id in ids.Distinct())
            {
                if (!(ctx.Doc.GetElement(Ids.ToId(id)) is Room r) || r.Area <= 0) { c.Skip("is not a placed, bounded room", id); continue; }
                var loop = r.GetBoundarySegments(new SpatialElementBoundaryOptions()).FirstOrDefault();
                if (loop == null) { c.Skip("has no boundary", id); continue; }
                var poly = loop.Select(sg => Arr(sg.GetCurve().GetEndPoint(0))).ToList();
                var pts = ProjectOps.GridInside(poly, spacing, margin);
                if (pts.Count == 0) { c.Skip("is too small for that spacing and margin", id); continue; }
                var sub = new OpSpec { Kind = "place", Index = op.Index };
                foreach (var k in new[] { "type", "elev", "ws" }) if (op.Args.ContainsKey(k)) sub.Args[k] = op.Args[k];
                sub.Args["level"] = Ids.ToLong(r.LevelId).ToString(CultureInfo.InvariantCulture);
                sub.Args["points"] = pts.Select(p => (object)new List<object> { p[0], p[1] }).ToList();
                Place(ctx, sub, c);
            }
        }

        private static void RebarCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var host = ctx.Doc.GetElement(Ids.ToId(Arg.GetLong(op.Args, "host").Value)) ?? throw new QueryException("rebar_create: host does not exist");
            if (!RebarHostData.IsValidHost(host)) throw new QueryException("rebar_create: " + Ids.ToLong(host.Id) + " cannot host rebar");
            var bt = ctx.Model.FindType(Arg.GetString(op.Args, "bar_type"), op.Kind, x => x is RebarBarType, "rebar bar types");
            AddNew(c, "rebar " + bt.Name + " in " + Ids.ToLong(host.Id), new Dictionary<string, object>
            {
                ["host"] = Ids.ToLong(host.Id), ["btype"] = Ids.ToLong(bt.Id), ["pts"] = Pts(OpCatalog.Points(op.Args["points"], op.Kind + " points", 2, 100, true)),
                ["normal"] = WriteKit.List(OpCatalog.Point(op.Args["normal"], op.Kind + " normal", true)),
            });
        }

        private static void SteelConnectionOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            var ct = ctx.Model.FindType(Arg.GetString(op.Args, "type"), op.Kind, x => x is StructuralConnectionHandlerType, "structural connection types");
            if (ids.Distinct().Count() < 2) throw new QueryException("steel_connection: give at least two elements");
            AddNew(c, "connection " + ct.Name + " joining " + string.Join(", ", ids.Distinct()), new Dictionary<string, object> { ["ctype"] = Ids.ToLong(ct.Id), ["ids"] = ids.Distinct().Select(x => (object)x).ToList() });
        }
    }
}
