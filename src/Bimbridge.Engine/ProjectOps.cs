// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Bimbridge.Protocol;

namespace Bimbridge.Engine
{
    /// <summary>
    /// 1.0: offline validation of the project-management operations (worksets, view templates, filters, revisions, purge,
    /// color by parameter, shared parameters, sheet duplication, viewport alignment). Resolution against the model and
    /// verification of what was created happen in the add-in (PlanBuilder.Project / PlanApplier.Project).
    /// </summary>
    public static class ProjectOps
    {
        public static readonly string[] FilterRules = { "equals", "not_equals", "contains", "begins", "greater", "less", "has_value", "no_value" };
        public static readonly string[] DataTypes = { "text", "integer", "number", "length", "area", "volume", "angle", "yesno" };
        public static readonly string[] SheetViewModes = { "none", "duplicate", "detailing" };

        /// <summary>Distinct colors for color_by_param when no palette is given (readable on white, colorblind-friendly first).</summary>
        public static readonly string[] DefaultPalette =
        {
            "#0072B2", "#E69F00", "#009E73", "#D55E00", "#CC79A7", "#56B4E9", "#F0E442", "#000000",
            "#8C564B", "#7F7F7F", "#BCBD22", "#17BECF", "#9467BD", "#2CA02C", "#D62728", "#1F77B4",
        };

