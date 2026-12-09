// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// CAD symbols → a reviewable Revit plan made of EXISTING typed operations (place, detail_component, detail_line,
    /// detail_arc, filled_region, group_create, tag). Nothing new is applied by this class: it returns the preview (counts,
    /// positions, discrepancies) and the ops for "plan ops=…", so commit, verification, audit and undo are the usual ones.
    /// </summary>
    public static class XferPlanner
    {
        public sealed class Options
        {
            public string View;                 // name, id or @n of the view for 2D output
            public double InsertTolerance = 0.5; // feet: insertion vs visible centre beyond this is flagged (and moved with anchor=auto)
            public bool PerInstanceGroups = true;
            public int MaxSymbols = 2000;
        }

        public static Dictionary<string, object> Plan(IList<CadSymbol> symbols, SymbolMap map, CadAlignment t, Options o)
        {
            o = o ?? new Options();
            if (symbols.Count > o.MaxSymbols) throw new ArgumentException(symbols.Count + " symbols; the limit per plan is " + o.MaxSymbols + ": filter by layer, block or window");
            var ops = new List<object>();
            var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
            var unmapped = new SortedDictionary<string, long>(StringComparer.Ordinal);
            var offsets = new List<object>();
            var warnings = new List<object>();
            var positions = new List<object>();
            var places = new Dictionary<string, (Dictionary<string, object> op, List<object> pts)>(StringComparer.Ordinal);
            var needsView = false;

            foreach (var s in symbols)
            {
                var rule = map.Find(s);
                if (rule == null) { Bump(unmapped, s.Block); continue; }
                if (rule.To == "skip") { Bump(counts, s.Block + " → skip"); continue; }
                var offFt = s.InsertOffset * t.Scale;
                var useCenter = rule.Anchor == "visible_center" || (rule.Anchor == "auto" && s.Box != null && offFt > o.InsertTolerance);
                if (offFt > o.InsertTolerance)
                    offsets.Add(new Dictionary<string, object>
                    {
                        ["block"] = s.Block, ["handle"] = s.Handle, ["offset_ft"] = Math.Round(offFt, 3),
                        ["used"] = useCenter ? "visible_center" : "insert",
                    });
                var anchor = useCenter ? s.VisibleCenter : new[] { s.X, s.Y };
                var p = t.Apply(anchor[0], anchor[1]);
                var rot = Norm(s.Rotation + t.RotationDeg + rule.RotOffset);
                Bump(counts, s.Block + " → " + rule.To + (rule.Type != null ? " " + rule.Type : ""));
                if (positions.Count < 50) positions.Add(new Dictionary<string, object> { ["block"] = s.Block, ["handle"] = s.Handle, ["at"] = Pt(p), ["rot"] = Math.Round(rot, 3) });

                switch (rule.To)
                {
                    case "family":
                    {
                        var prm = new SortedDictionary<string, object>(StringComparer.Ordinal);
                        foreach (var kv in rule.Params) { var v = SymbolMap.Fill(kv.Value, s); if (v != null) prm[kv.Key] = v; else warnings.Add(s.Block + " " + s.Handle + ": attribute for parameter '" + kv.Key + "' is missing, left unset"); }
                        var key = string.Join("|", rule.Type, rule.Level, rule.Elev, rule.Mounting, rule.Ws, Math.Round(rot, 3).ToString(CultureInfo.InvariantCulture), string.Join(";", prm.Select(kv => kv.Key + "=" + kv.Value)));
                        if (!places.TryGetValue(key, out var pl) || pl.pts.Count >= 500)
                        {
                            var op = new Dictionary<string, object> { ["op"] = "place", ["type"] = rule.Type, ["level"] = rule.Level };
                            if (rule.Elev != null) op["elev"] = rule.Elev.Value;
                            if (rule.Mounting != null) op["mounting"] = rule.Mounting;
                            if (rule.Ws != null) op["ws"] = rule.Ws;
                            if (Math.Abs(rot) > 1e-9) op["rot"] = Math.Round(rot, 6);
                            if (prm.Count > 0) op["params"] = prm.ToDictionary(k => k.Key, k => k.Value);
                            pl = (op, new List<object>());
                            op["points"] = pl.pts;
                            places[key] = pl;
                            ops.Add(op);
                            if (rule.Tag) { needsView = true; ops.Add(new Dictionary<string, object> { ["op"] = "tag", ["ids"] = "@" + ops.Count.ToString(CultureInfo.InvariantCulture), ["view"] = o.View }); }
                        }
                        pl.pts.Add(Pt(p));
                        break;
                    }
                    case "detail_component":
                        needsView = true;
                        ops.Add(new Dictionary<string, object> { ["op"] = "detail_component", ["view"] = o.View, ["type"] = rule.Type, ["point"] = Pt(p), ["rot"] = Math.Round(rot, 6) });
                        break;
                    case "detail_group":
                    {
                        needsView = true;
                        if (s.Curves.Count == 0) { warnings.Add(s.Block + " " + s.Handle + ": no visible geometry was read (a linked DWG gives block names only for some files): open the DWG in AutoCAD and use acad blocks"); break; }
                        var first = ops.Count + 1;
                        foreach (var c in s.Curves) ops.AddRange(CurveOps(c, s, t, o.View));
                        var refs = Enumerable.Range(first, ops.Count - first + 1).Select(i => "@" + i.ToString(CultureInfo.InvariantCulture));
                        ops.Add(new Dictionary<string, object>
                        {
                            ["op"] = "group_create", ["ids"] = string.Join(",", refs),
                            ["name"] = o.PerInstanceGroups ? s.Block + " (" + (s.Handle ?? positions.Count.ToString(CultureInfo.InvariantCulture)) + ")" : s.Block,
                        });
                        break;
                    }
                }
            }
            if (needsView && string.IsNullOrWhiteSpace(o.View)) throw new ArgumentException("the map creates 2D elements or tags: give view=<plan view name or id>");
            var preview = new Dictionary<string, object>
            {
                ["symbols"] = (long)symbols.Count,
                ["by_target"] = counts.ToDictionary(k => k.Key, k => (object)k.Value),
                ["unmapped"] = unmapped.ToDictionary(k => k.Key, k => (object)k.Value),
                ["insert_far_from_symbol"] = offsets,
                ["positions_sample"] = positions,
                ["ops"] = (long)ops.Count,
                ["transform"] = new Dictionary<string, object> { ["feet_per_unit"] = t.Scale, ["rotation_deg"] = Math.Round(t.RotationDeg, 6), ["translation_ft"] = new List<object> { Math.Round(t.Tx, 6), Math.Round(t.Ty, 6) } },
            };
            if (warnings.Count > 0) preview["warnings"] = warnings.Take(100).ToList();
            return new Dictionary<string, object>
            {
                ["preview"] = preview,
                ["ops"] = ops,
                ["next"] = ops.Count == 0 ? "nothing to create: check the map (unmapped lists the blocks with no rule)" : "review the preview, then: plan ops=<ops> → commit (or hold it in the queue)",
            };
        }

        /// <summary>Block-local curve → existing 2D ops in Revit view coordinates.</summary>
        internal static IEnumerable<Dictionary<string, object>> CurveOps(CadCurve c, CadSymbol s, CadAlignment t, string view)
        {
            double[] W(double x, double y)
            {
                var cs = Math.Cos(s.Rotation * Math.PI / 180); var sn = Math.Sin(s.Rotation * Math.PI / 180);
                double lx = x * s.ScaleX, ly = y * s.ScaleY;
                return t.Apply(s.X + cs * lx - sn * ly, s.Y + sn * lx + cs * ly);
            }
            var mirrored = s.ScaleX * s.ScaleY < 0;
            switch (c.Kind)
            {
                case "arc":
                case "circle":
                    if (Math.Abs(Math.Abs(s.ScaleX) - Math.Abs(s.ScaleY)) > 1e-9 || mirrored)
                    {   // non-uniform or mirrored: an arc stays an arc only if uniform; sample it as a polyline instead
                        yield return new Dictionary<string, object> { ["op"] = "detail_line", ["view"] = view, ["points"] = c.Samples().Select(p => (object)Pt(W(p[0], p[1]))).ToList() };
                        yield break;
                    }
                    var ctr = W(c.Center[0], c.Center[1]);
                    var r = c.Radius * Math.Abs(s.ScaleX) * t.Scale;
                    var baseRot = s.Rotation + t.RotationDeg;
                    if (c.Kind == "circle")
                    {
                        yield return Arc(view, ctr, r, Norm(baseRot), Norm(baseRot + 180));
                        yield return Arc(view, ctr, r, Norm(baseRot + 180), Norm(baseRot + 360));
                    }
                    else yield return Arc(view, ctr, r, Norm(c.Start + baseRot), Norm(c.End + baseRot));
                    yield break;
                case "fill":
                {
                    var pts = c.Samples().Select(p => (object)Pt(W(p[0], p[1]))).ToList();
                    if (pts.Count >= 3) yield return new Dictionary<string, object> { ["op"] = "filled_region", ["view"] = view, ["points"] = pts };
                    yield break;
                }
                default:
                {
                    var pts = c.Samples().Select(p => (object)Pt(W(p[0], p[1]))).ToList();
                    if (pts.Count < 2) yield break;
                    var op = new Dictionary<string, object> { ["op"] = "detail_line", ["view"] = view, ["points"] = pts };
                    if (c.Closed) op["closed"] = true;
                    yield return op;
                    yield break;
                }
            }
        }

        private static Dictionary<string, object> Arc(string view, double[] c, double r, double a0, double a1)
        {
            if (a1 <= a0) a1 += 360;
            return new Dictionary<string, object> { ["op"] = "detail_arc", ["view"] = view, ["center"] = Pt(c), ["radius"] = Math.Round(r, 6), ["start"] = Math.Round(a0, 6), ["end"] = Math.Round(a1, 6) };
        }

        internal static List<object> Pt(double[] p) => new List<object> { Math.Round(p[0], 6), Math.Round(p[1], 6) };
        internal static double Norm(double deg) { deg %= 360; return deg < 0 ? deg + 360 : deg; }
        private static void Bump(IDictionary<string, long> d, string k) => d[k] = d.TryGetValue(k, out var v) ? v + 1 : 1;
    }
}
