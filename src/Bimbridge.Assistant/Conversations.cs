// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Bimbridge.Engine.Volta;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>Conversations per user, provider and model (scope §18.2). Claude history is kept here; Codex keeps its own thread and we store its id.</summary>
    public sealed class Conversation
    {
        public string Id, Provider, Model, Title, Mode = Modes.Consult, ProviderThreadId, Document;
        public DateTime Created = DateTime.UtcNow, Updated = DateTime.UtcNow;
        public double SpentUsd;
        public long TokensIn, TokensOut;
        public List<Dictionary<string, object>> Messages = new List<Dictionary<string, object>>();   // {role, text, at}
        public List<Dictionary<string, object>> Receipts = new List<Dictionary<string, object>>();

        public Dictionary<string, object> Summary() => new Dictionary<string, object>
        {
            ["id"] = Id, ["provider"] = Provider, ["model"] = Model, ["title"] = Title, ["mode"] = Mode, ["document"] = Document,
            ["updated"] = Updated.ToString("o"), ["spent_usd"] = Math.Round(SpentUsd, 4), ["messages"] = (long)Messages.Count,
        };
    }

    public sealed class ConversationStore
    {
        private readonly string _dir;
        public ConversationStore(string dir = null) { _dir = dir ?? Path.Combine(VoltaPaths.Root, "assistant", "conversations", Environment.UserName); Directory.CreateDirectory(_dir); }

        public Conversation Create(string provider, string model, string mode, string document)
            => Save(new Conversation { Id = DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6), Provider = provider, Model = model, Mode = mode ?? Modes.Consult, Document = document, Title = "New conversation" });

        public Conversation Save(Conversation c)
        {
            c.Updated = DateTime.UtcNow;
            var d = new Dictionary<string, object>(c.Summary())
            {
                ["provider_thread"] = c.ProviderThreadId, ["created"] = c.Created.ToString("o"), ["tokens_in"] = c.TokensIn, ["tokens_out"] = c.TokensOut,
                ["spent_usd"] = c.SpentUsd, ["history"] = c.Messages.Cast<object>().ToList(), ["receipts"] = c.Receipts.Cast<object>().ToList(),
            };
            var f = Path.Combine(_dir, c.Id + ".json"); File.WriteAllText(f + ".tmp", Json.Write(d)); File.Copy(f + ".tmp", f, true); File.Delete(f + ".tmp");
            return c;
        }

        public Conversation Load(string id)
        {
            var f = Path.Combine(_dir, Path.GetFileName(id) + ".json"); if (!File.Exists(f)) return null;
            var d = Json.ParseObject(File.ReadAllText(f));
            var c = new Conversation
            {
                Id = Arg.GetString(d, "id"), Provider = Arg.GetString(d, "provider"), Model = Arg.GetString(d, "model"), Title = Arg.GetString(d, "title"), Mode = Arg.GetString(d, "mode") ?? Modes.Consult,
                Document = Arg.GetString(d, "document"), ProviderThreadId = Arg.GetString(d, "provider_thread"), SpentUsd = d.TryGetValue("spent_usd", out var s) ? Convert.ToDouble(s) : 0,
                TokensIn = Arg.GetLong(d, "tokens_in") ?? 0, TokensOut = Arg.GetLong(d, "tokens_out") ?? 0,
            };
            if (d.TryGetValue("history", out var h) && h is IEnumerable<object> hl) c.Messages = hl.OfType<Dictionary<string, object>>().ToList();
            if (d.TryGetValue("receipts", out var r) && r is IEnumerable<object> rl) c.Receipts = rl.OfType<Dictionary<string, object>>().ToList();
            return c;
        }

        public List<object> List(string provider = null) => Directory.GetFiles(_dir, "*.json").Select(f => Load(Path.GetFileNameWithoutExtension(f))).Where(c => c != null && (provider == null || c.Provider == provider))
            .OrderByDescending(c => c.Updated).Select(c => (object)c.Summary()).ToList();

        public double SpentThisMonth() { var now = DateTime.UtcNow; return Directory.GetFiles(_dir, "*.json").Select(f => Load(Path.GetFileNameWithoutExtension(f))).Where(c => c != null && c.Updated.Year == now.Year && c.Updated.Month == now.Month).Sum(c => c.SpentUsd); }
    }

    /// <summary>What the AI is told about the session (scope §18.3): document, view, selection, mode and permissions. Shown to the person too.</summary>
    public sealed class ContextManifest
    {
        public string Document, DocumentId, View, Mode; public List<string> Selection = new List<string>(); public Permissions Permissions;
        public static ContextManifest From(IDictionary<string, object> d, Permissions p, string mode) => new ContextManifest
        {
            Document = Arg.GetString(d, "document"), DocumentId = Arg.GetString(d, "doc"), View = Arg.GetString(d, "view"), Selection = Arg.GetStringList(d, "selection"), Permissions = p, Mode = mode,
        };
        public string Text() =>
            "Context (from Revit, not from the person):\n- document: " + (Document ?? "?") + (DocumentId != null ? " (doc=" + DocumentId + ")" : "") + "\n- active view: " + (View ?? "?") +
            "\n- selection: " + (Selection.Count == 0 ? "none" : Selection.Count + " elements (" + string.Join(",", Selection.Take(20)) + (Selection.Count > 20 ? ",…" : "") + ")") +
            "\n- mode: " + Mode + "\n- permissions: edit=" + Permissions.Edit + " delete=" + Permissions.Delete + " sync=" + Permissions.Sync + " publish=" + Permissions.Publish;
    }
}
