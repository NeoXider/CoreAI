using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Logging;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Wraps <see cref="ILlmClient"/>: trace IDs, call timing,
    /// tokens (if the backend fills <see cref="LlmCompletionResult"/>),
    /// prompt/response previews, and HTTP retry with exponential backoff.
    /// </summary>
    public sealed class LoggingLlmClientDecorator : ILlmClient, ILlmRequestRouteSource
    {
        private const int SystemPreviewChars = 1200;
        private const int UserPreviewChars = 1600;
        private const int ResponsePreviewChars = 2400;

        private const int MaxRetryCapSeconds = 30;

        private const string ContentDisabledPlaceholder = "(content logging disabled)";

        private readonly ILlmClient _inner;
        private readonly ILog _logger;
        private readonly string _backendLabel;
        private readonly float _requestTimeoutSeconds;
        private readonly int _maxHttpRetryAttempts;
        private readonly bool _logPromptContent;
        private readonly bool _logResponseContent;
        private readonly ILlmAsyncMarshaler _asyncMarshaler;

        /// <param name="requestTimeoutSeconds">The request timeout seconds value.</param>
        /// <param name="maxHttpRetryAttempts">The max http retry attempts value.</param>
        /// <param name="logPromptContent">
        /// When false, system/user prompt previews are suppressed from logs (non-sensitive metadata —
        /// char counts, budget, tokens — is still logged). Mirrors <c>IOpenAiHttpSettings.LogLlmInput</c>
        /// so a privacy-conscious deployment keeps prompt content out of logs end to end.
        /// </param>
        /// <param name="logResponseContent">
        /// When false, the model response preview is suppressed from logs (metadata still logged).
        /// Mirrors <c>IOpenAiHttpSettings.LogLlmOutput</c>.
        /// </param>
        /// <param name="asyncMarshaler">Host delay scheduler used by retry backoff.</param>
        public LoggingLlmClientDecorator(ILlmClient inner, ILog logger,
            float requestTimeoutSeconds = 0f, int maxHttpRetryAttempts = 0,
            bool logPromptContent = true, bool logResponseContent = true,
            ILlmAsyncMarshaler asyncMarshaler = null)
        {
            _inner = inner;
            _logger = logger ?? NullLog.Instance;
            _requestTimeoutSeconds = requestTimeoutSeconds < 0f ? 0f : requestTimeoutSeconds;
            _maxHttpRetryAttempts = maxHttpRetryAttempts < 0 ? 0 : maxHttpRetryAttempts;
            _logPromptContent = logPromptContent;
            _logResponseContent = logResponseContent;
            _asyncMarshaler = asyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
            _backendLabel = inner?.GetType().Name ?? "?";
        }

        private string PromptPreview(string text, int maxChars)
        {
            return _logPromptContent ? Preview(text: text, maxChars: maxChars) : ContentDisabledPlaceholder;
        }

        private string ResponseContentPreview(string text, int maxChars)
        {
            return _logResponseContent ? Preview(text: text, maxChars: maxChars) : ContentDisabledPlaceholder;
        }

        /// <summary>Inner.</summary>
        public ILlmClient Inner => _inner;

        /// <inheritdoc />
        public bool SupportsNativeToolCalling => _inner?.SupportsNativeToolCalling == true;

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => _inner?.SupportsSubAgentTokenBudget == true;

        /// <inheritdoc />
        public void ResolveRequestSettings(LlmCompletionRequest request)
        {
            _inner?.ResolveRequestSettings(request: request);
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCallingForRole(string agentRoleId)
        {
            return _inner?.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId) == true;
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCallingForRole(string agentRoleId, string routingProfileId)
        {
            return _inner?.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId,
                routingProfileId: routingProfileId) == true;
        }

        LlmRoleRouteSnapshot ILlmRequestRouteSource.CaptureRequestRoute(string roleId, string routingProfileId) =>
            (_inner as ILlmRequestRouteSource)?.CaptureRequestRoute(roleId: roleId, routingProfileId: routingProfileId);

        /// <inheritdoc />
        public int? ResolveContextWindowTokensForRole(string agentRoleId, string routingProfileId)
        {
            return _inner?.ResolveContextWindowTokensForRole(agentRoleId: agentRoleId,
                routingProfileId: routingProfileId);
        }

        /// <inheritdoc />
        public void SetTools(IReadOnlyList<ILlmTool> tools)
        {
            _inner?.SetTools(tools: tools);
        }

        /// <summary>Peels all <see cref="LoggingLlmClientDecorator"/> from the top of the chain.</summary>
        public static ILlmClient Unwrap(ILlmClient client)
        {
            ILlmClient c = client;
            while (c is LoggingLlmClientDecorator d) c = d.Inner;

            return c;
        }

        /// <inheritdoc />
        public async Task<LlmCompletionResult> CompleteAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request == null)
            {
                _logger.Warn(message: $"LLM | backend={_backendLabel} | request=null", tag: LogTag.Llm);
                return new LlmCompletionResult { Ok = false, Error = "LlmCompletionRequest is null" };
            }

            if (_inner is ILlmPreflightAnnotator routing) routing.PreflightAnnotate(request: request);

            _inner.ResolveRequestSettings(request: request);
            using IDisposable requestHeaders = LlmRequestHeaderScopes.Begin(client: _inner, request: request);

            string trace = string.IsNullOrWhiteSpace(value: request.TraceId) ? "-" : request.TraceId.Trim();
            string role = string.IsNullOrWhiteSpace(value: request.AgentRoleId)
                ? "(role not set)"
                : request.AgentRoleId.Trim();
            string system = request.SystemPrompt ?? "";
            string user = request.UserPayload ?? "";
            string backendLine = string.IsNullOrWhiteSpace(value: request.RoutingProfileId)
                ? _backendLabel
                : $"{_backendLabel}->{request.RoutingProfileId.Trim()}";

            // WHY once per request: the budget line scans the whole system prompt and every tool schema;
            // it depends only on the request, so the completion log line reuses this instance.
            string promptBudgetLine =
                FormatPromptBudgetLine(systemPrompt: system, userPayload: user, tools: request.Tools);
            _logger.Info(
                message:
                $"LLM > traceId={trace} role={role} backend={backendLine} reasoning={request.EffectiveReasoningEffort} dialect={request.EffectiveReasoningDialect} temperature={request.EffectiveTemperature?.ToString(provider: System.Globalization.CultureInfo.InvariantCulture) ?? "default"} maxTokens={request.EffectiveMaxOutputTokens?.ToString() ?? "default"}\n" +
                $"  system ({system.Length} chars): {PromptPreview(text: system, maxChars: SystemPreviewChars)}\n" +
                $"  user ({user.Length} chars): {PromptPreview(text: user, maxChars: UserPreviewChars)}\n" +
                $"  {promptBudgetLine}", tag: LogTag.Llm);

            Stopwatch sw = Stopwatch.StartNew();
            LlmCompletionResult result = null;
            // Timeout is now enforced by the Unity-aware caller (CoreAiChatService)
            // This decorator only handles logging and HTTP 429/5xx retries.
            //
            // WHY: A retryable failure is held in ONE of two forms - a thrown exception or a result with
            // Ok=false - and both are driven by a single loop with a single budget. There used to be two
            // loops, one for exceptions and one for results, each with its own full budget. An adapter
            // that threw a 429 on the first attempt and returned a 429 as a result on the second moved
            // the request from the first loop into the second with a reset counter - up to 2N+1 calls and
            // up to a minute of waiting at N=3, all of it spent with the learner staring at a typing
            // indicator.
            LlmClientException retryableException = null;
            int maxHttpRetryAttempts = _inner is ILlmTransientRetryOwner ? 0 : _maxHttpRetryAttempts;
