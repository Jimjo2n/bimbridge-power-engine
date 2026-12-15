// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using Bimbridge.Engine.Receipts;
using Bimbridge.Protocol;
using Xunit;
using C = Bimbridge.Engine.Receipts.DocumentReceipt.DocChange;

namespace Bimbridge.Tests
{
    public class DocumentReceiptTests
    {
        private static List<object> Docs(Dictionary<string, object> r) => (List<object>)r["per_document"];

        [Fact]
        public void FullRollbackIsSaidExplicitly()
        {
            var r = DocumentReceipt.Build(Status.RolledBack, "d1", "ELEC", new C[0]);
            Assert.Equal("complete", r["rolled_back"]);
            Assert.Equal("yes", r["retry_safe"]);
            Assert.Contains("0 changes persisted", (string)r["summary"]);
            Assert.Single(Docs(r)); // the target is listed even with zero changes
        }

        [Fact]
        public void FieldReportCase_ChangeInOtherDocumentZeroInTarget()
        {
            var r = DocumentReceipt.Build(Status.Partial, "elec", "ELEC", new[] { new C { Doc = "arch", Title = "ARCH", Elements = 3 } });
            Assert.Equal("partial", r["rolled_back"]);
            Assert.Equal("verify", r["retry_safe"]);
            Assert.Contains("ARCH", (string)r["why"]);
            Assert.Contains("not in the target", (string)r["why"]);
            var docs = Docs(r);
            Assert.Equal(2, docs.Count);
            Assert.False((bool)((Dictionary<string, object>)docs[0])["persisted"]);
            Assert.True((bool)((Dictionary<string, object>)docs[1])["persisted"]);
        }

        [Fact]
        public void PartialWithoutObservedChangesIsNeverCalledClean()
        {
            var r = DocumentReceipt.Build(Status.Partial, "d", "D", null);
            Assert.Equal("unknown", r["rolled_back"]);
            Assert.Equal("verify", r["retry_safe"]);
        }

        [Fact]
        public void AppliedIsNotRetrySafe()
        {
            var r = DocumentReceipt.Build(Status.Ok, "d", "D", new[] { new C { Doc = "d", Title = "D", Elements = 5 } });
            Assert.Equal("no", r["rolled_back"]);
            Assert.Equal("no", r["retry_safe"]);
        }
    }
}
