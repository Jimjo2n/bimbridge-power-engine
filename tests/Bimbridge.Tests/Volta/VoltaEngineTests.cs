// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Bimbridge.Engine.Volta;
using Xunit;

namespace Bimbridge.Tests.Volta
{
    public class VoltaVisualTests
    {
        private static VisualQc.Item It(string id, string kind, double x0, double y0, double x1, double y1, string host = null, double[] hostAt = null) =>
            new VisualQc.Item { Id = id, Kind = kind, Box = new Box2(x0, y0, x1, y1), Host = host, HostAt = hostAt };

        [Fact]
        public void Audit_FindsLabelOverlapAndTagOnSymbol_AtPrintScale()
        {
            var items = new List<VisualQc.Item>
            {
                It("sym1", "symbol", 0, 0, 0.6, 0.6),
                It("tag1", "tag", 0.1, 0.1, 0.9, 0.4, "lum9", new[] { 5.0, 5.0 }),  // on top of another symbol, far from its own host
                It("txt1", "text", 0.5, 0.2, 1.5, 0.5),
            };
            var r = VisualQc.Audit(items, new VisualQc.Options { Scale = 75 });
            var issues = ((List<object>)r["issues"]).Cast<Dictionary<string, object>>().Select(i => (string)i["issue"]).ToList();
            Assert.Contains("covers_symbol", issues);
            Assert.Contains("label_overlap", issues);
            Assert.Contains("tag_far_from_host", issues);
        }

        [Fact]
        public void Audit_ScreenVsExport_ReportsVanishedElements()
        {
            var items = new List<VisualQc.Item> { It("a", "symbol", 0, 0, 1, 1), It("b", "symbol", 3, 3, 4, 4) };
            var r = VisualQc.Audit(items, new VisualQc.Options { Scale = 100 }, new[] { "a" });
            Assert.Equal(1L, ((Dictionary<string, object>)r["screen_vs_export"])["missing_in_export"]);
        }

        [Fact]
        public void Resolve_MovesOnlyAnnotations_ToFreeSpot_WithClearance()
        {
            var items = new List<VisualQc.Item>
            {
                It("sym", "symbol", 0, 0, 0.5, 0.5),
                It("tag", "tag", 0.1, 0.1, 0.6, 0.3, "sym", new[] { 0.25, 0.25 }),
            };
            var r = VisualQc.Resolve(items, 50, 1.5);
            var moves = (List<object>)r["moves"];
            Assert.Single(moves);
            var m = (Dictionary<string, object>)moves[0];
            Assert.Equal("tag", m["id"]);
            var moved = items[1].Box.Offset((double)m["dx_ft"], (double)m["dy_ft"]);
            Assert.False(moved.Intersects(items[0].Box));
            Assert.True(moved.Gap(items[0].Box) * 304.8 / 50 >= 1.49);
        }

        [Fact]
        public void Compare_ClassifiesAddedRemovedMovedUnchanged()
        {
            var a = new List<VisualQc.Snap> { new VisualQc.Snap { Key = "1", Box = new Box2(0, 0, 1, 1) }, new VisualQc.Snap { Key = "2", Box = new Box2(0, 0, 1, 1) }, new VisualQc.Snap { Key = "3", Box = new Box2(0, 0, 1, 1) } };
            var b = new List<VisualQc.Snap> { new VisualQc.Snap { Key = "1", Box = new Box2(0, 0, 1, 1) }, new VisualQc.Snap { Key = "2", Box = new Box2(2, 0, 3, 1) }, new VisualQc.Snap { Key = "4", Box = new Box2(0, 0, 1, 1) } };
            var r = VisualQc.Compare(a, b, 0.01, new[] { "2" });
            Assert.Equal(new object[] { "4" }, (List<object>)r["added"]);
            Assert.Equal(new object[] { "3" }, (List<object>)r["removed"]);
            Assert.Single((List<object>)r["moved"]);
            Assert.Equal(1L, r["unchanged"]);
            Assert.False((bool)r["limited_to_expected"]);
        }
    }

