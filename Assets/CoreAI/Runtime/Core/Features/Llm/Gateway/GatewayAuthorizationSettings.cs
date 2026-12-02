#if COREAI_LLM
#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using CoreAI.Ai;

namespace CoreAI.Infrastructure.Llm.Gateway
{
    /// <summary>Explicit scoped identity; null intentionally disables legacy global identity lookup.</summary>
    public interface IOpenAiAuthContextSettings
    {
        ILlmAuthContextProvider? AuthContextProvider { get; }
    }

    /// <summary>Scopes dynamic auth and logical-request headers without changing endpoint settings.</summary>
    public sealed class GatewayAuthorizationSettings : IOpenAiHttpSettings, IOpenAiAuthContextSettings
    {
        private readonly IOpenAiHttpSettings _inner;
        private readonly SnapshotHeaderProvider _headers;

        public GatewayAuthorizationSettings(IOpenAiHttpSettings inner,
            ILlmAuthContextProvider? authContextProvider, IRequestHeaderProvider? headerProvider = null)
        {
            _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
            if (!string.IsNullOrWhiteSpace(value: inner.ApiKey))
                throw new ArgumentException(message: "Gateway settings must not contain a provider API key.",
                    paramName: nameof(inner));

            AuthContextProvider = authContextProvider;
            _headers = new SnapshotHeaderProvider(endpoint: inner.HeaderProvider, host: headerProvider,
                () => inner.Model);
        }

        public ILlmAuthContextProvider? AuthContextProvider { get; }
        public string ApiBaseUrl => _inner.ApiBaseUrl;
        public string ApiKey => "";

        public string AuthorizationHeader => !string.IsNullOrWhiteSpace(value: _inner.AuthorizationHeader)
            ? _inner.AuthorizationHeader
            : AuthContextProvider?.GetAuthorizationHeader() ?? "";

        public LlmExecutionMode ExecutionMode => LlmExecutionMode.ServerManagedApi;
        public string Model => _headers.ActiveModel ?? _inner.Model;
        public float Temperature => _inner.Temperature;
        public float? TemperatureOverride => _inner.TemperatureOverride;
        public int RequestTimeoutSeconds => _inner.RequestTimeoutSeconds;
        public int? ResponseWaitTimeoutSeconds => _inner.ResponseWaitTimeoutSeconds;
        public int MaxTokens => _inner.MaxTokens;
        public int? MaxTokensOverride => _inner.MaxTokensOverride;
        public LlmReasoningEffort ReasoningEffort => _inner.ReasoningEffort;
        public LlmReasoningDialect ReasoningDialect => _inner.ReasoningDialect;
        public LlmApiSurface ApiSurface => _inner.ApiSurface;
        public LlmApiSurface DeclaredApiSurface => _inner.DeclaredApiSurface;
        public AnthropicPromptCache AnthropicPromptCache => _inner.AnthropicPromptCache;
        public string ExtraBodyJson => _inner.ExtraBodyJson;
        public LlmReasoningMode ReasoningMode => _inner.ReasoningMode;
        public int ThinkingBudgetTokens => _inner.ThinkingBudgetTokens;
        public bool LogLlmInput => _inner.LogLlmInput;
        public bool LogLlmOutput => _inner.LogLlmOutput;
        public bool EnableHttpDebugLogging => _inner.EnableHttpDebugLogging;
        public IRequestHeaderProvider HeaderProvider => _headers;

        /// <summary>Captures custom headers once; auth remains dynamic across a credential refresh.</summary>
        public IDisposable BeginRequest(GatewayRequestContext context)
        {
            return _headers.Begin(context: context);
        }

        private sealed class SnapshotHeaderProvider : IRequestHeaderProvider
        {
            private readonly IRequestHeaderProvider? _endpoint;
            private readonly IRequestHeaderProvider? _host;
            private readonly Func<string> _model;
            private readonly AsyncLocal<HeaderSnapshot?> _current = new();

            private static readonly HashSet<string> Reserved = new(
                comparer: StringComparer.OrdinalIgnoreCase)
            {
                "Authorization", "Content-Type", "Idempotency-Key", "X-Request-Id"
            };

            public SnapshotHeaderProvider(IRequestHeaderProvider? endpoint, IRequestHeaderProvider? host,
                Func<string> model)
            {
                _endpoint = endpoint;
                _host = host;
                _model = model;
            }

            public string? ActiveModel => _current.Value?.Model;

