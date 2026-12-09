// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Bimbridge.Setup
{
    /// <summary>
    /// Updating while Revit is open (ribbon Update button). Revit 2025+ runs on .NET 8, which opens loaded add-in DLLs without
    /// FILE_SHARE_DELETE: they can be neither replaced nor renamed (the old rename-aside trick only works on .NET Framework, Revit
    /// 2022–2024). So a busy add-in folder is never touched: the new version goes to a fresh side folder ("slot") and only the small
    /// Bimbridge.addin manifest, which Revit does not keep open, is pointed at it. Revit loads the new slot on its next start;
    /// the next install with that folder free moves back to Bimbridge\ and deletes the old slots.
    /// </summary>
    public static class AddinSlots
    {
        public const string Main = "Bimbridge";
        private static readonly Regex AssemblyTag = new Regex(@"<Assembly>([^<]*)</Assembly>", RegexOptions.IgnoreCase);

        /// <summary>True if any file under <paramref name="dir"/> cannot be opened exclusively (loaded by Revit, AutoCAD or a bridge).</summary>
        public static bool AnyLocked(string dir)
        {
            if (!Directory.Exists(dir)) return false;
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { using (new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } }
                catch (IOException) { return true; }
                catch (UnauthorizedAccessException) { if ((File.GetAttributes(f) & FileAttributes.ReadOnly) == 0) return true; }
            }
            return false;
        }

        /// <summary>Folder the manifest currently loads from (first path segment of &lt;Assembly&gt;), or Bimbridge.</summary>
        public static string Active(string manifestFile)
        {
            try
            {
                if (!File.Exists(manifestFile)) return Main;
                var m = AssemblyTag.Match(File.ReadAllText(manifestFile));
                if (!m.Success) return Main;
                var first = m.Groups[1].Value.Replace('/', '\\').Split('\\')[0];
                return first.Length == 0 || first.Contains("..") ? Main : first;
            }
            catch (Exception) { return Main; }
        }

        /// <summary>Folder for this install: Bimbridge when it is free, otherwise a new side folder named after the version.</summary>
        public static string Choose(string addinsDir, string productVersion, Func<string, bool> locked = null)
        {
            locked = locked ?? AnyLocked;
            if (!locked(Path.Combine(addinsDir, Main))) return Main;
            var name = Main + "." + Clean(productVersion);
            for (var i = 2; Directory.Exists(Path.Combine(addinsDir, name)) && locked(Path.Combine(addinsDir, name)); i++)
                name = Main + "." + Clean(productVersion) + "-" + i;
            return name;
        }

        /// <summary>The payload manifest with &lt;Assembly&gt; moved from Bimbridge\ to <paramref name="slot"/>.</summary>
        public static string Retarget(string manifestXml, string slot)
        {
            if (slot == Main) return manifestXml;
            var m = AssemblyTag.Match(manifestXml);
            if (!m.Success || !m.Groups[1].Value.StartsWith(Main + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("the add-in manifest does not load from Bimbridge\\; cannot install next to the open Revit");
            return AssemblyTag.Replace(manifestXml, x => "<Assembly>" + slot + x.Groups[1].Value.Substring(Main.Length) + "</Assembly>", 1);
        }

        /// <summary>Side folders (Bimbridge.*) other than <paramref name="keep"/>; deleting one in use is skipped and retried next time.</summary>
        public static int DeleteOldSlots(string addinsDir, string keep)
        {
            if (!Directory.Exists(addinsDir)) return 0;
            var n = 0;
            foreach (var d in Slots(addinsDir))
            {
                if (string.Equals(Path.GetFileName(d), keep, StringComparison.OrdinalIgnoreCase)) continue;
                try { Directory.Delete(d, true); n++; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return n;
        }

        /// <summary>Side folders only (the "Bimbridge.*" pattern would also match "Bimbridge" itself).</summary>
        public static IEnumerable<string> Slots(string addinsDir) =>
            Directory.Exists(addinsDir) ? Directory.GetDirectories(addinsDir).Where(d => Path.GetFileName(d).StartsWith(Main + ".", StringComparison.OrdinalIgnoreCase)) : Enumerable.Empty<string>();

        private static string Clean(string v) => new string((v ?? "new").Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '-').ToArray());
    }
}
