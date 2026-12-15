// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Bimbridge.Engine;
using Bimbridge.Engine.Cad;
using Bimbridge.Engine.Qa;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit
{
    /// <summary>
    /// 1.1 (Field report 2–7) read-only checks: group_diagnose, legend_plan, sheet_print, overrides, pdf, delivery, test_begin,
    /// test_end, library. The ones that change something return ops for "plan" instead of changing the model here.
    /// </summary>
    public sealed partial class RequestHandler
    {
        /// <summary>chk group_diagnose ids=&lt;group&gt;: can its members be regrouped? If not, which ones block it (everything rolled back).</summary>
        private Task<Response> GroupDiagnoseCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var ids = IdArgs(request);
            if (ids.Count == 0) throw new QueryException("group_diagnose: ids= a group, or the loose members to test");
            List<long> members;
            string label;
            using (var t = new Transaction(doc, "BIMBRIDGE group diagnose (rolled back)"))
            {
                t.Start();
                try
                {
                    if (ids.Count == 1 && doc.GetElement(Ids.ToId(ids[0])) is Group g)
                    {
                        label = g.GroupType.Name;
                        members = g.UngroupMembers().Select(Ids.ToLong).ToList();
                    }
                    else { label = ids.Count + " elements"; members = ids; }
                    var kinds = members.ToDictionary(m => m, m => doc.GetElement(Ids.ToId(m))?.GetType().Name ?? "?");
                    var r = GroupBisect.Find(members, set =>
                    {
                        using (var st = new SubTransaction(doc))
                        {
                            st.Start();
                            try { return doc.Create.NewGroup(set.Select(Ids.ToId).ToList()) != null; }
                            finally { st.RollBack(); }
                        }
                    });
                    object Describe(long m) => new Dictionary<string, object> { ["id"] = m, ["kind"] = kinds[m] };
                    return new Dictionary<string, object>
                    {
                        ["group"] = label, ["members"] = (long)members.Count, ["groupable"] = r.Groupable, ["tests"] = (long)r.Tests,
                        ["cannot_be_grouped"] = r.FailAlone.Select(Describe).ToList(),
                        ["block_the_rest"] = r.BlockTheRest.Select(Describe).ToList(),
                        ["exhausted"] = r.Exhausted,
                        ["model_changed"] = false,
                        ["next"] = r.Groupable ? "plan group_edit is safe for this group" : "remove or replace the listed members (group_edit delete) before editing, or keep them outside the group",
                    };
                }
                finally { t.RollBack(); }
            }
        });

        private static View FindViewOrSheet(Document doc, string s, string what)
        {
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && doc.GetElement(Ids.ToId(id)) is View v0) return v0;
            var all = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
            return all.FirstOrDefault(x => x is ViewSheet sh && string.Equals(sh.SheetNumber, s, StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault(x => string.Equals(x.Name, s, StringComparison.OrdinalIgnoreCase))
                   ?? throw new QueryException(what + ": view or sheet not found: '" + s + "'");
        }

        private static IEnumerable<View> ExpandSheets(Document doc, View v) =>
            v is ViewSheet sh ? sh.GetAllPlacedViews().Select(id => (View)doc.GetElement(id)) : new[] { v };

        /// <summary>chk legend_plan views=… [cats=…] name=… [columns=0.75,2,1] [header=…] [merges=[…]]: legend ops with only the types used.</summary>
        private Task<Response> LegendPlanCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var a = request.Args;
            var specs = Arg.GetStringList(a, "views");
            if (specs.Count == 0) throw new QueryException("legend_plan: views= the plans or sheets whose placed symbols go in the legend");
            var cats = new HashSet<string>(Arg.GetStringList(a, "cats"), StringComparer.OrdinalIgnoreCase);
            var used = new Dictionary<long, (FamilySymbol sym, long count, View view, long sample)>();
            foreach (var view in specs.SelectMany(s => ExpandSheets(doc, FindViewOrSheet(doc, s, "legend_plan"))))
                foreach (var fi in new FilteredElementCollector(doc, view.Id).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
                {
                    if (cats.Count > 0 && !cats.Contains(fi.Category?.Name ?? "")) continue;
                    var k = Ids.ToLong(fi.Symbol.Id);
                    used[k] = used.TryGetValue(k, out var u) ? (u.sym, u.count + 1, u.view, u.sample) : (fi.Symbol, 1, view, Ids.ToLong(fi.Id));
                }
            string Label(FamilySymbol s) =>
                s.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString() is string d && d.Length > 0 ? d
                : s.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_COMMENTS)?.AsString() is string c && c.Length > 0 ? c : s.Name;
            var rows = used.Values.OrderBy(u => u.sym.FamilyName).ThenBy(u => u.sym.Name)
                .Select(u => new LegendLayout.Row { Type = u.sym.FamilyName + ": " + u.sym.Name, Label = Label(u.sym), Extra = Arg.GetString(a, "notes_param") is string np ? u.sym.LookupParameter(np)?.AsValueString() : null }).ToList();
            var widths = Arg.GetStringList(a, "columns").Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            if (widths.Length == 0) widths = new[] { 0.75, 2.5 };
            var merges = new List<LegendLayout.Merge>();
            if (a.TryGetValue("merges", out var mr) && mr is List<object> ml)
                foreach (var m in ml.OfType<Dictionary<string, object>>())
                    merges.Add(new LegendLayout.Merge { Row = (int)(Arg.GetLong(m, "row") ?? 0), Col = (int)(Arg.GetLong(m, "col") ?? 0), RowSpan = (int)(Arg.GetLong(m, "rowspan") ?? 1), ColSpan = (int)(Arg.GetLong(m, "colspan") ?? 1), Text = Arg.GetString(m, "text") });
            Dictionary<string, object> plan;
            try { plan = LegendLayout.Plan(Arg.GetString(a, "name") ?? "LEGEND", rows, widths, OpCatalog.Number(a, "row_height", "legend_plan") ?? 0.4, (int)(Arg.GetLong(a, "scale") ?? 48), Arg.GetString(a, "header"), merges); }
            catch (ArgumentException ex) { throw new QueryException("legend_plan: " + ex.Message); }
            // the plan's graphics per type (field report: a black override on the legend while the plan used the style)
            var graphics = new List<object>();
            foreach (var u in used.Values)
            {
                var ov = u.view.GetElementOverrides(Ids.ToId(u.sample));
                var col = ov.ProjectionLineColor;
                graphics.Add(new Dictionary<string, object>
                {
                    ["type"] = u.sym.FamilyName + ": " + u.sym.Name, ["count"] = u.count, ["plan_view"] = u.view.Name,
                    ["plan_override_color"] = col.IsValid ? "#" + col.Red.ToString("X2") + col.Green.ToString("X2") + col.Blue.ToString("X2") : "none (style)",
                    ["plan_override_weight"] = ov.ProjectionLineWeight > 0 ? (object)(long)ov.ProjectionLineWeight : "none (style)",
                });
            }
            plan["plan_graphics"] = graphics;
            plan["note"] = "the legend uses the type's own style; where plan_graphics shows an element override, apply the same with view_override on the legend components (@n) so legend and plan match";
            return plan;
        });

        private static Dictionary<string, object> OverrideOf(View v, Element e)
        {
            var ov = v.GetElementOverrides(e.Id);
            var c = ov.ProjectionLineColor;
            var any = c.IsValid || ov.ProjectionLineWeight > 0 || ov.Halftone || ov.ProjectionLinePatternId != ElementId.InvalidElementId || ov.SurfaceForegroundPatternColor.IsValid;
            if (!any) return null;
            return new Dictionary<string, object>
            {
                ["id"] = Ids.ToLong(e.Id), ["category"] = e.Category?.Name, ["view"] = v.Name,
                ["color"] = c.IsValid ? "#" + c.Red.ToString("X2") + c.Green.ToString("X2") + c.Blue.ToString("X2") : null,
                ["weight"] = ov.ProjectionLineWeight > 0 ? (object)(long)ov.ProjectionLineWeight : null, ["halftone"] = ov.Halftone,
            };
        }

        /// <summary>chk sheet_print ids/sheet=…: text and tag overlaps at print size + per-element colour overrides, per viewport.</summary>
        private Task<Response> SheetPrintCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var spec = Arg.GetString(request.Args, "sheet") ?? throw new QueryException("sheet_print: sheet= number, name or id");
            if (!(FindViewOrSheet(doc, spec, "sheet_print") is ViewSheet sheet)) throw new QueryException("sheet_print: " + spec + " is not a sheet");
            var boxes = new List<SheetQc.Box>();
            var overrides = new List<object>();
            void Add(View v, Element e, Transform toSheet)
            {
                var bb = e.get_BoundingBox(v);
                if (bb == null) return;
                var a = toSheet.OfPoint(bb.Min); var b = toSheet.OfPoint(bb.Max);
                boxes.Add(new SheetQc.Box
                {
                    Id = Ids.ToLong(e.Id).ToString(CultureInfo.InvariantCulture), Kind = e.Category?.Name, Text = (e as TextNote)?.Text?.Trim(),
                    MinX = Math.Min(a.X, b.X) * 12, MinY = Math.Min(a.Y, b.Y) * 12, MaxX = Math.Max(a.X, b.X) * 12, MaxY = Math.Max(a.Y, b.Y) * 12,
                });
            }
            var annot = new ElementMulticategoryFilter(new[] { BuiltInCategory.OST_TextNotes, BuiltInCategory.OST_LightingFixtureTags, BuiltInCategory.OST_MultiCategoryTags, BuiltInCategory.OST_GenericAnnotation, BuiltInCategory.OST_RoomTags, BuiltInCategory.OST_ElectricalFixtureTags, BuiltInCategory.OST_ElectricalEquipmentTags });
            foreach (var e in new FilteredElementCollector(doc, sheet.Id).WherePasses(annot)) Add(sheet, e, Transform.Identity);
            foreach (var vpId in sheet.GetAllViewports())
            {
                var vp = (Viewport)doc.GetElement(vpId);
                var v = (View)doc.GetElement(vp.ViewId);
                Transform toSheet;
#if !REVIT2023_OR_GREATER
                continue;   // the sheet projection API arrived after Revit 2022: only sheet-level annotations are checked
#endif
                try
                {
                    // model → view projection → sheet (Revit 2022+)
#if REVIT2023_OR_GREATER
                    var proj = vp.GetProjectionToSheetTransform();
                    toSheet = proj.Multiply(v.GetModelToProjectionTransforms().First().GetModelToProjectionTransform());
#else
                    toSheet = Transform.Identity;
#endif
                }
                catch (Exception) { continue; }
                foreach (var e in new FilteredElementCollector(doc, v.Id).WherePasses(annot)) Add(v, e, toSheet);
                foreach (var e in new FilteredElementCollector(doc, v.Id).WhereElementIsNotElementType())
                {
                    if (overrides.Count >= 500) break;
                    var o = OverrideOf(v, e);
                    if (o != null) overrides.Add(o);
                }
            }
            var hits = SheetQc.Overlaps(boxes);
            return new Dictionary<string, object>
            {
                ["sheet"] = sheet.SheetNumber + " - " + sheet.Name, ["annotations"] = (long)boxes.Count,
                ["overlaps"] = hits, ["overrides_by_element"] = overrides,
                ["clean"] = hits.Count == 0 && overrides.Count == 0,
                ["next"] = hits.Count > 0 ? "each overlap carries fix [dx,dy] in paper inches: move the second element with tag_move dxp/dyp or move (×scale/12 ft)" : "no text overlaps at print size",
            };
        });

        /// <summary>chk overrides view=…: elements with per-element graphic overrides in a view (e.g. a forced black in a legend).</summary>
        private Task<Response> OverridesCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var v = FindViewOrSheet(doc, Arg.GetString(request.Args, "view") ?? throw new QueryException("overrides: view="), "overrides");
            var list = new FilteredElementCollector(doc, v.Id).WhereElementIsNotElementType().Select(e => OverrideOf(v, e)).Where(o => o != null).Take(2000).Cast<object>().ToList();
            return new Dictionary<string, object> { ["view"] = v.Name, ["count"] = (long)list.Count, ["elements"] = list, ["next"] = list.Count > 0 ? "view_override with clear=true removes them (plan)" : "no per-element overrides" };
        });

        /// <summary>chk pdf path=… [pages=n] [size=42x30] [color=color|grayscale]: pages, sizes and colour of an exported PDF.</summary>
        private Task<Response> PdfFileCheck(Request request)
        {
            try
            {
                var a = request.Args;
                var path = Arg.GetString(a, "path") ?? throw new ArgumentException("pdf: path=");
                var r = PdfCheck.Inspect(path, (int?)Arg.GetLong(a, "pages"), Arg.GetString(a, "size"), Arg.GetString(a, "color"));
                return Task.FromResult(new Response { Id = request.Id, Data = r });
            }
            catch (ArgumentException ex) { return Task.FromResult(Response.Fail(request.Id, Status.Invalid, ex.Message)); }
        }

        /// <summary>chk delivery: saved locally, synchronized with central, published to ACC — three separate lines with their evidence.</summary>
        private Task<Response> DeliveryCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var test = TestMode.Read(DocRegistry.Instance.IdOf(doc));
            string central;
            if (!doc.IsWorkshared) central = "not applicable (the model is not workshared)";
            else if (doc.IsModified) central = "pending: there are local changes not saved or synchronized";
            else central = "unconfirmed: no local changes, but Revit does not tell whether the last save was a synchronization; use act sync to be sure";
            return new Dictionary<string, object>
            {
                ["doc"] = doc.Title,
                ["saved_locally"] = doc.IsModified ? "no: there are unsaved changes" : "yes (no unsaved changes)",
                ["synchronized_with_central"] = central,
                ["published_to_acc"] = "not visible from Revit: check the model's version in the ACC viewer (Docs) after publishing",
                ["test_mode"] = test == null ? "off" : "ON since " + test["started_utc"] + " (sync is refused until chk test_end)",
            };
        });

        /// <summary>chk test_begin [keep=Views,Legends] [backup=true]: starts an explicit test (no sync until test_end).</summary>
        private Task<Response> TestBeginCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var key = DocRegistry.Instance.IdOf(doc);
            string backup = null, note = null;
            if (Arg.GetBool(request.Args, "backup") ?? true)
            {
                if (doc.IsModified) throw new QueryException("test_begin: save the model first (act save), so the backup matches what you see");
                if (string.IsNullOrEmpty(doc.PathName) || doc.IsModelInCloud) note = "no backup file: cloud models are restored from their ACC version history";
                else
                {
                    var dir = Path.Combine(TestMode.Dir, "backups"); Directory.CreateDirectory(dir);
                    backup = Path.Combine(dir, Path.GetFileNameWithoutExtension(doc.PathName) + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + Path.GetExtension(doc.PathName));
                    File.Copy(doc.PathName, backup);
                }
            }
            long max = 0;
            foreach (var id in new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElementIds().Concat(new FilteredElementCollector(doc).WhereElementIsElementType().ToElementIds()))
                max = Math.Max(max, Ids.ToLong(id));
            Dictionary<string, object> t;
            try { t = TestMode.Begin(key, doc.Title, max, backup, Arg.GetStringList(request.Args, "keep"), null); }
            catch (InvalidOperationException ex) { throw new QueryException("test_begin: " + ex.Message); }
            if (note != null) t["note"] = note;
            t["next"] = "work normally; chk test_end proposes the deletion of what the test created (minus keep=)";
            return t;
        });

        /// <summary>chk test_end: what the test created (minus keep) as a delete plan, and the test is closed.</summary>
        private Task<Response> TestEndCheck(Request request, CancellationToken ct) => ReadCheck(request, ct, doc =>
        {
            var key = DocRegistry.Instance.IdOf(doc);
            var test = TestMode.Read(key) ?? throw new QueryException("test_end: no test is open for this model");
            var max = Arg.GetLong(test, "max_id") ?? long.MaxValue;
            var created = new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElements()
                .Where(e => Ids.ToLong(e.Id) > max && e.Category != null)
                .Select(e => (Ids.ToLong(e.Id), e.Category.Name)).ToList();
            var extraKeep = Arg.GetStringList(request.Args, "keep");
            if (extraKeep.Count > 0) ((List<object>)(test["keep"] = Arg.GetStringList(test, "keep").Concat(extraKeep).Cast<object>().ToList())).ToString();
            var temp = TestMode.Temporary(test, created);
            var kept = created.Count - temp.Count;
            if (!(Arg.GetBool(request.Args, "dry") ?? false)) TestMode.End(key);
            return new Dictionary<string, object>
            {
                ["created_during_test"] = (long)created.Count, ["kept"] = (long)kept, ["temporary"] = (long)temp.Count,
                ["by_category"] = created.Where(c => temp.Contains(c.Item1)).GroupBy(c => c.Item2).ToDictionary(g => g.Key, g => (object)(long)g.Count()),
                ["backup"] = test.TryGetValue("backup", out var b) ? b : null,
                ["ops"] = temp.Count == 0 ? new List<object>() : new List<object> { new Dictionary<string, object> { ["op"] = "delete", ["ids"] = string.Join(",", temp) } },
                ["test_closed"] = !(Arg.GetBool(request.Args, "dry") ?? false),
                ["next"] = temp.Count == 0 ? "nothing temporary to remove" : "plan ops=<ops> → commit removes the temporary elements (sync is allowed again)",
            };
        });

        /// <summary>chk library action=register|unregister|index|search|list [folder=…] [q=…]: authorized family libraries.</summary>
        private Task<Response> LibraryCheck(Request request)
        {
            try
            {
                var a = request.Args;
                var action = (Arg.GetString(a, "action") ?? "list").ToLowerInvariant();
                object data;
                switch (action)
                {
                    case "register": data = new Dictionary<string, object> { ["folders"] = FamilyLibrary.Register(Arg.GetString(a, "folder")).Cast<object>().ToList(), ["next"] = "chk library action=index" }; break;
                    case "unregister": data = new Dictionary<string, object> { ["folders"] = FamilyLibrary.Unregister(Arg.GetString(a, "folder") ?? "").Cast<object>().ToList() }; break;
                    case "index": data = FamilyLibrary.Index(); break;
                    case "search": data = new Dictionary<string, object> { ["results"] = FamilyLibrary.Search(Arg.GetString(a, "q")), ["next"] = "act load family=<path> loads one into the model" }; break;
                    case "list": data = new Dictionary<string, object> { ["folders"] = FamilyLibrary.Folders().Cast<object>().ToList() }; break;
                    default: throw new ArgumentException("library: action=register|unregister|index|search|list");
                }
                return Task.FromResult(new Response { Id = request.Id, Data = (Dictionary<string, object>)data });
            }
            catch (ArgumentException ex) { return Task.FromResult(Response.Fail(request.Id, Status.Invalid, ex.Message)); }
            catch (IOException ex) { return Task.FromResult(Response.Fail(request.Id, Status.Error, ex.Message)); }
        }
    }
}