    public class VoltaElectricalTests
    {
        [Fact]
        public void WireAudit_And_Fit_PutEndsOnTheVisibleContour()
        {
            // symbol radius 0.6 ft (≈18 cm); wire ends 2 ft (≈60 cm) from the centre
            var dev = new Electrical.Device { Id = "L4", X = 0, Y = 0, Radius = 0.6, Circuit = "1" };
            var w = new Electrical.Wire { Id = "w", StartDevice = "L4", StartConnected = true, Circuit = "1", Points = new List<double[]> { new[] { 2.0, 0 }, new[] { 5.0, 1 }, new[] { 10.0, 0 } } };
            var audit = Electrical.WireAudit(new[] { w }, new[] { dev }, 0.02);
            Assert.Contains(((List<object>)audit["issues"]).Cast<Dictionary<string, object>>(), i => (string)i["issue"] == "end_detached_from_symbol");
            var fit = Electrical.WireFit(new[] { w }, new[] { dev }, 0.02);
            var pts = (List<object>)((Dictionary<string, object>)((List<object>)fit["edits"])[0])["points"];
            var p0 = ((List<object>)pts[0]).Select(Convert.ToDouble).ToArray();
            Assert.Equal(0.6, Math.Sqrt(p0[0] * p0[0] + p0[1] * p0[1]), 3);
            Assert.Equal(3, pts.Count); // topology kept: same vertex count
        }

        [Fact]
        public void PanelAudit_FindsMisnumberedDuplicatesZeroVaAndBalance()
        {
            var p = new Electrical.Panel { Name = "TP", Slots = 12, Phases = 3, Voltage = 208 };
            var cs = new List<Electrical.Circuit>
            {
                new Electrical.Circuit { Id = "c15", Name = "TP-15", Panel = "TP", Slot = 1, LoadVa = 1000, Voltage = 120, Loads = { "x" } },
                new Electrical.Circuit { Id = "c3", Name = "TP-03", Panel = "TP", Slot = 3, LoadVa = 0, Voltage = 120 },
                new Electrical.Circuit { Id = "c3b", Name = "TP-03", Panel = "TP", Slot = 3, LoadVa = 200, Voltage = 120, Loads = { "y" } },
            };
            var r = Electrical.PanelAudit(p, cs);
            var kinds = ((Dictionary<string, object>)r["by_issue"]).Keys.ToList();
            Assert.Contains("number_position_mismatch", kinds);
            Assert.Contains("slot_duplicated", kinds);
            Assert.Contains("provisional_zero_va", kinds);
            Assert.Contains("duplicate_circuit_name", kinds);
            Assert.True((long)r["free_count"] > 0);
        }

        [Fact]
        public void BalanceProposal_ReducesImbalance()
        {
            var p = new Electrical.Panel { Name = "P", Slots = 12, Phases = 3, Voltage = 208 };
            var cs = new List<Electrical.Circuit> { new Electrical.Circuit { Id = "a", Name = "1", Panel = "P", Slot = 1, LoadVa = 1000 }, new Electrical.Circuit { Id = "b", Name = "2", Panel = "P", Slot = 2, LoadVa = 1000 }, new Electrical.Circuit { Id = "c", Name = "7", Panel = "P", Slot = 7, LoadVa = 1000 } };
            var r = Electrical.BalanceProposal(p, cs);
            Assert.True((double)r["imbalance_after_pct"] < (double)r["imbalance_before_pct"]);
        }

        [Fact]
        public void SwitchAudit_SeparatesNativeParameterGraphicPending()
        {
            var sw = new List<IDictionary<string, object>> { new Dictionary<string, object> { ["id"] = "s1", ["mark"] = "A" } };
            var fx = new List<IDictionary<string, object>>
            {
                new Dictionary<string, object> { ["id"] = "1", ["native_switch"] = "s1" },
                new Dictionary<string, object> { ["id"] = "2", ["switch_param"] = "A" },
                new Dictionary<string, object> { ["id"] = "3", ["graphic_group"] = "A" },
                new Dictionary<string, object> { ["id"] = "4" },
            };
            var r = Electrical.SwitchAudit(fx, sw);
            var rel = (Dictionary<string, object>)r["relations"];
            Assert.Equal(1L, rel["native"]); Assert.Equal(1L, rel["parameter"]); Assert.Equal(1L, rel["graphic"]); Assert.Equal(1L, rel["pending"]);
        }

        [Fact]
        public void HomeRun_PointsTowardThePanel()
        {
            var r = Electrical.HomeRun(new Electrical.Device { Id = "d", X = 0, Y = 0, Radius = 0.5 }, 10, 0, 50, 3);
            Assert.Equal(0.0, (double)r["direction_deg"], 3);
            Assert.Equal(3, ((List<object>)r["ticks"]).Count);
        }
    }

