// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Bimbridge.Protocol;

namespace Bimbridge.Engine
{
    /// <summary>
    /// 2.5 agent handoff: when one agent runs out of tokens, another continues its work from a short brief instead of the
    /// whole conversation. Agents leave one-line intent notes as they work ("note …": goal and next step); the brief joins
    /// the latest notes with the latest AI changes of the project's change history. Notes live in
    /// %LOCALAPPDATA%\Bimbridge\handoff\BB-XXXX.jsonl, next to the history, so both the add-in (Hand off button) and the
    /// bridge ("handoff" / "continue BB-XXXX") read them without a Revit round trip.
    /// </summary>
    public static class AgentHandoff
    {
        public const int MaxNoteChars = 400;
        public const int NotesShown = 8;
        public const int ChangesShown = 10;
        public const int IdsShown = 8;

        public sealed class Note { public DateTime Utc; public string Agent, Text; }

        public static string Dir => Home.Sub("handoff");
        public static string ChangesDir => Home.Sub("changes");
        private static string PathOf(string project) => Path.Combine(Dir, project + ".jsonl");

        /// <summary>True for BB-XXXX ids (the only names used as file names here).</summary>
        public static bool IsProjectId(string s) =>
            s != null && s.Length == 7 && s.StartsWith("BB-", StringComparison.OrdinalIgnoreCase) && s.Skip(3).All(char.IsLetterOrDigit);

        public static void AddNote(string project, string agent, string text, DateTime? utc = null)
        {
            if (!IsProjectId(project)) throw new ArgumentException("project id must look like BB-XXXX");
            text = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length == 0) throw new ArgumentException("empty note");
            if (text.Length > MaxNoteChars) text = text.Substring(0, MaxNoteChars);
            Directory.CreateDirectory(Dir);
            var line = Json.Write(new Dictionary<string, object>
            {
                ["t"] = (utc ?? DateTime.UtcNow).ToString("o", CultureInfo.InvariantCulture),
                ["by"] = string.IsNullOrWhiteSpace(agent) ? "agent" : agent.Trim(),
                ["n"] = text,
            });
            File.AppendAllText(PathOf(project.ToUpperInvariant()), line + "\n", new UTF8Encoding(false));
        }

        /// <summary>Newest notes last; reads only the tail of the file.</summary>
        public static List<Note> Notes(string project, int max = NotesShown)
        {
            var list = new List<Note>();
            if (!IsProjectId(project)) return list;
            var path = PathOf(project.ToUpperInvariant());
            if (!File.Exists(path)) return list;
            foreach (var line in Tail(path, 32 * 1024))
            {
                try
                {
                    if (!(Json.Parse(line) is Dictionary<string, object> d)) continue;
                    DateTime.TryParse(d.TryGetValue("t", out var t) ? t as string : null, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var utc);
                    list.Add(new Note { Utc = utc.ToUniversalTime(), Agent = d.TryGetValue("by", out var b) ? b as string : "agent", Text = d.TryGetValue("n", out var n) ? n as string : "" });
                }
                catch (Exception) { } // torn line
            }
            return list.Skip(Math.Max(0, list.Count - max)).ToList();
        }

