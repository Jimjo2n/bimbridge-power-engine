// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Bimbridge.Engine;
using static Bimbridge.Addin.Ui.Studio.StudioTheme;

namespace Bimbridge.Addin.Ui.Studio
{
    /// <summary>
    /// The Studio pane: a navigation rail (Home, Tools, Queue, CAD → Revit, Activity, Settings) and one page at a time.
    /// It only reads memory state from <see cref="Runtime"/> (never the Revit API), on a 1.5 s timer that runs only while
    /// the pane is visible, and rebuilds the page only when what it shows changed. Actions that need the Revit API go
    /// through <see cref="StudioActions"/>.
    /// </summary>
    internal sealed class StudioPanel : Grid
    {
        private readonly ContentControl _page = new ContentControl { Focusable = false };
        private readonly Dictionary<StudioPage, Border> _nav = new Dictionary<StudioPage, Border>();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        private StudioPage _current = StudioPage.Home;
        private string _shown;
        private string _toolsFilter = "", _toolsCategory;
        private string _activityAgent = "";

        public StudioPanel()
        {
            Background = B(Ground);
            TextElement_SetFont(this);
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Children.Add(BuildRail());
            var scroll = new ScrollViewer { Content = _page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(18, 18, 18, 24), Focusable = false };
            SetColumn(scroll, 1);
            Children.Add(scroll);
            _timer.Tick += (_, __) => Refresh(false);
            IsVisibleChanged += (_, __) => { if (IsVisible) { Refresh(true); _timer.Start(); } else _timer.Stop(); };
        }

        private static void TextElement_SetFont(DependencyObject d)
        {
            System.Windows.Documents.TextElement.SetFontFamily(d, Font);
            System.Windows.Documents.TextElement.SetForeground(d, B(Text));
        }

        public void Navigate(StudioPage page)
        {
            _current = page;
            foreach (var kv in _nav)
            {
                var on = kv.Key == page;
                kv.Value.Background = on ? B(RedSoft) : Brushes.Transparent;
            }
            Refresh(true);
        }

        // ---------------- rail ----------------

        private UIElement BuildRail()
        {
            var rail = new StackPanel { Margin = new Thickness(0, 14, 0, 14), HorizontalAlignment = HorizontalAlignment.Center };
            var mark = Mark(34);
            mark.Margin = new Thickness(0, 0, 0, 18);
            System.Windows.Automation.AutomationProperties.SetName(mark, "BIMBRIDGE");
            rail.Children.Add(mark);
            rail.Children.Add(NavItem(StudioPage.Home, Icons.Glyph.Engine, "Home"));
            rail.Children.Add(NavItem(StudioPage.Tools, Icons.Glyph.Tools, "Tools"));
            rail.Children.Add(NavItem(StudioPage.Queue, Icons.Glyph.Queue, "Change queue"));
            rail.Children.Add(NavItem(StudioPage.Cad, Icons.Glyph.Cad, "CAD to Revit"));
            rail.Children.Add(NavItem(StudioPage.Activity, Icons.Glyph.Activity, "Activity"));
            rail.Children.Add(NavItem(StudioPage.Assistant, Icons.Glyph.Agents, "Assistant"));
            var dock = new DockPanel { Background = B(Rail), LastChildFill = true };
            var bottom = new StackPanel { Margin = new Thickness(0, 0, 0, 14), HorizontalAlignment = HorizontalAlignment.Center };
            bottom.Children.Add(RailButton(Icons.Glyph.Settings, "Settings", () => StudioActions.Run(app => SettingsWindow.Show(app))));
            bottom.Children.Add(RailButton(Icons.Glyph.Help, "How it works", () => StudioActions.Run(app => HelpWindow.Show(app.MainWindowHandle))));
            DockPanel.SetDock(bottom, Dock.Bottom);
            dock.Children.Add(bottom);
            dock.Children.Add(rail);
            return new Border { BorderBrush = B(Edge), BorderThickness = new Thickness(0, 0, 1, 0), Child = dock };
        }

        private UIElement NavItem(StudioPage page, Icons.Glyph glyph, string name)
        {
            var b = RailButton(glyph, name, () => Navigate(page), out var surface);
            _nav[page] = surface;
            if (page == _current) surface.Background = B(RedSoft);
            return b;
        }

        private static UIElement RailButton(Icons.Glyph glyph, string name, Action click) => RailButton(glyph, name, click, out _);

        private static UIElement RailButton(Icons.Glyph glyph, string name, Action click, out Border surface)
        {
            var icon = GlyphTile(glyph, 22, filledTile: false);
            ((Border)icon).Background = Brushes.Transparent;
            surface = new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(11), Child = icon, Margin = new Thickness(0, 3, 0, 3) };
            var s = surface;
            var btn = new Button { Content = surface, Template = Bare(), Cursor = System.Windows.Input.Cursors.Hand, ToolTip = name, FocusVisualStyle = Theme.FocusRingFor(11) };
            System.Windows.Automation.AutomationProperties.SetName(btn, name);
            btn.MouseEnter += (_, __) => { if (s.Background == Brushes.Transparent || s.Background == null) s.Background = B(CardHover); };
            btn.MouseLeave += (_, __) => { if (s.Background is SolidColorBrush sb && sb.Color == CardHover) s.Background = Brushes.Transparent; };
            btn.Click += (_, __) => click();
            return btn;
        }

        // ---------------- state snapshot ----------------

        private sealed class Snap
        {
            public bool Ready, Paused, Hold, CodeBlocked;
            public int Held, Pending;
            public string Doc;
            public List<Session> Sessions = new List<Session>();
            public List<OperationHistory.Record> Recent = new List<OperationHistory.Record>();
            public List<Job> Running = new List<Job>();
            public Color State;
            public string Key()
            {
                return string.Join("|", Ready, Paused, Hold, CodeBlocked, Held, Pending, Doc,
                    string.Join(",", Sessions.Select(s => s.Id)), Recent.Count, Recent.FirstOrDefault()?.JobId, Running.Count);
            }
        }

