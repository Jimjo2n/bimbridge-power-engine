// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Bimbridge.Bridge
{
    /// <summary>Checks that the pipe server process is the expected Revit (announced PID and Revit executable). null = correct.</summary>
    public static class PipeServerCheck
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint serverPid);

        public static string Verify(NamedPipeClientStream pipe, int expectedPid, string host = "revit")
        {
            if (!OperatingSystem.IsWindows() || expectedPid <= 0) return null; // does not apply in tests without Windows
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid))
                return "could not identify the pipe server (error " + Marshal.GetLastWin32Error() + ")";
            return Judge((int)pid, expectedPid, ProcessName((int)pid), host);
        }

        /// <summary>Pure rule (tested without Windows).</summary>
        /// <param name="host">2.0 (scope §11.1): channels are separated per application. "revit" accepts Revit.exe, "acad" accepts
        /// acad.exe / accoreconsole.exe. Before 2.0 every channel demanded Revit, so AutoCAD pipes were rejected.</param>
        public static string Judge(int actualPid, int expectedPid, string processName, string host = "revit")
        {
            var app = HostApp(host);
            if (actualPid != expectedPid) return "the pipe is served by process " + actualPid + ", not the announced " + app.label + " (" + expectedPid + "): connection rejected";
            if (!Array.Exists(app.processes, p => string.Equals(processName, p, StringComparison.OrdinalIgnoreCase))) return "the pipe server is not " + app.label + " (" + processName + "): connection rejected";
            return null;
        }

        public static (string label, string[] processes) HostApp(string host) =>
            string.Equals(host, "acad", StringComparison.OrdinalIgnoreCase) ? ("AutoCAD", new[] { "acad", "accoreconsole" }) : ("Revit", new[] { "Revit" });

        private static string ProcessName(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return p.ProcessName; }
            catch (Exception) { return "?"; }
        }
    }
}
