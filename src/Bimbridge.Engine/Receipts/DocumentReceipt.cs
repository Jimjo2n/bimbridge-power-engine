// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using System.Linq;
using Bimbridge.Protocol;

namespace Bimbridge.Engine.Receipts
{
    /// <summary>
    /// R3 (field report, 2026-12-09): a "partial" answer said another document changed while the receipt showed zero changes in the
    /// target, so the agent had to query the model again before retrying. This block says, per document, what persisted, whether
    /// the batch was rolled back completely, and whether repeating it is safe. Added next to the existing fields; nothing removed.
    /// </summary>
    public static class DocumentReceipt
    {
        public sealed class DocChange
        {
            public string Doc, Title;
            public long Elements, Deleted;
        }

        /// <param name="status">final status of the operation (Status.*)</param>
        /// <param name="targetDoc">document the operation was aimed at (may be null)</param>
        /// <param name="changes">documents whose change counter moved during the operation (from Revit events)</param>
        public static Dictionary<string, object> Build(string status, string targetDoc, string targetTitle, IEnumerable<DocChange> changes)
        {
            var list = (changes ?? Enumerable.Empty<DocChange>()).Where(c => c.Elements > 0 || c.Deleted > 0).ToList();
            var perDoc = new List<object>();
            if (targetDoc != null && list.All(c => c.Doc != targetDoc))
                perDoc.Add(Row(targetDoc, targetTitle, 0, 0, true));
            foreach (var c in list) perDoc.Add(Row(c.Doc, c.Title, c.Elements, c.Deleted, c.Doc == targetDoc));
            var any = list.Count > 0;
            var other = list.Any(c => c.Doc != targetDoc);

            string rolledBack, retry, why;
            if (status == Status.Ok || status == Status.CompletedWithDifferences || status == Status.AppliedResultError)
            {
                rolledBack = "no";
                retry = "no";
                why = "the changes were applied; repeating would apply them twice";
            }
            else if (status == Status.Unknown || status == Status.Interrupted)
            {
                rolledBack = "unknown";
                retry = "verify";
                why = "the evidence was lost: read the listed documents before repeating";
            }
            else if (any)
            {
                rolledBack = "partial";
                retry = "verify";
                why = other
                    ? "changes persisted in " + string.Join(", ", list.Where(c => c.Doc != targetDoc).Select(c => c.Title ?? c.Doc)) + (list.Any(c => c.Doc == targetDoc) ? " and in the target" : ", not in the target") + ": undo or reconcile them before repeating"
                    : "changes persisted in the target: reconcile before repeating";
            }
            else if (status == Status.Partial || status == Status.Cancelled)
            {
                // Revit events saw nothing, but the operation itself reported a partial outcome: do not claim a clean rollback.
                rolledBack = "unknown";
                retry = "verify";
                why = "the operation reported a partial outcome but no element changes were observed: read the target before repeating";
            }
            else
            {
                rolledBack = "complete";
                retry = "yes";
                why = "nothing persisted in any document";
            }
            var summary = rolledBack == "complete" ? "rolled back completely, 0 changes persisted in any document"
                : rolledBack == "no" ? "applied"
                : rolledBack == "unknown" ? "outcome unknown"
                : "partially rolled back";
            return new Dictionary<string, object>
            {
                ["summary"] = summary,
                ["rolled_back"] = rolledBack,
                ["retry_safe"] = retry,
                ["why"] = why,
                ["per_document"] = perDoc,
            };
        }

        private static Dictionary<string, object> Row(string doc, string title, long elements, long deleted, bool target) => new Dictionary<string, object>
        {
            ["doc"] = doc, ["title"] = title, ["target"] = target,
            ["elements_changed"] = elements, ["deleted"] = deleted, ["persisted"] = elements > 0 || deleted > 0,
        };
    }
}
