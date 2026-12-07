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
            var usesIds = kind == "sheet_duplicate" || kind == "viewport_align" || kind == "copy_from_doc";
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
                    break;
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
