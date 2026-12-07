// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Structure;
using Bimbridge.Engine;

namespace Bimbridge.Addin.Revit.Writes
{
    /// <summary>
    /// 1.0: creation and verification of the project-management operations (worksets, view templates, filters, revisions,
    /// shared parameters, sheet duplicates). Each creation is read back like the 0.9.1 modeling operations.
    /// </summary>
    internal sealed partial class PlanApplier
    {
        private static readonly HashSet<string> ProjectKinds = new HashSet<string>(StringComparer.Ordinal)
        {
            "workset_create", "view_template_create", "view_filter_create", "revision_create", "shared_param_bind", "sheet_duplicate",
            "structural_create", "railing_create", "roof_create", "cable_tray_create", "mep_connect", "copy_from_doc",
            "material_create", "type_duplicate", "assembly_create", "parts_create", "curtain_grid_add", "wall_sweep_create", "floor_from_room",
            "toposolid_create", "units_set", "line_style_create", "mep_route", "rebar_create", "steel_connection",
        };

        private string ProjectGuard(string op, Dictionary<string, object> t)
        {
            if (!ProjectKinds.Contains(op)) return null;
            var name = WriteKit.S(t, "name");
            switch (op)
            {
                case "workset_create":
                    return WorksetTable.IsWorksetNameUnique(_doc, name) ? "" : "\u0000workset already exists: '" + name + "'";
                case "view_template_create":
                    return _doc.GetElement(Ids.ToId(WriteKit.L(t, "view"))) is View ? "" : "\u0000the source view no longer exists";
                case "view_filter_create":
                    return new FilteredElementCollector(_doc).OfClass(typeof(ParameterFilterElement)).Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
                        ? "\u0000filter already exists: '" + name + "'" : "";
                case "sheet_duplicate":
                    return _doc.GetElement(Ids.ToId(WriteKit.L(t, "src"))) is ViewSheet ? "" : "\u0000the source sheet no longer exists";
                case "mep_connect":
                    foreach (var (k, kc) in new[] { ("a", "ac"), ("b", "bc") })
                    {
                        var cn = PlanBuilder.FindConnector(_doc, WriteKit.L(t, k), (int)WriteKit.L(t, kc));
                        if (cn == null || cn.IsConnected) return "\u0000connector " + WriteKit.L(t, kc) + " of " + WriteKit.L(t, k) + " is gone or already connected";
                    }
                    return "";
                case "copy_from_doc":
                    return PlanBuilder.SourceDoc(_doc, WriteKit.S(t, "source")) == null ? "\u0000the source document was closed" : "";
                default:
                    return "";
            }
        }

