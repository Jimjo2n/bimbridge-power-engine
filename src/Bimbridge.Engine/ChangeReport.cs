// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Bimbridge.Engine
{
    /// <summary>
    /// Renders the change history as Markdown meant to be attached to an AI agent: a header with the project, a short
    /// "how to read", a summary per source and the timeline (newest first). Undone lines are struck through.
    /// </summary>
    public static class ChangeReport
    {
        public const int MaxIdsShown = 12;

        public sealed class Header
        {
            public string ProjectId, Title, Revit, Version;
            public DateTime NowUtc;
            public TimeZoneInfo Zone = TimeZoneInfo.Local;
        }

        public static string FileName(string projectId, ChangeScope scope, DateTime local) =>
            projectId + "_" + (scope == ChangeScope.Ai ? "ai-changes" : scope == ChangeScope.User ? "manual-changes" : "all-changes") + "_" +
            local.ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture) + ".md";

        public static bool Includes(ChangeScope scope, ChangeEntry e) =>
            scope == ChangeScope.All || (scope == ChangeScope.Ai) == e.IsAi;

        public static string Render(IList<ChangeEntry> all, ChangeScope scope, Header h)
        {
            var list = all.Where(e => Includes(scope, e)).ToList();
            string Local(DateTime utc) => utc == DateTime.MinValue ? "?" :
                TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), h.Zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var offset = h.Zone.GetUtcOffset(h.NowUtc);
            var utcLabel = "UTC" + (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
            var title = scope == ChangeScope.Ai ? "AI changes" : scope == ChangeScope.User ? "Manual changes" : "All changes";

            var sb = new StringBuilder();
            sb.Append("# BIMBRIDGE change log · ").Append(title).Append('\n');
            sb.Append("> Project **").Append(h.ProjectId).Append("** · ").Append(Esc(h.Title)).Append(" · Revit ").Append(h.Revit)
              .Append(" · BIMBRIDGE ").Append(h.Version).Append('\n');
            var first = all.Count > 0 ? Local(all[0].Utc) : "no changes yet";
            sb.Append("> Range: first recorded change (").Append(first).Append(") → ").Append(Local(h.NowUtc)).Append(" (").Append(utcLabel).Append(")\n");
            sb.Append("> Generated for AI agents. Times are local. IDs are Revit ElementIds.\n\n");

            sb.Append("## How to read this file\n");
            sb.Append("- One row per Revit transaction. Rows marked ×N merge N identical repeats (same elements, seconds apart).\n");
            sb.Append("- ~~Struck~~ rows were reverted with Ctrl+Z (Undo rows point to them with #seq); ignore their effect.\n");
            sb.Append("- Changes made before BIMBRIDGE 2.5 was installed are not in this file.\n\n");

            sb.Append("## Summary\n");
            sb.Append("| Source | Transactions | Created | Modified | Deleted | Undone |\n|---|---|---|---|---|---|\n");
            foreach (var g in list.Where(e => e.Op == ChangeEntry.OpCommit).GroupBy(e => e.IsAi ? "AI · " + e.Agent : "User").OrderBy(g => g.Key, StringComparer.Ordinal))
                sb.Append("| ").Append(Esc(g.Key)).Append(" | ").Append(N(g.Sum(e => e.Count))).Append(" | ").Append(N(g.Where(e => !e.Undone).Sum(e => e.AddedCount)))
                  .Append(" | ").Append(N(g.Where(e => !e.Undone).Sum(e => e.ModifiedCount))).Append(" | ").Append(N(g.Where(e => !e.Undone).Sum(e => e.DeletedCount)))
                  .Append(" | ").Append(N(g.Count(e => e.Undone))).Append(" |\n");
            if (!list.Any(e => e.Op == ChangeEntry.OpCommit)) sb.Append("| — | 0 | 0 | 0 | 0 | 0 |\n");
            sb.Append('\n');

            sb.Append("## Timeline (newest first)\n");
            sb.Append("| # | Time | Source | View | Action | Elements | Status |\n|---|---|---|---|---|---|---|\n");
            for (var i = list.Count - 1; i >= 0; i--)
            {
                var e = list[i];
                var source = e.IsAi ? "AI · " + e.Agent : "User";
                string action, elements, status;
                if (e.Op == ChangeEntry.OpCommit)
                {
                    action = Esc(Clean(e.Action)) + (e.Count > 1 ? " ×" + e.Count : "");
                    if (e.Undone) action = "~~" + action + "~~";
                    elements = Elements(e);
                    status = e.Undone ? "undone" : e.IsAi ? "applied" : "kept";
                }
                else
                {
                    action = (e.Op == ChangeEntry.OpUndo ? "Undo" : "Redo") + " \"" + Esc(Clean(e.Action)) + "\"";
                    elements = e.Target != 0 ? "→ #" + e.Target : "→ earlier session";
                    status = "—";
                }
                var time = Local(e.Utc) + (e.Count > 1 ? "–" + Local(e.LastUtc).Substring(11) : "");
                sb.Append("| ").Append(e.Seq).Append(" | ").Append(time).Append(" | ").Append(Esc(source)).Append(" | ").Append(Esc(e.View ?? ""))
                  .Append(" | ").Append(action).Append(" | ").Append(elements).Append(" | ").Append(status).Append(" |\n");
            }
            if (list.Count == 0) sb.Append("| — | — | — | — | No changes recorded | — | — |\n");
            return sb.ToString();
        }

        /// <summary>"Created 3 Lighting Fixtures: 101, 102, 103 · Modified 2: …". Categories summarize; ids stay short.</summary>
        private static string Elements(ChangeEntry e)
        {
            var parts = new List<string>();
            var cats = e.Categories.Count == 0 ? "" : " (" + string.Join(", ", e.Categories.OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Value + " " + Esc(kv.Key))) + ")";
            void Part(string verb, List<long> ids, int count)
            {
                if (count == 0) return;
                var shown = string.Join(", ", ids.Take(MaxIdsShown).Select(x => x.ToString(CultureInfo.InvariantCulture)));
                parts.Add(verb + " " + count + ": " + shown + (count > MaxIdsShown ? " …" : ""));
            }
            Part("created", e.Added, e.AddedCount);
            Part("modified", e.Modified, e.ModifiedCount);
            Part("deleted", e.Deleted, e.DeletedCount);
            return parts.Count == 0 ? "—" : string.Join(" · ", parts) + cats;
        }

        /// <summary>Hides the internal "BIMBRIDGE " prefix of AI transactions; the Source column already says who.</summary>
        private static string Clean(string action)
        {
            if (string.IsNullOrEmpty(action)) return "(unnamed)";
            var p = Bimbridge.Protocol.Brand.TransactionPrefix;
            return action.StartsWith(p + " ", StringComparison.Ordinal) ? action.Substring(p.Length + 1) : action;
        }

        private static string N(int n) => n.ToString("#,0", CultureInfo.InvariantCulture);
        private static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
    }
}
