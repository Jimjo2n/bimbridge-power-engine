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
    }
}
