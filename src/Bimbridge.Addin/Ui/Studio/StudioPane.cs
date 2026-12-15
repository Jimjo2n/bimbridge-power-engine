// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Bimbridge.Addin.Ui.Studio
{
    /// <summary>
    /// BIMBRIDGE Studio: one dockable pane inside Revit (right side by default; it can float or move to another monitor).
    /// Registered once in App.OnStartup; the ribbon launcher and the Actions buttons show it on a given page.
    /// </summary>
    internal static class StudioPane
    {
        public static readonly DockablePaneId Id = new DockablePaneId(new Guid("7B1E4F2A-9C3D-4E8B-A1F0-2D6C5B9E8A31"));
        public const string Title = "BIMBRIDGE Studio";
        internal static StudioPanel Panel;
        private static bool _registered;

        /// <summary>Must run in OnStartup (before any document opens). Failure is logged and the ribbon still works.</summary>
        public static void Register(UIControlledApplication app, Action<string> log)
        {
            try
            {
                Panel = new StudioPanel();
                app.RegisterDockablePane(Id, Title, new Provider(Panel));
                StudioActions.Create();
                _registered = true;
            }
            catch (Exception ex) { log("Studio pane not registered (the ribbon keeps working): " + ex.Message); }
        }

        /// <summary>Shows the pane on <paramref name="page"/>. Returns false if it could not be shown.</summary>
        public static bool Show(UIApplication app, StudioPage page)
        {
            if (!_registered || Panel == null) return false;
            try
            {
                Panel.Navigate(page);
                var pane = app.GetDockablePane(Id);
                pane?.Show();
                return pane != null;
            }
            catch (Exception ex) { Runtime.Log("Studio: " + ex.Message); return false; }
        }

        private sealed class Provider : IDockablePaneProvider
        {
            private readonly StudioPanel _panel;
            public Provider(StudioPanel panel) { _panel = panel; }

            public void SetupDockablePane(DockablePaneProviderData data)
            {
                data.FrameworkElement = _panel;
                data.InitialState = new DockablePaneState { DockPosition = DockPosition.Right };
                data.VisibleByDefault = false;
            }
        }
    }

    /// <summary>
    /// Actions pressed in Studio that need a Revit API context (opening the queue, authorizing, settings…) run through
    /// one ExternalEvent, on Revit's main thread, in the order they were pressed. Actions that touch no API
    /// (pause, mode) run directly in the panel.
    /// </summary>
    internal sealed class StudioActions : IExternalEventHandler
    {
        private static readonly ConcurrentQueue<Action<UIApplication>> _pending = new ConcurrentQueue<Action<UIApplication>>();
        private static ExternalEvent _event;

        public static void Create() { if (_event == null) _event = ExternalEvent.Create(new StudioActions()); }

        public static void Run(Action<UIApplication> action)
        {
            if (_event == null || action == null) return;
            _pending.Enqueue(action);
            _event.Raise();
        }

        public void Execute(UIApplication app)
        {
            while (_pending.TryDequeue(out var a))
            {
                try { a(app); }
                catch (Exception ex) { Runtime.Log("Studio action: " + ex.Message); }
            }
            Runtime.MarkDirty();
        }

        public string GetName() => "BIMBRIDGE Studio";
    }

    internal enum StudioPage { Home, Tools, Queue, Cad, Activity, Assistant }

    internal static class StudioCommandBase
    {
        public static Result Open(ExternalCommandData data, StudioPage page)
        {
            if (StudioPane.Show(data.Application, page)) return Result.Succeeded;
            // Without the pane (registration failed) the classic Status window still gives the same information.
            StatusWindow.Show(data.Application.MainWindowHandle);
            return Result.Succeeded;
        }
    }

    /// <summary>Ribbon launcher: opens Studio on Home.</summary>
    [Transaction(TransactionMode.ReadOnly)]
    public sealed class StudioCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements) => StudioCommandBase.Open(data, StudioPage.Home);
    }

    [Transaction(TransactionMode.ReadOnly)]
    public sealed class StudioToolsCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements) => StudioCommandBase.Open(data, StudioPage.Tools);
    }

    [Transaction(TransactionMode.ReadOnly)]
    public sealed class StudioActivityCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements) => StudioCommandBase.Open(data, StudioPage.Activity);
    }

    [Transaction(TransactionMode.ReadOnly)]
    public sealed class StudioCadCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements) => StudioCommandBase.Open(data, StudioPage.Cad);
    }
}
