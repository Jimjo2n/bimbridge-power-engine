// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// BIMBRIDGE Volta Assistant: separate process, JSONL over stdio with the Studio panel. Every send becomes a task (steps, findings,
    /// receipts, undo, report). Commands: send, cancel, confirm, list, search, open, rename, pin, archive, delete, export, fork, edit,
    /// regenerate, switch, login, account, diagnose, spend, memory.*, flows, tasks, task.pause|resume|cancel|undo|export|finding, show.
    /// </summary>
    public static class Program
    {
        private static readonly object OutLock = new object();
        private static readonly ConcurrentDictionary<string, CancellationTokenSource> Running = new ConcurrentDictionary<string, CancellationTokenSource>();
        private static readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> Confirms = new ConcurrentDictionary<string, TaskCompletionSource<bool>>();
        private static Policy _policy; private static ConversationStore _store; private static TaskStore _tasks; private static MemoryStore _memory;
        private static ToolHost _tools; private static AnthropicProvider _anthropic; private static CodexProvider _codex; private static readonly Events Ev = new Events();

        public static void Emit(Dictionary<string, object> e) { lock (OutLock) { Console.Out.WriteLine(Json.Write(e)); Console.Out.Flush(); } }
        private static Dictionary<string, object> E(string ev, params (string k, object v)[] kv) { var d = new Dictionary<string, object> { ["ev"] = ev }; foreach (var (k, v) in kv) d[k] = v; return d; }

        public static async Task<int> Main(string[] args)
        {
            _policy = Policy.Load();
            if (args.Contains("--diagnose")) { Console.WriteLine(Json.Write(_policy.Describe())); return 0; }
            _store = new ConversationStore(); _tasks = new TaskStore(); _memory = new MemoryStore(); _tools = new ToolHost();
            _anthropic = new AnthropicProvider(_policy); _codex = new CodexProvider(_policy);
            var recovered = _tasks.RecoverInterrupted();
            Emit(E("ready", ("version", typeof(Program).Assembly.GetName().Version?.ToString()), ("recovered_tasks", (long)recovered), ("flows", Flows.All.Select(f => (object)f.ToDict()).ToList()), ("policy", _policy.Describe())));
            _ = Task.Run(SchedulerLoop);
            string line;
            while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                Dictionary<string, object> m; try { m = Json.ParseObject(line); } catch { continue; }
                try { await Handle(m).ConfigureAwait(false); }
                catch (Exception ex) { Emit(E("error", ("conversation", Arg.GetString(m, "conversation")), ("message", ex.Message))); }
            }
            _codex.Dispose();
            return 0;
        }

        private static async Task Handle(Dictionary<string, object> m)
        {
            string S(string k) => Arg.GetString(m, k);
            var conv = S("conversation");
            switch (S("cmd"))
            {
                case "send": _ = Start(m, null); break;
                case "queue":
                {
                    var t = NewTask(m); t.StartAt = DateTime.TryParse(S("start_at"), out var at) ? at.ToUniversalTime() : DateTime.UtcNow.Date.AddDays(1).AddHours(2);
                    t.State = "queued"; _tasks.Save(t); Ev.TaskChanged(t); break;
                }
                case "cancel": if (Running.TryGetValue(conv ?? "", out var cts)) cts.Cancel(); break;
                case "confirm": if (Confirms.TryRemove(S("id") ?? "", out var tcs)) tcs.TrySetResult(Arg.GetBool(m, "approve") == true); break;
                case "diagnose": Emit(E("diagnose", ("policy", _policy.Describe()), ("spent_month_usd", Math.Round(_store.SpentThisMonth(), 2)), ("revit", await Probe().ConfigureAwait(false)))); break;
                case "spend": Emit(Spend(conv)); break;
                case "list": Emit(E("list", ("conversations", _store.List(S("provider")).Where(x => S("filter") != "archived" ? !(Arg.GetBool((Dictionary<string, object>)x, "archived") ?? false) : (Arg.GetBool((Dictionary<string, object>)x, "archived") ?? false)).ToList()))); break;
                case "search": Emit(E("search", ("query", S("query")), ("results", _store.Search(S("query") ?? "")))); break;
                case "open": { var c = _store.Load(conv); Emit(E("conversation", ("summary", c?.Summary()), ("history", c?.Messages.Cast<object>().ToList()), ("receipts", c?.Receipts.Cast<object>().ToList()))); break; }
                case "rename": case "pin": case "archive":
                {
                    var c = _store.Load(conv) ?? throw new ArgumentException("conversation not found");
                    if (S("cmd") == "rename") c.Title = S("title"); else if (S("cmd") == "pin") c.Pinned = Arg.GetBool(m, "value") ?? !c.Pinned; else c.Archived = Arg.GetBool(m, "value") ?? !c.Archived;
                    _store.Save(c); Emit(E("conversation", ("summary", c.Summary()))); break;
                }
                case "delete": _store.Delete(conv); Emit(E("deleted", ("conversation", conv))); break;
                case "export": { var c = _store.Load(conv) ?? throw new ArgumentException("conversation not found"); Emit(E("exported", ("conversation", conv), ("file", _store.ExportMarkdown(c)))); break; }
                case "fork": case "edit": case "regenerate":
                {
                    // Branch from a message: copy up to (not including) message index; edit = branch + send the new text; regenerate = drop the last reply and resend.
                    var src = _store.Load(conv) ?? throw new ArgumentException("conversation not found");
                    var cut = S("cmd") == "regenerate" ? Math.Max(0, src.Messages.Count - 2) : (int)(Arg.GetLong(m, "index") ?? src.Messages.Count);
                    var text = S("cmd") == "regenerate" ? src.Messages.Take(cut + 1).LastOrDefault(x => x["role"] as string == "user")?["text"] as string : S("text");
                    var copy = _store.Create(src.Provider, src.Model, src.Mode, src.Document);
                    copy.Messages = src.Messages.Take(cut).ToList(); copy.Title = src.Title + (S("cmd") == "fork" ? " (branch)" : "");
                    if (src.Provider == "openai" && src.ProviderThreadId != null && S("cmd") == "fork" && cut == src.Messages.Count) copy.ProviderThreadId = await _codex.Fork(src.ProviderThreadId, CancellationToken.None).ConfigureAwait(false);
                    _store.Save(copy); Emit(E("conversation", ("summary", copy.Summary()), ("history", copy.Messages.Cast<object>().ToList())));
                    if (S("cmd") != "fork" && !string.IsNullOrEmpty(text)) { var mm = new Dictionary<string, object>(m) { ["conversation"] = copy.Id, ["text"] = text }; _ = Start(mm, null); }
                    break;
                }
                case "switch":
                {
                    var c = _store.Load(conv) ?? throw new ArgumentException("conversation not found");
                    c.Provider = S("provider") ?? c.Provider; c.Model = S("model"); if (c.Provider == "anthropic") c.ProviderThreadId = null;
                    _store.Save(c); Emit(E("conversation", ("summary", c.Summary()))); break;
                }
                case "login": Emit(E("login", ("result", await _codex.Login(CancellationToken.None).ConfigureAwait(false)))); break;
                case "account": Emit(E("account", ("result", await _codex.Account(CancellationToken.None).ConfigureAwait(false)))); break;
                case "flows": Emit(E("flows", ("flows", Flows.All.Select(f => (object)f.ToDict()).ToList()))); break;
                case "memory.list": Ev.Memory(null, _memory.All(S("project"))); break;
                case "memory.add": _memory.Add(S("project"), S("text"), S("scope") ?? "project"); Ev.Memory(null, _memory.All(S("project"))); break;
                case "memory.update": _memory.Update(S("project"), S("id"), Arg.GetBool(m, "enabled"), S("text"), Arg.GetBool(m, "delete") == true); Ev.Memory(null, _memory.All(S("project"))); break;
                case "memory.import": Emit(E("memory.imported", ("count", (long)_memory.ImportStandards(S("project"), S("profile"))))); Ev.Memory(null, _memory.All(S("project"))); break;
                case "tasks": Emit(E("tasks", ("tasks", _tasks.All().Take(200).Select(t => (object)t.ToDict()).ToList()))); break;
                case "task.pause": case "task.cancel":
                {
                    var t = _tasks.Load(S("task")) ?? throw new ArgumentException("task not found");
                    if (Running.TryGetValue(t.Conversation ?? "", out var c2)) c2.Cancel();
                    t.State = S("cmd") == "task.pause" ? "paused" : "cancelled"; _tasks.Save(t); Ev.TaskChanged(t); break;
                }
                case "task.resume":
                {
                    var t = _tasks.Load(S("task")) ?? throw new ArgumentException("task not found");
                    var done = string.Join("; ", t.Steps.Where(s => (s.TryGetValue("status", out var q) ? q as string : null) == "done").Select(s => s["text"]));
                    var mm = new Dictionary<string, object> { ["conversation"] = t.Conversation, ["provider"] = t.Provider, ["model"] = t.Model, ["mode"] = t.Mode, ["context"] = t.Context, ["grant"] = t.Grant,
                        ["text"] = "Resume the task \"" + t.Title + "\". Steps already done: " + (done.Length > 0 ? done : "none") + ". Check the model state first, then continue." };
                    _ = Start(mm, t); break;
                }
                case "task.undo":
                {
                    var t = _tasks.Load(S("task")) ?? throw new ArgumentException("task not found");
                    var r = await _tools.Undo(t, Arg.GetString(t.Context, "doc"), CancellationToken.None).ConfigureAwait(false);
                    t.State = "undone"; t.Changes.Add(new Dictionary<string, object> { ["at"] = DateTime.UtcNow.ToString("o"), ["command"] = "undo task (checkpoint " + t.Checkpoint + ")", ["state"] = r.Contains("committed") ? "committed" : "unknown" });
                    _tasks.Save(t); Ev.TaskChanged(t); Emit(E("undo", ("task", t.Id), ("result", r))); break;
                }
                case "task.export": { var t = _tasks.Load(S("task")) ?? throw new ArgumentException("task not found"); Emit(E("exported", ("task", t.Id), ("file", _tasks.ExportReport(t)))); break; }
                case "task.finding":
                {
                    var t = _tasks.Load(S("task")) ?? throw new ArgumentException("task not found");
                    var f = t.Findings.FirstOrDefault(x => Arg.GetString(x, "id") == S("finding")); if (f != null) f["status"] = S("status") ?? "fixed";
                    _tasks.Save(t); Ev.TaskChanged(t); break;
                }
                case "show": Emit(E("shown", ("result", await _tools.ShowIds(S("ids") ?? "", S("doc"), CancellationToken.None).ConfigureAwait(false)))); break;
                default: Emit(E("error", ("message", "unknown cmd " + S("cmd")))); break;
            }
        }

        private static async Task<object> Probe()
        {
            try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8)); var r = await _tools.ShowIds("", null, cts.Token).ConfigureAwait(false); return r.Length < 300 ? r : r.Substring(0, 300); }
            catch (Exception ex) { return "not reachable: " + ex.Message; }
        }

        private static Dictionary<string, object> Spend(string conv)
        {
            var month = _store.SpentThisMonth(); var c = conv != null ? _store.Load(conv) : null;
            var mLim = _policy.MonthlySpendLimitUsd; var cLim = _policy.PerConversationLimitUsd;
            return E("spend", ("month_usd", Math.Round(month, 2)), ("month_limit_usd", mLim), ("conversation_usd", c == null ? 0 : Math.Round(c.SpentUsd, 4)), ("conversation_limit_usd", cLim),
                ("warning", mLim > 0 && month >= 0.8 * mLim ? "80% of the monthly limit used" : c != null && cLim > 0 && c.SpentUsd >= 0.8 * cLim ? "80% of this conversation's limit used" : null));
        }

        private static AgentTask NewTask(Dictionary<string, object> m)
        {
            var (text, flow) = Flows.Expand(Arg.GetString(m, "text") ?? "");
            var ctxd = m.TryGetValue("context", out var cx) ? cx as Dictionary<string, object> ?? new Dictionary<string, object>() : new Dictionary<string, object>();
            var title = flow?.Title ?? (Arg.GetString(m, "text") ?? "").Split('\n')[0].Trim();
            var t = new AgentTask
            {
                Id = DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 5), Conversation = Arg.GetString(m, "conversation"),
                Title = title.Length > 70 ? title.Substring(0, 70) : (title.Length == 0 ? "Task" : title), Prompt = Arg.GetString(m, "text"), State = "running",
                Provider = Arg.GetString(m, "provider") ?? "anthropic", Model = Arg.GetString(m, "model"), Mode = Arg.GetString(m, "mode") ?? flow?.Mode ?? Modes.Consult,
                Document = Arg.GetString(ctxd, "document"), Context = ctxd, Grant = m.TryGetValue("grant", out var g) ? g as Dictionary<string, object> ?? new Dictionary<string, object>() : new Dictionary<string, object>(),
            };
            if (flow != null) t.Steps = flow.Steps.Select(s => new Dictionary<string, object> { ["text"] = s, ["status"] = "pending" }).ToList();
            return t;
        }

        private static async Task SchedulerLoop()
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                foreach (var t in _tasks.All().Where(t => t.State == "queued" && t.StartAt.HasValue && t.StartAt <= DateTime.UtcNow).Take(1))   // one heavy task at a time
                {
                    if (!Running.IsEmpty) break;
                    var mm = new Dictionary<string, object> { ["conversation"] = t.Conversation, ["provider"] = t.Provider, ["model"] = t.Model, ["mode"] = t.Mode, ["context"] = t.Context, ["grant"] = t.Grant, ["text"] = t.Prompt };
                    _ = Start(mm, t);
                }
            }
        }

        private static async Task Start(Dictionary<string, object> m, AgentTask existing)
        {
            var provider = Arg.GetString(m, "provider") ?? "anthropic";
            var c = Arg.GetString(m, "conversation") is string id ? _store.Load(id) : null;
            var ctxd = m.TryGetValue("context", out var cx) ? cx as Dictionary<string, object> ?? new Dictionary<string, object>() : new Dictionary<string, object>();
            c = c ?? _store.Create(provider, Arg.GetString(m, "model"), Arg.GetString(m, "mode"), Arg.GetString(ctxd, "doc"));
            if (Arg.GetString(m, "mode") is string mode) c.Mode = mode;
            if (c.Provider != provider) { c.Provider = provider; c.Model = Arg.GetString(m, "model"); }
            m["conversation"] = c.Id;
            var task = existing ?? NewTask(m);
            task.Conversation = c.Id; task.State = "running"; _tasks.Save(task);
            try
            {
                if (!_policy.AllowedModes.Contains(c.Mode)) throw new InvalidOperationException("mode " + c.Mode + " is not allowed by policy");
                if (provider == "anthropic" && !_policy.AnthropicEnabled || provider == "openai" && !_policy.OpenAiEnabled) throw new InvalidOperationException(provider + " is disabled by policy");
                if (provider == "anthropic" && c.Model != null && !_policy.AnthropicModels.Contains(c.Model)) throw new InvalidOperationException("model " + c.Model + " is not allowed by policy");
                if (_policy.MonthlySpendLimitUsd > 0 && provider == "anthropic" && _store.SpentThisMonth() >= _policy.MonthlySpendLimitUsd) throw new InvalidOperationException("monthly spend limit reached");
                if (c.Document != null && Arg.GetString(ctxd, "doc") is string doc && doc != c.Document) throw new InvalidOperationException("this conversation belongs to another document; start a new one");
                var grant = m.TryGetValue("grant", out var g) && g is Dictionary<string, object> gd ? Permissions.From(gd) : new Permissions();
                var perms = new Permissions { Edit = _policy.Defaults.Edit && grant.Edit, Delete = _policy.Defaults.Delete && grant.Delete, Sync = _policy.Defaults.Sync && grant.Sync, Publish = _policy.Defaults.Publish && grant.Publish };
                var ctx = ContextManifest.From(ctxd, perms, c.Mode); ctx.DocumentId = c.Document ?? ctx.DocumentId;
                if (c.Title == "New conversation") c.Title = task.Title;
                Emit(E("conversation", ("summary", c.Summary()), ("manifest", ctx.Text()), ("task", task.Id)));
                Ev.TaskChanged(task);
                var cts = new CancellationTokenSource(); Running[c.Id] = cts;
                var turn = new ToolHost.Turn { Conversation = c, Context = ctx, Task = task, Events = Ev, Memory = _memory, Tasks = _tasks };
                var (text, _) = Flows.Expand(Arg.GetString(m, "text") ?? "");
                IProvider p = provider == "openai" ? _codex : (IProvider)_anthropic;
                await p.Send(turn, text, _tools, cts.Token).ConfigureAwait(false);
                task.State = "done"; task.Finished = DateTime.UtcNow;
                foreach (var s in task.Steps.Where(s => (s.TryGetValue("status", out var q) ? q as string : null) == "running")) s["status"] = "done";
                task.Report = c.Messages.LastOrDefault()?["text"] as string;
            }
            catch (OperationCanceledException) { if (task.State == "running") task.State = "paused"; Ev.Error(c.Id, "stopped"); }
            catch (Exception ex) { task.State = "failed"; task.Phase = ex.Message; Ev.Error(c.Id, ex.Message); }
            finally
            {
                Running.TryRemove(c.Id, out _); _store.Save(c); _tasks.Save(task); Ev.TaskChanged(task);
                var sp = Spend(c.Id); if (sp["warning"] != null) Emit(sp);
            }
        }

        private sealed class Events : IEvents
        {
            public void Text(string c, string t) => Emit(E("text", ("conversation", c), ("text", t)));
            public void Status(string c, string t) => Emit(E("status", ("conversation", c), ("text", t)));
            public void Tool(string c, string cmd, string res, bool denied) => Emit(E("tool", ("conversation", c), ("command", cmd), ("result", res), ("denied", denied)));
            public void Image(string c, string file) => Emit(E("image", ("conversation", c), ("file", file)));
            public void Receipt(string c, Dictionary<string, object> r) => Emit(E("receipt", ("conversation", c), ("receipt", r)));
            public void TaskChanged(AgentTask t) => Emit(E("task", ("task", t.ToDict())));
            public void Memory(string c, List<MemoryStore.Rule> rules) => Emit(E("memory", ("conversation", c), ("rules", rules.Select(r => (object)r.ToDict()).ToList())));
            public void Done(string c, Dictionary<string, object> u) => Emit(E("done", ("conversation", c), ("usage", u)));
            public void Error(string c, string msg) => Emit(E("error", ("conversation", c), ("message", msg)));
            public async Task<bool> Confirm(string c, string command, string preview, CancellationToken ct)
            {
                var id = Guid.NewGuid().ToString("N").Substring(0, 8);
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Confirms[id] = tcs;
                Emit(E("confirm", ("conversation", c), ("id", id), ("command", command), ("preview", preview)));
                using (ct.Register(() => tcs.TrySetCanceled())) return await tcs.Task.ConfigureAwait(false);
            }
        }
    }
}
