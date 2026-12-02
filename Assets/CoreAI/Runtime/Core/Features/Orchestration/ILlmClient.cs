using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// Stable error category for LLM failures that UI, retry policies, and backend integrations can handle without parsing strings.
    /// </summary>
    public enum LlmErrorCode
    {
        /// <summary>No error was reported.</summary>
        None = 0,

        /// <summary>The request exceeded its timeout.</summary>
        Timeout = 1,

        /// <summary>The caller cancelled the request.</summary>
        Cancelled = 2,

        /// <summary>The provider returned no usable content.</summary>
        EmptyResponse = 3,

        /// <summary>Authorization failed or the token has expired.</summary>
        AuthExpired = 4,

        /// <summary>The backend or local limiter rejected the request because quota was exhausted.</summary>
        QuotaExceeded = 5,

        /// <summary>The provider or backend rate limited the request.</summary>
        RateLimited = 6,

        /// <summary>The provider or backend is unavailable.</summary>
        BackendUnavailable = 7,

        /// <summary>The request was malformed or rejected by validation.</summary>
        InvalidRequest = 8,

        /// <summary>
        /// The provider returned an error that does not fit a more specific category.
        /// <para>
        /// Treated as TRANSIENT by the retry/fallback decorators, so a failure that a replay can never
        /// fix must not land here — see <see cref="PermanentProviderError"/> and
        /// <see cref="PaymentRequired"/>.
        /// </para>
        /// </summary>
        ProviderError = 9,

        /// <summary>Routing could not resolve a usable backend.</summary>
        RoutingError = 10,

        /// <summary>The request exceeded the model or provider context window.</summary>
        ContextLengthExceeded = 11,

        /// <summary>
        /// The provider account cannot pay for the request (HTTP 402): credits or balance are exhausted.
        /// Replaying the identical request with the identical credentials returns the identical answer,
        /// so this is never retried and never used to switch backends.
        /// </summary>
        PaymentRequired = 12,

        /// <summary>
        /// The provider refused the request permanently and no more specific category applies
        /// (an unclassified 4xx). Same-request replay is pointless, so it is never retried.
        /// </summary>
        PermanentProviderError = 13,

        /// <summary>
        /// A LOCAL client-side cap rejected the request before it left the process: the
        /// <c>ClientLimited</c> per-session request budget or its prompt-size cap. Neither the account
        /// quota (<see cref="QuotaExceeded"/>) nor a provider rate limit (<see cref="RateLimited"/>) is
        /// involved — the backend was never asked. Never retried, never used to switch backends.
        /// </summary>
        ClientLimitExceeded = 14,

        /// <summary>
        /// The configured backend cannot run in this build: the host selected an LLM mode whose module is not
        /// compiled in (for example an HTTP API without the <c>COREAI_LLM</c> scripting define). A configuration
        /// fault, not a provider fault: the request never left the process, a replay returns the same answer,
        /// and the error text names the fix. Never retried, never used to switch backends.
        /// </summary>
        NotConfigured = 15,

        /// <summary>The model used the allowed tool-call rounds without completing the turn.</summary>
        ToolLoopLimit = 16,

        /// <summary>The provider rejected the completed tool results for length and the tool loop could not continue.</summary>
        ToolResultDeliveryFailed = 17
    }

    /// <summary>Identifies the budget that expired without parsing provider error text.</summary>
    public enum LlmTimeoutKind
    {
        /// <summary>No specific timeout budget was recorded.</summary>
        None = 0,

        /// <summary>The total request deadline expired.</summary>
        TotalDeadline = 1,

        /// <summary>The provider produced no generation delta during the response-wait window.</summary>
        ResponseWait = 2,

        /// <summary>The transport timed out independently of generation budgets.</summary>
        Transport = 3
    }

    /// <summary>
    /// Exception type used by LLM adapters to preserve structured failure details across abstraction layers.
    /// </summary>
    public sealed class LlmClientException : Exception
    {
        /// <summary>Creates an exception with structured LLM failure metadata.</summary>
        public LlmClientException(
            string message,
            LlmErrorCode errorCode = LlmErrorCode.ProviderError,
            int? httpStatus = null,
            int? retryAfterSeconds = null,
            string providerErrorBody = null)
            : this(message: message, errorCode: errorCode, timeoutKind: LlmTimeoutKind.None, httpStatus: httpStatus,
                retryAfterSeconds: retryAfterSeconds, providerErrorBody: providerErrorBody)
        {
        }

        /// <summary>Creates an exception with an explicitly identified timeout budget.</summary>
        public LlmClientException(
            string message,
            LlmErrorCode errorCode,
            LlmTimeoutKind timeoutKind,
            int? httpStatus = null,
            int? retryAfterSeconds = null,
            string providerErrorBody = null)
            : base(message: message ?? "")
        {
            ErrorCode = errorCode;
            TimeoutKind = timeoutKind;
            HttpStatus = httpStatus;
            RetryAfterSeconds = retryAfterSeconds;
            ProviderErrorBody = providerErrorBody ?? "";
        }

        internal LlmClientException(LlmClientException cause, LlmErrorCode errorCode)
            : base(message: cause.Message, innerException: cause)
        {
            ErrorCode = errorCode;
            TimeoutKind = cause.TimeoutKind;
            HttpStatus = cause.HttpStatus;
            RetryAfterSeconds = cause.RetryAfterSeconds;
            ProviderErrorBody = cause.ProviderErrorBody;
            IsLocalEndpoint = cause.IsLocalEndpoint;
        }

        /// <summary>The budget that expired, when known.</summary>
        public LlmTimeoutKind TimeoutKind { get; }

        /// <summary>Stable failure category.</summary>
        public LlmErrorCode ErrorCode { get; }

        /// <summary>HTTP status code when the failure came from an HTTP transport.</summary>
        public int? HttpStatus { get; }

        /// <summary>Provider hint for when the request may be retried.</summary>
        public int? RetryAfterSeconds { get; }

        /// <summary>Raw provider error body, intended for diagnostics only.</summary>
        public string ProviderErrorBody { get; }

        internal bool IsLocalEndpoint { get; set; }
    }

    /// <summary>
    /// Raised when the chat/orchestrator layer cancels the request due to <see cref="ICoreAISettings.LlmRequestTimeoutSeconds"/>
    /// while the caller's own <see cref="CancellationToken"/> was not cancelled (library timeout, not user stop).
    /// Inherits <see cref="OperationCanceledException"/> so existing cancellation handlers still run; use
    /// <c>is LlmOperationTimeoutException</c> or <see cref="Messaging.LlmRequestCompleted"/> <c>ErrorCode</c> to distinguish.
    /// </summary>
    public sealed class LlmOperationTimeoutException : OperationCanceledException
    {
        public LlmOperationTimeoutException()
            : base(message: "LLM request timed out.")
        {
        }
    }

    /// <summary>
    /// The one rule every layer uses to tell a library timeout from a cancellation.
    /// <list type="number">
    /// <item>The caller's own token was cancelled: <see cref="LlmErrorCode.Cancelled"/>, whatever the
    /// exception is - an <see cref="OperationCanceledException"/>, a library timeout, a typed
    /// <see cref="LlmClientException"/> or an untyped transport fault. The caller asked to stop; whatever the
    /// pipeline reported while stopping is the stop, for the user-facing code, the completion metric and the
    /// circuit breaker alike. Endpoint health is the one consumer that still looks at the fault itself: a
    /// permanent refusal that raced the cancel is found through <see cref="FindClientException"/>.</item>
    /// <item>An <see cref="LlmOperationTimeoutException"/> (also inside an <see cref="AggregateException"/>):
    /// <see cref="LlmErrorCode.Timeout"/>. The library raises that type only when its own deadline fired
    /// while the caller's token was alive.</item>
    /// <item>Any other <see cref="OperationCanceledException"/> (also inside an <see cref="AggregateException"/>):
    /// <see cref="LlmErrorCode.Cancelled"/> - someone other than the caller stopped the work
    /// (<c>CoreAi.StopAgent</c>, a cancellation scope, a disposed orchestrator). It is not a timeout, and it
    /// must not be presented as one.</item>
    /// <item>Anything else while the caller is alive: <see cref="LlmErrorCode.None"/> - a failure the layer
    /// classifies by its own means (the typed code of an <see cref="LlmClientException"/>, or a provider error).</item>
    /// </list>
    /// </summary>
    public static class LlmCancellation
    {
        /// <summary>Error text every layer uses for a failure it reports as the caller's cancellation.</summary>
        public const string CancelledErrorText = "cancelled";

        /// <summary>
        /// Classifies <paramref name="exception"/> against the caller's token (see the class summary). Returns
        /// <see cref="LlmErrorCode.None"/> only while the caller is alive and the exception is neither a timeout
        /// nor a cancellation.
        /// </summary>
        public static LlmErrorCode Classify(Exception exception, CancellationToken callerToken)
        {
            // WHY no look at the exception once the caller has cancelled: a transport that is being torn down
            // reports the fallout (a disposed socket, an aborted request, a timer that raced the stop), not the
            // cause. Reading the fault instead of the token made the layers disagree - one presented a
            // provider error, the next counted an outage, a third retried - about a request nobody was
            // waiting for.
            if (callerToken.IsCancellationRequested) return LlmErrorCode.Cancelled;

            if (exception == null) return LlmErrorCode.None;

            if (FindTimeout(exception: exception) != null) return LlmErrorCode.Timeout;

            // WHY the InnerException chain is NOT walked here: while the token is alive, a transport error
            // with a nested TaskCanceledException is a failure, and reading it as a stop hid real outages.
            return IsCancellationLike(exception: exception) ? LlmErrorCode.Cancelled : LlmErrorCode.None;
        }

        /// <summary>
        /// The <see cref="OperationCanceledException"/> a layer raises for a fault it observed after the caller
        /// cancelled: the caller's cancellation, with the fault attached as <see cref="Exception.InnerException"/>
        /// so diagnostics and endpoint health (<see cref="FindClientException"/>) can still see what happened.
        /// </summary>
        /// <param name="fault">The exception the inner layer raised.</param>
        /// <param name="callerToken">The caller's (cancelled) token.</param>
        /// <param name="source">What failed, for the message: "the primary", "the committed stream".</param>
        public static OperationCanceledException WrapAsCancellation(
            Exception fault,
            CancellationToken callerToken,
            string source)
        {
            return new OperationCanceledException(
                message:
                $"The request was cancelled by the caller; {source} then failed with {fault?.GetType().Name ?? "an unknown fault"}.",
                innerException: fault,
                token: callerToken);
        }

        /// <summary>Retains transport failures even when caller cancellation wraps the provider exception.</summary>
        public static bool IsTransportFailure(Exception exception)
        {
            LlmClientException provider = FindClientException(exception: exception);
            if (provider != null && provider.ErrorCode != LlmErrorCode.Cancelled &&
                provider.ErrorCode != LlmErrorCode.EmptyResponse &&
                provider.TimeoutKind != LlmTimeoutKind.TotalDeadline) return true;
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is System.IO.IOException || current is System.Net.Http.HttpRequestException) return true;
                if (current is AggregateException aggregate)
                    foreach (Exception inner in aggregate.InnerExceptions)
                        if (IsTransportFailure(exception: inner))
                            return true;
            }

            return false;
        }

        /// <summary>
        /// The first <see cref="LlmClientException"/> carried by <paramref name="exception"/>: the exception
        /// itself, its <see cref="Exception.InnerException"/> chain, or the members of an
        /// <see cref="AggregateException"/>; <c>null</c> when there is none.
        /// <para>
        /// WHY the chain is walked here, unlike in <see cref="Classify(Exception, CancellationToken)"/>: this is
        /// for endpoint health, not for the caller. A layer that turned a post-cancel fault into
        /// <see cref="OperationCanceledException"/> (<see cref="WrapAsCancellation"/>) keeps the refusal
        /// attached, and an expired key or an exhausted balance is a fact about the endpoint whether or not the
        /// caller was still listening.
        /// </para>
        /// </summary>
        public static LlmClientException FindClientException(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is LlmClientException typed) return typed;

                if (current is AggregateException aggregate)
                    foreach (Exception inner in aggregate.InnerExceptions)
                    {
                        LlmClientException found = FindClientException(exception: inner);
                        if (found != null) return found;
                    }
            }

            return null;
        }

        /// <summary>
        /// <see cref="Classify(Exception, CancellationToken)"/> for a host that runs its OWN deadline on a separate
        /// token: a cancellation observed while <paramref name="deadlineToken"/> had fired and
        /// <paramref name="callerToken"/> was still alive is that host's timeout, not a stop.
        /// <para>
        /// WHY a separate token: a deadline armed on the caller's own token (<c>CancelAfter</c> on the token handed
        /// to a turn) is indistinguishable from a stop - by the time anyone looks, the token is simply cancelled.
        /// Keep the deadline apart and pass both, or raise <see cref="LlmOperationTimeoutException"/> yourself.
        /// </para>
        /// </summary>
        public static LlmErrorCode Classify(
            Exception exception,
            CancellationToken callerToken,
            CancellationToken deadlineToken)
        {
            return ApplyDeadline(code: Classify(exception: exception, callerToken: callerToken),
                callerToken: callerToken, deadlineToken: deadlineToken);
        }

        /// <summary>
        /// The rule of <see cref="Classify(Exception, CancellationToken)"/> for a failure reported as DATA - the
        /// code of a failed result or of a terminal chunk: once the caller's token is cancelled, every failure
        /// code is <see cref="LlmErrorCode.Cancelled"/>; while the caller is alive the code passes through
        /// unchanged. <see cref="LlmErrorCode.None"/> means "no failure" and always passes through.
        /// <para>
        /// WHY the same rule as for a thrown fault: a pipeline that is being torn down reports the stop either
        /// way, and a returned provider error that kept its code while the thrown one read as the stop showed
        /// one user action as two different outcomes. A layer that rewrites the code reissues the item with
        /// <see cref="CancelledErrorText"/> through <c>WithError</c>; endpoint health keeps judging the code the
        /// endpoint itself reported, before the rewrite.
        /// </para>
        /// </summary>
        public static LlmErrorCode ClassifyCode(LlmErrorCode code, CancellationToken callerToken)
        {
            return code != LlmErrorCode.None && callerToken.IsCancellationRequested
                ? LlmErrorCode.Cancelled
                : code;
        }

        /// <summary>
        /// True when a failure reported as data (a failed result, an error chunk) whose own code is
        /// <paramref name="reported"/> must reach the caller as the caller's cancellation and does not already
        /// say so: <see cref="ClassifyCode(LlmErrorCode, CancellationToken)"/>, with a failure that carries no
        /// code read as the <see cref="LlmErrorCode.ProviderError"/> every layer takes it for. Call it only for
        /// an item that failed.
        /// </summary>
        internal static bool IsReportedCallerStop(LlmErrorCode reported, CancellationToken callerToken)
        {
            LlmErrorCode failure = reported == LlmErrorCode.None ? LlmErrorCode.ProviderError : reported;
            return reported != LlmErrorCode.Cancelled &&
                   ClassifyCode(code: failure, callerToken: callerToken) == LlmErrorCode.Cancelled;
        }

        /// <summary>
        /// <see cref="ClassifyCode(LlmErrorCode, CancellationToken)"/> with a separate host deadline, by the same
        /// rule as <see cref="Classify(Exception, CancellationToken, CancellationToken)"/>: a caller that cancelled
        /// owns every failure, and a <see cref="LlmErrorCode.Cancelled"/> seen while only the deadline fired is
        /// that deadline's <see cref="LlmErrorCode.Timeout"/>.
        /// </summary>
        public static LlmErrorCode ClassifyCode(
            LlmErrorCode code,
            CancellationToken callerToken,
            CancellationToken deadlineToken)
        {
            return ApplyDeadline(code: ClassifyCode(code: code, callerToken: callerToken), callerToken: callerToken,
                deadlineToken: deadlineToken);
        }

        private static LlmErrorCode ApplyDeadline(
            LlmErrorCode code,
            CancellationToken callerToken,
            CancellationToken deadlineToken)
        {
            return code == LlmErrorCode.Cancelled &&
                   deadlineToken.IsCancellationRequested &&
                   !callerToken.IsCancellationRequested
                ? LlmErrorCode.Timeout
                : code;
        }

        /// <summary>True when <see cref="Classify(Exception, CancellationToken)"/> reports <see cref="LlmErrorCode.Timeout"/>.</summary>
        public static bool IsTimeout(Exception exception, CancellationToken callerToken)
        {
            return Classify(exception: exception, callerToken: callerToken) == LlmErrorCode.Timeout;
        }

        /// <summary>
        /// True when <see cref="Classify(Exception, CancellationToken)"/> reports <see cref="LlmErrorCode.Cancelled"/>: the work was
        /// stopped on purpose and must be neither retried nor presented as "the service is not responding".
        /// </summary>
        public static bool IsCancellation(Exception exception, CancellationToken callerToken)
        {
            return Classify(exception: exception, callerToken: callerToken) == LlmErrorCode.Cancelled;
        }

        /// <summary>
        /// The <see cref="LlmOperationTimeoutException"/> carried by <paramref name="exception"/> directly or
        /// inside an <see cref="AggregateException"/>; <c>null</c> when there is none.
        /// </summary>
        public static LlmOperationTimeoutException FindTimeout(Exception exception)
        {
            switch (exception)
            {
                case LlmOperationTimeoutException typed:
                    return typed;
                case AggregateException aggregate:
                    foreach (Exception inner in aggregate.InnerExceptions)
                    {
                        LlmOperationTimeoutException found = FindTimeout(exception: inner);
                        if (found != null) return found;
                    }

                    return null;
                default:
                    return null;
            }
        }

        private static bool IsCancellationLike(Exception exception)
        {
            switch (exception)
            {
                case OperationCanceledException:
                    return true;
                case AggregateException aggregate:
                    foreach (Exception inner in aggregate.InnerExceptions)
                        if (IsCancellationLike(exception: inner))
                            return true;

                    return false;
                default:
                    return false;
            }
        }
    }

    /// <summary>Request-local transport evidence; each retry or tool round resets the previous response.</summary>
    public sealed class LlmProviderResponseState
    {
        /// <summary>MEAI request option carrying this observer without adding a model-visible field.</summary>
        public const string MetadataKey = "coreai.provider_response_state";

        private int _responseObserved;
        private int _retrySuppressed;
        private int _timeoutKind;

        /// <summary>True once the current provider attempt opened successfully or produced output.</summary>
        public bool ResponseObserved => Volatile.Read(location: ref _responseObserved) != 0;

        /// <summary>Starts an attempt without inheriting an earlier attempt's HTTP-success evidence.</summary>
        public void ResetAttempt()
        {
            Volatile.Write(location: ref _responseObserved, value: 0);
            Volatile.Write(location: ref _retrySuppressed, value: 0);
            Volatile.Write(location: ref _timeoutKind, value: 0);
        }

        /// <summary>True when the request's own deadline expired and replay would restart its budget.</summary>
        public bool RetrySuppressed => Volatile.Read(location: ref _retrySuppressed) != 0;

        /// <summary>Preserves deadline expiry across adapters that translate exceptions into terminal chunks.</summary>
        public void SuppressRetries()
        {
            Volatile.Write(location: ref _retrySuppressed, value: 1);
        }

        /// <summary>The expired request budget, retained when adapters map exceptions into chunks.</summary>
        public LlmTimeoutKind TimeoutKind => (LlmTimeoutKind)Volatile.Read(location: ref _timeoutKind);

        /// <summary>Records the budget that ended the current provider attempt.</summary>
        public void RecordTimeout(LlmTimeoutKind kind)
        {
            Volatile.Write(location: ref _timeoutKind, value: (int)kind);
        }

        /// <summary>Records a successful response or generated delta on this attempt.</summary>
        public void RecordResponse()
        {
            Volatile.Write(location: ref _responseObserved, value: 1);
        }
    }

    /// <summary>Declaration-only provider tools captured for one admitted role request.</summary>
    public sealed class LlmToolSchemaSnapshot
    {
        /// <summary>Copies the ordered provider declarations and their JSON schemas.</summary>
        public LlmToolSchemaSnapshot(IReadOnlyList<Microsoft.Extensions.AI.AIFunctionDeclaration> declarations,
            LlmToolChoiceMode toolMode, string requiredToolName = "")
        {
            if (declarations == null) throw new ArgumentNullException(nameof(declarations));
            Microsoft.Extensions.AI.AIFunctionDeclaration[] copy =
                new Microsoft.Extensions.AI.AIFunctionDeclaration[declarations.Count];
            ILlmTool[] budgetTools = new ILlmTool[copy.Length];
            for (int index = 0; index < copy.Length; index++)
            {
                Microsoft.Extensions.AI.AIFunctionDeclaration declaration = declarations[index];
                copy[index] = Microsoft.Extensions.AI.AIFunctionFactory.CreateDeclaration(
                    declaration.Name, declaration.Description, declaration.JsonSchema.Clone(),
                    declaration.ReturnJsonSchema?.Clone());
                budgetTools[index] = new DeclarationMetadata(copy[index]);
            }
            Declarations = Array.AsReadOnly(copy);
            BudgetTools = Array.AsReadOnly(budgetTools);
            ToolMode = toolMode;
            RequiredToolName = requiredToolName ?? "";
        }

        /// <summary>Ordered, detached provider declarations. An empty list is an explicit tool-free request.</summary>
        public IReadOnlyList<Microsoft.Extensions.AI.AIFunctionDeclaration> Declarations { get; }

        /// <summary>The originating request's tool selection mode.</summary>
        public LlmToolChoiceMode ToolMode { get; }

        /// <summary>The originating request's required tool name, if any.</summary>
        public string RequiredToolName { get; }

        internal IReadOnlyList<ILlmTool> BudgetTools { get; }

        private sealed class DeclarationMetadata : ILlmTool
        {
            internal DeclarationMetadata(Microsoft.Extensions.AI.AIFunctionDeclaration declaration)
            {
                Name = declaration.Name;
                Description = declaration.Description;
                ParametersSchema = declaration.JsonSchema.GetRawText();
            }

            public string Name { get; }
            public string Description { get; }
            public string ParametersSchema { get; }
            public bool AllowDuplicates => false;
        }
    }

    /// <summary>Input for one <see cref="ILlmClient.CompleteAsync"/> call: role, prompts, tracing.</summary>
    public sealed class LlmCompletionRequest
    {
        /// <summary>Chat-message metadata that marks the start of the request's volatile prompt tail.</summary>
        public const string VolatilePromptKey = "coreai.prompt.volatile";

        /// <summary>Endpoint captured by routing for usage attribution.</summary>
        public string ResolvedEndpointId { get; set; } = "";

        public string ResolvedModel { get; set; } = "";

        /// <summary>Optional request-local provider response observer for diagnostics and benchmark attribution.</summary>
        public LlmProviderResponseState ProviderResponseState { get; set; }

        /// <summary>Stable actor id admitted for this request.</summary>
        public string ActorId { get; set; } = "";

        /// <summary>Role id for backend routing and system prompt selection.</summary>
        public string AgentRoleId { get; set; } = "";

        internal string RoutingRoleId { get; set; }

        internal string EffectiveRoutingRoleId => RoutingRoleId ?? AgentRoleId;

        /// <summary>System instruction for the model.</summary>
        public string SystemPrompt { get; set; } = "";

        /// <summary>
        /// Names in <see cref="Tools"/> that only this request carries (Team controls, a host's per-request tools); they
        /// render after the role's tools (<see cref="AiToolOrder.Of"/>), so they never move the shared start.
        /// </summary>
        public IReadOnlyList<string> RequestToolNames { get; set; } = System.Array.Empty<string>();

        /// <summary>What the requesting agent may call (<see cref="ILlmToolCallGate"/>); null lets every tool run.</summary>
        public ILlmToolCallGate ToolCallGate { get; set; }

        internal SubAgents.LeadModVerification ModVerification { get; set; }
        /// <summary>Active sub-agent allowance. Budget-aware adapters reserve before each provider dispatch.</summary>
        public SubAgents.SubAgentTokenBudget SubAgentTokenBudget { get; internal set; }
        internal bool ReviewModErrors { get; set; }

        /// <summary>Optional user-facing payload when <see cref="ChatHistory"/> is absent or supplementary.</summary>
        public string UserPayload { get; set; } = "";

        /// <summary>Optional MEAI chat history.</summary>
        public IList<Microsoft.Extensions.AI.ChatMessage> ChatHistory { get; set; }

        /// <summary>
        /// Optional files attached to the current user turn. When non-empty, the client builds the current-turn
        /// user message via <see cref="AiUserMessageBuilder.BuildUserMessage"/> (image parts for vision models,
        /// inlined text blocks for every model) instead of wrapping <see cref="UserPayload"/> as plain text.
        /// <c>null</c>/empty/all-null preserves the legacy plain-text path. The list and the bytes are read on every
        /// request built from this object, never copied.
        /// </summary>
        public IReadOnlyList<AiAttachment> Attachments { get; set; }

        /// <summary>End-to-end trace id (orchestrator / LLM decorator / command router).</summary>
        public string TraceId { get; set; } = "";

        /// <summary>
        /// Stable idempotency token for this logical turn (HTTP <c>Idempotency-Key</c>).
        /// Leave empty to auto-assign once per request object; preserved across decorator retries.
        /// </summary>
        public string IdempotencyKey { get; set; } = "";

        /// <summary>Short backend label after role routing (LLM logs).</summary>
        public string RoutingProfileId { get; set; } = "";

        internal LlmRoleRouteSnapshot CapturedRoute { get; set; }

        /// <summary>Context budget in tokens (default 128K; routing may override).</summary>
        public int ContextWindowTokens { get; set; } = CoreAISettings.DefaultContextWindowTokens;

        /// <summary>Estimator for tool result delivery on this request.</summary>
        public ITokenEstimator ToolLoopTokenEstimator { get; set; }

        /// <summary>Optional max completion tokens for the model.</summary>
        public int? MaxOutputTokens { get; set; }

        /// <summary>
        /// Optional per-request cap on tool-call roundtrips (iterations of LLM call + tool batch).
        /// <c>null</c> = inherit the global <see cref="ICoreAISettings.MaxToolCallRoundtrips"/>;
        /// <c>0</c> = UNLIMITED (no safety valve — e.g. a free-build visual scene that emits many spawns);
        /// any positive value caps the loop at that many roundtrips.
        /// </summary>
        public int? MaxToolCallRoundtrips { get; set; }

        /// <summary>
        /// Temperature.
        /// </summary>
        public float Temperature { get; set; } = 0.1f;

        /// <summary>
        /// When <c>true</c>, <see cref="Temperature"/> is passed to backends (MEAI / HTTP). When <c>false</c>,
        /// temperature is omitted so providers and LLMUnity use their defaults.
        /// </summary>
        public bool SendTemperature { get; set; }

        /// <summary>Explicit per-call or per-agent temperature, before endpoint defaults.</summary>
        public float? TemperatureOverride { get; set; }

        /// <summary>Whether the legacy Temperature value is a global fallback below endpoint defaults.</summary>
        public bool TemperatureIsFallback { get; set; }

        /// <summary>Reasoning controls inherited from the call or agent.</summary>
        public LlmReasoningOptions? Reasoning { get; set; }

        /// <summary>Thinking override from the route that will serve this request, if configured.</summary>
        public LlmReasoningEffort RouteReasoningEffort { get; set; }

        /// <summary>Sampling controls inherited from the call or agent.</summary>
        public LlmSamplingOptions Sampling { get; set; }

        /// <summary>Effective request effort resolved by the selected endpoint.</summary>
        public LlmReasoningEffort EffectiveReasoningEffort { get; set; }

        /// <summary>Effective reasoning wire format resolved by the selected endpoint.</summary>
        public LlmReasoningDialect EffectiveReasoningDialect { get; set; }

        /// <summary>Effective temperature sent to the selected endpoint.</summary>
        public float? EffectiveTemperature { get; set; }

        /// <summary>Effective output token cap; null means no cap is sent.</summary>
        public int? EffectiveMaxOutputTokens { get; set; }

        /// <summary>Tools exposed to the model for this request.</summary>
        public IReadOnlyList<ILlmTool> Tools { get; set; }

        /// <summary>Optional per-request allowlist of tool names after orchestrator filtering.</summary>
        public IReadOnlyList<string> AllowedToolNames { get; set; }

        /// <summary>Allow the same tool with identical args back-to-back; <c>null</c> defers to global settings.</summary>
        public bool? AllowDuplicateToolCalls { get; set; }

        /// <summary>
        /// How the LLM backend should treat tool selection for this request.
        /// <see cref="LlmToolChoiceMode.Auto"/> = provider default (model decides).
        /// Adapters in the Unity layer translate this to <c>ChatOptions.ToolMode</c>
        /// (Microsoft.Extensions.AI) or to the equivalent provider-native field.
        /// </summary>
        public LlmToolChoiceMode ForcedToolMode { get; set; } = LlmToolChoiceMode.Auto;

        /// <summary>When tool choice is None, keep filtered declarations in the provider payload.</summary>
        internal bool PreserveToolDefinitions { get; set; }

        /// <summary>Observes the normal request's first admitted provider tool declarations.</summary>
        public Action<LlmToolSchemaSnapshot> ToolSchemaCaptured { get; set; }

        /// <summary>Replays the supplied declarations with tool execution disabled.</summary>
        public LlmToolSchemaSnapshot ToolSchemaOverride { get; set; }

        internal LlmToolChoiceMode EffectiveToolMode => ToolSchemaOverride == null
            ? ForcedToolMode : LlmToolChoiceMode.None;

        /// <summary>
        /// With <see cref="ForcedToolMode"/> = <see cref="LlmToolChoiceMode.None"/>: still send the definitions of
        /// <see cref="Tools"/> (with the provider's "no tool calls" choice) instead of leaving them out. The
        /// orchestrator's summarizing request sets it, so its prompt starts with the same tool list as the
        /// conversation's own requests and the provider can serve that prefix from its cache. A client that cannot
        /// keep the definitions leaves them out, as for any tools-off request; nothing is executed either way.
        /// </summary>
        public bool KeepToolDefinitions { get; set; }

        /// <summary>
        /// Share of <see cref="ContextWindowTokens"/> one roundtrip of the request's tool loop may reach before the loop
        /// compacts its older tool exchanges; 0 uses <see cref="ICoreAISettings.ConversationCompactionTriggerRatio"/>.
        /// The orchestrator sets the role's own.
        /// </summary>
        public float CompactionTriggerRatio { get; set; }

        /// <summary>
        /// False when the role compacts nothing automatically (<see cref="AgentMemoryPolicy.RoleMemoryConfig.UseLlmContextCompaction"/>):
        /// the tool loop then trims at its threshold instead of summarizing.
        /// </summary>
        public bool AutoCompaction { get; set; } = true;

        /// <summary>
        /// Tool name to require when <see cref="ForcedToolMode"/> is
        /// <see cref="LlmToolChoiceMode.RequireSpecific"/>. Must match an <see cref="ILlmTool.Name"/>
        /// in <see cref="Tools"/>. Ignored for other modes.
        /// </summary>
        public string RequiredToolName { get; set; } = "";

        /// <summary>
        /// Opt-in: interpret the assistant's PROSE as tool calls even on an endpoint that advertises a
        /// native tool channel. Default (<c>null</c>/<c>false</c>) does not interpret it.
        /// <para>
        /// The safe default is the whole point. Parsing prose means acting on what the model SAID instead
        /// of on the channel it said it through, and a tutor explaining JSON — the everyday job of a
        /// programming teacher — writes objects that look exactly like a tool call. The framework would
        /// execute the example instead of showing it. Where a native channel exists, calls arrive on it
        /// and the text needs no interpretation at all.
        /// </para>
        /// <para>
        /// Set it to <c>true</c> only for an endpoint you have OBSERVED advertising native tool calling and
        /// then answering with JSON in the text (proxies in front of local models do this). The symptom is
        /// a tool that never runs while the reply contains its call. Nothing in the runtime sets it.
        /// </para>
        /// </summary>
        public bool? AllowTextShapedToolCallsOnNativeEndpoint { get; set; }

        /// <summary>
        /// Optional "still working" signal (from <see cref="AiTaskRequest.Progress"/>): each report re-arms the idle
        /// window of <see cref="CoreAI.Infrastructure.Llm.TimeoutLlmClientDecorator"/>. <c>null</c> keeps the plain deadline.
        /// </summary>
        public LlmRequestProgress Progress { get; set; }

        /// <summary>
        /// Lines the player sends while this request runs (from <see cref="AiTaskRequest.Inbox"/>); <c>null</c> takes
        /// none. Both tool loops append them as user messages after a tool batch's results and before the next model
        /// request, and run one more round when a line is waiting after a final answer.
        /// </summary>
        public LlmTurnInbox Inbox { get; set; }

        /// <summary>
        /// The registry of background tool jobs this request's tools start jobs in; null (the default) runs every tool
        /// in the foreground. Set by the orchestrator together with <see cref="ToolJobOwner"/>.
        /// </summary>
        public ToolJobRegistry ToolJobs { get; set; }

        /// <summary>The agent this request's background jobs belong to (<see cref="AgentSessionMember"/>).</summary>
        public AgentSessionMember ToolJobOwner { get; set; }

        /// <summary>
        /// The journal every HTTP request of this call is recorded in (<see cref="CoreAI.Diagnostics.AgentRequestJournal"/>);
        /// null records nothing. Set by the orchestrator; the host client attaches it to its chat options
        /// (<see cref="CoreAI.Diagnostics.AgentRequestJournalScope.Attach"/>).
        /// </summary>
        public CoreAI.Diagnostics.AgentRequestJournal RequestJournal { get; set; }

        /// <summary>The session member this request runs as, set by the orchestrator whether or not jobs run.</summary>
        public AgentSessionMember AgentMember { get; set; }
    }

    /// <summary>
    /// Diagnostic record describing one tool call observed during an LLM turn.
    /// Captured by the tool-calling cycle (native FunctionCallContent or text-extracted JSON)
    /// regardless of streaming/non-streaming path, so the logging decorator can surface
    /// what tools the model actually invoked. Failure source is captured in <see cref="Success"/>.
    /// </summary>
    public readonly struct LlmToolCallTrace
    {
        /// <summary>Constructs a trace entry for one observed tool call.</summary>
        public LlmToolCallTrace(string name, bool success, double durationMs, string source, string detail = "")
            : this(name: name, success: success, durationMs: durationMs, source: source, detail: detail,
                deliveredDetail: null)
        {
        }

        private LlmToolCallTrace(string name, bool success, double durationMs, string source, string detail,
            string deliveredDetail)
        {
            Name = name ?? "";
            Success = success;
            DurationMs = durationMs;
            Source = source ?? "";
            Detail = detail ?? "";
            DeliveredDetail = deliveredDetail;
        }

        /// <summary>
        /// The name the call was made under: <see cref="ILlmTool.Name"/> for an ordinary tool, the function name
        /// (<c>camera_look</c>) for a function of an <see cref="IAIFunctionsLlmTool"/> wrapper, whose own name
        /// (<c>camera</c>) the provider never sees.
        /// </summary>
        public string Name { get; }

        /// <summary>True if the tool returned a non-error result (no <c>"success":false</c>) and did not throw.</summary>
        public bool Success { get; }

        /// <summary>Wall-clock execution time in milliseconds.</summary>
        public double DurationMs { get; }

        /// <summary>
        /// How this call was discovered: <c>native</c> (FunctionCallContent), <c>text</c> (extracted JSON), or
        /// <c>duplicate</c> / <c>missing</c>; <c>refused</c> when the agent's call-time gate refused it (its
        /// <see cref="Detail"/> is the refusal code).
        /// </summary>
        public string Source { get; }

        /// <summary>Original tool result or execution failure detail for UI and diagnostics.</summary>
        public string Detail { get; }

        internal string DeliveredDetail { get; }

        internal LlmToolCallTrace WithDeliveredDetail(string text)
        {
            return new LlmToolCallTrace(name: Name, success: Success, durationMs: DurationMs, source: Source,
                detail: Detail, deliveredDetail: text);
        }
    }

    /// <summary>Model completion: text, error state, optional usage.</summary>
    public sealed class LlmCompletionResult
    {
        /// <summary>When <c>false</c>, inspect <see cref="Error"/>.</summary>
        public bool Ok { get; set; }

        /// <summary>
        /// Visible assistant answer (or JSON command payload). This is the only completion field that
        /// consumers may display, publish, or append to agent memory/history. Provider reasoning is never
        /// promoted into this field, including when the provider returns empty content.
        /// </summary>
        public string Content { get; set; } = "";

        /// <summary>The final assistant message when <see cref="Content"/> joins several streamed messages.</summary>
        public string FinalAssistantContent { get; set; }

        /// <summary>
        /// Hidden model reasoning for this completion (provider <c>reasoning_content</c> and/or
        /// inline <c>&lt;think&gt;</c> blocks). Empty when the model produced none. Kept separate
        /// from <see cref="Content"/> so hosts can render a collapsible "thinking" section without
        /// polluting the visible answer. Treat this as ephemeral diagnostics: never copy it into
        /// MemoryTool, chat history, generated notes, command payloads, or automatic assistant records.
        /// </summary>
        public string ReasoningContent { get; set; } = "";

        /// <summary>Failure or cancellation message.</summary>
        public string Error { get; set; } = "";

        /// <summary>Stable failure category for UI and retry policies.</summary>
        public LlmErrorCode ErrorCode { get; set; } = LlmErrorCode.None;

        /// <summary>HTTP status code when the failure came from an HTTP backend.</summary>
        public int? HttpStatus { get; set; }

        /// <summary>Provider hint for when the request may be retried.</summary>
        public int? RetryAfterSeconds { get; set; }

        /// <summary>Raw provider error body, intended for diagnostics only.</summary>
        public string ProviderErrorBody { get; set; } = "";

        internal bool IsLocalEndpoint { get; set; }

        /// <summary>Model identifier used by the provider when known.</summary>
        public string Model { get; set; } = "";

        /// <summary>Set from OpenAI-compatible HTTP when the payload includes <c>usage</c>.</summary>
        public int? PromptTokens { get; set; }

        /// <summary>
        /// Prompt tokens of the LAST tool roundtrip only (actual context width), for prompt-size
        /// calibration. <see cref="PromptTokens"/> stays cumulative across the turn so
        /// <c>Prompt + Completion == Total</c> holds for cost telemetry.
        /// </summary>
        public int? LastRoundtripPromptTokens { get; set; }

        /// <summary>Completion tokens from usage (HTTP).</summary>
        public int? CompletionTokens { get; set; }

        /// <summary>Total tokens from usage (HTTP).</summary>
        public int? TotalTokens { get; set; }

        /// <summary>Provider-reported tokens spent on reasoning.</summary>
        public int? ReasoningTokens { get; set; }

        /// <summary>Provider-reported prompt/input tokens read from cache.</summary>
        public int CacheReadTokens { get; set; }

        /// <summary>Provider-reported prompt/input tokens written to cache.</summary>
        public int CacheWriteTokens { get; set; }

        /// <summary>
        /// Tool calls observed during this turn (native + text-extracted, in execution order).
        /// Empty when the model produced only text. Used by <see cref="LoggingLlmClientDecorator"/>
        /// to log <c>tools=[name(ok,12ms),name(fail,4ms)]</c>.
        /// </summary>
        public IReadOnlyList<LlmToolCallTrace> ExecutedToolCalls { get; set; } = Array.Empty<LlmToolCallTrace>();

        /// <summary>
        /// A copy with the failure rewritten to <paramref name="error"/> / <paramref name="errorCode"/>; every
        /// other field is carried over. WHY a copy: an inner client may reuse or cache the instance it returned,
        /// so a decorator that re-classifies a failure must not mutate what it received.
        /// </summary>
        public LlmCompletionResult WithError(string error, LlmErrorCode errorCode)
        {
            return new LlmCompletionResult
            {
                Ok = false,
                Content = Content,
                FinalAssistantContent = FinalAssistantContent,
                ReasoningContent = ReasoningContent,
                Error = error ?? "",
                ErrorCode = errorCode,
                HttpStatus = HttpStatus,
                RetryAfterSeconds = RetryAfterSeconds,
                ProviderErrorBody = ProviderErrorBody,
                IsLocalEndpoint = IsLocalEndpoint,
                Model = Model,
                PromptTokens = PromptTokens,
                LastRoundtripPromptTokens = LastRoundtripPromptTokens,
                CompletionTokens = CompletionTokens,
                TotalTokens = TotalTokens,
                ReasoningTokens = ReasoningTokens,
                CacheReadTokens = CacheReadTokens,
                CacheWriteTokens = CacheWriteTokens,
                ExecutedToolCalls = ExecutedToolCalls
            };
        }
    }

    /// <summary>One streaming chunk: text fragment and completion markers.</summary>
    public sealed class LlmStreamChunk
    {
        /// <summary>
        /// Visible assistant text delta (may be empty on terminal chunks). Consumers build the displayed
        /// and persistable answer from this field only.
        /// </summary>
        public string Text { get; set; } = "";

        /// <summary>
        /// <c>true</c> on the FIRST visible chunk of a NEW assistant message inside one and the same
        /// stream. A single request produces several replies: after every tool round the model starts
        /// speaking anew, while the consumer still sees one continuous stream of chunks.
        /// <para>
        /// Without this marker the consumer has no way to tell "a continuation of the same reply" from
        /// "the next one has started". The price of getting it wrong is visible to the learner: the
        /// accumulator glued the end of one reply directly onto the start of another, and the chat showed
        /// "Check yourself:**Turn complete - waiting for the learner's answer.**" - a colon flush against
        /// a capital letter, two different messages stuck into one.
        /// </para>
        /// <para>
        /// The marker is set on EXACTLY one chunk (the first visible chunk of an iteration, except the
        /// very first one), not on every chunk of a new reply: the consumer must react to it once - a
        /// separator in the accumulator, a new bubble in the UI. Guessing the boundary from punctuation
        /// is not an option: a reply may legitimately end with a colon and legitimately begin with a
        /// lowercase letter.
        /// </para>
        /// </summary>
        public bool StartsNewMessage { get; set; }

        /// <summary>
        /// A completed tool batch precedes any text in this chunk. Streaming adapters that set this marker
        /// for every batch may deliver all tool traces in the terminal chunk.
        /// </summary>
        public bool EndsToolBatch { get; set; }

        /// <summary>
        /// Optional terminal metadata: the complete assistant message after the last tool result.
        /// Use an empty string when there was no such message. Null leaves message selection to the consumer.
        /// </summary>
        public string FinalAssistantContent { get; set; }

        /// <summary>
        /// Hidden reasoning delta (provider <c>reasoning_content</c> or inline <c>&lt;think&gt;</c>
        /// spans). Never part of <see cref="Text"/>: consumers that only read <see cref="Text"/>
        /// keep a clean visible answer, while UIs may accumulate this into an ephemeral "thinking"
        /// section. Never append it to MemoryTool, chat history, generated notes, command payloads,
        /// or automatic assistant records.
        /// </summary>
        public string ReasoningText { get; set; } = "";

        /// <summary><c>true</c> when the stream has finished.</summary>
        public bool IsDone { get; set; }

        /// <summary>Streaming failure text, if any.</summary>
        public string Error { get; set; }

        /// <summary>Stable failure category for UI and retry policies.</summary>
        public LlmErrorCode ErrorCode { get; set; } = LlmErrorCode.None;

        /// <summary>HTTP status code when the failure came from an HTTP backend.</summary>
        public int? HttpStatus { get; set; }

        /// <summary>Sanitized provider details for player presentation and retry classification.</summary>
        public string ProviderErrorBody { get; set; } = "";

        internal bool IsLocalEndpoint { get; set; }

        /// <summary>Provider hint for when the request may be retried.</summary>
        public int? RetryAfterSeconds { get; set; }

        /// <summary>Model identifier used by the provider when known.</summary>
        public string Model { get; set; } = "";

        /// <summary>Usage fields: populated on the final chunk when the backend reports usage.</summary>
        public int? PromptTokens { get; set; }

        /// <summary>
        /// Prompt tokens of the LAST tool roundtrip only (actual context width), for prompt-size
        /// calibration; <see cref="PromptTokens"/> stays cumulative for cost telemetry.
        /// </summary>
        public int? LastRoundtripPromptTokens { get; set; }

        public int? CompletionTokens { get; set; }
        public int? TotalTokens { get; set; }

        /// <summary>Provider-reported tokens spent on reasoning.</summary>
        public int? ReasoningTokens { get; set; }

        /// <summary>Provider-reported prompt/input tokens read from cache.</summary>
        public int CacheReadTokens { get; set; }

        /// <summary>Provider-reported prompt/input tokens written to cache.</summary>
        public int CacheWriteTokens { get; set; }

        /// <summary>
        /// Tool calls executed in this streaming turn (final chunk only). Empty for intermediate
        /// chunks. Mirrors <see cref="LlmCompletionResult.ExecutedToolCalls"/> so the logging
        /// decorator can render the same diagnostic across stream and non-stream paths.
        /// </summary>
        public IReadOnlyList<LlmToolCallTrace> ExecutedToolCalls { get; set; } = Array.Empty<LlmToolCallTrace>();

        /// <summary>
        /// Additive liveness signal: the backend is still generating (e.g. an SSE
        /// <c>generation_progress</c> frame with a whitelisted phase) but has produced no displayable
        /// content yet. Carries no <see cref="Text"/> and no <see cref="ReasoningText"/>: consumers
        /// must not treat it as first content, only as a reason to keep waiting (typing indicator).
        /// Never persisted to history, memory, or notes.
        /// </summary>
        public bool GenerationInProgress { get; set; }

        /// <summary>
        /// Name of the tool whose call the model is composing right now: its arguments are streaming and
        /// nothing displayable arrives meanwhile (a long script, for example). Empty on every other chunk.
        /// Set together with <see cref="GenerationInProgress"/>, so a consumer that knows only the liveness
        /// signal keeps waiting as before. Never persisted to history, memory, or notes.
        /// </summary>
        public string ComposingToolName { get; set; } = "";

        /// <summary>
        /// Argument characters of the tool calls composed so far in the current model response; 0 on every
        /// chunk that is not a composing signal. Starts again from 0 with the next response of the turn.
        /// </summary>
        public int ComposingToolCharacters { get; set; }


        /// <summary>
        /// When <c>true</c> with <see cref="BufferedStreamingNoToolBinding"/>, host UI should show a short
        /// static line from chat config (tool invocation, text-shaped execute, hybrid JSON hold).
        /// </summary>
        public bool BufferedStreamingUseToolProgressHint { get; set; }

        /// <summary>
        /// Whether streaming text is buffered when tool declarations have no runtime binding.
        /// </summary>
        public bool BufferedStreamingNoToolBinding { get; set; }

        /// <summary>
        /// A copy with the failure rewritten to <paramref name="error"/> / <paramref name="errorCode"/>; every
        /// other field is carried over. WHY a copy: the chunk instance may be cached or reused by the inner
        /// client, so a decorator that re-classifies a terminal failure must not mutate what it received.
        /// </summary>
        public LlmStreamChunk WithError(string error, LlmErrorCode errorCode)
        {
            return new LlmStreamChunk
            {
                Text = Text,
                StartsNewMessage = StartsNewMessage,
                EndsToolBatch = EndsToolBatch,
                FinalAssistantContent = FinalAssistantContent,
                ReasoningText = ReasoningText,
                IsDone = IsDone,
                Error = error,
                ErrorCode = errorCode,
                HttpStatus = HttpStatus,
                RetryAfterSeconds = RetryAfterSeconds,
                ProviderErrorBody = ProviderErrorBody,
                IsLocalEndpoint = IsLocalEndpoint,
                Model = Model,
                PromptTokens = PromptTokens,
                LastRoundtripPromptTokens = LastRoundtripPromptTokens,
                CompletionTokens = CompletionTokens,
                TotalTokens = TotalTokens,
                ReasoningTokens = ReasoningTokens,
                CacheReadTokens = CacheReadTokens,
                CacheWriteTokens = CacheWriteTokens,
                ExecutedToolCalls = ExecutedToolCalls,
                GenerationInProgress = GenerationInProgress,
                ComposingToolName = ComposingToolName,
                ComposingToolCharacters = ComposingToolCharacters,
                BufferedStreamingUseToolProgressHint = BufferedStreamingUseToolProgressHint,
                BufferedStreamingNoToolBinding = BufferedStreamingNoToolBinding
            };
        }
    }

    /// <summary>
    /// Defines completion and streaming operations for LLM backends.
    /// </summary>
    public interface ILlmClient
    {
        /// <summary>Whether this client enforces a finite output ceiling and reserves before every provider call.</summary>
        virtual bool SupportsSubAgentTokenBudget => false;

        /// <summary>Resolves request defaults for diagnostics before sending the request.</summary>
        virtual void ResolveRequestSettings(LlmCompletionRequest request)
        {
        }

        /// <summary>
        /// True when this backend receives tool definitions through a native tool/function channel.
        /// Defaults to false so text-shaped/local backends keep the full prompt contract unless they opt in.
        /// </summary>
        virtual bool SupportsNativeToolCalling => false;

        /// <summary>
        /// Role-aware native tool capability. Routing clients should resolve the role-specific backend;
        /// non-routing clients can use <see cref="SupportsNativeToolCalling"/>.
        /// </summary>
        virtual bool SupportsNativeToolCallingForRole(string agentRoleId)
        {
            return SupportsNativeToolCalling;
        }

        /// <summary>
        /// Route-aware native tool capability: resolves against the endpoint the request would
        /// actually reach (explicit profile, runtime role assignment, or fallback), so the tool
        /// contract follows an endpoint switch. Non-routing clients ignore the profile.
        /// </summary>
        virtual bool SupportsNativeToolCallingForRole(string agentRoleId, string routingProfileId)
        {
            return SupportsNativeToolCallingForRole(agentRoleId: agentRoleId);
        }

        /// <summary>
        /// Context window of the endpoint the request would actually reach, or null when this
        /// client has no routing knowledge (the caller then falls back to configured budgets).
        /// </summary>
        virtual int? ResolveContextWindowTokensForRole(string agentRoleId, string routingProfileId)
        {
            return null;
        }

        /// <summary>Single completion; cancellation and timeouts are applied by outer decorators.</summary>
        Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
            CancellationToken cancellationToken = default);

        /// <summary>Attach tools for subsequent calls. Default implementation is no-op.</summary>
        virtual void SetTools(IReadOnlyList<ILlmTool> tools)
        {
        }

        /// <summary>
        /// Streaming completion: yields text chunks as they arrive.
        /// Default implementation falls back to <see cref="CompleteAsync"/> and emits one terminal chunk.
        /// </summary>
        /// <remarks>
        /// <b>Wrappers must override.</b> Any <see cref="ILlmClient"/> that decorates another client (logging, routing, timeout, retry)
        /// must override this member and delegate with <c>await foreach</c>. Otherwise the default DIM body collapses the stream into
        /// a single final chunk after <see cref="CompleteAsync"/> returns, so UI streaming appears to buffer entirely.
        /// </remarks>
        virtual async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            LlmCompletionResult result = await CompleteAsync(request: request, cancellationToken: cancellationToken);
            if (result == null)
            {
                yield return new LlmStreamChunk
                {
                    IsDone = true,
                    Error = "null result",
                    ErrorCode = LlmErrorCode.ProviderError
                };
                yield break;
            }

            yield return new LlmStreamChunk
            {
                Text = result.Content ?? "",
                FinalAssistantContent = result.FinalAssistantContent,
                ReasoningText = result.ReasoningContent ?? "",
                IsDone = true,
                Error = result.Error,
                ErrorCode = !result.Ok && result.ErrorCode == LlmErrorCode.None
                    ? LlmErrorCode.ProviderError
                    : result.ErrorCode,
                HttpStatus = result.HttpStatus,
                RetryAfterSeconds = result.RetryAfterSeconds,
                ProviderErrorBody = result.ProviderErrorBody,
                IsLocalEndpoint = result.IsLocalEndpoint,
                PromptTokens = result.PromptTokens,
                LastRoundtripPromptTokens = result.LastRoundtripPromptTokens,
                CompletionTokens = result.CompletionTokens,
                TotalTokens = result.TotalTokens,
                ReasoningTokens = result.ReasoningTokens,
                CacheReadTokens = result.CacheReadTokens,
                CacheWriteTokens = result.CacheWriteTokens,
                Model = result.Model,
                ExecutedToolCalls = result.ExecutedToolCalls
            };
        }
    }

    internal interface ILlmRequestRouteSource
    {
        LlmRoleRouteSnapshot CaptureRequestRoute(string roleId, string routingProfileId);
    }

    internal interface ILlmRequestHeaderScope
    {
        IDisposable BeginRequestHeaders(LlmCompletionRequest request);
    }

    internal static class LlmRequestHeaderScopes
    {
        internal static IDisposable Begin(ILlmClient client, LlmCompletionRequest request)
        {
            return (client as ILlmRequestHeaderScope)?.BeginRequestHeaders(request: request);
        }
    }
}