        private IEnumerable<ElementId> ProjectCreate(string op, Dictionary<string, object> t, int opIndex)
        {
            if (!ProjectKinds.Contains(op)) return null;
            switch (op)
            {
                case "workset_create":
                    Workset.Create(_doc, WriteKit.S(t, "name"));
                    Track(opIndex, op, ElementId.InvalidElementId, t);   // worksets are not elements: verified by name
                    return new ElementId[0];
                case "view_template_create":
                {
                    var tmpl = ((View)_doc.GetElement(Ids.ToId(WriteKit.L(t, "view")))).CreateViewTemplate();
                    var name = WriteKit.S(t, "name");
                    if (name != null) tmpl.Name = name;
                    return new[] { Track(opIndex, op, tmpl.Id, t) };
                }
                case "view_filter_create":
                {
                    var cats = WriteKit.Longs(t, "cats").Select(Ids.ToId).ToList();
                    var f = ParameterFilterElement.Create(_doc, WriteKit.S(t, "name"), cats, new ElementParameterFilter(FilterRule(t)));
                    if (t.ContainsKey("views"))
                        foreach (var vid in WriteKit.Longs(t, "views"))
                        {
                            var v = (View)_doc.GetElement(Ids.ToId(vid));
                            v.AddFilter(f.Id);
                            if (t.ContainsKey("color")) v.SetFilterOverrides(f.Id, PlanBuilder.Merge(_doc, new OverrideGraphicSettings(), t));
                            if (t.ContainsKey("hide")) v.SetFilterVisibility(f.Id, !WriteKit.B(t, "hide"));
                        }
                    return new[] { Track(opIndex, op, f.Id, t) };
                }
                case "revision_create":
                {
                    var r = Revision.Create(_doc);
                    r.Description = WriteKit.S(t, "description");
                    if (WriteKit.S(t, "date") is string d) r.RevisionDate = d;
                    if (WriteKit.S(t, "issued_by") is string by) r.IssuedBy = by;
                    if (WriteKit.S(t, "issued_to") is string to) r.IssuedTo = to;
                    return new[] { Track(opIndex, op, r.Id, t) };
                }
                case "shared_param_bind":
                    return new[] { Track(opIndex, op, BindShared(t), t) };
                case "sheet_duplicate":
                {
#if REVIT2023_OR_GREATER
                    var src = (ViewSheet)_doc.GetElement(Ids.ToId(WriteKit.L(t, "src")));
                    var mode = WriteKit.S(t, "mode");
                    var opt = mode == "duplicate" ? SheetDuplicateOption.DuplicateSheetWithViewsOnly
                        : mode == "detailing" ? SheetDuplicateOption.DuplicateSheetWithViewsAndDetailing : SheetDuplicateOption.DuplicateEmptySheet;
                    var copy = (ViewSheet)_doc.GetElement(src.Duplicate(opt));
                    copy.SheetNumber = WriteKit.S(t, "number");
                    return new[] { Track(opIndex, op, copy.Id, t) };
#else
                    throw new InvalidOperationException("sheet_duplicate needs Revit 2023 or later");
#endif
                }
                case "structural_create":
                {
                    var sym = (FamilySymbol)_doc.GetElement(Ids.ToId(WriteKit.L(t, "sym")));
                    if (!sym.IsActive) sym.Activate();
                    var lvl = (Level)_doc.GetElement(Ids.ToId(WriteKit.L(t, "level")));
                    var p = PtList(t, "pts", lvl.Elevation);
                    var kind = WriteKit.S(t, "kind");
                    FamilyInstance fi;
                    if (kind == "beam" || kind == "brace")
                        fi = _doc.Create.NewFamilyInstance(Line.CreateBound(p[0], p[1]), sym, lvl, kind == "beam" ? StructuralType.Beam : StructuralType.Brace);
                    else
                    {
                        fi = _doc.Create.NewFamilyInstance(p[0], sym, lvl, kind == "column" ? StructuralType.Column : StructuralType.Footing);
                        if (t.ContainsKey("top_level") && fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM) is Parameter tp && !tp.IsReadOnly)
                            tp.Set(Ids.ToId(WriteKit.L(t, "top_level")));
                    }
                    return new[] { Track(opIndex, op, fi.Id, t) };
                }
                case "railing_create":
                {
                    var lvl = (Level)_doc.GetElement(Ids.ToId(WriteKit.L(t, "level")));
                    var p = PtList(t, "pts", lvl.Elevation);
                    var loop = new CurveLoop();
                    for (var i = 1; i < p.Count; i++) loop.Append(Line.CreateBound(p[i - 1], p[i]));
                    var r = Railing.Create(_doc, loop, Ids.ToId(WriteKit.L(t, "rtype")), lvl.Id);
                    return new[] { Track(opIndex, op, r.Id, t) };
                }
                case "roof_create":
                {
                    var lvl = (Level)_doc.GetElement(Ids.ToId(WriteKit.L(t, "level")));
                    var p = PtList(t, "pts", lvl.Elevation);
                    var arr = new CurveArray();
                    for (var i = 0; i < p.Count; i++) arr.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
                    var roof = _doc.Create.NewFootPrintRoof(arr, lvl, (RoofType)_doc.GetElement(Ids.ToId(WriteKit.L(t, "rtype"))), out var edges);
                    if (t.ContainsKey("slope"))
                        foreach (ModelCurve mc in edges)
                        {
                            roof.set_DefinesSlope(mc, true);
                            roof.set_SlopeAngle(mc, WriteKit.D(t, "slope"));
                        }
                    return new[] { Track(opIndex, op, roof.Id, t) };
                }
                case "cable_tray_create":
                {
                    var tray = CableTray.Create(_doc, Ids.ToId(WriteKit.L(t, "ctype")), Xyz(t, "a"), Xyz(t, "b"), Ids.ToId(WriteKit.L(t, "level")));
                    foreach (var (k, bip) in new[] { ("width", BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM), ("height", BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM) })
                        if (t.ContainsKey(k)) tray.get_Parameter(bip)?.Set(WriteKit.D(t, k));
                    return new[] { Track(opIndex, op, tray.Id, t) };
                }
                case "mep_connect":
                {
                    var a = PlanBuilder.FindConnector(_doc, WriteKit.L(t, "a"), (int)WriteKit.L(t, "ac"));
                    var b = PlanBuilder.FindConnector(_doc, WriteKit.L(t, "b"), (int)WriteKit.L(t, "bc"));
                    if (WriteKit.B(t, "tee"))
                    {
                        var c3 = PlanBuilder.FindConnector(_doc, WriteKit.L(t, "c"), (int)WriteKit.L(t, "cc"));
                        return new[] { Track(opIndex, op, _doc.Create.NewTeeFitting(a, b, c3).Id, t) };
                    }
                    if (WriteKit.B(t, "elbow"))
                    {
                        var fitting = _doc.Create.NewElbowFitting(a, b);
                        return new[] { Track(opIndex, op, fitting.Id, t) };
                    }
                    a.ConnectTo(b);
                    Track(opIndex, op, ElementId.InvalidElementId, t);   // a direct connection creates no element: verified on the connectors
                    return new ElementId[0];
                }
                case "copy_from_doc":
                {
                    var src = PlanBuilder.SourceDoc(_doc, WriteKit.S(t, "source"));
                    var off = t.ContainsKey("offset") ? Xyz(t, "offset") : XYZ.Zero;
                    var copied = ElementTransformUtils.CopyElements(src, WriteKit.Longs(t, "ids").Select(Ids.ToId).ToList(), _doc, Transform.CreateTranslation(off), new CopyPasteOptions());
                    foreach (var id in copied) Track(opIndex, op, id, t);
                    return copied;
                }
                case "material_create":
                {
                    var m = (Material)_doc.GetElement(Material.Create(_doc, WriteKit.S(t, "name")));
                    if (WriteKit.S(t, "color") is string hex && WriteKit.TryColor(hex, out var col)) m.Color = col;
                    if (t.ContainsKey("transparency")) m.Transparency = (int)WriteKit.L(t, "transparency");
                    return new[] { Track(opIndex, op, m.Id, t) };
                }
                case "type_duplicate":
                    return new[] { Track(opIndex, op, ((ElementType)_doc.GetElement(Ids.ToId(WriteKit.L(t, "src")))).Duplicate(WriteKit.S(t, "name")).Id, t) };
                case "assembly_create":
                {
                    var a = AssemblyInstance.Create(_doc, WriteKit.Longs(t, "ids").Select(Ids.ToId).ToList(), Ids.ToId(WriteKit.L(t, "cat")));
                    if (WriteKit.S(t, "name") is string an) { _doc.Regenerate(); a.AssemblyTypeName = an; }
                    return new[] { Track(opIndex, op, a.Id, t) };
                }
                case "parts_create":
                {
                    PartUtils.CreateParts(_doc, WriteKit.Longs(t, "ids").Select(Ids.ToId).ToList());
                    Track(opIndex, op, ElementId.InvalidElementId, t);   // parts appear after regeneration: verified by PartUtils.HasAssociatedParts
                    return new ElementId[0];
                }
                case "curtain_grid_add":
                {
                    var w = (Wall)_doc.GetElement(Ids.ToId(WriteKit.L(t, "wall")));
                    var lc = ((LocationCurve)w.Location).Curve;
                    var baseZ = (w.Document.GetElement(w.LevelId) as Level)?.Elevation ?? lc.GetEndPoint(0).Z;
                    baseZ += w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0;
                    var made = new List<ElementId>();
                    foreach (var off in ((List<object>)t["offs"]).Select(o => Convert.ToDouble(o, System.Globalization.CultureInfo.InvariantCulture)))
                    {
                        var u = WriteKit.B(t, "u");
                        var start = lc.GetEndPoint(0);
                        var p = u ? new XYZ((start.X + lc.GetEndPoint(1).X) / 2, (start.Y + lc.GetEndPoint(1).Y) / 2, baseZ + off)
                                  : lc.Evaluate(Math.Min(off / lc.Length, 1), true) + new XYZ(0, 0, baseZ - start.Z + 1);
                        made.Add(Track(opIndex, op, w.CurtainGrid.AddGridLine(u, p, false).Id, t));
                    }
                    return made;
                }
                case "wall_sweep_create":
                {
                    var info = new WallSweepInfo(WriteKit.B(t, "reveal") ? WallSweepType.Reveal : WallSweepType.Sweep, WriteKit.B(t, "vertical")) { Distance = WriteKit.D(t, "offset", 0) };
                    var ws = WallSweep.Create((Wall)_doc.GetElement(Ids.ToId(WriteKit.L(t, "wall"))), Ids.ToId(WriteKit.L(t, "stype")), info);
                    return new[] { Track(opIndex, op, ws.Id, t) };
                }
                case "floor_from_room":
                {
                    var room = (Room)_doc.GetElement(Ids.ToId(WriteKit.L(t, "room")));
                    var loop = new CurveLoop();
                    foreach (var sg in room.GetBoundarySegments(new SpatialElementBoundaryOptions()).First()) loop.Append(sg.GetCurve());
                    var f = Floor.Create(_doc, new List<CurveLoop> { loop }, Ids.ToId(WriteKit.L(t, "stype")), room.LevelId);
                    f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(WriteKit.D(t, "offset", 0));
                    return new[] { Track(opIndex, op, f.Id, t) };
                }
                case "toposolid_create":
                {
#if REVIT2024_OR_GREATER
                    var ts = Toposolid.Create(_doc, PtList(t, "pts", 0), Ids.ToId(WriteKit.L(t, "ttype")), Ids.ToId(WriteKit.L(t, "level")));
                    return new[] { Track(opIndex, op, ts.Id, t) };
#else
                    throw new InvalidOperationException("toposolid_create needs Revit 2024 or later");
#endif
                }
                case "units_set":
                {
                    var units = _doc.GetUnits();
                    var (spec, unit) = UnitIds(WriteKit.S(t, "spec"), WriteKit.S(t, "unit"));
                    var fo = new FormatOptions(unit);
                    if (t.ContainsKey("accuracy")) fo.Accuracy = WriteKit.D(t, "accuracy");
                    units.SetFormatOptions(spec, fo);
                    _doc.SetUnits(units);
                    Track(opIndex, op, ElementId.InvalidElementId, t);
                    return new ElementId[0];
                }
                case "line_style_create":
                {
                    var lines = _doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                    var sub = _doc.Settings.Categories.NewSubcategory(lines, WriteKit.S(t, "name"));
                    if (WriteKit.S(t, "color") is string hex && WriteKit.TryColor(hex, out var col)) sub.LineColor = col;
                    if (t.ContainsKey("weight")) sub.SetLineWeight((int)WriteKit.L(t, "weight"), GraphicsStyleType.Projection);
                    return new[] { Track(opIndex, op, sub.GetGraphicsStyle(GraphicsStyleType.Projection).Id, t) };
                }
                case "mep_route":
                {
                    var p = PtList(t, "pts", 0);
                    var lvl = Ids.ToId(WriteKit.L(t, "level"));
                    var segs = new List<MEPCurve>();
                    for (var i = 1; i < p.Count; i++)
                        segs.Add(WriteKit.B(t, "duct")
                            ? (MEPCurve)Autodesk.Revit.DB.Mechanical.Duct.Create(_doc, Ids.ToId(WriteKit.L(t, "sys")), Ids.ToId(WriteKit.L(t, "ctype")), lvl, p[i - 1], p[i])
                            : Autodesk.Revit.DB.Plumbing.Pipe.Create(_doc, Ids.ToId(WriteKit.L(t, "sys")), Ids.ToId(WriteKit.L(t, "ctype")), lvl, p[i - 1], p[i]));
                    var made = segs.Select(sg => Track(opIndex, op, sg.Id, t)).ToList();
                    for (var i = 1; i < segs.Count; i++) made.Add(_doc.Create.NewElbowFitting(End(segs[i - 1], p[i]), End(segs[i], p[i])).Id);
                    End(segs[0], p[0]).ConnectTo(PlanBuilder.FindConnector(_doc, WriteKit.L(t, "a"), (int)WriteKit.L(t, "ac")));
                    End(segs[segs.Count - 1], p[p.Count - 1]).ConnectTo(PlanBuilder.FindConnector(_doc, WriteKit.L(t, "b"), (int)WriteKit.L(t, "bc")));
                    return made;
                }
                case "rebar_create":
                {
                    var p = PtList(t, "pts", 0);
                    var curves = new List<Curve>();
                    for (var i = 1; i < p.Count; i++) curves.Add(Line.CreateBound(p[i - 1], p[i]));
                    var bar = (RebarBarType)_doc.GetElement(Ids.ToId(WriteKit.L(t, "btype")));
                    var host = _doc.GetElement(Ids.ToId(WriteKit.L(t, "host")));
#if REVIT2027_OR_GREATER
                    // 2027 replaced hook types/orientations with BarTerminationsData; an empty one = no hooks, as before.
                    var r = Rebar.CreateFromCurves(_doc, RebarStyle.Standard, bar, host, Xyz(t, "normal"), curves, new BarTerminationsData(_doc), true, true);
#else
                    var r = Rebar.CreateFromCurves(_doc, RebarStyle.Standard, bar, null, null, host, Xyz(t, "normal"), curves, RebarHookOrientation.Left, RebarHookOrientation.Left, true, true);
#endif
                    return new[] { Track(opIndex, op, r.Id, t) };
                }
                case "steel_connection":
                {
                    var h = StructuralConnectionHandler.Create(_doc, WriteKit.Longs(t, "ids").Select(Ids.ToId).ToList(), Ids.ToId(WriteKit.L(t, "ctype")));
                    return new[] { Track(opIndex, op, h.Id, t) };
                }
            }
            return null;
        }

