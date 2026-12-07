// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Qa
{
    /// <summary>1.0: difference between two model snapshots keyed by UniqueId (category + type|location signature).</summary>
    // shortcut: "changed" only sees type and location, add a parameter digest if reviews need value-level changes.
    public static class ModelDiff
    {
        public static Dictionary<string, object> Compare(IDictionary<string, (string Cat, string Sig)> before, IDictionary<string, (string Cat, string Sig)> after)
        {
            var added = after.Keys.Where(k => !before.ContainsKey(k)).ToList();
            var removed = before.Keys.Where(k => !after.ContainsKey(k)).ToList();
            var changed = after.Keys.Where(k => before.TryGetValue(k, out var b) && b.Sig != after[k].Sig).ToList();
            object ByCat(IEnumerable<string> keys, IDictionary<string, (string Cat, string Sig)> src) =>
                keys.GroupBy(k => src[k].Cat).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (object)(long)g.Count());
            return new Dictionary<string, object>
            {
                ["added"] = (long)added.Count, ["removed"] = (long)removed.Count, ["changed"] = (long)changed.Count,
                ["added_by_category"] = ByCat(added, after), ["removed_by_category"] = ByCat(removed, before), ["changed_by_category"] = ByCat(changed, after),
                ["sample_added"] = added.Take(20).Cast<object>().ToList(), ["sample_removed"] = removed.Take(20).Cast<object>().ToList(), ["sample_changed"] = changed.Take(20).Cast<object>().ToList(),
            };
        }
    }
}
