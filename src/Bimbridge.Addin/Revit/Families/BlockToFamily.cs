// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Bimbridge.Engine.Cad;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit.Families
{
    /// <summary>
    /// 1.1 F4, doc action=block_to_family: the visible geometry of one AutoCAD block instance becomes the 2D plan symbol of a family.
    /// Symbolic lines go to the "BIMBRIDGE Symbol" subcategory, shown in Coarse only (the symbol), while the family's model geometry is
    /// set to Medium/Fine only (the real equipment). Updating a family replaces only the curves of that subcategory: nothing else in the
    /// family is touched. preview=true (default) writes nothing and returns real and printed size, insertion point and warnings.
    /// shortcut: plan symbol only (one sketch plane at z=0); elevation symbols would need one plane per view direction.
    /// </summary>
    public static class BlockToFamily
    {
        public const string Subcategory = "BIMBRIDGE Symbol";

        public static Dictionary<string, object> Run(Autodesk.Revit.UI.UIApplication app, Document doc, IDictionary<string, object> a, DocOps.Pending pend)
        {
            if (doc.IsFamilyDocument) throw new OpFail(Status.NotSupported, "block_to_family runs from the project (it opens the family itself)");
            CadSymbol sym;
            try
            {
                var list = XferRequest.Symbols(a) ?? throw new ArgumentException("symbols= (from acad symbols) is required");
                if (list.Count != 1) throw new ArgumentException("exactly one block instance is needed, got " + list.Count + " (acad symbols handles=<one>)");
                sym = list[0];
            }
            catch (ArgumentException ex) { throw new OpFail(Status.Invalid, "block_to_family: " + ex.Message); }
            double fpu;
            try { fpu = XferRequest.FeetPerUnit(a, Arg.GetString(a, "declared_units")); } catch (ArgumentException ex) { throw new OpFail(Status.Invalid, "block_to_family: " + ex.Message); }
            var anchor = (Arg.GetString(a, "insertion") ?? "insert").ToLowerInvariant();
            double[] point = null;
            if (Arg.GetString(a, "point") is string ps)
            {
                var parts = ps.Split(',');
                if (parts.Length != 2 || !double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var px)
                    || !double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var py))
                    throw new OpFail(Status.Invalid, "block_to_family: point=x,y in block units");
                point = new[] { px, py };
            }
            var layers = Arg.GetStringList(a, "layers");
            BlockSymbol.Result built;
            try { built = BlockSymbol.Build(sym, fpu, anchor, point, layers); } catch (ArgumentException ex) { throw new OpFail(Status.Invalid, ex.Message); }
            var scale = (int)(Arg.GetLong(a, "view_scale") ?? (doc.ActiveView?.Scale ?? 96));
            var preview = built.Preview(scale, anchor);
            preview["block"] = sym.Block;
            if (sym.Dynamic.Count > 0) preview["dynamic_state"] = sym.Dynamic.ToDictionary(k => k.Key, k => (object)k.Value);
            preview["visibility"] = "symbol: Coarse only · model geometry: Medium and Fine";

            var familyName = Arg.GetString(a, "family");
            Family existing = familyName == null ? null : new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                .FirstOrDefault(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase));
            var template = Arg.GetString(a, "template");
            var target = Arg.GetString(a, "as");
            if (existing == null && (template == null || target == null))
                throw new OpFail(Status.Invalid, "block_to_family: family=<loaded family to update> or template=<.rft> as=<.rfa> for a new one" + (familyName != null ? " (family '" + familyName + "' is not loaded)" : ""));
            if (target != null)
            {
                target = Environment.ExpandEnvironmentVariables(target);
                if (!System.IO.Path.IsPathRooted(target) || !target.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase)) throw new OpFail(Status.Invalid, "block_to_family: as= must be a full .rfa path");
                if (!FamilyLibrary.IsAuthorized(target)) throw new OpFail(Status.NeedsUser, "block_to_family: " + target + " is outside the authorized libraries (" + FamilyLibrary.ConfigFile + "); add the folder there or choose another path");
            }
            var result = new Dictionary<string, object> { ["action"] = "block_to_family", ["preview"] = preview, ["family"] = existing?.Name ?? System.IO.Path.GetFileNameWithoutExtension(target) };
            if (Arg.GetBool(a, "preview") ?? true)
            {
                result["applied"] = false;
                result["next"] = "check printed_in and insertion_shift_ft; then repeat with preview=false";
                return result;
            }
            if (existing != null && !existing.IsEditable) throw new OpFail(Status.NotSupported, "block_to_family: family '" + existing.Name + "' cannot be edited (system or in-place family)");

            var fam = existing != null ? doc.EditFamily(existing) : app.Application.NewFamilyDocument(Environment.ExpandEnvironmentVariables(template))
                ?? throw new OpFail(Status.Error, "Revit could not open the family");
            int replaced, created, hidden;
            try
            {
                using (var t = new Transaction(fam, "BIMBRIDGE block → family symbol"))
                {
                    t.Start();
                    var sub = SymbolSubcategory(fam);
                    var style = sub.GetGraphicsStyle(GraphicsStyleType.Projection);
                    // replace only our previous symbol
                    var old = new FilteredElementCollector(fam).OfClass(typeof(CurveElement)).Cast<CurveElement>()
                        .Where(c => c is SymbolicCurve && c.LineStyle?.Id == style.Id).Select(c => c.Id).ToList();
                    if (old.Count > 0) fam.Delete(old);
                    replaced = old.Count;
                    var plane = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                    var vis = new FamilyElementVisibility(FamilyElementVisibilityType.ViewSpecific) { IsShownInCoarse = true, IsShownInMedium = false, IsShownInFine = false };
                    created = 0;
                    foreach (var p in built.Prims)
                    {
                        Curve c;
                        if (p.Kind == "line") c = Line.CreateBound(new XYZ(p.X1, p.Y1, 0), new XYZ(p.X2, p.Y2, 0));
                        else
                        {
                            var a0 = p.Kind == "circle" ? 0 : p.A0 * Math.PI / 180;
                            var a1 = p.Kind == "circle" ? 2 * Math.PI : p.A1 * Math.PI / 180;
                            if (a1 <= a0) a1 += 2 * Math.PI;
                            c = Arc.Create(new XYZ(p.Cx, p.Cy, 0), p.R, a0, a1, XYZ.BasisX, XYZ.BasisY);
                        }
                        var sc = fam.FamilyCreate.NewSymbolicCurve(c, plane);
                        sc.LineStyle = style;
                        sc.SetVisibility(vis);
                        created++;
                    }
                    // the real equipment: model forms out of Coarse (so Coarse shows only the symbol)
                    hidden = 0;
                    if (Arg.GetBool(a, "hide_model_in_coarse") ?? true)
                    {
                        foreach (var g in new FilteredElementCollector(fam).OfClass(typeof(GenericForm)).Cast<GenericForm>())
                        {
                            var v = g.GetVisibility();
                            if (!v.IsShownInCoarse) continue;
                            v.IsShownInCoarse = false;
                            g.SetVisibility(v);
                            hidden++;
                        }
                    }
                    if (t.Commit() != TransactionStatus.Committed) throw new OpFail(Status.Error, "the family transaction did not commit");
                }
                if (target != null)
                {
                    fam.SaveAs(target, new SaveAsOptions { OverwriteExistingFile = Arg.GetBool(a, "overwrite") ?? existing != null });
                    pend.Files.Add(target);
                    result["file"] = target;
                }
                if (Arg.GetBool(a, "load") ?? true)
                {
                    var loaded = fam.LoadFamily(doc, new FamilyOps.LoadOptions(false));
                    result["loaded_family"] = loaded?.Name;
                }
            }
            finally { fam.Close(false); }
            result["applied"] = true;
            result["symbol_curves"] = (long)created;
            result["replaced_curves"] = (long)replaced;
            result["model_forms_hidden_in_coarse"] = (long)hidden;
            result["doc"] = DocRegistry.Instance.IdOf(doc);
            result["next"] = "place an instance or check a plan view at Coarse and Fine; undo in the project with Ctrl+Z reverts the load";
            return result;
        }

        private static Category SymbolSubcategory(Document fam)
        {
            var cat = fam.OwnerFamily.FamilyCategory ?? throw new OpFail(Status.Invalid, "the family has no category");
            foreach (Category s in cat.SubCategories) if (s.Name == Subcategory) return s;
            return fam.Settings.Categories.NewSubcategory(cat, Subcategory);
        }
    }
}
