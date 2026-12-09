// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// 1.1 F4, pure part of xfer.block_to_family: turns the visible geometry of ONE block instance (block-local curves, as acad symbols
    /// returns them) into 2D primitives in family feet around the chosen insertion point, plus the preview the person checks before
    /// anything is written: real size, printed size at the view scale, where the insertion point lands and what was left out.
    /// Rotation is NOT baked in (the family instance carries it, as the block did); scale and mirroring are.
    /// </summary>
    public static class BlockSymbol
    {
        public sealed class Prim
        {
            public string Kind; // line | arc | circle
            public double X1, Y1, X2, Y2, Cx, Cy, R, A0, A1; // degrees, counter-clockwise from A0 to A1
            public string Layer;
        }

        public sealed class Result
        {
            public readonly List<Prim> Prims = new List<Prim>();
            public double Width, Height; // feet
            public double[] Shift = new double[2]; // what was subtracted from block-local coordinates (insertion point in block units × scale)
            public readonly List<string> Warnings = new List<string>();

            public Dictionary<string, object> Preview(int viewScale, string anchor)
            {
                double In(double ft) => Math.Round(ft * 12 / Math.Max(1, viewScale), 3);
                return new Dictionary<string, object>
                {
                    ["lines"] = (long)Prims.Count(p => p.Kind == "line"), ["arcs"] = (long)Prims.Count(p => p.Kind == "arc"), ["circles"] = (long)Prims.Count(p => p.Kind == "circle"),
                    ["size_ft"] = new List<object> { R(Width), R(Height) },
                    ["size_in"] = new List<object> { R(Width * 12), R(Height * 12) },
                    ["printed_in"] = new List<object> { In(Width), In(Height) },
                    ["view_scale"] = "1:" + viewScale.ToString(CultureInfo.InvariantCulture),
                    ["insertion"] = anchor,
                    ["insertion_shift_ft"] = new List<object> { R(Shift[0]), R(Shift[1]) },
                    ["warnings"] = Warnings.Select(w => (object)w).ToList(),
                };
            }
        }

        /// <param name="feetPerUnit">feet per drawing unit (CadUnits.FeetPer).</param>
        /// <param name="anchor">insert (the block's base point) | visible_center | point (then <paramref name="point"/> in block units)</param>
        /// <param name="layers">only these layers (null = all visible).</param>
        public static Result Build(CadSymbol s, double feetPerUnit, string anchor, double[] point = null, ICollection<string> layers = null)
        {
            if (s == null) throw new ArgumentException("block_to_family: one symbol is needed (acad symbols handles=<one> or marked=true with one block)");
            if (feetPerUnit <= 0) throw new ArgumentException("block_to_family: units must be positive");
            var res = new Result();
            var sx = (s.ScaleX == 0 ? 1 : s.ScaleX) * feetPerUnit;
            var sy = (s.ScaleY == 0 ? 1 : s.ScaleY) * feetPerUnit;
            var mirrored = sx * sy < 0;
            if (Math.Abs(Math.Abs(sx) - Math.Abs(sy)) > 1e-9 * Math.Max(Math.Abs(sx), Math.Abs(sy)))
                res.Warnings.Add("non-uniform block scale: arcs and circles are kept round (radius uses the X scale); check them in the preview");
            var curves = s.Curves.Where(c => layers == null || layers.Count == 0 || c.Layer != null && layers.Contains(c.Layer)).ToList();
            if (curves.Count == 0) throw new ArgumentException("block_to_family: the block has no visible curves" + (layers != null && layers.Count > 0 ? " on those layers" : "") + " (read it with geometry=true)");

            // bounds in block units (scaled), to place the anchor
            var pts = curves.SelectMany(c => c.Samples()).Select(p => new[] { p[0] * sx, p[1] * sy }).ToList();
            double minX = pts.Min(p => p[0]), maxX = pts.Max(p => p[0]), minY = pts.Min(p => p[1]), maxY = pts.Max(p => p[1]);
            res.Width = maxX - minX; res.Height = maxY - minY;
            switch ((anchor ?? "insert").ToLowerInvariant())
            {
                case "insert": break;
                case "visible_center": res.Shift = new[] { (minX + maxX) / 2, (minY + maxY) / 2 }; break;
                case "point":
                    if (point == null || point.Length < 2) throw new ArgumentException("block_to_family: insertion=point needs point=x,y (block units)");
                    res.Shift = new[] { point[0] * sx, point[1] * sy }; break;
                default: throw new ArgumentException("block_to_family: insertion = insert | visible_center | point");
            }
            var far = Math.Sqrt((minX + maxX) * (minX + maxX) / 4 + (minY + maxY) * (minY + maxY) / 4);
            if (anchor == "insert" && far > 2 * Math.Max(res.Width, res.Height) && far > 0)
                res.Warnings.Add("the block's base point is far from what is drawn (" + R(far) + " ft): consider insertion=visible_center");

            double X(double v) => v * sx - res.Shift[0];
            double Y(double v) => v * sy - res.Shift[1];
            var tiny = 1.0 / 256 / 12; // Revit refuses curves shorter than ~1/256" (ShortCurveTolerance is ~0.00256 ft; stay above it)
            var skipped = 0;
            void Seg(double x1, double y1, double x2, double y2, string layer)
            {
                if (Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1)) < Math.Max(tiny, 0.0026)) { skipped++; return; }
                res.Prims.Add(new Prim { Kind = "line", X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Layer = layer });
            }
            foreach (var c in curves)
            {
                switch (c.Kind)
                {
                    case "arc":
                    case "circle":
                    {
                        var r = c.Radius * Math.Abs(sx);
                        if (r < 0.0026) { skipped++; break; }
                        double a0 = c.Start, a1 = c.End;
                        if (mirrored) { var m0 = 180 - a1; var m1 = 180 - a0; a0 = m0; a1 = m1; } // mirroring flips the sweep
                        res.Prims.Add(new Prim { Kind = c.Kind, Cx = X(c.Center[0]), Cy = Y(c.Center[1]), R = r, A0 = a0, A1 = a1, Layer = c.Layer });
                        break;
                    }
                    default: // line, pline, fill (outline): straight segments between consecutive points
                    {
                        var p = c.Points;
                        for (var i = 0; i + 3 < p.Length; i += 2) Seg(X(p[i]), Y(p[i + 1]), X(p[i + 2]), Y(p[i + 3]), c.Layer);
                        if ((c.Closed || c.Kind == "fill") && p.Length >= 6) Seg(X(p[p.Length - 2]), Y(p[p.Length - 1]), X(p[0]), Y(p[1]), c.Layer);
                        break;
                    }
                }
            }
            var merged = MergeOverlaps(res.Prims);
            if (merged > 0) res.Warnings.Add(merged + " duplicate or overlapping curve(s) merged (Revit would warn that the lines overlap)");
            if (skipped > 0) res.Warnings.Add(skipped + " curve(s) shorter than Revit's minimum (~1/32\") were left out");
            if (s.Texts.Count > 0) res.Warnings.Add(s.Texts.Count + " text(s) in the block are not copied (use a label in the family for parameter-driven text)");
            if (res.Prims.Count > 2000) throw new ArgumentException("block_to_family: " + res.Prims.Count + " curves is too many for a symbol (max 2000); filter layers=");
            return res;
        }

        /// <summary>
        /// Overlapping symbolic lines make Revit open "Highlighted lines overlap": collinear segments that touch or overlap become one,
        /// and repeated arcs/circles are dropped. Returns how many curves were removed.
        /// </summary>
        public static int MergeOverlaps(List<Prim> prims, double tol = 1e-6)
        {
            var before = prims.Count;
            var lines = prims.Where(p => p.Kind == "line").ToList();
            var others = prims.Where(p => p.Kind != "line").GroupBy(p => p.Kind + "|" + Math.Round(p.Cx / tol) + "|" + Math.Round(p.Cy / tol) + "|" + Math.Round(p.R / tol)
                + (p.Kind == "arc" ? "|" + Math.Round(p.A0, 6) + "|" + Math.Round(p.A1, 6) : "")).Select(g => g.First()).ToList();
            var outLines = new List<Prim>();
            // group by the carrier line: direction (folded to one half-plane) and signed distance from the origin
            foreach (var g in lines.GroupBy(l =>
            {
                double dx = l.X2 - l.X1, dy = l.Y2 - l.Y1, len = Math.Sqrt(dx * dx + dy * dy);
                dx /= len; dy /= len;
                if (dx < -tol || Math.Abs(dx) <= tol && dy < 0) { dx = -dx; dy = -dy; }
                var d = l.X1 * dy - l.Y1 * dx;
                return (Math.Round(dx / 1e-9) + 0.0) + "|" + (Math.Round(dy / 1e-9) + 0.0) + "|" + (Math.Round(d / tol) + 0.0); // + 0.0 turns -0 into 0
            }))
            {
                var f = g.First();
                double ux = f.X2 - f.X1, uy = f.Y2 - f.Y1, ul = Math.Sqrt(ux * ux + uy * uy);
                ux /= ul; uy /= ul;
                double ox = f.X1, oy = f.Y1;
                var spans = g.Select(l =>
                {
                    double t1 = (l.X1 - ox) * ux + (l.Y1 - oy) * uy, t2 = (l.X2 - ox) * ux + (l.Y2 - oy) * uy;
                    return (a: Math.Min(t1, t2), b: Math.Max(t1, t2), layer: l.Layer);
                }).OrderBy(x => x.a).ToList();
                var cur = spans[0];
                foreach (var sp in spans.Skip(1))
                {
                    if (sp.a <= cur.b + tol) { if (sp.b > cur.b) cur.b = sp.b; continue; }
                    outLines.Add(new Prim { Kind = "line", X1 = ox + ux * cur.a, Y1 = oy + uy * cur.a, X2 = ox + ux * cur.b, Y2 = oy + uy * cur.b, Layer = cur.layer });
                    cur = sp;
                }
                outLines.Add(new Prim { Kind = "line", X1 = ox + ux * cur.a, Y1 = oy + uy * cur.a, X2 = ox + ux * cur.b, Y2 = oy + uy * cur.b, Layer = cur.layer });
            }
            prims.Clear();
            prims.AddRange(outLines);
            prims.AddRange(others);
            return before - prims.Count;
        }

        private static double R(double v) => Math.Round(v, 4);
    }
}
