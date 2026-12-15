// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Bimbridge.Addin.Revit;
using Bimbridge.Protocol;
using static Bimbridge.Addin.Ui.Studio.StudioTheme;

namespace Bimbridge.Addin.Ui.Studio
{
    /// <summary>
    /// BIMBRIDGE Volta Assistant (2.1). Six screens: Chat, Review, Tasks, Findings, Library (conversations, flows, memory) and Settings.
    /// Design rules: answers anchored to the model (ids are links that select and zoom), nothing applied without a visible preview,
    /// one red action per screen, a status bar that always says what runs, where and at what cost, details folded until asked,
    /// keyboard first (Enter, Shift+Enter, Esc, Ctrl+K, /, Ctrl+L), AA contrast, adjustable text size, motion that can be turned off.
    /// The model runs in Bimbridge.Assistant.exe; this page renders its JSONL events on the UI thread.
    /// </summary>
    internal sealed class AssistantPage : Grid
    {
        public static readonly AssistantPage Instance = new AssistantPage();

        private enum Screen { Chat, Review, Tasks, Findings, Library, Settings }
        private Screen _screen = Screen.Chat;
        private readonly Dictionary<Screen, Border> _tabs = new Dictionary<Screen, Border>();
        private readonly ContentControl _body = new ContentControl { Focusable = false };

        // state
        private Process _proc;
        private string _conversation, _task, _docTitle, _docId;
        private readonly Prefs _prefs = Prefs.Load();
        private List<Dictionary<string, object>> _flows = new List<Dictionary<string, object>>();
        private readonly Dictionary<string, Dictionary<string, object>> _taskById = new Dictionary<string, Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _confirms = new List<Dictionary<string, object>>();
        private readonly List<Dictionary<string, object>> _receipts = new List<Dictionary<string, object>>();
        private List<Dictionary<string, object>> _conversations = new List<Dictionary<string, object>>(), _rules = new List<Dictionary<string, object>>();
        private Dictionary<string, object> _spend, _policy, _diagnose;
        private string _searchText = "", _findingFilter = "open";
        private readonly List<string> _attachments = new List<string>();

        // chat widgets (kept across screens so streaming survives navigation)
        private readonly StackPanel _log = new StackPanel();
        private readonly ScrollViewer _logScroll;
        private readonly TextBox _input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56, MaxHeight = 180, Padding = new Thickness(10, 8, 10, 8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0) };
        private readonly WrapPanel _attachBar = new WrapPanel();
        private readonly Popup _slash = new Popup { StaysOpen = false, Placement = PlacementMode.Top, AllowsTransparency = true };
        private readonly TextBlock _statusText = T("Ready", 11.5, Muted), _docChip = T("No document", 11.5, Text, mono: true), _spendText = T("", 11.5, Faint, mono: true);
        private readonly Border _statusDot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly ComboBox _provider = new ComboBox { MinWidth = 96 }, _model = new ComboBox { MinWidth = 140 };
        private readonly Dictionary<string, Border> _modeSeg = new Dictionary<string, Border>();
        private string _mode = "consult";
        private readonly Dictionary<string, CheckBox> _grants = new Dictionary<string, CheckBox>();
        private TextBlock _streaming;
        private Border _stepCard; private StackPanel _stepList;
        private bool _busy;

