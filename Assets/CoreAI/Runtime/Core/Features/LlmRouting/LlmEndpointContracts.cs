using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Infrastructure.Llm;

namespace CoreAI.Ai
{
    /// <summary>Portable endpoint implementation kind.</summary>
    public enum LlmEndpointKind
    {
        /// <summary>OpenAI-compatible HTTP endpoint.</summary>
        HttpOpenAi = 0,

        /// <summary>llama.cpp endpoint owned through LLMUnity.</summary>
        LlmUnity = 1,

        /// <summary>Offline or deterministic endpoint.</summary>
        Offline = 2
    }

    /// <summary>
    /// Which channel an endpoint carries tool calls over. This is a property of the SERVER, not of the
    /// endpoint kind: llama.cpp returns native <c>tool_calls</c> on its OpenAI-compatible route when it is
    /// started with a jinja template, and rejects the <c>tools</c> parameter ("tools param requires
    /// --jinja flag") when it is started without one. That is why the channel is declared by configuration
    /// and, wherever the configuration is silent, established by a probe at activation time - and never
    /// hard-coded as a constant in the source.
    /// </summary>
    public enum LlmToolChannel
    {
        /// <summary>
        /// Decide at activation time using one probe request with a declared tool for HTTP endpoints
        /// and local llama.cpp under LLMUnity.
        /// </summary>
        Auto = 0,

        /// <summary>The server accepts <c>tools</c> and returns <c>tool_calls</c>; no prose is parsed.</summary>
        Native = 1,

        /// <summary>
        /// The server rejects <c>tools</c> (llama.cpp without <c>--jinja</c>); a call can only arrive as
        /// text inside the model's answer, and CoreAI parses the prose.
        /// </summary>
        Text = 2
    }

    /// <summary>The wire protocol for an HTTP endpoint.</summary>
    public enum LlmApiSurface
    {
        /// <summary>Uses the learned or declared route, with Chat Completions as the fallback.</summary>
        Auto = 0,

        /// <summary><c>POST {base}/chat/completions</c> for every request.</summary>
        ChatCompletions = 1,

        /// <summary><c>POST {base}/responses</c> for every request.</summary>
        Responses = 2,

        /// <summary><c>POST {base}/messages</c> using the Anthropic Messages protocol.</summary>
        AnthropicMessages = 3
    }

    /// <summary>Anthropic Messages prompt-cache policy.</summary>
    public enum AnthropicPromptCache
    {
        FiveMinutes = 0,
        Disabled = 1,
        OneHour = 2
    }

    /// <summary>Lifecycle state shared by HTTP and local endpoints.</summary>
    public enum LlmEndpointLifecycleState
    {
        Inactive = 0,
        StartingNative = 1,
        WaitingForHttp = 2,
        Ready = 3,
        Draining = 4,
        Stopping = 5,
        Failed = 6,
        Removed = 7
    }

    /// <summary>How removal handles requests already using an endpoint generation.</summary>
    public enum LlmEndpointRemovalMode
    {
        /// <summary>Stops new routing immediately while already-resolved calls retain their client generation.</summary>
        Drain = 0,

        /// <summary>
        /// Requests cancellation of tracked in-flight calls. Registries that cannot prove cancellation
        /// must reject removal by throwing <see cref="NotSupportedException"/> instead of reporting a
        /// false success or an ambiguous <c>false</c> ("endpoint not found").
        /// </summary>
        CancelInFlight = 1
    }

    /// <summary>
    /// Portable endpoint configuration. Credentials are supplied separately at registration time;
    /// <see cref="SecretReference"/> is only a host-owned lookup key.
    /// </summary>
    public sealed class LlmEndpointDescriptor
    {
        public string EndpointId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        private LlmEndpointKind _kind;
        public LlmEndpointKind Kind
        {
            get => _kind;
            set
            {
                if (_kind != value) VisionOverride = null;
                _kind = value;
            }
        }
        private string _baseUrl = "";
        private string _model = "";

