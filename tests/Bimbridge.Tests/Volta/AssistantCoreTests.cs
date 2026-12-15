// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using Bimbridge.Assistant;
using Xunit;

namespace Bimbridge.Tests.Volta
{
    public class AssistantCoreTests
    {
        [Fact]
        public void FlowSlashCommandExpandsToPrompt()
        {
            var (text, flow) = Flows.Expand("/panel LP-1");
            Assert.NotNull(flow);
            Assert.Contains("LP-1", text);
            Assert.NotEqual("/panel LP-1", text);
            var (plain, none) = Flows.Expand("hello");
            Assert.Null(none);
            Assert.Equal("hello", plain);
        }

        [Fact]
        public void TaskAbsorbsStepsAndFindings()
        {
            var t = new AgentTask { Title = "audit" };
            Assert.True(t.Absorb("[step] Read index\n[step done] Read index\n[step] Check sheets\n[finding] E-101 | L2 RCP | 12,13 | untagged fixtures | tag them | high"));
            Assert.Equal(2, t.Steps.Count);
            Assert.Equal("done", t.Steps[0]["status"]);
            Assert.Single(t.Findings);
            Assert.Equal("high", t.Findings[0]["severity"]);
            Assert.Equal("12,13", t.Findings[0]["ids"]);
            var back = AgentTask.From(t.ToDict());
            Assert.Equal(2, back.Steps.Count);
            Assert.False(t.Absorb("just prose"));
        }

        [Fact]
        public void MemoryRulesPersistPerScope()
        {
            var dir = Path.Combine(Path.GetTempPath(), "bbmem" + Guid.NewGuid().ToString("N"));
            try
            {
                var m = new MemoryStore(dir);
                var r = m.Add("P1", "Lights on DIST workset");
                m.Add(null, "Use company title block", scope: "company");
                m.Add("P1", "AI idea", source: "assistant", enabled: false);
                Assert.Equal(3, m.All("P1").Count);
                Assert.Single(m.All("P2"));
                Assert.True(m.Update("P1", r.Id, false, null, false));
                Assert.False(m.All("P1").First(x => x.Id == r.Id).Enabled);
                Assert.True(m.Update("P1", r.Id, null, null, true));
                Assert.Equal(2, m.All("P1").Count);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