        public static void Validate(OpSpec s)
        {
            var o = s.Args;
            var kind = s.Kind;
            var usesIds = OpCatalog.ByKind[kind].NeedsIds;
            if (!usesIds && (s.Ids.Count > 0 || s.Set != null)) throw new QueryException(kind + ": does not take ids");
            switch (kind)
            {
                case "workset_create":
                    Name(o, "name", kind, true);
                    break;
                case "view_template_create":
                    Name(o, "name", kind, true);
                    break;
                case "view_filter_create":
                {
                    Name(o, "name", kind, true);
                    if (Arg.GetStringList(o, "cats").Count == 0) throw new QueryException(kind + ": cats needs at least one category");
                    var rule = Rule(o);
                    var needsValue = rule != "has_value" && rule != "no_value";
                    if (needsValue != o.ContainsKey("value")) throw new QueryException(kind + ": rule " + rule + (needsValue ? " needs value" : " does not take value"));
                    if (needsValue && (rule == "greater" || rule == "less") && !(o["value"] is double || o["value"] is long))
                        throw new QueryException(kind + ": greater/less compare numbers (value in Revit internal units: feet for lengths)");
                    var color = Arg.GetString(o, "color");
                    if (color != null && !IsColor(color)) throw new QueryException(kind + " color: #RRGGBB");
                    if ((color != null || o.ContainsKey("hide")) && Arg.GetStringList(o, "views").Count == 0)
                        throw new QueryException(kind + ": color/hide apply to views; give views");
                    break;
                }
                case "purge":
                    break;
                case "color_by_param":
                {
                    if (Arg.GetStringList(o, "cats").Count == 0) throw new QueryException(kind + ": cats needs at least one category");
                    var pal = Palette(o);
                    if (pal.Count < 2) throw new QueryException(kind + " palette: at least 2 colors");
                    break;
                }
                case "shared_param_bind":
                {
                    Name(o, "name", kind, true);
                    Name(o, "group", kind, false);
                    var dt = (Arg.GetString(o, "data_type") ?? "").Trim().ToLowerInvariant();
                    if (!DataTypes.Contains(dt)) throw new QueryException(kind + " data_type: " + string.Join("|", DataTypes));
                    if (Arg.GetStringList(o, "cats").Count == 0) throw new QueryException(kind + ": cats needs at least one category");
                    break;
                }
                case "sheet_duplicate":
                {
                    var mode = (Arg.GetString(o, "views") ?? "none").Trim().ToLowerInvariant();
                    if (!SheetViewModes.Contains(mode)) throw new QueryException(kind + " views: none|duplicate|detailing");
                    var suffix = Arg.GetString(o, "suffix");
                    if (suffix != null && (suffix.Length == 0 || ModelOps.NameError("x" + suffix, kind + " suffix") != null))
                        throw new QueryException(kind + " suffix: non-empty and valid in a sheet number");
                    break;
                }
                case "viewport_align":
                case "copy_from_doc":
                    if (s.RefOps.Count > 0 || s.Set != null) throw new QueryException(kind + ": give ids that already exist (no @n or $set)");
                    if (kind == "copy_from_doc")
                    {
                        if (s.Ids.Count > PlanOpsLimits.MaxEntries) throw new QueryException(kind + ": maximum " + PlanOpsLimits.MaxEntries + " ids");
                        if (o.ContainsKey("offset")) OpCatalog.Point(o["offset"], kind + " offset", true);
                    }
                    break;
                case "structural_create":
                {
                    var k = (Arg.GetString(o, "kind") ?? "").Trim().ToLowerInvariant();
                    var linear = k == "beam" || k == "brace";
                    if (!linear && k != "column" && k != "footing") throw new QueryException(kind + " kind: beam|brace|column|footing");
                    var pts = OpCatalog.Points(o["points"], kind + " points", linear ? 2 : 1, linear ? 2 : ModelOps.MaxLoopVertices, true);
                    if (linear && Distance(pts[0], pts[1]) < Draw2D.ShortCurve) throw new QueryException(kind + ": start and end coincide");
                    if (o.ContainsKey("top_level") && k != "column") throw new QueryException(kind + ": top_level only for columns");
                    break;
                }
                case "railing_create":
                {
                    var rp = OpCatalog.Points(o["points"], kind + " points", 2, ModelOps.MaxWallSegments + 1, false);
                    Draw2D.Segments(rp, false, out var re);
                    if (re != null) throw new QueryException(kind + ": " + re);
                    break;
                }
                case "roof_create":
                {
                    var le = Draw2D.ValidateLoop(OpCatalog.Points(o["points"], kind + " points", 3, ModelOps.MaxLoopVertices, false));
                    if (le != null) throw new QueryException(kind + ": " + le);
                    var slope = OpCatalog.Number(o, "slope", kind);
                    if (slope.HasValue && (slope < 0 || slope > 10)) throw new QueryException(kind + " slope: rise/run between 0 and 10");
                    break;
                }
                case "cable_tray_create":
                {
                    var a = OpCatalog.Point(o["start"], kind + " start", true);
                    var b = OpCatalog.Point(o["end"], kind + " end", true);
                    if (a.Length != 3 || b.Length != 3) throw new QueryException(kind + ": use [x,y,z]");
                    if (Distance(a, b) < Draw2D.ShortCurve) throw new QueryException(kind + ": start and end coincide");
                    foreach (var key in new[] { "width", "height" })
                    {
                        var v = OpCatalog.Length(o, key, kind);
                        if (v.HasValue && !(v > 0 && v < 20)) throw new QueryException(kind + " " + key + ": between 0 and 20 ft");
                    }
                    break;
                }
                case "mep_connect":
                    foreach (var key in new[] { "a", "b" }) Terminal(o, key, kind);
                    if (o.ContainsKey("c")) Terminal(o, "c", kind);
                    break;
                case "mep_route":
                    if (Terminal(o, "from", kind).Id == Terminal(o, "to", kind).Id) throw new QueryException(kind + ": from and to are the same element");
                    break;
                case "material_create":
                case "line_style_create":
                case "type_duplicate":
                {
                    Name(o, "name", kind, true);
                    var color = Arg.GetString(o, "color");
                    if (color != null && !IsColor(color)) throw new QueryException(kind + " color: #RRGGBB");
                    var tr = OpCatalog.Number(o, "transparency", kind);
                    if (tr.HasValue && (tr < 0 || tr > 100)) throw new QueryException(kind + " transparency: 0 to 100");
                    var w = OpCatalog.Number(o, "weight", kind);
                    if (w.HasValue && (w < 1 || w > 16)) throw new QueryException(kind + " weight: 1 to 16");
                    break;
                }
                case "assembly_create":
                    Name(o, "name", kind, false);
                    break;
                case "curtain_grid_add":
                {
                    var dir = (Arg.GetString(o, "direction") ?? "").Trim().ToLowerInvariant();
                    if (dir != "u" && dir != "v") throw new QueryException(kind + " direction: u (horizontal) or v (vertical)");
                    if (!(o["offsets"] is List<object> offs) || offs.Count == 0 || offs.Count > 200) throw new QueryException(kind + " offsets: list of 1 to 200 distances");
                    foreach (var x in offs)
                        if (!Lengths.TryFeet(x, out var f, out var err) || f <= 0) throw new QueryException(kind + " offsets: positive lengths (" + err + ")");
                    break;
                }
                case "wall_sweep_create":
                {
                    var k = (Arg.GetString(o, "kind") ?? "sweep").Trim().ToLowerInvariant();
                    if (k != "sweep" && k != "reveal") throw new QueryException(kind + " kind: sweep or reveal");
                    OpCatalog.Length(o, "offset", kind);
                    break;
                }
                case "floor_from_room":
                    OpCatalog.Length(o, "offset", kind);
                    break;
                case "toposolid_create":
                {
                    var tp = OpCatalog.Points(o["points"], kind + " points", 3, 10000, true);
                    if (tp.Any(p => p.Length != 3)) throw new QueryException(kind + ": points need [x,y,z]");
                    break;
                }
                case "text_replace":
                    if ((Arg.GetString(o, "find") ?? "").Length == 0) throw new QueryException(kind + ": find cannot be empty");
                    break;
                case "sheet_layout":
                {
                    if (Arg.GetStringList(o, "views").Count == 0) throw new QueryException(kind + ": views needs at least one view");
                    var gap = OpCatalog.Number(o, "gap", kind);
                    if (gap.HasValue && (gap < 0 || gap > 12)) throw new QueryException(kind + " gap: 0 to 12 paper inches");
                    break;
                }
                case "units_set":
                    UnitKey(Arg.GetString(o, "spec"), Arg.GetString(o, "unit"));
                    if (OpCatalog.Number(o, "accuracy", kind) is double acc && !(acc > 0)) throw new QueryException(kind + " accuracy: greater than 0");
                    break;
                case "place_grid":
                {
                    var sp = OpCatalog.Length(o, "spacing", kind);
                    if (!(sp >= 0.5 && sp <= 200)) throw new QueryException(kind + " spacing: between 6 in and 200 ft");
                    var m = OpCatalog.Length(o, "margin", kind);
                    if (m.HasValue && m < 0) throw new QueryException(kind + " margin: 0 or more");
                    break;
                }
                case "rebar_create":
                {
                    var rp = OpCatalog.Points(o["points"], kind + " points", 2, 100, true);
                    if (rp.Any(p => p.Length != 3)) throw new QueryException(kind + ": points need [x,y,z]");
                    var n = OpCatalog.Point(o["normal"], kind + " normal", true);
                    if (n.Length != 3 || Math.Sqrt(n.Sum(x => x * x)) < 1e-9) throw new QueryException(kind + " normal: non-zero [x,y,z]");
                    if (!(Arg.GetLong(o, "host") is long h) || h <= 0) throw new QueryException(kind + " host: id of the concrete host");
                    break;
                }
            }
        }

