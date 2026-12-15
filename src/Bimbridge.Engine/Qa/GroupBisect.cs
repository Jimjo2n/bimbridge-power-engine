// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Qa
{
    /// <summary>
    /// R2 (field report, E04 point 1-A-08): NewGroup threw SEHException after editing a group's members. Finds which members make a
    /// set ungroupable: first members that fail on their own, then members whose removal makes the rest groupable. Every test is
    /// expected to run inside a transaction the caller rolls back.
    /// </summary>
    public static class GroupBisect
    {
        public sealed class Result
        {
            public bool Groupable;
            public List<long> FailAlone = new List<long>();
            public List<long> BlockTheRest = new List<long>();
            public int Tests;
            public bool Exhausted;
        }

        // shortcut: singletons + leave-one-out (≤ 2n tests) instead of full delta debugging; enough when one member or one bad
        // pair is to blame, upgrade to ddmin if a failure needs three or more members together.
        public static Result Find(IList<long> members, Func<IList<long>, bool> canGroup, int maxTests = 400)
        {
            var r = new Result();
            bool Try(IList<long> s) { r.Tests++; try { return canGroup(s); } catch (Exception) { return false; } }
            if (Try(members)) { r.Groupable = true; return r; }
            foreach (var m in members)
            {
                if (r.Tests >= maxTests) { r.Exhausted = true; return r; }
                if (!Try(new[] { m })) r.FailAlone.Add(m);
            }
            var rest = members.Where(m => !r.FailAlone.Contains(m)).ToList();
            if (r.FailAlone.Count > 0 && rest.Count > 0 && Try(rest)) return r;   // the lone failures explain it
            foreach (var m in rest)
            {
                if (r.Tests >= maxTests) { r.Exhausted = true; return r; }
                var without = rest.Where(x => x != m).ToList();
                if (without.Count > 0 && Try(without)) r.BlockTheRest.Add(m);
            }
            return r;
        }
    }
}
