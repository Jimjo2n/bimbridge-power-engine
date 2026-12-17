// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Bimbridge.Addin.Revit;
using Bimbridge.Engine;

namespace Bimbridge.Addin.Ui
{
    /// <summary>
    /// 2.5 "Go to changes": opens the sheet that holds the view with the latest AI change and selects those elements; if the
    /// view is not on a sheet, opens the view and zooms to them. Pressing again within a minute walks back one more change.
    /// Read-only: it never changes the model.
    /// </summary>
    [Transaction(TransactionMode.ReadOnly)]
    public sealed class GoToChangesCommand : IExternalCommand
    {
        private static string _lastProject;
        private static int _step;
        private static DateTime _lastPress;

        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            if (!Guard.Ready()) return Result.Cancelled;
            var uidoc = data.Application.ActiveUIDocument;
            var doc = uidoc?.Document;
            if (doc == null) { TaskDialog.Show("BIMBRIDGE", "Open a model first."); return Result.Cancelled; }
            var project = Runtime.Tracker.ProjectIdOf(doc);
            var entries = Runtime.Tracker.History.Load(project);
            _step = project == _lastProject && DateTime.UtcNow - _lastPress < TimeSpan.FromMinutes(1) ? _step + 1 : 0;
            _lastProject = project; _lastPress = DateTime.UtcNow;

            ChangeEntry entry = null;
            List<ElementId> ids = null;
            // Skip changes whose elements no longer exist (deleted later).
            for (var n = _step; (entry = ChangeHistory.LatestAi(entries, n)) != null; n++)
            {
                ids = entry.Added.Concat(entry.Modified).Distinct().Select(Ids.ToId).Where(id => doc.GetElement(id) != null).ToList();
                if (ids.Count > 0) { _step = n; break; }
            }
            if (entry == null)
            {
                TaskDialog.Show("BIMBRIDGE", _step == 0 ? "No AI changes recorded in this project yet." : "No earlier AI changes. Press again to start from the latest.");
                _step = -1;
                return Result.Cancelled;
            }

            var view = TargetView(doc, entry, ids);
            var sheet = view == null ? null : SheetOf(doc, view);
            try
            {
                if (sheet != null) uidoc.ActiveView = sheet;
                else if (view != null) uidoc.ActiveView = view;
                uidoc.Selection.SetElementIds(ids);
                if (sheet == null) uidoc.ShowElements(ids);
            }
            catch (Exception ex) { TaskDialog.Show("BIMBRIDGE", "Could not open the view: " + ex.Message); return Result.Failed; }
            return Result.Succeeded;
        }

        /// <summary>Owner view of view-specific elements; else the view active when it happened; else a plan of its level on a sheet that shows it.</summary>
        private static View TargetView(Document doc, ChangeEntry e, List<ElementId> ids)
        {
            foreach (var id in ids)
            {
                var el = doc.GetElement(id);
                if (el != null && el.ViewSpecific && doc.GetElement(el.OwnerViewId) is View owner) return owner;
            }
            if (e.ViewId != 0 && doc.GetElement(Ids.ToId(e.ViewId)) is View recorded && !recorded.IsTemplate && Shows(doc, recorded, ids)) return recorded;
            var level = ids.Select(id => doc.GetElement(id)?.LevelId).FirstOrDefault(l => l != null && l != ElementId.InvalidElementId);
            if (level == null) return null;
            var onSheets = new HashSet<ElementId>(new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().Select(v => v.ViewId));
            // Ceiling plans first (lighting is the common case), then floor plans; at most a few visibility checks.
            return new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .Where(v => !v.IsTemplate && v.GenLevel != null && v.GenLevel.Id == level && onSheets.Contains(v.Id))
                .OrderBy(v => v.ViewType == ViewType.CeilingPlan ? 0 : 1)
                .Take(8).FirstOrDefault(v => Shows(doc, v, ids));
        }

        private static bool Shows(Document doc, View v, List<ElementId> ids)
        {
            try { return new FilteredElementCollector(doc, v.Id).WherePasses(new ElementIdSetFilter(ids)).Any(); }
            catch (Exception) { return false; }
        }