        public string BaseUrl
        {
            get => _baseUrl;
            set
            {
                if (!string.IsNullOrEmpty(value: _baseUrl) && _baseUrl != value) VisionOverride = null;
                _baseUrl = value;
            }
        }

        public string Model
        {
            get => _model;
            set
            {
                if (!string.IsNullOrEmpty(value: _model) && _model != value) VisionOverride = null;
                _model = value;
            }
        }

        /// <summary>Explicit image-input setting. Null uses provider metadata and the cached probe.</summary>
        public bool? VisionOverride { get; set; }

        /// <summary>Compatibility accessor for hosts explicitly declaring image input.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public bool SupportsVision
        {
            get => VisionOverride == true;
            set => VisionOverride = value;
        }

        [Newtonsoft.Json.JsonProperty(PropertyName = "SupportsVision")]
        private bool LegacySupportsVision { set { if (value) VisionOverride ??= true; } }

        /// <summary>Resolves explicit, provider and probed vision capability in that order.</summary>
        public bool? ResolveVision()
        {
            if (VisionOverride.HasValue) return VisionOverride;
            bool hasEvidence = !string.IsNullOrEmpty(value: VisionEvidenceIdentity) && VisionEvidenceIdentity == GetVisionIdentity();
            return (hasEvidence ? VisionMetadata : null) ??
                   (Kind == LlmEndpointKind.HttpOpenAi
                       ? LlmConnectionCheck.KnownModelVision(baseUrl: BaseUrl, model: Model)
                       : null) ??
                   (hasEvidence ? VisionProbeResult : null);
        }

        /// <summary>Identity for previously observed image support.</summary>
        public string VisionEvidenceIdentity { get; set; } = "";

        /// <summary>Provider metadata for that identity, if available.</summary>
        public bool? VisionMetadata { get; set; }

        /// <summary>Successful vision probe verdict for that identity, if available.</summary>
        public bool? VisionProbeResult { get; set; }

        /// <summary>Fingerprint of the local model loaded at activation.</summary>
        public string VisionLocalModelFingerprint { get; set; } = "";

        /// <summary>Identity shared by metadata and probes. Includes the resolved local model fingerprint.</summary>
        public string GetVisionIdentity() => string.Join(separator: "\u001f", value: new[]
        {
            EndpointId, Kind.ToString(), BaseUrl, Model, LocalModelPath, UnityAgentName,
            Port.ToString(provider: System.Globalization.CultureInfo.InvariantCulture), VisionLocalModelFingerprint
        });

        /// <summary>Applies an actual local model fingerprint and drops an override tied to a different file.</summary>
        public void UpdateVisionLocalModelFingerprint(string fingerprint)
        {
            if (!string.IsNullOrEmpty(value: VisionLocalModelFingerprint) && VisionLocalModelFingerprint != fingerprint)
                VisionOverride = null;
            VisionLocalModelFingerprint = fingerprint ?? "";
        }

        /// <summary>Player-entered USD prices per million tokens; null means unknown.</summary>
        public double? InputPricePerMillion { get; set; }

        public double? OutputPricePerMillion { get; set; }
        public string SecretReference { get; set; } = "";

        /// <summary>Device credential revision for this saved endpoint and origin.</summary>
        [Newtonsoft.Json.JsonProperty]
        public string CredentialRevision { get; internal set; } = "";

