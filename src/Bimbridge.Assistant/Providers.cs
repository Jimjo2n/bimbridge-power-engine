// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Models.Messages;

namespace Bimbridge.Assistant
{
    /// <summary>Events the panel renders progressively: text, tool step, choice buttons, done, error.</summary>
    public interface IEvents
    {
        void Text(string conversation, string text);
        void Tool(string conversation, string command, string result, bool denied);
        void Done(string conversation, Dictionary<string, object> usage);
        void Error(string conversation, string message);
    }

    public interface IProvider
    {
        string Name { get; }
        Task Send(Conversation c, string userText, ContextManifest ctx, BimTools tools, IEvents ev, CancellationToken ct);
    }

    internal static class Prompt
    {
        public const string System =
            "You are the BIMBRIDGE Volta assistant inside Autodesk Revit. You work on the person's open model through the bimbridge tool. " +
            "Read before you change anything; preview first (no apply=true) and show what would change; apply only when the mode is execute or automate " +
            "and the person asked for it. Never touch a document other than the one in the context. After a change, report the receipt state " +
            "(committed, rolled_back, unknown) exactly as the tool returned it; never claim success the receipt does not show. " +
            "When the person must pick between options, end your reply with lines of the form [choice] option text, one per option.";
    }

    /// <summary>
    /// Claude through the Anthropic Messages API with a company-managed key (subscription OAuth is not allowed in third-party apps).
    /// Manual tool loop so every tool call passes the permission gate and is recorded as a step in the panel.
    /// </summary>
    public sealed class AnthropicProvider : IProvider
    {
        private readonly Policy _policy;
        public AnthropicProvider(Policy p) { _policy = p; }
        public string Name => "anthropic";

        public async Task Send(Conversation c, string userText, ContextManifest ctx, BimTools tools, IEvents ev, CancellationToken ct)
        {
            var key = _policy.AnthropicKey() ?? throw new InvalidOperationException("Claude is not configured on this PC: IT must set the company API key (see Diagnostics).");
            var client = new AnthropicClient { ApiKey = key };
            var tool = new Tool
            {
                Name = BimTools.ToolName, Description = BimTools.ToolDescription,
                InputSchema = new()
                {
                    Properties = new Dictionary<string, JsonElement> { ["commands"] = JsonSerializer.SerializeToElement(new { type = "string", description = "One verb per line" }) },
                    Required = ["commands"],
                },
            };
            var messages = new List<MessageParam>();
            foreach (var m in c.Messages)
            {
                var text = m.TryGetValue("text", out var t) ? t as string : null; if (string.IsNullOrEmpty(text)) continue;
                if ((m["role"] as string) == "user") messages.Add(new UserMessageParam { Content = text }); else messages.Add(new AssistantMessageParam { Content = text });
            }
            messages.Add(new UserMessageParam { Content = ctx.Text() + "\n\n" + userText });
            var model = c.Model ?? _policy.AnthropicModels.FirstOrDefault() ?? "claude-opus-5-5";
            var finalText = new List<string>();
            for (var step = 0; step < 24; step++)
            {
                ct.ThrowIfCancellationRequested();
                if (_policy.PerConversationLimitUsd > 0 && c.SpentUsd >= _policy.PerConversationLimitUsd) { ev.Error(c.Id, "conversation spend limit reached"); break; }
                var resp = await client.Messages.Create(new MessageCreateParams
                {
                    Model = model, MaxTokens = 16000, System = Prompt.System, Messages = messages, Tools = [tool],
                }, ct).ConfigureAwait(false);
                c.TokensIn += resp.Usage.InputTokens; c.TokensOut += resp.Usage.OutputTokens; c.SpentUsd += _policy.Cost(model, resp.Usage.InputTokens, resp.Usage.OutputTokens);
                if (resp.StopReason == StopReason.Refusal) { ev.Error(c.Id, "the model declined this request"); break; }
                var assistant = new List<ContentBlockParam>(); var results = new List<ContentBlockParam>();
                foreach (var block in resp.Content)
                {
                    if (block.TryPickText(out TextBlock tb)) { ev.Text(c.Id, tb.Text); finalText.Add(tb.Text); assistant.Add(new TextBlockParam { Text = tb.Text }); }
                    else if (block.TryPickToolUse(out ToolUseBlock tu))
                    {
                        assistant.Add(new ContentBlockParam(block.Json));
                        var cmd = tu.Input.TryGetValue("commands", out var je) && je.ValueKind == JsonValueKind.String ? je.GetString() : "";
                        var (res, denied) = await tools.Run(cmd, c.Mode, ctx.Permissions, ctx.DocumentId, ct).ConfigureAwait(false);
                        ev.Tool(c.Id, cmd, res, denied);
                        c.Receipts.Add(new Dictionary<string, object> { ["at"] = DateTime.UtcNow.ToString("o"), ["command"] = cmd, ["denied"] = denied, ["result"] = res.Length > 4000 ? res.Substring(0, 4000) : res });
                        results.Add(new ToolResultBlockParam { ToolUseID = tu.ID, Content = res });
                    }
                    else assistant.Add(new ContentBlockParam(block.Json));
                }
                messages.Add(new AssistantMessageParam { Content = assistant });
                if (resp.StopReason != StopReason.ToolUse || results.Count == 0) break;
                messages.Add(new UserMessageParam { Content = results });
            }
            c.Messages.Add(new Dictionary<string, object> { ["role"] = "user", ["text"] = userText, ["at"] = DateTime.UtcNow.ToString("o") });
            c.Messages.Add(new Dictionary<string, object> { ["role"] = "assistant", ["text"] = string.Join("\n", finalText), ["at"] = DateTime.UtcNow.ToString("o") });
            ev.Done(c.Id, new Dictionary<string, object> { ["tokens_in"] = c.TokensIn, ["tokens_out"] = c.TokensOut, ["spent_usd"] = Math.Round(c.SpentUsd, 4) });
        }
    }
}
