// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Volta
{
    /// <summary>
    /// Scope §2 — visual quality at print scale. Everything is measured on paper (mm) so the result matches what the person sees
    /// on the printed sheet: model feet × 304.8 / scale. The Revit side only collects boxes; all decisions live here and are testable.
    /// </summary>
    public static class VisualQc
    {
        public sealed class Item
        {
            public string Id;
            public string Kind;            // text, tag, dim, symbol, wire, note, model, line, keynote, leader
            public Box2 Box;               // view coordinates, feet
            public string Host;            // tag/label host element id
            public double[] HostAt;        // host center, feet
            public double PenMm;           // printed line weight
            public bool Visible = true;
            public string HiddenBy;        // category, filter, workset, override, link, phase, crop, temporary
            public bool Expected = true;   // the element is meant to be visible (e.g. part of the discipline)
            public bool FromLink;
            public double[][] Segments;    // optional: line geometry as [x1,y1,x2,y2]
            public string Text;

            public bool IsAnnotation => Kind == "text" || Kind == "tag" || Kind == "dim" || Kind == "note" || Kind == "keynote";
            public bool IsLabel => Kind == "text" || Kind == "tag" || Kind == "note" || Kind == "keynote";

            public static Item From(IDictionary<string, object> d) => new Item
            {
                Id = V.S(d, "id"), Kind = (V.S(d, "kind") ?? "model").ToLowerInvariant(), Box = Box2.FromObject(d["box"]),
                Host = V.S(d, "host"), HostAt = d.TryGetValue("host_at", out var h) && h != null ? Geom2.Pt(h) : null,
                PenMm = V.N(d, "pen_mm"), Visible = V.B(d, "visible", true), HiddenBy = V.S(d, "hidden_by"),
                Expected = V.B(d, "expected", true), FromLink = V.B(d, "from_link"), Text = V.S(d, "text"),
                Segments = d.TryGetValue("segments", out var s) && s is IEnumerable<object> e ? e.Select(x => Geom2.Pt(x)).ToArray() : null,
            };
        }

        public sealed class Options
        {
            public double Scale = 100;              // 1:scale
            public Box2? Crop;                      // crop region, feet
            public double MinPenMm = 0.13;          // thinner lines vanish on most plotters
            public double MinSymbolMm = 1.5;        // a symbol smaller than this on paper loses definition
            public double MaxTagDistanceMm = 25;    // tag farther than this from its host reads as orphan
            public double MinClearanceMm = 0;       // extra clearance required between labels
            public bool PrintMode = true;           // thin lines off: use real pens
            public HashSet<string> Checks = new HashSet<string> { "overlap", "visibility", "lineweights", "labels", "wires", "crop" };
            public bool IgnoreLinkedNotes = false;
        }

        public static double ToMm(double feet, double scale) => feet * 304.8 / scale;

        public static Dictionary<string, object> Audit(IList<Item> items, Options o, ICollection<string> exportedVisibleIds = null)
        {
            var k = 304.8 / o.Scale;                    // feet → paper mm
            var paper = items.Select(i => (i, box: i.Box.Scale(k))).ToList();
            var res = new AuditResult { Total = items.Count };
            var grid = new SpatialGrid<int>(20);
            for (var n = 0; n < paper.Count; n++) if (paper[n].i.Visible) grid.Add(paper[n].box, n);
            var counts = new Dictionary<string, long>();
            void Count(string key) => counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;

            if (o.Checks.Contains("overlap") || o.Checks.Contains("labels"))
            {
                for (var n = 0; n < paper.Count; n++)
                {
                    var (a, ab) = paper[n];
                    if (!a.Visible || !a.IsLabel) continue;
                    foreach (var (bb, m) in grid.Query(ab, o.MinClearanceMm))
                    {
                        if (m == n) continue;
                        var b = paper[m].i;
                        if (b.Id == a.Host || a.Id == b.Host) { if (b.Kind == "symbol" || b.Kind == "model") { res.Add(a.Id, "covers_own_host", ("other", b.Id)); Count("covers_host"); } continue; }
                        // each label pair only once
                        if (b.IsLabel && m < n) continue;
                        var area = ab.OverlapArea(bb);
                        if (b.IsLabel)
                        {
                            if (area > 0 || ab.Gap(bb) < o.MinClearanceMm) { res.Add(a.Id, "label_overlap", ("other", b.Id), ("overlap_mm2", V.R(area, 2))); Count("label_overlap"); }
                        }
                        else if (b.Kind == "symbol" && area > 0) { res.Add(a.Id, "covers_symbol", ("other", b.Id), ("overlap_mm2", V.R(area, 2))); Count("covers_symbol"); }
                        else if ((b.Kind == "wire" || b.Kind == "line" || b.Kind == "leader" || b.Kind == "dim") && LineCrosses(b, ab, k)) { res.Add(a.Id, "line_over_text", ("other", b.Id), ("kind", b.Kind)); Count("line_over_text"); }
                        else if (b.Kind == "note" && b.FromLink && !o.IgnoreLinkedNotes && area > 0) { res.Add(a.Id, "linked_note_interferes", ("other", b.Id)); Count("linked_note"); }
                    }
                }
                // dimension text against dimension text
                var dims = paper.Where(p => p.i.Visible && p.i.Kind == "dim").ToList();
                for (var x = 0; x < dims.Count; x++)
                    for (var y = x + 1; y < dims.Count; y++)
                        if (dims[x].box.OverlapArea(dims[y].box) > 0) { res.Add(dims[x].i.Id, "dimension_overlap", ("other", dims[y].i.Id)); Count("dimension_overlap"); }
            }

            if (o.Checks.Contains("labels"))
                foreach (var (a, ab) in paper)
                {
                    if (!a.Visible || a.Kind != "tag" || a.HostAt == null) continue;
                    var d = ab.DistanceTo(a.HostAt[0] * k, a.HostAt[1] * k);
                    if (d > o.MaxTagDistanceMm) { res.Add(a.Id, "tag_far_from_host", ("host", a.Host), ("distance_mm", V.R(d, 1))); Count("tag_far"); }
                }

            if (o.Checks.Contains("crop") && o.Crop.HasValue)
            {
                var crop = o.Crop.Value.Scale(k);
                foreach (var (a, ab) in paper)
                    if (a.Visible && a.IsAnnotation && !crop.Contains(ab)) { res.Add(a.Id, crop.Intersects(ab) ? "annotation_cut_by_crop" : "annotation_outside_crop"); Count("crop"); }
            }

            if (o.Checks.Contains("visibility"))
                foreach (var a in items)
                    if (!a.Visible && a.Expected) { res.Add(a.Id, "hidden_unintentionally", ("hidden_by", a.HiddenBy ?? "unknown")); Count("hidden"); }

            if (o.Checks.Contains("lineweights"))
                foreach (var (a, ab) in paper)
                {
                    if (!a.Visible) continue;
                    if (a.PenMm > 0 && a.PenMm < o.MinPenMm) { res.Add(a.Id, "pen_too_thin", ("pen_mm", a.PenMm)); Count("pen"); }
                    if (a.Kind == "symbol" && Math.Max(ab.W, ab.H) < o.MinSymbolMm) { res.Add(a.Id, "symbol_too_small_on_paper", ("size_mm", V.R(Math.Max(ab.W, ab.H), 2))); Count("small_symbol"); }
                }

            if (o.Checks.Contains("wires"))
                foreach (var (a, ab) in paper)
                {
                    if (!a.Visible || a.Kind != "wire") continue;
                    foreach (var (sb, m) in grid.Query(ab))
                    {
                        var s = paper[m].i;
                        if (s.IsLabel && LineCrosses(a, sb, k)) { res.Add(a.Id, "wire_crosses_label", ("other", s.Id)); Count("wire_label"); }
                    }
                }

            var extra = new Dictionary<string, object> { ["scale"] = o.Scale, ["print_mode"] = o.PrintMode, ["counts"] = counts.ToDictionary(x => x.Key, x => (object)x.Value) };
            if (exportedVisibleIds != null)
            {
                var screen = new HashSet<string>(items.Where(i => i.Visible).Select(i => i.Id));
                var export = new HashSet<string>(exportedVisibleIds);
                var lost = screen.Where(id => !export.Contains(id)).ToList();
                var gained = export.Where(id => !screen.Contains(id)).ToList();
                foreach (var id in lost) res.Add(id, "missing_in_export");
                extra["screen_vs_export"] = new Dictionary<string, object> { ["missing_in_export"] = (long)lost.Count, ["only_in_export"] = (long)gained.Count, ["only_in_export_ids"] = gained.Take(50).Cast<object>().ToList() };
            }
            return res.ToDict(extra);
        }

        private static bool LineCrosses(Item line, Box2 paperBox, double k)
        {
            if (line.Segments == null || line.Segments.Length == 0) return false; // only the box is known: not enough to say "over the letters"
            foreach (var s in line.Segments)
                if (s.Length >= 4 && Geom2.SegmentBox(s[0] * k, s[1] * k, s[2] * k, s[3] * k, paperBox.Inflate(-0.05))) return true;
            return false;
        }

        // ---------------------------------------------------------------- 2.2 resolve

        /// <summary>
        /// Moves only movable annotations (tags/text/notes) to free positions near their host. Keeps the association, prefers the
        /// shortest leader, aligns labels of the same family on a common offset when one is free. Returns moves in feet.
        /// </summary>
        public static Dictionary<string, object> Resolve(IList<Item> items, double scale, double clearanceMm, bool preserveModel = true, int maxRings = 6)
        {
            var k = 304.8 / scale;
            var boxes = items.ToDictionary(i => i.Id, i => i.Box.Scale(k));
            var grid = new SpatialGrid<string>(20);
            foreach (var i in items) if (i.Visible) grid.Add(boxes[i.Id], i.Id);
            var byId = items.ToDictionary(i => i.Id);
            bool Collides(string id, Box2 b)
            {
                foreach (var (ob, oid) in grid.Query(b, clearanceMm))
                {
                    if (oid == id) continue;
                    var o = byId[oid];
                    if (o.Id == byId[id].Host) { if (b.Intersects(ob)) return true; continue; }
                    if (o.IsLabel || o.Kind == "symbol" || o.Kind == "dim") { if (b.Gap(ob) < clearanceMm || b.Intersects(ob)) return true; }
                    else if ((o.Kind == "wire" || o.Kind == "line" || o.Kind == "leader") && LineCrosses(o, b, k)) return true;
                }
                return false;
            }
            var moves = new List<object>(); var stuck = new List<object>(); var kept = 0L;
            var preferred = new Dictionary<string, (double dx, double dy)>(); // alignment: same kind+text length share an offset
            foreach (var a in items.Where(i => i.Visible && i.IsLabel).OrderByDescending(i => boxes[i.Id].Area))
            {
                var b = boxes[a.Id];
                if (!Collides(a.Id, b)) { kept++; continue; }
                var hx = a.HostAt != null ? a.HostAt[0] * k : b.Cx; var hy = a.HostAt != null ? a.HostAt[1] * k : b.Cy;
                var step = Math.Max(b.H, 2.0) + clearanceMm;
                Box2? best = null; double bestCost = double.MaxValue;
                var key = a.Kind + ":" + (a.Text?.Length ?? 0);
                var candidates = new List<(double x, double y)>();
                if (preferred.TryGetValue(key, out var pref)) candidates.Add((hx + pref.dx, hy + pref.dy));
                for (var ring = 1; ring <= maxRings; ring++)
                    for (var dir = 0; dir < 8; dir++)
                    {
                        var ang = dir * Math.PI / 4;
                        candidates.Add((hx + Math.Cos(ang) * (b.W / 2 + ring * step), hy + Math.Sin(ang) * (b.H / 2 + ring * step)));
                    }
                foreach (var (cx, cy) in candidates)
                {
                    var nb = Box2.Around(cx, cy, b.W, b.H);
                    if (Collides(a.Id, nb)) continue;
                    var cost = Geom2.Dist(cx, cy, hx, hy) + (cy < hy ? 0.5 : 0); // prefer above/right, as drafters do
                    if (cost < bestCost) { bestCost = cost; best = nb; }
                }
                if (best == null) { stuck.Add(new Dictionary<string, object> { ["id"] = a.Id, ["reason"] = "no_free_position" }); continue; }
                var nbx = best.Value;
                var dxmm = nbx.Cx - b.Cx; var dymm = nbx.Cy - b.Cy;
                preferred[key] = (nbx.Cx - hx, nbx.Cy - hy);
                boxes[a.Id] = nbx; grid.Add(nbx, a.Id);
                var leaderMm = a.HostAt != null ? nbx.DistanceTo(hx, hy) : 0;
                moves.Add(new Dictionary<string, object>
                {
                    ["id"] = a.Id, ["dx_ft"] = V.R(dxmm / k, 5), ["dy_ft"] = V.R(dymm / k, 5), ["dx_mm"] = V.R(dxmm, 2), ["dy_mm"] = V.R(dymm, 2),
                    ["leader"] = leaderMm > b.H, ["leader_mm"] = V.R(leaderMm, 1), ["host"] = a.Host,
                });
            }
            return new Dictionary<string, object>
            {
                ["moves"] = moves, ["unresolved"] = stuck, ["already_clear"] = kept, ["preserve_model"] = preserveModel,
                ["minimum_clearance_mm"] = clearanceMm, ["note"] = "only annotations move; associations are kept",
            };
        }

        // ---------------------------------------------------------------- 2.3 compare

        public sealed class Snap { public string Key, Kind, Text; public Box2 Box; public string Hash; }

        /// <summary>Overlay of two revisions of the same sheet: added (green), removed (red), moved (amber), unchanged (grey).</summary>
        public static Dictionary<string, object> Compare(IList<Snap> before, IList<Snap> after, double moveTolFt = 0.01, ICollection<string> expectedChanged = null)
        {
            var b = before.GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First());
            var a = after.GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First());
            var added = a.Keys.Where(x => !b.ContainsKey(x)).ToList();
            var removed = b.Keys.Where(x => !a.ContainsKey(x)).ToList();
            var moved = new List<object>(); var changed = new List<object>(); long same = 0;
            var touched = new HashSet<string>(added.Concat(removed));
            foreach (var key in a.Keys.Where(b.ContainsKey))
            {
                var x = b[key]; var y = a[key];
                var d = Geom2.Dist(x.Box.Cx, x.Box.Cy, y.Box.Cx, y.Box.Cy);
                var contentChanged = (x.Hash ?? x.Text) != (y.Hash ?? y.Text);
                if (d > moveTolFt) { moved.Add(new Dictionary<string, object> { ["key"] = key, ["kind"] = y.Kind, ["distance_ft"] = V.R(d, 4) }); touched.Add(key); }
                else if (contentChanged) { changed.Add(new Dictionary<string, object> { ["key"] = key, ["kind"] = y.Kind }); touched.Add(key); }
                else same++;
            }
            var res = new Dictionary<string, object>
            {
                ["added"] = added.Cast<object>().ToList(), ["removed"] = removed.Cast<object>().ToList(), ["moved"] = moved, ["changed"] = changed,
                ["unchanged"] = same,
                ["legend"] = new Dictionary<string, object> { ["added"] = "green #00A651", ["removed"] = "red #E01B24", ["moved"] = "amber #F5A400", ["changed"] = "amber #F5A400", ["unchanged"] = "grey #9AA0A6" },
            };
            if (expectedChanged != null)
            {
                var exp = new HashSet<string>(expectedChanged);
                var unexpected = touched.Where(t => !exp.Contains(t)).ToList();
                res["limited_to_expected"] = unexpected.Count == 0;
                res["unexpected_changes"] = unexpected.Cast<object>().ToList();
                res["expected_not_changed"] = exp.Where(e => !touched.Contains(e)).Cast<object>().ToList();
            }
            return res;
        }

        /// <summary>Colour (RGB) used for each class in the overlay view.</summary>
        public static readonly IReadOnlyDictionary<string, int[]> OverlayColors = new Dictionary<string, int[]>
        {
            ["added"] = new[] { 0, 166, 81 }, ["removed"] = new[] { 224, 27, 36 }, ["moved"] = new[] { 245, 164, 0 }, ["changed"] = new[] { 245, 164, 0 }, ["unchanged"] = new[] { 154, 160, 166 },
        };
    }
}
