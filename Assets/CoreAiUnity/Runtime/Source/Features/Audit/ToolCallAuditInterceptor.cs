using System;
using CoreAI;
using CoreAI.Audit;
using CoreAI.Messaging;

namespace CoreAI.Features.Audit
{
    public sealed class ToolCallAuditInterceptor : IDisposable
    {
        private readonly IAuditLog _auditLog;
        private bool _disposed;

        public ToolCallAuditInterceptor(IAuditLog auditLog)
        {
            _auditLog = auditLog;
            CoreAi.OnToolCallCompleted += OnCompleted;
            CoreAi.OnToolCallFailed += OnFailed;
        }

        private void OnCompleted(LlmToolCallCompleted evt)
        {
            if (_disposed) return;

            _auditLog.Record(entry: AuditEntry.ForToolCall(
                seq: 0,
                traceId: evt.TraceId,
                actor: evt.ActorId,
                model: AuditContext.GetModel(traceId: evt.TraceId),
                promptHash: AuditContext.GetPromptHash(traceId: evt.TraceId),
                toolName: evt.ToolName,
                args: evt.ArgumentsJson,
                policyDecision: "allowed",
                result: "ok",
                resultDetail: evt.ResultJson,
                durationMs: evt.DurationMs,
                role: evt.RoleId));
        }

        private void OnFailed(LlmToolCallFailed evt)
        {
            if (_disposed) return;

            _auditLog.Record(entry: AuditEntry.ForToolCall(
                seq: 0,
                traceId: evt.TraceId,
                actor: evt.ActorId,
                model: AuditContext.GetModel(traceId: evt.TraceId),
                promptHash: AuditContext.GetPromptHash(traceId: evt.TraceId),
                toolName: evt.ToolName,
                args: evt.ArgumentsJson,
                policyDecision: "denied",
                result: "error",
                resultDetail: evt.Error,
                durationMs: evt.DurationMs,
                role: evt.RoleId));
        }

        public void Dispose()
        {
            _disposed = true;
            CoreAi.OnToolCallCompleted -= OnCompleted;
            CoreAi.OnToolCallFailed -= OnFailed;
        }
    }
}
