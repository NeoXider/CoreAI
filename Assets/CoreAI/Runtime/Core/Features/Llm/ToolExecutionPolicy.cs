#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI;
using CoreAI.Logging;
using CoreAI.Messaging;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using JsonDocument = System.Text.Json.JsonDocument;
using JsonDocumentOptions = System.Text.Json.JsonDocumentOptions;
using JsonElement = System.Text.Json.JsonElement;
using JsonValueKind = System.Text.Json.JsonValueKind;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Shared tool-call execution policy: duplicate detection, consecutive error tracking,
    /// <see cref="IToolExecutionNotifier"/> wrapper.
    /// Used by both <see cref="SmartToolCallingChatClient"/> (non-streaming)
    /// and the streaming path to keep behavior consistent.
    /// <para>
    /// <b>Not a single <c>ConfigureAwait(false)</c> in this file - that is a requirement, not a style.</b>
    /// The Unity WebGL player has no thread pool, yet it does have a <c>SynchronizationContext.Current</c>
    /// (<c>UnitySynchronizationContext</c>). Because of that, the continuation of
    /// <c>await x.ConfigureAwait(false)</c> is deemed "non-inlineable" (the <c>SynchronizationContext</c>
    /// is not the base type) and gets queued to the pool - that is, IT NEVER RUNS. The failure is silent:
    /// not an exception, but an eternal wait. As long as every tool completed synchronously there was no
    /// suspension and the defect never showed; the very first AWAITING tool (a quiz card waiting for the
    /// learner's answer) hung the teacher's turn forever - the learner was left with a permanent "typing"
    /// indicator and a locked input box. The same conclusion is already recorded in
    /// <c>MeaiOpenAiChatClient</c>, <c>AiOrchestrator</c>, <c>QueuedAiOrchestrator</c>,
    /// <c>LoggingLlmClientDecorator</c> and <c>FetchSseOpenAiTransport</c>; this file was the last one on
    /// the LLM path where the rule was not observed.
    /// </para>
    /// <para>
    /// The practical consequence: continuations come back on the host's loop (in Unity, on the player
    /// loop). For portable hosts without a <c>SynchronizationContext</c> the behaviour does not change at
    /// all - there is nothing to capture there, and the continuation resumes exactly as it would with
    /// <c>ConfigureAwait(false)</c>.
    /// </para>
    /// </summary>
    public sealed class ToolExecutionPolicy
    {
        private static readonly JsonSerializerSettings StrictArgumentJsonSettings =
            new() { DateParseHandling = DateParseHandling.None };

        internal static JsonSerializerSettings RawArgumentJsonSettings(string name) =>
            string.Equals(a: name, b: FinishTaskTool.ToolName, comparisonType: StringComparison.OrdinalIgnoreCase)
                ? StrictArgumentJsonSettings
                : null;

        /// <summary>
        /// What the model sees in place of an EMPTY tool result. Providers reject an empty tool message,
        /// and silently substituting a plain "success" would hide the fact that the tool had nothing to
        /// say - so the envelope is honest: <c>empty:true</c> distinguishes "no data" from a real answer,
        /// and <c>ok:true</c> repeats exactly the verdict <see cref="IsToolResultSuccess"/> gives for an
        /// empty string.
        /// </summary>
        internal const string EmptyToolResultPayload =
            "{\"ok\":true,\"empty\":true,\"message\":\"The tool returned an empty result. It counts as completed; there is no data to read from it.\"}";

        /// <summary>
        /// The marker that terminates a result truncated by the hard cap or context budget. The cut is visible to
        /// the model - otherwise it reads the cut-off JSON as complete and builds its answer on half the
        /// data.
        /// </summary>
        internal const string TruncatedResultMarker = "...[truncated: ";
        internal const string ResultSizeAdvisoryField = "result_size_note";

        private readonly ILog _logger;
        private readonly ICoreAISettings _settings;
        private readonly IReadOnlyList<ILlmTool> _originalTools;
        private readonly bool _offersFinishTask;
        private readonly bool _offersAskUser;
        private readonly ToolNameIndex _toolNames;
        private readonly bool _allowDuplicateToolCalls;
        private readonly string _actorId;
        private readonly string _roleId;
        private readonly string _traceId;
        private readonly int _maxConsecutiveErrors;
        private readonly IToolCallEventPublisher _eventPublisher;
        private readonly IToolExecutionNotifier _notifier;

        private static long _toolNameRepairCount;

        // Extra grace added to the per-call tool timeout when draining a streamed turn's in-flight
        // calls at completion, so a call already near its own timeout is not abandoned a hair early.
        private const int DrainGraceMarginMs = 1000;

        private int _consecutiveErrors;
        private int _hasAbandonedInvocation;

        /// <summary>
        /// Non-zero once a tool declaring <see cref="ILlmTool.EndsTurn"/> completed SUCCESSFULLY in this
        /// request. An <see cref="int"/> written with <see cref="Interlocked"/> rather than a bool field:
        /// <see cref="ExecuteSingleAsync"/> runs concurrently under
        /// <see cref="ICoreAISettings.MaxParallelToolCalls"/> &gt; 1, so several calls may finish on
        /// different threads at once.
        /// </summary>
        private int _turnEndingToolSucceeded;
        private bool _hasSiblingCalls;

        /// <summary>
        /// <c>name(canonicalized arguments)</c> signatures of INDIVIDUAL calls that completed
        /// SUCCESSFULLY in earlier turns of this request. The key is per-call rather than per-batch: a
        /// batch signature let echoes through whenever the model added or removed a neighbouring call
        /// (turn 1 = [A], turn 2 = [A, B] -> A ran a second time), and the docs' promise that "you do not
        /// need your own idempotency key" was broken exactly where a tool author relied on it. Only
        /// success is registered: a failed call must stay repeatable with the same arguments.
        /// </summary>
        private readonly HashSet<string> _succeededCallSignatures = new();

        /// <summary>
        /// The part of <see cref="_succeededCallSignatures"/> that belongs to calls which only READ
        /// (<see cref="CallChangesState"/> false). A later successful call that changes state makes their results
        /// stale, so they are forgotten then and an identical read runs again; the signatures of calls that change
        /// state stay, so an echoed mutation is still never replayed.
        /// </summary>
        private readonly HashSet<string> _succeededReadSignatures = new();

        private readonly List<LlmToolCallTrace> _executedTraces = new();

        /// <summary>
        /// Guards <see cref="_executedTraces"/> appends. Under concurrent batch execution
        /// (<see cref="ICoreAISettings.MaxParallelToolCalls"/> &gt; 1) several <see cref="ExecuteSingleAsync"/>
        /// invocations may complete on different threads and add traces simultaneously; a plain
        /// <see cref="List{T}"/> is not safe for concurrent <c>Add</c>. Trace ordering is by completion time,
        /// which is intentionally diagnostic-only and independent of the order-preserving result collation.
        /// </summary>
        private readonly object _traceLock = new();
        private readonly HashSet<string> _reportedLargeResults = new(comparer: StringComparer.Ordinal);
        private ToolLoopCompactionOptions _resultCompaction;
        private ITokenEstimator _resultTokenEstimator;
        private int _fixedResultContextTokens;
        private int? _interactivePrefixTokens;
        private int _interactiveContinuationGrowth;
        private HashSet<string> _pendingPlayerDeliveries;
        private int? _resultMaxOutputTokens;
        private int? _resultBatchAssistantTokens;

        private readonly Dictionary<string, (int TraceIndex, string Text, string DeliveredDetail)> _pendingDeliveries =
            new(comparer: StringComparer.Ordinal);

        /// <summary>The registry background tool jobs go to; null runs every tool in the foreground.</summary>
        public ToolJobRegistry ToolJobs { get; set; }

        /// <summary>The agent the background jobs of this request belong to.</summary>
        public AgentSessionMember ToolJobOwner { get; set; }

        /// <summary>
        /// The agent whose calls these are (<see cref="AgentToolCallerScope"/>), set for every tool body; null falls back
        /// to <see cref="ToolJobOwner"/>.
        /// </summary>
        public AgentSessionMember ToolCaller { get; set; }

        /// <summary>
        /// What this agent may call (<see cref="ILlmToolCallGate"/>); null lets every offered tool run. Asked once per
        /// call, after the name resolved and before the tool runs.
        /// </summary>
        public ILlmToolCallGate ToolCallGate { get; set; }

        /// <summary>The lead turn's queued player lines, if any.</summary>
        public LlmTurnInbox Inbox { get; set; }

        internal LeadModVerification ModVerification { get; set; }
        internal bool ReviewModErrors { get; set; }
        private LeadModVerification.Watch _modWatch;
        private MEAI.ChatMessage _modErrorMessage;
        private MEAI.AIFunction _modLogReader;
        private int _modVerificationCorrections;

        internal bool RetryModVerification() => _modVerificationCorrections++ < 2;

        internal string ModErrorNote => _modErrorMessage?.Text ?? "";

        internal string UnstableModVerificationReply => _modErrorMessage?.Text ??
            "The live mod log changed during the check. Verify the mod in the running game before reporting it as working.";

        internal bool HoldReplyForModVerification => ReviewModErrors && ModVerification != null &&
            (ModVerification.HasTouchedMods || ExecutedTraces.Count > 0) && FindModLogReader() != null;

        internal async Task<bool> TryReadModErrorsAsync(CancellationToken cancellationToken)
        {
            // WHY: a refreshed note could spend context reserved for an admitted answer.
            if (HasPendingPlayerDelivery || !ReviewModErrors || ModVerification?.HasTouchedMods != true ||
                ToolCallGate?.Check(toolName: "get_mod_logs") != null)
                return false;

            MEAI.AIFunction function = _modLogReader ??= FindModLogReader()?.CreateAIFunction();
            if (function == null) return false;

            LeadModVerification.Watch watch = _modWatch ??= new LeadModVerification.Watch();
            string previous = watch.Note;
            string note = await ModVerification.ReadErrorNoteAsync(read: async (id, token) =>
                await function.InvokeAsync(arguments: new MEAI.AIFunctionArguments(arguments:
                    new Dictionary<string, object>
                    {
                        ["mod_id"] = id,
                        ["level"] = "RuntimeError",
                        ["max_entries"] = int.MaxValue,
                        ["since_reload"] = true
                    }), cancellationToken: token), cancellationToken: cancellationToken, watch: watch);
            if (string.Equals(a: previous, b: note, comparisonType: StringComparison.Ordinal)) return false;

            _modErrorMessage = note.Length == 0 ? null : new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: note);
            return true;
        }

        private IAIFunctionLlmTool FindModLogReader()
        {
            for (int index = 0; index < _originalTools.Count; index++)
                if (_originalTools[index: index] is IAIFunctionLlmTool reader &&
                    string.Equals(a: _originalTools[index: index].Name, b: "get_mod_logs",
                        comparisonType: StringComparison.OrdinalIgnoreCase)) return reader;
            return null;
        }

        internal List<MEAI.ChatMessage> WithModErrorNote(List<MEAI.ChatMessage> messages)
        {
            if (_modErrorMessage == null) return messages;

            // WHY: providers that collect system messages in a separate header would move this ahead of history.
            List<MEAI.ChatMessage> outgoing = new(capacity: messages.Count + 1);
            outgoing.AddRange(collection: messages);
            outgoing.Add(item: _modErrorMessage);
            return outgoing;
        }

        // WHY per policy (one turn): the first refusal of a tool is information, not an error; calling the same
        // refused tool again in the same turn counts like any failed call, so a model cannot loop on refusals.
        private readonly HashSet<string> _refusedToolNames = new(comparer: StringComparer.Ordinal);

        public ToolExecutionPolicy(
            ILog logger,
            ICoreAISettings settings,
            IReadOnlyList<ILlmTool> originalTools,
            bool allowDuplicateToolCalls,
            string roleId,
            int maxConsecutiveErrors = 3,
            string traceId = "",
            IToolCallEventPublisher eventPublisher = null,
            IToolExecutionNotifier notifier = null,
            string actorId = "")
        {
            _logger = logger ?? NullLog.Instance;
            _settings = settings ?? throw new ArgumentNullException(paramName: nameof(settings));
            _originalTools = originalTools ?? new List<ILlmTool>();
            _offersAskUser = _originalTools.Any(tool => tool is AskUserTool);
            for (int i = 0; i < _originalTools.Count; i++)
                if (_originalTools[index: i] is FinishTaskTool)
                {
                    _offersFinishTask = true;
                    break;
                }

            _toolNames = new ToolNameIndex(tools: _originalTools);
            _allowDuplicateToolCalls = allowDuplicateToolCalls;
            _actorId = actorId ?? "";
            _roleId = roleId ?? "Unknown";
            _traceId = traceId ?? "";
            _maxConsecutiveErrors = Math.Max(val1: 1, val2: maxConsecutiveErrors);
            _eventPublisher = eventPublisher ?? NullToolCallEventPublisher.Instance;
            _notifier = notifier ?? NullToolExecutionNotifier.Instance;
        }

        /// <summary>Uses the fixed request prefix the tool loop keeps when it compacts older exchanges.</summary>
        internal void SetResultContextBudget(ToolLoopCompactionOptions compaction,
            List<MEAI.ChatMessage> messages, MEAI.ChatOptions options)
        {
            _resultCompaction = compaction;
            _resultTokenEstimator = compaction?.ResultTokenEstimator ?? compaction?.TokenEstimator ??
                                    new HeuristicTokenEstimator();
            _resultMaxOutputTokens = options?.MaxOutputTokens;
            _fixedResultContextTokens = ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: options,
                estimator: _resultTokenEstimator);
        }

        /// <summary>Uses the live provider prefix for answers that must fit at submission.</summary>
        internal void CaptureInteractiveResultContext(List<MEAI.ChatMessage> messages,
            MEAI.ChatOptions options, MEAI.ChatOptions continuationOptions = null)
        {
            if (!_offersAskUser || _resultTokenEstimator == null) return;
            int tokens = ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: options,
                estimator: _resultTokenEstimator);
            int continuation = continuationOptions == null || ReferenceEquals(objA: continuationOptions, objB: options)
                ? tokens
                : ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: continuationOptions,
                    estimator: _resultTokenEstimator);
            // WHY: exhausting the tool budget can replace tool definitions with a final user directive.
            int summary = ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: null,
                estimator: _resultTokenEstimator) + ToolLoopCompaction.EstimateTextMessage(
                text: ToolLoopFallbackPrompts.ToolBudgetExhaustedFinalTurn, estimator: _resultTokenEstimator);
            int next = Math.Max(val1: continuation, val2: summary);
            _interactiveContinuationGrowth = Math.Max(val1: 0, val2: next - tokens);
            _interactivePrefixTokens = Math.Max(val1: tokens, val2: next);
        }

        /// <summary>Accounts for a provider-reported input that cost more than the local estimate.</summary>
        internal void ObserveInteractiveInputUsage(MEAI.UsageDetails usage)
        {
            if (!_interactivePrefixTokens.HasValue || !(usage?.InputTokenCount > 0)) return;
            long reported = Math.Min(val1: (long)int.MaxValue, val2: usage.InputTokenCount.Value);
            int continuation = (int)Math.Min(val1: int.MaxValue, val2: reported + _interactiveContinuationGrowth);
            _interactivePrefixTokens = Math.Max(val1: _interactivePrefixTokens.Value, val2: continuation);
        }

        /// <summary>Defers queued chat lines until an admitted player result reaches the model.</summary>
        internal LlmTurnInbox InboxForNextRequest => HasPendingPlayerDelivery ? null : Inbox;

        internal bool HasPendingPlayerDelivery
        {
            get
            {
                lock (_traceLock)
                    return _pendingPlayerDeliveries?.Count > 0;
            }
        }

        /// <summary>Accounts for the actual assistant message, including prose, reasoning and sibling calls.</summary>
        internal void SetResultBatchAssistantMessages(IList<MEAI.ChatMessage> messages)
        {
            _hasSiblingCalls = _offersFinishTask && HasSiblingCalls(messages: messages);
            if (_resultTokenEstimator != null && ResolveResultContextWindow() > 0)
                _resultBatchAssistantTokens = ToolLoopCompaction.EstimateRequest(
                    messages: messages as List<MEAI.ChatMessage> ?? new List<MEAI.ChatMessage>(collection: messages),
                    chatOptions: null, estimator: _resultTokenEstimator);
        }

        private static bool HasSiblingCalls(IList<MEAI.ChatMessage> messages)
        {
            bool hasCall = false;
            for (int i = 0; i < messages.Count; i++)
            {
                IList<MEAI.AIContent> contents = messages[index: i].Contents;
                for (int j = 0; j < contents.Count; j++)
                {
                    if (contents[index: j] is not MEAI.FunctionCallContent) continue;
                    if (hasCall) return true;

                    hasCall = true;
                }
            }

            return false;
        }

        /// <summary>
        /// Process-wide count of tool calls whose name had to be repaired by
        /// <see cref="TryRepairToolName"/> (e.g. wrong casing emitted by the model).
        /// A steadily climbing value signals systemic prompt degradation: the model is no longer
        /// reproducing exact tool names. Diagnostics only — surface it on dashboards alongside
        /// <see cref="RateLimiterMetrics"/>. Reset with <see cref="ResetToolNameRepairCount"/>.
        /// </summary>
        public static long ToolNameRepairCount => Interlocked.Read(location: ref _toolNameRepairCount);

        /// <summary>Resets <see cref="ToolNameRepairCount"/> to zero (tests / diagnostics sessions).</summary>
        public static void ResetToolNameRepairCount()
        {
            Interlocked.Exchange(location1: ref _toolNameRepairCount, value: 0);
        }

        /// <summary>
        /// Every name a call can resolve under: each registered <see cref="ILlmTool.Name"/> plus every
        /// function name of an <see cref="IAIFunctionsLlmTool"/> wrapper. This is the registry the
        /// text-shaped call extractors must be given, so a call to a wrapper's function is not dismissed
        /// as a foreign name.
        /// </summary>
        internal IReadOnlyList<string> KnownToolNames => _toolNames.KnownNames;

        /// <summary>Current consecutive error count (for diagnostics/testing).</summary>
        public int ConsecutiveErrors => _consecutiveErrors;

        /// <summary>Whether max consecutive errors threshold has been reached.</summary>
        public bool IsMaxErrorsReached => _consecutiveErrors >= _maxConsecutiveErrors ||
                                          Volatile.Read(location: ref _hasAbandonedInvocation) != 0;

        /// <summary>
        /// True once a tool declaring <see cref="ILlmTool.EndsTurn"/> completed SUCCESSFULLY during this
        /// request. The agentic loops (<see cref="SmartToolCallingChatClient"/> and the streaming loop in
        /// <c>MeaiLlmClient</c>) read it right after a batch/turn and close the turn instead of sending the
        /// tool result back for another roundtrip — see <see cref="ILlmTool.EndsTurn"/> for why the model
        /// must not get that roundtrip.
        /// <para>
        /// A FAILED call of the same tool deliberately leaves this false: the error result has to reach the
        /// model so it can retry, exactly like every other failure in this class.
        /// </para>
        /// </summary>
        public bool TurnEndingToolSucceeded => Volatile.Read(location: ref _turnEndingToolSucceeded) != 0;

        /// <summary>
        /// Snapshot of every tool call observed during this request lifetime
        /// (native, text-extracted, duplicate, missing). Order preserved.
        /// </summary>
        /// <remarks>
        /// A real COPY taken under the append lock. Returning the live list let a worker abandoned at the
        /// drain deadline append while a caller was still enumerating, throwing
        /// "Collection was modified" at the end of the turn, far from the cause.
        /// </remarks>
        public IReadOnlyList<LlmToolCallTrace> ExecutedTraces
        {
            get
            {
                lock (_traceLock)
                {
                    return _executedTraces.ToArray();
                }
            }
        }

        /// <summary>
        /// Reset duplicate signatures, error counter, and trace log. An abandoned invocation keeps execution blocked. Call at the start of each
        /// top-level request to allow the same tool to be used across independent requests.
        /// </summary>
        public void Reset()
        {
            _consecutiveErrors = 0;
            Interlocked.Exchange(location1: ref _turnEndingToolSucceeded, value: 0);
            _succeededCallSignatures.Clear();
            _succeededReadSignatures.Clear();
            lock (_traceLock)
            {
                _executedTraces.Clear();
            }
        }

        /// <summary>
        /// Record a synthetic trace entry for a tool call that was not actually invoked
        /// (e.g., text-extracted JSON when no AIFunction is bound, or duplicate suppressed).
        /// </summary>
        public void RecordSyntheticTrace(string toolName, bool success, double durationMs, string source,
            string detail = "")
        {
            AddTrace(trace: new LlmToolCallTrace(name: toolName, success: success, durationMs: durationMs,
                source: source, detail: detail));
        }

        /// <summary>
        /// Thread-safe append to <see cref="_executedTraces"/>. Used by every trace site so concurrent
        /// <see cref="ExecuteSingleAsync"/> completions cannot corrupt the underlying list.
        /// </summary>
        private int AddTrace(LlmToolCallTrace trace)
        {
            lock (_traceLock)
            {
                _executedTraces.Add(item: trace);
                return _executedTraces.Count - 1;
            }
        }

        /// <summary>
        /// The plan for one batch: which slots are echoes of an already succeeded call (pre-filled with a
        /// no-op), which ones execute, and which per-call signature a slot registers AFTER it succeeds.
        /// </summary>
        private sealed class DuplicatePlan
        {
            public ToolCallResult[] IndexedResults = Array.Empty<ToolCallResult>();
            public bool[] IsDuplicateIndex = Array.Empty<bool>();
            public string[] Signatures = Array.Empty<string>();
            public bool[] ChangesState = Array.Empty<bool>();
            public ResolvedCall[] Calls = Array.Empty<ResolvedCall>();
            public bool HasExecutable;
        }

        /// <summary>One immutable resolution shared by scheduling, policy metadata and invocation.</summary>
        internal sealed class ResolvedCall
        {
            public MEAI.FunctionCallContent Call;
            public ILlmTool Metadata;
            public ResolvedLlmToolInvocation Invocation;
            public string Error;
            public List<string> DispatchTargets;
            public string CanonicalName;
            public string CanonicalArguments;
        }

        private ResolvedCall ResolveCall(MEAI.FunctionCallContent call, MEAI.ChatOptions options)
        {
            if (options?.ToolMode is MEAI.NoneChatToolMode) return new ResolvedCall { Call = call };
            string name = GetCanonicalToolName(name: call?.Name, match: out ILlmTool metadata, ambiguous: out _);
            ResolvedCall resolved = new() { Call = call, Metadata = metadata, CanonicalName = name };
            if (HasParseErrorMarker(arguments: call?.Arguments)) return resolved;

            if (!(metadata is IResolvedLlmToolCallProvider)) return resolved;

            IDictionary<string, object> arguments = call?.Arguments;
            while (resolved.Metadata is IResolvedLlmToolCallProvider provider)
            {
                if (provider is IConditionalRequestToolRouter conditional &&
                    !conditional.ShouldRoute(arguments: arguments, requestTools: _originalTools)) break;

                ResolvedLlmToolInvocation invocation;
                string error;
                // WHY a router gets this policy's own tools: they are the ones the request offers, so a tool the
                // request left out is out of the router's reach too.
                bool found = provider is IRequestToolRouter router
                    ? router.TryResolveInvocation(arguments: arguments, requestTools: _originalTools,
                        invocation: out invocation, error: out error)
                    : provider.TryResolveInvocation(arguments: arguments, invocation: out invocation,
                        error: out error);
                if (!found || invocation == null)
                {
                    resolved.Error = error ?? "The delegated tool could not be resolved.";
                    break;
                }

                if (provider is IRequestToolRouter)
                {
                    if (RoutedTargetRefusal(targetName: invocation.Name, options: options,
                            bound: out MEAI.AIFunction bound) is { } refusal)
                    {
                        resolved.Error = refusal;
                        break;
                    }

                    invocation = invocation.BoundTo(function: bound);
                }

                resolved.DispatchTargets ??= new List<string>();
                if (string.Equals(a: metadata.Name, b: invocation.Name, comparisonType: StringComparison.Ordinal) ||
                    resolved.DispatchTargets.Contains(item: invocation.Name))
                {
                    resolved.Error = "The delegated tool dispatches in a cycle.";
                    break;
                }

                resolved.DispatchTargets.Add(item: invocation.Name);
                resolved.Invocation = invocation;
                resolved.Metadata = invocation.SourceTool;
                if (resolved.Metadata is IResolvedLlmToolCallProvider) arguments = invocation.Arguments;
            }

            return resolved;
        }

        /// <summary>
        /// Null, or why a router may not run <paramref name="targetName"/> in this roundtrip: the functions offered to
        /// the model do not include it, or it is registered as approval-required, and an approval is asked for the
        /// function the model named, which here is the router.
        /// </summary>
        private static string RoutedTargetRefusal(string targetName, MEAI.ChatOptions options,
            out MEAI.AIFunction bound)
        {
            bound = null;
            // WHY only when functions are bound: a loop that offers tools as text binds none, and the request's own
            // tool list, which the router already resolved against, is then the only list there is.
            if (options?.Tools == null || !options.Tools.OfType<MEAI.AIFunction>().Any()) return null;

            List<MEAI.AITool> named = options.Tools.Where(predicate: tool =>
                string.Equals(a: tool.Name, b: targetName, comparisonType: StringComparison.Ordinal)).ToList();
            // WHY exactly one invocable function: a declaration without a body, or two entries under one name,
            // does not say which function the model was offered.
            if (named.Count != 1 || !(named[index: 0] is MEAI.AIFunction function))
                return $"This request does not offer {targetName}, so it cannot be reached through another tool.";

#pragma warning disable MEAI001
            if (function.GetService(serviceType: typeof(MEAI.ApprovalRequiredAIFunction)) != null)
                return $"{targetName} asks the player's approval for each call: call {targetName} itself, so the " +
                       "approval is asked for what it will do.";
#pragma warning restore MEAI001

            bound = function;
            return null;
        }

        private DuplicatePlan BuildDuplicatePlan(List<MEAI.FunctionCallContent> toolCalls, MEAI.ChatOptions options)
        {
            int count = toolCalls?.Count ?? 0;
            DuplicatePlan plan = new()
            {
                IndexedResults = new ToolCallResult[count],
                IsDuplicateIndex = new bool[count],
                Signatures = new string[count],
                ChangesState = new bool[count],
                Calls = toolCalls.Select(call => ResolveCall(call: call, options: options)).ToArray(),
                HasExecutable = count > 0
            };

            if (options?.ToolMode is MEAI.NoneChatToolMode || _allowDuplicateToolCalls || count == 0) return plan;

            // Compared against PREVIOUS turns only: three identical "spawn tree" calls within one turn are
            // a legitimate request and all three execute (parity with Claude/Cursor). A repeat coming from
            // the next turn is an echo, and it is suppressed by its own key regardless of what else
            // arrived alongside it.
            bool anyExecutable = false;
            for (int i = 0; i < count; i++)
            {
                plan.ChangesState[i] = CallChangesState(resolved: plan.Calls[i]);
                if (TryBuildDuplicateSignature(resolved: plan.Calls[i], signature: out string signature))
                {
                    plan.Signatures[i] = signature;
                    if (_succeededCallSignatures.Contains(item: signature))
                    {
                        plan.IsDuplicateIndex[i] = true;
                        plan.IndexedResults[i] = CreateDuplicateNoOp(resolved: plan.Calls[i]);
                        continue;
                    }
                }

                anyExecutable = true;
            }

            plan.HasExecutable = anyExecutable;
            return plan;
        }

        /// <summary>
        /// A structured no-op for an echo: the model gets <c>ok:true, duplicate:true</c> plus an
        /// explanation that the call already ran and was not repeated. This is NOT an error - neither for
        /// the model nor for the consecutive-failure counter: "show the card again" with the same
        /// arguments must not count as a failed turn and abort the run with an abort message after three
        /// repeats.
        /// </summary>
        private ToolCallResult CreateDuplicateNoOp(ResolvedCall resolved)
        {
            MEAI.FunctionCallContent fc = resolved.Call;
            string message = BuildDuplicateNoOpPayload(toolName: GetDuplicateToolName(resolved: resolved),
                canonicalArguments: GetDuplicateArguments(resolved: resolved));
            AddTrace(trace: new LlmToolCallTrace(name: fc?.Name ?? "", success: true, durationMs: 0d,
                source: "duplicate", detail: message));
            return new ToolCallResult
            {
                Result = new MEAI.FunctionResultContent(callId: fc?.CallId, result: message),
                Succeeded = true
            };
        }

        /// <summary>The echo no-op payload; extracted so the streaming and batch paths return the same text.</summary>
        internal static string BuildDuplicateNoOpPayload(string toolName, string canonicalArguments = "")
        {
            const int maxArgumentChars = 2048;
            JToken arguments = canonicalArguments.Length > maxArgumentChars
                ? new JValue(value: canonicalArguments.Substring(startIndex: 0, length: maxArgumentChars) +
                                    "[truncated]")
                : canonicalArguments.Length == 0
                    ? new JObject()
                    : JToken.Parse(json: canonicalArguments);
            return JsonConvert.SerializeObject(value: new
            {
                ok = true,
                duplicate = true,
                tool = toolName,
                arguments,
                message =
                    $"Duplicate tool call '{toolName}' with identical arguments: this exact call already " +
                    "succeeded earlier in this request and was NOT executed again. Use its earlier result; " +
                    "do not repeat the call."
            });
        }

        /// <summary>
        /// The per-call <c>name(canonicalized arguments)</c> signature, or <c>false</c> when the tool is
        /// exempt from the check. The exemption comes entirely from the author's flag:
        /// <see cref="ILlmTool.AllowDuplicates"/> means "a repeated identical call is meaningful" (re-run
        /// the same code, re-read the state), and silently overriding that for "special" names is not
        /// allowed - the author builds behaviour on the promise the docs make.
        /// </summary>
        private bool TryBuildDuplicateSignature(ResolvedCall resolved, out string signature)
        {
            signature = null;
            if (resolved.Metadata != null && resolved.Metadata.AllowDuplicates) return false;

            signature = $"{GetDuplicateToolName(resolved: resolved)}({GetDuplicateArguments(resolved: resolved)})";
            return true;
        }

        /// <summary>
        /// Whether the call can change state other calls read: the tool's own per-call answer
        /// (<see cref="ILlmToolCallEffects"/>) when it gives one, otherwise whether the tool is mutating. A tool whose
        /// answer throws is taken to change state.
        /// </summary>
        private bool CallChangesState(ResolvedCall resolved)
        {
            MEAI.FunctionCallContent call = resolved?.Call;
            if (resolved?.Metadata is ILlmToolCallEffects effects)
                try
                {
                    return effects.ChangesState(functionName: resolved.Invocation?.Name ?? call?.Name ?? "",
                        arguments: resolved.Invocation?.Arguments ?? call?.Arguments);
                }
                catch (Exception ex)
                {
                    _logger.Warn(
                        message: $"[ToolPolicy] {call?.Name}: ChangesState threw, treated as a state change: " +
                                 ex.Message, tag: LogTag.Llm);
                    return true;
                }

            return IsMutatingCall(fc: call, resolved: resolved);
        }

        /// <summary>
        /// Called by a tool loop after it removed old tool exchanges from the history
        /// (<see cref="ToolCallHistoryTrimmer.Trim"/> returned more than zero): the results of earlier reads may be
        /// gone from what the model sees, so an identical read runs again instead of being answered "use its
        /// earlier result". Echoed calls that change state stay suppressed.
        /// </summary>
        public void OnToolHistoryTrimmed(int removedMessages)
        {
            if (removedMessages > 0) ForgetReadSignatures();
        }

        /// <summary>
        /// Forgets the signatures of the reads registered so far; called when a turn's call that changes state
        /// succeeded, because their earlier results may no longer be true.
        /// </summary>
        private void ForgetReadSignatures()
        {
            foreach (string signature in _succeededReadSignatures) _succeededCallSignatures.Remove(item: signature);

            _succeededReadSignatures.Clear();
        }

        /// <summary>
        /// Registers one successful call of a turn. A read in a turn whose state changed is not registered: it may
        /// have run before the change, so its result is not one to hand back later.
        /// </summary>
        private void RegisterSucceededSignature(string signature, bool changesState, bool turnChangedState)
        {
            if (changesState)
            {
                _succeededCallSignatures.Add(item: signature);
                return;
            }

            if (turnChangedState) return;

            _succeededCallSignatures.Add(item: signature);
            _succeededReadSignatures.Add(item: signature);
        }

        private static string GetDuplicateToolName(ResolvedCall resolved)
        {
            return resolved.Invocation?.Name ?? resolved.CanonicalName ?? resolved.Call?.Name ?? "";
        }

        private static string GetDuplicateArguments(ResolvedCall resolved)
        {
            try
            {
                return resolved.CanonicalArguments ??= CanonicalizeArguments(
                    arguments: resolved.Invocation?.Arguments ?? resolved.Call?.Arguments);
            }
            catch
            {
                return resolved.CanonicalArguments = "";
            }
        }

        /// <summary>
        /// Builds an order-independent signature of a tool call's arguments by serializing from a
        /// key-sorted projection. The model can re-emit an identical call with a different key order
        /// (streamed vs text-extracted reconstructions enumerate the dictionary differently); without
        /// sorting, that produced a different signature and slipped past the duplicate guard. Sorting the
        /// top-level keys matches the existing OrderBy on tool name so semantically identical calls collide.
        /// </summary>
        private static string CanonicalizeArguments(IDictionary<string, object> arguments)
        {
            if (arguments == null || arguments.Count == 0) return "";

            SortedDictionary<string, object> sorted = new(comparer: StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> kv in arguments) sorted[key: kv.Key] = kv.Value;

            return JsonConvert.SerializeObject(value: sorted, new JsonElementArgumentConverter());
        }

        private sealed class JsonElementArgumentConverter : JsonConverter<System.Text.Json.JsonElement>
        {
            public override void WriteJson(JsonWriter writer, System.Text.Json.JsonElement value,
                JsonSerializer serializer)
            {
                // WHY: Newtonsoft otherwise serializes ValueKind instead of the argument value, collapsing distinct calls.
                JToken.Parse(json: value.GetRawText()).WriteTo(writer: writer);
            }

            public override bool CanRead => false;

            public override System.Text.Json.JsonElement ReadJson(JsonReader reader, Type objectType,
                System.Text.Json.JsonElement existingValue, bool hasExistingValue, JsonSerializer serializer)
            {
                throw new NotSupportedException(message: "Argument signature conversion is write-only.");
            }
        }

        /// <summary>
        /// Try to repair the tool name casing. Returns a new <see cref="MEAI.FunctionCallContent"/>
        /// with the corrected name, or null if the tool is genuinely unknown.
        /// </summary>
        public MEAI.FunctionCallContent TryRepairToolName(MEAI.FunctionCallContent fc)
        {
            if (fc == null) return null;

            if (_originalTools == null || _originalTools.Count == 0) return fc;

            string canonicalName =
                GetCanonicalToolName(name: fc.Name, match: out ILlmTool match, ambiguous: out bool ambiguous);
            if (canonicalName != null &&
                string.Equals(a: canonicalName, b: fc.Name, comparisonType: StringComparison.Ordinal)) return fc;

            if (ambiguous)
            {
                _logger.Warn(
                    message:
                    $"[ToolPolicy] Unknown tool name: '{fc.Name}' is ambiguous under case-insensitive repair. Available: [{string.Join(separator: ", ", values: _toolNames.CallableNames)}]",
                    tag: LogTag.Llm);
                return null;
            }

            if (canonicalName != null)
            {
                Interlocked.Increment(location: ref _toolNameRepairCount);
                _logger.Warn(
                    message: $"[ToolPolicy] Repaired tool name casing: '{fc.Name}' -> '{canonicalName}'",
                    tag: LogTag.Llm);
                return new MEAI.FunctionCallContent(callId: fc.CallId, name: canonicalName, arguments: fc.Arguments);
            }

            _logger.Warn(
                message:
                $"[ToolPolicy] Unknown tool name: '{fc.Name}' - no repair found. Available: [{string.Join(separator: ", ", values: _toolNames.CallableNames)}]",
                tag: LogTag.Llm);
            return null;
        }

        /// <summary>
        /// The canonical callable name for <paramref name="name"/> (exact match first, then a unique
        /// case-insensitive one) and, in <paramref name="match"/>, the tool whose metadata governs it - for a
        /// wrapper's function that is the wrapper. <c>null</c> when the name is unknown or ambiguous.
        /// </summary>
        private string GetCanonicalToolName(string name, out ILlmTool match, out bool ambiguous)
        {
            match = null;
            ambiguous = false;

            if (_originalTools == null || _originalTools.Count == 0) return name;

            return _toolNames.Resolve(name: name, match: out match, ambiguous: out ambiguous);
        }

        /// <summary>Whether a call resolves to a function offered on this roundtrip.</summary>
        internal bool HasCallableBinding(string name, MEAI.ChatOptions chatOptions)
        {
            string canonicalName = GetCanonicalToolName(name: name, match: out _, ambiguous: out _);
            return canonicalName != null && chatOptions?.Tools?.OfType<MEAI.AIFunction>()
                .Any(function => string.Equals(a: function.Name, b: canonicalName,
                    comparisonType: StringComparison.Ordinal)) == true;
        }

        /// <summary>
        /// Name resolution over the role's tool list, built once per policy: expanding an
        /// <see cref="IAIFunctionsLlmTool"/> builds its MEAI functions.
        /// </summary>
        /// <remarks>
        /// WHY a wrapper's function names are indexed: the provider is offered the wrapper's FUNCTIONS
        /// (<c>camera_look</c>), never the wrapper's own name (<c>camera</c>), so resolving by
        /// <see cref="ILlmTool.Name"/> alone refused every such call as an unknown tool before it ran. A
        /// function name resolves to its wrapper as the metadata tool, so the wrapper's per-tool settings
        /// (timeout, <see cref="ILlmTool.EndsTurn"/>, <see cref="ILlmTool.IsMutating"/>, duplicates) govern
        /// its functions. Registered names are indexed first and win an exact tie, and only the
        /// multi-function wrapper is expanded, so every other tool resolves exactly as it did before and
        /// builds nothing here.
        /// </remarks>
        private sealed class ToolNameIndex
        {
            private readonly List<(string Name, ILlmTool Tool)> _entries = new();

            public ToolNameIndex(IReadOnlyList<ILlmTool> tools)
            {
                foreach (ILlmTool tool in tools)
                    if (tool != null)
                        _entries.Add(item: (tool.Name, tool));

                List<string> callable = new();
                foreach (ILlmTool tool in tools)
                {
                    if (tool is not IAIFunctionsLlmTool)
                    {
                        if (tool != null) callable.Add(item: tool.Name);

                        continue;
                    }

                    foreach (string name in SkillSetToolResolver.GetCallableToolNames(tool: tool))
                    {
                        callable.Add(item: name);
                        if (IndexOfExact(name: name) < 0) _entries.Add(item: (name, tool));
                    }
                }

                CallableNames = callable;
                KnownNames = _entries.Select(entry => entry.Name).ToArray();
            }

            /// <summary>The names the model can actually call, in tool order - what a refusal lists.</summary>
            public IReadOnlyList<string> CallableNames { get; }

            /// <summary>Every name that resolves: registered tool names, then wrapper function names.</summary>
            public IReadOnlyList<string> KnownNames { get; }

            public string Resolve(string name, out ILlmTool match, out bool ambiguous)
            {
                ambiguous = false;
                int exact = IndexOfExact(name: name);
                if (exact >= 0)
                {
                    match = _entries[index: exact].Tool;
                    return _entries[index: exact].Name;
                }

                int found = -1;
                int count = 0;
                for (int i = 0; i < _entries.Count && count < 2; i++)
                    if (string.Equals(a: _entries[index: i].Name, b: name,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        found = i;
                        count++;
                    }

                if (count == 1)
                {
                    match = _entries[index: found].Tool;
                    return _entries[index: found].Name;
                }

                match = null;
                ambiguous = count > 1;
                return null;
            }

            private int IndexOfExact(string name)
            {
                for (int i = 0; i < _entries.Count; i++)
                    if (string.Equals(a: _entries[index: i].Name, b: name, comparisonType: StringComparison.Ordinal))
                        return i;

                return -1;
            }
        }

        /// <summary>
        /// Effective grace budget for the bounded drain of one streamed turn: the LONGEST per-call
        /// timeout among the calls scheduled into <see cref="StreamedTurn.InFlight"/>, or <c>0</c>
        /// ("wait for natural completion") as soon as one of them runs with its deadline disabled.
        /// <para>
        /// The drain is a single deadline covering several concurrent calls, so it has to be the
        /// maximum: taking the global default instead would abandon a legitimately long call (a card
        /// the student is still answering) after the budget meant for a short one, and its slot would
        /// collate as a "did not complete" failure while the tool was working exactly as designed.
        /// With no overrides in play every entry equals <see cref="ICoreAISettings.DefaultToolTimeoutMs"/>,
        /// so the value is identical to what this method replaced.
        /// </para>
        /// </summary>
        private int ResolveDrainTimeoutMs(StreamedTurn turn)
        {
            if (turn.InFlightTimeoutsMs.Count == 0) return _settings.DefaultToolTimeoutMs;

            int longest = 0;
            foreach (int timeoutMs in turn.InFlightTimeoutsMs)
            {
                if (timeoutMs <= 0) return 0;

                longest = Math.Max(val1: longest, val2: timeoutMs);
            }

            return longest;
        }

        /// <summary>
        /// Execute a single tool call: resolve AIFunction, invoke, track success/failure,
        /// and send <see cref="IToolExecutionNotifier.NotifyToolExecuted"/>.
        /// </summary>
        public async Task<ToolCallResult> ExecuteSingleAsync(
            MEAI.FunctionCallContent fc,
            MEAI.ChatOptions chatOptions,
            CancellationToken cancellationToken)
        {
            ToolCallResult result = await ExecuteResolvedAsync(
                resolved: ResolveCall(call: fc, options: chatOptions), chatOptions: chatOptions,
                cancellationToken: cancellationToken);
            result.Result = (MEAI.FunctionResultContent)ProjectBatchResults(
                outcomes: new[] { result }, calls: new[] { fc })[index: 0];
            return result;
        }

        private async Task<ToolCallResult> ExecuteResolvedAsync(
            ResolvedCall resolved,
            MEAI.ChatOptions chatOptions,
            CancellationToken cancellationToken,
            IReadOnlyList<MEAI.FunctionCallContent> pageCalls = null,
            bool? hasSiblingCalls = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ToolCallJournalScope.IsInvocationRetired)
                throw new OperationCanceledException(message: "The sub-agent step ended before this tool call.");
            IAiTurnCommitGuard guard = AiTurnCommit.CurrentDispatchGuard;
            AiTurnCommit.ThrowIfRevoked(guard);
            MEAI.FunctionCallContent fc = resolved.Call;
            if (resolved.Metadata is FinishTaskTool &&
                (hasSiblingCalls ?? (pageCalls == null ? _hasSiblingCalls : pageCalls.Count > 1)))
            {
                const string error = "Error: Call finish_task on its own after reading the other tool results.";
                RecordSyntheticTrace(toolName: fc.Name, success: false, durationMs: 0d, source: "blocked",
                    detail: error);
                return new ToolCallResult { Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: error) };
            }

            if (chatOptions?.ToolMode is MEAI.NoneChatToolMode)
            {
                string disabled = "Error: Tool execution is disabled for this request.";
                RecordSyntheticTrace(toolName: fc.Name ?? "", success: false, durationMs: 0d, source: "tools-disabled",
                    detail: disabled);
                return new ToolCallResult
                {
                    Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: disabled),
                    Succeeded = false
                };
            }

            if (Volatile.Read(location: ref _hasAbandonedInvocation) != 0)
            {
                string stopped =
                    "Error: Tool execution stopped because an earlier invocation did not observe its deadline.";
                RecordSyntheticTrace(toolName: fc.Name, success: false, durationMs: 0d, source: "blocked",
                    detail: stopped);
                return new ToolCallResult
                {
                    Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: stopped),
                    Succeeded = false
                };
            }

            MEAI.FunctionCallContent repairedFc = TryRepairToolName(fc: fc);
            if (repairedFc == null)
            {
                // Name not found even after case-insensitive search
                string unknown = DescribeUnofferedSkillProxyCall(fc: fc) ??
                                 $"Error: Unknown tool '{fc.Name}'. Available tools: [{string.Join(separator: ", ", values: _toolNames.CallableNames)}]";
                // The failure event is published for a model-invented name too: a subscriber expecting
                // LlmToolCallFailed "including for a missing tool" would otherwise never see it, even
                // though the neighbouring branch (name known, no binding) does publish one.
                _eventPublisher.PublishFailed(info: BuildInfo(fc: fc), error: unknown, durationMs: 0d);
                RecordSyntheticTrace(toolName: fc.Name ?? "", success: false, durationMs: 0d, source: "unknown-tool",
                    detail: unknown);
                LogCallLine(fc: fc, succeeded: false, durationMs: 0d,
                    resultText: $"Tool '{fc.Name}' not found (no repair match)");
                return new ToolCallResult
                {
                    Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: unknown),
                    Succeeded = false
                };
            }

            fc = repairedFc;
            // The streaming accumulator surfaces unparseable tool-call arguments by injecting a
            // ParseErrorKey marker instead of dropping them. Such args are bogus, so short-circuit
            // here (before invoking the real tool) and ask the model to resend complete JSON.
            if (HasParseErrorMarker(arguments: fc.Arguments))
            {
                string parseError =
                    $"Error: Tool '{fc.Name}' arguments JSON was truncated or malformed and could not be parsed. " +
                    "Retry the same tool call and emit the complete, valid JSON arguments object.";
                _eventPublisher.PublishFailed(info: BuildInfo(fc: fc), error: parseError, durationMs: 0d);
                AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: false, durationMs: 0d,
                    source: "parse-error", detail: parseError));
                LogCallLine(fc: fc, succeeded: false, durationMs: 0d, resultText: parseError);
                return new ToolCallResult
                {
                    Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: parseError),
                    Succeeded = false
                };
            }

            if (!string.IsNullOrEmpty(value: resolved.Error))
            {
                string error = "Error: " + resolved.Error;
                // Same visibility as the direct schema-validation path: a delegated call refused before
                // binding (missing argument, unknown skill tool, bad JSON) must show up in the call log.
                _logger.Warn(message: $"[ToolPolicy] {fc.Name} rejected: {resolved.Error}", tag: LogTag.Llm);
                _eventPublisher.PublishFailed(info: BuildInfo(fc: fc), error: error, durationMs: 0d);
                RecordSyntheticTrace(toolName: fc.Name, success: false, durationMs: 0d, source: "schema-validation",
                    detail: error);
                LogCallLine(fc: fc, succeeded: false, durationMs: 0d, resultText: error);
                return new ToolCallResult
                {
                    Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: error),
                    Succeeded = false
                };
            }

            string checkedName = fc.Name ?? "";
            ILlmToolCallGate gate = ToolCallGate;
            LlmToolCallRefusal refusal = SubAgentToolCallGate.CheckResolved(gate: gate, toolName: checkedName,
                resolvedTool: resolved.DispatchTargets == null ? resolved.Metadata : null);
            if (gate != null && refusal == null && resolved.DispatchTargets != null)
                foreach (string target in resolved.DispatchTargets)
                {
                    checkedName = target;
                    refusal = SubAgentToolCallGate.CheckResolved(gate: gate, toolName: target,
                        resolvedTool: resolved.Invocation?.Name == target ? resolved.Invocation.SourceTool : null);
                    if (refusal != null) break;
                }

            if (refusal != null)
            {
                string refused = refusal.ToResultJson(toolName: checkedName);
                bool repeated;
                lock (_refusedToolNames)
                {
                    repeated = !_refusedToolNames.Add(item: checkedName);
                }

                _eventPublisher.PublishFailed(info: BuildInfo(fc: fc), error: refused, durationMs: 0d);
                AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: false, durationMs: 0d,
                    source: "refused", detail: refusal.Code));
                LogCallLine(fc: fc, succeeded: false, durationMs: 0d, resultText: refused);
                JournalRefusal(resolved: resolved, refused: refused);
                return new ToolCallResult
                {
                    Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: refused),
                    Succeeded = false,
                    Refused = !repeated
                };
            }

            MEAI.AIFunction aiFunc = chatOptions?.Tools?.OfType<MEAI.AIFunction>()
                .FirstOrDefault(f => string.Equals(a: f.Name, b: fc.Name, comparisonType: StringComparison.Ordinal));

            if (aiFunc == null)
            {
                string missing = $"Tool '{fc.Name}' not found";
                _eventPublisher.PublishFailed(info: BuildInfo(fc: fc), error: missing, durationMs: 0d);
                int traceIndex = AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: false, durationMs: 0d,
                    source: "missing", detail: missing));
                LogCallLine(fc: fc, succeeded: false, durationMs: 0d, resultText: missing);
                return new ToolCallResult
                {
                    Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: missing),
                    Succeeded = false,
                    TraceIndex = traceIndex
                };
            }

            ToolCallJournalCall journalCall = null;
            try
            {
                LlmToolCallInfo info = BuildInfo(fc: fc);
                if (!AiTurnCommit.Try(guard, () => _eventPublisher.PublishStarted(info: info)))
                    throw new AiTurnCommit.RevokedException();
                Stopwatch sw = Stopwatch.StartNew();

                MEAI.AIFunctionArguments args = null;
                Dictionary<string, object> normalized = null;
                LlmToolArgumentRepair.Outcome repair = null;
                bool isFinishTask = resolved.Metadata is FinishTaskTool;
                bool strictArguments = isFinishTask || aiFunc is IStrictNativeToolArguments;
                string validationError = isFinishTask
                    ? ValidateFinishTaskArguments(resolved: resolved)
                    : null;
                if (strictArguments && validationError == null && fc.Arguments != null)
                {
                    if (isFinishTask)
                    {
                        // WHY: bind validated JSON scalars without changing the raw values used for tracing.
                        args = new MEAI.AIFunctionArguments();
                        foreach (KeyValuePair<string, object> argument in fc.Arguments)
                            args[key: argument.Key] = argument.Value is JValue value ? value.Value : argument.Value;
                    }
                    else
                    {
                        args = new MEAI.AIFunctionArguments(arguments: fc.Arguments);
                    }
                }
                else if (!strictArguments && fc.Arguments != null)
                {
                    // WHY: shared chokepoint (LlmToolArgumentNormalizer) for ALL tool calls
                    // (native, text-extracted, function-call syntax). A copy keeps the raw
                    // tokens on FunctionCallContent for tracing.
                    normalized = LlmToolArgumentNormalizer.NormalizedCopy(arguments: fc.Arguments);

                    // WHY only for the raw AIFunction path: a delegated call_skill_tool target is repaired
                    // against its own function in TryResolveInvocation, and the proxy's two strings need none.
                    if (resolved.Invocation == null)
                        repair = LlmToolArgumentRepair.Repair(function: aiFunc, arguments: normalized);

                    args = new MEAI.AIFunctionArguments(arguments: normalized);
                }

                if (!strictArguments)
                    validationError = !string.IsNullOrEmpty(value: repair?.Refusal)
                        ? "Error: " + repair.Refusal
                        : ValidateRequiredArguments(toolName: fc.Name, aiFunc: aiFunc, arguments: normalized,
                            ignored: repair?.Ignored);
                if (!string.IsNullOrEmpty(value: validationError))
                {
                    sw.Stop();
                    _logger.Warn(message: $"[ToolPolicy] {fc.Name} rejected: {validationError}", tag: LogTag.Llm);
                    _eventPublisher.PublishFailed(info: info, error: validationError,
                        durationMs: sw.Elapsed.TotalMilliseconds);
                    AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: false,
                        durationMs: sw.Elapsed.TotalMilliseconds,
                        source: "schema-validation", detail: validationError));
                    LogCallLine(fc: fc, succeeded: false, durationMs: sw.Elapsed.TotalMilliseconds,
                        resultText: validationError);
                    return new ToolCallResult
                    {
                        Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: validationError),
                        Succeeded = false
                    };
                }

                // WHY: proves a binding failure STRUCTURALLY, before InvokeResolvedAsync is ever called, so
                // only THIS failure may be tagged "arg-conversion" (LlmToolArgumentPreflight). Runs only
                // for the raw AIFunction path (resolved.Invocation == null): here aiFunc is the proxy's
                // own function (tool_name/arguments_json - two strings that always bind), while the
                // delegated TARGET was already checked in TryResolveInvocation against its own schema
                // (required keys) and its own binder (the same structural preflight, on the exact
                // arguments the invocation will bind); a refusal there surfaces as resolved.Error above.
                if (!strictArguments && resolved.Invocation == null &&
                    !LlmToolArgumentPreflight.TryBindArgumentsStructurally(function: aiFunc, normalized: normalized,
                        bindingError: out string bindingError))
                {
                    sw.Stop();
                    // WHY a sentence instead of the schema: the finding already names the argument, what it must
                    // be and what was sent, which is all a retry needs.
                    string bindError = "Error: " + bindingError + " The tool was not run; send the call again with " +
                                       "a valid value.";
                    _logger.Warn(message: $"[ToolPolicy] {fc.Name} rejected: {bindingError}", tag: LogTag.Llm);
                    _eventPublisher.PublishFailed(info: info, error: bindError,
                        durationMs: sw.Elapsed.TotalMilliseconds);
                    AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: false,
                        durationMs: sw.Elapsed.TotalMilliseconds,
                        source: "arg-conversion", detail: bindError));
                    LogCallLine(fc: fc, succeeded: false, durationMs: sw.Elapsed.TotalMilliseconds,
                        resultText: bindError);
                    return new ToolCallResult
                    {
                        Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: bindError),
                        Succeeded = false
                    };
                }

                if (resolved.Metadata is not AskUserTool &&
                    ReplayOrBeginJournalCall(resolved: resolved, call: out journalCall, replayed: out string replayed))
                {
                    sw.Stop();
                    _eventPublisher.PublishCompleted(info: info, resultJson: SafeResultJson(result: replayed),
                        durationMs: 0d);
                    AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: true, durationMs: 0d,
                        source: "journal-replay", detail: replayed));
                    LogCallLine(fc: fc, succeeded: true, durationMs: 0d, resultText: replayed);
                    return new ToolCallResult
                    {
                        Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: replayed),
                        Succeeded = true
                    };
                }

                // WHY here, next to the journal mark and for the same reason: the scope is set inside this async call
                // chain, so the tool body (and only it) knows which agent a background job it starts belongs to.
                if (ToolJobs != null && ToolJobOwner != null)
                    ToolJobScope.Enter(registry: ToolJobs, owner: ToolJobOwner, traceId: _traceId);

                // WHY here too: a per-agent budget inside the tool body charges the agent that called.
                AgentSessionMember caller = ToolCaller ?? ToolJobOwner;
                if (caller != null) AgentToolCallerScope.Enter(caller: caller);

                AgentSessionMember historyCaller = caller ?? AgentToolCallerScope.HistoryCaller;
                bool asksPlayer = resolved.Metadata is AskUserTool;
                long? pageTokens = asksPlayer
                    ? AvailableInteractiveTokens(calls: pageCalls ?? new[] { fc }, current: fc)
                    : resolved.Metadata is IResultBudgetAwareLlmTool
                        ? AvailablePageTokens(calls: pageCalls ?? new[] { fc }) : null;

                async Task<object> InvokeTool(CancellationToken token)
                {
                    bool tracksInbox = Inbox?.TracksToolCalls == true;
                    if (tracksInbox || ModVerification != null)
                    {
                        string name = GetDuplicateToolName(resolved: resolved);
                        if (tracksInbox)
                            Inbox.RecordToolCall(name: name, arguments: GetDuplicateArguments(resolved: resolved));
                        ModVerification?.RecordToolCall(name: name,
                            arguments: resolved.Invocation?.Arguments ?? fc.Arguments);
                    }
                    // WHY: A host post may drop the execution context. Carry only history and page inputs.
                    using IDisposable historyScope = AgentToolCallerScope.EnterHistoryCaller(caller: historyCaller);
                    using LlmToolResultBudget pageBudget = pageTokens.HasValue
                        ? new LlmToolResultBudget(maxCharacters: asksPlayer ? 0 : _settings.MaxToolResultChars,
                            tokens: pageTokens.Value,
                            estimate: _resultTokenEstimator == null ? null : _resultTokenEstimator.EstimateText)
                        : null;
                    return await InvokeResolvedAsync(resolved: resolved, function: aiFunc, arguments: args,
                        cancellationToken: token, guard: guard);
                }

                // WHY: MEAI owns argument binding. Exceptions crossing its invocation boundary
                // are conservatively treated as possibly invoked, so a retry cannot repeat a mutation.
                ILlmAsyncMarshaler marshaler =
                    _settings.ToolInvocationMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
                int toolTimeoutMs = resolved.Metadata?.ToolTimeoutMsOverride ?? _settings.DefaultToolTimeoutMs;
                object result;
                if (toolTimeoutMs > 0)
                {
                    using CancellationTokenSource cts =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                    // WHY NOT CancelAfter: it is backed by System.Threading.Timer, which never fires in a
                    // Unity WebGL player. The per-call tool timeout would then not exist there at all — a
                    // tool body that never returns would hang the whole turn instead of failing with the
                    // message below. The host schedules this delay on its own loop, where no timer is needed.
                    Task timeoutDelay = marshaler.DelayAsync(milliseconds: toolTimeoutMs, cancellationToken: cts.Token);
                    try
                    {
                        Task<object> invokeTask = marshaler
                            .InvokeAsync<object>(
                                () => InvokeTool(token: cts.Token),
                                cancellationToken: cts.Token);
                        TraceStep(fc: fc, step: "invoke-started", detail: invokeTask.IsCompleted ? "sync" : "async");

                        await Task.WhenAny(invokeTask, timeoutDelay);
                        TraceStep(fc: fc, step: "raced", detail: invokeTask.IsCompleted ? "invoke" : "timeout");

                        // Whoever lost the race stops here: on a timeout this cancellation is what makes the
                        // tool body observe the deadline, on a normal finish it releases the delay the host
                        // still has scheduled. Cancel is idempotent, so one unconditional call covers both.
                        cts.Cancel();
                        if (!invokeTask.IsCompleted)
                        {
                            // WHY: A cancellation-ignoring body cannot hold the request forever. Its
                            // outcome is unknown, so stop future calls and prohibit retrying this turn.
                            Interlocked.Exchange(location1: ref _hasAbandonedInvocation, value: 1);
                            _ = ObserveAsync(task: invokeTask);
                            cancellationToken.ThrowIfCancellationRequested();
                            throw new OperationCanceledException(token: cts.Token);
                        }

                        result = await invokeTask;
                        TraceStep(fc: fc, step: "result-awaited", detail: null);
                    }
                    catch (OperationCanceledException ex) when (
                        ex is not AiTurnCommit.RevokedException && !cancellationToken.IsCancellationRequested)
                    {
                        // Tool-level timeout fired, not outer cancellation
                        sw.Stop();
                        string timeoutMsg = $"Error: Tool '{fc.Name}' timed out after {toolTimeoutMs}ms";
                        JournalInterrupted(call: journalCall, reason: "it timed out after " + toolTimeoutMs + " ms");
                        _logger.Warn(message: $"[ToolPolicy] Timeout: {timeoutMsg}", tag: LogTag.Llm);
                        _eventPublisher.PublishFailed(info: info, error: timeoutMsg,
                            durationMs: sw.Elapsed.TotalMilliseconds);
                        int timeoutTraceIndex = AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: false,
                            durationMs: sw.Elapsed.TotalMilliseconds,
                            source: "timeout", detail: timeoutMsg));
                        LogCallLine(fc: fc, succeeded: false, durationMs: sw.Elapsed.TotalMilliseconds,
                            resultText: timeoutMsg);
                        return new ToolCallResult
                        {
                            Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: timeoutMsg),
                            Succeeded = false,
                            TraceIndex = timeoutTraceIndex
                        };
                    }
                    finally
                    {
                        // The losing delay is FAULTED, not merely cancelled, whenever a host bridges a
                        // cancelled UniTask into a Task (AsTask turns cancellation into an exception), so it
                        // has to be observed in every outcome or it resurfaces as UnobservedTaskException.
                        _ = ObserveAsync(task: timeoutDelay);
                    }
                }
                else
                {
                    // No per-call deadline: either globally (DefaultToolTimeoutMs <= 0) or for this tool
                    // alone (ILlmTool.ToolTimeoutMsOverride <= 0). The body is invoked with the REQUEST
                    // token, so LlmRequestTimeoutSeconds — an idle budget re-armed by tool-call events and
                    // streamed chunks, enforced by TimeoutLlmClientDecorator and, on Unity, by
                    // CoreAiChatService's PlayerLoop timer — remains the only thing that ends a tool body
                    // that never returns.
                    result = await marshaler.InvokeAsync<object>(
                        () => InvokeTool(token: cancellationToken),
                        cancellationToken: cancellationToken);
                    TraceStep(fc: fc, step: "result-awaited", detail: "no-timeout");
                }

                sw.Stop();
                LlmToolImageResult imageResult = result as LlmToolImageResult;
                AskUserTool.PlayerResult playerResult = result as AskUserTool.PlayerResult;
                string resultText = playerResult?.Json ??
                    NormalizeToolResultText(result: imageResult != null ? imageResult.Text : result);
                bool succeeded = IsToolResultSuccess(resultText: resultText);
                bool playerResponse = playerResult != null || (succeeded && resolved.Metadata is AskUserTool);
                // WHY: images never travel inside the tool message text. A typed result already carries them
                // out-of-band; a legacy camera result with a base64 dataUrl is parsed and decoded ONCE here and
                // converted to the same typed form, so SmartToolCallingChatClient lifts it without parsing it
                // again. Only images a vision model can receive are kept (the same rule as the lifter); anything
                // else stays ordinary text and follows the size policy below.
                if (imageResult != null)
                {
                    imageResult = imageResult.KeepDeliverable();
                    resultText = NormalizeToolResultText(result: imageResult.Text);
                }
                else if (succeeded && SmartToolCallingChatClient.IsCameraToolName(name: fc.Name) &&
                         SmartToolCallingChatClient.TryReadLiftableCameraImage(
                             resultText: resultText, payload: out JObject cameraResult,
                             image: out AiAttachment cameraImage))
                {
                    cameraResult.Remove(propertyName: "dataUrl");
                    cameraResult[propertyName: "imageAttached"] = true;
                    imageResult = LlmToolImageResult.FromLegacyCameraResult(
                        originalText: resultText, liftedText: cameraResult.ToString(formatting: Formatting.None),
                        image: cameraImage);
                    resultText = imageResult.Text;
                }

                if (!playerResponse && repair != null && repair.Ignored.Count > 0)
                    resultText = WithArgumentNote(resultText: resultText,
                        note: LlmToolArgumentRepair.DescribeIgnored(toolName: fc.Name, ignored: repair.Ignored));

                if (imageResult != null && !ReferenceEquals(objA: resultText, objB: imageResult.Text))
                    imageResult = imageResult.WithText(text: resultText);

                if (_settings.LogMeaiToolCallingSteps)
                    _logger.Info(
                        message: $"[ToolPolicy] {fc.Name}: {(succeeded ? "SUCCESS" : "FAILED")}", tag: LogTag.Llm);

                double elapsedMs = sw.Elapsed.TotalMilliseconds;
                string preview = playerResponse ? AskUserTool.PlayerResult.Preview : resultText;
                JournalFinished(call: journalCall, resultText: preview, succeeded: succeeded);
                if (!AiTurnCommit.Try(guard, () =>
                    {
                        string resultJson = SafeResultJson(result: preview);
                        if (succeeded)
                            _eventPublisher.PublishCompleted(info: info, resultJson: resultJson, durationMs: elapsedMs);
                        else
                            _eventPublisher.PublishFailed(info: info, error: resultJson, durationMs: elapsedMs);
                    }))
                {
                    throw new AiTurnCommit.RevokedException();
                }

                int traceIndex = AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: succeeded, durationMs: elapsedMs,
                    source: "native",
                    detail: preview));
                LogCallLine(fc: fc, succeeded: succeeded, durationMs: elapsedMs, resultText: preview);

                // WHY: the flag is raised HERE, on the only path that knows the call actually produced a
                // successful result. A failing turn-ending tool must keep its ordinary error round: the
                // model is the only thing that can recover from it, and cutting the turn would leave the
                // student in front of a card that was never shown.
                if (succeeded && resolved.Metadata?.EndsTurn == true)
                    Interlocked.Exchange(location1: ref _turnEndingToolSucceeded, value: 1);

                // Notify subscribers
                try
                {
                    AiTurnCommit.Try(guard, () => _notifier.NotifyToolExecuted(roleId: _roleId, toolName: fc.Name,
                        arguments: fc.Arguments, result: playerResponse ? preview : result));
                }
                catch (Exception notifyEx)
                {
                    _logger.Warn(
                        message: $"[ToolPolicy] Notification error for tool '{fc.Name}': {notifyEx.Message}",
                        tag: LogTag.Llm);
                }

                MEAI.FunctionResultContent deliveredResult = new(callId: fc.CallId,
                    result: imageResult != null ? (object)imageResult : resultText);
                if (resolved.Metadata is IToolLoopDraftFactProvider provider &&
                    (resolved.Metadata.Name == "manage_mods" && (fc.Name == "manage_mods" || fc.Name == "file")))
                {
                    IReadOnlyList<ToolLoopDraftFact> facts = provider.GetDraftFacts(result: resultText);
                    if (facts.Count > 0)
                        deliveredResult.AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                            { [ToolLoopDraftFact.MetadataKey] = facts };
                }

                return new ToolCallResult
                {
                    Result = deliveredResult,
                    Succeeded = succeeded,
                    TraceIndex = traceIndex,
                    ResultSizing = playerResponse
                        ? new ResultSizeOptions { PreserveStructure = true }
                        : ResolveResultSizing(resolved: resolved, resultText: resultText)
                };
            }
            catch (OperationCanceledException ex) when (
                ex is AiTurnCommit.RevokedException || cancellationToken.IsCancellationRequested)
            {
                // Outer cancellation must propagate; it is never converted into a "failed result".
                // (Tool-level timeouts are handled above and surfaced as a normal error result instead.)
                JournalInterrupted(call: journalCall, reason: "its request was cancelled while it ran");
                throw;
            }
            catch (Exception ex)
            {
                // The schema hint is appended based on the SHAPE of the exception - it is text for the
                // model only, so that it re-issues the arguments instead of guessing from an opaque
                // message. It does not affect the trace source below - see LooksLikeArgumentConversionError.
                string errorMessage = DescribeReflectionConversion(ex: ex) ?? ex.Message;
                if (LooksLikeArgumentConversionError(ex: ex))
                {
                    string schemaHint = BuildSchemaRetryHint(toolName: fc.Name, aiFunc: aiFunc);
                    if (!string.IsNullOrEmpty(value: schemaHint)) errorMessage = $"{errorMessage} {schemaHint}";
                }

                JournalFinished(call: journalCall, resultText: "threw: " + errorMessage, succeeded: false);

                _logger.Error(message: $"[ToolPolicy] {fc.Name} threw: {errorMessage}", tag: LogTag.Llm);
                _eventPublisher.PublishFailed(info: BuildInfo(fc: fc), error: errorMessage, durationMs: 0d);
                // WHY: a genuine argument-binding failure is caught STRUCTURALLY, before InvokeResolvedAsync
                // is ever reached (see TryBindArgumentsStructurally). Tool bodies convert their own
                // exceptions to error results; first-party tools and DelegateLlmTool enforce this. So any
                // exception that still reaches THIS catch has already crossed into (or past) the tool body,
                // and is ALWAYS conservatively tagged "native" to block retries after a possible side
                // effect — this boundary can never prove the body was not entered, no matter the exception's
                // type or message.
                int traceIndex = AddTrace(trace: new LlmToolCallTrace(name: fc.Name ?? "", success: false, durationMs: 0d,
                    source: "native", detail: errorMessage));
                LogCallLine(fc: fc, succeeded: false, durationMs: 0d, resultText: $"threw: {errorMessage}");
                string resultText = $"Error: {errorMessage}";
                return new ToolCallResult
                {
                    Result = new MEAI.FunctionResultContent(callId: fc.CallId, result: resultText),
                    Succeeded = false,
                    TraceIndex = traceIndex,
                    ResultSizing = ResolveResultSizing(resolved: resolved, resultText: resultText)
                };
            }
        }

        private ResultSizeOptions ResolveResultSizing(ResolvedCall resolved, string resultText)
        {
            int hardCap = _settings.MaxToolResultChars;
            if (hardCap > 0 && resultText.Length > hardCap &&
                resolved.Metadata is ILlmToolResultHardCapExemption exemption)
            {
                try
                {
                    if (exemption.IsResultExemptFromHardCap(result: resultText)) hardCap = 0;
                }
                catch (Exception ex)
                {
                    _logger.Warn(message: $"[ToolPolicy] Tool '{resolved.Call.Name}' hard cap exemption failed: {ex.Message}",
                        tag: LogTag.Llm);
                }
            }

            return new ResultSizeOptions
            {
                Adviser = resolved.Metadata as ILlmToolResultCutAdvice,
                Fallback = resolved.Metadata as ILlmToolResultCutFallback,
                AdviceName = resolved.Invocation?.Name ?? resolved.Call.Name,
                AdviceArguments = resolved.Invocation?.Arguments ?? resolved.Call.Arguments,
                IsSkillRead = ReadSkillLlmTool.IsReadSkillProxy(proxy: resolved.Metadata),
                HardCap = hardCap,
                WarnChars = _settings.ToolResultWarnChars
            };
        }

        /// <summary>
        /// The refusal of a <c>call_skill_tool</c> call on a role that is not offered it (its skills have no tools):
        /// names the direct tool the call wraps when the role has it; null for any other unknown name.
        /// </summary>
        private string DescribeUnofferedSkillProxyCall(MEAI.FunctionCallContent fc)
        {
            if (!string.Equals(a: fc?.Name, b: "call_skill_tool",
                    comparisonType: StringComparison.OrdinalIgnoreCase)) return null;

            string wrapped = fc.Arguments != null && fc.Arguments.TryGetValue(key: "tool_name", value: out object raw)
                ? LlmToolArgumentNormalizer.NormalizeValue(token: raw as JToken)?.ToString() ?? raw?.ToString()
                : null;
            string direct = string.IsNullOrWhiteSpace(value: wrapped)
                ? null
                : GetCanonicalToolName(name: wrapped.Trim(), match: out _, ambiguous: out _);
            return "Error: " + CallSkillToolLlmTool.DescribeNotOffered(directToolName: direct);
        }

        /// <summary>What a cut result says first when its tool gives no advice of its own.</summary>
        internal const string GenericCutAdvice =
            "Do not repeat this call; ask for less instead (a narrower filter, a range or a smaller count).";

        private int ResolveResultContextWindow()
        {
            int reported = _resultCompaction?.ContextWindowTokens ?? 0;
            if (reported > 0 && reported < CoreAISettings.UnlimitedContextWindowTokens) return reported;
            return _settings.AssumedContextWindowTokens;
        }

        private bool HasExplicitResultContextWindow()
        {
            int reported = _resultCompaction?.ContextWindowTokens ?? 0;
            return reported > 0 && reported < CoreAISettings.UnlimitedContextWindowTokens;
        }

        private List<MEAI.AIContent> ProjectBatchResults(IReadOnlyList<ToolCallResult> outcomes,
            IReadOnlyList<MEAI.FunctionCallContent> calls)
        {
            int? assistantTokens = _resultBatchAssistantTokens;
            _resultBatchAssistantTokens = null;
            if (TurnEndingToolSucceeded)
                return outcomes.Select(outcome => (MEAI.AIContent)outcome.Result).ToList();

            bool preservePlayerResult = outcomes.Any(outcome => outcome.ResultSizing.PreserveStructure);
            long room = AvailableResultTokens(calls: calls, assistantTokens: assistantTokens,
                interactive: preservePlayerResult);
            List<MEAI.AIContent> results = ProjectResults(outcomes: outcomes, calls: calls, room: room,
                preservePlayerResult: preservePlayerResult);
            lock (_traceLock)
                for (int i = 0; i < outcomes.Count; i++)
                    if (outcomes[index: i].TraceIndex is int traceIndex &&
                        results[index: i] is MEAI.FunctionResultContent result && !string.IsNullOrEmpty(value: result.CallId))
                    {
                        _pendingDeliveries[key: result.CallId] =
                            (traceIndex, ResultText(result: result), _executedTraces[index: traceIndex].DeliveredDetail);
                        if (outcomes[index: i].ResultSizing.PreserveStructure)
                        {
                            _pendingPlayerDeliveries ??= new HashSet<string>(comparer: StringComparer.Ordinal);
                            _pendingPlayerDeliveries.Add(item: result.CallId);
                        }
                    }

            return results;
        }

        private long AvailablePageTokens(IReadOnlyList<MEAI.FunctionCallContent> calls)
        {
            long room = AvailableResultTokens(calls: calls, assistantTokens: _resultBatchAssistantTokens);
            // WHY: A paged result uses its share of the known batch. Streaming can discover more
            // calls after this one starts, so the final projection still enforces the full budget.
            return room == long.MaxValue ? room : room / calls.Count;
        }

        private long AvailableInteractiveTokens(IReadOnlyList<MEAI.FunctionCallContent> calls,
            MEAI.FunctionCallContent current)
        {
            long room = AvailableResultTokens(calls: calls, assistantTokens: _resultBatchAssistantTokens, interactive: true);
            if (room == long.MaxValue || calls.Count == 1) return room;

            foreach (MEAI.FunctionCallContent call in calls)
                if (!ReferenceEquals(objA: call, objB: current))
                    room -= _resultTokenEstimator.EstimateText(text: DeliveryFailure(toolName: call?.Name,
                        size: int.MaxValue, contextCut: true, brief: true));
            return room / calls.Count;
        }

        private long AvailableResultTokens(IReadOnlyList<MEAI.FunctionCallContent> calls, int? assistantTokens,
            bool interactive = false)
        {
            int window = ResolveResultContextWindow();
            return _resultTokenEstimator == null || window <= 0 ? long.MaxValue :
                (long)window - (interactive ? _interactivePrefixTokens ?? _fixedResultContextTokens : _fixedResultContextTokens) -
                ToolLoopCompaction.ResolveReserve(options: _resultCompaction, maxOutputTokens: _resultMaxOutputTokens,
                    contextWindow: window) -
                ToolLoopCompaction.EstimateResultBatchOverhead(calls: calls, assistantTokens: assistantTokens,
                    estimator: _resultTokenEstimator);
        }

        private void SetDeliveredDetail(ToolCallResult outcome, string text)
        {
            if (!outcome.TraceIndex.HasValue) return;

            lock (_traceLock)
            {
                int index = outcome.TraceIndex.Value;
                _executedTraces[index] = _executedTraces[index].WithDeliveredDetail(text: text);
            }
        }

        /// <summary>Updates replay history for the unaccepted deliveries actually carried by the request.</summary>
        internal bool RecordToolDelivery(IReadOnlyList<MEAI.ChatMessage> messages, bool refused)
        {
            if (_pendingDeliveries.Count == 0) return false;

            bool matched = false;
            lock (_traceLock)
                foreach (MEAI.ChatMessage message in messages)
                    foreach (MEAI.AIContent content in message.Contents)
                    {
                        if (content is not MEAI.FunctionResultContent result || string.IsNullOrEmpty(value: result.CallId) ||
                            !_pendingDeliveries.TryGetValue(key: result.CallId, value: out (int TraceIndex, string Text, string DeliveredDetail) delivery) ||
                            !string.Equals(a: delivery.Text, b: ResultText(result: result), comparisonType: StringComparison.Ordinal))
                            continue;

                        matched = true;
                        LlmToolCallTrace trace = _executedTraces[index: delivery.TraceIndex];
                        string detail = refused
                            ? $"The provider refused the request for length. Result from '{trace.Name}' ({trace.Detail.Length} characters). " +
                              "Request a smaller result if needed."
                            : delivery.DeliveredDetail;
                        _executedTraces[index: delivery.TraceIndex] = trace.WithDeliveredDetail(text: detail);
                        if (!refused)
                        {
                            _pendingDeliveries.Remove(key: result.CallId);
                            _pendingPlayerDeliveries?.Remove(item: result.CallId);
                        }
                    }

            return matched;
        }

        internal LlmClientException ClassifyToolResultRefusal(LlmClientException cause)
        {
            return LoggingLlmClientDecorator.HasInvokedToolCalls(traces: ExecutedTraces)
                ? new LlmClientException(cause: cause, errorCode: LlmErrorCode.ToolResultDeliveryFailed)
                : cause;
        }

        internal async Task<MEAI.ChatResponse> TrackCompactionDeliveryAsync(IReadOnlyList<MEAI.ChatMessage> messages,
            Func<Task<MEAI.ChatResponse>> send)
        {
            try
            {
                MEAI.ChatResponse response = await send();
                RecordToolDelivery(messages: messages, refused: false);
                return response;
            }
            catch (LlmClientException ex) when (ex.ErrorCode == LlmErrorCode.ContextLengthExceeded)
            {
                RecordToolDelivery(messages: messages, refused: true);
                throw;
            }
        }

        private List<MEAI.AIContent> ProjectResults(IReadOnlyList<ToolCallResult> outcomes,
            IReadOnlyList<MEAI.FunctionCallContent> calls, long room, bool preservePlayerResult)
        {
            List<MEAI.AIContent> results = new(capacity: outcomes.Count);
            if (room == long.MaxValue)
            {
                for (int i = 0; i < outcomes.Count; i++)
                    results.Add(item: ProjectResult(outcome: outcomes[index: i], call: calls[index: i],
                        availableTokens: long.MaxValue, advisoryTokens: long.MaxValue, contextFailure: null));

                return results;
            }

            int[] minimum = new int[outcomes.Count];
            int[] whole = new int[outcomes.Count];
            string[] failures = new string[outcomes.Count];
            long pendingWhole = 0;
            for (int i = 0; i < outcomes.Count; i++)
            {
                whole[i] = EstimateResult(result: outcomes[index: i].Result, toolName: calls[index: i]?.Name);
                pendingWhole += whole[i];
            }

            // WHY: use compact failure notices only when the normal notices cannot all fit.
            long pendingMinimum = MinimumCost(brief: false);
            if (room < pendingMinimum)
                pendingMinimum = MinimumCost(brief: true);
            if (room < pendingMinimum && !preservePlayerResult)
                room = pendingMinimum;

            for (int i = 0; i < outcomes.Count; i++)
            {
                pendingMinimum -= minimum[i];
                pendingWhole -= whole[i];
                MEAI.FunctionResultContent result = ProjectResult(outcome: outcomes[index: i],
                    call: calls[index: i], availableTokens: room - pendingMinimum,
                    advisoryTokens: room - pendingWhole, contextFailure: failures[i]);
                int tokens = EstimateResult(result: result, toolName: calls[index: i]?.Name);
                results.Add(item: result);
                room -= tokens;
            }

            return results;

            long MinimumCost(bool brief)
            {
                long cost = 0;
                for (int i = 0; i < outcomes.Count; i++)
                {
                    failures[i] = DeliveryFailure(toolName: calls[index: i]?.Name,
                        size: ResultText(result: outcomes[index: i].Result).Length, contextCut: true, brief: brief);
                    minimum[i] = MinimumFor(i: i, failure: failures[i]);
                    cost += minimum[i];
                }

                return cost;
            }

            int MinimumFor(int i, string failure)
            {
                if (outcomes[index: i].ResultSizing.PreserveStructure) return whole[i];
                int failureTokens = _resultTokenEstimator.EstimateText(text: failure);
                return ExceedsHardCap(sizing: outcomes[index: i].ResultSizing,
                    length: ResultText(result: outcomes[index: i].Result).Length)
                    ? failureTokens
                    : Math.Min(val1: whole[i], val2: failureTokens);
            }
        }

        private int EstimateResult(MEAI.FunctionResultContent result, string toolName)
        {
            return _resultTokenEstimator.EstimateText(text: ResultText(result: result)) +
                   EstimateImageFeedback(result: result, toolName: toolName);
        }

        private int EstimateImageFeedback(MEAI.FunctionResultContent result, string toolName)
        {
            if (result.Result is not LlmToolImageResult image || image.Images.Count == 0) return 0;

            // WHY: multiple camera results can share one feedback message. Charging each is safe during projection.
            string prompt = SmartToolCallingChatClient.UsesCameraFeedback(toolName: toolName, result: image)
                ? ToolCallHistoryTrimmer.CameraFeedbackPrompt
                : ToolCallHistoryTrimmer.ToolImageFeedbackPrompt(toolName: toolName, imageCount: image.Images.Count);
            return ToolLoopCompaction.EstimateResultImages(images: image.Images.Count, feedbackPrompt: prompt,
                estimator: _resultTokenEstimator);
        }

        private static string ResultText(MEAI.FunctionResultContent result)
        {
            return result.Result is LlmToolImageResult image ? image.Text : result.Result?.ToString() ?? "";
        }

        private static bool ExceedsHardCap(ResultSizeOptions sizing, int length)
        {
            return !sizing.IsSkillRead && sizing.HardCap > 0 && length > sizing.HardCap;
        }

        private MEAI.FunctionResultContent ProjectResult(ToolCallResult outcome, MEAI.FunctionCallContent call,
            long availableTokens, long advisoryTokens, string contextFailure)
        {
            MEAI.FunctionResultContent result = outcome.Result;
            ResultSizeOptions sizing = outcome.ResultSizing;
            if (sizing.PreserveStructure) return result;

            string text = ResultText(result: result);
            bool hardCut = ExceedsHardCap(sizing: sizing, length: text.Length);
            bool hasBudget = availableTokens != long.MaxValue;
            int imageTokens = hasBudget ? EstimateImageFeedback(result: result, toolName: call?.Name) : 0;
            long textTokens = availableTokens - imageTokens;
            // WHY: skill reads are delivered whole by default; the assumed window is only a
            // fallback budget, not a host cap, so it must not cut a skill read. An explicit
            // window still applies the context safety net (see the long-skill cut tests).
            bool wholeSkillRead = sizing.IsSkillRead && !HasExplicitResultContextWindow();
            bool contextCut = !hardCut && !wholeSkillRead && hasBudget &&
                              _resultTokenEstimator.EstimateText(text: text) > textTokens;
            if (!hardCut && !contextCut && (sizing.WarnChars <= 0 || text.Length <= sizing.WarnChars))
                return result;

            if (hardCut || contextCut)
            {
                if (sizing.Fallback != null)
                {
                    string fallback = ResolveCutFallback(sizing: sizing, text: text, toolName: call?.Name);
                    if (fallback != null && !ExceedsHardCap(sizing: sizing, length: fallback.Length) &&
                        (!hasBudget || _resultTokenEstimator.EstimateText(text: fallback) <= availableTokens))
                    {
                        SetDeliveredDetail(outcome: outcome, text: fallback);
                        return WithDeliveredText(result: result, text: fallback, keepImages: false);
                    }
                }

                string advice = ResolveCutAdvice(sizing: sizing, toolName: call?.Name, isPartial: true) ?? GenericCutAdvice;
                using JsonDocument json = ParseResultJson(text: text);
                int maxHead = hardCut ? sizing.HardCap : text.Length - 1;
                int shown = SafeResultPrefixLength(text: text, length: maxHead);
                string delivered = shown > 0
                    ? FormatCutResult(text: text, shown: shown, advice: advice, contextCut: false,
                        structured: json != null)
                    : DeliveryFailure(toolName: call?.Name, size: text.Length, contextCut: false);
                if (contextCut || hasBudget && _resultTokenEstimator.EstimateText(text: delivered) > textTokens)
                {
                    contextCut = true;
                    shown = FindFittingHead(text: text, maxHead: maxHead, textTokens: textTokens, advice: advice,
                        structured: json != null);
                    delivered = shown > 0
                        ? FormatCutResult(text: text, shown: shown, advice: advice, contextCut: true,
                            structured: json != null)
                        : contextFailure ?? DeliveryFailure(toolName: call?.Name, size: text.Length, contextCut: true);
                }

                _logger.Info(
                    message: $"[ToolPolicy] Tool '{call?.Name}' result truncated: {text.Length} -> {shown} chars",
                    tag: LogTag.Llm);
                SetDeliveredDetail(outcome: outcome, text: delivered);
                return WithDeliveredText(result: result, text: delivered, keepImages: shown > 0);
            }

            bool logSize = false;
            if (_settings.LogMeaiToolCallingSteps)
                lock (_traceLock)
                    logSize = _reportedLargeResults.Add(item: sizing.AdviceName ?? call?.Name ?? "");
            if (logSize)
                _logger.Info(message: $"[ToolPolicy] Tool '{call?.Name}' returned {text.Length} chars " +
                                      $"(advisory threshold: {sizing.WarnChars}).", tag: LogTag.Llm);
            if (sizing.IsSkillRead) return result;

            using JsonDocument parsed = ParseResultJson(text: text);
            if (parsed != null && (parsed.RootElement.ValueKind != JsonValueKind.Object ||
                                   parsed.RootElement.TryGetProperty(propertyName: ResultSizeAdvisoryField, value: out _)))
                return result;

            string note = $"Result size: {text.Length} characters.";
            string advisory = ResolveCutAdvice(sizing: sizing, toolName: call?.Name, isPartial: false);
            if (advisory != null)
                note += " " + (parsed == null
                    ? string.Join(separator: " ", values: advisory.Split(
                        separator: new[] { '\r', '\n' }, options: StringSplitOptions.RemoveEmptyEntries)
                        .Select(line => line.Trim()))
                    : advisory);
            string advised = parsed == null
                ? text + "\n[" + note + "]"
                : text.Insert(startIndex: text.LastIndexOf(value: '}'),
                    value: (parsed.RootElement.EnumerateObject().MoveNext() ? "," : "") +
                           JsonConvert.ToString(value: ResultSizeAdvisoryField) + ":" +
                           JsonConvert.ToString(value: note));
            return !hasBudget || _resultTokenEstimator.EstimateText(text: advised) <=
                Math.Min(val1: textTokens, val2: advisoryTokens - imageTokens)
                ? WithDeliveredText(result: result, text: advised, keepImages: true)
                : result;
        }

        private int FindFittingHead(string text, int maxHead, long textTokens, string advice, bool structured)
        {
            int low = 1;
            int high = maxHead;
            int best = 0;
            while (textTokens > 0 && low <= high)
            {
                int middle = low + (high - low) / 2;
                int shown = SafeResultPrefixLength(text: text, length: middle);
                string candidate = FormatCutResult(text: text, shown: shown, advice: advice, contextCut: true,
                    structured: structured);
                if (_resultTokenEstimator.EstimateText(text: candidate) <= textTokens)
                {
                    best = shown;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return best;
        }

        private static JsonDocument ParseResultJson(string text)
        {
            try
            {
                return JsonDocument.Parse(json: text, options: new JsonDocumentOptions { MaxDepth = int.MaxValue });
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
            catch (System.Text.EncoderFallbackException)
            {
                return null;
            }
        }

        private static int SafeResultPrefixLength(string text, int length)
        {
            if (length <= 0) return 0;

            int end = length;
            while (end > 0)
            {
                char last = text[index: end - 1];
                if (last == '\n' || last == '\r' && (end == text.Length || text[index: end] != '\n'))
                    return end;
                end--;
            }

            char lastChar = text[index: length - 1];
            return char.IsHighSurrogate(c: lastChar) || lastChar == '\r' && length < text.Length && text[index: length] == '\n'
                ? length - 1
                : length;
        }

        private static string FormatCutResult(string text, int shown, string advice, bool contextCut, bool structured)
        {
            string reason = contextCut ? "Result cut by the context-window safety net" : "Result cut";
            string note = $"{reason}: only the first {shown} of {text.Length} characters are available. {advice}";
            string head = text.Substring(startIndex: 0, length: shown);
            return structured
                ? JsonConvert.SerializeObject(value: new
                    { delivery_status = "partial", notice = note, original_chars = text.Length, shown_chars = shown, head })
                : $"[{reason}: only the first {shown} of {text.Length} characters are below; the rest is missing. " +
                  advice + "]\n" + head + $"\n{TruncatedResultMarker}{text.Length} chars total -> {shown} shown]";
        }

        private static string DeliveryFailure(string toolName, int size, bool contextCut, bool brief = false)
        {
            string limit = contextCut ? "the context-window safety net" : "the host hard cap";
            return JsonConvert.SerializeObject(value: new
            {
                ok = false,
                delivery_status = "failed",
                error = brief
                    ? $"{limit}: '{toolName ?? "tool"}', {size} characters. Request a smaller result."
                    : $"Could not deliver '{toolName ?? "tool"}' ({size} characters) within {limit}. " +
                        "Request a smaller result if available or raise the delivery limit.",
                original_chars = size,
                shown_chars = 0
            });
        }

        private static MEAI.FunctionResultContent WithDeliveredText(MEAI.FunctionResultContent result, string text,
            bool keepImages)
        {
            return new MEAI.FunctionResultContent(callId: result.CallId,
                result: keepImages && result.Result is LlmToolImageResult image ? (object)image.WithText(text: text) : text)
                { AdditionalProperties = result.AdditionalProperties };
        }

        private string ResolveCutAdvice(ResultSizeOptions sizing, string toolName, bool isPartial)
        {
            if (sizing.Adviser == null) return null;

            try
            {
                string advice = sizing.Adviser.AdviseOnCut(functionName: sizing.AdviceName,
                    arguments: sizing.AdviceArguments, isPartial: isPartial);
                return string.IsNullOrWhiteSpace(value: advice) ? null : advice.Trim();
            }
            catch (Exception ex)
            {
                _logger.Warn(message: $"[ToolPolicy] {toolName}: AdviseOnCut threw: {ex.Message}", tag: LogTag.Llm);
                return null;
            }
        }

        private string ResolveCutFallback(ResultSizeOptions sizing, string text, string toolName)
        {
            try
            {
                string fallback = sizing.Fallback.GetResultCutFallback(result: text);
                return string.IsNullOrWhiteSpace(value: fallback) || fallback.Length >= text.Length ? null : fallback;
            }
            catch (Exception ex)
            {
                _logger.Warn(message: $"[ToolPolicy] {toolName}: GetResultCutFallback threw: {ex.Message}", tag: LogTag.Llm);
                return null;
            }
        }

        /// <summary>
        /// <paramref name="resultText"/> with <paramref name="note"/> added: as an <c>argument_note</c> field of a JSON
        /// object result, else as a last line.
        /// </summary>
        internal static string WithArgumentNote(string resultText, string note)
        {
            if (resultText != null &&
                resultText.TrimStart().StartsWith(value: "{", comparisonType: StringComparison.Ordinal))
                try
                {
                    JObject parsed = JObject.Parse(json: resultText);
                    parsed[propertyName: "argument_note"] = parsed[propertyName: "argument_note"] is JValue
                    {
                        Type: JTokenType.String
                    } existing
                        ? existing.Value<string>() + " " + note
                        : note;
                    return parsed.ToString(formatting: Formatting.None);
                }
                catch (JsonReaderException)
                {
                    // WHY: text that merely starts with a brace takes the note as a last line below.
                }

            return (resultText ?? "") + "\nNote: " + note;
        }

        private static async Task<object> InvokeResolvedAsync(ResolvedCall resolved,
            MEAI.AIFunction function, MEAI.AIFunctionArguments arguments, CancellationToken cancellationToken,
            IAiTurnCommitGuard guard = null)
        {
            if (ToolCallJournalScope.IsInvocationRetired)
                throw new OperationCanceledException(message: "The sub-agent step ended before this tool call.");

            async Task<object> InvokeToolAsync()
            {
                if (guard != null) cancellationToken.ThrowIfCancellationRequested();
                return resolved.Invocation != null
                    ? await resolved.Invocation.InvokeAsync(cancellationToken: cancellationToken)
                    : await function.InvokeAsync(arguments: arguments, cancellationToken: cancellationToken);
            }

            Task<object> invocation = null;
            if (!AiTurnCommit.Try(guard, () => invocation = InvokeToolAsync()))
                throw new AiTurnCommit.RevokedException();

            object result = await invocation;
            AiTurnCommit.ThrowIfRevoked(guard);
            return result;
        }

        /// <summary>
        /// Whether an invocation exception looks like an argument-conversion failure. Used ONLY for the
        /// text of the schema hint; it affects neither the trace source nor retry safety - those are
        /// decided by the conservative classification at the invocation boundary. The whole chain is
        /// inspected: MEAI often wraps the real JsonException/FormatException in an outer
        /// InvalidOperationException.
        /// </summary>
        internal static bool LooksLikeArgumentConversionError(Exception ex)
        {
            for (Exception current = ex; current != null; current = current.InnerException)
            {
                if (current is JsonException ||
                    current is System.Text.Json.JsonException ||
                    current is InvalidCastException ||
                    current is FormatException)
                    return true;

                // An ArgumentNullException is an infrastructure "a required value was missing"
                // failure (the known one is ArgumentNullException("format") from a serializer),
                // never a shape mismatch the model can fix by re-sending a schema. A plain
                // ArgumentException stays a conversion signal.
                if (current is ArgumentException && !(current is ArgumentNullException)) return true;

                if (current.Message != null &&
                    current.Message.IndexOf(value: "convert", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The retry suffix of a call that failed on an argument's shape: "Expected parameters: a (string,
        /// required), b (integer)." from the schema the binder enforces, or an empty string when no meaningful
        /// schema is known for the tool.
        /// </summary>
        /// <remarks>
        /// WHY a list instead of the schema: the schema repeated every description (up to 1,200 characters) to a
        /// model whose fix is one argument's name or type.
        /// </remarks>
        private string BuildSchemaRetryHint(string toolName, MEAI.AIFunction aiFunc)
        {
            string parameters =
                LlmToolArgumentRepair.ParameterList(
                    parametersSchema: ResolveRawSchemaForHint(toolName: toolName, aiFunc: aiFunc));
            return parameters.Length == 0 ? "" : $"Expected parameters: {parameters}.";
        }

        /// <summary>
        /// The text of a reflection binding failure ("Object of type 'System.String' cannot be converted to type
        /// 'System.Boolean'") in words a model can act on; null for any other exception.
        /// </summary>
        internal static string DescribeReflectionConversion(Exception ex)
        {
            for (Exception current = ex; current != null; current = current.InnerException)
            {
                if (!(current is ArgumentException) || current.Message == null) continue;

                System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
                    input: current.Message, pattern: @"Object of type '([^']+)' cannot be converted to type '([^']+)'");
                if (match.Success)
                    return "An argument was sent as " + ClrKind(typeName: match.Groups[groupnum: 1].Value) + " where " +
                           ClrKind(typeName: match.Groups[groupnum: 2].Value) +
                           " was expected, so the tool could not take it.";
            }

            return null;
        }

        private static string ClrKind(string typeName)
        {
            switch (typeName)
            {
                case "System.String":
                    return "text";
                case "System.Boolean":
                    return "true or false";
                case "System.Int32":
                case "System.Int64":
                case "System.Int16":
                case "System.Byte":
                    return "a whole number";
                case "System.Double":
                case "System.Single":
                case "System.Decimal":
                    return "a number";
                default:
                    int dot = typeName.LastIndexOf(value: '.');
                    return "a value of type " + (dot >= 0 ? typeName.Substring(startIndex: dot + 1) : typeName);
            }
        }

        /// <summary>
        /// The schema worth showing the model: the tool's metadata schema when it says anything, else the
        /// bound function's own schema when it declares properties, else nothing.
        /// </summary>
        /// <remarks>
        /// WHY the function fallback: a wrapper that expands into several MEAI functions (Scene, Camera)
        /// publishes <c>{}</c> as its metadata on purpose - each <c>AIFunction.JsonSchema</c> is the
        /// authoritative one - and a plain tool may never have declared a schema at all. In both cases the
        /// function's schema is the one the binder enforces, so it is the one a retry must match.
        /// </remarks>
        private string ResolveRawSchemaForHint(string toolName, MEAI.AIFunction aiFunc)
        {
            // WHY: looked up by registered name only, not GetCanonicalToolName - a wrapper's metadata schema
            // describes the wrapper, never one of its functions, so a function call falls through to its own.
            ILlmTool tool = _originalTools.FirstOrDefault(t =>
                string.Equals(a: t.Name, b: toolName, comparisonType: StringComparison.Ordinal));
            if (IsMeaningfulSchema(schema: tool?.ParametersSchema)) return tool.ParametersSchema;

            return FunctionDeclaresProperties(aiFunc: aiFunc) ? aiFunc.JsonSchema.GetRawText() : "";
        }

        private static bool IsMeaningfulSchema(string schema)
        {
            return !string.IsNullOrWhiteSpace(value: schema) && schema.Trim() != "{}";
        }

        private static bool FunctionDeclaresProperties(MEAI.AIFunction aiFunc)
        {
            if (aiFunc == null) return false;

            System.Text.Json.JsonElement schema = aiFunc.JsonSchema;
            return schema.ValueKind == System.Text.Json.JsonValueKind.Object &&
                   schema.TryGetProperty(propertyName: "properties",
                       value: out System.Text.Json.JsonElement properties) &&
                   properties.ValueKind == System.Text.Json.JsonValueKind.Object &&
                   properties.EnumerateObject().MoveNext();
        }

        private static string NormalizeToolResultText(object result)
        {
            string resultText = result?.ToString() ?? "";
            return string.IsNullOrWhiteSpace(value: resultText) ? EmptyToolResultPayload : resultText;
        }

        /// <summary>
        /// Detects whether an arguments dictionary carries the streaming
        /// <see cref="ToolCallArgumentMarkers.ParseErrorKey"/> marker (boolean <c>true</c>), meaning the
        /// originating tool-call argument JSON was malformed/truncated and must not be executed.
        /// </summary>
        private static bool HasParseErrorMarker(IDictionary<string, object> arguments)
        {
            if (arguments == null ||
                !arguments.TryGetValue(key: ToolCallArgumentMarkers.ParseErrorKey, value: out object value))
                return false;

            return value switch
            {
                bool flag => flag,
                JValue jv => jv.Type == JTokenType.Boolean && jv.Value<bool>(),
                _ => false
            };
        }

        private static string ValidateFinishTaskArguments(ResolvedCall resolved)
        {
            // WHY: this protocol result changes task state. Generic tool argument repair may coerce a
            // numeric value into true, or turn an array or an object into a valid string argument.
            if (resolved.Invocation != null) return "Error: Call finish_task directly.";

            IDictionary<string, object> arguments = resolved.Call.Arguments;
            if (arguments == null || !arguments.TryGetValue(key: "done", value: out object done) ||
                done is not (bool or JValue { Type: JTokenType.Boolean } or
                    JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False }))
                return "Error: finish_task 'done' must be a JSON boolean.";

            if (!arguments.TryGetValue(key: "report", value: out object report) || !IsJsonString(value: report))
                return "Error: finish_task 'report' must be a JSON string.";
            if (arguments.TryGetValue(key: "remaining", value: out object remaining) && !IsJsonString(value: remaining))
                return "Error: finish_task 'remaining' must be a JSON string.";
            if (arguments.TryGetValue(key: "blocked_by", value: out object blocker) && !IsJsonString(value: blocker))
                return "Error: finish_task 'blocked_by' must be a JSON string.";

            return null;
        }

        private static bool IsJsonString(object value) =>
            value is string or JValue { Type: JTokenType.String } or JsonElement { ValueKind: JsonValueKind.String };

        /// <summary>
        /// Refuses a call that lacks a required argument BEFORE binding. Required names are the union of
        /// the tool metadata schema's <c>required</c> and the bound function's own
        /// <see cref="MEAI.AIFunction.JsonSchema"/> <c>required</c>.
        /// </summary>
        /// <remarks>
        /// WHY the union: the metadata schema is <c>{}</c> for a wrapper that expands into several MEAI
        /// functions (Scene, Camera) and for any tool that never declared one, so it alone found no
        /// required names and a missing argument fell through to MEAI's binder, whose exception crossed the
        /// invocation boundary and was traced "native" - possibly executed, retries suppressed. The
        /// function's schema is the one the binder actually enforces; reading it here turns that failure
        /// into a schema-validation refusal that provably never entered the body. The metadata schema is
        /// still read too, so nothing it required before is required any less.
        /// </remarks>
        private string ValidateRequiredArguments(string toolName, MEAI.AIFunction aiFunc,
            IDictionary<string, object> arguments, IReadOnlyList<string> ignored)
        {
            // WHY: looked up by registered name only, for the reason given in ResolveRawSchemaForHint.
            ILlmTool tool = _originalTools.FirstOrDefault(t =>
                string.Equals(a: t.Name, b: toolName, comparisonType: StringComparison.Ordinal));
            List<string> required = IsMeaningfulSchema(schema: tool?.ParametersSchema)
                ? LlmToolRequiredArguments.Read(parametersSchema: tool.ParametersSchema)
                : new List<string>();
            if (aiFunc != null)
                foreach (string name in LlmToolRequiredArguments.Read(schema: aiFunc.JsonSchema))
                    if (!required.Contains(item: name))
                        required.Add(item: name);

            if (required.Count == 0) return "";

            List<string> missing = LlmToolRequiredArguments.FindMissing(required: required, arguments: arguments);
            if (missing.Count == 0) return "";

            string refusal = "Error: " + LlmToolArgumentRepair.DescribeMissing(toolName: toolName,
                parametersSchema: ResolveRawSchemaForHint(toolName: toolName, aiFunc: aiFunc), missing: missing);
            return ignored == null || ignored.Count == 0
                ? refusal
                : refusal + " Not its argument(s): " + string.Join(separator: ", ", values: ignored) + ".";
        }

        /// <summary>Longest parameter schema a retry hint carries.</summary>
        internal const int SchemaHintMaxChars = 1200;

        /// <summary>
        /// The schema on one line, clipped with <c>…[+N chars]</c>. Deterministic for a given schema; the cut is
        /// logged once per tool and schema length, not on every retry.
        /// </summary>
        internal static string CompactSchema(string schema, int maxChars, string toolName, ILog logger)
        {
            if (string.IsNullOrWhiteSpace(value: schema)) return "{}";

            string compact = schema.Trim().Replace(oldValue: "\r", newValue: "").Replace(oldValue: "\n", newValue: "");
            string clipped =
                TruncationMarker.ClipPrefix(text: compact, maxChars: maxChars, droppedChars: out int dropped);
            if (dropped > 0)
                TruncationMarker.LogOnce(log: logger, key: $"schema-hint|{toolName}|{compact.Length}",
                    message:
                    $"[ToolPolicy] Tool '{toolName}' schema clipped in the retry hint: {compact.Length} chars total -> " +
                    $"{compact.Length - dropped} shown, {dropped} dropped (limit {maxChars}). Logged once per schema.");

            return clipped;
        }

        /// <summary>
        /// Standalone diagnostic line emitted after every tool call (regardless of source) so operators
        /// can see exactly which tool ran with which args and whether it succeeded. Honours the
        /// <see cref="ICoreAISettings.LogToolCalls"/> / <c>LogToolCallArguments</c> / <c>LogToolCallResults</c>
        /// switches independently of the streaming-step trace.
        /// </summary>
        /// <summary>Per-step trace of one tool invocation, emitted only under LogMeaiToolCallingSteps.</summary>
        private void TraceStep(MEAI.FunctionCallContent fc, string step, string detail)
        {
            if (!_settings.LogMeaiToolCallingSteps) return;

            _logger.Info(
                message: $"[ToolPolicy] {fc?.Name}: step={step}{(detail == null ? "" : " " + detail)}",
                tag: LogTag.Llm);
        }

        private void LogCallLine(MEAI.FunctionCallContent fc, bool succeeded, double durationMs, string resultText)
        {
            if (!_settings.LogToolCalls) return;

            string status = succeeded ? "OK" : "FAIL";
            string args = "";
            if (_settings.LogToolCallArguments && fc?.Arguments != null && fc.Arguments.Count > 0)
                try
                {
                    args = " args=" + JsonConvert.SerializeObject(value: fc.Arguments);
                }
                catch
                {
                    args = "";
                }

            string preview = "";
            if (_settings.LogToolCallResults && !string.IsNullOrEmpty(value: resultText))
            {
                const int max = 240;
                string trimmed = resultText.Length <= max
                    ? resultText
                    : resultText.Substring(startIndex: 0, length: max) + "...";
                preview = " result=" + trimmed.Replace(oldChar: '\n', newChar: ' ');
            }

            string traceTag = string.IsNullOrEmpty(value: _traceId) ? "" : $"traceId={_traceId} ";
            _logger.Info(
                message:
                $"[ToolCall] {traceTag}role={_roleId} tool={fc?.Name ?? "?"} status={status} dur={durationMs:F0}ms{args}{preview}",
                tag: LogTag.Llm);
        }

        /// <summary>
        /// With a <see cref="ToolCallJournalScope"/> journal (a resumable sub-agent task): true with the journal's
        /// answer when the call repeats a change an earlier step already applied, so it is not run again; otherwise
        /// records the call as started and marks it as the running call of this flow, so the world layer can report
        /// its side effects. Without a journal it does nothing and costs nothing.
        /// </summary>
        private bool ReplayOrBeginJournalCall(ResolvedCall resolved, out ToolCallJournalCall call, out string replayed)
        {
            replayed = "";
            call = null;
            IToolCallJournal journal = ToolCallJournalScope.Current;
            if (journal == null) return false;

            call = new ToolCallJournalCall(traceId: _traceId, callId: resolved.Call?.CallId ?? "",
                toolName: GetDuplicateToolName(resolved: resolved),
                canonicalArguments: GetDuplicateArguments(resolved: resolved),
                isMutating: CallChangesState(resolved: resolved));
            try
            {
                if (journal.TryReplay(call: call, resultText: out replayed) && !string.IsNullOrEmpty(value: replayed))
                    return true;

                journal.CallStarted(call: call);
            }
            catch (Exception ex)
            {
                _logger.Warn(message: $"[ToolPolicy] tool-call journal failed: {ex.Message}", tag: LogTag.Llm);
            }

            // WHY no handle is disposed: the mark is set inside this async call chain and leaves with it (an async
            // method's flow changes never reach its caller), while an abandoned body keeps the mark in its own flow
            // and can still report the side effect it makes late.
            ToolCallJournalScope.EnterCall(call: call);
            replayed = "";
            return false;
        }

        /// <summary>
        /// A call the gate refused goes to the task's journal as a failed call with its refusal, like any tool result.
        /// WHY not mutating: it never ran, so it changed nothing and a later step must never replay it.
        /// </summary>
        private void JournalRefusal(ResolvedCall resolved, string refused)
        {
            IToolCallJournal journal = ToolCallJournalScope.Current;
            if (journal == null) return;

            ToolCallJournalCall call = new(traceId: _traceId, callId: resolved.Call?.CallId ?? "",
                toolName: GetDuplicateToolName(resolved: resolved),
                canonicalArguments: GetDuplicateArguments(resolved: resolved), isMutating: false);
            try
            {
                journal.CallStarted(call: call);
                journal.CallFinished(call: call, resultText: refused, succeeded: false);
            }
            catch (Exception ex)
            {
                _logger.Warn(message: $"[ToolPolicy] tool-call journal failed: {ex.Message}", tag: LogTag.Llm);
            }
        }

        private void JournalFinished(ToolCallJournalCall call, string resultText, bool succeeded)
        {
            if (call == null) return;

            try
            {
                ToolCallJournalScope.Current?.CallFinished(call: call, resultText: resultText, succeeded: succeeded);
            }
            catch (Exception ex)
            {
                _logger.Warn(message: $"[ToolPolicy] tool-call journal failed: {ex.Message}", tag: LogTag.Llm);
            }
        }

        private void JournalInterrupted(ToolCallJournalCall call, string reason)
        {
            if (call == null) return;

            try
            {
                ToolCallJournalScope.Current?.CallInterrupted(call: call, reason: reason);
            }
            catch (Exception ex)
            {
                _logger.Warn(message: $"[ToolPolicy] tool-call journal failed: {ex.Message}", tag: LogTag.Llm);
            }
        }

        private LlmToolCallInfo BuildInfo(MEAI.FunctionCallContent fc)
        {
            return new LlmToolCallInfo(
                traceId: _traceId,
                roleId: _roleId,
                callId: fc?.CallId ?? "",
                toolName: fc?.Name ?? "",
                argumentsJson: SafeArgumentsJson(fc: fc),
                actorId: _actorId);
        }

        private string SafeArgumentsJson(MEAI.FunctionCallContent fc)
        {
            if (!_settings.LogToolCallArguments || fc?.Arguments == null) return "";

            try
            {
                return JsonConvert.SerializeObject(value: fc.Arguments);
            }
            catch
            {
                return "";
            }
        }

        private string SafeResultJson(string result)
        {
            if (!_settings.LogToolCallResults || string.IsNullOrEmpty(value: result)) return "";

            const int max = 2000;
            return result.Length <= max ? result : result.Substring(startIndex: 0, length: max);
        }

        /// <summary>
        /// Built-in mutating tools that the policy recognises BY NAME even when their class does not set
        /// <see cref="ILlmTool.IsMutating"/>: they write to a shared store (memory, the Lua mod registry,
        /// the skill registry, the world), and a race between two such calls loses writes. The list is
        /// backwards compatibility for the built-in names only; extending it is done with the flag on the
        /// tool, not by editing this file. Comparison is case-insensitive, on the (possibly repaired) name.
        /// </summary>
        private static readonly HashSet<string> BuiltInMutatingToolNames =
            new(comparer: StringComparer.OrdinalIgnoreCase)
            {
                "memory",
                "manage_mods",
                "manage_skills",
                "world_command",
                "component_command",
                "execute_lua",
                "call_skill_tool"
            };

        /// <summary>
        /// Whether the call must join the shared mutation serialization chain. The rule: the tool declared
        /// <see cref="ILlmTool.IsMutating"/> (resolved by name from the role's list, just like timeouts)
        /// OR its name is a built-in mutating one. All mutating calls of a turn share ONE ordered chain, so
        /// two different mutating tools do not overlap either; the rest run in parallel under the
        /// <see cref="ICoreAISettings.MaxParallelToolCalls"/> limit.
        /// </summary>
        private bool IsMutatingTool(MEAI.FunctionCallContent fc)
        {
            return IsMutatingToolName(toolName: fc?.Name);
        }

        /// <summary>
        /// <see cref="IsMutatingTool"/> for a call that may have been routed: the tool the model named, the tool the
        /// call resolved to, and that tool's name among the built-in mutating ones. A mutation reached through a
        /// router joins the same chain as one called directly.
        /// </summary>
        private bool IsMutatingCall(MEAI.FunctionCallContent fc, ResolvedCall resolved)
        {
            return IsMutatingTool(fc: fc) || resolved?.Metadata?.IsMutating == true ||
                   (resolved?.Invocation != null && IsMutatingToolName(toolName: resolved.Invocation.Name));
        }

        private bool IsMutatingToolName(string toolName)
        {
            if (string.IsNullOrEmpty(value: toolName)) return false;

            string canonical = GetCanonicalToolName(name: toolName, match: out ILlmTool tool, ambiguous: out _) ??
                               toolName;
            return (tool != null && tool.IsMutating) || BuiltInMutatingToolNames.Contains(item: canonical);
        }

        /// <summary>
        /// Execute a batch of tool calls, tracking cumulative success/failure.
        /// Returns the list of result contents and an aggregate success flag.
        /// <para>
        /// Concurrency model (<see cref="ICoreAISettings.MaxParallelToolCalls"/>): when the limit is &gt; 1 and
        /// the batch has more than one call, independent tool calls execute concurrently with bounded
        /// parallelism (a <see cref="SemaphoreSlim"/> of that size). Mutating tools
        /// (<see cref="ILlmTool.IsMutating"/> or a name from <see cref="BuiltInMutatingToolNames"/>) are run
        /// on a single ordered serialization chain so they never race each other. Regardless of completion
        /// order, results are collated back into the <b>original call order</b> (indexed array). The
        /// consecutive-error counter is updated exactly once, after ordered collation, with the same
        /// semantics as the sequential path. A value &lt;= 1 (or a single-call batch) takes a
        /// strictly-sequential fast path that is byte-identical to the legacy loop.
        /// Outer cancellation cancels all in-flight calls and propagates as <see cref="OperationCanceledException"/>.
        /// </para>
        /// <para>
        /// An echo (a call whose per-call signature already succeeded earlier in this request) is not
        /// executed and receives a structured no-op with <c>ok:true</c>. Turn accounting is done ONLY over
        /// executed slots: a no-op is neither a success nor a failure, it is the absence of movement. A
        /// turn made up of nothing but no-ops moves the consecutive-failure counter in neither direction;
        /// what protects against a model that echoes forever is the roundtrip limit, not the error counter.
        /// </para>
        /// </summary>
        public async Task<BatchToolCallResult> ExecuteBatchAsync(
            List<MEAI.FunctionCallContent> toolCalls,
            MEAI.ChatOptions chatOptions,
            CancellationToken cancellationToken)
        {
            if (toolCalls == null || toolCalls.Count == 0)
                return new BatchToolCallResult { Results = new List<MEAI.AIContent>() };

            // 1. Echoes are decided per slot, so that a mixed batch still executes everything that is not one.
            DuplicatePlan duplicatePlan = BuildDuplicatePlan(toolCalls: toolCalls, options: chatOptions);
            if (!duplicatePlan.HasExecutable)
                return new BatchToolCallResult
                {
                    Results = ProjectBatchResults(outcomes: duplicatePlan.IndexedResults, calls: toolCalls),
                    AnyFailed = false,
                    AllFailed = false,
                    AllDuplicates = true
                };

            int maxParallel = Math.Max(val1: 1, val2: _settings.MaxParallelToolCalls);

            // 2a. Sequential fast-path: byte-identical to the legacy loop.
            if (maxParallel <= 1 || toolCalls.Count <= 1)
            {
                for (int i = 0; i < toolCalls.Count; i++)
                    if (!duplicatePlan.IsDuplicateIndex[i])
                        duplicatePlan.IndexedResults[i] =
                            await ExecuteResolvedAsync(resolved: duplicatePlan.Calls[i], chatOptions: chatOptions,
                                cancellationToken: cancellationToken, pageCalls: toolCalls);

                return CollateBatch(plan: duplicatePlan);
            }

            // 2b. Concurrent path with bounded parallelism + serialization of mutating tools.
            ToolCallResult[] indexed = duplicatePlan.IndexedResults;
            using SemaphoreSlim gate = new(initialCount: maxParallel, maxCount: maxParallel);

            // Single ordered chain for all mutating tool calls so none of them overlap.
            // Each mutating call awaits the previous mutating call before running.
            Task serialChain = Task.CompletedTask;
            List<Task> tasks = new(capacity: toolCalls.Count);

            for (int i = 0; i < toolCalls.Count; i++)
            {
                int index = i;
                MEAI.FunctionCallContent fc = toolCalls[index: index];
                ResolvedCall resolved = duplicatePlan.Calls[index];
                if (duplicatePlan.IsDuplicateIndex[index]) continue;

                if (IsMutatingCall(fc: fc, resolved: resolved))
                {
                    Task previous = serialChain;
                    serialChain = RunGuardedAsync(waitFor: previous);
                    tasks.Add(item: serialChain);
                }
                else
                {
                    tasks.Add(item: RunGuardedAsync(waitFor: Task.CompletedTask));
                }

                // Local function captures index/fc; gate bounds total in-flight concurrency.
                async Task RunGuardedAsync(Task waitFor)
                {
                    // WHY: serialization ordering waits for the prior serialized call or for the stop; a cancelled
                    // WHY: predecessor stops the chain, a faulted one is reported through its own slot.
                    if (waitFor != null && !waitFor.IsCompleted)
                        await WaitForPredecessorAsync(predecessor: waitFor, cancellationToken: cancellationToken);

                    await gate.WaitAsync(cancellationToken: cancellationToken);
                    try
                    {
                        indexed[index] =
                            await ExecuteResolvedAsync(resolved: resolved, chatOptions: chatOptions,
                                cancellationToken: cancellationToken, pageCalls: toolCalls);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
            }

            // Awaiting WhenAll surfaces OperationCanceledException on outer cancellation (never swallowed).
            await Task.WhenAll(tasks: tasks);

            // 3-4. Collate strictly in original call order, then record the turn exactly once
            // (deterministic regardless of completion order).
            return CollateBatch(plan: duplicatePlan);
        }

        /// <summary>
        /// The shared tail of a batch: results in the original call order, ONE entry into the
        /// consecutive-failure counter, and registration of the per-call signatures of the slots that
        /// succeeded. Partial success is forward movement: only a batch in which EVERY executed call
        /// failed leads to an abort, otherwise three consecutive "4 out of 5 succeeded" batches would kill
        /// a run that is visibly building the scene. Echo slots take no part in the accounting.
        /// </summary>
        private BatchToolCallResult CollateBatch(DuplicatePlan plan)
        {
            int executed = 0;
            int executedFailed = 0;
            bool turnChangedState = false;
            for (int i = 0; i < plan.IndexedResults.Length; i++)
                if (!plan.IsDuplicateIndex[i] && plan.IndexedResults[i].Succeeded && plan.ChangesState[i])
                    turnChangedState = true;

            if (turnChangedState) ForgetReadSignatures();

            for (int i = 0; i < plan.IndexedResults.Length; i++)
            {
                ToolCallResult r = plan.IndexedResults[i];
                if (plan.IsDuplicateIndex[i] || r.Refused) continue;

                executed++;
                if (!r.Succeeded)
                    executedFailed++;
                else if (plan.Signatures[i] != null)
                    RegisterSucceededSignature(signature: plan.Signatures[i], changesState: plan.ChangesState[i],
                        turnChangedState: turnChangedState);
            }

            RecordTurnOutcome(executed: executed, executedFailed: executedFailed);
            return new BatchToolCallResult
            {
                Results = ProjectBatchResults(outcomes: plan.IndexedResults,
                    calls: CallsOf(resolved: plan.Calls)),
                AnyFailed = executedFailed > 0,
                AllFailed = executed > 0 && executedFailed == executed,
                AllDuplicates = executed == 0
            };
        }

        /// <summary>
        /// One counter entry per turn: every executed call failed - a failure; at least one succeeded - a
        /// success (reset); nothing was executed (a turn of nothing but echo no-ops) - the counter is not
        /// touched at all, because there was neither an error nor any movement.
        /// </summary>
        private void RecordTurnOutcome(int executed, int executedFailed)
        {
            if (executed == 0)
            {
                if (_settings.LogMeaiToolCallingSteps)
                    _logger.Info(
                        message:
                        "[ToolPolicy] Echo-only turn (every call already succeeded earlier); error counter untouched",
                        tag: LogTag.Llm);

                return;
            }

            if (executedFailed == executed)
                RecordFailure();
            else
                RecordSuccess();
        }

        /// <summary>
        /// Per-turn state for execute-as-you-stream: tool calls executed AS THEY ARRIVE in the SSE
        /// stream (see <see cref="ExecuteStreamedAsync"/>), while duplicate suppression and the
        /// consecutive-error counter keep the same TURN-level semantics as
        /// <see cref="ExecuteBatchAsync"/>. With <see cref="ICoreAISettings.MaxParallelToolCalls"/>
        /// &gt; 1 arrived calls are scheduled concurrently (mirroring the batch concurrent path) and
        /// their results are collated back into ARRIVAL order at completion. Create via
        /// <see cref="BeginStreamedTurn"/>, finish via <see cref="CompleteStreamedTurnAsync"/> (or
        /// the synchronous <see cref="CompleteStreamedTurn"/> when nothing is left in flight).
        /// </summary>
        public sealed class StreamedTurn
        {
            /// <summary>
            /// One slot per arrived call, in arrival order (batch parity: original call order).
            /// A slot is filled inline (sequential mode, duplicate suppression) or by a scheduled
            /// worker (parallel mode); a slot still empty at finalization means the call never
            /// finished (cancellation / mid-stream abort) and collates as an explicit failure.
            /// AnyFailed/AllFailed and the results list are computed at completion from these
            /// slots - worker tasks never mutate shared turn flags.
            /// </summary>
            internal readonly List<StreamedSlot> Slots = new();

            internal List<(ResolvedCall Call, StreamedSlot Slot, MEAI.ChatOptions Options)> DeferredCalls;

            internal int EagerCallCount => Slots.Count - (DeferredCalls?.Count ?? 0);

            /// <summary>
            /// The per-call signature of every slot (<c>null</c> means the tool is exempt from the echo
            /// check), parallel to <see cref="Slots"/>. At finalization only the succeeded slots register.
            /// </summary>
            internal readonly List<string> SlotSignatures = new();

            /// <summary>Whether each slot's call can change state (<see cref="CallChangesState"/>), parallel to <see cref="Slots"/>.</summary>
            internal readonly List<bool> SlotChangesState = new();

            /// <summary>Slots filled with an echo no-op: they take no part in the turn accounting.</summary>
            internal readonly HashSet<StreamedSlot> DuplicateSlots = new();

            /// <summary>Scheduled (parallel-mode) call tasks, drained at turn completion.</summary>
            internal readonly List<Task> InFlight = new();

            /// <summary>
            /// Effective per-call timeout of each entry in <see cref="InFlight"/>, captured at scheduling
            /// time. The drain deadline is derived from these (see <see cref="ResolveDrainTimeoutMs"/>):
            /// by then the tool names are no longer at hand, and a turn can mix a tool that waits for the
            /// student with ordinary short ones, so a single shared budget has to be the longest of them.
            /// </summary>
            internal readonly List<int> InFlightTimeoutsMs = new();

            internal bool IsFinalized;

            /// <summary>
            /// Single ordered chain for mutating tool calls, batch parity: each mutating call awaits
            /// the previous one so no two mutating tools ever overlap.
            /// </summary>
            internal Task SerialChain = Task.CompletedTask;

            /// <summary>
            /// Bounds in-flight concurrency in parallel mode; created lazily on the first
            /// scheduled call so the sequential fast-path allocates nothing extra.
            /// </summary>
            internal SemaphoreSlim Gate;
        }

        /// <summary>
        /// One arrival-indexed result slot of a <see cref="StreamedTurn"/>. The result is stored
        /// as a boxed <see cref="ToolCallResult"/> behind a volatile reference: a reference
        /// publish is atomic, so a finalizer that gave up waiting (cancelled token, see
        /// <see cref="CompleteStreamedTurnAsync"/>) can never observe a torn struct write from a
        /// worker that completes concurrently.
        /// </summary>
        internal sealed class StreamedSlot
        {
            internal readonly MEAI.FunctionCallContent Call;
            private object _boxedResult;

            internal StreamedSlot(MEAI.FunctionCallContent call)
            {
                Call = call;
            }

            internal void Set(ToolCallResult result)
            {
                Volatile.Write(location: ref _boxedResult, value: result);
            }

            internal bool TryGet(out ToolCallResult result)
            {
                object boxed = Volatile.Read(location: ref _boxedResult);
                if (boxed == null)
                {
                    result = default;
                    return false;
                }

                result = (ToolCallResult)boxed;
                return true;
            }
        }

        /// <summary>Starts a streamed turn (execute-as-you-stream counterpart of one batch).</summary>
        public StreamedTurn BeginStreamedTurn()
        {
            return new StreamedTurn();
        }

        /// <summary>
        /// Executes one tool call the moment it arrives in the stream. Mirrors the batch path per
        /// call: only a CROSS-turn echo (a call whose per-call signature already SUCCEEDED in an
        /// earlier turn of this request) is answered with the same structured no-op the batch path
        /// produces — without executing; exact repeats WITHIN the same turn ("spawn tree x3") execute,
        /// and tools with AllowDuplicates are exempt entirely. The echo check resolves synchronously
        /// at arrival (arrival ORDER is what makes it deterministic) and BEFORE any side effect, for
        /// mutating and read-only tools alike — a per-call key needs no knowledge of the rest of the
        /// turn, which is why mutations are no longer buffered until completion.
        /// <para>
        /// Sequential mode (<see cref="ICoreAISettings.MaxParallelToolCalls"/> &lt;= 1): the call
        /// executes inline and its result is returned, byte-identical to the pre-parallel
        /// behavior. Parallel mode: the call's arrival slot is reserved and a bounded-concurrency
        /// worker is scheduled mirroring the batch concurrent path (mutating tools join the
        /// turn's single serialization chain, everything else is gate-bounded); the method
        /// returns <c>null</c> and the result surfaces in <see cref="CompleteStreamedTurnAsync"/>,
        /// collated in arrival order. A per-call return value reports execution before the shared
        /// delivery budget is applied. The consecutive-error counter is NOT touched here — the whole turn records
        /// once at completion, exactly like a batch.
        /// </para>
        /// </summary>
        public async Task<ToolCallResult?> ExecuteStreamedAsync(
            StreamedTurn turn,
            MEAI.FunctionCallContent fc,
            MEAI.ChatOptions chatOptions,
            CancellationToken cancellationToken)
        {
            ResolvedCall resolved = ResolveCall(call: fc, options: chatOptions);
            string signature = null;
            bool hasSignature = chatOptions?.ToolMode is not MEAI.NoneChatToolMode &&
                                !_allowDuplicateToolCalls &&
                                TryBuildDuplicateSignature(resolved: resolved, signature: out signature);

            StreamedSlot slot = new(call: fc);
            turn.Slots.Add(item: slot);
            turn.SlotSignatures.Add(item: hasSignature ? signature : null);
            turn.SlotChangesState.Add(item: chatOptions?.ToolMode is not MEAI.NoneChatToolMode &&
                                            CallChangesState(resolved: resolved));

            if (resolved.Metadata is not FinishTaskTool &&
                hasSignature && _succeededCallSignatures.Contains(item: signature))
            {
                ToolCallResult suppressed = CreateDuplicateNoOp(resolved: resolved);
                turn.DuplicateSlots.Add(item: slot);
                slot.Set(result: suppressed);
                return suppressed;
            }

            if (resolved.Metadata is FinishTaskTool or AskUserTool)
            {
                // WHY: finish_task needs its siblings. ask_user waits only after the provider stream closes.
                turn.DeferredCalls ??= new List<(ResolvedCall, StreamedSlot, MEAI.ChatOptions)>();
                turn.DeferredCalls.Add(item: (resolved, slot, chatOptions));
                return null;
            }

            IReadOnlyList<MEAI.FunctionCallContent> pageCalls = resolved.Metadata is IResultBudgetAwareLlmTool
                ? turn.Slots.Select(known => known.Call).ToArray()
                : null;
            int maxParallel = Math.Max(val1: 1, val2: _settings.MaxParallelToolCalls);
            if (maxParallel <= 1)
            {
                // Sequential fast-path: byte-identical to the pre-parallel streamed behavior.
                ToolCallResult executed =
                    await ExecuteResolvedAsync(resolved: resolved, chatOptions: chatOptions,
                        cancellationToken: cancellationToken, pageCalls: pageCalls);
                TraceStep(fc: fc, step: "streamed-sequential-done", detail: executed.Succeeded ? "ok" : "failed");
                slot.Set(result: executed);
                return executed;
            }

            // Parallel scheduling, batch parity with the ExecuteBatchAsync concurrent path:
            // mutating tools chain onto SerialChain so they never overlap; everything else
            // runs gate-bounded. The per-call result is deferred to CompleteStreamedTurnAsync.
            turn.Gate ??= new SemaphoreSlim(initialCount: maxParallel, maxCount: maxParallel);

            // Captured here, not at drain time: this is the last place the call's NAME is available,
            // and the drain deadline must cover the longest budget it scheduled.
            turn.InFlightTimeoutsMs.Add(
                item: resolved.Metadata?.ToolTimeoutMsOverride ?? _settings.DefaultToolTimeoutMs);
            if (IsMutatingCall(fc: fc, resolved: resolved))
            {
                Task previous = turn.SerialChain;
                Task chained = RunGuardedAsync(waitFor: previous);
                turn.SerialChain = chained;
                turn.InFlight.Add(item: chained);
            }
            else
            {
                turn.InFlight.Add(item: RunGuardedAsync(waitFor: Task.CompletedTask));
            }

            return null;

            // Local function captures slot/fc; the gate bounds total in-flight concurrency.
            async Task RunGuardedAsync(Task waitFor)
            {
                bool started = false;
                try
                {
                    if (waitFor != null && !waitFor.IsCompleted)
                        await WaitForPredecessorAsync(predecessor: waitFor, cancellationToken: cancellationToken);

                    await turn.Gate.WaitAsync(cancellationToken: cancellationToken);
                    try
                    {
                        started = true;
                        slot.Set(result: await ExecuteResolvedAsync(resolved: resolved, chatOptions: chatOptions,
                            cancellationToken: cancellationToken, pageCalls: pageCalls));
                    }
                    finally
                    {
                        turn.Gate.Release();
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // WHY: a stopped turn and a crashed worker used to end as the same "did not complete"
                    // WHY: failure; the slot now says which one happened and whether the call had started.
                    slot.Set(result: CreateFinalizedFailure(callId: fc.CallId, message: started
                        ? "Error: Tool call was stopped while it ran: the turn was cancelled. Check its effect before repeating it."
                        : "Error: Tool call was not run: the turn was cancelled before it started."));
                }
                catch (Exception exception)
                {
                    slot.Set(result: CreateFinalizedFailure(callId: fc.CallId,
                        message: "Error: Tool call failed before it returned a result: " + exception.GetType().Name +
                                 ": " + exception.Message));
                }
            }
        }

        /// <summary>
        /// Synchronous turn completion, valid ONLY when no scheduled call is still running — i.e.
        /// the sequential path (<see cref="ICoreAISettings.MaxParallelToolCalls"/> &lt;= 1, nothing
        /// is ever scheduled) or a parallel turn whose workers all happened to finish already.
        /// A genuinely in-flight call cannot be awaited here without sync-over-async (which
        /// deadlocks the Unity main thread), so that case throws instead of blocking: use
        /// <see cref="CompleteStreamedTurnAsync"/>. A deferred tool also requires async completion.
        /// </summary>
        public BatchToolCallResult CompleteStreamedTurn(StreamedTurn turn)
        {
            if (turn.DeferredCalls != null)
                throw new InvalidOperationException(
                    message: "The streamed turn has a deferred tool call. Use CompleteStreamedTurnAsync.");

            foreach (Task inFlight in turn.InFlight)
            {
                if (!inFlight.IsCompleted)
                    throw new InvalidOperationException(
                        message: "CompleteStreamedTurn was called while a scheduled streamed tool call is " +
                                 "still in flight (MaxParallelToolCalls > 1). Use CompleteStreamedTurnAsync.");

                // Observe faults/cancellations of completed workers so they never surface as
                // UnobservedTaskException; the per-call outcomes are read from the slots.
                _ = inFlight.Exception;
            }

            return FinalizeStreamedTurn(turn: turn);
        }

        /// <summary>
        /// Ends a streamed turn: drains every scheduled in-flight call, collates the slots
        /// strictly in ARRIVAL order, records ONE success/failure against the consecutive-error
        /// counter (batch parity) and registers the per-call signature of every slot that SUCCEEDED,
        /// so a later turn that re-sends any of those calls — through this path or through
        /// <see cref="ExecuteBatchAsync"/> — gets the structured no-op instead of a second execution.
        /// Returns the same shape <see cref="ExecuteBatchAsync"/> would for the whole turn.
        /// <para>
        /// Finalization never throws away the turn's accounting — it is also the mid-stream-abort
        /// path. On outer cancellation (or a tool that ignores its token) it stops waiting once
        /// <paramref name="cancellationToken"/> fires, marks the still-unfinished slots as failed
        /// with an explicit result, and still records/registers the turn.
        /// </para>
        /// </summary>
        public Task<BatchToolCallResult> CompleteStreamedTurnAsync(
            StreamedTurn turn,
            CancellationToken cancellationToken)
        {
            return CompleteStreamedTurnAsync(turn: turn, cancellationToken: cancellationToken, executeDeferred: true);
        }

        internal async Task<BatchToolCallResult> CompleteStreamedTurnAsync(
            StreamedTurn turn,
            CancellationToken cancellationToken,
            bool executeDeferred)
        {
            if (turn.InFlight.Count > 0)
            {
                Task allInFlight = Task.WhenAll(tasks: turn.InFlight);
                int toolTimeoutMs = ResolveDrainTimeoutMs(turn: turn);
                if (!allInFlight.IsCompleted && (cancellationToken.CanBeCanceled || toolTimeoutMs > 0))
                {
                    // Bounded drain: workers observe cancellation cooperatively, but a tool body that
                    // ignores its token must not hang finalization forever — the mid-stream-abort call
                    // site relies on this method returning even though it passes an uncancellable token
                    // (so the turn is recorded before the transport failure surfaces). Wait for whichever
                    // fires first: every in-flight call finishing, the caller's token, or a grace deadline
                    // covering a well-behaved per-call timeout with margin. A slot still unfinished after
                    // that collates as an explicit failure below. The deadline is what protects the
                    // CancellationToken.None abort path (a cancellation-ignoring tool can't wedge it).
                    // The budget comes from ResolveDrainTimeoutMs, i.e. the LONGEST per-call timeout this
                    // turn actually scheduled — a tool that declared a longer one (a card waiting for the
                    // student) must not be cut down to a budget meant for a short tool.
                    using CancellationTokenSource deadline =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                    // WHY NOT RunContinuationsAsynchronously: it forbids inline resumption, so the
                    // awaiting continuation is handed to the thread pool. A Unity WebGL player has no
                    // thread pool, and the continuation is then never run at all — the drain parks
                    // forever and the caller's chat UI animates with no response. Exactly the defect
                    // already fixed once in FetchSseOpenAiTransport.StreamState; this was the second
                    // instance of it.
                    // The price of inline resumption is explicit and accepted: this signal is set from the
                    // registration below, i.e. from inside whatever code calls Cancel() on the caller's
                    // token, so the rest of this method (FinalizeStreamedTurn plus the caller's await tail
                    // up to its next real asynchronous point) runs synchronously on that canceller's stack.
                    // There is no lock held across it, so no deadlock — and a drain that never resumes at
                    // all is not a trade worth making to avoid it.
                    TaskCompletionSource<object> drainSignal = new();
                    using CancellationTokenRegistration registration = deadline.Token.Register(
                        state => ((TaskCompletionSource<object>)state).TrySetResult(result: null),
                        state: drainSignal);

                    // WHY NOT CancelAfter: it is backed by System.Threading.Timer, which does not fire
                    // in WebGL — the grace deadline this method advertises would simply not exist there,
                    // leaving a tool body that ignores its token able to wedge finalization forever.
                    // The host-provided delay runs on the frame loop where there is no timer.
                    Task graceDelay = toolTimeoutMs > 0
                        ? (_settings.ToolInvocationMarshaler ?? PassThroughLlmAsyncMarshaler.Instance)
                        .DelayAsync(milliseconds: toolTimeoutMs + DrainGraceMarginMs, cancellationToken: deadline.Token)
                        : null;

                    await (graceDelay == null
                        ? Task.WhenAny(allInFlight, drainSignal.Task)
                        : Task.WhenAny(allInFlight, drainSignal.Task, graceDelay));

                    if (graceDelay != null)
                    {
                        // Stop the grace delay explicitly: disposing a CancellationTokenSource does NOT
                        // cancel it, so without this the delay would keep the host's loop scheduling it for
                        // the full grace window after the drain has already finished. Cancel is idempotent,
                        // so this is equally safe when the deadline is the thing that just fired.
                        deadline.Cancel();

                        // Observe the delay in EVERY outcome, including the one where it won the race:
                        // cancellation is not "not a fault" here, because a host that bridges a cancelled
                        // UniTask into a Task (AsTask) reports it as an exception, and a delay left
                        // unobserved resurfaces as UnobservedTaskException in an unrelated frame.
                        _ = ObserveAsync(task: graceDelay);
                    }
                }
                else if (!allInFlight.IsCompleted)
                {
                    // Only reached when per-call tool timeouts are explicitly disabled — globally
                    // (DefaultToolTimeoutMs <= 0) or by one of this turn's tools
                    // (ILlmTool.ToolTimeoutMsOverride <= 0) — AND the caller passed an uncancellable
                    // token: honour the "no timeout" choice and wait for natural completion. This is the
                    // one place where disabling the deadline can genuinely park finalization: the
                    // mid-stream-abort call site passes CancellationToken.None on purpose, so nothing
                    // above is left to cancel the tool. That is why a waiting tool should prefer a large
                    // finite budget over turning the deadline off.
                    try
                    {
                        await allInFlight;
                    }
                    catch (Exception)
                    {
                        // WHY: This branch is only reached with an uncancellable token, so there is no outer
                        // cancellation to propagate, and the mid-stream-abort caller relies on this method
                        // returning so the turn is still recorded. Per-call outcomes are read from the slots.
                    }
                }

                // Observe faults/cancellations so worker exceptions (only outer-cancellation OCEs escape
                // ExecuteSingleAsync) never surface as UnobservedTaskException — both when the drain
                // finished and when it gave up waiting and the fault is still to come.
                _ = ObserveAsync(task: allInFlight);
            }

            if (executeDeferred && turn.DeferredCalls != null)
            {
                MEAI.FunctionCallContent[] calls = CallsOf(slots: turn.Slots);
                foreach ((ResolvedCall call, StreamedSlot slot, MEAI.ChatOptions options) in turn.DeferredCalls)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    try
                    {
                        slot.Set(result: await ExecuteResolvedAsync(resolved: call, chatOptions: options,
                            cancellationToken: cancellationToken, pageCalls: calls, hasSiblingCalls: turn.Slots.Count > 1));
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }

            return FinalizeStreamedTurn(turn: turn);
        }

        /// <summary>
        /// Waits for the prior serialized call to end, however it ends, or for <paramref name="cancellationToken"/>;
        /// throws <see cref="OperationCanceledException"/> when the turn was stopped. The predecessor's own fault or
        /// cancellation is not this call's: it is reported through the predecessor's slot.
        /// </summary>
        private static async Task WaitForPredecessorAsync(Task predecessor, CancellationToken cancellationToken)
        {
            // WHY: a predecessor that ignores cancellation used to hold its followers queued after the turn was
            // WHY: stopped. A plain TaskCompletionSource completes inline from the cancel callback, so the wait
            // WHY: needs no thread pool (WebGL has none).
            if (cancellationToken.CanBeCanceled)
            {
                TaskCompletionSource<bool> stopped = new();
                using (cancellationToken.Register(callback: () => stopped.TrySetResult(result: true)))
                    await Task.WhenAny(tasks: new[] { predecessor, stopped.Task });
            }
            else
            {
                try
                {
                    await predecessor;
                }
                catch (Exception)
                {
                    // WHY: the predecessor's outcome is reported through its own slot.
                }
            }

            if (predecessor.IsFaulted) _ = predecessor.Exception;
            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Observes the eventual outcome of a task nobody awaits, so a fault never resurfaces as an
        /// <c>UnobservedTaskException</c> in an unrelated frame.
        /// <para>
        /// WHY NOT <c>ContinueWith(..., TaskScheduler.Default)</c>: <c>ExecuteSynchronously</c> is a hint,
        /// not a guarantee — the TPL is free to queue the continuation to the thread pool instead, and a
        /// Unity WebGL player has no thread pool, so the fault would stay unobserved there forever. An
        /// <c>await</c> needs no scheduler at all.
        /// </para>
        /// </summary>
        private static async Task ObserveAsync(Task task)
        {
            try
            {
                await task;
            }
            catch
            {
                // Observing IS the purpose: real outcomes are reported through the per-call slots.
            }
        }

        /// <summary>
        /// Shared completion tail of <see cref="CompleteStreamedTurn"/> and
        /// <see cref="CompleteStreamedTurnAsync"/>: arrival-order slot collation, per-call signature
        /// registration for the slots that succeeded, and exactly one consecutive-error record for
        /// the turn (echo no-op slots take no part in it — same rule as <see cref="CollateBatch"/>).
        /// </summary>
        private BatchToolCallResult FinalizeStreamedTurn(StreamedTurn turn)
        {
            if (turn.IsFinalized)
                throw new InvalidOperationException(message: "The streamed turn has already been finalized.");

            turn.IsFinalized = true;
            // Collate strictly in arrival order (batch parity: original call order), independent
            // of completion order. A slot still empty here means its call never produced a result
            // before finalization (cancelled / stream aborted mid-flight): it collates as an
            // explicit failure so a partially-applied turn keeps full result accounting.
            int executed = 0;
            int executedFailed = 0;
            ToolCallResult[] outcomes = new ToolCallResult[turn.Slots.Count];
            bool turnChangedState = false;
            for (int slotIndex = 0; slotIndex < turn.Slots.Count; slotIndex++)
            {
                StreamedSlot slot = turn.Slots[index: slotIndex];
                if (!slot.TryGet(result: out ToolCallResult r))
                    r = CreateFinalizedFailure(callId: slot.Call.CallId,
                        message: "Error: Tool call did not complete - the turn was finalized (cancelled " +
                                 "or stream aborted) while the call was still in flight.");

                outcomes[slotIndex] = r;
                if (!turn.DuplicateSlots.Contains(item: slot) && r.Succeeded && turn.SlotChangesState[index: slotIndex])
                    turnChangedState = true;
            }

            if (turnChangedState) ForgetReadSignatures();

            for (int slotIndex = 0; slotIndex < turn.Slots.Count; slotIndex++)
            {
                StreamedSlot slot = turn.Slots[index: slotIndex];
                ToolCallResult r = outcomes[slotIndex];
                if (turn.DuplicateSlots.Contains(item: slot) || r.Refused) continue;

                executed++;
                if (!r.Succeeded)
                    executedFailed++;
                else if (turn.SlotSignatures[index: slotIndex] != null)
                    RegisterSucceededSignature(signature: turn.SlotSignatures[index: slotIndex],
                        changesState: turn.SlotChangesState[index: slotIndex],
                        turnChangedState: turnChangedState);
            }

            // The gate is only safe to dispose once no worker can touch it; a worker abandoned by
            // the bounded drain may still call Release, so in that case the gate is left to the GC
            // (a SemaphoreSlim whose AvailableWaitHandle was never read holds no unmanaged state).
            if (turn.Gate != null && turn.InFlight.TrueForAll(t => t.IsCompleted)) turn.Gate.Dispose();

            if (turn.Slots.Count > 0) RecordTurnOutcome(executed: executed, executedFailed: executedFailed);

            return new BatchToolCallResult
            {
                Results = ProjectBatchResults(outcomes: outcomes, calls: CallsOf(slots: turn.Slots)),
                AnyFailed = executedFailed > 0,
                AllFailed = executed > 0 && executedFailed == executed,
                AllDuplicates = turn.Slots.Count > 0 && executed == 0
            };
        }

        // WHY loops: the projection runs once per tool batch; a LINQ chain adds an iterator and a closure each time.
        private static MEAI.FunctionCallContent[] CallsOf(ResolvedCall[] resolved)
        {
            MEAI.FunctionCallContent[] calls = new MEAI.FunctionCallContent[resolved.Length];
            for (int i = 0; i < calls.Length; i++) calls[i] = resolved[i].Call;
            return calls;
        }

        private static MEAI.FunctionCallContent[] CallsOf(List<StreamedSlot> slots)
        {
            MEAI.FunctionCallContent[] calls = new MEAI.FunctionCallContent[slots.Count];
            for (int i = 0; i < calls.Length; i++) calls[i] = slots[i].Call;
            return calls;
        }

        private static ToolCallResult CreateFinalizedFailure(string callId, string message)
        {
            return new ToolCallResult
            {
                Result = new MEAI.FunctionResultContent(callId: callId, result: message),
                Succeeded = false
            };
        }

        /// <summary>Record that all tools in the current iteration succeeded.</summary>
        public void RecordSuccess()
        {
            _consecutiveErrors = 0;
            if (_settings.LogMeaiToolCallingSteps)
                _logger.Info(
                    message: "[ToolPolicy] All succeeded, error counter reset to 0", tag: LogTag.Llm);
        }

        /// <summary>Record that at least one tool in the current iteration failed.</summary>
        public void RecordFailure()
        {
            _consecutiveErrors++;
            if (_settings.LogMeaiToolCallingSteps)
                _logger.Info(
                    message: $"[ToolPolicy] Some failed, error counter={_consecutiveErrors}/{_maxConsecutiveErrors}",
                    tag: LogTag.Llm);
        }

        /// <summary>
        /// The terminal response for when the consecutive-failure limit is reached and the tool-free
        /// wrap-up turn produced no text. This is assistant text the USER will see - hence a plain
        /// sentence stating the reason rather than machine JSON: what used to go out as the reply was
        /// <c>{"error":"Agent aborted ..."}</c>, and the learner read a raw object.
        /// </summary>
        public MEAI.ChatResponse BuildMaxErrorsResponse()
        {
            _logger.Warn(
                message: $"[ToolPolicy] Max consecutive errors ({_maxConsecutiveErrors}) reached, stopping.",
                tag: LogTag.Llm);

            bool hasFailure = false;
            LlmToolCallTrace lastFailure = default;
            lock (_traceLock)
            {
                for (int i = _executedTraces.Count - 1; i >= 0; i--)
                    if (!_executedTraces[index: i].Success)
                    {
                        lastFailure = _executedTraces[index: i];
                        hasFailure = true;
                        break;
                    }
            }

            string text =
                $"I could not finish this request: {_maxConsecutiveErrors} tool calls in a row failed, " +
                "so I stopped instead of retrying further.";
            if (hasFailure && !string.IsNullOrWhiteSpace(value: lastFailure.Name))
            {
                const int maxDetailChars = 200;
                string fullDetail = (lastFailure.Detail ?? "").Replace(oldChar: '\n', newChar: ' ').Trim();
                string detail = TruncationMarker.ClipPrefix(text: fullDetail, maxChars: maxDetailChars,
                    droppedChars: out int dropped);
                if (dropped > 0)
                    _logger.Info(
                        message: $"[ToolPolicy] Stop reply: last failure detail of '{lastFailure.Name}' clipped, " +
                                 $"{fullDetail.Length} chars total -> {fullDetail.Length - dropped} kept, {dropped} dropped.",
                        tag: LogTag.Llm);

                text += string.IsNullOrEmpty(value: detail)
                    ? $" The last failing tool was '{lastFailure.Name}'."
                    : $" The last failing tool was '{lastFailure.Name}': {detail}";
            }

            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: text))
            {
                FinishReason = MEAI.ChatFinishReason.Stop
            };
        }

        /// <summary>Result of a single tool call execution.</summary>
        public struct ToolCallResult
        {
            public MEAI.FunctionResultContent Result;
            public bool Succeeded;
            internal int? TraceIndex;
            internal ResultSizeOptions ResultSizing;

            /// <summary>
            /// The gate refused the call for the first time this turn: the model is told and the call counts neither as
            /// a success nor as an error.
            /// </summary>
            public bool Refused;
        }

        internal struct ResultSizeOptions
        {
            public ILlmToolResultCutAdvice Adviser;
            public ILlmToolResultCutFallback Fallback;
            public string AdviceName;
            public IDictionary<string, object> AdviceArguments;
            public bool IsSkillRead;
            public bool PreserveStructure;
            public int HardCap;
            public int WarnChars;
        }

        /// <summary>Result of batch tool call execution.</summary>
        public struct BatchToolCallResult
        {
            public List<MEAI.AIContent> Results;

            /// <summary>True when at least one EXECUTED call failed. Echo no-op slots never count.</summary>
            public bool AnyFailed;

            /// <summary>
            /// True when every executed tool call in the batch failed. An echo-only batch is never "all failed" — see <see cref="AllDuplicates"/>.
            /// </summary>
            public bool AllFailed;

            /// <summary>
            /// True when every call of the batch was an echo of a call that already succeeded earlier in
            /// this request: nothing executed, the model got structured no-ops, and the turn is neither
            /// progress nor failure (the consecutive-error counter was left untouched).
            /// </summary>
            public bool AllDuplicates;
        }

        /// <summary>
        /// Determines whether a tool result indicates success. Uses top-level JSON
        /// failure keys first, then conservative plain-text failure prefixes.
        /// </summary>
        internal static bool IsToolResultSuccess(string resultText)
        {
            if (string.IsNullOrEmpty(value: resultText)) return true; // empty result is not a failure signal

            // Attempt structured JSON parse for reliable detection.
            try
            {
                JObject json = JObject.Parse(json: resultText);
                foreach (JProperty property in json.Properties())
                {
                    // A truthy "error" value is a failure signal. Many result contracts (e.g. MemoryResult)
                    // always serialize an "Error" property, null on success - presence alone must not count.
                    if (string.Equals(a: property.Name, b: "error",
                            comparisonType: StringComparison.OrdinalIgnoreCase) &&
                        IsTruthyErrorValue(token: property.Value))
                        return false;

                    // WHY: MCP-style "isError": only an explicit boolean true is a failure signal;
                    // any other shape stays neutral (top-level only, no nested probing).
                    if (string.Equals(a: property.Name, b: "isError",
                            comparisonType: StringComparison.OrdinalIgnoreCase) &&
                        property.Value.Type == JTokenType.Boolean &&
                        property.Value.Value<bool>())
                        return false;

                    if ((string.Equals(a: property.Name, b: "ok", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(a: property.Name, b: "succeeded",
                             comparisonType: StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(a: property.Name, b: "success",
                             comparisonType: StringComparison.OrdinalIgnoreCase)) &&
                        IsExplicitFalse(token: property.Value))
                        return false;
                }

                return true;
            }
            catch
            {
                string trimmed = resultText.TrimStart();
                if (StartsWithFailurePrefix(text: trimmed)) return false;

                // Preserve legacy non-JSON detection without treating ordinary text containing
                // "success" as a failure.
                return !ContainsLegacySuccessFalse(text: trimmed);
            }
        }

        private static bool IsTruthyErrorValue(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return false;

            if (token.Type == JTokenType.String) return !string.IsNullOrEmpty(value: token.Value<string>());

            if (token.Type == JTokenType.Boolean)
                // Some contracts use "error": false to mean "no error".
                return token.Value<bool>();

            // Non-null object/array/number error payloads are still a meaningful failure signal.
            return true;
        }

        private static bool IsExplicitFalse(JToken token)
        {
            if (token == null) return false;

            if (token.Type == JTokenType.Boolean) return !token.Value<bool>();

            if (token.Type == JTokenType.String &&
                bool.TryParse(value: token.Value<string>(), result: out bool parsed))
                return !parsed;

            return false;
        }

        private static bool StartsWithFailurePrefix(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return false;

            string lower = text.ToLowerInvariant();
            return lower.StartsWith(value: "failed", comparisonType: StringComparison.Ordinal) ||
                   lower.StartsWith(value: "failure", comparisonType: StringComparison.Ordinal) ||
                   lower.StartsWith(value: "error:", comparisonType: StringComparison.Ordinal) ||
                   lower.StartsWith(value: "exception", comparisonType: StringComparison.Ordinal) ||
                   lower.StartsWith(value: "system.exception", comparisonType: StringComparison.Ordinal);
        }

        private static bool ContainsLegacySuccessFalse(string text)
        {
            return text.IndexOf(value: "\"Success\":false", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf(value: "\"success\":false", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
#endif