        private static ViewSheet SheetOf(Document doc, View view)
        {
            if (view is ViewSheet s) return s;
            var vp = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().FirstOrDefault(v => v.ViewId == view.Id);
            return vp == null ? null : doc.GetElement(vp.SheetId) as ViewSheet;
        }
    }

    /// <summary>2.5 "Copy project ID": a short, stable id of this model to cite in the AI chat.</summary>
    [Transaction(TransactionMode.ReadOnly)]
    public sealed class CopyProjectIdCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            if (!Guard.Ready()) return Result.Cancelled;
            var doc = data.Application.ActiveUIDocument?.Document;
            if (doc == null) { TaskDialog.Show("BIMBRIDGE", "Open a model first."); return Result.Cancelled; }
            var text = "[BIMBRIDGE project " + Runtime.Tracker.ProjectIdOf(doc) + " · " + doc.Title + " · " + DocRegistry.Instance.IdOf(doc) + "]";
            try { System.Windows.Clipboard.SetText(text); }
            catch (Exception ex) { TaskDialog.Show("BIMBRIDGE", "Could not use the clipboard (" + ex.Message + "). Copy this text:\n\n" + text); }
            return Result.Succeeded;
        }
    }

    /// <summary>
    /// 2.5 "Hand off": when an agent runs out of tokens, copy a short brief (its notes + the latest AI changes) to give to
    /// another agent. The other agent can also get it alone with "continue BB-XXXX".
    /// </summary>
    [Transaction(TransactionMode.ReadOnly)]
    public sealed class HandoffCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            if (!Guard.Ready()) return Result.Cancelled;
            var doc = data.Application.ActiveUIDocument?.Document;
            if (doc == null) { TaskDialog.Show("BIMBRIDGE", "Open a model first."); return Result.Cancelled; }
            var tracker = Runtime.Tracker;
            var project = tracker.ProjectIdOf(doc);
            var extra = AgentHandoff.TaskLines(DocumentTracker.KeyOf(doc), doc.Title);
            try
            {
                var key = DocumentTracker.KeyOf(doc);
                if (key != null && Runtime.Plans != null)
                    foreach (var p in Runtime.Plans.Held(key).Take(5))
                        extra.Add("Plan " + p.Id + " waiting in the Queue (Hold): " + (p.Summary ?? "") + ". Do not plan it again.");
            }
            catch (Exception) { }
            string brief;
            try { brief = AgentHandoff.Brief(project, doc.Title, tracker.History.Load(project), extra); }
            catch (Exception ex) { TaskDialog.Show("BIMBRIDGE", "Could not build the handoff: " + ex.Message); return Result.Failed; }
            var prompt = "Continue the BIMBRIDGE work on project " + project + ". Start with: revit \"continue " + project + "\".\n\n" + brief;
            try { System.Windows.Clipboard.SetText(prompt); }
            catch (Exception ex) { TaskDialog.Show("BIMBRIDGE", "Could not use the clipboard (" + ex.Message + ")."); return Result.Failed; }
            TaskDialog.Show("BIMBRIDGE", "Handoff copied. Paste it into the other agent (Codex, Claude or a local model): it continues from the notes and the latest AI changes of " + project + ".");
            return Result.Succeeded;
        }
    }

    /// <summary>Shared by the three Log buttons: ask where to save, render the .md, offer to open the folder.</summary>
    internal static class ChangeLogExport
    {
        public static Result Run(ExternalCommandData data, ChangeScope scope)
        {
            if (!Guard.Ready()) return Result.Cancelled;
            var doc = data.Application.ActiveUIDocument?.Document;
            if (doc == null) { TaskDialog.Show("BIMBRIDGE", "Open a model first."); return Result.Cancelled; }
            var tracker = Runtime.Tracker;
            var project = tracker.ProjectIdOf(doc);
            var now = DateTime.UtcNow;
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save change log as",
                FileName = ChangeReport.FileName(project, scope, now.ToLocalTime()),
                DefaultExt = ".md",
                Filter = "Markdown for AI agents (*.md)|*.md",
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = string.IsNullOrEmpty(doc.PathName) || !System.IO.Path.IsPathRooted(doc.PathName)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                    : System.IO.Path.GetDirectoryName(doc.PathName),
            };
            if (dlg.ShowDialog() != true) return Result.Cancelled;
            try
            {
                var md = ChangeReport.Render(tracker.History.Load(project), scope, new ChangeReport.Header
                {
                    ProjectId = project, Title = doc.Title, Revit = data.Application.Application.VersionNumber,
                    Version = Bimbridge.Setup.Updates.Format(UpdateService.Running), NowUtc = now,
                });
                System.IO.File.WriteAllText(dlg.FileName, md, new System.Text.UTF8Encoding(false));
            }
            catch (Exception ex) { TaskDialog.Show("BIMBRIDGE", "Could not save the change log: " + ex.Message); return Result.Failed; }

            var td = new TaskDialog("BIMBRIDGE") { MainInstruction = "Change log saved", MainContent = dlg.FileName + "\n\nAttach this file to your AI conversation." };
            td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Open folder");
            td.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Copy path");
            td.CommonButtons = TaskDialogCommonButtons.Close;
            var r = td.Show();
            try
            {
                if (r == TaskDialogResult.CommandLink1) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + dlg.FileName + "\"");
                else if (r == TaskDialogResult.CommandLink2) System.Windows.Clipboard.SetText(dlg.FileName);
            }
            catch (Exception) { }
            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.ReadOnly)]
    public sealed class AiChangesLogCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements) => ChangeLogExport.Run(data, ChangeScope.Ai);
    }

    [Transaction(TransactionMode.ReadOnly)]
    public sealed class ManualChangesLogCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements) => ChangeLogExport.Run(data, ChangeScope.User);
    }

    [Transaction(TransactionMode.ReadOnly)]
    public sealed class AllChangesLogCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements) => ChangeLogExport.Run(data, ChangeScope.All);
    }
}
