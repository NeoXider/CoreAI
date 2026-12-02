#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Live completion retry policy, snapshotted at the start of each request.</summary>
    public sealed class LlmTransientRetrySettings
    {
        /// <summary>Whether the next request may retry pre-commit transient failures.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>Total attempts, including the first. Values below one are treated as one.</summary>
        public int MaxAttempts { get; set; } = 6;

        /// <summary>Fallback delays in seconds; the last entry repeats if the budget is longer.</summary>
        public IReadOnlyList<double> BackoffSeconds { get; set; } = new double[] { 1, 3, 7, 15, 30 };
    }

    /// <summary>Execution-local retry ownership shared with logging and the raw transport.</summary>
    internal sealed class LlmTransientRetryScope : IDisposable
    {
        private static readonly AsyncLocal<LlmTransientRetryScope> CurrentScope = new();
        private readonly LlmTransientRetryScope _previous;
        internal static LlmTransientRetryScope Current => CurrentScope.Value;
        internal double? RetryAfterSeconds;
        internal readonly LlmProviderRetrySession Session;
        internal readonly bool IsProviderAttempt;

        internal LlmTransientRetryScope(LlmProviderRetrySession session, bool isProviderAttempt)
        {
            Session = session;
            IsProviderAttempt = isProviderAttempt;
            _previous = CurrentScope.Value;
            CurrentScope.Value = this;
        }

        public void Dispose()
        {
            CurrentScope.Value = _previous;
        }
    }

    /// <summary>Request-local handoff of one frozen policy to each raw provider request before tool invocation.</summary>
    internal sealed class LlmProviderRetrySession
    {
        internal Func<ILlmClient, RetryingStreamingLlmClientDecorator> CreateOwner;
        internal LlmCompletionRequest Request;
        internal bool ProviderRequestHandled;
        internal bool ParameterRepairUsed;
        internal int ParameterRepairAttempts;
        internal int AttemptIndex;
        internal int MaxAttempts;
        internal readonly Dictionary<string, object> BodyAdjustments = new();
    }

    /// <summary>
    /// Owns transient retries for both buffered and streaming completions of an <see cref="ILlmClient"/>.
    /// A stream is retried only <b>before it commits</b> — i.e. before any chunk with visible
    /// <see cref="LlmStreamChunk.Text"/>, reasoning, or an <see cref="LlmStreamChunk.ExecutedToolCalls"/> entry has been
    /// yielded. Once real content is out the door, re-running would duplicate output or re-fire tool side
    /// effects, so post-commit failures propagate unchanged (identical safety model to
    /// <c>FallbackLlmClientDecorator</c>, but retrying the SAME inner client instead of switching backends).
    /// <para>
    /// Retried triggers (pre-commit only): a thrown exception, a terminal error chunk whose
    /// <see cref="LlmStreamChunk.ErrorCode"/> is transient, or a stream that ends without ever committing.
    /// Caller cancellation is never retried, and a fault of any type observed after the caller cancelled
    /// propagates as the cancellation with the fault attached (<see cref="LlmCancellation"/>).
    /// Buffered failures are retryable only when their tool traces show that no tool was invoked.
    /// </para>
    /// </summary>
    public sealed class RetryingStreamingLlmClientDecorator : ILlmClient, ILlmRequestHeaderScope,
        ILlmTransientRetryOwner, ILlmRequestRouteSource
    {
        private readonly ILlmClient _inner;
        private readonly Func<int, TimeSpan> _retryDelay;
        private readonly Action<string> _log;
        private readonly ILlmAsyncMarshaler _asyncMarshaler;
        internal bool IsProviderRequestBoundary;
        private Action _retryScheduled;

        /// <summary>Runtime policy. Changes apply to the next buffered or streaming request.</summary>
        public LlmTransientRetrySettings Settings { get; }

        /// <summary>Creates the default-on retry owner with configurable, host-scheduled delays.</summary>
        public RetryingStreamingLlmClientDecorator(
            ILlmClient inner,
            LlmTransientRetrySettings settings = null,
            Action<string> log = null,
            ILlmAsyncMarshaler asyncMarshaler = null)
        {
            _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
            Settings = settings ?? new LlmTransientRetrySettings();
            _log = log;
            _asyncMarshaler = asyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
        }

        /// <param name="inner">The streaming client to protect.</param>
        /// <param name="maxRetryAttempts">
        /// Extra attempts after the first (min 0). Total stream opens = <c>maxRetryAttempts + 1</c>.
        /// </param>
        /// <param name="retryDelay">
        /// Maps a zero-based retry index to a wait before the next attempt. <c>null</c> = no delay
        /// (used by deterministic tests). Production passes an exponential/jittered backoff.
        /// </param>
        /// <param name="log">Optional one-line diagnostics sink.</param>
        /// <param name="asyncMarshaler">Host delay scheduler used by retry backoff.</param>
        public RetryingStreamingLlmClientDecorator(
            ILlmClient inner,
            int maxRetryAttempts,
            Func<int, TimeSpan> retryDelay = null,
            Action<string> log = null,
            ILlmAsyncMarshaler asyncMarshaler = null)
        {
            _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
            Settings = new LlmTransientRetrySettings
            {
                MaxAttempts = maxRetryAttempts >= int.MaxValue
                    ? int.MaxValue
                    : Math.Max(val1: 0, val2: maxRetryAttempts) + 1,
                BackoffSeconds = Array.Empty<double>()
            };
            _retryDelay = retryDelay;
            _log = log;
            _asyncMarshaler = asyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
        }

        /// <summary>Total number of buffered and streaming retries scheduled (diagnostics / tests).</summary>
        public int RetryCount { get; private set; }

        /// <inheritdoc />
        public void ResolveRequestSettings(LlmCompletionRequest request)
        {
            _inner.ResolveRequestSettings(request: request);
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCalling => _inner.SupportsNativeToolCalling;

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => _inner.SupportsSubAgentTokenBudget;

        /// <inheritdoc />
        public bool SupportsNativeToolCallingForRole(string agentRoleId)
        {
            return _inner.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId);
        }

        /// <inheritdoc />
        public bool SupportsNativeToolCallingForRole(string agentRoleId, string routingProfileId)
        {
            return _inner.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId,
                routingProfileId: routingProfileId);
        }

        LlmRoleRouteSnapshot ILlmRequestRouteSource.CaptureRequestRoute(string roleId, string routingProfileId) =>
            (_inner as ILlmRequestRouteSource)?.CaptureRequestRoute(roleId: roleId, routingProfileId: routingProfileId);

        /// <inheritdoc />
        public int? ResolveContextWindowTokensForRole(string agentRoleId, string routingProfileId)
        {
            return _inner.ResolveContextWindowTokensForRole(agentRoleId: agentRoleId,
                routingProfileId: routingProfileId);
        }

        /// <inheritdoc />
        public void SetTools(IReadOnlyList<ILlmTool> tools)
        {
            _inner.SetTools(tools: tools);
        }

        /// <inheritdoc />
        public async Task<LlmCompletionResult> CompleteAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int maxAttempts = Settings.Enabled ? Math.Max(val1: 1, val2: Settings.MaxAttempts) : 1;
            double[] backoff = SnapshotBackoff();
            LlmProviderRetrySession session =
                CreateProviderSession(request: request, maxAttempts: maxAttempts, backoff: backoff);
            using IDisposable requestHeaders = LlmRequestHeaderScopes.Begin(client: _inner, request: request);
            for (int attempt = 0;; attempt++)
            {
                session.AttemptIndex = attempt;
                cancellationToken.ThrowIfCancellationRequested();
                LlmCompletionResult result = null;
                Exception failure = null;
                LlmStreamChunk description = null;
                double? retryHintSeconds;
                using (LlmTransientRetryScope retryOwner = new(session: session,
                           isProviderAttempt: IsProviderRequestBoundary))
                {
                    try
                    {
                        result = await _inner.CompleteAsync(request: request, cancellationToken: cancellationToken);
                    }
                    catch (LlmOperationTimeoutException ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        failure = ex;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (LlmCancellation.IsCancellation(exception: ex,
                                                   callerToken: cancellationToken))
                    {
                        throw LlmCancellation.WrapAsCancellation(fault: ex, callerToken: cancellationToken,
                            source: "the buffered completion");
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }

                    retryHintSeconds = retryOwner.RetryAfterSeconds;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (failure != null)
                {
                    description = DescribeTransportFailure(ex: failure);
                }
                else
                {
                    result ??= new LlmCompletionResult
                    {
                        Ok = false, Error = "null completion result", ErrorCode = LlmErrorCode.EmptyResponse
                    };
                    if (result.Ok || LoggingLlmClientDecorator.HasInvokedToolCalls(traces: result.ExecutedToolCalls))
                        return result;
                    description = new LlmStreamChunk
                    {
                        IsDone = true, Error = result.Error, ErrorCode = result.ErrorCode,
                        HttpStatus = result.HttpStatus, RetryAfterSeconds = result.RetryAfterSeconds
                    };
                }

                if (session.ProviderRequestHandled || attempt + session.ParameterRepairAttempts >= maxAttempts - 1 ||
                    IsRetrySuppressed(request: request) ||
                    failure is LlmClientException { TimeoutKind: LlmTimeoutKind.TotalDeadline } ||
                    !IsRetryableFailure(chunk: description))
                {
                    if (failure != null) ExceptionDispatchInfo.Capture(source: failure).Throw();
                    return result;
                }

                CountRetry();
                TimeSpan delay = ResolveDelay(failure: description, preciseHint: retryHintSeconds, backoff: backoff,
                    attempt: attempt,
                    providerErrorBody: result?.ProviderErrorBody ?? (failure as LlmClientException)?.ProviderErrorBody);
                try
                {
                    ReportRetry(request: request, failure: description, delay: delay,
                        attempt: attempt + session.ParameterRepairAttempts, maxAttempts: maxAttempts);
                    await WaitForRetryAsync(delay: delay, progress: request?.Progress,
                        cancellationToken: cancellationToken);
                }
                finally
                {
                    request?.Progress?.ReportStatus(status: "");
                }
            }
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int maxAttempts = Settings.Enabled ? Math.Max(val1: 1, val2: Settings.MaxAttempts) : 1;
            double[] backoff = SnapshotBackoff();
            LlmProviderRetrySession session =
                CreateProviderSession(request: request, maxAttempts: maxAttempts, backoff: backoff);
            using IDisposable requestHeaders = LlmRequestHeaderScopes.Begin(client: _inner, request: request);
            for (int attempt = 0;; attempt++)
            {
                session.AttemptIndex = attempt;
                cancellationToken.ThrowIfCancellationRequested();
                bool committed = false;
                bool retryablePreCommitFailure = false;
                LlmStreamChunk terminalErrorChunk = null;
                Exception primaryFailure = null;
                double? retryHintSeconds = null;

                IAsyncEnumerator<LlmStreamChunk> enumerator = null;
                try
                {
                    while (!committed)
                    {
                        LlmStreamChunk current = null;
                        bool hasNext = false;
                        LlmStreamChunk transportFailure = null;

                        try
                        {
                            using LlmTransientRetryScope retryOwner = new(session: session,
                                isProviderAttempt: IsProviderRequestBoundary);
                            enumerator ??= _inner
                                .CompleteStreamingAsync(request: request, cancellationToken: cancellationToken)
                                .GetAsyncEnumerator(cancellationToken: cancellationToken);
                            try
                            {
                                hasNext = await enumerator.MoveNextAsync();
                            }
                            finally
                            {
                                retryHintSeconds = retryOwner.RetryAfterSeconds ?? retryHintSeconds;
                            }

                            current = hasNext ? enumerator.Current : null;
                        }
                        catch (LlmOperationTimeoutException ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            primaryFailure = ex;
                            transportFailure = new LlmStreamChunk
                            {
                                IsDone = true, Error = ex.Message, ErrorCode = LlmErrorCode.Timeout
                            };
                        }
                        catch (OperationCanceledException ex)
                        {
                            // WHY: Only the typed library timeout is retryable; another owner's cancellation is still a stop.
                            primaryFailure = ex;
                            throw;
                        }
                        catch (Exception ex) when (LlmCancellation.IsCancellation(exception: ex,
                                                       callerToken: cancellationToken))
                        {
                            // WHY: a fault reported after the caller cancelled is the cancellation, not a
                            // pre-commit failure to describe and retry (LlmCancellation); the fault stays
                            // attached for diagnostics and endpoint health.
                            primaryFailure = LlmCancellation.WrapAsCancellation(fault: ex,
                                callerToken: cancellationToken, source: "the stream");
                            throw primaryFailure;
                        }
                        catch (Exception ex)
                        {
                            primaryFailure = ex;
                            transportFailure = DescribeTransportFailure(ex: ex);
                        }

                        if (transportFailure != null)
                        {
                            // WHY: A permanent refusal (payment required, expired auth, malformed request)
                            // answers every replay identically. Retrying it only multiplies the user's wait
                            // by the retry budget, so it is surfaced on the first attempt.
                            if (!IsRetryableFailure(chunk: transportFailure))
                            {
                                yield return transportFailure;
                                yield break;
                            }

                            retryablePreCommitFailure = true;
                            terminalErrorChunk = transportFailure;
                            break;
                        }

                        if (!hasNext)
                        {
                            retryablePreCommitFailure = true;
                            terminalErrorChunk = new LlmStreamChunk
                            {
                                IsDone = true,
                                Error = "stream ended without content",
                                ErrorCode = LlmErrorCode.EmptyResponse
                            };
                            break;
                        }

                        // WHY: Null control entries do not commit the stream; only enumeration end triggers an empty-response retry.
                        if (current == null) continue;

                        // WHY: A failing chunk is one the consumer would treat as failed, and the
                        // orchestrator's definition is "error text OR a non-None code". Matching only on
                        // the text let a code-only failure (Timeout with no message) pass for a benign
                        // hint, so its classification was lost and the turn ended as EmptyResponse.
                        if (!string.IsNullOrEmpty(value: current.Error) || current.ErrorCode != LlmErrorCode.None)
                        {
                            terminalErrorChunk = current;

                            // WHY the commit check is ANDed in after the error-code check, not dropped:
                            // a retryable ErrorCode alone does not mean the chunk is safe to replay. If
                            // this same chunk already carries executed tool calls or text
                            // (IsCommittingChunk), those effects already happened — retrying here would
                            // replay the stream and run the tool a second time. That is what protects
                            // against double execution, so it must gate EVERY retryable code, even
                            // though the error-code check is evaluated first: deciding on the code alone
                            // would leave the protection resting on producers happening to leave
                            // ErrorCode = None on a chunk that carries ExecutedToolCalls — label such a
                            // chunk Timeout/BackendUnavailable honestly and spawn_quiz would run a
                            // second time and memory would be written twice.
                            if (IsRetryableFailure(chunk: current) && !IsCommittingChunk(chunk: current))
                            {
                                retryablePreCommitFailure = true;
                                break;
                            }

                            yield return current;
                            yield break;
                        }

                        if (IsCommittingChunk(chunk: current))
                        {
                            yield return current;
                            committed = true;
                            break;
                        }

                        if (current.IsDone)
                        {
                            retryablePreCommitFailure = true;
                            terminalErrorChunk = new LlmStreamChunk
                            {
                                IsDone = true,
                                Error = "stream ended without content",
                                ErrorCode = LlmErrorCode.EmptyResponse
                            };
                            break;
                        }

                        // WHY: Benign pre-commit control/hint chunk (no text/tool/error, not done): forward it and
                        // keep watching under the same retry protection.
                        yield return current;
                    }

                    if (committed)
                    {
                        while (true)
                        {
                            bool hasNext;
                            LlmStreamChunk current;
                            try
                            {
                                using LlmTransientRetryScope retryOwner = new(session: session,
                                    isProviderAttempt: IsProviderRequestBoundary);
                                hasNext = await enumerator.MoveNextAsync();
                                current = hasNext ? enumerator.Current : null;
                            }
                            catch (Exception ex) when (
                                ex is not OperationCanceledException &&
                                LlmCancellation.IsCancellation(exception: ex, callerToken: cancellationToken))
                            {
                                // WHY: post-commit failures propagate, but a fault the caller's cancel caused
                                // propagates AS the cancellation (LlmCancellation), with the fault attached.
                                primaryFailure = LlmCancellation.WrapAsCancellation(
                                    fault: ex, callerToken: cancellationToken, source: "the committed stream");
                                throw primaryFailure;
                            }
                            catch (Exception ex)
                            {
                                primaryFailure = ex;
                                throw;
                            }

                            if (!hasNext) break;
                            if (current != null && (!string.IsNullOrEmpty(value: current.Error) ||
                                                    current.ErrorCode != LlmErrorCode.None))
                                terminalErrorChunk = current;
                            yield return current;
                        }

                        yield break;
                    }
                }
                finally
                {
                    if (enumerator != null)
                        try
                        {
                            await enumerator.DisposeAsync();
                        }
                        catch (Exception cleanupFailure) when (primaryFailure != null || terminalErrorChunk != null)
                        {
                            // WHY: Cleanup must not replace cancellation, provider classification, or the terminal error chunk.
                            if (primaryFailure != null)
                                primaryFailure.Data
                                        [key: ClientLimitedLlmClientDecorator.StreamDisposeExceptionDataKey] =
                                    cleanupFailure;
                            try
                            {
                                _log?.Invoke(
                                    obj: $"[StreamRetry] secondary stream disposal failure: {cleanupFailure.Message}");
                            }
                            catch (Exception)
                            {
                                // WHY: An optional diagnostic sink cannot replace the request's primary failure either.
                            }
                        }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!retryablePreCommitFailure) yield break;

                if (session.ProviderRequestHandled || attempt + session.ParameterRepairAttempts >= maxAttempts - 1 ||
                    IsRetrySuppressed(request: request) ||
                    primaryFailure is LlmClientException { TimeoutKind: LlmTimeoutKind.TotalDeadline })
                {
                    yield return terminalErrorChunk ?? new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = "stream failed after retries",
                        ErrorCode = LlmErrorCode.ProviderError
                    };
                    yield break;
                }

                CountRetry();
                TimeSpan delay = ResolveDelay(failure: terminalErrorChunk, preciseHint: retryHintSeconds,
                    backoff: backoff, attempt: attempt);
                try
                {
                    ReportRetry(request: request, failure: terminalErrorChunk, delay: delay,
                        attempt: attempt + session.ParameterRepairAttempts,
                        maxAttempts: maxAttempts);
                    yield return new LlmStreamChunk { GenerationInProgress = true };
                    await WaitForRetryAsync(delay: delay, progress: request?.Progress,
                        cancellationToken: cancellationToken);
                }
                finally
                {
                    request?.Progress?.ReportStatus(status: "");
                }
            }
        }

        IDisposable ILlmRequestHeaderScope.BeginRequestHeaders(LlmCompletionRequest request)
        {
            return LlmRequestHeaderScopes.Begin(client: _inner, request: request);
        }

        private static bool IsCommittingChunk(LlmStreamChunk chunk)
        {
            return !string.IsNullOrEmpty(value: chunk.Text) ||
                   !string.IsNullOrEmpty(value: chunk.ReasoningText) ||
                   (chunk.ExecutedToolCalls != null && chunk.ExecutedToolCalls.Count > 0);
        }

        /// <summary>
        /// Turns a mid-stream transport fault into the terminal chunk the caller would have received.
        /// <para>
        /// The typed <see cref="LlmClientException"/> already carries the adapter's classification
        /// (HTTP status, error code, retry hint). Flattening every exception to
        /// <see cref="LlmErrorCode.ProviderError"/> — as this decorator used to — erased that: an
        /// HTTP 402/401/400 arrived here already classified as permanent and was retried anyway,
        /// because ProviderError is on the retryable list.
        /// </para>
        /// </summary>
        private static LlmStreamChunk DescribeTransportFailure(Exception ex)
        {
            LlmClientException typed = ex as LlmClientException;
            return new LlmStreamChunk
            {
                IsDone = true,
                Error = ex.Message,
                ErrorCode = typed?.ErrorCode ?? (ex is TimeoutException or LlmOperationTimeoutException
                    ? LlmErrorCode.Timeout
                    : LlmErrorCode.ProviderError),
                HttpStatus = typed?.HttpStatus,
                RetryAfterSeconds = typed?.RetryAfterSeconds,
                ProviderErrorBody = typed?.ProviderErrorBody ?? ""
            };
        }

        private double[] SnapshotBackoff()
        {
            IReadOnlyList<double> configuredBackoff = Settings.BackoffSeconds;
            double[] backoff = new double[configuredBackoff?.Count ?? 0];
            for (int i = 0; i < backoff.Length; i++) backoff[i] = configuredBackoff[index: i];
            return backoff;
        }

        private void CountRetry()
        {
            RetryCount++;
            _retryScheduled?.Invoke();
        }

        private LlmProviderRetrySession CreateProviderSession(LlmCompletionRequest request, int maxAttempts,
            double[] backoff)
        {
            return new LlmProviderRetrySession
            {
                Request = request,
                MaxAttempts = maxAttempts,
                CreateOwner = inner => new RetryingStreamingLlmClientDecorator(inner: inner,
                    maxRetryAttempts: maxAttempts - 1,
                    retryDelay: _retryDelay ?? (index => ConfiguredDelay(backoff: backoff, attempt: index)), log: _log,
                    asyncMarshaler: _asyncMarshaler)
                {
                    IsProviderRequestBoundary = true,
                    _retryScheduled = CountRetry
                }
            };
        }

        private static bool IsRetrySuppressed(LlmCompletionRequest request)
        {
            LlmProviderResponseState state = request?.ProviderResponseState;
            return state?.TimeoutKind == LlmTimeoutKind.TotalDeadline || state?.RetrySuppressed == true;
        }

        private TimeSpan ResolveDelay(LlmStreamChunk failure, double? preciseHint, double[] backoff, int attempt,
            string providerErrorBody = null)
        {
            double? bodyHint = MeaiOpenAiChatClient.TryParseRetryWindowSecondsFromBody(errorBody: failure?.Error) ??
                               MeaiOpenAiChatClient.TryParseRetryWindowSecondsFromBody(errorBody: providerErrorBody);
            double? reportedHint = failure?.RetryAfterSeconds;
            // WHY: A legacy adapter may round the body hint, but a distinct Retry-After value must still win.
            double? hint = preciseHint ?? (bodyHint.HasValue && reportedHint == Math.Ceiling(a: bodyHint.Value)
                ? bodyHint
                : reportedHint ?? bodyHint);
            return hint.HasValue && hint.Value >= 0 && !double.IsInfinity(d: hint.Value)
                ? TimeSpan.FromSeconds(value: Math.Min(val1: hint.Value + 0.25d, val2: int.MaxValue / 1000d))
                : _retryDelay != null
                    ? _retryDelay(arg: attempt)
                    : ConfiguredDelay(backoff: backoff, attempt: attempt);
        }

        private void ReportRetry(LlmCompletionRequest request, LlmStreamChunk failure, TimeSpan delay, int attempt,
            int maxAttempts)
        {
            string reason = failure?.ErrorCode == LlmErrorCode.RateLimited || failure?.HttpStatus == 429
                ? "Rate limited"
                : "Temporary failure";
            string status = string.Format(provider: CultureInfo.InvariantCulture,
                format: "{0} - retrying in {1:0.###} s (attempt {2}/{3})", reason, delay.TotalSeconds, attempt + 2,
                maxAttempts);
            request?.Progress?.ReportStatus(status: status);
            _log?.Invoke(obj: "[LlmRetry] " + status);
        }

        /// <summary>Longest single wait of a retry backoff; a longer one reports progress between slices.</summary>
        internal const int RetryHeartbeatMilliseconds = 30000;

        /// <summary>
        /// Waits out a retry backoff on the host's delay. WHY slices: a backoff is a healthy wait, not a stall, but a
        /// provider's Retry-After can exceed the idle windows that watch the request (the request timeout, a
        /// sub-agent step's stall window); a progress report every <see cref="RetryHeartbeatMilliseconds"/> keeps
        /// them from cutting it. A backoff up to that length is one wait, exactly as before.
        /// </summary>
        private async Task WaitForRetryAsync(TimeSpan delay, LlmRequestProgress progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (delay <= TimeSpan.Zero) return;
            double totalMilliseconds = delay.TotalMilliseconds;
            long remaining = totalMilliseconds >= long.MaxValue
                ? long.MaxValue
                : Math.Max(val1: 1L, val2: (long)Math.Ceiling(a: totalMilliseconds));
            while (remaining > 0)
            {
                int slice = (int)Math.Min(val1: remaining, val2: RetryHeartbeatMilliseconds);
                await _asyncMarshaler.DelayAsync(milliseconds: slice, cancellationToken: cancellationToken);
                remaining -= slice;
                if (remaining > 0) progress?.Report();
            }
        }

        private static bool IsRetryableFailure(LlmStreamChunk chunk)
        {
            if (chunk.ErrorCode != LlmErrorCode.None && !IsRetryableError(code: chunk.ErrorCode)) return false;
            if (chunk.HttpStatus.HasValue)
            {
                int status = chunk.HttpStatus.Value;
                if (status >= 400 && status < 500 && status != 408 && status != 429) return false;
                if (status == 408 || status == 429 || (status >= 500 && status <= 599)) return true;
            }

            return IsRetryableError(code: chunk.ErrorCode);
        }

        private static TimeSpan ConfiguredDelay(double[] backoff, int attempt)
        {
            double seconds = backoff.Length == 0 ? 0 : backoff[Math.Min(val1: attempt, val2: backoff.Length - 1)];
            if (double.IsNaN(d: seconds) || seconds < 0) seconds = 0;
            return TimeSpan.FromSeconds(value: Math.Min(val1: seconds, val2: int.MaxValue / 1000d));
        }

        /// <summary>
        /// Failure categories worth re-opening the SAME stream for. It is a whitelist on purpose: an
        /// unlisted (or newly added) code is never retried, which is what keeps permanent refusals —
        /// <see cref="LlmErrorCode.PaymentRequired"/>, <see cref="LlmErrorCode.AuthExpired"/>,
        /// <see cref="LlmErrorCode.InvalidRequest"/>,
        /// <see cref="LlmErrorCode.PermanentProviderError"/> — from burning the whole retry budget.
        /// </summary>
        private static bool IsRetryableError(LlmErrorCode code)
        {
            return code == LlmErrorCode.ProviderError ||
                   code == LlmErrorCode.BackendUnavailable ||
                   code == LlmErrorCode.RateLimited ||
                   code == LlmErrorCode.Timeout ||
                   code == LlmErrorCode.EmptyResponse;
        }
    }
}
#endif
