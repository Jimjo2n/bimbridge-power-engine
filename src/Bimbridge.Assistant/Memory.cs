// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Bimbridge.Engine.Volta;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// 2.1 memory: criteria the assistant applies by itself, per project and for the whole company. Each rule can be switched
    /// off; rules the AI proposes arrive switched off until the person enables them (it never teaches itself silently).
    /// </summary>
    public sealed class MemoryStore
    {
        public sealed class Rule
        {
            public string Id, Text, Scope = "project", Source = "person";
            public bool Enabled = true;
            public DateTime Created = DateTime.UtcNow;
            public Dictionary<string, object> ToDict() => new Dictionary<string, object> { ["id"] = Id, ["text"] = Text, ["scope"] = Scope, ["source"] = Source, ["enabled"] = Enabled, ["created"] = Created.ToString("o") };
            public static Rule From(Dictionary<string, object> d) => new Rule
            {
                Id = Arg.GetString(d, "id"), Text = Arg.GetString(d, "text"), Scope = Arg.GetString(d, "scope") ?? "project", Source = Arg.GetString(d, "source") ?? "person",
                Enabled = Arg.GetBool(d, "enabled") ?? true, Created = DateTime.TryParse(Arg.GetString(d, "created"), out var t) ? t.ToUniversalTime() : DateTime.UtcNow,
            };
        }

        private readonly string _dir;
        public MemoryStore(string dir = null) { _dir = dir ?? Path.Combine(VoltaPaths.Root, "assistant", "memory"); Directory.CreateDirectory(_dir); }

        public static string Key(string project) => Regex.Replace(string.IsNullOrWhiteSpace(project) ? "_none" : project.Trim(), @"[^\w\-\. ]+", "_");
        private string File_(string scope, string project) => Path.Combine(_dir, scope == "company" ? "_company.json" : Key(project) + ".json");

        public List<Rule> Load(string scope, string project)
        {
            var f = File_(scope, project);
            if (!File.Exists(f)) return new List<Rule>();
            var d = Json.ParseObject(File.ReadAllText(f));
            return d.TryGetValue("rules", out var r) && r is IEnumerable<object> l ? l.OfType<Dictionary<string, object>>().Select(Rule.From).ToList() : new List<Rule>();
        }

        private void Save(string scope, string project, List<Rule> rules)
        {
            var f = File_(scope, project);
            File.WriteAllText(f + ".tmp", Json.Write(new Dictionary<string, object> { ["rules"] = rules.Select(x => (object)x.ToDict()).ToList() }));
            File.Copy(f + ".tmp", f, true); File.Delete(f + ".tmp");
        }

        public List<Rule> All(string project) => Load("company", null).Concat(Load("project", project)).ToList();

        public Rule Add(string project, string text, string scope = "project", string source = "person", bool enabled = true)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("empty rule");
            var rules = Load(scope, project);
            var r = new Rule { Id = Guid.NewGuid().ToString("N").Substring(0, 8), Text = text.Trim(), Scope = scope, Source = source, Enabled = enabled };
            rules.Add(r); Save(scope, project, rules);
            return r;
        }

        public bool Update(string project, string id, bool? enabled, string text, bool delete)
        {
            foreach (var scope in new[] { "project", "company" })
            {
                var rules = Load(scope, project);
                var r = rules.FirstOrDefault(x => x.Id == id); if (r == null) continue;
                if (delete) rules.Remove(r); else { if (enabled.HasValue) r.Enabled = enabled.Value; if (!string.IsNullOrWhiteSpace(text)) r.Text = text.Trim(); }
                Save(scope, project, rules); return true;
            }
            return false;
        }

        /// <summary>Rules imported from a stored standards profile: one rule per flattened key (e.g. graphics.electrical = #FF0000).</summary>
        public int ImportStandards(string project, string profile)
        {
            var p = Standards.Store.Default().Load(profile) ?? throw new ArgumentException("standards profile not found: " + profile);
            var n = 0;
            foreach (var kv in Standards.Flatten(p)) { Add(project, "Standard " + profile + ": " + kv.Key + " = " + kv.Value, "project", "standards"); n++; }
            return n;
        }

        public string PromptBlock(string project)
        {
            var on = All(project).Where(r => r.Enabled).ToList();
            if (on.Count == 0) return "";
            return "Criteria to apply (company and project memory; cite the rule id when you rely on one):\n" + string.Join("\n", on.Select(r => "- [" + r.Id + "] " + r.Text));
        }
    }
}
