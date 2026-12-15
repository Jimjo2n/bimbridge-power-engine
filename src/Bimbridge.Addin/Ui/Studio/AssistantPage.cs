// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Bimbridge.Addin.Revit;
using Bimbridge.Protocol;
using static Bimbridge.Addin.Ui.Studio.StudioTheme;

namespace Bimbridge.Addin.Ui.Studio
{
    /// <summary>
    /// 2.0 Volta assistant page (scope §17–18): chat with Claude (company key) or ChatGPT/Codex (the person's own sign-in), progressive
    /// replies, cancel, option buttons, mode and separate edit/delete/sync/publish grants, and the context manifest that is sent.
    /// The model runs in Bimbridge.Assistant.exe; this page only reads its JSONL events on the UI thread.
    /// </summary>
    internal sealed class AssistantPage : Grid
    {
        public static readonly AssistantPage Instance = new AssistantPage();

        private readonly StackPanel _log = new StackPanel();
        private readonly ScrollViewer _scroll;
        private readonly TextBox _input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxHeight = 160, Padding = new Thickness(8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly ComboBox _provider = new ComboBox { Width = 120 }, _model = new ComboBox { Width = 150 }, _mode = new ComboBox { Width = 100 };
        private readonly CheckBox _edit = new CheckBox { Content = "Edit" }, _delete = new CheckBox { Content = "Delete" }, _sync = new CheckBox { Content = "Sync" }, _publish = new CheckBox { Content = "Publish" };
        private readonly TextBlock _status = T("", 11, Faint);
        private Process _proc;
        private string _conversation;
        private TextBlock _streaming;

        private AssistantPage()
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            MinHeight = 420;

            foreach (var p in new[] { "Claude", "ChatGPT" }) _provider.Items.Add(p);
            foreach (var m in new[] { "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5" }) _model.Items.Add(m);
            foreach (var m in new[] { "consult", "plan", "execute", "automate", "qc" }) _mode.Items.Add(m);
            _provider.SelectedIndex = 0; _model.SelectedIndex = 0; _mode.SelectedIndex = 0;
            _provider.SelectionChanged += (_, __) => _model.IsEnabled = _provider.SelectedIndex == 0;

            var head = new StackPanel();
            head.Children.Add(T("Assistant", 18, Text, bold: true));
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
            foreach (UIElement e in new UIElement[] { _provider, _model, _mode }) { ((FrameworkElement)e).Margin = new Thickness(0, 0, 6, 4); row.Children.Add(e); }
            row.Children.Add(Btn("New", () => { _conversation = null; _log.Children.Clear(); }));
            row.Children.Add(Btn("ChatGPT sign-in", () => SendCmd(new Dictionary<string, object> { ["cmd"] = "login", ["provider"] = "openai" })));
            row.Children.Add(Btn("Diagnostics", () => SendCmd(new Dictionary<string, object> { ["cmd"] = "diagnose" })));
            head.Children.Add(row);
            var grants = new WrapPanel();
            grants.Children.Add(Label("Allow", Muted));
            foreach (var c in new[] { _edit, _delete, _sync, _publish }) { c.Margin = new Thickness(8, 0, 4, 0); c.Foreground = B(Muted); grants.Children.Add(c); }
            head.Children.Add(grants);
            head.Children.Add(_status);
            Children.Add(head);

            _scroll = new ScrollViewer { Content = _log, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 8) };
            SetRow(_scroll, 1); Children.Add(_scroll);

            var foot = new DockPanel();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            buttons.Children.Add(Btn("Send", Send, primary: true));
            buttons.Children.Add(Btn("Cancel", () => { if (_conversation != null) SendCmd(new Dictionary<string, object> { ["cmd"] = "cancel", ["conversation"] = _conversation }); }));
            DockPanel.SetDock(buttons, Dock.Bottom);
            foot.Children.Add(buttons);
            foot.Children.Add(_input);
            SetRow(foot, 2); Children.Add(foot);
        }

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
            if (exe == null) { Add("system", "The assistant is not installed (Bimbridge.Assistant.exe missing). Run the installer's Repair.", Amber); return false; }
            _proc = Process.Start(new ProcessStartInfo(exe) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            _proc.OutputDataReceived += (_, e) => { if (e.Data != null) Dispatcher.BeginInvoke(new Action(() => OnEvent(e.Data))); };
            _proc.BeginOutputReadLine();
            return true;
        }

        private void SendCmd(Dictionary<string, object> m)
        {
            if (!EnsureProcess()) return;
            try { _proc.StandardInput.WriteLine(Json.Write(m)); _proc.StandardInput.Flush(); } catch (Exception ex) { Add("system", "assistant process: " + ex.Message, Amber); }
        }

