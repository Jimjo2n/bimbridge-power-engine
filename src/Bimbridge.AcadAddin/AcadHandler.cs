// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Bimbridge.Engine;
using Bimbridge.Protocol;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace Bimbridge.AcadAddin
{
    /// <summary>
    /// Serves the bridge's AutoCAD requests over the same pipe protocol and session model as Revit. Ops: context, query,
    /// symbols, write, exec, command, wblock. Every change is logged with the agent's name in acad-audit.jsonl.
    /// </summary>
    internal sealed class AcadHandler : IRequestHandler
    {
        private readonly AcadMain _main;
        private readonly EngineConfig _config;
        private readonly string _version, _addin, _home;
        private readonly PauseSwitch _pause;
        private static readonly object AuditLock = new object();
        public static event Action<string> Activity;

        public AcadHandler(AcadMain main, EngineConfig config, string version, string addin, string home)
        {
            _main = main; _config = config; _version = version; _addin = addin; _home = home;
            _pause = new PauseSwitch(home);
        }

        public Dictionary<string, object> HelloInfo() => new Dictionary<string, object>
        {
            ["host"] = "acad", ["acad"] = _version, ["addin"] = _addin, ["levels"] = _config.Levels, ["paused"] = _pause.On,
        };

        public void OnSessionClosed(Session session) { }

        public async Task<Response> HandleAsync(Session session, Request request, CancellationToken ct)
        {
            try
            {
                if (_pause.On) return Response.Fail(request.Id, Status.Rejected, "the user paused the AI in AutoCAD and Revit (BIMBRIDGE ribbon): nothing was done");
                var a = request.Args;
                var op = request.Op;
                var writes = op == "write" && !(Arg.GetBool(a, "preview") ?? true) || op == "exec" && Arg.GetString(a, "mode") == "run" || op == "command" || op == "wblock";
                if (writes && !_config.Allows('W')) return Response.Fail(request.Id, Status.Rejected, "this AutoCAD only allows reading through BIMBRIDGE (levels " + _config.Levels + ")");
                if (op == "exec" && (_config.BlockDynamicCode || !_config.AllowsExec(writes)))
                    return Response.Fail(request.Id, Status.Rejected, "C# injection is blocked on this PC (BIMBRIDGE ribbon › Block C#) or not allowed by the configuration");
                if (writes && _config.IdentityRequired && string.IsNullOrEmpty(session.AgentName))
                    return Response.Fail(request.Id, Status.Rejected, "changes need a named agent (BIMBRIDGE_AGENT): nothing was done");
                var wait = TimeSpan.FromMilliseconds(Math.Max(5000, request.DeadlineMs > 0 ? request.DeadlineMs - 1000 : 60000));
                var data = await _main.Run(() =>
                {
                    var doc = AcApp.DocumentManager.MdiActiveDocument ?? throw new ArgumentException("no drawing is open in AutoCAD");
                    switch (op)
                    {
                        case Wire.OpContext: return AcadRead.Context(doc);
                        case Wire.OpQuery: return AcadRead.Query(doc, a);
                        case "symbols": return AcadRead.Symbols(doc, a);
                        case "write": return AcadWrite.Apply(doc, a);
                        case "exec": return AcadExec.Run(doc, a);
                        case "wblock": return AcadWrite.Wblock(doc, a);
                        case Wire.OpVolta: return AcadVolta.Run(doc, a);
                        case "command":
                        {
                            var text = Arg.GetString(a, "text") ?? throw new ArgumentException("command: text=");
                            if (!text.EndsWith(" ", StringComparison.Ordinal) && !text.EndsWith("\n", StringComparison.Ordinal)) text += "\n";
                            doc.SendStringToExecute(text, true, false, false);
                            return new Dictionary<string, object> { ["sent"] = text.Trim(), ["warning"] = "a command line has no result and no BIMBRIDGE rollback: read the drawing to confirm; AutoCAD UNDO reverts it" };
                        }
                        default: throw new ArgumentException("AutoCAD ops: context, query, symbols, write, exec, command, wblock");
                    }
                }, wait, ct).ConfigureAwait(false);
                if (writes || op == "write") Audit(session, op, a, data);
                Activity?.Invoke((session.AgentName ?? session.ClientName) + ": " + op);
                return new Response { Id = request.Id, Data = data };
            }
            catch (ArgumentException ex) { return Response.Fail(request.Id, Status.Invalid, ex.Message); }
            catch (TimeoutException ex) { return Response.Fail(request.Id, Status.RevitBusy, ex.Message); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return Response.Fail(request.Id, Status.Error, ex.GetType().Name + ": " + ex.Message); }
        }

        private void Audit(Session s, string op, IDictionary<string, object> a, Dictionary<string, object> data)
        {
            try
            {
                var line = Bimbridge.Protocol.Json.Write(new Dictionary<string, object>
                {
                    ["utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), ["agent"] = s.AgentName, ["client"] = s.ClientName,
                    ["op"] = op, ["applied"] = data.TryGetValue("applied", out var ap) ? ap : (object)(op != "write"),
                    ["drawing"] = AcApp.DocumentManager.MdiActiveDocument?.Name, ["args"] = a,
                });
                lock (AuditLock) File.AppendAllText(Path.Combine(_home, "acad-audit.jsonl"), line + Environment.NewLine);
            }
            catch (Exception) { }
        }
    }
}
