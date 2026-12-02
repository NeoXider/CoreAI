using CoreAI.Audit;
using Newtonsoft.Json;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.Audit
{
    public sealed class AuditEntryEditModeTests
    {
        [Test]
        public void ForToolCall_SetsCorrectFields()
        {
            AuditEntry entry = AuditEntry.ForToolCall(
                seq: 1,
                traceId: "trace-1",
                actor: "creator",
                model: "gpt-4",
                promptHash: "abc123",
                toolName: "world_command",
                args: "{\"action\":\"spawn\"}",
                policyDecision: "allowed",
                result: "ok",
                resultDetail: "{\"ok\":true}",
                durationMs: 45);

            Assert.AreEqual(expected: 1, actual: entry.Seq);
            Assert.AreEqual(expected: AuditEntryKind.ToolCall, actual: entry.Kind);
            Assert.AreEqual(expected: "trace-1", actual: entry.TraceId);
            Assert.AreEqual(expected: "creator", actual: entry.Actor);
            Assert.AreEqual(expected: "gpt-4", actual: entry.Model);
            Assert.AreEqual(expected: "abc123", actual: entry.PromptHash);
            Assert.AreEqual(expected: "world_command", actual: entry.ToolName);
            Assert.AreEqual(expected: "allowed", actual: entry.PolicyDecision);
            Assert.AreEqual(expected: "ok", actual: entry.Result);
            Assert.AreEqual(expected: 45, actual: entry.DurationMs);
        }

        [Test]
        public void ForWorldMutation_SetsCorrectFields()
        {
            AuditEntry entry = AuditEntry.ForWorldMutation(
                seq: 2,
                traceId: "trace-2",
                actor: "mod",
                commandTypeId: "spawn",
                jsonPayload: "{\"prefab\":\"cube\"}",
                sourceTag: "lua:world_command",
                success: true);

            Assert.AreEqual(expected: 2, actual: entry.Seq);
            Assert.AreEqual(expected: AuditEntryKind.WorldMutation, actual: entry.Kind);
            Assert.AreEqual(expected: "mod", actual: entry.Actor);
            Assert.AreEqual(expected: "spawn", actual: entry.ToolName);
            Assert.AreEqual(expected: "{\"prefab\":\"cube\"}", actual: entry.Args);
            Assert.AreEqual(expected: "allowed", actual: entry.PolicyDecision);
            Assert.AreEqual(expected: "ok", actual: entry.Result);
            Assert.AreEqual(expected: "lua:world_command", actual: entry.SourceTag);
        }

        [Test]
        public void ForWorldMutation_Failure_SetsError()
        {
            AuditEntry entry = AuditEntry.ForWorldMutation(
                seq: 3, traceId: "t", actor: "a",
                commandTypeId: "spawn", jsonPayload: "{}", sourceTag: "test", success: false);

            Assert.AreEqual(expected: "failed", actual: entry.PolicyDecision);
            Assert.AreEqual(expected: "error", actual: entry.Result);
        }

        [Test]
        public void ForLlmRequest_SetsCorrectKind()
        {
            AuditEntry entry = AuditEntry.ForLlmRequest(seq: 1, traceId: "t", actor: "creator", model: "gpt-4",
                promptHash: "hash", routingProfileId: "default", streaming: true);

            Assert.AreEqual(expected: AuditEntryKind.LlmRequest, actual: entry.Kind);
            Assert.AreEqual(expected: "creator", actual: entry.Actor);
            Assert.AreEqual(expected: "pending", actual: entry.Result);
        }

        [Test]
        public void ForLlmRequest_PreservesPromptHash()
        {
            AuditEntry entry = AuditEntry.ForLlmRequest(seq: 1, traceId: "t", actor: "creator", model: "gpt-4",
                promptHash: "prompt-hash-abc", routingProfileId: "default", streaming: true);

            Assert.AreEqual(expected: "prompt-hash-abc", actual: entry.PromptHash);
        }

        [Test]
        public void ForLlmResponse_SetsCorrectKind()
        {
            AuditEntry entry = AuditEntry.ForLlmResponse(seq: 1, traceId: "t", actor: "creator", model: "gpt-4",
                promptHash: "hash", success: true, error: "");

            Assert.AreEqual(expected: AuditEntryKind.LlmResponse, actual: entry.Kind);
            Assert.AreEqual(expected: "completed", actual: entry.PolicyDecision);
            Assert.AreEqual(expected: "ok", actual: entry.Result);
        }

        [Test]
        public void ForLlmResponse_Failure_SetsError()
        {
            AuditEntry entry = AuditEntry.ForLlmResponse(seq: 1, traceId: "t", actor: "creator", model: "gpt-4",
                promptHash: "hash", success: false, error: "timeout");

            Assert.AreEqual(expected: "failed", actual: entry.PolicyDecision);
            Assert.AreEqual(expected: "error", actual: entry.Result);
            Assert.AreEqual(expected: "timeout", actual: entry.ResultDetail);
        }

        [Test]
        public void Serialization_RoundTrip_KeepsFields()
        {
            AuditEntry original = AuditEntry.ForToolCall(
                seq: 42, traceId: "tr", actor: "a", model: "m", promptHash: "ph",
                toolName: "test", args: "{}", policyDecision: "allowed",
                result: "ok", resultDetail: "done", durationMs: 100);

            string json = JsonConvert.SerializeObject(value: original, settings: new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore
            });

            Assert.IsTrue(condition: json.Contains(value: "\"Seq\":42"));
            Assert.IsTrue(condition: json.Contains(value: "\"Kind\":"));
            Assert.IsTrue(condition: json.Contains(value: "\"TraceId\":\"tr\""));
            Assert.IsTrue(condition: json.Contains(value: "\"PolicyDecision\":\"allowed\""));
        }
    }
}
