// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Bimbridge.Engine.Volta
{
    /// <summary>
    /// Scope §3 — electrical automation. Logical connection, physical connector, circuit and visible routing are checked
    /// separately, because a wire can be "connected" in the model and still end 60 cm away from an 18 cm symbol on paper.
    /// </summary>
    public static class Electrical
    {
        public sealed class Device
        {
            public string Id, Circuit, Panel, Kind;
            public double X, Y;
            public double Radius;            // visible contour as a circle (symbol radius, feet)
            public List<double[]> Contour;   // or as a polygon (feet), preferred when present
            public static Device From(IDictionary<string, object> d)
            {
                var at = Geom2.Pt(d["at"]);
                return new Device
                {
                    Id = V.S(d, "id"), Circuit = V.S(d, "circuit"), Panel = V.S(d, "panel"), Kind = V.S(d, "kind"), X = at[0], Y = at[1], Radius = V.N(d, "radius"),
                    Contour = d.TryGetValue("contour", out var c) && c is IEnumerable<object> e ? e.Select(Geom2.Pt).ToList() : null,
                };
            }
            public double DistanceToContour(double x, double y)
            {
                if (Contour != null && Contour.Count >= 3)
                {
                    var best = double.MaxValue;
                    for (var i = 0; i < Contour.Count; i++) { var a = Contour[i]; var b = Contour[(i + 1) % Contour.Count]; best = Math.Min(best, Geom2.DistPointSegment(x, y, a[0], a[1], b[0], b[1])); }
                    return best;
                }
                return Math.Abs(Geom2.Dist(x, y, X, Y) - Radius);
            }
            public bool Inside(double x, double y) => Contour != null && Contour.Count >= 3 ? Geom2.PointInPolygon(x, y, Contour) : Geom2.Dist(x, y, X, Y) < Radius;
        }

        public sealed class Wire
        {
            public string Id, Circuit, StartDevice, EndDevice;
            public bool StartConnected, EndConnected;
            public List<double[]> Points = new List<double[]>();
            public static Wire From(IDictionary<string, object> d) => new Wire
            {
                Id = V.S(d, "id"), Circuit = V.S(d, "circuit"), StartDevice = V.S(d, "start"), EndDevice = V.S(d, "end"),
                StartConnected = V.B(d, "start_connected", V.S(d, "start") != null), EndConnected = V.B(d, "end_connected", V.S(d, "end") != null),
                Points = d.TryGetValue("points", out var p) && p is IEnumerable<object> e ? e.Select(Geom2.Pt).ToList() : new List<double[]>(),
            };
        }

        // ------------------------------------------------------------------ 3.1 wire audit / fit

        public static Dictionary<string, object> WireAudit(IList<Wire> wires, IList<Device> devices, double tolFt, IList<Box2> annotationBoxes = null)
        {
            var dev = devices.Where(d => d.Id != null).GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());
            var res = new AuditResult { Total = wires.Count };
            long ends = 0, endsOk = 0;
            foreach (var w in wires)
            {
                if (w.Points.Count < 2) { res.Add(w.Id, "wire_without_geometry"); continue; }
                foreach (var (devId, connected, p, label) in new[] { (w.StartDevice, w.StartConnected, w.Points[0], "start"), (w.EndDevice, w.EndConnected, w.Points[w.Points.Count - 1], "end") })
                {
                    ends++;
                    if (!connected || devId == null) { res.Add(w.Id, "end_not_connected", ("end", label)); continue; }
                    if (!dev.TryGetValue(devId, out var d)) { res.Add(w.Id, "end_device_missing", ("end", label), ("device", devId)); continue; }
                    var gap = d.DistanceToContour(p[0], p[1]);
                    var inside = d.Inside(p[0], p[1]);
                    if (gap > tolFt) res.Add(w.Id, inside ? "end_inside_symbol" : "end_detached_from_symbol", ("end", label), ("device", devId), ("gap_ft", V.R(gap, 4)));
                    else endsOk++;
                    if (w.Circuit != null && d.Circuit != null && !string.Equals(w.Circuit, d.Circuit, StringComparison.OrdinalIgnoreCase))
                        res.Add(w.Id, "circuit_mismatch", ("end", label), ("wire_circuit", w.Circuit), ("device_circuit", d.Circuit));
                }
                if (annotationBoxes != null)
                    for (var i = 0; i + 1 < w.Points.Count; i++)
                        foreach (var b in annotationBoxes)
                            if (b.SegmentHits(w.Points[i][0], w.Points[i][1], w.Points[i + 1][0], w.Points[i + 1][1])) { res.Add(w.Id, "crosses_annotation"); goto nextWire; }
                nextWire:;
                for (var i = 1; i + 1 < w.Points.Count; i++)
                {
                    var a = w.Points[i - 1]; var b = w.Points[i]; var c = w.Points[i + 1];
                    var ang = Math.Abs(Math.Atan2(c[1] - b[1], c[0] - b[0]) - Math.Atan2(b[1] - a[1], b[0] - a[0]));
                    if (ang > Math.PI) ang = 2 * Math.PI - ang;
                    if (ang > Math.PI * 0.75) { res.Add(w.Id, "sharp_kink", ("vertex", (long)i), ("deg", V.R(ang * 180 / Math.PI, 1))); break; }
                }
            }
            return res.ToDict(new Dictionary<string, object> { ["ends"] = ends, ["ends_on_contour"] = endsOk, ["tolerance_ft"] = tolFt });
        }

        /// <summary>
        /// Moves each wire end onto the visible contour of its device along the wire's own last segment (topology and connector
        /// unchanged: only the vertex moves). The arc's interior points are kept.
        /// </summary>
        public static Dictionary<string, object> WireFit(IList<Wire> wires, IList<Device> devices, double tolFt)
        {
            var dev = devices.Where(d => d.Id != null).GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());
            var edits = new List<object>(); var skipped = new List<object>(); long ok = 0;
            foreach (var w in wires)
            {
                if (w.Points.Count < 2) continue;
                var pts = w.Points.Select(p => (double[])p.Clone()).ToList();
                var changed = false;
                for (var end = 0; end < 2; end++)
                {
                    var devId = end == 0 ? w.StartDevice : w.EndDevice;
                    if (devId == null || !dev.TryGetValue(devId, out var d)) continue;
                    var idx = end == 0 ? 0 : pts.Count - 1;
                    var nb = end == 0 ? 1 : pts.Count - 2;
                    var p = pts[idx];
                    if (d.DistanceToContour(p[0], p[1]) <= tolFt) { ok++; continue; }
                    // ray from the neighbouring vertex toward the device centre, cut by the visible contour
                    var from = pts[nb];
                    double qx = d.X, qy = d.Y;
                    var ts = d.Contour != null && d.Contour.Count >= 3 ? Geom2.SegmentPolygon(from[0], from[1], qx, qy, d.Contour) : Geom2.SegmentCircle(from[0], from[1], qx, qy, d.X, d.Y, d.Radius);
                    if (ts.Count == 0) { skipped.Add(new Dictionary<string, object> { ["id"] = w.Id, ["end"] = end == 0 ? "start" : "end", ["reason"] = "neighbour vertex is inside the symbol; reroute needed" }); continue; }
                    var t = ts[0];
                    var np = new[] { from[0] + (qx - from[0]) * t, from[1] + (qy - from[1]) * t };
                    if (p.Length > 2) np = new[] { np[0], np[1], p[2] };
                    pts[idx] = np; changed = true;
                }
                if (changed) edits.Add(new Dictionary<string, object> { ["id"] = w.Id, ["points"] = pts.Select(x => (object)Geom2.P(x, 5)).ToList() });
            }
            return new Dictionary<string, object> { ["edits"] = edits, ["already_ok"] = ok, ["skipped"] = skipped, ["preserve_connectors"] = true, ["preserve_topology"] = true };
        }

        // ------------------------------------------------------------------ 3.2 home run arrows

        /// <summary>Home-run arrow geometry: from the device contour toward the panel, arc-shaped, with conductor ticks and the tag away from the tip.</summary>
        public static Dictionary<string, object> HomeRun(Device from, double panelX, double panelY, double scale, int conductors = 2, string routing = "arc", double lengthMm = 12, double tagClearanceMm = 2.5)
        {
            var k = scale / 304.8;                         // paper mm → feet
            var len = lengthMm * k;
            var ang = Math.Atan2(panelY - from.Y, panelX - from.X);
            var r = from.Radius > 0 ? from.Radius : 0;
            var sx = from.X + Math.Cos(ang) * r; var sy = from.Y + Math.Sin(ang) * r;
            var ex = sx + Math.Cos(ang) * len; var ey = sy + Math.Sin(ang) * len;
            var pts = new List<object> { Geom2.P(sx, sy, 5) };
            if (routing == "arc")
            {
                var bulge = len * 0.18; var nx = -Math.Sin(ang); var ny = Math.Cos(ang);
                pts.Add(Geom2.P((sx + ex) / 2 + nx * bulge, (sy + ey) / 2 + ny * bulge, 5));
            }
            pts.Add(Geom2.P(ex, ey, 5));
            var ticks = new List<object>();
            for (var i = 0; i < Math.Max(0, conductors); i++)
            {
                var t = 0.35 + i * 0.08; var tx = sx + (ex - sx) * t; var ty = sy + (ey - sy) * t; var half = 1.2 * k;
                var px = -Math.Sin(ang + Math.PI / 4) * half; var py = Math.Cos(ang + Math.PI / 4) * half;
                ticks.Add(new List<object> { Geom2.P(tx - px, ty - py, 5), Geom2.P(tx + px, ty + py, 5) });
            }
            var tagOff = tagClearanceMm * k + 1.5 * k;
            return new Dictionary<string, object>
            {
                ["path"] = pts, ["arrow_tip"] = Geom2.P(ex, ey, 5), ["direction_deg"] = V.R(ang * 180 / Math.PI, 2), ["ticks"] = ticks,
                ["tag_at"] = Geom2.P(ex + Math.Cos(ang) * tagOff, ey + Math.Sin(ang) * tagOff, 5), ["length_ft"] = V.R(len, 4),
            };
        }

        // ------------------------------------------------------------------ 3.3 panels and circuits

        public sealed class Circuit
        {
            public string Id, Name, Panel, LoadName;
            public int Slot, Poles = 1;
            public double LoadVa, Voltage;
            public int Phase;                 // 1..3 (A..C); 0 = derive from slot
            public bool Spare, Space;
            public List<string> Loads = new List<string>();
            public static Circuit From(IDictionary<string, object> d) => new Circuit
            {
                Id = V.S(d, "id"), Name = V.S(d, "name") ?? V.S(d, "number"), Panel = V.S(d, "panel"), LoadName = V.S(d, "load_name"),
                Slot = (int)V.N(d, "slot"), Poles = Math.Max(1, (int)V.N(d, "poles", 1)), LoadVa = V.N(d, "load_va"), Voltage = V.N(d, "voltage"),
                Phase = (int)V.N(d, "phase"), Spare = V.B(d, "spare"), Space = V.B(d, "space"), Loads = V.Strs(d, "loads"),
            };
        }

        public sealed class Panel
        {
            public string Id, Name;
            public int Slots = 42, Phases = 3;
            public double Voltage, MainsA, CapacityVa;
            public static Panel From(IDictionary<string, object> d) => new Panel
            {
                Id = V.S(d, "id"), Name = V.S(d, "name"), Slots = (int)V.N(d, "slots", 42), Phases = (int)V.N(d, "phases", 3), Voltage = V.N(d, "voltage"),
                MainsA = V.N(d, "mains_a"), CapacityVa = V.N(d, "capacity_va"),
            };
        }

        /// <summary>Number in a circuit label: "TP-01" → 1, "15" → 15, "1,3" → 1.</summary>
        public static int? NumberOf(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var m = Regex.Match(name, @"(\d+)(?!.*\d)");
            var all = Regex.Matches(name, @"\d+");
            if (all.Count == 0) return null;
            // "TP-01" → last number; "1,3,5" → first
            var s = name.Contains(",") ? all[0].Value : m.Value;
            return int.Parse(s, CultureInfo.InvariantCulture);
        }

        /// <summary>Phase of a slot in a standard two-column board: slots 1-2 → A, 3-4 → B, 5-6 → C.</summary>
        public static int PhaseOfSlot(int slot, int phases) => phases <= 1 ? 1 : ((slot - 1) / 2) % phases + 1;

        public static Dictionary<string, object> PanelAudit(Panel p, IList<Circuit> circuits, IList<IDictionary<string, object>> equipment = null)
        {
            var mine = circuits.Where(c => string.Equals(c.Panel, p.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(c.Panel, p.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var res = new AuditResult { Total = mine.Count };
            var occupied = new Dictionary<int, string>();
            foreach (var c in mine)
            {
                var n = NumberOf(c.Name);
                if (n.HasValue && c.Slot > 0 && n.Value != c.Slot) res.Add(c.Id, "number_position_mismatch", ("name", c.Name), ("slot", (long)c.Slot), ("number", (long)n.Value));
                for (var i = 0; i < c.Poles; i++)
                {
                    var s = c.Slot + 2 * i;
                    if (c.Slot <= 0) break;
                    if (s > p.Slots) { res.Add(c.Id, "slot_out_of_range", ("slot", (long)s), ("slots", (long)p.Slots)); continue; }
                    if (occupied.TryGetValue(s, out var other)) res.Add(c.Id, "slot_duplicated", ("slot", (long)s), ("other", other));
                    else occupied[s] = c.Id;
                }
                if (!c.Spare && !c.Space && c.LoadVa <= 0) res.Add(c.Id, "provisional_zero_va", ("name", c.Name));
                if (p.Voltage > 0 && c.Voltage > 0 && !VoltageFits(p.Voltage, c.Voltage, c.Poles, p.Phases)) res.Add(c.Id, "voltage_poles_incompatible", ("voltage", c.Voltage), ("poles", (long)c.Poles), ("panel_voltage", p.Voltage));
                if (!c.Spare && !c.Space && c.Loads.Count == 0 && c.LoadVa > 0) res.Add(c.Id, "circuit_without_loads");
            }
            foreach (var dup in mine.Where(c => c.Name != null).GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                foreach (var c in dup.Skip(1)) res.Add(c.Id, "duplicate_circuit_name", ("name", c.Name));
            if (equipment != null)
                foreach (var e in equipment)
                {
                    if (V.S(e, "circuit") == null) res.Add(V.S(e, "id"), "load_without_circuit", ("name", V.S(e, "name")));
                    else if (V.S(e, "panel") == null) res.Add(V.S(e, "id"), "equipment_without_panel", ("name", V.S(e, "name")));
                }
            var free = Enumerable.Range(1, p.Slots).Where(s => !occupied.ContainsKey(s)).ToList();
            var balance = Balance(p, mine);
            return res.ToDict(new Dictionary<string, object>
            {
                ["panel"] = p.Name, ["slots"] = (long)p.Slots, ["free_slots"] = free.Select(x => (object)(long)x).ToList(), ["free_count"] = (long)free.Count,
                ["spares"] = (long)mine.Count(c => c.Spare), ["balance"] = balance,
            });
        }

        private static bool VoltageFits(double panelV, double circuitV, int poles, int phases)
        {
            // 120/208 or 127/220 or 277/480 boards: 1 pole = phase-neutral, 2-3 poles = line-line
            var ln = phases >= 3 ? panelV / Math.Sqrt(3) : panelV / 2;
            var expected = poles == 1 ? ln : panelV;
            return Math.Abs(circuitV - expected) / expected < 0.08 || Math.Abs(circuitV - panelV) / panelV < 0.08 && poles > 1;
        }

        public static Dictionary<string, object> Balance(Panel p, IList<Circuit> circuits)
        {
            var ph = new double[Math.Max(1, p.Phases) + 1];
            foreach (var c in circuits)
            {
                if (c.Poles <= 1) ph[c.Phase > 0 ? c.Phase : PhaseOfSlot(Math.Max(1, c.Slot), p.Phases)] += c.LoadVa;
                else for (var i = 0; i < c.Poles; i++) ph[PhaseOfSlot(Math.Max(1, c.Slot) + 2 * i, p.Phases)] += c.LoadVa / c.Poles;
            }
            var vals = ph.Skip(1).ToArray();
            var avg = vals.Average();
            var imb = avg > 0 ? (vals.Max() - vals.Min()) / avg * 100 : 0;
            var names = new[] { "A", "B", "C" };
            var d = new Dictionary<string, object>();
            for (var i = 0; i < vals.Length; i++) d[names[Math.Min(i, 2)]] = V.R(vals[i], 1);
            d["total_va"] = V.R(vals.Sum(), 1); d["imbalance_pct"] = V.R(imb, 1);
            if (p.CapacityVa > 0) d["capacity_used_pct"] = V.R(vals.Sum() / p.CapacityVa * 100, 1);
            return d;
        }

        /// <summary>Proposals only: moves single-pole circuits to free slots of the lightest phase until the imbalance stops improving.</summary>
        public static Dictionary<string, object> BalanceProposal(Panel p, IList<Circuit> circuits, double targetPct = 10, int maxMoves = 10)
        {
            var work = circuits.Select(c => new Circuit { Id = c.Id, Name = c.Name, Panel = c.Panel, Slot = c.Slot, Poles = c.Poles, LoadVa = c.LoadVa, Voltage = c.Voltage, Phase = c.Phase }).ToList();
            var moves = new List<object>();
            double Imb() => Geom2.D(Balance(p, work)["imbalance_pct"]);
            var before = Imb();
            for (var step = 0; step < maxMoves && Imb() > targetPct; step++)
            {
                var occupied = new HashSet<int>(work.SelectMany(c => Enumerable.Range(0, c.Poles).Select(i => c.Slot + 2 * i)));
                var current = Imb();
                (Circuit c, int slot, double imb)? best = null;
                foreach (var c in work.Where(x => x.Poles == 1 && x.LoadVa > 0))
                    foreach (var s in Enumerable.Range(1, p.Slots).Where(x => !occupied.Contains(x)))
                    {
                        var old = c.Slot; var oldPh = c.Phase; c.Slot = s; c.Phase = 0;
                        var v = Imb();
                        c.Slot = old; c.Phase = oldPh;
                        if (v < current - 0.1 && (best == null || v < best.Value.imb)) best = (c, s, v);
                    }
                if (best == null) break;
                moves.Add(new Dictionary<string, object> { ["circuit"] = best.Value.c.Name ?? best.Value.c.Id, ["from_slot"] = (long)best.Value.c.Slot, ["to_slot"] = (long)best.Value.slot, ["imbalance_after_pct"] = V.R(best.Value.imb, 1) });
                best.Value.c.Slot = best.Value.slot; best.Value.c.Phase = 0;
            }
            return new Dictionary<string, object>
            {
                ["imbalance_before_pct"] = V.R(before, 1), ["imbalance_after_pct"] = V.R(Imb(), 1), ["moves"] = moves,
                ["note"] = "engineering decision: review before applying (electrical.panel_reorder applies an approved list)",
            };
        }

        public static Dictionary<string, object> LoadReport(IList<Panel> panels, IList<Circuit> circuits)
        {
            var rows = new List<object>();
            foreach (var p in panels)
            {
                var mine = circuits.Where(c => string.Equals(c.Panel, p.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                var b = Balance(p, mine);
                rows.Add(new Dictionary<string, object>
                {
                    ["panel"] = p.Name, ["circuits"] = (long)mine.Count, ["spares"] = (long)mine.Count(c => c.Spare), ["total_va"] = b["total_va"],
                    ["imbalance_pct"] = b["imbalance_pct"], ["free_slots"] = (long)(p.Slots - mine.Sum(c => c.Poles)),
                    ["amps_est"] = p.Voltage > 0 ? V.R(Geom2.D(b["total_va"]) / (p.Phases >= 3 ? p.Voltage * Math.Sqrt(3) : p.Voltage), 1) : (object)null,
                });
            }
            return new Dictionary<string, object> { ["panels"] = rows, ["total_va"] = V.R(circuits.Sum(c => c.LoadVa), 1) };
        }

        // ------------------------------------------------------------------ 3.4 lighting control

        /// <summary>
        /// Classifies each fixture's switch relation: native (electrical switch system), parameter (Switch ID), graphic (only drawn
        /// in the same group) or pending. A fixture whose native and parameter relations disagree is reported.
        /// </summary>
        public static Dictionary<string, object> SwitchAudit(IList<IDictionary<string, object>> fixtures, IList<IDictionary<string, object>> switches)
        {
            var sw = switches.ToDictionary(s => V.S(s, "id") ?? Guid.NewGuid().ToString("N"), s => s);
            var marks = new HashSet<string>(switches.Select(s => V.S(s, "mark")).Where(m => m != null), StringComparer.OrdinalIgnoreCase);
            var res = new AuditResult { Total = fixtures.Count };
            var counts = new Dictionary<string, long> { ["native"] = 0, ["parameter"] = 0, ["graphic"] = 0, ["pending"] = 0 };
            var perSwitch = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in fixtures)
            {
                var id = V.S(f, "id");
                var native = V.S(f, "native_switch"); var param = V.S(f, "switch_param"); var graphic = V.S(f, "graphic_group");
                string kind;
                if (native != null) kind = "native";
                else if (param != null) kind = "parameter";
                else if (graphic != null) kind = "graphic";
                else kind = "pending";
                counts[kind]++;
                var key = native != null && sw.TryGetValue(native, out var s0) ? V.S(s0, "mark") ?? native : param ?? graphic;
                if (key != null) perSwitch[key] = perSwitch.TryGetValue(key, out var c) ? c + 1 : 1;
                if (kind == "pending") res.Add(id, "no_switch_relation");
                if (kind == "graphic") res.Add(id, "graphic_only_relation", ("group", graphic));
                if (native != null && param != null && sw.TryGetValue(native, out var s1) && !string.Equals(V.S(s1, "mark"), param, StringComparison.OrdinalIgnoreCase))
                    res.Add(id, "native_vs_parameter_mismatch", ("native", V.S(s1, "mark")), ("parameter", param));
                if (param != null && marks.Count > 0 && !marks.Contains(param)) res.Add(id, "switch_mark_not_found", ("mark", param));
            }
            var unused = switches.Where(s => V.S(s, "mark") != null && !perSwitch.ContainsKey(V.S(s, "mark")) && !perSwitch.ContainsKey(V.S(s, "id") ?? "")).Select(s => (object)V.S(s, "mark")).ToList();
            return res.ToDict(new Dictionary<string, object>
            {
                ["relations"] = counts.ToDictionary(x => x.Key, x => (object)x.Value), ["switches"] = (long)switches.Count,
                ["fixtures_per_switch"] = perSwitch.ToDictionary(x => x.Key, x => (object)x.Value), ["switches_without_fixtures"] = unused,
                ["api_note"] = "native = switch system read through the Revit API of this version; parameter = Switch ID; graphic = same drawn group only",
            });
        }
    }
}