        /// <summary>Whether the player supplied a credential for the saved endpoint.</summary>
        [Newtonsoft.Json.JsonProperty]
        public bool PlayerKeyExpected { get; internal set; }
        public bool Active { get; set; } = true;
        public bool KeepWarm { get; set; }
        public int ContextWindowTokens { get; set; } = CoreAISettings.DefaultContextWindowTokens;
        private string _localModelPath = "";
        public string LocalModelPath
        {
            get => _localModelPath;
            set
            {
                if (_localModelPath != value && !string.IsNullOrEmpty(value: _localModelPath))
                {
                    VisionOverride = null;
                    VisionLocalModelFingerprint = "";
                }
                _localModelPath = value;
            }
        }
        public string UnityAgentName { get; set; } = "";
        public int Port { get; set; }
        public int GpuLayers { get; set; }
        public bool Remote { get; set; }
        public bool FlashAttention { get; set; }
        public int ParallelSlots { get; set; } = 1;

        /// <summary>Max completion tokens for HTTP endpoints; 0 leaves the provider default.</summary>
        public int MaxTokens { get; set; }

        /// <summary>Whether a zero MaxTokens explicitly overrides inherited limits.</summary>
        public bool OverrideMaxTokens { get; set; }

        /// <summary>Endpoint sampling temperature; null inherits global settings.</summary>
        public float? Temperature { get; set; }

        /// <summary>Optional total request timeout in seconds; null inherits the host default and zero disables it.</summary>
        public int? RequestTimeoutSeconds { get; set; }

        /// <summary>Semantic response-wait timeout in seconds; null inherits the host default and zero disables it.</summary>
        public int? ResponseWaitTimeoutSeconds { get; set; }

        /// <summary>Typed reasoning effort; Default inherits legacy or provider settings.</summary>
        public LlmReasoningEffort ReasoningEffort { get; set; } = LlmReasoningEffort.Default;

        /// <summary>Reasoning wire format selected for this endpoint.</summary>
        public LlmReasoningDialect ReasoningDialect { get; set; } = LlmReasoningDialect.Auto;

        /// <summary>Provider reasoning/thinking request mode for HTTP endpoints.</summary>
        public LlmReasoningMode ReasoningMode { get; set; } = LlmReasoningMode.ProviderDefault;

        /// <summary>Thinking token budget forwarded to compatible providers; 0 leaves the default.</summary>
        public int ThinkingBudgetTokens { get; set; }

        /// <summary>Raw JSON merged into the request body for provider-specific switches.</summary>
        public string ExtraBodyJson { get; set; } = "";

        /// <summary>
        /// The tool-call channel of this endpoint. An explicit value takes precedence over the probe and
        /// costs no extra request; <see cref="LlmToolChannel.Auto"/> leaves the decision to the factory.
        /// </summary>
        public LlmToolChannel ToolChannel { get; set; } = LlmToolChannel.Auto;

        /// <summary>
        /// The HTTP API this endpoint is called through (HTTP endpoints only). <see cref="LlmApiSurface.Auto"/>
        /// uses the learned or declared route. An explicit runtime override applies without reconnecting through
        /// <c>ILlmEndpointApiSurfaceController.SetEndpointApiSurface</c>.
        /// </summary>
        public LlmApiSurface ApiSurface { get; set; } = LlmApiSurface.Auto;

        /// <summary>Wire compatibility learned from the server. A new address, model or credential starts fresh.</summary>
        [Newtonsoft.Json.JsonProperty]
        public OpenAiRequestCompatibility RequestCompatibility { get; internal set; }

        /// <summary>The unsaved player's successful Test connection, checked against the committed request on Save.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public LlmConnectionVerification PassedConnectionTest { get; set; }

        /// <summary>Provider-declared route used by Auto before any server evidence.</summary>
        public LlmApiSurface DeclaredApiSurface { get; set; }

        /// <summary>Explicit prefix caching policy for Anthropic Messages.</summary>
        public AnthropicPromptCache AnthropicPromptCache { get; set; }

        /// <summary>Optional cache-read price in USD per million input tokens.</summary>
        public double? CacheReadPricePerMillion { get; set; }

        /// <summary>Optional cache-write price in USD per million input tokens at the configured TTL.</summary>
        public double? CacheWritePricePerMillion { get; set; }

