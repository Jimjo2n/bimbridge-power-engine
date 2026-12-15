// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Bimbridge.Addin.Revit.Volta;
using Bimbridge.Engine;
using Bimbridge.Protocol;

namespace Bimbridge.Addin.Revit
{
    public sealed partial class RequestHandler
    {
        /// <summary>
        /// 2.0 Volta: one op for the scope verbs. Every verb runs on the Revit thread through the same queue as the rest of the
        /// add-in, reads only the target document (doc= pinned for the whole request) and only writes with apply=true.
        /// </summary>
        private async Task<Response> VoltaOp(Session session, Request request, CancellationToken ct)
        {
            var name = (Arg.GetString(request.Args, "name") ?? "").Trim().ToLowerInvariant();
            var verb = VoltaVerbs.Find(name);
            if (verb == null) return Response.Fail(request.Id, Status.Invalid, "unknown verb " + name + ". Verbs:\n" + VoltaVerbs.Overview());
            if (verb.Runs != VoltaVerbs.Where.Revit) return Response.Fail(request.Id, Status.Invalid, name + " runs in the bridge, not in Revit");
            var apply = VoltaVerbs.IsWrite(name, request.Args);
            Dictionary<string, object> data = null;
            string error = null; long rev = 0; var differences = false;
            var work = await RunMain((app, watch, budget) =>
            {
                var doc = DocTarget.Resolve(app, out error);
                if (doc == null) return true;
                var ctx = new VoltaContext(app, doc, request.Args, apply, name, _tracker);
                try
                {
                    data = VoltaDispatch.Run(ctx);
                    differences = ctx.Differences;
                }
                catch (QueryException ex) { error = ex.Message; }
                catch (ArgumentException ex) { error = ex.Message; }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex) { error = "Revit: " + ex.Message; differences = true; }
                rev = _tracker.For(doc)?.Rev ?? 0;
                return true;
            }, highPriority: !apply && name.StartsWith("cache.", StringComparison.Ordinal), busyAfter: TimeSpan.FromMilliseconds(_config.BusyAfterMs), ct: ct).ConfigureAwait(false);
            if (!work.Ok) return FromWork(request.Id, work);
            if (error != null) return Response.Fail(request.Id, Status.Invalid, error);
            if (data == null) data = new Dictionary<string, object>();
            data["verb"] = name;
            if (!data.ContainsKey("state")) data["state"] = apply ? Bimbridge.Engine.Volta.ExecState.Committed : (verb.CanWrite ? Bimbridge.Engine.Volta.ExecState.Previewed : Bimbridge.Engine.Volta.ExecState.Validated);
            if (verb.CanWrite && !apply && !data.ContainsKey("next")) data["next"] = "preview only; repeat with apply=true to apply (one Undo)";
            return new Response { Id = request.Id, Rev = rev, State = differences ? Status.CompletedWithDifferences : Status.Ok, Data = data };
        }
    }
}
