namespace CoreAI.Ai
{
    /// <summary>
    /// Atomic route resolution for one request: client and routing metadata observed together,
    /// so a concurrent endpoint/profile switch cannot yield a client from one endpoint annotated
    /// with another endpoint's profile id, context window, or execution mode.
    /// </summary>
    public sealed class LlmRoleRouteSnapshot
    {
        /// <summary>Endpoint captured atomically with this route; empty for legacy hosts.</summary>
        public string EndpointId { get; set; } = "";

        public string Model { get; set; } = "";

        /// <summary>Image-input capability of the concrete endpoint, if one was resolved.</summary>
        public bool? SupportsVision { get; set; }

        /// <summary>Credential-free provider hostname for usage pricing.</summary>
        public string PricingHost { get; set; } = "";

        /// <summary>Whether this route is billed locally.</summary>
        public bool IsLocal { get; set; }
        public ILlmClient Client { get; set; }
        public string ProfileId { get; set; } = "";
        public int ContextWindowTokens { get; set; }

        /// <summary>
        /// Window actually reported by the endpoint or profile, or null when <see cref="ContextWindowTokens"/>
        /// is only the host default. Tool budgeting must not treat a default as endpoint knowledge.
        /// </summary>
        public int? ReportedContextWindowTokens { get; set; }

        /// <summary>Optional output token cap from the selected route profile.</summary>
        public int? MaxOutputTokens { get; set; }

        /// <summary>Thinking override from the selected route profile.</summary>
        public LlmReasoningEffort ReasoningEffort { get; set; }

        public LlmExecutionMode Mode { get; set; }

        /// <summary>
        /// True when a real profile (runtime or manifest) matched; false when <see cref="ProfileId"/>
        /// is the reserved "fallback" diagnostic and the legacy backend serves the request, in which
        /// case <see cref="ContextWindowTokens"/> is a default rather than endpoint knowledge.
        /// </summary>
        public bool IsRouted { get; set; }

        /// <summary>
        /// Endpoint generation that serves this route; 0 when unknown (legacy/manifest routes).
        /// Callers echo it into <see cref="ILlmClientRegistry.ReportRouteFailure"/> so a late
        /// completion from a replaced endpoint cannot mutate its successor's health.
        /// </summary>
        public long Generation { get; set; }
    }

    /// <summary>
    /// Portable contract for resolving an LLM client and routing metadata by agent role.
    /// </summary>
    public interface ILlmClientRegistry
    {
        /// <summary>Inner client for a role before outer logging decorators.</summary>
        ILlmClient ResolveClientForRole(string roleId);

        /// <summary>
        /// Resolves a client using an explicit profile when supplied. Implementations with dynamic
        /// profiles override this overload; legacy registries retain role-only behaviour.
        /// </summary>
        ILlmClient ResolveClientForRole(string roleId, string explicitProfileId)
        {
            return ResolveClientForRole(roleId: roleId);
        }

        /// <summary>Context window in tokens for the role route.</summary>
        int ResolveContextWindowForRole(string roleId);

        /// <summary>Context window resolved with an optional explicit profile.</summary>
        int ResolveContextWindowForRole(string roleId, string explicitProfileId)
        {
            return ResolveContextWindowForRole(roleId: roleId);
        }

        /// <summary>Product-facing execution mode for the role route.</summary>
        LlmExecutionMode ResolveExecutionModeForRole(string roleId);

        /// <summary>Execution mode resolved with an optional explicit profile.</summary>
        LlmExecutionMode ResolveExecutionModeForRole(string roleId, string explicitProfileId)
        {
            return ResolveExecutionModeForRole(roleId: roleId);
        }

        /// <summary>Routing profile id for the role route.</summary>
        string ResolveProfileIdForRole(string roleId);

        /// <summary>Effective profile id resolved with an optional explicit profile.</summary>
        string ResolveProfileIdForRole(string roleId, string explicitProfileId)
        {
            return ResolveProfileIdForRole(roleId: roleId);
        }

        /// <summary>
        /// Resolves client, profile id, context window, and execution mode as one consistent
        /// observation. Registries with mutable routing state should override this to compute
        /// all four under a single lock acquisition.
        /// </summary>
        LlmRoleRouteSnapshot ResolveRouteForRole(string roleId, string explicitProfileId)
        {
            string profileId = ResolveProfileIdForRole(roleId: roleId, explicitProfileId: explicitProfileId);
            // WHY: best effort for registries without profile-existence knowledge; the concrete
            // LlmClientRegistry overrides this with an exact profile lookup.
            bool isRouted = !string.IsNullOrEmpty(value: profileId) &&
                            !string.Equals(a: profileId, b: "fallback", comparisonType: System.StringComparison.Ordinal);
            int window = ResolveContextWindowForRole(roleId: roleId, explicitProfileId: explicitProfileId);
            return new LlmRoleRouteSnapshot
            {
                Client = ResolveClientForRole(roleId: roleId, explicitProfileId: explicitProfileId),
                ProfileId = profileId,
                ContextWindowTokens = window,
                ReportedContextWindowTokens = isRouted ? window : null,
                Mode = ResolveExecutionModeForRole(roleId: roleId, explicitProfileId: explicitProfileId),
                IsRouted = isRouted
            };
        }

        /// <summary>
        /// Reports an endpoint-level request failure observed on a routed profile (expired credentials,
        /// unreachable backend) so registries can surface degraded health on the endpoint snapshot
        /// instead of keeping a stale Ready state until restart. <paramref name="generation"/> is the
        /// <see cref="LlmRoleRouteSnapshot.Generation"/> that served the request; registries ignore
        /// reports from superseded or unknown (0) generations. Default: no-op for legacy registries.
        /// </summary>
        void ReportRouteFailure(string profileId, long generation, LlmErrorCode errorCode, string error)
        {
        }
    }
}
