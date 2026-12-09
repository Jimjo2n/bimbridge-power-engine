// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Bimbridge.Engine.Cad;
using Xunit;

namespace Bimbridge.Tests
{
    /// <summary>1.1 F4 block → family symbol geometry and preview, without Revit or AutoCAD.</summary>
    public class BlockSymbolTests
    {
        // 600 x 300 mm rectangle + Ø200 circle, base point at the lower-left corner, drawn in mm
        private static CadSymbol Fixture(double sx = 1, double sy = 1) => new CadSymbol
        {
            Block = "LUM-600", ScaleX = sx, ScaleY = sy,
            Curves =
            {
                new CadCurve { Kind = "pline", Points = new double[] { 0, 0, 600, 0, 600, 300, 0, 300 }, Closed = true, Layer = "E-LITE" },
                new CadCurve { Kind = "circle", Center = new double[] { 300, 150 }, Radius = 100, Layer = "E-LITE-SYM" },
            },
        };

        private const double Mm = 1 / 304.8;

        [Fact]
        public void ClosedPolylineBecomesFourLines_SizeAndPrintedSize()
        {
            var r = BlockSymbol.Build(Fixture(), Mm, "insert");
            Assert.Equal(4, r.Prims.Count(p => p.Kind == "line"));
            Assert.Equal(1, r.Prims.Count(p => p.Kind == "circle"));
            Assert.Equal(600 * Mm, r.Width, 6);
            var pv = r.Preview(48, "insert");
            var printed = (List<object>)pv["printed_in"];
            Assert.Equal(Math.Round(600 / 25.4 / 48, 3), (double)printed[0], 3); // 600 mm at 1:48 ≈ 0.492"
        }

        [Fact]
        public void VisibleCenterMovesTheInsertionToTheMiddle()
        {
            var r = BlockSymbol.Build(Fixture(), Mm, "visible_center");
            var c = r.Prims.Single(p => p.Kind == "circle");
            Assert.Equal(0, c.Cx, 6);
            Assert.Equal(0, c.Cy, 6);
            Assert.Equal(300 * Mm, r.Shift[0], 6);
        }

        [Fact]
        public void ScaleAndMirrorAreBakedIn_RotationIsNot()
        {
            var r = BlockSymbol.Build(Fixture(-2, 2), Mm, "insert");
            Assert.Equal(1200 * Mm, r.Width, 6);
            Assert.True(r.Prims.Where(p => p.Kind == "line").All(p => p.X1 <= 1e-9 && p.X2 <= 1e-9)); // mirrored to negative X
        }

        [Fact]
        public void LayerFilterAndShortCurves()
        {
            var s = Fixture();
            s.Curves.Add(new CadCurve { Kind = "line", Points = new double[] { 0, 0, 0.1, 0 }, Layer = "E-LITE" }); // 0.1 mm: below Revit's minimum
            var r = BlockSymbol.Build(s, Mm, "insert", null, new HashSet<string> { "E-LITE" });
            Assert.Equal(0, r.Prims.Count(p => p.Kind == "circle"));
            Assert.Contains(r.Warnings, w => w.Contains("shorter"));
            Assert.Throws<ArgumentException>(() => BlockSymbol.Build(s, Mm, "insert", null, new HashSet<string> { "NOPE" }));
            Assert.Throws<ArgumentException>(() => BlockSymbol.Build(s, Mm, "point"));
        }
    
        [Fact]
        public void OverlappingAndDuplicateCurvesAreMerged_SoRevitDoesNotWarn()
        {
            var s = Fixture();
            s.Curves.Add(new CadCurve { Kind = "line", Points = new double[] { 100, 0, 400, 0 }, Layer = "E-LITE" });   // inside the bottom edge
            s.Curves.Add(new CadCurve { Kind = "line", Points = new double[] { 600, 300, 900, 300 }, Layer = "E-LITE" }); // extends the top edge, reversed direction elsewhere
            s.Curves.Add(new CadCurve { Kind = "circle", Center = new double[] { 300, 150 }, Radius = 100 });           // same circle twice
            var r = BlockSymbol.Build(s, Mm, "insert");
            Assert.Equal(4, r.Prims.Count(p => p.Kind == "line"));
            Assert.Equal(1, r.Prims.Count(p => p.Kind == "circle"));
            var top = r.Prims.Single(p => p.Kind == "line" && Math.Abs(p.Y1 - 300 * Mm) < 1e-9 && Math.Abs(p.Y2 - 300 * Mm) < 1e-9);
            Assert.Equal(900 * Mm, Math.Max(top.X1, top.X2), 6);
            Assert.Contains(r.Warnings, w => w.Contains("merged"));
        }

        [Fact]
        public void ParallelButSeparateLinesAreKept()
        {
            var prims = new List<BlockSymbol.Prim>
            {
                new BlockSymbol.Prim { Kind = "line", X1 = 0, Y1 = 0, X2 = 1, Y2 = 0 },
                new BlockSymbol.Prim { Kind = "line", X1 = 0, Y1 = 0.01, X2 = 1, Y2 = 0.01 },
                new BlockSymbol.Prim { Kind = "line", X1 = 2, Y1 = 0, X2 = 3, Y2 = 0 }, // collinear with a gap
            };
            Assert.Equal(0, BlockSymbol.MergeOverlaps(prims));
            Assert.Equal(3, prims.Count);
        }
    }
}
