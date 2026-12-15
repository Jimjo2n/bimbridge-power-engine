// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Bimbridge.Engine.Volta
{
    /// <summary>Scope §6 — transfer between independent models with dependency resolution and protection of target edits.</summary>
    public static class Transfer
    {
        public sealed class Item
        {
            public string Key, UniqueId, Category, Family, Type, Hash, BaselineHash, Host, View, Circuit, Kind;
            public double X, Y, Z;
            public List<string> Depends = new List<string>();
            public static Item From(IDictionary<string, object> d)
            {
                var at = d.TryGetValue("at", out var a) && a != null ? Geom2.Pt(a) : new double[] { 0, 0, 0 };
                return new Item
                {
                    Key = V.S(d, "key") ?? V.S(d, "uid") ?? V.S(d, "id"), UniqueId = V.S(d, "uid"), Category = V.S(d, "category"), Family = V.S(d, "family"), Type = V.S(d, "type"),
                    Hash = V.S(d, "hash"), BaselineHash = V.S(d, "baseline_hash"), Host = V.S(d, "host"), View = V.S(d, "view"), Circuit = V.S(d, "circuit"), Kind = V.S(d, "kind") ?? "element",
                    X = at[0], Y = at.Length > 1 ? at[1] : 0, Z = at.Length > 2 ? at[2] : 0, Depends = V.Strs(d, "depends"),
                };
            }
            public string FT => (Family ?? "") + " : " + (Type ?? "");
        }

        /// <summary>
        /// Preview: equivalents (same identity or same family/type at the same place), substitutions (family exists, type differs or is
        /// renamed), new families, protected conflicts (target edited since the baseline), circuits to keep and dependency order.
        /// </summary>
        public static Dictionary<string, object> Preview(IList<Item> source, IList<Item> target, IDictionary<string, string> typeMap, double placeTol = 0.01)
        {
            var tgtByUid = target.Where(t => t.UniqueId != null).GroupBy(t => t.UniqueId).ToDictionary(g => g.Key, g => g.First());
            var tgtFamilies = new HashSet<string>(target.Select(t => t.Family).Where(f => f != null), StringComparer.OrdinalIgnoreCase);
            var tgtTypes = new HashSet<string>(target.Select(t => t.FT), StringComparer.OrdinalIgnoreCase);
            var grid = new SpatialGrid<Item>(1);
            foreach (var t in target) grid.Add(new Box2(t.X, t.Y, t.X, t.Y), t);
            var equivalent = new List<object>(); var copy = new List<object>(); var substitute = new List<object>(); var conflicts = new List<object>();
            var newFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in source)
            {
                Item match = null;
                if (s.UniqueId != null && tgtByUid.TryGetValue(s.UniqueId, out var byUid)) match = byUid;
                else match = grid.Query(new Box2(s.X, s.Y, s.X, s.Y), placeTol).Select(x => x.item).FirstOrDefault(t => string.Equals(t.Category, s.Category, StringComparison.OrdinalIgnoreCase) && Math.Abs(t.Z - s.Z) <= placeTol * 10);
                if (match != null)
                {
                    var editedInTarget = match.BaselineHash != null && match.Hash != match.BaselineHash;
                    var differs = s.Hash != null && match.Hash != null && s.Hash != match.Hash;
                    if (editedInTarget && differs) conflicts.Add(new Dictionary<string, object> { ["source"] = s.Key, ["target"] = match.Key, ["reason"] = "edited in target since baseline; target kept" });
                    else equivalent.Add(new Dictionary<string, object> { ["source"] = s.Key, ["target"] = match.Key, ["update"] = differs && !editedInTarget });
                    continue;
                }
                if (s.Family != null && !tgtFamilies.Contains(s.Family)) newFamilies.Add(s.Family);
                else if (s.Family != null && !tgtTypes.Contains(s.FT))
                {
                    var mapped = typeMap != null && typeMap.TryGetValue(s.FT, out var m) ? m : null;
                    substitute.Add(new Dictionary<string, object> { ["source"] = s.Key, ["type"] = s.FT, ["use"] = mapped ?? "(duplicate type into target)" });
                }
                copy.Add(s.Key);
            }
            var order = DependencyOrder(source, out var cycles);
            var circuits = source.Where(s => s.Circuit != null).Select(s => s.Circuit).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            return new Dictionary<string, object>
            {
                ["equivalent"] = (long)equivalent.Count, ["to_copy"] = (long)copy.Count, ["substitutions"] = (long)substitute.Count, ["new_families"] = (long)newFamilies.Count,
                ["circuits_to_keep"] = (long)circuits, ["conflicts"] = (long)conflicts.Count,
                ["detail"] = new Dictionary<string, object>
                {
                    ["equivalent"] = equivalent.Take(200).ToList(), ["copy"] = copy.Take(500).Cast<object>().ToList(), ["substitutions"] = substitute, ["new_families"] = newFamilies.Cast<object>().ToList(), ["conflicts"] = conflicts,
                },
                ["order"] = order.Cast<object>().ToList(), ["dependency_cycles"] = cycles.Cast<object>().ToList(),
                ["rebuild"] = new List<object> { "families/types", "hosts", "elements", "circuits", "views", "dimension references", "wires", "sheets/viewports" },
            };
        }

        /// <summary>Copy order so every dependency goes first (families → hosts → elements → views → annotations → sheets).</summary>
        public static List<string> DependencyOrder(IList<Item> items, out List<string> cycles)
        {
            var keys = new HashSet<string>(items.Select(i => i.Key));
            var deps = items.ToDictionary(i => i.Key, i => i.Depends.Concat(i.Host != null ? new[] { i.Host } : new string[0]).Concat(i.View != null ? new[] { i.View } : new string[0]).Where(keys.Contains).Distinct().ToList());
            var rank = new Dictionary<string, int> { ["family"] = 0, ["type"] = 1, ["level"] = 1, ["host"] = 2, ["element"] = 3, ["wire"] = 4, ["view"] = 5, ["annotation"] = 6, ["dimension"] = 6, ["sheet"] = 7, ["viewport"] = 8 };
            var kind = items.ToDictionary(i => i.Key, i => i.Kind);
            var order = new List<string>(); var state = new Dictionary<string, int>(); cycles = new List<string>();
            var cyc = cycles;
            void Visit(string k)
            {
                if (state.TryGetValue(k, out var s)) { if (s == 1) cyc.Add(k); return; }
                state[k] = 1;
                foreach (var d in deps[k]) Visit(d);
                state[k] = 2; order.Add(k);
            }
            foreach (var k in items.OrderBy(i => rank.TryGetValue(i.Kind ?? "element", out var r) ? r : 3).Select(i => i.Key)) Visit(k);
            return order;
        }

        /// <summary>After the transfer: every source item has its counterpart, hosts/circuits are kept, protected target edits untouched.</summary>
        public static Dictionary<string, object> Verify(IList<Item> source, IList<Item> after, IDictionary<string, string> mapping, IList<Item> protectedBefore)
        {
            var byKey = after.GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.First());
            var res = new AuditResult { Total = source.Count };
            foreach (var s in source)
            {
                var tk = mapping != null && mapping.TryGetValue(s.Key, out var m) ? m : s.Key;
                if (!byKey.TryGetValue(tk, out var t)) { res.Add(s.Key, "missing_in_target"); continue; }
                if (s.Circuit != null && !string.Equals(s.Circuit, t.Circuit, StringComparison.OrdinalIgnoreCase)) res.Add(s.Key, "circuit_lost", ("expected", s.Circuit), ("found", t.Circuit));
                if (s.Host != null && t.Host == null) res.Add(s.Key, "host_lost");
                if (Geom2.Dist(s.X, s.Y, t.X, t.Y) > 0.01 || Math.Abs(s.Z - t.Z) > 0.01) res.Add(s.Key, "moved", ("distance_ft", V.R(Geom2.Dist(s.X, s.Y, t.X, t.Y), 4)));
            }
            if (protectedBefore != null)
                foreach (var p in protectedBefore)
                    if (!byKey.TryGetValue(p.Key, out var a)) res.Add(p.Key, "protected_target_element_removed");
                    else if (p.Hash != null && a.Hash != p.Hash) res.Add(p.Key, "protected_target_element_changed");
            return res.ToDict();
        }
    }

    /// <summary>Scope §7 — sheet composition, automatic dimensions, host-based elevations and live legends.</summary>
    public static class SheetDocs
    {
        // ------------------------------------------------------------------ 7.1 layout

        public sealed class Vp { public string Id; public double W, H; public double Scale; public double TitleW; public int Priority; public List<double> Scales; }

        /// <summary>
        /// Usable area = sheet − margins − title block − occupied boxes. Views are packed largest first on shelves (left→right,
        /// top→bottom); when one does not fit, the next larger available scale is tried. All sizes on paper (mm).
        /// </summary>
        public static Dictionary<string, object> Layout(Box2 sheet, double margin, IList<Box2> blocked, IList<Vp> views, double gap = 6)
        {
            var usable = sheet.Inflate(-margin);
            var placed = new List<(string id, Box2 box, double scale)>();
            var unplaced = new List<object>();
            var obstacles = blocked.ToList();
            foreach (var v in views.OrderBy(v => v.Priority).ThenByDescending(v => v.W * v.H))
            {
                var tried = new List<double> { v.Scale };
                if (v.Scales != null) tried.AddRange(v.Scales.Where(s => s > v.Scale).OrderBy(s => s));
                Box2? spot = null; double usedScale = v.Scale;
                foreach (var sc in tried)
                {
                    var k = v.Scale / sc; var w = Math.Max(v.W * k, v.TitleW) + gap; var h = v.H * k + 8 + gap; // 8 mm for the view title
                    spot = FindSpot(usable, obstacles.Concat(placed.Select(p => p.box)).ToList(), w, h);
                    if (spot != null) { usedScale = sc; break; }
                }
                if (spot == null) { unplaced.Add(new Dictionary<string, object> { ["id"] = v.Id, ["reason"] = "does not fit at any allowed scale" }); continue; }
                placed.Add((v.Id, spot.Value, usedScale));
            }
            var used = placed.Sum(p => p.box.Area);
            var free = usable.Area - blocked.Sum(b => b.OverlapArea(usable));
            return new Dictionary<string, object>
            {
                ["usable"] = usable.ToList(1),
                ["placements"] = placed.Select(p => (object)new Dictionary<string, object> { ["id"] = p.id, ["box_mm"] = p.box.ToList(1), ["center_mm"] = Geom2.P(p.box.Cx, p.box.Cy, 1), ["scale"] = p.scale }).ToList(),
                ["unplaced"] = unplaced, ["fill_pct"] = V.R(free > 0 ? used / free * 100 : 0, 1),
            };
        }

        private static Box2? FindSpot(Box2 area, IList<Box2> obstacles, double w, double h)
        {
            if (w > area.W || h > area.H) return null;
            var xs = new SortedSet<double> { area.MinX }; var ys = new SortedSet<double>(Comparer<double>.Create((a, b) => b.CompareTo(a))) { area.MaxY };
            foreach (var o in obstacles) { xs.Add(o.MaxX); ys.Add(o.MinY); }
            foreach (var y in ys)
                foreach (var x in xs)
                {
                    var b = new Box2(x, y - h, x + w, y);
                    if (!area.Contains(b)) continue;
                    if (obstacles.Any(o => o.Intersects(b))) continue;
                    return b;
                }
            return null;
        }

        // ------------------------------------------------------------------ 7.2 automatic dimensions

        /// <summary>
        /// Positions (feet along the dimension line) of element centres and references; returns chains (continuous, baseline or
        /// independent) with text overlaps detected at the print scale and moved to a second row when they collide.
        /// </summary>
        public static Dictionary<string, object> DimensionChains(IList<(string id, double pos)> centers, IList<(string id, double pos)> refs, string mode, double scale, double textMmPerChar = 1.8, double textHeightMm = 2.5)
        {
            var k = 304.8 / scale;
            var pts = refs.Select(r => (r.id, r.pos, isRef: true)).Concat(centers.Select(c => (c.id, c.pos, isRef: false))).OrderBy(p => p.pos).ToList();
            var segs = new List<(string a, string b, double from, double to)>();
            if (pts.Count < 2) return new Dictionary<string, object> { ["chains"] = new List<object>(), ["warning"] = "needs at least one reference and one element" };
            var origin = refs.Count > 0 ? refs.OrderBy(r => r.pos).First() : (pts[0].id, pts[0].pos);
            switch (mode)
            {
                case "baseline": case "cumulative":
                    foreach (var p in pts.Where(p => p.id != origin.Item1)) segs.Add((origin.Item1, p.id, origin.Item2, p.pos)); break;
                case "independent":
                    foreach (var c in centers)
                    {
                        var r = refs.OrderBy(x => Math.Abs(x.pos - c.pos)).FirstOrDefault();
                        if (r.id != null) segs.Add((r.id, c.id, Math.Min(r.pos, c.pos), Math.Max(r.pos, c.pos)));
                    }
                    break;
                default:
                    for (var i = 0; i + 1 < pts.Count; i++) segs.Add((pts[i].id, pts[i + 1].id, pts[i].pos, pts[i + 1].pos)); break;
            }
            var rows = new List<List<Box2>>();
            var outSegs = new List<object>(); long overlaps = 0;
            foreach (var s in segs)
            {
                var len = Math.Abs(s.to - s.from);
                var text = FeetInches(len);
                var tw = text.Length * textMmPerChar;
                var mid = (s.from + s.to) / 2 * k;
                var box = Box2.Around(mid, 0, tw, textHeightMm);
                var row = 0;
                if (mode == "baseline" || mode == "cumulative") row = outSegs.Count;
                else
                {
                    while (row < rows.Count && rows[row].Any(b => b.Intersects(box))) row++;
                    if (row > 0) overlaps++;
                    if (tw > len * k) overlaps += 0; // text wider than the segment: Revit moves it out; counted as a row change only if it collides
                }
                while (rows.Count <= row) rows.Add(new List<Box2>());
                rows[row].Add(box);
                outSegs.Add(new Dictionary<string, object> { ["from"] = s.a, ["to"] = s.b, ["length_ft"] = V.R(len, 5), ["text"] = text, ["row"] = (long)row });
            }
            return new Dictionary<string, object> { ["mode"] = mode, ["segments"] = outSegs, ["rows"] = (long)rows.Count, ["text_collisions_moved"] = overlaps };
        }

        public static string FeetInches(double ft)
        {
            var totalIn = Math.Round(ft * 12 * 8) / 8; var f = (int)Math.Floor(totalIn / 12); var i = totalIn - f * 12;
            return f.ToString(CultureInfo.InvariantCulture) + "'-" + i.ToString("0.###", CultureInfo.InvariantCulture) + "\"";
        }

        // ------------------------------------------------------------------ 7.3 host-based elevations

        public sealed class Hosted { public string Id, Host; public double[] At; public double[] Normal; public double[] Min, Max; }

        /// <summary>Groups hosted elements by host and face direction; one section per group looking at the mounting face, cropped around the group.</summary>
        public static List<Dictionary<string, object>> HostSections(IList<Hosted> items, double marginFt = 1.5, double depthFt = 3, double heightFt = 10, double faceAngleTolDeg = 10)
        {
            var groups = new List<(string host, double[] n, List<Hosted> members)>();
            foreach (var it in items)
            {
                var n = Norm(it.Normal ?? new double[] { 0, 1, 0 });
                var g = groups.FirstOrDefault(x => x.host == it.Host && Math.Acos(Math.Max(-1, Math.Min(1, x.n[0] * n[0] + x.n[1] * n[1]))) * 180 / Math.PI <= faceAngleTolDeg);
                if (g.members == null) groups.Add((it.Host, n, new List<Hosted> { it })); else g.members.Add(it);
            }
            var outp = new List<Dictionary<string, object>>();
            foreach (var g in groups)
            {
                var n = g.n; var t = new[] { -n[1], n[0] };      // along the face
                var along = g.members.Select(m => m.At[0] * t[0] + m.At[1] * t[1]).ToList();
                var zs = g.members.Select(m => m.At.Length > 2 ? m.At[2] : 0).ToList();
                double a0 = along.Min() - marginFt, a1 = along.Max() + marginFt;
                var c = new[] { g.members.Average(m => m.At[0]), g.members.Average(m => m.At[1]) };
                var off = g.members.Average(m => m.At[0] * n[0] + m.At[1] * n[1]);
                var mid = (a0 + a1) / 2;
                var origin = new[] { t[0] * mid + n[0] * (off + depthFt / 2), t[1] * mid + n[1] * (off + depthFt / 2) };
                outp.Add(new Dictionary<string, object>
                {
                    ["host"] = g.host, ["members"] = g.members.Select(m => (object)m.Id).ToList(), ["count"] = (long)g.members.Count,
                    ["view_direction"] = Geom2.P(new[] { -n[0], -n[1], 0.0 }, 6), ["right"] = Geom2.P(new[] { -t[0], -t[1], 0.0 }, 6), ["origin"] = Geom2.P(new[] { origin[0], origin[1], 0.0 }, 5),
                    ["width_ft"] = V.R(a1 - a0, 4), ["z_min"] = V.R(Math.Min(0, zs.Min() - marginFt), 4), ["z_max"] = V.R(Math.Max(heightFt, zs.Max() + marginFt), 4), ["depth_ft"] = depthFt,
                    ["center"] = Geom2.P(c), ["name_hint"] = "ELEV - " + (g.host ?? "host") + " - " + Compass(-n[0], -n[1]),
                });
            }
            return outp;
        }

        private static double[] Norm(double[] v) { var l = Math.Sqrt(v[0] * v[0] + v[1] * v[1]); return l < 1e-12 ? new double[] { 0, 1 } : new[] { v[0] / l, v[1] / l }; }
        private static string Compass(double x, double y) { var a = (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360; var n = new[] { "E", "NE", "N", "NW", "W", "SW", "S", "SE" }; return n[(int)Math.Round(a / 45) % 8]; }

        // ------------------------------------------------------------------ 7.4 legends

        /// <summary>Rows for the types used in a view (only those), with the fields present and a count; missing data listed per row.</summary>
        public static Dictionary<string, object> Legend(IList<IDictionary<string, object>> instances, IList<string> fields)
        {
            var rows = new List<object>(); var missing = new List<object>();
            foreach (var g in instances.GroupBy(i => (V.S(i, "family") ?? "") + " : " + (V.S(i, "type") ?? "")).OrderBy(g => V.S(g.First(), "category")).ThenBy(g => g.Key))
            {
                var f = g.First();
                var row = new Dictionary<string, object> { ["family_type"] = g.Key, ["category"] = V.S(f, "category"), ["count"] = (long)g.Count(), ["type_id"] = V.S(f, "type_id") };
                var miss = new List<object>();
                foreach (var k in fields) { var v = V.S(f, k); row[k] = v ?? ""; if (string.IsNullOrWhiteSpace(v)) miss.Add(k); }
                rows.Add(row);
                if (miss.Count > 0) missing.Add(new Dictionary<string, object> { ["family_type"] = g.Key, ["missing"] = miss });
            }
            return new Dictionary<string, object> { ["rows"] = rows, ["types"] = (long)rows.Count, ["fields"] = fields.Cast<object>().ToList(), ["missing_data"] = missing };
        }

        /// <summary>Plan ↔ legend correspondence: types in the plan without a legend row, and legend rows whose type is gone.</summary>
        public static Dictionary<string, object> LegendCheck(IEnumerable<string> planTypes, IEnumerable<string> legendTypes)
        {
            var p = new HashSet<string>(planTypes, StringComparer.OrdinalIgnoreCase); var l = new HashSet<string>(legendTypes, StringComparer.OrdinalIgnoreCase);
            var notInLegend = p.Where(x => !l.Contains(x)).Cast<object>().ToList(); var stale = l.Where(x => !p.Contains(x)).Cast<object>().ToList();
            return new Dictionary<string, object> { ["in_sync"] = notInLegend.Count == 0 && stale.Count == 0, ["missing_in_legend"] = notInLegend, ["not_used_in_plan"] = stale };
        }
    }
}
