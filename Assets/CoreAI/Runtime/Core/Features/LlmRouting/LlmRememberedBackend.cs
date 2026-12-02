using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Ai
{
    /// <summary>
    /// The model server a player chose and tested, kept on the device so the next start uses it without a click:
    /// the execution mode, the base URL, the model and reasoning. Keys are held separately in optional
    /// device-local credential storage. A server without an available key is tried keyless on the next turn.
    /// </summary>
    public sealed class LlmRememberedBackend
    {
        /// <summary>Version of the stored shape.</summary>
        public const int CurrentSchemaVersion = 1;

        /// <summary>An HTTP execution mode: ClientOwnedApi, ClientLimited or ServerManagedApi.</summary>
        public LlmExecutionMode Mode { get; set; } = LlmExecutionMode.ClientOwnedApi;

        /// <summary>OpenAI-compatible base URL.</summary>
        public string BaseUrl { get; set; } = "";

        /// <summary>Model name.</summary>
        public string Model { get; set; } = "";

        /// <summary>The player's reasoning choice; older files use the provider default.</summary>
        public LlmReasoningEffort Thinking { get; set; } = LlmReasoningEffort.Default;

        /// <summary>True when the test that chose this server sent an API key.</summary>
        public bool NeedsKey { get; set; }

        public float? Temperature { get; set; }
        public bool? OverrideTemperature { get; set; }
        public int? MaxTokens { get; set; }
        public int? RequestTimeoutSeconds { get; set; }

        /// <summary>True when <paramref name="mode"/> is one a remembered server may use.</summary>
        public static bool IsHttpMode(LlmExecutionMode mode)
        {
            return mode == LlmExecutionMode.ClientOwnedApi || mode == LlmExecutionMode.ClientLimited ||
                   mode == LlmExecutionMode.ServerManagedApi;
        }

        /// <summary>True when the mode is an HTTP mode, the base URL a valid web address and a model is named.</summary>
        public bool IsValid()
        {
            return IsHttpMode(mode: Mode) && !string.IsNullOrWhiteSpace(value: Model) &&
                   LlmConnectionCheck.TryValidateBaseUrl(baseUrl: BaseUrl, uri: out _, problem: out _, message: out _);
        }

        /// <summary>The stored JSON; it has no field for a key.</summary>
        public string ToJson()
        {
            JObject json = new()
            {
                [propertyName: "schemaVersion"] = CurrentSchemaVersion,
                [propertyName: "mode"] = Mode.ToString(),
                [propertyName: "baseUrl"] = BaseUrl ?? "",
                [propertyName: "model"] = Model ?? "",
                [propertyName: "thinking"] = Thinking.ToString(),
                [propertyName: "needsKey"] = NeedsKey,
                [propertyName: "temperature"] = Temperature,
                [propertyName: "overrideTemperature"] = OverrideTemperature,
                [propertyName: "maxTokens"] = MaxTokens,
                [propertyName: "requestTimeoutSeconds"] = RequestTimeoutSeconds
            };
            return json.ToString(formatting: Formatting.Indented);
        }

        /// <summary>
        /// Reads what <see cref="ToJson"/> wrote. False for an empty or broken file, another schema version, or a
        /// value that is not <see cref="IsValid"/>; any other field (a key someone added by hand) is ignored.
        /// </summary>
        public static bool TryParse(string json, out LlmRememberedBackend backend)
        {
            backend = null;
            if (string.IsNullOrWhiteSpace(value: json)) return false;

            try
            {
                if (JToken.Parse(json: json) is not JObject root ||
                    root.Value<int?>(key: "schemaVersion") != CurrentSchemaVersion ||
                    !Enum.TryParse(value: root.Value<string>(key: "mode") ?? "", ignoreCase: false,
                        result: out LlmExecutionMode mode))
                    return false;

                LlmRememberedBackend parsed = new()
                {
                    Mode = mode,
                    BaseUrl = LlmConnectionCheck.NormalizeBaseUrl(baseUrl: root.Value<string>(key: "baseUrl")),
                    Model = (root.Value<string>(key: "model") ?? "").Trim(),
                    NeedsKey = root.Value<bool?>(key: "needsKey") ?? false,
                    Temperature = root.Value<float?>(key: "temperature"),
                    OverrideTemperature = root.Value<bool?>(key: "overrideTemperature"),
                    MaxTokens = root.Value<int?>(key: "maxTokens"),
                    RequestTimeoutSeconds = root.Value<int?>(key: "requestTimeoutSeconds")
                };
                if (Enum.TryParse(value: root.Value<string>(key: "thinking"),
                        result: out LlmReasoningEffort thinking) &&
                    Enum.IsDefined(enumType: typeof(LlmReasoningEffort), value: thinking)) parsed.Thinking = thinking;
                if (!parsed.IsValid()) return false;

                backend = parsed;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
            catch (FormatException)
            {
                return false;
            }
            catch (InvalidCastException)
            {
                return false;
            }
        }
    }

    /// <summary>Where a <see cref="LlmRememberedBackend"/> is kept between starts.</summary>
    public interface ILlmRememberedBackendStore
    {
        /// <summary>The remembered server; false when there is none or it cannot be read.</summary>
        bool TryLoad(out LlmRememberedBackend backend);

        /// <summary>
        /// Keeps <paramref name="backend"/>. True when it will survive a restart (in a browser: the page's storage is
        /// armed); false when it was kept for this run only.
        /// </summary>
        bool Save(LlmRememberedBackend backend);

        /// <summary>Forgets the remembered server.</summary>
        void Clear();
    }

    /// <summary>An <see cref="ILlmRememberedBackendStore"/> in memory: for tests and hosts without storage.</summary>
    public sealed class InMemoryLlmRememberedBackendStore : ILlmRememberedBackendStore
    {
        private string _json = "";

        /// <summary>What <see cref="Save"/> answers.</summary>
        public bool Durable { get; set; } = true;

        /// <summary>The JSON kept now; empty when nothing is remembered.</summary>
        public string Json => _json;

        /// <inheritdoc />
        public bool TryLoad(out LlmRememberedBackend backend)
        {
            return LlmRememberedBackend.TryParse(json: _json, backend: out backend);
        }

        /// <inheritdoc />
        public bool Save(LlmRememberedBackend backend)
        {
            if (backend == null) throw new ArgumentNullException(paramName: nameof(backend));

            _json = backend.ToJson();
            return Durable;
        }

        /// <inheritdoc />
        public void Clear()
        {
            _json = "";
        }
    }
}
