// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Bimbridge.Setup
{
    /// <summary>
    /// 1.1: AutoCAD add-in as an Autodesk autoloader bundle for the current user (no administrator):
    /// %APPDATA%\Autodesk\ApplicationPlugins\Bimbridge.bundle\PackageContents.xml + Contents\&lt;year&gt;\…
    /// AutoCAD loads it at startup; one bundle serves every installed year (PackageContents picks the right DLL by series).
    /// </summary>
    public static class AutoCadSetup
    {
        public static readonly string[] Years = { "2022", "2023", "2024", "2025", "2026", "2027" };

        public static string BundleDir(SetupPaths p) => Path.Combine(p.AppData, "Autodesk", "ApplicationPlugins", "Bimbridge.bundle");

        /// <summary>AutoCAD years with acad.exe under Program Files (full AutoCAD and verticals; LT has no acad.exe and cannot load .NET).</summary>
        public static List<string> Present(SetupPaths p)
        {
            var found = new List<string>();
            foreach (var y in Years)
            {
                var dir = Path.Combine(p.ProgramFiles, "Autodesk", "AutoCAD " + y);
                if (File.Exists(Path.Combine(dir, "acad.exe"))) found.Add(y);
            }
            return found;
        }

        /// <summary>Payload path acad/… → bundle path, or null if the entry is not part of the AutoCAD bundle (or is unsafe).</summary>
        public static string Target(SetupPaths p, string payloadPath)
        {
            if (!payloadPath.StartsWith("acad/", StringComparison.Ordinal) || payloadPath.EndsWith("/", StringComparison.Ordinal)) return null;
            var rel = payloadPath.Substring("acad/".Length);
            if (rel.Length == 0 || rel.Split('/').Any(x => x == ".." || x.Length == 0)) throw new InvalidOperationException("invalid path in the package: " + payloadPath);
            return Path.Combine(BundleDir(p), rel.Replace('/', Path.DirectorySeparatorChar));
        }

        public static void Remove(SetupPaths p)
        {
            var d = BundleDir(p);
            try { if (Directory.Exists(d)) Directory.Delete(d, true); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { throw new IOException("Could not remove the AutoCAD add-in: close AutoCAD and try again.", ex); }
        }
    }
}
