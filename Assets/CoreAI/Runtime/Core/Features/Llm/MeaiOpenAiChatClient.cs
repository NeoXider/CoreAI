#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Diagnostics;
using CoreAI.Logging;
using CoreAI.Infrastructure.Llm.Gateway;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using AgentRequestJournalScope = CoreAI.Diagnostics.AgentRequestJournalScope;
using AgentRequestRecorder = CoreAI.Diagnostics.AgentRequestRecorder;

namespace CoreAI.Infrastructure.Llm
{
#if UNITY_EDITOR
    /// <summary>Unity Editor only: when set, <see cref="MeaiOpenAiChatClient"/> uses this factory for HTTP instead of <c>new HttpClient()</c> (EditMode tests with <see cref="HttpMessageHandler"/> mocks).</summary>
    public static class MeaiOpenAiChatClientEditorTestHooks
    {
        /// <summary>Must be cleared in test teardown.</summary>
        public static Func<HttpClient> HttpClientFactory { get; set; }
    }
#endif

    /// <summary>
    /// Stable marker keys placed inside a tool call's arguments dictionary when the streamed
    /// argument JSON could not be parsed (malformed/truncated). Both the streaming accumulator that
    /// emits the markers and <see cref="ToolExecutionPolicy"/> that detects them reference these
    /// shared constants so the contract stays in sync across the assembly.
    /// </summary>
    public static class ToolCallArgumentMarkers
    {
        /// <summary>Marker key carrying the raw argument string when it failed to parse as JSON.</summary>
        public const string RawArgumentsKey = "__raw_arguments";

        /// <summary>Marker key (boolean <c>true</c>) set when the accumulated arguments could not be parsed as JSON.</summary>
        public const string ParseErrorKey = "__parse_error";
    }

    /// <summary>
    /// MEAI <see cref="MEAI.IChatClient"/> for OpenAI-compatible HTTP APIs.
    /// Uses <see cref="IOpenAiHttpTransport"/> (default <see cref="HttpClientOpenAiTransport"/> outside WebGL player;
    /// WebGL uses <c>UnityWebRequest</c> from CoreAI.Source). Continuations preserve sync context when present.
    /// <para>
    /// <see cref="OpenAiApiSurfaceResolver"/> selects Chat Completions, Responses or Anthropic Messages.
    /// All surfaces map onto the same MEAI
    /// updates, tool calls, usage and finish reasons, so the tool loops above this client do not know which ran.
    /// </para>
    /// <para>
    /// WHY this exists next to the official <c>Microsoft.Extensions.AI.OpenAI</c> adapter: WebGL has no
    /// <c>System.Net.Http</c>, so the transport must be pluggable (<see cref="IOpenAiHttpTransport"/>)
    /// and the <c>HttpClient</c> constructor here is compiled out on WebGL players. The official adapter
    /// owns its own <c>HttpClient</c> and pulls in the OpenAI SDK plus <c>System.ClientModel</c>, none of
    /// it verified for WebGL, and it has no seam for the SSE-less fallback that replays a full response
    /// as updates. This is a transport boundary, not a duplicate of MEAI's contracts: the messages,
    /// contents, tool declarations, usage and finish reasons crossing it are all native MEAI types.
    /// </para>
    /// </summary>
    public sealed partial class MeaiOpenAiChatClient : MEAI.IChatClient, IDisposable
    {
        private readonly IOpenAiHttpSettings _settings;
        internal IOpenAiHttpSettings RequestSettings => _settings;
        private int _typedBodyConflictWarned;
        private static readonly object CapabilityGate = new();

        private static readonly Dictionary<string, Dictionary<string, string>> SessionCapabilities =
            new(comparer: StringComparer.Ordinal);

        internal static void ResetSessionCapabilities()
        {
            lock (CapabilityGate)
            {
                SessionCapabilities.Clear();
            }

            OpenAiApiSurfaceResolver.ResetLearned();
        }

        private string CapabilityId =>
            LlmReasoningDialectResolver.NormalizeBaseUrl(apiBaseUrl: _settings.ApiBaseUrl) + "\n" + _settings.Model;

        private OpenAiRequestCompatibility Compatibility => (_settings as OpenAiHttpOptions)?.RequestCompatibility;

        private bool TryReadCapability(string name, out string value)
        {
            OpenAiRequestCompatibility compatibility = Compatibility;
            if (compatibility != null) return compatibility.TryGet(name: name, value: out value);
            lock (CapabilityGate)
            {
                value = null;
                return SessionCapabilities.TryGetValue(key: CapabilityId, value: out Dictionary<string, string> settings) &&
                       settings.TryGetValue(key: name, value: out value);
            }
        }

        private bool RememberCapability(string name, string value)
        {
            OpenAiRequestCompatibility compatibility = Compatibility;
            if (compatibility != null) return compatibility.Remember(name: name, value: value ?? "");
            lock (CapabilityGate)
            {
                if (!SessionCapabilities.TryGetValue(key: CapabilityId, value: out Dictionary<string, string> settings))
                    SessionCapabilities[key: CapabilityId] = settings = new Dictionary<string, string>(comparer: StringComparer.Ordinal);
                if (settings.TryGetValue(key: name, value: out string previous) && previous == value) return false;
                settings[key: name] = value;
                return true;
            }
        }

        private readonly IOpenAiHttpTransport _transport;
        private readonly bool _supportsNativeToolCalling;
        private bool SupportsNativeToolsOn(LlmApiSurface surface) =>
            (_settings as OpenAiHttpOptions)?.SupportsNativeTools(fallback: _supportsNativeToolCalling, surface: surface)
            ?? _supportsNativeToolCalling;

        private static bool IsModelOutput(MEAI.AIContent content) =>
            content is MEAI.TextContent { Text: { Length: > 0 } } or MEAI.FunctionCallContent;
        private readonly ILog _log;
        private readonly ILlmAsyncMarshaler? _asyncMarshaler;

        /// <summary>
        /// Host-wide delay source used when a client was built without an explicit marshaler (every
        /// static factory path, including hot-swapped endpoints). The Unity pipeline sets it to the
        /// player-loop marshaler at composition time; portable hosts leave it null and use
        /// <see cref="Task.Delay"/>. WHY: on WebGL a <see cref="Task.Delay"/> never completes, which
        /// turned a single retryable 503 into a dead wait in the browser.
        /// </summary>
        public static ILlmAsyncMarshaler? DefaultAsyncMarshaler { get; set; }

        /// <summary>Per-client monotonic clock seam for deterministic timeout regression fixtures.</summary>
        internal Func<double> MonotonicSeconds { get; set; } =
            () => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

        /// <summary>
        /// Extra attempts after a transient HTTP failure (429/408/5xx) before the request gives up:
        /// the streamed path then falls back to ONE non-streaming completion, and only if that also
        /// fails does the typed error surface - "request → retry → fallback request → error".
        /// The Retry-After header is honored when present, else 2s backoff.
        /// Internal setter is a test hook (InternalsVisibleTo CoreAI.Tests).
        /// </summary>
        internal static int RateLimitMaxRetries { get; set; } = 1;

        /// <summary>Transient HTTP statuses worth retrying: 408 timeout, 429 rate limit, any 5xx.</summary>
        private static bool IsRetryableHttpStatus(int status)
        {
            return status == 408 || status == 429 || (status >= 500 && status < 600);
        }

        /// <summary>
        /// Backoff before a rate-limit retry: Retry-After header when present, else a retry window
        /// parsed from the error body ("Please try again in 14.017s" - Groq puts it there, and on
        /// WebGL the Retry-After header is invisible to fetch unless CORS exposes it), else
        /// 2s * retry index. Capped at 20s so one retry can actually clear a typical TPM window
        /// instead of guaranteed-failing into it.
        /// </summary>
        private static int ResolveRateLimitBackoffMs(
            IReadOnlyDictionary<string, IEnumerable<string>> headers, int retryIndex, string errorBody = null)
        {
            const int capMs = 20000;
            string retryAfter = TryGetHeaderFirstValue(headers: headers, name: "Retry-After");
            if (!string.IsNullOrWhiteSpace(value: retryAfter) &&
                double.TryParse(s: retryAfter, style: System.Globalization.NumberStyles.Float,
                    provider: System.Globalization.CultureInfo.InvariantCulture, result: out double seconds) &&
                seconds > 0)
                return (int)Math.Min(val1: capMs, val2: seconds * 1000);

            double? bodySeconds = TryParseRetryWindowSecondsFromBody(errorBody: errorBody);
            if (bodySeconds.HasValue)
                // WHY: +250ms margin: providers report the window with sub-second precision and a retry
                // landing exactly on the boundary still gets rejected.
                return (int)Math.Min(val1: capMs, val2: bodySeconds.Value * 1000 + 250);

            return Math.Min(val1: capMs, val2: 2000 * Math.Max(val1: 1, val2: retryIndex));
        }

        /// <summary>
        /// Extracts a retry window from a rate-limit error body, e.g. Groq's
        /// "Please try again in 14.0175s" or "try again in 2m3.5s". Returns null when absent.
        /// </summary>
        internal static double? TryParseRetryWindowSecondsFromBody(string errorBody)
        {
            if (string.IsNullOrEmpty(value: errorBody)) return null;

            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(
                input: errorBody,
                pattern: @"try again in\s+(?:(\d+)m)?(\d+(?:\.\d+)?)s",
                options: System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return null;

            double total = 0;
            if (m.Groups[groupnum: 1].Success &&
                int.TryParse(s: m.Groups[groupnum: 1].Value, result: out int minutes))
                total += minutes * 60;

            if (double.TryParse(s: m.Groups[groupnum: 2].Value, style: System.Globalization.NumberStyles.Float,
                    provider: System.Globalization.CultureInfo.InvariantCulture, result: out double secs))
                total += secs;

            return total > 0 ? total : (double?)null;
        }

        public MeaiOpenAiChatClient(IOpenAiHttpSettings settings, IOpenAiHttpTransport transport, ILog? log = null)
            : this(settings: settings, transport: transport, log: log, asyncMarshaler: null)
        {
        }

        /// <summary>
        /// Creates the client with a host delay source. Unity hosts pass their player-loop marshaler so
        /// retry backoffs and the stream idle timeout never depend on <see cref="Task.Delay"/>, which
        /// has no timer thread on the single-threaded WebGL runtime and therefore never completes there.
        /// </summary>
        public MeaiOpenAiChatClient(IOpenAiHttpSettings settings, IOpenAiHttpTransport transport, ILog? log,
            ILlmAsyncMarshaler? asyncMarshaler)
            : this(settings: settings, transport: transport, supportsNativeToolCalling: true, log: log,
                asyncMarshaler: asyncMarshaler)
        {
        }

        /// <summary>
        /// Creates an HTTP endpoint adapter with an explicit native tool-channel capability. The older
        /// generic OpenAI constructors retain their native protocol contract. False strips native tool
        /// fields from the final wire payload, including fields injected by provider-specific options.
        /// </summary>
        public MeaiOpenAiChatClient(IOpenAiHttpSettings settings, IOpenAiHttpTransport transport,
            bool supportsNativeToolCalling, ILog? log = null, ILlmAsyncMarshaler? asyncMarshaler = null)
        {
            _settings = settings ?? throw new ArgumentNullException(paramName: nameof(settings));
            _supportsNativeToolCalling = supportsNativeToolCalling;
            _transport = transport ?? throw new ArgumentNullException(paramName: nameof(transport));
            _log = log ?? Log.Instance;
            _asyncMarshaler = asyncMarshaler;
        }

#if !UNITY_WEBGL || UNITY_EDITOR
        public MeaiOpenAiChatClient(IOpenAiHttpSettings settings, ILog? log = null)
            : this(settings: settings, transport: new HttpClientOpenAiTransport(), log: log)
        {
        }
#endif

        /// <summary>
        /// Writes the <c>model</c> field of an OpenAI-compatible request body, or deliberately leaves it out.
        /// <para>
        /// Under <see cref="LlmExecutionMode.ServerManagedApi"/> the backend owns the model choice, so an
        /// empty client-side name is a valid configuration and the field is omitted — the server decides.
        /// In every other mode an empty name is a configuration error and fails loudly: substituting a
        /// built-in default used to send traffic to a model nobody selected, and then reported that
        /// invented name in logs, usage history and token accounting.
        /// </para>
        /// </summary>
        /// <exception cref="LlmClientException">No model is configured for a client-owned backend.</exception>
        private static string RequestModel(Dictionary<string, object> body) =>
            body.TryGetValue(key: "model", value: out object model) ? model?.ToString() : null;

        private void AddRequestModel(Dictionary<string, object> reqBody, string model)
        {
            model = model?.Trim() ?? "";
            if (model.Length > 0)
            {
                reqBody[key: "model"] = model;
                return;
            }

            if (_settings.ExecutionMode == LlmExecutionMode.ServerManagedApi)
            {
                _log.Info(
                    message:
                    "MeaiOpenAiChatClient: no client-side model configured under ServerManagedApi - omitting 'model' from the request body so the backend picks it.",
                    tag: LogTag.Llm);
                return;
            }

            throw new LlmClientException(
                message:
                "No LLM model is configured. Set the model id on the CoreAI settings asset (or the HTTP profile), " +
                "or switch the execution mode to ServerManagedApi so the backend chooses the model.",
                errorCode: LlmErrorCode.InvalidRequest);
        }

        public Task<MEAI.ChatResponse> GetResponseAsync(
            IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LlmTransientRetryScope scope = LlmTransientRetryScope.Current;
            if (scope != null && !scope.IsProviderAttempt)
            {
                // WHY: Claim retry ownership before the tool loop can translate an exhausted exception into a result.
                scope.Session.ProviderRequestHandled = true;
                return GetOwnedResponseAsync(messages: chatMessages, options: options, session: scope.Session,
                    cancellationToken: cancellationToken);
            }

            return GetResponseCoreAsync(chatMessages: chatMessages, options: options,
                transientHttpRetries: RateLimitMaxRetries, cancellationToken: cancellationToken);
        }

        private async Task<MEAI.ChatResponse> GetOwnedResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
            MEAI.ChatOptions options, LlmProviderRetrySession session, CancellationToken cancellationToken)
        {
            ProviderRequestAdapter adapter = new(client: this, messages: messages, options: options);
            RetryingStreamingLlmClientDecorator owner = session.CreateOwner(arg: adapter);
            await owner.CompleteAsync(request: ProviderRetryRequest(session: session, options: options),
                cancellationToken: cancellationToken);
            return adapter.Response;
        }

        private static LlmCompletionRequest ProviderRetryRequest(LlmProviderRetrySession session,
            MEAI.ChatOptions options)
        {
            return new LlmCompletionRequest
            {
                Progress = session.Request?.Progress,
                ProviderResponseState =
                    GetProviderResponseState(options: options) ?? session.Request?.ProviderResponseState
            };
        }

        /// <summary>Lossless MEAI boundary adapter; retry execution remains in the existing completion decorator.</summary>
        private sealed class ProviderRequestAdapter : ILlmClient
        {
            private readonly MeaiOpenAiChatClient _client;
            private readonly List<MEAI.ChatMessage> _messages;
            private readonly MEAI.ChatOptions _options;
            private readonly ResponseWaitBudget _timeoutBudget;
            internal MEAI.ChatResponse Response;
            internal MEAI.ChatResponseUpdate Update;
            internal LlmStreamChunk MappedChunk;
            internal Exception LastFailure;

            internal ProviderRequestAdapter(MeaiOpenAiChatClient client, IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options)
            {
                _client = client;
                _messages = messages.ToList();
                _options = options;
                _timeoutBudget = client.CreateTimeoutBudget(options: options);
            }

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                _timeoutBudget.ResetResponseWait();
                Response = await _client.GetResponseCoreAsync(chatMessages: _messages, options: _options,
                    transientHttpRetries: 0, cancellationToken: cancellationToken,
                    timeoutBudget: _timeoutBudget);
                return new LlmCompletionResult { Ok = true };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                LastFailure = null;
                _timeoutBudget.ResetResponseWait();
                await using IAsyncEnumerator<MEAI.ChatResponseUpdate> enumerator = _client
                    .GetStreamingResponseCoreAsync(chatMessages: _messages, options: _options,
                        cancellationToken: cancellationToken, timeoutBudget: _timeoutBudget)
                    .GetAsyncEnumerator(cancellationToken: cancellationToken);
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync();
                    }
                    catch (Exception exception)
                    {
                        LastFailure = exception;
                        throw;
                    }

                    if (!hasNext) break;
                    Update = enumerator.Current;
                    MappedChunk = new LlmStreamChunk
                    {
                        Text = Update?.Text,
                        ReasoningText = Update == null
                            ? ""
                            : string.Concat(values: Update.Contents.OfType<MEAI.TextReasoningContent>()
                                .Select(part => part.Text)),
                        ExecutedToolCalls = Update?.Contents.Any(part => part is MEAI.FunctionCallContent) == true
                            ? new[]
                            {
                                new LlmToolCallTrace(name: "provider_tool_call", success: true, durationMs: 0,
                                    source: "native")
                            }
                            : Array.Empty<LlmToolCallTrace>()
                    };
                    yield return MappedChunk;
                }