        private static Snap Take()
        {
            var s = new Snap { Ready = Runtime.Ready };
            if (!s.Ready) { s.State = Theme.Slate; return s; }
            s.Paused = Runtime.Pause.On;
            s.Hold = Runtime.Hold.On || !Runtime.Config.Allows('W');
            s.CodeBlocked = Runtime.BlockDynamicCode;
            s.Held = Runtime.HeldCount;
            s.Doc = Runtime.ActiveDocTitle;
            try { s.Pending = Runtime.Grants?.PendingCount() ?? 0; } catch (Exception) { }
            try { s.Sessions = Runtime.Sessions?.All() ?? new List<Session>(); } catch (Exception) { }
            try
            {
                var ops = Runtime.Operations?.Invoke(null, null);
                if (ops.HasValue) { s.Recent = ops.Value.Recent ?? s.Recent; s.Running = ops.Value.Running ?? s.Running; }
            }
            catch (Exception) { }
            s.State = Icons.LauncherState(s.Paused, s.Held + s.Pending, s.Sessions.Count);
            return s;
        }

        private void Refresh(bool force)
        {
            if (!IsVisible && !force) return;
            Snap s;
            try { s = Take(); } catch (Exception ex) { Runtime.Log("Studio: " + ex.Message); return; }
            var key = _current + "#" + s.Key() + "#" + _toolsFilter + "#" + _toolsCategory + "#" + _activityAgent;
            if (!force && key == _shown) return;
            _shown = key;
            UIElement content;
            try
            {
                switch (_current)
                {
                    case StudioPage.Tools: content = ToolsPage(); break;
                    case StudioPage.Queue: content = QueuePage(s); break;
                    case StudioPage.Cad: content = CadPage(); break;
                    case StudioPage.Activity: content = ActivityPage(s); break;
                    case StudioPage.Assistant: if (_page.Content == AssistantPage.Instance) return; content = AssistantPage.Instance; break;
                    default: content = HomePage(s); break;
                }
            }
            catch (Exception ex)
            {
                Runtime.Log("Studio page: " + ex.Message);
                content = T("This page could not be drawn: " + ex.Message, 13, Muted);
            }
            var first = !(_page.Content is FrameworkElement old) || !Equals(old.Tag, _current);
            if (content is FrameworkElement fe) fe.Tag = _current;
            _page.Content = content;
            if (first) Theme.Enter(content);
        }

        // ---------------- shared pieces ----------------

