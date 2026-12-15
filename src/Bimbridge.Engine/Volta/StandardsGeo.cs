// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Bimbridge.Protocol;

namespace Bimbridge.Engine.Volta
{
    /// <summary>
    /// Scope §12 — corporate standards as a versioned profile independent of any conversation. The profile is a small YAML
    /// subset (nested maps, scalars, "- item" lists) so a BIM manager can edit it by hand.
    /// </summary>
    public static class Standards
    {
        public static Dictionary<string, object> ParseYaml(string text)
        {
            var root = new Dictionary<string, object>();
            var stack = new List<(int indent, object node)> { (-1, root) };
            string pendingKey = null; int pendingIndent = -1; Dictionary<string, object> pendingParent = null;
            foreach (var raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                var line = StripComment(raw);
                if (line.Trim().Length == 0) continue;
                var indent = line.Length - line.TrimStart(' ').Length;
                var t = line.Trim();
                while (stack.Count > 1 && stack[stack.Count - 1].indent >= indent) stack.RemoveAt(stack.Count - 1);
                if (pendingKey != null && indent <= pendingIndent) pendingKey = null; // empty block: stays an empty map
                if (pendingKey != null)
                {
                    // the key opened a block: a list when the child starts with "- ", a map otherwise
                    object child = t.StartsWith("- ", StringComparison.Ordinal) || t == "-" ? (object)new List<object>() : new Dictionary<string, object>();
                    pendingParent[pendingKey] = child;
                    stack.Add((pendingIndent, child));
                    pendingKey = null;
                }
                var top = stack[stack.Count - 1].node;
                if (t.StartsWith("- ", StringComparison.Ordinal) || t == "-")
                {
                    if (!(top is List<object> list)) throw new FormatException("list item without a list key: " + t);
                    list.Add(Scalar(t.Length > 1 ? t.Substring(2).Trim() : ""));
                    continue;
                }
                var colon = FindColon(t);
                if (colon < 0) throw new FormatException("expected key: value — " + t);
                var key = Unquote(t.Substring(0, colon).Trim());
                var rest = t.Substring(colon + 1).Trim();
                if (!(top is Dictionary<string, object> map)) throw new FormatException("key inside a list: " + t);
                if (rest.Length == 0) { pendingKey = key; pendingIndent = indent; pendingParent = map; map[key] = new Dictionary<string, object>(); }
                else map[key] = Scalar(rest);
            }
            return root;
        }

