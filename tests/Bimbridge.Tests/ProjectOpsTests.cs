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
        private static readonly string[] Kinds = { "workset_create", "view_template_create", "view_filter_create", "revision_create", "purge", "color_by_param", "shared_param_bind", "sheet_duplicate", "viewport_align",
            "structural_create", "railing_create", "roof_create", "cable_tray_create", "mep_connect", "copy_from_doc",
            "material_create", "type_duplicate", "assembly_create", "parts_create", "curtain_grid_add", "wall_sweep_create", "floor_from_room", "toposolid_create",
            "text_replace", "sheet_layout", "units_set", "line_style_create", "mep_route", "place_grid", "rebar_create", "steel_connection" };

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
            Rejected("{\"op\":\"structural_create\",\"kind\":\"slab\",\"type\":\"T\",\"level\":\"L1\",\"points\":[[0,0]]}", "kind");
            Rejected("{\"op\":\"structural_create\",\"kind\":\"beam\",\"type\":\"T\",\"level\":\"L1\",\"points\":[[0,0,9],[0,0,9]]}", "coincide");
            Rejected("{\"op\":\"structural_create\",\"kind\":\"beam\",\"type\":\"T\",\"level\":\"L1\",\"points\":[[0,0,9],[9,0,9]],\"top_level\":\"L2\"}", "only for columns");
            Rejected("{\"op\":\"roof_create\",\"points\":[[0,0],[1,0],[1,1]],\"level\":\"R\",\"slope\":-1}", "slope");
            Rejected("{\"op\":\"cable_tray_create\",\"start\":[0,0],\"end\":[1,0,0],\"level\":\"L1\"}", "[x,y,z]");
            Rejected("{\"op\":\"mep_connect\",\"a\":{\"id\":1},\"b\":{\"id\":2,\"connector\":0}}", "{id, connector}");
            Rejected("{\"op\":\"copy_from_doc\",\"source\":\"d2\",\"ids\":\"$sel\"}", "no @n or $set");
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

        [Fact]
        public void ModelDiff_CountsAddedRemovedChangedByCategory()
        {
            var before = new Dictionary<string, (string, string)> { ["a"] = ("Walls", "W1|0,0,0"), ["b"] = ("Doors", "D1|1,0,0"), ["c"] = ("Doors", "D1|2,0,0") };
            var after = new Dictionary<string, (string, string)> { ["a"] = ("Walls", "W2|0,0,0"), ["c"] = ("Doors", "D1|2,0,0"), ["d"] = ("Walls", "W1|5,0,0") };
            var r = ModelDiff.Compare(before, after);
            Assert.Equal(1L, r["added"]);
            Assert.Equal(1L, r["removed"]);
            Assert.Equal(1L, r["changed"]);
            Assert.Equal(1L, ((Dictionary<string, object>)r["removed_by_category"])["Doors"]);
        }

        [Fact]
        public void Block2_BadArguments_AreRejected()
        {
            Rejected("{\"op\":\"units_set\",\"spec\":\"length\",\"unit\":\"square_feet\"}", "unit for length");
            Rejected("{\"op\":\"curtain_grid_add\",\"ids\":[1],\"direction\":\"w\",\"offsets\":[1]}", "direction");
            Rejected("{\"op\":\"curtain_grid_add\",\"ids\":[1],\"direction\":\"u\",\"offsets\":[-1]}", "positive");
            Rejected("{\"op\":\"place_grid\",\"ids\":[1],\"type\":\"T\",\"spacing\":\"1 in\"}", "spacing");
            Rejected("{\"op\":\"mep_route\",\"from\":{\"id\":1,\"connector\":0},\"to\":{\"id\":1,\"connector\":1}}", "same element");
            Rejected("{\"op\":\"rebar_create\",\"host\":1,\"bar_type\":\"#5\",\"points\":[[0,0,0],[1,0,0]],\"normal\":[0,0,0]}", "normal");
            Rejected("{\"op\":\"line_style_create\",\"name\":\"X\",\"weight\":20}", "weight");
            Rejected("{\"op\":\"text_replace\",\"find\":\"\",\"replace\":\"y\"}", "missing");
        }

        [Fact]
        public void Geometry_Helpers()
        {
            // 10 x 10 room, spacing 4, margin 1 → x,y in {1,5,9} = 9 points, all at least 1 ft from the walls.
            var sq = new List<double[]> { new double[] { 0, 0 }, new double[] { 10, 0 }, new double[] { 10, 10 }, new double[] { 0, 10 } };
            Assert.Equal(9, ProjectOps.GridInside(sq, 4, 1).Count);
            // L-shaped room: no point in the missing quadrant.
            var l = new List<double[]> { new double[] { 0, 0 }, new double[] { 10, 0 }, new double[] { 10, 5 }, new double[] { 5, 5 }, new double[] { 5, 10 }, new double[] { 0, 10 } };
            Assert.DoesNotContain(ProjectOps.GridInside(l, 2, 1), p => p[0] > 5 && p[1] > 5);
            var path = ProjectOps.OrthogonalPath(new double[] { 0, 0, 9 }, new double[] { 10, 0, 12 });
            Assert.Equal(3, path.Count);   // the zero-length Y leg is dropped
            var centers = ProjectOps.Pack(new List<double[]> { new double[] { 1, 1 }, new double[] { 1, 1 }, new double[] { 5, 5 } }, 0, 0, 3, 3, 0.1);
            Assert.NotNull(centers[0]);
            Assert.NotNull(centers[1]);
            Assert.Null(centers[2]);
            Assert.Equal("a-X-b-X", ProjectOps.ReplaceAll("a-x-b-x", "x", "X", StringComparison.Ordinal));
            Assert.Equal("XX", ProjectOps.ReplaceAll("xX", "x", "X", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void ClashFix_ProposesShortestSeparatingMove()
        {
            var r = ClashFix.Propose(new double[] { 0, 0, 9, 10, 1, 10 }, new double[] { 4, -5, 9.5, 5, 5, 20 }, 0.1, 7);
            Assert.True((bool)r["clash"]);
            Assert.Equal("z", r["axis"]);
            Assert.Equal(-0.6, (double)r["move_ft"], 6);
            Assert.False((bool)ClashFix.Propose(new double[] { 0, 0, 0, 1, 1, 1 }, new double[] { 2, 2, 2, 3, 3, 3 }, 0, 1)["clash"]);
        }
    }
}