#if COREAI_LLM
            if (LlmTransientRetryScope.Current != null) maxHttpRetryAttempts = 0;
#endif
            int retryAfterSeconds = 0;
            try
            {
                result = await CompleteInner(request: request, cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // honour caller cancellation (timeout or user stop)
            }
            catch (LlmClientException httpEx) when (
                maxHttpRetryAttempts > 0 &&
                IsRetryableHttpError(ex: httpEx, retryAfterSeconds: out retryAfterSeconds))
            {
                retryableException = httpEx;
            }

            int retriesUsed = 0;
            while (maxHttpRetryAttempts > 0 &&
                   (retryableException != null ||
                    (!HasExecutedToolCalls(result: result) &&
                     IsRetryableFailureResult(r: result, retryAfterSeconds: out retryAfterSeconds))))
            {
                // WHY: a retry is never the answer to a caller that has stopped listening, and the delay
                // helper is host-provided - its honouring of the token is not something to rely on here.
                cancellationToken.ThrowIfCancellationRequested();
                if (retriesUsed >= maxHttpRetryAttempts)
                {
                    sw.Stop();
                    LlmCompletionResult exhausted =
                        BuildRetriesExhaustedFailure(thrown: retryableException, returned: result);
                    _logger.Warn(
                        message: $"LLM x traceId={trace} role={role} backend={backendLine} | {exhausted.Error}",
                        tag: LogTag.Llm);
                    return exhausted;
                }

                LlmErrorCode failureCode = retryableException?.ErrorCode ?? result.ErrorCode;
                string failureKind = retryableException != null ? "" : " (failed completion)";
                int waitSec = retryAfterSeconds > 0
                    ? Math.Min(val1: retryAfterSeconds, val2: MaxRetryCapSeconds)
                    : ComputeBackoff(attempt: retriesUsed);
                _logger.Warn(
                    message:
                    $"LLM ~ traceId={trace} role={role} | {failureCode} - retry {retriesUsed + 1}/{_maxHttpRetryAttempts} after {waitSec}s{failureKind}",
                    tag: LogTag.Llm);
                await _asyncMarshaler.DelayAsync(milliseconds: waitSec * 1000, cancellationToken: cancellationToken);
                retriesUsed++;

                try
                {
                    result = await CompleteInner(request: request, cancellationToken: cancellationToken);
                    retryableException = null;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw; // honour caller cancellation during a retry attempt
                }
                catch (LlmClientException retryEx) when (IsRetryableHttpError(ex: retryEx,
                                                             retryAfterSeconds: out retryAfterSeconds))
                {
                    retryableException = retryEx;
                    result = null;
                }
                catch (Exception nonRetryEx)
                {
                    // A non-retryable fault thrown during a retry attempt (e.g. the 429 cleared but the
                    // next call returned a non-retryable 400, or an unexpected error). Stop retrying and
                    // return it as a structured failure instead of letting a raw exception escape past
                    // the unified error path.
                    // WHY: The error code goes into a FIELD, not only into the string: the consumer picks
                    // its banner by ErrorCode, and a lost code turned the "teacher unavailable" banner
                    // into raw English text inside the chat bubble.
                    sw.Stop();
                    LlmCompletionResult failure =
                        BuildThrownFailure(exception: nonRetryEx, cancellationToken: cancellationToken);
                    _logger.Warn(
                        message: $"LLM x traceId={trace} role={role} backend={backendLine} | {failure.Error}" +
                                 DescribeFaultBehindCancellation(code: failure.ErrorCode, fault: nonRetryEx),
                        tag: LogTag.Llm);
                    return failure;
                }
            }

            sw.Stop();
            double wallMs = sw.Elapsed.TotalMilliseconds;

            if (result == null)
            {
                _logger.Warn(
                    message:
                    $"LLM x traceId={trace} role={role} backend={backendLine} wallMs={wallMs:F0} | result is null",
                    tag: LogTag.Llm);
                // WHY: A missing result means "the provider handed back nothing", and the code has to say
                // so: None is on no consumer's list of unavailability categories.
                return new LlmCompletionResult
                {
                    Ok = false,
                    Error = "null result",
                    ErrorCode = LlmErrorCode.EmptyResponse
                };
            }

            if (!result.Ok)
            {
                _logger.Warn(
                    message:
                    $"LLM x traceId={trace} role={role} backend={backendLine} wallMs={wallMs:F0} | {result.Error ?? "(no text)"}",
                    tag: LogTag.Llm);
                return result;
            }

            string content = result.Content ?? "";
            string tokLine = FormatTokenLine(result: result, wallMs: wallMs, outChars: content.Length,
                promptBudgetLine: promptBudgetLine);
            string toolsLine = FormatExecutedTools(traces: result.ExecutedToolCalls);
            _logger.Info(
                message:
                $"LLM < traceId={trace} role={role} backend={backendLine} wallMs={wallMs:F0} | {tokLine}{toolsLine}\n" +
                $"  content ({content.Length} chars): {ResponseContentPreview(text: content, maxChars: ResponsePreviewChars)}",
                tag: LogTag.Llm);

            return result;
        }

        // .NET Standard 2.0 has no Random.Shared; System.Random is not thread-safe,
        // so guard the shared instance with a lock.
        private static readonly Random BackoffRandom = new();
        private static readonly object BackoffRandomLock = new();

        /// <summary>
        /// Deterministic exponential base delay (seconds) for a zero-based retry attempt:
        /// <c>min(2 * 2^attempt, MaxRetryCapSeconds)</c>.
        /// </summary>
        internal static int ComputeBackoffBase(int attempt)
        {
            return (int)Math.Min(val1: 2 * Math.Pow(x: 2, y: attempt), val2: MaxRetryCapSeconds);
        }

        /// <summary>
        /// "Full jitter" retry backoff: uniform random delay in <c>[0, base]</c> where base is the
        /// exponential value from <see cref="ComputeBackoffBase"/>. Randomizing the whole window
        /// de-synchronizes clients that all hit a 429/5xx at the same moment (thundering herd).
        /// Pass <c>null</c> for <paramref name="random"/> to get the deterministic base delay.
        /// </summary>
        internal static int ComputeBackoffDelay(int attempt, Random random)
        {
            int baseDelay = ComputeBackoffBase(attempt: attempt);
            if (random == null) return baseDelay;

            return random.Next(minValue: 0, maxValue: baseDelay + 1);
        }

        /// <summary>Computes the jittered retry backoff delay for a zero-based retry attempt.</summary>
        internal static int ComputeBackoff(int attempt)
        {
            lock (BackoffRandomLock)
            {
                return ComputeBackoffDelay(attempt: attempt, random: BackoffRandom);
            }
        }

        /// <summary>
        /// Returns true if the exception is a retryable HTTP error (429 or 5xx)
        /// and we have retry budget left.
        /// </summary>
        private static bool IsRetryableHttpError(Exception ex, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            if (ex is LlmClientException llmEx &&
                (llmEx.ErrorCode == LlmErrorCode.RateLimited ||
                 llmEx.ErrorCode == LlmErrorCode.BackendUnavailable))
            {
                retryAfterSeconds = llmEx.RetryAfterSeconds ?? 0;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Same policy as <see cref="IsRetryableHttpError"/> for adapters that surface HTTP 429/5xx as
        /// <see cref="LlmCompletionResult"/> (e.g. MeaiLlmClient wraps exceptions into <c>Ok=false</c>).
        /// </summary>
        private static bool IsRetryableFailureResult(LlmCompletionResult r, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            if (r == null || r.Ok) return false;

            if (r.ErrorCode != LlmErrorCode.RateLimited && r.ErrorCode != LlmErrorCode.BackendUnavailable) return false;

            retryAfterSeconds = r.RetryAfterSeconds ?? 0;
            return true;
        }

        /// <summary>
        /// Whether a trace represents a tool call whose tool body was actually invoked - including
        /// invoked-but-failed calls (timeouts, thrown exceptions), which may already have mutated
        /// game state. Rejected/never-invoked traces (cross-turn duplicate, unparseable arguments,
        /// unknown/missing/unbound tool, schema validation, structural argument binding) executed
        /// nothing, so they must not suppress retry or fallback of the surrounding request.
        /// </summary>
        public static bool TraceIndicatesInvocation(LlmToolCallTrace trace)
        {
            switch (trace.Source)
            {
                case "duplicate":
                case "parse-error":
                case "unknown-tool":
                case "missing":
                case "unbound-native":
                case "schema-validation":
                // WHY "arg-conversion" is here, after once being deleted from this list as dead: the
                // source has changed meaning. It used to be guessed from the exception's stack shape,
                // which IL2CPP/WebGL strips - so a body exception could be misread as a binding failure
                // and a mutated turn replayed. That classification was removed, nothing emitted the
                // source, and this branch went with it. It is emitted again now, but only by
                // ToolExecutionPolicy.TryBindArgumentsStructurally, which runs MEAI's own coercion
                // standalone BEFORE function.InvokeAsync - a rejection there proves the body was never
                // entered rather than guessing it. Leaving it on the fail-safe default cost the opposite
                // mistake to the original one: a turn where the model merely mistyped one argument was
                // reported as "a tool ran", and a later 429/5xx could then neither be retried here nor
                // failed over by FallbackLlmClientDecorator - a lesson turn lost with nothing executed.
                case "arg-conversion":
                // WHY "tools-disabled": the request arrived with ToolMode = None, so the policy
                // refused the call before reaching the function at all. Same shape as
                // "arg-conversion" - a refusal with nothing executed - and it sat on the fail-safe
                // default only because nobody had enumerated the sources against this list. The cost
                // was the same too: a turn that ran nothing was reported as "a tool ran", so a 429
                // arriving alongside it could be neither retried here nor failed over.
                case "tools-disabled":
                    return false;
                default:
                    // WHY: fail safe - any unknown/new trace source counts as an invocation so the
                    // double-execution protection (never retry a turn whose tool body ran) holds
                    // even if a new trace source is added without updating this list.
                    //
                    // "blocked" stays on this default ON PURPOSE - a decision, not an oversight. It
                    // is recorded when an EARLIER invocation in the same turn did not observe its
                    // deadline, so that invocation's body may still be running. The refusal itself
                    // executed nothing, but replaying the turn could run the abandoned body a second
                    // time, which is exactly what this gate exists to prevent. A lost turn is cheaper
                    // than a mutation applied twice.
                    return true;
            }
        }

        /// <summary>
        /// Whether any trace in the list actually invoked a tool (see
        /// <see cref="TraceIndicatesInvocation"/>). Used by the retry loop here and by
        /// <see cref="FallbackLlmClientDecorator"/> to decide if replaying the request is safe:
        /// a result carrying only rejected traces (e.g. the model hallucinated a nonexistent tool,
        /// then the provider returned 429) executed nothing and stays retry/fallback eligible.
        /// </summary>
        public static bool HasInvokedToolCalls(IReadOnlyList<LlmToolCallTrace> traces)
        {
            if (traces == null || traces.Count == 0) return false;

            for (int i = 0; i < traces.Count; i++)
                if (TraceIndicatesInvocation(trace: traces[index: i]))
                    return true;

            return false;
        }

        private static bool HasExecutedToolCalls(LlmCompletionResult result)
        {
            return HasInvokedToolCalls(traces: result?.ExecutedToolCalls);
        }

        /// <summary>
        /// A single call into the inner client with the continuation mode that is correct for the host.
        /// The WebGL branch keeps the continuation on the Unity SynchronizationContext: without it the
        /// browser stack stalled the await chain after the HTTP call completed, and the chat froze.
        /// </summary>
        private ConfiguredTaskAwaitable<LlmCompletionResult> CompleteInner(
            LlmCompletionRequest request,
            CancellationToken cancellationToken)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return _inner.CompleteAsync(request, cancellationToken).ConfigureAwait(true);
#else
            return _inner.CompleteAsync(request: request, cancellationToken: cancellationToken)
                .ConfigureAwait(continueOnCapturedContext: false);
#endif
        }

        /// <summary>
        /// The structured failure returned once the budget is exhausted. The typing is taken from whichever
        /// form the last failure arrived in (exception or result) - the code, the HTTP status and the
        /// retry-after hint reach the consumer identically, regardless of how the adapter reported them.
        /// </summary>
        private LlmCompletionResult BuildRetriesExhaustedFailure(
            LlmClientException thrown,
            LlmCompletionResult returned)
        {
            if (thrown != null)
                return new LlmCompletionResult
                {
                    Ok = false,
                    Error = $"{thrown.ErrorCode} after {_maxHttpRetryAttempts} retries: {thrown.Message}",
                    ErrorCode = thrown.ErrorCode,
                    HttpStatus = thrown.HttpStatus,
                    RetryAfterSeconds = thrown.RetryAfterSeconds,
                    ProviderErrorBody = thrown.ProviderErrorBody
                };

            return new LlmCompletionResult
            {
                Ok = false,
                Error = $"{returned.ErrorCode} after {_maxHttpRetryAttempts} retries: {returned.Error}",
                ErrorCode = returned.ErrorCode,
                HttpStatus = returned.HttpStatus,
                RetryAfterSeconds = returned.RetryAfterSeconds,
                ProviderErrorBody = returned.ProviderErrorBody,
                ExecutedToolCalls = returned.ExecutedToolCalls
            };
        }

        /// <summary>
        /// A structured failure built from an exception thrown during a retry attempt; after a caller cancel
        /// it is the cancellation, whatever was thrown (<see cref="LlmCancellation"/>).
        /// </summary>
        private static LlmCompletionResult BuildThrownFailure(Exception exception, CancellationToken cancellationToken)
        {
            LlmClientException typed = exception as LlmClientException;
            LlmErrorCode code = ResolveErrorCode(ex: exception, callerToken: cancellationToken);
            return new LlmCompletionResult
            {
                Ok = false,
                Error = code == LlmErrorCode.Cancelled
                    ? LlmCancellation.CancelledErrorText
                    : typed != null
                        ? $"{typed.ErrorCode}: {typed.Message}"
                        : exception.Message,
                ErrorCode = code,
                HttpStatus = typed?.HttpStatus,
                RetryAfterSeconds = typed?.RetryAfterSeconds,
                ProviderErrorBody = typed?.ProviderErrorBody ?? ""
            };
        }

        /// <summary>
        /// Log-line suffix naming the fault a caller cancel absorbed; empty for every other code. The chunk or
        /// result says "cancelled" - the log still has to say what actually broke while stopping.
        /// </summary>
        private static string DescribeFaultBehindCancellation(LlmErrorCode code, Exception fault)
        {
            return code == LlmErrorCode.Cancelled && fault != null && fault is not OperationCanceledException
                ? $" (after the caller cancelled: {fault.GetType().Name}: {fault.Message})"
                : "";
        }

        /// <summary>
        /// Decorated streaming: forwards chunks to the caller as-is (so UI sees tokens
        /// as they arrive) while accumulating a preview for the final log line.
        /// Timeout from <c>_requestTimeoutSeconds</c> applies to the whole stream.
        /// </summary>
        /// <remarks>
        /// Without this override, <see cref="ILlmClient.CompleteStreamingAsync"/>
        /// would fall back to <see cref="CompleteAsync"/> and emit the entire response as
        /// a single buffered chunk, hiding real streaming behavior from the UI.
        /// </remarks>
        public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            if (request == null)
            {
                _logger.Warn(message: $"LLM stream | backend={_backendLabel} | request=null", tag: LogTag.Llm);
                yield return new LlmStreamChunk { IsDone = true, Error = "LlmCompletionRequest is null" };
                yield break;
            }

            if (_inner is ILlmPreflightAnnotator routing) routing.PreflightAnnotate(request: request);

            _inner.ResolveRequestSettings(request: request);
            using IDisposable requestHeaders = LlmRequestHeaderScopes.Begin(client: _inner, request: request);

            string trace = string.IsNullOrWhiteSpace(value: request.TraceId) ? "-" : request.TraceId.Trim();
            string role = string.IsNullOrWhiteSpace(value: request.AgentRoleId)
                ? "(role not set)"
                : request.AgentRoleId.Trim();
            string backendLine = string.IsNullOrWhiteSpace(value: request.RoutingProfileId)
                ? _backendLabel
                : $"{_backendLabel}->{request.RoutingProfileId.Trim()}";
            string streamSystem = request.SystemPrompt ?? "";
            string streamUser = request.UserPayload ?? "";
            IReadOnlyList<ILlmTool> streamTools = request.Tools;

            // WHY once per request: see CompleteAsync - the completion line reuses the same text.
            string promptBudgetLine =
                FormatPromptBudgetLine(systemPrompt: streamSystem, userPayload: streamUser, tools: streamTools);
            _logger.Info(
                message:
                $"LLM > (stream) traceId={trace} role={role} backend={backendLine} reasoning={request.EffectiveReasoningEffort} dialect={request.EffectiveReasoningDialect} temperature={request.EffectiveTemperature?.ToString(provider: System.Globalization.CultureInfo.InvariantCulture) ?? "default"} maxTokens={request.EffectiveMaxOutputTokens?.ToString() ?? "default"}\n" +
                $"  system ({streamSystem.Length} chars): {PromptPreview(text: request.SystemPrompt, maxChars: SystemPreviewChars)}\n" +
                $"  user ({streamUser.Length} chars): {PromptPreview(text: request.UserPayload, maxChars: UserPreviewChars)}\n" +
                $"  {promptBudgetLine}", tag: LogTag.Llm);

            Stopwatch sw = Stopwatch.StartNew();
            StringBuilder accumulated = new();
            int chunkCount = 0;
            int? promptTokens = null;
            int? completionTokens = null;
            int? reasoningTokens = null;
            int? totalTokens = null;
            int cacheReadTokens = 0;
            int cacheWriteTokens = 0;
            string terminalError = null;
            LlmErrorCode terminalErrorCode = LlmErrorCode.None;
            IReadOnlyList<LlmToolCallTrace> executedTools = Array.Empty<LlmToolCallTrace>();

            // Timeout is enforced by the Unity-aware caller (CoreAiChatService)

            IAsyncEnumerator<LlmStreamChunk> enumerator = null;
            string initError = null;
            LlmErrorCode initErrorCode = LlmErrorCode.None;
            try
            {
                enumerator = _inner.CompleteStreamingAsync(request: request, cancellationToken: cancellationToken)
                    .GetAsyncEnumerator(cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                sw.Stop();
                initErrorCode = ResolveErrorCode(ex: ex, callerToken: cancellationToken);
                initError = initErrorCode == LlmErrorCode.Cancelled ? LlmCancellation.CancelledErrorText : ex.Message;
                _logger.Warn(
                    message:
                    $"LLM x (stream) traceId={trace} role={role} backend={backendLine} wallMs={sw.Elapsed.TotalMilliseconds:F0} | init failed: {ex.Message}",
                    tag: LogTag.Llm);
            }

            if (initError != null)
            {
                yield return new LlmStreamChunk
                {
                    IsDone = true,
                    Error = initError,
                    ErrorCode = initErrorCode
                };
                yield break;
            }

            try
            {
                while (true)
                {
                    bool hasNext;
                    LlmStreamChunk current = null;
                    string exceptionMessage = null;
                    LlmErrorCode exceptionCode = LlmErrorCode.None;
                    bool wasCancelled = false;

                    try
                    {
                        // No ConfigureAwait(false): WebGL has no working ThreadPool, and the
                        // continuation must come back through UnitySynchronizationContext.
                        hasNext = await enumerator.MoveNextAsync();
                        current = hasNext ? enumerator.Current : null;
                    }
                    catch (Exception ex)
                    {
                        exceptionCode = ResolveErrorCode(ex: ex, callerToken: cancellationToken);
                        if (exceptionCode == LlmErrorCode.Cancelled)
                        {
                            // WHY: after a caller cancel every fault is the cancellation (LlmCancellation);
                            // the log keeps what actually broke, the chunk says what the caller did.
                            terminalError = LlmCancellation.CancelledErrorText;
                            wasCancelled = true;
                            string absorbed = DescribeFaultBehindCancellation(code: exceptionCode, fault: ex);
                            if (absorbed.Length > 0)
                                _logger.Info(
                                    message:
                                    $"LLM ~ (stream) traceId={trace} role={role} backend={backendLine} | cancelled{absorbed}",
                                    tag: LogTag.Llm);
                        }
                        else
                        {
                            exceptionMessage = ex.Message;
                        }

                        hasNext = false;
                    }

                    if (wasCancelled)
                    {
                        // WHY: The typed code is load-bearing, not decoration. This decorator normally runs
                        // INSIDE TimeoutLlmClientDecorator, which only rewrites a terminal chunk to
                        // LlmErrorCode.Timeout when it is already tagged Cancelled. Emitting the default
                        // None here made the timeout branch dead code and showed a library timeout as if
                        // the user had pressed Stop.
                        yield return new LlmStreamChunk
                        {
                            IsDone = true,
                            Error = terminalError,
                            ErrorCode = LlmErrorCode.Cancelled
                        };
                        yield break;
                    }

                    if (exceptionMessage != null)
                    {
                        terminalError = exceptionMessage;
                        yield return new LlmStreamChunk
                        {
                            IsDone = true,
                            Error = exceptionMessage,
                            ErrorCode = exceptionCode
                        };
                        yield break;
                    }

                    if (!hasNext) break;

                    if (current != null && !string.IsNullOrEmpty(value: current.Text))
                    {
                        accumulated.Append(value: current.Text);
                        chunkCount++;
                    }

                    if (current != null)
                    {
                        reasoningTokens = current.ReasoningTokens ?? reasoningTokens;
                        if (current.PromptTokens.HasValue) promptTokens = current.PromptTokens;

                        if (current.CompletionTokens.HasValue) completionTokens = current.CompletionTokens;

                        if (current.TotalTokens.HasValue) totalTokens = current.TotalTokens;

                        if (current.CacheReadTokens > 0) cacheReadTokens = current.CacheReadTokens;

                        if (current.CacheWriteTokens > 0) cacheWriteTokens = current.CacheWriteTokens;

                        if (current.ErrorCode != LlmErrorCode.None || !string.IsNullOrEmpty(value: current.Error))
                        {
                            terminalErrorCode = current.ErrorCode == LlmErrorCode.None
                                ? LlmErrorCode.ProviderError
                                : current.ErrorCode;
                            terminalError = string.IsNullOrEmpty(value: current.Error)
                                ? terminalErrorCode.ToString()
                                : current.Error;
                        }

                        if (current.ExecutedToolCalls != null && current.ExecutedToolCalls.Count > 0)
                            executedTools = current.ExecutedToolCalls;
                    }

                    yield return current;
                }
            }
            finally
            {
                sw.Stop();
                if (enumerator != null)
                    try
                    {
                        await enumerator.DisposeAsync();
                    }
                    catch
                    {
                        /* swallow */
                    }

                double wallMs = sw.Elapsed.TotalMilliseconds;
                string content = accumulated.ToString();
                LlmCompletionResult synthetic = new()
                {
                    Ok = terminalErrorCode == LlmErrorCode.None && string.IsNullOrEmpty(value: terminalError),
                    Content = content,
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    ReasoningTokens = reasoningTokens,
                    TotalTokens = totalTokens,
                    CacheReadTokens = cacheReadTokens,
                    CacheWriteTokens = cacheWriteTokens,
                    Error = terminalError ?? "",
                    ErrorCode = terminalErrorCode,
                    ExecutedToolCalls = executedTools
                };
                string tokLine = FormatTokenLine(result: synthetic, wallMs: wallMs, outChars: content.Length,
                    promptBudgetLine: promptBudgetLine);
                string toolsLine = FormatExecutedTools(traces: executedTools);

                if (!string.IsNullOrEmpty(value: terminalError))
                    _logger.Warn(
                        message:
                        $"LLM x (stream) traceId={trace} role={role} backend={backendLine} wallMs={wallMs:F0} chunks={chunkCount} | {terminalError}{toolsLine}",
                        tag: LogTag.Llm);
                else
                    _logger.Info(
                        message:
                        $"LLM < (stream) traceId={trace} role={role} backend={backendLine} wallMs={wallMs:F0} chunks={chunkCount} | {tokLine}{toolsLine}\n" +
                        $"  content ({content.Length} chars): {ResponseContentPreview(text: content, maxChars: ResponsePreviewChars)}",
                        tag: LogTag.Llm);
            }
        }

        /// <summary>
        /// Formats executed tool traces for the compact LLM completion log line.
        /// Returns an empty string when no tool was invoked, so plain text turns stay one-line.
        /// Format: <c> | tools=[name(ok,12ms),name(fail,4ms,native)]</c>.
        /// </summary>
        internal static string FormatExecutedTools(IReadOnlyList<LlmToolCallTrace> traces)
        {
            if (traces == null || traces.Count == 0) return "";

            StringBuilder sb = new();
            sb.Append(value: " | tools=[");
            for (int i = 0; i < traces.Count; i++)
            {
                if (i > 0) sb.Append(value: ',');

                LlmToolCallTrace t = traces[index: i];
                string status = t.Success ? "ok" : "fail";
                sb.Append(value: t.Name);
                sb.Append(value: '(');
                sb.Append(value: status);
                sb.Append(value: ',');
                sb.Append(value: t.DurationMs.ToString(format: "F0"));
                sb.Append(value: "ms");
                if (!string.IsNullOrEmpty(value: t.Source) && t.Source != "native")
                {
                    sb.Append(value: ',');
                    sb.Append(value: t.Source);
                }

                sb.Append(value: ')');
            }

            sb.Append(value: ']');
            return sb.ToString();
        }

        private static string FormatTokenLine(
            LlmCompletionResult result,
            double wallMs,
            int outChars,
            string promptBudgetLine)
        {
            string budgetSuffix = " | " + promptBudgetLine;
            string outWordsPart = outChars > 0
                ? $" | outWords~{CountWords(text: result.Content ?? "")}"
                : "";

            if (result.CompletionTokens.HasValue && wallMs > 1)
            {
                double tps = result.CompletionTokens.Value / (wallMs / 1000.0);
                return
                    $"tokens in/out/total={Fmt(n: result.PromptTokens)}/{Fmt(n: result.CompletionTokens)}/{Fmt(n: result.TotalTokens)}{FormatCachePart(result: result)} | out~{tps:F1} tok/s (completion){outWordsPart}{budgetSuffix}";
            }

            if (result.TotalTokens.HasValue)
                return
                    $"tokens in/out/total={Fmt(n: result.PromptTokens)}/{Fmt(n: result.CompletionTokens)}/{Fmt(n: result.TotalTokens)}{FormatCachePart(result: result)} | tok/s n/a{outWordsPart}{budgetSuffix}";

            return
                $"tokens n/a (backend did not return usage for this response - common for streaming/local clients and some Chat API responses) | outChars={outChars} | speed estimate n/a{outWordsPart}{budgetSuffix}";
        }

        private static string FormatCachePart(LlmCompletionResult result)
        {
            if (result == null || (result.CacheReadTokens <= 0 && result.CacheWriteTokens <= 0)) return "";

            return $" cache(read/write)={result.CacheReadTokens}/{result.CacheWriteTokens}";
        }

        /// <summary>
        /// Memory section delimiter in system prompt, as in <see cref="CoreAI.Ai.AiOrchestrator"/> (BuildRequest).
        /// </summary>
        internal const string OrchestratorMemorySectionDelimiter = "\n\n## Memory\n";

        /// <summary>
        /// Splits <paramref name="systemPrompt"/> into clean system text and memory body after <see cref="OrchestratorMemorySectionDelimiter"/>.
        /// </summary>
        internal static void SplitSystemCoreAndMemory(string systemPrompt, out string corePrompt, out string memoryBody)
        {
            corePrompt = systemPrompt ?? "";
            memoryBody = "";
            if (string.IsNullOrEmpty(value: systemPrompt)) return;

            int idx = systemPrompt.IndexOf(value: OrchestratorMemorySectionDelimiter,
                comparisonType: StringComparison.Ordinal);
            if (idx < 0) return;

            corePrompt = systemPrompt.Substring(startIndex: 0, length: idx).TrimEnd();
            memoryBody = systemPrompt.Substring(startIndex: idx + OrchestratorMemorySectionDelimiter.Length).Trim();
        }

        /// <summary>
        /// Rough prompt size estimate for logging and budgeting when the API doesn't return usage.
        /// </summary>
        internal static string FormatPromptBudgetLine(
            string systemPrompt,
            string userPayload,
            IReadOnlyList<ILlmTool> tools = null)
        {
            SplitSystemCoreAndMemory(systemPrompt: systemPrompt ?? "", corePrompt: out string core,
                memoryBody: out string mem);
            int sysChars = systemPrompt?.Length ?? 0;
            int coreChars = core.Length;
            int memChars = mem.Length;
            int toolsChars = EstimateToolsCatalogChars(tools: tools);
            int toolCount = tools?.Count ?? 0;

            int chatChars = userPayload?.Length ?? 0;
            int coreTok = EstimateTokensRough(text: core);
            int memTok = EstimateTokensRough(text: mem);
            int toolsTok = EstimateTokensRoughFromCharCount(charCount: toolsChars);
            int chatTok = EstimateTokensRough(text: userPayload);
            int coreWords = CountWords(text: core);
            int memWords = CountWords(text: mem);
            int toolsWords = CountToolsCatalogWords(tools: tools);
            int chatWords = CountWords(text: userPayload);

            int sysTokFromParts = coreTok + memTok;
            int sysTokWhole = EstimateTokensRough(text: systemPrompt);
            return
                $"promptBudget systemSplit chars total={sysChars} core={coreChars} memory={memChars} toolsDef~{toolsChars}({toolCount} tools) " +
                $"| system estTok~{sysTokWhole} (core~{coreTok} mem~{memTok} toolsDef~{toolsTok}; partsSum~{sysTokFromParts + toolsTok}) " +
                $"| system words~{coreWords + memWords + toolsWords} (core~{coreWords} mem~{memWords} tools~{toolsWords}) " +
                $"| chat chars={chatChars} estTok~{chatTok} words~{chatWords} " +
                $"[estTok=ceil(chars/4); toolsDef~tool definition size]";
        }

        /// <summary>
        /// Estimate characters that LLMUnity adds to system when tools are present.
        /// </summary>
        internal static int EstimateToolsCatalogChars(IReadOnlyList<ILlmTool> tools)
        {
            if (tools == null || tools.Count == 0) return 0;

            int n = LlmUnityToolsRulesPreambleCharCount;
            foreach (ILlmTool t in tools)
            {
                if (t == null) continue;

                string name = t.Name ?? "";
                string desc = t.Description ?? "";
                string schema = t.ParametersSchema ?? "";
                n += "- name: ".Length + name.Length + "\n  description: ".Length + desc.Length + "\n".Length;
                n += "  parameters schema: ".Length + schema.Length + "\n".Length;
            }

            return n;
        }

        private static int LlmUnityToolsRulesPreambleCharCount =>
            "\n\nCRITICAL SYSTEM RULES FOR TOOLS:\n".Length +
            "1. You have access to the following tools. You MUST use one if it matches the user request.\n".Length +
            "2. To use a tool, output ONLY valid JSON matching this format: ```json\n{\"name\": \"tool_name\", \"arguments\": {\"arg\": \"val\"}}\n```\n"
                .Length +
            "3. DO NOT output conversational text if you call a tool. ONLY output the JSON block.\n\nAVAILABLE TOOLS:\n"
                .Length;

        /// <summary>
        /// Word count of the tool catalog as if name, description and schema of every tool were joined
        /// with single spaces. Counting each field on its own gives the same number - a space always
        /// separates the fields, so no word can straddle two of them - without materializing the
        /// catalog (tens of kilobytes of schema text) twice per request just to count it.
        /// </summary>
        internal static int CountToolsCatalogWords(IReadOnlyList<ILlmTool> tools)
        {
            if (tools == null || tools.Count == 0) return 0;

            int words = 0;
            foreach (ILlmTool t in tools)
            {
                if (t == null) continue;

                words += CountWords(text: t.Name);
                words += CountWords(text: t.Description);
                words += CountWords(text: t.ParametersSchema);
            }

            return words;
        }

        private static int EstimateTokensRoughFromCharCount(int charCount)
        {
            if (charCount <= 0) return 0;

            return (charCount + 3) / 4;
        }

        internal static int EstimateTokensRough(string text)
        {
            return EstimateTokensRoughFromCharCount(charCount: string.IsNullOrEmpty(value: text) ? 0 : text.Length);
        }

        internal static int CountWords(string text)
        {
            if (string.IsNullOrWhiteSpace(value: text)) return 0;

            int count = 0;
            bool inWord = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[index: i];
                bool ws = char.IsWhiteSpace(c: c);
                if (!ws && !inWord)
                {
                    inWord = true;
                    count++;
                }
                else if (ws)
                {
                    inWord = false;
                }
            }

            return count;
        }

        private static string Fmt(int? n)
        {
            return n.HasValue ? n.Value.ToString() : "-";
        }

        /// <summary>
        /// Maps a thrown fault to a stable <see cref="LlmErrorCode"/> so consumers never receive a
        /// terminal chunk or a failed result that reports a failure with <see cref="LlmErrorCode.None"/>.
        /// One table for the streaming and the non-streaming path: the error category must not depend on
        /// which of the two paths reported it. <see cref="LlmCancellation"/> decides first (a cancelled
        /// caller owns every fault, a library timeout is a timeout); only a fault it leaves unclassified
        /// keeps its typed code or becomes a provider error.
        /// </summary>
        private static LlmErrorCode ResolveErrorCode(Exception ex, CancellationToken callerToken)
        {
            LlmErrorCode classified = LlmCancellation.Classify(exception: ex, callerToken: callerToken);
            if (classified != LlmErrorCode.None) return classified;

            return ex is LlmClientException typed ? typed.ErrorCode : LlmErrorCode.ProviderError;
        }

        private static string Preview(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(value: text)) return "(empty)";

            // WHY trim by bounds: Trim() copies the whole prompt when it merely ends in a newline, and the
            // preview then copied it a second time. One copy of at most the preview length is enough.
            int start = 0;
            int end = text.Length - 1;
            while (start <= end && char.IsWhiteSpace(c: text[index: start])) start++;

            while (end >= start && char.IsWhiteSpace(c: text[index: end])) end--;

            int length = end - start + 1;
            if (length <= maxChars)
                return length == text.Length ? text : text.Substring(startIndex: start, length: length);

            return text.Substring(startIndex: start, length: maxChars) + $"... [+{length - maxChars} chars]";
        }
    }
}
