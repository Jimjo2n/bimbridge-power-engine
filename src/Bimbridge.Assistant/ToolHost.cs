// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bimbridge.Bridge;
using Bimbridge.Engine;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// Everything the assistant can do in Revit, behind one gate: permissions, confirmation with preview in execute mode,
    /// a checkpoint before the first change of a task (undo per task), the model index kept by revision, view captures, pointing.
    /// </summary>
    public sealed class ToolHost
    {
        private readonly RevitConnection _revit = new RevitConnection { ClientName = "BIMBRIDGE Volta Assistant" };
        private readonly VoltaTools _volta;
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);
        private readonly ConcurrentDictionary<string, (long rev, Dictionary<string, object> index)> _index = new ConcurrentDictionary<string, (long, Dictionary<string, object>)>();
        public ToolHost() { _volta = new VoltaTools(_revit); }

        public sealed class Turn
        {
            public Conversation Conversation; public ContextManifest Context; public AgentTask Task; public IEvents Events; public MemoryStore Memory; public TaskStore Tasks;
            public string Project => Context.Document;
        }

        public static readonly (string name, string description, string arg, string argDescription)[] Tools =
        {
            ("bimbridge", "Runs BIMBRIDGE Volta verbs on the open Revit model, one per line ('help' lists them). Writes only with apply=true, and only when the mode and permissions allow it; " +
                          "in execute mode the person confirms each write after seeing its preview. Example: visual.audit view=\"L2 RCP\" scale=75", "commands", "One verb per line"),
            ("model_index", "Answers questions about the model from the local index (levels, views, sheets, families, electrical, worksets, links, categories) without re-reading Revit. " +
                            "Give a section and optional filter text.", "query", "section [filter words], e.g. 'sheets legend' or 'views RCP L2'"),
            ("look", "Captures a Revit view as an image you can see. Optional highlight groups color elements (e.g. 123,456=red;789=green).", "view", "view id or name; add ' highlight=<groups>' to color elements"),
            ("show", "Selects and zooms to elements in the person's active view so they see what you mean.", "ids", "comma-separated element ids"),
            ("remember", "Proposes a criterion for the project memory. It stays off until the person enables it.", "rule", "the rule in one sentence"),
            ("step", "Updates the visible task plan: '[step] text' starts a step, '[step done] text' finishes it, '[finding] sheet | view | ids | issue | fix | severity' records a finding.", "lines", "step and finding lines"),
        };

        public async Task<(string text, string image, bool denied)> Run(Turn t, string tool, string arg, CancellationToken ct)
        {
            arg = arg ?? "";
            switch (tool)
            {
                case "bimbridge": return await Volta(t, arg, ct).ConfigureAwait(false);
                case "model_index": return (await IndexQuery(t, arg, ct).ConfigureAwait(false), null, false);
                case "look": return await Look(t, arg, ct).ConfigureAwait(false);
                case "show":
                {
                    var r = await _volta.Volta(null, "ui.show ids=" + arg.Replace(" ", "") + Doc(t), null, ct).ConfigureAwait(false);
                    return (r, null, false);
                }
                case "remember":
                {
                    var rule = t.Memory.Add(t.Project, arg, "project", "assistant", enabled: false);
                    t.Events.Memory(t.Conversation.Id, t.Memory.All(t.Project));
                    return ("proposed as rule " + rule.Id + " (off until the person enables it)", null, false);
                }
                case "step":
                    if (t.Task != null && t.Task.Absorb(arg)) { t.Tasks.Save(t.Task); t.Events.TaskChanged(t.Task); }
                    return ("ok", null, false);
                default: return ("unknown tool " + tool, null, true);
            }
        }

        private string Doc(Turn t) => t.Context.DocumentId != null ? " doc=" + t.Context.DocumentId : "";

        private async Task<(string, string, bool)> Volta(Turn t, string lines, CancellationToken ct)
        {
            var outs = new List<string>();
            foreach (var raw in Command.SplitLines(lines))
            {
                var line = raw.Contains("doc=") ? raw : raw + Doc(t);
                var writes = line.Contains("apply=true");
                var why = t.Context.Permissions.Check(t.Conversation.Mode, line);
                if (why != null) { t.Events.Tool(t.Conversation.Id, raw, "blocked: " + why, true); return ("not run: " + why + ". Tell the person which permission or mode is needed.", null, true); }
                if (writes)
                {
                    // Undo per task: one checkpoint before the first change.
                    if (t.Task != null && t.Task.Checkpoint == null)
                    {
                        var name = "task-" + t.Task.Id;
                        await _volta.Volta(null, "checkpoint.create name=" + name + Doc(t), null, ct).ConfigureAwait(false);
                        t.Task.Checkpoint = name; t.Tasks.Save(t.Task); t.Events.TaskChanged(t.Task);
                    }
                    if (t.Conversation.Mode == Modes.Execute)
                    {
                        var preview = await _volta.Volta(null, line.Replace("apply=true", "").Trim(), null, ct).ConfigureAwait(false);
                        var ok = await t.Events.Confirm(t.Conversation.Id, raw, preview, ct).ConfigureAwait(false);
                        if (!ok) { outs.Add("## " + raw + "\nthe person declined this change; nothing was applied"); continue; }
                    }
                }
                t.Events.Status(t.Conversation.Id, (writes ? "Applying " : "Reading ") + raw.Split(' ')[0]);
                var res = await _volta.Volta(null, line, null, ct).ConfigureAwait(false);
                t.Events.Tool(t.Conversation.Id, raw, res, false);
                if (writes)
                {
                    var state = res.Contains("rolled_back") ? "rolled_back" : res.Contains("committed") ? "committed" : res.Contains("status: invalid") || res.Contains("error") ? "failed" : "unknown";
                    var rec = new Dictionary<string, object> { ["at"] = DateTime.UtcNow.ToString("o"), ["command"] = raw, ["state"] = state };
                    t.Conversation.Receipts.Add(rec);
                    if (t.Task != null) { t.Task.Changes.Add(rec); t.Tasks.Save(t.Task); t.Events.TaskChanged(t.Task); }
                    t.Events.Receipt(t.Conversation.Id, rec);
                    _index.TryRemove(t.Context.DocumentId ?? "", out _);
                }
                outs.Add(lines.Contains("\n") ? "## " + raw + "\n" + res : res);
            }
            return (string.Join("\n", outs), null, false);
        }

        private async Task<Dictionary<string, object>> Index(Turn t, CancellationToken ct)
        {
            var key = t.Context.DocumentId ?? "";
            var a = new Dictionary<string, object> { ["name"] = "index.snapshot" };
            if (t.Context.DocumentId != null) a[Wire.DocArg] = t.Context.DocumentId;
            if (_index.TryGetValue(key, out var cached) && cached.rev == t.Context.Revision && cached.rev > 0) return cached.index;
            t.Events.Status(t.Conversation.Id, "Indexing the model");
            var r = await _revit.CallAsync(Wire.OpVolta, a, Timeout, ct).ConfigureAwait(false);
            if (r.State != Status.Ok || !(r.Data is Dictionary<string, object> d)) throw new IOException("index: " + (r.Warning ?? r.State));
            _index[key] = (Convert.ToInt64(d.TryGetValue("revision", out var rv) ? rv : 0L), d);
            return d;
        }

        private async Task<string> IndexQuery(Turn t, string q, CancellationToken ct)
        {
            var d = await Index(t, ct).ConfigureAwait(false);
            var parts = q.Trim().Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "sections: " + string.Join(", ", d.Keys) + "\n" + Json.Write(d.Where(kv => !(kv.Value is IEnumerable<object>) && !(kv.Value is Dictionary<string, object>)).ToDictionary(k => k.Key, k => k.Value));
            if (!d.TryGetValue(parts[0], out var sec)) return "no section " + parts[0] + "; sections: " + string.Join(", ", d.Keys);
            var filter = parts.Length > 1 ? parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries) : new string[0];
            if (sec is IEnumerable<object> list && !(sec is string))
            {
                var rows = list.Select(Json.Write).Where(s => filter.All(f => s.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
                return rows.Count + " rows" + (rows.Count > 300 ? " (first 300)" : "") + "\n" + string.Join("\n", rows.Take(300));
            }
            return Json.Write(sec);
        }

        private async Task<(string, string, bool)> Look(Turn t, string arg, CancellationToken ct)
        {
            var a = new Dictionary<string, object>();
            var parts = arg.Split(new[] { " highlight=" }, StringSplitOptions.None);
            var view = parts[0].Trim();
            if (view.Length > 0)
            {
                if (long.TryParse(view, out var vid)) a["view"] = vid;
                else
                {
                    var d = await Index(t, ct).ConfigureAwait(false);
                    var hit = (d.TryGetValue("views", out var vs) ? vs as IEnumerable<object> : null)?.OfType<Dictionary<string, object>>().FirstOrDefault(v => string.Equals(Arg.GetString(v, "name"), view, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) a["view"] = long.Parse(Arg.GetString(hit, "id"));
                }
            }
            if (parts.Length > 1) a["highlight"] = parts[1].Trim();
            if (t.Context.DocumentId != null) a[Wire.DocArg] = t.Context.DocumentId;
            t.Events.Status(t.Conversation.Id, "Looking at the view");
            var r = await _revit.CallAsync(Wire.OpCapture, a, Timeout, ct).ConfigureAwait(false);
            if (r.State != Status.Ok || !(r.Data is Dictionary<string, object> info)) return ("capture failed: " + (r.Warning ?? r.State), null, false);
            var file = Arg.GetString(info, "file") ?? Arg.GetString(info, "path");
            if (file == null || !File.Exists(file)) return ("capture returned no file: " + Json.Write(info), null, false);
            t.Events.Image(t.Conversation.Id, file);
            return ("captured " + Path.GetFileName(file) + " " + Json.Write(info.Where(k => k.Key != "file" && k.Key != "path").ToDictionary(k => k.Key, k => k.Value)), file, false);
        }

        /// <summary>Undo per task: restore the checkpoint taken before the task's first change.</summary>
        public Task<string> Undo(AgentTask task, string docId, CancellationToken ct)
            => task.Checkpoint == null ? Task.FromResult("this task made no changes") : _volta.Volta(null, "checkpoint.restore checkpoint=" + task.Checkpoint + " apply=true" + (docId != null ? " doc=" + docId : ""), null, ct);

        public Task<string> ShowIds(string ids, string docId, CancellationToken ct) => _volta.Volta(null, "ui.show ids=" + ids.Replace(" ", "") + (docId != null ? " doc=" + docId : ""), null, ct);
    }
}
