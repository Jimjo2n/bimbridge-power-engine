// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Bimbridge.Bridge;
using Bimbridge.Engine;
using Bimbridge.Protocol;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// The one door from the assistant to Revit: the same bridge code the MCP tools use (queue, leases, receipts), pinned to the
    /// document the conversation started on (scope §18.5: never act on another open model). Every line passes the permission gate first.
    /// </summary>
    public sealed class BimTools
    {
        private readonly RevitConnection _revit = new RevitConnection { ClientName = "BIMBRIDGE Assistant" };
        private readonly VoltaTools _volta;
        public BimTools() { _volta = new VoltaTools(_revit); }

        public const string ToolName = "bimbridge";
        public const string ToolDescription =
            "Runs BIMBRIDGE Volta verbs against the open Revit model, one per line (help lists them). Writes happen only with apply=true " +
            "and only when the mode and permissions allow it; otherwise you get a preview. Examples: visual.audit view=\"L2 RCP\" scale=75 | " +
            "electrical.panel_audit panel=LP-1 | checkpoint.create name=before";

        public async Task<(string text, bool denied)> Run(string lines, string mode, Permissions perms, string docId, CancellationToken ct)
        {
            var outLines = new List<string>();
            foreach (var line in Command.SplitLines(lines))
            {
                var why = perms.Check(mode, line);
                if (why != null) return ("not run: " + why + ". Ask the person (the panel shows a button to grant it).", true);
                outLines.Add(docId != null && !line.Contains("doc=") ? line + " doc=" + docId : line);
            }
            var text = await _volta.Volta(null, string.Join("\n", outLines), null, ct).ConfigureAwait(false);
            return (text, false);
        }
    }
}
