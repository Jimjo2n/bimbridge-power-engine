// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Bimbridge.Engine.Volta;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// 2.1 long work: a task = one conversation turn that may run for hours, with visible steps, a checkpoint taken before the first
    /// change (undo per task), findings, a report, pause/resume across Revit restarts and an optional start time (queue for tonight).
    /// </summary>
    public sealed class AgentTask
    {
        public string Id, Conversation, Title, Prompt, State = "queued", Checkpoint, Phase, Report, Provider, Model, Mode, Document;
        public DateTime Created = DateTime.UtcNow, Updated = DateTime.UtcNow;
        public DateTime? StartAt, Finished;
        public List<Dictionary<string, object>> Steps = new List<Dictionary<string, object>>();       // {text, status: pending|running|done|failed}
        public List<Dictionary<string, object>> Findings = new List<Dictionary<string, object>>();    // {sheet, view, ids, issue, fix, severity, status}
        public List<Dictionary<string, object>> Changes = new List<Dictionary<string, object>>();     // receipts
        public Dictionary<string, object> Context = new Dictionary<string, object>();
        public Dictionary<string, object> Grant = new Dictionary<string, object>();

        public double Progress => Steps.Count == 0 ? (State == "done" ? 1 : 0) : Steps.Count(s => (s.TryGetValue("status", out var st) ? st as string : null) == "done") / (double)Steps.Count;

        public Dictionary<string, object> ToDict() => new Dictionary<string, object>
        {
            ["id"] = Id, ["conversation"] = Conversation, ["title"] = Title, ["prompt"] = Prompt, ["state"] = State, ["checkpoint"] = Checkpoint, ["phase"] = Phase,
            ["report"] = Report, ["provider"] = Provider, ["model"] = Model, ["mode"] = Mode, ["document"] = Document,
            ["created"] = Created.ToString("o"), ["updated"] = Updated.ToString("o"), ["start_at"] = StartAt?.ToString("o"), ["finished"] = Finished?.ToString("o"),
            ["progress"] = Math.Round(Progress, 3), ["steps"] = Steps.Cast<object>().ToList(), ["findings"] = Findings.Cast<object>().ToList(),
            ["changes"] = Changes.Cast<object>().ToList(), ["context"] = Context, ["grant"] = Grant,
        };

        public static AgentTask From(Dictionary<string, object> d)
        {
            List<Dictionary<string, object>> L(string k) => d.TryGetValue(k, out var v) && v is IEnumerable<object> e ? e.OfType<Dictionary<string, object>>().ToList() : new List<Dictionary<string, object>>();
            DateTime? T(string k) => DateTime.TryParse(Arg.GetString(d, k), out var t) ? t.ToUniversalTime() : (DateTime?)null;
            return new AgentTask
            {
                Id = Arg.GetString(d, "id"), Conversation = Arg.GetString(d, "conversation"), Title = Arg.GetString(d, "title"), Prompt = Arg.GetString(d, "prompt"),
                State = Arg.GetString(d, "state") ?? "queued", Checkpoint = Arg.GetString(d, "checkpoint"), Phase = Arg.GetString(d, "phase"), Report = Arg.GetString(d, "report"),
                Provider = Arg.GetString(d, "provider"), Model = Arg.GetString(d, "model"), Mode = Arg.GetString(d, "mode"), Document = Arg.GetString(d, "document"),
                Created = T("created") ?? DateTime.UtcNow, Updated = T("updated") ?? DateTime.UtcNow, StartAt = T("start_at"), Finished = T("finished"),
                Steps = L("steps"), Findings = L("findings"), Changes = L("changes"),
                Context = d.TryGetValue("context", out var c) && c is Dictionary<string, object> cd ? cd : new Dictionary<string, object>(),
                Grant = d.TryGetValue("grant", out var g) && g is Dictionary<string, object> gd ? gd : new Dictionary<string, object>(),
            };
        }

        /// <summary>Lines the model writes: "[step] text", "[step done] text", "[finding] sheet | view | ids | issue | fix | severity".</summary>
        public bool Absorb(string text)
        {
            var changed = false;
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var l = raw.Trim();
                if (l.StartsWith("[step done]", StringComparison.OrdinalIgnoreCase)) { Mark(l.Substring(11).Trim(), "done"); changed = true; }
                else if (l.StartsWith("[step]", StringComparison.OrdinalIgnoreCase)) { Mark(l.Substring(6).Trim(), "running"); changed = true; }
                else if (l.StartsWith("[finding]", StringComparison.OrdinalIgnoreCase))
                {
                    var p = l.Substring(9).Split('|').Select(x => x.Trim()).ToList();
                    string P(int i) => i < p.Count ? p[i] : null;
                    Findings.Add(new Dictionary<string, object>
                    {
                        ["id"] = (Findings.Count + 1).ToString(), ["sheet"] = P(0), ["view"] = P(1), ["ids"] = P(2), ["issue"] = P(3), ["fix"] = P(4),
                        ["severity"] = (P(5) ?? (l.IndexOf("high", StringComparison.OrdinalIgnoreCase) >= 0 ? "high" : "medium")).ToLowerInvariant(), ["status"] = "open",
                    });
                    changed = true;
                }
            }
            return changed;
        }

        private void Mark(string text, string status)
        {
            var s = Steps.FirstOrDefault(x => string.Equals(x["text"] as string, text, StringComparison.OrdinalIgnoreCase))
                    ?? Steps.FirstOrDefault(x => (x["text"] as string ?? "").StartsWith(text.Length > 12 ? text.Substring(0, 12) : text, StringComparison.OrdinalIgnoreCase));
            if (s == null) { s = new Dictionary<string, object> { ["text"] = text, ["status"] = "pending" }; Steps.Add(s); }
            if (status == "running") foreach (var o in Steps.Where(o => o != s && (o.TryGetValue("status", out var st) ? st as string : null) == "running").ToList()) o["status"] = "done";
            s["status"] = status; Phase = text;
        }

        public string Markdown()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# " + Title).AppendLine();
            sb.AppendLine("- State: " + State + (Finished.HasValue ? " (" + Finished.Value.ToString("yyyy-MM-dd HH:mm") + " UTC)" : ""));
            sb.AppendLine("- Document: " + Document).AppendLine("- Provider: " + Provider + " " + Model).AppendLine();
            sb.AppendLine("## Steps").AppendLine();
            foreach (var s in Steps) sb.AppendLine("- [" + ((s.TryGetValue("status", out var st) ? st as string : "") == "done" ? "x" : " ") + "] " + s["text"]);
            if (Findings.Count > 0)
            {
                sb.AppendLine().AppendLine("## Findings").AppendLine().AppendLine("| # | Severity | Sheet | View | Elements | Issue | Fix | Status |").AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
                foreach (var f in Findings) sb.AppendLine("| " + string.Join(" | ", new[] { "id", "severity", "sheet", "view", "ids", "issue", "fix", "status" }.Select(k => (f.TryGetValue(k, out var v) ? Convert.ToString(v) : "").Replace("|", "/"))) + " |");
            }
            if (Changes.Count > 0) { sb.AppendLine().AppendLine("## Changes").AppendLine(); foreach (var c in Changes) sb.AppendLine("- " + Arg.GetString(c, "at") + " `" + Arg.GetString(c, "command") + "` → " + Arg.GetString(c, "state")); }
            if (!string.IsNullOrEmpty(Report)) sb.AppendLine().AppendLine("## Summary").AppendLine().AppendLine(Report);
            return sb.ToString();
        }
    }

    public sealed class TaskStore
    {
        private readonly string _dir;
        public TaskStore(string dir = null) { _dir = dir ?? Path.Combine(VoltaPaths.Root, "assistant", "tasks", Environment.UserName); Directory.CreateDirectory(_dir); }
        public string ReportsDir { get { var d = Path.Combine(_dir, "reports"); Directory.CreateDirectory(d); return d; } }

        public AgentTask Save(AgentTask t)
        {
            t.Updated = DateTime.UtcNow;
            var f = Path.Combine(_dir, t.Id + ".json"); File.WriteAllText(f + ".tmp", Json.Write(t.ToDict())); File.Copy(f + ".tmp", f, true); File.Delete(f + ".tmp");
            return t;
        }
        public AgentTask Load(string id) { var f = Path.Combine(_dir, Path.GetFileName(id ?? "") + ".json"); return File.Exists(f) ? AgentTask.From(Json.ParseObject(File.ReadAllText(f))) : null; }
        public List<AgentTask> All() => Directory.GetFiles(_dir, "*.json").Select(f => Load(Path.GetFileNameWithoutExtension(f))).Where(t => t != null).OrderByDescending(t => t.Updated).ToList();

        /// <summary>On start: tasks cut by a Revit or PC restart become paused (resumable), never silently "done".</summary>
        public int RecoverInterrupted()
        {
            var n = 0;
            foreach (var t in All().Where(t => t.State == "running")) { t.State = "paused"; t.Phase = "interrupted (Revit or the assistant closed); resume to continue"; Save(t); n++; }
            return n;
        }

        public string ExportReport(AgentTask t)
        {
            var f = Path.Combine(ReportsDir, t.Id + ".md"); File.WriteAllText(f, t.Markdown()); return f;
        }
    }
}