                yield return new LlmStreamChunk { IsDone = true };
            }
        }

        /// <summary>
        /// Non-streaming completion with an explicit transient-HTTP retry budget. The public
        /// <see cref="GetResponseAsync"/> uses <see cref="RateLimitMaxRetries"/>; the streamed path's
        /// LAST-RESORT fallback passes 0 so the whole turn stays at
        /// "request → retry → one fallback request → typed error".
        /// </summary>
        private async Task<MEAI.ChatResponse> GetResponseCoreAsync(
            IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options,
            int transientHttpRetries,
            CancellationToken cancellationToken = default,
            ResponseWaitBudget timeoutBudget = null,
            AgentRequestRecorder recorder = null)
        {
            if (recorder != null)
                return await SendResponseAsync(chatMessages: chatMessages, options: options,
                    transientHttpRetries: transientHttpRetries, cancellationToken: cancellationToken,
                    timeoutBudget: timeoutBudget, recorder: recorder);

            AgentRequestRecorder owned = BeginJournalRecord(options: options, streaming: false);
            if (owned == null)
                return await SendResponseAsync(chatMessages: chatMessages, options: options,
                    transientHttpRetries: transientHttpRetries, cancellationToken: cancellationToken,
                    timeoutBudget: timeoutBudget, recorder: null);

            try
            {
                MEAI.ChatResponse response = await SendResponseAsync(chatMessages: chatMessages, options: options,
                    transientHttpRetries: transientHttpRetries, cancellationToken: cancellationToken,
                    timeoutBudget: timeoutBudget, recorder: owned);
                owned.Complete();
                return response;
            }
            catch (Exception exception)
            {
                owned.Fail(error: exception);
                throw;
            }
        }

        private async Task<MEAI.ChatResponse> SendResponseAsync(
            IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options,
            int transientHttpRetries,
            CancellationToken cancellationToken,
            ResponseWaitBudget timeoutBudget,
            AgentRequestRecorder recorder)
        {
            using SubAgentProviderBudget providerBudget = SubAgentProviderBudget.For(options: options);
            timeoutBudget ??= CreateTimeoutBudget(options: options);
            LlmProviderResponseState providerResponseState = GetProviderResponseState(options: options);
            List<MEAI.ChatMessage> msgs = chatMessages.ToList();
            OpenAiRequestCompatibility surfaceState = _settings.ApiSurface == LlmApiSurface.Auto
                ? OpenAiApiSurfaceResolver.SurfaceState(settings: _settings) : null;
            LlmApiSurface surface = OpenAiApiSurfaceResolver.ResolveEndpoint(setting: _settings.ApiSurface,
                declaredSurface: _settings.DeclaredApiSurface, compatibility: surfaceState);
            string model = SelectedRequestModel(surface: surface, surfaceState: surfaceState);
            surface = SelectRequestSurface(surface: surface, model: model, options: options, messages: msgs);
            string url = BuildRequestUrl(surface: surface);

            _log.Info(message: $"MeaiOpenAiChatClient: POST {ScrubDiagnosticContent(text: url)}", tag: LogTag.Llm);

            if (_settings.LogLlmInput)
            {
                _log.Info(message: "MeaiOpenAiChatClient: === LLM Input ===", tag: LogTag.Llm);
                foreach (MEAI.ChatMessage msg in msgs)
                {
                    // ChatMessage.Text IS the join of the message's TextContent parts and never returns
                    // null, so re-reading those parts here could only reproduce it. The one thing it
                    // cannot show is a message carrying no text at all (tool calls, images) - those get
                    // stringified so the log line is not blank.
                    string content = msg.Text;
                    if (content.Length == 0 && msg.Contents.Count > 0 &&
                        !msg.Contents.Any(part => part is MEAI.TextContent))
                        content = string.Join(separator: ", ", values: msg.Contents.Select(c => c.ToString()));

                    _log.Info(message: $"MeaiOpenAiChatClient: [{msg.Role}] {ScrubDiagnosticContent(text: content)}", tag: LogTag.Llm);
                }

                if (options?.Tools != null && options.Tools.Count > 0)
                {
                    _log.Info(message: $"MeaiOpenAiChatClient: Tools ({options.Tools.Count}):", tag: LogTag.Llm);
                    foreach (MEAI.AITool tool in options.Tools)
                        if (tool is MEAI.AIFunction af)
                            _log.Info(message: $"MeaiOpenAiChatClient:   - {af.Name}: {af.Description}",
                                tag: LogTag.Llm);
                }
            }

            Dictionary<string, object> reqBody =
                BuildRequestBody(msgs: msgs, options: options, streaming: false, surface: surface, model: model);

            string json = JsonConvert.SerializeObject(value: reqBody);

            if (_settings.EnableHttpDebugLogging)
                _log.Info(message: $"MeaiOpenAiChatClient: Request JSON={ScrubDiagnosticContent(text: json)}", tag: LogTag.Llm);

            const int transientLocalLlmReloadMaxAttempts = 10;
            int transientHttpRetriesLeft = transientHttpRetries;
            bool reasoningRetryUsed = false;
            int thinkingRepairSteps = 0;
            bool surfaceSwitchUsed = false;
            bool responsesRepairUsed = false;

            string responseJson = null;
            string credential = "";
            IReadOnlyList<string> privatePrompt = null;

            for (int attempt = 1; attempt <= transientLocalLlmReloadMaxAttempts; attempt++)
            {
                if (providerBudget != null)
                    await providerBudget.ReserveAsync(promptEstimate: EstimateBudgetPrompt(
                            body: reqBody, json: json, messages: msgs, options: options),
                        outputCap: ReadWireOutputCap(body: reqBody), cancellationToken: cancellationToken);
                providerResponseState?.ResetAttempt();
                int transportTimeoutSec = Math.Max(val1: 0, val2: _settings.RequestTimeoutSeconds);
                _log.Info(message: $"MeaiOpenAiChatClient: Timeout={transportTimeoutSec}s ({_transport.DebugLabel})",
                    tag: LogTag.Llm);

                try
                {
                    recorder?.Sending(apiSurface: SurfaceName(surface: surface), bodyJson: json,
                        effortSent: DescribeSentEffort(body: reqBody), streaming: false);
                    List<KeyValuePair<string, string>> headers = BuildTransportHeaders(url: url, surface: surface, acceptEventStream: false);
                    credential = RequestAuthorization(headers: headers);
                    OpenAiHttpPostResult postResult = await AwaitWithTimeoutBudgetAsync(
                        token => _transport.PostNonStreamingAsync(request: new OpenAiHttpPostRequest
                        {
                            Url = url,
                            JsonBody = json,
                            AcceptEventStream = false,
                            TransportTimeoutSeconds = transportTimeoutSec,
                            ResponseWaitTimeoutSeconds = timeoutBudget.ResponseWaitSeconds,
                            Headers = headers
                        }, cancellationToken: token), budget: timeoutBudget, cancellationToken: cancellationToken);

                    if (postResult.IsSuccessStatusCode)
                    {
                        providerResponseState?.RecordResponse();
                        recorder?.MarkFirstEvent();
                        responseJson = postResult.BodyText;
                        break;
                    }

                    string responseBody = AgentSessionRedaction.Scrub(text: postResult.BodyText, credential: credential,
                        echoedPrompt: privatePrompt ??= PromptTextForRedaction(messages: msgs));
                    string errorDetail = !string.IsNullOrEmpty(value: responseBody)
                        ? $"HTTP {postResult.StatusCode} | Body: {responseBody}"
                        : $"HTTP {postResult.StatusCode}";
                    LlmApiSurface rejectedSurface = surface;
                    if (TrySelectAlternateSurface(status: postResult.StatusCode, body: responseBody, surfaceState: surfaceState,
                            surface: ref surface, used: ref surfaceSwitchUsed))
                    {
                        string fallbackModel = await ResolveSurfaceFallbackModelAsync(surface: surface, model: model,
                            body: responseBody, cancellationToken: cancellationToken);
                        if (fallbackModel != null)
                        {
                            LogSurfaceRetry(surface: surface);
                            model = fallbackModel;
                            url = BuildRequestUrl(surface: surface);
                            reqBody = BuildRequestBody(msgs: msgs, options: options, streaming: false, surface: surface, model: model);
                            json = JsonConvert.SerializeObject(value: reqBody);
                            continue;
                        }
                        surface = rejectedSurface;
                    }

                    // WHY before the warning: a refused thinking shape is repaired and announced by one warning of its
                    // own, so the refusal itself is only an Info line.
                    if (surface != LlmApiSurface.AnthropicMessages &&
                        TryRepairRejectedThinking(status: postResult.StatusCode, body: responseBody, request: reqBody, steps: ref thinkingRepairSteps))
                    {
                        _log.Info(
                            message:
                            $"MeaiOpenAiChatClient: {FormatHttpErrorForLog(status: postResult.StatusCode, body: responseBody)}",
                            tag: LogTag.Llm);
                        json = JsonConvert.SerializeObject(value: reqBody);
                        continue;
                    }

                    _log.Warn(
                        message:
                        $"MeaiOpenAiChatClient: {FormatHttpErrorForLog(status: postResult.StatusCode, body: responseBody)}",
                        tag: LogTag.Llm);

                    if (surface == LlmApiSurface.Responses &&
                        TryRepairResponsesRejection(status: postResult.StatusCode, body: responseBody,
                            request: reqBody, used: ref responsesRepairUsed))
                    {
                        json = JsonConvert.SerializeObject(value: reqBody);
                        continue;
                    }

                    if (surface != LlmApiSurface.AnthropicMessages &&
                        TryRepairRejectedParameters(status: postResult.StatusCode, body: responseBody, request: reqBody,
                            used: ref reasoningRetryUsed))
                    {
                        json = JsonConvert.SerializeObject(value: reqBody);
                        continue;
                    }

                    bool canRetryTransient = LlmTransientRetryScope.Current == null &&
                                             attempt < transientLocalLlmReloadMaxAttempts
                                             && IsTransientLocalLlmReloadError(httpStatus: postResult.StatusCode,
                                                 responseBody: responseBody, transportError: errorDetail);

                    if (canRetryTransient)
                    {
                        _log.Info(
                            message:
                            $"MeaiOpenAiChatClient: transient local LLM / reload response (attempt {attempt}/{transientLocalLlmReloadMaxAttempts}); retrying after backoff...",
                            tag: LogTag.Llm);
                        await BackoffWithTimeoutBudgetAsync(milliseconds: Math.Min(val1: 6000, val2: 900 * attempt),
                            budget: timeoutBudget,
                            cancellationToken: cancellationToken);
                        continue;
                    }

                    if (LlmTransientRetryScope.Current == null &&
                        IsRetryableHttpStatus(status: postResult.StatusCode) &&
                        transientHttpRetriesLeft > 0)
                    {
                        transientHttpRetriesLeft--;
                        int transientBackoffMs = ResolveRateLimitBackoffMs(
                            headers: postResult.ResponseHeaders,
                            retryIndex: transientHttpRetries - transientHttpRetriesLeft,
                            errorBody: responseBody);
                        _log.Warn(
                            message:
                            $"MeaiOpenAiChatClient: HTTP {postResult.StatusCode} (transient) - retrying after {transientBackoffMs}ms ({transientHttpRetriesLeft} retries left)...",
                            tag: LogTag.Llm);
                        await BackoffWithTimeoutBudgetAsync(milliseconds: transientBackoffMs, budget: timeoutBudget,
                            cancellationToken: cancellationToken);
                        continue;
                    }

                    RecordTerminalSurfaceFailure(surfaceState: surfaceState, surface: surface, status: postResult.StatusCode);
                    if (postResult.StatusCode == 0 && !string.IsNullOrWhiteSpace(value: postResult.TransportError))
                        throw DescribeTransportFailure(error: AgentSessionRedaction.Scrub(text: postResult.TransportError,
                                credential: credential, echoedPrompt: privatePrompt),
                            timeoutSeconds: transportTimeoutSec);
                    throw BuildHttpException(statusCode: postResult.StatusCode, responseBody: responseBody,
                        errorDetail: FormatHttpErrorForLog(status: postResult.StatusCode, body: responseBody),
                        responseHeaders: postResult.ResponseHeaders,
                        localEndpoint: LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: url));
                }
                catch (OperationCanceledException ex)
                {
                    if (cancellationToken.IsCancellationRequested) throw;

                    // WHY: Owned transport deadlines retain Timeout classification and suppress budget-restarting replay.
                    _log.Warn(
                        message:
                        $"MeaiOpenAiChatClient: Request transport deadline expired (total={transportTimeoutSec}s, response wait={timeoutBudget.ResponseWaitSeconds}s) ({ex.GetType().Name}).",
                        tag: LogTag.Llm);
                    throw timeoutBudget.BuildTimeoutException();
                }
                catch (LlmClientException ex)
                {
                    throw ScrubFailure(failure: ex, credential: credential,
                        privatePrompt: privatePrompt ??= PromptTextForRedaction(messages: msgs));
                }
                catch (TimeoutException)
                {
                    throw new LlmClientException(message: "HTTP request timed out.", errorCode: LlmErrorCode.Timeout);
                }
                catch (Exception ex)
                {
                    string detail = AgentSessionRedaction.Scrub(text: TransportExceptionDetail(exception: ex),
                        credential: credential, echoedPrompt: privatePrompt ??= PromptTextForRedaction(messages: msgs));
                    _log.Warn(message: $"MeaiOpenAiChatClient: Send failed ({ex.GetType().Name}).", tag: LogTag.Llm);
                    if (ex is HttpRequestException)
                    {
                        RecordTerminalSurfaceFailure(surfaceState: surfaceState, surface: surface, status: 0);
                        throw DescribeTransportFailure(error: detail, timeoutSeconds: transportTimeoutSec);
                    }
                    throw new LlmClientException(message: $"HTTP send failed ({ex.GetType().Name}).",
                        errorCode: LlmErrorCode.BackendUnavailable);
                }
            }

            if (responseJson == null)
                throw new InvalidOperationException(
                    message: "MeaiOpenAiChatClient: request completed without success or typed error.");

            if (_settings.EnableHttpDebugLogging)
                _log.Info(message: $"MeaiOpenAiChatClient: Response JSON={LlmErrorPresentation.ScrubProviderError(text: responseJson, authorization: credential)}", tag: LogTag.Llm);

            MEAI.ChatResponse parsed;
            try
            {
                parsed = surface switch
                {
                    LlmApiSurface.AnthropicMessages => ParseAnthropicResponse(json: responseJson, log: _log),
                    LlmApiSurface.Responses => ParseResponsesResponse(json: responseJson, log: _log),
                    _ => ParseResponse(json: responseJson, log: _log, allowOrphanClose: AllowsOrphanThinkClose)
                };
            }
            catch (LlmClientException ex)
            {
                RecordTerminalSurfaceFailure(surfaceState: surfaceState, surface: surface, status: ex.HttpStatus ?? 0);
                throw ScrubFailure(failure: ex, credential: credential,
                    privatePrompt: privatePrompt ??= PromptTextForRedaction(messages: msgs));
            }
            catch (JsonException)
            {
                RecordTerminalSurfaceFailure(surfaceState: surfaceState, surface: surface, status: 0);
                throw;
            }
            bool usableReply = parsed.Messages.Any(message => message.Contents.Any(IsModelOutput));
            surfaceState?.RecordSurfaceResult(surface: surface, usableReply: usableReply, attemptedAlternate: surfaceSwitchUsed,
                wireModel: _settings.UseAdvisedModelOnSurfaceFallback ? model : null);
            if (usableReply) Compatibility?.VerifyModel(surface: surface, source: "chat", atUtc: DateTimeOffset.UtcNow);
            recorder?.Observe(response: parsed);
            providerBudget?.Observe(usage: parsed.Usage);
            return parsed;
        }

        public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            LlmTransientRetryScope scope = LlmTransientRetryScope.Current;
            if (scope == null || scope.IsProviderAttempt)
            {
                await foreach (MEAI.ChatResponseUpdate update in GetStreamingResponseCoreAsync(
                                   chatMessages: chatMessages, options: options,
                                   cancellationToken: cancellationToken))
                    yield return update;
                yield break;
            }

            scope.Session.ProviderRequestHandled = true;
            ProviderRequestAdapter adapter = new(client: this, messages: chatMessages, options: options);
            RetryingStreamingLlmClientDecorator owner = scope.Session.CreateOwner(arg: adapter);
            await foreach (LlmStreamChunk chunk in owner.CompleteStreamingAsync(
                               request: ProviderRetryRequest(session: scope.Session, options: options),
                               cancellationToken: cancellationToken))
            {
                if (!string.IsNullOrEmpty(value: chunk?.Error) || chunk?.ErrorCode != LlmErrorCode.None)
                {
                    if (adapter.LastFailure != null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(source: adapter.LastFailure)
                            .Throw();
                    throw new LlmClientException(message: chunk.Error, errorCode: chunk.ErrorCode,
                        httpStatus: chunk.HttpStatus,
                        retryAfterSeconds: chunk.RetryAfterSeconds);
                }

                if (ReferenceEquals(objA: chunk, objB: adapter.MappedChunk)) yield return adapter.Update;
            }
        }

        private async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseCoreAsync(
            IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default,
            ResponseWaitBudget timeoutBudget = null)
        {
            AgentRequestRecorder recorder = BeginJournalRecord(options: options, streaming: true);
            if (recorder == null)
            {
                await foreach (MEAI.ChatResponseUpdate update in SendStreamingAsync(chatMessages: chatMessages,
                                   options: options, cancellationToken: cancellationToken,
                                   timeoutBudget: timeoutBudget, recorder: null))
                    yield return update;
                yield break;
            }

            IAsyncEnumerator<MEAI.ChatResponseUpdate> updates = SendStreamingAsync(chatMessages: chatMessages,
                    options: options, cancellationToken: cancellationToken, timeoutBudget: timeoutBudget,
                    recorder: recorder)
                .GetAsyncEnumerator(cancellationToken: cancellationToken);
            try
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await updates.MoveNextAsync();
                    }
                    catch (Exception exception)
                    {
                        recorder.Fail(error: exception);
                        throw;
                    }

                    if (!hasNext) break;

                    recorder.Observe(update: updates.Current);
                    yield return updates.Current;
                }

                recorder.Complete();
            }
            finally
            {
                // WHY: a reader that stops early (a tool loop that has what it needs) still ends the record.
                recorder.Abandon();
                await updates.DisposeAsync();
            }
        }

        private async IAsyncEnumerable<MEAI.ChatResponseUpdate> SendStreamingAsync(
            IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken,
            ResponseWaitBudget timeoutBudget,
            AgentRequestRecorder recorder)
        {
            timeoutBudget ??= CreateTimeoutBudget(options: options);
            LlmProviderResponseState providerResponseState = GetProviderResponseState(options: options);
            if (!_transport.SupportsSseStreaming)
            {
                _log.Info(
                    message:
                    "MeaiOpenAiChatClient: transport has no SSE support - using non-stream completion and simulated streaming updates (WebGL / UnityWebRequest).",
                    tag: LogTag.Llm);
                MEAI.ChatResponse simulated = await GetResponseCoreAsync(chatMessages: chatMessages, options: options,
                    transientHttpRetries: RateLimitMaxRetries,
                    cancellationToken: cancellationToken, timeoutBudget: timeoutBudget, recorder: recorder);
                foreach (MEAI.ChatResponseUpdate u in FullResponseToSimulatedStreamingUpdates(response: simulated))
                    yield return u;

                yield break;
            }

            using SubAgentProviderBudget providerBudget = SubAgentProviderBudget.For(options: options);
            List<MEAI.ChatMessage> msgs = chatMessages.ToList();
            OpenAiRequestCompatibility surfaceState = _settings.ApiSurface == LlmApiSurface.Auto
                ? OpenAiApiSurfaceResolver.SurfaceState(settings: _settings) : null;
            LlmApiSurface surface = OpenAiApiSurfaceResolver.ResolveEndpoint(setting: _settings.ApiSurface,
                declaredSurface: _settings.DeclaredApiSurface, compatibility: surfaceState);
            string model = SelectedRequestModel(surface: surface, surfaceState: surfaceState);
            surface = SelectRequestSurface(surface: surface, model: model, options: options, messages: msgs);
            string url = BuildRequestUrl(surface: surface);

            Dictionary<string, object> reqBody =
                BuildRequestBody(msgs: msgs, options: options, streaming: true, surface: surface, model: model);

            string json = JsonConvert.SerializeObject(value: reqBody);

            const int transientLocalLlmReloadMaxAttempts = 10;
            const int emptyStreamMaxAttempts = 3;
            bool fallBackToNonStreaming = false;
            bool reasoningRetryUsed = false;
            int thinkingRepairSteps = 0;
            bool surfaceSwitchUsed = false;
            bool responsesRepairUsed = false;
            int rateLimitRetriesLeft = RateLimitMaxRetries;
            IReadOnlyList<string> privatePrompt = null;

            for (int attempt = 1; attempt <= transientLocalLlmReloadMaxAttempts; attempt++)
            {
                if (providerBudget != null)
                    await providerBudget.ReserveAsync(promptEstimate: EstimateBudgetPrompt(
                            body: reqBody, json: json, messages: msgs, options: options),
                        outputCap: ReadWireOutputCap(body: reqBody), cancellationToken: cancellationToken);
                providerResponseState?.ResetAttempt();
                int streamTransportTimeoutSec = Math.Max(val1: 0, val2: _settings.RequestTimeoutSeconds);

                OpenAiHttpPostRequest transportReq = new()
                {
                    Url = url,
                    JsonBody = json,
                    AcceptEventStream = true,
                    TransportTimeoutSeconds = streamTransportTimeoutSec,
                    ResponseWaitTimeoutSeconds = timeoutBudget.ResponseWaitSeconds,
                    Headers = BuildTransportHeaders(url: url, surface: surface, acceptEventStream: true)
                };
                recorder?.Sending(apiSurface: SurfaceName(surface: surface), bodyJson: json,
                    effortSent: DescribeSentEffort(body: reqBody), streaming: true);

                _log.Info(
                    message:
                    $"MeaiOpenAiChatClient: POST (stream) {url} (attempt {attempt}/{transientLocalLlmReloadMaxAttempts})",
                    tag: LogTag.Llm);

                string credential = RequestAuthorization(headers: transportReq.Headers);
                OpenAiHttpSseOpenResult openResult;
                try
                {
                    openResult = await AwaitWithTimeoutBudgetAsync(
                        token => _transport.OpenSseResponseStreamAsync(request: transportReq, cancellationToken: token),
                        budget: timeoutBudget,
                        cancellationToken: cancellationToken);
                }
                catch (OperationCanceledException ex)
                {
                    if (cancellationToken.IsCancellationRequested) throw;

                    // WHY: Header silence consumes the configured response budget, even with an unlimited total.
                    _log.Warn(
                        message:
                        $"MeaiOpenAiChatClient: Stream-open transport deadline expired (total={streamTransportTimeoutSec}s, response wait={timeoutBudget.ResponseWaitSeconds}s) ({ex.GetType().Name}).",
                        tag: LogTag.Llm);
                    throw timeoutBudget.BuildTimeoutException();
                }
                catch (LlmClientException ex)
                {
                    throw ScrubFailure(failure: ex, credential: credential,
                        privatePrompt: privatePrompt ??= PromptTextForRedaction(messages: msgs));
                }
                catch (TimeoutException)
                {
                    throw new LlmClientException(message: "HTTP stream timed out.", errorCode: LlmErrorCode.Timeout);
                }
                catch (Exception ex)
                {
                    // WHY: Include the inner exception: the outer "An error occurred while sending the request"
                    // is a generic wrapper; the real cause (e.g. WebException ConnectFailure = the local
                    // server refused the TCP connection, vs a read/reset mid-stream) only appears inside.
                    string detail = AgentSessionRedaction.Scrub(text: TransportExceptionDetail(exception: ex),
                        credential: credential, echoedPrompt: privatePrompt ??= PromptTextForRedaction(messages: msgs));
                    _log.Warn(message: $"MeaiOpenAiChatClient: stream open failed ({ex.GetType().Name}).",
                        tag: LogTag.Llm);

                    // WHY: A transport-level SEND failure (typically a pooled keep-alive connection the local
                    // server has already closed — System.Net.Http surfaces it as "An error occurred while
                    // sending the request") is retryable: a fresh attempt opens a new connection. Bounded
                    // to a few quick retries so a genuinely-down backend still surfaces promptly as
                    // BackendUnavailable rather than spinning the full local-reload budget.
                    const int transportSendRetryMaxAttempts = 3;
                    if (LlmTransientRetryScope.Current == null && attempt < transportSendRetryMaxAttempts &&
                        !cancellationToken.IsCancellationRequested)
                    {
                        _log.Info(
                            message:
                            "MeaiOpenAiChatClient: transient transport send failure on stream-open; retrying after backoff...",
                            tag: LogTag.Llm);
                        await BackoffWithTimeoutBudgetAsync(milliseconds: Math.Min(val1: 2000, val2: 300 * attempt),
                            budget: timeoutBudget,
                            cancellationToken: cancellationToken);
                        continue;
                    }

                    if (ex is HttpRequestException)
                    {
                        RecordTerminalSurfaceFailure(surfaceState: surfaceState, surface: surface, status: 0);
                        throw DescribeTransportFailure(error: detail, timeoutSeconds: streamTransportTimeoutSec);
                    }
                    throw new LlmClientException(message: $"HTTP stream send failed ({ex.GetType().Name}).",
                        errorCode: LlmErrorCode.BackendUnavailable);
                }

                using (openResult)
                {
                    string ctype = TryGetHeaderFirstValue(headers: openResult.ResponseHeaders, name: "Content-Type") ??
                                   "n/a";
                    LogStreamingHttpResponseSummary(code: openResult.StatusCode,
                        success: openResult.StatusCode >= 200 && openResult.StatusCode < 300, reason: "",
                        contentType: ctype);

                    if (openResult.StatusCode < 200 || openResult.StatusCode >= 300)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string streamBody = AgentSessionRedaction.Scrub(text: openResult.ErrorBodyText, credential: credential,
                            echoedPrompt: privatePrompt ??= PromptTextForRedaction(messages: msgs));
                        string streamErr = !string.IsNullOrEmpty(value: streamBody)
                            ? $"HTTP {openResult.StatusCode} | Body: {streamBody}"
                            : $"HTTP {openResult.StatusCode}";
                        LlmApiSurface rejectedSurface = surface;
                        if (TrySelectAlternateSurface(status: openResult.StatusCode, body: streamBody, surfaceState: surfaceState, surface: ref surface,
                                used: ref surfaceSwitchUsed))
                        {
                            string fallbackModel = await ResolveSurfaceFallbackModelAsync(surface: surface, model: model,
                                body: streamBody, cancellationToken: cancellationToken);
                            if (fallbackModel != null)
                            {
                                LogSurfaceRetry(surface: surface);
                                model = fallbackModel;
                                url = BuildRequestUrl(surface: surface);
                                reqBody = BuildRequestBody(msgs: msgs, options: options, streaming: true,
                                    surface: surface, model: model);
                                json = JsonConvert.SerializeObject(value: reqBody);
                                continue;
                            }
                            surface = rejectedSurface;
                        }

                        if (surface != LlmApiSurface.AnthropicMessages &&
                            TryRepairRejectedThinking(status: openResult.StatusCode, body: streamBody, request: reqBody, steps: ref thinkingRepairSteps))
                        {
                            _log.Info(
                                message:
                                $"MeaiOpenAiChatClient: stream error - {FormatHttpErrorForLog(status: openResult.StatusCode, body: streamBody)}",
                                tag: LogTag.Llm);
                            json = JsonConvert.SerializeObject(value: reqBody);
                            continue;
                        }

                        _log.Warn(
                            message:
                            $"MeaiOpenAiChatClient: stream error - {FormatHttpErrorForLog(status: openResult.StatusCode, body: streamBody)}",
                            tag: LogTag.Llm);

                        if (surface == LlmApiSurface.Responses &&
                            TryRepairResponsesRejection(status: openResult.StatusCode, body: streamBody,
                                request: reqBody, used: ref responsesRepairUsed))
                        {
                            json = JsonConvert.SerializeObject(value: reqBody);
                            continue;
                        }

                        if (surface != LlmApiSurface.AnthropicMessages &&
                            TryRepairRejectedParameters(status: openResult.StatusCode, body: streamBody, request: reqBody,
                                used: ref reasoningRetryUsed))
                        {
                            json = JsonConvert.SerializeObject(value: reqBody);
                            continue;
                        }

                        bool canRetryTransient = LlmTransientRetryScope.Current == null &&
                                                 attempt < transientLocalLlmReloadMaxAttempts
                                                 && IsTransientLocalLlmReloadError(httpStatus: openResult.StatusCode,
                                                     responseBody: streamBody,
                                                     transportError: streamErr);

                        if (canRetryTransient)
                        {
                            _log.Info(
                                message:
                                "MeaiOpenAiChatClient: transient local LLM on stream-open; retrying after backoff...",
                                tag: LogTag.Llm);
                            await BackoffWithTimeoutBudgetAsync(milliseconds: Math.Min(val1: 6000, val2: 900 * attempt),
                                budget: timeoutBudget,
                                cancellationToken: cancellationToken);
                            continue;
                        }

                        if (LlmTransientRetryScope.Current == null &&
                            IsRetryableHttpStatus(status: openResult.StatusCode))
                        {
                            if (rateLimitRetriesLeft > 0)
                            {
                                rateLimitRetriesLeft--;
                                int transientBackoffMs = ResolveRateLimitBackoffMs(
                                    headers: openResult.ResponseHeaders,
                                    retryIndex: RateLimitMaxRetries - rateLimitRetriesLeft,
                                    errorBody: streamBody);
                                _log.Warn(
                                    message:
                                    $"MeaiOpenAiChatClient: HTTP {openResult.StatusCode} (transient) on stream-open - retrying after {transientBackoffMs}ms ({rateLimitRetriesLeft} retries left)...",
                                    tag: LogTag.Llm);
                                await BackoffWithTimeoutBudgetAsync(milliseconds: transientBackoffMs,
                                    budget: timeoutBudget,
                                    cancellationToken: cancellationToken);
                                continue;
                            }

                            // WHY: Retries exhausted: LAST RESORT is one plain (non-streaming) completion in
                            // the same turn - request → retry → fallback request → typed error. The
                            // fallback runs with a ZERO transient budget so the turn ends after it.
                            _log.Warn(
                                message:
                                $"MeaiOpenAiChatClient: HTTP {openResult.StatusCode} persisted after {RateLimitMaxRetries} stream retries - falling back to ONE non-streaming completion for this turn.",
                                tag: LogTag.Llm);
                            fallBackToNonStreaming = true;
                            break;
                        }

                        RecordTerminalSurfaceFailure(surfaceState: surfaceState, surface: surface, status: openResult.StatusCode);
                        throw BuildHttpException(statusCode: openResult.StatusCode, responseBody: streamBody,
                            errorDetail: FormatHttpErrorForLog(status: openResult.StatusCode, body: streamBody),
                            responseHeaders: openResult.ResponseHeaders,
                            localEndpoint: LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: url));
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    Stream? stream = openResult.ResponseStream;
                    if (stream == null)
                        throw new LlmClientException(message: "HTTP stream: success status but no response stream.",
                            errorCode: LlmErrorCode.BackendUnavailable);

                    // WHY: Request-local evidence must not yield a chunk and prematurely commit fallback routing.
                    providerResponseState?.RecordResponse();

                    ISseWireParser wireParser = CreateStreamParser(surface: surface, headers: openResult.ResponseHeaders);
                    int composingCharactersReported = 0;

                    bool sawTerminalFrame = false;
                    bool sawUsableOutput = false;
                    int parsedSseDeltas = 0;

                    // WHY: buffering (Mono on Windows can hold lines back until a larger buffer fills, collapsing
                    // 100+ token-by-token deltas into 2 large yields). ReadAsync gives true low-latency streaming.
                    await foreach (string line in ReadUtf8LinesFromStreamAsync(
                                       stream: stream,
                                       timeoutBudget: timeoutBudget,
                                       cancellationToken: cancellationToken))
                    {
                        timeoutBudget.ThrowIfExpired();
                        if (line.Length > 0) recorder?.MarkFirstEvent();

                        if (wireParser.IsTerminalLine(line: line))
                        {
                            sawTerminalFrame = true;
                            break;
                        }

                        // WHY: one line in, at most one update out — no `line + "\n"` copy and no Split
                        // array to re-find a boundary the reader already framed (see ParseSseLine).
                        int fragmentsBefore = wireParser.FragmentVersion;
                        MEAI.ChatResponseUpdate update;
                        try
                        {
                            update = wireParser.ParseLine(line: line);
                        }
                        catch (LlmClientException ex)
                        {
                            RecordTerminalSurfaceFailure(surfaceState: surfaceState, surface: surface, status: ex.HttpStatus ?? 0);
                            throw ScrubFailure(failure: ex, credential: credential,
                                privatePrompt: privatePrompt ??= PromptTextForRedaction(messages: msgs));
                        }
                        if (update != null && update.Contents.Any(IsModelOutput))
                            Compatibility?.VerifyModel(surface: surface, source: "chat", atUtc: DateTimeOffset.UtcNow);
                        bool semanticProgress = IsSemanticStreamingProgress(update: update) ||
                                                wireParser.FragmentVersion != fragmentsBefore;
                        if (semanticProgress)
                            timeoutBudget.ResetResponseWait();
                        sawTerminalFrame |= update?.FinishReason != null;
                        sawUsableOutput |= !string.IsNullOrEmpty(value: update?.Text) ||
                                           update?.Contents?.Any(c => c is MEAI.FunctionCallContent) == true ||
                                           (surface == LlmApiSurface.AnthropicMessages &&
                                            (update?.FinishReason == MEAI.ChatFinishReason.Length ||
                                             update?.FinishReason == MEAI.ChatFinishReason.ContentFilter ||
                                             update?.FinishReason?.Value == "pause_turn"));
                        if (update != null)
                        {
                            providerBudget?.Observe(update: update);
                            parsedSseDeltas++;
                            // WHY: the provider's delta is passed through EXACTLY as it arrived. This
                            // used to re-cut any text-only delta over 24 characters into word-sized
                            // pieces and space them 15 ms apart, to make a provider that batches many
                            // tokens into one SSE event "look" like per-token streaming. That is a
                            // rendering illusion built on the transport, and it costs what a chat
                            // lives on: an artificial delay on the critical path, an allocation per
                            // manufactured piece, and a stream whose shape no longer matches what the
                            // model actually sent. Streaming means the consumer sees what arrived,
                            // when it arrived; a provider that batches is a provider that batches,
                            // and hiding that here hides it from whoever would otherwise fix it.
                            double consumerStarted = MonotonicSeconds();
                            yield return update;
                            timeoutBudget.ExcludeConsumerWait(seconds: MonotonicSeconds() - consumerStarted);
                        }
                        else if (wireParser.FedArgumentCharacters - composingCharactersReported >=
                                 ToolCallComposingStepCharacters)
                        {
                            // WHY not counted as a parsed delta: it carries nothing of the answer, so the
                            // empty-stream check must go on judging the stream by what the model said.
                            composingCharactersReported = wireParser.FedArgumentCharacters;
                            double consumerStarted = MonotonicSeconds();
                            yield return BuildToolCallComposingUpdate(toolName: wireParser.LastFedToolName,
                                characters: composingCharactersReported);
                            timeoutBudget.ExcludeConsumerWait(seconds: MonotonicSeconds() - consumerStarted);
                        }

                        // WHY: Execute-as-you-stream: surface every tool call whose arguments JSON is
                        // already complete NOW, instead of holding all calls until the final Flush.
                        // The consumer (MeaiLlmClient) can then run each call while the model is
                        // still generating the rest of the turn.
                        MEAI.ChatResponseUpdate completedCalls = wireParser.DrainCompleted();
                        if (completedCalls != null)
                        {
                            parsedSseDeltas++;
                            sawUsableOutput = true;
                            double consumerStarted = MonotonicSeconds();
                            yield return completedCalls;
                            timeoutBudget.ExcludeConsumerWait(seconds: MonotonicSeconds() - consumerStarted);
                        }

                        if (wireParser.StreamEnded) break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (!sawTerminalFrame)
                    {
                        RecordTerminalSurfaceFailure(surfaceState: surfaceState, surface: surface, status: 0);
                        throw new LlmClientException(message: "LLM SSE ended before a terminal completion frame.",
                            errorCode: LlmErrorCode.BackendUnavailable);
                    }

                    MEAI.ChatResponseUpdate flushed = wireParser.Flush();
                    if (flushed != null)
                    {
                        parsedSseDeltas++;
                        sawUsableOutput |= !string.IsNullOrEmpty(value: flushed.Text) ||
                                           flushed.Contents?.Any(c => c is MEAI.FunctionCallContent) == true;
                        yield return flushed;
                    }

                    if (parsedSseDeltas == 0)
                    {
                        if (LlmTransientRetryScope.Current != null)
                            throw new LlmClientException(message: "LLM stream completed without content.",
                                errorCode: LlmErrorCode.EmptyResponse);
                        // WHY: An SSE 200 with zero deltas usually hides an upstream rate limit (e.g. an
                        // OpenRouter 429 behind a proxy): the stream is starved, but the SAME provider
                        // often still answers a plain completion. Retry the stream only a couple of
                        // times, then fall back to ONE non-streaming completion (mirroring the
                        // no-SSE-transport path) instead of burning ~a minute of backoff on a stream
                        // that will not produce tokens - the chat stays "busy" that whole time.
                        if (attempt < emptyStreamMaxAttempts)
                        {
                            int emptyStreamBackoffMs = Math.Min(val1: 6000, val2: 900 * attempt);
                            _log.Warn(
                                message:
                                $"MeaiOpenAiChatClient: HTTP 200 but 0 parsed SSE deltas (likely only upstream keep-alive comments - provider/model produced no tokens). " +
                                $"Retrying (attempt {attempt + 1}/{emptyStreamMaxAttempts}) after {emptyStreamBackoffMs}ms backoff...",
                                tag: LogTag.Llm);
                            await BackoffWithTimeoutBudgetAsync(milliseconds: emptyStreamBackoffMs,
                                budget: timeoutBudget, cancellationToken: cancellationToken);
                            continue;
                        }

                        _log.Warn(
                            message:
                            "MeaiOpenAiChatClient: stream ended with HTTP success but 0 parsed SSE deltas after " +
                            $"{emptyStreamMaxAttempts} attempts - falling back to a NON-streaming completion for this turn.",
                            tag: LogTag.Llm);
                        fallBackToNonStreaming = true;
                        break;
                    }

                    surfaceState?.RecordSurfaceResult(surface: surface, usableReply: sawUsableOutput,
                        attemptedAlternate: surfaceSwitchUsed, wireModel: _settings.UseAdvisedModelOnSurfaceFallback ? model : null);
                    if (!sawUsableOutput)
                        throw new LlmClientException(
                            message: "LLM stream completed without visible text or tool calls.",
                            errorCode: LlmErrorCode.EmptyResponse);

                    // WHY: Provider reasoning is diagnostics and must never become visible TextContent.
                    yield break;
                }
            }

            if (!fallBackToNonStreaming)
            {
                // WHY: Falling out of the attempt loop means every attempt ended in `continue` (transient
                // 5xx/429 on stream-open). Without this the iterator would complete with zero chunks and
                // zero exceptions, and the caller would report a meaningless "stream ended without
                // content" while the real HTTP status stayed in the log only.
                _log.Warn(
                    message:
                    $"MeaiOpenAiChatClient: stream exhausted all {transientLocalLlmReloadMaxAttempts} attempts without a usable response.",
                    tag: LogTag.Llm);
                throw new LlmClientException(
                    message: "LLM stream exhausted all attempts without a response.",
                    errorCode: LlmErrorCode.BackendUnavailable);
            }

            // WHY: Zero transient budget: this IS the fallback request; if it fails too, the typed
            // error surfaces (request → retry → fallback → error, no hidden extra rounds).
            providerBudget?.FinishAttempt();
            MEAI.ChatResponse full = await GetResponseCoreAsync(chatMessages: msgs, options: options,
                transientHttpRetries: 0, cancellationToken: cancellationToken, timeoutBudget: timeoutBudget,
                recorder: recorder);
            foreach (MEAI.ChatResponseUpdate u in FullResponseToSimulatedStreamingUpdates(response: full))
                yield return u;
        }

        /// <summary>
        /// Cross-platform line reader for SSE streams. Bypasses <see cref="StreamReader.ReadLineAsync"/>
        /// because Mono on Windows can hold lines back until a larger buffer fills, collapsing many small
        /// token-by-token deltas into a single large yield (visible to the user as "no streaming"). WebGL
        /// uses this too because the FetchSseStream pipe doesn't always interoperate cleanly with
        /// <see cref="StreamReader.ReadLineAsync"/>.
        /// </summary>
        private async IAsyncEnumerable<string> ReadUtf8LinesFromStreamAsync(
            Stream stream,
            ResponseWaitBudget timeoutBudget,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken)
        {
            byte[] byteBuffer = new byte[8192];
            char[] charBuffer = new char[8192];
            Decoder decoder = Encoding.UTF8.GetDecoder();
            StringBuilder lineBuilder = new(capacity: 256);

            while (true)
            {
                // WHY: No ConfigureAwait(false): on WebGL the continuation must capture
                // UnitySynchronizationContext, otherwise it gets posted to the (non-existent)
                // browser ThreadPool and the read pump silently halts after the first await.
                int read = await AwaitWithTimeoutBudgetAsync(
                    token => stream.ReadAsync(buffer: byteBuffer, offset: 0, count: byteBuffer.Length,
                        cancellationToken: token),
                    budget: timeoutBudget, cancellationToken: cancellationToken);
                if (read <= 0) break;

                int charCount = decoder.GetChars(bytes: byteBuffer, byteIndex: 0, byteCount: read, chars: charBuffer,
                    charIndex: 0, flush: false);
                for (int i = 0; i < charCount; i++)
                {
                    char c = charBuffer[i];
                    if (c == '\n')
                    {
                        yield return lineBuilder.ToString();
                        lineBuilder.Clear();
                    }
                    else if (c != '\r')
                    {
                        lineBuilder.Append(value: c);
                    }
                }
            }

            while (true)
            {
                int flushedChars = decoder.GetChars(bytes: byteBuffer, byteIndex: 0, byteCount: 0, chars: charBuffer,
                    charIndex: 0, flush: true);
                if (flushedChars <= 0) break;

                for (int i = 0; i < flushedChars; i++)
                {
                    char c = charBuffer[i];
                    if (c == '\n')
                    {
                        yield return lineBuilder.ToString();
                        lineBuilder.Clear();
                    }
                    else if (c != '\r')
                    {
                        lineBuilder.Append(value: c);
                    }
                }
            }

            if (lineBuilder.Length > 0) yield return lineBuilder.ToString();
        }

        private ResponseWaitBudget CreateTimeoutBudget(MEAI.ChatOptions options)
        {
            return new ResponseWaitBudget(now: MonotonicSeconds,
                totalSeconds: Math.Max(val1: 0, val2: _settings.RequestTimeoutSeconds),
                responseWaitSeconds: Math.Max(val1: 0,
                    val2: _settings.ResponseWaitTimeoutSeconds ??
                          (int)Math.Ceiling(a: CoreAISettings.LlmResponseWaitTimeoutSeconds)),
                providerResponseState: GetProviderResponseState(options: options));
        }

        private async Task BackoffWithTimeoutBudgetAsync(int milliseconds, ResponseWaitBudget budget,
            CancellationToken cancellationToken)
        {
            await AwaitWithTimeoutBudgetAsync(async token =>
            {
                await BackoffDelayAsync(milliseconds: milliseconds, cancellationToken: token);
                return true;
            }, budget: budget, cancellationToken: cancellationToken);
        }

        private async Task<T> AwaitWithTimeoutBudgetAsync<T>(Func<CancellationToken, Task<T>> operation,
            ResponseWaitBudget budget, CancellationToken cancellationToken)
        {
            int? milliseconds = budget.RemainingMilliseconds();
            using CancellationTokenSource operationCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<T> operationTask = operation(arg: operationCts.Token);
            if (!milliseconds.HasValue || operationTask.IsCompleted)
            {
                T result = await operationTask;
                return ValidateOperationResult(result: result, budget: budget);
            }

            using CancellationTokenSource delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task delayTask = HostDelayAsync(milliseconds: milliseconds.Value, cancellationToken: delayCts.Token);
            Task completed = await Task.WhenAny(operationTask, delayTask);
            if (ReferenceEquals(objA: completed, objB: operationTask))
            {
                delayCts.Cancel();
                T result = await operationTask;
                return ValidateOperationResult(result: result, budget: budget);
            }

            operationCts.Cancel();
            _ = DisposeAbandonedOperationAsync(operation: operationTask);
            cancellationToken.ThrowIfCancellationRequested();
            throw budget.BuildTimeoutException(budgetTimerFired: true);
        }

        private sealed class ResponseWaitBudget
        {
            private readonly Func<double> _now;
            private readonly double _started;
            private readonly int _totalSeconds;
            private double _lastProgress;
            private LlmTimeoutKind _bindingKind;
            private readonly LlmProviderResponseState _providerResponseState;
            public int ResponseWaitSeconds { get; }

            public ResponseWaitBudget(Func<double> now, int totalSeconds, int responseWaitSeconds,
                LlmProviderResponseState providerResponseState)
            {
                _now = now;
                _providerResponseState = providerResponseState;
                _started = now();
                _lastProgress = _started;
                _totalSeconds = totalSeconds;
                ResponseWaitSeconds = responseWaitSeconds;
            }

            public void ResetResponseWait()
            {
                _lastProgress = _now();
            }

            public void ExcludeConsumerWait(double seconds)
            {
                _lastProgress += Math.Max(val1: 0, val2: seconds);
            }

            public int? RemainingMilliseconds()
            {
                double now = _now();
                double totalRemaining = _totalSeconds > 0 ? _totalSeconds - (now - _started) : double.PositiveInfinity;
                double responseRemaining = ResponseWaitSeconds > 0
                    ? ResponseWaitSeconds - (now - _lastProgress)
                    : double.PositiveInfinity;
                double remaining = Math.Min(val1: totalRemaining, val2: responseRemaining);
                _bindingKind = double.IsPositiveInfinity(d: remaining) ? LlmTimeoutKind.Transport
                    : totalRemaining <= responseRemaining ? LlmTimeoutKind.TotalDeadline : LlmTimeoutKind.ResponseWait;
                if (remaining <= 0)
                    throw BuildTimeoutException();
                return double.IsPositiveInfinity(d: remaining)
                    ? null
                    : (int)Math.Min(val1: int.MaxValue,
                        val2: Math.Max(val1: 1, val2: Math.Ceiling(a: remaining * 1000)));
            }

            public void ThrowIfExpired()
            {
                RemainingMilliseconds();
            }

            public LlmClientException BuildTimeoutException(bool budgetTimerFired = false)
            {
                double now = _now();
                // WHY: Owned timers can fire slightly before the monotonic clock reaches their rounded deadline.
                const double timerToleranceSeconds = 0.25;
                bool totalExpired = _totalSeconds > 0 && now - _started >= _totalSeconds - timerToleranceSeconds;
                bool responseWaitExpired = ResponseWaitSeconds > 0 &&
                                           now - _lastProgress >= ResponseWaitSeconds - timerToleranceSeconds;
                LlmTimeoutKind kind = budgetTimerFired ? _bindingKind
                    : totalExpired ? LlmTimeoutKind.TotalDeadline
                    : responseWaitExpired ? LlmTimeoutKind.ResponseWait : LlmTimeoutKind.Transport;
                // WHY: Retry transient transport failures, but never restart an owned deadline or override its cancellation race.
                if (LlmTransientRetryScope.Current == null || kind == LlmTimeoutKind.TotalDeadline ||
                    kind == LlmTimeoutKind.ResponseWait || ResponseWaitSeconds > 0)
                    _providerResponseState?.SuppressRetries();
                _providerResponseState?.RecordTimeout(kind: kind);
                string message = kind == LlmTimeoutKind.TotalDeadline
                    ? $"LLM total request timeout expired after {_totalSeconds}s."
                    : kind == LlmTimeoutKind.ResponseWait
                        ? $"LLM response wait expired after {ResponseWaitSeconds}s without generation progress. " +
                          "An endpoint that answers one request at a time (a one-slot local server) queues the others: " +
                          "cap parallel requests for it (AiOrchestrationQueueOptions.MaxConcurrent, the settings' " +
                          "'Concurrent orchestrator runs', or OrchestratorModeOptions.MaxParallelSubAgents) or raise " +
                          "the response wait."
                        : "LLM transport timed out before the request budget expired.";
                return new LlmClientException(message: message, errorCode: LlmErrorCode.Timeout, timeoutKind: kind);
            }
        }

        private static T ValidateOperationResult<T>(T result, ResponseWaitBudget budget)
        {
            try
            {
                budget.ThrowIfExpired();
                return result;
            }
            catch
            {
                if (result is IDisposable disposable)
                    disposable.Dispose();
                throw;
            }
        }

        private static async Task DisposeAbandonedOperationAsync<T>(Task<T> operation)
        {
            try
            {
                T result = await operation;
                if (result is IDisposable disposable)
                    disposable.Dispose();
            }
            catch
            {
                // WHY: Timeout already surfaced; cancellation or disposal faults from the abandoned operation are observed here.
            }
        }

        private string ScrubDiagnosticContent(string text)
        {
            return AgentSessionRedaction.Scrub(text: text, credential: _settings.ApiKey);
        }

        private static IReadOnlyList<string> PromptTextForRedaction(IReadOnlyList<MEAI.ChatMessage> messages)
        {
            List<string> text = new();
            foreach (MEAI.ChatMessage message in messages)
                foreach (MEAI.AIContent content in message.Contents)
                {
                    string value = content switch
                    {
                        MEAI.TextContent visible => visible.Text,
                        MEAI.TextReasoningContent reasoning => reasoning.Text,
                        _ => null
                    };
                    if (string.IsNullOrWhiteSpace(value: value)) continue;
                    text.Add(item: value.Trim());
                    if (value.IndexOf(value: '\n') >= 0)
                        foreach (string line in value.Split('\n'))
                            if (!string.IsNullOrWhiteSpace(value: line)) text.Add(item: line.Trim());
                }
            return text;
        }

        private static LlmClientException ScrubFailure(LlmClientException failure, string credential,
            IReadOnlyList<string> privatePrompt)
        {
            return new LlmClientException(
                message: AgentSessionRedaction.Scrub(text: failure.Message, credential: credential, echoedPrompt: privatePrompt),
                errorCode: failure.ErrorCode, timeoutKind: failure.TimeoutKind,
                httpStatus: failure.HttpStatus, retryAfterSeconds: failure.RetryAfterSeconds,
                providerErrorBody: AgentSessionRedaction.Scrub(text: failure.ProviderErrorBody, credential: credential,
                    echoedPrompt: privatePrompt)) { IsLocalEndpoint = failure.IsLocalEndpoint };
        }

        private static string TransportExceptionDetail(Exception exception) => exception.InnerException == null
            ? exception.Message
            : $"{exception.Message} ({exception.InnerException.GetType().Name}: {exception.InnerException.Message})";

        private LlmClientException DescribeTransportFailure(string error, int timeoutSeconds)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            const bool inBrowser = true;
