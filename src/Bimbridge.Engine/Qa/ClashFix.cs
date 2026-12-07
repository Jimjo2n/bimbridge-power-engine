// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Engine.Qa
{
    /// <summary>
    /// 1.0: clash resolution proposal between two axis-aligned boxes [minX,minY,minZ,maxX,maxY,maxZ]: the shortest move along one axis
    /// that separates the first box from the second by the clearance. Returns the plan op the agent can apply.
    /// shortcut: bounding boxes, not exact solids, upgrade to solid intersection if diagonal runs give oversized moves.
    /// </summary>
    public static class ClashFix
    {
        public static Dictionary<string, object> Propose(double[] a, double[] b, double clearance, long moveId)
        {
            var overlap = Enumerable.Range(0, 3).All(i => a[i] < b[i + 3] && b[i] < a[i + 3]);
            if (!overlap) return new Dictionary<string, object> { ["clash"] = false, ["note"] = "the boxes do not overlap" };
            var best = (axis: 0, d: double.MaxValue);
            for (var i = 0; i < 3; i++)
            {
                var up = b[i + 3] - a[i] + clearance;      // move a past the max side of b
                var down = -(a[i + 3] - b[i] + clearance); // move a past the min side of b
                foreach (var d in new[] { up, down }) if (Math.Abs(d) < Math.Abs(best.d)) best = (i, d);
            }
            var v = new double[3];
            v[best.axis] = Math.Round(best.d, 6);
            return new Dictionary<string, object>
            {
                ["clash"] = true, ["axis"] = "xyz"[best.axis].ToString(), ["move_ft"] = v[best.axis],
                ["plan"] = new Dictionary<string, object> { ["op"] = "move", ["ids"] = new List<object> { moveId }, ["dx"] = v[0], ["dy"] = v[1], ["dz"] = v[2] },
            };
        }
    }
}
