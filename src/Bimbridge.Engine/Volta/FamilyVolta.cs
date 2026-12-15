// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Bimbridge.Engine.Volta
{
    /// <summary>Scope §5 — parametric family specs, per-view representation checks and a rich local library index.</summary>
    public static class FamilyVolta
    {
        public static readonly string[] Shapes = { "box", "tube", "cylinder", "sphere", "extrusion", "revolution", "sweep", "blend", "void_box", "void_tube" };
        public static readonly string[] Hostings = { "face", "wall", "ceiling", "floor", "level", "none", "work_plane" };
        public static readonly string[] Domains = { "Electrical", "Piping", "Duct", "CableTray", "Conduit" };

        /// <summary>
        /// Validates and normalises one family spec built from family.create / family.geometry / family.connector / family.representation
        /// lines. Lengths are returned in feet. Errors are returned, never guessed around.
        /// </summary>
        public static (Dictionary<string, object> spec, List<string> errors) BuildSpec(IList<(string verb, IDictionary<string, object> args)> lines)
        {
            var errors = new List<string>();
            var spec = new Dictionary<string, object> { ["geometry"] = new List<object>(), ["connectors"] = new List<object>(), ["parameters"] = new List<object>(), ["symbols"] = new List<object>() };
            foreach (var (verb, a) in lines)
            {
                switch (verb)
                {
                    case "family.create":
                        spec["category"] = V.S(a, "category") ?? "GenericModel";
                        spec["hosting"] = (V.S(a, "hosting") ?? "none").ToLowerInvariant();
                        spec["name"] = V.S(a, "name");
                        if (V.S(a, "template") != null) spec["template"] = V.S(a, "template");
                        if (!Hostings.Contains((string)spec["hosting"])) errors.Add("hosting must be one of " + string.Join(", ", Hostings));
                        if (string.IsNullOrWhiteSpace((string)spec["name"])) errors.Add("family.create needs name=");
                        break;
                    case "family.geometry":
                    {
                        var shape = (V.S(a, "shape") ?? "box").ToLowerInvariant();
                        if (!Shapes.Contains(shape)) { errors.Add("shape must be one of " + string.Join(", ", Shapes)); break; }
                        var g = new Dictionary<string, object> { ["shape"] = shape };
                        foreach (var k in new[] { "diameter", "radius", "depth", "width", "height", "length", "offset", "angle" })
                            if (a.ContainsKey(k)) g[k + (k == "angle" ? "_deg" : "_ft")] = k == "angle" ? V.N(a, k) : LengthUnits.ToFeet(V.S(a, k));
                        if ((shape == "tube" || shape == "cylinder" || shape == "void_tube") && !g.ContainsKey("diameter_ft") && !g.ContainsKey("radius_ft")) errors.Add(shape + " needs diameter= or radius=");
                        if ((shape == "box" || shape == "void_box") && (!g.ContainsKey("width_ft") || !g.ContainsKey("depth_ft") || !g.ContainsKey("height_ft"))) errors.Add(shape + " needs width= depth= height=");
                        foreach (var k in new[] { "material", "subcategory", "visible_param", "profile", "path" }) if (V.S(a, k) != null) g[k] = V.S(a, k);
                        g["void"] = shape.StartsWith("void", StringComparison.Ordinal);
                        ((List<object>)spec["geometry"]).Add(g);
                        break;
                    }
                    case "family.connector":
                    {
                        var dom = V.S(a, "domain") ?? "Electrical";
                        if (!Domains.Contains(dom)) { errors.Add("domain must be one of " + string.Join(", ", Domains)); break; }
                        var c = new Dictionary<string, object> { ["domain"] = dom, ["system"] = V.S(a, "system") ?? (dom == "Electrical" ? "PowerBalanced" : null) };
                        foreach (var k in new[] { "voltage_parameter", "load_parameter", "poles_parameter", "face", "flow", "diameter", "name" }) if (V.S(a, k) != null) c[k] = V.S(a, k);
                        ((List<object>)spec["connectors"]).Add(c);
                        break;
                    }
                    case "family.parameter":
                    {
                        var p = new Dictionary<string, object> { ["name"] = V.S(a, "name"), ["kind"] = (V.S(a, "kind") ?? "type").ToLowerInvariant(), ["data_type"] = V.S(a, "data_type") ?? "length" };
                        foreach (var k in new[] { "value", "formula", "shared_guid", "group" }) if (V.S(a, k) != null) p[k] = V.S(a, k);
                        if (p["name"] == null) errors.Add("family.parameter needs name=");
                        ((List<object>)spec["parameters"]).Add(p);
                        break;
                    }
                    case "family.representation":
                        spec["representation"] = new Dictionary<string, object>
                        {
                            ["coarse"] = V.S(a, "coarse") ?? "symbol", ["medium"] = V.S(a, "medium") ?? "symbol", ["fine"] = V.S(a, "fine") ?? "geometry",
                            ["plan"] = V.S(a, "plan") ?? "symbol", ["rcp"] = V.S(a, "rcp") ?? "symbol", ["elevation"] = V.S(a, "elevation") ?? "geometry", ["section"] = V.S(a, "section") ?? "geometry", ["3d"] = V.S(a, "3d") ?? "geometry",
                        };
                        break;
                    case "family.symbol":
                        ((List<object>)spec["symbols"]).Add(new Dictionary<string, object>(a));
                        break;
                    default: errors.Add("unknown family verb " + verb); break;
                }
            }
            if (!spec.ContainsKey("name")) errors.Add("start with family.create");
            if (!spec.ContainsKey("representation")) spec["representation"] = new Dictionary<string, object> { ["coarse"] = "symbol", ["medium"] = "symbol", ["fine"] = "geometry" };
            if ((string)(spec.TryGetValue("category", out var cat) ? cat : "") is string cs && (cs.Contains("Electrical") || cs.Contains("Lighting")) && ((List<object>)spec["connectors"]).Count == 0)
                spec["warning"] = "electrical family without connector";
            return (spec, errors);
        }

        // ------------------------------------------------------------------ 5.2 representation validation

        public sealed class Sample
        {
            public double Scale; public string Detail, Orientation, ViewKind;
            public Box2? Symbol, Solid;           // projected boxes in the view, feet
            public double HostFaceOffset;         // distance from the host face to the back of the solid (negative = inside the wall)
            public bool Mirrored;
            public static Sample From(IDictionary<string, object> d) => new Sample
            {
                Scale = V.N(d, "scale", 100), Detail = (V.S(d, "detail") ?? "fine").ToLowerInvariant(), Orientation = V.S(d, "orientation") ?? "plan", ViewKind = V.S(d, "view") ?? "plan",
                Symbol = d.TryGetValue("symbol", out var s) && s != null ? Box2.FromObject(s) : (Box2?)null,
                Solid = d.TryGetValue("solid", out var g) && g != null ? Box2.FromObject(g) : (Box2?)null,
                HostFaceOffset = V.N(d, "host_offset"), Mirrored = V.B(d, "mirrored"),
            };
        }

        public static Dictionary<string, object> ValidateRepresentation(IList<Sample> samples, IDictionary<string, object> expected, double offsetTolMm = 1.0, double maxPaperMm = 15)
        {
            var res = new AuditResult { Total = samples.Count };
            string Exp(string detail) => expected != null && expected.TryGetValue(detail, out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : detail == "fine" ? "geometry" : "symbol";
            foreach (var s in samples)
            {
                var id = s.ViewKind + "@1:" + s.Scale + "/" + s.Detail + "/" + s.Orientation;
                var k = 304.8 / s.Scale;
                var want = Exp(s.Detail);
                if (want == "geometry" && s.Solid == null) res.Add(id, "geometry_missing");
                if (want == "symbol" && s.Symbol == null && s.ViewKind != "3d") res.Add(id, "symbol_missing");
                if (s.ViewKind == "3d" && s.Symbol != null) res.Add(id, "symbolic_visible_in_3d");
                if (s.Symbol.HasValue && s.Solid.HasValue)
                {
                    var off = Geom2.Dist(s.Symbol.Value.Cx, s.Symbol.Value.Cy, s.Solid.Value.Cx, s.Solid.Value.Cy) * k;
                    if (off > offsetTolMm) res.Add(id, "symbol_solid_offset", ("offset_mm_paper", V.R(off, 2)));
                }
                if (s.HostFaceOffset < -1e-4) res.Add(id, "inside_wall", ("depth_ft", V.R(-s.HostFaceOffset, 4)));
                if (s.Mirrored) res.Add(id, "inverted");
                var b = s.Symbol ?? s.Solid;
                if (b.HasValue && Math.Max(b.Value.W, b.Value.H) * k > maxPaperMm && s.Scale <= 25) res.Add(id, "oversize_in_enlargement", ("size_mm_paper", V.R(Math.Max(b.Value.W, b.Value.H) * k, 1)));
            }
            return res.ToDict(new Dictionary<string, object> { ["scales"] = samples.Select(x => (object)x.Scale).Distinct().ToList() });
        }

        /// <summary>The scale × detail × orientation grid the check sheet places (one view per cell).</summary>
        public static List<Dictionary<string, object>> RepresentationGrid(IEnumerable<double> scales, IEnumerable<string> details, IEnumerable<string> orientations)
        {
            var o = new List<Dictionary<string, object>>();
            foreach (var s in scales) foreach (var d in details) foreach (var r in orientations)
                        o.Add(new Dictionary<string, object> { ["scale"] = s, ["detail"] = d, ["orientation"] = r });
            return o;
        }

        // ------------------------------------------------------------------ 5.4 rich library index

        /// <summary>Reads the PartAtom XML Revit embeds in every RFA (category, types, parameters, manufacturer) without opening Revit.</summary>
        public static Dictionary<string, object> ReadPartAtom(string rfaPath)
        {
            try
            {
                byte[] buf;
                using (var fs = new FileStream(rfaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var n = (int)Math.Min(fs.Length, 32L * 1024 * 1024);
                    buf = new byte[n]; var r = 0; while (r < n) { var k = fs.Read(buf, r, n - r); if (k <= 0) break; r += k; }
                }
                return ParsePartAtom(buf);
            }
            catch (Exception) { return null; }
        }

        public static Dictionary<string, object> ParsePartAtom(byte[] buf)
        {
            var text = Encoding.UTF8.GetString(buf);
            var i = text.IndexOf("<entry", StringComparison.Ordinal);
            if (i < 0) return null;
            var j = text.IndexOf("</entry>", i, StringComparison.Ordinal);
            if (j < 0) return null;
            var xml = text.Substring(i, j - i + 8);
            XDocument doc;
            try { doc = XDocument.Parse(xml); } catch (Exception) { return null; }
            var root = doc.Root;
            string First(string local) => root.Descendants().FirstOrDefault(e => e.Name.LocalName == local)?.Value;
            var cats = root.Descendants().Where(e => e.Name.LocalName == "category").Select(c => c.Elements().FirstOrDefault(e => e.Name.LocalName == "term")?.Value).Where(x => x != null).ToList();
            var types = root.Descendants().Where(e => e.Name.LocalName == "part").Select(p => p.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value).Where(x => x != null).Distinct().ToList();
            var fam = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "family");
            var parms = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (fam != null)
                foreach (var e in fam.Elements().Where(x => x.Name.LocalName != "part" && !x.HasElements))
                    parms[e.Name.LocalName.Replace('_', ' ')] = e.Value;
            var firstPart = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "part");
            var partParams = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (firstPart != null) foreach (var e in firstPart.Elements().Where(x => !x.HasElements && x.Name.LocalName != "title")) partParams[e.Name.LocalName.Replace('_', ' ')] = e.Value;
            string Pick(params string[] names) { foreach (var n in names) { if (partParams.TryGetValue(n, out var v) && v is string s && s.Length > 0) return s; if (parms.TryGetValue(n, out var w) && w is string t && t.Length > 0) return t; } return null; }
            return new Dictionary<string, object>
            {
                ["title"] = First("title"), ["category"] = cats.FirstOrDefault(c => !c.StartsWith("adsk:", StringComparison.Ordinal) && !Regex.IsMatch(c, @"^\d")) ?? cats.FirstOrDefault(),
                ["omniclass"] = cats.FirstOrDefault(c => Regex.IsMatch(c, @"^\d")), ["types"] = types.Cast<object>().ToList(),
                ["manufacturer"] = Pick("Manufacturer"), ["model"] = Pick("Model"), ["description"] = Pick("Description"),
                ["width"] = Pick("Width", "Ancho"), ["height"] = Pick("Height", "Alto"), ["depth"] = Pick("Depth", "Profundidad"),
                ["parameters"] = partParams.Keys.Concat(parms.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Cast<object>().ToList(),
                ["host"] = parms.TryGetValue("Host", out var h) ? h : null, ["updated"] = First("updated"),
            };
        }

        /// <summary>Metadata store keyed by path+mtime: PartAtom (offline) merged with what a background Revit pass adds (connectors, detail levels, audit).</summary>
        public sealed class LibraryMeta
        {
            private readonly string _path;
            private Dictionary<string, object> _all;
            public LibraryMeta(string path) { _path = path; }
            public static LibraryMeta Default() => new LibraryMeta(Path.Combine(VoltaPaths.Root, "library_meta.json"));
            private Dictionary<string, object> All()
            {
                if (_all != null) return _all;
                try { _all = File.Exists(_path) ? Bimbridge.Protocol.Json.Parse(File.ReadAllText(_path)) as Dictionary<string, object> : null; } catch (Exception) { _all = null; }
                return _all = _all ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            }
            public static string Key(string path, long size, long mtime) => path.ToLowerInvariant() + "|" + size + "|" + mtime;
            public Dictionary<string, object> Get(string key) => All().TryGetValue(key, out var o) ? o as Dictionary<string, object> : null;
            public void Put(string key, Dictionary<string, object> meta)
            {
                var all = All();
                if (all.TryGetValue(key, out var old) && old is Dictionary<string, object> od) foreach (var kv in meta) od[kv.Key] = kv.Value; else all[key] = meta;
            }
            public void Save()
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                var tmp = _path + ".tmp"; File.WriteAllText(tmp, Bimbridge.Protocol.Json.Write(All()));
                if (File.Exists(_path)) File.Delete(_path);
                File.Move(tmp, _path);
            }
            public IEnumerable<Dictionary<string, object>> Values => All().Values.OfType<Dictionary<string, object>>();
        }

        /// <summary>Indexes a folder: file facts + PartAtom; entries already indexed with the same size/mtime are reused.</summary>
        public static Dictionary<string, object> Index(string root, bool recursive, LibraryMeta store, int maxFiles = 50000)
        {
            if (!Directory.Exists(root)) return new Dictionary<string, object> { ["status"] = "invalid", ["warning"] = "folder not found: " + root };
            var files = Directory.EnumerateFiles(root, "*.rfa", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .Where(f => !Regex.IsMatch(f, @"\.\d{4}\.rfa$", RegexOptions.IgnoreCase)).Take(maxFiles).ToList();
            long fresh = 0, reused = 0, failed = 0;
            foreach (var f in files)
            {
                var fi = new FileInfo(f);
                var key = LibraryMeta.Key(f, fi.Length, fi.LastWriteTimeUtc.Ticks);
                if (store.Get(key) != null) { reused++; continue; }
                var meta = new Dictionary<string, object>
                {
                    ["path"] = f, ["name"] = Path.GetFileNameWithoutExtension(f), ["bytes"] = fi.Length, ["folder"] = Path.GetDirectoryName(f),
                    ["revit"] = (object)Bimbridge.Engine.Families.FamilyLibrary.ReadRevitVersion(f) ?? "unknown",
                    ["preview"] = File.Exists(Path.ChangeExtension(f, ".png")) ? Path.ChangeExtension(f, ".png") : null,
                };
                var pa = ReadPartAtom(f);
                if (pa != null) { foreach (var kv in pa) meta[kv.Key] = kv.Value; meta["source"] = "partatom"; } else { failed++; meta["source"] = "file_only"; }
                meta["pending_revit_pass"] = true; // connectors, hosting, detail levels and audit come from the Revit background pass
                store.Put(key, meta); fresh++;
            }
            store.Save();
            return new Dictionary<string, object> { ["files"] = (long)files.Count, ["indexed"] = fresh, ["reused"] = reused, ["without_partatom"] = failed, ["root"] = root };
        }

        /// <summary>Filtered selection from the index (no RFA is opened): category, manufacturer, text, connectors, hosting, max size.</summary>
        public static List<object> Find(LibraryMeta store, IDictionary<string, object> f, int top = 25)
        {
            var text = (V.S(f, "q") ?? V.S(f, "text") ?? "").ToLowerInvariant();
            var cat = V.S(f, "category"); var man = V.S(f, "manufacturer"); var host = V.S(f, "hosting");
            var needConn = f.ContainsKey("connectors") ? (int)V.N(f, "connectors") : -1;
            var maxRevit = (int)V.N(f, "revit", 9999);
            return store.Values.Where(m =>
                    (cat == null || (V.S(m, "category") ?? "").IndexOf(cat, StringComparison.OrdinalIgnoreCase) >= 0) &&
                    (man == null || (V.S(m, "manufacturer") ?? "").IndexOf(man, StringComparison.OrdinalIgnoreCase) >= 0) &&
                    (host == null || string.Equals(V.S(m, "hosting"), host, StringComparison.OrdinalIgnoreCase)) &&
                    (needConn < 0 || V.N(m, "connector_count", -1) >= needConn) &&
                    (!(m.TryGetValue("revit", out var rv) && rv is long l) || l <= maxRevit) &&
                    (text.Length == 0 || ((V.S(m, "name") ?? "") + " " + (V.S(m, "description") ?? "") + " " + (V.S(m, "model") ?? "") + " " + string.Join(" ", V.Strs(m, "types"))).ToLowerInvariant().Contains(text)))
                .OrderBy(m => V.S(m, "name")).Take(top)
                .Select(m => (object)m.Where(kv => kv.Key != "parameters").ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
        }
    }

    /// <summary>Length strings ("50.8mm", "2in", "0.5ft", "1.10 m", "3'-6\"") → feet.</summary>
    public static class LengthUnits
    {
        public static double ToFeet(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0;
            s = s.Trim().ToLowerInvariant().Replace(" ", "");
            var m = Regex.Match(s, @"^(-?\d+(?:\.\d+)?)'-?(\d+(?:\.\d+)?)?""?$");
            if (m.Success) return D(m.Groups[1].Value) + (m.Groups[2].Success ? D(m.Groups[2].Value) / 12 : 0);
            foreach (var (suf, f) in new[] { ("mm", 1 / 304.8), ("cm", 1 / 30.48), ("in", 1 / 12.0), ("\"", 1 / 12.0), ("ft", 1.0), ("'", 1.0), ("m", 1 / 0.3048) })
                if (s.EndsWith(suf, StringComparison.Ordinal)) return D(s.Substring(0, s.Length - suf.Length)) * f;
            return D(s); // bare number = feet (Revit internal)
        }
        public static double MmToFeet(double mm) => mm / 304.8;
        private static double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
