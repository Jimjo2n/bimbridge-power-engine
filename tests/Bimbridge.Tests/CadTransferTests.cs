// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Bimbridge.Engine.Cad;
using Bimbridge.Protocol;
using Xunit;

namespace Bimbridge.Tests
{
    /// <summary>CAD → Revit transfer logic (field report cases), without Revit or AutoCAD.</summary>
    public class CadTransferTests
    {
        [Fact]
        public void UnitsCheck_FieldReportDeclaredMmButGeometryInMetres()
        {
            // a 60 m floor drawn in metres, file says mm → 0.06 m across if believed
            var r = CadUnits.Check("mm", 60);
            Assert.True((bool)r["mismatch"]);
            Assert.Equal("m", r["suggested"]);
            Assert.Contains("declares mm", (string)r["warning"]);
        }

        [Fact]
        public void UnitsCheck_TrustsAPlausibleDeclaration()
        {
            var r = CadUnits.Check("mm", 45000);
            Assert.False((bool)r["mismatch"]);
            Assert.Equal("high", r["confidence"]);
            Assert.Equal("ft", CadUnits.Check(null, 150)["suggested"]); // unitless 150 → feet is the closest to a 50 m floor
        }

        [Fact]
        public void Alignment_RecoversRotationAndTranslation()
        {
            var truth = CadAlignment.FromLink(1.0 / 0.3048, 30, 100, -50);
            var cad = new List<double[]> { new[] { 0.0, 0 }, new[] { 10.0, 0 }, new[] { 0.0, 20 } };
            var rv = cad.Select(p => truth.Apply(p[0], p[1])).ToList();
            var t = CadAlignment.Solve(cad, rv, 1.0 / 0.3048, out var rep);
            Assert.Equal(30, t.RotationDeg, 6);
            Assert.True((double)rep["max_residual_ft"] < 1e-6);
            Assert.False(rep.ContainsKey("warning"));
        }

        [Fact]
        public void Alignment_FlagsWrongUnitThroughScaleCheck()
        {
            var truth = CadAlignment.FromLink(1.0 / 0.3048, 0, 0, 0);       // drawn in metres
            var cad = new List<double[]> { new[] { 0.0, 0 }, new[] { 10.0, 0 } };
            var rv = cad.Select(p => truth.Apply(p[0], p[1])).ToList();
            CadAlignment.Solve(cad, rv, 1.0 / 304.8, out var rep);         // but treated as mm
            Assert.Contains("unit is probably wrong", (string)rep["warning"]);
        }

        private static SymbolMap Map(string json) => SymbolMap.FromJson(Json.ParseObject(json));

        private static CadSymbol Sym(string block, double x, double y, double rot = 0, string type = null, double[] box = null)
        {
            var s = new CadSymbol { Block = block, Layer = "E-LITE", X = x, Y = y, Rotation = rot, Handle = block + x, Box = box };
            if (type != null) s.Attributes["TYPE"] = type;
            return s;
        }

        [Fact]
        public void Planner_GroupsFamilyPlacementsAndReportsUnmapped()
        {
            var map = Map("{\"rules\":[{\"block\":\"LT-*\",\"attr\":{\"TYPE\":\"D\"},\"to\":\"family\",\"type\":\"LTG: D\",\"level\":\"L2\",\"ws\":\"DIST\",\"params\":{\"Type Mark\":\"{TYPE}\"}}]}");
            var syms = new List<CadSymbol> { Sym("LT-A", 1, 1, type: "D"), Sym("LT-A", 2, 2, type: "D"), Sym("LT-A", 3, 3, type: "G"), Sym("REC", 4, 4) };
            var r = XferPlanner.Plan(syms, map, CadAlignment.Identity(1), new XferPlanner.Options());
            var ops = (List<object>)r["ops"];
            Assert.Single(ops);
            var place = (Dictionary<string, object>)ops[0];
            Assert.Equal("place", place["op"]);
            Assert.Equal(2, ((List<object>)place["points"]).Count);
            Assert.Equal("D", ((Dictionary<string, object>)place["params"])["Type Mark"]);
            var unmapped = (Dictionary<string, object>)((Dictionary<string, object>)r["preview"])["unmapped"];
            Assert.Equal(1L, unmapped["LT-A"]);  // the G one has no rule
            Assert.Equal(1L, unmapped["REC"]);
        }

