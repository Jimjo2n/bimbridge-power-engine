// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Bimbridge.Protocol;

namespace Bimbridge.Engine.Cad
{
    /// <summary>Arguments shared by the xfer checks (Revit side) and the bridge orchestration: symbols, map, units, alignment.</summary>
    public static class XferRequest
    {
        /// <summary>Folder for saved maps: %APPDATA%\Bimbridge\maps\&lt;name&gt;.json (one per project, reviewable, versioned by the user).</summary>
        public static string MapsDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Bimbridge", "maps");

        public static List<CadSymbol> Symbols(IDictionary<string, object> a)
        {
            if (!a.TryGetValue("symbols", out var v)) return null;
            if (v is string text) v = Json.Parse(text);
            if (!(v is List<object> list)) throw new ArgumentException("symbols must be the list returned by acad blocks or chk cad_symbols");
            return list.OfType<Dictionary<string, object>>().Select(CadSymbol.FromJson).ToList();
        }

        /// <summary>map = inline object, JSON text, or the name of a saved map (letters, digits, - and _ only).</summary>
        public static SymbolMap Map(IDictionary<string, object> a, string mapsDir = null)
        {
            if (!a.TryGetValue("map", out var v) || v == null) throw new ArgumentException("map= is required: an object {rules:[…]} or the name of a saved map in " + (mapsDir ?? MapsDir));
            if (v is Dictionary<string, object> d) return SymbolMap.FromJson(d);
            var s = ((string)v).Trim();
            if (s.StartsWith("{", StringComparison.Ordinal)) return SymbolMap.FromJson(Json.ParseObject(s));
            if (!System.Text.RegularExpressions.Regex.IsMatch(s, "^[A-Za-z0-9_-]{1,64}$")) throw new ArgumentException("map name may contain only letters, digits, - and _");
            var path = Path.Combine(mapsDir ?? MapsDir, s + ".json");
            if (!File.Exists(path)) throw new ArgumentException("no saved map '" + s + "' in " + (mapsDir ?? MapsDir));
            return SymbolMap.FromJson(Json.ParseObject(File.ReadAllText(path)));
        }

        /// <summary>Feet per drawing unit: units= overrides; otherwise the declared one; otherwise 1 (already Revit feet).</summary>
        public static double FeetPerUnit(IDictionary<string, object> a, string declared)
        {
            var u = Arg.GetString(a, "units") ?? declared;
            if (u == null) return 1;
            if (!CadUnits.FeetPer.TryGetValue(u, out var f)) throw new ArgumentException("units must be one of " + string.Join(", ", CadUnits.FeetPer.Keys));
            return f;
        }

        /// <summary>points=[{"cad":[x,y],"revit":[x,y]},…] → solved; otherwise the link transform (if given) or identity.</summary>
        public static CadAlignment Alignment(IDictionary<string, object> a, double feetPerUnit, CadAlignment linkTransform, out Dictionary<string, object> report)
        {
            report = null;
            if (a.TryGetValue("points", out var p) && p is List<object> pairs && pairs.Count > 0)
            {
                var cad = new List<double[]>(); var rv = new List<double[]>();
                foreach (var x in pairs.OfType<Dictionary<string, object>>())
                {
                    cad.Add(CadSymbol.Nums(x, "cad"));
                    rv.Add(CadSymbol.Nums(x, "revit"));
                }
                if (cad.Any(c => c.Length < 2) || rv.Any(c => c.Length < 2)) throw new ArgumentException("points: each pair needs cad [x,y] and revit [x,y]");
                return CadAlignment.Solve(cad, rv, feetPerUnit, out report);
            }
            if (linkTransform != null) { linkTransform.Scale = feetPerUnit * linkTransform.Scale; return linkTransform; }
            return CadAlignment.Identity(feetPerUnit);
        }

        public static XferPlanner.Options Options(IDictionary<string, object> a) => new XferPlanner.Options
        {
            View = Arg.GetString(a, "view"),
            InsertTolerance = OpCatalog.Length(a, "tolerance", "xfer") ?? 0.5,
            PerInstanceGroups = (Arg.GetString(a, "groups") ?? "per_instance") != "per_block",
        };

        /// <summary>Overall extents of the symbols' visible geometry (or insertion points), in drawing units.</summary>
        public static double Extents(IEnumerable<CadSymbol> symbols)
        {
            double minx = double.MaxValue, miny = double.MaxValue, maxx = double.MinValue, maxy = double.MinValue;
            foreach (var s in symbols)
            {
                var b = s.Box ?? new[] { s.X, s.Y, s.X, s.Y };
                minx = Math.Min(minx, b[0]); miny = Math.Min(miny, b[1]); maxx = Math.Max(maxx, b[2]); maxy = Math.Max(maxy, b[3]);
            }
            return minx == double.MaxValue ? 0 : Math.Max(maxx - minx, maxy - miny);
        }
    }
}
