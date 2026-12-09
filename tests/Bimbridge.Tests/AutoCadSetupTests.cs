// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using Bimbridge.Setup;
using Xunit;

namespace Bimbridge.Tests
{
    /// <summary>1.1 installer: AutoCAD detection and the autoloader bundle path.</summary>
    public class AutoCadSetupTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "bb-acad-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        private readonly SetupPaths _p;
        public AutoCadSetupTests() => _p = new SetupPaths { AppData = Path.Combine(_root, "R"), ProgramFiles = Path.Combine(_root, "PF") };
        public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception) { } }

        [Fact]
        public void DetectsFullAutoCadOnly()
        {
            Assert.Empty(AutoCadSetup.Present(_p));
            var full = Path.Combine(_p.ProgramFiles, "Autodesk", "AutoCAD 2025");
            Directory.CreateDirectory(full);
            File.WriteAllText(Path.Combine(full, "acad.exe"), "");
            Directory.CreateDirectory(Path.Combine(_p.ProgramFiles, "Autodesk", "AutoCAD LT 2025")); // LT: no .NET, ignored
            Assert.Equal(new[] { "2025" }, AutoCadSetup.Present(_p));
        }

        [Fact]
        public void BundleTargetsAndRejectsUnsafePaths()
        {
            var t = AutoCadSetup.Target(_p, "acad/Contents/2025/Bimbridge.AcadAddin.dll");
            Assert.StartsWith(Path.Combine(_p.AppData, "Autodesk", "ApplicationPlugins", "Bimbridge.bundle"), t);
            Assert.Null(AutoCadSetup.Target(_p, "addin/2025/Bimbridge.addin"));
            Assert.Throws<InvalidOperationException>(() => AutoCadSetup.Target(_p, "acad/../evil.dll"));
        }
    }
}
