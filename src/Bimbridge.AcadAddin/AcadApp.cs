// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Windows.Threading;
using Autodesk.AutoCAD.Runtime;
using Bimbridge.Engine;
using Bimbridge.Protocol;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

[assembly: ExtensionApplication(typeof(Bimbridge.AcadAddin.AcadApp))]
[assembly: CommandClass(typeof(Bimbridge.AcadAddin.AcadCommands))]

namespace Bimbridge.AcadAddin
{
    /// <summary>
    /// Loads with AutoCAD (bundle in %APPDATA%\Autodesk\ApplicationPlugins), opens its own pipe and leaves an instance file with
    /// host "acad", so the same bridge finds Revit and AutoCAD. AutoCAD keeps working normally if anything here fails.
    /// </summary>
    public sealed class AcadApp : IExtensionApplication
    {
        private PipeHost _host;
        private InstanceDescriptor _descriptor;
        internal static string Home;
        internal static string Version;
        internal static string AddinVersion;
        internal static EngineConfig Config;
        internal static SessionRegistry Sessions;

        public void Initialize()
        {
            try
            {
                Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimbridge");
                Directory.CreateDirectory(Home);
                Config = EngineConfig.Load(null, Log);
                Version = AcApp.Version.ToString();
                var asm = Assembly.GetExecutingAssembly();
                AddinVersion = (Attribute.GetCustomAttribute(asm, typeof(AssemblyInformationalVersionAttribute)) as AssemblyInformationalVersionAttribute)?.InformationalVersion ?? asm.GetName().Version.ToString();
                var pid = Process.GetCurrentProcess().Id;
                var pipe = Wire.PipePrefix + "acad." + Sanitize(Environment.UserName) + "." + pid;
                Sessions = new SessionRegistry();
                var handler = new AcadHandler(new AcadMain(Dispatcher.CurrentDispatcher), Config, Version, AddinVersion, Home);
                _host = new PipeHost(pipe, CreateSecurePipe, Sessions, handler, Config, null, Log);
                _host.Start();
                _descriptor = new InstanceDescriptor
                {
                    Pid = pid, RevitVersion = "AutoCAD " + Version, PipeName = pipe, Protocol = Wire.ProtocolVersion,
                    StartedUtc = DateTime.UtcNow.ToString("o"), AddinVersion = AddinVersion, Host = "acad", Capabilities = new System.Collections.Generic.List<string> { "context", "query", "symbols", "write", "exec", "command", "wblock", "volta" },
                };
                _descriptor.Write();
                AcadRibbon.Install();
                Log("Ready: AutoCAD " + Version + ", pipe " + pipe + ", levels " + Config.Levels);
            }
            catch (System.Exception ex) { Log("Startup error (AutoCAD carries on normally): " + ex); }
        }

        public void Terminate()
        {
            try { _descriptor?.Delete(); _host?.Dispose(); } catch (System.Exception) { }
        }

        private static NamedPipeServerStream CreateSecurePipe(string name)
        {
#if ACAD2025_OR_GREATER
            return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#else
            var security = new PipeSecurity();
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            security.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
#endif
        }

        private static string Sanitize(string s)
        {
            var chars = (s ?? "user").ToCharArray();
            for (var i = 0; i < chars.Length; i++) if (!char.IsLetterOrDigit(chars[i])) chars[i] = '_';
            return new string(chars);
        }

        private static readonly object LogLock = new object();
        internal static void Log(string m)
        {
            try { lock (LogLock) File.AppendAllText(Path.Combine(Home ?? Path.GetTempPath(), "acad-addin.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + m + Environment.NewLine); }
            catch (System.Exception) { }
        }
    }

    /// <summary>Blocks marked by the person for transfer, per drawing (file Home\acad-marked.json). Read by symbols marked=true.</summary>
    internal static class AcadMarks
    {
        private static string File_ => Path.Combine(AcadApp.Home ?? Path.GetTempPath(), "acad-marked.json");

        public static int Save(Autodesk.AutoCAD.ApplicationServices.Document doc, Autodesk.AutoCAD.DatabaseServices.ObjectId[] ids)
        {
            var handles = new System.Collections.Generic.List<object>();
            foreach (var id in ids) handles.Add(id.Handle.ToString());
            File.WriteAllText(File_, Bimbridge.Protocol.Json.Write(new System.Collections.Generic.Dictionary<string, object> { ["drawing"] = doc.Name, ["handles"] = handles, ["utc"] = DateTime.UtcNow.ToString("o") }));
            return handles.Count;
        }

        /// <summary>Handles marked in this drawing; empty if the marks belong to another drawing or there are none.</summary>
        public static System.Collections.Generic.List<string> Load(string drawing)
        {
            try
            {
                if (!File.Exists(File_)) return new System.Collections.Generic.List<string>();
                var o = Bimbridge.Protocol.Json.ParseObject(File.ReadAllText(File_));
                if (o == null || !string.Equals(Arg.GetString(o, "drawing"), drawing, StringComparison.OrdinalIgnoreCase)) return new System.Collections.Generic.List<string>();
                return Arg.GetStringList(o, "handles");
            }
            catch (System.Exception) { return new System.Collections.Generic.List<string>(); }
        }

        public static int Count(string drawing) => Load(drawing).Count;
    }

    /// <summary>Typed commands for people who prefer the command line (same actions as the ribbon).</summary>
    public sealed class AcadCommands
    {
        [CommandMethod("BIMBRIDGE_ESTADO")] public void Status() => AcadRibbon.ShowCenter("status");
        [CommandMethod("BIMBRIDGE_PAUSA")] public void Pause() => AcadRibbon.TogglePause();
        [CommandMethod("BIMBRIDGE_BLOQUEAR_CSHARP")] public void BlockCs() => AcadRibbon.ToggleCsLock();

        /// <summary>Marks the selected blocks for the AI ("send to Revit"): the agent reads them with acad symbols marked=true.
        /// UsePickSet keeps the selection made before clicking the ribbon button.</summary>
        [CommandMethod("BIMBRIDGE_MARCAR", CommandFlags.UsePickSet | CommandFlags.Redraw)]
        public void Mark()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var sel = doc.Editor.SelectImplied();
            if (sel.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK)
            {
                var opts = new Autodesk.AutoCAD.EditorInput.PromptSelectionOptions { MessageForAdding = "\nBIMBRIDGE: select the blocks to send to Revit: " };
                sel = doc.Editor.GetSelection(opts, new Autodesk.AutoCAD.EditorInput.SelectionFilter(new[] { new Autodesk.AutoCAD.DatabaseServices.TypedValue(0, "INSERT") }));
            }
            if (sel.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK) return;
            var n = AcadMarks.Save(doc, sel.Value.GetObjectIds());
            doc.Editor.WriteMessage("\nBIMBRIDGE: " + n + " block(s) marked. Ask the AI to transfer the marked blocks to Revit.\n");
            AcadRibbon.Refresh();
        }
    }
}
