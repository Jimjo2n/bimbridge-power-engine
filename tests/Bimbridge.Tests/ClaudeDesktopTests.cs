// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using Bimbridge.Protocol;
using Bimbridge.Setup;
using Xunit;

namespace Bimbridge.Tests
{
    /// <summary>Installer bug (2026-12-09): with only Claude Desktop installed the installer offered Codex alone.</summary>
    public class ClaudeDesktopTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "bb-cd-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        private readonly SetupPaths _p;
        public ClaudeDesktopTests() => _p = new SetupPaths { AppData = Path.Combine(_root, "R"), LocalAppData = Path.Combine(_root, "L"), UserProfile = Path.Combine(_root, "U") };
        public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception) { } }

        private string Classic => Path.Combine(_p.AppData, "Claude", "claude_desktop_config.json");

        [Fact]
        public void NotPresentWithoutFolders() => Assert.False(ClaudeDesktop.Present(_p));

        [Fact]
        public void DetectsClassicAndStoreInstalls()
        {
            Directory.CreateDirectory(Path.Combine(_p.AppData, "Claude"));
            Directory.CreateDirectory(Path.Combine(_p.LocalAppData, "Packages", "Claude_pzs8sxrjxfjjc"));
            var paths = ClaudeDesktop.ConfigPaths(_p);
            Assert.Equal(2, paths.Count);
            Assert.Contains(paths, x => x.Contains(Path.Combine("LocalCache", "Roaming", "Claude")));
        }

        [Fact]
        public void RegisterKeepsOtherServersAndEnv()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Classic));
            File.WriteAllText(Classic, "{\"mcpServers\":{\"other\":{\"command\":\"x.exe\"},\"bimbridge\":{\"command\":\"old.exe\",\"env\":{\"A\":\"1\"}}},\"theme\":\"dark\"}");
            Assert.Equal(1, ClaudeDesktop.Register(_p, @"C:\b\Bimbridge.Bridge.exe"));
            var o = Json.ParseObject(File.ReadAllText(Classic));
            var servers = (Dictionary<string, object>)o["mcpServers"];
            Assert.Equal("x.exe", ((Dictionary<string, object>)servers["other"])["command"]);
            var bb = (Dictionary<string, object>)servers["bimbridge"];
            Assert.Equal(@"C:\b\Bimbridge.Bridge.exe", bb["command"]);
            Assert.True(bb.ContainsKey("env"));
            Assert.Equal("dark", o["theme"]);
            Assert.Equal(0, ClaudeDesktop.Register(_p, @"C:\b\Bimbridge.Bridge.exe")); // idempotent
        }

        [Fact]
        public void CreatesFileWhenFolderExistsButFileDoesNot()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Classic));
            ClaudeDesktop.Register(_p, "b.exe");
            Assert.Contains("bimbridge", File.ReadAllText(Classic));
        }

        [Fact]
        public void MalformedFileIsNeverOverwritten()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Classic));
            File.WriteAllText(Classic, "{ not json");
            Assert.Throws<InvalidDataException>(() => ClaudeDesktop.Register(_p, "b.exe"));
            Assert.Equal("{ not json", File.ReadAllText(Classic));
            ClaudeDesktop.Unregister(_p); // silent
            Assert.Equal("{ not json", File.ReadAllText(Classic));
        }

        [Fact]
        public void UnregisterAndRestoreTouchOnlyOurEntry()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Classic));
            File.WriteAllText(Classic, "{\"mcpServers\":{\"other\":{\"command\":\"x\"}}}");
            var saved = File.ReadAllText(Classic);
            ClaudeDesktop.Register(_p, "b.exe");
            // the user adds a setting after the install: a rollback must keep it
            var o = Json.ParseObject(File.ReadAllText(Classic)); o["theme"] = "light"; File.WriteAllText(Classic, Json.Write(o));
            ClaudeDesktop.RestoreEntry(Classic, saved);
            var r = Json.ParseObject(File.ReadAllText(Classic));
            Assert.False(((Dictionary<string, object>)r["mcpServers"]).ContainsKey("bimbridge"));
            Assert.Equal("light", r["theme"]);
            ClaudeDesktop.Register(_p, "b.exe");
            ClaudeDesktop.Unregister(_p);
            Assert.DoesNotContain("bimbridge", File.ReadAllText(Classic));
        }
    }
}
