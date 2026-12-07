// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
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
    }
}
