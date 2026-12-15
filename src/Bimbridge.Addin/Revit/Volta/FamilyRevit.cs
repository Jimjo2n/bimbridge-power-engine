// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Bimbridge.Engine.Volta;

namespace Bimbridge.Addin.Revit.Volta
{
    /// <summary>Scope §5 on the Revit side: builds an RFA from an accumulated spec, checks representation per scale/detail, enriches the library index.</summary>
    public static partial class VoltaRegistry
    {
        static partial void RegisterFamiliesImpl()
        {
            foreach (var v in new[] { "family.create", "family.geometry", "family.connector", "family.parameter", "family.symbol", "family.representation" })
                VoltaDispatch.Register(v, FamilyRevit.Accumulate);
            VoltaDispatch.Register("family.build", FamilyRevit.Build);
            VoltaDispatch.Register("family.validate_representation", FamilyRevit.ValidateRepresentation);
            VoltaDispatch.Register("library.enrich", FamilyRevit.Enrich);
        }
    }

    public static class FamilyRevit
    {
        private static readonly object Lock = new object();
        private static readonly Dictionary<string, List<(string verb, IDictionary<string, object> args)>> Specs = new Dictionary<string, List<(string, IDictionary<string, object>)>>(StringComparer.OrdinalIgnoreCase);
        private static string _current;

        public static Dictionary<string, object> Accumulate(VoltaContext c)
        {
            lock (Lock)
            {
                var args = c.A.Where(kv => kv.Key != "name" || c.Verb == "family.create").ToDictionary(kv => kv.Key, kv => kv.Value);
                if (c.Verb == "family.create")
                {
                    var fname = V.S(c.A, "family_name") ?? V.S(c.A, "title") ?? V.S(c.A, "name_family") ?? V.S(args, "name");
                    // "name" is taken by the verb on the wire; the bridge forwards the family name as family_name
                    args["name"] = fname;
                    _current = fname ?? throw new ArgumentException("family.create needs name=");
                    Specs[_current] = new List<(string, IDictionary<string, object>)>();
                }
                if (_current == null) throw new ArgumentException("start with family.create name=…");
                Specs[_current].Add((c.Verb, args));
                var (spec, errors) = FamilyVolta.BuildSpec(Specs[_current]);
                return new Dictionary<string, object> { ["spec"] = _current, ["lines"] = (long)Specs[_current].Count, ["errors"] = errors.Cast<object>().ToList(), ["preview"] = spec, ["next"] = "family.build apply=true [save_as= load=true]" };
            }
        }

        private static string FindTemplate(Autodesk.Revit.ApplicationServices.Application app, string category, string hosting, string explicitPath)
        {
            if (!string.IsNullOrEmpty(explicitPath) && File.Exists(explicitPath)) return explicitPath;
            var root = app.FamilyTemplatePath;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) throw new ArgumentException("family template folder not found; pass template=<path.rft>");
            var all = Directory.GetFiles(root, "*.rft", SearchOption.AllDirectories);
            var catWords = new[] { category ?? "" }.Concat(category != null && category.IndexOf("Light", StringComparison.OrdinalIgnoreCase) >= 0 ? new[] { "Lighting Fixture", "Luminaria" } :
                                                           category != null && category.IndexOf("Electrical", StringComparison.OrdinalIgnoreCase) >= 0 ? new[] { "Electrical Fixture", "Electrical Equipment", "Aparato" } : new[] { "Generic Model", "Modelo genérico" }).ToList();
            var hostWords = hosting == "face" ? new[] { "face", "cara" } : hosting == "wall" ? new[] { "wall", "muro" } : hosting == "ceiling" ? new[] { "ceiling", "techo" } : hosting == "floor" ? new[] { "floor", "suelo" } : new string[0];
            Func<string, int> score = f =>
            {
                var n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant(); var s = 0;
                foreach (var w in catWords) if (w.Length > 0 && n.Contains(w.ToLowerInvariant().Replace("fixtures", "fixture"))) s += 10;
                foreach (var w in hostWords) if (n.Contains(w)) s += 5;
                if (hostWords.Length == 0 && !n.Contains("based") && !n.Contains("basad")) s += 3;
                if (n.Contains("metric") || n.Contains("métric") || n.Contains("m_")) s += 1;
                return s;
            };
            var best = all.OrderByDescending(score).FirstOrDefault();
            if (best == null || score(best) < 10) throw new ArgumentException("no template matches " + category + "/" + hosting + "; pass template=<path.rft>");
            return best;
        }

