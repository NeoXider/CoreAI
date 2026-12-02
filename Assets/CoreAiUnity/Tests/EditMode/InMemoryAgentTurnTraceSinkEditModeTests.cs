using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class InMemoryAgentTurnTraceSinkEditModeTests
    {
        [Test]
        public void TryGetLatestTrace_ReturnsFalse_WhenNoTraceRecorded()
        {
            InMemoryAgentTurnTraceSink sink = new();

            bool found = sink.TryGetLatestTrace(roleId: "Teacher", trace: out AgentTurnTrace trace);

            Assert.IsFalse(condition: found);
            Assert.IsNull(anObject: trace);
        }

        [Test]
        public void TryGetLatestTrace_ReturnsMostRecentTracePerRole()
        {
            InMemoryAgentTurnTraceSink sink = new();
            sink.Record(trace: new AgentTurnTrace { RoleId = "Teacher", UserPayload = "first" });
            sink.Record(trace: new AgentTurnTrace { RoleId = "Coder", UserPayload = "coder turn" });
            sink.Record(trace: new AgentTurnTrace { RoleId = "Teacher", UserPayload = "second" });

            Assert.IsTrue(condition: sink.TryGetLatestTrace(roleId: "Teacher", trace: out AgentTurnTrace teacher));
            Assert.AreEqual(expected: "second", actual: teacher.UserPayload);

            Assert.IsTrue(condition: sink.TryGetLatestTrace(roleId: "Coder", trace: out AgentTurnTrace coder));
            Assert.AreEqual(expected: "coder turn", actual: coder.UserPayload);
        }

        [Test]
        public void Record_RetainsLatestPerRole_EvenAfterRingEviction()
        {
            // Capacity 1: the ring only holds the most recent trace, but the latest-per-role
            // map must still resolve the most recent trace for the queried role.
            InMemoryAgentTurnTraceSink sink = new(capacity: 1);
            sink.Record(trace: new AgentTurnTrace { RoleId = "Teacher", UserPayload = "old" });
            sink.Record(trace: new AgentTurnTrace { RoleId = "Teacher", UserPayload = "new" });

            Assert.IsTrue(condition: sink.TryGetLatestTrace(roleId: "Teacher", trace: out AgentTurnTrace trace));
            Assert.AreEqual(expected: "new", actual: trace.UserPayload);
            Assert.AreEqual(expected: 1, actual: sink.Snapshot().Length);
        }

        [Test]
        public void Record_CapturesStatusAndToolCalls_ForLiveTurnView()
        {
            InMemoryAgentTurnTraceSink sink = new();
            AgentTurnTrace recorded = new()
            {
                RoleId = "Teacher",
                Status = AgentTurnStatus.Failed,
                Error = "boom",
                AssistantResponse = "partial"
            };
            recorded.ToolCalls.Add(item: new AgentTurnToolCallTrace
            {
                Name = "memory",
                Success = false,
                DurationMs = 12.5,
                Source = "native",
                Detail = "tool failed"
            });
            sink.Record(trace: recorded);

            Assert.IsTrue(condition: sink.TryGetLatestTrace(roleId: "Teacher", trace: out AgentTurnTrace trace));
            Assert.AreEqual(expected: AgentTurnStatus.Failed, actual: trace.Status);
            Assert.AreEqual(expected: "boom", actual: trace.Error);
            Assert.AreEqual(expected: 1, actual: trace.ToolCalls.Count);
            Assert.AreEqual(expected: "memory", actual: trace.ToolCalls[index: 0].Name);
            Assert.IsFalse(condition: trace.ToolCalls[index: 0].Success);
        }

        [Test]
        public void TryGetLatestTrace_DoesNotMutateSink()
        {
            InMemoryAgentTurnTraceSink sink = new();
            sink.Record(trace: new AgentTurnTrace { RoleId = "Teacher", UserPayload = "only" });

            sink.TryGetLatestTrace(roleId: "Teacher", trace: out _);
            sink.TryGetLatestTrace(roleId: "Teacher", trace: out _);

            Assert.AreEqual(expected: 1, actual: sink.Snapshot().Length);
            Assert.IsTrue(condition: sink.TryGetLatestTrace(roleId: "Teacher", trace: out AgentTurnTrace trace));
            Assert.AreEqual(expected: "only", actual: trace.UserPayload);
        }
    }
}
