// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using Bimbridge.Engine;
using Bimbridge.Engine.Volta;
using Bimbridge.Engine.Cad;
using Bimbridge.Protocol;

namespace Bimbridge.Bridge
{
    /// <summary>
    /// 2.0 Volta: one tool for every scope verb. Revit verbs go to the add-in (op "volta"), acad.* to the AutoCAD add-in on its own
    /// channel, and the rest (CAD analysis, library, recipes, standards profiles, UI state, metrics) run here, outside Revit.
    /// </summary>
    [McpServerToolType]
    public sealed class VoltaTools
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(180);
        private static readonly Lazy<RevitConnection> AcadShared = new Lazy<RevitConnection>(() => new RevitConnection { Host = "acad" });
        private readonly RevitConnection _revit;
        private RevitConnection Acad => AcadShared.Value;

        public VoltaTools(RevitConnection revit) { _revit = revit; }

        [McpServerTool(Name = "volta", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
        [Description("BIMBRIDGE Volta verbs, one per line: verb key=value … Writes only with apply=true (else preview). help = list. " +
                     "Groups: visual, electrical, cad, family, library, project, sheet, dimension, section, legend, cache, batch, selection, recipe, ui, checkpoint, acad, standards, geometry, clash, metrics. " +
                     "$name = saved selection. Example: visual.audit view=\"L2 RCP\" scale=75")]
        public async Task<string> Volta(McpServer server,
            [Description("One verb per line")] string c,
            [Description("Optional JSON payload (points, ops, profile, items)")] string json = null,
            CancellationToken ct = default)
        {
            if (server?.ClientInfo?.Name is string n && n.Length > 0) _revit.ClientName = n;
            var outs = new List<string>();
            var lines = Command.SplitLines(c);
            if (lines.Count == 0) return VoltaVerbs.Overview();
            foreach (var line in lines)
            {
                string text;
                try { text = await Line(line, json, ct).ConfigureAwait(false); }
                catch (ArgumentException ex) { text = "status: invalid\nwarning: " + ex.Message; }
                catch (IOException ex) { text = "status: error\nwarning: " + ex.Message; }
                foreach (var r in RunMetrics.Active) r.Call(line.Length / 4, text.Length / 4);
                outs.Add(lines.Count > 1 ? "## " + line + "\n" + text : text);
            }
            return string.Join("\n", outs);
        }

        private async Task<string> Line(string line, string json, CancellationToken ct)
        {
            var cmd = Command.Parse(line);
            var verb = cmd.Verb.ToLowerInvariant();
            if (verb == "help" || verb == "?") return VoltaVerbs.Overview();
            var v = VoltaVerbs.Find(verb) ?? throw new ArgumentException("unknown verb " + verb + ". Use help");
            var a = new Dictionary<string, object>(cmd.Args, StringComparer.OrdinalIgnoreCase);
            if (json != null) a["json"] = Json.Parse(json);
            // "name" carries the verb on the wire; keep the user's name= under the key each verb reads.
            if (a.TryGetValue("name", out var nm))
            {
                a.Remove("name");
                var key = verb.StartsWith("family.") ? "family_name" : verb.StartsWith("selection.") ? "selection" : verb.StartsWith("checkpoint.") ? "checkpoint" : verb.StartsWith("recipe.") ? "recipe" : "label";
                a[key] = nm;
            }
            switch (v.Runs)
            {
                case VoltaVerbs.Where.Revit: a["name"] = verb; return Render(await _revit.CallAsync(Wire.OpVolta, a, Timeout, ct).ConfigureAwait(false));
                case VoltaVerbs.Where.Acad: a["name"] = verb; return Render(await Acad.CallAsync(Wire.OpVolta, a, Timeout, ct).ConfigureAwait(false));
                default: return CompactText.Write(await Local(verb, a, ct).ConfigureAwait(false));
            }
        }

        private static string Render(Response r) => ResultStore.Shorten(CompactText.Write(RevitTools.RenderDict(r)), CompactTools.MaxTextChars, "v", out _);

        // ------------------------------------------------------------------ bridge-side verbs

        private async Task<Dictionary<string, object>> Local(string verb, Dictionary<string, object> a, CancellationToken ct)
        {
            switch (verb)
            {
                case "cad.inventory": return CadVolta.Inventory(await CadBlocks(a, ct).ConfigureAwait(false));
                case "cad.align":
                {
                    var pts = a.TryGetValue("json", out var j) ? j : a.TryGetValue("points", out var p) ? (p is string ps ? Json.Parse(ps) : p) : throw new ArgumentException("points=[[cad x,y, revit x,y],…] or json=");
                    var rows = ((IEnumerable<object>)pts).Select(Geom2.Pt).ToList();
                    var (t, rep) = CadVolta.Align(rows.Select(r => new[] { r[0], r[1] }).ToList(), rows.Select(r => new[] { r[2], r[3] }).ToList(), a.ContainsKey("scale") ? V.N(a, "scale") : (double?)null);
                    if (V.B(a, "save", true) && V.S(a, "drawing") != null) CadVolta.AlignmentStore.Default().Save(V.S(a, "drawing"), V.S(a, "view"), t, rep);
                    return rep;
                }
                case "cad.electrical_graph":
                {
                    var blocks = await CadBlocks(a, ct).ConfigureAwait(false);
                    var ents = await AcadData("q", new Dictionary<string, object> { ["kind"] = "entities", ["types"] = "Line,Arc,Polyline,DBText,MText", ["max"] = 20000L }, ct).ConfigureAwait(false);
                    var prims = new List<CadVolta.Prim>(); var labels = new List<CadVolta.Label>();
                    foreach (var r in Rows(ents, "rows") ?? new List<Dictionary<string, object>>())
                    {
                        var box = r.TryGetValue("box", out var b) ? Geom2.Pt(b) : null; if (box == null) continue;
                        if (r.ContainsKey("text")) labels.Add(new CadVolta.Label { Text = V.S(r, "text"), X = (box[0] + box[2]) / 2, Y = (box[1] + box[3]) / 2 });
                        else prims.Add(new CadVolta.Prim { Handle = V.S(r, "handle"), Type = V.S(r, "type"), Layer = V.S(r, "layer"), Points = new List<double[]> { new[] { box[0], box[1] }, new[] { box[2], box[3] } } });
                    }
                    var res = CadVolta.ElectricalGraph(prims, blocks, labels, V.N(a, "tolerance", 0.33));
                    res["note"] = "lines are read by their extents (endpoints of straight segments); arcs/polylines are approximated by their bounding diagonal";
                    return res;
                }
                case "cad.compare_revision": case "acad.revision_compare":
                {
                    var prev = LoadBlocks(V.S(a, "previous") ?? throw new ArgumentException("previous=<saved inventory json>"));
                    var cur = V.S(a, "current") is string cf ? LoadBlocks(cf) : await CadBlocks(a, ct).ConfigureAwait(false);
                    var links = a.TryGetValue("json", out var lj) && lj is IDictionary<string, object> ld ? ld.ToDictionary(k => k.Key, k => Convert.ToString(k.Value, CultureInfo.InvariantCulture)) : new Dictionary<string, string>();
                    return CadVolta.CompareRevision(prev, cur, links, V.N(a, "move_tol", 0.01), V.N(a, "recover_radius", 1));
                }
                case "cad.map_family":
                {
                    var map = new Dictionary<string, object> { [V.S(a, "block") ?? throw new ArgumentException("block=")] = new Dictionary<string, object> { ["family"] = V.S(a, "family"), ["type"] = V.S(a, "type"), ["height"] = V.S(a, "height"), ["host"] = V.S(a, "host") } };
                    var x = new Dictionary<string, object> { ["name"] = "xfer", ["map"] = map, ["symbols"] = (await AcadData("symbols", new Dictionary<string, object> { ["blocks"] = V.S(a, "block") }, ct).ConfigureAwait(false)).TryGetValue("symbols", out var s) ? s : new List<object>() };
                    return RevitTools.RenderDict(await _revit.CallAsync(Wire.OpCheck, x, Timeout, ct).ConfigureAwait(false));
                }
                case "cad.table_to_revit":
                {
                    var ents = await AcadData("q", new Dictionary<string, object> { ["kind"] = "entities", ["max"] = 20000L }, ct).ConfigureAwait(false);
                    var win = V.S(a, "window") is string ws ? ws.Split(',').Select(t => double.Parse(t, CultureInfo.InvariantCulture)).ToArray() : null;
                    var lines = new List<double[]>(); var texts = new List<CadVolta.TextRun>();
                    foreach (var r in Rows(ents, "rows") ?? new List<Dictionary<string, object>>())
                    {
                        var box = r.TryGetValue("box", out var b) ? Geom2.Pt(b) : null; if (box == null) continue;
                        if (win != null && (box[0] < win[0] || box[1] < win[1] || box[2] > win[2] || box[3] > win[3])) continue;
                        if (r.ContainsKey("text")) texts.Add(new CadVolta.TextRun { Text = V.S(r, "text"), X = (box[0] + box[2]) / 2, Y = (box[1] + box[3]) / 2 });
                        else if (V.S(r, "type") == "Line") lines.Add(box);
                    }
                    return CadVolta.TableFromVectors(lines, texts, V.N(a, "tolerance", 0.01));
                }
                case "cad.ole_to_vector": case "cad.layout_to_sheet":
                    return new Dictionary<string, object> { ["status"] = "needs_native", ["steps"] = verb == "cad.ole_to_vector"
                        ? "acad.ole_extract → linked source file or vector re-export → cad.table_to_revit"
                        : "acad.paperspace layout= → acad.vector_export → Revit import into a drafting view placed on the sheet (sheet.layout)" };
                case "library.index": return FamilyVolta.Index(V.S(a, "path") ?? throw new ArgumentException("path="), V.B(a, "recursive", true), FamilyVolta.LibraryMeta.Default());
                case "library.find": return new Dictionary<string, object> { ["results"] = FamilyVolta.Find(FamilyVolta.LibraryMeta.Default(), a) };
                case "recipe.save":
                    return VersionedRecipes.Default().Save(V.S(a, "recipe") ?? throw new ArgumentException("name="), V.S(a, "code") ?? (a.TryGetValue("json", out var cj) ? Convert.ToString(cj, CultureInfo.InvariantCulture) : throw new ArgumentException("code=")), V.S(a, "description"), _revit.ClientName, V.S(a, "area"));
                case "recipe.review": return VersionedRecipes.Default().Review(V.S(a, "recipe"), (int)V.N(a, "version"), _revit.ClientName, V.B(a, "approve", true), V.S(a, "note"));
                case "recipe.list": return new Dictionary<string, object> { ["recipes"] = VersionedRecipes.Default().List() };
                case "recipe.run":
                {
                    var (code, meta, err) = VersionedRecipes.Default().Resolve(V.S(a, "recipe"), a.ContainsKey("version") ? (int)V.N(a, "version") : (int?)null, V.B(a, "allow_draft"));
                    if (err != null) throw new ArgumentException(err);
                    var x = new Dictionary<string, object> { ["code"] = code, ["mode"] = V.B(a, "apply") ? "run" : "trial" };
                    if (a.TryGetValue("json", out var aj)) x["args"] = aj;
                    var r = RevitTools.RenderDict(await _revit.CallAsync(Wire.OpExec, x, Timeout, ct).ConfigureAwait(false));
                    r["recipe"] = meta; return r;
                }
                case "standards.create": case "standards.import":
                {
                    var text = V.S(a, "yaml") ?? (V.S(a, "path") is string p ? File.ReadAllText(p) : null);
                    var prof = text != null ? Standards.ParseYaml(text) : a.TryGetValue("json", out var pj) && pj is Dictionary<string, object> pd ? pd : throw new ArgumentException("yaml=, path= or json=");
                    return Standards.Store.Default().Save(prof);
                }
                case "standards.list": return new Dictionary<string, object> { ["profiles"] = Standards.Store.Default().List() };
                case "standards.compare":
                {
                    var st = Standards.Store.Default();
                    Dictionary<string, object> L(string s) { var parts = (s ?? "").Split('@'); return st.Load(parts[0], parts.Length > 1 ? parts[1] : null) ?? throw new ArgumentException("profile not found: " + s); }
                    return Standards.Compare(L(V.S(a, "a")), L(V.S(a, "b")));
                }
                case "standards.update":
                {
                    var st = Standards.Store.Default(); var prof = st.Load(V.S(a, "profile")) ?? throw new ArgumentException("profile=");
                    foreach (var kv in a.Where(k => k.Key.StartsWith("set.", StringComparison.OrdinalIgnoreCase)))
                    {
                        var path = kv.Key.Substring(4).Split('.'); var d = prof;
                        for (var i = 0; i < path.Length - 1; i++) { if (!(d.TryGetValue(path[i], out var nx) && nx is Dictionary<string, object> nd)) { nd = new Dictionary<string, object>(); d[path[i]] = nd; } d = nd; }
                        d[path[path.Length - 1]] = kv.Value;
                    }
                    prof["version"] = V.S(a, "version") ?? BumpMinor(V.S(prof, "version"));
                    return st.Save(prof);
                }
                case "ui.status": case "ui.dialogs": return UiState(verb == "ui.dialogs");
                case "metrics.begin": RunMetrics.Begin(V.S(a, "run") ?? "run"); return new Dictionary<string, object> { ["run"] = V.S(a, "run") ?? "run", ["started"] = true };
                case "metrics.note":
                {
                    var r = RunMetrics.Get(V.S(a, "run")) ?? throw new ArgumentException("run not started");
                    r.ManualInterventions += (long)V.N(a, "manual"); r.ErrorsDetected += (long)V.N(a, "detected"); r.ErrorsCorrected += (long)V.N(a, "corrected"); r.Regenerations += (long)V.N(a, "regenerations");
                    if (V.S(a, "difference") != null) r.RemainingDifferences.Add(V.S(a, "difference"));
                    r.PeakMemoryBytes = Math.Max(r.PeakMemoryBytes, (long)(V.N(a, "memory_mb") * 1048576));
                    return new Dictionary<string, object> { ["ok"] = true };
                }
                case "metrics.end": return (RunMetrics.Get(V.S(a, "run")) ?? throw new ArgumentException("run not started")).Finish(Path.Combine(VoltaPaths.Root, "metrics"));
                default: throw new ArgumentException(verb + " has no bridge implementation");
            }
        }

        private static List<Dictionary<string, object>> Rows(IDictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out var o) && o is IEnumerable<object> e ? e.OfType<Dictionary<string, object>>().ToList() : null;

        private static string BumpMinor(string v) { var p = (v ?? "1.0").Split('.'); return p[0] + "." + ((p.Length > 1 && int.TryParse(p[1], out var m) ? m : 0) + 1); }

        private async Task<Dictionary<string, object>> AcadData(string op, Dictionary<string, object> a, CancellationToken ct)
        {
            var wireOp = op == "q" ? Wire.OpQuery : op;
            var r = await Acad.CallAsync(wireOp, a, Timeout, ct).ConfigureAwait(false);
            if (r.State != Status.Ok || !(r.Data is Dictionary<string, object> d)) throw new IOException("AutoCAD: " + (r.Warning ?? r.State));
            return d;
        }

        private async Task<List<CadVolta.Block>> CadBlocks(Dictionary<string, object> a, CancellationToken ct)
        {
            var x = new Dictionary<string, object> { ["geometry"] = true, ["max"] = 5000L };
            foreach (var k in new[] { "layers", "blocks", "handles", "marked" }) if (a.TryGetValue(k, out var val)) x[k] = val;
            var d = await AcadData("symbols", x, ct).ConfigureAwait(false);
            var blocks = (Rows(d, "symbols") ?? new List<Dictionary<string, object>>()).Select(FromSymbol).ToList();
            if (V.S(a, "save") is string save) File.WriteAllText(save, Json.Write(new Dictionary<string, object> { ["blocks"] = (Rows(d, "symbols") ?? new List<Dictionary<string, object>>()).Cast<object>().ToList() }));
            return blocks;
        }

        private static List<CadVolta.Block> LoadBlocks(string file)
        {
            var d = (Dictionary<string, object>)Json.Parse(File.ReadAllText(file));
            return (Rows(d, "blocks") ?? new List<Dictionary<string, object>>()).Select(FromSymbol).ToList();
        }

        /// <summary>AutoCAD symbol row (block, x, y, rot, sx, sy, attrs, dyn, curves) → engine block with local segments.</summary>
        internal static CadVolta.Block FromSymbol(Dictionary<string, object> s)
        {
            var segs = new List<object>();
            if (s.TryGetValue("curves", out var cv) && cv is IEnumerable<object> cl)
                foreach (var c in cl.OfType<Dictionary<string, object>>())
                {
                    var pts = CadCurve.FromJson(c).Samples().ToList();
                    for (var i = 0; i + 1 < pts.Count; i++) segs.Add(new List<object> { pts[i][0], pts[i][1], pts[i + 1][0], pts[i + 1][1] });
                }
            var d = new Dictionary<string, object>
            {
                ["handle"] = V.S(s, "handle"), ["name"] = V.S(s, "block"), ["layer"] = V.S(s, "layer"), ["x"] = V.N(s, "x"), ["y"] = V.N(s, "y"), ["rotation"] = V.N(s, "rot"),
                ["scale_x"] = V.N(s, "sx", 1), ["scale_y"] = V.N(s, "sy", 1), ["segments"] = segs,
            };
            if (s.TryGetValue("attrs", out var at)) d["attributes"] = at;
            if (s.TryGetValue("dyn", out var dy)) d["dynamic"] = dy;
            return CadVolta.Block.From(d);
        }

        // ------------------------------------------------------------------ §10.2 UI state without touching the Revit thread

        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr p, EnumProc f, IntPtr l);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr h);

