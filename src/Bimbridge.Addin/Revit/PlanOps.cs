// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Bimbridge.Addin.Revit.Writes;
using Bimbridge.Engine;

namespace Bimbridge.Addin.Revit
{
    /// <summary>
    /// Write facade (phase 3) for direct commit and for the Apply queue button. Everything runs on the Revit thread.
    /// Plan: <see cref="PlanBuilder"/> (27 operations, validated against the model without touching it).
    /// Apply: <see cref="PlanApplier"/> (conflicts, one TransactionGroup = one Undo, @n, verification).
    /// </summary>
    public static class PlanOps
    {
        public const int MaxEntries = PlanOpsLimits.MaxEntries;

        public sealed class ApplyResult
        {
            public string Status;      // PlanStatus.Applied / Conflict / RolledBack
            public string Detail;
            public int Changed;
            public int Deleted;
            public int Created;
            public List<string> Skipped = new List<string>();
            public List<string> Warnings = new List<string>();
            /// <summary>rc3: applied, but its result was not recorded in the audit (requires reconciliation).</summary>
            public bool AuditIncomplete;
            /// <summary>alpha3, commit modo=ensayo: temporary verification, literal group status and verified restoration.</summary>
            public Dictionary<string, object> Trial;
        }

        /// <summary>Current canonical value of (element, field); guards for creations.</summary>
        public static string Current(Document doc, PlanEntry entry) => new PlanApplier(doc, null, 1, null).Current(entry);

        public static ApplyResult Apply(Document doc, Plan plan, int subBatch, string label)
        {
            // Change Lens: one applied plan = one paintable run (in Hold, each approved plan paints on its own press).
            var ledger = Ui.Runtime.Tracker?.Changes;
            var key = DocumentTracker.LedgerKey(doc);
            ledger?.BeginRun(key, label);
            ApplyResult r = null;
            try { return r = new PlanApplier(doc, plan, subBatch, label).Run(); }
            finally
            {
                ledger?.EndRun(key, r != null && r.Status == PlanStatus.Applied);
                // Handoff: every applied plan leaves an automatic note, so another agent knows what was done even without notes.
                if (r != null && r.Status == PlanStatus.Applied && !string.IsNullOrWhiteSpace(plan.Summary))
                {
                    try
                    {
                        AgentHandoff.AddNote(Ui.Runtime.Tracker.ProjectIdOf(doc), plan.ReceiptAgent ?? plan.Client ?? "agent",
                            "applied plan " + plan.Id + ": " + plan.Summary);
                    }
                    catch (System.Exception) { }
                }
            }
        }

        /// <summary>alpha3: applies the plan with the SAME engine (conflicts, batches, @n, failures), re-reads, and rolls back the whole group.</summary>
        public static ApplyResult Trial(Document doc, Plan plan, int subBatch, string label)
        {
            // A trial rolls itself back: whatever it recorded is not a change to paint.
            var ledger = Ui.Runtime.Tracker?.Changes;
            var key = DocumentTracker.LedgerKey(doc);
            ledger?.BeginRun(key, label);
            try { return new PlanApplier(doc, plan, subBatch, label) { Trial = true }.Run(); }
            finally { ledger?.EndRun(key, false); }
        }
    }
}