        private void Send()
        {
            var text = _input.Text.Trim(); if (text.Length == 0) return;
            _input.Clear();
            Add("you", text, Text);
            var provider = _provider.SelectedIndex == 1 ? "openai" : "anthropic";
            var model = provider == "anthropic" ? _model.SelectedItem as string : null;
            var mode = _mode.SelectedItem as string;
            var grant = new Dictionary<string, object> { ["edit"] = _edit.IsChecked == true, ["delete"] = _delete.IsChecked == true, ["sync"] = _sync.IsChecked == true, ["publish"] = _publish.IsChecked == true };
            var conv = _conversation;
            // The context is read on the Revit thread (document, view, selection) and then sent.
            StudioActions.Run(app =>
            {
                var ctx = new Dictionary<string, object>();
                var uidoc = app.ActiveUIDocument;
                if (uidoc != null)
                {
                    ctx["document"] = uidoc.Document.Title; ctx["doc"] = DocRegistry.Instance.IdOf(uidoc.Document);
                    ctx["view"] = uidoc.ActiveView?.Name;
                    ctx["selection"] = uidoc.Selection.GetElementIds().Take(200).Select(i => (object)Ids.ToLong(i).ToString()).ToList();
                }
                var msg = new Dictionary<string, object> { ["cmd"] = "send", ["provider"] = provider, ["model"] = model, ["mode"] = mode, ["text"] = text, ["context"] = ctx, ["grant"] = grant };
                if (conv != null) msg["conversation"] = conv;
                Dispatcher.BeginInvoke(new Action(() => SendCmd(msg)));
            });
        }

        private void OnEvent(string line)
        {
            Dictionary<string, object> e; try { e = Json.ParseObject(line); } catch { return; }
            switch (Arg.GetString(e, "ev"))
            {
                case "conversation":
                    if (e.TryGetValue("summary", out var s) && s is Dictionary<string, object> sd) { _conversation = Arg.GetString(sd, "id"); _status.Text = Arg.GetString(sd, "title") + " · " + Arg.GetString(sd, "provider") + " · " + Arg.GetString(sd, "mode"); }
                    if (Arg.GetString(e, "manifest") is string mf) Add("context", mf, Faint);
                    break;
                case "text":
                    if (_streaming == null) _streaming = Add("assistant", "", Text);
                    _streaming.Text += Arg.GetString(e, "text");
                    break;
                case "tool":
                    _streaming = null;
                    var denied = Arg.GetBool(e, "denied") == true;
                    var res = Arg.GetString(e, "result") ?? "";
                    Add(denied ? "blocked" : "step", Arg.GetString(e, "command") + "\n" + (res.Length > 600 ? res.Substring(0, 600) + "…" : res), denied ? Amber : Muted, mono: true);
                    break;
                case "done":
                    Choices(); _streaming = null;
                    if (e.TryGetValue("usage", out var u) && u is Dictionary<string, object> ud && ud.TryGetValue("spent_usd", out var sp)) _status.Text += " · $" + sp;
                    break;
                case "error": _streaming = null; Add("error", Arg.GetString(e, "message"), Red); break;
                case "login":
                    var url = e.TryGetValue("result", out var r) && r is Dictionary<string, object> rd ? Arg.GetString(rd, "authUrl") : null;
                    if (url != null) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } Add("system", "Sign in with ChatGPT in the browser window that opened.", Muted); }
                    else Add("system", line, Muted, mono: true);
                    break;
                default: Add("system", line, Faint, mono: true); break;
            }
            _scroll.ScrollToEnd();
        }

        /// <summary>Lines "[choice] text" in the last reply become buttons (scope §18.1: selection buttons).</summary>
        private void Choices()
        {
            if (_streaming == null) return;
            var opts = _streaming.Text.Split('\n').Where(l => l.TrimStart().StartsWith("[choice]", StringComparison.OrdinalIgnoreCase)).Select(l => l.Trim().Substring(8).Trim()).Where(l => l.Length > 0).ToList();
            if (opts.Count == 0) return;
            var wrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
            foreach (var o in opts) { var pick = o; wrap.Children.Add(Btn(o, () => { _input.Text = pick; Send(); })); }
            _log.Children.Add(wrap);
        }

        private TextBlock Add(string who, string text, Color color, bool mono = false)
        {
            var body = T(text, mono ? 11.5 : 13, color, mono: mono); body.TextWrapping = TextWrapping.Wrap;
            var box = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            box.Children.Add(Label(who, who == "assistant" ? Pink : Faint));
            box.Children.Add(body);
            _log.Children.Add(box);
            return body;
        }
    }
}
