// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using Bimbridge.Engine;
using Bimbridge.Protocol;

namespace Bimbridge.Bridge
{
    /// <summary>
    /// 1.1: one tool for AutoCAD over the same bridge. The AutoCAD add-in has its own pipe (host "acad"); this class keeps a second
    /// connection that only ever picks AutoCAD instances. CAD → Revit runs here: read the blocks in AutoCAD, hand them to Revit's
    /// chk xfer (or block_to_family) and return the Revit preview, so the AI never copies symbol lists by hand.
    /// </summary>
    [McpServerToolType]
    public sealed class AcadTools
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);
        private static readonly Lazy<RevitConnection> Shared = new Lazy<RevitConnection>(() => new RevitConnection { Host = "acad" });
        private readonly RevitConnection _revit;
        private readonly RevitConnection _acad;

        public AcadTools(RevitConnection revit) { _revit = revit; _acad = Shared.Value; }

        [McpServerTool(Name = "acad", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
        [Description("AutoCAD (open drawing with the BIMBRIDGE add-in). One command per line:\n" +
                     "ctx | q layers|blocks|entities|scales|layouts|styles|xrefs [layers= types= max=] | " +
                     "symbols [marked=true|selected=true|handles=a,b] [layers= blocks= geometry=false] | " +
                     "write preview=false (ops= JSON: insert_block, set_attrs, set_dynamic, layer_create, layer_set, set_layer, move, erase, add_scale) | " +
                     "exec mode=query|run (code=) | command text=\"…\" (no rollback) | wblock handles= path= |\n" +
                     "CAD → Revit (preview first, nothing created until you commit): to_revit map=<name|{json}> [marked=true|handles=] [view= points= units=] → Revit preview + plan_id | " +
                     "to_family [marked=true|handles=<one>] family=<loaded> | template=<.rft> as=<.rfa> [insertion=insert|visible_center|point point=x,y layers= view_scale=] [apply=true].\n" +
                     "marked = blocks the person marked with the ribbon button Send to Revit.")]
        public async Task<string> Acad(
            McpServer server,
            [Description("Commands, e.g. \"symbols marked=true\" or \"to_revit map=lighting view=\\\"L2 RCP\\\"\"")] string c,
            [Description("JSON for write (ops list) or for to_revit (map object)")] string json = null,
            [Description("C# for exec: Doc, Db, Ed, Tr exist")] string code = null,
            CancellationToken ct = default)
        {
            if (server?.ClientInfo?.Name is string n && n.Length > 0) { _acad.ClientName = n; _revit.ClientName = n; }
            var outs = new List<string>();
            var lines = Command.SplitLines(c);
            if (lines.Count == 0) return "empty command. E.g.: ctx";
            foreach (var line in lines)
            {
                string text;
                try { text = await Line(line, json, code, ct).ConfigureAwait(false); }
                catch (ArgumentException ex) { text = "status: invalid\nwarning: " + ex.Message; }
                outs.Add(lines.Count > 1 ? "## " + line + "\n" + text : text);
            }
            return string.Join("\n", outs);
        }

        private async Task<string> Line(string line, string json, string code, CancellationToken ct)
        {
            var cmd = Command.Parse(line);
            var a = cmd.Args;
            string P(int i) => i < cmd.Positional.Count ? cmd.Positional[i] : null;
            var verb = cmd.Verb.ToLowerInvariant();
            switch (verb)
            {
                case "ctx": case "context": return await Call(_acad, Wire.OpContext, a, ct).ConfigureAwait(false);
                case "q": case "query": if (P(0) != null) a["kind"] = P(0); return await Call(_acad, Wire.OpQuery, a, ct).ConfigureAwait(false);
                case "symbols": case "blocks": Lists(a, "handles", "layers", "blocks"); return await Call(_acad, "symbols", a, ct).ConfigureAwait(false);
                case "write":
                    if (json == null) throw new ArgumentException("write needs json=[{op:…},…]");
                    a["ops"] = Json.Parse(json);
                    if (a.TryGetValue("preview", out var pv)) a["preview"] = !(pv is string s && (s == "false" || s == "no"));
                    return await Call(_acad, "write", a, ct).ConfigureAwait(false);
                case "exec":
                    a["code"] = code ?? throw new ArgumentException("exec needs code=");
                    if (!a.ContainsKey("mode")) a["mode"] = "query";
                    return await Call(_acad, Wire.OpExec, a, ct).ConfigureAwait(false);
                case "command": return await Call(_acad, "command", a, ct).ConfigureAwait(false);
                case "wblock": Lists(a, "handles"); return await Call(_acad, "wblock", a, ct).ConfigureAwait(false);
                case "to_revit": return await ToRevit(a, json, ct).ConfigureAwait(false);
                case "to_family": return await ToFamily(a, ct).ConfigureAwait(false);
                default: throw new ArgumentException("unknown: " + verb + ". Use ctx, q, symbols, write, exec, command, wblock, to_revit, to_family");
            }
        }

        /// <summary>AutoCAD symbols → Revit chk xfer → Revit plan (preview + plan_id). Nothing is created until commit plan_id=….</summary>
        private async Task<string> ToRevit(Dictionary<string, object> a, string json, CancellationToken ct)
        {
            var read = await ReadSymbols(a, ct).ConfigureAwait(false);
            if (read.error != null) return read.error;
            var x = new Dictionary<string, object> { ["name"] = "xfer", ["symbols"] = read.symbols };
            if (read.units != null) x["declared_units"] = read.units;
            if (json != null) x["map"] = Json.Parse(json);
            foreach (var k in new[] { "map", "view", "units", "points", "link", "per_instance_groups", Wire.DocArg })
                if (a.TryGetValue(k, out var v) && !x.ContainsKey(k)) x[k] = v;
            if (x.TryGetValue("points", out var pts) && pts is string ps) x["points"] = Json.Parse(ps);
            var chk = await _revit.CallAsync(Wire.OpCheck, x, Timeout, ct).ConfigureAwait(false);
            if (chk.State != Status.Ok || !(chk.Data is Dictionary<string, object> d)) return Render(chk);
            var ops = d.TryGetValue("ops", out var o) ? o as List<object> : null;
            var head = new Dictionary<string, object> { ["from"] = "AutoCAD " + read.drawing, ["preview"] = d["preview"] };
            if (ops == null || ops.Count == 0) { head["next"] = d["next"]; return CompactText.Write(head); }
            var plan = new Dictionary<string, object> { ["ops"] = ops, ["summary"] = "CAD → Revit: " + read.symbols.Count + " block(s) from " + read.drawing };
            if (a.TryGetValue(Wire.DocArg, out var doc)) plan[Wire.DocArg] = doc;
            var planned = await _revit.CallAsync(Wire.OpPlan, plan, Timeout, ct).ConfigureAwait(false);
            head["revit_plan"] = RevitTools.RenderDict(planned);
            head["next"] = "show the preview to the person; commit plan_id=<id> applies it as one Undo; acad then revit chk xfer_diff verifies";
            return CompactText.Write(head);
        }

        /// <summary>One AutoCAD block → Revit doc action block_to_family (preview unless apply=true).</summary>
        private async Task<string> ToFamily(Dictionary<string, object> a, CancellationToken ct)
        {
            var read = await ReadSymbols(a, ct).ConfigureAwait(false);
            if (read.error != null) return read.error;
            if (read.symbols.Count != 1) return "status: invalid\nwarning: to_family needs exactly one block; got " + read.symbols.Count + " (handles=<one>, or mark only one)";
            var x = new Dictionary<string, object> { ["action"] = "block_to_family", ["symbols"] = read.symbols };
            if (read.units != null) x["declared_units"] = read.units;
            foreach (var k in new[] { "family", "template", "as", "insertion", "point", "layers", "view_scale", "units", "overwrite", "load", "hide_model_in_coarse", Wire.DocArg })
                if (a.TryGetValue(k, out var v)) x[k] = v;
            Lists(x, "layers");
            var apply = Arg.GetString(a, "apply");
            x["preview"] = !(apply == "true" || apply == "yes");
            var r = await _revit.CallAsync(Wire.OpDoc, x, Timeout, ct).ConfigureAwait(false);
            return Render(r);
        }

        private async Task<(List<object> symbols, string units, string drawing, string error)> ReadSymbols(Dictionary<string, object> a, CancellationToken ct)
        {
            var q = new Dictionary<string, object> { ["geometry"] = true };
            foreach (var k in new[] { "marked", "selected", "handles", "layers", "blocks", "max" })
                if (a.TryGetValue(k, out var v)) q[k] = v is string s && (s == "true" || s == "false") ? (object)(s == "true") : v;
            if (!q.ContainsKey("handles") && !q.ContainsKey("selected") && !q.ContainsKey("blocks") && !q.ContainsKey("layers")) q["marked"] = true;
            Lists(q, "handles", "layers", "blocks");
            var r = await _acad.CallAsync("symbols", q, Timeout, ct).ConfigureAwait(false);
            if (r.State != Status.Ok || !(r.Data is Dictionary<string, object> d)) return (null, null, null, Render(r));
            var list = d.TryGetValue("symbols", out var s2) ? s2 as List<object> ?? new List<object>() : new List<object>();
            if (list.Count == 0) return (null, null, null, "status: invalid\nwarning: no block matched in AutoCAD (mark blocks with Send to Revit, or give handles=)");
            var units = Arg.GetString(d, "units");
            return (list, units == "unitless" ? null : units, Arg.GetString(d, "drawing"), null);
        }

        private static void Lists(Dictionary<string, object> a, params string[] keys)
        {
            foreach (var k in keys)
                if (a.TryGetValue(k, out var v) && v is string s) a[k] = s.Split(',').Select(t => (object)t.Trim()).Where(t => ((string)t).Length > 0).ToList();
        }

        private static async Task<string> Call(RevitConnection conn, string op, Dictionary<string, object> a, CancellationToken ct)
            => Render(await conn.CallAsync(op, a, Timeout, ct).ConfigureAwait(false));

        private static string Render(Response r) => ResultStore.Shorten(CompactText.Write(RevitTools.RenderDict(r)), CompactTools.MaxTextChars, "a", out _);
    }
}
