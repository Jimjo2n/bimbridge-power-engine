// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Bimbridge.Engine.Volta;

namespace Bimbridge.Addin.Revit.Volta
{
    /// <summary>Scope §3 on the Revit side.</summary>
    public static class ElectricalRevit
    {
        // ------------------------------------------------------------------ wires

        private static (List<Electrical.Wire> wires, List<Electrical.Device> devices, List<Box2> notes, Dictionary<string, Wire> byId) Gather(Document doc, View v)
        {
            var wires = new List<Electrical.Wire>(); var devices = new Dictionary<string, Electrical.Device>(); var byId = new Dictionary<string, Wire>();
            var notes = new List<Box2>();
            var symbolCache = new SymbolGeometryCache();
            foreach (var w in new FilteredElementCollector(doc, v.Id).OfClass(typeof(Wire)).Cast<Wire>())
            {
                var ew = new Electrical.Wire { Id = VoltaKit.Id(w) };
                for (var i = 0; i < w.NumberOfVertices; i++) ew.Points.Add(VoltaKit.ViewPt(w.GetVertex(i), v));
                try { ew.Circuit = w.get_Parameter(BuiltInParameter.RBS_ELEC_CIRCUIT_NUMBER)?.AsString(); } catch (Exception) { }
                var ends = new List<(Connector c, string owner)>();
                foreach (Connector c in w.ConnectorManager.Connectors)
                {
                    string owner = null;
                    foreach (Connector r in c.AllRefs) if (r.Owner != null && r.Owner.Id != w.Id && !(r.Owner is Wire)) { owner = VoltaKit.Id(r.Owner); AddDevice(doc, v, r.Owner, devices, symbolCache); break; }
                    ends.Add((c, owner));
                }
                // connector 0/1 order is not guaranteed: match each end to the nearest wire vertex
                foreach (var (c, owner) in ends)
                {
                    var p = VoltaKit.ViewPt(c.Origin, v);
                    var dStart = Geom2.Dist(p[0], p[1], ew.Points[0][0], ew.Points[0][1]);
                    var dEnd = Geom2.Dist(p[0], p[1], ew.Points[ew.Points.Count - 1][0], ew.Points[ew.Points.Count - 1][1]);
                    if (dStart <= dEnd) { ew.StartDevice = owner; ew.StartConnected = owner != null; } else { ew.EndDevice = owner; ew.EndConnected = owner != null; }
                }
                wires.Add(ew); byId[ew.Id] = w;
            }
            foreach (var e in new FilteredElementCollector(doc, v.Id).WhereElementIsNotElementType())
                if (e is IndependentTag || e is TextNote) { var b = VoltaKit.ViewBox(e, v); if (b != null) notes.Add(b.Value); }
            return (wires, devices.Values.ToList(), notes, byId);
        }

        private static void AddDevice(Document doc, View v, Element e, Dictionary<string, Electrical.Device> devices, SymbolGeometryCache cache)
        {
            var id = VoltaKit.Id(e);
            if (devices.ContainsKey(id)) return;
            var segs = VoltaKit.ViewSegments(e, v);
            var b = VoltaKit.ViewBox(e, v);
            var d = new Electrical.Device { Id = id, Kind = e.Category?.Name };
            if (segs.Count > 0) { d.Contour = VoltaKit.Hull(segs); if (d.Contour.Count < 3) d.Contour = null; }
            if (b != null) { d.X = b.Value.Cx; d.Y = b.Value.Cy; d.Radius = Math.Min(b.Value.W, b.Value.H) / 2; }
            if (d.Contour != null) { d.X = d.Contour.Average(p => p[0]); d.Y = d.Contour.Average(p => p[1]); }
            try { if (e is FamilyInstance fi) d.Circuit = fi.MEPModel?.GetElectricalSystems()?.FirstOrDefault()?.CircuitNumber; } catch (Exception) { }
            devices[id] = d;
        }

        public static Dictionary<string, object> WireAudit(VoltaContext c)
        {
            var v = c.View();
            var (w, d, notes, _) = Gather(c.Doc, v);
            var tol = LengthUnits.ToFeet(c.S("tolerance") ?? "1mm") * v.Scale; // tolerance is on paper
            var r = Electrical.WireAudit(w, d, tol, notes);
            r["view"] = v.Name;
            return r;
        }