        private static Connector End(MEPCurve c, XYZ at)
        {
            foreach (Connector x in c.ConnectorManager.Connectors) if (x.Origin.IsAlmostEqualTo(at)) return x;
            throw new InvalidOperationException("no connector at the route vertex");
        }

        private static (ForgeTypeId Spec, ForgeTypeId Unit) UnitIds(string spec, string unit)
        {
            var s = spec == "area" ? SpecTypeId.Area : spec == "volume" ? SpecTypeId.Volume : spec == "angle" ? SpecTypeId.Angle : SpecTypeId.Length;
            switch (unit)
            {
                case "feet": return (s, UnitTypeId.Feet);
                case "inches": return (s, UnitTypeId.Inches);
                case "millimeters": return (s, UnitTypeId.Millimeters);
                case "centimeters": return (s, UnitTypeId.Centimeters);
                case "meters": return (s, UnitTypeId.Meters);
                case "square_feet": return (s, UnitTypeId.SquareFeet);
                case "square_meters": return (s, UnitTypeId.SquareMeters);
                case "cubic_feet": return (s, UnitTypeId.CubicFeet);
                case "cubic_meters": return (s, UnitTypeId.CubicMeters);
                case "degrees": return (s, UnitTypeId.Degrees);
                default: return (s, UnitTypeId.FeetFractionalInches);
            }
        }

