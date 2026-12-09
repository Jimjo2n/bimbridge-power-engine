// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Bimbridge.Addin.Ui;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace Bimbridge.AcadAddin
{
    /// <summary>
    /// AutoCAD control center, built from the same Theme pieces as the Revit windows (header with brand mark, cards, chips, stats),
    /// so both programs look like one product. Three pages: status, activity, help.
    /// </summary>
    internal sealed class AcadCenter
    {
        private readonly Window _w;
        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(20) };
        private Border _pill; private TextBlock _pillText, _sub;
        private string _page = "status";

        public AcadCenter()
        {
            _w = Theme.NewWindow("BIMBRIDGE · AutoCAD", 640, 560);
            var root = new DockPanel();
            var header = Theme.Header("BIMBRIDGE · AutoCAD", "The AI works with your drawings and brings blocks into Revit", out _sub, out _pill, out _pillText);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);
            var tabs = Theme.Segmented(new[] { "Status", "Activity", "Help" }, "Status", v => { _page = v == "Status" ? "status" : v == "Activity" ? "activity" : "help"; Refresh(); });
            tabs.Margin = new Thickness(20, 14, 20, 0);
            DockPanel.SetDock(tabs, Dock.Top);
            root.Children.Add(tabs);
            root.Children.Add(Theme.Scroll(_body));
            _w.Content = root;
        }

        public bool IsLoaded => _w.IsVisible;
        public event System.EventHandler Closed { add => _w.Closed += value; remove => _w.Closed -= value; }

        public void Show(string page)
        {
            _page = page;
            Refresh();
            if (!_w.IsVisible) { try { AcApp.ShowModelessWindow(_w); } catch { _w.Show(); } }
            _w.Activate();
        }

        public void Refresh()
        {
            _body.Children.Clear();
            var paused = AcadRibbon.Paused;
            var sessions = AcadApp.Sessions?.All() ?? new System.Collections.Generic.List<Bimbridge.Engine.Session>();
            Theme.SetPill(_pill, _pillText, paused ? Theme.Red : sessions.Count > 0 ? Theme.Green : Theme.Slate,
                paused ? "AI paused" : sessions.Count > 0 ? "AI connected" : "Waiting for AI", true);
            if (_page == "activity") Activity();
            else if (_page == "help") Help();
            else Status(sessions, paused);
        }

        private void Status(System.Collections.Generic.List<Bimbridge.Engine.Session> sessions, bool paused)
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            var stats = new UniformGrid3();
            stats.Add(Theme.Stat(sessions.Count.ToString(), "agents", "connected now"));
            stats.Add(Theme.Stat(doc == null ? "0" : AcadMarks.Count(doc.Name).ToString(), "blocks", "marked for Revit"));
            stats.Add(Theme.Stat(AcadApp.Config.BlockDynamicCode ? "No" : "Yes", "dynamic C#", AcadApp.Config.BlockDynamicCode ? "blocked" : "allowed"));
            _body.Children.Add(Theme.Card(stats.Panel));
            _body.Children.Add(Theme.Section("Agents", "Who is using this AutoCAD"));
            if (sessions.Count == 0) _body.Children.Add(Theme.Card(Theme.Label("No AI connected. Open Claude or Codex with BIMBRIDGE and ask it to read the drawing.", 13, false, Theme.Muted)));
            foreach (var s in sessions)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(Theme.Dot(Theme.ClientColor(s.ClientName), 10));
                row.Children.Add(new TextBlock { Text = "  " + s.DisplayName, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock { Text = "   " + s.Requests + " requests · " + (s.LastOp ?? "—"), Foreground = Theme.B(Theme.Muted), VerticalAlignment = VerticalAlignment.Center });
                _body.Children.Add(Theme.Card(row, new Thickness(14, 10, 14, 10)));
            }
            _body.Children.Add(Theme.Section("CAD → Revit flow", null));
            var flow = new StackPanel();
            flow.Children.Add(Step("1", "Select blocks and press Send to Revit (or Block → family)."));
            flow.Children.Add(Step("2", "The AI reads the visible geometry, attributes and dynamic state."));
            flow.Children.Add(Step("3", "Revit shows the preview: printed size, insertion point, mapping."));
            flow.Children.Add(Step("4", "You confirm and it is applied as one transaction (Ctrl+Z undoes it)."));
            _body.Children.Add(Theme.Card(flow));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            var p = Theme.Button(paused ? "Resume AI" : "Pause AI", paused ? Theme.Kind.Primary : Theme.Kind.Danger);
            p.Click += (s, e) => AcadRibbon.TogglePause();
            var c = Theme.Button(AcadApp.Config.BlockDynamicCode ? "Allow C#" : "Block C#");
            c.Margin = new Thickness(8, 0, 0, 0);
            c.Click += (s, e) => AcadRibbon.ToggleCsLock();
            buttons.Children.Add(p); buttons.Children.Add(c);
            _body.Children.Add(buttons);
            _body.Children.Add(Theme.FooterNote("Pause is shared with Revit. AutoCAD " + AcadApp.Version + " · add-in " + AcadApp.AddinVersion));
        }

        private static UIElement Step(string n, string text)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(Theme.StepBadge(n));
            row.Children.Add(new TextBlock { Text = "  " + text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            return row;
        }

        private void Activity()
        {
            _body.Children.Add(Theme.Section("Recent activity", "The latest the AI did in this AutoCAD"));
            var items = AcadRibbon.RecentActivity();
            var list = new StackPanel();
            if (items.Count == 0) list.Children.Add(Theme.Label("No activity yet.", 13, false, Theme.Muted));
            foreach (var i in items) list.Children.Add(new TextBlock { Text = i, FontFamily = Theme.Mono, FontSize = 12, Margin = new Thickness(0, 2, 0, 2) });
            _body.Children.Add(Theme.Card(list));
            _body.Children.Add(Theme.FooterNote("Full log: %LOCALAPPDATA%\\Bimbridge\\acad-audit.jsonl"));
        }

        private void Help()
        {
            _body.Children.Add(Theme.Section("What you can ask the AI", null));
            var list = new StackPanel();
            foreach (var t in new[]
            {
                "\"Read the layers, blocks and scales of this drawing.\"",
                "\"Bring the marked blocks into Revit as light fixtures, with a preview.\"",
                "\"Make this block the family's plan symbol (Coarse), without touching the 3D.\"",
                "\"Insert block X on layer E-LITE and set its dynamic state.\"",
                "\"WBLOCK these details and tell me what was left out.\"",
            }) list.Children.Add(new TextBlock { Text = t, Margin = new Thickness(0, 4, 0, 4), TextWrapping = TextWrapping.Wrap });
            _body.Children.Add(Theme.Card(list));
            _body.Children.Add(Theme.FooterNote("Commands: BIMBRIDGE_ESTADO, BIMBRIDGE_PAUSA, BIMBRIDGE_BLOQUEAR_CSHARP, BIMBRIDGE_MARCAR"));
        }

        /// <summary>Three equal columns for the stat row.</summary>
        private sealed class UniformGrid3
        {
            public readonly System.Windows.Controls.Primitives.UniformGrid Panel = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
            public void Add(UIElement e) => Panel.Children.Add(e);
        }
    }
}
