// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Assistant
{
    /// <summary>
    /// 2.1 discipline flows: guided procedures started from a slash command. Each one tells the model the steps, the verbs to use,
    /// the checks before it may call the work done, and the report to leave. The person fills the blanks; the flow does the rest.
    /// </summary>
    public static class Flows
    {
        public sealed class Flow
        {
            public string Id, Slash, Title, Description, Mode, Prompt;
            public List<string> Steps = new List<string>();
            public List<string> Inputs = new List<string>();
            public Dictionary<string, object> ToDict() => new Dictionary<string, object>
            {
                ["id"] = Id, ["slash"] = Slash, ["title"] = Title, ["description"] = Description, ["mode"] = Mode,
                ["steps"] = Steps.Cast<object>().ToList(), ["inputs"] = Inputs.Cast<object>().ToList(),
            };
        }

        public static readonly List<Flow> All = new List<Flow>
        {
            new Flow
            {
                Id = "sheet_audit", Slash = "/audit", Title = "Audit sheets", Mode = Modes.Qc,
                Description = "Print-scale QC of every sheet or the ones you name: overlaps, hidden elements, thin pens, tags far from hosts.",
                Inputs = { "sheets (blank = all)" },
                Steps = { "List the sheets from the model index", "Run visual.audit on each placed view at its scale", "Group findings by sheet and severity", "Leave a report with a fix proposal per finding" },
                Prompt = "Audit these sheets: {0}. Use the model index to find each sheet's views, run visual.audit view=<id> scale=<view scale> print_mode=true for each, " +
                         "and report findings grouped by sheet with severity (high = covers symbols or text, medium = overlaps, low = cosmetic). Report each finding as a [finding] line: sheet | view id | element ids | issue | fix.",
            },
            new Flow
            {
                Id = "lights_from_pdf", Slash = "/lights", Title = "Lighting from the electrical PDF", Mode = Modes.Execute,
                Description = "Read the attached lighting plan, map each symbol and code to a family type, place the fixtures on the level, tag each one once and check heights.",
                Inputs = { "level", "attached PDF page", "family per code (optional)" },
                Steps = { "Read the PDF and list codes and counts", "Map codes to loaded family types (ask for missing ones)", "Align the PDF to the level", "Preview placement", "Apply after confirmation", "Tag each fixture once", "QC heights, hosts and tags" },
                Prompt = "Place the lighting for level {0} from the attached PDF. First list every fixture code and count you read. Map each code to a loaded family type " +
                         "(library.find, ask me when none fits). Respect heights written on the plan; without one, follow the project memory. Preview, wait for my confirmation, apply, " +
                         "then tag each fixture exactly once and run geometry.host_audit and visual.audit on the RCP. Finish with counts per code: PDF vs model.",
            },
            new Flow
            {
                Id = "panel", Slash = "/panel", Title = "Circuits and panel", Mode = Modes.Execute,
                Description = "Audit a panel, propose a balance, reorder slots and leave the load report.",
                Inputs = { "panel" },
                Steps = { "electrical.panel_audit", "Propose fixes (numbering, 0 VA, poles)", "electrical.panel_balance preview", "Apply after confirmation", "electrical.load_report" },
                Prompt = "Work on panel {0}: run electrical.panel_audit, explain every issue in one line each, propose electrical.panel_balance (preview), wait for my confirmation before apply, " +
                         "and finish with electrical.load_report before and after.",
            },
            new Flow
            {
                Id = "cad", Slash = "/cad", Title = "CAD to Revit", Mode = Modes.Execute,
                Description = "Inventory the drawing, align it, map blocks to families and place them with a revision-safe link.",
                Inputs = { "drawing or link", "view" },
                Steps = { "cad.inventory", "cad.align with 3 control points", "Map blocks to families", "Preview placement", "Apply after confirmation", "Save the alignment and mapping" },
                Prompt = "Bring the CAD drawing {0} into Revit. Run cad.inventory, show me the blocks with counts and effective names, ask me for 3 control point pairs or use grid intersections, " +
                         "run cad.align and report the residual. Map each block to a family type, preview, wait for confirmation, apply, and save the mapping as a recipe.",
            },
            new Flow
            {
                Id = "delivery_qc", Slash = "/qc", Title = "Delivery QC", Mode = Modes.Qc,
                Description = "Before issuing: standards audit, 3D host checks, sheet QC and the PDF check.",
                Inputs = { "standards profile", "sheet set" },
                Steps = { "standards.audit", "geometry.inspect", "visual.audit per sheet", "legend.check", "Report go / no-go" },
                Prompt = "Run delivery QC with standards profile {0}: standards.audit, geometry.inspect on electrical and lighting, visual.audit on each sheet, legend.check, " +
                         "and finish with a go / no-go and every blocker as a [finding] line.",
            },
            new Flow
            {
                Id = "sheets", Slash = "/sheets", Title = "Lay out sheets", Mode = Modes.Execute,
                Description = "Place views on sheets without overlaps, respecting the title block zone.",
                Inputs = { "sheets" },
                Steps = { "sheet.layout preview", "Apply after confirmation", "visual.audit" },
                Prompt = "Lay out these sheets: {0}. Run sheet.layout (preview), show me the moves, apply after my confirmation and run visual.audit on each sheet.",
            },
            new Flow
            {
                Id = "model_health", Slash = "/health", Title = "Model health", Mode = Modes.Consult,
                Description = "A one-page picture of the model: views without template or sheet, empty sheets, circuits without panel, unloaded links.",
                Steps = { "Read the model index", "Summarise problems with counts", "Propose the top 5 fixes" },
                Prompt = "Give me a model health summary from the model index: views without template, views not on sheets, sheets without views or legend, circuits without panel, unloaded links. " +
                         "Counts first, then the 5 fixes with the most impact.",
            },
        };

        public static Flow Find(string idOrSlash) => All.FirstOrDefault(f => string.Equals(f.Id, idOrSlash, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Slash, idOrSlash, StringComparison.OrdinalIgnoreCase));

        /// <summary>"/panel LP-1" → the flow prompt with the argument filled; anything else unchanged.</summary>
        public static (string text, Flow flow) Expand(string text)
        {
            var t = (text ?? "").Trim();
            if (!t.StartsWith("/")) return (text, null);
            var sp = t.IndexOf(' ');
            var f = Find(sp < 0 ? t : t.Substring(0, sp));
            if (f == null) return (text, null);
            var arg = sp < 0 ? "(ask me)" : t.Substring(sp + 1).Trim();
            return ("[flow " + f.Id + "] " + string.Format(f.Prompt, arg) + "\nSteps:\n" + string.Join("\n", f.Steps.Select((s, i) => (i + 1) + ". " + s)), f);
        }
    }
}
