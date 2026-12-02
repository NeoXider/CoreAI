using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Credential-free request adjustments learned for one endpoint and model.</summary>
    public sealed class OpenAiRequestCompatibility
    {
        internal const string ConfirmedApiSurface = "api.surface.confirmed";
        internal const string ConfirmedWireModel = "api.surface.model";
        internal const string ToolChannel = "tools.channel";
        internal static string ToolChannelKey(LlmApiSurface surface) => surface switch
        {
            LlmApiSurface.ChatCompletions => ToolChannel + ".ChatCompletions",
            LlmApiSurface.Responses => ToolChannel + ".Responses",
            LlmApiSurface.AnthropicMessages => ToolChannel + ".AnthropicMessages",
            LlmApiSurface.Auto => ToolChannel + ".Auto",
            _ => ToolChannel + "." + surface
        };
        internal const string VerifiedModel = "model.verified.";
        private readonly object _gate = new();
        private Dictionary<string, string> _adjustments = new(comparer: StringComparer.Ordinal);
        private int _surfaceFailures;

        [JsonProperty(propertyName: "Adjustments", ObjectCreationHandling = ObjectCreationHandling.Replace)]
        private Dictionary<string, string> StoredAdjustments
        {
            get => Snapshot();
            set => _adjustments = value ?? new Dictionary<string, string>(comparer: StringComparer.Ordinal);
        }

        internal event Action Changed;

        internal Dictionary<string, string> Snapshot()
        {
            lock (_gate)
            {
                return new Dictionary<string, string>(dictionary: _adjustments, comparer: StringComparer.Ordinal);
            }
        }

        internal bool TryGet(string name, out string value)
        {
            lock (_gate)
            {
                return _adjustments.TryGetValue(key: name, value: out value);
            }
        }

        internal bool Remember(string name, string value, bool notify = true)
        {
            lock (_gate)
            {
                if (_adjustments.TryGetValue(key: name, value: out string previous) && previous == value) return false;
                _adjustments[key: name] = value;
            }

            if (notify) Changed?.Invoke();
            return true;
        }

        internal OpenAiRequestCompatibility Copy() => new() { _adjustments = Snapshot() };

        internal void VerifyModel(LlmApiSurface surface, string source, DateTimeOffset atUtc,
            bool replace = false, bool notify = true)
        {
            string name = VerifiedModel + surface;
            lock (_gate)
            {
                if (!replace && _adjustments.TryGetValue(key: name, value: out string previous) && !string.IsNullOrEmpty(value: previous))
                    return;
                _adjustments[name] = source + "|" + atUtc.ToUniversalTime().ToString(format: "O", formatProvider: CultureInfo.InvariantCulture);
            }
            if (notify) Changed?.Invoke();
        }

        internal string DescribeModelVerification(LlmApiSurface surface)
        {
            if (!TryGet(name: VerifiedModel + surface, value: out string value)) return "";
            int separator = value?.IndexOf(value: '|') ?? -1;
            if (separator < 0 || !DateTimeOffset.TryParseExact(input: value.Substring(startIndex: separator + 1),
                format: "O", formatProvider: CultureInfo.InvariantCulture, styles: DateTimeStyles.None, result: out DateTimeOffset time))
                return "Model verified";
            return "Model verified by " + value.Substring(startIndex: 0, length: separator) + " at " +
                   time.UtcDateTime.ToString(format: "yyyy-MM-dd HH:mm 'UTC'", provider: CultureInfo.InvariantCulture);
        }

        internal void ForgetModelVerification()
        {
            lock (_gate)
            {
                List<string> keys = new(collection: _adjustments.Keys);
                foreach (string key in keys)
                    if (key.StartsWith(value: VerifiedModel, comparisonType: StringComparison.Ordinal)) _adjustments.Remove(key: key);
            }
        }

        internal void RecordSurfaceResult(LlmApiSurface surface, bool usableReply, bool attemptedAlternate,
            string wireModel = null)
        {
            string name = surface.ToString();
            lock (_gate)
            {
                if (_adjustments.TryGetValue(key: ConfirmedApiSurface, value: out string existing))
                {
                    if (existing != name) return;
                    if (usableReply)
                    {
                        _surfaceFailures = 0;
                        return;
                    }
                    if (++_surfaceFailures < 2) return;
                    _surfaceFailures = 0;
                    _adjustments.Remove(key: ConfirmedApiSurface);
                    _adjustments.Remove(key: ConfirmedWireModel);
                }
                else
                {
                    if (!usableReply || !attemptedAlternate) return;
                    _adjustments.Add(key: ConfirmedApiSurface, value: name);
                    if (!string.IsNullOrEmpty(value: wireModel))
                        _adjustments[key: ConfirmedWireModel] = wireModel;
                }
            }
            Changed?.Invoke();
        }

        internal void ForgetConfirmedSurface()
        {
            lock (_gate)
            {
                _adjustments.Remove(key: ConfirmedWireModel);
                _surfaceFailures = 0;
                if (!_adjustments.Remove(key: ConfirmedApiSurface)) return;
            }
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Mutable Unity-free OpenAI-compatible HTTP settings.
    /// </summary>
    public sealed class OpenAiHttpOptions : IOpenAiHttpSettings
    {
        public bool UseOpenAiCompatibleHttp { get; set; }
        public LlmExecutionMode ExecutionMode { get; set; } = LlmExecutionMode.ClientOwnedApi;
        public string ApiBaseUrl { get; set; } = OpenAiHttpConstants.DefaultApiBaseUrl;
        /// <inheritdoc />
        public bool? AllowOrphanThinkClose { get; set; }

        /// <inheritdoc />
        public bool? ReplayToolReasoning { get; set; }

        public string ApiKey { get; set; } = "";
        public string AuthorizationHeader { get; set; } = "";

        /// <summary>
        /// Provider model id. Empty is "not configured" — legal only under
        /// <see cref="LlmExecutionMode.ServerManagedApi"/>, where the backend picks the model. There is no
        /// built-in default: a silent one bills a model nobody selected and then lies about it in logs.
        /// </summary>
        public string Model { get; set; } = "";

        /// <summary>Whether the selected provider route accepts image input.</summary>
        public bool SupportsVision { get => VisionSupportResolver?.Invoke() ?? _supportsVision; set => _supportsVision = value; }

        private bool _supportsVision;

        /// <summary>Optional capability resolver for a live endpoint.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public Func<bool> VisionSupportResolver { get; set; }

        /// <inheritdoc />
        public bool UseAdvisedModelOnSurfaceFallback { get; set; }

        /// <summary>Model discovery for an inherited default during API surface fallback.</summary>
        public Func<CancellationToken, Task<LlmModelListing>> SurfaceFallbackModelList { get; set; }

        /// <inheritdoc />
        public Task<LlmModelListing> ListSurfaceFallbackModelsAsync(CancellationToken cancellationToken) =>
            SurfaceFallbackModelList?.Invoke(arg: cancellationToken) ?? Task.FromResult<LlmModelListing>(result: null);

        public float Temperature { get; set; } = 0.2f;
        public bool OverrideTemperature { get; set; } = true;
        public float? TemperatureOverride => OverrideTemperature ? Temperature : (float?)null;
        public int RequestTimeoutSeconds { get; set; }
        public int? ResponseWaitTimeoutSeconds { get; set; }
        public int MaxTokens { get; set; } = 262144;
        public bool OverrideMaxTokens { get; set; } = true;
        public int? MaxTokensOverride => OverrideMaxTokens ? MaxTokens : (int?)null;
        public string ExtraBodyJson { get; set; } = "";
        public LlmReasoningMode ReasoningMode { get; set; } = LlmReasoningMode.ProviderDefault;
        public LlmReasoningEffort ReasoningEffort { get; set; } = LlmReasoningEffort.Default;
        public LlmReasoningDialect ReasoningDialect { get; set; } = LlmReasoningDialect.Auto;

        /// <summary>
        /// The HTTP API requests use. Settable while a client runs: the client reads it on every request, so a
        /// change applies from the next request without reconnecting.
        /// </summary>
        public LlmApiSurface ApiSurface { get; set; } = LlmApiSurface.Auto;

        internal OpenAiRequestCompatibility RequestCompatibility { get; set; }
        internal LlmToolChannel? ManagedToolChannel { get; set; }

        internal bool SupportsNativeTools(bool fallback, LlmApiSurface? surface = null)
        {
            if (!ManagedToolChannel.HasValue) return fallback;
            if (ManagedToolChannel != LlmToolChannel.Auto) return ManagedToolChannel == LlmToolChannel.Native;
            bool isGpt62 = LlmReasoningDialectResolver.IsGpt62ReasoningModel(model: Model);
            LlmApiSurface requestSurface = surface ??
                OpenAiApiSurfaceResolver.ResolveToolSurface(settings: this, isGpt62: isGpt62);
            if (RequestCompatibility?.TryGet(name: OpenAiRequestCompatibility.ToolChannelKey(surface: requestSurface),
                    value: out string decision) == true)
                return decision == "native";
            return isGpt62 && requestSurface == LlmApiSurface.Responses;
        }

        public LlmApiSurface DeclaredApiSurface { get; set; }
        public AnthropicPromptCache AnthropicPromptCache { get; set; }

        public int ThinkingBudgetTokens { get; set; }
        public int MaxRequestsPerSession { get; set; }
        public int MaxPromptChars { get; set; }
        public bool LogLlmInput { get; set; } = true;
        public bool LogLlmOutput { get; set; } = true;
        public bool EnableHttpDebugLogging { get; set; }
        public IRequestHeaderProvider HeaderProvider { get; set; }

        /// <summary>
        /// Safely sets a provider-specific top-level request-body parameter. Nested <see cref="JObject"/> and
        /// <see cref="JArray"/> values are supported. Passing C# <see langword="null"/> removes the parameter;
        /// use <see cref="JValue.CreateNull"/> to send JSON <c>null</c>.
        /// </summary>
        /// <remarks>
        /// The resulting <see cref="ExtraBodyJson"/> is compact and recursively key-sorted. CoreAI-owned fields
        /// such as <c>messages</c>, <c>model</c>, <c>stream</c>, and <c>tools</c> are rejected. Assignment is
        /// atomic: invalid input leaves <see cref="ExtraBodyJson"/> unchanged.
        /// </remarks>
        public void SetProviderBodyParameter(string key, JToken value)
        {
            string normalized = OpenAiProviderBodyParameters.Set(extraBodyJson: ExtraBodyJson, key: key, value: value);
            ExtraBodyJson = normalized;
        }

        /// <summary>
        /// Safely removes a provider-specific top-level request-body parameter. Assignment is atomic.
        /// </summary>
        public void RemoveProviderBodyParameter(string key)
        {
            string normalized = OpenAiProviderBodyParameters.Remove(extraBodyJson: ExtraBodyJson, key: key);
            ExtraBodyJson = normalized;
        }

        public static OpenAiHttpOptions From(IOpenAiHttpSettings source)
        {
            if (source == null) return new OpenAiHttpOptions();

            bool useOpenAiCompatibleHttp = true;
            LlmExecutionMode executionMode = LlmExecutionMode.ClientOwnedApi;
            int maxRequests = 0;
            int maxPromptChars = 0;
            if (source is OpenAiHttpOptions options)
            {
                useOpenAiCompatibleHttp = options.UseOpenAiCompatibleHttp;
                executionMode = options.ExecutionMode;
                maxRequests = options.MaxRequestsPerSession;
                maxPromptChars = options.MaxPromptChars;
            }

            return new OpenAiHttpOptions
            {
                UseOpenAiCompatibleHttp = useOpenAiCompatibleHttp,
                ExecutionMode = executionMode,
                ApiBaseUrl = source.ApiBaseUrl,
                ApiKey = source.ApiKey,
                AuthorizationHeader = source.AuthorizationHeader,
                Model = source.Model,
                SupportsVision = source.SupportsVision,
                VisionSupportResolver = (source as OpenAiHttpOptions)?.VisionSupportResolver,
                Temperature = source.TemperatureOverride ?? source.Temperature,
                OverrideTemperature = source.TemperatureOverride.HasValue,
                RequestTimeoutSeconds = source.RequestTimeoutSeconds,
                ResponseWaitTimeoutSeconds = source.ResponseWaitTimeoutSeconds,
                MaxTokens = source.MaxTokensOverride ?? source.MaxTokens,
                OverrideMaxTokens = source.MaxTokensOverride.HasValue,
                ExtraBodyJson = source.ExtraBodyJson,
                ReasoningMode = source.ReasoningMode,
                ReasoningEffort = source.ReasoningEffort,
                ReasoningDialect = source.ReasoningDialect,
                ApiSurface = source.ApiSurface,
                RequestCompatibility = (source as OpenAiHttpOptions)?.RequestCompatibility,
                ManagedToolChannel = (source as OpenAiHttpOptions)?.ManagedToolChannel,
                UseAdvisedModelOnSurfaceFallback = source.UseAdvisedModelOnSurfaceFallback,
                SurfaceFallbackModelList = source.UseAdvisedModelOnSurfaceFallback ? source.ListSurfaceFallbackModelsAsync : null,

                DeclaredApiSurface = source.DeclaredApiSurface,
                AnthropicPromptCache = source.AnthropicPromptCache,
                ThinkingBudgetTokens = source.ThinkingBudgetTokens,
                MaxRequestsPerSession = maxRequests,
                MaxPromptChars = maxPromptChars,
                LogLlmInput = source.LogLlmInput,
                LogLlmOutput = source.LogLlmOutput,
                EnableHttpDebugLogging = source.EnableHttpDebugLogging,
                HeaderProvider = source.HeaderProvider
            };
        }
    }

    /// <summary>
    /// Safe, deterministic helpers for provider-specific fields in an OpenAI-compatible request body.
    /// </summary>
    /// <remarks>
    /// Values use <see cref="JToken"/> so nested objects and arrays work without reflection or <c>dynamic</c>.
    /// CoreAI-owned structural fields are rejected. Typed request settings take precedence over raw
    /// values only for the fields emitted by that request.
    /// </remarks>
    public static class OpenAiProviderBodyParameters
    {
        private static readonly HashSet<string> ReservedKeys = new(comparer: StringComparer.OrdinalIgnoreCase)
        {
            "messages",
            "model",
            "stream",
            "stream_options",
            "tools",
            "tool_choice"
        };

        /// <summary>
        /// Returns compact, recursively key-sorted JSON with <paramref name="key"/> set to
        /// <paramref name="value"/>. C# <see langword="null"/> removes the key; use
        /// <see cref="JValue.CreateNull"/> to send JSON <c>null</c>.
        /// </summary>
        /// <example>
        /// <code>
        /// options.SetProviderBodyParameter("provider", new JObject
        /// {
        ///     ["order"] = new JArray("cloudflare/fp8"),
        ///     ["allow_fallbacks"] = false
        /// });
        /// options.SetProviderBodyParameter("session_id", "coreai-teacher-v3");
        /// </code>
        /// </example>
        /// <exception cref="ArgumentException">
        /// The key is empty/reserved, or the existing JSON is not one valid object without duplicate keys.
        /// Exception text never includes parameter values or the existing JSON body.
        /// </exception>
        public static string Set(string extraBodyJson, string key, JToken value)
        {
            ValidateWritableKey(key: key);
            JObject root = ParseObject(json: extraBodyJson);

            if (value == null)
                root.Remove(propertyName: key);
            else
                root[propertyName: key] = value.DeepClone();

            return SortRecursively(token: root).ToString(formatting: Formatting.None);
        }

        /// <summary>Returns compact, recursively key-sorted JSON with <paramref name="key"/> removed.</summary>
        public static string Remove(string extraBodyJson, string key)
        {
            ValidateWritableKey(key: key);
            JObject root = ParseObject(json: extraBodyJson);
            root.Remove(propertyName: key);
            return SortRecursively(token: root).ToString(formatting: Formatting.None);
        }

        /// <summary>
        /// Validates and normalizes arbitrary provider-body JSON. CoreAI-owned keys are intentionally allowed
        /// here because this method also validates the legacy raw escape hatch.
        /// </summary>
        public static string NormalizeRawJson(string extraBodyJson)
        {
            return SortRecursively(token: ParseObject(json: extraBodyJson)).ToString(formatting: Formatting.None);
        }

        /// <summary>Returns whether <paramref name="key"/> is constructed and controlled by CoreAI.</summary>
        public static bool IsReserved(string key)
        {
            return !string.IsNullOrWhiteSpace(value: key) && ReservedKeys.Contains(item: key.Trim());
        }

        private static void ValidateWritableKey(string key)
        {
            if (string.IsNullOrWhiteSpace(value: key))
                throw new ArgumentException(message: "Provider body parameter key must be non-empty.",
                    paramName: nameof(key));

            string trimmed = key.Trim();
            if (!string.Equals(a: key, b: trimmed, comparisonType: StringComparison.Ordinal))
                throw new ArgumentException(
                    message: "Provider body parameter key must not have surrounding whitespace.",
                    paramName: nameof(key));

            if (ReservedKeys.Contains(item: key))
                throw new ArgumentException(
                    message: $"Provider body parameter key '{SafeKeyForMessage(key: key)}' is controlled by CoreAI. " +
                             "Use the corresponding CoreAI setting instead.",
                    paramName: nameof(key));
        }

        private static JObject ParseObject(string json)
        {
            if (string.IsNullOrWhiteSpace(value: json)) return new JObject();

            try
            {
                JsonLoadSettings loadSettings = new()
                {
                    DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                    CommentHandling = CommentHandling.Ignore,
                    LineInfoHandling = LineInfoHandling.Ignore
                };
                return JObject.Parse(json: json, settings: loadSettings);
            }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
            {
                throw new ArgumentException(
                    message: "ExtraBodyJson must be one valid JSON object without duplicate property names.",
                    paramName: nameof(json));
            }
        }

        private static JToken SortRecursively(JToken token)
        {
            if (token is JObject obj)
            {
                List<JProperty> properties = new(collection: obj.Properties());
                properties.Sort((left, right) => string.CompareOrdinal(strA: left.Name, strB: right.Name));
                JObject sorted = new();
                foreach (JProperty property in properties)
                    sorted.Add(propertyName: property.Name, value: SortRecursively(token: property.Value));

                return sorted;
            }

            if (token is JArray array)
            {
                JArray sorted = new();
                foreach (JToken item in array) sorted.Add(item: SortRecursively(token: item));

                return sorted;
            }

            return token.DeepClone();
        }

        private static string SafeKeyForMessage(string key)
        {
            const int maxLength = 64;
            char[] chars = key.Length > maxLength
                ? key.Substring(startIndex: 0, length: maxLength).ToCharArray()
                : key.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (char.IsControl(c: chars[i]))
                    chars[i] = '?';

            return new string(value: chars) + (key.Length > maxLength ? "..." : "");
        }
    }
}