    public class VoltaCadTests
    {
        private static CadVolta.Block B(string h, string name, double x, double y, string eff = null, List<double[]> segs = null) =>
            new CadVolta.Block { Handle = h, Name = name, EffectiveName = eff ?? name, X = x, Y = y, Segments = segs ?? new List<double[]>(), Signature = CadVolta.GeometricSignature(segs) };

        [Fact]
        public void Inventory_ResolvesAnonymousBlocks_BySignature()
        {
            var cross = new List<double[]> { new double[] { 0, 0, 1, 0 }, new double[] { 0, 0, 0, 1 } };
            var rotated = new List<double[]> { new double[] { 0, 0, 0, 2 }, new double[] { 0, 0, -2, 0 } };
            var r = CadVolta.Inventory(new List<CadVolta.Block> { B("1", "Receptacle", 0, 0, null, cross), B("2", "*U290", 5, 5, "*U290", rotated) });
            Assert.Equal(1L, r["anonymous_resolved"]);
        }

        [Fact]
        public void Align_RecoversRotationTranslationAndReflection()
        {
            var cad = new List<double[]> { new double[] { 0, 0 }, new double[] { 10, 0 }, new double[] { 0, 5 }, new double[] { 3, 7 } };
            var t = new CadVolta.Transform2 { Scale = 1.0 / 12, Rotation = 0.3, Tx = 4, Ty = -2, Reflect = true };
            var rv = cad.Select(p => t.Apply(p[0], p[1])).ToList();
            var (got, rep) = CadVolta.Align(cad, rv, null);
            Assert.True(got.Reflect);
            Assert.Equal(1.0 / 12, got.Scale, 6);
            Assert.Equal("high", rep["confidence"]);
        }

        [Fact]
        public void ElectricalGraph_BuildsCircuitsFromArcs_AndFlagsHomeRun()
        {
            var blocks = new List<CadVolta.Block> { B("L1", "LUM", 0, 0), B("L2", "LUM", 10, 0), B("L3", "LUM", 20, 0), B("L9", "LUM", 0, 50) };
            var prims = new List<CadVolta.Prim>
            {
                new CadVolta.Prim { Handle = "a1", Type = "arc", Points = new List<double[]> { new double[] { 0.5, 0 }, new double[] { 9.5, 0 } } },
                new CadVolta.Prim { Handle = "a2", Type = "arc", Points = new List<double[]> { new double[] { 10.5, 0 }, new double[] { 19.5, 0 } } },
                new CadVolta.Prim { Handle = "hr", Type = "line", Points = new List<double[]> { new double[] { 20.5, 0 }, new double[] { 30, 0 } } },
            };
            var labels = new List<CadVolta.Label> { new CadVolta.Label { Text = "TP-01", X = 31, Y = 0.5 } };
            var r = CadVolta.ElectricalGraph(prims, blocks, labels, 0.2, b => 0.6);
            Assert.Equal(1L, r["circuit_count"]);
            Assert.Equal(1L, r["home_runs"]);
            var c = (Dictionary<string, object>)((List<object>)r["circuits"])[0];
            Assert.Equal("TP-01", c["circuit"]);
            Assert.Equal(3L, c["device_count"]);
            Assert.Contains("L9", ((List<object>)r["unconnected_blocks"]).Cast<string>());
        }

        [Fact]
        public void CompareRevision_TracksMovesAndRecoversChangedHandles()
        {
            var seg = new List<double[]> { new double[] { 0, 0, 1, 0 }, new double[] { 1, 0, 1, 1 } };
            var prev = new List<CadVolta.Block> { B("A", "LUM", 0, 0, null, seg), B("B", "LUM", 10, 0, null, seg), B("C", "REC", 20, 0) };
            var cur = new List<CadVolta.Block> { B("A", "LUM", 0, 2, null, seg), B("Z", "LUM", 10.05, 0, null, seg), B("D", "SW", 30, 0) };
            var r = CadVolta.CompareRevision(prev, cur, new Dictionary<string, string> { ["A"] = "uid-a", ["B"] = "uid-b" }, 0.01, 0.5);
            Assert.Single((List<object>)r["handles_recovered_by_signature"]);
            Assert.Equal(2, ((List<object>)r["moved"]).Count);
            Assert.Single((List<object>)r["added"]);
            Assert.Single((List<object>)r["removed"]);
            Assert.Contains("uid-b", ((List<object>)r["revit_affected"]).Cast<string>());
        }