        private static IEnumerable<string> Tail(string path, int bytes)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var len = (int)Math.Min(fs.Length, bytes);
                fs.Seek(-len, SeekOrigin.End);
                var buf = new byte[len];
                var read = fs.Read(buf, 0, len);
                var lines = Encoding.UTF8.GetString(buf, 0, read).Split('\n').Where(l => l.Trim().Length > 0).ToList();
                if (len < fs.Length && lines.Count > 0) lines.RemoveAt(0); // first line may be cut
                return lines;
            }
        }

        /// <summary>
        /// The brief, a few hundred tokens: who worked, goal and next step from the notes, what changed last (with ids),
        /// and how to continue. extra = lines the caller knows (held plans, open tasks).
        /// </summary>
        public static string Brief(string project, string title, IList<ChangeEntry> history, IEnumerable<string> extra = null, TimeZoneInfo zone = null)
        {
            zone = zone ?? TimeZoneInfo.Local;
            string Local(DateTime utc) => utc == DateTime.MinValue ? "?" :
                TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            var notes = Notes(project);
            var ai = (history ?? new List<ChangeEntry>()).Where(e => e.IsAi && e.Op == ChangeEntry.OpCommit).ToList();
            var sb = new StringBuilder();
            sb.Append("# BIMBRIDGE handoff · ").Append(project).Append(title != null ? " · " + title : "").Append('\n');
            sb.Append("Continue the work of the previous agent on this Revit model. Do not redo what is listed as done.\n\n");

            sb.Append("## Goal and next step (agent notes, newest last)\n");
            if (notes.Count == 0) sb.Append("- No notes yet. The tasks, plans and changes below show what was being done; ask the user if the goal is unclear.\n");
            foreach (var n in notes) sb.Append("- ").Append(Local(n.Utc)).Append(' ').Append(n.Agent).Append(": ").Append(n.Text).Append('\n');

            sb.Append("\n## Last AI changes (newest first)\n");
            if (ai.Count == 0) sb.Append("- None recorded.\n");
            foreach (var e in Enumerable.Reverse(ai).Take(ChangesShown))
            {
                sb.Append("- ").Append(Local(e.Utc)).Append(' ').Append(e.Agent).Append(": ").Append(Clean(e.Action));
                if (e.Count > 1) sb.Append(" ×").Append(e.Count);
                if (e.Undone) sb.Append(" (UNDONE by the user)");
                void Ids(string verb, List<long> ids, int count)
                {
                    if (count == 0) return;
                    sb.Append(" · ").Append(verb).Append(' ').Append(count).Append(": ").Append(string.Join(",", ids.Take(IdsShown)));
                    if (count > IdsShown) sb.Append("…");
                }
                Ids("created", e.Added, e.AddedCount);
                Ids("modified", e.Modified, e.ModifiedCount);
                Ids("deleted", e.Deleted, e.DeletedCount);
                if (!string.IsNullOrEmpty(e.View)) sb.Append(" · view ").Append(e.View);
                sb.Append('\n');
            }
            var extras = (extra ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (extras.Count > 0)
            {
                sb.Append("\n## Tasks and pending plans\n");
                foreach (var x in extras) sb.Append("- ").Append(x).Append('\n');
            }
            sb.Append("\n## How to continue\n");
            sb.Append("- `ctx agent=<you>` first, then check the elements above with `get <ids>` before changing them.\n");
            sb.Append("- Leave a note when the goal or next step changes: `note <goal; next step>`. A task continues with `act \"task resume <id>\"`.\n");
            sb.Append("- Full history for the user: Log panel on the BIMBRIDGE ribbon.\n");
            return sb.ToString();
        }

        /// <summary>
        /// BIMBRIDGE tasks of this model that another agent may need to continue: unfinished ones first, then those updated in
        /// the last 3 days. Matched by document key or title. One compact continuation line each (TaskSummary).
        /// </summary>
        public static List<string> TaskLines(string docKey, string title, int max = 3, Tasks.TaskStore store = null)
        {
            var lines = new List<string>();
            try
            {
                store = store ?? new Tasks.TaskStore();
                var since = DateTime.UtcNow.AddDays(-3);
                bool Mine(Tasks.TaskRecord t) => t.Docs.Any(d => (docKey != null && string.Equals(d.Key, docKey, StringComparison.OrdinalIgnoreCase)) ||
                                                                 (title != null && string.Equals(d.Title, title, StringComparison.OrdinalIgnoreCase)));
                bool Open(Tasks.TaskRecord t) => t.State != Tasks.TaskState.Applied && t.State != Tasks.TaskState.Cancelled;
                bool Recent(Tasks.TaskRecord t) => DateTime.TryParse(t.Updated ?? t.Created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var u) && u.ToUniversalTime() >= since;
                foreach (var t in store.List().Where(Mine).Where(t => Open(t) || Recent(t)).OrderBy(t => Open(t) ? 0 : 1).Take(max))
                    lines.Add(Tasks.TaskSummary.Continuation(t, store.LoadUnits(t.Id)));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException) { }
            return lines;
        }

        private static string Clean(string action)
        {
            if (string.IsNullOrEmpty(action)) return "(unnamed)";
            var p = Brand.TransactionPrefix;
            return action.StartsWith(p + " ", StringComparison.Ordinal) ? action.Substring(p.Length + 1) : action;
        }
    }
}
