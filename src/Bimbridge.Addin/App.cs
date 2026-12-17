// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using Autodesk.Revit.UI;
using Bimbridge.Addin.Revit;
using Bimbridge.Addin.Ui;
using Bimbridge.Engine;
using Bimbridge.Protocol;
#if !REVIT2025_OR_GREATER
using System.Security.AccessControl;
using System.Security.Principal;
#endif

namespace Bimbridge.Addin
{
    /// <summary>
    /// Entry point that Revit loads through the Bimbridge.addin manifest.
    /// Starts without prompts (section 5.1), adds the "BIMBRIDGE" tab to the ribbon.
    /// If anything fails at startup it is logged and Revit carries on normally: the MCP never stops Revit from opening.
    /// </summary>
    public sealed class App : IExternalApplication
    {
        private Journal _journal;
        private MainThread _main;
        private DocumentTracker _tracker;
        private PipeHost _host;
        private InstanceDescriptor _descriptor;
        private string _logPath;
        private readonly object _logLock = new object();

        public Result OnStartup(UIControlledApplication app)
        {
            try
            {
                var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimbridge");
                Directory.CreateDirectory(home);
                _logPath = Path.Combine(home, "addin.log");

                var config = EngineConfig.Load(warn: Log);
                Runtime.Log = Log;
                try { UpdateService.Start(config); } catch (Exception ex) { Log("Updates: " + ex.Message); }
                try
                {
                    ZipUpdateCommand.KeysConfig = config?.UpdateKeys ?? new System.Collections.Generic.List<string>();
                    ZipUpdateCommand.Policy = config?.Profile ?? new Bimbridge.Protocol.ProfilePolicy();
                    var zipResult = ZipUpdateCommand.TakeResult();
                    if (zipResult != null) Log(zipResult);
                }
                catch (Exception ex) { Log("Update from ZIP: " + ex.Message); }
                if (!config.Enabled)
                {
                    Log("MCP disabled by configuration (enabled=false).");
                    return Result.Succeeded;
                }

                // 2.0 Volta: dialogs are recorded (ui.dialogs / ui.status) and answered only by an explicit policy (ui.resolve_dialog)
                try { app.DialogBoxShowing += Revit.Volta.DialogMonitor.OnShowing; } catch (Exception ex) { Log("Dialog monitor: " + ex.Message); }
                var revitVersion = app.ControlledApplication.VersionNumber;
                var addinAsm = Assembly.GetExecutingAssembly();
                var addinVersion = (Attribute.GetCustomAttribute(addinAsm, typeof(AssemblyInformationalVersionAttribute)) as AssemblyInformationalVersionAttribute)?.InformationalVersion
                    ?? addinAsm.GetName().Version.ToString();
                var pid = Process.GetCurrentProcess().Id;
                var pipeName = Wire.PipePrefix + Sanitize(Environment.UserName) + "." + pid;

                _journal = new Journal(Journal.DefaultDirectory, config.JournalDays);
                try { Ui.Runtime.Grants = new GrantStore(); }
                catch (Exception gex) when (gex is IOException || gex is UnauthorizedAccessException || gex is GrantStore.GrantKeyException) { Log("Grants unavailable: " + gex.Message + ". Tasks that write will not be authorized."); }
                try { Ui.Runtime.Audit = new AuditLog(AuditLog.DefaultPath); }
                catch (Exception aex) when (aex is IOException || aex is UnauthorizedAccessException) { Log("Durable audit unavailable: " + aex.Message + ". Code that writes will be rejected."); }
                _main = new MainThread(config.MainThreadBudgetMs, Log);
                _main.Create();
                _tracker = new DocumentTracker();
                _tracker.History.Log = Log;
                _tracker.Attach(app.ControlledApplication);

                var plans = new PlanStore(PlanStore.DefaultQueueRoot);
                var hold = new HoldSwitch(home);
                var pause = new PauseSwitch(home);
                var sessions = new SessionRegistry();
                Runtime.Plans = plans;
                Runtime.Hold = hold;
                Runtime.Pause = pause;
                Runtime.Sessions = sessions;
                Runtime.RevitVersion = revitVersion;
                Runtime.Tracker = _tracker;
                _tracker.Changes.Changed += Runtime.MarkDirty;
                Runtime.Journal = _journal;
                Runtime.Config = config;
                Runtime.BlockDynamicCode = config.BlockDynamicCode;
                Runtime.StartedUtc = DateTime.UtcNow;
                Runtime.Log = Log;
                CreateRibbon(app);
                app.Idling += OnIdling;
                app.ViewActivated += OnViewActivated;
                _tracker.DocumentHandleClosed += handle =>
                {
                    foreach (var s in sessions.All()) s.Sets.RemoveDoc(handle);
                    NamedSets.UnpinDoc(handle);
                };

                var handler = new RequestHandler(_main, _tracker, config, revitVersion, addinVersion, plans, hold, pause);
                Runtime.EngineDiagnostics = handler.Diagnostics;
                Runtime.Operations = handler.OperationsForPanel;
                Runtime.CancelOperation = handler.CancelFromPanel;
                _host = new PipeHost(pipeName, CreateSecurePipe, sessions, handler, config, _journal, Log);
                _host.Start();

                _descriptor = new InstanceDescriptor
                {
                    Pid = pid,
                    RevitVersion = revitVersion,
                    PipeName = pipeName,
                    Protocol = Wire.ProtocolVersion,
                    StartedUtc = DateTime.UtcNow.ToString("o"),
                    AddinVersion = addinVersion,
                    Capabilities = new List<string> { "context", "query", "plan", "commit", "exec", "check", "volta" },
                };
                _descriptor.Write();
                Warmup.Start(Log);
                Log("Ready: Revit " + revitVersion + ", pipe " + pipeName + ", levels " + config.Levels + ", hold " + (hold.On ? "YES" : "NO"));
            }
            catch (Exception ex)
            {
                Log("Startup error (Revit carries on normally): " + ex);
            }
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication app)
        {
            try
            {
                app.Idling -= OnIdling;
                try { app.DialogBoxShowing -= Revit.Volta.DialogMonitor.OnShowing; } catch (Exception) { }
                app.ViewActivated -= OnViewActivated;
                UpdateService.Stop();
                _descriptor?.Delete();
                _host?.Dispose();
                if (_tracker != null) { _tracker.Detach(app.ControlledApplication); _tracker.History.Dispose(); }
                _main?.Dispose();
                _journal?.Dispose();
            }
            catch (Exception ex)
            {
                Log("Shutdown error: " + ex.Message);
            }
            return Result.Succeeded;
        }

