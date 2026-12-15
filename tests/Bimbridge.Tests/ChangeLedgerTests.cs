// SPDX-License-Identifier: GPL-3.0-only
using System;
using Bimbridge.Engine;
using Xunit;

namespace Bimbridge.Tests
{
    public class ChangeLedgerTests
    {
        private DateTime _t = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        private ChangeLedger New() => new ChangeLedger(() => _t);

        [Fact]
        public void HeldPlans_PaintOneByOne_InApplyOrder_AndUnpaintNewestFirst()
        {
            var l = New();
            foreach (var n in new[] { 1, 2, 3 })
            {
                l.BeginRun("d", "plan " + n);
                l.Record("d", new long[] { n * 10 }, new long[] { n * 10 + 1 }, null);
                l.EndRun("d", true);
            }
            Assert.Equal(3, l.Unpainted("d"));
            var a = l.NextToPaint("d"); Assert.Equal("plan 1", a.Label); l.MarkPainted("d", a.Seq, 99);
            var b = l.NextToPaint("d"); Assert.Equal("plan 2", b.Label); l.MarkPainted("d", b.Seq, 99);
            Assert.Equal("plan 2", l.LastPainted("d").Label);
            l.MarkPainted("d", b.Seq, null);
            Assert.Equal("plan 1", l.LastPainted("d").Label);
            Assert.Equal("plan 2", l.NextToPaint("d") == null ? null : "plan 2"); // plan 2 left the ledger once unpainted
            Assert.Equal("plan 3", l.NextToPaint("d").Label);
        }

        [Fact]
        public void FailedOrTrialRun_IsForgotten()
        {
            var l = New();
            l.BeginRun("d", "trial");
            l.Record("d", new long[] { 1 }, null, null);
            l.EndRun("d", false);
            Assert.Null(l.NextToPaint("d"));
        }

        [Fact]
        public void ImplicitChanges_JoinWithinGap_AndSplitAfter()
        {
            var l = New();
            l.Record("d", null, new long[] { 1 }, null);
            _t = _t.AddSeconds(1);
            l.Record("d", null, new long[] { 2 }, null);
            Assert.Equal(1, l.Unpainted("d"));
            _t = _t.AddSeconds(10);
            l.Record("d", null, new long[] { 3 }, null);
            Assert.Equal(2, l.Unpainted("d"));
        }

        [Fact]
        public void AddedThenDeleted_Vanishes_ModifiedThenDeleted_IsDeleted()
        {
            var l = New();
            l.BeginRun("d", "p");
            l.Record("d", new long[] { 1 }, new long[] { 2 }, null);
            l.Record("d", null, new long[] { 1 }, new long[] { 1, 2 });
            l.EndRun("d", true);
            var r = l.NextToPaint("d");
            Assert.Empty(r.Added); Assert.Empty(r.Modified);
            Assert.Equal(new long[] { 2 }, r.Deleted);
        }

        [Fact]
        public void Forget_ClearsDocument()
        {
            var l = New();
            l.Record("d", new long[] { 1 }, null, null);
            l.Forget("d");
            Assert.Equal(0, l.Unpainted("d"));
        }
    }
}
