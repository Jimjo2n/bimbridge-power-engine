// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// ChatGPT/Codex through the official Codex app-server (JSON-RPC over stdio, JSONL). The person signs in with their own ChatGPT
    /// account (account/login/start type=chatgpt opens the browser); we never see the password or token. Codex threads are its own
    /// (thread/start, thread/resume, thread/fork, thread/list) and BIMBRIDGE is offered to it as an MCP server (the bridge exe).
    /// Every command/file approval Codex asks for is declined: Revit changes go only through the bimbridge MCP tools and their own gate.
    /// </summary>
    public sealed class CodexProvider : IProvider, IDisposable
    {
        private readonly Policy _policy;
        private Process _p;
        private long _next;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<Dictionary<string, object>>> _pending = new ConcurrentDictionary<long, TaskCompletionSource<Dictionary<string, object>>>();
        private Action<Dictionary<string, object>> _onNotify;
        private readonly SemaphoreSlim _write = new SemaphoreSlim(1, 1);
        public CodexProvider(Policy p) { _policy = p; }
        public string Name => "openai";

        public async Task Start(CancellationToken ct)
        {
            if (_p != null && !_p.HasExited) return;
            var psi = new ProcessStartInfo(_policy.CodexCommand, "app-server") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            _p = Process.Start(psi) ?? throw new InvalidOperationException("could not start codex app-server (is Codex installed?)");
            _ = Task.Run(ReadLoop);
            _ = Task.Run(async () => { while (await _p.StandardError.ReadLineAsync().ConfigureAwait(false) != null) { } });
            await Call("initialize", new Dictionary<string, object> { ["clientInfo"] = new Dictionary<string, object> { ["name"] = "bimbridge_volta", ["title"] = "BIMBRIDGE Volta", ["version"] = typeof(CodexProvider).Assembly.GetName().Version?.ToString() ?? "2.0.0" } }, ct).ConfigureAwait(false);
            await Notify("initialized", new Dictionary<string, object>()).ConfigureAwait(false);
        }

        private async Task ReadLoop()
        {
            string line;
            while ((line = await _p.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                Dictionary<string, object> m; try { m = Json.ParseObject(line); } catch { continue; }
                var hasId = m.TryGetValue("id", out var idv) && idv != null;
                if (hasId && !m.ContainsKey("method") && _pending.TryRemove(Convert.ToInt64(idv), out var tcs))
                {
                    if (m.TryGetValue("error", out var err) && err != null) tcs.TrySetException(new InvalidOperationException("codex: " + Json.Write(err)));
                    else tcs.TrySetResult(m.TryGetValue("result", out var r) ? r as Dictionary<string, object> ?? new Dictionary<string, object>() : new Dictionary<string, object>());
                }
                else if (hasId && m.ContainsKey("method"))   // server → client request (approvals)
                {
                    var method = m["method"] as string ?? "";
                    var decision = method.Contains("requestApproval") ? "decline" : null;
                    await Send(new Dictionary<string, object> { ["id"] = idv, ["result"] = decision != null ? new Dictionary<string, object> { ["decision"] = decision } : new Dictionary<string, object>() }).ConfigureAwait(false);
                    _onNotify?.Invoke(new Dictionary<string, object> { ["method"] = "bimbridge/approvalDeclined", ["params"] = new Dictionary<string, object> { ["request"] = method } });
                }
                else _onNotify?.Invoke(m);
            }
        }

        private async Task Send(Dictionary<string, object> msg)
        {
            await _write.WaitAsync().ConfigureAwait(false);
            try { await _p.StandardInput.WriteLineAsync(Json.Write(msg)).ConfigureAwait(false); await _p.StandardInput.FlushAsync().ConfigureAwait(false); }
            finally { _write.Release(); }
        }

        private Task Notify(string method, Dictionary<string, object> prm) => Send(new Dictionary<string, object> { ["method"] = method, ["params"] = prm });

        public async Task<Dictionary<string, object>> Call(string method, Dictionary<string, object> prm, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _next);
            var tcs = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            using (ct.Register(() => tcs.TrySetCanceled()))
            {
                await Send(new Dictionary<string, object> { ["id"] = id, ["method"] = method, ["params"] = prm }).ConfigureAwait(false);
                return await tcs.Task.ConfigureAwait(false);
            }
        }

        public async Task<Dictionary<string, object>> Account(CancellationToken ct) { await Start(ct).ConfigureAwait(false); return await Call("account/read", new Dictionary<string, object>(), ct).ConfigureAwait(false); }

        /// <summary>Starts ChatGPT sign-in; the result carries the URL the panel opens in the browser.</summary>
        public async Task<Dictionary<string, object>> Login(CancellationToken ct) { await Start(ct).ConfigureAwait(false); return await Call("account/login/start", new Dictionary<string, object> { ["type"] = "chatgpt" }, ct).ConfigureAwait(false); }

        public async Task<Dictionary<string, object>> Threads(CancellationToken ct) { await Start(ct).ConfigureAwait(false); return await Call("thread/list", new Dictionary<string, object>(), ct).ConfigureAwait(false); }

        public async Task<string> Fork(string threadId, CancellationToken ct)
        {
            await Start(ct).ConfigureAwait(false);
            var r = await Call("thread/fork", new Dictionary<string, object> { ["threadId"] = threadId }, ct).ConfigureAwait(false);
            return ThreadId(r);
        }

        private static string ThreadId(Dictionary<string, object> r) => r.TryGetValue("thread", out var t) && t is Dictionary<string, object> td ? Arg.GetString(td, "id") : Arg.GetString(r, "threadId");

        public async Task Send(ToolHost.Turn turn, string userText, ToolHost tools, CancellationToken ct)
        {
            var c = turn.Conversation; var ctx = turn.Context; var ev = turn.Events;
            await Start(ct).ConfigureAwait(false);
            var seed = "";
            if (c.ProviderThreadId == null)
            {
                var prm = new Dictionary<string, object> { ["developerInstructions"] = Prompt.System, ["approvalPolicy"] = "on-request", ["sandbox"] = "read-only" };
                if (c.Model != null) prm["model"] = c.Model;
                c.ProviderThreadId = ThreadId(await Call("thread/start", prm, ct).ConfigureAwait(false));
                // Switched from another provider: carry the conversation so far.
                if (c.Messages.Count > 0)
                    seed = "Conversation so far (from another assistant):\n" + string.Join("\n", c.Messages.Select(m => (m["role"] as string == "user" ? "Person: " : "Assistant: ") + (m.TryGetValue("text", out var tx) ? tx : ""))) + "\n\n";
            }
            else await Call("thread/resume", new Dictionary<string, object> { ["threadId"] = c.ProviderThreadId }, ct).ConfigureAwait(false);

            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var text = new System.Text.StringBuilder();
            _onNotify = m =>
            {
                var method = m.TryGetValue("method", out var mm) ? mm as string : null;
                var p = m.TryGetValue("params", out var pp) ? pp as Dictionary<string, object> : null;
                switch (method)
                {
                    case "item/agentMessage/delta": var d = Arg.GetString(p, "delta"); if (d != null) { text.Append(d); ev.Text(c.Id, d); } break;
                    case "turn/started": ev.Status(c.Id, "Working"); break;
                    case "item/completed":
                        if (p?.TryGetValue("item", out var it) == true && it is Dictionary<string, object> item && (Arg.GetString(item, "type") ?? "").Contains("mcpToolCall"))
                            ev.Tool(c.Id, Arg.GetString(item, "tool") + " " + Json.Write(item.TryGetValue("arguments", out var a) ? a : null), Json.Write(item.TryGetValue("result", out var r) ? r : null), false);
                        break;
                    case "bimbridge/approvalDeclined": ev.Tool(c.Id, "codex approval", "declined: Revit changes go through the BIMBRIDGE tools only", true); break;
                    case "turn/completed": done.TrySetResult(true); break;
                    case "error": ev.Error(c.Id, Json.Write(p)); break;
                }
            };
            var started = await Call("turn/start", new Dictionary<string, object>
            {
                ["threadId"] = c.ProviderThreadId,
                ["input"] = new List<object> { new Dictionary<string, object> { ["type"] = "text", ["text"] = seed + ctx.Text() + (turn.Memory.PromptBlock(turn.Project) is string mem && mem.Length > 0 ? "\n\n" + mem : "") + "\n\n" + userText } },
            }, ct).ConfigureAwait(false);
            using (ct.Register(() =>
            {
                var tid = started.TryGetValue("turn", out var t0) && t0 is Dictionary<string, object> td0 ? Arg.GetString(td0, "id") : null;
                _ = Call("turn/interrupt", new Dictionary<string, object> { ["threadId"] = c.ProviderThreadId, ["turnId"] = tid }, CancellationToken.None);
                done.TrySetCanceled();
            }))
                await done.Task.ConfigureAwait(false);
            if (turn.Task != null && turn.Task.Absorb(text.ToString())) { turn.Tasks.Save(turn.Task); ev.TaskChanged(turn.Task); }
            c.Messages.Add(new Dictionary<string, object> { ["role"] = "user", ["text"] = userText, ["at"] = DateTime.UtcNow.ToString("o") });
            c.Messages.Add(new Dictionary<string, object> { ["role"] = "assistant", ["text"] = text.ToString(), ["at"] = DateTime.UtcNow.ToString("o") });
            ev.Done(c.Id, new Dictionary<string, object> { ["thread"] = c.ProviderThreadId, ["billing"] = "ChatGPT plan of the signed-in person" });
        }

        public void Dispose() { try { if (_p != null && !_p.HasExited) _p.Kill(); } catch { } }
    }
}