        public static Dictionary<string, object> Build(VoltaContext c)
        {
            List<(string, IDictionary<string, object>)> lines;
            var specName = c.S("spec") ?? _current;
            lock (Lock) { if (specName == null || !Specs.TryGetValue(specName, out lines)) throw new ArgumentException("no family spec; start with family.create"); lines = lines.ToList(); }
            var (spec, errors) = FamilyVolta.BuildSpec(lines);
            if (errors.Count > 0) return new Dictionary<string, object> { ["status"] = "invalid", ["errors"] = errors.Cast<object>().ToList() };
            var app = c.App.Application;
            var template = FindTemplate(app, (string)spec["category"], (string)spec["hosting"], spec.TryGetValue("template", out var t) ? (string)t : null);
            var r = new Dictionary<string, object> { ["spec"] = spec, ["template"] = template };
            if (!c.Apply) return r;
            var outDir = Path.Combine(VoltaPaths.Root, "families"); Directory.CreateDirectory(outDir);
            var path = c.S("save_as") ?? Path.Combine(outDir, (string)spec["name"] + ".rfa");
            var fam = app.NewFamilyDocument(template);
            var built = new List<object>(); var log = new FailureLog();
            try
            {
                using (var tx = new Transaction(fam, "BIMBRIDGE family.build"))
                {
                    tx.Start(); FailureLog.Attach(tx, log);
                    var rep = (Dictionary<string, object>)spec["representation"];
                    bool Fine(string k) => string.Equals(V.S(rep, k), "geometry", StringComparison.OrdinalIgnoreCase);
                    var plane = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                    GenericForm first = null;
                    foreach (Dictionary<string, object> g in (List<object>)spec["geometry"])
                    {
                        var shape = (string)g["shape"];
                        var depth = V.N(g, "depth_ft", V.N(g, "height_ft", 0.1));
                        var loop = new CurveArray();
                        if (shape.Contains("tube") || shape == "cylinder")
                        {
                            var rad = g.ContainsKey("radius_ft") ? V.N(g, "radius_ft") : V.N(g, "diameter_ft") / 2;
                            loop.Append(Arc.Create(XYZ.Zero, rad, 0, Math.PI, XYZ.BasisX, XYZ.BasisY));
                            loop.Append(Arc.Create(XYZ.Zero, rad, Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY));
                        }
                        else
                        {
                            var w = V.N(g, "width_ft") / 2; var d = V.N(g, "depth_ft") / 2; depth = V.N(g, "height_ft", depth);
                            var p = new[] { new XYZ(-w, -d, 0), new XYZ(w, -d, 0), new XYZ(w, d, 0), new XYZ(-w, d, 0) };
                            for (var i = 0; i < 4; i++) loop.Append(Line.CreateBound(p[i], p[(i + 1) % 4]));
                        }
                        var prof = new CurveArrArray(); prof.Append(loop);
                        var ex = fam.FamilyCreate.NewExtrusion(!V.B(g, "void"), prof, plane, depth);
                        if (!V.B(g, "void"))
                        {
                            var vis = new FamilyElementVisibility(FamilyElementVisibilityType.Model) { IsShownInCoarse = Fine("coarse"), IsShownInMedium = Fine("medium"), IsShownInFine = Fine("fine") };
                            try { vis.IsShownInPlanRCPCut = Fine("plan"); vis.IsShownInFrontBack = Fine("elevation"); vis.IsShownInLeftRight = Fine("elevation"); } catch (Exception) { }
                            ex.SetVisibility(vis);
                            if (V.S(g, "subcategory") is string sub)
                            {
                                var cat = fam.OwnerFamily.FamilyCategory;
                                var sc = cat.SubCategories.Cast<Category>().FirstOrDefault(x => x.Name == sub) ?? fam.Settings.Categories.NewSubcategory(cat, sub);
                                ex.Subcategory = sc.GetGraphicsStyle(GraphicsStyleType.Projection) is GraphicsStyle gs ? gs.GraphicsStyleCategory : sc;
                            }
                            if (V.S(g, "material") is string mat)
                            {
                                var m = new FilteredElementCollector(fam).OfClass(typeof(Material)).FirstOrDefault(x => string.Equals(x.Name, mat, StringComparison.OrdinalIgnoreCase));
                                if (m != null) ex.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(m.Id); else c.Warnings.Add("material not in template: " + mat);
                            }
                            first = first ?? ex;
                        }
                        built.Add(new Dictionary<string, object> { ["shape"] = shape, ["id"] = VoltaKit.Id(ex) });
                    }
                    var fm = fam.FamilyManager;
                    if (fm.CurrentType == null) fm.NewType("Default");
                    FamilyParameter Param(string name, ForgeTypeId spec2, bool instance)
                    {
                        var existing = fm.get_Parameter(name);
                        return existing ?? fm.AddParameter(name, GroupTypeId.ElectricalLoads, spec2, instance);
                    }
                    foreach (Dictionary<string, object> p in (List<object>)spec["parameters"])
                    {
                        var dt = (V.S(p, "data_type") ?? "length").ToLowerInvariant();
                        var st = dt == "text" ? SpecTypeId.String.Text : dt == "integer" ? SpecTypeId.Int.Integer : dt == "number" ? SpecTypeId.Number : dt == "yesno" ? SpecTypeId.Boolean.YesNo : dt == "voltage" ? SpecTypeId.ElectricalPotential : dt == "load" ? SpecTypeId.ApparentPower : SpecTypeId.Length;
                        var fp = fm.get_Parameter(V.S(p, "name")) ?? fm.AddParameter(V.S(p, "name"), GroupTypeId.Data, st, V.S(p, "kind") == "instance");
                        if (V.S(p, "formula") is string f) fm.SetFormula(fp, f);
                        else if (V.S(p, "value") is string val)
                        {
                            if (st == SpecTypeId.String.Text) fm.Set(fp, val);
                            else if (st == SpecTypeId.Length) fm.Set(fp, LengthUnits.ToFeet(val));
                            else if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv)) fm.Set(fp, dv);
                        }
                    }
                    foreach (Dictionary<string, object> cn in (List<object>)spec["connectors"])
                    {
                        if (first == null) { c.Warnings.Add("connector needs a solid"); break; }
                        fam.Regenerate();
                        var face = BackFace(first);
                        if (face == null) { c.Warnings.Add("no planar face for the connector"); continue; }
                        if ((string)cn["domain"] != "Electrical") { c.Warnings.Add("only electrical connectors are built in 2.0; " + cn["domain"] + " pending"); continue; }
                        var sys = Enum.TryParse<ElectricalSystemType>(V.S(cn, "system") ?? "PowerBalanced", true, out var es) ? es : ElectricalSystemType.PowerBalanced;
                        var ce = ConnectorElement.CreateElectricalConnector(fam, sys, face);
                        if (V.S(cn, "voltage_parameter") is string vp) { var fp = Param(vp, SpecTypeId.ElectricalPotential, false); var cpar = ce.get_Parameter(BuiltInParameter.RBS_ELEC_VOLTAGE); if (cpar != null) fm.AssociateElementParameterToFamilyParameter(cpar, fp); }
                        if (V.S(cn, "load_parameter") is string lp) { var fp = Param(lp, SpecTypeId.ApparentPower, false); var cpar = ce.get_Parameter(BuiltInParameter.RBS_ELEC_APPARENT_LOAD); if (cpar != null) fm.AssociateElementParameterToFamilyParameter(cpar, fp); }
                        built.Add(new Dictionary<string, object> { ["connector"] = VoltaKit.Id(ce), ["system"] = sys.ToString() });
                    }
                    // symbolic representation (plan / RCP views of the family)
                    var planView = new FilteredElementCollector(fam).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate);
                    foreach (Dictionary<string, object> s in (List<object>)spec["symbols"])
                    {
                        if (planView == null) { c.Warnings.Add("template has no plan view for symbols"); break; }
                        var visS = new FamilyElementVisibility(FamilyElementVisibilityType.ViewSpecific) { IsShownInCoarse = !Fine("coarse"), IsShownInMedium = !Fine("medium"), IsShownInFine = !Fine("fine") };
                        var kind = (V.S(s, "shape") ?? "circle").ToLowerInvariant();
                        if (kind == "circle")
                        {
                            var rad = LengthUnits.ToFeet(V.S(s, "radius") ?? (V.S(s, "diameter") != null ? (LengthUnits.ToFeet(V.S(s, "diameter")) / 2).ToString(CultureInfo.InvariantCulture) : "0.25"));
                            foreach (var (a0, a1) in new[] { (0.0, Math.PI), (Math.PI, 2 * Math.PI) })
                            { var sc = fam.FamilyCreate.NewSymbolicCurve(Arc.Create(XYZ.Zero, rad, a0, a1, XYZ.BasisX, XYZ.BasisY), plane); sc.SetVisibility(visS); }
                        }
                        else if (kind == "line" && s.TryGetValue("points", out var pts))
                        {
                            var p = ((IEnumerable<object>)(pts is string ps ? Bimbridge.Protocol.Json.Parse(ps) : pts)).Select(Geom2.Pt).Select(x => new XYZ(LengthUnits.ToFeet(x[0].ToString(CultureInfo.InvariantCulture) + "mm"), LengthUnits.ToFeet(x[1].ToString(CultureInfo.InvariantCulture) + "mm"), 0)).ToList();
                            for (var i = 0; i + 1 < p.Count; i++) { var sc = fam.FamilyCreate.NewSymbolicCurve(Line.CreateBound(p[i], p[i + 1]), plane); sc.SetVisibility(visS); }
                        }
                        else if (kind == "text" && V.S(s, "text") is string txt)
                        {
                            var tt = new FilteredElementCollector(fam).OfClass(typeof(TextNoteType)).FirstElementId();
                            if (tt != ElementId.InvalidElementId) TextNote.Create(fam, planView.Id, XYZ.Zero, txt, tt);
                        }
                        built.Add(new Dictionary<string, object> { ["symbol"] = kind });
                    }
                    if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("family transaction rolled back: " + string.Join("; ", log.Errors));
                }
                fam.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
                r["saved"] = path;
                if (c.B("load", true))
                {
                    var f = fam.LoadFamily(c.Doc, new OverwriteValues());
                    r["loaded"] = f != null ? VoltaKit.Id(f) : null;
                }
            }
            finally { try { fam.Close(false); } catch (Exception) { } }
            r["built"] = built; r["state"] = ExecState.Committed;
            r["warnings"] = log.Warnings.Cast<object>().ToList();
            r["next"] = "family.validate_representation type=\"" + spec["name"] + "\" after placing one instance";
            return r;
        }

        private sealed class OverwriteValues : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = true; return true; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues) { source = FamilySource.Family; overwriteParameterValues = true; return true; }
        }

        private static Reference BackFace(GenericForm form)
        {
            var ge = form.get_Geometry(new Options { ComputeReferences = true });
            foreach (var o in ge)
                if (o is Solid s)
                    foreach (Face f in s.Faces)
                        if (f is PlanarFace pf && pf.FaceNormal.IsAlmostEqualTo(-XYZ.BasisZ)) return pf.Reference;
            foreach (var o in ge) if (o is Solid s2) foreach (Face f in s2.Faces) if (f is PlanarFace pf2) return pf2.Reference;
            return null;
        }

        // ------------------------------------------------------------------ representation per scale/detail

        public static Dictionary<string, object> ValidateRepresentation(VoltaContext c)
        {
            FamilyInstance fi = null;
            if (c.A.ContainsKey("id")) fi = c.Doc.GetElement(VoltaKit.ToId(c.S("id"))) as FamilyInstance;
            else if (c.S("type") is string tn) fi = new FilteredElementCollector(c.Doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().FirstOrDefault(x => string.Equals(x.Symbol.FamilyName, tn, StringComparison.OrdinalIgnoreCase) || string.Equals(x.Symbol.Name, tn, StringComparison.OrdinalIgnoreCase));
            if (fi == null) throw new ArgumentException("id= of a placed instance (or type= with one placed)");
            var scales = c.L("scales").Select(s => double.Parse(s, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).ToList();
            if (scales.Count == 1 && scales[0] == 0) scales = new List<double> { 10, 20, 25, 50, 75, 100 };
            var details = (c.S("detail") ?? "all") == "all" ? new[] { ViewDetailLevel.Coarse, ViewDetailLevel.Medium, ViewDetailLevel.Fine } : new[] { (ViewDetailLevel)Enum.Parse(typeof(ViewDetailLevel), c.S("detail"), true) };
            var views = new List<View>();
            var v = c.View(required: false) ?? c.Doc.ActiveView;
            views.Add(v);
            if ((c.S("orientation") ?? "all") == "all")
            {
                var v3 = new FilteredElementCollector(c.Doc).OfClass(typeof(View3D)).Cast<View3D>().FirstOrDefault(x => !x.IsTemplate && !x.IsPerspective);
                if (v3 != null) views.Add(v3);
                var sec = new FilteredElementCollector(c.Doc).OfClass(typeof(ViewSection)).Cast<ViewSection>().FirstOrDefault(x => !x.IsTemplate && fi.get_BoundingBox(x) != null);
                if (sec != null) views.Add(sec);
            }
            var samples = new List<FamilyVolta.Sample>();
            using (var t = new Transaction(c.Doc, DocumentTracker.TemporaryPrefix + " validate_representation"))
            {
                t.Start();
                try
                {
                    foreach (var view in views)
                    {
                        try { if (view.ViewTemplateId != ElementId.InvalidElementId) view.ViewTemplateId = ElementId.InvalidElementId; } catch (Exception) { }
                        foreach (var sc in scales)
                            foreach (var dl in details)
                            {
                                try { view.Scale = (int)sc; view.DetailLevel = dl; } catch (Exception) { continue; }
                                c.Doc.Regenerate();
                                var (sym, solid) = SplitBoxes(fi, view);
                                var kind = view is View3D ? "3d" : view is ViewSection ? "section" : view.ViewType == ViewType.CeilingPlan ? "rcp" : "plan";
                                samples.Add(new FamilyVolta.Sample { Scale = sc, Detail = dl.ToString().ToLowerInvariant(), ViewKind = kind, Orientation = kind, Symbol = sym, Solid = solid, HostFaceOffset = HostOffset(fi), Mirrored = fi.Mirrored && !fi.HandFlipped && !fi.FacingFlipped });
                            }
                    }
                }
                finally { t.RollBack(); }
            }
            var r = FamilyVolta.ValidateRepresentation(samples, null);
            r["instance"] = VoltaKit.Id(fi); r["family"] = fi.Symbol.FamilyName + " : " + fi.Symbol.Name; r["views"] = views.Select(x => (object)x.Name).ToList();
            r["note"] = "views were changed inside a rolled-back transaction; nothing was modified";
            return r;
        }

        private static (Box2?, Box2?) SplitBoxes(Element e, View v)
        {
            GeometryElement ge;
            try { ge = e.get_Geometry(new Options { View = v }); } catch (Exception) { return (null, null); }
            if (ge == null) return (null, null);
            var sym = new List<Box2>(); var sol = new List<Box2>();
            void Walk(GeometryElement g)
            {
                foreach (var o in g)
                {
                    if (o is GeometryInstance gi) { Walk(gi.GetInstanceGeometry()); continue; }
                    if (o is Curve cv) { var a = VoltaKit.ViewPt(cv.GetEndPoint(0), v); var b = VoltaKit.ViewPt(cv.GetEndPoint(1), v); sym.Add(new Box2(a[0], a[1], b[0], b[1])); }
                    else if (o is Solid s && s.Volume > 1e-9) { var bb = s.GetBoundingBox(); var tt = bb.Transform; var a = VoltaKit.ViewPt(tt.OfPoint(bb.Min), v); var b = VoltaKit.ViewPt(tt.OfPoint(bb.Max), v); sol.Add(new Box2(a[0], a[1], b[0], b[1])); }
                }
            }
            Walk(ge);
            return (sym.Count > 0 ? Box2.Union(sym) : (Box2?)null, sol.Count > 0 ? Box2.Union(sol) : (Box2?)null);
        }

        /// <summary>Signed distance from the back of the element to its host face along the face normal (negative = inside the host).</summary>
        public static double HostOffset(FamilyInstance fi)
        {
            try
            {
                if (fi.Host == null || fi.HostFace == null) return 0;
                if (!(fi.Host.GetGeometryObjectFromReference(fi.HostFace) is PlanarFace pf)) return 0;
                var bb = fi.get_BoundingBox(null); if (bb == null) return 0;
                var n = pf.FaceNormal; double min = double.MaxValue;
                foreach (var x in new[] { bb.Min.X, bb.Max.X }) foreach (var y in new[] { bb.Min.Y, bb.Max.Y }) foreach (var z in new[] { bb.Min.Z, bb.Max.Z })
                            min = Math.Min(min, (new XYZ(x, y, z) - pf.Origin).DotProduct(n));
                return min;
            }
            catch (Exception) { return 0; }
        }

        // ------------------------------------------------------------------ library enrichment (Revit background pass)

        public static Dictionary<string, object> Enrich(VoltaContext c)
        {
            var store = FamilyVolta.LibraryMeta.Default();
            var max = (int)c.N("max", 10);
            var pending = store.Values.Where(m => V.B(m, "pending_revit_pass") && File.Exists(V.S(m, "path") ?? "")).Take(max).ToList();
            var done = 0; var failed = new List<object>();
            foreach (var m in pending)
            {
                var path = V.S(m, "path");
                Document fam = null;
                try
                {
                    fam = c.App.Application.OpenDocumentFile(path);
                    var f = fam.OwnerFamily;
                    var cons = new FilteredElementCollector(fam).OfClass(typeof(ConnectorElement)).Cast<ConnectorElement>().ToList();
                    var forms = new FilteredElementCollector(fam).OfClass(typeof(GenericForm)).Cast<GenericForm>().ToList();
                    var symCurves = new FilteredElementCollector(fam).OfClass(typeof(CurveElement)).Count();
                    m["category"] = f.FamilyCategory?.Name ?? V.S(m, "category");
                    m["hosting"] = f.FamilyPlacementType.ToString();
                    m["connector_count"] = (long)cons.Count;
                    m["connectors"] = cons.GroupBy(x => x.Domain.ToString()).ToDictionary(g => g.Key, g => (object)(long)g.Count());
                    m["types_count"] = (long)fam.FamilyManager.Types.Size;
                    m["has_symbolic"] = symCurves > 0; m["solids"] = (long)forms.Count;
                    m["detail_levels"] = new Dictionary<string, object>
                    {
                        ["coarse"] = forms.Any(x => x.GetVisibility().IsShownInCoarse), ["medium"] = forms.Any(x => x.GetVisibility().IsShownInMedium), ["fine"] = forms.Any(x => x.GetVisibility().IsShownInFine),
                    };
                    var audit = new List<object>();
                    if (f.FamilyCategory != null && (f.FamilyCategory.Name.IndexOf("Electrical", StringComparison.OrdinalIgnoreCase) >= 0 || f.FamilyCategory.Name.IndexOf("Light", StringComparison.OrdinalIgnoreCase) >= 0) && cons.Count == 0) audit.Add("electrical family without connector");
                    if (forms.Count > 0 && forms.All(x => x.GetVisibility().IsShownInCoarse) && symCurves == 0) audit.Add("solids shown in coarse and no symbolic lines");
                    m["audit"] = audit; m["pending_revit_pass"] = false;
                    done++;
                }
                catch (Exception ex) { failed.Add(new Dictionary<string, object> { ["path"] = path, ["error"] = ex.Message }); m["pending_revit_pass"] = false; m["enrich_error"] = ex.Message; }
                finally { try { fam?.Close(false); } catch (Exception) { } }
            }
            store.Save();
            return new Dictionary<string, object> { ["enriched"] = (long)done, ["failed"] = failed, ["remaining"] = (long)store.Values.Count(m => V.B(m, "pending_revit_pass")) };
        }
    }
}
