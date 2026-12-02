using System;
using System.Collections.Generic;
using CoreAI.Authority;
using CoreAI.Logging;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// One <see cref="OrchestratorSession"/> per conversation, the singleton a host registers in its container.
    /// Two conversations never share a plan, a queue, a scope or a budget, even when they talk to the same role.
    /// A host removes a session when its chat closes; nothing is evicted behind its back.
    /// </summary>
    public sealed class OrchestratorSessionRegistry : IDisposable
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, OrchestratorSession> _sessions = new(comparer: StringComparer.Ordinal);
        private readonly OrchestratorModeOptions _options;
        private readonly ISubAgentRegistry _subAgents;
        private readonly IAiTaskResultService _subAgentRunner;
        private readonly ILlmAsyncMarshaler _asyncMarshaler;
        private readonly ILog _log;
        private readonly ILeadInstructionsProvider _leadInstructions;
        private readonly IOrchestrationClock _clock;
        private readonly SubAgentWorldHistoryRoutes _worldHistoryRoutes;
        private ISubAgentWorldHistory _worldHistory;
        private IReadOnlyList<OrchestratorSession> _sessionSnapshot;
        private bool _disposed;

        /// <summary>Creates the registry; see <see cref="OrchestratorSession"/> for the meaning of each dependency.</summary>
        public OrchestratorSessionRegistry(
            OrchestratorModeOptions options,
            ISubAgentRegistry subAgents,
            IAiTaskResultService subAgentRunner,
            ILlmAsyncMarshaler asyncMarshaler = null,
            ILog log = null,
            ILeadInstructionsProvider leadInstructions = null,
            IOrchestrationClock clock = null)
            : this(options: options, subAgents: subAgents, subAgentRunner: subAgentRunner,
                worldHistory: null, asyncMarshaler: asyncMarshaler, log: log, leadInstructions: leadInstructions, clock: clock)
        {
        }

        /// <summary>Creates an orchestrator with an optional world history provider.</summary>
        public OrchestratorSessionRegistry(
            ISubAgentWorldHistory worldHistory,
            OrchestratorModeOptions options,
            ISubAgentRegistry subAgents,
            IAiTaskResultService subAgentRunner,
            ILlmAsyncMarshaler asyncMarshaler = null,
            ILog log = null,
            ILeadInstructionsProvider leadInstructions = null,
            IOrchestrationClock clock = null,
            SubAgentWorldHistoryRoutes worldHistoryRoutes = null)
        {
            _options = options ?? throw new ArgumentNullException(paramName: nameof(options));
            _clock = clock;
            _subAgents = subAgents ?? throw new ArgumentNullException(paramName: nameof(subAgents));
            _subAgentRunner = subAgentRunner ?? throw new ArgumentNullException(paramName: nameof(subAgentRunner));
            _asyncMarshaler = asyncMarshaler;
            _log = log;
            _leadInstructions = leadInstructions;
            _worldHistory = worldHistory;
            _worldHistoryRoutes = worldHistoryRoutes;
        }

        /// <summary>Mode options shared by every session.</summary>
        public OrchestratorModeOptions Options => _options;

        /// <summary>Optional hand-off provider for a host without scoped world routes.</summary>
        public ISubAgentWorldHistory WorldHistory
        {
            get
            {
                lock (_lock)
                {
                    return _worldHistory;
                }
            }
            set
            {
                lock (_lock)
                {
                    _worldHistory = value;
                    foreach (OrchestratorSession session in _sessions.Values) session.WorldHistory = value;
                }
            }
        }

        /// <summary>
        /// The key a conversation is filed under: its own id when it has one, otherwise the actor's connection
        /// session plus the lead role, otherwise the lead role alone. The same fallback chain the conversation
        /// identity plan uses for history keys, so the two agree once conversation ids exist.
        /// </summary>
        public static string ResolveConversationKey(string conversationId, ActorContext? actor, string leadRoleId)
        {
            if (!string.IsNullOrWhiteSpace(value: conversationId)) return conversationId.Trim();

            string role = string.IsNullOrWhiteSpace(value: leadRoleId)
                ? BuiltInAgentRoleIds.Agent
                : leadRoleId.Trim();
            if (actor.HasValue && !string.IsNullOrEmpty(value: actor.Value.ActorId))
                return ActorConversationNamespace(actor: actor.Value) + "/" + role;

            return role;
        }

        /// <summary>The namespace of implicit conversations for a connection.</summary>
        public static string ActorConversationNamespace(ActorContext actor)
        {
            return "actor:" + actor.ActorId + "/" + actor.SessionId;
        }

        /// <summary>The session of <paramref name="conversationKey"/>, created on first use.</summary>
        public OrchestratorSession GetOrCreate(string conversationKey)
        {
            if (string.IsNullOrWhiteSpace(value: conversationKey))
                throw new ArgumentException(message: "A conversation key is required.",
                    paramName: nameof(conversationKey));

            string key = conversationKey.Trim();
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(OrchestratorSessionRegistry));

                if (!_sessions.TryGetValue(key: key, value: out OrchestratorSession session))
                {
                    session = new OrchestratorSession(conversationId: key, options: _options, registry: _subAgents,
                        subAgentRunner: _subAgentRunner, asyncMarshaler: _asyncMarshaler,
                        log: _log, leadInstructions: _leadInstructions, clock: _clock, worldHistory: _worldHistory,
                        worldHistoryRoutes: _worldHistoryRoutes);
                    _sessions.Add(key: key, value: session);
                    _sessionSnapshot = null;
                }

                return session;
            }
        }

        /// <summary>The session of <paramref name="conversationKey"/> when it exists.</summary>
        public bool TryGet(string conversationKey, out OrchestratorSession session)
        {
            session = null;
            if (string.IsNullOrWhiteSpace(value: conversationKey)) return false;

            lock (_lock)
            {
                return _sessions.TryGetValue(key: conversationKey.Trim(), value: out session);
            }
        }

        /// <summary>Stops and removes the session of <paramref name="conversationKey"/>.</summary>
        public bool Remove(string conversationKey)
        {
            if (string.IsNullOrWhiteSpace(value: conversationKey)) return false;

            OrchestratorSession session;
            lock (_lock)
            {
                if (!_sessions.TryGetValue(key: conversationKey.Trim(), value: out session)) return false;

                _sessions.Remove(key: conversationKey.Trim());
                _sessionSnapshot = null;
            }

            session.Dispose();
            return true;
        }

        /// <summary>Every live session.</summary>
        public IReadOnlyList<OrchestratorSession> Sessions
        {
            get
            {
                lock (_lock)
                {
                    return _sessionSnapshot ??= new List<OrchestratorSession>(collection: _sessions.Values).AsReadOnly();
                }
            }
        }

        /// <summary>Stops and removes every session.</summary>
        public void Dispose()
        {
            List<OrchestratorSession> sessions;
            lock (_lock)
            {
                if (_disposed) return;

                _disposed = true;
                sessions = new List<OrchestratorSession>(collection: _sessions.Values);
                _sessions.Clear();
                _sessionSnapshot = null;
            }

            foreach (OrchestratorSession session in sessions) session.Dispose();
        }
    }
}