        private FilterRule FilterRule(Dictionary<string, object> t)
        {
            var p = Ids.ToId(WriteKit.L(t, "param"));
            t.TryGetValue("value", out var value);
            var number = value is double || value is long;
            var num = number ? Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            const double eps = 1e-6;
            switch (WriteKit.S(t, "rule"))
            {
                case "equals": return number ? ParameterFilterRuleFactory.CreateEqualsRule(p, num, eps) : ParameterFilterRuleFactory.CreateEqualsRule(p, text
#if !REVIT2023_OR_GREATER
                    , false
#endif
                    );
                case "not_equals": return number ? ParameterFilterRuleFactory.CreateNotEqualsRule(p, num, eps) : ParameterFilterRuleFactory.CreateNotEqualsRule(p, text
#if !REVIT2023_OR_GREATER
                    , false
#endif
                    );
                case "contains": return ParameterFilterRuleFactory.CreateContainsRule(p, text
#if !REVIT2023_OR_GREATER
                    , false
#endif
                    );
                case "begins": return ParameterFilterRuleFactory.CreateBeginsWithRule(p, text
#if !REVIT2023_OR_GREATER
                    , false
#endif
                    );
                case "greater": return ParameterFilterRuleFactory.CreateGreaterRule(p, num, eps);
                case "less": return ParameterFilterRuleFactory.CreateLessRule(p, num, eps);
                case "has_value": return ParameterFilterRuleFactory.CreateHasValueParameterRule(p);
                case "no_value": return ParameterFilterRuleFactory.CreateHasNoValueParameterRule(p);
            }
            throw new InvalidOperationException("unknown filter rule");
        }

