using System;
using System.Collections.Generic;
using CoreAI.Ai;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// <see cref="IAgentContextReportSource"/> over the requests the orchestrator builds: each turn's request is measured
    /// with <see cref="AgentContextReport.FromRequest"/> (system prompt, tail blocks, user message, every tool
    /// definition) and kept as the role's latest report, so <c>agent_session</c> and
    /// <see cref="AgentSessionSnapshot.ToJson"/> show what the agent's turn costs at its start, part by part.
    /// Set it on <see cref="AiOrchestrator.ContextReports"/>; nothing is measured without it. Thread-safe.
    /// </summary>
    public sealed class AgentContextReportRecorder : IAgentContextReportSource
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, AgentSessionContextReportSnapshot> _latest =
            new(comparer: StringComparer.Ordinal);
        private readonly PromptTokenCostMeter _meter;

        /// <summary>Creates the recorder over <paramref name="meter"/> (the shared cost meter by default).</summary>
        public AgentContextReportRecorder(PromptTokenCostMeter meter = null)
        {
            _meter = meter ?? new PromptTokenCostMeter();
        }

        /// <summary>Measures <paramref name="request"/> and keeps it as the latest report of its role.</summary>
        public void Record(LlmCompletionRequest request)
        {
            if (request == null) return;

            AgentContextReport report = AgentContextReport.FromRequest(request: request, meter: _meter);
            List<(string Name, int Characters, int Tokens)> parts = new(capacity: report.Parts.Count);
            foreach (AgentContextPart part in report.Parts)
                parts.Add(item: (part.Name, part.Characters, part.Tokens));

            string roleId = string.IsNullOrWhiteSpace(value: request.AgentRoleId)
                ? BuiltInAgentRoleIds.Agent
                : request.AgentRoleId.Trim();
            AgentSessionContextReportSnapshot snapshot = AgentSessionContextReportSnapshot.From(parts: parts,
                source: "PromptTokenCostMeter, the latest turn's request (" + (_meter.IsExact ? "BPE" : "estimate") +
                        ")");
            lock (_gate)
            {
                _latest[key: roleId] = snapshot;
            }
        }

        /// <inheritdoc />
        public bool TryGetReport(string roleId, out AgentSessionContextReportSnapshot report)
        {
            lock (_gate)
            {
                return _latest.TryGetValue(key: (roleId ?? "").Trim(), value: out report);
            }
        }
    }
}
