using System;
using System.Collections.Generic;
using CoreAI.Audit;
using CoreAI.Messaging;
using MessagePipe;
using UnityEngine;

namespace CoreAI.Features.Audit
{
    public sealed class LlmAuditInterceptor : IDisposable
    {
        private readonly List<IDisposable> _subscriptions = new();
        private readonly IAuditLog _auditLog;

        public LlmAuditInterceptor(IAuditLog auditLog)
        {
            _auditLog = auditLog;

            if (!GlobalMessagePipe.IsInitialized)
            {
                Debug.LogWarning(
                    message:
                    "[LlmAuditInterceptor] MessagePipe is not initialized; LLM audit events will not be captured.");
                return;
            }

            _subscriptions.Add(
                item: GlobalMessagePipe.GetSubscriber<LlmBackendSelected>()
                    .Subscribe(evt => AuditContext.SetModel(traceId: evt.TraceId, model: evt.ClientType)));

            _subscriptions.Add(
                item: GlobalMessagePipe.GetSubscriber<LlmRequestStarted>()
                    .Subscribe(evt =>
                    {
                        _auditLog.Record(entry: AuditEntry.ForLlmRequest(
                            seq: 0,
                            traceId: evt.TraceId,
                            actor: evt.ActorId,
                            model: AuditContext.GetModel(traceId: evt.TraceId),
                            promptHash: AuditContext.GetPromptHash(traceId: evt.TraceId),
                            routingProfileId: evt.RoutingProfileId,
                            streaming: evt.Streaming,
                            role: evt.RoleId));
                    }));

            _subscriptions.Add(
                item: GlobalMessagePipe.GetSubscriber<LlmRequestCompleted>()
                    .Subscribe(evt =>
                    {
                        _auditLog.Record(entry: AuditEntry.ForLlmResponse(
                            seq: 0,
                            traceId: evt.TraceId,
                            actor: evt.ActorId,
                            model: AuditContext.GetModel(traceId: evt.TraceId),
                            promptHash: AuditContext.GetPromptHash(traceId: evt.TraceId),
                            success: evt.Success,
                            error: evt.Error,
                            role: evt.RoleId));

                        AuditContext.Cleanup(traceId: evt.TraceId);
                    }));
        }

        public void Dispose()
        {
            foreach (IDisposable sub in _subscriptions) sub.Dispose();

            _subscriptions.Clear();
        }
    }
}
