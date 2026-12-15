// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Bimbridge.Engine.Volta
{
    /// <summary>Scope §4 — CAD to Revit: inventory with geometric signatures, alignment with reflection, electrical graph, incremental revisions.</summary>
    public static class CadVolta
    {
        public sealed class Block
        {
            public string Handle, Name, EffectiveName, Layer;
            public double X, Y, Rotation, ScaleX = 1, ScaleY = 1;
            public double[] VisibleCenter;
            public Dictionary<string, string> Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Dynamic = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public List<double[]> Segments = new List<double[]>();   // local geometry [x1,y1,x2,y2]
            public string Signature;

            public static Block From(IDictionary<string, object> d)
            {
                var at = d.TryGetValue("at", out var a) && a != null ? Geom2.Pt(a) : new[] { V.N(d, "x"), V.N(d, "y") };
                var b = new Block
                {
                    Handle = V.S(d, "handle"), Name = V.S(d, "name"), EffectiveName = V.S(d, "effective_name") ?? V.S(d, "name"), Layer = V.S(d, "layer"),
                    X = at[0], Y = at[1], Rotation = V.N(d, "rotation"), ScaleX = V.N(d, "scale_x", V.N(d, "scale", 1)), ScaleY = V.N(d, "scale_y", V.N(d, "scale", 1)),
                    VisibleCenter = d.TryGetValue("visible_center", out var vc) && vc != null ? Geom2.Pt(vc) : null,
                    Segments = d.TryGetValue("segments", out var s) && s is IEnumerable<object> e ? e.Select(Geom2.Pt).ToList() : new List<double[]>(),
                };
                if (d.TryGetValue("attributes", out var at2) && at2 is IDictionary<string, object> ad) foreach (var kv in ad) b.Attributes[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
                if (d.TryGetValue("dynamic", out var dy) && dy is IDictionary<string, object> dd) foreach (var kv in dd) b.Dynamic[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
                b.Signature = V.S(d, "signature") ?? GeometricSignature(b.Segments);
                return b;
            }
        }

        /// <summary>
        /// Rotation/scale-invariant signature of a block's visible geometry: sorted segment lengths normalised by the longest,
        /// plus the sorted pairwise angles. Anonymous dynamic blocks (*U290, *U293) with the same look share it.
        /// </summary>
        public static string GeometricSignature(IList<double[]> segs)
        {
            if (segs == null || segs.Count == 0) return null;
            var lens = segs.Where(s => s.Length >= 4).Select(s => Geom2.Dist(s[0], s[1], s[2], s[3])).ToList();
            if (lens.Count == 0) return null;
            var max = lens.Max(); if (max <= 0) return null;
            var norm = lens.Select(l => Math.Round(l / max, 2)).OrderBy(x => x);
            var angs = segs.Where(s => s.Length >= 4).Select(s => Math.Atan2(s[3] - s[1], s[2] - s[0])).ToList();
            var rel = new List<double>();
            for (var i = 0; i < angs.Count; i++) for (var j = i + 1; j < angs.Count && rel.Count < 400; j++)
                {
                    var d = Math.Abs(angs[i] - angs[j]) % Math.PI; d = Math.Min(d, Math.PI - d);
                    rel.Add(Math.Round(d * 180 / Math.PI / 5) * 5);
                }
            var text = string.Join(",", norm.Select(x => x.ToString("0.00", CultureInfo.InvariantCulture))) + "|" + string.Join(",", rel.OrderBy(x => x));
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text)), 0, 8).Replace("-", "").ToLowerInvariant();
        }

        // ------------------------------------------------------------------ 4.1 inventory

        public static Dictionary<string, object> Inventory(IList<Block> blocks, double dupTol = 0.01)
        {
            var anon = blocks.Where(b => b.Name != null && b.Name.StartsWith("*", StringComparison.Ordinal)).ToList();
            // anonymous names resolved by effective name; when the effective name is missing, by the signature of a named block
            var bySig = blocks.Where(b => b.Signature != null && b.EffectiveName != null && !b.EffectiveName.StartsWith("*", StringComparison.Ordinal))
                .GroupBy(b => b.Signature).ToDictionary(g => g.Key, g => g.First().EffectiveName);
            var resolved = 0L; var unresolved = new List<object>();
            foreach (var b in anon)
            {
                if (b.EffectiveName != null && !b.EffectiveName.StartsWith("*", StringComparison.Ordinal)) { resolved++; continue; }
                if (b.Signature != null && bySig.TryGetValue(b.Signature, out var n)) { b.EffectiveName = n; resolved++; }
                else unresolved.Add(new Dictionary<string, object> { ["handle"] = b.Handle, ["name"] = b.Name, ["signature"] = b.Signature });
            }
            var dups = new List<object>();
            foreach (var g in blocks.GroupBy(b => b.EffectiveName ?? b.Name))
            {
                var l = g.ToList();
                for (var i = 0; i < l.Count; i++) for (var j = i + 1; j < l.Count; j++)
                        if (Geom2.Dist(l[i].X, l[i].Y, l[j].X, l[j].Y) <= dupTol) dups.Add(new Dictionary<string, object> { ["a"] = l[i].Handle, ["b"] = l[j].Handle, ["name"] = g.Key });
            }
            var types = blocks.GroupBy(b => b.EffectiveName ?? b.Name).OrderByDescending(g => g.Count()).Select(g => (object)new Dictionary<string, object>
            {
                ["name"] = g.Key, ["count"] = (long)g.Count(), ["layers"] = g.Select(b => b.Layer).Where(x => x != null).Distinct().Cast<object>().ToList(),
                ["internal_names"] = g.Select(b => b.Name).Distinct().Take(5).Cast<object>().ToList(), ["signature"] = g.First().Signature,
                ["attributes"] = g.SelectMany(b => b.Attributes.Keys).Distinct().Cast<object>().ToList(), ["dynamic"] = g.SelectMany(b => b.Dynamic.Keys).Distinct().Cast<object>().ToList(),
            }).ToList();
            return new Dictionary<string, object>
            {
                ["blocks"] = (long)blocks.Count, ["types"] = types, ["anonymous"] = (long)anon.Count, ["anonymous_resolved"] = resolved,
                ["anonymous_unresolved"] = unresolved, ["duplicates"] = dups,
            };
        }

        // ------------------------------------------------------------------ 4.2 alignment

        /// <summary>
        /// Similarity transform from control points with optional reflection and free scale; reports residuals and a confidence.
        /// Revit = s·R·(F·cad) + T, F = mirror in X when reflected.
        /// </summary>
        public sealed class Transform2
        {
            public double Scale = 1, Rotation, Tx, Ty; public bool Reflect;
            public double[] Apply(double x, double y)
            {
                if (Reflect) x = -x;
                var c = Math.Cos(Rotation); var s = Math.Sin(Rotation);
                return new[] { Scale * (c * x - s * y) + Tx, Scale * (s * x + c * y) + Ty };
            }
            public Dictionary<string, object> ToDict() => new Dictionary<string, object> { ["scale"] = Scale, ["rotation_deg"] = V.R(Rotation * 180 / Math.PI, 6), ["tx"] = V.R(Tx, 6), ["ty"] = V.R(Ty, 6), ["reflect"] = Reflect };
            public static Transform2 FromDict(IDictionary<string, object> d) => new Transform2 { Scale = V.N(d, "scale", 1), Rotation = V.N(d, "rotation_deg") * Math.PI / 180, Tx = V.N(d, "tx"), Ty = V.N(d, "ty"), Reflect = V.B(d, "reflect") };
        }

        public static (Transform2 t, Dictionary<string, object> report) Align(IList<double[]> cad, IList<double[]> revit, double? fixedScale, bool allowReflection = true)
        {
            if (cad.Count != revit.Count || cad.Count < 2) throw new ArgumentException("need at least two control point pairs, same count on both sides");
            (Transform2, double) Solve(bool reflect)
            {
                var src = cad.Select(p => new[] { reflect ? -p[0] : p[0], p[1] }).ToList();
                double mx = src.Average(p => p[0]), my = src.Average(p => p[1]), nx = revit.Average(p => p[0]), ny = revit.Average(p => p[1]);
                double sxx = 0, sxy = 0, ss = 0;
                for (var i = 0; i < src.Count; i++)
                {
                    double ax = src[i][0] - mx, ay = src[i][1] - my, bx = revit[i][0] - nx, by = revit[i][1] - ny;
                    sxx += ax * bx + ay * by; sxy += ax * by - ay * bx; ss += ax * ax + ay * ay;
                }
                var rot = Math.Atan2(sxy, sxx);
                var free = ss > 0 ? Math.Sqrt(sxx * sxx + sxy * sxy) / ss : 1;
                var sc = fixedScale ?? free;
                var c = Math.Cos(rot); var s = Math.Sin(rot);
                var t = new Transform2 { Scale = sc, Rotation = rot, Reflect = reflect, Tx = nx - sc * (c * mx - s * my), Ty = ny - sc * (s * mx + c * my) };
                var err = 0.0;
                for (var i = 0; i < cad.Count; i++) { var p = t.Apply(cad[i][0], cad[i][1]); err = Math.Max(err, Geom2.Dist(p[0], p[1], revit[i][0], revit[i][1])); }
                return (t, err);
            }
            var normal = Solve(false);
            var best = normal;
            if (allowReflection && cad.Count >= 3) { var mir = Solve(true); if (mir.Item2 < normal.Item2 * 0.5) best = mir; }
            var tr = best.Item1;
            var residuals = new List<object>(); double rms = 0;
            for (var i = 0; i < cad.Count; i++) { var p = tr.Apply(cad[i][0], cad[i][1]); var e = Geom2.Dist(p[0], p[1], revit[i][0], revit[i][1]); rms += e * e; residuals.Add(V.R(e, 5)); }
            rms = Math.Sqrt(rms / cad.Count);
            var span = Box2.Union(revit.Select(p => new Box2(p[0], p[1], p[0], p[1])));
            var diag = Math.Max(1e-9, Math.Sqrt(span.W * span.W + span.H * span.H));
            var conf = cad.Count < 3 ? "low (2 points: no redundancy)" : rms / diag < 1e-4 ? "high" : rms / diag < 1e-3 ? "medium" : "low";
            var report = new Dictionary<string, object> { ["transform"] = tr.ToDict(), ["residuals_ft"] = residuals, ["rms_ft"] = V.R(rms, 5), ["max_ft"] = V.R(best.Item2, 5), ["confidence"] = conf, ["points"] = (long)cad.Count };
            if (fixedScale.HasValue) report["free_scale_check"] = V.R(Solve(tr.Reflect).Item1.Scale, 6);
            return (tr, report);
        }

        /// <summary>Saved transforms per drawing, reused for later revisions of the same drawing.</summary>
        public sealed class AlignmentStore
        {
            private readonly string _path;
            public AlignmentStore(string path) { _path = path; }
            public static AlignmentStore Default() => new AlignmentStore(Path.Combine(VoltaPaths.Root, "cad_alignments.json"));
            public Dictionary<string, object> All()
            {
                try { return File.Exists(_path) ? (Bimbridge.Protocol.Json.Parse(File.ReadAllText(_path)) as Dictionary<string, object>) ?? new Dictionary<string, object>() : new Dictionary<string, object>(); }
                catch (Exception) { return new Dictionary<string, object>(); }
            }
            public void Save(string drawing, string view, Transform2 t, Dictionary<string, object> report)
            {
                var all = All();
                all[Key(drawing, view)] = new Dictionary<string, object> { ["transform"] = t.ToDict(), ["rms_ft"] = report["rms_ft"], ["confidence"] = report["confidence"], ["saved_utc"] = DateTime.UtcNow.ToString("o") };
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                File.WriteAllText(_path, Bimbridge.Protocol.Json.Write(all));
            }
            public Transform2 Get(string drawing, string view)
            {
                var all = All();
                return all.TryGetValue(Key(drawing, view), out var o) && o is Dictionary<string, object> d && d["transform"] is Dictionary<string, object> td ? Transform2.FromDict(td) : null;
            }
            /// <summary>Drawing names drop the revision suffix: "Lighting_R2" and "Lighting_R1" share one alignment.</summary>
            public static string Key(string drawing, string view)
            {
                var n = Path.GetFileNameWithoutExtension(drawing ?? "").ToLowerInvariant();
                n = System.Text.RegularExpressions.Regex.Replace(n, @"([_\- ]?(rev|r|v)?\d+)$", "");
                return n + "|" + (view ?? "");
            }
        }

        // ------------------------------------------------------------------ 4.4 electrical graph

        public sealed class Prim { public string Handle, Type, Layer; public List<double[]> Points = new List<double[]>(); }
        public sealed class Label { public string Text; public double X, Y; }

        /// <summary>
        /// Lines, arcs and polylines become edges; endpoints closer than the tolerance merge into nodes; nodes inside a block's
        /// reach attach to it. Each connected component with devices is a circuit; an open end near a panel label is its home run.
        /// </summary>
        public static Dictionary<string, object> ElectricalGraph(IList<Prim> prims, IList<Block> blocks, IList<Label> labels, double tol, Func<Block, double> reach = null, Func<Block, string> classify = null)
        {
            reach = reach ?? (b => tol * 3);
            var nodes = new List<double[]>();
            var parent = new List<int>();
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[a] = b; }
            var grid = new SpatialGrid<int>(Math.Max(tol * 4, 1e-6));
            int Node(double[] p)
            {
                foreach (var (_, i) in grid.Query(new Box2(p[0], p[1], p[0], p[1]), tol)) if (Geom2.Dist(nodes[i][0], nodes[i][1], p[0], p[1]) <= tol) return i;
                nodes.Add(p); parent.Add(parent.Count); grid.Add(new Box2(p[0], p[1], p[0], p[1]), nodes.Count - 1); return nodes.Count - 1;
            }
            var degree = new Dictionary<int, int>();
            var edges = new List<(int a, int b, Prim p)>();
            foreach (var p in prims.Where(p => p.Points.Count >= 2))
            {
                var a = Node(p.Points[0]); var b = Node(p.Points[p.Points.Count - 1]);
                Union(a, b); edges.Add((a, b, p));
                degree[a] = degree.TryGetValue(a, out var x) ? x + 1 : 1; degree[b] = degree.TryGetValue(b, out var y) ? y + 1 : 1;
            }
            // attach nodes to blocks
            var nodeBlocks = new Dictionary<int, List<Block>>();
            var ambiguous = new List<object>();
            for (var i = 0; i < nodes.Count; i++)
            {
                var near = blocks.Where(b => Geom2.Dist(b.X, b.Y, nodes[i][0], nodes[i][1]) <= reach(b) + tol).ToList();
                if (near.Count > 1)
                {
                    var o = near.OrderBy(b => Geom2.Dist(b.X, b.Y, nodes[i][0], nodes[i][1])).ToList();
                    var d0 = Geom2.Dist(o[0].X, o[0].Y, nodes[i][0], nodes[i][1]); var d1 = Geom2.Dist(o[1].X, o[1].Y, nodes[i][0], nodes[i][1]);
                    if (d1 - d0 < tol) ambiguous.Add(new Dictionary<string, object> { ["at"] = Geom2.P(nodes[i]), ["candidates"] = o.Take(3).Select(b => (object)b.Handle).ToList() });
                    near = new List<Block> { o[0] };
                }
                if (near.Count == 1) nodeBlocks[i] = near;
            }
            // blocks connecting two components (a fixture between two arcs) join them
            var blockNode = new Dictionary<string, int>();
            foreach (var kv in nodeBlocks)
                foreach (var b in kv.Value)
                {
                    if (blockNode.TryGetValue(b.Handle, out var other)) Union(other, kv.Key); else blockNode[b.Handle] = kv.Key;
                }
            var comps = new Dictionary<int, (HashSet<string> devices, List<int> open, long edges)>();
            for (var i = 0; i < nodes.Count; i++)
            {
                var r = Find(i);
                if (!comps.TryGetValue(r, out var c)) comps[r] = c = (new HashSet<string>(), new List<int>(), 0);
                if (nodeBlocks.TryGetValue(i, out var bl)) foreach (var b in bl) c.devices.Add(b.Handle);
                else if (degree.TryGetValue(i, out var dg) && dg == 1) c.open.Add(i);
            }
            foreach (var e in edges) { var r = Find(e.a); var c = comps[r]; comps[r] = (c.devices, c.open, c.edges + 1); }
            var byHandle = blocks.ToDictionary(b => b.Handle ?? Guid.NewGuid().ToString("N"));
            var circuits = new List<object>(); long homeRuns = 0;
            var kinds = new Dictionary<string, long>();
            foreach (var c in comps.Values.Where(c => c.devices.Count > 0).OrderByDescending(c => c.devices.Count))
            {
                string label = null; double[] home = null;
                foreach (var oi in c.open)
                {
                    var l = labels.Where(x => Geom2.Dist(x.X, x.Y, nodes[oi][0], nodes[oi][1]) <= tol * 20).OrderBy(x => Geom2.Dist(x.X, x.Y, nodes[oi][0], nodes[oi][1])).FirstOrDefault();
                    if (l != null) { label = l.Text; home = nodes[oi]; break; }
                    home = home ?? nodes[oi];
                }
                if (label != null) homeRuns++;
                var devs = c.devices.Where(byHandle.ContainsKey).Select(h => byHandle[h]).ToList();
                foreach (var d in devs) { var k = classify?.Invoke(d) ?? d.EffectiveName ?? d.Name ?? "?"; kinds[k] = kinds.TryGetValue(k, out var n) ? n + 1 : 1; }
                circuits.Add(new Dictionary<string, object>
                {
                    ["circuit"] = label, ["devices"] = devs.Select(d => (object)d.Handle).ToList(), ["device_count"] = (long)devs.Count, ["segments"] = c.edges,
                    ["home_run_at"] = home != null ? Geom2.P(home) : null, ["open_ends"] = (long)c.open.Count,
                });
            }
            var isolated = blocks.Where(b => !blockNode.ContainsKey(b.Handle ?? "")).Select(b => (object)b.Handle).ToList();
            return new Dictionary<string, object>
            {
                ["circuits"] = circuits, ["circuit_count"] = (long)circuits.Count, ["home_runs"] = homeRuns, ["devices_by_kind"] = kinds.ToDictionary(x => x.Key, x => (object)x.Value),
                ["ambiguous_connections"] = ambiguous, ["unconnected_blocks"] = isolated, ["primitives"] = (long)prims.Count, ["tolerance"] = tol,
                ["next"] = "review ambiguous_connections before converting; then cad.map_family / acad to_revit",
            };
        }

        // ------------------------------------------------------------------ 4.5 incremental revisions

        /// <summary>
        /// Previous vs current revision of a drawing. Matches by handle first; when a handle changed, by signature + proximity.
        /// <paramref name="links"/> maps handle → Revit UniqueId so each change names the Revit element it affects.
        /// </summary>
        public static Dictionary<string, object> CompareRevision(IList<Block> previous, IList<Block> current, IDictionary<string, string> links, double moveTol, double recoverRadius)
        {
            var prev = previous.Where(b => b.Handle != null).GroupBy(b => b.Handle).ToDictionary(g => g.Key, g => g.First());
            var cur = current.Where(b => b.Handle != null).GroupBy(b => b.Handle).ToDictionary(g => g.Key, g => g.First());
            var pairs = new List<(Block p, Block c, string how)>();
            foreach (var h in cur.Keys.Where(prev.ContainsKey)) pairs.Add((prev[h], cur[h], "handle"));
            var lostPrev = prev.Keys.Where(h => !cur.ContainsKey(h)).Select(h => prev[h]).ToList();
            var newCur = cur.Keys.Where(h => !prev.ContainsKey(h)).Select(h => cur[h]).ToList();
            var recovered = new List<object>();
            foreach (var c in newCur.ToList())
            {
                var m = lostPrev.Where(p => (p.Signature != null && p.Signature == c.Signature || string.Equals(p.EffectiveName, c.EffectiveName, StringComparison.OrdinalIgnoreCase)) && Geom2.Dist(p.X, p.Y, c.X, c.Y) <= recoverRadius)
                    .OrderBy(p => Geom2.Dist(p.X, p.Y, c.X, c.Y)).FirstOrDefault();
                if (m == null) continue;
                pairs.Add((m, c, "signature")); lostPrev.Remove(m); newCur.Remove(c);
                recovered.Add(new Dictionary<string, object> { ["old_handle"] = m.Handle, ["new_handle"] = c.Handle });
            }
            string U(string h) => links != null && h != null && links.TryGetValue(h, out var u) ? u : null;
            var moved = new List<object>(); var retyped = new List<object>(); var attrs = new List<object>(); var rotated = new List<object>(); long same = 0;
            foreach (var (p, c, how) in pairs)
            {
                var d = Geom2.Dist(p.X, p.Y, c.X, c.Y);
                var uid = U(p.Handle) ?? U(c.Handle);
                var touched = false;
                if (d > moveTol) { moved.Add(new Dictionary<string, object> { ["handle"] = c.Handle, ["revit"] = uid, ["from"] = Geom2.P(p.X, p.Y), ["to"] = Geom2.P(c.X, c.Y), ["distance"] = V.R(d, 4) }); touched = true; }
                if (Math.Abs(NormAng(p.Rotation - c.Rotation)) > 1e-3) { rotated.Add(new Dictionary<string, object> { ["handle"] = c.Handle, ["revit"] = uid, ["delta_deg"] = V.R(NormAng(c.Rotation - p.Rotation) * 180 / Math.PI, 3) }); touched = true; }
                if (!string.Equals(p.EffectiveName, c.EffectiveName, StringComparison.OrdinalIgnoreCase)) { retyped.Add(new Dictionary<string, object> { ["handle"] = c.Handle, ["revit"] = uid, ["from"] = p.EffectiveName, ["to"] = c.EffectiveName }); touched = true; }
                var diff = c.Attributes.Where(kv => !p.Attributes.TryGetValue(kv.Key, out var v) || v != kv.Value).Select(kv => kv.Key)
                    .Concat(p.Attributes.Keys.Where(k => !c.Attributes.ContainsKey(k))).Concat(c.Dynamic.Where(kv => !p.Dynamic.TryGetValue(kv.Key, out var v) || v != kv.Value).Select(kv => "dyn:" + kv.Key)).Distinct().ToList();
                if (diff.Count > 0) { attrs.Add(new Dictionary<string, object> { ["handle"] = c.Handle, ["revit"] = uid, ["changed"] = diff.Cast<object>().ToList(), ["values"] = diff.Where(k => !k.StartsWith("dyn:")).ToDictionary(k => k, k => (object)(c.Attributes.TryGetValue(k, out var v) ? v : null)) }); touched = true; }
                if (!touched) same++;
            }
            return new Dictionary<string, object>
            {
                ["added"] = newCur.Select(c => (object)new Dictionary<string, object> { ["handle"] = c.Handle, ["name"] = c.EffectiveName, ["at"] = Geom2.P(c.X, c.Y) }).ToList(),
                ["removed"] = lostPrev.Select(p => (object)new Dictionary<string, object> { ["handle"] = p.Handle, ["name"] = p.EffectiveName, ["revit"] = U(p.Handle) }).ToList(),
                ["moved"] = moved, ["rotated"] = rotated, ["type_changed"] = retyped, ["attributes_changed"] = attrs, ["unchanged"] = same,
                ["handles_recovered_by_signature"] = recovered,
                ["revit_affected"] = moved.Concat(rotated).Concat(retyped).Concat(attrs).OfType<Dictionary<string, object>>().Select(x => x["revit"]).Where(x => x != null).Distinct().ToList(),
            };
        }

        private static double NormAng(double a) { while (a > Math.PI) a -= 2 * Math.PI; while (a < -Math.PI) a += 2 * Math.PI; return a; }

        // ------------------------------------------------------------------ 11.3 OLE tables → cells

        public sealed class TextRun { public string Text; public double X, Y, Height; }

        /// <summary>
        /// Rebuilds a table from vector lines and text runs (OLE Excel tables exported as metafile records): horizontal and vertical
        /// rules define the grid, each text goes into the cell that contains its insertion point.
        /// </summary>
        public static Dictionary<string, object> TableFromVectors(IList<double[]> lines, IList<TextRun> texts, double tol)
        {
            var hs = new List<double>(); var vs = new List<double>();
            foreach (var l in lines.Where(x => x.Length >= 4))
            {
                if (Math.Abs(l[1] - l[3]) <= tol && Math.Abs(l[0] - l[2]) > tol) hs.Add((l[1] + l[3]) / 2);
                else if (Math.Abs(l[0] - l[2]) <= tol && Math.Abs(l[1] - l[3]) > tol) vs.Add((l[0] + l[2]) / 2);
            }
            List<double> Cluster(List<double> v) { var o = new List<double>(); foreach (var x in v.OrderBy(x => x)) if (o.Count == 0 || x - o[o.Count - 1] > tol) o.Add(x); return o; }
            var rows = Cluster(hs); rows.Reverse(); var cols = Cluster(vs);
            if (rows.Count < 2 || cols.Count < 2) return new Dictionary<string, object> { ["table"] = false, ["reason"] = "fewer than two horizontal or vertical rules" };
            var cells = new string[rows.Count - 1, cols.Count - 1];
            var unplaced = new List<object>();
            foreach (var t in texts)
            {
                var r = Enumerable.Range(0, rows.Count - 1).FirstOrDefault(i => t.Y <= rows[i] + tol && t.Y >= rows[i + 1] - tol);
                var c = Enumerable.Range(0, cols.Count - 1).FirstOrDefault(i => t.X >= cols[i] - tol && t.X <= cols[i + 1] + tol);
                var inR = t.Y <= rows[0] + tol && t.Y >= rows[rows.Count - 1] - tol; var inC = t.X >= cols[0] - tol && t.X <= cols[cols.Count - 1] + tol;
                if (!inR || !inC) { unplaced.Add(t.Text); continue; }
                cells[r, c] = cells[r, c] == null ? t.Text : cells[r, c] + " " + t.Text;
            }
            var outRows = new List<object>();
            for (var i = 0; i < rows.Count - 1; i++) { var row = new List<object>(); for (var j = 0; j < cols.Count - 1; j++) row.Add(cells[i, j] ?? ""); outRows.Add(row); }
            return new Dictionary<string, object>
            {
                ["table"] = true, ["rows"] = (long)(rows.Count - 1), ["columns"] = (long)(cols.Count - 1), ["cells"] = outRows,
                ["row_heights"] = rows.Zip(rows.Skip(1), (a, b) => (object)V.R(a - b, 4)).ToList(), ["column_widths"] = cols.Zip(cols.Skip(1), (a, b) => (object)V.R(b - a, 4)).ToList(),
                ["origin"] = Geom2.P(cols[0], rows[0]), ["unplaced_text"] = unplaced,
            };
        }
    }

    public static class VoltaPaths
    {
        public static string Root
        {
            get
            {
                var env = Environment.GetEnvironmentVariable("BIMBRIDGE_HOME");
                if (!string.IsNullOrEmpty(env)) return env;
                var la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(string.IsNullOrEmpty(la) ? Path.GetTempPath() : la, "Bimbridge", "volta");
            }
        }
    }
}