        public static Dictionary<string, object> WireFit(VoltaContext c)
        {
            var v = c.View();
            var (w, d, _, byId) = Gather(c.Doc, v);
            var tol = LengthUnits.ToFeet(c.S("tolerance") ?? "0.5mm") * v.Scale;
            var r = Electrical.WireFit(w, d, tol);
            if (!c.Apply) return r;
            long changed = 0;
            var (ok, log) = VoltaKit.Tx(c.Doc, "electrical.wire_fit", () =>
            {
                foreach (Dictionary<string, object> e in (List<object>)r["edits"])
                {
                    var wire = byId[(string)e["id"]];
                    var pts = ((List<object>)e["points"]).Cast<List<object>>().Select(p => new[] { Convert.ToDouble(p[0], CultureInfo.InvariantCulture), Convert.ToDouble(p[1], CultureInfo.InvariantCulture) }).ToList();
                    for (var i = 0; i < pts.Count && i < wire.NumberOfVertices; i++)
                    {
                        var old = wire.GetVertex(i);
                        var depth = old.DotProduct(v.ViewDirection);
                        var np = VoltaKit.FromViewPt(pts[i][0], pts[i][1], v, depth);
                        if (np.DistanceTo(old) > 1e-6) { wire.SetVertex(i, np); changed++; }
                    }
                }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, changed)) r[kv.Key] = kv.Value;
            return r;
        }

        // ------------------------------------------------------------------ circuits and panels

