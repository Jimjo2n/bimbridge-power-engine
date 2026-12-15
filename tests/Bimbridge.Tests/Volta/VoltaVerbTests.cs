// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using System.Linq;
using Bimbridge.Protocol;
using Xunit;

namespace Bimbridge.Tests.Volta
{
    public class VoltaVerbTests
    {
        [Fact]
        public void EveryVerb_HasGroupAndSummary_AndNamesAreUnique()
        {
            Assert.True(VoltaVerbs.All.Count >= 80);
            Assert.Equal(VoltaVerbs.All.Count, VoltaVerbs.All.Select(v => v.Name).Distinct().Count());
            Assert.All(VoltaVerbs.All, v => { Assert.False(string.IsNullOrEmpty(v.Summary)); Assert.StartsWith(v.Group + ".", v.Name); });
        }

        [Fact]
        public void Writes_OnlyWithApply()
        {
            Assert.False(VoltaVerbs.IsWrite("visual.resolve", new Dictionary<string, object>()));
            Assert.True(VoltaVerbs.IsWrite("visual.resolve", new Dictionary<string, object> { ["apply"] = true }));
            Assert.False(VoltaVerbs.IsWrite("visual.audit", new Dictionary<string, object> { ["apply"] = true }));
        }

        [Fact]
        public void ScopeGroups_AllPresent()
        {
            var groups = new HashSet<string>(VoltaVerbs.All.Select(v => v.Group));
            foreach (var g in new[] { "visual", "electrical", "cad", "family", "library", "project", "sheet", "dimension", "section", "legend", "cache", "batch", "recipe", "ui", "checkpoint", "acad", "standards", "geometry", "clash", "metrics" })
                Assert.Contains(g, groups);
        }

        [Fact]
        public void AcadChannel_IsNamedPerApplicationAndProcess()
        {
            Assert.Equal("BIMBRIDGE.AutoCAD.42", new InstanceDescriptor { Pid = 42, Host = "acad" }.Channel);
            Assert.Equal("BIMBRIDGE.Revit.7", new InstanceDescriptor { Pid = 7 }.Channel);
            var d = InstanceDescriptor.FromJson(Json.Write(new InstanceDescriptor { Pid = 3, Host = "acad", Capabilities = new List<string> { "volta" } }));
            Assert.Contains("volta", d.Capabilities);
        }
    }
}
