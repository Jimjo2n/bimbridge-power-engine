// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Bimbridge.Engine.Volta;

namespace Bimbridge.Addin.Revit.Volta
{
    public static partial class VoltaRegistry
    {
        static partial void RegisterAssistImpl()
        {
            VoltaDispatch.Register("index.snapshot", AssistRevit.Index);
            VoltaDispatch.Register("ui.show", AssistRevit.Show);
        }
    }

    /// <summary>2.1: what the assistant keeps about the open model (one cheap read, then kept by revision) and pointing at elements on screen.</summary>
    public static class AssistRevit
    {
        public static Dictionary<string, object> Index(VoltaContext c)
        {
            var doc = c.Doc;
            var want = new HashSet<string>(c.L("sections").Count > 0 ? c.L("sections") : new List<string> { "levels", "views", "sheets", "families", "electrical", "worksets", "links", "categories" }, StringComparer.OrdinalIgnoreCase);
            var r = new Dictionary<string, object> { ["document"] = doc.Title, ["revision"] = c.Revision, ["workshared"] = doc.IsWorkshared };
            if (want.Contains("levels"))
                r["levels"] = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation)
                    .Select(l => (object)new Dictionary<string, object> { ["id"] = VoltaKit.Id(l), ["name"] = l.Name, ["elevation_ft"] = Math.Round(l.Elevation, 3) }).ToList();
            var onSheet = new Dictionary<long, string>();
            var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
            foreach (var s in sheets) foreach (var vid in s.GetAllPlacedViews()) onSheet[Ids.ToLong(vid)] = s.SheetNumber;
            if (want.Contains("sheets"))
                r["sheets"] = sheets.OrderBy(s => s.SheetNumber).Select(s => (object)new Dictionary<string, object>
                {
                    ["id"] = VoltaKit.Id(s), ["number"] = s.SheetNumber, ["name"] = s.Name, ["views"] = (long)s.GetAllPlacedViews().Count,
                    ["has_legend"] = s.GetAllPlacedViews().Any(v => (doc.GetElement(v) as View)?.ViewType == ViewType.Legend),
                }).ToList();
            if (want.Contains("views"))
                r["views"] = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                    .Where(v => !v.IsTemplate && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser && v.ViewType != ViewType.Internal && !(v is ViewSheet))
                    .Take(3000).Select(v => (object)new Dictionary<string, object>
                    {
                        ["id"] = VoltaKit.Id(v), ["name"] = v.Name, ["type"] = v.ViewType.ToString(), ["level"] = (v as ViewPlan)?.GenLevel?.Name,
                        ["template"] = v.ViewTemplateId == ElementId.InvalidElementId ? null : doc.GetElement(v.ViewTemplateId)?.Name, ["scale"] = (long)v.Scale,
                        ["sheet"] = onSheet.TryGetValue(Ids.ToLong(v.Id), out var sn) ? sn : null,
                    }).ToList();
            if (want.Contains("families"))
                r["families"] = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                    .GroupBy(s => s.Category?.Name ?? "?").OrderBy(g => g.Key)
                    .ToDictionary(g => g.Key, g => (object)g.GroupBy(s => s.FamilyName).Select(f => (object)(f.Key + " [" + string.Join(", ", f.Select(t => t.Name).Take(12)) + (f.Count() > 12 ? ", …" : "") + "]")).ToList());
            if (want.Contains("electrical"))
            {
                var circuits = new FilteredElementCollector(doc).OfClass(typeof(ElectricalSystem)).Cast<ElectricalSystem>().ToList();
                r["electrical"] = new Dictionary<string, object>
                {
                    ["panels"] = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_ElectricalEquipment).WhereElementIsNotElementType()
                        .Select(e => (object)new Dictionary<string, object> { ["id"] = VoltaKit.Id(e), ["name"] = e.Name, ["circuits"] = (long)circuits.Count(s => s.BaseEquipment?.Id == e.Id) }).ToList(),
                    ["circuits"] = (long)circuits.Count,
                    ["circuits_without_panel"] = (long)circuits.Count(s => s.BaseEquipment == null),
                };
            }
            if (want.Contains("worksets") && doc.IsWorkshared)
                r["worksets"] = new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).Select(w => (object)w.Name).ToList();
            if (want.Contains("links"))
                r["links"] = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>()
                    .Select(l => (object)new Dictionary<string, object> { ["name"] = l.Name, ["loaded"] = l.GetLinkDocument() != null }).ToList();
            if (want.Contains("categories"))
                r["categories"] = new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(e => e.Category != null && e.Category.CategoryType == CategoryType.Model)
                    .GroupBy(e => e.Category.Name).OrderByDescending(g => g.Count()).Take(60).ToDictionary(g => g.Key, g => (object)(long)g.Count());
            return r;
        }

        public static Dictionary<string, object> Show(VoltaContext c)
        {
            var ids = c.Ids();
            var uidoc = c.App.ActiveUIDocument;
            if (uidoc == null || uidoc.Document.PathName != c.Doc.PathName || uidoc.Document.Title != c.Doc.Title) throw new ArgumentException("the target document is not the active one; activate it to show elements");
            uidoc.Selection.SetElementIds(ids);
            if (c.B("zoom", true) && ids.Count > 0) uidoc.ShowElements(ids);
            return new Dictionary<string, object> { ["shown"] = (long)ids.Count };
        }
    }
}