        private static double Distance(double[] a, double[] b) => Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());

        public static (long Id, int Connector) Terminal(IDictionary<string, object> o, string key, string kind)
        {
            if (!(o.TryGetValue(key, out var v) && v is Dictionary<string, object> t) || !(Arg.GetLong(t, "id") is long id) || id <= 0 ||
                !(Arg.GetLong(t, "connector") is long c) || c < 0 || c > 1000)
                throw new QueryException(kind + ": " + key + " needs {id, connector}");
            return (id, (int)c);
        }

        public static string Rule(IDictionary<string, object> o)
        {
            var r = (Arg.GetString(o, "rule") ?? "").Trim().ToLowerInvariant();
            if (!FilterRules.Contains(r)) throw new QueryException("view_filter_create rule: " + string.Join("|", FilterRules));
            return r;
        }

        public static List<string> Palette(IDictionary<string, object> o)
        {
            var given = Arg.GetStringList(o, "palette");
            if (given.Count == 0) return DefaultPalette.ToList();
            var bad = given.FirstOrDefault(c => !IsColor(c));
            if (bad != null) throw new QueryException("color_by_param palette: '" + bad + "' is not #RRGGBB");
            return given.Select(c => c.Trim().ToUpperInvariant()).ToList();
        }

        /// <summary>Stable value → color assignment: values sorted (ordinal), colors cycle when there are more values than colors.</summary>
        public static Dictionary<string, string> AssignColors(IEnumerable<string> values, IList<string> palette)
        {
            var sorted = values.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList();
            var r = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < sorted.Count; i++) r[sorted[i]] = palette[i % palette.Count];
            return r;
        }

        /// <summary>Sheet number of a duplicate: original + suffix, then -2, -3… until it is free.</summary>
        public static string NextSheetNumber(string number, string suffix, ISet<string> taken)
        {
            var baseNo = number + (suffix ?? "-1");
            if (!taken.Contains(baseNo)) return baseNo;
            for (var i = 2; ; i++)
            {
                var n = baseNo + "-" + i;
                if (!taken.Contains(n)) return n;
            }
        }

        /// <summary>(spec, unit) of units_set, validated; the add-in maps them to SpecTypeId / UnitTypeId.</summary>
        public static readonly Dictionary<string, string[]> Units = new Dictionary<string, string[]>
        {
            ["length"] = new[] { "feet_inches", "feet", "inches", "millimeters", "centimeters", "meters" },
            ["area"] = new[] { "square_feet", "square_meters" },
            ["volume"] = new[] { "cubic_feet", "cubic_meters" },
            ["angle"] = new[] { "degrees" },
        };

        public static (string Spec, string Unit) UnitKey(string spec, string unit)
        {
            spec = (spec ?? "").Trim().ToLowerInvariant();
            unit = (unit ?? "").Trim().ToLowerInvariant();
            if (!Units.TryGetValue(spec, out var ok)) throw new QueryException("units_set spec: " + string.Join("|", Units.Keys));
            if (!ok.Contains(unit)) throw new QueryException("units_set unit for " + spec + ": " + string.Join("|", ok));
            return (spec, unit);
        }

        /// <summary>Grid points strictly inside a polygon, at least margin away from its edges (place_grid).</summary>
        public static List<double[]> GridInside(IList<double[]> poly, double spacing, double margin)
        {
            var r = new List<double[]>();
            if (poly.Count < 3) return r;
            double x0 = poly.Min(p => p[0]), x1 = poly.Max(p => p[0]), y0 = poly.Min(p => p[1]), y1 = poly.Max(p => p[1]);
            for (var x = x0 + margin; x <= x1 - margin + 1e-9; x += spacing)
                for (var y = y0 + margin; y <= y1 - margin + 1e-9; y += spacing)
                    if (Inside(poly, x, y) && EdgeDistance(poly, x, y) >= margin - 1e-9) r.Add(new[] { x, y });
            return r;
        }

        private static bool Inside(IList<double[]> poly, double x, double y)
        {
            var inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                if ((poly[i][1] > y) != (poly[j][1] > y) && x < (poly[j][0] - poly[i][0]) * (y - poly[i][1]) / (poly[j][1] - poly[i][1]) + poly[i][0])
                    inside = !inside;
            return inside;
        }

        private static double EdgeDistance(IList<double[]> poly, double x, double y)
        {
            var best = double.MaxValue;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                double ax = poly[j][0], ay = poly[j][1], dx = poly[i][0] - ax, dy = poly[i][1] - ay;
                var len2 = dx * dx + dy * dy;
                var t = len2 == 0 ? 0 : Math.Max(0, Math.Min(1, ((x - ax) * dx + (y - ay) * dy) / len2));
                best = Math.Min(best, Math.Sqrt(Math.Pow(x - ax - t * dx, 2) + Math.Pow(y - ay - t * dy, 2)));
            }
            return best;
        }

        public static string ReplaceAll(string text, string find, string repl, StringComparison cmp)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(find)) return text;
            var sb = new System.Text.StringBuilder();
            int i = 0, j;
            while ((j = text.IndexOf(find, i, cmp)) >= 0) { sb.Append(text, i, j - i).Append(repl); i = j + find.Length; }
            return sb.Append(text, i, text.Length - i).ToString();
        }

        /// <summary>Orthogonal route a → b: along X, then Y, then Z; repeated points dropped.</summary>
        public static List<double[]> OrthogonalPath(double[] a, double[] b)
        {
            var pts = new List<double[]> { a, new[] { b[0], a[1], a[2] }, new[] { b[0], b[1], a[2] }, b };
            var r = new List<double[]>();
            foreach (var p in pts) if (r.Count == 0 || Distance(r[r.Count - 1], p) > Draw2D.ShortCurve) r.Add(p);
            return r;
        }

        /// <summary>Row packing of rectangles (w,h) inside a box, top-left first; null where one does not fit. Returns centers.</summary>
        public static List<double[]> Pack(IList<double[]> sizes, double x0, double y0, double x1, double y1, double gap)
        {
            var r = new List<double[]>();
            double x = x0 + gap, top = y1 - gap, rowH = 0;
            foreach (var s in sizes)
            {
                if (x + s[0] > x1 - gap && x > x0 + gap) { x = x0 + gap; top -= rowH + gap; rowH = 0; }
                if (x + s[0] > x1 - gap || top - s[1] < y0 + gap) { r.Add(null); continue; }
                r.Add(new[] { x + s[0] / 2, top - s[1] / 2 });
                x += s[0] + gap;
                rowH = Math.Max(rowH, s[1]);
            }
            return r;
        }

        public static bool IsColor(string c)
        {
            c = (c ?? "").Trim().TrimStart('#');
            return c.Length == 6 && c.All(Uri.IsHexDigit);
        }

        private static void Name(IDictionary<string, object> o, string key, string kind, bool required)
        {
            var v = Arg.GetString(o, key);
            if (v == null) { if (required && o.ContainsKey(key)) throw new QueryException(kind + ": " + key + " cannot be empty"); return; }
            var e = ModelOps.NameError(v, kind + " " + key);
            if (e != null) throw new QueryException(e);
        }
    }
}
