// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// Separate process (scope §17.4): Revit never waits on a model. The Studio panel starts it and talks JSONL over stdio.
    /// In:  {"cmd":"send","conversation":id|null,"provider":"anthropic|openai","model":…,"mode":…,"text":…,"context":{document,doc,view,selection},"grant":{edit,delete,sync,publish}}
    ///      {"cmd":"cancel","conversation":id} {"cmd":"list","provider":…} {"cmd":"open","conversation":id} {"cmd":"fork","conversation":id}
    ///      {"cmd":"login","provider":"openai"} {"cmd":"account","provider":"openai"} {"cmd":"diagnose"}
    /// Out: {"ev":"text|tool|done|error|list|conversation|login|account|diagnose", …}
    /// </summary>
    public static class Program
    {
        private static readonly object OutLock = new object();
        private static readonly ConcurrentDictionary<string, CancellationTokenSource> Running = new ConcurrentDictionary<string, CancellationTokenSource>();

        public static void Emit(Dictionary<string, object> e) { lock (OutLock) { Console.Out.WriteLine(Json.Write(e)); Console.Out.Flush(); } }

        public static async Task<int> Main(string[] args)
        {
            var policy = Policy.Load();
            if (args.Contains("--diagnose")) { Console.WriteLine(Json.Write(policy.Describe())); return 0; }
            var store = new ConversationStore();
            var tools = new BimTools();
            var anthropic = new AnthropicProvider(policy);
            using var codex = new CodexProvider(policy);
            var ev = new Events();
            string line;
            while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                Dictionary<string, object> m; try { m = Json.ParseObject(line); } catch { continue; }
                var cmd = Arg.GetString(m, "cmd");
                try
                {
                    switch (cmd)
                    {
                        case "diagnose": Emit(new Dictionary<string, object> { ["ev"] = "diagnose", ["policy"] = policy.Describe(), ["spent_month_usd"] = Math.Round(store.SpentThisMonth(), 2) }); break;
                        case "list": Emit(new Dictionary<string, object> { ["ev"] = "list", ["conversations"] = store.List(Arg.GetString(m, "provider")) }); break;
                        case "open": { var c = store.Load(Arg.GetString(m, "conversation")); Emit(new Dictionary<string, object> { ["ev"] = "conversation", ["summary"] = c?.Summary(), ["history"] = c?.Messages.Cast<object>().ToList() }); break; }
                        case "cancel": if (Running.TryGetValue(Arg.GetString(m, "conversation") ?? "", out var cts)) cts.Cancel(); break;
                        case "login": Emit(new Dictionary<string, object> { ["ev"] = "login", ["result"] = await codex.Login(CancellationToken.None).ConfigureAwait(false) }); break;
                        case "account": Emit(new Dictionary<string, object> { ["ev"] = "account", ["result"] = await codex.Account(CancellationToken.None).ConfigureAwait(false) }); break;
                        case "fork":
                        {
                            var src = store.Load(Arg.GetString(m, "conversation")) ?? throw new ArgumentException("conversation not found");
                            var copy = store.Create(src.Provider, src.Model, src.Mode, src.Document);
                            copy.Messages = src.Messages.ToList(); copy.Title = src.Title + " (copy)";
                            if (src.Provider == "openai" && src.ProviderThreadId != null) copy.ProviderThreadId = await codex.Fork(src.ProviderThreadId, CancellationToken.None).ConfigureAwait(false);
                            store.Save(copy); Emit(new Dictionary<string, object> { ["ev"] = "conversation", ["summary"] = copy.Summary() });
                            break;
                        }
                        case "send": _ = SendAsync(m, policy, store, tools, anthropic, codex, ev); break;
                        default: Emit(new Dictionary<string, object> { ["ev"] = "error", ["message"] = "unknown cmd " + cmd }); break;
                    }
                }
                catch (Exception ex) { Emit(new Dictionary<string, object> { ["ev"] = "error", ["message"] = ex.Message }); }
            }
            return 0;
        }

        private static async Task SendAsync(Dictionary<string, object> m, Policy policy, ConversationStore store, BimTools tools, AnthropicProvider anthropic, CodexProvider codex, Events ev)
        {
            var provider = Arg.GetString(m, "provider") ?? "anthropic";
            var c = Arg.GetString(m, "conversation") is string id ? store.Load(id) : null;
            var ctxd = m.TryGetValue("context", out var cx) ? cx as Dictionary<string, object> ?? new Dictionary<string, object>() : new Dictionary<string, object>();
            c = c ?? store.Create(provider, Arg.GetString(m, "model"), Arg.GetString(m, "mode"), Arg.GetString(ctxd, "doc"));
            if (Arg.GetString(m, "mode") is string mode) c.Mode = mode;
            try
            {
                if (!policy.AllowedModes.Contains(c.Mode)) throw new InvalidOperationException("mode " + c.Mode + " is not allowed by policy");
                if (provider == "anthropic" && !policy.AnthropicEnabled || provider == "openai" && !policy.OpenAiEnabled) throw new InvalidOperationException(provider + " is disabled by policy");
                if (provider == "anthropic" && c.Model != null && !policy.AnthropicModels.Contains(c.Model)) throw new InvalidOperationException("model " + c.Model + " is not allowed by policy");
                if (policy.MonthlySpendLimitUsd > 0 && provider == "anthropic" && store.SpentThisMonth() >= policy.MonthlySpendLimitUsd) throw new InvalidOperationException("monthly spend limit reached");
                // The pinned document: a conversation never moves to another model (scope §18.5).
                if (c.Document != null && Arg.GetString(ctxd, "doc") is string doc && doc != c.Document) throw new InvalidOperationException("this conversation belongs to another document; start a new one");
                var grant = m.TryGetValue("grant", out var g) && g is Dictionary<string, object> gd ? Permissions.From(gd) : new Permissions();
                var perms = MergeGrant(policy.Defaults, grant);
                var ctx = ContextManifest.From(ctxd, perms, c.Mode); ctx.DocumentId = c.Document ?? ctx.DocumentId;
                if (c.Title == "New conversation") { var first = (Arg.GetString(m, "text") ?? "").Split('\n')[0].Trim(); c.Title = first.Length == 0 ? "Conversation" : first.Substring(0, Math.Min(60, first.Length)); }
                Emit(new Dictionary<string, object> { ["ev"] = "conversation", ["summary"] = c.Summary(), ["manifest"] = ctx.Text() });
                var cts = new CancellationTokenSource(); Running[c.Id] = cts;
                IProvider p = provider == "openai" ? codex : (IProvider)anthropic;
                await p.Send(c, Arg.GetString(m, "text") ?? "", ctx, tools, ev, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { ev.Error(c.Id, "cancelled by the person"); }
            catch (Exception ex) { ev.Error(c.Id, ex.Message); }
            finally { Running.TryRemove(c.Id, out _); store.Save(c); }
        }

        /// <summary>The person can grant per conversation only what the policy allows by default or marks as grantable (policy wins).</summary>
        private static Permissions MergeGrant(Permissions policy, Permissions grant) => new Permissions
        {
            Edit = policy.Edit && grant.Edit, Delete = policy.Delete && grant.Delete, Sync = policy.Sync && grant.Sync, Publish = policy.Publish && grant.Publish,
        };

        private sealed class Events : IEvents
        {
            public void Text(string c, string t) => Emit(new Dictionary<string, object> { ["ev"] = "text", ["conversation"] = c, ["text"] = t });
            public void Tool(string c, string cmd, string res, bool denied) => Emit(new Dictionary<string, object> { ["ev"] = "tool", ["conversation"] = c, ["command"] = cmd, ["result"] = res, ["denied"] = denied });
            public void Done(string c, Dictionary<string, object> u) => Emit(new Dictionary<string, object> { ["ev"] = "done", ["conversation"] = c, ["usage"] = u });
            public void Error(string c, string msg) => Emit(new Dictionary<string, object> { ["ev"] = "error", ["conversation"] = c, ["message"] = msg });
        }
    }
}