        private static ForgeTypeId Spec(string dt)
        {
            switch (dt)
            {
                case "integer": return SpecTypeId.Int.Integer;
                case "number": return SpecTypeId.Number;
                case "length": return SpecTypeId.Length;
                case "area": return SpecTypeId.Area;
                case "volume": return SpecTypeId.Volume;
                case "angle": return SpecTypeId.Angle;
                case "yesno": return SpecTypeId.Boolean.YesNo;
                default: return SpecTypeId.String.Text;
            }
        }

        /// <summary>
        /// Uses the shared parameter file configured in Revit (adds the definition, as Revit's own dialog does). With none configured,
        /// a temporary file is used and Revit's setting is restored afterwards: the parameter lives in the project either way.
        /// </summary>
        private ElementId BindShared(Dictionary<string, object> t)
        {
            var app = _doc.Application;
            var previous = app.SharedParametersFilename;
            string temp = null;
            DefinitionFile file = null;
            try { file = app.OpenSharedParameterFile(); } catch (Exception) { file = null; }
            try
            {
                if (file == null)
                {
                    temp = Path.Combine(Path.GetTempPath(), "bimbridge-shared-" + Guid.NewGuid().ToString("N") + ".txt");
                    File.WriteAllText(temp, "");
                    app.SharedParametersFilename = temp;
                    file = app.OpenSharedParameterFile() ?? throw new InvalidOperationException("Revit could not open a shared parameter file");
                }
                var groupName = WriteKit.S(t, "group");
                var group = file.Groups.get_Item(groupName) ?? file.Groups.Create(groupName);
                var name = WriteKit.S(t, "name");
                var def = group.Definitions.get_Item(name) as ExternalDefinition
                          ?? (ExternalDefinition)group.Definitions.Create(new ExternalDefinitionCreationOptions(name, Spec(WriteKit.S(t, "dt"))));
                var set = app.Create.NewCategorySet();
                foreach (var id in WriteKit.Longs(t, "cats")) set.Insert(Category.GetCategory(_doc, Ids.ToId(id)));
                Binding binding = WriteKit.B(t, "instance", true) ? (Binding)app.Create.NewInstanceBinding(set) : app.Create.NewTypeBinding(set);
                if (!_doc.ParameterBindings.Insert(def, binding)) throw new InvalidOperationException("Revit refused to bind '" + name + "'");
                return SharedParameterElement.Lookup(_doc, def.GUID)?.Id ?? throw new InvalidOperationException("the bound parameter was not found");
            }
            finally
            {
                if (temp != null)
                {
                    app.SharedParametersFilename = previous ?? "";
                    try { File.Delete(temp); } catch (IOException) { }
                }
            }
        }