        // 0.8.0: the tab is now called BIMBRIDGE (previously it had the legacy name).
        private const string TabName = "BIMBRIDGE";

        /// <summary>
        /// Ribbon (2.3, no Studio panel): one BIMBRIDGE tab. Live: Agents, Queue, Pause. Actions: CAD → Revit.
        /// Model: Copy ID, Mode, Authorize. System: Version (update), Settings, Help, and Update from ZIP in the slide-out. Icons are drawn in code and
        /// refreshed on Idling according to the current state.
        /// </summary>
        private void CreateRibbon(UIControlledApplication app)
        {
            try
            {
                try { app.CreateRibbonTab(TabName); } catch (Autodesk.Revit.Exceptions.ArgumentException) { /* already exists */ }
                var dll = Assembly.GetExecutingAssembly().Location;
                var always = typeof(AlwaysAvailable).FullName;

                PushButtonData Btn(string id, string text, Type cmd, string tip, string longTip, System.Windows.Media.ImageSource large, System.Windows.Media.ImageSource small, bool anyTime = true)
                {
                    var d = new PushButtonData(id, text, dll, cmd.FullName)
                    {
                        ToolTip = tip,
                        LongDescription = longTip,
                        LargeImage = large,
                        Image = small,
                    };
                    if (anyTime) d.AvailabilityClassName = always;
                    return d;
                }
                PushButtonData Tile(string id, string text, Type cmd, Icons.Glyph g, string tip, string longTip, bool anyTime = true)
                    => Btn(id, text, cmd, tip, longTip, Icons.Tile(g, 32), Icons.Tile(g, 16), anyTime);

                // Live: what is happening now.
                var live = app.CreateRibbonPanel(TabName, "Live");
                var liveItems = live.AddStackedItems(
                    Tile("BimbridgeStatus", "No AI", typeof(StatusCommand), Icons.Glyph.Agents,
                        "See which AIs are connected, what they can do and what they did.",
                        "Green dot: at least one AI is connected. No dot: waiting for Claude or Codex to connect. Amber: the AI is paused."),
                    Tile("BimbridgeQueue", "Queue empty", typeof(QueueCommand), Icons.Glyph.Queue,
                        "Review, apply or discard the changes that are waiting.",
                        "Shows each change with its before and after. If something changed while it was waiting, that plan is skipped and the AI is told. Each plan is undone with one Ctrl+Z. Does not save or sync.",
                        anyTime: false),
                    Tile("BimbridgePause", "Pause AI", typeof(PauseCommand), Icons.Glyph.Pause,
                        "Stop the AI instantly. Press it again to resume.",
                        "While paused, Revit rejects every AI request (reads and changes). The AI is told that you paused it."));
                Runtime.StatusButton = liveItems[0] as PushButton;
                Runtime.QueueButton = liveItems[1] as PushButton;
                Runtime.PauseButton = liveItems[2] as PushButton;

                // Actions.
                var actions = app.CreateRibbonPanel(TabName, "Actions");
                actions.AddItem(Tile("BimbridgeCad", "CAD →\nRevit", typeof(CadCommand), Icons.Glyph.Cad,
                    "Bring AutoCAD blocks into Revit as families, symbols and details, with a preview first.",
                    "Opens the CAD → Revit window with the connected AutoCAD and the blocks marked there with Send to Revit."));

                // Agent (2.5): find where the AI is working and cite this model in the chat.
                var agent = app.CreateRibbonPanel(TabName, "Agent");
                agent.AddItem(Tile("BimbridgeGoToChanges", "Go to\nchanges", typeof(GoToChangesCommand), Icons.Glyph.GoTo,
                    "Open the sheet where the AI made its latest change and select those elements.",
                    "Opens the sheet that holds the view with the latest AI change and selects the elements. If the view is not on a sheet, " +
                    "opens the view and zooms to them. Press again within a minute to step back through earlier changes. Read-only: never changes the model.",
                    anyTime: false));
                agent.AddStackedItems(
                    Tile("BimbridgeCopyProjectId", "Copy project ID", typeof(CopyProjectIdCommand), Icons.Glyph.ProjectId,
                        "Copy a short ID of this model to cite it in your AI chat.",
                        "Copies [BIMBRIDGE project BB-XXXX · model · dN]. Paste it so the agent works on THIS model when several Revit files are open. " +
                        "The ID is stable: it comes from the model's Project Information, so it survives Save As and sync.",
                        anyTime: false),
                    Tile("BimbridgeHandoff", "Hand off", typeof(HandoffCommand), Icons.Glyph.Handoff,
                        "An agent ran out of tokens? Copy a short brief so another agent continues its work.",
                        "Copies the agents' goal/next-step notes and the latest AI changes of this project (a few hundred tokens, not the whole conversation). " +
                        "Paste it into Codex, Claude or a local model. The other agent can also ask for it with: continue BB-XXXX.",
                        anyTime: false));

                // Changes (Change Lens): one revision cloud per element the AI changed, from the change history.
                var changes = app.CreateRibbonPanel(TabName, "Changes");
                Runtime.PaintButton = changes.AddItem(Tile("BimbridgePaintChanges", "Paint\nchanges", typeof(PaintChangesCommand), Icons.Glyph.Paint,
                    "Draw a magenta revision cloud around each element the AI changed in this view.",
                    "Reads the AI change history of this project and draws ONE cloud per element, even if it was moved or edited many times. " +
                    "Pressing it again never loses clouds: it only adds the missing ones and refits a cloud whose element moved. " +
                    "Clouds use the revision \"BIMBRIDGE - AI changes\". In 3D views, where clouds do not exist, it colors the elements as before.",
                    anyTime: false)) as PushButton;
                Runtime.UnpaintButton = changes.AddItem(Tile("BimbridgeUnpaintChanges", "Unpaint", typeof(UnpaintChangesCommand), Icons.Glyph.Unpaint,
                    "Remove the BIMBRIDGE clouds from this view.",
                    "Deletes only the clouds BIMBRIDGE drew in the active view. The change history is untouched, so Paint changes can redraw them at any time. " +
                    "When no BIMBRIDGE cloud is left in the model, its revision is removed too.",
                    anyTime: false)) as PushButton;

                // Log (2.5): the project's change history as Markdown, to attach to an AI agent.
                var log = app.CreateRibbonPanel(TabName, "Log");
                log.AddItem(Tile("BimbridgeLogAi", "AI\nchanges", typeof(AiChangesLogCommand), Icons.Glyph.LogAi,
                    "Save a .md with every change made by any AI agent, with timestamps.",
                    "Asks where to save. Lists each AI transaction since the project started: agent, time, view, action and element IDs. Written to be attached to an AI agent.",
                    anyTime: false));
                log.AddItem(Tile("BimbridgeLogUser", "Manual\nchanges", typeof(ManualChangesLogCommand), Icons.Glyph.LogUser,
                    "Save a .md with the changes you made by hand.",
                    "Asks where to save. Each Revit transaction is one line; Ctrl+Z is one short \"Undo\" line and the undone action is struck through. " +
                    "Only names and IDs are stored, never geometry.",
                    anyTime: false));
                log.AddItem(Tile("BimbridgeLogAll", "All\nchanges", typeof(AllChangesLogCommand), Icons.Glyph.LogAll,
                    "Save one .md with AI and manual changes in time order.",
                    "Asks where to save. Same format as the other two, merged in one timeline with an AI / User column.",
                    anyTime: false));

                // Model: work on the current model.
                var model = app.CreateRibbonPanel(TabName, "Model");
                var modelItems = model.AddStackedItems(
                    Tile("BimbridgeCopySelection", "Copy selection ID", typeof(CopySelectionCommand), Icons.Glyph.Copy,
                        "Copy a reference to the selected elements to paste into your AI conversation.",
                        "Select elements (for example 3 conduits and a receptacle), press this button and paste into Claude or Codex. " +
                        "The pasted text tells the AI which elements you mean ($sel-…), so you can say \"move these\" or \"check these\" without listing ids. " +
                        "Works in any conversation while this Revit is open.",
                        anyTime: false),
                    Tile("BimbridgeMode", "Mode: Live", typeof(ModeCommand), Icons.Glyph.Mode,
                        "Choose whether approved changes are applied immediately or wait in the queue.",
                        "Live: what you approve in the conversation is applied immediately.\nHold: changes wait in the queue and the model is not touched until you apply them from Queue. Useful to keep working without interruptions."),
                    Tile("BimbridgeAuthorize", "Authorize", typeof(AuthorizeCommand), Icons.Glyph.Authorize,
                        "Review what the AI's tasks ask to do and authorize it or not.",
                        "A task that modifies the model, saves, syncs or exports needs your permission for THAT task and THAT document, for 8 hours. " +
                        "The AI can ask for it but cannot grant it. You can also revoke active permissions here.",
                        anyTime: false));
                CopySelectionCommand.Button = modelItems[0] as PushButton;
                Runtime.ModeButton = modelItems[1] as PushButton;
                Runtime.AuthorizeButton = modelItems[2] as PushButton;

                // System: version, settings, help; developer tools in the slide-out.
                var sys = app.CreateRibbonPanel(TabName, "System");
                UpdateService.Button = sys.AddItem(Btn("BimbridgeUpdate", "Version\n" + Bimbridge.Setup.Updates.Format(UpdateService.Running), typeof(UpdateCommand),
                    "Find and install new versions without closing Revit.",
                    "Drop the new installer (.zip or .exe) in Downloads or on the Desktop: this button turns green and installs it with one click, " +
                    "with the same options. The new version takes effect when Revit restarts. You can also go back to the previous version.",
                    Icons.Update(0, 32), Icons.Update(0, 16))) as PushButton;
                sys.AddStackedItems(
                    Tile("BimbridgeSettings", "Settings", typeof(SettingsCommand), Icons.Glyph.Settings,
                        "Pause, change mode and dynamic C# in one place, with what each one means.",
                        "Each change applies immediately and shows on this ribbon. Allowing dynamic C# asks for confirmation. " +
                        "Permission levels (read, plan, apply) are shown here, but can only be changed with the installer."),
                    Tile("BimbridgeHelp", "How it works", typeof(HelpCommand), Icons.Glyph.Help,
                        "Quick guide to the buttons.", "What each button does and what the AI can and cannot do."));
                // Developer tools: only a person presses them.
                sys.AddSlideOut();
                sys.AddItem(Btn("BimbridgeZipUpdate", "Update\nfrom ZIP", typeof(ZipUpdateCommand),
                    "Install a verified BIMBRIDGE package (.zip). It is applied when Revit closes.",
                    "Opens a .zip package, checks its manifest, provenance signature, hashes and compatibility, shows the installed and the new version " +
                    "and asks for confirmation. A separate process installs it when you close Revit; BIMBRIDGE never closes or restarts Revit. " +
                    "If the installation cannot be verified, it goes back to the previous version.",
                    Icons.Update(1, 32), Icons.Update(1, 16)));
                Runtime.MarkDirty();
            }
            catch (Exception ex)
            {
                Log("Could not create the ribbon (the MCP keeps working): " + ex.Message);
            }
        }

