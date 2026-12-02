using System.Collections.Generic;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>Regression tests for actor-specific orchestration metrics and bounded retention.</summary>
    public sealed class InMemoryAiOrchestrationMetricsEditModeTests
    {
        [Test]
        public void TwoActorsWithSameRole_HaveDistinctRows_AndAggregateIntoRole()
        {
            InMemoryAiOrchestrationMetrics metrics = new(maxActors: 4, maxDenialReasonsPerActor: 4);

            metrics.RecordLlmCompletion(actorId: "actor-a", roleId: "builder", traceId: "trace-a", ok: true,
                wallMs: 10d);
            metrics.RecordLlmCompletion(actorId: "actor-b", roleId: "builder", traceId: "trace-b", ok: false,
                wallMs: 30d);

            Dictionary<string, InMemoryAiOrchestrationMetrics.ActorMetrics> actors =
                metrics.GetAllActorMetrics();
            InMemoryAiOrchestrationMetrics.RoleMetrics role = metrics.GetRoleMetrics(roleId: "builder");

            Assert.AreEqual(expected: 2, actual: actors.Count);
            Assert.AreEqual(expected: 1, actual: actors[key: "actor-a"].Completions);
            Assert.AreEqual(expected: 1, actual: actors[key: "actor-b"].Completions);
            Assert.AreEqual(expected: "builder", actual: actors[key: "actor-a"].RoleId);
            Assert.AreEqual(expected: 2, actual: role.Completions);
            Assert.AreEqual(expected: 1, actual: role.Successes);
            Assert.AreEqual(expected: 1, actual: role.Failures);
            Assert.AreEqual(expected: 20d, actual: role.AverageLatencyMs);
        }

        [Test]
        public void Denial_RetainsRecoverableReasonForActorAndRole()
        {
            InMemoryAiOrchestrationMetrics metrics = new(maxActors: 4, maxDenialReasonsPerActor: 4);

            metrics.RecordDenial(actorId: "actor-a", roleId: "builder", traceId: "trace-a", reason: "quota exhausted");

            InMemoryAiOrchestrationMetrics.ActorMetrics actor = metrics.GetActorMetrics(actorId: "actor-a");
            InMemoryAiOrchestrationMetrics.RoleMetrics role = metrics.GetRoleMetrics(roleId: "builder");
            Assert.AreEqual(expected: 1, actual: metrics.TotalDenials);
            Assert.AreEqual(expected: 1, actual: actor.Denials);
            Assert.AreEqual(expected: "quota exhausted", actual: actor.LastDenialReason);
            Assert.AreEqual(expected: "trace-a", actual: actor.RecentDenials[index: 0].TraceId);
            Assert.AreEqual(expected: "quota exhausted", actual: actor.RecentDenials[index: 0].Reason);
            Assert.AreEqual(expected: 1, actual: role.Denials);
            Assert.AreEqual(expected: "quota exhausted", actual: role.LastDenialReason);
        }

        [Test]
        public void Retention_DoesNotExceedConfiguredActorOrPerActorDenialLimits()
        {
            InMemoryAiOrchestrationMetrics metrics = new(maxActors: 2, maxDenialReasonsPerActor: 2);
            metrics.RecordDenial(actorId: "actor-a", roleId: "builder", traceId: "trace-1", reason: "reason-1");
            metrics.RecordDenial(actorId: "actor-a", roleId: "builder", traceId: "trace-2", reason: "reason-2");
            metrics.RecordDenial(actorId: "actor-a", roleId: "builder", traceId: "trace-3", reason: "reason-3");

            InMemoryAiOrchestrationMetrics.ActorMetrics actor = metrics.GetActorMetrics(actorId: "actor-a");
            Assert.AreEqual(expected: 2, actual: actor.RecentDenials.Count);
            Assert.AreEqual(expected: "reason-2", actual: actor.RecentDenials[index: 0].Reason);
            Assert.AreEqual(expected: "reason-3", actual: actor.RecentDenials[index: 1].Reason);

            metrics.RecordLlmCompletion(actorId: "actor-b", roleId: "builder", traceId: "trace-b", ok: true,
                wallMs: 1d);
            metrics.RecordLlmCompletion(actorId: "actor-c", roleId: "builder", traceId: "trace-c", ok: true,
                wallMs: 1d);

            Dictionary<string, InMemoryAiOrchestrationMetrics.ActorMetrics> actors =
                metrics.GetAllActorMetrics();
            Assert.AreEqual(expected: 2, actual: actors.Count);
            Assert.IsFalse(condition: actors.ContainsKey(key: "actor-a"));
            Assert.IsTrue(condition: actors.ContainsKey(key: "actor-b"));
            Assert.IsTrue(condition: actors.ContainsKey(key: "actor-c"));
        }
    }
}
