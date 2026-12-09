// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Bimbridge.Engine;
using Bimbridge.Engine.Qa;

namespace Bimbridge.Addin.Revit.Writes
{
    /// <summary>1.1: group_edit (safe member edits that keep insertion points), legend_create, legend_component.</summary>
    internal sealed partial class PlanApplier
    {
        private static readonly HashSet<string> CadKinds = new HashSet<string>(StringComparer.Ordinal) { "group_edit", "legend_create", "legend_component" };

        private string CadGuard(string op, Dictionary<string, object> t)
        {
            if (!CadKinds.Contains(op)) return null;
            switch (op)
            {
                case "group_edit":
                    return _doc.GetElement(Ids.ToId(WriteKit.L(t, "group"))) is Group g && PlanBuilder.GroupPrint(g) == WriteKit.S(t, "print") ? "" : "\u0000the group changed after planning";
                case "legend_create":
                    return _doc.GetElement(Ids.ToId(WriteKit.L(t, "seed"))) is View ? "" : "\u0000the seed legend no longer exists";
                default:
                    return _doc.GetElement(Ids.ToId(WriteKit.L(t, "proto"))) != null && _doc.GetElement(Ids.ToId(WriteKit.L(t, "sym"))) != null ? "" : "\u0000the legend prototype or the type no longer exists";
            }
        }

        private IEnumerable<ElementId> CadCreate(string op, Dictionary<string, object> t, int opIndex)
        {
            if (!CadKinds.Contains(op)) return null;
            switch (op)
            {
                case "group_edit": return GroupEdit(t, opIndex);
                case "legend_create":
                {
                    var seed = (View)_doc.GetElement(Ids.ToId(WriteKit.L(t, "seed")));
                    var v = (View)_doc.GetElement(seed.Duplicate(ViewDuplicateOption.Duplicate));   // without detailing: an empty legend
                    v.Name = WriteKit.S(t, "name");
                    if (t.ContainsKey("scale")) v.Scale = (int)WriteKit.L(t, "scale");
                    return new[] { Track(opIndex, op, v.Id, t) };
                }
                default:
                {
                    var view = ViewOf(t) ?? throw new InvalidOperationException("the legend view does not exist");
                    var proto = _doc.GetElement(Ids.ToId(WriteKit.L(t, "proto")));
                    var copied = ElementTransformUtils.CopyElements((View)_doc.GetElement(proto.OwnerViewId), new List<ElementId> { proto.Id }, view, Transform.Identity, new CopyPasteOptions());
                    var lc = _doc.GetElement(copied.First());
                    lc.get_Parameter(BuiltInParameter.LEGEND_COMPONENT).Set(Ids.ToId(WriteKit.L(t, "sym")));
                    _doc.Regenerate();
                    var bb = lc.get_BoundingBox(view);
                    var p = (List<object>)t["point"];
                    if (bb != null)
                    {
                        var c = (bb.Min + bb.Max) / 2;
                        ElementTransformUtils.MoveElement(_doc, lc.Id, new XYZ(Convert.ToDouble(p[0]) - c.X, Convert.ToDouble(p[1]) - c.Y, 0));
                    }
                    return new[] { Track(opIndex, op, lc.Id, t) };
                }
            }
        }

        private static double Rot(Group g) => (g.Location as LocationPoint)?.Rotation ?? 0;

        /// <summary>
        /// Edit members without losing insertion points: ungroup this instance, edit, regroup (diagnosing the member that blocks
        /// NewGroup instead of failing blind), then move every other instance to the new type compensating the origin shift.
        /// Everything happens in the plan's transaction: any failure rolls it all back.
        /// </summary>
        private IEnumerable<ElementId> GroupEdit(Dictionary<string, object> t, int opIndex)
        {
            var g = (Group)_doc.GetElement(Ids.ToId(WriteKit.L(t, "group")));
            var oldType = g.GroupType;
            var oldName = oldType.Name;
            var p0 = ((LocationPoint)g.Location).Point;
            var r0 = Rot(g);
            var others = oldType.Groups.Cast<Group>().Where(x => x.Id != g.Id).ToList();
            var members = g.UngroupMembers().ToList();
            foreach (Dictionary<string, object> e in (List<object>)t["edits"])
            {
                var id = Ids.ToId(WriteKit.L(e, "id"));
                if (e.ContainsKey("delete")) { _doc.Delete(id); members.Remove(id); continue; }
                if (e.ContainsKey("move")) { var v = (List<object>)e["move"]; ElementTransformUtils.MoveElement(_doc, id, new XYZ(Convert.ToDouble(v[0]), Convert.ToDouble(v[1]), 0)); }
                if (e.ContainsKey("text")) ((TextElement)_doc.GetElement(id)).Text = WriteKit.S(e, "text");
                if (e.ContainsKey("style")) ((CurveElement)_doc.GetElement(id)).LineStyle = _doc.GetElement(Ids.ToId(WriteKit.L(e, "style")));
            }
            members = members.Where(x => _doc.GetElement(x) != null).ToList();
            _doc.Regenerate();
            Group ng;
            try { ng = _doc.Create.NewGroup(members) ?? throw new InvalidOperationException("Revit did not create the group"); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                var r = GroupBisect.Find(members.Select(Ids.ToLong).ToList(), set =>
                {
                    using (var st = new SubTransaction(_doc))
                    {
                        st.Start();
                        try { return _doc.Create.NewGroup(set.Select(Ids.ToId).ToList()) != null; }
                        finally { st.RollBack(); }
                    }
                }, 120);
                throw new InvalidOperationException("Revit could not regroup (" + ex.GetType().Name + ")" +
                    (r.FailAlone.Count > 0 ? "; members that cannot be grouped: " + string.Join(", ", r.FailAlone) : "") +
                    (r.BlockTheRest.Count > 0 ? "; members that block the rest: " + string.Join(", ", r.BlockTheRest) : "") +
                    ". Nothing was changed (the plan was rolled back). chk group_diagnose ids=" + WriteKit.L(t, "group") + " gives the detail.");
            }
            var newType = ng.GroupType;
            var made = new List<ElementId> { ng.Id };
            if (WriteKit.S(t, "scope") == "type")
            {
                var p1 = ((LocationPoint)ng.Location).Point;
                // origin shift expressed in the edited instance's own frame
                var d = Transform.CreateRotation(XYZ.BasisZ, -r0).OfVector(p1 - p0);
                foreach (var o in others)
                {
                    o.ChangeTypeId(newType.Id);
                    var shift = Transform.CreateRotation(XYZ.BasisZ, Rot(o)).OfVector(d);
                    if (shift.GetLength() > 1e-9) ElementTransformUtils.MoveElement(_doc, o.Id, new XYZ(shift.X, shift.Y, 0));
                    made.Add(o.Id);
                }
                if (oldType.Groups.Size == 0) _doc.Delete(oldType.Id);
                newType.Name = oldName;
            }
            else newType.Name = UniqueGroupName(oldName + " (edited)");
            Track(opIndex, "group_edit", ng.Id, t);
            return made;
        }

        private string UniqueGroupName(string name)
        {
            var taken = new HashSet<string>(new FilteredElementCollector(_doc).OfClass(typeof(GroupType)).Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
            var n = name; var i = 2;
            while (taken.Contains(n)) n = name + " " + i++;
            return n;
        }
    }
}