            public IReadOnlyList<KeyValuePair<string, string>> GetHeaders()
            {
                return RequireSnapshot().Headers;
            }

            public string IdempotencyKey => RequireSnapshot().IdempotencyKey;
            public string RequestId => RequireSnapshot().RequestId;

            public IDisposable Begin(GatewayRequestContext context)
            {
                if (context == null) throw new ArgumentNullException(paramName: nameof(context));
                HeaderSnapshot? previous = _current.Value;
                ProviderSnapshot endpoint = Capture(source: _endpoint);
                ProviderSnapshot host = ReferenceEquals(objA: _endpoint, objB: _host)
                    ? endpoint
                    : Capture(source: _host);
                List<KeyValuePair<string, string>> headers = new();
                Add(destination: headers, source: endpoint.Headers);
                if (!ReferenceEquals(objA: _endpoint, objB: _host)) Add(destination: headers, source: host.Headers);
                _current.Value = new HeaderSnapshot(headers: headers.AsReadOnly(),
                    idempotencyKey: First(first: context.Request.IdempotencyKey, second: endpoint.IdempotencyKey,
                        third: host.IdempotencyKey),
                    requestId: First(first: context.Request.TraceId, second: endpoint.RequestId, third: host.RequestId),
                    model: (_model() ?? "").Trim());
                return new RestoreScope(owner: this, previous: previous);
            }

            private static ProviderSnapshot Capture(IRequestHeaderProvider? source)
            {
                return source == null
                    ? new ProviderSnapshot(headers: null, idempotencyKey: "", requestId: "")
                    : new ProviderSnapshot(headers: source.GetHeaders(), idempotencyKey: source.IdempotencyKey,
                        requestId: source.RequestId);
            }

            private HeaderSnapshot RequireSnapshot()
            {
                return _current.Value ??
                       throw new InvalidOperationException(
                           message: "Gateway headers require an active logical request.");
            }

            private static string First(string? first, string? second, string? third)
            {
                return !string.IsNullOrWhiteSpace(value: first) ? first :
                    !string.IsNullOrWhiteSpace(value: second) ? second :
                    !string.IsNullOrWhiteSpace(value: third) ? third : Guid.NewGuid().ToString(format: "N");
            }

            private static void Add(List<KeyValuePair<string, string>> destination,
                IReadOnlyList<KeyValuePair<string, string>>? source)
            {
                if (source == null) return;
                foreach (KeyValuePair<string, string> header in source)
                {
                    string name = header.Key?.Trim() ?? "";
                    if (name.Length == 0 || Reserved.Contains(item: name)) continue;
                    bool duplicate = destination.Exists(existing =>
                        string.Equals(a: existing.Key, b: name, comparisonType: StringComparison.OrdinalIgnoreCase));
                    if (!duplicate)
                        destination.Add(item: new KeyValuePair<string, string>(key: name, value: header.Value ?? ""));
                }
            }

            private sealed class HeaderSnapshot
            {
                public HeaderSnapshot(IReadOnlyList<KeyValuePair<string, string>> headers,
                    string idempotencyKey, string requestId, string model)
                {
                    Headers = headers;
                    IdempotencyKey = idempotencyKey;
                    RequestId = requestId;
                    Model = model;
                }

                public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }
                public string IdempotencyKey { get; }
                public string RequestId { get; }
                public string Model { get; }
            }

            private sealed class ProviderSnapshot
            {
                public ProviderSnapshot(IReadOnlyList<KeyValuePair<string, string>>? headers,
                    string idempotencyKey, string requestId)
                {
                    Headers = headers;
                    IdempotencyKey = idempotencyKey;
                    RequestId = requestId;
                }

                public IReadOnlyList<KeyValuePair<string, string>>? Headers { get; }
                public string IdempotencyKey { get; }
                public string RequestId { get; }
            }

            private sealed class RestoreScope : IDisposable
            {
                private readonly SnapshotHeaderProvider _owner;
                private readonly HeaderSnapshot? _previous;
                private int _disposed;

                public RestoreScope(SnapshotHeaderProvider owner, HeaderSnapshot? previous)
                {
                    _owner = owner;
                    _previous = previous;
                }

                public void Dispose()
                {
                    if (Interlocked.Exchange(location1: ref _disposed, value: 1) == 0)
                        _owner._current.Value = _previous;
                }
            }
        }
    }
}
#endif