        /// <summary>What does not match the request in a created project element; null if it matches.</summary>
        private string CheckProject(Made m)
        {
            var t = m.T;
            if (m.Kind == "workset_create")
                return WorksetTable.IsWorksetNameUnique(_doc, WriteKit.S(t, "name")) ? "the workset is not in the model" : null;
            if (m.Kind == "parts_create")
                return WriteKit.Longs(t, "ids").All(i => PartUtils.HasAssociatedParts(_doc, Ids.ToId(i))) ? null : "some element has no parts";
            if (m.Kind == "units_set")
            {
                var (spec, unit) = UnitIds(WriteKit.S(t, "spec"), WriteKit.S(t, "unit"));
                return _doc.GetUnits().GetFormatOptions(spec).GetUnitTypeId() == unit ? null : "the project unit did not change";
            }
            if (m.Kind == "mep_connect" && m.Id == ElementId.InvalidElementId)
                return PlanBuilder.FindConnector(_doc, WriteKit.L(t, "a"), (int)WriteKit.L(t, "ac"))?.IsConnected == true ? null : "the connectors are not connected";
            var e = _doc.GetElement(m.Id);
            if (e == null) return "no longer exists";
            var name = WriteKit.S(t, "name");
            switch (m.Kind)
            {
                case "view_template_create":
                    return !((View)e).IsTemplate ? "is not a template" : name != null && e.Name != name ? "name '" + e.Name + "'" : null;
                case "view_filter_create":
                {
                    var f = (ParameterFilterElement)e;
                    if (f.GetCategories().Count != WriteKit.Longs(t, "cats").Count()) return "categories do not match";
                    if (t.ContainsKey("views"))
                        foreach (var vid in WriteKit.Longs(t, "views"))
                            if (!((View)_doc.GetElement(Ids.ToId(vid))).IsFilterApplied(f.Id)) return "not applied to view " + vid;
                    return null;
                }
                case "revision_create":
                    return ((Revision)e).Description == WriteKit.S(t, "description") ? null : "description does not match";
                case "shared_param_bind":
                {
                    var def = ((SharedParameterElement)e).GetDefinition();
                    var b = _doc.ParameterBindings.get_Item(def) as ElementBinding;
                    if (b == null) return "not bound";
                    if (b is InstanceBinding != WriteKit.B(t, "instance", true)) return "instance/type binding does not match";
                    return b.Categories.Size == WriteKit.Longs(t, "cats").Count() ? null : "bound to " + b.Categories.Size + " categories";
                }
                case "sheet_duplicate":
                    return ((ViewSheet)e).SheetNumber == WriteKit.S(t, "number") ? null : "number '" + ((ViewSheet)e).SheetNumber + "'";
                case "structural_create":
                case "railing_create":
                case "roof_create":
                case "cable_tray_create":
                    if (m.Kind == "structural_create" && Ids.ToLong(e.GetTypeId()) != WriteKit.L(t, "sym")) return "different type";
                    if (m.Kind == "roof_create" && !(e.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() > 0)) return "no area";
                    if (m.Kind == "cable_tray_create" && !SameLine((e.Location as LocationCurve)?.Curve, Xyz(t, "a"), Xyz(t, "b"))) return "the ends do not match";
                    return null;
                case "material_create":
                case "type_duplicate":
                case "line_style_create":
                    return name == null || e.Name == name ? null : "name '" + e.Name + "'";
                case "assembly_create":
                    return ((AssemblyInstance)e).GetMemberIds().Count == WriteKit.Longs(t, "ids").Count() ? null : "members do not match";
                case "mep_route":
                    return null;
                case "mep_connect":
                    return PlanBuilder.FindConnector(_doc, WriteKit.L(t, "a"), (int)WriteKit.L(t, "ac"))?.IsConnected == true ? null : "the fitting did not connect";
            }
            return null;
        }
    }
}
