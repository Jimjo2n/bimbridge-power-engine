// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using Bimbridge.Setup;
using Xunit;

namespace Bimbridge.Tests
{
    /// <summary>Update while Revit 2025+ (.NET 8) has the add-in loaded: never write into the busy folder.</summary>
    public class AddinSlotsTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "bb-slot-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception) { } }

        private const string Xml = "<RevitAddIns><AddIn><Assembly>Bimbridge\\Bimbridge.Addin.dll</Assembly></AddIn></RevitAddIns>";

        [Fact]
        public void FreeFolderIsReused_BusyFolderGetsAVersionedSlot()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "Bimbridge"));
            Assert.Equal("Bimbridge", AddinSlots.Choose(_dir, "1.1.1", _ => false));
            Assert.Equal("Bimbridge.1.1.1", AddinSlots.Choose(_dir, "1.1.1", d => d.EndsWith("Bimbridge")));
            // that slot is busy too (Revit restarted into it and the same version is installed again)
            Directory.CreateDirectory(Path.Combine(_dir, "Bimbridge.1.1.1"));
            Assert.Equal("Bimbridge.1.1.1-2", AddinSlots.Choose(_dir, "1.1.1", _ => true));
        }

        [Fact]
        public void ManifestIsRetargetedAndReadBack()
        {
            var x = AddinSlots.Retarget(Xml, "Bimbridge.1.1.1");
            Assert.Contains("<Assembly>Bimbridge.1.1.1\\Bimbridge.Addin.dll</Assembly>", x);
            Assert.Equal(Xml, AddinSlots.Retarget(Xml, "Bimbridge"));
            Directory.CreateDirectory(_dir);
            var m = Path.Combine(_dir, "Bimbridge.addin");
            File.WriteAllText(m, x);
            Assert.Equal("Bimbridge.1.1.1", AddinSlots.Active(m));
            Assert.Equal("Bimbridge", AddinSlots.Active(Path.Combine(_dir, "none.addin")));
        }

        [Fact]
        public void OldSlotsAreDeletedButNotTheOneKept()
        {
            foreach (var d in new[] { "Bimbridge", "Bimbridge.1.1.0", "Bimbridge.1.1.1" }) Directory.CreateDirectory(Path.Combine(_dir, d));
            Assert.Equal(1, AddinSlots.DeleteOldSlots(_dir, "Bimbridge.1.1.1"));
            Assert.True(Directory.Exists(Path.Combine(_dir, "Bimbridge")));
            Assert.True(Directory.Exists(Path.Combine(_dir, "Bimbridge.1.1.1")));
            Assert.False(AddinSlots.AnyLocked(Path.Combine(_dir, "Bimbridge")));
        }
    }
}
