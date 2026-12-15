// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace Bimbridge.Addin.Revit
{
    /// <summary>
    /// Warning dialogs (e.g. "Highlighted lines overlap. Lines may not form closed loops.") from transactions that have no
    /// FailureLog attached: family documents opened by doc actions, scripts with tx=none, EditFamily/LoadFamily. While BIMBRIDGE work
    /// runs on the main thread, warnings are deleted (so no modal dialog stops an unattended job) and kept here so the response can
    /// report them. Errors are never touched: Revit handles them as usual. Outside BIMBRIDGE work, nothing changes for the user.
    /// </summary>
    public static class SilencedWarnings
    {
        private static readonly object Lock = new object();
        private static readonly List<(long seq, string text)> Recent = new List<(long, string)>();
        private static long _seq;

        public static long Seq { get { lock (Lock) return _seq; } }

        /// <summary>Texts silenced after <paramref name="since"/> (from <see cref="Seq"/>), grouped with counts.</summary>
        public static List<object> Since(long since)
        {
            lock (Lock)
                return Recent.Where(r => r.seq > since).GroupBy(r => r.text)
                    .Select(g => (object)(g.Count() > 1 ? g.Key + " (×" + g.Count() + ")" : g.Key)).ToList();
        }

        public static void OnFailuresProcessing(object sender, FailuresProcessingEventArgs e)
        {
            try
            {
                var a = e.GetFailuresAccessor();
                foreach (var m in a.GetFailureMessages())
                {
                    if (m.GetSeverity() != FailureSeverity.Warning) continue;
                    var text = m.GetDescriptionText();
                    a.DeleteWarning(m);
                    lock (Lock)
                    {
                        Recent.Add((++_seq, text));
                        if (Recent.Count > 200) Recent.RemoveAt(0);
                    }
                }
            }
            catch (Exception) { /* never break the user's transaction over a warning */ }
        }
    }
}
