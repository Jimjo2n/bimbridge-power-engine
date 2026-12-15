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
    /// <summary>1.1 (field report): safe group editing and native legends. Validated here against the model; applied in PlanApplier.Cad.</summary>
    internal static partial class PlanBuilder
    {
        private static bool CadOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            switch (op.Kind)
            {
                case "group_edit": GroupEditOp(ctx, op, ids, c); return true;
                case "legend_create": LegendCreateOp(ctx, op, c); return true;
                case "legend_component": LegendComponentOp(ctx, op, c); return true;
                default: return false;
            }
        }

        internal static string GroupPrint(Group g) =>
            string.Join(",", g.GetMemberIds().Select(Ids.ToLong).OrderBy(x => x)) + "|" + g.GroupType.Name;

        private static void GroupEditOp(BuildContext ctx, OpSpec op, IList<long> ids, Collector c)
        {
            if (ids.Count != 1) throw new QueryException("group_edit: ids= one group instance");
            var g = ctx.Doc.GetElement(Ids.ToId(ids[0])) as Group ?? throw new QueryException("group_edit: " + ids[0] + " is not a group");
            if (g.Location is LocationPoint == false) throw new QueryException("group_edit: the group has no insertion point");
            var members = new HashSet<long>(g.GetMemberIds().Select(Ids.ToLong));
            if (!(op.Args.TryGetValue("edits", out var raw) && raw is List<object> edits) || edits.Count == 0)
                throw new QueryException("group_edit: edits=[{\"id\":…,\"move\":[dx,dy]} | {\"id\":…,\"delete\":true} | {\"id\":…,\"text\":\"…\"} | {\"id\":…,\"style\":\"…\"}]");
            var list = new List<object>();
            var show = new List<string>();
            foreach (var e in edits)
            {
                if (!(e is Dictionary<string, object> d)) throw new QueryException("group_edit: each edit is an object");
                var id = Arg.GetLong(d, "id") ?? throw new QueryException("group_edit: an edit has no id");
                if (!members.Contains(id)) throw new QueryException("group_edit: " + id + " is not a member of group " + ids[0]);
                var el = ctx.Doc.GetElement(Ids.ToId(id));
                var one = new Dictionary<string, object> { ["id"] = id };
                if (d.ContainsKey("move")) { var v = OpCatalog.Point(d["move"], "group_edit move", false); one["move"] = WriteKit.List(v[0], v[1]); show.Add("move " + id); }
                if (Arg.GetBool(d, "delete") == true) { one["delete"] = true; show.Add("delete " + id); }
                if (Arg.GetString(d, "text") is string txt)
                {
                    if (!(el is TextElement)) throw new QueryException("group_edit: " + id + " is not a text");
                    one["text"] = txt; show.Add("text " + id);
                }
                if (Arg.GetString(d, "style") is string st)
                {
                    if (!(el is CurveElement ce)) throw new QueryException("group_edit: " + id + " is not a line");
                    var gs = ce.GetLineStyleIds().Select(ctx.Doc.GetElement).OfType<GraphicsStyle>().FirstOrDefault(x => string.Equals(x.Name, st, StringComparison.OrdinalIgnoreCase))
                             ?? throw new QueryException("group_edit: line style '" + st + "' is not valid for " + id);
                    one["style"] = Ids.ToLong(gs.Id); show.Add("style " + id);
                }
                if (one.Count == 1) throw new QueryException("group_edit: edit of " + id + " has nothing to do (move, delete, text or style)");
                list.Add(one);
            }
            if (list.Cast<Dictionary<string, object>>().Count(x => x.ContainsKey("delete")) >= members.Count)
                throw new QueryException("group_edit: that would delete every member; delete the group instead");
            var scope = (Arg.GetString(op.Args, "scope") ?? "type").ToLowerInvariant();
            if (scope != "type" && scope != "instance") throw new QueryException("group_edit: scope must be type (every instance, like Edit Group) or instance (only this one, as a new type)");
            var others = g.GroupType.Groups.Cast<Group>().Count(x => x.Id != g.Id);
            AddNew(c, "edit group " + g.GroupType.Name + " (" + string.Join(", ", show) + ")" + (scope == "type" ? " in " + (others + 1) + " instances, keeping each insertion point" : " only in this instance"),
                new Dictionary<string, object> { ["group"] = ids[0], ["edits"] = list, ["scope"] = scope, ["print"] = GroupPrint(g) });
        }

        private static void LegendCreateOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var name = Arg.GetString(op.Args, "name")?.Trim() ?? throw new QueryException("legend_create: name=");
            var seed = op.Args.ContainsKey("seed") ? ctx.Model.FindView(op.Args["seed"], "legend_create", allowSheet: false)
                : ctx.Model.Views.FirstOrDefault(v => v.ViewType == ViewType.Legend && !v.IsTemplate);
            if (seed == null || seed.ViewType != ViewType.Legend)
                throw new QueryException("legend_create: Revit's API cannot create a legend from nothing; the model needs one legend view to duplicate (seed=)");
            if (ctx.Model.Views.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)) || !ctx.NewNames.Add("view:" + name))
                throw new QueryException("legend_create: a view named '" + name + "' already exists");
            var t = new Dictionary<string, object> { ["seed"] = Ids.ToLong(seed.Id), ["name"] = name };
            if (Arg.GetLong(op.Args, "scale") is long sc) t["scale"] = sc;
            AddNew(c, "legend " + name + " (empty copy of " + seed.Name + ")", t);
        }

        private static void LegendComponentOp(BuildContext ctx, OpSpec op, Collector c)
        {
            var viewRef = KeyRef(op, "view");
            var t = new Dictionary<string, object>();
            if (viewRef > 0) t["view_ref"] = (long)viewRef;
            else
            {
                var v = ctx.Model.FindView(op.Args["view"], "legend_component", allowSheet: false);
                if (v.ViewType != ViewType.Legend) throw new QueryException("legend_component: " + v.Name + " is not a legend");
                t["view"] = Ids.ToLong(v.Id);
            }
            var sym = ctx.Model.FindType(Arg.GetString(op.Args, "type"), "legend_component", x => x is FamilySymbol || x is ElementType, "types") ;
            var proto = new FilteredElementCollector(ctx.Doc).OfCategory(BuiltInCategory.OST_LegendComponents).WhereElementIsNotElementType().FirstElement()
                ?? throw new QueryException("legend_component: the model has no legend component to copy (Revit's API cannot create the first one): place one by hand in any legend");
            var p = OpCatalog.Point(op.Args["point"], "legend_component point", false);
            t["sym"] = Ids.ToLong(sym.Id);
            t["proto"] = Ids.ToLong(proto.Id);
            t["point"] = WriteKit.List(p[0], p[1]);
            AddNew(c, "legend component " + sym.Name + " at (" + Math.Round(p[0], 3) + ", " + Math.Round(p[1], 3) + ")", t);
        }
    }
}