        [Fact]
        public void TableFromVectors_RebuildsCells()
        {
            var lines = new List<double[]> { new double[] { 0, 0, 4, 0 }, new double[] { 0, 1, 4, 1 }, new double[] { 0, 2, 4, 2 }, new double[] { 0, 0, 0, 2 }, new double[] { 2, 0, 2, 2 }, new double[] { 4, 0, 4, 2 } };
            var texts = new List<CadVolta.TextRun> { new CadVolta.TextRun { Text = "A", X = 0.5, Y = 1.5 }, new CadVolta.TextRun { Text = "B", X = 2.5, Y = 0.5 } };
            var r = CadVolta.TableFromVectors(lines, texts, 0.01);
            Assert.Equal(2L, r["rows"]); Assert.Equal(2L, r["columns"]);
            var cells = (List<object>)r["cells"];
            Assert.Equal("A", ((List<object>)cells[0])[0]);
            Assert.Equal("B", ((List<object>)cells[1])[1]);
        }
    }

    public class VoltaFamilyDocsTests
    {
        [Fact]
        public void FamilySpec_ConvertsUnits_AndRequiresDims()
        {
            var lines = new List<(string, IDictionary<string, object>)>
            {
                ("family.create", new Dictionary<string, object> { ["category"] = "LightingFixtures", ["hosting"] = "face", ["name"] = "Prevista LED" }),
                ("family.geometry", new Dictionary<string, object> { ["shape"] = "tube", ["diameter"] = "50.8mm", ["depth"] = "50mm" }),
                ("family.connector", new Dictionary<string, object> { ["domain"] = "Electrical", ["system"] = "PowerBalanced", ["voltage_parameter"] = "Tensión", ["load_parameter"] = "Carga" }),
            };
            var (spec, errs) = FamilyVolta.BuildSpec(lines);
            Assert.Empty(errs);
            var g = (Dictionary<string, object>)((List<object>)spec["geometry"])[0];
            Assert.Equal(50.8 / 304.8, (double)g["diameter_ft"], 9);
            var (_, errs2) = FamilyVolta.BuildSpec(new List<(string, IDictionary<string, object>)> { ("family.create", new Dictionary<string, object> { ["name"] = "x" }), ("family.geometry", new Dictionary<string, object> { ["shape"] = "box" }) });
            Assert.NotEmpty(errs2);
        }

        [Fact]
        public void PartAtom_IsParsed()
        {
            var xml = "garbage<entry xmlns=\"http://www.w3.org/2005/Atom\" xmlns:A=\"urn:schemas-autodesk-com:partatom\"><title>Prevista</title><category><term>Lighting Fixtures</term></category><A:family type=\"user\"><A:part type=\"user\"><title>40W</title><Manufacturer>ACME</Manufacturer><Width>0.5</Width></A:part></A:family></entry>trailer";
            var d = FamilyVolta.ParsePartAtom(System.Text.Encoding.UTF8.GetBytes(xml));
            Assert.Equal("Lighting Fixtures", d["category"]);
            Assert.Equal("ACME", d["manufacturer"]);
            Assert.Contains("40W", ((List<object>)d["types"]).Cast<string>());
        }

        [Fact]
        public void Units_ParseCommonForms()
        {
            Assert.Equal(1.0, LengthUnits.ToFeet("12in"), 9);
            Assert.Equal(3.5, LengthUnits.ToFeet("3'-6\""), 9);
            Assert.Equal(1.1 / 0.3048, LengthUnits.ToFeet("1.10m"), 9);
        }

        [Fact]
        public void Representation_FindsOffsetsInWallAndMissingFine()
        {
            var s = new List<FamilyVolta.Sample>
            {
                new FamilyVolta.Sample { Scale = 50, Detail = "fine", Symbol = new Box2(0, 0, 0.2, 0.2), Solid = null, ViewKind = "plan" },
                new FamilyVolta.Sample { Scale = 50, Detail = "coarse", Symbol = new Box2(0, 0, 0.2, 0.2), Solid = new Box2(1, 1, 1.2, 1.2), HostFaceOffset = -0.1, ViewKind = "plan" },
            };
            var r = FamilyVolta.ValidateRepresentation(s, null);
            var by = (Dictionary<string, object>)r["by_issue"];
            Assert.True(by.ContainsKey("geometry_missing")); Assert.True(by.ContainsKey("symbol_solid_offset")); Assert.True(by.ContainsKey("inside_wall"));
        }

