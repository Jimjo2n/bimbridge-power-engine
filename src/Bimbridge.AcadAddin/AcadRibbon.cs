// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Autodesk.Windows;
using Bimbridge.Addin.Ui;
using Bimbridge.Engine;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace Bimbridge.AcadAddin
{
    /// <summary>
    /// "BIMBRIDGE" tab in AutoCAD with the same look as Revit: same vector icons (Ui/Icons.cs, linked) and the same
    /// control center window. Pause is shared with Revit (same paused.on flag), so one click stops the AI in both programs.
    /// The AutoCAD ribbon has no hover animation API: state changes swap the icon (pause → play), like in Revit.
    /// </summary>
    internal static class AcadRibbon
    {
        private static RibbonButton _status, _pause, _cs, _send;
        private static PauseSwitch _pauseFlag;
        private static readonly List<string> Activity = new List<string>();
        private static AcadCenter _center;

        public static void Install()
        {
            _pauseFlag = new PauseSwitch(AcadApp.Home);
            AcadHandler.Activity += a => Dispatch(() =>
            {
                lock (Activity) { Activity.Insert(0, DateTime.Now.ToString("HH:mm:ss") + "  " + a); if (Activity.Count > 40) Activity.RemoveAt(40); }
                _center?.Refresh();
            });
            if (ComponentManager.Ribbon != null) Build();
            else ComponentManager.ItemInitialized += OnInit;
        }

        private static void OnInit(object s, RibbonItemEventArgs e)
        {
            if (ComponentManager.Ribbon == null) return;
            ComponentManager.ItemInitialized -= OnInit;
            Build();
        }

        private static void Build()
        {
            try
            {
                var ribbon = ComponentManager.Ribbon;
                foreach (var t in ribbon.Tabs) if (t.Id == "BIMBRIDGE") return;
                var tab = new RibbonTab { Title = "BIMBRIDGE", Id = "BIMBRIDGE" };
                _status = Big("Estado", "Centro de control: conexión con la IA, actividad y ajustes", Icons.Status(Theme.Green, 32), Icons.Status(Theme.Green, 16), () => ShowCenter("status"));
                _pause = Big("Pausar IA", "Detiene la IA en AutoCAD y en Revit (un clic)", Icons.Pause(false, 32), Icons.Pause(false, 16), TogglePause);
                _cs = Big("C# permitido", "Bloquea o permite que la IA ejecute código C# dinámico", Icons.Mode(false, 32), Icons.Mode(false, 16), ToggleCsLock);
                tab.Panels.Add(Panel("Agente", _status, _pause, _cs));

                _send = Big("Enviar a Revit", "Marca los bloques seleccionados para que la IA los pase a Revit (vista previa primero)", Icons.CadToRevit(32), Icons.CadToRevit(16),
                    () => Run("BIMBRIDGE_MARCAR "));
                var fam = Big("Bloque → familia", "Marca un bloque para convertir su geometría visible en símbolo 2D de familia (Coarse) con vista previa", Icons.BlockToFamily(32), Icons.BlockToFamily(16),
                    () => Run("BIMBRIDGE_MARCAR "));
                tab.Panels.Add(Panel("CAD → Revit", _send, fam));

                var journal = Big("Registro", "Abre el registro de cambios hechos por la IA en este dibujo", Icons.Journal(32), Icons.Journal(16), () => ShowCenter("activity"));
                var help = Big("Ayuda", "Qué puede hacer la IA en AutoCAD y cómo pedirlo", Icons.Help(32), Icons.Help(16), () => ShowCenter("help"));
                tab.Panels.Add(Panel("Información", journal, help));
                ribbon.Tabs.Add(tab);
                Refresh();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                timer.Tick += (s, e) => Refresh();
                timer.Start();
            }
            catch (Exception ex) { AcadApp.Log("Ribbon not created (AutoCAD carries on): " + ex.Message); }
        }

        private static RibbonPanel Panel(string title, params RibbonItem[] items)
        {
            var src = new RibbonPanelSource { Title = title };
            foreach (var i in items) src.Items.Add(i);
            return new RibbonPanel { Source = src };
        }

        private static RibbonButton Big(string text, string tip, ImageSource large, ImageSource small, Action click) => new RibbonButton
        {
            Text = text, ShowText = true, ShowImage = true, Size = RibbonItemSize.Large, Orientation = Orientation.Vertical,
            LargeImage = large, Image = small, ToolTip = new RibbonToolTip { Title = text, Content = tip },
            CommandHandler = new Relay(click),
        };

        private static void Run(string command) => AcApp.DocumentManager.MdiActiveDocument?.SendStringToExecute(command, true, false, false);

        public static void ShowCenter(string page)
        {
            if (_center == null || !_center.IsLoaded) { _center = new AcadCenter(); _center.Closed += (s, e) => _center = null; }
            _center.Show(page);
        }

        public static void TogglePause() { _pauseFlag?.Toggle(); Refresh(); }

        public static void ToggleCsLock()
        {
            var on = !AcadApp.Config.BlockDynamicCode;
            try { DynamicCodePolicy.SaveBlocked(EngineConfig.DefaultPath, on); AcadApp.Config.BlockDynamicCode = on; }
            catch (Exception ex) { AcadApp.Log("Could not save the C# block: " + ex.Message); }
            Refresh();
        }

        public static IList<string> RecentActivity() { lock (Activity) return Activity.ToArray(); }
        public static bool Paused => _pauseFlag?.On ?? false;

        /// <summary>Updates icons and labels from the live state (pause can also change from Revit).</summary>
        public static void Refresh()
        {
            if (_pause == null) return;
            var paused = Paused;
            var connected = AcadApp.Sessions?.Count > 0;
            var state = paused ? Theme.Red : connected ? Theme.Green : Theme.Slate;
            _status.LargeImage = Icons.Status(state, 32); _status.Image = Icons.Status(state, 16);
            _pause.Text = paused ? "Reanudar IA" : "Pausar IA";
            _pause.LargeImage = Icons.Pause(paused, 32); _pause.Image = Icons.Pause(paused, 16);
            var blocked = AcadApp.Config.BlockDynamicCode;
            _cs.Text = blocked ? "C# bloqueado" : "C# permitido";
            _cs.LargeImage = Icons.Mode(blocked, 32); _cs.Image = Icons.Mode(blocked, 16);
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            var n = doc == null ? 0 : AcadMarks.Count(doc.Name);
            _send.Text = n > 0 ? "Enviar a Revit (" + n + ")" : "Enviar a Revit";
            _center?.Refresh();
        }

        private static void Dispatch(Action a)
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) a(); else d.BeginInvoke(a);
        }

        private sealed class Relay : ICommand
        {
            private readonly Action _a;
            public Relay(Action a) { _a = a; }
            public event EventHandler CanExecuteChanged { add { } remove { } }
            public bool CanExecute(object p) => true;
            public void Execute(object p) { try { _a(); } catch (Exception ex) { AcadApp.Log("Ribbon action failed: " + ex.Message); } }
        }
    }
}