        private static string StripComment(string s)
        {
            var inQ = false; char q = '\0';
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (inQ) { if (c == q) inQ = false; continue; }
                if (c == '"' || c == '\'') { inQ = true; q = c; continue; }
                if (c == '#' && (i == 0 || s[i - 1] == ' ')) return s.Substring(0, i);
            }
            return s;
        }
        private static int FindColon(string s)
        {
            var inQ = false; char q = '\0';
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (inQ) { if (c == q) inQ = false; continue; }
                if (c == '"' || c == '\'') { inQ = true; q = c; continue; }
                if (c == ':' && (i + 1 == s.Length || s[i + 1] == ' ')) return i;
            }
            return -1;
        }
        private static string Unquote(string s) => s.Length >= 2 && (s[0] == '"' && s[s.Length - 1] == '"' || s[0] == '\'' && s[s.Length - 1] == '\'') ? s.Substring(1, s.Length - 2) : s;
        private static object Scalar(string s)
        {
            if (s.Length >= 2 && (s[0] == '"' || s[0] == '\'')) return Unquote(s);
            if (s == "true" || s == "yes") return true;
            if (s == "false" || s == "no") return false;
            if (s == "null" || s == "~") return null;
            if (Regex.IsMatch(s, @"^-?\d+$") && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
            if (Regex.IsMatch(s, @"^-?\d*\.\d+$") && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
            if (s.StartsWith("[", StringComparison.Ordinal) && s.EndsWith("]", StringComparison.Ordinal))
                return s.Substring(1, s.Length - 2).Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).Select(Scalar).ToList();
            return s;
        }

        public static string WriteYaml(IDictionary<string, object> d, int indent = 0)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in d)
            {
                var pad = new string(' ', indent);
                switch (kv.Value)
                {
                    case IDictionary<string, object> m: sb.Append(pad).Append(kv.Key).Append(":\n").Append(WriteYaml(m, indent + 2)); break;
                    case IList<object> l: sb.Append(pad).Append(kv.Key).Append(":\n"); foreach (var x in l) sb.Append(pad).Append("  - ").Append(Fmt(x)).Append('\n'); break;
                    default: sb.Append(pad).Append(kv.Key).Append(": ").Append(Fmt(kv.Value)).Append('\n'); break;
                }
            }
            return sb.ToString();
        }
        private static string Fmt(object v) => v == null ? "null" : v is bool b ? (b ? "true" : "false") : v is string s ? (Regex.IsMatch(s, @"^[#\[\]{}:,&*!|>'""%@`]|: |^(true|false|yes|no|null)$|^-?\d") ? "\"" + s + "\"" : s) : Convert.ToString(v, CultureInfo.InvariantCulture);

        public static List<string> Validate(Dictionary<string, object> p)
        {
            var e = new List<string>();
            foreach (var k in new[] { "company", "discipline", "version" }) if (!p.ContainsKey(k)) e.Add("missing " + k);
            if (p.TryGetValue("graphics", out var g) && g is Dictionary<string, object> gd)
                foreach (var kv in gd) if (!(kv.Value is string s && Regex.IsMatch(s, "^#[0-9A-Fa-f]{6}$"))) e.Add("graphics." + kv.Key + " must be #RRGGBB");
            if (p.TryGetValue("families", out var f) && f is Dictionary<string, object> fd)
                foreach (var k in new[] { "coarse", "medium", "fine" }) if (fd.TryGetValue(k, out var v) && !(v is string s2 && (s2 == "symbolic" || s2 == "physical" || s2 == "both"))) e.Add("families." + k + " must be symbolic, physical or both");
            return e;
        }

        public static int[] Rgb(string hex) => new[] { Convert.ToInt32(hex.Substring(1, 2), 16), Convert.ToInt32(hex.Substring(3, 2), 16), Convert.ToInt32(hex.Substring(5, 2), 16) };

        /// <summary>
        /// Audit a model snapshot against the profile. Snapshot keys: categories{name:{rgb, weight}}, annotations{min_clearance_mm, overlaps},
        /// families[{name, coarse, medium, fine, connectors}], export{zoom,color,vector,separate_sheets}, views[{name, template}],
        /// view_templates[], filters[], worksets[].
        /// </summary>
        public static Dictionary<string, object> Audit(Dictionary<string, object> profile, IDictionary<string, object> snap)
        {
            var res = new AuditResult();
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["architecture"] = "link:architecture", ["electrical"] = "Electrical Fixtures", ["titles"] = "Title Blocks", ["revisions"] = "Revision Clouds", ["dimensions"] = "Dimensions",
                ["cables"] = "Wires", ["cable_trays"] = "Cable Trays",
            };
            if (profile.TryGetValue("category_map", out var cm) && cm is Dictionary<string, object> cmd) foreach (var kv in cmd) map[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
            var cats = snap.TryGetValue("categories", out var c) ? c as IDictionary<string, object> : null;
            if (profile.TryGetValue("graphics", out var g) && g is Dictionary<string, object> gd && cats != null)
                foreach (var kv in gd)
                {
                    res.Total++;
                    var cat = map.TryGetValue(kv.Key, out var m) ? m : kv.Key;
                    if (!cats.TryGetValue(cat, out var info) || !(info is IDictionary<string, object> id)) { res.Add(cat, "category_not_found", ("rule", "graphics." + kv.Key)); continue; }
                    var want = Rgb((string)kv.Value);
                    var have = id.TryGetValue("rgb", out var r) && r is IList<object> rl && rl.Count == 3 ? rl.Select(x => (int)Geom2.D(x)).ToArray() : null;
                    if (have == null || !have.SequenceEqual(want)) res.Add(cat, "color_mismatch", ("expected", kv.Value), ("found", have == null ? null : "#" + string.Concat(have.Select(x => x.ToString("X2")))));
                }
            if (profile.TryGetValue("annotations", out var an) && an is Dictionary<string, object> ad && snap.TryGetValue("annotations", out var sa) && sa is IDictionary<string, object> sad)
            {
                res.Total++;
                if (V.B(ad, "prevent_overlap") && V.N(sad, "overlaps") > 0) res.Add("annotations", "overlaps_present", ("count", V.N(sad, "overlaps")));
                if (ad.ContainsKey("revision_text") && V.S(sad, "revision_text") != null && !string.Equals(V.S(sad, "revision_text"), V.S(ad, "revision_text"), StringComparison.OrdinalIgnoreCase))
                    res.Add("annotations", "revision_text_parameter", ("expected", V.S(ad, "revision_text")), ("found", V.S(sad, "revision_text")));
            }
            if (profile.TryGetValue("families", out var fp) && fp is Dictionary<string, object> fpd && snap.TryGetValue("families", out var sf) && sf is IEnumerable<object> sfl)
                foreach (var f in sfl.OfType<IDictionary<string, object>>())
                {
                    res.Total++;
                    foreach (var lvl in new[] { "coarse", "medium", "fine" })
                        if (fpd.TryGetValue(lvl, out var want) && V.S(f, lvl) != null && !string.Equals(V.S(f, lvl), Convert.ToString(want, CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase))
                            res.Add(V.S(f, "name"), "detail_level_representation", ("level", lvl), ("expected", want), ("found", V.S(f, lvl)));
                    if (V.B(fpd, "electrical_connector_required") && V.S(f, "discipline") == "electrical" && V.N(f, "connectors") <= 0) res.Add(V.S(f, "name"), "electrical_connector_missing");
                }
            if (profile.TryGetValue("export", out var ex) && ex is Dictionary<string, object> exd && snap.TryGetValue("export", out var se) && se is IDictionary<string, object> sed)
                foreach (var kv in exd)
                {
                    res.Total++;
                    if (sed.TryGetValue(kv.Key, out var have) && !Equals(Norm(have), Norm(kv.Value))) res.Add("export." + kv.Key, "export_setting", ("expected", kv.Value), ("found", have));
                }
            if (profile.TryGetValue("views", out var vw) && vw is Dictionary<string, object> vwd && snap.TryGetValue("views", out var sv) && sv is IEnumerable<object> svl)
            {
                var pattern = V.S(vwd, "name_pattern"); var tmpl = V.S(vwd, "template_required");
                foreach (var v in svl.OfType<IDictionary<string, object>>())
                {
                    res.Total++;
                    if (pattern != null && !Regex.IsMatch(V.S(v, "name") ?? "", pattern)) res.Add(V.S(v, "name"), "view_name_pattern", ("pattern", pattern));
                    if (tmpl != null && (tmpl == "true" || tmpl == "True") && V.S(v, "template") == null) res.Add(V.S(v, "name"), "view_without_template");
                }
            }
            foreach (var (key, label) in new[] { ("view_templates", "view_template_missing"), ("filters", "filter_missing"), ("worksets", "workset_missing"), ("shared_parameters", "shared_parameter_missing"), ("titleblocks", "titleblock_missing"), ("tags", "tag_family_missing") })
                if (profile.TryGetValue(key, out var req) && req is IList<object> rl2 && snap.TryGetValue(key, out var have) && have is IEnumerable<object> hl)
                {
                    var hs = new HashSet<string>(hl.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)), StringComparer.OrdinalIgnoreCase);
                    foreach (var r in rl2) { res.Total++; var n = Convert.ToString(r, CultureInfo.InvariantCulture); if (!hs.Contains(n)) res.Add(n, label); }
                }
            return res.ToDict(new Dictionary<string, object> { ["profile"] = V.S(profile, "company") + " " + V.S(profile, "discipline") + " v" + V.S(profile, "version") });
        }

        private static object Norm(object o) => o is bool b ? (object)b : o is string s && (s == "true" || s == "false") ? (object)(s == "true") : o is long || o is int || o is double ? (object)Geom2.D(o) : o;

        /// <summary>Key-by-key difference between two profiles (e.g. v1.0 vs v1.1, or company vs project).</summary>
        public static Dictionary<string, object> Compare(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            var fa = Flatten(a); var fb = Flatten(b);
            return new Dictionary<string, object>
            {
                ["only_in_first"] = fa.Keys.Where(k => !fb.ContainsKey(k)).Cast<object>().ToList(),
                ["only_in_second"] = fb.Keys.Where(k => !fa.ContainsKey(k)).Cast<object>().ToList(),
                ["changed"] = fa.Where(kv => fb.TryGetValue(kv.Key, out var v) && !Equals(Norm(v), Norm(kv.Value))).Select(kv => (object)new Dictionary<string, object> { ["key"] = kv.Key, ["first"] = kv.Value, ["second"] = fb[kv.Key] }).ToList(),
            };
        }

        public static Dictionary<string, object> Flatten(IDictionary<string, object> d, string prefix = "")
        {
            var o = new Dictionary<string, object>();
            foreach (var kv in d)
            {
                var k = prefix.Length > 0 ? prefix + "." + kv.Key : kv.Key;
                if (kv.Value is IDictionary<string, object> m) foreach (var x in Flatten(m, k)) o[x.Key] = x.Value;
                else if (kv.Value is IList<object> l) o[k] = string.Join(",", l.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)));
                else o[k] = kv.Value;
            }
            return o;
        }

        /// <summary>Stored profiles with version history (one YAML per version).</summary>
        public sealed class Store
        {
            private readonly string _dir;
            public Store(string dir) { _dir = dir; }
            public static Store Default() => new Store(Path.Combine(VoltaPaths.Root, "standards"));
            public Dictionary<string, object> Save(Dictionary<string, object> profile)
            {
                var errs = Validate(profile);
                if (errs.Count > 0) throw new ArgumentException(string.Join("; ", errs));
                var name = Regex.Replace(V.S(profile, "company") + "_" + V.S(profile, "discipline"), @"[^\w\-]+", "_");
                var dir = Path.Combine(_dir, name); Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, "v" + V.S(profile, "version") + ".yaml");
                File.WriteAllText(file, WriteYaml(profile));
                return new Dictionary<string, object> { ["profile"] = name, ["version"] = V.S(profile, "version"), ["file"] = file };
            }
            public Dictionary<string, object> Load(string name, string version = null)
            {
                var dir = Path.Combine(_dir, Regex.Replace(name ?? "", @"[^\w\-]+", "_"));
                if (!Directory.Exists(dir)) return null;
                var f = version != null ? Path.Combine(dir, "v" + version + ".yaml") : Directory.GetFiles(dir, "v*.yaml").OrderBy(x => new FileInfo(x).LastWriteTimeUtc).LastOrDefault();
                return f != null && File.Exists(f) ? ParseYaml(File.ReadAllText(f)) : null;
            }
            public List<object> List() => Directory.Exists(_dir) ? Directory.GetDirectories(_dir).Select(d => (object)new Dictionary<string, object> { ["profile"] = Path.GetFileName(d), ["versions"] = Directory.GetFiles(d, "v*.yaml").Select(f => (object)Path.GetFileNameWithoutExtension(f).Substring(1)).ToList() }).ToList() : new List<object>();
        }
    }

    /// <summary>Scope §13 — 3D quality before clash review: hosting, embedding, orientation, ceilings, connectors, clearance, 2D/3D coherence.</summary>
    public static class Geometry3D
    {
        public struct Box3
        {
            public double X0, Y0, Z0, X1, Y1, Z1;
            public Box3(double x0, double y0, double z0, double x1, double y1, double z1) { X0 = Math.Min(x0, x1); Y0 = Math.Min(y0, y1); Z0 = Math.Min(z0, z1); X1 = Math.Max(x0, x1); Y1 = Math.Max(y0, y1); Z1 = Math.Max(z0, z1); }
            public bool Intersects(Box3 o, double tol = 0) => X0 < o.X1 - tol && o.X0 < X1 - tol && Y0 < o.Y1 - tol && o.Y0 < Y1 - tol && Z0 < o.Z1 - tol && o.Z0 < Z1 - tol;
            public bool Contains(Box3 o, double tol = 0) => o.X0 >= X0 - tol && o.X1 <= X1 + tol && o.Y0 >= Y0 - tol && o.Y1 <= Y1 + tol && o.Z0 >= Z0 - tol && o.Z1 <= Z1 + tol;
            public bool Contains(double[] p, double tol = 0) => p[0] >= X0 - tol && p[0] <= X1 + tol && p[1] >= Y0 - tol && p[1] <= Y1 + tol && p[2] >= Z0 - tol && p[2] <= Z1 + tol;
            public double Volume => (X1 - X0) * (Y1 - Y0) * (Z1 - Z0);
            public double OverlapVolume(Box3 o) { var w = Math.Min(X1, o.X1) - Math.Max(X0, o.X0); var d = Math.Min(Y1, o.Y1) - Math.Max(Y0, o.Y0); var h = Math.Min(Z1, o.Z1) - Math.Max(Z0, o.Z0); return w > 0 && d > 0 && h > 0 ? w * d * h : 0; }
            public double[] Center => new[] { (X0 + X1) / 2, (Y0 + Y1) / 2, (Z0 + Z1) / 2 };
            public Box3 Inflate(double d) => new Box3(X0 - d, Y0 - d, Z0 - d, X1 + d, Y1 + d, Z1 + d);
            public static Box3 From(object o) { var l = (IList<object>)o; return new Box3(Geom2.D(l[0]), Geom2.D(l[1]), Geom2.D(l[2]), Geom2.D(l[3]), Geom2.D(l[4]), Geom2.D(l[5])); }
            public List<object> ToList() => new List<object> { V.R(X0, 4), V.R(Y0, 4), V.R(Z0, 4), V.R(X1, 4), V.R(Y1, 4), V.R(Z1, 4) };
        }

        public sealed class El
        {
            public string Id, Kind, Category, Host;
            public Box3 Box;
            public double[] Facing;              // family facing (outward)
            public double[] HostNormal;          // host face normal at the insertion
            public double HostFaceDistance = double.NaN; // signed distance from the back of the element to the host face (feet; + = in front)
            public Box3? HostBox;
            public List<double[]> Connectors = new List<double[]>();
            public bool SymbolicIn3D;
            public double[] PlanSymbolCenter;    // 2D symbol centre in plan
            public double PlanSymbolRotationDeg = double.NaN, Rotation3DDeg = double.NaN;
            public double CeilingZ = double.NaN; // ceiling underside at the element
            public bool Upside;                  // luminaire whose light faces up
            public Box3? ServiceZone;            // required maintenance clearance
            public static El From(IDictionary<string, object> d) => new El
            {
                Id = V.S(d, "id"), Kind = V.S(d, "kind"), Category = V.S(d, "category"), Host = V.S(d, "host"), Box = Box3.From(d["box"]),
                Facing = d.TryGetValue("facing", out var f) && f != null ? Geom2.Pt(f) : null, HostNormal = d.TryGetValue("host_normal", out var n) && n != null ? Geom2.Pt(n) : null,
                HostFaceDistance = d.ContainsKey("host_distance") ? V.N(d, "host_distance") : double.NaN, HostBox = d.TryGetValue("host_box", out var hb) && hb != null ? Box3.From(hb) : (Box3?)null,
                Connectors = d.TryGetValue("connectors", out var c) && c is IEnumerable<object> ce ? ce.Select(Geom2.Pt).ToList() : new List<double[]>(),
                SymbolicIn3D = V.B(d, "symbolic_in_3d"), PlanSymbolCenter = d.TryGetValue("plan_symbol", out var ps) && ps != null ? Geom2.Pt(ps) : null,
                PlanSymbolRotationDeg = d.ContainsKey("plan_rotation") ? V.N(d, "plan_rotation") : double.NaN, Rotation3DDeg = d.ContainsKey("rotation") ? V.N(d, "rotation") : double.NaN,
                CeilingZ = d.ContainsKey("ceiling_z") ? V.N(d, "ceiling_z") : double.NaN, Upside = V.B(d, "upside"),
                ServiceZone = d.TryGetValue("service_zone", out var sz) && sz != null ? Box3.From(sz) : (Box3?)null,
            };
        }

        public static Dictionary<string, object> Inspect(IList<El> els, IList<El> obstacles, ICollection<string> checks, double tol = 0.01, double coherenceTol = 0.1)
        {
            var res = new AuditResult { Total = els.Count };
            bool On(string c) => checks == null || checks.Count == 0 || checks.Contains(c);
            foreach (var e in els)
            {
                if (On("host"))
                {
                    if (!double.IsNaN(e.HostFaceDistance) && e.HostFaceDistance > tol) res.Add(e.Id, "floating_off_host", ("gap_ft", V.R(e.HostFaceDistance, 4)));
                    if (e.Host == null && (e.Kind == "receptacle" || e.Kind == "panel" || e.Kind == "switch")) res.Add(e.Id, "no_host");
                }
                if (On("embedding") && e.HostBox.HasValue)
                {
                    if (e.HostBox.Value.Contains(e.Box, tol / 2)) res.Add(e.Id, "fully_embedded_in_host");
                    else if (!double.IsNaN(e.HostFaceDistance) && e.HostFaceDistance < -tol) res.Add(e.Id, "partly_embedded", ("depth_ft", V.R(-e.HostFaceDistance, 4)));
                }
                if (On("orientation"))
                {
                    if (e.Facing != null && e.HostNormal != null && Dot(e.Facing, e.HostNormal) < -0.5) res.Add(e.Id, "faces_wrong_side");
                    if (e.Upside && e.Category != null && e.Category.IndexOf("Light", StringComparison.OrdinalIgnoreCase) >= 0) res.Add(e.Id, "luminaire_inverted");
                }
                if (On("ceiling") && !double.IsNaN(e.CeilingZ) && e.Box.Z0 < e.CeilingZ - tol && e.Box.Z1 > e.CeilingZ + tol && e.Kind != "recessed")
                    res.Add(e.Id, "crosses_ceiling", ("ceiling_z", V.R(e.CeilingZ, 4)));
                if (On("visibility") && e.SymbolicIn3D) res.Add(e.Id, "symbolic_geometry_in_3d");
                if (On("connectors")) foreach (var c in e.Connectors) if (c.Length >= 3 && !e.Box.Contains(c, tol)) { res.Add(e.Id, "connector_outside_element", ("at", Geom2.P(c))); break; }
                if (On("coherence"))
                {
                    if (e.PlanSymbolCenter != null) { var cc = e.Box.Center; var d = Geom2.Dist(cc[0], cc[1], e.PlanSymbolCenter[0], e.PlanSymbolCenter[1]); if (d > coherenceTol) res.Add(e.Id, "plan_symbol_offset_from_3d", ("offset_ft", V.R(d, 4))); }
                    if (!double.IsNaN(e.PlanSymbolRotationDeg) && !double.IsNaN(e.Rotation3DDeg)) { var dr = Math.Abs(((e.PlanSymbolRotationDeg - e.Rotation3DDeg) % 360 + 540) % 360 - 180); if (dr > 1) res.Add(e.Id, "plan_symbol_rotation_differs", ("delta_deg", V.R(dr, 2))); }
                }
            }
            if ((On("clash") || On("clearance")) && obstacles != null)
            {
                var issues = Clash(els, obstacles, tol, On("clash"), On("clearance"));
                foreach (var i in issues) res.Add(i["a"], (string)i["issue"], ("b", i["b"]), ("volume_ft3", i["volume_ft3"]), ("box", i["box"]));
            }
            return res.ToDict();
        }

        public static List<Dictionary<string, object>> Clash(IList<El> a, IList<El> b, double tol, bool hard = true, bool clearance = true)
        {
            var o = new List<Dictionary<string, object>>();
            foreach (var x in a)
                foreach (var y in b)
                {
                    if (x.Id == y.Id || x.Host == y.Id) continue;
                    if (hard && x.Box.Intersects(y.Box, tol))
                    {
                        var v = x.Box.OverlapVolume(y.Box);
                        o.Add(new Dictionary<string, object> { ["a"] = x.Id, ["b"] = y.Id, ["issue"] = "clash", ["volume_ft3"] = V.R(v, 5), ["box"] = Overlap(x.Box, y.Box).ToList() });
                    }
                    else if (clearance && x.ServiceZone.HasValue && x.ServiceZone.Value.Intersects(y.Box, tol))
                        o.Add(new Dictionary<string, object> { ["a"] = x.Id, ["b"] = y.Id, ["issue"] = "insufficient_clearance", ["volume_ft3"] = V.R(x.ServiceZone.Value.OverlapVolume(y.Box), 5), ["box"] = Overlap(x.ServiceZone.Value, y.Box).ToList() });
                }
            return o;
        }

        private static Box3 Overlap(Box3 a, Box3 b) => new Box3(Math.Max(a.X0, b.X0), Math.Max(a.Y0, b.Y0), Math.Max(a.Z0, b.Z0), Math.Min(a.X1, b.X1), Math.Min(a.Y1, b.Y1), Math.Min(a.Z1, b.Z1));
        private static double Dot(double[] a, double[] b) { var n = Math.Min(a.Length, b.Length); double s = 0; for (var i = 0; i < n; i++) s += a[i] * b[i]; return s; }

        /// <summary>§13.2 — section box for a cropped 3D view around an issue: the issue box plus context margin.</summary>
        public static Box3 IssueBox(Box3 issue, double contextFt = 3) => issue.Inflate(contextFt);
    }
}
