// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Bimbridge.Engine.Volta;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit.Volta
{
    public static partial class VoltaRegistry
    {
        static partial void RegisterRuntimeImpl()
        {
            VoltaDispatch.Register("cache.status", RuntimeRevit.CacheStatus);
            VoltaDispatch.Register("cache.refresh", RuntimeRevit.CacheRefresh);
            VoltaDispatch.Register("selection.save", RuntimeRevit.SelectionSave);
            VoltaDispatch.Register("selection.list", c => new Dictionary<string, object> { ["selections"] = NamedSelections.Shared.List(c.DocKey) });
            foreach (var b in new[] { "batch.create", "batch.update", "batch.connect", "batch.annotate", "batch.validate" }) VoltaDispatch.Register(b, RuntimeRevit.Batch);
            VoltaDispatch.Register("ui.active_command", RuntimeRevit.ActiveCommand);
            VoltaDispatch.Register("ui.resolve_dialog", RuntimeRevit.ResolveDialog);
            VoltaDispatch.Register("checkpoint.create", RuntimeRevit.CheckpointCreate);
            VoltaDispatch.Register("checkpoint.compare", RuntimeRevit.CheckpointCompare);
            VoltaDispatch.Register("checkpoint.restore", RuntimeRevit.CheckpointRestore);
        }
    }

    /// <summary>DocumentChanged → incremental cache invalidation (scope §8.1).</summary>
    public static class CacheHook
    {
        public static void OnChanged(Document doc, DocumentChangedEventArgs e)
        {
            var key = DocRegistry.Instance.IdOf(doc) ?? doc.PathName;
            var cache = DocCache.For(key);
            var mod = e.GetModifiedElementIds(); var del = e.GetDeletedElementIds(); var add = e.GetAddedElementIds();
            var cats = new HashSet<string>(); var types = new List<long>(); var links = false;
            foreach (var id in mod.Concat(add).Take(300))
            {
                var el = doc.GetElement(id); if (el == null) continue;
                if (el.Category != null) cats.Add(el.Category.Name);
                if (el is ElementType) types.Add(Ids.ToLong(id));
                if (el is RevitLinkInstance || el is RevitLinkType || el is ImportInstance) links = true;
            }
            cache.Invalidate(mod.Select(Ids.ToLong).ToList(), del.Select(Ids.ToLong).ToList(), add.Select(Ids.ToLong).ToList(), cats, links, types);
        }
    }

    /// <summary>Dialogs shown by Revit: recorded for ui.dialogs; answered only when a policy for that dialog id was set (never "accept all").</summary>
    public static class DialogMonitor
    {
        private static readonly object Lock = new object();
        private static readonly List<Dictionary<string, object>> Recent = new List<Dictionary<string, object>>();
        private static readonly Dictionary<string, (int result, bool persist)> Policies = new Dictionary<string, (int, bool)>(StringComparer.OrdinalIgnoreCase);

        public static void OnShowing(object sender, DialogBoxShowingEventArgs e)
        {
            try
            {
                var id = e.DialogId ?? "";
                var msg = (e as TaskDialogShowingEventArgs)?.Message ?? (e as MessageBoxShowingEventArgs)?.Message;
                var d = DialogPolicy.Classify(id, id, msg);
                var row = new Dictionary<string, object> { ["dialog"] = id, ["message"] = msg, ["utc"] = DateTime.UtcNow.ToString("o"), ["reason"] = d.Reason, ["actions"] = d.Actions.Cast<object>().ToList() };
                (int result, bool persist) pol = default; var has = false;
                lock (Lock)
                {
                    if (Policies.TryGetValue(id, out pol)) { has = true; if (!pol.persist) Policies.Remove(id); }
                    Recent.Add(row); if (Recent.Count > 50) Recent.RemoveAt(0);
                }
                if (has) { e.OverrideResult(pol.result); row["answered"] = pol.result; }
            }
            catch (Exception) { }
        }

        public static List<object> List() { lock (Lock) return Recent.Cast<object>().ToList(); }
        public static void SetPolicy(string dialogId, int result, bool persist) { lock (Lock) Policies[dialogId] = (result, persist); }
        public static Dictionary<string, object> PolicyList() { lock (Lock) return Policies.ToDictionary(kv => kv.Key, kv => (object)new Dictionary<string, object> { ["result"] = (long)kv.Value.result, ["persist"] = kv.Value.persist }); }

        public static int ResultOf(string action)
        {
            switch ((action ?? "").ToLowerInvariant())
            {
                case "ok": case "accept": case "accept_deletion": case "use_destination_types": case "overwrite": return 1;
                case "cancel": case "cancel_command": return 2;
                case "yes": return 6;
                case "no": case "keep": return 7;
                case "close": return 8;
                default: throw new ArgumentException("action must be ok, cancel, yes, no, close, use_destination_types, overwrite, keep or accept_deletion");
            }
        }
    }

    public static class RuntimeRevit
    {
        public static Dictionary<string, object> CacheStatus(VoltaContext c) => new Dictionary<string, object>
        {
            ["doc"] = DocCache.For(c.DocKey).Status(), ["documents"] = DocCache.Caches.Select(x => (object)x.Doc).ToList(),
        };

        public static Dictionary<string, object> CacheRefresh(VoltaContext c)
        {
            var cache = DocCache.For(c.DocKey);
            var since = (long)c.N("since", -1);
            var r = new Dictionary<string, object> { ["revision"] = cache.Revision };
            if (since >= 0) r["changes"] = cache.ChangesSince(since);
            if (!c.B("changed_only", true)) { cache.Clear(); r["cleared"] = true; }
            r["status"] = cache.Status();
            return r;
        }

        public static Dictionary<string, object> SelectionSave(VoltaContext c)
        {
            var name = c.S("selection") ?? c.S("as") ?? throw new ArgumentException("selection=$name (the verb name= is reserved; the bridge maps name=$x)");
            List<string> ids;
            if (c.A.ContainsKey("ids")) ids = c.Ids().Select(VoltaKit.Id).ToList();
            else if (c.S("category") != null)
            {
                var cats = VoltaKit.Categories(c.L("category"), c.Doc).ToList();
                var v = c.View(required: false);
                var col = v != null ? new FilteredElementCollector(c.Doc, v.Id) : new FilteredElementCollector(c.Doc);
                ids = col.WherePasses(new ElementMulticategoryFilter(cats)).WhereElementIsNotElementType().Select(e => VoltaKit.Id(e)).ToList();
            }
            else
            {
                var ui = c.App.ActiveUIDocument;
                ids = ui?.Selection.GetElementIds().Select(VoltaKit.Id).ToList() ?? new List<string>();
            }
            var s = NamedSelections.Shared.Put(name, c.DocKey, c.Revision, ids, c.S("kind") ?? "elements", c.S("category"));
            return new Dictionary<string, object> { ["selection"] = "$" + s.Name, ["count"] = (long)s.Ids.Count, ["revision"] = s.Revision, ["doc"] = c.DocKey };
        }

        public static Dictionary<string, object> ActiveCommand(VoltaContext c)
        {
            var doc = c.Doc;
            var editMode = false; string detail = null;
            try { editMode = doc.IsFamilyDocument == false && doc.IsModifiable; detail = doc.IsModifiable ? "a transaction is open (edit mode or command in progress)" : null; } catch (Exception) { }
            var dialogs = DialogMonitor.List();
            var diag = DialogPolicy.Classify(null, null, null, null, editMode);
            return new Dictionary<string, object>
            {
                ["status"] = diag.Status, ["reason"] = diag.Reason, ["detail"] = detail, ["active_view"] = c.App.ActiveUIDocument?.ActiveView?.Name,
                ["recent_dialogs"] = dialogs.Skip(Math.Max(0, dialogs.Count - 5)).ToList(), ["dialog_policies"] = DialogMonitor.PolicyList(),
                ["note"] = "Revit does not expose the running command; a modal dialog that blocks Revit is reported by ui.dialogs from outside Revit",
            };
        }

        public static Dictionary<string, object> ResolveDialog(VoltaContext c)
        {
            var id = c.S("dialog") ?? throw new ArgumentException("dialog=<DialogId>, from ui.dialogs");
            var res = DialogMonitor.ResultOf(c.S("action"));
            var r = new Dictionary<string, object> { ["dialog"] = id, ["action"] = c.S("action"), ["result_code"] = (long)res, ["persist"] = c.B("persist") };
            if (!c.Apply) return r;
            DialogMonitor.SetPolicy(id, res, c.B("persist"));
            r["state"] = ExecState.Committed;
            r["note"] = "the policy answers the next time this dialog appears" + (c.B("persist") ? " (every time)" : " (once)");
            return r;
        }

        // ------------------------------------------------------------------ batch operations (scope §8.2)

        public static Dictionary<string, object> Batch(VoltaContext c)
        {
            var kind = c.Verb.Substring("batch.".Length);
            var items = VoltaKit.Dicts(c.A, "items");
            if (kind == "validate")
            {
                var ids = c.Ids(); var res = new AuditResult { Total = ids.Count };
                foreach (var id in ids)
                {
                    var e = c.Doc.GetElement(id);
                    if (e == null) { res.Add(VoltaKit.Id(id), "missing"); continue; }
                    if (e is FamilyInstance fi)
                    {
                        if (fi.Host == null && fi.Symbol.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBasedHosted) res.Add(VoltaKit.Id(id), "host_missing");
                        var cm = fi.MEPModel?.ConnectorManager;
                        if (cm != null) foreach (Connector con in cm.Connectors) if (con.Domain == Domain.DomainElectrical && !con.IsConnected) { res.Add(VoltaKit.Id(id), "connector_unconnected"); break; }
                        foreach (var p in c.L("required")) { var par = fi.LookupParameter(p); if (par == null || !par.HasValue || (par.StorageType == StorageType.String && string.IsNullOrWhiteSpace(par.AsString()))) res.Add(VoltaKit.Id(id), "missing_parameter", ("parameter", p)); }
                    }
                }
                return res.ToDict();
            }
            if (items.Count == 0) throw new ArgumentException("items=[…] required");
            var spec = BatchSpec.From(c.A);
            var r = new Dictionary<string, object> { ["items"] = (long)items.Count, ["policy"] = spec.ToDict(), ["units"] = (long)spec.Units(items.Count).Count };
            if (!c.Apply) { r["sample"] = items.Take(3).Cast<object>().ToList(); return r; }
            var regenerations = 0L;
            var symbols = new Dictionary<string, FamilySymbol>(StringComparer.OrdinalIgnoreCase);
            FamilySymbol Sym(string spec2)
            {
                if (symbols.TryGetValue(spec2, out var s)) return s;
                var parts = spec2.Split(new[] { " : ", ":" }, StringSplitOptions.None);
                s = new FilteredElementCollector(c.Doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().FirstOrDefault(x => parts.Length >= 2 ? x.FamilyName == parts[0].Trim() && x.Name == parts[1].Trim() : x.Name == spec2 || x.FamilyName == spec2)
                    ?? throw new ArgumentException("type not loaded: " + spec2);
                if (!s.IsActive) s.Activate();
                return symbols[spec2] = s;
            }
            var res2 = BatchRunner.Run(kind, spec, items.Count, (unit, cont) =>
            {
                var ur = new BatchRunner.UnitResult();
                var log = new FailureLog();
                using (var t = new Transaction(c.Doc, DocumentTracker.TransactionPrefix + " batch." + kind + " " + unit.First() + "-" + unit.Last()))
                {
                    t.Start(); FailureLog.Attach(t, log);
                    foreach (var i in unit)
                    {
                        var it = items[i];
                        try
                        {
                            switch (kind)
                            {
                                case "create":
                                {
                                    var sym = Sym(V.S(it, "type"));
                                    var at = Geom2.Pt(it["at"]);
                                    var lvl = V.S(it, "level") is string ln ? new FilteredElementCollector(c.Doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == ln || VoltaKit.Id(l) == ln) : null;
                                    var p = new XYZ(at[0], at[1], at.Length > 2 ? at[2] : 0);
                                    var fi = lvl != null ? c.Doc.Create.NewFamilyInstance(p, sym, lvl, Autodesk.Revit.DB.Structure.StructuralType.NonStructural) : c.Doc.Create.NewFamilyInstance(p, sym, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                                    var rot = V.N(it, "rotation");
                                    if (Math.Abs(rot) > 1e-9) ElementTransformUtils.RotateElement(c.Doc, fi.Id, Line.CreateBound(p, p + XYZ.BasisZ), rot * Math.PI / 180);
                                    if (it.TryGetValue("params", out var ps) && ps is Dictionary<string, object> pd) SetParams(fi, pd);
                                    break;
                                }
                                case "update":
                                {
                                    var e = c.Doc.GetElement(VoltaKit.ToId(V.S(it, "id"))) ?? throw new ArgumentException("element not found");
                                    if (it.TryGetValue("params", out var ps) && ps is Dictionary<string, object> pd) SetParams(e, pd);
                                    if (V.S(it, "type") is string ty && e is FamilyInstance fi) fi.Symbol = Sym(ty);
                                    break;
                                }
                                case "connect":
                                {
                                    var ids = V.Strs(it, "ids").Select(VoltaKit.ToId).ToList();
                                    var sys = ElectricalSystem.Create(c.Doc, ids, ElectricalSystemType.PowerCircuit);
                                    if (V.S(it, "panel") is string pn) sys.SelectPanel(ElectricalRevit.FindPanel(c.Doc, pn));
                                    break;
                                }
                                case "annotate":
                                {
                                    var e = c.Doc.GetElement(VoltaKit.ToId(V.S(it, "id"))) ?? throw new ArgumentException("element not found");
                                    var v = VoltaKit.FindView(c.Doc, V.S(it, "view") ?? c.S("view") ?? "") ?? c.Doc.ActiveView;
                                    var bb = e.get_BoundingBox(v); var at = bb != null ? (bb.Min + bb.Max) / 2 : ((e.Location as LocationPoint)?.Point ?? XYZ.Zero);
                                    var tag = IndependentTag.Create(c.Doc, v.Id, new Reference(e), V.B(it, "leader"), TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, at);
                                    if (V.S(it, "tag_type") is string tt) { var tsym = Sym(tt); tag.ChangeTypeId(tsym.Id); }
                                    break;
                                }
                                default: throw new ArgumentException("unknown batch " + kind);
                            }
                            ur.Applied++;
                            if (spec.Regenerate == "each") { c.Doc.Regenerate(); regenerations++; }
                        }
                        catch (Exception ex)
                        {
                            ur.Failures.Add((i, ex.Message));
                            if (!cont) break;
                        }
                    }
                    if (ur.Failures.Count > 0 && !cont) { t.RollBack(); ur.Applied = 0; return ur; }
                    if (spec.Regenerate == "end") regenerations++;
                    ur.Committed = t.Commit() == TransactionStatus.Committed;
                    if (!ur.Committed) ur.Applied = 0;
                }
                return ur;
            });
            foreach (var kv in res2) r[kv.Key] = kv.Value;
            r["regenerations"] = regenerations;
            return r;
        }

        private static void SetParams(Element e, Dictionary<string, object> pd)
        {
            foreach (var kv in pd)
            {
                var p = e.LookupParameter(kv.Key) ?? throw new ArgumentException("parameter not found: " + kv.Key);
                if (p.IsReadOnly) throw new ArgumentException("parameter is read-only: " + kv.Key);
                var s = Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
                switch (p.StorageType)
                {
                    case StorageType.String: p.Set(s); break;
                    case StorageType.Integer: p.Set(kv.Value is bool b ? (b ? 1 : 0) : int.Parse(s, CultureInfo.InvariantCulture)); break;
                    case StorageType.Double: if (!p.SetValueString(s)) p.Set(double.Parse(s, CultureInfo.InvariantCulture)); break;
                    case StorageType.ElementId: p.Set(VoltaKit.ToId(s)); break;
                }
            }
        }

        // ------------------------------------------------------------------ checkpoints (scope §10.3)

        private static Dictionary<string, string> Fingerprints(VoltaContext c, out Dictionary<string, Dictionary<string, object>> state)
        {
            var cats = VoltaKit.Categories(c.L("categories"), c.Doc).ToList();
            var col = new FilteredElementCollector(c.Doc).WhereElementIsNotElementType();
            if (cats.Count > 0) col = col.WherePasses(new ElementMulticategoryFilter(cats));
            else col = col.WherePasses(new ElementMulticategoryFilter(new List<BuiltInCategory> { BuiltInCategory.OST_ElectricalFixtures, BuiltInCategory.OST_LightingFixtures, BuiltInCategory.OST_LightingDevices, BuiltInCategory.OST_ElectricalEquipment, BuiltInCategory.OST_Wire, BuiltInCategory.OST_ElectricalCircuit, BuiltInCategory.OST_Dimensions, BuiltInCategory.OST_TextNotes }));
            var fp = new Dictionary<string, string>(); state = new Dictionary<string, Dictionary<string, object>>();
            foreach (var e in col)
            {
                var st = new Dictionary<string, object> { ["type"] = Ids.ToLong(e.GetTypeId()) };
                if (e.Location is LocationPoint lp) { st["x"] = lp.Point.X; st["y"] = lp.Point.Y; st["z"] = lp.Point.Z; try { st["rot"] = lp.Rotation; } catch (Exception) { } }
                foreach (Parameter p in e.Parameters)
                {
                    if (p.IsReadOnly || p.Definition == null || p.StorageType == StorageType.None) continue;
                    if (p.StorageType == StorageType.String) st["p:" + p.Definition.Name] = p.AsString();
                    else if (p.StorageType == StorageType.Double) st["p:" + p.Definition.Name] = p.AsDouble();
                    else if (p.StorageType == StorageType.Integer) st["p:" + p.Definition.Name] = (long)p.AsInteger();
                }
                var key = e.UniqueId;
                state[key] = st;
                fp[key] = VersionedRecipes.Hash(Json.Write(st)).Substring(0, 16);
            }
            return fp;
        }

        public static Dictionary<string, object> CheckpointCreate(VoltaContext c)
        {
            var name = c.S("checkpoint") ?? c.S("as") ?? throw new ArgumentException("checkpoint=<name>");
            var fp = Fingerprints(c, out var state);
            string backup = null; var notes = new List<object>();
            if (c.B("backup", true) && !c.Doc.IsWorkshared && !string.IsNullOrEmpty(c.Doc.PathName) && File.Exists(c.Doc.PathName))
            {
                if (c.Doc.IsModified) notes.Add("document has unsaved changes: the backup copy is the last saved file, not the current state; element restore uses the stored values");
                var dir = Path.Combine(VoltaPaths.Root, "checkpoints", "files"); Directory.CreateDirectory(dir);
                backup = Path.Combine(dir, Path.GetFileNameWithoutExtension(c.Doc.PathName) + "__" + name + Path.GetExtension(c.Doc.PathName));
                File.Copy(c.Doc.PathName, backup, true);
            }
            else if (c.Doc.IsWorkshared) notes.Add("workshared model: no file copy (central is shared); restore is by elements and journal");
            var store = CheckpointStore.Default();
            var r = store.Create(name, c.DocKey, fp, c.Revision, backup, c.Doc.IsWorkshared);
            var stPath = Path.Combine(VoltaPaths.Root, "checkpoints", System.Text.RegularExpressions.Regex.Replace(c.DocKey, @"[^\w\-.]+", "_") + "__" + System.Text.RegularExpressions.Regex.Replace(name, @"[^\w\-.]+", "_") + ".state.json");
            File.WriteAllText(stPath, Json.Write(state.ToDictionary(kv => kv.Key, kv => (object)kv.Value)));
            r["notes"] = notes;
            return r;
        }

        public static Dictionary<string, object> CheckpointCompare(VoltaContext c)
        {
            var name = c.S("checkpoint") ?? throw new ArgumentException("checkpoint=<name>");
            var cp = CheckpointStore.Default().Load(c.DocKey, name) ?? throw new ArgumentException("checkpoint not found: " + name);
            var fp = Fingerprints(c, out _);
            return CheckpointStore.Compare(cp, fp);
        }

        public static Dictionary<string, object> CheckpointRestore(VoltaContext c)
        {
            var name = c.S("checkpoint") ?? throw new ArgumentException("checkpoint=<name>");
            var cp = CheckpointStore.Default().Load(c.DocKey, name) ?? throw new ArgumentException("checkpoint not found: " + name);
            var fp = Fingerprints(c, out _);
            var cmp = CheckpointStore.Compare(cp, fp);
            if (!c.Apply) return cmp;
            var stPath = Path.Combine(VoltaPaths.Root, "checkpoints", System.Text.RegularExpressions.Regex.Replace(c.DocKey, @"[^\w\-.]+", "_") + "__" + System.Text.RegularExpressions.Regex.Replace(name, @"[^\w\-.]+", "_") + ".state.json");
            var state = File.Exists(stPath) ? (Dictionary<string, object>)Json.Parse(File.ReadAllText(stPath)) : new Dictionary<string, object>();
            long reverted = 0, deleted = 0; var failed = new List<object>();
            var (ok, log) = VoltaKit.Tx(c.Doc, "checkpoint.restore " + name, () =>
            {
                if (c.B("delete_added", true))
                {
                    var ids = ((List<object>)cmp["added_since"]).Cast<string>().Select(u => c.Doc.GetElement(u)?.Id).Where(x => x != null).ToList();
                    if (ids.Count > 0) { c.Doc.Delete(ids); deleted = ids.Count; }
                }
                if (c.B("revert_modified", true))
                    foreach (var u in ((List<object>)cmp["modified_since"]).Cast<string>())
                    {
                        var e = c.Doc.GetElement(u); if (e == null || !(state.TryGetValue(u, out var so) && so is Dictionary<string, object> st)) continue;
                        try
                        {
                            var typeId = Ids.ToId((long)Geom2.D(st["type"]));
                            if (e.GetTypeId() != typeId) e.ChangeTypeId(typeId);
                            if (e.Location is LocationPoint lp && st.ContainsKey("x"))
                            {
                                var target = new XYZ(Geom2.D(st["x"]), Geom2.D(st["y"]), Geom2.D(st["z"]));
                                if (lp.Point.DistanceTo(target) > 1e-6) lp.Point = target;
                                if (st.ContainsKey("rot") && Math.Abs(lp.Rotation - Geom2.D(st["rot"])) > 1e-6) ElementTransformUtils.RotateElement(c.Doc, e.Id, Line.CreateBound(target, target + XYZ.BasisZ), Geom2.D(st["rot"]) - lp.Rotation);
                            }
                            foreach (var kv in st.Where(k => k.Key.StartsWith("p:", StringComparison.Ordinal)))
                            {
                                var p = e.LookupParameter(kv.Key.Substring(2)); if (p == null || p.IsReadOnly) continue;
                                if (p.StorageType == StorageType.String && (string)kv.Value != p.AsString()) p.Set((string)kv.Value ?? "");
                                else if (p.StorageType == StorageType.Double && Math.Abs(Geom2.D(kv.Value) - p.AsDouble()) > 1e-9) p.Set(Geom2.D(kv.Value));
                                else if (p.StorageType == StorageType.Integer && (long)Geom2.D(kv.Value) != p.AsInteger()) p.Set((int)Geom2.D(kv.Value));
                            }
                            reverted++;
                        }
                        catch (Exception ex) { failed.Add(new Dictionary<string, object> { ["uid"] = u, ["error"] = ex.Message }); }
                    }
            });
            var after = CheckpointStore.Compare(cp, Fingerprints(c, out _));
            var receipt = VerifiedReceipt.Decide(ok ? "committed" : "rolled_back", ok ? "committed" : "rolled_back", ok,
                new List<VerifiedReceipt.PostCondition> { new VerifiedReceipt.PostCondition { Id = name, Kind = "modified_reverted", Holds = ((List<object>)after["modified_since"]).Count == 0 }, new VerifiedReceipt.PostCondition { Id = name, Kind = "added_removed", Holds = !c.B("delete_added", true) || ((List<object>)after["added_since"]).Count == 0 } });
            return new Dictionary<string, object>
            {
                ["reverted"] = reverted, ["deleted_added"] = deleted, ["failed"] = failed, ["not_recreated"] = cmp["deleted_since"], ["state"] = receipt["state"], ["receipt"] = receipt, ["after"] = after,
                ["backup"] = cp.TryGetValue("backup", out var b) ? b : null, ["warnings"] = log.Warnings.Take(20).Cast<object>().ToList(),
            };
        }
    }
}