        private static Dictionary<string, object> UiState(bool dialogsOnly)
        {
            if (!OperatingSystem.IsWindows()) return new Dictionary<string, object> { ["status"] = "unknown", ["why"] = "not Windows" };
            var revit = Process.GetProcessesByName("Revit");
            var res = new Dictionary<string, object>();
            var dialogs = new List<object>(); var hung = false;
            foreach (var p in revit)
            {
                var pid = (uint)p.Id;
                EnumWindows((h, _) =>
                {
                    GetWindowThreadProcessId(h, out var wp);
                    if (wp != pid || !IsWindowVisible(h)) return true;
                    var cls = new StringBuilder(256); GetClassName(h, cls, 256);
                    var title = new StringBuilder(512); GetWindowText(h, title, 512);
                    if (h == p.MainWindowHandle) { hung |= IsHungAppWindow(h); return true; }
                    if (cls.ToString() == "#32770" || title.Length > 0)
                    {
                        var texts = new List<object>();
                        EnumChildWindows(h, (c, __) => { var sb = new StringBuilder(512); GetWindowText(c, sb, 512); if (sb.Length > 0 && texts.Count < 20) texts.Add(sb.ToString()); return true; }, IntPtr.Zero);
                        dialogs.Add(new Dictionary<string, object> { ["pid"] = (long)pid, ["title"] = title.ToString(), ["class"] = cls.ToString(), ["text"] = texts });
                    }
                    return true;
                }, IntPtr.Zero);
            }
            res["dialogs"] = dialogs;
            if (dialogsOnly) return res;
            res["revit_processes"] = (long)revit.Length;
            res["status"] = revit.Length == 0 ? "no_revit" : hung ? "busy" : dialogs.Count > 0 ? "blocked" : "ok";
            res["why"] = revit.Length == 0 ? "Revit is not running" : hung ? "Revit is not responding to window messages (processing)" : dialogs.Count > 0 ? "a dialog is open: " + string.Join(" | ", dialogs.Cast<Dictionary<string, object>>().Select(d => (string)d["title"])) : "no dialog open";
            return res;
        }
    }
}