        /// <summary>
        /// The decision protocol this endpoint also speaks (<c>CoreAI.Decisions</c>). The default
        /// <see cref="LlmDecisionProtocol.None"/> keeps it chat-only: decision routing refuses it with the named
        /// reason <c>capability_missing</c>. Chat routing ignores this member.
        /// </summary>
        public LlmDecisionProtocol DecisionProtocol { get; set; } = LlmDecisionProtocol.None;

        /// <summary>
        /// A readable name for an endpoint the player did not name: the server's host (with its port for a local
        /// address) and the model, such as <c>api.openai.com - gpt-6.2-sol</c>, made unique against
        /// <paramref name="existingNames"/> with a number. Empty only when neither an address nor a model is given.
        /// </summary>
        public static string DeriveDisplayName(string baseUrl, string model, IEnumerable<string> existingNames = null)
        {
            string host = "";
            string text = (baseUrl ?? "").Trim();
            if (Uri.TryCreate(uriString: text, uriKind: UriKind.Absolute, result: out Uri uri))
                host = uri.IsDefaultPort ? uri.Host : uri.Authority;
            else if (text.Length > 0)
                host = text;

            string modelName = (model ?? "").Trim();
            string name = host.Length > 0 && modelName.Length > 0
                ? host + " - " + modelName
                : host.Length > 0
                    ? host
                    : modelName;
            if (name.Length == 0) return "";

            HashSet<string> taken = new(collection: existingNames ?? Array.Empty<string>(),
                comparer: StringComparer.OrdinalIgnoreCase);
            if (!taken.Contains(item: name)) return name;

            int suffix = 2;
            while (taken.Contains(item: name + " (" + suffix + ")")) suffix++;

            return name + " (" + suffix + ")";
        }

        /// <summary>
        /// How a player knows this endpoint: its name (or the derived one when it has none) and its base URL, such as
        /// <c>'gpt' (https://api.openai.com/v1)</c>. Never the key.
        /// </summary>
        public string DescribeForPlayer() => DescribeForPlayer(nameLimit: int.MaxValue, addressLimit: int.MaxValue);

        // WHY: the chat error filter limits the whole sentence. Leave space for the cause, key state and action.
        internal string DescribeForChatFailure() => DescribeForPlayer(nameLimit: 72, addressLimit: 100);

        private string DescribeForPlayer(int nameLimit, int addressLimit)
        {
            string name = string.IsNullOrWhiteSpace(value: DisplayName)
                ? DeriveDisplayName(baseUrl: BaseUrl, model: Model)
                : DisplayName.Trim();
            if (name.Length == 0) name = EndpointId ?? "";
            string address = (BaseUrl ?? "").Trim();
            return "'" + Shorten(value: name, limit: nameLimit) + "'" +
                   (address.Length > 0 ? " (" + Shorten(value: address, limit: addressLimit) + ")" : "");
        }

        private static string Shorten(string value, int limit)
        {
            if (value.Length <= limit) return value;
            int end = limit - 3;
            if (char.IsHighSurrogate(c: value[end - 1])) end--;
            return value.Substring(startIndex: 0, length: end).TrimEnd() + "...";
        }

        /// <summary>Derives a portable endpoint-id slug from a display name.</summary>
        public static string DeriveEndpointSlug(string displayName)
        {
            if (string.IsNullOrWhiteSpace(value: displayName)) return "";

            System.Text.StringBuilder builder = new();
            foreach (char character in displayName.Trim().ToLowerInvariant())
                if (char.IsLetterOrDigit(c: character))
                    builder.Append(value: character);
                else if (builder.Length > 0 && builder[index: builder.Length - 1] != '-') builder.Append(value: '-');

            return builder.ToString().Trim(trimChar: '-');
        }

