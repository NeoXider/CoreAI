using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Messaging;
using MessagePipe;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Routes LLM requests to profile-specific clients.
    /// </summary>
    public sealed class RoutingLlmClient : ILlmClient, ILlmPreflightAnnotator, ILlmRequestHeaderScope, ILlmRequestRouteSource
    {
        private readonly ILlmClientRegistry _registry;
        private readonly IPublisher<LlmBackendSelected> _backendSelectedPublisher;
        private readonly IPublisher<LlmRequestStarted> _requestStartedPublisher;
        private readonly IPublisher<LlmRequestCompleted> _requestCompletedPublisher;
        private readonly IPublisher<LlmUsageReported> _usageReportedPublisher;

        /// <param name="registry">The registry value.</param>
        public RoutingLlmClient(
            ILlmClientRegistry registry,
            IPublisher<LlmBackendSelected> backendSelectedPublisher = null,
            IPublisher<LlmRequestStarted> requestStartedPublisher = null,
            IPublisher<LlmRequestCompleted> requestCompletedPublisher = null,
            IPublisher<LlmUsageReported> usageReportedPublisher = null)
        {
            _registry = registry;
            _backendSelectedPublisher = backendSelectedPublisher;
            _requestStartedPublisher = requestStartedPublisher;
            _requestCompletedPublisher = requestCompletedPublisher;
            _usageReportedPublisher = usageReportedPublisher;
        }

        /// <summary>Annotates an LLM request with routing metadata before it is sent.</summary>
        public void PreflightAnnotate(LlmCompletionRequest request)
        {
            if (request == null) return;

            LlmRoleRouteSnapshot route = RouteFor(request: request);
            request.RoutingProfileId = route.ProfileId;
            request.ContextWindowTokens = route.ContextWindowTokens;
            request.MaxOutputTokens ??= route.MaxOutputTokens;
            request.RouteReasoningEffort = route.ReasoningEffort;
            route.Client?.ResolveRequestSettings(request: request);
        }

        /// <inheritdoc />
        public void ResolveRequestSettings(LlmCompletionRequest request)
        {
            PreflightAnnotate(request: request);
        }

        IDisposable ILlmRequestHeaderScope.BeginRequestHeaders(LlmCompletionRequest request)
        {
            if (request == null) return null;

            LlmRoleRouteSnapshot route = RouteFor(request: request);
            return LlmRequestHeaderScopes.Begin(client: route?.Client, request: request);
        }

        LlmRoleRouteSnapshot ILlmRequestRouteSource.CaptureRequestRoute(string roleId, string routingProfileId) =>
            _registry.ResolveRouteForRole(roleId: roleId, explicitProfileId: routingProfileId);

        private LlmRoleRouteSnapshot RouteFor(LlmCompletionRequest request) => request.CapturedRoute ??
            _registry.ResolveRouteForRole(roleId: request.EffectiveRoutingRoleId, explicitProfileId: request.RoutingProfileId);

        /// <inheritdoc />
        public bool SupportsNativeToolCallingForRole(string agentRoleId)
        {
            return SupportsNativeToolCallingForRole(agentRoleId: agentRoleId, routingProfileId: "");
        }

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => true;

        /// <inheritdoc />
        public bool SupportsNativeToolCallingForRole(string agentRoleId, string routingProfileId)
        {
            // WHY: the tool contract must follow the endpoint the request will actually reach —
            // an agent pinned via WithLlmProfile or re-routed at runtime otherwise keeps the old
            // endpoint's native/text tool strategy and tools silently stop working.
            ILlmClient inner = _registry.ResolveRouteForRole(roleId: agentRoleId, explicitProfileId: routingProfileId)
                ?.Client;
            return inner?.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId) == true;
        }

        /// <inheritdoc />
        public int? ResolveContextWindowTokensForRole(string agentRoleId, string routingProfileId)
        {
            LlmRoleRouteSnapshot route =
                _registry.ResolveRouteForRole(roleId: agentRoleId, explicitProfileId: routingProfileId);
            if (route == null || !route.IsRouted)
                // WHY: an unrouted request is served by the legacy backend, whose window is owned by
                // settings-based budgets — report "no routing knowledge" instead of a constant.
                return null;

            int? reported = route.ReportedContextWindowTokens;
            return reported > 0 ? reported : null;
        }

        /// <inheritdoc />
        public async Task<LlmCompletionResult> CompleteAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request == null)
                return new LlmCompletionResult
                {
                    Ok = false,
                    Error = "LlmCompletionRequest is null",
                    ErrorCode = LlmErrorCode.InvalidRequest
                };

            ILlmClient inner = Prepare(request: request, streaming: false,
                capturedMode: out LlmExecutionMode capturedMode, capturedGeneration: out long capturedGeneration,
                route: out LlmRoleRouteSnapshot route);
            using CoreAiApiUsage.ActiveRequest usageRequest = CoreAiApiUsage.TrackRequest(contextWindowTokens: request.ContextWindowTokens,
                local: route.IsLocal);
            try
            {
                LlmCompletionResult result =
                    await inner.CompleteAsync(request: request, cancellationToken: cancellationToken);
                LlmErrorCode faultCode = result?.ErrorCode ?? LlmErrorCode.None;
                // WHY: a failed result returned after the caller already cancelled is the caller's stop whatever
                // its code; the result and the published event carry one classification
                // (LlmCancellation.ClassifyCode), while route health below still judges faultCode, the code the
                // endpoint reported. WHY copy-on-write: the inner client may reuse the instance; the Error text
                // follows the code.
                if (result != null && !result.Ok &&
                    LlmCancellation.IsReportedCallerStop(reported: result.ErrorCode, callerToken: cancellationToken))
                    result = result.WithError(error: LlmCancellation.CancelledErrorText,
                        errorCode: LlmErrorCode.Cancelled);

                PublishCompleted(request: request, capturedMode: capturedMode, capturedGeneration: capturedGeneration,
                    streaming: false, success: result != null && result.Ok,
                    error: result?.Error ?? "",
                    errorCode: result?.ErrorCode ?? LlmErrorCode.None,
                    routeHealthCode: ResolveRouteHealthCode(faultCode: faultCode, callerToken: cancellationToken));
                PublishUsage(request: request, route: route, capturedMode: capturedMode, streaming: false, result: result);
                return result;
            }
            catch (Exception ex)
            {
                // WHY one catch: LlmCancellation decides first (a cancelled caller owns every fault, a library
                // timeout is a timeout), and only then the typed code - collapsing to ProviderError would hide
                // AuthExpired/BackendUnavailable from the degraded-health path and from diagnostics subscribers.
                LlmErrorCode code = ClassifyThrown(exception: ex, callerToken: cancellationToken,
                    faultCode: out LlmErrorCode faultCode);
                PublishCompleted(request: request, capturedMode: capturedMode, capturedGeneration: capturedGeneration,
                    streaming: false, success: false, error: DescribeThrown(exception: ex, code: code),
                    errorCode: code,
                    routeHealthCode: ResolveRouteHealthCode(faultCode: faultCode, callerToken: cancellationToken));
                throw;
            }
        }

        /// <summary>
        /// Streams a completion through the configured provider while publishing routing diagnostics.
        /// </summary>
        public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            if (request == null)
            {
                yield return new LlmStreamChunk
                {
                    IsDone = true,
                    Error = "LlmCompletionRequest is null",
                    ErrorCode = LlmErrorCode.InvalidRequest
                };
                yield break;
            }

            ILlmClient inner = Prepare(request: request, streaming: true,
                capturedMode: out LlmExecutionMode capturedMode, capturedGeneration: out long capturedGeneration,
                route: out LlmRoleRouteSnapshot route);
            using CoreAiApiUsage.ActiveRequest usageRequest = CoreAiApiUsage.TrackRequest(contextWindowTokens: request.ContextWindowTokens,
                local: route.IsLocal);
            bool ok = true;
            string error = "";
            LlmErrorCode errorCode = LlmErrorCode.None;
            // WHY kept apart from errorCode: endpoint health judges the fault the endpoint reported, the
            // published code what the caller sees after LlmCancellation had its say.
            LlmErrorCode faultCode = LlmErrorCode.None;
            LlmStreamChunk lastUsageChunk = null;
            bool completedPublished = false;
            int streamedCompletionChars = 0;
            string lastSeenModel = "";

            IAsyncEnumerator<LlmStreamChunk> enumerator =
                inner.CompleteStreamingAsync(request: request, cancellationToken: cancellationToken)
                    .GetAsyncEnumerator(cancellationToken: cancellationToken);
            try
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync();
                    }
                    catch (Exception ex)
                    {
                        // WHY every exception publishes: a transport exception other than timeout/cancel
                        // previously escaped with no completion event at all — subscribers saw a request
                        // start and never finish. See CompleteAsync for the classification order.
                        completedPublished = true;
                        LlmErrorCode code = ClassifyThrown(exception: ex, callerToken: cancellationToken,
                            faultCode: out LlmErrorCode thrownFaultCode);
                        PublishCompleted(request: request, capturedMode: capturedMode,
                            capturedGeneration: capturedGeneration, streaming: true, success: false,
                            error: DescribeThrown(exception: ex, code: code), errorCode: code,
                            routeHealthCode: ResolveRouteHealthCode(faultCode: thrownFaultCode,
                                callerToken: cancellationToken));
                        PublishUsage(request: request, route: route, capturedMode: capturedMode, streaming: true,
                            chunk: lastUsageChunk, success: false, streamedCompletionChars: streamedCompletionChars,
                            lastSeenModel: lastSeenModel);
                        throw;
                    }

                    if (!hasNext) break;

                    LlmStreamChunk chunk = enumerator.Current;
                    if (chunk == null) continue;

                    if (chunk.ErrorCode != LlmErrorCode.None || !string.IsNullOrEmpty(value: chunk.Error))
                    {
                        // WHY: an error chunk after the caller cancelled is the caller's stop whatever its code
                        // (LlmCancellation.ClassifyCode); route health keeps the code the endpoint reported.
                        // WHY copy-on-write: the inner client may reuse the chunk instance (the timeout
                        // decorator copies for the same rewrite); the Error text follows the code.
                        if (chunk.ErrorCode != LlmErrorCode.None) faultCode = chunk.ErrorCode;

                        if (LlmCancellation.IsReportedCallerStop(reported: chunk.ErrorCode,
                                callerToken: cancellationToken))
                            chunk = chunk.WithError(error: LlmCancellation.CancelledErrorText,
                                errorCode: LlmErrorCode.Cancelled);

                        ok = false;
                        error = chunk.Error ?? "";
                        errorCode = chunk.ErrorCode == LlmErrorCode.None
                            ? LlmErrorCode.ProviderError
                            : chunk.ErrorCode;
                        if (faultCode == LlmErrorCode.None) faultCode = errorCode;
                    }

                    // WHY: count reasoning too — reasoning models (DeepSeek/Qwen) can emit far more
                    // reasoning than answer, so ignoring it underestimates completion tokens on the
                    // Token Budget page when the server omits usage.
                    streamedCompletionChars += chunk.Text?.Length ?? 0;
                    streamedCompletionChars += chunk.ReasoningText?.Length ?? 0;
                    if (!string.IsNullOrEmpty(value: chunk.Model)) lastSeenModel = chunk.Model;

                    if (chunk.PromptTokens.HasValue ||
                        chunk.CompletionTokens.HasValue ||
                        chunk.TotalTokens.HasValue ||
                        chunk.CacheReadTokens > 0 ||
                        chunk.CacheWriteTokens > 0)
                        lastUsageChunk = chunk;

                    yield return chunk;
                }

                completedPublished = true;
                PublishCompleted(request: request, capturedMode: capturedMode, capturedGeneration: capturedGeneration,
                    streaming: true, success: ok, error: error, errorCode: errorCode,
                    routeHealthCode: ResolveRouteHealthCode(faultCode: faultCode, callerToken: cancellationToken));
                PublishUsage(request: request, route: route, capturedMode: capturedMode, streaming: true, chunk: lastUsageChunk,
                    success: ok, streamedCompletionChars: streamedCompletionChars, lastSeenModel: lastSeenModel);
            }
            finally
            {
                if (!completedPublished)
                {
                    // WHY: a consumer that abandons the stream (break + dispose) never lets the
                    // generator reach the post-loop publish — without this, every abandoned stream
                    // leaks an LlmRequestStarted with no matching LlmRequestCompleted.
                    PublishCompleted(request: request, capturedMode: capturedMode,
                        capturedGeneration: capturedGeneration, streaming: true, success: false,
                        error: string.IsNullOrEmpty(value: error) ? "stream abandoned by consumer" : error,
                        errorCode: errorCode == LlmErrorCode.None ? LlmErrorCode.Cancelled : errorCode,
                        routeHealthCode: ResolveRouteHealthCode(faultCode: faultCode, callerToken: cancellationToken));
                    PublishUsage(request: request, route: route, capturedMode: capturedMode, streaming: true, chunk: lastUsageChunk,
                        success: false, streamedCompletionChars: streamedCompletionChars,
                        lastSeenModel: lastSeenModel);
                }

                await enumerator.DisposeAsync();
            }
        }

        /// <summary>
        /// The code the caller sees for a thrown fault: <see cref="LlmCancellation"/> first (a cancelled caller
        /// owns every fault, a library timeout is a timeout), then the typed code of the
        /// <see cref="LlmClientException"/> found in the fault or its inner chain, else a provider error.
        /// <paramref name="faultCode"/> is what the endpoint itself reported, for route health.
        /// </summary>
        private static LlmErrorCode ClassifyThrown(
            Exception exception,
            CancellationToken callerToken,
            out LlmErrorCode faultCode)
        {
            LlmClientException typed = LlmCancellation.FindClientException(exception: exception);
            faultCode = typed?.ErrorCode ?? LlmErrorCode.ProviderError;
            LlmErrorCode classified = LlmCancellation.Classify(exception: exception, callerToken: callerToken);
            return classified != LlmErrorCode.None ? classified : faultCode;
        }

        private static string DescribeThrown(Exception exception, LlmErrorCode code)
        {
            if (code == LlmErrorCode.Cancelled) return LlmCancellation.CancelledErrorText;

            return LlmCancellation.FindTimeout(exception: exception) != null ? "timeout" : exception.Message;
        }

        /// <summary>
        /// What endpoint health learns from a failed request whose endpoint reported <paramref name="faultCode"/>
        /// (the code before <see cref="LlmCancellation"/> rewrote it for the caller); <see cref="LlmErrorCode.None"/>
        /// means "nothing".
        /// <para>
        /// WHY the caller's token matters here: a transport, timeout or provider fault that happened while the
        /// caller was cancelling says nothing about the endpoint, and marking it degraded on a request nobody
        /// was waiting for is a false alarm. A permanent refusal (an expired key, an exhausted balance) is the
        /// exception - the next request would be refused the same way, so it is reported even when a caller
        /// cancel raced it. The refusal may sit behind a decorator's OperationCanceledException (see
        /// FallbackLlmClientDecorator), which is why callers pass the code found through the inner chain.
        /// </para>
        /// </summary>
        private static LlmErrorCode ResolveRouteHealthCode(LlmErrorCode faultCode, CancellationToken callerToken)
        {
            if (!IsEndpointLevelFailure(errorCode: faultCode)) return LlmErrorCode.None;

            return callerToken.IsCancellationRequested && FallbackLlmClientDecorator.IsRetryableError(code: faultCode)
                ? LlmErrorCode.None
                : faultCode;
        }

        private ILlmClient Prepare(
            LlmCompletionRequest request,
            bool streaming,
            out LlmExecutionMode capturedMode,
            out long capturedGeneration,
            out LlmRoleRouteSnapshot route)
        {
            // WHY: one atomic route observation — resolving client/profile/context/mode separately
            // lets a concurrent endpoint switch pair endpoint A's client with endpoint B's metadata.
            route = RouteFor(request: request);
            ILlmClient inner = route.Client;
            if (request.SubAgentTokenBudget != null && inner?.SupportsSubAgentTokenBudget != true)
                throw request.SubAgentTokenBudget.Reject(message: CoreAI.Ai.SubAgents.SubAgentTokenBudget.Unsupported);
            request.ResolvedEndpointId = route.EndpointId;
            request.ResolvedModel = route.Model;
            request.RoutingProfileId = route.ProfileId;
            request.ContextWindowTokens = route.ContextWindowTokens;
            request.MaxOutputTokens ??= route.MaxOutputTokens;
            request.RouteReasoningEffort = route.ReasoningEffort;
            route.Client?.ResolveRequestSettings(request: request);
            capturedMode = route.Mode;
            capturedGeneration = route.Generation;
            _ = CoreAiApiUsage.EnsurePriceCatalogue(endpoint: route.EndpointId, host: route.PricingHost);
            _backendSelectedPublisher?.Publish(message: new LlmBackendSelected(
                traceId: request.TraceId,
                roleId: request.AgentRoleId,
                routingProfileId: request.RoutingProfileId,
                executionMode: capturedMode,
                clientType: DescribeInner(inner: inner)));
            _requestStartedPublisher?.Publish(message: new LlmRequestStarted(
                traceId: request.TraceId,
                roleId: request.AgentRoleId,
                routingProfileId: request.RoutingProfileId,
                executionMode: capturedMode,
                streaming: streaming,
                actorId: request.ActorId,
                reasoningEffort: request.EffectiveReasoningEffort,
                reasoningDialect: request.EffectiveReasoningDialect,
                temperature: request.EffectiveTemperature,
                maxOutputTokens: request.EffectiveMaxOutputTokens));
            return inner;
        }

        /// <param name="routeHealthCode">
        /// What endpoint health learns (<see cref="ResolveRouteHealthCode"/>); may differ from
        /// <paramref name="errorCode"/>, which is what the caller sees.
        /// </param>
        private void PublishCompleted(
            LlmCompletionRequest request,
            LlmExecutionMode capturedMode,
            long capturedGeneration,
            bool streaming,
            bool success,
            string error,
            LlmErrorCode errorCode,
            LlmErrorCode routeHealthCode)
        {
            if (!success && routeHealthCode != LlmErrorCode.None)
                // WHY: a Ready endpoint whose key expired or whose backend died mid-conversation must
                // surface degraded health on its snapshot; otherwise the UI keeps reporting Ready
                // until restart while every request fails.
                _registry.ReportRouteFailure(
                    profileId: request?.RoutingProfileId ?? "", generation: capturedGeneration,
                    errorCode: routeHealthCode, error: error);
            else if (success)
                _registry.ReportRouteFailure(
                    profileId: request?.RoutingProfileId ?? "", generation: capturedGeneration,
                    errorCode: LlmErrorCode.None, error: "");

            if (!success && request != null &&
                (request.AgentRoleId == BuiltInAgentRoleIds.Agent ||
                 request.AgentRoleId == BuiltInAgentRoleIds.SmartChat) &&
                LlmSetupNavigation.IsSetupFailure(code: errorCode, detail: error))
                LlmSetupNavigation.Request(failureId: request.TraceId, reason: error);
            _requestCompletedPublisher?.Publish(message: new LlmRequestCompleted(
                traceId: request?.TraceId,
                roleId: request?.AgentRoleId,
                routingProfileId: request?.RoutingProfileId,
                executionMode: capturedMode,
                streaming: streaming,
                success: success,
                error: error,
                errorCode: errorCode,
                actorId: request?.ActorId));
        }

        private void PublishUsage(
            LlmCompletionRequest request,
            LlmRoleRouteSnapshot route,
            LlmExecutionMode capturedMode,
            bool streaming,
            LlmCompletionResult result)
        {
            if (result == null) return;

            int? promptTokens = result.PromptTokens;
            int? completionTokens = result.CompletionTokens;
            int? totalTokens = result.TotalTokens;
            // WHY: providers that synthesize an empty usage object report 0/0/0 with HasValue set —
            // that is as useless to the budget UI as a missing object, so require meaningful counts.
            bool hasServerUsage =
                (promptTokens ?? 0) > 0 ||
                (completionTokens ?? 0) > 0 ||
                (totalTokens ?? 0) > 0 ||
                result.CacheReadTokens > 0 ||
                result.CacheWriteTokens > 0;
            if (hasServerUsage)
                CoreAiApiUsage.Record(endpoint: route.EndpointId,
                    model: string.IsNullOrEmpty(value: result.Model) ? route.Model : result.Model,
                    trace: request?.TraceId,
                    input: promptTokens, output: completionTokens, reasoning: result.ReasoningTokens,
                    cacheRead: result.CacheReadTokens,
                    cacheWrite: result.CacheWriteTokens, contextWindowTokens: request?.ContextWindowTokens,
                    pricingHost: route.PricingHost, local: route.IsLocal);
            if (!hasServerUsage)
                // WHY: many local OpenAI-compatible servers (LM Studio in particular) omit `usage`
                // entirely, so without a fallback the Token Budget page reports all zeros.
                if (!result.Ok ||
                    !TryEstimateUsage(request: request, completionChars: result.Content?.Length ?? 0,
                        promptTokens: out promptTokens, completionTokens: out completionTokens,
                        totalTokens: out totalTokens))
                    return;

            _usageReportedPublisher?.Publish(message: new LlmUsageReported(
                traceId: request?.TraceId,
                roleId: request?.AgentRoleId,
                routingProfileId: request?.RoutingProfileId,
                executionMode: capturedMode,
                model: result.Model,
                promptTokens: promptTokens,
                completionTokens: completionTokens,
                totalTokens: totalTokens,
                streaming: streaming,
                success: result.Ok,
                cacheReadTokens: result.CacheReadTokens,
                cacheWriteTokens: result.CacheWriteTokens,
                reasoningTokens: result.ReasoningTokens));
        }

        private void PublishUsage(
            LlmCompletionRequest request,
            LlmRoleRouteSnapshot route,
            LlmExecutionMode capturedMode,
            bool streaming,
            LlmStreamChunk chunk,
            bool success,
            int streamedCompletionChars,
            string lastSeenModel)
        {
            bool chunkHasServerUsage =
                chunk != null &&
                ((chunk.PromptTokens ?? 0) > 0 ||
                 (chunk.CompletionTokens ?? 0) > 0 ||
                 (chunk.TotalTokens ?? 0) > 0 ||
                 chunk.CacheReadTokens > 0 ||
                 chunk.CacheWriteTokens > 0);
            if (chunkHasServerUsage)
            {
                CoreAiApiUsage.Record(endpoint: route.EndpointId,
                    model: string.IsNullOrEmpty(value: lastSeenModel) ? route.Model : lastSeenModel,
                    trace: request?.TraceId,
                    input: chunk.PromptTokens,
                    output: chunk.CompletionTokens, reasoning: chunk.ReasoningTokens, cacheRead: chunk.CacheReadTokens,
                    cacheWrite: chunk.CacheWriteTokens,
                    contextWindowTokens: request?.ContextWindowTokens, pricingHost: route.PricingHost, local: route.IsLocal);
                _usageReportedPublisher?.Publish(message: new LlmUsageReported(
                    traceId: request?.TraceId,
                    roleId: request?.AgentRoleId,
                    routingProfileId: request?.RoutingProfileId,
                    executionMode: capturedMode,
                    model: chunk.Model,
                    promptTokens: chunk.PromptTokens,
                    completionTokens: chunk.CompletionTokens,
                    totalTokens: chunk.TotalTokens,
                    streaming: streaming,
                    success: success,
                    cacheReadTokens: chunk.CacheReadTokens,
                    cacheWriteTokens: chunk.CacheWriteTokens,
                    reasoningTokens: chunk.ReasoningTokens));
                return;
            }

            // WHY: streaming backends without `usage` on the final chunk (LM Studio commonly omits it
            // even when include_usage is requested) previously published nothing — Token Budget stayed 0.
            if (!success ||
                !TryEstimateUsage(request: request, completionChars: streamedCompletionChars,
                    promptTokens: out int? promptTokens, completionTokens: out int? completionTokens,
                    totalTokens: out int? totalTokens))
                return;

            _usageReportedPublisher?.Publish(message: new LlmUsageReported(
                traceId: request?.TraceId,
                roleId: request?.AgentRoleId,
                routingProfileId: request?.RoutingProfileId,
                executionMode: capturedMode,
                model: lastSeenModel,
                promptTokens: promptTokens,
                completionTokens: completionTokens,
                totalTokens: totalTokens,
                streaming: streaming,
                success: true));
        }

        /// <summary>
        /// Estimates token usage from request/response character counts when the server reported none.
        /// Uses the project-wide ~4 chars/token heuristic (see CalibratingTokenEstimator's Latin weight).
        /// </summary>
        // TODO: LlmUsageReported has no "estimated" flag (Core messaging model is outside this change's
        // scope); add one so budget UIs can badge estimated numbers as approximate.
        private static bool TryEstimateUsage(
            LlmCompletionRequest request,
            int completionChars,
            out int? promptTokens,
            out int? completionTokens,
            out int? totalTokens)
        {
            int promptChars = 0;
            if (request != null)
            {
                promptChars += request.SystemPrompt?.Length ?? 0;
                promptChars += request.UserPayload?.Length ?? 0;
                if (request.ChatHistory != null)
                    foreach (Microsoft.Extensions.AI.ChatMessage message in request.ChatHistory)
                        promptChars += message?.Text?.Length ?? 0;
            }

            int prompt = EstimateTokensFromChars(chars: promptChars);
            int completion = EstimateTokensFromChars(chars: completionChars);
            if (prompt <= 0 && completion <= 0)
            {
                promptTokens = null;
                completionTokens = null;
                totalTokens = null;
                return false;
            }

            promptTokens = prompt;
            completionTokens = completion;
            totalTokens = prompt + completion;
            return true;
        }

        private static int EstimateTokensFromChars(int chars)
        {
            const int estimatedCharsPerToken = 4;
            return chars <= 0
                ? 0
                : Math.Max(val1: 1, val2: (chars + estimatedCharsPerToken - 1) / estimatedCharsPerToken);
        }

        /// <summary>
        /// Failures that describe the ENDPOINT rather than one request: a key the provider no longer accepts,
        /// an account that cannot pay, a backend that does not answer. Only these reach route health.
        /// </summary>
        private static bool IsEndpointLevelFailure(LlmErrorCode errorCode)
        {
            return errorCode == LlmErrorCode.AuthExpired ||
                   errorCode == LlmErrorCode.PaymentRequired ||
                   errorCode == LlmErrorCode.BackendUnavailable;
        }

        private static string DescribeInner(ILlmClient inner)
        {
            if (inner == null) return "?";

#if COREAI_LLM
            if (inner is OpenAiChatLlmClient) return "OpenAiHttp";

            if (inner is ServerManagedLlmClient) return "ServerManagedApi";
#endif
            if (inner is StubLlmClient) return "Stub";

            if (inner is ClientLimitedLlmClientDecorator limited)
                return "ClientLimited/" + DescribeInner(inner: limited.Inner);

            return inner.GetType().Name;
        }
    }
}
