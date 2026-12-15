// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// Field report 4: notes ended up on top of each other after moving CAD text boxes, and a legend carried a black override while
    /// its symbols used the plan's style. Overlaps are measured at print size (paper inches), not in model space.
    /// </summary>
    public static class SheetQc
    {
        public sealed class Box { public string Id, Kind, Text; public double MinX, MinY, MaxX, MaxY; }

        // shortcut: axis-aligned boxes (rotated text uses its bounding box), upgrade to oriented boxes if rotated notes give false hits.
        public static List<object> Overlaps(IList<Box> boxes, double minAreaSqIn = 0.0004)
        {
            var hits = new List<object>();
            var sorted = boxes.OrderBy(b => b.MinX).ToList();
            for (var i = 0; i < sorted.Count; i++)
                for (var j = i + 1; j < sorted.Count && sorted[j].MinX < sorted[i].MaxX; j++)
                {
                    var a = sorted[i]; var b = sorted[j];
                    var w = Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX);
                    var h = Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY);
                    if (w <= 0 || h <= 0 || w * h < minAreaSqIn) continue;
                    hits.Add(new Dictionary<string, object>
                    {
                        ["a"] = a.Id, ["a_kind"] = a.Kind, ["a_text"] = a.Text, ["b"] = b.Id, ["b_kind"] = b.Kind, ["b_text"] = b.Text,
                        ["overlap_in"] = new List<object> { Math.Round(w, 3), Math.Round(h, 3) },
                        ["fix"] = Nudge(a, b),
                    });
                }
            return hits;
        }

        /// <summary>Smallest move of b (paper inches) that clears a, along the axis with less overlap.</summary>
        private static List<object> Nudge(Box a, Box b)
        {
            var right = a.MaxX - b.MinX; var left = b.MaxX - a.MinX; var up = a.MaxY - b.MinY; var down = b.MaxY - a.MinY;
            var m = new[] { right, left, up, down }.Min();
            const double gap = 0.03;
            if (m == right) return new List<object> { Math.Round(right + gap, 3), 0.0 };
            if (m == left) return new List<object> { -Math.Round(left + gap, 3), 0.0 };
            if (m == up) return new List<object> { 0.0, Math.Round(up + gap, 3) };
            return new List<object> { 0.0, -Math.Round(down + gap, 3) };
        }

        /// <summary>CAD justification code (TL, MC, BR…) → which side of the symbol the text sits on.</summary>
        public static string Side(string just)
        {
            just = (just ?? "BL").ToUpperInvariant();
            var h = just.Length > 1 ? just[1] : 'L';
            return h == 'L' ? "right of the anchor" : h == 'R' ? "left of the anchor" : "centred on the anchor";
        }
    }

    /// <summary>
    /// Field report 3: legend table with 2–3 columns and merged cells, generated as ops (legend_create, legend_component, detail_line,
    /// text_note) so it is reviewed and applied like any plan. Distances in paper inches are converted with the view scale.
    /// </summary>
    public static class LegendLayout
    {
        public sealed class Row { public string Type, Label, Extra; }
        public sealed class Merge { public int Row, Col, RowSpan = 1, ColSpan = 1; public string Text; }

        public static Dictionary<string, object> Plan(string name, IList<Row> rows, double[] colWidthsIn, double rowHeightIn, int scale, string header, IList<Merge> merges)
        {
            if (rows.Count == 0) throw new ArgumentException("no symbol types are used in the given views: nothing to put in the legend");
            if (colWidthsIn.Length < 2 || colWidthsIn.Length > 3) throw new ArgumentException("columns: 2 or 3 widths in paper inches (symbol, description[, notes])");
            merges = merges ?? new List<Merge>();
            double F(double inches) => inches / 12.0 * scale;   // paper inches → model feet in the legend
            var ops = new List<object> { new Dictionary<string, object> { ["op"] = "legend_create", ["name"] = name, ["scale"] = (long)scale } };
            var cols = colWidthsIn.Length;
            var hasHeader = !string.IsNullOrEmpty(header);
            var nRows = rows.Count + (hasHeader ? 1 : 0);
            var x = new double[cols + 1];
            for (var c = 0; c < cols; c++) x[c + 1] = x[c] + F(colWidthsIn[c]);
            double Y(int r) => -r * F(rowHeightIn);
            var covered = new HashSet<(int, int)>();
            foreach (var m in merges)
            {
                if (m.Row < 0 || m.Col < 0 || m.Row + m.RowSpan > nRows || m.Col + m.ColSpan > cols) throw new ArgumentException("merge outside the table at row " + m.Row + ", column " + m.Col);
                for (var r = m.Row; r < m.Row + m.RowSpan; r++) for (var c = m.Col; c < m.Col + m.ColSpan; c++) covered.Add((r, c));
            }
            // outer frame
            ops.Add(Line(new[] { x[0], Y(0) }, new[] { x[cols], Y(0) }, new[] { x[cols], Y(nRows) }, new[] { x[0], Y(nRows) }, true));
            // horizontal lines: skip the segments inside a vertical merge
            for (var r = 1; r < nRows; r++)
                for (var c = 0; c < cols; c++)
                    if (!merges.Any(m => m.Col <= c && c < m.Col + m.ColSpan && m.Row < r && r < m.Row + m.RowSpan))
                        ops.Add(Line(new[] { x[c], Y(r) }, new[] { x[c + 1], Y(r) }));
            // vertical lines: skip the segments inside a horizontal merge
            for (var c = 1; c < cols; c++)
                for (var r = 0; r < nRows; r++)
                    if (!merges.Any(m => m.Row <= r && r < m.Row + m.RowSpan && m.Col < c && c < m.Col + m.ColSpan))
                        ops.Add(Line(new[] { x[c], Y(r) }, new[] { x[c], Y(r + 1) }));
            var pad = F(0.06);
            void Text(int r, int c, int rs, int cs, string s)
            {
                if (string.IsNullOrEmpty(s)) return;
                ops.Add(new Dictionary<string, object> { ["op"] = "text_note", ["view"] = "@1", ["point"] = Pt(x[c] + pad, (Y(r) + Y(r + rs)) / 2 + F(0.04)), ["text"] = s });
            }
            if (hasHeader && !covered.Contains((0, 0))) { Text(0, 0, 1, cols, header); }
            for (var i = 0; i < rows.Count; i++)
            {
                var r = i + (hasHeader ? 1 : 0);
                if (!covered.Contains((r, 0)))
                    ops.Add(new Dictionary<string, object> { ["op"] = "legend_component", ["view"] = "@1", ["type"] = rows[i].Type, ["point"] = Pt((x[0] + x[1]) / 2, (Y(r) + Y(r + 1)) / 2) });
                if (!covered.Contains((r, 1))) Text(r, 1, 1, 1, rows[i].Label ?? rows[i].Type);
                if (cols == 3 && !covered.Contains((r, 2))) Text(r, 2, 1, 1, rows[i].Extra);
            }
            foreach (var m in merges) Text(m.Row, m.Col, m.RowSpan, m.ColSpan, m.Text);
            return new Dictionary<string, object>
            {
                ["rows"] = (long)rows.Count, ["columns"] = (long)cols, ["merges"] = (long)merges.Count, ["ops"] = ops,
                ["size_in"] = new List<object> { Math.Round(colWidthsIn.Sum(), 3), Math.Round(nRows * rowHeightIn, 3) },
                ["next"] = "plan ops=<ops> (review it, then commit)",
            };
        }

        private static Dictionary<string, object> Line(double[] a, double[] b, double[] c = null, double[] d = null, bool closed = false)
        {
            var pts = new List<object> { Pt(a[0], a[1]), Pt(b[0], b[1]) };
            if (c != null) pts.Add(Pt(c[0], c[1]));
            if (d != null) pts.Add(Pt(d[0], d[1]));
            var o = new Dictionary<string, object> { ["op"] = "detail_line", ["view"] = "@1", ["points"] = pts };
            if (closed) o["closed"] = true;
            return o;
        }

        private static List<object> Pt(double x, double y) => new List<object> { Math.Round(x, 6), Math.Round(y, 6) };
    }
}
