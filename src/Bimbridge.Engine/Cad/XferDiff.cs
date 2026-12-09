// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Cad
{
    /// <summary>
    /// QC after a transfer ("spot-and-dot"): expected placements from the DWG vs what Revit has. Greedy nearest matching inside
    /// a search radius; reports missing, extra, wrong type and displaced (beyond tolerance).
    /// </summary>
    public static class XferDiff
    {
        public sealed class Item { public string Id, Type; public double X, Y; }

        // shortcut: greedy matching (closest pair first), upgrade to an assignment solver if dense clusters produce swaps.
        public static Dictionary<string, object> Compare(IList<Item> expected, IList<Item> actual, double tolerance, double radius)
        {
            var pairs = new List<(int e, int a, double d)>();
            for (var i = 0; i < expected.Count; i++)
                for (var j = 0; j < actual.Count; j++)
                {
                    var d = Math.Sqrt(Math.Pow(expected[i].X - actual[j].X, 2) + Math.Pow(expected[i].Y - actual[j].Y, 2));
                    if (d <= radius) pairs.Add((i, j, d));
                }
            var usedE = new HashSet<int>(); var usedA = new HashSet<int>();
            var wrongType = new List<object>(); var displaced = new List<object>(); var ok = 0L;
            foreach (var p in pairs.OrderBy(x => x.d))
            {
                if (usedE.Contains(p.e) || usedA.Contains(p.a)) continue;
                usedE.Add(p.e); usedA.Add(p.a);
                var e = expected[p.e]; var a = actual[p.a];
                var typeOk = e.Type == null || string.Equals(e.Type, a.Type, StringComparison.OrdinalIgnoreCase);
                if (!typeOk) wrongType.Add(new Dictionary<string, object> { ["expected"] = e.Type, ["found"] = a.Type, ["id"] = a.Id, ["source"] = e.Id });
                if (p.d > tolerance) displaced.Add(new Dictionary<string, object> { ["id"] = a.Id, ["source"] = e.Id, ["distance_ft"] = Math.Round(p.d, 4) });
                if (typeOk && p.d <= tolerance) ok++;
            }
            var missing = expected.Select((e, i) => (e, i)).Where(x => !usedE.Contains(x.i))
                .Select(x => (object)new Dictionary<string, object> { ["source"] = x.e.Id, ["type"] = x.e.Type, ["at"] = XferPlanner.Pt(new[] { x.e.X, x.e.Y }) }).ToList();
            var extra = actual.Select((a, i) => (a, i)).Where(x => !usedA.Contains(x.i))
                .Select(x => (object)new Dictionary<string, object> { ["id"] = x.a.Id, ["type"] = x.a.Type, ["at"] = XferPlanner.Pt(new[] { x.a.X, x.a.Y }) }).ToList();
            return new Dictionary<string, object>
            {
                ["expected"] = (long)expected.Count, ["found"] = (long)actual.Count, ["ok"] = ok,
                ["missing"] = missing, ["extra"] = extra, ["wrong_type"] = wrongType, ["displaced"] = displaced,
                ["clean"] = missing.Count == 0 && extra.Count == 0 && wrongType.Count == 0 && displaced.Count == 0,
            };
        }
    }
}