        [Fact]
        public void Transfer_Preview_ProtectsTargetEdits_AndOrdersDependencies()
        {
            var src = new List<Transfer.Item>
            {
                new Transfer.Item { Key = "f", Kind = "family", Family = "Rec" },
                new Transfer.Item { Key = "r1", UniqueId = "u1", Category = "EF", Family = "Rec", Type = "GFCI", Hash = "h2", Circuit = "TP-1", Depends = { "f" } },
                new Transfer.Item { Key = "r2", Category = "EF", Family = "New", Type = "X", X = 50, Y = 50 },
                new Transfer.Item { Key = "s", Kind = "sheet", Depends = { "r1" } },
            };
            var tgt = new List<Transfer.Item> { new Transfer.Item { Key = "t1", UniqueId = "u1", Category = "EF", Family = "Rec", Type = "GFCI", Hash = "h3", BaselineHash = "h1" } };
            var r = Transfer.Preview(src, tgt, null);
            Assert.Equal(1L, r["conflicts"]);
            Assert.Equal(1L, r["new_families"]);
            var order = ((List<object>)r["order"]).Cast<string>().ToList();
            Assert.True(order.IndexOf("f") < order.IndexOf("r1") && order.IndexOf("r1") < order.IndexOf("s"));
        }

        [Fact]
        public void SheetLayout_PlacesInsideUsableArea_AndAvoidsTitleBlock()
        {
            var sheet = new Box2(0, 0, 1067, 762);
            var tb = new Box2(900, 0, 1067, 762);
            var r = SheetDocs.Layout(sheet, 15, new[] { tb }, new List<SheetDocs.Vp> { new SheetDocs.Vp { Id = "a", W = 500, H = 400, Scale = 50 }, new SheetDocs.Vp { Id = "b", W = 300, H = 300, Scale = 25 }, new SheetDocs.Vp { Id = "huge", W = 5000, H = 5000, Scale = 50 } });
            var pl = ((List<object>)r["placements"]).Cast<Dictionary<string, object>>().ToList();
            Assert.Equal(2, pl.Count);
            foreach (var p in pl) { var b = Box2.FromObject(p["box_mm"]); Assert.False(b.Intersects(tb)); }
            Assert.Single((List<object>)r["unplaced"]);
        }

        [Fact]
        public void Dimensions_ContinuousChain_MovesCollidingTextToSecondRow()
        {
            var r = SheetDocs.DimensionChains(new List<(string, double)> { ("a", 1.0), ("b", 1.1), ("c", 1.2) }, new List<(string, double)> { ("wall", 0.0) }, "continuous", 50);
            Assert.True((long)r["rows"] >= 2);
        }

        [Fact]
        public void HostSections_GroupByHostAndFace()
        {
            var items = new List<SheetDocs.Hosted>
            {
                new SheetDocs.Hosted { Id = "1", Host = "W1", At = new[] { 0.0, 0, 1 }, Normal = new[] { 0.0, -1, 0 } },
                new SheetDocs.Hosted { Id = "2", Host = "W1", At = new[] { 4.0, 0, 1 }, Normal = new[] { 0.0, -1, 0 } },
                new SheetDocs.Hosted { Id = "3", Host = "W1", At = new[] { 2.0, 0.5, 1 }, Normal = new[] { 0.0, 1, 0 } },
            };
            var r = SheetDocs.HostSections(items);
            Assert.Equal(2, r.Count);
            Assert.Equal(2L, r.First(x => (long)x["count"] == 2)["count"]);
        }

        [Fact]
        public void Legend_OnlyUsedTypes_WithMissingData()
        {
            var inst = new List<IDictionary<string, object>>
            {
                new Dictionary<string, object> { ["family"] = "Lum", ["type"] = "40W", ["category"] = "LF", ["wattage"] = "40" },
                new Dictionary<string, object> { ["family"] = "Lum", ["type"] = "40W", ["category"] = "LF", ["wattage"] = "40" },
                new Dictionary<string, object> { ["family"] = "Lum", ["type"] = "50W", ["category"] = "LF" },
            };
            var r = SheetDocs.Legend(inst, new[] { "wattage" });
            Assert.Equal(2L, r["types"]);
            Assert.Single((List<object>)r["missing_data"]);
        }
    }