        [Fact]
        public void Planner_FieldReportInsertionFarFromSymbolUsesVisibleCenter()
        {
            var map = Map("{\"rules\":[{\"block\":\"CAM\",\"to\":\"detail_component\",\"type\":\"Security: Camera\"}]}");
            var s = Sym("CAM", 0, 0, box: new[] { 9.0, 9, 11, 11 });  // visible symbol 10 ft away from the insertion point
            var r = XferPlanner.Plan(new[] { s }, map, CadAlignment.Identity(1), new XferPlanner.Options { View = "L1" });
            var op = (Dictionary<string, object>)((List<object>)r["ops"])[0];
            Assert.Equal(new List<object> { 10.0, 10.0 }, op["point"]);
            var far = (List<object>)((Dictionary<string, object>)r["preview"])["insert_far_from_symbol"];
            Assert.Equal("visible_center", ((Dictionary<string, object>)far[0])["used"]);
        }

        [Fact]
        public void Planner_DetailGroupPerInstanceFromVisibleCurves()
        {
            var map = Map("{\"rules\":[{\"block\":\"AP\",\"to\":\"detail_group\"}]}");
            var s = Sym("AP", 100, 0, rot: 90);
            s.Curves.Add(new CadCurve { Kind = "line", Points = new[] { 0.0, 0, 1, 0 } });
            s.Curves.Add(new CadCurve { Kind = "circle", Center = new[] { 0.0, 0 }, Radius = 0.5 });
            var r = XferPlanner.Plan(new[] { s }, map, CadAlignment.Identity(1), new XferPlanner.Options { View = "E04" });
            var ops = ((List<object>)r["ops"]).Cast<Dictionary<string, object>>().ToList();
            Assert.Equal(new[] { "detail_line", "detail_arc", "detail_arc", "group_create" }, ops.Select(o => (string)o["op"]));
            var line = (List<object>)ops[0]["points"];
            Assert.Equal(new List<object> { 100.0, 1.0 }, line[1]);   // rotated 90°: local (1,0) → (100,1)
            Assert.Equal("@1,@2,@3", ops[3]["ids"]);
            Assert.Equal("AP (AP100)", ops[3]["name"]);
        }

        [Fact]
        public void Planner_Needs2DViewAndRejectsBadRules()
        {
            var map = Map("{\"rules\":[{\"block\":\"*\",\"to\":\"detail_group\"}]}");
            var s = Sym("X", 0, 0); s.Curves.Add(new CadCurve { Kind = "line", Points = new[] { 0.0, 0, 1, 1 } });
            Assert.Throws<ArgumentException>(() => XferPlanner.Plan(new[] { s }, map, CadAlignment.Identity(1), new XferPlanner.Options()));
            Assert.Throws<ArgumentException>(() => Map("{\"rules\":[{\"to\":\"family\",\"type\":\"A: B\"}]}")); // no level
            Assert.Throws<ArgumentException>(() => Map("{\"rules\":[]}"));
        }

        [Fact]
        public void Diff_FindsMissingExtraWrongTypeAndDisplaced()
        {
            var exp = new List<XferDiff.Item> { new XferDiff.Item { Id = "a", Type = "D", X = 0, Y = 0 }, new XferDiff.Item { Id = "b", Type = "D", X = 10, Y = 0 }, new XferDiff.Item { Id = "c", Type = "G", X = 20, Y = 0 } };
            var act = new List<XferDiff.Item> { new XferDiff.Item { Id = "1", Type = "D", X = 0.01, Y = 0 }, new XferDiff.Item { Id = "2", Type = "G", X = 10.4, Y = 0 }, new XferDiff.Item { Id = "3", Type = "D", X = 50, Y = 50 } };
            var r = XferDiff.Compare(exp, act, 0.1, 2);
            Assert.Equal(1L, r["ok"]);
            Assert.Single((List<object>)r["missing"]);
            Assert.Single((List<object>)r["extra"]);
            Assert.Single((List<object>)r["wrong_type"]);
            Assert.Single((List<object>)r["displaced"]);
            Assert.False((bool)r["clean"]);
        }

