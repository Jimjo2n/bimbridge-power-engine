// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Bimbridge.Engine;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit.Families
{
    /// <summary>
    /// 1.0: DWG, NWC, FBX and image exports (pyRevit / Horizun parity). Same contract as doc ifc: files outside the model,
    /// verified afterwards (new file, size, hash). views= names or ids of views or sheet numbers; sets $set also work through ids.
    /// </summary>
    public static partial class ExportOps
    {
        private static List<View> Views(Document doc, IDictionary<string, object> a, string verb, bool required)
        {
            var specs = Arg.GetStringList(a, "views");
            if (specs.Count == 0 && required) throw new OpFail(Status.Invalid, verb + ": views= (names, ids or sheet numbers)");
            var all = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
            var r = new List<View>();
            foreach (var s in specs)
            {
                var v = long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? doc.GetElement(Ids.ToId(id)) as View
                    : all.FirstOrDefault(x => x is ViewSheet sh && string.Equals(sh.SheetNumber, s, StringComparison.OrdinalIgnoreCase))
                      ?? all.FirstOrDefault(x => string.Equals(x.Name, s, StringComparison.OrdinalIgnoreCase));
                if (v == null || v.IsTemplate) throw new OpFail(Status.Invalid, verb + ": view or sheet does not exist: '" + s + "'");
                r.Add(v);
            }
            return r;
        }

        /// <summary>One file per view/sheet, named by Revit as name-view; the expected files are the new .dwg in the folder.</summary>
        public static Dictionary<string, object> Dwg(Document doc, IDictionary<string, object> a, DocOps.Pending pend, List<string> diffs)
        {
            if (doc.IsFamilyDocument) throw new OpFail(Status.NotSupported, "doc dwg exports a project's views or sheets");
            var views = Views(doc, a, "dwg", true);
            var folder = Folder(a);
            var name = FileName(a, doc.Title, ".dwg");
            var before = new HashSet<string>(Directory.GetFiles(folder, "*.dwg"), StringComparer.OrdinalIgnoreCase);
            var opts = new DWGExportOptions { MergedViews = Arg.GetBool(a, "merged") ?? true };
            var setup = Arg.GetString(a, "setup");
            if (setup != null)
            {
                var s = new FilteredElementCollector(doc).OfClass(typeof(ExportDWGSettings)).Cast<ExportDWGSettings>().FirstOrDefault(x => string.Equals(x.Name, setup, StringComparison.OrdinalIgnoreCase))
                        ?? throw new OpFail(Status.Invalid, "dwg setup '" + setup + "' does not exist in the model");
                opts = s.GetDWGExportOptions();
            }
            pend.StartUtc = DateTime.UtcNow;
            if (!doc.Export(folder, name, views.Select(v => v.Id).ToList(), opts)) diffs.Add("Revit returned false from Export DWG");
            var made = Directory.GetFiles(folder, "*.dwg").Where(f => !before.Contains(f) || File.GetLastWriteTimeUtc(f) >= pend.StartUtc.AddSeconds(-2)).ToList();
            pend.Files.AddRange(made);
            if (made.Count < views.Count) diffs.Add("expected " + views.Count + " DWG files, found " + made.Count);
            return new Dictionary<string, object> { ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "dwg", ["folder"] = folder, ["n_views"] = (long)views.Count, ["model_modified"] = false };
        }

        public static Dictionary<string, object> Nwc(Document doc, IDictionary<string, object> a, DocOps.Pending pend, List<string> diffs)
        {
            if (doc.IsFamilyDocument) throw new OpFail(Status.NotSupported, "doc nwc exports projects");
            if (!OptionalFunctionalityUtils.IsNavisworksExporterAvailable())
                throw new OpFail(Status.NotSupported, "the Navisworks NWC exporter is not installed in this Revit (Autodesk 'Navisworks NWC Export Utility')");
            var folder = Folder(a);
            var name = FileName(a, doc.Title, ".nwc");
            var target = Path.Combine(folder, name + ".nwc");
            NotExisting(target, a);
            var o = new NavisworksExportOptions { ExportLinks = Arg.GetBool(a, "links") ?? false };
            var views = Views(doc, a, "nwc", false);
            if (views.Count > 1) throw new OpFail(Status.Invalid, "nwc: one 3D view (or none for the whole model)");
            if (views.Count == 1)
            {
                if (!(views[0] is View3D)) throw new OpFail(Status.Invalid, "nwc: the view must be 3D");
                o.ExportScope = NavisworksExportScope.View;
                o.ViewId = views[0].Id;
            }
            pend.StartUtc = DateTime.UtcNow;
            doc.Export(folder, name, o);
            pend.Files.Add(target);
            return new Dictionary<string, object> { ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "nwc", ["file"] = target, ["view"] = views.Count == 1 ? views[0].Name : "whole model", ["model_modified"] = false };
        }

        public static Dictionary<string, object> Fbx(Document doc, IDictionary<string, object> a, DocOps.Pending pend, List<string> diffs)
        {
            var views = Views(doc, a, "fbx", true);
            if (views.Count != 1 || !(views[0] is View3D)) throw new OpFail(Status.Invalid, "fbx: views= one 3D view");
            var folder = Folder(a);
            var name = FileName(a, doc.Title, ".fbx");
            var target = Path.Combine(folder, name + ".fbx");
            NotExisting(target, a);
            var set = new ViewSet();
            set.Insert(views[0]);
            pend.StartUtc = DateTime.UtcNow;
            if (!doc.Export(folder, name, set, new FBXExportOptions())) diffs.Add("Revit returned false from Export FBX");
            pend.Files.Add(target);
            return new Dictionary<string, object> { ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "fbx", ["file"] = target, ["view"] = views[0].Name, ["model_modified"] = false };
        }

        public static Dictionary<string, object> Image(Document doc, IDictionary<string, object> a, DocOps.Pending pend, List<string> diffs)
        {
            var views = Views(doc, a, "image", true);
            var folder = Folder(a);
            var name = FileName(a, doc.Title, ".png");
            var px = (int)(Arg.GetLong(a, "pixels") ?? 2000);
            if (px < 100 || px > 15000) throw new OpFail(Status.Invalid, "image pixels: 100 to 15000");
            var o = new ImageExportOptions
            {
                FilePath = Path.Combine(folder, name), ExportRange = ExportRange.SetOfViews, HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG, ImageResolution = ImageResolution.DPI_150, ZoomType = ZoomFitType.FitToPage, PixelSize = px,
            };
            o.SetViewsAndSheets(views.Select(v => v.Id).ToList());
            var before = new HashSet<string>(Directory.GetFiles(folder, "*.png"), StringComparer.OrdinalIgnoreCase);
            pend.StartUtc = DateTime.UtcNow;
            doc.ExportImage(o);
            var made = Directory.GetFiles(folder, name + "*.png").Where(f => !before.Contains(f) || File.GetLastWriteTimeUtc(f) >= pend.StartUtc.AddSeconds(-2)).ToList();
            pend.Files.AddRange(made);
            if (made.Count < views.Count) diffs.Add("expected " + views.Count + " images, found " + made.Count);
            return new Dictionary<string, object> { ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "image", ["folder"] = folder, ["n_views"] = (long)views.Count, ["model_modified"] = false };
        }
    }
}