        /// <summary>Returns a unique endpoint id by appending a numeric suffix when needed.</summary>
        public static string EnsureUniqueEndpointId(string slug, IEnumerable<string> existingIds)
        {
            HashSet<string> ids = new(collection: existingIds ?? Array.Empty<string>(),
                comparer: StringComparer.Ordinal);
            if (string.IsNullOrEmpty(value: slug) || !ids.Contains(item: slug)) return slug;

            int suffix = 2;
            while (ids.Contains(item: slug + "-" + suffix)) suffix++;

            return slug + "-" + suffix;
        }

        /// <summary>Returns portable validation errors without contacting the endpoint.</summary>
        public IReadOnlyList<string> Validate()
        {
            List<string> errors = new();
            foreach (double? price in new[] { InputPricePerMillion, OutputPricePerMillion, CacheReadPricePerMillion, CacheWritePricePerMillion })
                if (price.HasValue && (price < 0 || double.IsNaN(d: price.Value) || double.IsInfinity(d: price.Value)))
                    errors.Add(item: "Prices must be blank or finite non-negative USD amounts.");
            if (string.IsNullOrWhiteSpace(value: EndpointId)) errors.Add(item: "Endpoint id is empty.");

            if (ContextWindowTokens < 256) errors.Add(item: "Context window must be at least 256 tokens.");

            if (Kind == LlmEndpointKind.HttpOpenAi &&
                !Uri.TryCreate(uriString: BaseUrl?.Trim(), uriKind: UriKind.Absolute, result: out Uri uri))
                errors.Add(item: "HTTP endpoint base URL must be absolute.");

            if (Kind == LlmEndpointKind.HttpOpenAi && string.IsNullOrWhiteSpace(value: Model))
                errors.Add(item: "HTTP endpoint model is required.");

            if (Kind == LlmEndpointKind.HttpOpenAi &&
                Uri.TryCreate(uriString: BaseUrl?.Trim(), uriKind: UriKind.Absolute, result: out Uri httpUri) &&
                httpUri.Scheme != Uri.UriSchemeHttp && httpUri.Scheme != Uri.UriSchemeHttps)
                errors.Add(item: "HTTP endpoint base URL must use http or https.");

            if (Kind == LlmEndpointKind.LlmUnity && Port is < 0 or > 65535)
                errors.Add(item: "LLMUnity port must be between 0 and 65535.");

            if (ParallelSlots < 1) errors.Add(item: "Parallel slots must be positive.");

            if (MaxTokens < 0) errors.Add(item: "Max tokens must not be negative.");

            if (RequestTimeoutSeconds < 0) errors.Add(item: "The total request timeout must not be negative.");

            if (ResponseWaitTimeoutSeconds < 0) errors.Add(item: "The response-wait timeout must not be negative.");

            if (ThinkingBudgetTokens < 0) errors.Add(item: "Thinking budget must not be negative.");

            return errors;
        }
    }

    /// <summary>Immutable observation of one endpoint generation.</summary>
    public sealed class LlmEndpointSnapshot
    {
        public LlmEndpointDescriptor Descriptor { get; set; }
        public LlmEndpointLifecycleState State { get; set; }
        public long Generation { get; set; }
        public bool ModelVerified { get; set; }
        public string ModelVerification { get; set; } = "";
        public string Error { get; set; } = "";
        public int InFlightRequests { get; set; }
    }

    /// <summary>Runtime profile that points routing policy at an endpoint.</summary>
    public sealed class LlmRuntimeProfile
    {
        public string ProfileId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string EndpointId { get; set; } = "";
        /// <summary>Thinking for requests served by this profile. Default inherits the endpoint setting.</summary>
        public LlmReasoningEffort ReasoningEffort { get; set; } = LlmReasoningEffort.Default;

        public IReadOnlyList<string> FallbackProfileIds { get; set; } = Array.Empty<string>();