        /// <summary>Which document is active, to set the target of each request without entering the Revit thread.</summary>
        private static void OnViewActivated(object sender, Autodesk.Revit.UI.Events.ViewActivatedEventArgs e)
        {
            try { DocRegistry.Instance.SetActive(e.Document); } catch (Exception) { }
            // 2.5: the change history notes in which view each change happened (ViewActivated is cheap; Idling is not needed).
            try
            {
                var t = Runtime.Tracker;
                var v = e.CurrentActiveView;
                if (t != null && v != null)
                {
                    t.ActiveViewDoc = DocRegistry.Instance.IdOf(e.Document);
                    t.ActiveViewName = v.Name;
                    System.Threading.Interlocked.Exchange(ref t.ActiveViewId, Ids.ToLong(v.Id));
                }
            }
            catch (Exception) { }
        }

        private static void OnIdling(object sender, Autodesk.Revit.UI.Events.IdlingEventArgs e)
        {
            try { if (sender is UIApplication ui) Runtime.OnIdling(ui); }
            catch (Exception) { }
        }

        /// <summary>Pipe accessible only to the current Windows user. No network.</summary>
        private static NamedPipeServerStream CreateSecurePipe(string name)
        {
#if REVIT2025_OR_GREATER
            return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#else
            var security = new PipeSecurity();
            var me = WindowsIdentity.GetCurrent().User;
            security.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
#endif
        }

        private static string Sanitize(string s)
        {
            var chars = (s ?? "user").ToCharArray();
            for (var i = 0; i < chars.Length; i++)
                if (!char.IsLetterOrDigit(chars[i])) chars[i] = '_';
            return new string(chars);
        }

        private void Log(string message)
        {
            try
            {
                if (_logPath == null) return;
                // Several connections log at once: without a lock, one write collided and the line was lost.
                lock (_logLock) File.AppendAllText(_logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch (Exception) { }
        }
    }
}
