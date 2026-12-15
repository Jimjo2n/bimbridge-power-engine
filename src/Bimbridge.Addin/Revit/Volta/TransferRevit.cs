// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.UI;
using Bimbridge.Engine.Volta;
using Bimbridge.Protocol;
using Wire = Autodesk.Revit.DB.Electrical.Wire;

namespace Bimbridge.Addin.Revit.Volta
{
    public static partial class VoltaRegistry
    {
        static partial void RegisterTransferImpl()
        {
            VoltaDispatch.Register("project.transfer", TransferRevit.TransferOp);
            VoltaDispatch.Register("project.diff", TransferRevit.Diff);
        }
    }

    /// <summary>Scope §6: transfer between two open models with dependencies, protected target edits and verification.</summary>
    public static class TransferRevit
    {
        private static readonly BuiltInCategory[] DefaultCats =
        {
            BuiltInCategory.OST_ElectricalFixtures, BuiltInCategory.OST_LightingFixtures, BuiltInCategory.OST_LightingDevices, BuiltInCategory.OST_ElectricalEquipment,
            BuiltInCategory.OST_DataDevices, BuiltInCategory.OST_CommunicationDevices, BuiltInCategory.OST_SecurityDevices, BuiltInCategory.OST_FireAlarmDevices, BuiltInCategory.OST_TelephoneDevices,
        };

        private static Document Doc(VoltaContext c, string key)
        {
            var s = c.S(key) ?? throw new ArgumentException(key + "=dN required (see docs)");
            return DocRegistry.Instance.Resolve(c.App, s) ?? c.App.Application.Documents.Cast<Document>().FirstOrDefault(d => string.Equals(d.Title, s, StringComparison.OrdinalIgnoreCase))
                   ?? throw new ArgumentException(key + ": document not open: " + s);
        }

        private static List<BuiltInCategory> Cats(VoltaContext c, Document d) { var l = VoltaKit.Categories(c.L("categories"), d).ToList(); return l.Count > 0 ? l : DefaultCats.ToList(); }

        public static string Hash(FamilyInstance fi)
        {
            var p = (fi.Location as LocationPoint)?.Point ?? XYZ.Zero;
            var rot = (fi.Location as LocationPoint)?.Rotation ?? 0;
            var vals = new List<string> { fi.Symbol.FamilyName, fi.Symbol.Name, R(p.X), R(p.Y), R(p.Z), R(rot) };
            foreach (var bip in new[] { BuiltInParameter.INSTANCE_ELEVATION_PARAM, BuiltInParameter.ALL_MODEL_MARK, BuiltInParameter.RBS_ELEC_CIRCUIT_NUMBER, BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS })
                vals.Add(fi.get_Parameter(bip)?.AsValueString() ?? fi.get_Parameter(bip)?.AsString() ?? "");
            return VersionedRecipes.Hash(string.Join("|", vals)).Substring(0, 16);
        }
        private static string R(double v) => Math.Round(v, 4).ToString(CultureInfo.InvariantCulture);

        private static List<FamilyInstance> Elements(Document d, List<BuiltInCategory> cats, IEnumerable<View> views)
        {
            var set = new Dictionary<long, FamilyInstance>();
            var vs = views?.ToList();
            if (vs != null && vs.Count > 0)
                foreach (var v in vs) foreach (var fi in new FilteredElementCollector(d, v.Id).WherePasses(new ElementMulticategoryFilter(cats)).OfType<FamilyInstance>()) set[Ids.ToLong(fi.Id)] = fi;
            else foreach (var fi in new FilteredElementCollector(d).WherePasses(new ElementMulticategoryFilter(cats)).WhereElementIsNotElementType().OfType<FamilyInstance>()) set[Ids.ToLong(fi.Id)] = fi;
            return set.Values.ToList();
        }

        private static Transfer.Item ItemOf(FamilyInstance fi, string baseline = null)
        {
            var p = (fi.Location as LocationPoint)?.Point ?? XYZ.Zero;
            string circuit = null;
            try { var s = fi.MEPModel?.GetElectricalSystems()?.FirstOrDefault(x => x.SystemType == ElectricalSystemType.PowerCircuit); if (s != null) circuit = s.PanelName + "-" + s.CircuitNumber; } catch (Exception) { }
            return new Transfer.Item
            {
                Key = fi.UniqueId, UniqueId = fi.UniqueId, Category = fi.Category?.Name, Family = fi.Symbol.FamilyName, Type = fi.Symbol.Name, Hash = Hash(fi), BaselineHash = baseline,
                Host = fi.Host != null ? fi.Host.UniqueId : null, Circuit = circuit, X = p.X, Y = p.Y, Z = p.Z, Kind = "element",
            };
        }