        private AssistantPage()
        {
            MinHeight = 520;
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                  // header + status
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                  // screen tabs
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _logScroll = new ScrollViewer { Content = _log, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
            ApplyTextScale();

            var head = Header(); Children.Add(head);
            var tabs = TabBar(); SetRow(tabs, 1); Children.Add(tabs);
            SetRow(_body, 2); Children.Add(_body);

            foreach (var p in new[] { "Claude", "ChatGPT" }) _provider.Items.Add(p);
            foreach (var m in new[] { "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5" }) _model.Items.Add(m);
            _provider.SelectedIndex = _prefs.Provider == "openai" ? 1 : 0; _model.SelectedItem = _prefs.Model ?? "claude-opus-5-5";
            _provider.SelectionChanged += (_, __) => { _model.IsEnabled = _provider.SelectedIndex == 0; _prefs.Provider = ProviderId; _prefs.Save(); if (_conversation != null) Cmd("switch", ("conversation", _conversation), ("provider", ProviderId), ("model", ModelId)); };
            _model.SelectionChanged += (_, __) => { _prefs.Model = ModelId; _prefs.Save(); };

            _input.KeyDown += InputKeys;
            _input.TextChanged += (_, __) => { if (_input.Text == "/") OpenSlash(); };
            AllowDrop = true;
            Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] files) foreach (var f in files) AddAttachment(f); };
            PreviewKeyDown += GlobalKeys;
            Show(Screen.Chat);
            SetStatus("Ready", Green);
            if (!_prefs.Onboarded) Loaded += (_, __) => { if (!_prefs.Onboarded) Onboarding(); };
        }

        private string ProviderId => _provider.SelectedIndex == 1 ? "openai" : "anthropic";
        private string ModelId => _provider.SelectedIndex == 0 ? _model.SelectedItem as string : null;

        // ================================================================ header, status, tabs

        private UIElement Header()
        {
            var g = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var top = new DockPanel();
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(GlyphTile(Icons.Glyph.Agents, 26));
            var tt = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
            tt.Children.Add(T("Volta Assistant", 18, Text, bold: true));
            tt.Children.Add(T("BIMBRIDGE: Volta", 10.5, Faint, mono: true));
            title.Children.Add(tt);
            top.Children.Add(title);
            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            right.Children.Add(_provider); _provider.Margin = new Thickness(0, 0, 6, 0);
            right.Children.Add(_model);
            DockPanel.SetDock(right, Dock.Right); top.Children.Insert(0, right);
            g.Children.Add(top);

            // status bar: what runs, on which document, in which mode, at what cost
            var bar = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(_statusDot); left.Children.Add(_statusText);
            bar.Children.Add(left);
            var chips = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            chips.Children.Add(Chip(_docChip, "Pinned document: the assistant never acts on another one"));
            chips.Children.Add(Chip(_spendText, "Spend this month / this conversation"));
            DockPanel.SetDock(chips, Dock.Right); bar.Children.Insert(0, chips);
            g.Children.Add(CardBox(bar, new Thickness(12, 8, 12, 8)));

            // mode segmented control + grants
            var modes = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            var seg = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 6) };
            foreach (var (id, label, tip) in new[] { ("consult", "Consult", "Answers and reads, never changes the model"), ("plan", "Plan", "Writes a plan with previews, no changes"), ("execute", "Execute", "Changes after you confirm each preview"), ("automate", "Automate", "Changes within the permissions, no confirmations"), ("qc", "QC", "Audits and reports findings, no changes") })
            {
                var b = new Border { Padding = new Thickness(10, 5, 10, 5), CornerRadius = new CornerRadius(8), Child = T(label, 12, Text, bold: true), Cursor = Cursors.Hand, ToolTip = tip };
                var mid = id; b.MouseLeftButtonUp += (_, __) => SetMode(mid);
                System.Windows.Automation.AutomationProperties.SetName(b, "Mode " + label);
                _modeSeg[id] = b; seg.Children.Add(b);
            }
            modes.Children.Add(new Border { Background = B(Card), BorderBrush = B(Edge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(3), Child = seg, Margin = new Thickness(0, 0, 12, 6) });
            foreach (var (id, label) in new[] { ("edit", "Edit"), ("delete", "Delete"), ("sync", "Sync"), ("publish", "Publish") })
            {
                var cb = new CheckBox { Content = T(label, 12, Muted), Margin = new Thickness(0, 6, 10, 0), ToolTip = "Allow the assistant to " + label.ToLowerInvariant() + " in this conversation (the company policy can lock it)" };
                _grants[id] = cb; modes.Children.Add(cb);
            }
            g.Children.Add(modes);
            SetMode(_prefs.Mode ?? "consult");
            return g;
        }

        private static Border Chip(UIElement child, string tip) => new Border { Background = B(Ground), BorderBrush = B(Edge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0), Child = child, ToolTip = tip };

        private void SetMode(string id)
        {
            _mode = id; _prefs.Mode = id; _prefs.Save();
            foreach (var kv in _modeSeg) { var on = kv.Key == id; kv.Value.Background = on ? B(kv.Key == "execute" || kv.Key == "automate" ? Red : RedSoft) : Brushes.Transparent; }
        }

        private void SetStatus(string text, Color c) { _statusText.Text = text; _statusDot.Background = B(c); }

        private UIElement TabBar()
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
            foreach (var (s, label) in new[] { (Screen.Chat, "Chat"), (Screen.Review, "Review"), (Screen.Tasks, "Tasks"), (Screen.Findings, "Findings"), (Screen.Library, "Library"), (Screen.Settings, "Settings") })
            {
                var b = new Border { Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(9), Margin = new Thickness(0, 0, 4, 0), Child = T(label, 12.5, Text, bold: true), Cursor = Cursors.Hand };
                var sc = s; b.MouseLeftButtonUp += (_, __) => Show(sc);
                System.Windows.Automation.AutomationProperties.SetName(b, label);
                _tabs[s] = b; p.Children.Add(b);
            }
            return new ScrollViewer { Content = p, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }

        private void Show(Screen s)
        {
            _screen = s;
            foreach (var kv in _tabs) kv.Value.Background = kv.Key == s ? B(RedSoft) : Brushes.Transparent;
            UpdateBadges();
            switch (s)
            {
                case Screen.Chat: _body.Content = ChatScreen(); _input.Focus(); break;
                case Screen.Review: _body.Content = ReviewScreen(); break;
                case Screen.Tasks: Cmd("tasks"); _body.Content = TasksScreen(); break;
                case Screen.Findings: _body.Content = FindingsScreen(); break;
                case Screen.Library: Cmd("list"); Cmd("memory.list", ("project", _docTitle)); _body.Content = LibraryScreen(); break;
                case Screen.Settings: Cmd("spend", ("conversation", _conversation)); _body.Content = SettingsScreen(); break;
            }
            if (!_prefs.ReduceMotion && _body.Content is UIElement el) Theme.Enter(el);
        }

        private void Refresh() { if (_screen != Screen.Chat) Show(_screen); else UpdateBadges(); }

        private void UpdateBadges()
        {
            void Badge(Screen s, string label, int n) { if (_tabs.TryGetValue(s, out var b)) ((TextBlock)b.Child).Text = n > 0 ? label + "  " + n : label; }
            Badge(Screen.Review, "Review", _confirms.Count);
            Badge(Screen.Tasks, "Tasks", _taskById.Values.Count(t => Arg.GetString(t, "state") == "running" || Arg.GetString(t, "state") == "queued"));
            Badge(Screen.Findings, "Findings", AllFindings().Count(f => Arg.GetString(f.f, "status") == "open"));
        }

        // ================================================================ chat

        private UIElement ChatScreen()
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (_logScroll.Parent is Panel old) old.Children.Remove(_logScroll);
            g.Children.Add(_logScroll);
            if (_log.Children.Count == 0) _log.Children.Add(EmptyState());

            var composer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            if (_attachBar.Parent is Panel op) op.Children.Remove(_attachBar);
            composer.Children.Add(_attachBar);
            if (_input.Parent is Decorator od) od.Child = null;
            _input.Background = B(Card); _input.Foreground = B(Text); _input.CaretBrush = B(Text);
            var box = new Border { Background = B(Card), BorderBrush = B(EdgeStrong), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Child = _input };
            composer.Children.Add(box);
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            tools.Children.Add(Small("@ Selection", () => InsertContext("selection"), "Mention the elements selected in Revit"));
            tools.Children.Add(Small("@ View", () => InsertContext("view"), "Mention the active view"));
            tools.Children.Add(Small("Attach", PickFiles, "Attach a PDF, image or DWG (or drop files here)"));
            tools.Children.Add(Small("/ Flows", OpenSlash, "Guided flows: /audit /lights /panel /cad /qc /sheets /health"));
            tools.Children.Add(Small("Dictate", () => SendKeysWinH(), "Windows voice typing (Win+H)"));
            row.Children.Add(tools);
            var act = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            act.Children.Add(Btn("Stop", Stop, automation: "Stop (Esc)")); act.Children[0].SetValue(MarginProperty, new Thickness(0, 0, 6, 0));
            act.Children.Add(Btn("Queue tonight", QueueTonight, automation: "Run this tonight"));
            ((FrameworkElement)act.Children[1]).Margin = new Thickness(0, 0, 6, 0);
            act.Children.Add(Btn("Send", Send, primary: true, automation: "Send (Enter)"));
            DockPanel.SetDock(act, Dock.Right); row.Children.Insert(0, act);
            composer.Children.Add(row);
            composer.Children.Add(T("Enter send · Shift+Enter new line · Esc stop · Ctrl+K commands · / flows", 10.5, Faint));
            SetRow(composer, 1); g.Children.Add(composer);
            return g;
        }

        private UIElement EmptyState()
        {
            var p = new StackPanel { Margin = new Thickness(0, 24, 0, 24) };
            p.Children.Add(T("Ask about the open model, or start a flow.", 15, Text, bold: true));
            p.Children.Add(T("Ids in answers are links: click one to select and zoom in Revit. Changes always show a preview first.", 12.5, Muted));
            var w = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            foreach (var (label, text) in new[] { ("Model health", "/health"), ("Audit sheets", "/audit all"), ("Balance a panel", "/panel "), ("Delivery QC", "/qc "), ("What is selected?", "Explain the selected elements and anything wrong with them") })
            { var tx = text; w.Children.Add(Suggestion(label, () => { _input.Text = tx; _input.CaretIndex = tx.Length; _input.Focus(); })); }
            p.Children.Add(w);
            return p;
        }

        private UIElement Suggestion(string label, Action a)
        {
            var b = Btn(label, a); b.Margin = new Thickness(0, 0, 8, 8); return b;
        }

        private static Button Small(string label, Action a, string tip)
        {
            var b = Btn(label, a); b.Margin = new Thickness(0, 0, 6, 0); b.ToolTip = tip; return b;
        }

        private void InputKeys(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; Send(); }
            else if (e.Key == Key.Up && _input.Text.Length == 0 && _lastSent != null) { _input.Text = _lastSent; _input.CaretIndex = _input.Text.Length; e.Handled = true; }
        }

        private void GlobalKeys(object sender, KeyEventArgs e)
        {
            var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (e.Key == Key.Escape && _busy) { Stop(); e.Handled = true; }
            else if (ctrl && e.Key == Key.K) { Palette(); e.Handled = true; }
            else if (ctrl && e.Key == Key.L) { NewConversation(); e.Handled = true; }
            else if (ctrl && e.Key >= Key.D1 && e.Key <= Key.D6) { Show((Screen)(e.Key - Key.D1)); e.Handled = true; }
        }

        private string _lastSent;

        private void NewConversation() { _conversation = null; _task = null; _log.Children.Clear(); _streaming = null; _stepCard = null; Show(Screen.Chat); }

        private void Send() => SendText(_input.Text.Trim(), queueAt: null);

        private void QueueTonight() => SendText(_input.Text.Trim(), queueAt: DateTime.Today.AddDays(DateTime.Now.Hour < 2 ? 0 : 1).AddHours(2));

        private void SendText(string text, DateTime? queueAt)
        {
            if (text.Length == 0) return;
            _input.Clear(); _lastSent = text;
            if (_log.Children.Count == 1 && !(_log.Children[0] is Border)) _log.Children.Clear();
            AddBubble("you", text, false);
            var atts = _attachments.ToList(); _attachments.Clear(); _attachBar.Children.Clear();
            var grant = _grants.ToDictionary(k => k.Key, k => (object)(k.Value.IsChecked == true));
            var provider = ProviderId; var model = ModelId; var mode = _mode; var conv = _conversation;
            StudioActions.Run(app =>
            {
                var ctx = new Dictionary<string, object>();
                var uidoc = app.ActiveUIDocument;
                if (uidoc != null)
                {
                    ctx["document"] = uidoc.Document.Title; ctx["doc"] = DocRegistry.Instance.IdOf(uidoc.Document);
                    ctx["view"] = uidoc.ActiveView?.Name;
                    ctx["selection"] = uidoc.Selection.GetElementIds().Take(200).Select(i => (object)Ids.ToLong(i).ToString()).ToList();
                    try { ctx["revision"] = Runtime.Tracker?.For(uidoc.Document)?.Rev ?? 0L; } catch (Exception) { }
                }
                if (atts.Count > 0) ctx["attachments"] = atts.Cast<object>().ToList();
                var msg = new Dictionary<string, object> { ["cmd"] = queueAt.HasValue ? "queue" : "send", ["provider"] = provider, ["model"] = model, ["mode"] = mode, ["text"] = text, ["context"] = ctx, ["grant"] = grant };
                if (conv != null) msg["conversation"] = conv;
                if (queueAt.HasValue) msg["start_at"] = queueAt.Value.ToUniversalTime().ToString("o");
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _docTitle = ctx.TryGetValue("document", out var dt) ? dt as string : _docTitle; _docId = ctx.TryGetValue("doc", out var di) ? di as string : _docId;
                    _docChip.Text = _docTitle ?? "No document";
                    Send(msg);
                    if (queueAt.HasValue) AddNote("Queued for " + queueAt.Value.ToString("ddd HH:mm") + ". It runs while Revit is open; you get a notice when it ends.", Amber);
                    else { _busy = true; SetStatus("Sending", Amber); }
                }));
            });
        }

        private void Stop() { if (_conversation != null) Cmd("cancel", ("conversation", _conversation)); _busy = false; SetStatus("Stopping", Amber); }

        private void InsertContext(string what)
        {
            StudioActions.Run(app =>
            {
                var uidoc = app.ActiveUIDocument; if (uidoc == null) return;
                var text = what == "view" ? "@view \"" + uidoc.ActiveView?.Name + "\" (id " + Ids.ToLong(uidoc.ActiveView.Id) + ")"
                    : "@selection [" + string.Join(",", uidoc.Selection.GetElementIds().Take(60).Select(i => Ids.ToLong(i))) + "]";
                Dispatcher.BeginInvoke(new Action(() => { _input.Text += (_input.Text.Length > 0 ? " " : "") + text + " "; _input.CaretIndex = _input.Text.Length; _input.Focus(); }));
            });
        }

        private void PickFiles()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Plans and images|*.pdf;*.png;*.jpg;*.jpeg;*.dwg;*.dxf|All files|*.*" };
            if (dlg.ShowDialog() == true) foreach (var f in dlg.FileNames) AddAttachment(f);
        }

        private void AddAttachment(string f)
        {
            if (!File.Exists(f) || _attachments.Contains(f)) return;
            _attachments.Add(f);
            var chip = new StackPanel { Orientation = Orientation.Horizontal };
            chip.Children.Add(T(Path.GetFileName(f), 11.5, Text, mono: true));
            var x = T("  ×", 12, Faint); x.Cursor = Cursors.Hand; var path = f;
            Border holder = null;
            x.MouseLeftButtonUp += (_, __) => { _attachments.Remove(path); _attachBar.Children.Remove(holder); };
            chip.Children.Add(x);
            holder = new Border { Background = B(Card), BorderBrush = B(Edge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 6), Child = chip };
            _attachBar.Children.Add(holder);
        }

        private static void SendKeysWinH()
        {
            try { keybd_event(0x5B, 0, 0, UIntPtr.Zero); keybd_event(0x48, 0, 0, UIntPtr.Zero); keybd_event(0x48, 0, 2, UIntPtr.Zero); keybd_event(0x5B, 0, 2, UIntPtr.Zero); } catch (Exception) { }
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        private void OpenSlash()
        {
            var list = new StackPanel();
            foreach (var f in _flows)
            {
                var slash = Arg.GetString(f, "slash");
                var row = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
                row.Children.Add(T(slash + "  " + Arg.GetString(f, "title"), 12.5, Text, bold: true));
                row.Children.Add(T(Arg.GetString(f, "description"), 11.5, Muted));
                var b = new Button { Content = row, Template = Bare(), Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                var fm = Arg.GetString(f, "mode");
                b.Click += (_, __) => { _slash.IsOpen = false; _input.Text = slash + " "; _input.CaretIndex = _input.Text.Length; if (fm != null) SetMode(fm); _input.Focus(); };
                list.Children.Add(b);
            }
            if (_flows.Count == 0) list.Children.Add(T("Flows load when the assistant starts.", 12, Muted));
            _slash.Child = new Border { Background = B(Card), BorderBrush = B(EdgeStrong), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(12), Width = 380, Child = list };
            _slash.PlacementTarget = _input; _slash.IsOpen = true;
            EnsureProcess();
        }

        /// <summary>Ctrl+K: every action of the assistant by name.</summary>
        private void Palette()
        {
            var actions = new List<(string, Action)>
            {
                ("New conversation (Ctrl+L)", NewConversation), ("Chat (Ctrl+1)", () => Show(Screen.Chat)), ("Review changes (Ctrl+2)", () => Show(Screen.Review)),
                ("Tasks (Ctrl+3)", () => Show(Screen.Tasks)), ("Findings (Ctrl+4)", () => Show(Screen.Findings)), ("Library (Ctrl+5)", () => Show(Screen.Library)), ("Settings (Ctrl+6)", () => Show(Screen.Settings)),
                ("Use selection", () => InsertContext("selection")), ("Use active view", () => InsertContext("view")), ("Attach file", PickFiles),
                ("Export this conversation", () => { if (_conversation != null) Cmd("export", ("conversation", _conversation)); }),
                ("Branch this conversation", () => { if (_conversation != null) Cmd("fork", ("conversation", _conversation)); }),
                ("Regenerate last answer", () => { if (_conversation != null) Cmd("regenerate", ("conversation", _conversation)); }),
                ("Sign in to ChatGPT", () => Cmd("login", ("provider", "openai"))), ("Diagnostics", () => { Cmd("diagnose"); Show(Screen.Settings); }),
            };
            foreach (var f in _flows) { var s = Arg.GetString(f, "slash"); actions.Add(("Flow " + s + " · " + Arg.GetString(f, "title"), () => { _input.Text = s + " "; Show(Screen.Chat); })); }
            var box = new TextBox { Padding = new Thickness(8), Background = B(Ground), Foreground = B(Text), CaretBrush = B(Text), BorderBrush = B(Edge) };
            var list = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            var pop = new Popup { StaysOpen = false, Placement = PlacementMode.Center, PlacementTarget = this, AllowsTransparency = true };
            void Fill()
            {
                list.Children.Clear();
                foreach (var (name, a) in actions.Where(x => x.Item1.IndexOf(box.Text, StringComparison.OrdinalIgnoreCase) >= 0).Take(12))
                { var act = a; var b = new Button { Content = T(name, 12.5, Text), Template = Bare(), Cursor = Cursors.Hand, Margin = new Thickness(0, 2, 0, 2) }; b.Click += (_, __) => { pop.IsOpen = false; act(); }; list.Children.Add(b); }
            }
            box.TextChanged += (_, __) => Fill();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter && list.Children.Count > 0) { ((Button)list.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); } if (e.Key == Key.Escape) pop.IsOpen = false; };
            var p = new StackPanel(); p.Children.Add(box); p.Children.Add(list);
            pop.Child = new Border { Background = B(Card), BorderBrush = B(EdgeStrong), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(12), Width = 420, Child = p };
            Fill(); pop.IsOpen = true; box.Focus();
        }

        // ---------------- bubbles

        private static readonly Regex IdRx = new Regex(@"\b\d{5,9}\b");

        /// <summary>Text with element ids turned into links that select and zoom in Revit (answers anchored to the model).</summary>
        private TextBlock RichText(string text, double size, Color color, bool mono = false)
        {
            var tb = T("", size, color, mono: mono); tb.TextTrimming = TextTrimming.None;
            Fill(tb, text);
            return tb;
        }

        private void Fill(TextBlock tb, string text)
        {
            tb.Inlines.Clear();
            var last = 0;
            foreach (Match m in IdRx.Matches(text ?? ""))
            {
                if (m.Index > last) tb.Inlines.Add(new System.Windows.Documents.Run(text.Substring(last, m.Index - last)));
                var id = m.Value;
                var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(id)) { Foreground = B(Pink), ToolTip = "Select and zoom in Revit" };
                link.Click += (_, __) => Cmd("show", ("ids", id), ("doc", _docId));
                tb.Inlines.Add(link);
                last = m.Index + m.Length;
            }
            if (last < (text ?? "").Length) tb.Inlines.Add(new System.Windows.Documents.Run(text.Substring(last)));
        }

        private TextBlock AddBubble(string who, string text, bool assistant)
        {
            var body = RichText(text, 13.5 * _prefs.TextScale, Text);
            var box = new StackPanel { Margin = new Thickness(assistant ? 0 : 48, 0, assistant ? 24 : 0, 12) };
            var head = new DockPanel();
            head.Children.Add(Label(who, assistant ? Pink : Faint));
            var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0.0 };
            tools.Children.Add(LinkBtn("Copy", () => { try { Clipboard.SetText(body.Text); } catch (Exception) { } }));
            if (!assistant) tools.Children.Add(LinkBtn("Edit", () => EditMessage(box, body.Text)));
            if (assistant) tools.Children.Add(LinkBtn("Regenerate", () => { if (_conversation != null) Cmd("regenerate", ("conversation", _conversation)); }));
            tools.Children.Add(LinkBtn("Branch", () => { if (_conversation != null) Cmd("fork", ("conversation", _conversation), ("index", (long)IndexOf(box))); }));
            tools.Children.Add(LinkBtn("Pin", () => { box.Tag = "pinned"; head.Children.OfType<TextBlock>().First().Text = "★ " + who.ToUpperInvariant(); }));
            DockPanel.SetDock(tools, Dock.Right); head.Children.Insert(0, tools);
            box.MouseEnter += (_, __) => tools.Opacity = 1; box.MouseLeave += (_, __) => tools.Opacity = 0;
            box.Children.Add(head);
            var card = new Border { Background = B(assistant ? Card : RedSoft), BorderBrush = B(Edge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10, 12, 10), Child = body };
            box.Children.Add(card);
            _log.Children.Add(box); ScrollEnd();
            return body;
        }

        private int IndexOf(StackPanel bubble) => _log.Children.OfType<StackPanel>().TakeWhile(b => b != bubble).Count(b => b.Children.Count > 1 && b.Children[1] is Border);

        private void EditMessage(StackPanel bubble, string text)
        {
            if (_conversation == null) { _input.Text = text; return; }
            var tb = new TextBox { Text = text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(8), Background = B(Card), Foreground = B(Text) };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var idx = IndexOf(bubble);
            row.Children.Add(Btn("Send as new branch", () => Cmd("edit", ("conversation", _conversation), ("index", (long)idx), ("text", tb.Text), ("provider", ProviderId), ("model", ModelId), ("mode", _mode)), primary: true));
            bubble.Children.Add(tb); bubble.Children.Add(row);
        }

        private static Button LinkBtn(string label, Action a)
        {
            var b = new Button { Content = T(label, 11, Faint), Template = Bare(), Cursor = Cursors.Hand, Margin = new Thickness(8, 0, 0, 0) };
            b.Click += (_, __) => a(); System.Windows.Automation.AutomationProperties.SetName(b, label);
            return b;
        }

        private void AddNote(string text, Color c) { var t = T(text, 12, c); t.Margin = new Thickness(0, 0, 0, 10); _log.Children.Add(t); ScrollEnd(); }

        private void ScrollEnd() { if (_prefs.AutoScroll) _logScroll.ScrollToEnd(); }

        /// <summary>One card per turn with its steps (reading, planning, applying, verified), each with time and result, details folded.</summary>
        private void StepCard(string command, string result, bool denied)
        {
            if (_stepCard == null)
            {
                _stepList = new StackPanel();
                var p = new StackPanel(); p.Children.Add(Label("Steps", Faint)); p.Children.Add(_stepList);
                _stepCard = new Border { Background = B(Ground), BorderBrush = B(Edge), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10), Margin = new Thickness(0, 0, 24, 10), Child = p };
                _log.Children.Add(_stepCard); _streaming = null;
            }
            var state = denied ? "blocked" : result.Contains("status: invalid") || result.StartsWith("error") ? "failed" : result.Contains("committed") ? "applied" : "done";
            var color = state == "blocked" || state == "failed" ? Amber : state == "applied" ? Green : Muted;
            var exp = new Expander { Header = T("● " + DateTime.Now.ToString("HH:mm:ss") + "  " + command.Split('\n')[0] + "  ·  " + state, 12, color, mono: true), IsExpanded = false, Foreground = B(Text) };
            exp.Content = RichText(result.Length > 4000 ? result.Substring(0, 4000) + "…" : result, 11.5, Muted, mono: true);
            _stepList.Children.Add(exp); ScrollEnd();
        }

        private void AddImage(string file)
        {
            try
            {
                var bmp = new BitmapImage(); bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.UriSource = new Uri(file); bmp.EndInit();
                var img = new Image { Source = bmp, MaxHeight = 320, Stretch = Stretch.Uniform, Cursor = Cursors.Hand, ToolTip = "Open full size" };
                img.MouseLeftButtonUp += (_, __) => { try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); } catch (Exception) { } };
                _log.Children.Add(new Border { CornerRadius = new CornerRadius(10), BorderBrush = B(Edge), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 24, 10), Child = img, ClipToBounds = true });
                _streaming = null; ScrollEnd();
            }
            catch (Exception ex) { AddNote("image: " + ex.Message, Amber); }
        }

        private void Choices()
        {
            if (_streaming == null) return;
            var text = string.Concat(_streaming.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text)) + string.Concat(_streaming.Inlines.OfType<System.Windows.Documents.Hyperlink>().SelectMany(h => h.Inlines.OfType<System.Windows.Documents.Run>()).Select(r => r.Text));
            var full = _streamText ?? text;
            var opts = full.Split('\n').Where(l => l.TrimStart().StartsWith("[choice]", StringComparison.OrdinalIgnoreCase)).Select(l => l.Trim().Substring(8).Trim()).Where(l => l.Length > 0).ToList();
            if (opts.Count == 0) return;
            var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
            foreach (var o in opts) { var pick = o; wrap.Children.Add(Suggestion(o, () => SendText(pick, null))); }
            _log.Children.Add(wrap); ScrollEnd();
        }

        private string _streamText;

        // ================================================================ review

        private UIElement ReviewScreen()
        {
            var p = new StackPanel();
            p.Children.Add(T("Review changes", 16, Text, bold: true));
            p.Children.Add(T("Nothing is applied until you approve it here. Counts come from the preview; ids are links to the model.", 12, Muted));
            if (_confirms.Count == 0) p.Children.Add(Pad(CardBox(T("No change is waiting. In Execute mode every change stops here first.", 12.5, Muted))));
            foreach (var c in _confirms.ToList())
            {
                var preview = Arg.GetString(c, "preview") ?? "";
                var card = new StackPanel();
                card.Children.Add(T(Arg.GetString(c, "command"), 13, Text, bold: true, mono: true));
                var counts = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) };
                foreach (var (k, col) in new[] { ("created", Green), ("modified", Amber), ("moved", Amber), ("deleted", Red), ("issues", Pink) })
                {
                    var n = Regex.Matches(preview, @"\b" + k + @"\b[^\d\n]{0,12}(\d+)", RegexOptions.IgnoreCase).Cast<Match>().Select(m => long.Parse(m.Groups[1].Value)).DefaultIfEmpty(-1).Max();
                    if (n >= 0) counts.Children.Add(Chip(T(k + " " + n, 12, col, bold: true), k));
                }
                card.Children.Add(counts);
                card.Children.Add(new Expander { Header = T("Preview details", 12, Muted), Content = RichText(preview.Length > 6000 ? preview.Substring(0, 6000) + "…" : preview, 11.5, Muted, mono: true) });
                var ids = IdRx.Matches(preview).Cast<Match>().Select(m => m.Value).Distinct().Take(200).ToList();
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
                var id = Arg.GetString(c, "id"); var cc = c;
                row.Children.Add(Btn("Apply", () => Answer(cc, true), primary: true));
                row.Children.Add(Spaced(Btn("Discard", () => Answer(cc, false))));
                if (ids.Count > 0) row.Children.Add(Spaced(Btn("Show " + ids.Count + " in model", () => Cmd("show", ("ids", string.Join(",", ids)), ("doc", _docId)))));
                card.Children.Add(row);
                p.Children.Add(Pad(CardBox(card)));
            }
            p.Children.Add(Pad(Label("Changes this session")));
            if (_receipts.Count == 0) p.Children.Add(T("No change applied yet.", 12, Faint));
            foreach (var r in Enumerable.Reverse(_receipts).Take(50))
            {
                var st = Arg.GetString(r, "state");
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                row.Children.Add(Chip(T(st, 11, st == "committed" ? Green : st == "rolled_back" ? Amber : Red, mono: true), "Verified receipt state"));
                row.Children.Add(T("  " + Arg.GetString(r, "command"), 12, Text, mono: true));
                p.Children.Add(row);
            }
            return new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        private void Answer(Dictionary<string, object> c, bool ok)
        {
            Cmd("confirm", ("id", Arg.GetString(c, "id")), ("approve", ok));
            _confirms.Remove(c); AddNote((ok ? "Approved: " : "Discarded: ") + Arg.GetString(c, "command"), ok ? Green : Muted);
            Show(_confirms.Count > 0 ? Screen.Review : Screen.Chat);
        }

        private static FrameworkElement Pad(FrameworkElement e) { e.Margin = new Thickness(0, 10, 0, 0); return e; }
        private static FrameworkElement Spaced(FrameworkElement e) { e.Margin = new Thickness(6, 0, 0, 0); return e; }

        // ================================================================ tasks

        private UIElement TasksScreen()
        {
            var p = new StackPanel();
            p.Children.Add(T("Tasks", 16, Text, bold: true));
            p.Children.Add(T("Every request is a task: steps, findings, changes and a report. Tasks survive closing Revit; resume them here. Undo reverts a whole task.", 12, Muted));
            var list = _taskById.Values.OrderByDescending(t => Arg.GetString(t, "updated")).Take(60).ToList();
            if (list.Count == 0) p.Children.Add(Pad(CardBox(T("No task yet. Send a request or queue one for tonight from the chat.", 12.5, Muted))));
            foreach (var t in list)
            {
                var st = Arg.GetString(t, "state"); var id = Arg.GetString(t, "id");
                var c = new StackPanel();
                var head = new DockPanel();
                head.Children.Add(T(Arg.GetString(t, "title"), 13.5, Text, bold: true));
                var badge = Chip(T(st, 11, st == "done" ? Green : st == "running" ? Pink : st == "failed" ? Red : Amber, mono: true), "State");
                DockPanel.SetDock(badge, Dock.Right); head.Children.Insert(0, badge);
                c.Children.Add(head);
                var prog = t.TryGetValue("progress", out var pv) ? Convert.ToDouble(pv) : 0;
                c.Children.Add(new ProgressBar { Value = prog * 100, Height = 6, Margin = new Thickness(0, 8, 0, 6), Foreground = B(Red), Background = B(Ground), BorderThickness = new Thickness(0) });
                c.Children.Add(T((Arg.GetString(t, "phase") ?? "") + (Arg.GetString(t, "start_at") is string sa && st == "queued" ? "  ·  starts " + DateTime.Parse(sa).ToLocalTime().ToString("ddd HH:mm") : ""), 11.5, Muted));
                if (t.TryGetValue("steps", out var sv) && sv is IEnumerable<object> steps)
                {
                    var sp = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                    foreach (var s in steps.OfType<Dictionary<string, object>>())
                    {
                        var ss = Arg.GetString(s, "status");
                        sp.Children.Add(T((ss == "done" ? "✓ " : ss == "running" ? "◐ " : ss == "failed" ? "✕ " : "○ ") + Arg.GetString(s, "text"), 12, ss == "done" ? Green : ss == "running" ? Text : Faint));
                    }
                    c.Children.Add(new Expander { Header = T("Steps", 12, Muted), Content = sp, IsExpanded = st == "running" });
                }
                var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
                if (st == "running") row.Children.Add(Spaced(Btn("Pause", () => Cmd("task.pause", ("task", id)))));
                if (st == "paused" || st == "failed") row.Children.Add(Spaced(Btn("Resume", () => Cmd("task.resume", ("task", id)), primary: true)));
                if (st == "running" || st == "queued" || st == "paused") row.Children.Add(Spaced(Btn("Cancel", () => Cmd("task.cancel", ("task", id)))));
                if (Arg.GetString(t, "checkpoint") != null && st != "undone") row.Children.Add(Spaced(Btn("Undo task", () => { if (MessageBox.Show("Revert every change this task made?", "Volta Assistant", MessageBoxButton.YesNo) == MessageBoxResult.Yes) Cmd("task.undo", ("task", id)); })));
                row.Children.Add(Spaced(Btn("Report", () => Cmd("task.export", ("task", id)))));
                var conv = Arg.GetString(t, "conversation");
                if (conv != null) row.Children.Add(Spaced(Btn("Open chat", () => { _conversation = conv; _log.Children.Clear(); Cmd("open", ("conversation", conv)); Show(Screen.Chat); })));
                c.Children.Add(row);
                p.Children.Add(Pad(CardBox(c)));
            }
            return new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        // ================================================================ findings

        private IEnumerable<(string task, Dictionary<string, object> f)> AllFindings() =>
            _taskById.Values.SelectMany(t => (t.TryGetValue("findings", out var fv) && fv is IEnumerable<object> fl ? fl.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>()).Select(f => (Arg.GetString(t, "id"), f)));

        private UIElement FindingsScreen()
        {
            var p = new StackPanel();
            p.Children.Add(T("Findings", 16, Text, bold: true));
            p.Children.Add(T("Problems found by audits and flows. Show one in the model, ask the assistant to fix it, or fix every finding of the same kind.", 12, Muted));
            var filters = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var f in new[] { "open", "high", "medium", "low", "fixed", "all" }) { var ff = f; var b = Btn(f, () => { _findingFilter = ff; Show(Screen.Findings); }, primary: _findingFilter == f); b.Margin = new Thickness(0, 0, 6, 0); filters.Children.Add(b); }
            p.Children.Add(filters);
            var all = AllFindings().Where(x =>
            {
                var s = Arg.GetString(x.f, "status"); var sev = Arg.GetString(x.f, "severity");
                return _findingFilter == "all" || (_findingFilter == "open" && s == "open") || (_findingFilter == "fixed" && s != "open") || (sev == _findingFilter && s == "open");
            }).OrderBy(x => Arg.GetString(x.f, "severity") == "high" ? 0 : Arg.GetString(x.f, "severity") == "medium" ? 1 : 2).Take(300).ToList();
            if (all.Count == 0) p.Children.Add(Pad(CardBox(T("No findings here. Run /audit or /qc to look for problems.", 12.5, Muted))));
            foreach (var (task, f) in all)
            {
                var sev = Arg.GetString(f, "severity"); var issue = Arg.GetString(f, "issue") ?? "";
                var c = new StackPanel();
                var head = new DockPanel();
                head.Children.Add(RichText(issue, 13, Text));
                var b = Chip(T(sev, 11, sev == "high" ? Red : sev == "medium" ? Amber : Muted, mono: true), "Severity"); DockPanel.SetDock(b, Dock.Right); head.Children.Insert(0, b);
                c.Children.Add(head);
                c.Children.Add(RichText(string.Join("  ·  ", new[] { Arg.GetString(f, "sheet"), Arg.GetString(f, "view"), Arg.GetString(f, "ids") }.Where(x => !string.IsNullOrEmpty(x))), 11.5, Muted, mono: true));
                if (!string.IsNullOrEmpty(Arg.GetString(f, "fix"))) c.Children.Add(T("Fix: " + Arg.GetString(f, "fix"), 12, Muted));
                var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
                var ids = Arg.GetString(f, "ids") ?? ""; var fid = Arg.GetString(f, "id"); var tid = task;
                if (ids.Length > 0) row.Children.Add(Spaced(Btn("Show in model", () => Cmd("show", ("ids", ids), ("doc", _docId)))));
                row.Children.Add(Spaced(Btn("Fix", () => { SetMode("execute"); SendText("Fix finding " + fid + ": " + issue + " (elements " + ids + "). Proposed fix: " + Arg.GetString(f, "fix"), null); Show(Screen.Chat); }, primary: true)));
                row.Children.Add(Spaced(Btn("Fix all like this", () => { SetMode("execute"); SendText("Fix every open finding of this kind: " + issue + ". Preview all of them together first.", null); Show(Screen.Chat); })));
                row.Children.Add(Spaced(Btn(Arg.GetString(f, "status") == "open" ? "Mark fixed" : "Reopen", () => Cmd("task.finding", ("task", tid), ("finding", fid), ("status", Arg.GetString(f, "status") == "open" ? "fixed" : "open")))));
                c.Children.Add(row);
                p.Children.Add(Pad(CardBox(c)));
            }
            return new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        // ================================================================ library: conversations, flows, memory

        private UIElement LibraryScreen()
        {
            var p = new StackPanel();
            p.Children.Add(T("Conversations", 16, Text, bold: true));
            var search = new TextBox { Text = _searchText, Padding = new Thickness(8), Background = B(Card), Foreground = B(Text), CaretBrush = B(Text), BorderBrush = B(Edge), Margin = new Thickness(0, 8, 0, 8), ToolTip = "Search every conversation (Enter)" };
            search.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _searchText = search.Text; if (_searchText.Length > 0) Cmd("search", ("query", _searchText)); else Cmd("list"); } };
            p.Children.Add(search);
            var row0 = new StackPanel { Orientation = Orientation.Horizontal };
            row0.Children.Add(Btn("New", NewConversation, primary: true));
            row0.Children.Add(Spaced(Btn("Archived", () => Cmd("list", ("filter", "archived")))));
            p.Children.Add(row0);
            foreach (var c in _conversations.OrderByDescending(x => Arg.GetBool(x, "pinned") == true).ThenByDescending(x => Arg.GetString(x, "updated")).Take(80))
            {
                var id = Arg.GetString(c, "id");
                var card = new StackPanel();
                var head = new DockPanel();
                head.Children.Add(T((Arg.GetBool(c, "pinned") == true ? "★ " : "") + Arg.GetString(c, "title"), 13, Text, bold: true));
                var meta = T(Arg.GetString(c, "provider") + " · " + Arg.GetString(c, "mode") + " · $" + Arg.GetString(c, "spent_usd"), 11, Faint, mono: true);
                DockPanel.SetDock(meta, Dock.Right); head.Children.Insert(0, meta);
                card.Children.Add(head);
                if (Arg.GetString(c, "match") is string mt) card.Children.Add(T("… " + mt + " …", 11.5, Muted));
                var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                row.Children.Add(LinkBtn("Open", () => { _conversation = id; _log.Children.Clear(); Cmd("open", ("conversation", id)); Show(Screen.Chat); }));
                row.Children.Add(LinkBtn(Arg.GetBool(c, "pinned") == true ? "Unpin" : "Pin", () => Cmd("pin", ("conversation", id))));
                row.Children.Add(LinkBtn("Rename", () => { var n = Prompt("New name", Arg.GetString(c, "title")); if (n != null) Cmd("rename", ("conversation", id), ("title", n)); }));
                row.Children.Add(LinkBtn("Branch", () => Cmd("fork", ("conversation", id))));
                row.Children.Add(LinkBtn("Export", () => Cmd("export", ("conversation", id))));
                row.Children.Add(LinkBtn(Arg.GetBool(c, "archived") == true ? "Unarchive" : "Archive", () => Cmd("archive", ("conversation", id))));
                row.Children.Add(LinkBtn("Delete", () => { if (MessageBox.Show("Delete this conversation? Its tasks and receipts stay.", "Volta Assistant", MessageBoxButton.YesNo) == MessageBoxResult.Yes) Cmd("delete", ("conversation", id)); }));
                card.Children.Add(row);
                p.Children.Add(Pad(CardBox(card, new Thickness(12, 10, 12, 10))));
            }

            p.Children.Add(Pad(T("Flows", 16, Text, bold: true)));
            p.Children.Add(T("Guided procedures with their own steps and checks. Run one, or type its / command in the chat.", 12, Muted));
            var flows = new WrapPanel();
            foreach (var f in _flows)
            {
                var c = new StackPanel { Width = 230 };
                c.Children.Add(T(Arg.GetString(f, "slash") + "  " + Arg.GetString(f, "title"), 13, Text, bold: true));
                c.Children.Add(T(Arg.GetString(f, "description"), 11.5, Muted));
                var s = Arg.GetString(f, "slash"); var m = Arg.GetString(f, "mode");
                var b = Btn("Run", () => { if (m != null) SetMode(m); _input.Text = s + " "; Show(Screen.Chat); _input.CaretIndex = _input.Text.Length; });
                b.Margin = new Thickness(0, 8, 0, 0); c.Children.Add(b);
                var card = CardBox(c); card.Margin = new Thickness(0, 10, 10, 0); flows.Children.Add(card);
            }
            p.Children.Add(flows);

            p.Children.Add(Pad(T("Memory", 16, Text, bold: true)));
            p.Children.Add(T("Criteria the assistant applies by itself" + (_docTitle != null ? " in " + _docTitle : "") + ". Rules it proposes stay off until you turn them on.", 12, Muted));
            var add = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var tb = new TextBox { Padding = new Thickness(8), Background = B(Card), Foreground = B(Text), CaretBrush = B(Text), BorderBrush = B(Edge) };
            var scope = new ComboBox { Width = 100, Margin = new Thickness(6, 0, 6, 0) }; scope.Items.Add("project"); scope.Items.Add("company"); scope.SelectedIndex = 0;
            var addBtn = Btn("Add rule", () => { if (tb.Text.Trim().Length > 0) Cmd("memory.add", ("project", _docTitle), ("text", tb.Text.Trim()), ("scope", scope.SelectedItem as string)); }, primary: true);
            DockPanel.SetDock(addBtn, Dock.Right); DockPanel.SetDock(scope, Dock.Right);
            add.Children.Add(addBtn); add.Children.Add(scope); add.Children.Add(tb);
            p.Children.Add(add);
            var imp = Btn("Import from a standards profile", () => { var n = Prompt("Standards profile name", ""); if (n != null) Cmd("memory.import", ("project", _docTitle), ("profile", n)); });
            imp.Margin = new Thickness(0, 8, 0, 0); imp.HorizontalAlignment = HorizontalAlignment.Left; p.Children.Add(imp);
            foreach (var r in _rules)
            {
                var id = Arg.GetString(r, "id");
                var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
                var on = new CheckBox { IsChecked = Arg.GetBool(r, "enabled") == true, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Apply this rule" };
                on.Click += (_, __) => Cmd("memory.update", ("project", _docTitle), ("id", id), ("enabled", on.IsChecked == true));
                row.Children.Add(on);
                var del = LinkBtn("Delete", () => Cmd("memory.update", ("project", _docTitle), ("id", id), ("delete", true)));
                DockPanel.SetDock(del, Dock.Right); row.Children.Add(del);
                var src = T("  " + Arg.GetString(r, "scope") + " · " + Arg.GetString(r, "source"), 11, Faint, mono: true); DockPanel.SetDock(src, Dock.Right); row.Children.Add(src);
                row.Children.Add(T("[" + id + "] " + Arg.GetString(r, "text"), 12.5, Arg.GetBool(r, "enabled") == true ? Text : Faint));
                p.Children.Add(row);
            }
            return new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        private static string Prompt(string title, string value)
        {
            var w = new Window { Title = title, Width = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize, Background = B(Ground) };
            var tb = new TextBox { Text = value ?? "", Margin = new Thickness(12), Padding = new Thickness(6) };
            var ok = new Button { Content = "OK", IsDefault = true, Margin = new Thickness(12, 0, 12, 12), Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Right };
            string result = null; ok.Click += (_, __) => { result = tb.Text; w.Close(); };
            var p = new StackPanel(); p.Children.Add(tb); p.Children.Add(ok); w.Content = p; tb.Focus(); w.ShowDialog();
            return string.IsNullOrWhiteSpace(result) ? null : result.Trim();
        }

        // ================================================================ settings

        private UIElement SettingsScreen()
        {
            var p = new StackPanel();
            p.Children.Add(T("Settings", 16, Text, bold: true));

            p.Children.Add(Pad(Label("Providers")));
            var prov = new StackPanel();
            prov.Children.Add(T("Claude uses the company API key set by IT. ChatGPT uses your own sign-in through Codex.", 12, Muted));
            var pr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            pr.Children.Add(Btn("Sign in to ChatGPT", () => Cmd("login", ("provider", "openai")), primary: true));
            pr.Children.Add(Spaced(Btn("Check ChatGPT account", () => Cmd("account", ("provider", "openai")))));
            prov.Children.Add(pr);
            if (_policy != null) prov.Children.Add(T("Claude key: " + Arg.GetString(_policy, "anthropic_key"), 12, Muted));
            p.Children.Add(CardBox(prov));

            p.Children.Add(Pad(Label("Spend")));
            var sp = new StackPanel();
            double month = _spend != null && _spend.TryGetValue("month_usd", out var mu) ? Convert.ToDouble(mu) : 0, lim = _spend != null && _spend.TryGetValue("month_limit_usd", out var ml) ? Convert.ToDouble(ml) : 0;
            sp.Children.Add(T("$" + month.ToString("0.00") + (lim > 0 ? " of $" + lim.ToString("0") + " this month" : " this month (no limit set)"), 13, Text, bold: true));
            if (lim > 0) sp.Children.Add(new ProgressBar { Value = Math.Min(100, month / lim * 100), Height = 8, Margin = new Thickness(0, 8, 0, 0), Foreground = B(month / lim >= 0.8 ? Amber : Green), Background = B(Ground), BorderThickness = new Thickness(0) });
            if (_spend != null && Arg.GetString(_spend, "warning") is string w) sp.Children.Add(T(w, 12, Amber));
            p.Children.Add(CardBox(sp));

            p.Children.Add(Pad(Label("Preferences")));
            var prefs = new StackPanel();
            var size = new Slider { Minimum = 0.85, Maximum = 1.4, Value = _prefs.TextScale, TickFrequency = 0.05, IsSnapToTickEnabled = true, Width = 200, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Text size" };
            size.ValueChanged += (_, __) => { _prefs.TextScale = size.Value; _prefs.Save(); ApplyTextScale(); };
            prefs.Children.Add(T("Text size", 12, Muted)); prefs.Children.Add(size);
            prefs.Children.Add(Toggle("Reduce motion", _prefs.ReduceMotion, v => _prefs.ReduceMotion = v));
            prefs.Children.Add(Toggle("Compact density", _prefs.Compact, v => { _prefs.Compact = v; ApplyTextScale(); }));
            prefs.Children.Add(Toggle("Sound when a task ends", _prefs.Sound, v => _prefs.Sound = v));
            prefs.Children.Add(Toggle("Windows notification when a task ends", _prefs.Notify, v => _prefs.Notify = v));
            prefs.Children.Add(Toggle("Keep the chat scrolled to the newest message", _prefs.AutoScroll, v => _prefs.AutoScroll = v));
            p.Children.Add(CardBox(prefs));

            p.Children.Add(Pad(Label("Keyboard")));
            p.Children.Add(CardBox(T("Enter send · Shift+Enter new line · ↑ edit last · Esc stop · Ctrl+K commands · Ctrl+L new conversation · Ctrl+1…6 screens · / flows", 12, Muted, mono: true)));

            p.Children.Add(Pad(Label("Diagnostics")));
            var dg = new StackPanel();
            dg.Children.Add(T(_diagnose == null ? "Run diagnostics to check Revit, the providers and the policy. No secret is shown." : Json.Write(_diagnose), 11.5, Muted, mono: true));
            var dr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            dr.Children.Add(Btn("Run diagnostics", () => Cmd("diagnose")));
            dr.Children.Add(Spaced(Btn("Restart assistant", () => { try { _proc?.Kill(); } catch (Exception) { } _proc = null; EnsureProcess(); })));
            dr.Children.Add(Spaced(Btn("Show welcome again", () => { _prefs.Onboarded = false; _prefs.Save(); Onboarding(); })));
            dg.Children.Add(dr);
            p.Children.Add(CardBox(dg));
            return new ScrollViewer { Content = p, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        private UIElement Toggle(string label, bool value, Action<bool> set)
        {
            var cb = new CheckBox { Content = T(label, 12.5, Text), IsChecked = value, Margin = new Thickness(0, 8, 0, 0) };
            cb.Click += (_, __) => { set(cb.IsChecked == true); _prefs.Save(); };
            return cb;
        }

        private void ApplyTextScale()
        {
            LayoutTransform = Math.Abs(_prefs.TextScale - 1) < 0.01 ? Transform.Identity : new ScaleTransform(_prefs.TextScale, _prefs.TextScale);
            _log.Margin = _prefs.Compact ? new Thickness(0) : new Thickness(0, 4, 0, 4);
        }

        // ================================================================ onboarding

        private void Onboarding()
        {
            var steps = new[]
            {
                ("1 · Choose a provider", "Claude runs on the company account (IT sets the key). ChatGPT uses your own sign-in. You can switch at any time without losing the conversation."),
                ("2 · Decide what it may change", "Consult, Plan and QC never change the model. Execute shows every change for approval. Edit, Delete, Sync and Publish are separate switches."),
                ("3 · Try a first task", "Type /health for a model health summary, or select elements and ask what is wrong with them."),
            };
            var i = 0;
            var title = T("", 16, Text, bold: true); var text = T("", 13, Muted);
            var w = new Window { Title = "Welcome to Volta Assistant", Width = 460, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize, Background = B(Ground) };
            var next = Btn("Next", () => { }, primary: true);
            void Render() { title.Text = steps[i].Item1; text.Text = steps[i].Item2; ((TextBlock)((Border)next.Content).Child).Text = i == steps.Length - 1 ? "Start" : "Next"; }
            next.Click += (_, __) => { if (i < steps.Length - 1) { i++; Render(); } else { _prefs.Onboarded = true; _prefs.Save(); w.Close(); _input.Text = "/health"; } };
            var p = new StackPanel { Margin = new Thickness(20) };
            p.Children.Add(GlyphTile(Icons.Glyph.Agents, 34)); p.Children.Add(Pad(title)); p.Children.Add(text);
            next.Margin = new Thickness(0, 16, 0, 0); next.HorizontalAlignment = HorizontalAlignment.Right; p.Children.Add(next);
            w.Content = p; Render(); w.ShowDialog();
        }

        // ================================================================ process and events

        private static string ExePath()
        {
            var dir = Path.GetDirectoryName(typeof(AssistantPage).Assembly.Location) ?? "";
            foreach (var c in new[] { Path.Combine(dir, "assistant", "Bimbridge.Assistant.exe"), Path.Combine(dir, "..", "assistant", "Bimbridge.Assistant.exe"), Path.Combine(dir, "Bimbridge.Assistant.exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimbridge", "bin", "assistant", "Bimbridge.Assistant.exe") })
                if (File.Exists(c)) return Path.GetFullPath(c);
            return null;
        }

        private bool EnsureProcess()
        {
            if (_proc != null && !_proc.HasExited) return true;
            var exe = ExePath();
            if (exe == null) { AddNote("The assistant is not installed (Bimbridge.Assistant.exe missing). Run Setup › Repair.", Amber); SetStatus("Not installed", Red); return false; }
            _proc = Process.Start(new ProcessStartInfo(exe) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8 });
            _proc.OutputDataReceived += (_, e) => { if (e.Data != null) Dispatcher.BeginInvoke(new Action(() => OnEvent(e.Data))); };
            _proc.EnableRaisingEvents = true;
            _proc.Exited += (_, __) => Dispatcher.BeginInvoke(new Action(() => { SetStatus("Assistant stopped; it restarts on the next request", Amber); _busy = false; }));
            _proc.BeginOutputReadLine();
            return true;
        }

        private void Send(Dictionary<string, object> m)
        {
            if (!EnsureProcess()) return;
            try { _proc.StandardInput.WriteLine(Json.Write(m)); _proc.StandardInput.Flush(); } catch (Exception ex) { AddNote("assistant process: " + ex.Message, Amber); }
        }

        private void Cmd(string cmd, params (string k, object v)[] kv)
        {
            var m = new Dictionary<string, object> { ["cmd"] = cmd };
            foreach (var (k, v) in kv) if (v != null) m[k] = v;
            Send(m);
        }

        private void OnEvent(string line)
        {
            Dictionary<string, object> e; try { e = Json.ParseObject(line); } catch { return; }
            var conv = Arg.GetString(e, "conversation");
            switch (Arg.GetString(e, "ev"))
            {
                case "ready":
                    if (e.TryGetValue("flows", out var fl) && fl is IEnumerable<object> fls) _flows = fls.OfType<Dictionary<string, object>>().ToList();
                    if (e.TryGetValue("policy", out var po)) _policy = po as Dictionary<string, object>;
                    if ((Arg.GetLong(e, "recovered_tasks") ?? 0) > 0) AddNote(Arg.GetLong(e, "recovered_tasks") + " task(s) were interrupted when Revit closed. Resume them in Tasks.", Amber);
                    Cmd("tasks");
                    break;
                case "conversation":
                    if (e.TryGetValue("summary", out var s) && s is Dictionary<string, object> sd)
                    {
                        _conversation = Arg.GetString(sd, "id");
                        if (Arg.GetString(sd, "spent_usd") is string spent) _spendText.Text = "$" + spent;
                    }
                    if (Arg.GetString(e, "task") is string tid) _task = tid;
                    if (Arg.GetString(e, "manifest") is string mf)
                    {
                        var exp = new Expander { Header = T("Context sent", 11.5, Faint), Content = T(mf, 11.5, Faint, mono: true), Margin = new Thickness(0, 0, 0, 8) };
                        _log.Children.Add(exp);
                    }
                    if (e.TryGetValue("history", out var h) && h is IEnumerable<object> hist)
                    {
                        _log.Children.Clear();
                        foreach (var msg in hist.OfType<Dictionary<string, object>>()) AddBubble(Arg.GetString(msg, "role") == "user" ? "you" : "assistant", Arg.GetString(msg, "text"), Arg.GetString(msg, "role") != "user");
                    }
                    if (e.TryGetValue("receipts", out var rc) && rc is IEnumerable<object> rcl) { _receipts.Clear(); _receipts.AddRange(rcl.OfType<Dictionary<string, object>>()); }
                    if (_screen == Screen.Library) Cmd("list");
                    break;
                case "status": SetStatus(Arg.GetString(e, "text"), Pink); break;
                case "text":
                    if (_streaming == null) { _streamText = ""; _streaming = AddBubble("assistant", "", true); _stepCard = null; }
                    _streamText += Arg.GetString(e, "text"); Fill(_streaming, _streamText.TrimEnd()); ScrollEnd();
                    break;
                case "tool": StepCard(Arg.GetString(e, "command") ?? "", Arg.GetString(e, "result") ?? "", Arg.GetBool(e, "denied") == true); break;
                case "image": AddImage(Arg.GetString(e, "file")); break;
                case "receipt": if (e.TryGetValue("receipt", out var r) && r is Dictionary<string, object> rd) { _receipts.Add(rd); UpdateBadges(); } break;
                case "confirm":
                    _confirms.Add(e); UpdateBadges(); SetStatus("Waiting for your approval", Amber);
                    var go = Btn("Review " + _confirms.Count + " change(s)", () => Show(Screen.Review), primary: true); go.Margin = new Thickness(0, 0, 0, 10); go.HorizontalAlignment = HorizontalAlignment.Left;
                    _log.Children.Add(go); ScrollEnd();
                    if (_prefs.Sound) System.Media.SystemSounds.Asterisk.Play();
                    break;
                case "task":
                    if (e.TryGetValue("task", out var t) && t is Dictionary<string, object> td)
                    {
                        var id = Arg.GetString(td, "id"); var was = _taskById.TryGetValue(id, out var old) ? Arg.GetString(old, "state") : null;
                        _taskById[id] = td;
                        var st = Arg.GetString(td, "state");
                        if (was == "running" && st == "done" || was == "queued" && st == "running") Notify(Arg.GetString(td, "title"), st == "done" ? "Task finished" : "Queued task started");
                        if (_screen == Screen.Tasks || _screen == Screen.Findings) Refresh(); else UpdateBadges();
                    }
                    break;
                case "tasks":
                    if (e.TryGetValue("tasks", out var ts) && ts is IEnumerable<object> tsl) foreach (var x in tsl.OfType<Dictionary<string, object>>()) _taskById[Arg.GetString(x, "id")] = x;
                    Refresh(); break;
                case "memory": if (e.TryGetValue("rules", out var rl) && rl is IEnumerable<object> rll) _rules = rll.OfType<Dictionary<string, object>>().ToList(); if (_screen == Screen.Library) Refresh(); break;
                case "list": case "search":
                    var key = Arg.GetString(e, "ev") == "list" ? "conversations" : "results";
                    if (e.TryGetValue(key, out var cl) && cl is IEnumerable<object> cll) _conversations = cll.OfType<Dictionary<string, object>>().ToList();
                    if (_screen == Screen.Library) Refresh(); break;
                case "spend":
                    _spend = e;
                    _spendText.Text = "$" + Arg.GetString(e, "month_usd") + " month";
                    if (Arg.GetString(e, "warning") is string w) AddNote(w, Amber);
                    if (_screen == Screen.Settings) Refresh(); break;
                case "diagnose": _diagnose = e; if (e.TryGetValue("policy", out var dp)) _policy = dp as Dictionary<string, object>; Show(Screen.Settings); break;
                case "done":
                    Choices(); _streaming = null; _stepCard = null; _busy = false; SetStatus("Ready", Green);
                    if (e.TryGetValue("usage", out var u) && u is Dictionary<string, object> ud && ud.TryGetValue("spent_usd", out var sp)) _spendText.Text = "$" + sp + " conv.";
                    if (_prefs.Sound) System.Media.SystemSounds.Beep.Play();
                    break;
                case "error": _streaming = null; _busy = false; SetStatus("Stopped", Amber); AddNote(Arg.GetString(e, "message"), Red); break;
                case "exported":
                    var f = Arg.GetString(e, "file"); AddNote("Saved " + f, Green);
                    try { Process.Start(new ProcessStartInfo(f) { UseShellExecute = true }); } catch (Exception) { }
                    break;
                case "undo": AddNote("Task reverted: " + (Arg.GetString(e, "result") ?? "").Split('\n')[0], Green); break;
                case "login":
                    var url = e.TryGetValue("result", out var lr) && lr is Dictionary<string, object> lrd ? Arg.GetString(lrd, "authUrl") : null;
                    if (url != null) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { } AddNote("Sign in with ChatGPT in the browser window that opened.", Muted); }
                    else AddNote(line, Muted);
                    break;
                case "account": AddNote("ChatGPT: " + Json.Write(e.TryGetValue("result", out var ar) ? ar : null), Muted); break;
                case "shown": case "deleted": if (_screen == Screen.Library) Cmd("list"); break;
            }
        }

        private void Notify(string title, string text)
        {
            if (!_prefs.Notify) return;
            try
            {
                var area = SystemParameters.WorkArea;
                var tb = new TextBlock { Text = "Volta Assistant · " + text + "\n" + (title ?? ""), Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14) };
                var w = new Window { WindowStyle = WindowStyle.None, AllowsTransparency = true, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false, ShowActivated = false, Width = 320, SizeToContent = SizeToContent.Height, Background = new SolidColorBrush(Color.FromRgb(0x19, 0x17, 0x19)), Content = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x20, 0x3C)), BorderThickness = new Thickness(0, 0, 0, 3), Child = tb } };
                w.Loaded += (_, __) => { w.Left = area.Right - w.ActualWidth - 16; w.Top = area.Bottom - w.ActualHeight - 16; };
                w.MouseLeftButtonUp += (_, __) => w.Close();
                w.Show();
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
                timer.Tick += (_, __) => { timer.Stop(); w.Close(); }; timer.Start();
            }
            catch (Exception) { }
            if (_prefs.Sound) System.Media.SystemSounds.Exclamation.Play();
        }

        /// <summary>Per-person interface preferences (%LOCALAPPDATA%\Bimbridge\volta\assistant\ui.json).</summary>
        private sealed class Prefs
        {
            public string Provider, Model, Mode;
            public double TextScale = 1;
            public bool ReduceMotion, Compact, Sound = true, Notify = true, AutoScroll = true, Onboarded;
            private static string FilePath => Path.Combine(Bimbridge.Engine.Volta.VoltaPaths.Root, "assistant", "ui.json");
            public static Prefs Load()
            {
                var p = new Prefs();
                try
                {
                    if (!File.Exists(FilePath)) return p;
                    var d = Json.ParseObject(File.ReadAllText(FilePath));
                    p.Provider = Arg.GetString(d, "provider"); p.Model = Arg.GetString(d, "model"); p.Mode = Arg.GetString(d, "mode");
                    p.TextScale = d.TryGetValue("text_scale", out var ts) ? Convert.ToDouble(ts) : 1;
                    p.ReduceMotion = Arg.GetBool(d, "reduce_motion") ?? false; p.Compact = Arg.GetBool(d, "compact") ?? false; p.Sound = Arg.GetBool(d, "sound") ?? true;
                    p.Notify = Arg.GetBool(d, "notify") ?? true; p.AutoScroll = Arg.GetBool(d, "auto_scroll") ?? true; p.Onboarded = Arg.GetBool(d, "onboarded") ?? false;
                }
                catch (Exception) { }
                return p;
            }
            public void Save()
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    File.WriteAllText(FilePath, Json.Write(new Dictionary<string, object> { ["provider"] = Provider, ["model"] = Model, ["mode"] = Mode, ["text_scale"] = TextScale, ["reduce_motion"] = ReduceMotion, ["compact"] = Compact, ["sound"] = Sound, ["notify"] = Notify, ["auto_scroll"] = AutoScroll, ["onboarded"] = Onboarded }));
                }
                catch (Exception) { }
            }
        }
    }
}
