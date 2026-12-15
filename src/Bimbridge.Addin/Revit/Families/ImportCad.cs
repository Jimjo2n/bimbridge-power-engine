// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Bimbridge.Engine.Cad;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit.Families
{
    /// <summary>
    /// R1 / Field report 5: doc action=import_cad. Imports (or links) a DWG/DXF as one vector unit and always returns a reproducible
    /// record: the file description, every attempt with its exact options and result, and Revit's failure messages when there are
    /// any. When Revit only returns false, the known causes are retried automatically (placement center, explicit units) and the
    /// attempt that worked is named.
    /// </summary>
    public static class ImportCad
    {
        private sealed class Capture : IFailuresPreprocessor
        {
            public readonly List<string> Messages = new List<string>();
            public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
            {
                foreach (var m in a.GetFailureMessages())
                {
                    Messages.Add(m.GetSeverity() + ": " + m.GetDescriptionText());
                    if (m.GetSeverity() == FailureSeverity.Warning) a.DeleteWarning(m);
                }
                return FailureProcessingResult.Continue;
            }
        }

        public static Dictionary<string, object> Run(Document doc, IDictionary<string, object> a)
        {
            if (doc.IsFamilyDocument) throw new OpFail(Status.NotSupported, "import_cad works in projects");
            var path = Arg.GetString(a, "path") ?? throw new OpFail(Status.Invalid, "import_cad: path= the .dwg or .dxf");
            var probe = CadFileProbe.Inspect(path);
            if (!(bool)probe["exists"]) throw new OpFail(Status.Invalid, "import_cad: file not found: " + path);
            var viewArg = Arg.GetString(a, "view");
            View view = null;
            if (viewArg != null)
                view = (long.TryParse(viewArg, out var vid) ? doc.GetElement(Ids.ToId(vid)) as View : null)
                    ?? new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().FirstOrDefault(v => !v.IsTemplate && string.Equals(v.Name, viewArg, StringComparison.OrdinalIgnoreCase))
                    ?? throw new OpFail(Status.Invalid, "import_cad: view not found: " + viewArg);
            var link = Arg.GetBool(a, "link") ?? false;
            var units = (Arg.GetString(a, "units") ?? (probe.TryGetValue("declared_units", out var du) ? (string)du : "auto")).ToLowerInvariant();
            var placement = (Arg.GetString(a, "placement") ?? "origin").ToLowerInvariant();
            var thisViewOnly = Arg.GetBool(a, "this_view_only") ?? (view != null && !(view is ViewPlan));

            var attempts = new List<object>();
            ElementId made = ElementId.InvalidElementId;
            var plan = new List<(string units, string placement, string why)> { (units, placement, "requested") };
            if (placement != "center") plan.Add((units, "center", "retry: geometry far from the origin is a common silent failure"));
            if (units == "auto" || units == "unitless") plan.Add(("ft", placement, "retry: explicit units instead of auto-detect"));
            foreach (var (u, p, why) in plan)
            {
                var opts = new DWGImportOptions
                {
                    Unit = Unit(u), Placement = p == "center" ? ImportPlacement.Centered : p == "shared" ? ImportPlacement.Shared : ImportPlacement.Origin,
                    ThisViewOnly = thisViewOnly, ColorMode = ImportColorMode.Preserved, OrientToView = true,
                };
                var cap = new Capture();
                bool ok = false; string error = null;
                using (var t = new Transaction(doc, "BIMBRIDGE import CAD"))
                {
                    var fho = t.GetFailureHandlingOptions(); fho.SetFailuresPreprocessor(cap); t.SetFailureHandlingOptions(fho);
                    t.Start();
                    try
                    {
                        ok = link ? doc.Link(path, opts, view ?? doc.ActiveView, out made) : doc.Import(path, opts, view ?? doc.ActiveView, out made);
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { error = ex.GetType().Name + ": " + ex.Message; ok = false; }
                    if (ok && made != ElementId.InvalidElementId) { if (t.Commit() != TransactionStatus.Committed) { ok = false; error = "the transaction did not commit"; } }
                    else t.RollBack();
                }
                attempts.Add(new Dictionary<string, object>
                {
                    ["why"] = why, ["mode"] = link ? "link" : "import", ["units"] = u, ["placement"] = p, ["this_view_only"] = thisViewOnly,
                    ["view"] = (view ?? doc.ActiveView)?.Name, ["result"] = ok ? "ok" : "false", ["exception"] = error,
                    ["revit_messages"] = cap.Messages.Cast<object>().ToList(),
                });
                if (ok) break;
            }
            var success = made != ElementId.InvalidElementId && doc.GetElement(made) != null;
            var r = new Dictionary<string, object>
            {
                ["doc"] = DocRegistry.Instance.IdOf(doc), ["action"] = "import_cad", ["file"] = probe, ["attempts"] = attempts,
                ["imported"] = success, ["model_modified"] = success,
            };
            if (success)
            {
                r["id"] = Ids.ToLong(made);
                r["worked_with"] = attempts.Last();
                r["next"] = "chk cad_symbols ids=" + Ids.ToLong(made) + " · chk xfer_units ids=" + Ids.ToLong(made) + " import_units=" + ((Dictionary<string, object>)attempts.Last())["units"];
                return r;
            }
            var causes = (List<object>)probe["likely_causes"];
            throw new OpFail(Status.RolledBack, "import_cad: Revit rejected the file in " + attempts.Count + " attempts. " +
                (causes.Count > 0 ? "Likely: " + string.Join("; ", causes) + ". " : "No cause found in the file header. ") +
                "If AutoCAD is open, extract the detail with acad wblock and import the resulting DWG. Record: " + Json.Write(r));
        }

        private static ImportUnit Unit(string u)
        {
            switch (u)
            {
                case "mm": return ImportUnit.Millimeter;
                case "cm": return ImportUnit.Centimeter;
                case "m": return ImportUnit.Meter;
                case "in": return ImportUnit.Inch;
                case "ft": return ImportUnit.Foot;
                default: return ImportUnit.Default;
            }
        }
    }
}
