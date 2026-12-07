// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Bimbridge.Engine;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit.Families
{
    /// <summary>
    /// 1.0: collaboration (worksharing) operations that Revit only allows outside a transaction: enable worksharing,
    /// relinquish everything this user owns, and reload latest from central. Each one is verified by re-reading the state.
    /// </summary>
    public static class CollabOps
    {
        public static Dictionary<string, object> EnableWorksharing(Document doc, IDictionary<string, object> a)
        {
            if (doc.IsFamilyDocument) throw new OpFail(Status.NotSupported, "families do not use worksets");
            if (doc.IsWorkshared) throw new OpFail(Status.Invalid, doc.Title + " is already workshared");
            var levels = Arg.GetString(a, "levels_workset") ?? "Shared Levels and Grids";
            var rest = Arg.GetString(a, "workset") ?? "Workset1";
            doc.EnableWorksharing(levels, rest);
            if (!doc.IsWorkshared) throw new OpFail(Status.Error, "Revit did not enable worksharing");
            return new Dictionary<string, object>
            {
                ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "enable_worksharing", ["worksets"] = UserWorksets(doc),
                ["next"] = "save it as central: doc action=save_as as=C:\\…\\model.rvt central=yes",
            };
        }

        public static Dictionary<string, object> Relinquish(Document doc, IDictionary<string, object> a)
        {
            Workshared(doc);
            var before = Owned(doc);
            var o = new RelinquishOptions(false) { CheckedOutElements = true, UserWorksets = true, FamilyWorksets = true, ViewWorksets = true, StandardWorksets = true };
            WorksharingUtils.RelinquishOwnership(doc, o, new TransactWithCentralOptions());
            var after = Owned(doc);
            return new Dictionary<string, object> { ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "relinquish", ["owned_worksets_before"] = (long)before, ["owned_worksets_after"] = (long)after };
        }

        public static Dictionary<string, object> ReloadLatest(Document doc, List<string> diffs)
        {
            Workshared(doc);
            doc.ReloadLatest(new ReloadLatestOptions());
            return new Dictionary<string, object> { ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "reload_latest", ["modified_after"] = doc.IsModified };
        }

        /// <summary>Who owns, who last changed and whether each element is up to date with central (read-only).</summary>
        public static Dictionary<string, object> Ownership(Document doc, IEnumerable<long> ids)
        {
            Workshared(doc);
            var rows = new List<object>();
            foreach (var id in ids.Take(500))
            {
                var eid = Ids.ToId(id);
                if (doc.GetElement(eid) == null) { rows.Add(new Dictionary<string, object> { ["id"] = id, ["error"] = "does not exist" }); continue; }
                var info = WorksharingUtils.GetWorksharingTooltipInfo(doc, eid);
                rows.Add(new Dictionary<string, object>
                {
                    ["id"] = id, ["status"] = WorksharingUtils.GetCheckoutStatus(doc, eid).ToString(), ["owner"] = info.Owner ?? "",
                    ["last_changed_by"] = info.LastChangedBy ?? "", ["creator"] = info.Creator ?? "",
                    ["updates"] = WorksharingUtils.GetModelUpdatesStatus(doc, eid).ToString(),
                });
            }
            return new Dictionary<string, object> { ["user"] = doc.Application.Username, ["elements"] = rows, ["worksets"] = UserWorksets(doc) };
        }

        private static void Workshared(Document doc)
        {
            if (!doc.IsWorkshared) throw new OpFail(Status.NotSupported, doc.Title + " is not workshared");
        }

        private static int Owned(Document doc) =>
            new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).Count(w => w.IsEditable);

        private static List<object> UserWorksets(Document doc) =>
            new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset)
                .Select(w => (object)new Dictionary<string, object> { ["name"] = w.Name, ["owner"] = w.Owner ?? "", ["editable"] = w.IsEditable, ["open"] = w.IsOpen }).ToList();

        /// <summary>Reload or unload a Revit link type by name (Revit only allows it outside a transaction).</summary>
        public static Dictionary<string, object> Link(Document doc, IDictionary<string, object> a, string verb)
        {
            var name = Arg.GetString(a, "link") ?? throw new OpFail(Status.Invalid, verb + ": link=<link name>");
            var lt = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>()
                         .FirstOrDefault(x => x.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                     ?? throw new OpFail(Status.Invalid, verb + ": no Revit link matches '" + name + "'");
            if (verb == "link_reload") lt.Reload(); else lt.Unload(null);
            var loaded = RevitLinkType.IsLoaded(doc, lt.Id);
            if (loaded != (verb == "link_reload")) throw new OpFail(Status.Error, "Revit reports the link as " + (loaded ? "loaded" : "unloaded"));
            return new Dictionary<string, object> { ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = verb, ["link"] = lt.Name, ["loaded"] = loaded };
        }

        private static string FullPath(IDictionary<string, object> a, string key, string verb, params string[] exts)
        {
            var path = Environment.ExpandEnvironmentVariables(Arg.GetString(a, key) ?? throw new OpFail(Status.Invalid, verb + ": " + key + "=<full path>"));
            if (!System.IO.Path.IsPathRooted(path)) throw new OpFail(Status.Invalid, verb + ": " + key + " needs a full path");
            if (exts.Length > 0 && !exts.Any(x => path.EndsWith(x, StringComparison.OrdinalIgnoreCase))) throw new OpFail(Status.Invalid, verb + ": " + key + " must be " + string.Join(" or ", exts));
            return path;
        }

        /// <summary>IFC → BIM with Revit's own importer: opens the IFC as a Revit document; copy_from_doc brings elements into the project.</summary>
        public static Dictionary<string, object> OpenIfc(Autodesk.Revit.UI.UIApplication app, IDictionary<string, object> a)
        {
            var path = FullPath(a, "path", "open_ifc", ".ifc");
            if (!System.IO.File.Exists(path)) throw new OpFail(Status.Invalid, "open_ifc: " + path + " does not exist");
            var d = app.Application.OpenIFCDocument(path) ?? throw new OpFail(Status.Error, "Revit could not open the IFC");
            DocRegistry.Instance.Refresh(app);
            return new Dictionary<string, object>
            {
                ["action"] = "open_ifc", ["file"] = path, ["doc"] = DocRegistry.Instance.IdOf(d), ["title"] = d.Title,
                ["elements"] = (long)new FilteredElementCollector(d).WhereElementIsNotElementType().GetElementCount(),
                ["next"] = "plan copy_from_doc source=" + DocRegistry.Instance.IdOf(d) + " ids=… on the project (query the IFC document with doc=" + DocRegistry.Instance.IdOf(d) + ")",
            };
        }

        /// <summary>Links a point cloud (.rcp/.rcs) at the origin (scan → BIM starts from the linked cloud).</summary>
        public static Dictionary<string, object> LinkPointCloud(Document doc, IDictionary<string, object> a)
        {
            var path = FullPath(a, "path", "link_pointcloud", ".rcp", ".rcs");
            using (var t = new Transaction(doc, "BIMBRIDGE link point cloud"))
            {
                t.Start();
                var type = PointCloudType.Create(doc, System.IO.Path.GetExtension(path).TrimStart('.'), path);
                var inst = PointCloudInstance.Create(doc, type.Id, Transform.Identity);
                t.Commit();
                return new Dictionary<string, object> { ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "link_pointcloud", ["file"] = path, ["instance"] = Ids.ToLong(inst.Id) };
            }
        }

        /// <summary>
        /// Creates an RFA from a family template with extrusions [{points:[[x,y],…], height, offset}], saves it and optionally loads it.
        /// shortcut: extrusions only (no sweeps, blends or parameters on the geometry), add forms when a family needs them.
        /// </summary>
        public static Dictionary<string, object> FamilyCreate(Autodesk.Revit.UI.UIApplication app, Document doc, IDictionary<string, object> a, DocOps.Pending pend)
        {
            var template = FullPath(a, "template", "family_create", ".rft");
            var target = FullPath(a, "as", "family_create", ".rfa");
            if (System.IO.File.Exists(target) && !(Arg.GetBool(a, "overwrite") ?? false)) throw new OpFail(Status.NeedsUser, target + " already exists; pass overwrite=yes");
            if (!(a.TryGetValue("extrusions", out var raw) && raw is List<object> ex && ex.Count > 0 && ex.Count <= 50)) throw new OpFail(Status.Invalid, "family_create: extrusions=[{points:[[x,y],…], height}] (1 to 50)");
            var fam = app.Application.NewFamilyDocument(template) ?? throw new OpFail(Status.Error, "Revit could not open the template");
            var n = 0;
            try
            {
                using (var t = new Transaction(fam, "BIMBRIDGE family geometry"))
                {
                    t.Start();
                    foreach (Dictionary<string, object> e in ex)
                    {
                        var pts = OpCatalog.Points(e["points"], "family_create points", 3, 500, false);
                        var le = Draw2D.ValidateLoop(pts);
                        if (le != null) throw new OpFail(Status.Invalid, "family_create: " + le);
                        var h = OpCatalog.Length(e, "height", "family_create") ?? throw new OpFail(Status.Invalid, "family_create: each extrusion needs height");
                        var z = OpCatalog.Length(e, "offset", "family_create") ?? 0;
                        var loop = new CurveArray();
                        for (var i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(new XYZ(pts[i][0], pts[i][1], z), new XYZ(pts[(i + 1) % pts.Count][0], pts[(i + 1) % pts.Count][1], z)));
                        var profile = new CurveArrArray();
                        profile.Append(loop);
                        var plane = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, z)));
                        fam.FamilyCreate.NewExtrusion(true, profile, plane, h);
                        n++;
                    }
                    t.Commit();
                }
                fam.SaveAs(target, new SaveAsOptions { OverwriteExistingFile = true });
            }
            finally { fam.Close(false); }
            pend.Files.Add(target);
            var d = new Dictionary<string, object> { ["action"] = "family_create", ["file"] = target, ["extrusions"] = (long)n };
            if (Arg.GetBool(a, "load") == true && !doc.IsFamilyDocument)
            {
                using (var t = new Transaction(doc, "BIMBRIDGE load family"))
                {
                    t.Start();
                    if (!doc.LoadFamily(target, out Family loaded)) throw new OpFail(Status.Invalid, "a family with that name is already loaded");
                    t.Commit();
                    d["loaded_family"] = loaded.Name;
                    d["doc"] = DocRegistry.Instance.IdOf(doc);
                }
            }
            return d;
        }
    }
}