        private static string BaselinePath(Document target) => Path.Combine(VoltaPaths.Root, "transfer", System.Text.RegularExpressions.Regex.Replace(target.PathName.Length > 0 ? target.PathName : target.Title, @"[^\w\-.]+", "_") + ".baseline.json");

        private static Dictionary<string, string> LoadBaseline(Document target)
        {
            var p = BaselinePath(target);
            if (!File.Exists(p)) return null;
            var d = Json.Parse(File.ReadAllText(p)) as Dictionary<string, object>;
            return d?.ToDictionary(kv => kv.Key, kv => kv.Value as string);
        }

        private static void SaveBaseline(Document target, IEnumerable<FamilyInstance> all)
        {
            var p = BaselinePath(target); Directory.CreateDirectory(Path.GetDirectoryName(p));
            File.WriteAllText(p, Json.Write(all.ToDictionary(f => f.UniqueId, f => (object)Hash(f))));
        }

        private sealed class DupPolicy : IDuplicateTypeNamesHandler
        {
            private readonly bool _cancel;
            public DupPolicy(bool cancel) { _cancel = cancel; }
            public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args) => _cancel ? DuplicateTypeAction.Abort : DuplicateTypeAction.UseDestinationTypes;
        }

        public static Dictionary<string, object> TransferOp(VoltaContext c)
        {
            var src = Doc(c, "source"); var tgt = Doc(c, "target");
            if (src.Equals(tgt)) throw new ArgumentException("source and target are the same document");
            var cats = Cats(c, src);
            var sheets = c.L("sheets").Select(n => new FilteredElementCollector(src).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().FirstOrDefault(s => string.Equals(s.SheetNumber, n, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException("sheet not in source: " + n)).ToList();
            var views = sheets.SelectMany(s => s.GetAllPlacedViews().Select(id => (View)src.GetElement(id))).Where(v => v is ViewPlan || v is ViewSection || v is ViewDrafting).ToList();
            var srcEls = Elements(src, cats, views);
            var baseline = LoadBaseline(tgt);
            var tgtEls = Elements(tgt, cats, null);
            var srcItems = srcEls.Select(f => ItemOf(f)).ToList();
            var tgtItems = tgtEls.Select(f => ItemOf(f, baseline != null && baseline.TryGetValue(f.UniqueId, out var b) ? b : null)).ToList();
            var preview = Transfer.Preview(srcItems, tgtItems, null);
            preview["source"] = src.Title; preview["target"] = tgt.Title; preview["sheets"] = sheets.Select(s => (object)s.SheetNumber).ToList(); preview["views"] = (long)views.Count;
            preview["wires"] = (long)views.Sum(v => new FilteredElementCollector(src, v.Id).OfClass(typeof(Wire)).GetElementCount());
            preview["baseline"] = baseline == null ? "none (first transfer: target edits cannot be told apart yet; a baseline is saved after this transfer)" : "loaded";
            if (!c.Apply) return preview;

            var detail = (Dictionary<string, object>)preview["detail"];
            var copyKeys = new HashSet<string>(((List<object>)detail["copy"]).Cast<string>());
            var toCopy = srcEls.Where(f => copyKeys.Contains(f.UniqueId)).Select(f => f.Id).ToList();
            var opts = new CopyPasteOptions(); opts.SetDuplicateTypeNamesHandler(new DupPolicy((c.S("duplicate_types") ?? "use_destination") == "cancel"));
            var report = new Dictionary<string, object>();
            var map = new Dictionary<string, string>(); // source UniqueId → target UniqueId
            var log = new FailureLog();
            using (var tg = new TransactionGroup(tgt, DocumentTracker.TransactionPrefix + " project.transfer"))
            {
                tg.Start();
                try
                {
                    // 1) model elements
                    using (var t = new Transaction(tgt, DocumentTracker.TransactionPrefix + " transfer elements"))
                    {
                        t.Start(); FailureLog.Attach(t, log);
                        if (toCopy.Count > 0)
                        {
                            var newIds = ElementTransformUtils.CopyElements(src, toCopy, tgt, Transform.Identity, opts).ToList();
                            var copied = newIds.Select(id => tgt.GetElement(id)).OfType<FamilyInstance>().ToList();
                            foreach (var s in srcEls.Where(f => copyKeys.Contains(f.UniqueId)))
                            {
                                var sp = ((LocationPoint)s.Location).Point;
                                var m = copied.Where(x => x.Symbol.FamilyName == s.Symbol.FamilyName && x.Location is LocationPoint lp && lp.Point.DistanceTo(sp) < 0.01).FirstOrDefault();
                                if (m != null) { map[s.UniqueId] = m.UniqueId; copied.Remove(m); }
                            }
                        }
                        foreach (Dictionary<string, object> e in (List<object>)detail["equivalent"]) map[(string)e["source"]] = (string)e["target"];
                        t.Commit();
                    }
                    // 2) circuits: rebuilt by membership, panel matched by name
                    var circuits = 0L; var circuitIssues = new List<object>();
                    using (var t = new Transaction(tgt, DocumentTracker.TransactionPrefix + " transfer circuits"))
                    {
                        t.Start(); FailureLog.Attach(t, log);
                        var srcSystems = ElectricalRevit.Circuits(src).Where(s => { foreach (Element e in s.Elements) if (map.ContainsKey(e.UniqueId)) return true; return false; }).ToList();
                        var tgtPanels = new FilteredElementCollector(tgt).OfCategory(BuiltInCategory.OST_ElectricalEquipment).WhereElementIsNotElementType().OfType<FamilyInstance>().ToList();
                        foreach (var s in srcSystems)
                        {
                            var ids = new List<ElementId>();
                            foreach (Element e in s.Elements) if (map.TryGetValue(e.UniqueId, out var u) && tgt.GetElement(u) is FamilyInstance fi && (fi.MEPModel?.GetElectricalSystems()?.Count ?? 0) == 0) ids.Add(fi.Id);
                            if (ids.Count == 0) continue;
                            try
                            {
                                var ns = ElectricalSystem.Create(tgt, ids, ElectricalSystemType.PowerCircuit);
                                var panel = tgtPanels.FirstOrDefault(p => string.Equals(ElectricalRevit.PanelName(p), s.PanelName, StringComparison.OrdinalIgnoreCase));
                                if (panel != null) ns.SelectPanel(panel); else circuitIssues.Add(new Dictionary<string, object> { ["circuit"] = s.PanelName + "-" + s.CircuitNumber, ["issue"] = "panel not in target" });
                                circuits++;
                            }
                            catch (Exception ex) { circuitIssues.Add(new Dictionary<string, object> { ["circuit"] = s.PanelName + "-" + s.CircuitNumber, ["issue"] = ex.Message }); }
                        }
                        t.Commit();
                    }
                    report["circuits_rebuilt"] = circuits; report["circuit_issues"] = circuitIssues;
                    // 3) views, view-specific annotations (tags, dimensions, wires), sheets and viewports
                    var sheetRows = new List<object>();
                    using (var t = new Transaction(tgt, DocumentTracker.TransactionPrefix + " transfer views and sheets"))
                    {
                        t.Start(); FailureLog.Attach(t, log);
                        foreach (var sh in sheets)
                        {
                            var tsh = new FilteredElementCollector(tgt).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().FirstOrDefault(x => x.SheetNumber == sh.SheetNumber);
                            if (tsh == null)
                            {
                                var tbSrc = new FilteredElementCollector(src, sh.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).OfType<FamilyInstance>().FirstOrDefault();
                                var tbType = tbSrc == null ? ElementId.InvalidElementId : new FilteredElementCollector(tgt).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType().OfType<FamilySymbol>()
                                    .FirstOrDefault(s => s.FamilyName == tbSrc.Symbol.FamilyName && s.Name == tbSrc.Symbol.Name)?.Id ?? ElementId.InvalidElementId;
                                if (tbType == ElementId.InvalidElementId && tbSrc != null) tbType = ElementTransformUtils.CopyElements(src, new List<ElementId> { tbSrc.Symbol.Id }, tgt, null, opts).FirstOrDefault() ?? ElementId.InvalidElementId;
                                tsh = ViewSheet.Create(tgt, tbType);
                                tsh.SheetNumber = sh.SheetNumber; tsh.Name = sh.Name;
                            }
                            var vpRows = new List<object>();
                            foreach (var vp in new FilteredElementCollector(src, sh.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
                            {
                                var sv = (View)src.GetElement(vp.ViewId);
                                var tv = MatchOrCreateView(src, tgt, sv, opts);
                                if (tv == null) { vpRows.Add(new Dictionary<string, object> { ["view"] = sv.Name, ["issue"] = "view type not transferable" }); continue; }
                                // view-specific content copied view → view (keeps dimension references to elements copied above when they resolve)
                                var vs = new FilteredElementCollector(src, sv.Id).WhereElementIsNotElementType().Where(e => e.OwnerViewId == sv.Id && !(e is View) && e.Category != null).Select(e => e.Id).ToList();
                                var copiedAnn = 0;
                                if (vs.Count > 0)
                                    try { copiedAnn = ElementTransformUtils.CopyElements(sv, vs, tv, Transform.Identity, opts).Count; }
                                    catch (Exception ex) { vpRows.Add(new Dictionary<string, object> { ["view"] = sv.Name, ["issue"] = "annotations: " + ex.Message }); }
                                if (!new FilteredElementCollector(tgt, tsh.Id).OfClass(typeof(Viewport)).Cast<Viewport>().Any(x => x.ViewId == tv.Id) && Viewport.CanAddViewToSheet(tgt, tsh.Id, tv.Id))
                                {
                                    var nvp = Viewport.Create(tgt, tsh.Id, tv.Id, vp.GetBoxCenter());
                                    try { nvp.ChangeTypeId(MatchType(src, tgt, vp.GetTypeId())); } catch (Exception) { }
                                }
                                vpRows.Add(new Dictionary<string, object> { ["view"] = sv.Name, ["annotations"] = (long)copiedAnn });
                            }
                            sheetRows.Add(new Dictionary<string, object> { ["sheet"] = sh.SheetNumber, ["viewports"] = vpRows });
                        }
                        t.Commit();
                    }
                    report["sheets"] = sheetRows;
                    tg.Assimilate();
                }
                catch (Exception ex)
                {
                    if (tg.HasStarted() && !tg.HasEnded()) tg.RollBack();
                    report["error"] = ex.Message;
                }
            }
            // verification against the source and the protected target items
            var after = Elements(tgt, cats, null).Select(f => ItemOf(f)).ToList();
            var protectedBefore = tgtItems.Where(t => t.BaselineHash != null && t.Hash != t.BaselineHash).ToList();
            var verify = Transfer.Verify(srcItems, after, map, protectedBefore);
            var rolled = report.ContainsKey("error");
            var receipt = VerifiedReceipt.Decide("committed", rolled ? "rolled_back" : "assimilated", null,
                map.Select(kv => new VerifiedReceipt.PostCondition { Id = kv.Key, Kind = "exists_in_target", Holds = tgt.GetElement(kv.Value) != null }).ToList());
            if (!rolled) SaveBaseline(tgt, Elements(tgt, cats, null));
            return new Dictionary<string, object> { ["preview"] = preview, ["result"] = report, ["verify"] = verify, ["state"] = receipt["state"], ["receipt"] = receipt, ["warnings"] = log.Warnings.Take(30).Cast<object>().ToList() };
        }

        private static ElementId MatchType(Document src, Document tgt, ElementId srcType)
        {
            var st = src.GetElement(srcType) as ElementType; if (st == null) return srcType;
            return new FilteredElementCollector(tgt).OfClass(st.GetType()).Cast<ElementType>().FirstOrDefault(x => x.Name == st.Name)?.Id ?? srcType;
        }

        private static View MatchOrCreateView(Document src, Document tgt, View sv, CopyPasteOptions opts)
        {
            var existing = new FilteredElementCollector(tgt).OfClass(sv.GetType()).Cast<View>().FirstOrDefault(v => !v.IsTemplate && v.Name == sv.Name);
            if (existing != null) return existing;
            if (sv is ViewDrafting) return tgt.GetElement(ElementTransformUtils.CopyElements(src, new List<ElementId> { sv.Id }, tgt, null, opts).First()) as View;
            if (sv is ViewPlan vp && vp.GenLevel != null)
            {
                var level = new FilteredElementCollector(tgt).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == vp.GenLevel.Name) ?? new FilteredElementCollector(tgt).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => Math.Abs(l.Elevation - vp.GenLevel.Elevation)).FirstOrDefault();
                var vft = new FilteredElementCollector(tgt).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(x => x.ViewFamily == (vp.ViewType == ViewType.CeilingPlan ? ViewFamily.CeilingPlan : ViewFamily.FloorPlan));
                if (level == null || vft == null) return null;
                var nv = ViewPlan.Create(tgt, vft.Id, level.Id);
                try { nv.Name = sv.Name; } catch (Exception) { }
                nv.Scale = sv.Scale;
                if (sv.CropBoxActive) { nv.CropBoxActive = true; nv.CropBox = sv.CropBox; nv.CropBoxVisible = sv.CropBoxVisible; }
                var tmplName = sv.ViewTemplateId != ElementId.InvalidElementId ? src.GetElement(sv.ViewTemplateId)?.Name : null;
                if (tmplName != null) { var tt = new FilteredElementCollector(tgt).OfClass(typeof(View)).Cast<View>().FirstOrDefault(v => v.IsTemplate && v.Name == tmplName); if (tt != null) nv.ViewTemplateId = tt.Id; }
                return nv;
            }
            if (sv is ViewSection vs)
            {
                var vft = new FilteredElementCollector(tgt).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(x => x.ViewFamily == ViewFamily.Section);
                if (vft == null) return null;
                var box = vs.CropBox;
                var nv = ViewSection.CreateSection(tgt, vft.Id, box);
                try { nv.Name = sv.Name; } catch (Exception) { }
                nv.Scale = sv.Scale;
                return nv;
            }
            return null;
        }

        public static Dictionary<string, object> Diff(VoltaContext c)
        {
            var src = Doc(c, "source"); var tgt = Doc(c, "target");
            var cats = Cats(c, src);
            Dictionary<string, (string, string)> Snap(Document d) => Elements(d, cats, null).GroupBy(f => f.UniqueId).ToDictionary(g => g.Key, g => (g.First().Category?.Name ?? "?", Hash(g.First())));
            var a = Snap(src); var b = Snap(tgt);
            // models that are not copies of each other share no UniqueIds: fall back to family/type/location keys
            var shared = a.Keys.Count(b.ContainsKey);
            if (shared < Math.Min(a.Count, b.Count) / 10)
            {
                Dictionary<string, (string, string)> ByPlace(Document d) => Elements(d, cats, null).GroupBy(f => f.Symbol.FamilyName + ":" + f.Symbol.Name + "@" + Place(f)).ToDictionary(g => g.Key, g => (g.First().Category?.Name ?? "?", Hash(g.First())));
                a = ByPlace(src); b = ByPlace(tgt);
            }
            var r = Bimbridge.Engine.Qa.ModelDiff.Compare(a.ToDictionary(kv => kv.Key, kv => (kv.Value.Item1, kv.Value.Item2)), b.ToDictionary(kv => kv.Key, kv => (kv.Value.Item1, kv.Value.Item2)));
            List<string> Names<T>(Document d) where T : View => new FilteredElementCollector(d).OfClass(typeof(T)).Cast<T>().Where(v => !v.IsTemplate).Select(v => v is ViewSheet s ? s.SheetNumber : v.Name).ToList();
            var sa = Names<ViewSheet>(src); var sb = Names<ViewSheet>(tgt);
            r["sheets_only_in_source"] = sa.Except(sb).Cast<object>().ToList(); r["sheets_only_in_target"] = sb.Except(sa).Cast<object>().ToList();
            var va = Names<ViewPlan>(src); var vb = Names<ViewPlan>(tgt);
            r["plans_only_in_source"] = va.Except(vb).Take(100).Cast<object>().ToList(); r["plans_only_in_target"] = vb.Except(va).Take(100).Cast<object>().ToList();
            var fa = new FilteredElementCollector(src).OfClass(typeof(Family)).Select(f => f.Name).ToList(); var fb = new FilteredElementCollector(tgt).OfClass(typeof(Family)).Select(f => f.Name).ToList();
            r["families_only_in_source"] = fa.Except(fb).Take(100).Cast<object>().ToList();
            var ca = ElectricalRevit.Circuits(src).Select(s => s.PanelName + "-" + s.CircuitNumber).ToList(); var cb = ElectricalRevit.Circuits(tgt).Select(s => s.PanelName + "-" + s.CircuitNumber).ToList();
            r["circuits_only_in_source"] = ca.Except(cb).Take(100).Cast<object>().ToList(); r["circuits_only_in_target"] = cb.Except(ca).Take(100).Cast<object>().ToList();
            var ta = new FilteredElementCollector(src).OfClass(typeof(View)).Cast<View>().Where(v => v.IsTemplate).Select(v => v.Name).ToList(); var tb = new FilteredElementCollector(tgt).OfClass(typeof(View)).Cast<View>().Where(v => v.IsTemplate).Select(v => v.Name).ToList();
            r["view_templates_only_in_source"] = ta.Except(tb).Cast<object>().ToList();
            r["key"] = shared >= Math.Min(a.Count, b.Count) / 10 ? "UniqueId" : "family:type@location";
            return r;
        }

        private static string Place(FamilyInstance f) { var p = (f.Location as LocationPoint)?.Point ?? XYZ.Zero; return R(Math.Round(p.X, 2)) + "," + R(Math.Round(p.Y, 2)) + "," + R(Math.Round(p.Z, 2)); }
    }
}