        private static UIElement Header(string eyebrow, string title, params UIElement[] actions)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 16) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var left = new StackPanel();
            left.Children.Add(T(eyebrow.ToUpperInvariant(), 10.5, Red, mono: true));
            var h = T(title, 22, Text, bold: true);
            h.Margin = new Thickness(0, 3, 0, 0);
            left.Children.Add(h);
            g.Children.Add(left);
            var right = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var a in actions) { if (a is FrameworkElement f) f.Margin = new Thickness(8, 4, 0, 4); right.Children.Add(a); }
            Grid.SetColumn(right, 1);
            g.Children.Add(right);
            return g;
        }

        /// <summary>Uniform grid of cards that wraps from <paramref name="columns"/> down to 1 as the pane narrows.</summary>
        private static UIElement Cells(int columns, double minWidth, params UIElement[] items)
        {
            var grid = new UniformGrid { Columns = columns };
            foreach (var i in items) { if (i is FrameworkElement f) f.Margin = new Thickness(0, 0, 10, 10); grid.Children.Add(i); }
            var host = new Border { Child = grid, Margin = new Thickness(0, 0, -10, 0) };
            host.SizeChanged += (_, e) => grid.Columns = Math.Max(1, Math.Min(columns, (int)(e.NewSize.Width / minWidth)));
            return host;
        }

        private static UIElement Stat(string label, string value, string note, Color accent)
        {
            var p = new StackPanel();
            p.Children.Add(Label(label));
            var v = T(value, 24, accent == Text ? Text : accent, bold: true, mono: true);
            v.TextWrapping = TextWrapping.NoWrap;
            p.Children.Add(v);
            if (note != null) p.Children.Add(T(note, 11.5, Muted));
            return CardBox(p);
        }

        private static UIElement Chip(string text, bool on, Action click)
        {
            var label = T(text, 12, on ? Colors.White : Muted, bold: on);
            label.TextWrapping = TextWrapping.NoWrap;
            var border = new Border { Background = B(on ? Red : Card), BorderBrush = B(on ? Red : Edge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 5, 12, 5), Child = label, Margin = new Thickness(0, 0, 6, 6) };
            var b = new Button { Content = border, Template = Bare(), Cursor = System.Windows.Input.Cursors.Hand, FocusVisualStyle = Theme.FocusRingFor(14) };
            System.Windows.Automation.AutomationProperties.SetName(b, text);
            b.Click += (_, __) => click();
            return b;
        }

        private static string Plural(int n, string one, string many) => n.ToString("N0", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

        // ---------------- Home ----------------

        private UIElement HomePage(Snap s)
        {
            var root = new StackPanel();
            if (!s.Ready)
            {
                root.Children.Add(Header("BIMBRIDGE · Power Engine", "BIMBRIDGE is turned off"));
                root.Children.Add(CardBox(T("Check %APPDATA%\\Bimbridge\\config.json (enabled) or the log %LOCALAPPDATA%\\Bimbridge\\addin.log.", 13, Muted)));
                return root;
            }
            var waiting = s.Held + s.Pending;
            var title = s.Paused ? "The AI is paused"
                : waiting > 0 ? Plural(waiting, "item needs", "items need") + " your review"
                : s.Sessions.Count == 0 ? "Waiting for an AI to connect"
                : "Everything is in order";
            var actions = new List<UIElement> { Btn(s.Paused ? "Resume AI" : "Pause AI", Runtime.TogglePause) };
            if (s.Held > 0) actions.Add(Btn("Review " + Plural(s.Held, "change", "changes"), () => Navigate(StudioPage.Queue), primary: true));
            else if (s.Pending > 0) actions.Add(Btn("Authorize " + s.Pending, () => StudioActions.Run(_ => AuthorizeCommand.Run()), primary: true));
            root.Children.Add(Header("BIMBRIDGE · Power Engine", title, actions.ToArray()));

            // State strip
            var strip = new DockPanel();
            var badge = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), Background = B(Icons.TileFill), BorderBrush = B(s.State == Theme.Slate ? EdgeStrong : Red), BorderThickness = new Thickness(1), Child = Mark(30, s.State == Theme.Slate), Margin = new Thickness(0, 0, 14, 0) };
            strip.Children.Add(badge);
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(Dot(s.State, 9));
            var stateText = T(s.State == Icons.StateReady ? "Ready" : s.State == Icons.StateWaiting ? "Waiting for you" : s.State == Icons.StatePaused ? "Paused" : "No AI connected", 15, Text, bold: true);
            stateText.Margin = new Thickness(8, 0, 0, 0);
            line.Children.Add(stateText);
            info.Children.Add(line);
            info.Children.Add(T((s.Doc ?? "No model open") + " · Revit " + Runtime.RevitVersion + " · mode " + (s.Hold ? "Hold" : "Live") + " · C# " + (s.CodeBlocked ? "blocked" : "allowed"), 12, Muted));
            strip.Children.Add(info);
            root.Children.Add(new Border { Background = Tint(s.State, 0x14), BorderBrush = Tint(s.State, 0x55), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 12), Child = strip });

            // Flow infographic
            var flow = new StackPanel();
            var fh = new DockPanel();
            var live = T(s.Sessions.Count > 0 && !s.Paused ? "● live" : "● idle", 11, s.Sessions.Count > 0 && !s.Paused ? Green : Faint, mono: true);
            DockPanel.SetDock(live, Dock.Right);
            fh.Children.Add(live);
            fh.Children.Add(Label("How every request flows"));
            flow.Children.Add(fh);
            flow.Children.Add(new Viewbox { Child = FlowDiagram(s), Stretch = Stretch.Uniform, MaxHeight = 190 });
            var flowCard = CardBox(flow);
            flowCard.Margin = new Thickness(0, 0, 0, 12);
            root.Children.Add(flowCard);

            // Figures
            var done = s.Recent.Count(r => r.State == JobStatus.Done);
            root.Children.Add(Cells(4, 140,
                Stat("Agents", s.Sessions.Count.ToString(CultureInfo.InvariantCulture), s.Sessions.Count == 0 ? "none connected" : "one write queue", Text),
                Stat("Queue", s.Held.ToString(CultureInfo.InvariantCulture), s.Held == 0 ? "nothing waiting" : "waiting for you", s.Held > 0 ? Red : Text),
                Stat("Recent ops", s.Recent.Count.ToString(CultureInfo.InvariantCulture), done + " completed", Text),
                Stat("Running", s.Running.Count.ToString(CultureInfo.InvariantCulture), s.Running.Count == 0 ? "idle" : "in progress", s.Running.Count > 0 ? Amber : Text)));

            // Agents + quick actions
            var agents = new StackPanel();
            agents.Children.Add(Label("Agents"));
            if (s.Sessions.Count == 0) agents.Children.Add(T("Connect Claude or Codex: they appear here with their name and what they are doing.", 12.5, Muted));
            foreach (var a in s.Sessions.Take(6))
            {
                var c = AgentColor(a.ClientName);
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                var av = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(9), Background = Tint(c, 0x30), Child = new TextBlock { Text = Theme.ClientName(a.ClientName).Substring(0, 1), Foreground = B(c), FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, Margin = new Thickness(0, 0, 10, 0) };
                row.Children.Add(av);
                var who = new StackPanel();
                who.Children.Add(T(a.DisplayName, 13, Text, bold: true));
                var job = s.Running.FirstOrDefault(j => j.SessionId == a.Id);
                who.Children.Add(T(job != null ? "Running " + job.Kind : Theme.ClientName(a.ClientName) + " · connected", 11.5, Muted));
                row.Children.Add(who);
                agents.Children.Add(row);
            }
            var quick = new StackPanel();
            quick.Children.Add(Label("Quick actions"));
            quick.Children.Add(Quick(Icons.Glyph.Tools, "All tools", "83 typed operations", () => Navigate(StudioPage.Tools)));
            quick.Children.Add(Quick(Icons.Glyph.Cad, "CAD → Revit", "Blocks to families", () => Navigate(StudioPage.Cad)));
            quick.Children.Add(Quick(Icons.Glyph.Authorize, "Authorize tasks", s.Pending == 0 ? "No requests" : Plural(s.Pending, "request", "requests"), () => StudioActions.Run(_ => AuthorizeCommand.Run())));
            quick.Children.Add(Quick(Icons.Glyph.Mode, "Mode: " + (s.Hold ? "Hold" : "Live"), s.Hold ? "Changes wait in the queue" : "Approved changes apply now", Runtime.ToggleHold));
            root.Children.Add(Cells(2, 240, CardBox(agents), CardBox(quick)));
            return root;
        }

        private static UIElement Quick(Icons.Glyph g, string title, string note, Action click)
        {
            var row = new DockPanel();
            var tile = GlyphTile(g, 30);
            tile.Margin = new Thickness(0, 0, 10, 0);
            row.Children.Add(tile);
            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            txt.Children.Add(T(title, 13, Text, bold: true));
            txt.Children.Add(T(note, 11.5, Muted));
            row.Children.Add(txt);
            var surface = new Border { Background = B(CardHover), CornerRadius = new CornerRadius(10), Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 6), Child = row };
            var b = new Button { Content = surface, Template = Bare(), Cursor = System.Windows.Input.Cursors.Hand, FocusVisualStyle = Theme.FocusRingFor(10), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            System.Windows.Automation.AutomationProperties.SetName(b, title);
            b.Click += (_, __) => { try { click(); } catch (Exception ex) { Runtime.Log("Studio: " + ex.Message); } };
            Theme.Pressable(b, 0.99);
            return b;
        }

        /// <summary>
        /// Agents → Bridge → C# / Rust / Python → Revit, drawn on a 760×180 canvas. While an AI is connected and not paused, a dot
        /// runs along each line (state indication); with reduced motion, or idle, the diagram is still.
        /// </summary>
        private static UIElement FlowDiagram(Snap s)
        {
            var c = new Canvas { Width = 760, Height = 176 };
            var line = B(EdgeStrong);
            string[] paths =
            {
                "M118,48 C190,48 190,88 262,88", "M118,128 C190,128 190,88 262,88",
                "M392,88 C440,88 440,32 488,32", "M392,88 L488,88", "M392,88 C440,88 440,144 488,144", "M610,88 L650,88",
            };
            foreach (var d in paths) c.Children.Add(new Path { Data = Geometry.Parse(d), Stroke = line, StrokeThickness = 1.4 });
            var claude = s.Sessions.Any(x => Theme.ClientName(x.ClientName) == "Claude");
            var codex = s.Sessions.Any(x => Theme.ClientName(x.ClientName) == "Codex");
            Node(c, 8, 26, 110, 44, claude ? Claude : Faint, "Claude", claude ? "connected" : "offline", true);
            Node(c, 8, 106, 110, 44, codex ? Codex : Faint, "Codex", codex ? "connected" : "offline", true);
            Node(c, 262, 56, 130, 64, Red, "Bridge MCP", "one write queue", false);
            Node(c, 488, 12, 122, 40, Pink, "C#", "Revit API", false);
            Node(c, 488, 68, 122, 40, Pink, "RS", "geometry", false);
            Node(c, 488, 124, 122, 40, Pink, "PY", "PDF / DOCX", false);
            Node(c, 650, 56, 104, 64, RevitBlue, "Revit", "main thread", false);
            if (s.Sessions.Count > 0 && !s.Paused && !Theme.ReducedMotion)
            {
                var colors = new[] { Claude, Codex, Red, Red, Red, Pink };
                for (var i = 0; i < paths.Length; i++)
                {
                    if (i == 0 && !claude || i == 1 && !codex) continue;
                    Pulse(c, paths[i], colors[i], 1.6 + 0.35 * i, 0.3 * i);
                }
            }
            return c;
        }

        private static void Node(Canvas c, double x, double y, double w, double h, Color accent, string title, string sub, bool agent)
        {
            var p = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Orientation = agent ? Orientation.Horizontal : Orientation.Vertical, HorizontalAlignment = agent ? HorizontalAlignment.Left : HorizontalAlignment.Center };
            if (agent) p.Children.Add(new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Background = B(accent), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var tt = T(title, 12.5, agent ? Text : accent == Pink ? Pink : Text, bold: true, mono: accent == Pink);
            tt.TextAlignment = agent ? TextAlignment.Left : TextAlignment.Center;
            t.Children.Add(tt);
            var st = T(sub, 10.5, Muted);
            st.TextAlignment = tt.TextAlignment;
            t.Children.Add(st);
            p.Children.Add(t);
            var box = new Border { Width = w, Height = h, CornerRadius = new CornerRadius(10), Background = B(Card), BorderBrush = Tint(accent, 0xB0), BorderThickness = new Thickness(1), Padding = new Thickness(10, 0, 10, 0), Child = p };
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, y);
            c.Children.Add(box);
        }

        private static void Pulse(Canvas c, string data, Color color, double seconds, double delay)
        {
            var dot = new Ellipse { Width = 7, Height = 7, Fill = B(color), Opacity = 0 };
            var move = new TranslateTransform();
            dot.RenderTransform = move;
            c.Children.Add(dot);
            var geo = PathGeometry.CreateFromGeometry(Geometry.Parse(data));
            geo.Freeze();
            var dur = new Duration(TimeSpan.FromSeconds(seconds));
            var begin = TimeSpan.FromSeconds(delay);
            var ax = new DoubleAnimationUsingPath { PathGeometry = geo, Source = PathAnimationSource.X, Duration = dur, RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin };
            var ay = new DoubleAnimationUsingPath { PathGeometry = geo, Source = PathAnimationSource.Y, Duration = dur, RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin };
            var fade = new DoubleAnimationUsingKeyFrames { Duration = dur, RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin };
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.12)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.88)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            Canvas.SetLeft(dot, -3.5);
            Canvas.SetTop(dot, -3.5);
            move.BeginAnimation(TranslateTransform.XProperty, ax);
            move.BeginAnimation(TranslateTransform.YProperty, ay);
            dot.BeginAnimation(OpacityProperty, fade);
        }

        // ---------------- Tools ----------------

        private sealed class Category
        {
            public string Name, Note;
            public Icons.Glyph Glyph;
            public Color Color;
            public Func<string, bool> Has;
        }

        // Each typed plan operation falls in exactly one category (the first that matches); "Other" catches new ones.
        private static readonly Category[] Categories =
        {
            new Category { Name = "Views & sheets", Note = "Views, sheets, templates, filters, schedules", Glyph = Icons.Glyph.Sheets, Color = Color.FromRgb(0xC9, 0xA7, 0xFF), Has = k => k.StartsWith("view") || k.StartsWith("sheet") || k.StartsWith("viewport") || k == "schedule_create" || k == "revision_create" },
            new Category { Name = "Tags & annotation", Note = "Tags, text, details, dimensions, legends", Glyph = Icons.Glyph.Copy, Color = Color.FromRgb(0xFF, 0xB7, 0xC0), Has = k => k.StartsWith("tag") || k.StartsWith("text_note") || k.StartsWith("detail") || k.StartsWith("legend") || k == "dimension" || k == "filled_region" || k == "annotation_rebind" || k == "line_style_create" },
            new Category { Name = "MEP", Note = "Ducts, pipes, conduit, circuits, routing", Glyph = Icons.Glyph.Engine, Color = Color.FromRgb(0xFF, 0x20, 0x3C), Has = k => k.StartsWith("duct") || k.StartsWith("pipe") || k.StartsWith("conduit") || k.StartsWith("circuit") || k.StartsWith("cable") || k.StartsWith("mep") },
            new Category { Name = "Groups & assemblies", Note = "Groups, variants, assemblies, parts", Glyph = Icons.Glyph.Tools, Color = Color.FromRgb(0x7F, 0xB0, 0xE8), Has = k => k.StartsWith("group") || k == "ungroup" || k == "assembly_create" || k == "parts_create" },
            new Category { Name = "Parameters & data", Note = "Values, types, shared parameters, units", Glyph = Icons.Glyph.Mode, Color = Color.FromRgb(0x2B, 0xD6, 0x7B), Has = k => k.StartsWith("set_param") || k == "set_values" || k == "change_type" || k == "set_type_param" || k == "shared_param_bind" || k == "color_by_param" || k == "text_replace" || k == "units_set" },
            new Category { Name = "Worksets & project", Note = "Worksets, purge, materials, types", Glyph = Icons.Glyph.Agents, Color = Color.FromRgb(0x5E, 0xE0, 0xA8), Has = k => k.Contains("workset") || k == "purge" || k == "material_create" || k == "type_duplicate" },
            new Category { Name = "Place & edit", Note = "Place, move, copy, rotate, heights", Glyph = Icons.Glyph.Lights, Color = Color.FromRgb(0xFF, 0x9F, 0x5C), Has = k => k == "place" || k == "place_grid" || k == "move" || k == "rotate" || k == "mirror" || k == "copy" || k == "delete" || k == "copy_from_doc" || k.StartsWith("set_") || k == "snap_to_surface" },
            new Category { Name = "Model & structure", Note = "Levels, grids, walls, floors, rebar", Glyph = Icons.Glyph.Cad, Color = Color.FromRgb(0xF5, 0xC7, 0x6A), Has = k => true },
        };

        private static Category CategoryOf(string kind) => Categories.First(c => c.Has(kind ?? ""));

        private UIElement ToolsPage()
        {
            var root = new StackPanel();
            var all = OpCatalog.All;
            root.Children.Add(Header("Tools · " + all.Count + " typed operations", "What do you want to do in the model?"));

            var search = new TextBox { Text = _toolsFilter, FontSize = 13.5, Foreground = B(Text), Background = Brushes.Transparent, BorderThickness = new Thickness(0), CaretBrush = B(Red), VerticalContentAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(search, "Search operations");
            var hint = T("Search: tag, sheet, conduit, workset…", 13, Faint);
            hint.IsHitTestVisible = false;
            hint.Visibility = string.IsNullOrEmpty(_toolsFilter) ? Visibility.Visible : Visibility.Collapsed;
            var sg = new Grid();
            sg.Children.Add(hint);
            sg.Children.Add(search);
            var searchBox = new Border { Background = B(Card), BorderBrush = B(EdgeStrong), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 12), Child = sg };
            search.TextChanged += (_, __) =>
            {
                _toolsFilter = search.Text ?? "";
                hint.Visibility = _toolsFilter.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                var caret = search.CaretIndex;
                Refresh(true);
                // Keep typing in the rebuilt box.
                Dispatcher.BeginInvoke(new Action(() => FocusSearch(caret)), DispatcherPriority.Input);
            };
            searchBox.Tag = "search";
            root.Children.Add(searchBox);

            var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            chips.Children.Add(Chip("All", _toolsCategory == null, () => { _toolsCategory = null; Refresh(true); }));
            foreach (var cat in Categories)
            {
                var n = cat.Name;
                chips.Children.Add(Chip(n, _toolsCategory == n, () => { _toolsCategory = _toolsCategory == n ? null : n; Refresh(true); }));
            }
            root.Children.Add(chips);

            var f = _toolsFilter.Trim();
            var matches = all.Where(i => f.Length == 0
                    || i.Kind.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0
                    || (i.Name ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0
                    || (i.Help ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            if (_toolsCategory == null && f.Length == 0)
            {
                // Category board: count, share bar and examples.
                var max = Categories.Max(c => all.Count(i => CategoryOf(i.Kind) == c));
                var tiles = Categories.Select(cat =>
                {
                    var ops = all.Where(i => CategoryOf(i.Kind) == cat).ToList();
                    var p = new StackPanel();
                    var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                    var count = T(ops.Count.ToString(CultureInfo.InvariantCulture), 22, cat.Color, bold: true, mono: true);
                    DockPanel.SetDock(count, Dock.Right);
                    top.Children.Add(count);
                    top.Children.Add(GlyphTile(cat.Glyph, 36, cat.Color));
                    p.Children.Add(top);
                    p.Children.Add(T(cat.Name, 14, Text, bold: true));
                    var note = T(cat.Note, 11.5, Muted);
                    note.Margin = new Thickness(0, 2, 0, 10);
                    p.Children.Add(note);
                    p.Children.Add(Bar(max == 0 ? 0 : ops.Count / (double)max, cat.Color, 4));
                    var surface = CardBox(p);
                    var b = new Button { Content = surface, Template = Bare(), Cursor = System.Windows.Input.Cursors.Hand, FocusVisualStyle = Theme.FocusRingFor(12) };
                    System.Windows.Automation.AutomationProperties.SetName(b, cat.Name + ", " + ops.Count + " operations");
                    var name = cat.Name;
                    b.Click += (_, __) => { _toolsCategory = name; Refresh(true); };
                    b.MouseEnter += (_, __) => surface.BorderBrush = B(EdgeStrong);
                    b.MouseLeave += (_, __) => surface.BorderBrush = B(Edge);
                    Theme.Pressable(b, 0.99);
                    return (UIElement)b;
                }).ToArray();
                root.Children.Add(Cells(4, 170, tiles));
                root.Children.Add(T("Plus documents (PDF/DOCX), lighting studies, QC checks, exports and CAD → Revit, available to the AI through the same connection.", 12, Faint));
                return root;
            }

            if (_toolsCategory != null) matches = matches.Where(i => CategoryOf(i.Kind).Name == _toolsCategory).ToList();
            root.Children.Add(T(Plural(matches.Count, "operation", "operations"), 12, Muted));
            var list = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var op in matches)
            {
                var cat = CategoryOf(op.Kind);
                var row = new DockPanel();
                var copy = Btn("Copy request", () =>
                {
                    try { Clipboard.SetText("Using BIMBRIDGE (" + op.Kind + "): " + (op.Help ?? op.Name)); }
                    catch (Exception ex) { Runtime.Log("Studio clipboard: " + ex.Message); }
                }, automation: "Copy a request for " + op.Name);
                copy.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(copy, Dock.Right);
                row.Children.Add(copy);
                var tile = GlyphTile(cat.Glyph, 30, cat.Color);
                tile.Margin = new Thickness(0, 0, 12, 0);
                tile.VerticalAlignment = VerticalAlignment.Top;
                row.Children.Add(tile);
                var txt = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                var name = new StackPanel { Orientation = Orientation.Horizontal };
                name.Children.Add(T(op.Name, 13.5, Text, bold: true));
                var kind = T(op.Kind, 11, cat.Color, mono: true);
                kind.Margin = new Thickness(8, 2, 0, 0);
                name.Children.Add(kind);
                if (op.Creates) { var cr = T("creates", 10.5, Green, mono: true); cr.Margin = new Thickness(8, 2, 0, 0); name.Children.Add(cr); }
                txt.Children.Add(name);
                txt.Children.Add(T(op.Help, 12, Muted));
                row.Children.Add(txt);
                var card = CardBox(row, new Thickness(12));
                card.Margin = new Thickness(0, 0, 0, 8);
                list.Children.Add(card);
            }
            root.Children.Add(list);
            return root;
        }

        private void FocusSearch(int caret)
        {
            if (!(_page.Content is StackPanel sp)) return;
            var box = sp.Children.OfType<Border>().FirstOrDefault(b => Equals(b.Tag, "search"));
            if (box?.Child is Grid g && g.Children.OfType<TextBox>().FirstOrDefault() is TextBox tb)
            {
                tb.Focus();
                tb.CaretIndex = Math.Min(caret, tb.Text.Length);
            }
        }

        // ---------------- Queue ----------------

        private UIElement QueuePage(Snap s)
        {
            var root = new StackPanel();
            var held = new List<Plan>();
            try { if (Runtime.Ready && Runtime.ActiveDocKey != null) held = Runtime.Plans.Held(Runtime.ActiveDocKey); } catch (Exception ex) { Runtime.Log("Studio queue: " + ex.Message); }
            var title = held.Count == 0 ? "Nothing is waiting" : Plural(held.Count, "change waits", "changes wait") + " for you";
            root.Children.Add(Header("Change queue · mode " + (s.Hold ? "Hold" : "Live"), title,
                Btn(s.Hold ? "Switch to Live" : "Switch to Hold", Runtime.ToggleHold),
                Btn(held.Count == 0 ? "Open queue" : "Review and apply", () => StudioActions.Run(app => QueueCommand.Open(app)), primary: held.Count > 0)));

            if (held.Count == 0)
            {
                var p = new StackPanel();
                p.Children.Add(T(s.Hold ? "Hold mode is on: what the AI proposes lands here and the model is not touched until you apply it." : "Live mode: approved changes apply immediately. Switch to Hold to review them here first.", 13, Muted));
                root.Children.Add(CardBox(p, new Thickness(16)));
                return root;
            }

            // Impact infographic: new / modified / deleted across every held plan.
            int created = 0, deleted = 0, modified = 0;
            foreach (var e in held.SelectMany(p => p.Entries))
            {
                if (string.Equals(e.Op, "delete", StringComparison.OrdinalIgnoreCase)) deleted++;
                else if (OpCatalog.ByKind.TryGetValue(e.Op ?? "", out var info) && info.Creates) created++;
                else modified++;
            }
            var total = Math.Max(1, created + deleted + modified);
            var impact = new StackPanel();
            impact.Children.Add(Label("Expected impact"));
            impact.Children.Add(Cells(3, 90,
                Figure("+" + created, "new", Green), Figure(modified.ToString(CultureInfo.InvariantCulture), "modified", Amber), Figure(deleted.ToString(CultureInfo.InvariantCulture), "deleted", deleted > 0 ? Red : Text)));
            var bar = new Grid { Height = 8, Margin = new Thickness(0, 4, 0, 8) };
            void Seg(int n, Color c) { if (n <= 0) return; bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(n, GridUnitType.Star) }); var b = new Border { Background = B(c) }; Grid.SetColumn(b, bar.ColumnDefinitions.Count - 1); bar.Children.Add(b); }
            Seg(created, Green); Seg(modified, Amber); Seg(deleted, Red);
            impact.Children.Add(new Border { CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = bar });
            impact.Children.Add(T("Each plan is one transaction: one Ctrl+Z undoes it. Nothing is saved or synced.", 12, Muted));
            var impactCard = CardBox(impact, new Thickness(16));
            impactCard.Margin = new Thickness(0, 0, 0, 12);
            root.Children.Add(impactCard);

            foreach (var p in held)
            {
                var c = AgentColor(p.Client ?? p.SessionId);
                var row = new DockPanel();
                row.Children.Add(new Border { Width = 6, CornerRadius = new CornerRadius(3), Background = B(c), Margin = new Thickness(0, 0, 12, 0) });
                var txt = new StackPanel();
                txt.Children.Add(T(string.IsNullOrWhiteSpace(p.Summary) ? Plural(p.Entries.Count, "change", "changes") : p.Summary, 13.5, Text, bold: true));
                var kinds = p.Entries.GroupBy(e => OpCatalog.NameOf(e.Op)).Select(g => g.Count() + "× " + g.Key).Take(4);
                txt.Children.Add(T(Theme.ClientName(p.Client ?? p.SessionId) + " · " + string.Join(" · ", kinds) + " · " + Theme.Ago(p.HeldUtc ?? p.CreatedUtc), 12, Muted));
                row.Children.Add(txt);
                var card = CardBox(row, new Thickness(12));
                card.Margin = new Thickness(0, 0, 0, 8);
                root.Children.Add(card);
            }
            return root;
        }

        private static UIElement Figure(string value, string label, Color c)
        {
            var p = new StackPanel();
            var v = T(value, 22, c, bold: true, mono: true);
            v.TextWrapping = TextWrapping.NoWrap;
            p.Children.Add(v);
            p.Children.Add(T(label, 11.5, Muted));
            return p;
        }

        // ---------------- CAD → Revit ----------------

        private static UIElement CadPage()
        {
            var root = new StackPanel();
            root.Children.Add(Header("CAD → Revit", "From an AutoCAD block to a Revit family",
                Btn("Open CAD → Revit", () => StudioActions.Run(app => CadWindow.Show(app.MainWindowHandle)), primary: true)));

            var steps = new (string N, string Title, string Text, Color C)[]
            {
                ("01", "Pick the block", "From a linked DWG or from AutoCAD with Send to Revit.", Color.FromRgb(0xF5, 0xC7, 0x6A)),
                ("02", "Check the preview", "Print size and insertion point before anything is created.", Pink),
                ("03", "Map the layers", "Each layer becomes a subcategory of symbolic lines.", Pink),
                ("04", "Create the family", "Coarse shows the symbol, Fine the equipment. It enters the queue.", Red),
            };
            var cells = steps.Select(st =>
            {
                var p = new StackPanel();
                p.Children.Add(T(st.N, 12, st.C, bold: true, mono: true));
                var t = T(st.Title, 14, Text, bold: true);
                t.Margin = new Thickness(0, 6, 0, 4);
                p.Children.Add(t);
                p.Children.Add(T(st.Text, 12, Muted));
                p.Children.Add(new Border { Height = 3, CornerRadius = new CornerRadius(2), Background = B(st.C), Margin = new Thickness(0, 12, 0, 0) });
                return (UIElement)CardBox(p, new Thickness(14));
            }).ToArray();
            root.Children.Add(Cells(4, 160, cells));

            // Visual: block → Coarse / Fine
            var vis = new Canvas { Width = 640, Height = 170 };
            void Frame(double x, Color edge, string label, bool fine, bool cad)
            {
                var b = new Border { Width = 170, Height = 150, CornerRadius = new CornerRadius(10), Background = B(cad ? Color.FromRgb(0x0B, 0x0B, 0x0C) : Rail), BorderBrush = B(edge), BorderThickness = new Thickness(1) };
                Canvas.SetLeft(b, x); Canvas.SetTop(b, 10); vis.Children.Add(b);
                var lbl = T(label, 10.5, edge, mono: true); Canvas.SetLeft(lbl, x + 10); Canvas.SetTop(lbl, 18); vis.Children.Add(lbl);
                var stroke = B(edge);
                vis.Children.Add(Shape("M" + (x + 40) + ",50 h90 v80 h-90 Z", stroke));
                if (fine || cad) { vis.Children.Add(new Ellipse { Width = 50, Height = 50, Stroke = stroke, StrokeThickness = 1.5, Margin = new Thickness(x + 60, 65, 0, 0) }); vis.Children.Add(Shape("M" + (x + 60) + ",90 h50 M" + (x + 85) + ",65 v50", stroke)); }
                else vis.Children.Add(Shape("M" + (x + 40) + ",50 l90,80 M" + (x + 130) + ",50 l-90,80", stroke));
                if (fine || cad) { var ins = new Ellipse { Width = 7, Height = 7, Fill = B(Red), Margin = new Thickness(x + 36.5, 126.5, 0, 0) }; vis.Children.Add(ins); }
            }
            Frame(0, Color.FromRgb(0xF5, 0xC7, 0x6A), "DWG BLOCK", false, true);
            vis.Children.Add(Shape("M182,85 H262 M254,78 L262,85 L254,92", B(Red)));
            Frame(270, Muted, "COARSE · SYMBOL", false, false);
            Frame(460, Color.FromRgb(0xFF, 0x66, 0x76), "FINE · EQUIPMENT", true, false);
            var visCard = CardBox(new Viewbox { Child = vis, MaxHeight = 190 }, new Thickness(16));
            visCard.Margin = new Thickness(0, 0, 0, 12);
            root.Children.Add(visCard);
            root.Children.Add(T("You can also ask the AI directly: \"bring the selected AutoCAD block into Revit as a lighting family\". Every transfer is previewed and queued.", 12, Faint));
            return root;
        }

        private static Path Shape(string data, Brush stroke) => new Path { Data = Geometry.Parse(data), Stroke = stroke, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };

        // ---------------- Activity ----------------

        private UIElement ActivityPage(Snap s)
        {
            var root = new StackPanel();
            root.Children.Add(Header("Activity & engine", "Who did what, and how fast"));
            var recent = s.Recent;
            var filtered = string.IsNullOrEmpty(_activityAgent) ? recent
                : _activityAgent == "failed" ? recent.Where(r => r.State == JobStatus.Error || r.State == JobStatus.Cancelled).ToList()
                : recent.Where(r => AgentOf(r) == _activityAgent).ToList();

            var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            chips.Children.Add(Chip("All", _activityAgent == "", () => { _activityAgent = ""; Refresh(true); }));
            chips.Children.Add(Chip("Claude", _activityAgent == "Claude", () => { _activityAgent = "Claude"; Refresh(true); }));
            chips.Children.Add(Chip("Codex", _activityAgent == "Codex", () => { _activityAgent = "Codex"; Refresh(true); }));
            chips.Children.Add(Chip("Failed", _activityAgent == "failed", () => { _activityAgent = "failed"; Refresh(true); }));
            root.Children.Add(chips);

            var ms = recent.Where(r => r.Ms > 0).Select(r => r.Ms).ToList();
            var avg = ms.Count == 0 ? "–" : ((long)ms.Average()).ToString("N0", CultureInfo.InvariantCulture);
            var ok = recent.Count == 0 ? "–" : (100 * recent.Count(r => r.State == JobStatus.Done) / recent.Count) + "%";
            var claude = recent.Count(r => AgentOf(r) == "Claude");
            var codex = recent.Count(r => AgentOf(r) == "Codex");
            root.Children.Add(Cells(4, 140,
                Stat("Average time", avg, ms.Count == 0 ? "no data yet" : "ms per operation", Text),
                Stat("Success", ok, Plural(recent.Count, "recent operation", "recent operations"), Green),
                ShareCard(claude, codex),
                Stat("Running", s.Running.Count.ToString(CultureInfo.InvariantCulture), s.Running.Count == 0 ? "idle" : string.Join(", ", s.Running.Take(2).Select(j => j.Kind)), s.Running.Count > 0 ? Amber : Text)));

            var table = new StackPanel();
            table.Children.Add(Label("Recent operations"));
            if (filtered.Count == 0) table.Children.Add(T("Nothing to show yet. Every request the AI makes appears here.", 12.5, Muted));
            foreach (var r in filtered.Take(25))
            {
                var g = new Grid { Margin = new Thickness(0, 0, 0, 0) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
                var when = T(r.CreatedUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), 11.5, Faint, mono: true);
                g.Children.Add(when);
                var agent = AgentOf(r);
                var ac = agent == "Claude" ? Claude : agent == "Codex" ? Codex : Muted;
                var av = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(6), Background = Tint(ac, 0x30), Child = new TextBlock { Text = agent.Substring(0, 1), Foreground = B(ac), FontSize = 10.5, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
                Grid.SetColumn(av, 1); g.Children.Add(av);
                var kind = T(r.Kind + (string.IsNullOrEmpty(r.Task) ? "" : " · " + r.Task), 12, Pink, mono: true);
                kind.TextWrapping = TextWrapping.NoWrap;
                Grid.SetColumn(kind, 2); g.Children.Add(kind);
                var sc = r.State == JobStatus.Done ? Green : r.State == JobStatus.Error ? Red : Amber;
                var st = T("● " + StateWord(r.State), 12, sc);
                st.TextWrapping = TextWrapping.NoWrap;
                Grid.SetColumn(st, 3); g.Children.Add(st);
                var dur = T(r.Ms > 0 ? r.Ms.ToString("N0", CultureInfo.InvariantCulture) + " ms" : "", 11.5, Muted, mono: true);
                dur.TextAlignment = TextAlignment.Right;
                Grid.SetColumn(dur, 4); g.Children.Add(dur);
                table.Children.Add(new Border { BorderBrush = B(Edge), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 8, 0, 8), Child = g, ToolTip = r.Error });
            }
            var tableCard = CardBox(table, new Thickness(16, 14, 16, 8));
            tableCard.Margin = new Thickness(0, 0, 0, 12);
            root.Children.Add(tableCard);

            // Engine figures (memory only): the first numeric values the engine reports.
            var diag = new Dictionary<string, object>();
            try { diag = Runtime.EngineDiagnostics?.Invoke() ?? diag; } catch (Exception) { }
            var nums = diag.Where(kv => kv.Value is long || kv.Value is int || kv.Value is double).Take(8).ToList();
            if (nums.Count > 0)
            {
                var eng = new StackPanel();
                eng.Children.Add(Label("Power Engine"));
                var max = nums.Max(kv => Math.Abs(Convert.ToDouble(kv.Value, CultureInfo.InvariantCulture)));
                foreach (var kv in nums)
                {
                    var v = Convert.ToDouble(kv.Value, CultureInfo.InvariantCulture);
                    var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                    var val = T(v.ToString("N0", CultureInfo.InvariantCulture), 11.5, Muted, mono: true);
                    DockPanel.SetDock(val, Dock.Right);
                    row.Children.Add(val);
                    row.Children.Add(T(kv.Key.Replace('_', ' '), 12, Text));
                    eng.Children.Add(row);
                    var bar = Bar(max <= 0 ? 0 : Math.Abs(v) / max, Red, 5);
                    bar.Margin = new Thickness(0, 0, 0, 10);
                    eng.Children.Add(bar);
                }
                root.Children.Add(CardBox(eng, new Thickness(16)));
            }
            return root;
        }

        private static string StateWord(string state) =>
            state == JobStatus.Done ? "done" : state == JobStatus.Error ? "failed" : state == JobStatus.Cancelled ? "cancelled" : state == JobStatus.InProgress ? "running" : state ?? "";

        private static string AgentOf(OperationHistory.Record r)
        {
            var n = Theme.ClientName(r.Agent ?? r.Session);
            return n == "Claude" || n == "Codex" ? n : "AI";
        }

        private static UIElement ShareCard(int claude, int codex)
        {
            var total = claude + codex;
            var p = new StackPanel();
            p.Children.Add(Label("By agent"));
            var bar = new Grid { Height = 10, Margin = new Thickness(0, 8, 0, 8) };
            if (total == 0) bar.Children.Add(new Border { Background = B(Edge), CornerRadius = new CornerRadius(5) });
            else
            {
                if (claude > 0) bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(claude, GridUnitType.Star) });
                if (codex > 0) bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(codex, GridUnitType.Star) });
                var i = 0;
                if (claude > 0) { var b = new Border { Background = B(Claude) }; Grid.SetColumn(b, i++); bar.Children.Add(b); }
                if (codex > 0) { var b = new Border { Background = B(Codex) }; Grid.SetColumn(b, i); bar.Children.Add(b); }
            }
            p.Children.Add(new Border { CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = bar });
            p.Children.Add(T("Claude " + claude + " · Codex " + codex, 11.5, Muted));
            return CardBox(p);
        }
    }
}
