using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>A replaceable, credential-free reporting boundary for provider-measured API usage.</summary>
    public interface ICoreAiUsageTracker
    {
        /// <summary>
        /// Runs on the reporting thread, outside usage locks. Subscribers must marshal to the main
        /// thread before accessing Unity. The default adapter isolates subscriber exceptions.
        /// </summary>
        event Action Changed;

        /// <summary>
        /// Returns detached state without Unity access. Call CoreAiApiUsage.Flush explicitly on the
        /// main thread to load persisted totals/prices and save pending records before reading them.
        /// </summary>
        CoreAiUsageSnapshot GetSnapshot();
    }

    /// <summary>Immutable usage and optional estimate; reasoning/cache are subsets of input/output.</summary>
    public sealed class CoreAiUsageAmount
    {
        private readonly LlmUsageCounters _tokens;

        public CoreAiUsageAmount(LlmUsageCounters tokens, double? estimatedCost)
            : this(tokens: tokens, estimatedCost: estimatedCost, isLocal: false)
        {
        }

        public CoreAiUsageAmount(LlmUsageCounters tokens, double? estimatedCost, bool isLocal,
            DateTimeOffset? priceTableDate = null)
        {
            _tokens = tokens?.Copy() ?? new LlmUsageCounters();
            EstimatedCost = estimatedCost;
            IsLocal = isLocal;
            PriceTableDate = priceTableDate;
        }

        /// <summary>A defensive copy; editing it cannot mutate this amount or subsequent snapshots.</summary>
        public LlmUsageCounters Tokens => _tokens.Copy();

        public double? EstimatedCost { get; }
        public bool IsLocal { get; }
        public DateTimeOffset? PriceTableDate { get; }
    }

    /// <summary>One endpoint/model's detached measured usage; contains no credentials or request data.</summary>
    public sealed class CoreAiEndpointUsageSnapshot
    {
        public CoreAiEndpointUsageSnapshot(string endpointId, string model, CoreAiUsageAmount lastTurn,
            CoreAiUsageAmount session, CoreAiUsageAmount total)
        {
            EndpointId = endpointId ?? "";
            Model = model ?? "";
            LastTurn = lastTurn ?? throw new ArgumentNullException(paramName: nameof(lastTurn));
            Session = session ?? throw new ArgumentNullException(paramName: nameof(session));
            Total = total ?? throw new ArgumentNullException(paramName: nameof(total));
        }

        public string EndpointId { get; }
        public string Model { get; }
        public CoreAiUsageAmount LastTurn { get; }
        public CoreAiUsageAmount Session { get; }
        public CoreAiUsageAmount Total { get; }
    }

    /// <summary>
    /// Immutable measured usage. LastTurn aggregates the latest reported trace across tool requests,
    /// endpoints and models; a missing trace starts a new turn on each record. Session includes every
    /// record since the store was selected. A nonzero unpriced slice makes its aggregate cost unknown.
    /// </summary>
    public sealed class CoreAiUsageSnapshot
    {
        public CoreAiUsageSnapshot(CoreAiUsageAmount lastTurn, CoreAiUsageAmount session,
            IEnumerable<CoreAiEndpointUsageSnapshot> endpoints = null)
            : this(lastTurn: lastTurn, session: session, endpoints: endpoints, lastRequestPromptTokens: null,
                contextWindowTokens: null)
        {
        }

        public CoreAiUsageSnapshot(CoreAiUsageAmount lastTurn, CoreAiUsageAmount session,
            IEnumerable<CoreAiEndpointUsageSnapshot> endpoints, long? lastRequestPromptTokens, int? contextWindowTokens,
            int activeRequests, bool lastRequestIsLocal = false)
        {
            LastTurn = lastTurn ?? throw new ArgumentNullException(paramName: nameof(lastTurn));
            Session = session ?? throw new ArgumentNullException(paramName: nameof(session));
            Endpoints = Array.AsReadOnly(array: (endpoints ?? Array.Empty<CoreAiEndpointUsageSnapshot>()).ToArray());
            LastRequestPromptTokens = lastRequestPromptTokens;
            ContextWindowTokens = contextWindowTokens;
            ActiveRequests = activeRequests;
            LastRequestIsLocal = lastRequestIsLocal;
        }

        public CoreAiUsageSnapshot(CoreAiUsageAmount lastTurn, CoreAiUsageAmount session,
            IEnumerable<CoreAiEndpointUsageSnapshot> endpoints, long? lastRequestPromptTokens, int? contextWindowTokens)
            : this(lastTurn: lastTurn, session: session, endpoints: endpoints,
                lastRequestPromptTokens: lastRequestPromptTokens, contextWindowTokens: contextWindowTokens, activeRequests: 0)
        {
        }

        public CoreAiUsageAmount LastTurn { get; }
        public CoreAiUsageAmount Session { get; }
        public IReadOnlyList<CoreAiEndpointUsageSnapshot> Endpoints { get; }

        /// <summary>Latest measured request input, separate from aggregated turn and session counters.</summary>
        public long? LastRequestPromptTokens { get; }

        public int? ContextWindowTokens { get; }

        /// <summary>Provider requests still in progress across all roles and chat surfaces.</summary>
        public int ActiveRequests { get; }

        /// <summary>Local pricing for the latest provider request, even before it reports tokens.</summary>
        public bool LastRequestIsLocal { get; }
    }
}
