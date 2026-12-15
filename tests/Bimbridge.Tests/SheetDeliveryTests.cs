// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Bimbridge.Engine.Cad;
using Xunit;

namespace Bimbridge.Tests
{
    public class SheetDeliveryTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "bb-sd-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        public SheetDeliveryTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception) { } }

        [Fact]
        public void OverlapsAreFoundAtPrintSizeWithAFix()
        {
            var boxes = new List<SheetQc.Box>
            {
                new SheetQc.Box { Id = "1", MinX = 0, MinY = 0, MaxX = 1, MaxY = 0.2 },
                new SheetQc.Box { Id = "2", MinX = 0.9, MinY = 0.1, MaxX = 2, MaxY = 0.3 },
                new SheetQc.Box { Id = "3", MinX = 5, MinY = 5, MaxX = 6, MaxY = 6 },
            };
            var hits = SheetQc.Overlaps(boxes);
            Assert.Single(hits);
            var fix = (List<object>)((Dictionary<string, object>)hits[0])["fix"];
            Assert.Equal(0.13, (double)fix[0], 3);   // move right by the 0.1 overlap + gap
            Assert.Equal("left of the anchor", SheetQc.Side("MR"));
        }

        [Fact]
        public void LegendWithThreeColumnsAndMergedCells()
        {
            var rows = new List<LegendLayout.Row> { new LegendLayout.Row { Type = "Sec: Reader", Label = "Card reader", Extra = "AC-1" }, new LegendLayout.Row { Type = "Sec: Lock", Label = "Mag lock", Extra = "AC-1" } };
            var r = LegendLayout.Plan("E06", rows, new[] { 0.75, 2.0, 1.0 }, 0.4, 48, "ACCESS CONTROL",
                new List<LegendLayout.Merge> { new LegendLayout.Merge { Row = 0, Col = 0, ColSpan = 3, Text = "ACCESS CONTROL" }, new LegendLayout.Merge { Row = 1, Col = 2, RowSpan = 2, Text = "PANEL AC-1" } });
            var ops = ((List<object>)r["ops"]).Cast<Dictionary<string, object>>().ToList();
            Assert.Equal("legend_create", ops[0]["op"]);
            Assert.Equal(2, ops.Count(o => (string)o["op"] == "legend_component"));
            Assert.Contains(ops, o => (string)o["op"] == "text_note" && (string)o["text"] == "PANEL AC-1");
            Assert.DoesNotContain(ops, o => (string)o["op"] == "text_note" && (string)o["text"] == "AC-1");   // covered by the merge
            Assert.Throws<ArgumentException>(() => LegendLayout.Plan("x", new List<LegendLayout.Row>(), new[] { 1.0, 1 }, 0.4, 48, null, null));
        }

        private string Pdf(int pages, double wIn, double hIn, string content)
        {
            var sb = new StringBuilder("%PDF-1.4\n");
            for (var i = 0; i < pages; i++) sb.Append("1 0 obj << /Type /Page /MediaBox [0 0 " + (wIn * 72) + " " + (hIn * 72) + "] >> endobj\n");
            sb.Append("5 0 obj << /Length 20 >>\nstream\n" + content + "\nendstream\nendobj\n%%EOF");
            var p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pdf");
            File.WriteAllText(p, sb.ToString(), Encoding.ASCII);
            return p;
        }

        [Fact]
        public void PdfPagesSizeAndColour()
        {
            var r = PdfCheck.Inspect(Pdf(3, 42, 30, "1 0 0 rg 0 0 10 10 re f"), 3, "42x30", "color");
            Assert.True((bool)r["ok"]);
            Assert.Equal("color", r["color"]);
            var g = PdfCheck.Inspect(Pdf(2, 42, 30, "0.5 0.5 0.5 rg"), 3, "36x24", "color");
            Assert.Equal("grayscale", g["color"]);
            Assert.Equal(3, ((List<object>)g["problems"]).Count);
        }

        [Fact]
        public void TestModeProposesOnlyWhatWasCreatedAndNotKept()
        {
            var t = TestMode.Begin("doc-1", "SAMPLE MODEL", 1000, @"C:\b\copy.rvt", new[] { "Views" }, _dir);
            Assert.Throws<InvalidOperationException>(() => TestMode.Begin("doc-1", "SAMPLE MODEL", 1000, null, null, _dir));
            var tmp = TestMode.Temporary(TestMode.Read("doc-1", _dir), new[] { (999L, "Lines"), (1001L, "Lines"), (1002L, "Views"), (1003L, "Text Notes") });
            Assert.Equal(new long[] { 1001, 1003 }, tmp);
            TestMode.End("doc-1", _dir);
            Assert.Null(TestMode.Read("doc-1", _dir));
        }

        [Fact]
        public void LibraryRegisterIndexSearchAndAuthorize()
        {
            var lib = Path.Combine(_dir, "lib"); Directory.CreateDirectory(Path.Combine(lib, "Security"));
            File.WriteAllText(Path.Combine(lib, "Security", "Card Reader.rfa"), "x");
            File.WriteAllText(Path.Combine(lib, "Security", "Card Reader.0001.rfa"), "backup");
            File.WriteAllText(Path.Combine(lib, "Downlight.rfa"), "x");
            var cfg = Path.Combine(_dir, "libraries.json"); var idx = Path.Combine(_dir, "index.json");
            Assert.Throws<ArgumentException>(() => FamilyLibrary.Register(Path.Combine(_dir, "nope"), cfg));
            FamilyLibrary.Register(lib, cfg);
            Assert.Equal(2L, FamilyLibrary.Index(cfg, idx)["families"]);
            var hits = FamilyLibrary.Search("card reader", idx);
            Assert.Equal("Card Reader", ((Dictionary<string, object>)hits[0])["name"]);
            Assert.True(FamilyLibrary.IsAuthorized(Path.Combine(lib, "x.rfa"), cfg));
            Assert.False(FamilyLibrary.IsAuthorized(Path.Combine(_dir, "x.rfa"), cfg));
        }
    }
}