        [Fact]
        public void SymbolJsonRoundTrips()
        {
            var s = Sym("LT", 1.5, 2.5, 45, "D", new[] { 1.0, 2, 3, 4 });
            s.Dynamic["Visibility1"] = "Ceiling";
            s.Curves.Add(new CadCurve { Kind = "arc", Center = new[] { 0.0, 0 }, Radius = 1, Start = 0, End = 90 });
            var back = CadSymbol.FromJson(Json.ParseObject(Json.Write(s.ToJson())));
            Assert.Equal("Ceiling", back.Dynamic["Visibility1"]);
            Assert.Equal(90, back.Curves[0].End);
            Assert.Equal(new[] { 2.0, 3.0 }, back.VisibleCenter);
        }
    }
}

namespace Bimbridge.Tests
{
    public class CadFileProbeTests
    {
        private static string Tmp(string ext, string content)
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bb-probe-" + System.Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
            System.IO.File.WriteAllText(p, content);
            return p;
        }

        [Xunit.Fact]
        public void DxfHeaderGivesVersionUnitsAndFarFromOriginCause()
        {
            var dxf = "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1027\n9\n$INSUNITS\n70\n4\n9\n$EXTMIN\n10\n5e10\n20\n0\n9\n$EXTMAX\n10\n5.1e10\n20\n10\n0\nENDSEC\n0\nEOF\n";
            var r = Bimbridge.Engine.Cad.CadFileProbe.Inspect(Tmp(".dxf", dxf));
            Xunit.Assert.Equal("2013", r["version"]);
            Xunit.Assert.Equal("mm", r["declared_units"]);
            Xunit.Assert.Contains((System.Collections.Generic.List<object>)r["likely_causes"], c => ((string)c).Contains("20 miles"));
        }

        [Xunit.Fact]
        public void MinimalDxfWithoutHeaderIsNamed()
        {
            var r = Bimbridge.Engine.Cad.CadFileProbe.Inspect(Tmp(".dxf", "0\nSECTION\n2\nENTITIES\n0\nENDSEC\n0\nEOF\n"));
            Xunit.Assert.Contains((System.Collections.Generic.List<object>)r["likely_causes"], c => ((string)c).Contains("no HEADER"));
            Xunit.Assert.False((bool)Bimbridge.Engine.Cad.CadFileProbe.Inspect("/nope/x.dwg")["exists"]);
        }
    }
}

namespace Bimbridge.Tests
{
    public class GroupBisectTests
    {
        [Xunit.Fact]
        public void FindsMemberThatFailsAlone()
        {
            var r = Bimbridge.Engine.Qa.GroupBisect.Find(new long[] { 1, 2, 3, 4 }, s => !s.Contains(3));
            Xunit.Assert.False(r.Groupable);
            Xunit.Assert.Equal(new long[] { 3 }, r.FailAlone);
        }

        [Xunit.Fact]
        public void FindsPairThatFailsOnlyTogether()
        {
            // text 7 and fill 9 cannot share a group (e.g. a region whose boundary is the text's leader)
            var r = Bimbridge.Engine.Qa.GroupBisect.Find(new long[] { 5, 7, 8, 9 }, s => !(s.Contains(7) && s.Contains(9)));
            Xunit.Assert.Empty(r.FailAlone);
            Xunit.Assert.Equal(new long[] { 7, 9 }, r.BlockTheRest);
        }

        [Xunit.Fact]
        public void ExceptionsCountAsFailureAndGroupableSetsStopEarly()
        {
            var r = Bimbridge.Engine.Qa.GroupBisect.Find(new long[] { 1, 2 }, s => { if (s.Contains(2)) throw new System.Runtime.InteropServices.SEHException(); return true; });
            Xunit.Assert.Equal(new long[] { 2 }, r.FailAlone);
            Xunit.Assert.True(Bimbridge.Engine.Qa.GroupBisect.Find(new long[] { 1 }, s => true).Groupable);
        }
    }
}
