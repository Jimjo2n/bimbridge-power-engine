// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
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
            }
            return null;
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
            }
            return null;
        }
    }
}