    public class VoltaRuntimeTests
    {
        [Fact]
        public void Cache_InvalidatesOnlyAffectedEntries_AndPropagatesTypes()
        {
            var c = new DocCache("d1");
            c.Put("lights", 1, elements: new long[] { 10, 11 }, typeOf: new Dictionary<long, long> { [10] = 500, [11] = 500 });
            c.Put("walls", 2, categories: new[] { "Walls" });
            var dropped = c.Invalidate(new long[] { 500 }, null, null, null, typesChanged: new long[] { 500 });
            Assert.Contains("lights", dropped);
            Assert.True(c.TryGet("walls", out _));
            var ch = c.ChangesSince(0);
            Assert.Contains(500L, ((List<object>)ch["modified"]).Cast<long>());
        }

        [Fact]
        public void Batch_SingleTransaction_RollsBackAll_ChunkKeepsCommittedUnits()
        {
            var spec = BatchSpec.From(new Dictionary<string, object> { ["transaction"] = "single", ["failure_mode"] = "rollback" });
            var r = BatchRunner.Run("create", spec, 5, (u, cont) => new BatchRunner.UnitResult { Committed = false, Failures = { (3, "boom") } });
            Assert.Equal(ExecState.RolledBack, r["state"]);
            var chunk = BatchSpec.From(new Dictionary<string, object> { ["transaction"] = "chunk:2", ["failure_mode"] = "continue" });
            var r2 = BatchRunner.Run("create", chunk, 5, (u, cont) => u.Contains(4) ? new BatchRunner.UnitResult { Committed = false, Failures = { (4, "x") } } : new BatchRunner.UnitResult { Committed = true, Applied = u.Count });
            Assert.Equal(ExecState.PartiallyCommitted, r2["state"]);
            Assert.Equal(4L, r2["applied"]);
        }

        [Fact]
        public void Receipt_RollbackOverridesClaimedApplied()
        {
            var r = VerifiedReceipt.Decide("applied", "rolled_back", false, new List<VerifiedReceipt.PostCondition> { new VerifiedReceipt.PostCondition { Id = "1", Holds = false } });
            Assert.Equal(ExecState.RolledBack, r["state"]);
            Assert.NotEmpty((List<object>)r["reasons"]);
            var ok = VerifiedReceipt.Decide("committed", "assimilated", true, new List<VerifiedReceipt.PostCondition> { new VerifiedReceipt.PostCondition { Id = "1", Holds = true } }, saved: true, synced: true);
            Assert.Equal(ExecState.Synchronized, ok["state"]);
        }

        [Fact]
        public void Dialogs_AreClassified_WithActions()
        {
            var d = DialogPolicy.Classify("Dialog_Revit_DuplicateTypes", "Duplicate Types", "The following types already exist:\nReceptáculo industrial grafito\n");
            Assert.Equal("DuplicateTypes", d.Reason);
            Assert.Contains("use_destination_types", d.Actions);
            Assert.Contains("Receptáculo industrial grafito", d.Conflicts);
            Assert.Equal("RevitBusy", DialogPolicy.Classify(null, null, null, busy: true).Reason);
        }

        [Fact]
        public void Checkpoints_CompareFindsAddedDeletedModified()
        {
            var dir = Path.Combine(Path.GetTempPath(), "bbcp" + Guid.NewGuid().ToString("N"));
            var s = new CheckpointStore(dir);
            s.Create("Antes_E03", "doc", new Dictionary<string, string> { ["1"] = "a", ["2"] = "b" }, 10, null, false);
            var cp = s.Load("doc", "Antes_E03");
            var r = CheckpointStore.Compare(cp, new Dictionary<string, string> { ["1"] = "a2", ["3"] = "c" });
            Assert.Single((List<object>)r["added_since"]); Assert.Single((List<object>)r["deleted_since"]); Assert.Single((List<object>)r["modified_since"]);
            Directory.Delete(dir, true);
        }

