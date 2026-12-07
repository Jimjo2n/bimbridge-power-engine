// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Bimbridge.Engine;
using Bimbridge.Engine.Qa;
using Bimbridge.Protocol;
using Xunit;

namespace Bimbridge.Tests
{
    /// <summary>1.0: offline validation of the project-management operations and the lighting study math.</summary>
    public class ProjectOpsTests
    {
        private static readonly string[] Kinds = { "workset_create", "view_template_create", "view_filter_create", "revision_create", "purge", "color_by_param", "shared_param_bind", "sheet_duplicate", "viewport_align" };

        private static List<OpSpec> Plan(string opsJson) => OpSpec.ParseAll(Json.ParseObject("{\"ops\":[" + opsJson + "]}"));

        private static void Rejected(string opJson, string fragment)
        {
            var ex = Assert.ThrowsAny<QueryException>(() => Plan(opJson));
            Assert.Contains(fragment, ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void CatalogExamples_ValidateOffline()
        {
            foreach (var k in Kinds) Assert.Equal(k, Plan(OpCatalog.ByKind[k].Example).Single().Kind);
        }

        [Fact]
        public void BadArguments_AreRejectedBeforeRevit()
        {
            Rejected("{\"op\":\"workset_create\",\"name\":\"A:B\"}", "character");
            Rejected("{\"op\":\"workset_create\",\"name\":\"A\",\"ids\":[1]}", "does not take ids");
            Rejected("{\"op\":\"view_filter_create\",\"name\":\"F\",\"cats\":[\"Doors\"],\"param\":\"Mark\",\"rule\":\"like\",\"value\":\"x\"}", "rule");
            Rejected("{\"op\":\"view_filter_create\",\"name\":\"F\",\"cats\":[\"Doors\"],\"param\":\"Mark\",\"rule\":\"has_value\",\"value\":\"x\"}", "does not take value");
            Rejected("{\"op\":\"view_filter_create\",\"name\":\"F\",\"cats\":[\"Doors\"],\"param\":\"Width\",\"rule\":\"greater\",\"value\":\"wide\"}", "numbers");
            Rejected("{\"op\":\"view_filter_create\",\"name\":\"F\",\"cats\":[\"Doors\"],\"param\":\"Mark\",\"rule\":\"equals\",\"value\":\"x\",\"color\":\"#00FF00\"}", "give views");
            Rejected("{\"op\":\"color_by_param\",\"view\":\"V\",\"cats\":[\"Doors\"],\"param\":\"Mark\",\"palette\":[\"#000000\"]}", "at least 2");
            Rejected("{\"op\":\"shared_param_bind\",\"name\":\"P\",\"data_type\":\"money\",\"cats\":[\"Doors\"]}", "data_type");
            Rejected("{\"op\":\"sheet_duplicate\",\"ids\":[1],\"views\":\"all\"}", "views");
            Rejected("{\"op\":\"revision_create\",\"description\":\" \"}", "missing");
        }

        [Fact]
        public void ColorAssignment_IsStableAndCycles()
        {
            var pal = new[] { "#111111", "#222222" };
            var a = ProjectOps.AssignColors(new[] { "B", "A", "C", "A" }, pal);
            Assert.Equal(3, a.Count);
            Assert.Equal("#111111", a["A"]);
            Assert.Equal("#222222", a["B"]);
            Assert.Equal("#111111", a["C"]);
            Assert.Equal(a, ProjectOps.AssignColors(new[] { "C", "B", "A" }, pal));
        }

        [Fact]
        public void DuplicateSheetNumber_SkipsTakenNumbers()
        {
            var taken = new HashSet<string> { "A1", "A1-1", "A1-1-2" };
            Assert.Equal("A1-1-3", ProjectOps.NextSheetNumber("A1", null, taken));
            Assert.Equal("A1-COPY", ProjectOps.NextSheetNumber("A1", "-COPY", taken));
        }

        [Fact]
        public void LumenMethod_ComputesLuxAndTarget()
        {
            // 10 x 3000 lm, UF 0.6, MF 0.8 over 1000 ft2 → 14.4 fc → 155.0 lux.
            var rooms = new List<LightingStudy.Room> { new LightingStudy.Room { Id = 1, Number = "101", AreaFt2 = 1000 }, new LightingStudy.Room { Id = 2, Number = "102", AreaFt2 = 0 } };
            var flux = new Dictionary<long, List<double>> { [1] = Enumerable.Repeat(3000.0, 10).ToList() };
            var r = LightingStudy.Report(rooms, flux, 0.6, 0.8, 300, 2, 1);
            var row = (Dictionary<string, object>)((List<object>)r["rooms"])[0];
            Assert.Equal(14.4, (double)row["fc"], 3);
            Assert.Equal(155.0, (double)row["lux"], 1);
            Assert.False((bool)row["meets_target"]);
            Assert.Equal(1L, r["rooms_below_target"]);
            Assert.IsType<string>(((Dictionary<string, object>)((List<object>)r["rooms"])[1])["lux"]);
            Assert.Throws<ArgumentException>(() => LightingStudy.Report(rooms, flux, 1.5, 0.8, null, 0, 0));
        }
    }
}