        public static double Va(double internalValue) => UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.VoltAmperes);
        public static double Volts(double internalValue) => UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.Volts);

        public static List<ElectricalSystem> Circuits(Document doc) => new FilteredElementCollector(doc).OfClass(typeof(ElectricalSystem)).Cast<ElectricalSystem>().Where(s => s.SystemType == ElectricalSystemType.PowerCircuit).ToList();

        public static FamilyInstance FindPanel(Document doc, string spec)
        {
            if (spec == null) throw new ArgumentException("panel= required");
            if (long.TryParse(spec, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && doc.GetElement(Ids.ToId(id)) is FamilyInstance p0) return p0;
            return new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_ElectricalEquipment).WhereElementIsNotElementType().OfType<FamilyInstance>()
                .FirstOrDefault(p => string.Equals(p.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_NAME)?.AsString() ?? p.Name, spec, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("panel not found: " + spec);
        }

        public static string PanelName(FamilyInstance p) => p.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_NAME)?.AsString() ?? p.Name;

        public static Electrical.Panel PanelOf(Document doc, FamilyInstance p)
        {
            var ep = new Electrical.Panel { Id = VoltaKit.Id(p), Name = PanelName(p) };
            try { var n = p.get_Parameter(BuiltInParameter.RBS_ELEC_MAX_POLE_BREAKERS)?.AsInteger() ?? 0; if (n > 0) ep.Slots = n; } catch (Exception) { }
            try
            {
                var dsId = p.get_Parameter(BuiltInParameter.RBS_FAMILY_CONTENT_DISTRIBUTION_SYSTEM)?.AsElementId();
                if (dsId != null && doc.GetElement(dsId) is DistributionSysType ds)
                {
                    ep.Phases = ds.ElectricalPhase == ElectricalPhase.ThreePhase ? 3 : 1;
                    if (ds.VoltageLineToLine != null) ep.Voltage = Volts(ds.VoltageLineToLine.ActualValue);
                    else if (ds.VoltageLineToGround != null) ep.Voltage = Volts(ds.VoltageLineToGround.ActualValue);
                }
            }
            catch (Exception) { }
            return ep;
        }

        public static Electrical.Circuit CircuitOf(ElectricalSystem s, string panelName)
        {
            var c = new Electrical.Circuit { Id = VoltaKit.Id(s), Name = s.CircuitNumber, Panel = panelName, LoadName = s.LoadName };
            try { c.Slot = s.StartSlot; } catch (Exception) { }
            try { c.Poles = Math.Max(1, s.PolesNumber); } catch (Exception) { }
            try { c.LoadVa = Va(s.ApparentLoad); } catch (Exception) { }
            try { c.Voltage = Volts(s.Voltage); } catch (Exception) { }
            try { c.Spare = s.CircuitType == CircuitType.Spare; c.Space = s.CircuitType == CircuitType.Space; } catch (Exception) { }
            try { foreach (Element e in s.Elements) c.Loads.Add(VoltaKit.Id(e)); } catch (Exception) { }
            return c;
        }

        private static (Electrical.Panel panel, List<Electrical.Circuit> circuits) PanelData(Document doc, FamilyInstance p)
        {
            var ep = PanelOf(doc, p);
            var list = new List<Electrical.Circuit>();
            try { foreach (var s in p.MEPModel.GetAssignedElectricalSystems()) if (s.SystemType == ElectricalSystemType.PowerCircuit) list.Add(CircuitOf(s, ep.Name)); } catch (Exception) { }
            return (ep, list);
        }

        public static Dictionary<string, object> PanelAudit(VoltaContext c)
        {
            var p = FindPanel(c.Doc, c.S("panel"));
            var (ep, cs) = PanelData(c.Doc, p);
            // loads without circuit / equipment without panel, for the whole model (power connectors not connected)
            var equipment = new List<IDictionary<string, object>>();
            foreach (var fi in new FilteredElementCollector(c.Doc).WherePasses(new ElementMulticategoryFilter(new List<BuiltInCategory> { BuiltInCategory.OST_ElectricalFixtures, BuiltInCategory.OST_LightingFixtures, BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_ElectricalEquipment }))
                         .WhereElementIsNotElementType().OfType<FamilyInstance>().Take(5000))
            {
                if (fi.Id == p.Id) continue;
                var cm = fi.MEPModel?.ConnectorManager; if (cm == null) continue;
                var hasPower = false; var connected = false;
                foreach (Connector con in cm.Connectors) if (con.Domain == Domain.DomainElectrical) { hasPower = true; if (con.IsConnected) connected = true; }
                if (!hasPower) continue;
                var sys = fi.MEPModel.GetElectricalSystems()?.FirstOrDefault(s => s.SystemType == ElectricalSystemType.PowerCircuit);
                if (sys == null && !connected) equipment.Add(new Dictionary<string, object> { ["id"] = VoltaKit.Id(fi), ["name"] = fi.Name, ["circuit"] = null });
                else if (sys != null && sys.BaseEquipment == null) equipment.Add(new Dictionary<string, object> { ["id"] = VoltaKit.Id(fi), ["name"] = fi.Name, ["circuit"] = sys.CircuitNumber, ["panel"] = null });
            }
            var r = Electrical.PanelAudit(ep, cs, equipment);
            r["note"] = "engineering decisions (reorder/balance) are proposals: review, then electrical.panel_reorder apply=true";
            return r;
        }

        public static Dictionary<string, object> PanelBalance(VoltaContext c)
        {
            var p = FindPanel(c.Doc, c.S("panel"));
            var (ep, cs) = PanelData(c.Doc, p);
            return Electrical.BalanceProposal(ep, cs, c.N("target", 10));
        }

        public static Dictionary<string, object> LoadReport(VoltaContext c)
        {
            var names = c.L("panels");
            var panels = new FilteredElementCollector(c.Doc).OfCategory(BuiltInCategory.OST_ElectricalEquipment).WhereElementIsNotElementType().OfType<FamilyInstance>()
                .Where(p => p.MEPModel is ElectricalEquipment && (names.Count == 0 || names.Contains(PanelName(p), StringComparer.OrdinalIgnoreCase))).ToList();
            var ps = new List<Electrical.Panel>(); var cs = new List<Electrical.Circuit>();
            foreach (var p in panels) { var (ep, l) = PanelData(c.Doc, p); ps.Add(ep); cs.AddRange(l); }
            return Electrical.LoadReport(ps, cs);
        }

        public static Dictionary<string, object> CircuitCreate(VoltaContext c)
        {
            var ids = c.Ids();
            if (ids.Count == 0) throw new ArgumentException("ids= (or $selection) of the loads");
            var panel = c.S("panel") != null ? FindPanel(c.Doc, c.S("panel")) : null;
            var r = new Dictionary<string, object> { ["loads"] = (long)ids.Count, ["panel"] = panel != null ? PanelName(panel) : null };
            if (!c.Apply) return r;
            ElectricalSystem sys = null;
            var (ok, log) = VoltaKit.Tx(c.Doc, "electrical.circuit_create", () =>
            {
                sys = ElectricalSystem.Create(c.Doc, ids, ElectricalSystemType.PowerCircuit);
                if (sys != null && panel != null) sys.SelectPanel(panel);
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, ok && sys != null ? 1 : 0)) r[kv.Key] = kv.Value;
            if (ok && sys != null) { r["circuit"] = sys.CircuitNumber; r["circuit_id"] = VoltaKit.Id(sys); }
            return r;
        }

        private static ElectricalSystem FindCircuit(Document doc, string spec)
        {
            if (spec == null) throw new ArgumentException("circuit= required (id or Panel-Number e.g. TP-01)");
            if (long.TryParse(spec, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && doc.GetElement(Ids.ToId(id)) is ElectricalSystem s0) return s0;
            var parts = spec.Split('-');
            return Circuits(doc).FirstOrDefault(s => string.Equals((s.PanelName ?? "") + "-" + s.CircuitNumber, spec, StringComparison.OrdinalIgnoreCase)
                                                    || parts.Length == 2 && string.Equals(s.PanelName, parts[0], StringComparison.OrdinalIgnoreCase) && Electrical.NumberOf(s.CircuitNumber) == Electrical.NumberOf(parts[1])
                                                    || string.Equals(s.CircuitNumber, spec, StringComparison.OrdinalIgnoreCase))
                   ?? throw new ArgumentException("circuit not found: " + spec);
        }

        public static Dictionary<string, object> CircuitReassign(VoltaContext c)
        {
            var s = FindCircuit(c.Doc, c.S("circuit")); var p = FindPanel(c.Doc, c.S("panel"));
            var r = new Dictionary<string, object> { ["circuit"] = s.PanelName + "-" + s.CircuitNumber, ["to_panel"] = PanelName(p) };
            if (!c.Apply) return r;
            var (ok, log) = VoltaKit.Tx(c.Doc, "electrical.circuit_reassign", () => s.SelectPanel(p));
            foreach (var kv in VoltaKit.Receipt(ok, log, ok ? 1 : 0)) r[kv.Key] = kv.Value;
            if (ok) r["new_number"] = s.CircuitNumber;
            return r;
        }

        public static Dictionary<string, object> CircuitReconnect(VoltaContext c)
        {
            var s = FindCircuit(c.Doc, c.S("circuit"));
            var add = c.Ids("add"); var rem = c.Ids("remove");
            var r = new Dictionary<string, object> { ["circuit"] = s.PanelName + "-" + s.CircuitNumber, ["add"] = (long)add.Count, ["remove"] = (long)rem.Count };
            if (!c.Apply) return r;
            var (ok, log) = VoltaKit.Tx(c.Doc, "electrical.circuit_reconnect", () =>
            {
                if (add.Count > 0) { var es = new ElementSet(); foreach (var id in add) es.Insert(c.Doc.GetElement(id)); s.AddToCircuit(es); }
                if (rem.Count > 0) { var es = new ElementSet(); foreach (var id in rem) es.Insert(c.Doc.GetElement(id)); s.RemoveFromCircuit(es); }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, add.Count + rem.Count)) r[kv.Key] = kv.Value;
            return r;
        }

        /// <summary>Moves circuits to slots through the panel schedule (the only public route for slot positions).</summary>
        public static Dictionary<string, object> PanelReorder(VoltaContext c)
        {
            var p = FindPanel(c.Doc, c.S("panel"));
            var moves = VoltaKit.Dicts(c.A, "moves");
            if (moves.Count == 0) throw new ArgumentException("moves=[{circuit:\"TP-15\", to_slot:1}, …] (an approved list, e.g. from electrical.panel_balance)");
            var sched = new FilteredElementCollector(c.Doc).OfClass(typeof(PanelScheduleView)).Cast<PanelScheduleView>().FirstOrDefault(v => v.GetPanel() == p.Id);
            var r = new Dictionary<string, object> { ["panel"] = PanelName(p), ["moves"] = (long)moves.Count, ["schedule"] = sched?.Name };
            if (sched == null) { r["warning"] = "the panel has no panel schedule view; create one so slots can be moved"; c.Differences = true; return r; }
            if (!c.Apply) return r;
            var results = new List<object>();
            var t = sched.GetType();
            var getCells = t.GetMethod("GetCellsBySlotNumber");
            var move = t.GetMethods().FirstOrDefault(m => m.Name == "MoveSlotTo" && m.GetParameters().Length == 4);
            var can = t.GetMethods().FirstOrDefault(m => m.Name == "CanMoveSlotTo" && m.GetParameters().Length == 4);
            if (getCells == null || move == null) throw new ArgumentException("this Revit version does not expose slot moves in PanelScheduleView");
            var (ok, log) = VoltaKit.Tx(c.Doc, "electrical.panel_reorder", () =>
            {
                foreach (var m in moves)
                {
                    var s = FindCircuit(c.Doc, V.S(m, "circuit"));
                    var to = (int)V.N(m, "to_slot");
                    object[] a1 = { s.StartSlot, null, null }; getCells.Invoke(sched, a1);
                    object[] a2 = { to, null, null }; getCells.Invoke(sched, a2);
                    var r1 = ((IList<int>)a1[1]).FirstOrDefault(); var c1 = ((IList<int>)a1[2]).FirstOrDefault();
                    var r2 = ((IList<int>)a2[1]).FirstOrDefault(); var c2 = ((IList<int>)a2[2]).FirstOrDefault();
                    var possible = can == null || (bool)can.Invoke(sched, new object[] { r1, c1, r2, c2 });
                    if (!possible) { results.Add(new Dictionary<string, object> { ["circuit"] = V.S(m, "circuit"), ["moved"] = false, ["reason"] = "slot not available" }); continue; }
                    move.Invoke(sched, new object[] { r1, c1, r2, c2 });
                    results.Add(new Dictionary<string, object> { ["circuit"] = V.S(m, "circuit"), ["moved"] = true, ["to_slot"] = (long)to });
                }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, results.Count)) r[kv.Key] = kv.Value;
            r["results"] = results;
            return r;
        }

        // ------------------------------------------------------------------ home run

        public static Dictionary<string, object> HomeRun(VoltaContext c)
        {
            var s = FindCircuit(c.Doc, c.S("circuit"));
            var v = c.View();
            var panel = s.BaseEquipment ?? throw new ArgumentException("the circuit has no panel");
            var pb = VoltaKit.ViewBox(panel, v);
            var pc = pb.HasValue ? new[] { pb.Value.Cx, pb.Value.Cy } : VoltaKit.ViewPt((panel.Location as LocationPoint)?.Point ?? XYZ.Zero, v);
            // last device = the load closest to the panel among those visible in the view
            Element last = null; double best = double.MaxValue; Electrical.Device dev = null;
            foreach (Element e in s.Elements)
            {
                var b = VoltaKit.ViewBox(e, v); if (b == null) continue;
                var d = Geom2.Dist(b.Value.Cx, b.Value.Cy, pc[0], pc[1]);
                if (d < best) { best = d; last = e; dev = new Electrical.Device { Id = VoltaKit.Id(e), X = b.Value.Cx, Y = b.Value.Cy, Radius = Math.Min(b.Value.W, b.Value.H) / 2 }; }
            }
            if (last == null) throw new ArgumentException("no load of the circuit is visible in the view");
            var conductors = 2;
            try { conductors = Math.Max(2, s.PolesNumber + 1); } catch (Exception) { }
            var geo = Electrical.HomeRun(dev, pc[0], pc[1], v.Scale, conductors, c.S("routing") ?? "arc", c.N("length", 12), c.N("tag_clearance", 2.5));
            geo["circuit"] = s.PanelName + "-" + s.CircuitNumber; geo["from"] = dev.Id;
            if (!c.Apply) return geo;
            Wire wire = null;
            var (ok, log) = VoltaKit.Tx(c.Doc, "electrical.home_run", () =>
            {
                var wt = new FilteredElementCollector(c.Doc).OfClass(typeof(WireType)).FirstElementId();
                var depth = ((last.Location as LocationPoint)?.Point ?? XYZ.Zero).DotProduct(v.ViewDirection);
                var pts = ((List<object>)geo["path"]).Cast<List<object>>().Select(p => VoltaKit.FromViewPt(Convert.ToDouble(p[0], CultureInfo.InvariantCulture), Convert.ToDouble(p[1], CultureInfo.InvariantCulture), v, depth)).ToList();
                Connector start = null;
                var cm = (last as FamilyInstance)?.MEPModel?.ConnectorManager;
                if (cm != null) foreach (Connector con in cm.Connectors) if (con.Domain == Domain.DomainElectrical) { start = con; break; }
                wire = Wire.Create(c.Doc, wt, v.Id, (c.S("routing") ?? "arc") == "arc" ? WiringType.Arc : WiringType.Chamfer, pts, start, null);
                if (wire != null && (c.S("tag") ?? "automatic") == "automatic")
                {
                    var tagAt = (List<object>)geo["tag_at"];
                    try { IndependentTag.Create(c.Doc, v.Id, new Reference(wire), false, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, VoltaKit.FromViewPt(Convert.ToDouble(tagAt[0], CultureInfo.InvariantCulture), Convert.ToDouble(tagAt[1], CultureInfo.InvariantCulture), v, depth)); }
                    catch (Exception ex) { c.Warnings.Add("wire tag not placed: " + ex.Message); }
                }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, wire != null ? 1 : 0)) geo[kv.Key] = kv.Value;
            if (wire != null) geo["wire"] = VoltaKit.Id(wire);
            return geo;
        }

        // ------------------------------------------------------------------ switches

        private static Type SwitchSystemType => typeof(ElectricalSystem).Assembly.GetType("Autodesk.Revit.DB.Electrical.SwitchSystem");

        public static Dictionary<string, object> SwitchAudit(VoltaContext c)
        {
            var v = c.View(required: false);
            var col = v != null ? new FilteredElementCollector(c.Doc, v.Id) : new FilteredElementCollector(c.Doc);
            var fixtures = col.OfCategory(BuiltInCategory.OST_LightingFixtures).WhereElementIsNotElementType().ToList();
            var switches = (v != null ? new FilteredElementCollector(c.Doc, v.Id) : new FilteredElementCollector(c.Doc)).OfCategory(BuiltInCategory.OST_LightingDevices).WhereElementIsNotElementType().ToList();
            var native = new Dictionary<long, string>();
            var st = SwitchSystemType;
            if (st != null)
                foreach (var sys in new FilteredElementCollector(c.Doc).OfClass(st))
                {
                    try
                    {
                        var sw = st.GetProperty("Switch")?.GetValue(sys) as Element ?? (st.GetMethod("GetSwitch")?.Invoke(sys, null) as Element);
                        var els = st.GetProperty("Elements")?.GetValue(sys) as ElementSet;
                        if (sw == null || els == null) continue;
                        foreach (Element e in els) native[Ids.ToLong(e.Id)] = VoltaKit.Id(sw);
                    }
                    catch (Exception) { }
                }
            var fx = fixtures.Select(f => (IDictionary<string, object>)new Dictionary<string, object>
            {
                ["id"] = VoltaKit.Id(f), ["switch_param"] = Blank(f.get_Parameter(BuiltInParameter.RBS_ELEC_SWITCH_ID_PARAM)?.AsString()),
                ["native_switch"] = native.TryGetValue(Ids.ToLong(f.Id), out var n) ? n : null,
                ["graphic_group"] = Blank(f.LookupParameter("Group")?.AsString() ?? f.LookupParameter("Grupo")?.AsString()),
            }).ToList();
            var sws = switches.Select(s => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = VoltaKit.Id(s), ["mark"] = Blank(s.get_Parameter(BuiltInParameter.RBS_ELEC_SWITCH_ID_PARAM)?.AsString() ?? s.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString()) }).ToList();
            var r = Electrical.SwitchAudit(fx, sws);
            r["native_api"] = st != null ? "SwitchSystem available in this Revit" : "SwitchSystem not exposed by this Revit version: native relations cannot be read";
            return r;
        }

        private static string Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

        public static Dictionary<string, object> SwitchAssign(VoltaContext c)
        {
            var ids = c.Ids(); var mark = c.S("switch") ?? throw new ArgumentException("switch=<mark or id>");
            var mode = (c.S("mode") ?? "parameter").ToLowerInvariant();
            var r = new Dictionary<string, object> { ["fixtures"] = (long)ids.Count, ["switch"] = mark, ["mode"] = mode };
            if (mode == "native" && SwitchSystemType == null) { r["warning"] = "native switch systems are not exposed by this Revit version; use mode=parameter"; c.Differences = true; return r; }
            if (!c.Apply) return r;
            long n = 0;
            var (ok, log) = VoltaKit.Tx(c.Doc, "electrical.switch_assign", () =>
            {
                if (mode == "native")
                {
                    var st = SwitchSystemType;
                    var swEl = long.TryParse(mark, out var sid) ? c.Doc.GetElement(Ids.ToId(sid)) : null;
                    var create = st.GetMethods().FirstOrDefault(m => m.Name == "Create" && m.IsStatic && m.GetParameters().Length == 3);
                    if (create == null || swEl == null) throw new ArgumentException("native: switch= must be the switch element id and SwitchSystem.Create must exist");
                    create.Invoke(null, new object[] { c.Doc, ids, swEl.Id });
                    n = ids.Count;
                }
                else
                    foreach (var id in ids) { var p = c.Doc.GetElement(id)?.get_Parameter(BuiltInParameter.RBS_ELEC_SWITCH_ID_PARAM); if (p != null && !p.IsReadOnly) { p.Set(mark); n++; } }
            });
            foreach (var kv in VoltaKit.Receipt(ok, log, n)) r[kv.Key] = kv.Value;
            return r;
        }
    }
}
