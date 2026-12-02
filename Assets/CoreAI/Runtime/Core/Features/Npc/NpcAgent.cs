using System;
using System.Threading;

namespace CoreAI.Ai.Npc
{
    /// <summary>
    /// One NPC held by an <see cref="INpcDirector"/>: its persona, rules and budget (copied when it was added),
    /// its memory key and origin, and its conversation state. The director owns the turn machinery; this type
    /// is the read-only view a game, a quest rule or a script inspects.
    /// </summary>
    public sealed class NpcAgent
    {
        private NpcAgentDefinition _configuration;
        private System.Collections.Generic.IReadOnlyList<string> _names;
        private int _fallbackRotation;

        internal NpcAgent(NpcAgentDefinition definition, string defaultSourceTag)
        {
            if (definition?.Persona == null)
                throw new ArgumentNullException(paramName: nameof(definition), message: "An NPC needs a persona.");

            Id = (definition.Persona.Id ?? "").Trim();
            if (Id.Length == 0)
                throw new ArgumentException(message: "An NPC persona needs a non-empty Id.",
                    paramName: nameof(definition));

            OriginTag = (definition.OriginTag ?? "").Trim();
            SourceTag = string.IsNullOrWhiteSpace(value: definition.SourceTag)
                ? defaultSourceTag ?? ""
                : definition.SourceTag.Trim();
            Configure(definition: definition);
        }

        /// <summary>Stable id (the persona id).</summary>
        public string Id { get; }

        /// <summary>Display name.</summary>
        public string Name => Persona.EffectiveName;

        /// <summary>A private copy of the persona the NPC was added with.</summary>
        public NpcPersona Persona => _configuration.Persona;

        /// <summary>A private copy of its addressing rules.</summary>
        public NpcAddressingRules Addressing => _configuration.Addressing;

        /// <summary>A private copy of its budget.</summary>
        public NpcBudget Budget => _configuration.Budget;

        /// <summary>Key of its memory partition; the memory topic is <c>npc:&lt;MemoryKey&gt;</c>.</summary>
        public string MemoryKey => _configuration.MemoryKey;

        /// <summary>Origin tag (<c>ai:&lt;modId&gt;</c> for an agent a mod created); empty for a host NPC.</summary>
        public string OriginTag { get; }

        /// <summary><c>AiTaskRequest.SourceTag</c> of its turns.</summary>
        public string SourceTag { get; }

        /// <summary>The names it answers to in chat.</summary>
        public System.Collections.Generic.IReadOnlyList<string> Names => _names;

        internal Func<AiTaskRequest, NpcHeardLine, AiTaskRequest> PrepareRequest => _configuration.PrepareRequest;

        internal NpcAgentDefinition CaptureTurnConfiguration() => PrepareRequest == null ? null : _configuration;

        internal NpcAgent WithTurnConfiguration(NpcAgentDefinition configuration)
        {
            if (configuration == null || ReferenceEquals(objA: _configuration, objB: configuration)) return this;

            NpcAgent snapshot = (NpcAgent)MemberwiseClone();
            snapshot._configuration = configuration;
            snapshot._names = configuration.Persona.NamesToAnswer();
            return snapshot;
        }

        internal void Configure(NpcAgentDefinition definition)
        {
            NpcPersona persona = definition.Persona.Clone();
            persona.Id = Id;
            _configuration = new NpcAgentDefinition
            {
                Persona = persona,
                Addressing = (definition.Addressing ?? new NpcAddressingRules()).Clone(),
                Budget = (definition.Budget ?? new NpcBudget()).Clone(),
                MemoryKey = string.IsNullOrWhiteSpace(value: definition.MemoryKey) ? Id : definition.MemoryKey.Trim(),
                PositionSource = definition.PositionSource,
                PrepareRequest = definition.PrepareRequest
            };
            _names = persona.NamesToAnswer();
        }

        /// <summary>True while one of its model turns is running.</summary>
        public bool IsSpeaking => ActiveRun != null;