        /// <summary>Returns validation errors that do not require registry state.</summary>
        public IReadOnlyList<string> Validate()
        {
            List<string> errors = new();
            if (string.IsNullOrWhiteSpace(value: ProfileId)) errors.Add(item: "Profile id is empty.");

            if (string.IsNullOrWhiteSpace(value: EndpointId)) errors.Add(item: "Profile endpoint id is empty.");

            if (!Enum.IsDefined(enumType: typeof(LlmReasoningEffort), value: ReasoningEffort))
                errors.Add(item: "Unknown profile reasoning effort.");

            HashSet<string> seen = new(comparer: StringComparer.Ordinal);
            foreach (string fallback in FallbackProfileIds ?? Array.Empty<string>())
            {
                string id = fallback?.Trim();
                if (string.IsNullOrWhiteSpace(value: id))
                    errors.Add(item: "Fallback profile id is empty.");
                else if (!seen.Add(item: id))
                    errors.Add(item: $"Duplicate fallback profile id: {id}.");
                else if (string.Equals(a: id, b: ProfileId?.Trim(), comparisonType: StringComparison.Ordinal))
                    errors.Add(item: "Profile cannot fall back to itself.");
            }

            return errors;
        }
    }

    /// <summary>
    /// Runtime endpoint and profile registry. Hosts own concrete clients, readiness probes, persistence,
    /// and secret storage while callers use this portable surface in players and WebGL.
    /// </summary>
    public interface ILlmEndpointRegistry
    {
        event Action Changed;

        IReadOnlyList<LlmEndpointSnapshot> GetEndpoints();
        IReadOnlyList<LlmRuntimeProfile> GetProfiles();

        Task<LlmEndpointSnapshot> AddOrUpdateEndpointAsync(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey = null,
            CancellationToken cancellationToken = default);

        Task<LlmEndpointSnapshot> SetEndpointActiveAsync(
            string endpointId,
            bool active,
            bool keepWarm = false,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes an endpoint. Returns <c>false</c> only when the endpoint id is unknown.
        /// Throws <see cref="NotSupportedException"/> when <paramref name="mode"/> requests
        /// semantics the registry cannot honor (see <see cref="LlmEndpointRemovalMode.CancelInFlight"/>).
        /// </summary>
        Task<bool> RemoveEndpointAsync(
            string endpointId,
            LlmEndpointRemovalMode mode = LlmEndpointRemovalMode.Drain,
            string replacementEndpointId = null,
            CancellationToken cancellationToken = default);

        void AddOrUpdateProfile(LlmRuntimeProfile profile);
        bool RemoveProfile(string profileId, string replacementProfileId = null);
        void AssignRoleProfile(string rolePattern, string profileId, int sortOrder = 0);
        bool ClearRoleProfile(string rolePattern);
        string GetRoleProfile(string roleId);
    }

    /// <summary>Player-managed endpoint and route persistence.</summary>
    public interface ILlmPlayerEndpointRegistry
    {
        /// <summary>A persisted exact assignment, without falling back to a wildcard.</summary>
        string GetRoleProfileOverride(string rolePattern) => "";

        /// <summary>Assigns an endpoint to one role. An empty endpoint clears its override.</summary>
        void SelectRoleEndpoint(string roleId, string endpointId) =>
            throw new NotSupportedException(message: "This host does not support selecting an endpoint for one role.");

        /// <summary>Commits the endpoint, credential and any requested selection before probing a new entry.</summary>
        Task<LlmEndpointSnapshot> SavePlayerEndpointAsync(LlmEndpointDescriptor descriptor, string sessionApiKey,
            bool rememberKey, bool useForChat, CancellationToken cancellationToken = default);

        /// <summary>Persists a selection by endpoint identity. An empty ID clears the player's selection.</summary>
        void SelectPlayerEndpoint(string endpointId);
    }

    /// <summary>Host-owned resolver for persisted credential references.</summary>
    public interface ILlmEndpointSecretProvider
    {
        /// <summary>Resolves a credential without exposing it through persisted endpoint state.</summary>
        bool TryResolve(string secretReference, out string secret);
    }
}