        [Fact]
        public void Recipes_DraftNeedsReview_AndVersionsAreImmutable()
        {
            var dir = Path.Combine(Path.GetTempPath(), "bbrc" + Guid.NewGuid().ToString("N"));
            var r = new VersionedRecipes(dir);
            r.Save("WireFit", "return 1;", "fit", "agent");
            Assert.NotNull(r.Resolve("WireFit", null, false).error);
            r.Review("WireFit", 1, "person", true);
            Assert.Null(r.Resolve("WireFit", null, false).error);
            var v2 = r.Save("WireFit", "return 2;", "fit", "agent");
            Assert.Equal(2L, v2["version"]);
            Assert.Equal("return 1;", r.Resolve("WireFit", null, false).code); // latest reviewed
            Directory.Delete(dir, true);
        }

        [Fact]
        public void NamedSelections_RejectOtherDocument_AndFlagStale()
        {
            var n = new NamedSelections();
            n.Put("$lighting", "d1", 3, new[] { "1", "2" });
            Assert.NotNull(n.Resolve("$lighting", "d2", 3).error);
            Assert.True(n.Resolve("$lighting", "d1", 5).stale);
            Assert.False(n.Resolve("$lighting", "d1", 3).stale);
        }

        [Fact]
        public void Standards_YamlRoundTrip_AuditAndCompare()
        {
            var yaml = "company: ACME\ndiscipline: Electrical\nversion: 1.0\ngraphics:\n  electrical: \"#20252A\"\n  dimensions: \"#FF0000\"\nannotations:\n  minimum_clearance_mm: 1.5\n  prevent_overlap: true\nfamilies:\n  coarse: symbolic\n  fine: physical\n  electrical_connector_required: true\nexport:\n  zoom: 100\n  color: true\nview_templates:\n  - E-PLAN\n";
            var p = Standards.ParseYaml(yaml);
            Assert.Empty(Standards.Validate(p));
            Assert.Equal(1.5, (double)((Dictionary<string, object>)p["annotations"])["minimum_clearance_mm"]);
            var again = Standards.ParseYaml(Standards.WriteYaml(p));
            Assert.Empty((List<object>)Standards.Compare(p, again)["changed"]);
            var snap = new Dictionary<string, object>
            {
                ["categories"] = new Dictionary<string, object> { ["Electrical Fixtures"] = new Dictionary<string, object> { ["rgb"] = new List<object> { 32L, 37L, 42L } }, ["Dimensions"] = new Dictionary<string, object> { ["rgb"] = new List<object> { 0L, 0L, 0L } } },
                ["export"] = new Dictionary<string, object> { ["zoom"] = 100L, ["color"] = false },
                ["view_templates"] = new List<object> { "OTHER" },
            };
            var a = Standards.Audit(p, snap);
            var by = (Dictionary<string, object>)a["by_issue"];
            Assert.True(by.ContainsKey("color_mismatch")); Assert.True(by.ContainsKey("export_setting")); Assert.True(by.ContainsKey("view_template_missing"));
            Assert.Equal(1L, by["color_mismatch"]);
        }

        [Fact]
        public void Geometry3D_FindsFloatingEmbeddedInvertedCeilingAndClash()
        {
            var els = new List<Geometry3D.El>
            {
                new Geometry3D.El { Id = "rec", Kind = "receptacle", Host = "w", Box = new Geometry3D.Box3(0, 0, 1, 0.3, 0.2, 1.3), HostFaceDistance = 0.2, Facing = new[] { 0.0, -1, 0 }, HostNormal = new[] { 0.0, 1, 0 } },
                new Geometry3D.El { Id = "emb", Kind = "receptacle", Host = "w", Box = new Geometry3D.Box3(0, 0.05, 1, 0.3, 0.1, 1.3), HostBox = new Geometry3D.Box3(-5, 0, 0, 5, 0.5, 10) },
                new Geometry3D.El { Id = "lum", Kind = "pendant", Category = "Lighting Fixtures", Box = new Geometry3D.Box3(5, 5, 8.5, 6, 6, 9.5), CeilingZ = 9, Upside = true, Connectors = { new[] { 20.0, 20, 20 } } },
            };
            var obst = new List<Geometry3D.El> { new Geometry3D.El { Id = "beam", Box = new Geometry3D.Box3(5.5, 0, 9.2, 6.5, 10, 10) } };
            var r = Geometry3D.Inspect(els, obst, null);
            var by = ((Dictionary<string, object>)r["by_issue"]).Keys.ToList();
            foreach (var k in new[] { "floating_off_host", "faces_wrong_side", "fully_embedded_in_host", "crosses_ceiling", "luminaire_inverted", "connector_outside_element", "clash" }) Assert.Contains(k, by);
        }
    }
}
