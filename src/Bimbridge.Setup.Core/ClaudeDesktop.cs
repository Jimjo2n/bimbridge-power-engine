// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Bimbridge.Protocol;

namespace Bimbridge.Setup
{
    /// <summary>
    /// Claude Desktop (the desktop app, not the Claude Code CLI): it has no claude.exe on PATH and reads its MCP servers
    /// from claude_desktop_config.json → "mcpServers". The classic install keeps it in %APPDATA%\Claude; the Microsoft Store (MSIX)
    /// install virtualizes it under %LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\Claude. Only "mcpServers.bimbridge" is touched.
    /// </summary>
    public static class ClaudeDesktop
    {
        public const string Server = "bimbridge";

        /// <summary>Every config file location that belongs to an installed Claude Desktop (folder exists).</summary>
        public static List<string> ConfigPaths(SetupPaths p)
        {
            var list = new List<string>();
            var classic = Path.Combine(p.AppData ?? "", "Claude");
            if (Directory.Exists(classic)) list.Add(Path.Combine(classic, "claude_desktop_config.json"));
            var packages = Path.Combine(p.LocalAppData ?? "", "Packages");
            if (Directory.Exists(packages))
                foreach (var d in Directory.GetDirectories(packages, "Claude_*").OrderBy(x => x, StringComparer.Ordinal))
                    list.Add(Path.Combine(d, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json"));
            return list;
        }

        public static bool Present(SetupPaths p) => ConfigPaths(p).Count > 0;

        /// <summary>Adds or updates mcpServers.bimbridge (keeping its env/args) in every location. Returns how many files were written.
        /// A file that is not valid JSON is never overwritten: it throws so the user sees why.</summary>
        public static int Register(SetupPaths p, string bridgeExe)
        {
            var n = 0;
            foreach (var path in ConfigPaths(p))
            {
                var root = Read(path);
                var servers = root.TryGetValue("mcpServers", out var s) && s is Dictionary<string, object> d ? d : new Dictionary<string, object>();
                var entry = servers.TryGetValue(Server, out var e) && e is Dictionary<string, object> old ? new Dictionary<string, object>(old) : new Dictionary<string, object>();
                entry["command"] = bridgeExe;
                servers[Server] = entry;
                root["mcpServers"] = servers;
                if (Write(path, root)) n++;
            }
            return n;
        }

        public static void Unregister(SetupPaths p)
        {
            foreach (var path in ConfigPaths(p))
            {
                if (!File.Exists(path)) continue;
                Dictionary<string, object> root;
                try { root = Read(path); } catch (InvalidDataException) { continue; } // never touch a file we cannot parse
                if (root.TryGetValue("mcpServers", out var s) && s is Dictionary<string, object> servers && servers.Remove(Server)) Write(path, root);
            }
        }

        /// <summary>Rollback: puts back the bimbridge entry exactly as it was in <paramref name="savedText"/> (or removes it), keeping the user's other changes.</summary>
        public static void RestoreEntry(string path, string savedText)
        {
            object saved = null;
            if (!string.IsNullOrEmpty(savedText))
            {
                var o = Json.ParseObject(savedText);
                if (o.TryGetValue("mcpServers", out var s) && s is Dictionary<string, object> d) d.TryGetValue(Server, out saved);
            }
            if (!File.Exists(path) && saved == null) return;
            var root = Read(path);
            var servers = root.TryGetValue("mcpServers", out var cur) && cur is Dictionary<string, object> c ? c : new Dictionary<string, object>();
            if (saved == null) servers.Remove(Server); else servers[Server] = saved;
            if (servers.Count > 0) root["mcpServers"] = servers; else root.Remove("mcpServers");
            Write(path, root);
        }

        internal static Dictionary<string, object> Read(string path)
        {
            if (!File.Exists(path)) return new Dictionary<string, object>();
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, object>();
            try { return Json.ParseObject(text); }
            catch (Exception ex) when (!(ex is IOException))
            { throw new InvalidDataException("Claude Desktop configuration is not valid JSON and was not changed: " + path, ex); }
        }

        /// <summary>Atomic write with a .bak copy next to the original. false when nothing changed.</summary>
        private static bool Write(string path, Dictionary<string, object> root)
        {
            var updated = Json.Write(root);
            var original = File.Exists(path) ? File.ReadAllText(path) : null;
            if (original == updated) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (original != null) File.Copy(path, path + ".bimbridge-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".bak", true);
            var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            File.WriteAllText(tmp, updated);
            if (original != null) File.Replace(tmp, path, null); else File.Move(tmp, path);
            return true;
        }
    }
}
