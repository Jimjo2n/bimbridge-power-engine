// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Volta
{
    /// <summary>2D axis-aligned box (feet or paper mm, the caller decides). Shared by the Volta engines.</summary>
    public struct Box2
    {
        public double MinX, MinY, MaxX, MaxY;
        public Box2(double minX, double minY, double maxX, double maxY)
        {
            MinX = Math.Min(minX, maxX); MinY = Math.Min(minY, maxY); MaxX = Math.Max(minX, maxX); MaxY = Math.Max(minY, maxY);
        }
        public static Box2 Around(double cx, double cy, double w, double h) => new Box2(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);
        public double W => MaxX - MinX;
        public double H => MaxY - MinY;
        public double Cx => (MinX + MaxX) / 2;
        public double Cy => (MinY + MaxY) / 2;
        public double Area => W * H;
        public Box2 Inflate(double d) => new Box2(MinX - d, MinY - d, MaxX + d, MaxY + d);
        public Box2 Offset(double dx, double dy) => new Box2(MinX + dx, MinY + dy, MaxX + dx, MaxY + dy);
        public Box2 Scale(double k) => new Box2(MinX * k, MinY * k, MaxX * k, MaxY * k);
        public bool Intersects(Box2 o) => MinX < o.MaxX && o.MinX < MaxX && MinY < o.MaxY && o.MinY < MaxY;
        public bool Contains(Box2 o) => o.MinX >= MinX && o.MaxX <= MaxX && o.MinY >= MinY && o.MaxY <= MaxY;
        public bool Contains(double x, double y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
        public double OverlapArea(Box2 o)
        {
            var w = Math.Min(MaxX, o.MaxX) - Math.Max(MinX, o.MinX);
            var h = Math.Min(MaxY, o.MaxY) - Math.Max(MinY, o.MinY);
            return w > 0 && h > 0 ? w * h : 0;
        }
        /// <summary>Distance between boxes (0 when they touch or overlap).</summary>
        public double Gap(Box2 o)
        {
            var dx = Math.Max(0, Math.Max(o.MinX - MaxX, MinX - o.MaxX));
            var dy = Math.Max(0, Math.Max(o.MinY - MaxY, MinY - o.MaxY));
            return Math.Sqrt(dx * dx + dy * dy);
        }
        public double DistanceTo(double x, double y)
        {
            var dx = Math.Max(0, Math.Max(MinX - x, x - MaxX));
            var dy = Math.Max(0, Math.Max(MinY - y, y - MaxY));
            return Math.Sqrt(dx * dx + dy * dy);
        }
        public bool SegmentHits(double x1, double y1, double x2, double y2) => Geom2.SegmentBox(x1, y1, x2, y2, this);
        public static Box2 Union(IEnumerable<Box2> boxes)
        {
            var list = boxes.ToList();
            if (list.Count == 0) return new Box2();
            return new Box2(list.Min(b => b.MinX), list.Min(b => b.MinY), list.Max(b => b.MaxX), list.Max(b => b.MaxY));
        }
        public List<object> ToList(int digits = 4) => new List<object> { Math.Round(MinX, digits), Math.Round(MinY, digits), Math.Round(MaxX, digits), Math.Round(MaxY, digits) };
        public static Box2 FromObject(object o)
        {
            if (o is IList<object> l && l.Count >= 4) return new Box2(Geom2.D(l[0]), Geom2.D(l[1]), Geom2.D(l[2]), Geom2.D(l[3]));
            if (o is IDictionary<string, object> d)
                return new Box2(Geom2.D(d, "minx", "x0"), Geom2.D(d, "miny", "y0"), Geom2.D(d, "maxx", "x1"), Geom2.D(d, "maxy", "y1"));
            throw new ArgumentException("box must be [minx,miny,maxx,maxy]");
        }
    }

    /// <summary>Uniform grid for proximity queries: O(n) overlap tests instead of O(n²) on dense sheets.</summary>
    public sealed class SpatialGrid<T>
    {
        private readonly double _cell;
        private readonly Dictionary<long, List<(Box2 box, T item)>> _cells = new Dictionary<long, List<(Box2, T)>>();
        public int Count { get; private set; }
        public SpatialGrid(double cell) { _cell = cell > 0 ? cell : 1; }
        private static long Key(long i, long j) => (i << 32) ^ (j & 0xffffffffL);
        private IEnumerable<long> Keys(Box2 b)
        {
            long i0 = (long)Math.Floor(b.MinX / _cell), i1 = (long)Math.Floor(b.MaxX / _cell);
            long j0 = (long)Math.Floor(b.MinY / _cell), j1 = (long)Math.Floor(b.MaxY / _cell);
            for (var i = i0; i <= i1; i++) for (var j = j0; j <= j1; j++) yield return Key(i, j);
        }
        public void Add(Box2 box, T item)
        {
            foreach (var k in Keys(box))
            {
                if (!_cells.TryGetValue(k, out var l)) _cells[k] = l = new List<(Box2, T)>();
                l.Add((box, item));
            }
            Count++;
        }
        /// <summary>Items whose boxes intersect (or are within <paramref name="margin"/> of) the query box. Distinct.</summary>
        public List<(Box2 box, T item)> Query(Box2 q, double margin = 0)
        {
            var qq = q.Inflate(margin);
            var seen = new HashSet<T>();
            var res = new List<(Box2, T)>();
            foreach (var k in Keys(qq))
                if (_cells.TryGetValue(k, out var l))
                    foreach (var e in l)
                        if ((margin > 0 ? e.Item1.Gap(q) < margin || e.Item1.Intersects(q) : e.Item1.Intersects(q)) && seen.Add(e.Item2)) res.Add(e);
            return res;
        }
    }

    public static class Geom2
    {
        public static double D(object o)
        {
            switch (o)
            {
                case null: return 0;
                case double d: return d;
                case long l: return l;
                case int i: return i;
                case float f: return f;
                case decimal m: return (double)m;
                case string s: return double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
                default: return Convert.ToDouble(o, System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        public static double D(IDictionary<string, object> d, params string[] keys)
        {
            foreach (var k in keys) if (d.TryGetValue(k, out var v) && v != null) return D(v);
            return 0;
        }
        public static double Dist(double x1, double y1, double x2, double y2) => Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

        /// <summary>Liang–Barsky: does the segment touch the box interior?</summary>
        public static bool SegmentBox(double x1, double y1, double x2, double y2, Box2 b)
        {
            double t0 = 0, t1 = 1, dx = x2 - x1, dy = y2 - y1;
            bool Clip(double p, double q)
            {
                if (Math.Abs(p) < 1e-15) return q >= 0;
                var r = q / p;
                if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
                else { if (r < t0) return false; if (r < t1) t1 = r; }
                return true;
            }
            return Clip(-dx, x1 - b.MinX) && Clip(dx, b.MaxX - x1) && Clip(-dy, y1 - b.MinY) && Clip(dy, b.MaxY - y1) && t0 < t1;
        }

        /// <summary>Intersection parameters t∈[0,1] of segment p→q with a circle.</summary>
        public static List<double> SegmentCircle(double px, double py, double qx, double qy, double cx, double cy, double r)
        {
            double dx = qx - px, dy = qy - py, fx = px - cx, fy = py - cy;
            double a = dx * dx + dy * dy, b = 2 * (fx * dx + fy * dy), c = fx * fx + fy * fy - r * r;
            var res = new List<double>();
            if (a < 1e-18) return res;
            var disc = b * b - 4 * a * c;
            if (disc < 0) return res;
            var s = Math.Sqrt(disc);
            foreach (var t in new[] { (-b - s) / (2 * a), (-b + s) / (2 * a) }) if (t >= -1e-9 && t <= 1 + 1e-9) res.Add(Math.Max(0, Math.Min(1, t)));
            return res.Distinct().OrderBy(t => t).ToList();
        }

        /// <summary>Intersection parameters of segment p→q with a closed polygon (visible contour of a symbol).</summary>
        public static List<double> SegmentPolygon(double px, double py, double qx, double qy, IList<double[]> poly)
        {
            var res = new List<double>();
            for (var i = 0; i < poly.Count; i++)
            {
                var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                if (SegSeg(px, py, qx, qy, a[0], a[1], b[0], b[1], out var t, out _)) res.Add(t);
            }
            return res.OrderBy(t => t).ToList();
        }

        public static bool SegSeg(double x1, double y1, double x2, double y2, double x3, double y3, double x4, double y4, out double t, out double u)
        {
            t = u = 0;
            var den = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4);
            if (Math.Abs(den) < 1e-15) return false;
            t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / den;
            u = -((x1 - x2) * (y1 - y3) - (y1 - y2) * (x1 - x3)) / den;
            return t >= -1e-9 && t <= 1 + 1e-9 && u >= -1e-9 && u <= 1 + 1e-9;
        }

        public static bool PointInPolygon(double x, double y, IList<double[]> poly)
        {
            var inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                var a = poly[i]; var b = poly[j];
                if ((a[1] > y) != (b[1] > y) && x < (b[0] - a[0]) * (y - a[1]) / (b[1] - a[1] + 1e-300) + a[0]) inside = !inside;
            }
            return inside;
        }

        public static double DistPointSegment(double x, double y, double ax, double ay, double bx, double by)
        {
            double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
            var t = l2 < 1e-18 ? 0 : Math.Max(0, Math.Min(1, ((x - ax) * dx + (y - ay) * dy) / l2));
            return Dist(x, y, ax + t * dx, ay + t * dy);
        }

        public static double[] Pt(object o)
        {
            if (o is IList<object> l && l.Count >= 2) return l.Count >= 3 ? new[] { D(l[0]), D(l[1]), D(l[2]) } : new[] { D(l[0]), D(l[1]) };
            if (o is double[] a) return a;
            if (o is IDictionary<string, object> d) return d.ContainsKey("z") ? new[] { D(d, "x"), D(d, "y"), D(d, "z") } : new[] { D(d, "x"), D(d, "y") };
            throw new ArgumentException("point must be [x,y] or [x,y,z]");
        }
        public static List<object> P(double x, double y, int digits = 4) => new List<object> { Math.Round(x, digits), Math.Round(y, digits) };
        public static List<object> P(double[] p, int digits = 4) => p.Select(v => (object)Math.Round(v, digits)).ToList();
    }

    /// <summary>Small helpers for reading the loosely typed request dictionaries.</summary>
    public static class V
    {
        public static string S(IDictionary<string, object> d, string k, string def = null) => d != null && d.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : def;
        public static double N(IDictionary<string, object> d, string k, double def = 0)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            if (v is string s && s.Length > 0)
            {
                var t = s.Trim().ToLowerInvariant();
                double mul = 1;
                foreach (var (suf, m) in new[] { ("mm", 1.0), ("cm", 10.0), ("m", 1000.0) })
                    if (t.EndsWith(suf) && double.TryParse(t.Substring(0, t.Length - suf.Length), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x)) return x * m * mul;
                if (double.TryParse(t.TrimEnd('%'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y)) return y;
                return def;
            }
            try { return Geom2.D(v); } catch (Exception) { return def; }
        }
        public static bool B(IDictionary<string, object> d, string k, bool def = false)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            if (v is bool b) return b;
            var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture).Trim().ToLowerInvariant();
            return s == "true" || s == "yes" || s == "1" || s == "si" || s == "sí";
        }
        public static List<IDictionary<string, object>> L(IDictionary<string, object> d, string k)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return new List<IDictionary<string, object>>();
            if (v is IEnumerable<object> e) return e.OfType<IDictionary<string, object>>().ToList();
            return new List<IDictionary<string, object>>();
        }
        public static List<string> Strs(IDictionary<string, object> d, string k)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return new List<string>();
            if (v is string s) return s.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (v is IEnumerable<object> e) return e.Where(x => x != null).Select(x => Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture)).ToList();
            return new List<string> { Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) };
        }
        public static Dictionary<string, object> O(params (string k, object v)[] kv)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in kv) if (v != null) d[k] = v;
            return d;
        }
        public static double R(double v, int digits = 3) => Math.Round(v, digits);
    }

    /// <summary>9.2: compact audit result. Totals plus only the exceptions, so 88 healthy elements cost a few tokens.</summary>
    public sealed class AuditResult
    {
        public long Total;
        public readonly List<Dictionary<string, object>> Issues = new List<Dictionary<string, object>>();
        private readonly HashSet<string> _invalid = new HashSet<string>();
        public int MaxIssues = 200;

        public void Add(object id, string issue, params (string k, object v)[] extra)
        {
            if (id != null) _invalid.Add(Convert.ToString(id, System.Globalization.CultureInfo.InvariantCulture));
            var d = new Dictionary<string, object> { ["id"] = id, ["issue"] = issue };
            foreach (var (k, v) in extra) if (v != null) d[k] = v;
            Issues.Add(d);
        }

        public long Invalid => _invalid.Count;

        public Dictionary<string, object> ToDict(Dictionary<string, object> extra = null)
        {
            var d = new Dictionary<string, object>
            {
                ["total"] = Total, ["valid"] = Math.Max(0, Total - Invalid), ["invalid"] = Invalid,
                ["issues"] = Issues.Take(MaxIssues).Cast<object>().ToList(),
            };
            if (Issues.Count > MaxIssues) d["issues_truncated"] = (long)(Issues.Count - MaxIssues);
            var byKind = Issues.GroupBy(i => (string)i["issue"]).ToDictionary(g => g.Key, g => (object)(long)g.Count());
            if (byKind.Count > 0) d["by_issue"] = byKind;
            if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
            return d;
        }
    }
}
