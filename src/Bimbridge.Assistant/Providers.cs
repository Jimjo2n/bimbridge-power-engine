// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Models.Messages;

namespace Bimbridge.Assistant
{
    /// <summary>Events the panel renders progressively.</summary>
    public interface IEvents
    {
        void Text(string conversation, string text);
        void Status(string conversation, string text);
        void Tool(string conversation, string command, string result, bool denied);
        void Image(string conversation, string file);
        void Receipt(string conversation, Dictionary<string, object> receipt);
        Task<bool> Confirm(string conversation, string command, string preview, CancellationToken ct);
        void TaskChanged(AgentTask task);
        void Memory(string conversation, List<MemoryStore.Rule> rules);
        void Done(string conversation, Dictionary<string, object> usage);
        void Error(string conversation, string message);
    }

    public interface IProvider
    {
        string Name { get; }
        Task Send(ToolHost.Turn turn, string userText, ToolHost tools, CancellationToken ct);
    }

    internal static class Prompt
    {
        public const string System =
            "You are the BIMBRIDGE Volta assistant inside Autodesk Revit, a BIM colleague working on the person's open model.\n" +
            "- Use model_index before reading Revit piece by piece; use look to see a view when the question is visual; use show to point at elements.\n" +
            "- Read before you change anything. Preview first (no apply=true). Apply only in execute or automate mode, when the person asked for it.\n" +
            "- Never touch a document other than the one in the context.\n" +
            "- Report receipts exactly as the tool returned them (committed, rolled_back, unknown). Never claim a change the receipt does not show.\n" +
            "- For multi-step work, keep the plan visible with the step tool ('[step] …', '[step done] …') and record problems as '[finding] sheet | view | ids | issue | fix | severity'.\n" +
            "- Apply the criteria from memory and cite their ids. When the person states a lasting rule, propose it with remember.\n" +
            "- Lead with the answer in one sentence; details after. Element ids as plain numbers so the panel can link them.\n" +
            "- When the person must pick, end with one line per option: [choice] option text.";
    }

    /// <summary>
    /// Claude through the Anthropic Messages API with a company-managed key. Manual tool loop so every call passes the gate,
    /// shows as a step and can carry an image (look) back to the model.
    /// </summary>
    public sealed class AnthropicProvider : IProvider
    {
        private readonly Policy _policy;
        public AnthropicProvider(Policy p) { _policy = p; }
        public string Name => "anthropic";

        private static List<ContentBlockParam> UserContent(string text, IEnumerable<string> attachments)
        {
            var list = new List<ContentBlockParam>();
            foreach (var f in attachments ?? Enumerable.Empty<string>())
            {
                if (!File.Exists(f)) continue;
                var ext = Path.GetExtension(f).ToLowerInvariant();
                var b64 = Convert.ToBase64String(File.ReadAllBytes(f));
                if (ext == ".pdf") list.Add(new DocumentBlockParam { Source = new Base64PdfSource { Data = b64 } });
                else if (ext == ".png" || ext == ".jpg" || ext == ".jpeg") list.Add(new ImageBlockParam { Source = new Base64ImageSource { Data = b64, MediaType = ext == ".png" ? MediaType.ImagePng : MediaType.ImageJpeg } });
                else text += "\n(attached file on disk: " + f + ")";
            }
            list.Add(new TextBlockParam { Text = text });
            return list;
        }

        public async Task Send(ToolHost.Turn t, string userText, ToolHost tools, CancellationToken ct)
        {
            var c = t.Conversation; var ev = t.Events;
            var key = _policy.AnthropicKey() ?? throw new InvalidOperationException("Claude is not configured on this PC: IT must set the company API key (Settings › Diagnostics).");
            var client = new AnthropicClient { ApiKey = key };
            var toolDefs = ToolHost.Tools.Select(d => (ToolUnion)new Tool
            {
                Name = d.name, Description = d.description,
                InputSchema = new()
                {
                    Properties = new Dictionary<string, JsonElement> { [d.arg] = JsonSerializer.SerializeToElement(new { type = "string", description = d.argDescription }) },
                    Required = [d.arg],
                },
            }).ToList();
            var messages = new List<MessageParam>();
            foreach (var m in c.Messages)
            {
                var text = m.TryGetValue("text", out var tx) ? tx as string : null; if (string.IsNullOrEmpty(text)) continue;
                if ((m["role"] as string) == "user") messages.Add(new UserMessageParam { Content = text }); else messages.Add(new AssistantMessageParam { Content = text });
            }
            var memory = t.Memory.PromptBlock(t.Project);
            messages.Add(new UserMessageParam { Content = UserContent(t.Context.Text() + (memory.Length > 0 ? "\n\n" + memory : "") + "\n\n" + userText, t.Context.Attachments) });
            var model = c.Model ?? _policy.AnthropicModels.FirstOrDefault() ?? "claude-opus-5-5";
            var finalText = new List<string>();
            for (var step = 0; step < 60; step++)
            {
                ct.ThrowIfCancellationRequested();
                if (_policy.PerConversationLimitUsd > 0 && c.SpentUsd >= _policy.PerConversationLimitUsd) { ev.Error(c.Id, "conversation spend limit reached ($" + _policy.PerConversationLimitUsd + ")"); break; }
                ev.Status(c.Id, step == 0 ? "Thinking" : "Working");
                var resp = await client.Messages.Create(new MessageCreateParams { Model = model, MaxTokens = 16000, System = Prompt.System, Messages = messages, Tools = toolDefs }, ct).ConfigureAwait(false);
                c.TokensIn += resp.Usage.InputTokens; c.TokensOut += resp.Usage.OutputTokens; c.SpentUsd += _policy.Cost(model, resp.Usage.InputTokens, resp.Usage.OutputTokens);
                if (resp.StopReason == StopReason.Refusal) { ev.Error(c.Id, "the model declined this request"); break; }
                var assistant = new List<ContentBlockParam>(); var results = new List<ContentBlockParam>();
                foreach (var block in resp.Content)
                {
                    if (block.TryPickText(out TextBlock tb))
                    {
                        ev.Text(c.Id, tb.Text); finalText.Add(tb.Text); assistant.Add(new TextBlockParam { Text = tb.Text });
                        if (t.Task != null && t.Task.Absorb(tb.Text)) { t.Tasks.Save(t.Task); ev.TaskChanged(t.Task); }
                    }
                    else if (block.TryPickToolUse(out ToolUseBlock tu))
                    {
                        assistant.Add(new ContentBlockParam(block.Json));
                        var def = ToolHost.Tools.FirstOrDefault(d => d.name == tu.Name);
                        var arg = def.arg != null && tu.Input.TryGetValue(def.arg, out var je) && je.ValueKind == JsonValueKind.String ? je.GetString() : "";
                        string res; string image = null;
                        try { (res, image, _) = await tools.Run(t, tu.Name, arg, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { res = "error: " + ex.Message; }
                        if (tu.Name != "bimbridge" && tu.Name != "step") ev.Tool(c.Id, tu.Name + " " + arg, res, false);
                        if (image != null && File.Exists(image))
                            results.Add(new ToolResultBlockParam
                            {
                                ToolUseID = tu.ID,
                                Content = new List<Block> { new TextBlockParam { Text = res }, new ImageBlockParam { Source = new Base64ImageSource { Data = Convert.ToBase64String(File.ReadAllBytes(image)), MediaType = MediaType.ImagePng } } },
                            });
                        else results.Add(new ToolResultBlockParam { ToolUseID = tu.ID, Content = res });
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