#else
            const bool inBrowser = false;
#endif
            LlmConnectionProblem cause = LlmConnectionCheck.ClassifyNoReply(transportError: error, inBrowser: inBrowser);
            return new LlmClientException(message: LlmEndpointReadinessPolicy.DescribeNoReply(timeoutSeconds: timeoutSeconds,
                transportError: error, baseUrl: ScrubDiagnosticContent(text: _settings.ApiBaseUrl), inBrowser: inBrowser),
                errorCode: cause == LlmConnectionProblem.Timeout ? LlmErrorCode.Timeout : LlmErrorCode.BackendUnavailable);
        }

        private List<KeyValuePair<string, string>> BuildTransportHeaders(string url, LlmApiSurface surface,
            bool acceptEventStream)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            const bool omitCorsSensitiveCorrelationHeaders = true;
#else
            const bool omitCorsSensitiveCorrelationHeaders = false;
#endif
            OpenAiHttpSurface protocol = OpenAiHttpSurface.For(surface: surface);
            if (protocol.RequiresNativeHeaders)
                return protocol.NativeHeaders(key: _settings.ApiKey, browser: omitCorsSensitiveCorrelationHeaders);

            return BuildTransportHeadersCore(
                url: url,
                acceptEventStream: acceptEventStream,
                omitCorsSensitiveCorrelationHeaders: omitCorsSensitiveCorrelationHeaders,
                authorizationHeader: ResolveAuthorizationHeader(),
                settings: _settings,
                log: _log);
        }

        /// <summary>
        /// EditMode tests: same header list as <see cref="BuildTransportHeaders"/> for an explicit
        /// <paramref name="omitCorsSensitiveCorrelationHeaders"/> (WebGL player uses <c>true</c>).
        /// </summary>
        internal static List<KeyValuePair<string, string>> BuildTransportHeadersForTests(
            string url,
            bool acceptEventStream,
            bool omitCorsSensitiveCorrelationHeaders,
            string? authorizationHeader,
            IOpenAiHttpSettings settings,
            ILog log)
        {
            return BuildTransportHeadersCore(
                url: url,
                acceptEventStream: acceptEventStream,
                omitCorsSensitiveCorrelationHeaders: omitCorsSensitiveCorrelationHeaders,
                authorizationHeader: authorizationHeader,
                settings: settings,
                log: log);
        }

        private static List<KeyValuePair<string, string>> BuildTransportHeadersCore(
            string url,
            bool acceptEventStream,
            bool omitCorsSensitiveCorrelationHeaders,
            string? authorizationHeader,
            IOpenAiHttpSettings settings,
            ILog log)
        {
            _ = acceptEventStream;
            List<KeyValuePair<string, string>> list = new();

            if (url.Contains(value: "openrouter", comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                list.Add(item: new KeyValuePair<string, string>(key: OpenAiHttpConstants.HttpRefererHeaderName,
                    value: OpenAiHttpConstants.HttpRefererUnityUrl));
                list.Add(item: new KeyValuePair<string, string>(key: "X-Title", value: "CoreAI"));
                log.Info(message: "MeaiOpenAiChatClient: Added OpenRouter headers", tag: LogTag.Llm);
            }

            if (!string.IsNullOrWhiteSpace(value: authorizationHeader))
            {
                string trimmedAuth = authorizationHeader.Trim();
                list.Add(item: new KeyValuePair<string, string>(key: "Authorization", value: trimmedAuth));
                log.Info(message: $"MeaiOpenAiChatClient: Authorization header set (len={trimmedAuth.Length})",
                    tag: LogTag.Llm);
            }

            // WHY: WebGL in the browser: cross-origin requests trigger CORS preflight for non-safelisted headers.
            // Public gateways (e.g. openrouter.ai) often omit X-Request-Id / Idempotency-Key / X-Tenant-Id from
            // Access-Control-Allow-Headers, which blocks the whole POST before it reaches the API.

            if (!omitCorsSensitiveCorrelationHeaders)
            {
                LlmRequestContextFrame ctx = LlmRequestContext.Current;
                if (ctx != null)
                {
                    if (!string.IsNullOrEmpty(value: ctx.IdempotencyKey))
                        list.Add(item: new KeyValuePair<string, string>(key: "Idempotency-Key",
                            value: ctx.IdempotencyKey));

                    if (!string.IsNullOrEmpty(value: ctx.TraceId))
                        list.Add(item: new KeyValuePair<string, string>(key: "X-Request-Id", value: ctx.TraceId));

                    if (!string.IsNullOrEmpty(value: ctx.AgentRoleId))
                        list.Add(item: new KeyValuePair<string, string>(key: "X-Coreai-Role", value: ctx.AgentRoleId));
                }

                ILlmAuthContextProvider auth = settings is IOpenAiAuthContextSettings scopedAuth
                    ? scopedAuth.AuthContextProvider
                    : LlmAuthContextRegistry.Current;
                if (auth != null)
                {
                    if (!string.IsNullOrEmpty(value: auth.TenantId))
                        list.Add(item: new KeyValuePair<string, string>(key: "X-Tenant-Id", value: auth.TenantId));

                    if (!string.IsNullOrEmpty(value: auth.UserId))
                        list.Add(item: new KeyValuePair<string, string>(key: "X-User-Id", value: auth.UserId));

                    if (!string.IsNullOrEmpty(value: auth.SessionId))
                        list.Add(item: new KeyValuePair<string, string>(key: "X-Session-Id", value: auth.SessionId));
                }
            }

            IRequestHeaderProvider? hp = settings.HeaderProvider;
            if (hp != null)
            {
                IReadOnlyList<KeyValuePair<string, string>>? extra = hp.GetHeaders();
                if (extra != null)
                    foreach (KeyValuePair<string, string> kv in extra)
                        if (!string.IsNullOrEmpty(value: kv.Key))
                        {
                            if (omitCorsSensitiveCorrelationHeaders &&
                                IsCorsSensitiveCorrelationHeader(headerName: kv.Key))
                                continue;

                            list.Add(item: kv);
                        }

                if (!omitCorsSensitiveCorrelationHeaders)
                {
                    if (!string.IsNullOrEmpty(value: hp.IdempotencyKey) &&
                        !ContainsHeader(list: list, name: "Idempotency-Key"))
                        list.Add(item: new KeyValuePair<string, string>(key: "Idempotency-Key",
                            value: hp.IdempotencyKey));

                    if (!string.IsNullOrEmpty(value: hp.RequestId) && !ContainsHeader(list: list, name: "X-Request-Id"))
                        list.Add(item: new KeyValuePair<string, string>(key: "X-Request-Id", value: hp.RequestId));
                }
            }

            return list;
        }

        private static bool IsCorsSensitiveCorrelationHeader(string headerName)
        {
            return string.Equals(a: headerName, b: "X-Request-Id", comparisonType: StringComparison.OrdinalIgnoreCase)
                   || string.Equals(a: headerName, b: "Idempotency-Key",
                       comparisonType: StringComparison.OrdinalIgnoreCase)
                   || string.Equals(a: headerName, b: "X-Coreai-Role",
                       comparisonType: StringComparison.OrdinalIgnoreCase)
                   || string.Equals(a: headerName, b: "X-Tenant-Id", comparisonType: StringComparison.OrdinalIgnoreCase)
                   || string.Equals(a: headerName, b: "X-User-Id", comparisonType: StringComparison.OrdinalIgnoreCase)
                   || string.Equals(a: headerName, b: "X-Session-Id",
                       comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsHeader(List<KeyValuePair<string, string>> list, string name)
        {
            foreach (KeyValuePair<string, string> kv in list)
                if (string.Equals(a: kv.Key, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        private static string? TryGetHeaderFirstValue(IReadOnlyDictionary<string, IEnumerable<string>> headers,
            string name)
        {
            if (headers == null) return null;

            foreach (KeyValuePair<string, IEnumerable<string>> kv in headers)
                if (string.Equals(a: kv.Key, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return kv.Value?.FirstOrDefault();

            return null;
        }

        /// <summary>
        /// Replays a completed response as streaming updates for transports without SSE (WebGL) and for
        /// the stream-to-non-stream fallback.
        /// </summary>
        /// <remarks>
        /// WHY not the native <c>ChatResponse.ToChatResponseUpdates()</c>: it emits ONE update per
        /// message and stamps <c>FinishReason</c> on every one of them, while its trailing usage update
        /// carries no <c>ModelId</c>/<c>ResponseId</c>. Our streaming consumer treats a finish reason as
        /// the end of the turn and latches the served model off the last update, so the native shape
        /// would end the turn before the contents were delivered and lose the model id. This splits per
        /// CONTENT and keeps the finish reason on the single terminal update.
        /// </remarks>
        private static IEnumerable<MEAI.ChatResponseUpdate> FullResponseToSimulatedStreamingUpdates(
            MEAI.ChatResponse response)
        {
            if (response == null) yield break;

            MEAI.ChatResponseUpdate terminal = new(role: MEAI.ChatRole.Assistant, content: "")
            {
                ModelId = response.ModelId,
                ResponseId = response.ResponseId,
                FinishReason = response.FinishReason
            };
            foreach (MEAI.ChatMessage message in response.Messages)
            {
                terminal.MessageId = message.MessageId;
                foreach (MEAI.AIContent content in message.Contents)
                    yield return new MEAI.ChatResponseUpdate(role: message.Role, content: "")
                    {
                        ModelId = response.ModelId,
                        ResponseId = response.ResponseId,
                        MessageId = message.MessageId,
                        Contents = new List<MEAI.AIContent> { content }
                    };
            }

            if (response.Usage != null) terminal.Contents.Add(item: new MEAI.UsageContent(details: response.Usage));

            if (response.Usage != null || response.FinishReason.HasValue) yield return terminal;
        }

        private void LogStreamingHttpResponseSummary(int code, bool success, string reason, string contentType)
        {
            string reasonOut = reason ?? "";
            string ctype = string.IsNullOrEmpty(value: contentType) ? "n/a" : contentType;

            if (success)
                _log.Info(
                    message:
                    $"MeaiOpenAiChatClient: stream HTTP {code} {reasonOut} | Content-Type: {ctype} | reading SSE body",
                    tag: LogTag.Llm);
            else
                _log.Warn(
                    message:
                    $"MeaiOpenAiChatClient: stream HTTP {code} {reasonOut} FAILED | Content-Type: {ctype} | reading error body",
                    tag: LogTag.Llm);
        }

        private Task BackoffDelayAsync(int milliseconds, CancellationToken cancellationToken)
        {
            if (milliseconds <= 0) return Task.CompletedTask;

            return HostDelayAsync(milliseconds: milliseconds, cancellationToken: cancellationToken);
        }

        /// <summary>Delay that completes on hosts without a timer thread (WebGL) via the marshaler.</summary>
        private Task HostDelayAsync(int milliseconds, CancellationToken cancellationToken)
        {
            return HostDelayAsync(marshaler: _asyncMarshaler, milliseconds: milliseconds,
                cancellationToken: cancellationToken);
        }

        private static Task HostDelayAsync(ILlmAsyncMarshaler? marshaler, int milliseconds,
            CancellationToken cancellationToken)
        {
            ILlmAsyncMarshaler? effective = marshaler ?? DefaultAsyncMarshaler;
            return effective != null
                ? effective.DelayAsync(milliseconds: milliseconds, cancellationToken: cancellationToken)
                : Task.Delay(millisecondsDelay: milliseconds, cancellationToken: cancellationToken);
        }

        private string ResolveAuthorizationHeader()
        {
            if (!string.IsNullOrWhiteSpace(value: _settings.AuthorizationHeader))
                return _settings.AuthorizationHeader.Trim();

            if (_settings is IOpenAiAuthContextSettings scopedAuth)
                return scopedAuth.AuthContextProvider?.GetAuthorizationHeader()?.Trim() ?? "";

            return string.IsNullOrWhiteSpace(value: _settings.ApiKey)
                ? ""
                : "Bearer " + _settings.ApiKey;
        }

        private static LlmClientException BuildHttpException(
            int statusCode,
            string responseBody,
            string errorDetail,
            IReadOnlyDictionary<string, IEnumerable<string>> responseHeaders,
            bool localEndpoint = false)
        {
            int status = statusCode;
            LlmErrorCode code = MapHttpStatus(status: status, body: responseBody, fallback: errorDetail);
            int? retryAfter = TryParseRetryAfterHeaders(headers: responseHeaders);
            LlmTransientRetryScope retryOwner = LlmTransientRetryScope.Current;
            if (retryOwner != null)
            {
                string header = TryGetHeaderFirstValue(headers: responseHeaders, name: "Retry-After");
                if (double.TryParse(s: header, style: System.Globalization.NumberStyles.Float,
                        provider: System.Globalization.CultureInfo.InvariantCulture, result: out double seconds) &&
                    seconds >= 0)
                    retryOwner.RetryAfterSeconds = seconds;
                else if (DateTimeOffset.TryParse(input: header,
                             formatProvider: System.Globalization.CultureInfo.InvariantCulture,
                             styles: System.Globalization.DateTimeStyles.AssumeUniversal,
                             result: out DateTimeOffset retryDate))
                    retryOwner.RetryAfterSeconds =
                        Math.Max(val1: 0, val2: (retryDate - DateTimeOffset.UtcNow).TotalSeconds);
                else
                    retryOwner.RetryAfterSeconds =
                        TryParseRetryWindowSecondsFromBody(errorBody: responseBody) ?? retryAfter;
            }

            if (!retryAfter.HasValue)
            {
                // WHY: WebGL fetch cannot see Retry-After unless CORS exposes it; Groq-style bodies
                // carry the window as "Please try again in 14.017s" - surface it on the typed
                // error so upper layers can show a meaningful "retry in Ns" instead of nothing.
                double? bodyWindow = TryParseRetryWindowSecondsFromBody(errorBody: responseBody);
                if (bodyWindow.HasValue) retryAfter = (int)Math.Ceiling(a: bodyWindow.Value);
            }

            return new LlmClientException(
                message: status > 0 ? errorDetail : "No readable HTTP response.",
                errorCode: code,
                httpStatus: status > 0 ? status : null,
                retryAfterSeconds: retryAfter,
                providerErrorBody: LlmErrorPresentation.ScrubProviderError(text: responseBody))
                { IsLocalEndpoint = localEndpoint };
        }

        private static string RequestAuthorization(IReadOnlyList<KeyValuePair<string, string>> headers)
        {
            foreach (KeyValuePair<string, string> header in headers)
                if (string.Equals(a: header.Key, b: "Authorization", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a: header.Key, b: "x-api-key", comparisonType: StringComparison.OrdinalIgnoreCase))
                    return header.Value;
            return "";
        }

        private static int? TryParseRetryAfterHeaders(IReadOnlyDictionary<string, IEnumerable<string>>? headers)
        {
            if (headers == null || headers.Count == 0) return null;

            string? retryMsHeader = GetHeaderValues(headers: headers, name: "Retry-After-Ms")?.FirstOrDefault();
            if (!string.IsNullOrEmpty(value: retryMsHeader) &&
                float.TryParse(s: retryMsHeader, style: System.Globalization.NumberStyles.Float,
                    provider: System.Globalization.CultureInfo.InvariantCulture, result: out float retryMs))
                return (int)Math.Ceiling(a: retryMs / 1000f);

            string? retryHeader = GetHeaderValues(headers: headers, name: "Retry-After")?.FirstOrDefault();
            if (int.TryParse(s: retryHeader, result: out int parsedRetry)) return parsedRetry;

            return null;
        }

        private static IEnumerable<string>? GetHeaderValues(IReadOnlyDictionary<string, IEnumerable<string>> headers,
            string name)
        {
            foreach (KeyValuePair<string, IEnumerable<string>> kv in headers)
                if (string.Equals(a: kv.Key, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return kv.Value;

            return null;
        }

        private static bool IsTransientLocalLlmReloadError(int httpStatus, string responseBody, string transportError)
        {
            string text = $"{responseBody ?? ""} {transportError ?? ""}".ToLowerInvariant();

            if (!(text.Contains(value: "model reloaded") ||
                  text.Contains(value: "model is loading") ||
                  text.Contains(value: "loading the model") ||
                  text.Contains(value: "model not ready")))
                return false;

            if (httpStatus == 401 || httpStatus == 403) return false;

            return true;
        }

        private static LlmErrorCode MapHttpStatus(int status, string body, string fallback)
        {
            string text = ((body ?? "") + " " + (fallback ?? "")).ToLowerInvariant();
            if (status == 413) return LlmErrorCode.ContextLengthExceeded;

            if (status == 401 || status == 403) return LlmErrorCode.AuthExpired;

            if (status == 409 || text.Contains(value: "quota") || text.Contains(value: "quota_exceeded"))
                return LlmErrorCode.QuotaExceeded;

            // WHY: 402 says the provider account is out of credit. Replaying it with the same key
            // returns the same 402 forever, so it must NOT reach the transient ProviderError bucket
            // that the retry/fallback decorators replay. Checked after the quota branch on purpose:
            // a 402 whose body already says "quota" keeps the older, equally permanent QuotaExceeded.
            if (status == 402) return LlmErrorCode.PaymentRequired;

            if (status == 429 || ContainsRateLimitToken(lowerText: text)) return LlmErrorCode.RateLimited;

            // WHY: llama.cpp-family servers (llama-server, LM Studio, Jan) refuse an oversized prompt with
            // HTTP 400, type "exceed_context_size_error" and the message "request (N tokens) exceeds the
            // available context size (M tokens)". Neither is an OpenAI phrasing, so this 400 used to become
            // a plain InvalidRequest and the orchestrator's overflow recovery never ran. Both the structured
            // type and the human phrase are matched because proxies differ in which of the two survives.
            if (text.Contains(value: "context_length_exceeded") || text.Contains(value: "exceed_context_size") ||
                text.Contains(value: "exceeds the available context size") ||
                text.Contains(value: "exceeds the context length") ||
                text.Contains(value: "maximum context") || text.Contains(value: "context window") ||
                text.Contains(value: "too many tokens") || text.Contains(value: "token limit") ||
                text.Contains(value: "prompt is too long") || text.Contains(value: "input is too long"))
                return LlmErrorCode.ContextLengthExceeded;

            if (status == 400 || status == 422) return LlmErrorCode.InvalidRequest;

            // WHY: 408 is the one 4xx a replay can actually clear, so it is classified before the
            // permanent-4xx sweep below (and matches IsRetryableHttpStatus, which already retries it).
            if (status == 408) return LlmErrorCode.Timeout;

            if (status >= 500 || status == 0) return LlmErrorCode.BackendUnavailable;

            // WHY: every remaining 4xx (404 model/route missing, 405, 410, 451, ...) is a permanent
            // refusal. Falling through to ProviderError made the streaming retry and the fallback
            // decorator replay it as if the backend were merely flaky, multiplying the user's wait
            // by the retry budget for an answer that could never change.
            if (status >= 400 && status < 500) return LlmErrorCode.PermanentProviderError;

            return LlmErrorCode.ProviderError;
        }

        /// <summary>
        /// Conservative rate-limit detection in (lowercased) error text: a bare "rate" substring also
        /// matched "generate"/"moderate" and misclassified unrelated errors as RateLimited, so only
        /// specific provider phrasings count. HTTP 429 is handled by status in <see cref="MapHttpStatus"/>.
        /// </summary>
        private static bool ContainsRateLimitToken(string lowerText)
        {
            return lowerText.Contains(value: "rate limit") ||
                   lowerText.Contains(value: "rate-limit") ||
                   lowerText.Contains(value: "rate_limit") ||
                   lowerText.Contains(value: "ratelimit") ||
                   lowerText.Contains(value: "too many requests");
        }

        /// <summary>EditMode tests: HTTP status + body/detail text → typed error code classification.</summary>
        internal static LlmErrorCode MapHttpStatusForTests(int status, string body, string fallback)
        {
            return MapHttpStatus(status: status, body: body, fallback: fallback);
        }

        /// <summary>EditMode tests: the typed HTTP exception built from a provider error response,
        /// so tests can assert the exception message never carries the raw/untruncated body.</summary>
        internal static LlmClientException BuildHttpExceptionForTests(int status, string body)
        {
            return BuildHttpException(statusCode: status, responseBody: body,
                errorDetail: FormatHttpErrorForLog(status: status, body: body), responseHeaders: null);
        }

        /// <summary>Formats provider failures for diagnostics using recognized categories and fields.</summary>
        internal static string FormatHttpErrorForLog(int status, string body)
        {
            string result = $"HTTP {status}";
            if (string.IsNullOrWhiteSpace(value: body)) return result;

            // WHY: Any provider field can echo the prompt. Emit vocabulary controlled by the client.
            string detail = MapHttpStatus(status: status, body: body, fallback: "") switch
            {
                LlmErrorCode.ContextLengthExceeded => "request exceeds the context window",
                LlmErrorCode.RateLimited => "provider rate limit",
                LlmErrorCode.QuotaExceeded => "provider quota exceeded",
                LlmErrorCode.PaymentRequired => "provider payment required",
                LlmErrorCode.AuthExpired when status == 401 => "authentication rejected (provider body redacted)",
                LlmErrorCode.AuthExpired when body.IndexOf(value: "region is not supported",
                    comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 => "region is not supported",
                LlmErrorCode.AuthExpired => "access forbidden",
                LlmErrorCode.InvalidRequest when body.IndexOf(value: "missing model",
                    comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 => "missing model",
                LlmErrorCode.InvalidRequest => "provider rejected the request",
                LlmErrorCode.BackendUnavailable => "provider unavailable",
                _ => "provider request failed"
            };
            return result + ": " + detail;
        }

        internal static MEAI.ChatResponse ParseResponse(string json, ILog? log = null, bool allowOrphanClose = true)
        {
            ILog logger = log ?? NullLog.Instance;
            try
            {
                JObject root = JObject.Parse(json: json);
                JArray choices = root[propertyName: "choices"] as JArray;
                if (choices == null || choices.Count == 0)
                    return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: ""));

                JToken choice0 = choices[index: 0];
                JToken msg = choice0?["message"];
                string raw = msg is JObject message
                    ? ExtractMessageContentString(contentToken: message[propertyName: "content"])
                    : msg?.Type == JTokenType.String ? msg.Value<string>() ?? "" : "";
                string reasoning = ExtractReasoningFieldText(obj: msg as JObject);
                string content = raw;
                if (LlmReasoningText.HasThinkTag(text: raw))
                {
                    StringBuilder hidden = new();
                    ThinkBlockStreamFilter filter = new(allowOrphanClose: allowOrphanClose)
                        { ReasoningSink = part => hidden.Append(value: part) };
                    content = filter.ProcessChunk(chunk: raw) + filter.Flush();
                    reasoning += hidden.ToString();
                }

                JArray toolCalls = msg?["tool_calls"] as JArray;
                bool hasToolCalls = toolCalls != null && toolCalls.Count > 0;

                List<MEAI.AIContent> contents = new();
                // WHY: In a reported incident reasoning_content ended up in the persisted note instead
                // of the answer. Keep the reasoning in the diagnostic TextReasoningContent only.
                if (!string.IsNullOrEmpty(value: reasoning))
                    contents.Add(item: new MEAI.TextReasoningContent(text: reasoning));

                if (!string.IsNullOrEmpty(value: content)) contents.Add(item: new MEAI.TextContent(text: content));

                if (hasToolCalls)
                    foreach (JToken tc in toolCalls)
                    {
                        JObject func = tc[key: "function"] as JObject;
                        if (func == null)
                        {
                            logger.Warn(
                                message:
                                "MeaiOpenAiChatClient: dropped non-streaming tool call without a 'function' object.",
                                tag: LogTag.Llm);
                            continue;
                        }

                        contents.Add(item: ParseNonStreamingToolCall(tc: tc, func: func, log: logger));
                    }

                MEAI.ChatMessage assistant = new(role: MEAI.ChatRole.Assistant, contents: contents);
                string wireId = root[propertyName: "id"]?.ToString();
                if (string.IsNullOrWhiteSpace(value: wireId))
                    // WHY: llama.cpp / LM Studio omit the response id. A stable per-response id is
                    // what groups streamed updates into messages downstream, so synthesize one.
                    wireId = SynthResponseId();
                else
                    wireId = wireId.Trim();

                assistant.MessageId = wireId;
                MEAI.ChatResponse response = new(message: assistant)
                {
                    ResponseId = wireId
                };

                string finishValue = choice0?["finish_reason"]?.ToString();
                if (!string.IsNullOrWhiteSpace(value: finishValue))
                    response.FinishReason = MapFinishReason(value: finishValue.Trim());

                // WHY: the provider names the model it ACTUALLY served (a proxy/router may pick a different
                // one than the client asked for, and under ServerManagedApi the client asks for nothing at
                // all). Carrying it out is what lets usage history and cost telemetry report the truth.
                string servedModel = root[propertyName: "model"]?.ToString();
                if (!string.IsNullOrWhiteSpace(value: servedModel)) response.ModelId = servedModel.Trim();

                if (root[propertyName: "usage"] is JObject usage)
                    response.Usage = BuildUsageDetailsFromOpenAiUsageObject(usage: usage);

                return response;
            }
            catch (Exception ex)
            {
                logger.Warn(
                    message:
                    $"MeaiOpenAiChatClient: failed to parse non-streaming response JSON - returning empty assistant message: {ex.Message}",
                    tag: LogTag.Llm);
                return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: ""));
            }
        }

        /// <summary>
        /// Parses ONE non-streaming tool call. Malformed <c>arguments</c> JSON degrades only THIS
        /// call: it is surfaced with the shared parse-error markers (same contract as the streaming
        /// accumulator; <see cref="ToolExecutionPolicy"/> turns it into a failed call) instead of
        /// wiping the assistant text and every other tool call in the message.
        /// </summary>
        private static MEAI.FunctionCallContent ParseNonStreamingToolCall(JToken tc, JObject func, ILog log)
        {
            string callId = tc[key: "id"]?.ToString() ?? "";
            string name = func[propertyName: "name"]?.ToString() ?? "";
            string argsJson = func[propertyName: "arguments"]?.ToString() ?? "{}";

            Dictionary<string, object?> args;
            try
            {
                args = JsonConvert.DeserializeObject<Dictionary<string, object?>>(value: argsJson,
                           settings: ToolExecutionPolicy.RawArgumentJsonSettings(name: name))
                       ?? new Dictionary<string, object?>();
            }
            catch (JsonException ex)
            {
                log.Warn(
                    message:
                    $"MeaiOpenAiChatClient: non-streaming tool call '{name}' (id='{callId}') had malformed arguments JSON - " +
                    $"surfacing raw string via parse-error markers instead of dropping the whole message: {ex.Message}",
                    tag: LogTag.Llm);
                args = new Dictionary<string, object?>
                {
                    { ToolCallArgumentMarkers.RawArgumentsKey, argsJson },
                    { ToolCallArgumentMarkers.ParseErrorKey, true }
                };
            }

            return new MEAI.FunctionCallContent(callId: callId, name: name, arguments: args);
        }

        /// <summary>
        /// Reads the provider reasoning field from an OpenAI-compatible delta/message object.
        /// Covers DeepSeek/Qwen <c>reasoning_content</c> plus the <c>reasoning</c> and
        /// <c>reasoningContent</c> and <c>reasoning_text</c> spellings used by other OpenAI-compatible servers.
        /// </summary>
        private static string ExtractReasoningFieldText(JObject obj)
        {
            if (obj == null) return "";

            string text = ExtractMessageContentString(contentToken: obj[propertyName: "reasoning_content"]);
            if (!string.IsNullOrEmpty(value: text)) return text;
            text = ExtractMessageContentString(contentToken: obj[propertyName: "reasoning"]);
            if (!string.IsNullOrEmpty(value: text)) return text;
            text = ExtractMessageContentString(contentToken: obj[propertyName: "reasoningContent"]);
            return !string.IsNullOrEmpty(value: text)
                ? text
                : ExtractMessageContentString(contentToken: obj[propertyName: "reasoning_text"]);
        }

        private static string ExtractMessageContentString(JToken contentToken)
        {
            if (contentToken == null || contentToken.Type == JTokenType.Null) return "";

            if (contentToken.Type == JTokenType.String) return contentToken.Value<string>() ?? "";

            if (contentToken.Type == JTokenType.Array)
            {
                StringBuilder sb = new();
                foreach (JToken part in contentToken)
                    if (part.Type == JTokenType.String)
                    {
                        if (sb.Length > 0) sb.Append(value: '\n');

                        sb.Append(value: part.ToString());
                    }
                    else if (part is JObject o)
                    {
                        string t = o[propertyName: "text"]?.ToString();
                        if (!string.IsNullOrEmpty(value: t))
                        {
                            if (sb.Length > 0) sb.Append(value: '\n');

                            sb.Append(value: t);
                        }
                    }

                return sb.ToString();
            }

            return contentToken.ToString();
        }

        /// <summary>
        /// Locates the payload of one SSE line WITHOUT allocating: the <c>[start, end)</c> range of the
        /// value after <c>data:</c>, trimmed exactly like <c>line.Trim().Substring(5).TrimStart()</c>.
        /// Returns <c>false</c> for blanks, comments and any other non-<c>data:</c> line.
        /// <para>
        /// WHY indices instead of strings: this runs once per streamed SSE line — hundreds of times per
        /// turn, on WebGL's single thread. The previous shape allocated <c>Trim</c> + <c>Substring</c> +
        /// <c>TrimStart</c> throwaway strings, and did it TWICE per line because the <c>[DONE]</c> check
        /// repeated the same framing. Finding where the JSON starts does not need a copy of the line.
        /// </para>
        /// </summary>
        private static bool TryGetSseDataRange(string line, out int start, out int end)
        {
            start = 0;
            end = 0;
            if (string.IsNullOrEmpty(value: line)) return false;

            int first = 0;
            while (first < line.Length && char.IsWhiteSpace(c: line[index: first])) first++;

            int last = line.Length - 1;
            while (last >= first && char.IsWhiteSpace(c: line[index: last])) last--;

            // WHY: OpenAI uses "data: {...}"; some local servers (LM Studio, llama.cpp) omit the space after "data:".
            if (last - first + 1 < SseDataPrefix.Length ||
                string.Compare(strA: line, indexA: first, strB: SseDataPrefix, indexB: 0, length: SseDataPrefix.Length,
                    comparisonType: StringComparison.OrdinalIgnoreCase) != 0)
                return false;

            int payload = first + SseDataPrefix.Length;
            while (payload <= last && char.IsWhiteSpace(c: line[index: payload])) payload++;

            start = payload;
            end = last + 1;
            return true;
        }

        private const string SseDataPrefix = "data:";

        private const string SseDonePayload = "[DONE]";

        /// <summary>
        /// MEAI update metadata key carrying a backend generation-liveness signal. A backend that
        /// strips private reasoning still emits <c>generation_progress:{phase:processing}</c> SSE frames
        /// with empty <c>choices</c> while it thinks; only the whitelisted phase below is recognized.
        /// </summary>
        public const string GenerationProgressMetadataKey = "generation_progress";

        /// <summary>Whitelisted <c>generation_progress.phase</c> value treated as safe liveness progress.</summary>
        public const string GenerationProgressPhaseProcessing = "processing";

        /// <summary>
        /// MEAI update metadata key of the tool-call composing signal: the model is streaming a tool call's
        /// arguments, which show nothing until the call is complete. The value is the tool's name (empty when
        /// the provider has not sent it yet); <see cref="ToolCallComposingCharactersMetadataKey"/> carries the
        /// size. The update has no text and no content.
        /// </summary>
        public const string ToolCallComposingMetadataKey = "coreai_tool_call_composing";

        /// <summary>
        /// MEAI update metadata key next to <see cref="ToolCallComposingMetadataKey"/>: argument characters
        /// received so far in this response, over all its tool calls (an <see cref="int"/>).
        /// </summary>
        public const string ToolCallComposingCharactersMetadataKey = "coreai_tool_call_composing_characters";

        /// <summary>
        /// Argument characters between two composing signals. WHY a step: a signal per fragment would double
        /// the updates of a long call for a number nobody reads that often, and a short call needs none.
        /// </summary>
        public const int ToolCallComposingStepCharacters = 256;

        /// <summary>True when the payload range found by <see cref="TryGetSseDataRange"/> is <c>[DONE]</c>.</summary>
        private static bool IsSseDoneRange(string line, int start, int end)
        {
            return end - start == SseDonePayload.Length &&
                   string.CompareOrdinal(strA: line, indexA: start, strB: SseDonePayload, indexB: 0,
                       length: SseDonePayload.Length) == 0;
        }

        /// <summary>
        /// Parses ONE SSE line and returns its update, or <c>null</c> for blanks, comments,
        /// non-<c>data:</c> lines, <c>[DONE]</c> and payloads that carry nothing usable.
        /// <para>
        /// WHY a per-line entry point exists next to <see cref="ParseSseUpdates"/>: the streaming loop
        /// has exactly one line in hand, and routing it through the multi-line parser meant
        /// <c>line + "\n"</c> plus a <c>Split</c> array plus its parts — four allocations per token to
        /// re-discover a boundary the reader had already found.
        /// </para>
        /// </summary>
        private static MEAI.ChatResponseUpdate ParseSseLine(string line, SseToolCallAccumulator accumulator)
        {
            return ParseSseLine(line: line, accumulator: accumulator, contentFastPath: true);
        }

        private static MEAI.ChatResponseUpdate ParseSseLine(string line, SseToolCallAccumulator accumulator,
            bool contentFastPath)
        {
            if (!TryGetSseDataRange(line: line, start: out int start, end: out int end) ||
                end <= start ||
                IsSseDoneRange(line: line, start: start, end: end))
                return null;

            if (contentFastPath &&
                SseContentDeltaReader.TryRead(line: line, start: start, end: end,
                    delta: out SseContentDeltaReader.Delta delta))
                return BuildContentDeltaUpdate(delta: in delta, accumulator: accumulator);

            return ExtractDeltaUpdate(json: line.Substring(startIndex: start, length: end - start),
                accumulator: accumulator);
        }

        /// <summary>
        /// The update <see cref="ExtractDeltaUpdate"/> builds for a chunk <see cref="SseContentDeltaReader"/>
        /// accepted, step for step: the wire id is latched first, then the content (with its reasoning) or the
        /// reasoning alone, the served model, and the response and message ids. An accepted chunk has no tool
        /// calls, no usage and no finish reason, so those steps of the full path do nothing for it.
        /// </summary>
        private static MEAI.ChatResponseUpdate BuildContentDeltaUpdate(in SseContentDeltaReader.Delta delta,
            SseToolCallAccumulator accumulator)
        {
            accumulator.LatchWireId(wireId: delta.Id);
            // WHY the same split as the full parse: inline think text leaves the visible delta on both paths.
            string visible = accumulator.SplitThink(chunk: delta.Content, reasoning: out string inlineReasoning);
            string reasoning = (delta.Reasoning ?? "") + inlineReasoning;
            MEAI.ChatResponseUpdate update;
            if (!string.IsNullOrEmpty(value: visible))
            {
                update = new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: visible);
                if (!string.IsNullOrEmpty(value: reasoning))
                    update.Contents.Add(item: new MEAI.TextReasoningContent(text: reasoning));
            }
            else if (!string.IsNullOrEmpty(value: reasoning))
            {
                update = new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "");
                update.Contents = new List<MEAI.AIContent> { new MEAI.TextReasoningContent(text: reasoning) };
            }
            else
            {
                // WHY: the chunk was a possible tag the filter holds until the next one; the full parse yields nothing too.
                return null;
            }

            if (!string.IsNullOrWhiteSpace(value: delta.Model)) update.ModelId = delta.Model.Trim();

            update.ResponseId = accumulator.LatchedOrSyntheticId();
            update.MessageId = accumulator.MessageId;
            return update;
        }

        /// <summary>
        /// EditMode tests: every line of <paramref name="lines"/> through ONE accumulator (as one streamed
        /// attempt), with the content fast path on or off, so the two paths can be compared update by update.
        /// </summary>
        internal static List<MEAI.ChatResponseUpdate> ParseSseLinesForTests(IReadOnlyList<string> lines,
            bool contentFastPath)
        {
            SseToolCallAccumulator accumulator = new();
            List<MEAI.ChatResponseUpdate> updates = new(capacity: lines.Count);
            for (int index = 0; index < lines.Count; index++)
                updates.Add(item: ParseSseLine(line: lines[index: index], accumulator: accumulator,
                    contentFastPath: contentFastPath));

            return updates;
        }

        /// <summary>EditMode tests: true when the content fast path accepts the data line <paramref name="line"/>.</summary>
        internal static bool SseContentFastPathAcceptsForTests(string line)
        {
            return TryGetSseDataRange(line: line, start: out int start, end: out int end) && end > start &&
                   !IsSseDoneRange(line: line, start: start, end: end) &&
                   SseContentDeltaReader.TryRead(line: line, start: start, end: end,
                       delta: out SseContentDeltaReader.Delta _);
        }

        private static IEnumerable<MEAI.ChatResponseUpdate> ParseSseUpdates(string raw,
            SseToolCallAccumulator accumulator)
        {
            string[] lines = raw.Split(separator: '\n');
            foreach (string line in lines)
            {
                if (!TryGetSseDataRange(line: line, start: out int start, end: out int end) || end <= start) continue;

                if (IsSseDoneRange(line: line, start: start, end: end)) yield break;

                MEAI.ChatResponseUpdate update =
                    ExtractDeltaUpdate(json: line.Substring(startIndex: start, length: end - start),
                        accumulator: accumulator);
                if (update != null) yield return update;
            }
        }

        private static bool IsSseDoneLine(string line)
        {
            return TryGetSseDataRange(line: line, start: out int start, end: out int end) &&
                   IsSseDoneRange(line: line, start: start, end: end);
        }

        /// <summary>
        /// True when the delta already carries usage.
        /// <para>
        /// WHY hand-rolled: <c>OfType&lt;T&gt;().Any()</c> allocates a filter iterator plus its
        /// enumerator on every streamed delta. The question is one indexed walk over a couple of items.
        /// </para>
        /// </summary>
        private static bool HasUsageContent(MEAI.ChatResponseUpdate update)
        {
            IList<MEAI.AIContent> contents = update.Contents;
            if (contents == null) return false;

            for (int i = 0; i < contents.Count; i++)
                if (contents[index: i] is MEAI.UsageContent)
                    return true;

            return false;
        }

        /// <summary>EditMode tests: full SSE line(s) including the <c>data:</c> prefix.</summary>
        internal static IEnumerable<MEAI.ChatResponseUpdate> ParseSseUpdatesForTests(string raw)
        {
            return ParseSseUpdates(raw: raw, accumulator: new SseToolCallAccumulator());
        }

        internal static bool IsSseDoneLineForTests(string line)
        {
            return IsSseDoneLine(line: line);
        }

        /// <summary>
        /// EditMode tests: the single-line entry point the streaming loop uses. Must agree with
        /// <see cref="ParseSseUpdatesForTests"/> fed the same line — they frame the payload the same way.
        /// </summary>
        internal static MEAI.ChatResponseUpdate ParseSseLineForTests(string line)
        {
            return ParseSseLine(line: line, accumulator: new SseToolCallAccumulator());
        }

        /// <summary>
        /// EditMode tests: the payload range <see cref="ParseSseLine"/> extracts, or <c>null</c> for a
        /// line that is not an SSE <c>data:</c> line. Pins the allocation-free framing against the
        /// string shape it replaced (<c>line.Trim().Substring(5).TrimStart()</c>).
        /// </summary>
        internal static string SseDataPayloadForTests(string line)
        {
            return TryGetSseDataRange(line: line, start: out int start, end: out int end)
                ? line.Substring(startIndex: start, length: end - start)
                : null;
        }

        /// <summary>
        /// Parses one SSE data object and stamps the served model id onto the resulting update. OpenAI-
        /// compatible providers repeat <c>model</c> in every streamed chunk; carrying it out is how the
        /// consumer learns which model actually answered instead of echoing the client's configuration.
        /// </summary>
        private static MEAI.ChatResponseUpdate ExtractDeltaUpdate(string json, SseToolCallAccumulator accumulator)
        {
            JObject root;
            try
            {
                using StringReader source = new(s: json);
                using JsonTextReader reader = new(reader: source) { DateParseHandling = DateParseHandling.None };
                root = JObject.Load(reader: reader);
                while (reader.Read())
                {
                }
            }
            catch (JsonException)
            {
                throw MalformedSsePayload();
            }

            if (root[propertyName: "error"] != null || root[propertyName: "error_code"] != null)
            {
                string statusText = (root[propertyName: "error"] as JObject)?["code"]?.ToString() ??
                                    root[propertyName: "status_code"]?.ToString();
                int status = int.TryParse(s: statusText, result: out int reportedStatus) && reportedStatus >= 400 &&
                             reportedStatus <= 599
                    ? reportedStatus
                    : 502;
                string category = root[propertyName: "error_code"]?.ToString() ?? "";
                LlmErrorCode code =
                    string.Equals(a: category, b: "timeout", comparisonType: StringComparison.OrdinalIgnoreCase)
                        ? LlmErrorCode.Timeout
                        : MapHttpStatus(status: status, body: "", fallback: "");
                // WHY: Raw SSE error bodies may contain credentials or private diagnostics.
                throw new LlmClientException(message: "LLM streaming response reported an upstream error.",
                    errorCode: code, httpStatus: status);
            }

            string nativeType = root[propertyName: "type"]?.Value<string>();
            if (nativeType == "message_stop")
            {
                accumulator.AnthropicMessageStopped = true;
                return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "")
                {
                    ModelId = accumulator.AnthropicModel,
                    ResponseId = accumulator.LatchedOrSyntheticId(),
                    MessageId = accumulator.MessageId,
                    FinishReason = accumulator.AnthropicFinishReason ?? MEAI.ChatFinishReason.Stop
                };
            }

            if (nativeType == "message_start" || nativeType == "message_delta")
            {
                JObject reported = nativeType == "message_start"
                    ? root[propertyName: "message"]?["usage"] as JObject
                    : root[propertyName: "usage"] as JObject;
                if (nativeType == "message_start")
                {
                    accumulator.AnthropicModel = root[propertyName: "message"]?["model"]?.Value<string>();
                    accumulator.LatchWireId(wireId: root[propertyName: "message"]?["id"]?.Value<string>());
                }

                string nativeStopReason = root[propertyName: "delta"]?["stop_reason"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(value: nativeStopReason))
                    accumulator.AnthropicFinishReason = MapFinishReason(value: nativeStopReason);
                JObject deltaUsage = new();
                foreach (JProperty counter in reported?.Properties() ?? Enumerable.Empty<JProperty>())
                {
                    if (counter.Value.Type != JTokenType.Integer) continue;
                    long current = counter.Value.Value<long>();
                    long previous = accumulator.AnthropicUsage[propertyName: counter.Name]?.Value<long>() ?? 0;
                    deltaUsage[propertyName: counter.Name] = Math.Max(val1: 0L, val2: current - previous);
                    accumulator.AnthropicUsage[propertyName: counter.Name] = current;
                }

                if (deltaUsage[propertyName: "input_tokens"] == null) deltaUsage[propertyName: "input_tokens"] = 0;
                MEAI.ChatResponseUpdate measured =
                    TryParseStreamingUsageChunk(obj: new JObject { [propertyName: "usage"] = deltaUsage });
                if (measured == null && !string.IsNullOrWhiteSpace(value: nativeStopReason))
                    measured = new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "");
                if (measured != null)
                {
                    measured.ModelId = accumulator.AnthropicModel;
                    measured.ResponseId = accumulator.LatchedOrSyntheticId();
                    measured.MessageId = accumulator.MessageId;
                    if (!string.IsNullOrWhiteSpace(value: nativeStopReason))
                        measured.FinishReason = accumulator.AnthropicFinishReason;
                }

                return measured;
            }

            if (nativeType == "content_block_delta" &&
                root[propertyName: "delta"]?["type"]?.Value<string>() == "text_delta")
                return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant,
                        content: root[propertyName: "delta"]?["text"]?.Value<string>() ?? "")
                    { ModelId = accumulator.AnthropicModel };
            ValidateSsePayload(root: root);
            accumulator.LatchWireId(wireId: root[propertyName: "id"]?.ToString());
            string finishValue = (root[propertyName: "choices"] as JArray)?.First?["finish_reason"]?.ToString();
            MEAI.ChatResponseUpdate update = ExtractDeltaUpdateCore(obj: root, accumulator: accumulator);
            if (update == null && !string.IsNullOrWhiteSpace(value: finishValue))
                update = new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "");
            if (update == null) return null;

            if (!HasUsageContent(update: update))
            {
                MEAI.ChatResponseUpdate usageUpdate = TryParseStreamingUsageChunk(obj: root);
                if (usageUpdate != null)
                    foreach (MEAI.AIContent usageContent in usageUpdate.Contents)
                        update.Contents.Add(item: usageContent);
            }

            string servedModel = root[propertyName: "model"]?.ToString();
            if (string.IsNullOrEmpty(value: update.ModelId) && !string.IsNullOrWhiteSpace(value: servedModel))
                update.ModelId = servedModel.Trim();

            // WHY: one latch per attempt (the accumulator is created fresh per attempt): the first
            // chunk carrying a wire id fixes the response identity, later id-less chunks backfill
            // from it, and id-less providers share one synthetic id for the whole attempt.
            string wireId = accumulator.LatchedOrSyntheticId();
            update.ResponseId = wireId;
            update.MessageId = accumulator.MessageId;

            if (!string.IsNullOrWhiteSpace(value: finishValue))
                update.FinishReason = MapFinishReason(value: finishValue.Trim());

            return update;
        }

        private static MEAI.ChatResponseUpdate ExtractDeltaUpdateCore(JObject obj, SseToolCallAccumulator accumulator)
        {
            try
            {
                JToken choice0 = null;
                if (obj[propertyName: "choices"] is JArray choiceArr && choiceArr.Count > 0)
                    choice0 = choiceArr[index: 0];

                if (choice0 == null || choice0.Type != JTokenType.Object)
                    return TryParseStreamingUsageChunk(obj: obj) ?? TryParseGenerationProgressChunk(obj: obj);

                JObject choice = (JObject)choice0;
                JToken delta = choice[propertyName: "delta"];

                if (delta != null && delta.Type == JTokenType.Object)
                {
                    JObject deltaObj = (JObject)delta;
                    string reasoningDelta = ExtractReasoningFieldText(obj: deltaObj);

                    string deltaContent = deltaObj[propertyName: "content"]?.ToString();
                    JArray toolCallsArray = deltaObj[propertyName: "tool_calls"] as JArray;

                    if (toolCallsArray != null && toolCallsArray.Count > 0)
                        foreach (JToken tc in toolCallsArray)
                        {
                            int? index = tc[key: "index"]?.Value<int>();
                            string callId = tc[key: "id"]?.ToString();
                            JToken func = tc[key: "function"];
                            string name = func?["name"]?.ToString();
                            string argsFrag = func?["arguments"]?.ToString();

                            accumulator.Feed(index: index, callId: callId, name: name, argumentsFragment: argsFrag);
                        }

                    // WHY split here: inline think text (closed, orphan or unterminated) becomes reasoning content at
                    // the transport, with the same rules across chunk boundaries, so no consumer sees the tags.
                    string visibleDelta = accumulator.SplitThink(chunk: deltaContent,
                        reasoning: out string inlineReasoning);
                    reasoningDelta = (reasoningDelta ?? "") + inlineReasoning;
                    if (!string.IsNullOrEmpty(value: visibleDelta))
                    {
                        MEAI.ChatResponseUpdate contentUpdate =
                            new(role: MEAI.ChatRole.Assistant, content: visibleDelta);
                        if (!string.IsNullOrEmpty(value: reasoningDelta))
                            contentUpdate.Contents.Add(item: new MEAI.TextReasoningContent(text: reasoningDelta));

                        return contentUpdate;
                    }

                    if (!string.IsNullOrEmpty(value: reasoningDelta))
                    {
                        // WHY: DeepSeek/Qwen reasoning models stream their thinking as
                        // delta.reasoning_content with content=null. Surfacing it as
                        // TextReasoningContent (never TextContent) keeps the visible answer clean
                        // while still counting as a REAL parsed delta, so the empty-stream
                        // retry/fallback does not fire on a turn that is actively thinking.
                        MEAI.ChatResponseUpdate reasoningUpdate = new(role: MEAI.ChatRole.Assistant, content: "");
                        reasoningUpdate.Contents = new List<MEAI.AIContent>
                        {
                            new MEAI.TextReasoningContent(text: reasoningDelta)
                        };
                        return reasoningUpdate;
                    }
                }

                // WHY: Local servers (LM Studio / llama.cpp) sometimes stream only `message` or `text` per chunk.
                JToken messageToken = choice[propertyName: "message"];
                string rawMessage = messageToken is JObject messageObject
                    ? ExtractMessageContentString(contentToken: messageObject[propertyName: "content"])
                    : messageToken?.Type == JTokenType.String
                        ? messageToken.Value<string>() ?? ""
                        : "";
                MEAI.ChatResponseUpdate messageUpdate = SplitThinkUpdate(raw: rawMessage, accumulator: accumulator);
                if (messageUpdate != null) return messageUpdate;

                JToken legacyText = choice[propertyName: "text"];
                if (legacyText != null && legacyText.Type == JTokenType.String)
                {
                    MEAI.ChatResponseUpdate legacyUpdate =
                        SplitThinkUpdate(raw: legacyText.Value<string>() ?? "", accumulator: accumulator);
                    if (legacyUpdate != null) return legacyUpdate;
                }

                return TryParseStreamingUsageChunk(obj: obj) ?? TryParseGenerationProgressChunk(obj: obj);
            }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException ||
                                       ex is InvalidOperationException || ex is FormatException ||
                                       ex is OverflowException)
            {
                throw MalformedSsePayload();
            }
        }

        /// <summary>
        /// An update for whole-message text a local server streams per chunk: its visible part and its inline
        /// reasoning, split by the attempt's stream filter; null when nothing visible or hidden is ready.
        /// </summary>
        private static MEAI.ChatResponseUpdate SplitThinkUpdate(string raw, SseToolCallAccumulator accumulator)
        {
            if (string.IsNullOrEmpty(value: raw)) return null;

            string visible = accumulator.SplitThink(chunk: raw, reasoning: out string reasoning);
            bool hasVisible = !string.IsNullOrEmpty(value: visible);
            if (!hasVisible && string.IsNullOrEmpty(value: reasoning)) return null;

            MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: hasVisible ? visible : "");
            if (!hasVisible) update.Contents = new List<MEAI.AIContent>();
            if (!string.IsNullOrEmpty(value: reasoning))
                update.Contents.Add(item: new MEAI.TextReasoningContent(text: reasoning));
            return update;
        }

        private static LlmClientException MalformedSsePayload()
        {
            return new LlmClientException(message: "LLM streaming response contained a malformed data payload.",
                errorCode: LlmErrorCode.ProviderError);
        }

        private static bool HasSseValue(JToken token)
        {
            return token != null && token.Type != JTokenType.Null;
        }

        private static void RequireSseType(JToken token, JTokenType type)
        {
            if (HasSseValue(token: token) && token.Type != type) throw MalformedSsePayload();
        }

        private static void ValidateSsePayload(JObject root)
        {
            RequireSseType(token: root[propertyName: "choices"], type: JTokenType.Array);
            RequireSseType(token: root[propertyName: "usage"], type: JTokenType.Object);
            if (root[propertyName: "usage"] is JObject usage)
                foreach (string counter in new[] { "prompt_tokens", "completion_tokens", "total_tokens" })
                {
                    RequireSseType(token: usage[propertyName: counter], type: JTokenType.Integer);
                    if (HasSseValue(token: usage[propertyName: counter]) &&
                        (!int.TryParse(s: usage[propertyName: counter].ToString(), result: out int value) || value < 0))
                        throw MalformedSsePayload();
                }

            if (root[propertyName: "choices"] is not JArray choices) return;
            foreach (JToken choice in choices)
            {
                if (choice is not JObject) throw MalformedSsePayload();
                RequireSseType(token: choice[key: "finish_reason"], type: JTokenType.String);
                RequireSseType(token: choice[key: "text"], type: JTokenType.String);
                RequireSseType(token: choice[key: "delta"], type: JTokenType.Object);
                if (HasSseValue(token: choice[key: "message"]) && choice[key: "message"].Type != JTokenType.String &&
                    choice[key: "message"].Type != JTokenType.Object) throw MalformedSsePayload();
                if (choice[key: "delta"] is not JObject delta) continue;
                RequireSseType(token: delta[propertyName: "content"], type: JTokenType.String);
                RequireSseType(token: delta[propertyName: "tool_calls"], type: JTokenType.Array);
                if (delta[propertyName: "tool_calls"] is not JArray toolCalls) continue;
                foreach (JToken toolCall in toolCalls)
                {
                    if (toolCall is not JObject) throw MalformedSsePayload();
                    RequireSseType(token: toolCall[key: "index"], type: JTokenType.Integer);
                    if (HasSseValue(token: toolCall[key: "index"]) &&
                        (!int.TryParse(s: toolCall[key: "index"].ToString(), result: out int index) || index < 0))
                        throw MalformedSsePayload();
                    RequireSseType(token: toolCall[key: "id"], type: JTokenType.String);
                    RequireSseType(token: toolCall[key: "function"], type: JTokenType.Object);
                    if (toolCall[key: "function"] is JObject function)
                    {
                        RequireSseType(token: function[propertyName: "name"], type: JTokenType.String);
                        RequireSseType(token: function[propertyName: "arguments"], type: JTokenType.String);
                    }
                }
            }
        }

        private static bool IsSemanticStreamingProgress(MEAI.ChatResponseUpdate update)
        {
            if (update == null) return false;
            if (!string.IsNullOrEmpty(value: update.Text)) return true;
            return update.Contents?.Any(content => (content is MEAI.TextReasoningContent reasoning &&
                                                    !string.IsNullOrEmpty(value: reasoning.Text)) ||
                                                   content is MEAI.FunctionCallContent) == true;
        }

        private static LlmProviderResponseState GetProviderResponseState(MEAI.ChatOptions options)
        {
            return options?.AdditionalProperties?.TryGetValue(key: LlmProviderResponseState.MetadataKey,
                       value: out object state) ==
                   true
                ? state as LlmProviderResponseState
                : null;
        }

        /// <summary>
        /// Backend generation liveness: an SSE object shaped
        /// <c>generation_progress:{phase:processing},choices:[]</c> becomes a metadata-only update that
        /// counts as a parsed delta without extending the semantic response-wait deadline or carrying
        /// any text or reasoning. WHY only the whitelisted phase: the backend strips private
        /// reasoning before emitting progress, so every other field on the object is ignored and any
        /// unknown phase (or none) falls back to null, keeping unknown extensions backward compatible.
        /// </summary>
        private static MEAI.ChatResponseUpdate TryParseGenerationProgressChunk(JObject obj)
        {
            if (obj[propertyName: "generation_progress"] is not JObject progress) return null;

            string phase = progress[propertyName: "phase"]?.ToString()?.Trim() ?? "";
            if (!string.Equals(a: phase, b: GenerationProgressPhaseProcessing,
                    comparisonType: StringComparison.OrdinalIgnoreCase))
                return null;

            MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: "");
            update.AdditionalProperties ??= new MEAI.AdditionalPropertiesDictionary();
            update.AdditionalProperties[key: GenerationProgressMetadataKey] = GenerationProgressPhaseProcessing;
            return update;
        }

        /// <summary>
        /// The metadata-only update that says a tool call is being composed (see
        /// <see cref="ToolCallComposingMetadataKey"/>).
        /// </summary>
        private static MEAI.ChatResponseUpdate BuildToolCallComposingUpdate(string toolName, int characters)
        {
            MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: "");
            update.AdditionalProperties ??= new MEAI.AdditionalPropertiesDictionary();
            update.AdditionalProperties[key: ToolCallComposingMetadataKey] = toolName ?? "";
            update.AdditionalProperties[key: ToolCallComposingCharactersMetadataKey] = characters;
            return update;
        }

        /// <summary>
        /// Reads the tool-call composing signal off <paramref name="update"/>; false for every other update.
        /// </summary>
        public static bool TryReadToolCallComposing(MEAI.ChatResponseUpdate update, out string toolName,
            out int characters)
        {
            toolName = "";
            characters = 0;
            MEAI.AdditionalPropertiesDictionary properties = update?.AdditionalProperties;
            if (properties == null ||
                !properties.TryGetValue(key: ToolCallComposingMetadataKey, value: out object name))
                return false;

            toolName = name as string ?? "";
            if (properties.TryGetValue(key: ToolCallComposingCharactersMetadataKey, value: out object size) &&
                size is int count)
                characters = Math.Max(val1: 0, val2: count);

            return true;
        }

        /// <summary>OpenAI streaming: final SSE object may have <c>choices: []</c> and root <c>usage</c> when <c>stream_options.include_usage</c> is set.</summary>
        private static MEAI.ChatResponseUpdate TryParseStreamingUsageChunk(JObject obj)
        {
            JToken usageTok = obj[propertyName: "usage"];
            if (usageTok == null || usageTok.Type == JTokenType.Null) return null;

            if (usageTok is not JObject uo) return null;

            MEAI.UsageDetails details = BuildUsageDetailsFromOpenAiUsageObject(usage: uo);
            if (details == null) return null;

            MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: "");
            update.Contents = new List<MEAI.AIContent> { new MEAI.UsageContent(details: details) };
            return update;
        }

        /// <summary>
        /// Maps an OpenAI <c>usage</c> object onto <see cref="MEAI.UsageDetails"/>: the three counters
        /// MEAI types (input/output/total), everything else flattened into <c>AdditionalCounts</c>.
        /// </summary>
        /// <remarks>
        /// WHY no typed <c>CachedInputTokenCount</c>/<c>ReasoningTokenCount</c>: those properties were
        /// added in Microsoft.Extensions.AI 10.x, and CoreAI ships as SOURCE compiled inside the
        /// consumer, whose floor is 9.10.2 (Unity 6 substitutes its own System.Text.Json 8.0.0.0, so the
        /// consumer cannot move to 10.x). Writing them makes the framework fail to compile there.
        /// Cache and reasoning counters therefore travel with every other vendor counter in
        /// <c>AdditionalCounts</c>, which the native <c>UsageDetails.Add</c> sums key-by-key across
        /// roundtrips exactly like the typed fields would. One carrier, not two.
        /// </remarks>
        public static (long Input, long Cached, long Written) ReadPromptCacheUsage(JObject usage)
        {
            if (usage == null) return (0, 0, 0);

            JToken details = usage[propertyName: "prompt_tokens_details"] ?? usage[propertyName: "input_tokens_details"];
            long input = usage[propertyName: "prompt_tokens"]?.Value<long>() ??
                         usage[propertyName: "input_tokens"]?.Value<long>() ?? 0;
            long? anthropicRead = usage[propertyName: "cache_read_input_tokens"]?.Value<long>();
            long? anthropicWrite = usage[propertyName: "cache_creation_input_tokens"]?.Value<long>();
            if (details == null && (anthropicRead.HasValue || anthropicWrite.HasValue))
            {
                long read = anthropicRead ?? 0;
                long creation = anthropicWrite ?? 0;
                return (input + read + creation, read, creation);
            }

            long cached = details?["cached_tokens"]?.Value<long>() ?? 0;
            long written = details?["cache_write_tokens"]?.Value<long>() ??
                           usage[propertyName: "cache_write_tokens"]?.Value<long>() ?? 0;
            return (input, cached, written);
        }

        /// <summary>Maps provider usage onto MEAI's shared token counters.</summary>
        private static MEAI.UsageDetails BuildUsageDetailsFromOpenAiUsageObject(JObject usage)
        {
            long prompt = ReadPromptCacheUsage(usage: usage).Input;
            int completion = usage[propertyName: "completion_tokens"]?.ToObject<int>() ??
                             usage[propertyName: "output_tokens"]?.ToObject<int>() ?? 0;
            long total = usage[propertyName: "total_tokens"]?.Value<long>() ?? 0;
            MEAI.AdditionalPropertiesDictionary<long> additionalCounts = BuildAdditionalUsageCounts(usage: usage);
            if (prompt == 0 && completion == 0 && total == 0 &&
                (additionalCounts == null || additionalCounts.Count == 0))
                return null;

            if (total == 0) total = prompt + completion;

            return new MEAI.UsageDetails
            {
                InputTokenCount = prompt,
                OutputTokenCount = completion,
                TotalTokenCount = total,
                AdditionalCounts = additionalCounts
            };
        }

        /// <summary>
        /// Maps an OpenAI <c>finish_reason</c> string onto the native MEAI contract. Known values use
        /// the shared statics; anything else (e.g. a vendor-specific reason) is preserved verbatim so
        /// no provider signal is lost.
        /// </summary>
        private static MEAI.ChatFinishReason MapFinishReason(string value)
        {
            if (string.Equals(a: value, b: "stop", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: value, b: "end_turn", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: value, b: "stop_sequence", comparisonType: StringComparison.OrdinalIgnoreCase))
                return MEAI.ChatFinishReason.Stop;

            if (string.Equals(a: value, b: "length", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: value, b: "max_tokens", comparisonType: StringComparison.OrdinalIgnoreCase))
                return MEAI.ChatFinishReason.Length;

            if (string.Equals(a: value, b: "tool_calls", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: value, b: "tool_use", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: value, b: "function_call", comparisonType: StringComparison.OrdinalIgnoreCase))
                return MEAI.ChatFinishReason.ToolCalls;

            if (string.Equals(a: value, b: "content_filter", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a: value, b: "refusal", comparisonType: StringComparison.OrdinalIgnoreCase))
                return MEAI.ChatFinishReason.ContentFilter;

            return new MEAI.ChatFinishReason(value: value);
        }

        /// <summary>Synthetic per-response id for providers that omit the OpenAI response <c>id</c>.</summary>
        private static string SynthResponseId()
        {
            return "synth_chatcmpl_" + Guid.NewGuid().ToString(format: "N");
        }

        private static MEAI.AdditionalPropertiesDictionary<long> BuildAdditionalUsageCounts(JObject usage)
        {
            if (usage == null) return null;

            MEAI.AdditionalPropertiesDictionary<long> counts = new();
            AddAdditionalUsageCounts(counts: counts, token: usage, prefix: "");
            return counts.Count > 0 ? counts : null;
        }

        private static void AddAdditionalUsageCounts(
            MEAI.AdditionalPropertiesDictionary<long> counts,
            JToken token,
            string prefix)
        {
            if (counts == null || token == null) return;

            if (token is JObject obj)
            {
                foreach (JProperty property in obj.Properties())
                {
                    string childPrefix = string.IsNullOrEmpty(value: prefix)
                        ? property.Name
                        : prefix + "." + property.Name;
                    AddAdditionalUsageCounts(counts: counts, token: property.Value, prefix: childPrefix);
                }

                return;
            }

            if (token.Type != JTokenType.Integer || string.IsNullOrEmpty(value: prefix)) return;

            long value = token.Value<long>();
            // Only the three counters MEAI types are skipped here; every other leaf (cache reads and
            // writes, reasoning, audio, vendor extensions) keeps its dotted wire path as the key.
            if (value > 0 &&
                !string.Equals(a: prefix, b: "prompt_tokens", comparisonType: StringComparison.Ordinal) &&
                !string.Equals(a: prefix, b: "completion_tokens", comparisonType: StringComparison.Ordinal) &&
                !string.Equals(a: prefix, b: "total_tokens", comparisonType: StringComparison.Ordinal))
                counts[key: prefix] = value;
        }

        internal static MEAI.ChatResponseUpdate ParseSseDataLineForTests(string dataJson)
        {
            return ExtractDeltaUpdate(json: dataJson, accumulator: new SseToolCallAccumulator());
        }

        /// <summary>EditMode tests: simulated streaming updates built from a full response
        /// (WebGL non-native-streaming and the stream->non-stream fallback path).</summary>
        internal static List<MEAI.ChatResponseUpdate> FullResponseToSimulatedStreamingUpdatesForTests(
            MEAI.ChatResponse response)
        {
            return FullResponseToSimulatedStreamingUpdates(response: response).ToList();
        }

        /// <summary>
        /// EditMode tests: feed several streaming <c>delta</c> data-line JSON payloads into a single
        /// accumulator (mirroring multi-chunk <c>tool_calls</c> reassembly) then return the flushed update.
        /// </summary>
        internal static MEAI.ChatResponseUpdate AccumulateToolCallDeltasForTests(IEnumerable<string> dataJsonChunks)
        {
            SseToolCallAccumulator accumulator = new();
            foreach (string dataJson in dataJsonChunks) ExtractDeltaUpdate(json: dataJson, accumulator: accumulator);

            return accumulator.Flush();
        }

        /// <summary>
        /// EditMode tests: feed streaming <c>delta</c> data-line JSON payloads one by one and report,
        /// per chunk, which tool calls DrainCompleted() surfaced at that point (execute-as-you-stream
        /// timing), plus the final Flush() leftovers as the last element.
        /// </summary>
        internal static List<MEAI.ChatResponseUpdate> DrainPerChunkForTests(IEnumerable<string> dataJsonChunks)
        {
            SseToolCallAccumulator accumulator = new();
            List<MEAI.ChatResponseUpdate> perChunk = new();
            foreach (string dataJson in dataJsonChunks)
            {
                ExtractDeltaUpdate(json: dataJson, accumulator: accumulator);
                perChunk.Add(item: accumulator.DrainCompleted());
            }

            perChunk.Add(item: accumulator.Flush());
            return perChunk;
        }

        /// <summary>EditMode tests: direct access to the complete-JSON-object detector.</summary>
        internal static bool IsCompleteJsonObjectForTests(string s)
        {
            return SseToolCallAccumulator.IsCompleteJsonObject(s: s);
        }

        /// <summary>
        /// EditMode tests: replays <paramref name="dataJsonChunks"/> exactly as the streaming loop does
        /// (extract delta, then <c>DrainCompleted()</c> per line, then one <c>Flush()</c>) and reports how
        /// many times an argument buffer had to be materialised into a string. Guards the incremental
        /// completeness scan: the number must follow the count of tool calls, not the count of lines.
        /// </summary>
        internal static int ArgumentMaterialisationsForTests(IEnumerable<string> dataJsonChunks)
        {
            SseToolCallAccumulator accumulator = new();
            foreach (string dataJson in dataJsonChunks)
            {
                ExtractDeltaUpdate(json: dataJson, accumulator: accumulator);
                accumulator.DrainCompleted();
            }

            accumulator.Flush();
            return accumulator.ArgumentMaterialisations;
        }

        /// <summary>
        /// EditMode tests: feeds <paramref name="argumentFragments"/> into one streamed tool call and
        /// reports the INCREMENTAL verdict on "are the accumulated arguments exactly one JSON object?".
        /// Must equal <see cref="IsCompleteJsonObjectForTests"/> over the concatenation for every
        /// fragmentation — that equality is the whole safety argument for scanning each char once.
        /// </summary>
        internal static bool IncrementalArgumentsCompleteForTests(IEnumerable<string> argumentFragments)
        {
            SseToolCallAccumulator accumulator = new();
            foreach (string fragment in argumentFragments)
                accumulator.Feed(index: 0, callId: "call_probe", name: "probe", argumentsFragment: fragment);

            return accumulator.ArgumentsCompleteForTests(index: 0);
        }

        /// <summary>EditMode tests: marker key carrying the raw argument string when JSON parsing failed.</summary>
        internal static string ToolCallRawArgumentsKeyForTests => SseToolCallAccumulator.RawArgumentsKey;

        /// <summary>EditMode tests: marker key set when accumulated tool-call arguments could not be parsed.</summary>
        internal static string ToolCallParseErrorKeyForTests => SseToolCallAccumulator.ParseErrorKey;

        /// <summary>
        /// Accumulates OpenAI streaming <c>delta.tool_calls</c> fragments keyed by stable call id when
        /// present, otherwise by tool-call index. Parallel compliant calls accumulate independently.
        /// </summary>
        private sealed class SseToolCallAccumulator
        {
            internal JObject AnthropicUsage { get; } = new();
            internal string AnthropicModel { get; set; }
            internal MEAI.ChatFinishReason? AnthropicFinishReason { get; set; }
            internal bool AnthropicMessageStopped { get; set; }

            /// <summary>Marker key carrying the raw argument string when it failed to parse as JSON.</summary>
            internal const string RawArgumentsKey = ToolCallArgumentMarkers.RawArgumentsKey;

            /// <summary>Marker key (boolean) set when the accumulated arguments could not be parsed as JSON.</summary>
            internal const string ParseErrorKey = ToolCallArgumentMarkers.ParseErrorKey;

            private readonly List<PendingToolCall> _pending = new();
            private readonly Dictionary<string, PendingToolCall> _pendingById = new(comparer: StringComparer.Ordinal);
            private readonly Dictionary<int, PendingToolCall> _pendingByIndex = new();

            /// <summary>
            /// The provider's tool_calls order: ascending index (index-less calls last), ties broken by
            /// arrival. One cached delegate, because both <see cref="DrainCompleted"/> and
            /// <see cref="Flush"/> order by it and dependent pairs (create -> configure) must never run
            /// out of order.
            /// </summary>
            private static readonly Comparison<PendingToolCall> ByProviderOrder = (left, right) =>
            {
                int leftIndex = left.Index ?? int.MaxValue;
                int rightIndex = right.Index ?? int.MaxValue;
                return leftIndex != rightIndex
                    ? leftIndex.CompareTo(value: rightIndex)
                    : left.Sequence.CompareTo(value: right.Sequence);
            };

            // WHY: Tombstones for calls already surfaced by DrainCompleted(). One accumulator instance
            // exists per stream response (created fresh per attempt in GetStreamingResponseAsync),
            // so these are per-response by construction and need no explicit reset. They stop
            // misbehaving OpenAI-compat servers that re-send cumulative argument strings (or
            // trailing empty deltas) for a call that already drained and EXECUTED from creating a
            // fresh pending entry and running the call a second time.
            private readonly HashSet<int> _drainedIndexes = new();
            private readonly HashSet<string> _drainedIds = new(comparer: StringComparer.Ordinal);
            private bool _warnedIgnoredDrainedFragment;

            private readonly ILog _log;
            private int _nextSequence;

            /// <summary>
            /// How many times an accumulated argument buffer was materialised into a string. The
            /// completeness question is answered incrementally, so this must stay proportional to the
            /// number of tool calls, NOT to the number of streamed lines. Pinned by
            /// <c>MeaiOpenAiChatClientStreamHotPathEditModeTests</c>.
            /// </summary>
            internal int ArgumentMaterialisations { get; private set; }

            internal int FragmentVersion { get; private set; }

            /// <summary>Argument characters fed so far in this response, over all its tool calls.</summary>
            internal int FedArgumentCharacters { get; private set; }

            /// <summary>Name of the tool call that took the latest fragment; empty until a name arrived.</summary>
            internal string LastFedToolName { get; private set; } = "";

            /// <summary>
            /// The ONE place accumulated arguments turn into a string. Single funnel on purpose: it
            /// keeps the cost countable, and it makes an accidental "just call ToString() to check
            /// something" on a per-line path visible instead of silently quadratic.
            /// </summary>
            private string MaterialiseArguments(PendingToolCall pending)
            {
                ArgumentMaterialisations++;
                return pending.ArgumentsText();
            }

            /// <summary>EditMode tests: the incremental completeness verdict for one pending index.</summary>
            internal bool ArgumentsCompleteForTests(int index)
            {
                return _pendingByIndex.TryGetValue(key: index, value: out PendingToolCall pending) &&
                       pending.HasCompleteArgumentsJson;
            }

            /// <summary>Wire response id latched from the first chunk that carries one (per attempt).</summary>
            internal string LatchedResponseId { get; private set; }

            private string _syntheticResponseId;
            private string _messageId;

            internal string MessageId => _messageId ??= LatchedOrSyntheticId();

            public SseToolCallAccumulator(ILog log = null, bool allowOrphanClose = false)
            {
                _log = log ?? NullLog.Instance;
                _think = new ThinkBlockStreamFilter(allowOrphanClose: allowOrphanClose)
                    { ReasoningSink = span => _thinkSpans.Append(value: span) };
            }

            private readonly ThinkBlockStreamFilter _think;
            private readonly StringBuilder _thinkSpans = new();

            /// <summary>
            /// The visible part of one streamed content chunk; the inline reasoning it closed or continued goes to
            /// <paramref name="reasoning"/>. A possible tag split across chunks is held until the next one.
            /// </summary>
            public string SplitThink(string chunk, out string reasoning)
            {
                string visible = string.IsNullOrEmpty(value: chunk) ? "" : _think.ProcessChunk(chunk: chunk);
                reasoning = _thinkSpans.ToString();
                _thinkSpans.Clear();
                return visible;
            }

            /// <summary>What the stream filter still holds when the stream ends: visible text, or reasoning.</summary>
            public string FlushThink(out string reasoning)
            {
                string tail = _think.Flush();
                reasoning = _thinkSpans.ToString();
                _thinkSpans.Clear();
                return tail;
            }

            /// <summary>
            /// Latches the OpenAI wire response <c>id</c> for this attempt. First non-empty id wins,
            /// so later id-less chunks retain provider response metadata. The message id separately
            /// freezes at first emission, including when the wire id arrives after text.
            /// </summary>
            internal void LatchWireId(string wireId)
            {
                if (!string.IsNullOrWhiteSpace(value: wireId) && string.IsNullOrEmpty(value: LatchedResponseId))
                    LatchedResponseId = wireId.Trim();
            }

            /// <summary>
            /// The latched wire id, or one synthetic id shared by the whole attempt when the provider
            /// never sends any (same rule as the non-streaming path).
            /// </summary>
            internal string LatchedOrSyntheticId()
            {
                if (!string.IsNullOrEmpty(value: LatchedResponseId)) return LatchedResponseId;

                if (string.IsNullOrEmpty(value: _syntheticResponseId)) _syntheticResponseId = SynthResponseId();

                return _syntheticResponseId;
            }

            /// <summary>
            /// Feeds one streaming tool-call delta fragment. The first delta for an index creates the entry;
            /// later deltas update <paramref name="callId"/>/<paramref name="name"/> only when non-empty and
            /// always append <paramref name="argumentsFragment"/> to the same buffer, so name/id/args may
            /// arrive in any order across chunks.
            /// </summary>
            public void Feed(int? index, string callId, string name, string argumentsFragment)
            {
                if (!string.IsNullOrEmpty(value: callId) || !string.IsNullOrEmpty(value: name) ||
                    !string.IsNullOrEmpty(value: argumentsFragment)) FragmentVersion++;

                string stableId = string.IsNullOrWhiteSpace(value: callId) ? null : callId;
                PendingToolCall entry = ResolveEntry(index: index, stableId: stableId, name: name,
                    argumentsFragment: argumentsFragment);
                if (entry == null) return;

                if (!string.IsNullOrEmpty(value: stableId) && string.IsNullOrEmpty(value: entry.Id))
                {
                    entry.Id = stableId;
                    _pendingById[key: stableId] = entry;
                }

                if (!string.IsNullOrEmpty(value: name)) entry.Name = name;

                if (!string.IsNullOrEmpty(value: argumentsFragment))
                {
                    entry.AppendArguments(fragment: argumentsFragment);
                    FedArgumentCharacters += argumentsFragment.Length;
                }

                if (!string.IsNullOrEmpty(value: entry.Name)) LastFedToolName = entry.Name;
            }

            private PendingToolCall ResolveEntry(int? index, string stableId, string name, string argumentsFragment)
            {
                if (IsDrainedTombstone(index: index, stableId: stableId))
                {
                    if (!_warnedIgnoredDrainedFragment)
                    {
                        _warnedIgnoredDrainedFragment = true;
                        _log.Warn(
                            message:
                            "MeaiOpenAiChatClient: ignoring streamed tool-call fragment for an already-drained call " +
                            $"(index={(index.HasValue ? index.Value.ToString() : "n/a")}, id='{stableId ?? ""}') - " +
                            "provider re-sent cumulative arguments or a trailing empty delta after the call executed.",
                            tag: LogTag.Llm);
                    }

                    return null;
                }

                if (!string.IsNullOrEmpty(value: stableId) &&
                    _pendingById.TryGetValue(key: stableId, value: out PendingToolCall byId))
                {
                    AttachIndexIfSafe(entry: byId, index: index);
                    return byId;
                }

                if (index.HasValue && _pendingByIndex.TryGetValue(key: index.Value, value: out PendingToolCall byIndex))
                {
                    if (!string.IsNullOrEmpty(value: stableId) &&
                        !string.IsNullOrEmpty(value: byIndex.Id) &&
                        !string.Equals(a: byIndex.Id, b: stableId, comparisonType: StringComparison.Ordinal))
                        return CreateEntry(index: index, stableId: stableId);

                    return byIndex;
                }

                if (!index.HasValue && string.IsNullOrEmpty(value: stableId))
                {
                    if (_pending.Count == 1) return _pending[index: 0];

                    if (_pending.Count > 1)
                    {
                        // WHY: Attribute the fragment when it is NOT genuinely ambiguous: only a call
                        // whose accumulated argument JSON is still open can own more argument text,
                        // so a single open call among the pending ones is an unambiguous target.
                        PendingToolCall soleOpen = FindSoleOpenPendingCall();
                        if (soleOpen != null) return soleOpen;

                        MarkAmbiguousMissingIndex(name: name, argumentsFragment: argumentsFragment);
                        return null;
                    }
                }

                return CreateEntry(index: index, stableId: stableId);
            }

            /// <summary>
            /// True while the entry can still accept argument fragments: its accumulated arguments do
            /// not yet form one complete JSON object. A completed entry gaining anything further would
            /// only accumulate trailing junk, so it can never own a new fragment.
            /// </summary>
            private static bool IsOpenForMoreArguments(PendingToolCall pending)
            {
                return !pending.HasCompleteArgumentsJson;
            }

            /// <summary>
            /// Returns the single pending call whose arguments are still open, or null when zero or
            /// several are open (attribution of an id/index-less fragment truly ambiguous).
            /// </summary>
            private PendingToolCall FindSoleOpenPendingCall()
            {
                PendingToolCall sole = null;
                foreach (PendingToolCall pending in _pending)
                {
                    if (!IsOpenForMoreArguments(pending: pending)) continue;

                    if (sole != null) return null;

                    sole = pending;
                }

                return sole;
            }

            /// <summary>
            /// True when the fragment refers to a call that already drained (and executed). A fragment
            /// carrying a FRESH stable id that merely reuses a drained index is a genuinely new call,
            /// so the id check takes precedence over the index tombstone.
            /// </summary>
            private bool IsDrainedTombstone(int? index, string stableId)
            {
                if (!string.IsNullOrEmpty(value: stableId)) return _drainedIds.Contains(item: stableId);

                return index.HasValue && _drainedIndexes.Contains(item: index.Value);
            }

            private void AttachIndexIfSafe(PendingToolCall entry, int? index)
            {
                if (!index.HasValue || entry.Index.HasValue) return;

                if (_pendingByIndex.TryGetValue(key: index.Value, value: out PendingToolCall existing) &&
                    !ReferenceEquals(objA: existing, objB: entry))
                    return;

                entry.Index = index;
                _pendingByIndex[key: index.Value] = entry;
            }

            private PendingToolCall CreateEntry(int? index, string stableId)
            {
                PendingToolCall entry = new()
                {
                    Index = index,
                    Id = stableId,
                    Sequence = _nextSequence++
                };
                _pending.Add(item: entry);

                if (index.HasValue)
                {
                    _pendingByIndex[key: index.Value] = entry;
                    // WHY: A new call (fresh id) reusing a drained index takes the index over: id-less
                    // follow-up fragments for it must route here, not be swallowed by the tombstone.
                    _drainedIndexes.Remove(item: index.Value);
                }

                if (!string.IsNullOrEmpty(value: stableId)) _pendingById[key: stableId] = entry;

                return entry;
            }

            private void MarkAmbiguousMissingIndex(string name, string argumentsFragment)
            {
                // WHY: Poison only calls that could plausibly own the lost fragment (arguments still
                // open). Calls whose argument JSON is already complete cannot have been corrupted by
                // it; failing them too used to break ALL parallel tool calls on providers that
                // occasionally emit an index-less delta.
                int poisoned = 0;
                foreach (PendingToolCall pending in _pending)
                {
                    if (!IsOpenForMoreArguments(pending: pending)) continue;

                    pending.ForceParseError = true;
                    poisoned++;
                }

                _log.Warn(
                    message:
                    "MeaiOpenAiChatClient: streamed tool-call fragment had no id/index while multiple calls were pending; " +
                    $"dropping ambiguous fragment and marking {poisoned} still-open call(s) as parse errors " +
                    $"(name='{name ?? ""}', args length={argumentsFragment?.Length ?? 0}).",
                    tag: LogTag.Llm);
            }

            /// <summary>
            /// Drains pending calls whose accumulated arguments already form one COMPLETE JSON
            /// object, emitting them WITHOUT waiting for the stream to end. This is what lets the
            /// client execute tool calls while the model is still generating the rest of the turn
            /// (execute-as-you-stream). To preserve the provider's tool_calls index order across
            /// chunks (dependent pairs like create -> configure must never run out of order), only
            /// the longest CONTIGUOUS PREFIX of the (index, sequence) order in which every entry
            /// is ready is drained: an entry that is not ready yet (no name, ambiguity mark, or
            /// still-open JSON) blocks every later entry, which stays pending and drains on a
            /// later call or at <see cref="Flush"/> (which also handles malformed/truncated cases).
            /// </summary>
            public MEAI.ChatResponseUpdate DrainCompleted()
            {
                if (_pending.Count == 0) return null;

                // WHY in place instead of OrderBy().ThenBy(): this runs once per streamed SSE line while
                // any call is pending, and the LINQ pipeline allocated its iterators, key arrays and
                // comparers every time to reorder two or three entries. The comparison is a total order
                // (Sequence is unique), so the sorted result is identical to the stable LINQ one.
                _pending.Sort(comparison: ByProviderOrder);

                List<PendingToolCall> ready = null;
                foreach (PendingToolCall pending in _pending)
                {
                    if (!IsReadyToDrain(pending: pending))
                        break; // an unready entry blocks everything after it (index-order contract)

                    (ready ??= new List<PendingToolCall>()).Add(item: pending);
                }

                if (ready == null) return null;

                MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: "");
                update.Contents = new List<MEAI.AIContent>();
                foreach (PendingToolCall pending in ready)
                {
                    Dictionary<string, object> args =
                        ParseArguments(argsStr: MaterialiseArguments(pending: pending), name: pending.Name,
                            pending: pending);
                    update.Contents.Add(item: new MEAI.FunctionCallContent(
                        callId: pending.Id ?? $"sse_{pending.Name}_{Guid.NewGuid():N}",
                        name: pending.Name, arguments: args));

                    _pending.Remove(item: pending);
                    if (!string.IsNullOrEmpty(value: pending.Id))
                    {
                        _pendingById.Remove(key: pending.Id);
                        _drainedIds.Add(item: pending.Id);
                    }

                    if (pending.Index.HasValue)
                    {
                        _pendingByIndex.Remove(key: pending.Index.Value);
                        _drainedIndexes.Add(item: pending.Index.Value);
                    }
                }

                string wireId = LatchedOrSyntheticId();
                update.ResponseId = wireId;
                update.MessageId = MessageId;
                return update;
            }

            private static bool IsReadyToDrain(PendingToolCall pending)
            {
                if (string.IsNullOrEmpty(value: pending.Name) || pending.ForceParseError) return false;

                return pending.HasCompleteArgumentsJson;
            }

            /// <summary>
            /// True when <paramref name="s"/> is exactly one complete JSON object (balanced braces
            /// outside strings, string/escape aware, only whitespace after the close). OpenAI tool
            /// arguments are always a single object, so "balanced and closed" means "no more
            /// fragments are coming" for a sane provider.
            /// </summary>
            internal static bool IsCompleteJsonObject(string s)
            {
                int i = 0;
                while (i < s.Length && char.IsWhiteSpace(c: s[index: i])) i++;

                if (i >= s.Length || s[index: i] != '{') return false;

                int depth = 0;
                bool inString = false;
                for (; i < s.Length; i++)
                {
                    char c = s[index: i];
                    if (inString)
                    {
                        if (c == '\\')
                            i++; // skip the escaped char (covers \" and \\)
                        else if (c == '"') inString = false;
                    }
                    else if (c == '"')
                    {
                        inString = true;
                    }
                    else if (c == '{')
                    {
                        depth++;
                    }
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            for (i++; i < s.Length; i++)
                                if (!char.IsWhiteSpace(c: s[index: i]))
                                    return false; // trailing junk: not exactly one object

                            return true;
                        }
                    }
                }

                return false;
            }

            public MEAI.ChatResponseUpdate Flush()
            {
                if (_pending.Count == 0) return null;

                MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: "");
                update.Contents = new List<MEAI.AIContent>();

                // WHY: Emit in ascending tool-call index order so the FunctionCallContent order is
                // deterministic and matches the provider's tool_calls index order (same comparison as
                // DrainCompleted, so the two can never disagree about "provider order").
                _pending.Sort(comparison: ByProviderOrder);
                foreach (PendingToolCall pending in _pending)
                {
                    if (string.IsNullOrEmpty(value: pending.Name))
                    {
                        if (!string.IsNullOrEmpty(value: pending.Id) || pending.ArgumentsLength > 0)
                            _log.Warn(
                                message:
                                $"MeaiOpenAiChatClient: dropped streamed tool call at {pending.IdentityLabel} - missing function name " +
                                $"(id='{pending.Id ?? ""}', args length={pending.ArgumentsLength}).",
                                tag: LogTag.Llm);

                        continue;
                    }

                    Dictionary<string, object> args =
                        ParseArguments(argsStr: MaterialiseArguments(pending: pending), name: pending.Name,
                            pending: pending);
                    update.Contents.Add(item: new MEAI.FunctionCallContent(
                        callId: pending.Id ?? $"sse_{pending.Name}_{Guid.NewGuid():N}",
                        name: pending.Name, arguments: args));
                }

                _pending.Clear();
                _pendingById.Clear();
                _pendingByIndex.Clear();
                if (update.Contents.Count == 0) return null;

                string wireId = LatchedOrSyntheticId();
                update.ResponseId = wireId;
                update.MessageId = MessageId;
                return update;
            }

            /// <summary>
            /// Parses accumulated argument JSON. A non-empty but malformed/truncated string is NOT silently
            /// dropped: it is surfaced under <see cref="RawArgumentsKey"/>/<see cref="ParseErrorKey"/> markers
            /// and a warning is logged, so callers can detect and recover from a broken stream.
            /// </summary>
            private Dictionary<string, object> ParseArguments(string argsStr, string name, PendingToolCall pending)
            {
                if (pending.ForceParseError)
                {
                    _log.Warn(
                        message:
                        $"MeaiOpenAiChatClient: streamed tool call '{name}' ({pending.IdentityLabel}) was marked ambiguous - " +
                        "surfacing raw arguments instead of invoking with possibly merged args.",
                        tag: LogTag.Llm);
                    return BuildParseErrorArguments(argsStr: argsStr);
                }

                if (string.IsNullOrEmpty(value: argsStr)) return new Dictionary<string, object>();

                try
                {
                    Dictionary<string, object> parsed = JsonConvert.DeserializeObject<Dictionary<string, object>>(
                        value: argsStr, settings: ToolExecutionPolicy.RawArgumentJsonSettings(name: name));
                    if (parsed != null) return parsed;
                }
                catch (JsonException ex)
                {
                    _log.Warn(
                        message:
                        $"MeaiOpenAiChatClient: streamed tool call '{name}' ({pending.IdentityLabel}) had malformed/truncated " +
                        $"arguments JSON - surfacing raw string instead of empty args: {ex.Message}",
                        tag: LogTag.Llm);
                }

                return BuildParseErrorArguments(argsStr: argsStr);
            }

            private static Dictionary<string, object> BuildParseErrorArguments(string argsStr)
            {
                return new Dictionary<string, object>
                {
                    { RawArgumentsKey, argsStr },
                    { ParseErrorKey, true }
                };
            }

            /// <summary>Mutable accumulation state for one in-progress streamed tool call.</summary>
            private sealed class PendingToolCall
            {
                public int? Index;
                public string Id;
                public string Name;
                public int Sequence;
                public bool ForceParseError;

                private readonly StringBuilder _arguments = new();

                // Incremental mirror of IsCompleteJsonObject over _arguments: every appended character is
                // examined EXACTLY ONCE, and "are the arguments a complete JSON object?" becomes a field
                // read. WHY: the answer is asked on every streamed SSE line (DrainCompleted, and
                // FindSoleOpenPendingCall/MarkAmbiguousMissingIndex on id-less fragments). Asking it by
                // re-materialising the buffer and re-scanning it from the start made a long tool call
                // quadratic in its own argument length — on WebGL's single thread, with the model still
                // generating. The scanner is a state machine, so a fragment boundary in the middle of a
                // string or right after a backslash carries over exactly as the batch scan would resume.
                private enum ScanState
                {
                    /// <summary>Leading whitespace before the opening brace.</summary>
                    BeforeObject,

                    /// <summary>Inside the object; <see cref="_depth"/> braces still open.</summary>
                    InsideObject,

                    /// <summary>The outermost brace closed; only whitespace may follow.</summary>
                    Closed,

                    /// <summary>Not one complete object and never can be (bad prefix or trailing junk).</summary>
                    Invalid
                }

                private ScanState _state = ScanState.BeforeObject;
                private int _scanned;
                private int _depth;
                private bool _inString;
                private bool _skipEscaped;

                public string IdentityLabel => Index.HasValue ? $"index {Index.Value}" : $"sequence {Sequence}";

                /// <summary>Characters accumulated so far (no materialisation).</summary>
                public int ArgumentsLength => _arguments.Length;

                /// <summary>
                /// True when the accumulated arguments are EXACTLY one complete JSON object — the same
                /// predicate as <c>Arguments.Length &gt; 0 &amp;&amp; IsCompleteJsonObject(Arguments)</c>,
                /// answered from the incremental scan instead of a fresh pass.
                /// </summary>
                public bool HasCompleteArgumentsJson => _state == ScanState.Closed;

                public void AppendArguments(string fragment)
                {
                    if (string.IsNullOrEmpty(value: fragment)) return;

                    _arguments.Append(value: fragment);
                    ScanAppended();
                }

                /// <summary>Materialises the buffer. Called once per call at drain/flush, never per line.</summary>
                public string ArgumentsText()
                {
                    return _arguments.ToString();
                }

                private void ScanAppended()
                {
                    for (; _scanned < _arguments.Length; _scanned++)
                    {
                        if (_state == ScanState.Invalid)
                        {
                            // Nothing later can repair a bad prefix or trailing junk; stop looking.
                            _scanned = _arguments.Length;
                            return;
                        }

                        char symbol = _arguments[index: _scanned];
                        switch (_state)
                        {
                            case ScanState.BeforeObject:
                                if (char.IsWhiteSpace(c: symbol)) continue;

                                if (symbol != '{')
                                {
                                    _state = ScanState.Invalid;
                                    continue;
                                }

                                _state = ScanState.InsideObject;
                                _depth = 1;
                                continue;

                            case ScanState.InsideObject:
                                if (_skipEscaped)
                                {
                                    // The char after a backslash inside a string is consumed verbatim
                                    // (covers \" and \\), exactly as the batch scan's extra i++ does.
                                    _skipEscaped = false;
                                    continue;
                                }

                                if (_inString)
                                {
                                    if (symbol == '\\')
                                        _skipEscaped = true;
                                    else if (symbol == '"') _inString = false;

                                    continue;
                                }

                                if (symbol == '"')
                                {
                                    _inString = true;
                                }
                                else if (symbol == '{')
                                {
                                    _depth++;
                                }
                                else if (symbol == '}')
                                {
                                    _depth--;
                                    if (_depth == 0) _state = ScanState.Closed;
                                }

                                continue;

                            case ScanState.Closed:
                                if (!char.IsWhiteSpace(c: symbol))
                                    // Trailing junk: not exactly one object, and more text cannot fix it.
                                    _state = ScanState.Invalid;

                                continue;
                        }
                    }
                }
            }
        }

        /// <summary>Test hook: exposes the wire-payload message serialization.</summary>
        internal static List<Dictionary<string, object>> BuildMessagesPayloadForTests(List<MEAI.ChatMessage> msgs)
        {
            return BuildMessagesPayloadStatic(msgs: msgs);
        }

        private List<Dictionary<string, object>> BuildMessagesPayload(List<MEAI.ChatMessage> msgs)
        {
            List<Dictionary<string, object>> payload = BuildMessagesPayloadStatic(msgs: msgs);
            if (_settings.ReplayToolReasoning ?? EchoesReasoningContent(apiBaseUrl: _settings.ApiBaseUrl))
                EchoReasoningContent(msgs: msgs, payload: payload);

            return payload;
        }

        /// <summary>
        /// Whether the endpoint wants an assistant message's reasoning back as <c>reasoning_content</c> inside the
        /// current tool loop: DeepSeek (thinking with tool calls is refused without it) and Moonshot's Kimi API. Other
        /// wires carry reasoning their own way (Responses items, Anthropic signed blocks) or not at all, and a
        /// self-hosted server's handling of the field is unverified, so it stays off there.
        /// </summary>
        internal static bool EchoesReasoningContent(string apiBaseUrl)
        {
            if (!Uri.TryCreate(uriString: apiBaseUrl, uriKind: UriKind.Absolute, result: out Uri endpoint)) return false;

            string host = endpoint.Host.ToLowerInvariant();
            return host == "api.deepseek.com" || host == "api.moonshot.ai" || host == "api.moonshot.cn";
        }

        /// <summary>
        /// Adds each assistant message's reasoning as <c>reasoning_content</c>, only for the messages after the last
        /// user message (the current turn's tool loop). Reasoning never goes back in a later turn: the stored history
        /// holds none, and a message before the last user message is never given it here.
        /// </summary>
        internal static void EchoReasoningContent(List<MEAI.ChatMessage> msgs, List<Dictionary<string, object>> payload)
        {
            int lastUser = FindCurrentTurnBoundary(messages: msgs);
            Queue<(MEAI.ChatMessage Message, bool InTurn)> assistants = new();
            for (int i = 0; i < msgs.Count; i++)
                if (msgs[index: i].Role == MEAI.ChatRole.Assistant)
                    assistants.Enqueue(item: (msgs[index: i], i > lastUser));

            foreach (Dictionary<string, object> message in payload)
            {
                if (message[key: "role"]?.ToString() != "assistant" || assistants.Count == 0) continue;

                (MEAI.ChatMessage assistant, bool inTurn) = assistants.Dequeue();
                if (!inTurn) continue;

                string reasoning = string.Concat(values: assistant.Contents.OfType<MEAI.TextReasoningContent>()
                    .Select(part => part.Text));
                if (!string.IsNullOrEmpty(value: reasoning)) message[key: "reasoning_content"] = reasoning;
            }
        }

        private static int FindCurrentTurnBoundary(IReadOnlyList<MEAI.ChatMessage> messages)
        {
            int lastUser = -1;
            int lastVolatile = -1;
            for (int i = 0; i < messages.Count; i++)
            {
                MEAI.ChatMessage message = messages[index: i];
                if (message.AdditionalProperties?.TryGetValue(key: LlmCompletionRequest.VolatilePromptKey,
                        value: out object marked) == true && marked is true)
                    lastVolatile = i;
                if (message.Role == MEAI.ChatRole.User &&
                    !message.Contents.Any(part => part is MEAI.FunctionResultContent) &&
                    !ToolCallHistoryTrimmer.IsCameraFeedback(message: message) &&
                    !ToolCallHistoryTrimmer.IsToolImageFeedback(message: message))
                    lastUser = i;
            }

            return lastVolatile >= 0 ? lastVolatile : lastUser;
        }

        private static List<Dictionary<string, object>> BuildMessagesPayloadStatic(List<MEAI.ChatMessage> msgs)
        {
            List<Dictionary<string, object>> messages = new();

            // WHY: tool_call_id symmetry for calls that arrived WITHOUT a provider id: the assistant echo
            // derives a deterministic synthetic id, and the matching tool-role reply must use the
            // SAME id or the model sees an unanswered call (and a dangling reply). Ids are queued in
            // emission order; the next tool result with an empty CallId consumes the next queued id
            // (results always follow their assistant tool_calls message in protocol order).
            Queue<string> pendingSyntheticToolCallIds = new();
            int assistantToolCallMessageIndex = 0;

            foreach (MEAI.ChatMessage msg in msgs)
            {
                // ChatMessage.Text IS the join of the message's TextContent parts and never returns
                // null, so re-reading those parts here could only reproduce it (a TextContent's own
                // Text is never null either - MEAI coerces null to empty). The one case Text cannot
                // cover is a message with NO TextContent at all (tool calls, images): the wire still
                // needs something there, so those parts are stringified.
                string content = msg.Text;
                if (content.Length == 0 && msg.Contents.Count > 0 &&
                    !msg.Contents.Any(part => part is MEAI.TextContent))
                    // WHY: Reasoning is diagnostic-only; echoing a reasoning-only message as content leaks it into the next prompt.
                    content = string.Join(separator: "\n",
                        values: msg.Contents.Where(c => c is not MEAI.TextReasoningContent).Select(c => c.ToString()));

                Dictionary<string, object> msgDict = new()
                {
                    { "role", msg.Role.ToString().ToLowerInvariant() }
                };

                if (msg.Role == MEAI.ChatRole.Tool && msg.Contents != null)
                {
                    // WHY: One MEAI Tool message can carry SEVERAL FunctionResultContent items (the tool
                    // loop appends the whole turn's results as a single message). The OpenAI wire
                    // protocol requires ONE tool-role message PER tool_call_id — serializing only the
                    // first result left the model with N tool_calls but a single answer, and models
                    // then legitimately re-issued the "unanswered" calls every round-trip (observed
                    // live: a 5-spawn turn ballooned to 15 executed spawns).
                    List<MEAI.FunctionResultContent> functionResults =
                        msg.Contents.OfType<MEAI.FunctionResultContent>().ToList();
                    if (functionResults.Count > 0)
                    {
                        foreach (MEAI.FunctionResultContent functionResult in functionResults)
                        {
                            Dictionary<string, object> resultDict = new()
                            {
                                { "role", "tool" }
                            };
                            string toolCallId = functionResult.CallId;
                            if (string.IsNullOrEmpty(value: toolCallId) && pendingSyntheticToolCallIds.Count > 0)
                                // WHY: Pair with the synthetic id the assistant echo emitted for the
                                // id-less call this result answers (see queue comment above).
                                toolCallId = pendingSyntheticToolCallIds.Dequeue();

                            if (!string.IsNullOrEmpty(value: toolCallId)) resultDict[key: "tool_call_id"] = toolCallId;

                            resultDict[key: "content"] = FunctionResultWireText(result: functionResult.Result);
                            messages.Add(item: resultDict);
                        }

                        continue;
                    }

                    msgDict[key: "content"] = content;
                }
                else if (msg.Role == MEAI.ChatRole.Assistant && msg.Contents != null)
                {
                    List<MEAI.FunctionCallContent> funcCalls = msg.Contents.OfType<MEAI.FunctionCallContent>().ToList();
                    if (funcCalls.Count > 0)
                    {
                        List<Dictionary<string, object>> toolCallsList = new();
                        for (int callIndex = 0; callIndex < funcCalls.Count; callIndex++)
                        {
                            MEAI.FunctionCallContent call = funcCalls[index: callIndex];

                            // WHY: Never invent a RANDOM id: a Guid here could not be reproduced on the
                            // matching tool-role reply, leaving the model with an unanswered call it
                            // then re-issues. Derive a deterministic synthetic id instead and queue
                            // it so the paired tool result (also id-less) reuses the exact same id.
                            string callId = call.CallId;
                            if (string.IsNullOrEmpty(value: callId))
                            {
                                callId = $"synth_{assistantToolCallMessageIndex}_{callIndex}";
                                pendingSyntheticToolCallIds.Enqueue(item: callId);
                            }

                            toolCallsList.Add(item: new Dictionary<string, object>
                            {
                                { "id", callId },
                                { "type", "function" },
                                {
                                    "function", new Dictionary<string, object>
                                    {
                                        { "name", call.Name },
                                        { "arguments", SerializeToolCallArguments(arguments: call.Arguments) }
                                    }
                                }
                            });
                        }

                        assistantToolCallMessageIndex++;
                        msgDict[key: "tool_calls"] = toolCallsList;
                        MEAI.TextContent textContent = msg.Contents.OfType<MEAI.TextContent>().FirstOrDefault();
                        msgDict[key: "content"] = textContent?.Text ?? "";
                    }
                    else
                    {
                        msgDict[key: "content"] = content;
                    }
                }
                else
                {
                    // WHY: an image-only user message has no TextContent, so `content` is the stringified
                    // fallback ("Microsoft.Extensions.AI.DataContent"); that type name must not reach the
                    // model as a text part next to the image. Image parts are built from the real text.
                    object wireContent = BuildOpenAiMessageContent(text: msg.Text, contents: msg.Contents);
                    msgDict[key: "content"] = wireContent is string ? content : wireContent;
                }

                messages.Add(item: msgDict);
            }

            return messages;
        }

        /// <summary>
        /// Serializes a tool call's arguments for the assistant <c>tool_calls</c> echo. Parse-error
        /// calls (arguments carrying <see cref="ToolCallArgumentMarkers.RawArgumentsKey"/>) echo the
        /// model's ORIGINAL raw argument string instead of the internal marker dictionary - the
        /// markers are a CoreAI-private contract and leaking
        /// <c>{"__raw_arguments":...,"__parse_error":true}</c> onto the wire would show the model a
        /// call shape it never produced.
        /// </summary>
        private static string SerializeToolCallArguments(IDictionary<string, object?> arguments)
        {
            if (arguments != null &&
                arguments.TryGetValue(key: ToolCallArgumentMarkers.RawArgumentsKey, value: out object? rawArguments))
                return rawArguments switch
                {
                    string s => s,
                    System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String =>
                        je.GetString() ?? "",
                    null => "",
                    _ => rawArguments.ToString() ?? ""
                };

            return JsonConvert.SerializeObject(value: arguments ?? new Dictionary<string, object?>());
        }

        /// <summary>
        /// Builds the OpenAI <c>content</c> value for a message. When the message carries image content
        /// (<see cref="MEAI.DataContent"/> or <see cref="MEAI.UriContent"/> with an <c>image/*</c> media
        /// type), the value is a multimodal parts array (<c>{type:"text"}</c> + one or more
        /// <c>{type:"image_url"}</c>) so vision-capable models receive the image; otherwise it is the plain
        /// text string (unchanged behavior for text-only messages). Public for test verification.
        /// </summary>
        public static object BuildOpenAiMessageContent(string text, IList<MEAI.AIContent> contents)
        {
            List<string> imageUrls = null;
            if (contents != null)
                foreach (MEAI.AIContent c in contents)
                {
                    string url = TryGetImageUrl(content: c);
                    if (!string.IsNullOrEmpty(value: url)) (imageUrls ??= new List<string>()).Add(item: url);
                }

            if (imageUrls == null) return text ?? "";

            List<object> parts = new();
            if (!string.IsNullOrEmpty(value: text))
                parts.Add(item: new Dictionary<string, object> { { "type", "text" }, { "text", text } });

            foreach (string url in imageUrls)
                parts.Add(item: new Dictionary<string, object>
                {
                    { "type", "image_url" },
                    { "image_url", new Dictionary<string, object> { { "url", url } } }
                });

            return parts;
        }

        private static string TryGetImageUrl(MEAI.AIContent content)
        {
            switch (content)
            {
                case MEAI.DataContent data when IsImageMediaType(mediaType: data.MediaType):
                    return AiUserMessageBuilder.GetOrBuildWireUrl(content: data,
                        mediaType: NormalizeImageMediaType(mediaType: data.MediaType),
                        build: DataUrlBuilder);
                case MEAI.UriContent uri when IsImageMediaType(mediaType: uri.MediaType):
                    return uri.Uri?.ToString();
                default:
                    return null;
            }
        }

        private static readonly Func<string, ReadOnlyMemory<byte>, string> DataUrlBuilder = BuildBase64DataUrl;

        /// <summary>
        /// <c>data:&lt;type&gt;;base64,&lt;payload&gt;</c> written once into a string of the exact length, encoded
        /// straight from the image memory. WHY: the image is re-sent on every request of a multi-roundtrip turn;
        /// the former <c>ToArray</c> + <c>ToBase64String</c> + concatenation made two extra full-size copies each
        /// time. An image part CoreAI built for the turn caches this string (see
        /// <see cref="AiUserMessageBuilder.GetOrBuildWireUrl"/>), so each image is encoded once per turn.
        /// </summary>
        internal static string BuildBase64DataUrl(string mediaType, ReadOnlyMemory<byte> data)
        {
            int prefixLength = 5 + mediaType.Length + 8;
            int base64Length = checked((data.Length + 2) / 3 * 4);
            return string.Create(length: prefixLength + base64Length, state: (mediaType, data), static (span, state) =>
            {
                "data:".AsSpan().CopyTo(destination: span);
                state.mediaType.AsSpan().CopyTo(destination: span.Slice(start: 5));
                ";base64,".AsSpan().CopyTo(destination: span.Slice(start: 5 + state.mediaType.Length));
                Convert.TryToBase64Chars(bytes: state.data.Span, chars: span.Slice(start: 13 + state.mediaType.Length),
                    charsWritten: out _);
            });
        }

        private static bool IsImageMediaType(string mediaType)
        {
            return !string.IsNullOrEmpty(value: mediaType) &&
                   mediaType.StartsWith(value: "image/", comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeImageMediaType(string mediaType)
        {
            return string.IsNullOrEmpty(value: mediaType) ? "image/jpeg" : mediaType;
        }

        /// <summary>
        /// Sets the effort of a Chat Completions request to none in whichever field carries it: the OpenAI
        /// <c>reasoning_effort</c> or the OpenRouter <c>reasoning</c> object. Returns false when no effort other
        /// than none was sent.
        /// </summary>
        private static bool TurnToolReasoningOff(Dictionary<string, object> request)
        {
            if (request.TryGetValue(key: "reasoning_effort", value: out object effortValue))
            {
                if (effortValue is string effort && effort == "none") return false;

                request[key: "reasoning_effort"] = "none";
                return true;
            }

            if (!request.TryGetValue(key: "reasoning", value: out object routerValue) || routerValue == null ||
                JToken.FromObject(o: routerValue) is not JObject router)
                return false;

            string routerEffort = router[propertyName: "effort"]?.ToString();
            if (routerEffort == "none" || (routerEffort == null && router[propertyName: "max_tokens"] == null))
                return false;

            router[propertyName: "effort"] = "none";
            router.Remove(propertyName: "max_tokens");
            request[key: "reasoning"] = router;
            return true;
        }

        /// <summary>
        /// True when a request's <c>tools</c> value holds at least one entry. WHY not <c>JArray.FromObject</c>: a raw
        /// provider body may carry a scalar there, and converting it throws before the server's answer is read.
        /// </summary>
        private static bool HasToolEntries(object value)
        {
            return value switch
            {
                JArray array => array.Count > 0,
                System.Collections.ICollection collection => collection.Count > 0,
                _ => false
            };
        }

        private bool AppliesLearnedToolReasoningOff()
        {
            return TryReadCapability(name: LearnedToolReasoningOff, value: out string learned) &&
                   (learned != LearnedToolReasoningResponses || _settings.ApiSurface != LlmApiSurface.Auto);
        }

        /// <summary>Maps the native MEAI tool policy to the shared chat/completions wire contract.</summary>
        private void ApplyToolCallingOptions(Dictionary<string, object> request, MEAI.ChatOptions options, bool isGpt62)
        {
            bool responsesOnly = _settings.ApiSurface == LlmApiSurface.ChatCompletions && !isGpt62 &&
                LlmReasoningDialectResolver.RequiresResponsesForTools(apiBaseUrl: _settings.ApiBaseUrl,
                model: _settings.Model);
            if (responsesOnly && request.TryGetValue(key: "reasoning_effort", value: out object effort) &&
                effort is string mode && (mode == "none" || mode == "minimal"))
                request[key: "reasoning_effort"] = "low";

            if (!SupportsNativeToolsOn(surface: LlmApiSurface.ChatCompletions) || responsesOnly)
            {
                request.Remove(key: "tools");
                request.Remove(key: "tool_choice");
                request.Remove(key: "parallel_tool_calls");
                return;
            }

            bool declaresTools = request.TryGetValue(key: "tools", value: out object tools) &&
                                 HasToolEntries(value: tools);
            if (declaresTools && _settings.ApiSurface == LlmApiSurface.ChatCompletions &&
                LlmReasoningDialectResolver.RequiresToolReasoningOff(apiBaseUrl: _settings.ApiBaseUrl,
                    model: _settings.Model))
                request[key: "reasoning_effort"] = "none";
            else if (declaresTools && AppliesLearnedToolReasoningOff())
                TurnToolReasoningOff(request: request);

            // WHY: Explicit per-request policy wins over provider defaults, including raw ExtraBodyJson.
            // The restriction must survive even when there are no tool definitions in this request.
            switch (options?.ToolMode)
            {
                case MEAI.NoneChatToolMode:
                    request[key: "tool_choice"] = "none";
                    break;
                case MEAI.AutoChatToolMode:
                    request[key: "tool_choice"] = "auto";
                    break;
                case MEAI.RequiredChatToolMode required:
                    request[key: "tool_choice"] = string.IsNullOrEmpty(value: required.RequiredFunctionName)
                        ? "required"
                        : new Dictionary<string, object>
                        {
                            [key: "type"] = "function",
                            [key: "function"] = new Dictionary<string, object>
                                { [key: "name"] = required.RequiredFunctionName }
                        };
                    break;
            }

            if (options?.AllowMultipleToolCalls is bool allowMultiple)
                request[key: "parallel_tool_calls"] = allowMultiple;
        }

        /// <summary>
        /// Maps declared tools onto the OpenAI wire shape. The schema itself is never authored here —
        /// it is <c>AIFunction.JsonSchema</c>, produced by <c>AIFunctionFactory</c>. The
        /// <c>JsonConvert.DeserializeObject</c> hop is only a bridge: the schema is a
        /// <c>System.Text.Json</c> element while this whole request envelope is Newtonsoft, and moving
        /// the envelope off Newtonsoft is a separate change with its own WebGL risk.
        /// </summary>
        private static List<Dictionary<string, object>> BuildToolsPayload(MEAI.ChatOptions? options)
        {
            List<Dictionary<string, object>> toolsList = new();
            if (options?.Tools != null)
                foreach (MEAI.AITool tool in options.Tools)
                    // WHY: A replayed schema is declaration-only; it serializes to the same wire shape
                    // but carries no invocable binding.
                    if (tool is MEAI.AIFunctionDeclaration af)
                        toolsList.Add(item: new Dictionary<string, object>
                        {
                            { "type", "function" },
                            {
                                "function", new Dictionary<string, object>
                                {
                                    { "name", af.Name },
                                    { "description", af.Description },
                                    { "parameters", JsonConvert.DeserializeObject(value: af.JsonSchema.ToString()) }
                                }
                            }
                        });

            return toolsList;
        }

        private void ApplyBaseRequestOptions(Dictionary<string, object> request, MEAI.ChatOptions options)
        {
            float? temperature = options?.Temperature ?? _settings.TemperatureOverride;
            if (temperature.HasValue) request[key: "temperature"] = temperature.Value;

            int? maxTokens = ResolveRequestTokenCap(options: options);
            if (maxTokens > 0) request[key: "max_tokens"] = maxTokens.Value;
        }

        private void ApplyLearnedCapabilities(Dictionary<string, object> request)
        {
            if (Compatibility is OpenAiRequestCompatibility compatibility)
            {
                ApplyCapabilities(request: request, adjustments: compatibility.Snapshot());
                return;
            }

            lock (CapabilityGate)
            {
                if (SessionCapabilities.TryGetValue(key: CapabilityId, value: out Dictionary<string, string> adjustments))
                    ApplyCapabilities(request: request, adjustments: adjustments);
            }
        }

        private void ApplyCapabilities(Dictionary<string, object> request, Dictionary<string, string> adjustments)
        {
            foreach (KeyValuePair<string, string> adjustment in adjustments)
            {
                if (RequiresExactReasoningControl(request: request, parameter: adjustment.Key)) continue;
                // WHY: some tool contracts require explicit none even when a tool-free request rejected the field.
                if (adjustment.Key == "reasoning_effort" &&
                    LlmReasoningDialectResolver.RequiresToolReasoningOff(apiBaseUrl: _settings.ApiBaseUrl,
                        model: _settings.Model) &&
                    request.TryGetValue(key: "tools", value: out object tools) &&
                    JArray.FromObject(o: tools).Count > 0) continue;
                ApplyCapability(request: request, parameter: adjustment.Key, replacement: adjustment.Value);
            }
        }

        private static void ApplyCapability(Dictionary<string, object> request, string parameter, string replacement)
        {
            if (!request.TryGetValue(key: parameter, value: out object value)) return;
            request.Remove(key: parameter);
            if (replacement == "none") request[key: parameter] = "none";
            else if (!string.IsNullOrEmpty(value: replacement)) request[key: replacement] = value;
        }

        private static bool RequiresExactReasoningControl(Dictionary<string, object> request, string parameter)
        {
            if (!request.TryGetValue(key: parameter, value: out object value) || value == null) return false;
            if (parameter == "reasoning_effort")
                return new[] { "none", "minimal", "xhigh", "max" }.Contains(value: value?.ToString());
            if (parameter == "enable_thinking") return value is bool enabled && !enabled;
            if (parameter == "thinking")
                return JToken.FromObject(o: value) is JObject thinking &&
                       (thinking[propertyName: "type"]?.Value<string>() == "disabled" ||
                        thinking[propertyName: "type"]?.Value<string>() == "adaptive");
            if (parameter == "reasoning" || parameter == "output_config")
                return JToken.FromObject(o: value) is JObject config &&
                       new[] { "none", "minimal", "xhigh", "max" }.Contains(value: config[propertyName: "effort"]
                           ?.Value<string>());
            if (parameter == "chat_template_kwargs")
                return JToken.FromObject(o: value) is JObject template &&
                       template[propertyName: "enable_thinking"]?.Type == JTokenType.Boolean &&
                       template[propertyName: "enable_thinking"].Value<bool>() == false;
            return false;
        }

        private static void ApplyProviderRetryAdjustments(Dictionary<string, object> request)
        {
            LlmTransientRetryScope scope = LlmTransientRetryScope.Current;
            if (scope?.IsProviderAttempt != true) return;
            foreach (KeyValuePair<string, object> adjustment in scope.Session.BodyAdjustments)
            {
                if (RequiresExactReasoningControl(request: request, parameter: adjustment.Key)) continue;
                if (adjustment.Value == null) request.Remove(key: adjustment.Key);
                else request[key: adjustment.Key] = adjustment.Value;
            }
        }

        private bool TryRepairRejectedParameters(int status, string body, Dictionary<string, object> request,
            ref bool used)
        {
            LlmTransientRetryScope scope = LlmTransientRetryScope.Current;
            if (scope != null && (!scope.IsProviderAttempt || scope.Session.ParameterRepairUsed)) return false;
            if (scope != null && scope.Session.AttemptIndex >= scope.Session.MaxAttempts - 1) return false;
            if (used || status != 400) return false;
            Dictionary<string, object> before =
                scope != null ? new Dictionary<string, object>(dictionary: request) : null;
            if (!TryDisableRejectedReasoning(status: status, body: body, request: request, used: ref used))
                return false;
            if (scope != null)
            {
                scope.Session.ParameterRepairUsed = true;
                scope.Session.ParameterRepairAttempts++;
                foreach (KeyValuePair<string, object> entry in before)
                    if (!request.TryGetValue(key: entry.Key, value: out object value))
                        scope.Session.BodyAdjustments[key: entry.Key] = null;
                    else if (!Equals(objA: entry.Value, objB: value))
                        scope.Session.BodyAdjustments[key: entry.Key] = value;
                foreach (KeyValuePair<string, object> entry in request)
                    if (!before.ContainsKey(key: entry.Key))
                        scope.Session.BodyAdjustments[key: entry.Key] = entry.Value;
            }

            return true;
        }

        private bool TryDisableRejectedReasoning(int status, string body, Dictionary<string, object> request,
            ref bool used)
        {
            if (used || status != 400 || string.IsNullOrEmpty(value: body)) return false;
            string parameter = "";
            string message = "";
            string errorCode = "";
            try
            {
                JObject error = JObject.Parse(json: body)[propertyName: "error"] as JObject;
                parameter = error?["param"]?.Type == JTokenType.String
                    ? error[propertyName: "param"].Value<string>()
                    : "";
                message = error?["message"]?.Type == JTokenType.String
                    ? error[propertyName: "message"].Value<string>()
                    : "";
                errorCode = error?["code"]?.Type == JTokenType.String
                    ? error[propertyName: "code"].Value<string>()
                    : "";
            }
            catch (JsonException)
            {
                return false;
            }

            string lower = message.ToLowerInvariant();
            // WHY: a router (OpenRouter) carries the effort in its own reasoning object and forwards OpenAI's refusal
            // of tools with an effort; the request has no reasoning_effort to repair, but the fix is the same: none.
            if (!request.ContainsKey(key: "reasoning_effort") && request.ContainsKey(key: "reasoning") &&
                request.TryGetValue(key: "tools", value: out object routedTools) &&
                HasToolEntries(value: routedTools) &&
                OpenAiApiSurfaceResolver.IsResponsesRequiredRejection(status: status, body: body) &&
                TurnToolReasoningOff(request: request))
            {
                used = true;
                bool firstRouted = RememberCapability(name: LearnedToolReasoningOff, value: LearnedToolReasoningResponses);

                if (firstRouted)
                    _log.Warn(message: "MeaiOpenAiChatClient: server rejected reasoning with function tools; retrying " +
                                       "once with reasoning off. Requests with function tools send reasoning effort " +
                                       "none to this endpoint and model during this session; requests without " +
                                       "tools keep their effort.",
                        tag: LogTag.Llm);
                return true;
            }

            string[] optional =
            {
                "reasoning_effort", "temperature", "max_tokens", "max_completion_tokens", "parallel_tool_calls",
                "stream_options", "top_p", "stop", "frequency_penalty", "presence_penalty", "seed", "logprobs",
                "top_logprobs",
                "enable_thinking", "chat_template_kwargs", "thinking_budget", "reasoning_budget_tokens", "thinking",
                "reasoning", "response_format", "verbosity", "max_output_tokens", "include"
            };
            if (string.IsNullOrEmpty(value: parameter))
                parameter = optional.FirstOrDefault(field =>
                    request.ContainsKey(key: field) && lower.Contains(value: field)) ?? "";
            if (!request.ContainsKey(key: parameter) || new[]
                        { "model", "messages", "input", "tools", "tool_choice", "stream", "functions", "function_call" }
                    .Contains(value: parameter)) return false;
            bool unsupported = new[]
                    { "unsupported", "not supported", "unknown", "unrecognized", "not allowed", "not permitted" }
                .Any(predicate: lower.Contains);
            bool hasTools = request.TryGetValue(key: "tools", value: out object tools) &&
                            HasToolEntries(value: tools);
            bool effortNotNone = parameter == "reasoning_effort" &&
                                 !string.Equals(a: request[key: parameter]?.ToString(), b: "none",
                                     comparisonType: StringComparison.OrdinalIgnoreCase);
            // WHY: "use /v1/responses or set reasoning_effort to 'none'" refuses the combination of tools and an
            // effort, not the parameter. Learning "reasoning_effort unsupported" from it removed thinking from every
            // later request of the endpoint, including Auto requests that would have switched to Responses.
            bool responsesRequired = effortNotNone && hasTools &&
                                     OpenAiApiSurfaceResolver.IsResponsesRequiredRejection(status: status, body: body);
            bool reasoningToolConflict = responsesRequired ||
                                         (parameter == "reasoning_effort" && unsupported &&
                                          (lower.Contains(value: "not supported with tools") ||
                                           lower.Contains(value: "unsupported with tools") ||
                                           lower.Contains(value: "not allowed with tools") ||
                                           lower.Contains(value: "not permitted with tools")) &&
                                          hasTools &&
                                          LlmReasoningDialectResolver.IsOpenAiReasoningModel(
                                              apiBaseUrl: _settings.ApiBaseUrl,
                                              model: _settings.Model) &&
                                          effortNotNone);
            // WHY: A rejected value or tool combination says nothing about support for the parameter on later turns.
            bool valueRejection = lower.Contains(value: "value") || lower.Contains(value: "range") ||
                                  lower.Contains(value: "must be") ||
                                  lower.Contains(value: "only") || lower.Contains(value: "invalid") ||
                                  errorCode.IndexOf(value: "value",
                                      comparisonType: StringComparison.OrdinalIgnoreCase) >= 0;
            bool parameterRejection = lower.Contains(value: "parameter") || lower.Contains(value: "argument") ||
                                      lower.Contains(value: "field") ||
                                      lower.TrimEnd(trimChar: '.').Equals(value: "unsupported " + parameter,
                                          comparisonType: StringComparison.Ordinal) ||
                                      lower.TrimEnd(trimChar: '.').Equals(value: parameter + " is not supported",
                                          comparisonType: StringComparison.Ordinal);
            bool unsupportedParameter = !valueRejection && !lower.Contains(value: "with tools") &&
                                        (string.Equals(a: errorCode, b: "unsupported_parameter",
                                             comparisonType: StringComparison.OrdinalIgnoreCase) ||
                                         (unsupported && parameterRejection));
            if (!reasoningToolConflict && !unsupportedParameter) return false;
            if (!reasoningToolConflict && RequiresExactReasoningControl(request: request, parameter: parameter))
                return false;
            string replacement = null;
            if (parameter == "max_tokens" && lower.Contains(value: "max_completion_tokens"))
                replacement = "max_completion_tokens";
            else if (parameter == "max_completion_tokens" && lower.Contains(value: "max_tokens"))
                replacement = "max_tokens";
            else if (reasoningToolConflict) replacement = "none";
            used = true;
            // WHY: the tool conflict has its own key so tool-free requests keep their effort.
            string key = reasoningToolConflict ? LearnedToolReasoningOff : parameter;
            string remembered = reasoningToolConflict && responsesRequired ? LearnedToolReasoningResponses : replacement;
            bool first = RememberCapability(name: key, value: remembered);

            ApplyCapability(request: request, parameter: parameter, replacement: replacement);
            if (first)
                _log.Warn(message: "MeaiOpenAiChatClient: server rejected " + parameter + "; retrying once " +
                                   (replacement == "none" ? "with reasoning off." :
                                       replacement == null ? "without that parameter." : "using " + replacement + ".") +
                                   (reasoningToolConflict
                                       ? " Requests with function tools send reasoning_effort none to this endpoint " +
                                         "and model during this session; requests without tools keep their effort."
                                       : " This adjustment is remembered for this endpoint and model during this session."),
                    tag: LogTag.Llm);
            return true;
        }

        /// <summary>Session capability key: this endpoint and model refuse function tools with a reasoning effort.</summary>
        private const string LearnedToolReasoningOff = "reasoning_effort+tools";

        /// <summary>
        /// Value of <see cref="LearnedToolReasoningOff"/> when the refusal named <c>/v1/responses</c>. WHY separate: on
        /// <c>Auto</c> the same refusal switches the endpoint to Responses, so the "none with tools" fallback learned
        /// on a <c>ChatCompletions</c> setting must not silently remove thinking from Auto tool turns.
        /// </summary>
        private const string LearnedToolReasoningResponses = "responses";

        private int? ResolveRequestTokenCap(MEAI.ChatOptions options)
        {
            if (options?.MaxOutputTokens.HasValue == true) return options.MaxOutputTokens;

            if (options?.AdditionalProperties?.TryGetValue(key: "coreai.max_tokens_resolved",
                    value: out object resolved) == true &&
                resolved is true)
                return null;

            return _settings.MaxTokensOverride;
        }

        private static int? ReadWireOutputCap(Dictionary<string, object> body)
        {
            int maximum = Math.Max(val1: PositiveWireCap(body: body, key: "max_tokens"),
                val2: Math.Max(val1: PositiveWireCap(body: body, key: "max_completion_tokens"),
                    val2: PositiveWireCap(body: body, key: "max_output_tokens")));
            return maximum > 0 ? maximum : (int?)null;
        }

        private static int EstimateBudgetPrompt(Dictionary<string, object> body, string json,
            List<MEAI.ChatMessage> messages, MEAI.ChatOptions options)
        {
            int bytes = Encoding.UTF8.GetByteCount(s: json);
            // WHY: a Responses pointer can stand in for charged history that is absent from the JSON.
            return body.ContainsKey(key: "previous_response_id") || body.ContainsKey(key: "conversation")
                ? Math.Max(val1: bytes, val2: SubAgentBudgetedChatClient.Estimate(messages: messages, options: options))
                : bytes;
        }

        private static int PositiveWireCap(Dictionary<string, object> body, string key)
        {
            if (!body.TryGetValue(key: key, value: out object raw)) return 0;
            if (raw is JValue { Type: JTokenType.Integer } token) raw = token.Value;
            return raw switch
            {
                int value when value > 0 => value,
                long value when value > 0 && value <= int.MaxValue => (int)value,
                _ => 0
            };
        }

        private void ApplyProviderSpecificRequestBody(Dictionary<string, object> reqBody, MEAI.ChatOptions options)
        {
            string extraBodyJson = _settings.ExtraBodyJson;
            if (!string.IsNullOrWhiteSpace(value: extraBodyJson))
                try
                {
                    JObject extra = JObject.Parse(json: extraBodyJson);
                    foreach (JProperty property in extra.Properties())
                        if (property.Name != "model") reqBody[key: property.Name] = property.Value;
                }
                catch (Exception ex)
                {
                    _log.Warn(message: $"MeaiOpenAiChatClient: ignored invalid ExtraBodyJson: {ex.Message}",
                        tag: LogTag.Llm);
                }

            float? temperature = options?.Temperature ?? _settings.TemperatureOverride;
            if (temperature.HasValue) SetTypedBodyValue(request: reqBody, key: "temperature", value: temperature.Value);

            int? maxTokens = ResolveRequestTokenCap(options: options);
            if (maxTokens > 0)
            {
                SetTypedBodyValue(request: reqBody, key: "max_tokens", value: maxTokens.Value);
                RemoveConflictingTokenCap(request: reqBody, key: "max_completion_tokens");
            }
            else if (maxTokens.HasValue ||
                     (options?.AdditionalProperties?.TryGetValue(key: "coreai.max_tokens_resolved",
                          value: out object resolved) ==
                      true &&
                      resolved is true))
            {
                RemoveConflictingTokenCap(request: reqBody, key: "max_tokens");
                RemoveConflictingTokenCap(request: reqBody, key: "max_completion_tokens");
            }

            ApplySamplingOptions(request: reqBody, options: options);
            ApplyReasoningOptions(request: reqBody, options: options, maxTokens: maxTokens);
            ApplyOpenAiReasoningCompatibility(request: reqBody);
        }

        private static readonly string[] OpenAiForeignReasoningFields =
        {
            "enable_thinking", "chat_template_kwargs", "thinking_budget", "reasoning_budget_tokens", "thinking", "reasoning"
        };

        private static readonly string[] OpenAiReasoningSamplingFields =
        {
            "temperature", "top_p", "top_logprobs", "logprobs", "stop", "frequency_penalty", "presence_penalty"
        };

        private void ApplyOpenAiReasoningCompatibility(Dictionary<string, object> request)
        {
            string baseUrl = _settings.ApiBaseUrl;
            string model = RequestModel(body: request);
            bool reasoning = LlmReasoningDialectResolver.IsOpenAiReasoningModel(apiBaseUrl: baseUrl, model: model);
            if (reasoning || LlmReasoningDialectResolver.Resolve(apiBaseUrl: baseUrl, dialect: LlmReasoningDialect.Auto,
                    effort: LlmReasoningEffort.Default) == LlmReasoningDialect.OpenAi)
                foreach (string field in OpenAiForeignReasoningFields)
                    request.Remove(key: field);
            if (!reasoning)
            {
                if (LlmReasoningDialectResolver.IsOpenAiNonReasoningModel(apiBaseUrl: baseUrl, model: model))
                    request.Remove(key: "reasoning_effort");
                return;
            }

            // WHY: Model capabilities apply even with provider-default effort or legacy extra-body settings.
            if (request.TryGetValue(key: "max_tokens", value: out object cap))
            {
                request[key: "max_completion_tokens"] = cap;
                request.Remove(key: "max_tokens");
            }

            foreach (string field in OpenAiReasoningSamplingFields)
                request.Remove(key: field);
        }

        private void RemoveConflictingTokenCap(Dictionary<string, object> request, string key)
        {
            if (request.Remove(key: key)) WarnTypedBodyConflict();
        }

        private void SetTypedBodyValue(Dictionary<string, object> request, string key, object value)
        {
            if (request.TryGetValue(key: key, value: out object existing) &&
                !JToken.DeepEquals(t1: JToken.FromObject(o: existing), t2: JToken.FromObject(o: value)))
                WarnTypedBodyConflict();

            request[key: key] = value;
        }

        private void WarnTypedBodyConflict()
        {
            if (Interlocked.Exchange(location1: ref _typedBodyConflictWarned, value: 1) == 0)
                _log.Warn(
                    message: "MeaiOpenAiChatClient: typed request settings override conflicting ExtraBodyJson fields.",
                    tag: LogTag.Llm);
        }

        private void ApplySamplingOptions(Dictionary<string, object> request, MEAI.ChatOptions options)
        {
            if (options == null) return;

            if (options.TopP.HasValue) SetTypedBodyValue(request: request, key: "top_p", value: options.TopP.Value);

            if (options.Seed.HasValue) SetTypedBodyValue(request: request, key: "seed", value: options.Seed.Value);

            if (options.StopSequences != null && options.StopSequences.Count > 0)
                SetTypedBodyValue(request: request, key: "stop", value: options.StopSequences);

            if (options.FrequencyPenalty.HasValue)
                SetTypedBodyValue(request: request, key: "frequency_penalty", value: options.FrequencyPenalty.Value);

            if (options.PresencePenalty.HasValue)
                SetTypedBodyValue(request: request, key: "presence_penalty", value: options.PresencePenalty.Value);

            if (options.ResponseFormat is MEAI.ChatResponseFormatJson json)
            {
                Dictionary<string, object> format = new();
                if (json.Schema.HasValue)
                {
                    Dictionary<string, object> schema = new()
                    {
                        [key: "name"] = string.IsNullOrEmpty(value: json.SchemaName) ? "response" : json.SchemaName,
                        [key: "schema"] = JToken.Parse(json: json.Schema.Value.GetRawText())
                    };
                    if (!string.IsNullOrEmpty(value: json.SchemaDescription))
                        schema[key: "description"] = json.SchemaDescription;

                    format[key: "type"] = "json_schema";
                    format[key: "json_schema"] = schema;
                }
                else
                {
                    format[key: "type"] = "json_object";
                }

                SetTypedBodyValue(request: request, key: "response_format", value: format);
            }
            else if (options.ResponseFormat is MEAI.ChatResponseFormatText)
            {
                SetTypedBodyValue(request: request, key: "response_format",
                    value: new Dictionary<string, object> { [key: "type"] = "text" });
            }
        }

        private void ApplyReasoningOptions(Dictionary<string, object> request, MEAI.ChatOptions options, int? maxTokens)
        {
            LlmReasoningOptions? requested = null;
            if (options?.AdditionalProperties?.TryGetValue(key: "coreai.reasoning", value: out object value) == true &&
                value is LlmReasoningOptions reasoning)
                requested = reasoning;

            LlmReasoningEffort effort = requested.HasValue && requested.Value.Effort != LlmReasoningEffort.Default
                ? requested.Value.Effort
                : _settings.ReasoningEffort;
            bool typedEffort = effort != LlmReasoningEffort.Default;
            int? budget = requested?.BudgetTokens ?? (_settings.ThinkingBudgetTokens > 0
                ? _settings.ThinkingBudgetTokens
                : (int?)null);
            if (!typedEffort && !_settings.SendReasoningControls) return;

            // WHY: Legacy Qwen profiles retain their wire contract, while known cloud hosts select their own dialect.
            LlmReasoningDialect dialect = !typedEffort && _settings.ReasoningDialect == LlmReasoningDialect.Auto
                ? LlmReasoningDialectResolver.Resolve(apiBaseUrl: _settings.ApiBaseUrl,
                    dialect: LlmReasoningDialect.Auto, effort: effort)
                : LlmReasoningDialectResolver.Resolve(apiBaseUrl: _settings.ApiBaseUrl,
                    dialect: _settings.ReasoningDialect, effort: effort,
                    legacyMode: _settings.ReasoningMode);
            if (dialect != LlmReasoningDialect.Off &&
                LlmReasoningDialectResolver.IsOpenAiReasoningModel(apiBaseUrl: _settings.ApiBaseUrl,
                    model: RequestModel(body: request)))
                dialect = LlmReasoningDialect.OpenAi;
            if (!typedEffort) effort = _settings.EnableReasoning ? LlmReasoningEffort.Medium : LlmReasoningEffort.None;

            string effortText = effort.ToString().ToLowerInvariant();
            switch (dialect)
            {
                case LlmReasoningDialect.OpenAi:
                    if (LlmReasoningDialectResolver.IsOpenAiNonReasoningModel(apiBaseUrl: _settings.ApiBaseUrl,
                            model: _settings.Model))
                    {
                        request.Remove(key: "reasoning_effort");
                        break;
                    }

                    SetTypedBodyValue(request: request, key: "reasoning_effort", value: effortText);
                    if (maxTokens > 0)
                    {
                        request.Remove(key: "max_tokens");
                        SetTypedBodyValue(request: request, key: "max_completion_tokens", value: maxTokens.Value);
                    }

                    break;
                case LlmReasoningDialect.OpenRouter:
                    Dictionary<string, object> routerReasoning = new() { [key: "effort"] = effortText };
                    if (budget > 0 && effort != LlmReasoningEffort.None)
                        routerReasoning[key: "max_tokens"] = budget.Value;
                    SetTypedBodyValue(request: request, key: "reasoning", value: routerReasoning);
                    break;
                case LlmReasoningDialect.QwenTemplate:
                    if (effort == LlmReasoningEffort.Max || effort == LlmReasoningEffort.XHigh)
                        throw new NotSupportedException(
                            message:
                            "This thinking-template dialect has no XHigh/Max effort mapping. Configure a provider-specific dialect instead.");
                    bool enabled = effort != LlmReasoningEffort.None;
                    SetTypedBodyValue(request: request, key: "enable_thinking", value: enabled);
                    if (request.TryGetValue(key: "chat_template_kwargs", value: out object template) &&
                        template is JObject templateObject &&
                        templateObject.TryGetValue(propertyName: "enable_thinking", value: out JToken flag) &&
                        !JToken.DeepEquals(t1: flag, t2: new JValue(value: enabled)))
                        WarnTypedBodyConflict();
                    ApplyChatTemplateThinkingFlag(reqBody: request, enableThinking: enabled);
                    if (budget > 0) SetTypedBodyValue(request: request, key: "thinking_budget", value: budget.Value);
                    break;
                case LlmReasoningDialect.LlamaCpp:
                    SetTypedBodyValue(request: request, key: "reasoning_effort", value: effortText);
                    ApplyChatTemplateThinkingFlag(reqBody: request, enableThinking: effort != LlmReasoningEffort.None);
                    if (budget > 0)
                        SetTypedBodyValue(request: request, key: "reasoning_budget_tokens", value: budget.Value);
                    break;
                case LlmReasoningDialect.AnthropicCompat:
                    string claudeModel = (_settings.Model ?? "").ToLowerInvariant().Replace(oldChar: '.', newChar: '-');
                    if (effort == LlmReasoningEffort.None &&
                        (claudeModel.StartsWith(value: "claude-sonnet-5-5", comparisonType: StringComparison.Ordinal) ||
                         claudeModel.StartsWith(value: "claude-opus-5-5", comparisonType: StringComparison.Ordinal) ||
                         claudeModel.StartsWith(value: "claude-fable-", comparisonType: StringComparison.Ordinal) ||
                         claudeModel.StartsWith(value: "claude-mythos-", comparisonType: StringComparison.Ordinal)))
                        throw new NotSupportedException(
                            message:
                            "This Claude model cannot disable thinking. Off cannot be mapped to a mode that still thinks.");
                    if (effort == LlmReasoningEffort.Minimal &&
                        LlmReasoningDialectResolver.UsesAnthropicAdaptiveThinking(model: _settings.Model))
                        throw new NotSupportedException(
                            message:
                            "Adaptive Claude does not define Minimal effort. Select Low or Off where supported.");
                    if (LlmReasoningDialectResolver.UsesAnthropicAdaptiveThinking(model: _settings.Model) &&
                        !budget.HasValue && effort != LlmReasoningEffort.None && effort != LlmReasoningEffort.Minimal)
                    {
                        SetTypedBodyValue(request: request, key: "thinking",
                            value: new Dictionary<string, object> { [key: "type"] = "adaptive" });
                        JObject outputConfig = request.TryGetValue(key: "output_config", value: out object output) &&
                                               output != null
                            ? JObject.FromObject(o: output)
                            : new JObject();
                        outputConfig[propertyName: "effort"] = effortText;
                        SetTypedBodyValue(request: request, key: "output_config", value: outputConfig);
                        break;
                    }

                    if (effort == LlmReasoningEffort.Max || effort == LlmReasoningEffort.XHigh)
                        throw new NotSupportedException(
                            message:
                            "XHigh/Max requires an adaptive Claude model and no fixed thinking budget; it cannot be represented by a smaller fixed budget.");
                    Dictionary<string, object> thinking = new()
                    {
                        [key: "type"] = effort == LlmReasoningEffort.None ? "disabled" : "enabled"
                    };
                    if (effort != LlmReasoningEffort.None)
                    {
                        int defaultBudget = effort switch
                        {
                            LlmReasoningEffort.High => 8192,
                            LlmReasoningEffort.Medium => 4096,
                            _ => 1024
                        };
                        thinking[key: "budget_tokens"] = Math.Max(val1: 1024, val2: budget ?? defaultBudget);
                    }

                    SetTypedBodyValue(request: request, key: "thinking", value: thinking);
                    if (effort == LlmReasoningEffort.None &&
                        request.TryGetValue(key: "output_config", value: out object rawOutput) && rawOutput != null)
                    {
                        JObject offOutput = JObject.FromObject(o: rawOutput);
                        offOutput.Remove(propertyName: "effort");
                        SetTypedBodyValue(request: request, key: "output_config", value: offOutput);
                    }

                    break;
                case LlmReasoningDialect.GeminiCompat:
                    if (effort == LlmReasoningEffort.Max)
                        throw new NotSupportedException(
                            message:
                            "Gemini does not define Max effort. Select a supported mode or configure a different provider dialect.");
                    string geminiModel = (_settings.Model ?? "").ToLowerInvariant();
                    if (effort == LlmReasoningEffort.None &&
                        (geminiModel.StartsWith(value: "gemini-3", comparisonType: StringComparison.Ordinal) ||
                         geminiModel.StartsWith(value: "gemini-4", comparisonType: StringComparison.Ordinal) ||
                         geminiModel.StartsWith(value: "gemini-2.5-pro", comparisonType: StringComparison.Ordinal)))
                        throw new NotSupportedException(
                            message: "This Gemini model cannot disable thinking. Select a supported effort mode.");
                    SetTypedBodyValue(request: request, key: "reasoning_effort", value: effortText);
                    break;
                case LlmReasoningDialect.PassthroughEffort:
                    SetTypedBodyValue(request: request, key: "reasoning_effort", value: effortText);
                    break;
            }
        }

        private bool AllowsOrphanThinkClose => _settings.AllowOrphanThinkClose ??
            (_settings.ReasoningDialect == LlmReasoningDialect.QwenTemplate ||
             _settings.ReasoningDialect == LlmReasoningDialect.LlamaCpp ||
             (Uri.TryCreate(uriString: _settings.ApiBaseUrl, uriKind: UriKind.Absolute, result: out Uri endpoint) &&
              endpoint.IsLoopback));

        /// <summary>
        /// Starts the journal record of one request when the host attached a journal scope to the options
        /// (<see cref="CoreAI.Diagnostics.AgentRequestJournalScope.Attach"/>); null otherwise. Text is recorded only
        /// while this endpoint logs its input (<see cref="IOpenAiHttpSettings.LogLlmInput"/>).
        /// </summary>
        private AgentRequestRecorder BeginJournalRecord(MEAI.ChatOptions? options, bool streaming)
        {
            AgentRequestJournalScope scope = AgentRequestJournalScope.Of(options: options);
            if (scope == null) return null;

            LlmReasoningEffort effort = _settings.ReasoningEffort;
            if (options?.AdditionalProperties?.TryGetValue(key: "coreai.reasoning", value: out object value) == true &&
                value is LlmReasoningOptions reasoning && reasoning.Effort != LlmReasoningEffort.Default)
                effort = reasoning.Effort;

            return scope.Begin(streaming: streaming, effortResolved: effort.ToString().ToLowerInvariant(),
                contentAllowed: _settings.LogLlmInput,
                partsOfBody: body => LlmChatMessageAssembly.PartsOfWireBody(bodyJson: body), model: _settings.Model,
                credential: _settings.ApiKey);
        }

        internal static string SurfaceName(LlmApiSurface surface)
        {
            return surface switch
            {
                LlmApiSurface.Responses => "responses",
                LlmApiSurface.AnthropicMessages => "anthropic_messages",
                LlmApiSurface.ChatCompletions => "chat_completions",
                _ => surface.ToString().ToLowerInvariant()
            };
        }

        /// <summary>
        /// The reasoning fields of a request body as one line (<c>reasoning_effort=high</c>,
        /// <c>reasoning.effort=low, reasoning.summary=auto</c>, <c>thinking.type=enabled, thinking.budget_tokens=4096</c>);
        /// empty when the body carries none.
        /// </summary>
        internal static string DescribeSentEffort(IDictionary<string, object> body)
        {
            if (body == null) return "";

            List<string> fields = new();
            AddField(fields: fields, name: "reasoning_effort", value: Field(container: body, key: "reasoning_effort"));
            AddNested(fields: fields, name: "reasoning", container: Field(container: body, key: "reasoning"));
            AddNested(fields: fields, name: "thinking", container: Field(container: body, key: "thinking"));
            AddField(fields: fields, name: "output_config.effort",
                value: Field(container: Field(container: body, key: "output_config"), key: "effort"));
            AddField(fields: fields, name: "enable_thinking", value: Field(container: body, key: "enable_thinking"));
            AddField(fields: fields, name: "chat_template_kwargs.enable_thinking",
                value: Field(container: Field(container: body, key: "chat_template_kwargs"), key: "enable_thinking"));
            AddField(fields: fields, name: "thinking_budget", value: Field(container: body, key: "thinking_budget"));
            AddField(fields: fields, name: "reasoning_budget_tokens",
                value: Field(container: body, key: "reasoning_budget_tokens"));
            return string.Join(separator: ", ", values: fields);
        }

        private static object Field(object container, string key)
        {
            switch (container)
            {
                case IDictionary<string, object> dictionary:
                    return dictionary.TryGetValue(key: key, value: out object value) ? value : null;
                case JObject json:
                    return json[propertyName: key];
                default:
                    return null;
            }
        }

        private static void AddNested(List<string> fields, string name, object container)
        {
            switch (container)
            {
                case IDictionary<string, object> dictionary:
                    foreach (KeyValuePair<string, object> pair in dictionary)
                        AddField(fields: fields, name: name + "." + pair.Key, value: pair.Value);
                    break;
                case JObject json:
                    foreach (JProperty property in json.Properties())
                        AddField(fields: fields, name: name + "." + property.Name, value: property.Value);
                    break;
                default:
                    AddField(fields: fields, name: name, value: container);
                    break;
            }
        }

        private static void AddField(List<string> fields, string name, object value)
        {
            if (value == null || value is JToken { Type: JTokenType.Null }) return;

            string text = value switch
            {
                bool flag => flag ? "true" : "false",
                JValue json => Convert.ToString(value: json.Value,
                    provider: System.Globalization.CultureInfo.InvariantCulture)?.ToLowerInvariant() ?? "",
                JToken json => json.ToString(formatting: Formatting.None),
                IFormattable number => number.ToString(format: null,
                    formatProvider: System.Globalization.CultureInfo.InvariantCulture),
                _ => value.ToString()
            };
            fields.Add(item: name + "=" + text);
        }

        private static void ApplyChatTemplateThinkingFlag(Dictionary<string, object> reqBody, bool enableThinking)
        {
            const string key = "chat_template_kwargs";
            if (reqBody.TryGetValue(key: key, value: out object existing) && existing is JObject jObject)
            {
                jObject[propertyName: "enable_thinking"] = enableThinking;
                return;
            }

            if (existing is Dictionary<string, object> dict)
            {
                dict[key: "enable_thinking"] = enableThinking;
                return;
            }

            reqBody[key: key] = new Dictionary<string, object>
            {
                { "enable_thinking", enableThinking }
            };
        }

        public void Dispose()
        {
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            if (serviceType == null) throw new ArgumentNullException(paramName: nameof(serviceType));

            if (serviceKey != null) return null;

            if (serviceType == typeof(MEAI.ChatClientMetadata)) return BuildClientMetadata();

            // WHY: self fallback for MEAI middleware that resolves the inner client by its own
            // type (IChatClient or this concrete type) instead of asking for metadata.
            if (serviceType.IsInstanceOfType(o: this)) return this;

            return null;
        }

        /// <summary>
        /// Builds the native MEAI client metadata from this client's own configuration (self
        /// fallback): the provider name honoring the OpenTelemetry GenAI system values where they
        /// exist, the configured endpoint URI, and the configured default model id (null under
        /// ServerManagedApi, where the backend picks the model).
        /// </summary>
        private MEAI.ChatClientMetadata BuildClientMetadata()
        {
            string baseUrl = _settings.ApiBaseUrl ?? "";
            string providerName =
                baseUrl.IndexOf(value: "openrouter", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0
                    ? "openrouter"
                    : "openai";

            Uri providerUri = null;
            string trimmedUrl = baseUrl.Trim();
            if (!string.IsNullOrEmpty(value: trimmedUrl))
                try
                {
                    providerUri = new Uri(uriString: trimmedUrl);
                }
                catch (UriFormatException)
                {
                    providerUri = null;
                }

            string model = _settings.Model?.Trim();
            if (string.IsNullOrEmpty(value: model)) model = null;

            return new MEAI.ChatClientMetadata(providerName: providerName, providerUri: providerUri,
                defaultModelId: model);
        }
    }
}
#endif