        /// <summary>True while a heard line waits for its cooldown or for a free turn slot.</summary>
        public bool HasPendingLine => Pending != null;

        /// <summary>The speaker it last answered; empty before its first answer.</summary>
        public string ConversationPartnerId { get; internal set; } = "";

        /// <summary>When it last answered <see cref="ConversationPartnerId"/>, on the director's clock.</summary>
        public double ConversationAtSeconds { get; internal set; } = double.NegativeInfinity;

        /// <summary>True once the director removed it.</summary>
        public bool IsRemoved { get; internal set; }

        /// <summary>Where it stands now; null when it has no position source or the source failed.</summary>
        public NpcPosition? Position
        {
            get
            {
                Func<NpcPosition?> positionSource = _configuration.PositionSource;
                if (positionSource == null || IsRemoved) return null;

                try
                {
                    return positionSource();
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        internal NpcTurnRun ActiveRun { get; set; }

        internal NpcPendingTurn Pending { get; set; }

        internal double LastTurnStartedAt { get; set; } = double.NegativeInfinity;

        internal string NextFallbackLine(NpcDirectorOptions options, NpcPersona persona = null)
        {
            NpcPersona snapshot = persona ?? Persona;
            System.Collections.Generic.IReadOnlyList<string> lines = snapshot.FallbackLines.Count > 0
                ? snapshot.FallbackLines
                : options?.DefaultFallbackLines ?? Array.Empty<string>();
            for (int attempt = 0; attempt < lines.Count; attempt++)
            {
                string line = (lines[index: _fallbackRotation++ % lines.Count] ?? "").Trim();
                if (line.Length > 0) return line;
            }

            string lastResort = (options?.LastResortLine ?? "").Trim();
            return lastResort.Length > 0 ? lastResort : "...";
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return "NpcAgent(" + Id + ")";
        }
    }

    /// <summary>A heard line waiting to become a model turn.</summary>
    internal sealed class NpcPendingTurn
    {
        public NpcPendingTurn(NpcHeardLine line, string text, long turnId, NpcAddressReason reason, double requestedAt,
            NpcAgentDefinition configuration)
        {
            Line = line;
            Text = text;
            TurnId = turnId;
            Reason = reason;
            RequestedAt = requestedAt;
            Configuration = configuration;
        }

        public NpcHeardLine Line { get; }

        public string Text { get; set; }

        public long TurnId { get; }

        public NpcAddressReason Reason { get; }

        public double RequestedAt { get; }

        public NpcAgentDefinition Configuration { get; }
    }

    /// <summary>One running model turn.</summary>
    internal sealed class NpcTurnRun
    {
        public NpcTurnRun(NpcAgent agent, NpcPendingTurn pending, NpcSpeech speech,
            CancellationTokenSource cancellation,
            double startedAt)
        {
            Agent = agent;
            Persona = pending.Configuration?.Persona ?? agent.Persona;
            MaxReplyCharacters = (pending.Configuration?.Budget ?? agent.Budget).MaxReplyCharacters;
            Pending = pending;
            Speech = speech;
            Cancellation = cancellation;
            StartedAt = startedAt;
            Interlocked.Exchange(location1: ref _lastProgressAt, value: startedAt);
        }

        public NpcAgent Agent { get; }

        public NpcPersona Persona { get; }

        public int MaxReplyCharacters { get; }

        public NpcPendingTurn Pending { get; }

        public NpcSpeech Speech { get; }

        public CancellationTokenSource Cancellation { get; }

        public double StartedAt { get; }

        /// <summary>Last time the provider produced a chunk; the turn's deadline is idle-based from here.</summary>
        public double LastProgressAt => Volatile.Read(location: ref _lastProgressAt);

        /// <summary>Re-arms the turn deadline when a provider chunk arrives on an arbitrary thread.</summary>
        public void MarkProgress(double now) => Interlocked.Exchange(location1: ref _lastProgressAt, value: now);

        private double _lastProgressAt;

        public bool Ended { get; set; }
    }
}
