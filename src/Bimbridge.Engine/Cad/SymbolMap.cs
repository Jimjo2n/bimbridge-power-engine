// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Bimbridge.Protocol;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// Explicit, reviewable table block/layer/attribute → Revit target. First matching rule wins; a symbol no rule matches is
    /// reported as unmapped and never guessed. Values in params may use {ATTR} placeholders filled from the block attributes.
    /// </summary>
    public sealed class SymbolMap
    {
        public string Name;
        public List<Rule> Rules = new List<Rule>();

        public sealed class Rule
        {
            public string Block = "*", Layer = "*";
            public Dictionary<string, string> Attr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>family | detail_component | detail_group | skip</summary>
            public string To = "detail_group";
            public string Type, Level, Mounting, Ws, Anchor = "auto";
            public double? Elev;
            public double RotOffset;
            public bool Tag;
            public Dictionary<string, string> Params = new Dictionary<string, string>(StringComparer.Ordinal);

            public bool Matches(CadSymbol s) =>
                Glob(Block, s.Block) && Glob(Layer, s.Layer) &&
                Attr.All(kv => s.Attributes.TryGetValue(kv.Key, out var v) && Glob(kv.Value, v));
        }

        public static SymbolMap FromJson(Dictionary<string, object> o)
        {
            var m = new SymbolMap { Name = Arg.GetString(o, "name") ?? "map" };
            if (!(o.TryGetValue("rules", out var r) && r is List<object> rules) || rules.Count == 0)
                throw new ArgumentException("the map needs rules: [{\"block\":\"LT-*\",\"to\":\"family\",\"type\":\"Family: Type\"}, …]");
            var i = 0;
            foreach (var x in rules)
            {
                i++;
                if (!(x is Dictionary<string, object> d)) throw new ArgumentException("rule " + i + " is not an object");
                var rule = new Rule
                {
                    Block = Arg.GetString(d, "block") ?? "*", Layer = Arg.GetString(d, "layer") ?? "*",
                    To = (Arg.GetString(d, "to") ?? "detail_group").ToLowerInvariant(), Type = Arg.GetString(d, "type"),
                    Level = Arg.GetString(d, "level"), Mounting = Arg.GetString(d, "mounting"), Ws = Arg.GetString(d, "ws"),
                    Anchor = (Arg.GetString(d, "anchor") ?? "auto").ToLowerInvariant(),
                    Elev = d.ContainsKey("elev") ? CadSymbol.D(d, "elev") : (double?)null, RotOffset = CadSymbol.D(d, "rot_offset"),
                    Tag = Arg.GetBool(d, "tag") ?? false,
                };
                if (d.TryGetValue("attr", out var a) && a is Dictionary<string, object> ad) foreach (var kv in ad) rule.Attr[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
                if (d.TryGetValue("params", out var p) && p is Dictionary<string, object> pd) foreach (var kv in pd) rule.Params[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
                if (rule.To != "family" && rule.To != "detail_component" && rule.To != "detail_group" && rule.To != "skip")
                    throw new ArgumentException("rule " + i + ": to must be family, detail_component, detail_group or skip");
                if ((rule.To == "family" || rule.To == "detail_component") && string.IsNullOrWhiteSpace(rule.Type))
                    throw new ArgumentException("rule " + i + ": to=" + rule.To + " needs type \"Family: Type\"");
                if (rule.To == "family" && rule.Level == null) throw new ArgumentException("rule " + i + ": to=family needs level");
                if (rule.Anchor != "auto" && rule.Anchor != "insert" && rule.Anchor != "visible_center")
                    throw new ArgumentException("rule " + i + ": anchor must be auto, insert or visible_center");
                m.Rules.Add(rule);
            }
            return m;
        }

        public Rule Find(CadSymbol s) => Rules.FirstOrDefault(r => r.Matches(s));

        /// <summary>{ATTR} → attribute value; a missing attribute leaves the value null (the parameter is then not written).</summary>
        public static string Fill(string template, CadSymbol s)
        {
            if (template == null) return null;
            var missing = false;
            var v = Regex.Replace(template, @"\{([^}]+)\}", m => s.Attributes.TryGetValue(m.Groups[1].Value, out var a) ? a : (missing = true) ? "" : "");
            return missing ? null : v;
        }

        public static bool Glob(string pattern, string value)
        {
            if (pattern == null || pattern == "*") return true;
            value = value ?? "";
            var rx = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return Regex.IsMatch(value, rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
