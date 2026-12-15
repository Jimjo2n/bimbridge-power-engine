// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Bimbridge.Engine.Volta;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// Scope §19–20: corporate policy written by IT (%ProgramData%\Bimbridge\assistant-policy.json, read-only for users) with a
    /// per-user override file. Decides which providers and models are offered, the spend limits and the default permissions.
    /// The Anthropic key is company-managed: an environment variable or a DPAPI-protected file; never typed into chat, never logged.
    /// </summary>
    public sealed class Policy
    {
        public bool AnthropicEnabled = true, OpenAiEnabled = true;
        public List<string> AnthropicModels = new List<string> { "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5" };
        public string AnthropicKeyEnv = "BIMBRIDGE_ANTHROPIC_API_KEY";
        public string AnthropicKeyFile;                      // DPAPI (LocalMachine) protected bytes
        public string CodexCommand = "codex";
        public double MonthlySpendLimitUsd = 0;              // 0 = no limit
        public double PerConversationLimitUsd = 0;
        public Dictionary<string, double[]> PricePerMTok = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-opus-5-5"] = new[] { 4.0, 20.0 }, ["claude-sonnet-5-5"] = new[] { 2.0, 10.0 }, ["claude-haiku-5-5"] = new[] { 0.10, 0.50 },
        };
        public Permissions Defaults = new Permissions();
        public List<string> AllowedModes = new List<string>(Modes.All);

        public static string MachinePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Bimbridge", "assistant-policy.json");
        public static string UserPath => Path.Combine(VoltaPaths.Root, "assistant", "settings.json");

        public static Policy Load()
        {
            var p = new Policy();
            foreach (var f in new[] { MachinePath, UserPath })
            {
                if (!File.Exists(f)) continue;
                var d = Json.ParseObject(File.ReadAllText(f));
                var machine = f == MachinePath;
                p.Apply(d, machine);
            }
            return p;
        }

        /// <summary>The user file can only narrow what the machine policy allows (fewer models, lower limits, fewer permissions).</summary>
        public void Apply(IDictionary<string, object> d, bool machine)
        {
            bool B(string k, bool cur) => d.TryGetValue(k, out var v) && v is bool b ? (machine ? b : cur && b) : cur;
            AnthropicEnabled = B("anthropic", AnthropicEnabled); OpenAiEnabled = B("openai", OpenAiEnabled);
            if (d.TryGetValue("anthropic_models", out var m) && m is IEnumerable<object> ml)
            {
                var list = ml.Select(x => x.ToString()).ToList();
                AnthropicModels = machine ? list : AnthropicModels.Where(list.Contains).ToList();
            }
            if (machine)
            {
                if (Arg.GetString(d, "anthropic_key_env") is string e) AnthropicKeyEnv = e;
                if (Arg.GetString(d, "anthropic_key_file") is string kf) AnthropicKeyFile = kf;
                if (Arg.GetString(d, "codex_command") is string cc) CodexCommand = cc;
            }
            double Lim(string k, double cur) { if (!d.TryGetValue(k, out var v)) return cur; var n = Convert.ToDouble(v); return machine || cur <= 0 ? n : Math.Min(cur, n); }
            MonthlySpendLimitUsd = Lim("monthly_spend_limit_usd", MonthlySpendLimitUsd);
            PerConversationLimitUsd = Lim("conversation_spend_limit_usd", PerConversationLimitUsd);
            if (d.TryGetValue("permissions", out var pr) && pr is IDictionary<string, object> pd) Defaults = Defaults.Narrow(Permissions.From(pd), machine);
            if (d.TryGetValue("modes", out var mo) && mo is IEnumerable<object> mol) { var l = mol.Select(x => x.ToString()).ToList(); AllowedModes = machine ? l : AllowedModes.Where(l.Contains).ToList(); }
        }

        /// <summary>Key resolution without ever returning it to the UI. Null = not configured (the panel says "ask IT").</summary>
        public string AnthropicKey()
        {
            var v = Environment.GetEnvironmentVariable(AnthropicKeyEnv);
            if (!string.IsNullOrEmpty(v)) return v;
            if (AnthropicKeyFile != null && File.Exists(AnthropicKeyFile) && OperatingSystem.IsWindows())
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(AnthropicKeyFile), null, DataProtectionScope.LocalMachine));
            return null;
        }

        public double Cost(string model, long inTok, long outTok) => PricePerMTok.TryGetValue(model ?? "", out var p) ? (inTok * p[0] + outTok * p[1]) / 1e6 : 0;

        /// <summary>Diagnostics without secrets (scope §20: repair/diagnose).</summary>
        public Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["machine_policy"] = File.Exists(MachinePath), ["user_settings"] = File.Exists(UserPath),
            ["anthropic"] = AnthropicEnabled, ["anthropic_key"] = AnthropicKey() != null ? "configured" : "missing (ask IT)", ["anthropic_models"] = AnthropicModels.Cast<object>().ToList(),
            ["openai"] = OpenAiEnabled, ["codex_command"] = CodexCommand,
            ["monthly_limit_usd"] = MonthlySpendLimitUsd, ["conversation_limit_usd"] = PerConversationLimitUsd,
            ["permissions"] = Defaults.ToDict(), ["modes"] = AllowedModes.Cast<object>().ToList(),
        };
    }

    public static class Modes
    {
        public const string Consult = "consult", Plan = "plan", Execute = "execute", Automate = "automate", Qc = "qc";
        public static readonly string[] All = { Consult, Plan, Execute, Automate, Qc };
        /// <summary>consult/plan/qc never write; execute writes after the person confirms each step; automate writes within the granted permissions.</summary>
        public static bool Writes(string m) => m == Execute || m == Automate;
    }

    /// <summary>Separate permissions (scope §18.4): edit, delete, sync, publish. Each is off unless granted.</summary>
    public sealed class Permissions
    {
        public bool Edit, Delete, Sync, Publish;
        public static Permissions From(IDictionary<string, object> d) => new Permissions { Edit = Arg.GetBool(d, "edit") ?? false, Delete = Arg.GetBool(d, "delete") ?? false, Sync = Arg.GetBool(d, "sync") ?? false, Publish = Arg.GetBool(d, "publish") ?? false };
        public Permissions Narrow(Permissions o, bool replace) => replace ? o : new Permissions { Edit = Edit && o.Edit, Delete = Delete && o.Delete, Sync = Sync && o.Sync, Publish = Publish && o.Publish };
        public Dictionary<string, object> ToDict() => new Dictionary<string, object> { ["edit"] = Edit, ["delete"] = Delete, ["sync"] = Sync, ["publish"] = Publish };

        /// <summary>Gate for one tool command line. Returns null when allowed, else the reason.</summary>
        public string Check(string mode, string line)
        {
            var l = (line ?? "").ToLowerInvariant();
            bool writes = l.Contains("apply=true") || l.StartsWith("commit") || l.StartsWith("exec") && l.Contains("mode=run") || l.Contains("checkpoint.restore");
            if (!writes) return null;
            if (!Modes.Writes(mode)) return "mode " + mode + " does not write; switch to execute or automate";
            if (!Edit) return "editing is not granted";
            if ((l.Contains("delete") || l.Contains("checkpoint.restore")) && !Delete) return "deleting is not granted";
            if (l.Contains("sync") && !Sync) return "sync to central is not granted";
            if ((l.Contains("publish") || l.Contains("export")) && !Publish) return "publishing is not granted";
            return null;
        }
    }
}
