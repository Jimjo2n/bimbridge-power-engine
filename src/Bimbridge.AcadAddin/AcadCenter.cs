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
            var header = Theme.Header("BIMBRIDGE · AutoCAD", "La IA trabaja con tus dibujos y pasa bloques a Revit", out _sub, out _pill, out _pillText);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);
            var tabs = Theme.Segmented(new[] { "Estado", "Actividad", "Ayuda" }, "Estado", v => { _page = v == "Estado" ? "status" : v == "Actividad" ? "activity" : "help"; Refresh(); });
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
                paused ? "IA en pausa" : sessions.Count > 0 ? "IA conectada" : "Esperando IA", true);
            if (_page == "activity") Activity();
            else if (_page == "help") Help();
            else Status(sessions, paused);
        }

        private void Status(System.Collections.Generic.List<Bimbridge.Engine.Session> sessions, bool paused)
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            var stats = new UniformGrid3();
            stats.Add(Theme.Stat(sessions.Count.ToString(), "agentes", "conectados ahora"));
            stats.Add(Theme.Stat(doc == null ? "0" : AcadMarks.Count(doc.Name).ToString(), "bloques", "marcados para Revit"));
            stats.Add(Theme.Stat(AcadApp.Config.BlockDynamicCode ? "No" : "Sí", "C# dinámico", AcadApp.Config.BlockDynamicCode ? "bloqueado" : "permitido"));
            _body.Children.Add(Theme.Card(stats.Panel));
            _body.Children.Add(Theme.Section("Agentes", "Quién está usando este AutoCAD"));
            if (sessions.Count == 0) _body.Children.Add(Theme.Card(Theme.Label("Ninguna IA conectada. Abre Claude o Codex con BIMBRIDGE y pídele que lea el dibujo.", 13, false, Theme.Muted)));
            foreach (var s in sessions)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(Theme.Dot(Theme.ClientColor(s.ClientName), 10));
                row.Children.Add(new TextBlock { Text = "  " + s.DisplayName, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock { Text = "   " + s.Requests + " peticiones · " + (s.LastOp ?? "—"), Foreground = Theme.B(Theme.Muted), VerticalAlignment = VerticalAlignment.Center });
                _body.Children.Add(Theme.Card(row, new Thickness(14, 10, 14, 10)));
            }
            _body.Children.Add(Theme.Section("Flujo CAD → Revit", null));
            var flow = new StackPanel();
            flow.Children.Add(Step("1", "Selecciona bloques y pulsa Enviar a Revit (o Bloque → familia)."));
            flow.Children.Add(Step("2", "La IA lee la geometría visible, atributos y estado dinámico."));
            flow.Children.Add(Step("3", "Revit muestra la vista previa: tamaño impreso, punto de inserción, mapeo."));
            flow.Children.Add(Step("4", "Confirmas y se aplica con una sola transacción (deshacer con Ctrl+Z)."));
            _body.Children.Add(Theme.Card(flow));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            var p = Theme.Button(paused ? "Reanudar IA" : "Pausar IA", paused ? Theme.Kind.Primary : Theme.Kind.Danger);
            p.Click += (s, e) => AcadRibbon.TogglePause();
            var c = Theme.Button(AcadApp.Config.BlockDynamicCode ? "Permitir C#" : "Bloquear C#");
            c.Margin = new Thickness(8, 0, 0, 0);
            c.Click += (s, e) => AcadRibbon.ToggleCsLock();
            buttons.Children.Add(p); buttons.Children.Add(c);
            _body.Children.Add(buttons);
            _body.Children.Add(Theme.FooterNote("La pausa se comparte con Revit. AutoCAD " + AcadApp.Version + " · add-in " + AcadApp.AddinVersion));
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
            _body.Children.Add(Theme.Section("Actividad reciente", "Lo último que hizo la IA en este AutoCAD"));
            var items = AcadRibbon.RecentActivity();
            var list = new StackPanel();
            if (items.Count == 0) list.Children.Add(Theme.Label("Sin actividad todavía.", 13, false, Theme.Muted));
            foreach (var i in items) list.Children.Add(new TextBlock { Text = i, FontFamily = Theme.Mono, FontSize = 12, Margin = new Thickness(0, 2, 0, 2) });
            _body.Children.Add(Theme.Card(list));
            _body.Children.Add(Theme.FooterNote("Registro completo: %LOCALAPPDATA%\\Bimbridge\\acad-audit.jsonl"));
        }

        private void Help()
        {
            _body.Children.Add(Theme.Section("Qué puedes pedirle a la IA", null));
            var list = new StackPanel();
            foreach (var t in new[]
            {
                "«Lee las capas, bloques y escalas de este dibujo.»",
                "«Pasa los bloques marcados a Revit como luminarias, con vista previa.»",
                "«Convierte este bloque en el símbolo 2D (Coarse) de la familia, sin tocar el 3D.»",
                "«Inserta el bloque X en la capa E-LITE y ajusta su estado dinámico.»",
                "«Exporta estos detalles con WBLOCK y dime qué se quedó fuera.»",
            }) list.Children.Add(new TextBlock { Text = t, Margin = new Thickness(0, 4, 0, 4), TextWrapping = TextWrapping.Wrap });
            _body.Children.Add(Theme.Card(list));
            _body.Children.Add(Theme.FooterNote("Comandos: BIMBRIDGE_ESTADO, BIMBRIDGE_PAUSA, BIMBRIDGE_BLOQUEAR_CSHARP, BIMBRIDGE_MARCAR"));
        }

        /// <summary>Three equal columns for the stat row.</summary>
        private sealed class UniformGrid3
        {
            public readonly System.Windows.Controls.Primitives.UniformGrid Panel = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
            public void Add(UIElement e) => Panel.Children.Add(e);
        }
    }
}
