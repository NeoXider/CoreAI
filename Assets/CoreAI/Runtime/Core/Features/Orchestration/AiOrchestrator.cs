using System;
using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai.SubAgents;
using CoreAI.Logging;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Audit;
using CoreAI.Authority;
using CoreAI.Diagnostics;
using CoreAI.Messaging;
using CoreAI.Session;
using Newtonsoft.Json.Linq;
using static CoreAI.Messaging.AiGameCommandTypeIds;

namespace CoreAI.Ai
{
    /// <summary>
    /// Orchestration pipeline: prompts, memory, <see cref="ILlmClient"/> invocation,
    /// optional structured-output retry via <see cref="IRoleStructuredResponsePolicy"/>, command publication.
    /// </summary>
    public sealed partial class AiOrchestrator : IAiOrchestrationService, IAiTaskResultService, IAiActorContextResolver,
        IUnstartedAiTurnRecorder, IAgentMemoryScopeProviderSource
    {
        /// <summary>
        /// Longest tool detail Full history deduplicates by its line-ending and whitespace normalized text; a longer
        /// one collapses only into an exact copy.
        /// </summary>
        internal const int DedupeDetailMaxChars = 256;

        private readonly IAuthorityHost _authority;
        private readonly ILlmClient _llm;
        private readonly IAiGameCommandSink _commandSink;
        private readonly ISessionTelemetryProvider _telemetry;
        private readonly AiPromptComposer _promptComposer;
        private readonly IAgentMemoryStore _memoryStore;
        private readonly AgentMemoryPolicy _memoryPolicy;
        private readonly HashSet<string> _reportedUnknownRoles = new(comparer: StringComparer.Ordinal);
        private readonly IRoleStructuredResponsePolicy _structuredPolicy;
        private readonly IAiOrchestrationMetrics _metrics;
        private readonly ICoreAISettings _settings;
        private readonly IConversationContextManager _contextManager;
        private readonly IAgentTurnTraceSink _traceSink;
        private readonly IContextBudgetPolicy _contextBudgetPolicy;
        private readonly ITokenEstimator _tokenEstimator;
        private readonly IConversationCompactionCoordinator _compactionCoordinator;
        private readonly IActorIdentityProvider _actorIdentityProvider;
        private readonly IAgentMemoryScopeProvider _scopeProvider;

        // WHY: A context limit the backend reported once (llama.cpp "n_ctx") is remembered per route so
        // later turns are budgeted against it up front, instead of paying a refused request every time
        // the configured window (often the "unlimited, provider decides" sentinel) exceeds the real one.
        private readonly Dictionary<string, int> _reportedContextWindowByRoute = new(comparer: StringComparer.Ordinal);
        private readonly object _reportedContextWindowGate = new();

        /// <summary>Constructs orchestrator dependencies (usual registration path: DI container).</summary>
        public AiOrchestrator(
            IAuthorityHost authority,
            ILlmClient llm,
            IAiGameCommandSink commandSink,
            ISessionTelemetryProvider telemetry,
            AiPromptComposer promptComposer,
            IAgentMemoryStore memoryStore,
            AgentMemoryPolicy memoryPolicy,
            IRoleStructuredResponsePolicy structuredPolicy,
            IAiOrchestrationMetrics metrics,
            ICoreAISettings settings,
            IActorIdentityProvider actorIdentityProvider,
            IConversationContextManager contextManager = null,
            IAgentTurnTraceSink traceSink = null,
            IContextBudgetPolicy contextBudgetPolicy = null,
            ITokenEstimator tokenEstimator = null,
            IConversationCompactionCoordinator compactionCoordinator = null)
            : this(authority: authority, llm: llm, commandSink: commandSink, telemetry: telemetry,
                promptComposer: promptComposer, memoryStore: memoryStore, memoryPolicy: memoryPolicy,
                structuredPolicy: structuredPolicy, metrics: metrics, settings: settings,
                actorIdentityProvider: actorIdentityProvider, contextManager: contextManager, traceSink: traceSink,
                contextBudgetPolicy: contextBudgetPolicy, tokenEstimator: tokenEstimator,
                compactionCoordinator: compactionCoordinator, scopeProvider: null)
        {
        }

        /// <summary>Constructs orchestrator dependencies with an explicit admission scope provider.</summary>
        public AiOrchestrator(
            IAuthorityHost authority,
            ILlmClient llm,
            IAiGameCommandSink commandSink,
            ISessionTelemetryProvider telemetry,
            AiPromptComposer promptComposer,
            IAgentMemoryStore memoryStore,
            AgentMemoryPolicy memoryPolicy,
            IRoleStructuredResponsePolicy structuredPolicy,
            IAiOrchestrationMetrics metrics,
            ICoreAISettings settings,
            IActorIdentityProvider actorIdentityProvider,
            IConversationContextManager contextManager,
            IAgentTurnTraceSink traceSink,
            IContextBudgetPolicy contextBudgetPolicy,
            ITokenEstimator tokenEstimator,
            IConversationCompactionCoordinator compactionCoordinator,
            IAgentMemoryScopeProvider scopeProvider)
        {
            _authority = authority;
            _llm = llm;
            _commandSink = commandSink;
            _telemetry = telemetry;
            _promptComposer = promptComposer;
            _memoryStore = memoryStore;
            _memoryPolicy = memoryPolicy;
            _structuredPolicy = structuredPolicy ?? new NoOpRoleStructuredResponsePolicy();
            _metrics = metrics ?? new NullAiOrchestrationMetrics();
            _settings = settings ?? throw new ArgumentNullException(paramName: nameof(settings));
            _contextManager = contextManager ??
                              new CheckpointConversationContextManager(
                                  summaryStore: new InMemoryConversationSummaryStore(),
                                  tokenEstimator: tokenEstimator);
            _traceSink = traceSink ?? new NullAgentTurnTraceSink();
            _contextBudgetPolicy = contextBudgetPolicy ?? new DefaultContextBudgetPolicy();
            _tokenEstimator = tokenEstimator ?? new HeuristicTokenEstimator();
            _compactionCoordinator = compactionCoordinator ?? new DefaultConversationCompactionCoordinator();
            _actorIdentityProvider = actorIdentityProvider ??
                                     throw new ArgumentNullException(paramName: nameof(actorIdentityProvider));
            _scopeProvider = scopeProvider ?? AgentMemoryScopeKey.ResolveKnownProvider(candidate: memoryStore);
        }

        /// <summary>Constructs a scoped orchestrator while retaining convenient optional policy dependencies.</summary>
        public static AiOrchestrator CreateWithMemoryScope(
            IAuthorityHost authority,
            ILlmClient llm,
            IAiGameCommandSink commandSink,
            ISessionTelemetryProvider telemetry,
            AiPromptComposer promptComposer,
            IAgentMemoryStore memoryStore,
            AgentMemoryPolicy memoryPolicy,
            IRoleStructuredResponsePolicy structuredPolicy,
            IAiOrchestrationMetrics metrics,
            ICoreAISettings settings,
            IActorIdentityProvider actorIdentityProvider,
            IAgentMemoryScopeProvider scopeProvider,
            IConversationContextManager contextManager = null,
            IAgentTurnTraceSink traceSink = null,
            IContextBudgetPolicy contextBudgetPolicy = null,
            ITokenEstimator tokenEstimator = null,
            IConversationCompactionCoordinator compactionCoordinator = null)
        {
            return new AiOrchestrator(authority: authority, llm: llm, commandSink: commandSink, telemetry: telemetry,
                promptComposer: promptComposer, memoryStore: memoryStore,
                memoryPolicy: memoryPolicy, structuredPolicy: structuredPolicy, metrics: metrics, settings: settings,
                actorIdentityProvider: actorIdentityProvider, contextManager: contextManager,
                traceSink: traceSink, contextBudgetPolicy: contextBudgetPolicy, tokenEstimator: tokenEstimator,
                compactionCoordinator: compactionCoordinator, scopeProvider: scopeProvider);
        }

        /// <inheritdoc />
        public bool TryGetMemoryScopeProvider(out IAgentMemoryScopeProvider provider)
        {
            provider = _scopeProvider;
            return provider != null;
        }

        /// <inheritdoc />
        public ActorContext ResolveActorContext(AiTaskRequest task)
        {
            if (task == null) throw new ArgumentNullException(paramName: nameof(task));

            string roleId = ResolveRoleId(task: task);
            ActorContext actorContext = task.ActorContext ?? _actorIdentityProvider.GetActorContext(roleId: roleId);
            actorContext.AssertTrusted();
            task.ActorContext = actorContext;
            return actorContext;
        }

        /// <summary>
        /// Builds the request bundle shared by <see cref="RunTaskAsync"/> and <see cref="RunStreamingAsync"/>.
        /// </summary>
        private async Task<RequestBundle> BuildRequestAsync(
            AiTaskRequest task,
            int contextRetryPass,
            ContextOverflowEvidence overflowEvidence,
            CancellationToken cancellationToken,
            CompactionDirective compaction = null)
        {
            // WHY: a turn whose host lifetime ended must not build a request that later commits anything.
            AiTurnCommit.ThrowIfRevoked(guard: task.TurnCommitGuard);
            string roleId = ResolveRoleId(task: task);
            string routingRoleId = task.ModelOptionsRoleId ?? roleId;
            string routingProfileId = ResolveRoutingProfileId(task: task, roleId: roleId);
            LlmRoleRouteSnapshot route = (_llm as ILlmRequestRouteSource)?.CaptureRequestRoute(roleId: routingRoleId,
                routingProfileId: routingProfileId);
            bool supportsNativeToolCalling = route == null
                ? _llm.SupportsNativeToolCallingForRole(agentRoleId: routingRoleId, routingProfileId: routingProfileId)
                : route.Client?.SupportsNativeToolCallingForRole(agentRoleId: routingRoleId) == true;
            ActorContext actorContext = task.ActorContext.Value;
            actorContext.AssertTrusted();
            string traceId = string.IsNullOrWhiteSpace(value: task.TraceId)
                ? Guid.NewGuid().ToString(format: "N")
                : task.TraceId.Trim();
            GameSessionSnapshot snap = _telemetry.BuildSnapshot();
            string systemBase = _promptComposer.GetSystemPrompt(roleId: roleId, overrideBasePrompt: task.SystemPrompt,
                includeRoleAdditions: !task.UseStandaloneSystemPrompt);
            string requestSystemPrompt = task.RequestSystemInstructions;
            FinishTaskTool finishTask = task.FinishTask;
            bool nativeFinish = (finishTask != null || task.ShareWorkerToolPrefix) && supportsNativeToolCalling;
            if (finishTask != null)
            {
                finishTask.UsesTextFallback = !nativeFinish;
                if (finishTask.UsesTextFallback)
                    requestSystemPrompt = AppendTailBudgetSection(system: requestSystemPrompt,
                        tailBlock: SubAgentOutcome.Instructions);
            }

            string requestSystemInstructions = BuildRequestSystemInstructions(requestSystemPrompt: requestSystemPrompt);
            CoreAIProjectInstructionContext project = _promptComposer.GetBudgetedProjectContext(request: task);
            int projectTokens = project?.Tokens ?? 0;
            string worldState = _promptComposer.BuildRuntimeContext(request: task, roleId: roleId, traceId: traceId,
                includeBudgetedProject: false);
            string worldStateInstructions = BuildWorldStateInstructions(worldState: worldState);

            string system = systemBase;
            AgentMemoryState memoryState = null;
            AgentMemoryPromptParts memoryParts = default;
            bool useMemoryTool = (_memoryPolicy?.IsMemoryEnabled(roleId: roleId) ?? false) &&
                                 AiTaskRequestScopeRules.AllowsDurableMemory(task: task);
            if (useMemoryTool &&
                _memoryStore != null && _memoryStore.TryLoad(roleId: roleId, state: out memoryState) &&
                !string.IsNullOrWhiteSpace(value: memoryState?.Memory))
            {
                if (task.IsEphemeralTurn)
                {
                    // WHY: Some stores return a shared memory object. Projection may consolidate the
                    // same snapshot fields as a normal turn without mutating even that store's RAM.
                    memoryState = new AgentMemoryState
                    {
                        Memory = memoryState.Memory,
                        SystemPromptMemorySnapshot = memoryState.SystemPromptMemorySnapshot,
                        SystemPromptMemoryVersion = memoryState.SystemPromptMemoryVersion,
                        Versions = memoryState.Versions
                    };
                }
                if (AgentMemoryPromptPlacement.NeedsInitialSnapshot(state: memoryState) &&
                    AgentMemoryPromptPlacement.ConsolidateSnapshot(state: memoryState))
                {
                    // WHY: this snapshot write is a turn effect; a revoked turn must not mutate the store.
                    if (!task.IsEphemeralTurn &&
                        !AiTurnCommit.Try(guard: task.TurnCommitGuard,
                            commit: () => _memoryStore.Save(roleId: roleId, state: memoryState)))
                        throw new AiTurnCommit.RevokedException();
                }

                memoryParts = AgentMemoryPromptPlacement.Build(state: memoryState);
            }

            string user = _promptComposer.BuildUserPayload(snap: snap, task: task);
            // WHY: a role built with enforced ChatOnly has no tools at all; a per-call tool list or a
            // native finish tool from the transport must not reintroduce them through the request path.
            bool chatOnlyEnforced = _memoryPolicy != null &&
                                    _memoryPolicy.TryGetEnforcedMode(roleId: roleId, mode: out AgentMode enforcedMode) &&
                                    enforcedMode == AgentMode.ChatOnly;
            IReadOnlyList<ILlmTool> carriedTools = chatOnlyEnforced
                ? null
                : _memoryPolicy?.ApplyToolMode(roleId: roleId, tools: task?.RequestTools) ?? task?.RequestTools;
            if (finishTask?.UsesTextFallback == true)
                carriedTools = carriedTools?.Where(predicate: tool => !ReferenceEquals(objA: tool, objB: finishTask)).ToArray();
            else if (nativeFinish && !chatOnlyEnforced)
            {
                FinishTaskTool offered = finishTask ?? FinishTaskTool.LeadSchema;
                if (carriedTools?.Contains(value: offered) != true)
                    carriedTools = new List<ILlmTool>(collection: carriedTools ?? Array.Empty<ILlmTool>()) { offered };
            }

            IReadOnlyList<string> requestToolNames = NamesOf(tools: carriedTools);
            // WHY ordered here, once, by AiToolOrder: the role's tools first and the request's own after them, so a
            // tool one request carries never moves the start every agent of the role shares with the provider cache.
            IReadOnlyList<ILlmTool> roleTools = AiToolOrder.Of(
                tools: AiTaskRequestScopeRules.MergeRequestTools(
                    roleTools: task.UseRequestToolsOnly || chatOnlyEnforced
                        ? null : _memoryPolicy?.GetToolsForRole(roleId: roleId),
                    requestTools: carriedTools),
                requestToolNames: requestToolNames);
            ILiveSkillCatalog projectSkills = _memoryPolicy?.ProjectSkillSource?.GetProjectSkills(actor: actorContext);
            if (projectSkills != null && projectSkills.Count > 0)
                roleTools = ReadSkillLlmTool.BindProjectSkills(tools: roleTools, project: projectSkills);

            if (task.RequireNativeToolCalling && !supportsNativeToolCalling)
                roleTools = Array.Empty<ILlmTool>();
            if (NeedsUnscopedMemoryRestriction(task: task))
                roleTools = roleTools.Where(tool => !string.Equals(a: tool.Name, b: "memory",
                    comparisonType: StringComparison.OrdinalIgnoreCase)).ToArray();
            if (task.WorldHistory?.Provider == null && task.WorldHistory?.Retired != true &&
                roleTools.Any(tool => tool is IRoutedWorldHistoryTool { RequiresWorldRoute: true }))
                roleTools = roleTools.Where(tool => tool is not IRoutedWorldHistoryTool { RequiresWorldRoute: true }).ToArray();
            IReadOnlyList<ILlmTool> tools = task.ToolSchemaOverride?.BudgetTools ??
                                            FilterToolsForRequest(tools: roleTools, task: task);
            system = AgentMemoryPolicy.WithoutUnofferedSkillAuthoringHint(systemPrompt: system, offered: tools);
            system = AiToolContractPromptFormatter.AppendStableRoleToolContract(system: system, roleTools: roleTools,
                settings: _settings, supportsNativeToolCalling: supportsNativeToolCalling, requestToolNames: requestToolNames);
            string toolAvailability =
                AiToolContractPromptFormatter.BuildRequestToolAvailabilityMessage(requestTools: tools, task: task,
                    requestToolNames: requestToolNames);
            string systemForBudget = AppendTailBudgetSection(system: system, tailBlock: requestSystemInstructions);
            systemForBudget = AppendTailBudgetSection(system: systemForBudget, tailBlock: memoryParts.PrefixBlock);
            systemForBudget = AppendTailBudgetSection(system: systemForBudget, tailBlock: memoryParts.TailBlock);
            systemForBudget = AppendTailBudgetSection(system: systemForBudget, tailBlock: toolAvailability);
            systemForBudget = AppendTailBudgetSection(system: systemForBudget, tailBlock: worldStateInstructions);

            AgentMemoryPolicy.RoleMemoryConfig roleConfig =
                _memoryPolicy?.GetRoleConfig(roleId: roleId) ??
                new AgentMemoryPolicy.RoleMemoryConfig { ToolResultMemory = ToolResultMemoryPolicy.Full };
            roleConfig = ResolveRoleConfigForRequest(roleConfig: roleConfig, task: task, roleId: roleId);

            int contextWindowTokens = roleConfig.ContextTokens > 0
                ? roleConfig.ContextTokens
                : _settings.ContextWindowTokens;
            // WHY: a route whose window is only the host default must not overwrite the host's assumed
            // window for tool budgeting; only an endpoint-reported window is evidence.
            int? routedWindowTokens = route == null
                ? _llm.ResolveContextWindowTokensForRole(agentRoleId: routingRoleId, routingProfileId: routingProfileId)
                : route.ReportedContextWindowTokens;
            if (routedWindowTokens > 0)
                // WHY: budgets must follow the routed endpoint's real window — after a 128K→8K
                // switch the configured budget would overflow every turn. An explicit per-role
                // budget still applies when it is stricter than the endpoint.
                contextWindowTokens = roleConfig.ContextTokens > 0
                    ? Math.Min(val1: contextWindowTokens, val2: routedWindowTokens.Value)
                    : routedWindowTokens.Value;

            string routeWindowKey =
                BuildRouteWindowKey(roleId: roleId,
                    routingProfileId: route?.ProfileId ?? routingProfileId,
                    routedWindowTokens: routedWindowTokens);
            int reportedWindowTokens = GetReportedContextWindow(routeWindowKey: routeWindowKey);
            if (reportedWindowTokens > 0)
                contextWindowTokens = Math.Min(val1: contextWindowTokens, val2: reportedWindowTokens);

            if (contextRetryPass > 0)
                contextWindowTokens = BoundWindowForOverflowRetry(configuredWindowTokens: contextWindowTokens,
                    evidence: overflowEvidence);

            ConversationContextBuildArgs ctxBuildArgs = null;
            int? resolvedMaxOutput =
                ResolveMaxOutputTokens(perCall: task.MaxOutputTokens, perAgent: roleConfig.MaxOutputTokens);
            ContextBudget budget = default;
            if (task.ChatHistoryOverride != null || (roleConfig.WithChatHistory && _memoryStore != null))
            {
                ContextBudgetRequest budgetRequest = new()
                {
                    MaxContextTokens = contextWindowTokens,
                    SystemPrompt = systemForBudget,
                    UserPayload = user,
                    InlinedAttachmentTokens =
                        AiUserMessageBuilder.EstimateInlinedTextTokens(attachments: task?.Attachments) + projectTokens,
                    Tools = tools,
                    MaxOutputTokens = resolvedMaxOutput,
                    ContextRetryLevel = contextRetryPass
                };
                budget = _contextBudgetPolicy.Compute(request: budgetRequest, estimator: _tokenEstimator);
                // WHY everything but the conversation counts against the threshold: the threshold is a share of
                // the WINDOW (what the request must fit), and the system prompt, tools, per-turn tail, payload and
                // the output reserve take their part of it whatever the history does.
                ctxBuildArgs = new ConversationContextBuildArgs
                {
                    ContextWindowTokens = contextWindowTokens,
                    FixedPromptTokens = budget.EstimatedFixedPromptTokens + budget.ReservedForCompletion +
                                        budget.ReservedSlackTokens,
                    SourceBudget = budget,
                    CompactionTriggerRatio =
                        roleConfig.CompactionTriggerRatio ?? _settings.ConversationCompactionTriggerRatio,
                    MaxMessagesBeforeCompaction = Math.Max(val1: 0, val2: roleConfig.MaxChatHistoryMessages),
                    AutoCompaction = _settings.EnableConversationHistorySummarization &&
                                     roleConfig.UseLlmContextCompaction,
                    Fallback = _settings.ConversationCompactionFallback,
                    ForceCompaction = compaction != null,
                    CompactionInstruction = compaction?.Instruction ?? "",
                    MaxSummaryTokens = _settings.ConversationRolledSummaryMaxTokens,
                    ContextRetryLevel = contextRetryPass,
                    EnableContextPruning = _settings.EnableContextPruning,
                    DeferSummaryPersistence = true
                };
                ctxBuildArgs.Summarizer = BuildSummarizer(roleId: roleId, traceId: traceId, actorId: actorContext.ActorId,
                    system: system, tools: tools, requestToolNames: requestToolNames, task: task,
                    roleConfig: roleConfig, contextWindowTokens: contextWindowTokens,
                    routingProfileId: compaction?.RoutingProfileId);
            }

            // WHY decided once, inside BuildChatHistoryAsync, from the RAW store tail of the one history read
            // every turn already makes: the prompt filter and the teardown append must agree, and a second
            // GetChatHistory(roleId, 1) per request was a synchronous gate wait on the main thread for a file
            // store. Deciding on the pruned/folded prompt tail disagreed whenever pruning removed a message
            // after the user turn ([user X, tool] with tool results pruned looks like an unanswered X).
            (string updatedSystem, List<Microsoft.Extensions.AI.ChatMessage> chatHistory, bool wasCompacted,
                    ConversationContextSnapshot contextSnapshot, bool resendOfUnansweredUserTurn) =
                await BuildChatHistoryAsync(roleId: roleId, roleConfig: roleConfig, system: system,
                    buildArgs: ctxBuildArgs, traceId: traceId, task: task,
                    cancellationToken: cancellationToken);
            system = updatedSystem;
            if (compaction != null) compaction.Snapshot = contextSnapshot;
            bool shouldConsolidateMemorySnapshot = wasCompacted || contextRetryPass > 0;
            if (shouldConsolidateMemorySnapshot &&
                memoryState != null &&
                AgentMemoryPromptPlacement.HasPendingUpdates(state: memoryState) &&
                AgentMemoryPromptPlacement.ConsolidateSnapshot(state: memoryState))
            {
                // WHY: consolidation after compaction/overflow is still a turn effect and must be guarded.
                if (!task.IsEphemeralTurn &&
                    !AiTurnCommit.Try(guard: task.TurnCommitGuard,
                        commit: () => _memoryStore.Save(roleId: roleId, state: memoryState)))
                    throw new AiTurnCommit.RevokedException();
                memoryParts = AgentMemoryPromptPlacement.Build(state: memoryState);
            }

            AppendSystemTailMessage(chatHistory: ref chatHistory, content: requestSystemInstructions);
            AppendMemoryTailMessage(chatHistory: ref chatHistory, memoryTailBlock: memoryParts.PrefixBlock);
            AppendMemoryTailMessage(chatHistory: ref chatHistory, memoryTailBlock: memoryParts.TailBlock);
            AppendSystemTailMessage(chatHistory: ref chatHistory, content: toolAvailability);
            AppendSystemTailMessage(chatHistory: ref chatHistory, content: worldStateInstructions);
            int estimatedPromptTokens =
                _tokenEstimator.EstimateText(text: system ?? "") +
                _tokenEstimator.EstimateText(text: user ?? "") +
                EstimateToolsTokens(tools: tools) +
                EstimateChatHistoryTokens(chatHistory: chatHistory) + projectTokens;
            if (project != null)
            {
                string warning = project.CheckTotal(totalTokens: estimatedPromptTokens +
                    AiUserMessageBuilder.EstimateInlinedTextTokens(attachments: task.Attachments),
                    providerWindow: contextWindowTokens,
                    isSubAgent: SubAgentRequestFactory.IsSubAgentSourceTag(sourceTag: task.SourceTag));
                AppendSystemTailMessage(chatHistory: ref chatHistory, content: project.Text);
                AppendSystemTailMessage(chatHistory: ref chatHistory, content: warning);
                if (warning.Length > 0) estimatedPromptTokens += _tokenEstimator.EstimateText(text: warning);
            }

            AuditContext.SetPromptHash(traceId: traceId,
                promptHash: ComputePromptHash(system: system, user: user, chatHistory: chatHistory));
            return new RequestBundle
            {
                ActorId = actorContext.ActorId,
                RoleId = roleId,
                RoutingProfileId = routingProfileId,
                CapturedRoute = route,
                SupportsNativeToolCalling = supportsNativeToolCalling,
                TraceId = traceId,
                Snapshot = snap,
                SystemPrompt = system,
                UserPayload = user,
                Tools = tools,
                RequestToolNames = requestToolNames,
                ChatHistory = chatHistory,
                RoleConfig = roleConfig,
                Task = task,
                ContextWindowTokens = contextWindowTokens,
                HistoryTokenBudget = ctxBuildArgs == null
                    ? 0
                    : Math.Max(val1: 0, val2: (int)(contextWindowTokens *
                                                    (double)CheckpointConversationContextManager.ResolveTriggerRatio(
                                                        buildArgs: ctxBuildArgs)) - ctxBuildArgs.FixedPromptTokens),
                SummaryTokenBudget = ctxBuildArgs == null
                    ? 0
                    : CheckpointConversationContextManager.ResolveSummaryTokens(buildArgs: ctxBuildArgs),
                SummaryTokensDropped = contextSnapshot?.SummaryTokensDropped ?? 0,
                ChatHistoryMessageCount = chatHistory?.Count ?? 0,
                EstimatedPromptTokens = estimatedPromptTokens,
                ContextSnapshot = contextSnapshot,
                TraceContentEnabled = TraceContentAllowed?.Invoke() == true,
                RouteWindowKey = routeWindowKey,
                ResendOfUnansweredUserTurn = resendOfUnansweredUserTurn
            };
        }

        /// <inheritdoc />
        public async Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
        {
            if (task == null) return null;
            LlmCompletionResult result = await RunTaskResultAsync(task: task, cancellationToken: cancellationToken);
            return result?.Ok == true ? result.Content : UserFacingChatFailureOrNull(task: task, detail: result?.Error);
        }

        /// <inheritdoc />
        public async Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
            CancellationToken cancellationToken = default)
        {
            if (task == null)
                return BuildFailureResult(error: "Task is required.", errorCode: LlmErrorCode.InvalidRequest,
                    httpStatus: null, retryAfterSeconds: null);

            ActorContext actorContext =
                AgentMemoryScopeKey.CaptureKnownActorScope(actor: ResolveActorContext(task: task),
                    provider: _scopeProvider,
                    roleId: ResolveRoleId(task: task));
            task.ActorContext = actorContext;
            task = task.Clone();
            RestrictUnscopedMemory(task: task);
            BindWorldHistory(task: task);
            using IDisposable memoryScope = AgentMemoryScopeExecutionContext.Push(actorContext: actorContext);
            using ToolJobTurn toolJobTurn = BeginToolJobTurn(task: task, cancellationToken: cancellationToken);
            LlmCompletionResult outcome = null;
            try
            {
                outcome = await RunClonedTaskResultAsync(task: task, cancellationToken: cancellationToken);
                return outcome;
            }
            finally
            {
                EndToolJobTurn(turn: toolJobTurn, task: task, answered: outcome?.Ok == true,
                    cancellationToken: cancellationToken);
            }
        }

        /// <summary>The body of <see cref="RunTaskResultAsync"/> for the request's own clone, inside its scopes.</summary>
        private async Task<LlmCompletionResult> RunClonedTaskResultAsync(AiTaskRequest task,
            CancellationToken cancellationToken)
        {
            if (!_authority.CanRunAiTasks)
            {
                // WHY: the chat already rendered this user turn. Authority denial is a terminal orchestration
                // outcome just like provider rejection, so it must not bypass the history teardown boundary.
                EnsureUserTurnRecorded(bundle: null, task: task, latch: new UserTurnHistoryLatch(),
                    suppressPersistenceErrors: true);
                return BuildFailureResult(error: "AI execution disabled.", errorCode: LlmErrorCode.InvalidRequest,
                    httpStatus: null, retryAfterSeconds: null);
            }

            string unknownRole = RefuseUnknownRole(task: task);
            if (unknownRole != null)
                return BuildFailureResult(error: unknownRole, errorCode: LlmErrorCode.InvalidRequest, httpStatus: null,
                    retryAfterSeconds: null);

            RequestBundle bundle = null;
            string roleId;
            string traceId;
            string system;
            string user;
            IReadOnlyList<ILlmTool> tools;
            AgentMemoryPolicy.RoleMemoryConfig roleConfig;
            List<Microsoft.Extensions.AI.ChatMessage> chatHistory;
            int? maxOutputTokens;
            LlmCompletionResult result = null;
            int contextPass = 0;
            int contextOverflowPasses = 0;
            int maxContextOverflowRetries = Math.Max(val1: 0, val2: _settings.MaxContextOverflowRetries);
            ContextOverflowEvidence overflowEvidence = default;
            UserTurnHistoryLatch userTurn = new();
            bool invocationSucceeded = false;

            // WHY: Single invocation for non-context failures; bounded tighter-history rebuilds when the
            // provider reports context-length overflow. Network retries remain in LoggingLlmClientDecorator.
            try
            {
                while (true)
                {
                    // WHY the platform fork is gone: its two branches differed only by
                    // ConfigureAwait(false) off WebGL. Resuming on the host context is now the rule on
                    // every platform, so the fork was trap surface with no behaviour behind it.
                    bundle = await BuildRequestAsync(task: task, contextRetryPass: contextPass,
                        overflowEvidence: overflowEvidence, cancellationToken: cancellationToken);
                    roleId = bundle.RoleId;
                    traceId = bundle.TraceId;
                    system = bundle.SystemPrompt;
                    user = bundle.UserPayload;
                    tools = bundle.Tools;
                    roleConfig = bundle.RoleConfig;
                    chatHistory = bundle.ChatHistory;
                    maxOutputTokens = ResolveMaxOutputTokens(perCall: task.MaxOutputTokens,
                        perAgent: roleConfig.MaxOutputTokens);

                    result = await CompleteMeasuredForTaskAsync(
                        bundle: bundle,
                        task: task,
                        request: BuildCompletionRequest(bundle: bundle, task: task, userPayload: user,
                            maxOutputTokens: maxOutputTokens),
                        cancellationToken: cancellationToken);

                    if (result != null && result.Ok)
                    {
                        // WHY before the empty check: an answer that is only reasoning has nothing for the player,
                        // so it ends as an empty response (or a tool-only line), exactly as the streaming path does.
                        SplitReasoningAtCommit(result: result);
                        string toolOnlyContent =
                            ResolveToolOnlyCompletionContent(content: result.Content,
                                executedToolCalls: result.ExecutedToolCalls);
                        if (!string.IsNullOrEmpty(value: toolOnlyContent))
                        {
                            result.Content = toolOnlyContent;
                            invocationSucceeded = true;
                            break;
                        }
                    }

                    bool isContextOverflow = result != null &&
                                             result.ErrorCode == LlmErrorCode.ContextLengthExceeded;
                    bool canRetryContextOverflow = isContextOverflow &&
                                                   (result.ExecutedToolCalls == null ||
                                                    result.ExecutedToolCalls.Count == 0) &&
                                                   string.IsNullOrEmpty(value: result.Content) &&
                                                   _compactionCoordinator.ShouldRetryAfterContextOverflow(
                                                       failure: result,
                                                       passesAlreadyApplied: contextOverflowPasses,
                                                       maxPasses: maxContextOverflowRetries);
                    if (canRetryContextOverflow)
                    {
                        overflowEvidence = DescribeContextOverflow(bundle: bundle, failure: result);
                        contextOverflowPasses++;
                        contextPass = contextOverflowPasses;
                        continue;
                    }

                    if (contextOverflowPasses > 0 && isContextOverflow)
                    {
                        RecordTrace(bundle: bundle, result: result, assistantResponse: null,
                            error: result?.Error ?? "empty response");
                        return NormalizeTaskFailure(result: result, fallback: "empty response");
                    }

                    RecordTrace(bundle: bundle, result: result, assistantResponse: null,
                        error: result?.Error ?? "empty response");
                    return NormalizeTaskFailure(result: result, fallback: "empty response");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // honour caller cancellation
            }
            catch (OperationCanceledException)
            {
                // WHY: A cancellation (incl. TaskCanceledException from a timeout or a linked token) must
                // propagate as cancellation, not fall into the general catch below and collapse to null —
                // a null result is indistinguishable from a genuine empty model response. Re-throw so the
                // caller can tell "cancelled" apart from "the model returned nothing".
                throw;
            }
            catch (Exception ex)
            {
                Log.Instance.Error(message: $"[AiOrchestrator] Task execution failed: {ex.Message}", tag: LogTag.Llm);
                RecordTrace(bundle: bundle, result: result, assistantResponse: null, error: ex.Message);
                LlmCompletionResult failure = NormalizeTaskFailure(result: result, fallback: ex.Message);
                if (ex is LlmClientException typed)
                {
                    failure.ErrorCode = typed.ErrorCode;
                    failure.HttpStatus = typed.HttpStatus;
                    failure.RetryAfterSeconds = typed.RetryAfterSeconds;
                    failure.ProviderErrorBody = typed.ProviderErrorBody;
                }

                return failure;
            }
            finally
            {
                // WHY: every failed exit writes once here. A successful invocation writes unsuppressed below,
                // so a store failure stops assistant-only persistence without a retry that could duplicate a
                // commit-then-throw append.
                if (!invocationSucceeded && EnsureUserTurnRecorded(bundle: bundle, task: task, latch: userTurn,
                        suppressPersistenceErrors: true))
                    RecordEndedTurnToolResults(bundle: bundle, failed: result);
            }

            // WHY: a guarded turn records its user line inside the commit guard (see SanitizeAndPublish),
            // so doing it here too would write outside the host's lifetime lock.
            if (task.TurnCommitGuard == null)
                EnsureUserTurnRecorded(bundle: bundle, task: task, latch: userTurn);
            string content = SplitReasoningAtCommit(result: result);
            if (_structuredPolicy.ShouldValidate(roleId: roleId) &&
                !_structuredPolicy.TryValidate(roleId: roleId, rawContent: content,
                    failureReason: out string failReason))
            {
                if (result.ExecutedToolCalls != null && result.ExecutedToolCalls.Count > 0)
                {
                    LlmCompletionResult invalid = NormalizeTaskFailure(result: result,
                        fallback: "Structured response validation failed after tool execution.");
                    invalid.ErrorCode = LlmErrorCode.InvalidRequest;
                    // WHY: this early return never reaches SanitizeAndPublish, so record the user line here;
                    // the guard inside EnsureUserTurnRecorded keeps a revoked turn out of the store.
                    EnsureUserTurnRecorded(bundle: bundle, task: task, latch: userTurn);
                    RecordTrace(bundle: bundle, result: invalid, assistantResponse: content, error: invalid.Error);
                    return invalid;
                }

                _metrics.RecordStructuredRetry(actorId: bundle.ActorId, roleId: roleId, traceId: traceId,
                    reason: failReason ?? "");
                AiTaskRequest retryTask = CloneTaskWithStructuredHint(task: task, failureReason: failReason);
                string userRetry = _promptComposer.BuildUserPayload(snap: bundle.Snapshot, task: retryTask);
                // WHY: the retry sends a different user payload than the attempt it repeats, so the audit
                // fingerprint must describe what was actually sent. Left at the first attempt's hash, the audit
                // log pointed at a request nobody sent and a replayed turn looked like the original one.
                AuditContext.SetPromptHash(
                    traceId: traceId,
                    promptHash: ComputePromptHash(system: bundle.SystemPrompt, user: userRetry,
                        chatHistory: bundle.ChatHistory));
                // WHY: the retry IS that request, so its payload, its completion request and its cancellation
                // attribution all read the same object. Driving the retry from the ORIGINAL task hid every field
                // the copy dropped: the retried completion ignored the copy's tool-roundtrip cap, and a dropped
                // caller/deadline token was attributed as the caller's stop instead of the deadline's.
                LlmCompletionResult second;
                try
                {
                    second = await CompleteMeasuredForTaskAsync(
                        bundle: bundle,
                        task: retryTask,
                        request: BuildCompletionRequest(bundle: bundle, task: retryTask, userPayload: userRetry,
                            maxOutputTokens: maxOutputTokens),
                        cancellationToken: cancellationToken);
                }
                catch
                {
                    // WHY: a fault on the retry is terminal too; suppress a store failure so it cannot
                    // replace the completion's own outcome, and let the guard reject a revoked write.
                    EnsureUserTurnRecorded(bundle: bundle, task: task, latch: userTurn,
                        suppressPersistenceErrors: true);
                    throw;
                }

                if (second == null || !second.Ok || string.IsNullOrEmpty(value: second.Content))
                {
                    // WHY: another early return; the guarded recorder keeps a revoked turn out of history.
                    EnsureUserTurnRecorded(bundle: bundle, task: task, latch: userTurn);
                    RecordTrace(bundle: bundle, result: second, assistantResponse: null,
                        error: second?.Error ?? "structured retry failed");
                    return NormalizeTaskFailure(result: second, fallback: "structured retry failed");
                }

                content = SplitReasoningAtCommit(result: second);
                if (!_structuredPolicy.TryValidate(roleId: roleId, rawContent: content, failureReason: out _))
                {
                    // WHY: another early return; the guarded recorder keeps a revoked turn out of history.
                    EnsureUserTurnRecorded(bundle: bundle, task: task, latch: userTurn);
                    RecordTrace(bundle: bundle, result: second, assistantResponse: content,
                        error: "structured validation failed");
                    RecordTokenObservation(bundle: bundle, result: second);
                    LlmCompletionResult invalid =
                        NormalizeTaskFailure(result: second, fallback: "Structured response validation failed.");
                    invalid.ErrorCode = LlmErrorCode.InvalidRequest;
                    return invalid;
                }

                result = second;
            }

            content = SanitizeAndPublish(bundle: bundle, task: task, content: content, result: result,
                userTurn: userTurn);
            result.Content = content;
            return result;
        }

        /// <summary>
        /// Audit fingerprint of the request the model will see: system prompt, user payload and the text
        /// of every chat history message, in that order, newline-separated.
        /// <para>
        /// WHY it is spelled out part by part: the previous form joined the history with
        /// <c>string.Join("\n", (System.Collections.IEnumerable)chatHistory)</c>. A non-generic
        /// <c>IEnumerable</c> binds to the <c>params object[]</c> overload, so <c>Join</c> received ONE
        /// element and hashed <c>List&lt;ChatMessage&gt;.ToString()</c> - the type name - in place of the
        /// conversation. Two turns with the same system prompt and user text but a different history
        /// carried the same "prompt hash" in the audit log. The hash now covers the content, and it is
        /// computed incrementally so the prompt is never copied into one string just to be hashed.
        /// </para>
        /// </summary>
        internal static string ComputePromptHash(
            string system,
            string user,
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> chatHistory)
        {
            int count = chatHistory?.Count ?? 0;
            List<string> parts = new(capacity: 4 + count * 2) { system ?? "", "\n", user ?? "", "\n" };
            for (int i = 0; i < count; i++)
            {
                if (i > 0) parts.Add(item: "\n");

                parts.Add(item: chatHistory[index: i]?.Text ?? "");
            }

            return AuditHash.ComputeParts(parts: parts);
        }

        /// <summary>
        /// <paramref name="result"/> as a failed task outcome: a blank error text becomes
        /// <paramref name="fallback"/>, a missing code becomes <see cref="LlmErrorCode.EmptyResponse"/> for an
        /// empty success and <see cref="LlmErrorCode.ProviderError"/> otherwise. Always a new instance the caller
        /// owns - WHY: <paramref name="result"/> is usually the instance the LLM client returned, which it may
        /// reuse or cache.
        /// </summary>
        private static LlmCompletionResult NormalizeTaskFailure(LlmCompletionResult result, string fallback)
        {
            result ??= new LlmCompletionResult();
            string error = string.IsNullOrWhiteSpace(value: result.Error) ? fallback : result.Error;
            LlmErrorCode code = result.ErrorCode != LlmErrorCode.None
                ? result.ErrorCode
                : result.Ok
                    ? LlmErrorCode.EmptyResponse
                    : LlmErrorCode.ProviderError;
            return result.WithError(error: error, errorCode: code);
        }

        /// <summary>
        /// Per-turn state the streaming teardown needs after the core iterator has stopped producing:
        /// the last request bundle (role id + role memory config) and the write-once user-turn latch.
        /// </summary>
        private sealed class StreamingTurnState
        {
            /// <summary>Most recently built request bundle for the turn; null if none was ever built.</summary>
            public RequestBundle Bundle;

            /// <summary>Keeps user-turn persistence to one store attempt for this turn.</summary>
            public readonly UserTurnHistoryLatch UserTurn = new();
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
            AiTaskRequest task,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            if (task == null)
            {
                yield return new LlmStreamChunk { IsDone = true, Error = "task is null" };
                yield break;
            }

            ActorContext actorContext =
                AgentMemoryScopeKey.CaptureKnownActorScope(actor: ResolveActorContext(task: task),
                    provider: _scopeProvider,
                    roleId: ResolveRoleId(task: task));
            task.ActorContext = actorContext;
            task = task.Clone();
            RestrictUnscopedMemory(task: task);
            BindWorldHistory(task: task);
            using ToolJobTurn toolJobTurn = BeginToolJobTurn(task: task, cancellationToken: cancellationToken);

            StreamingTurnState turn = new();
            LlmStreamChunk terminal = null;
            try
            {
                string unknownRole = _authority.CanRunAiTasks ? RefuseUnknownRole(task: task) : null;
                if (!_authority.CanRunAiTasks)
                    terminal = new LlmStreamChunk
                        { IsDone = true, Error = "authority denied", ErrorCode = LlmErrorCode.InvalidRequest };
                else if (unknownRole != null)
                    terminal = new LlmStreamChunk
                        { IsDone = true, Error = unknownRole, ErrorCode = LlmErrorCode.InvalidRequest };
                else
                    await foreach (LlmStreamChunk chunk in RunActorScopedStreamingCoreAsync(task: task, turn: turn,
                                       actorContext: actorContext,
                                       cancellationToken: cancellationToken))
                    {
                        if (chunk?.IsDone == true)
                        {
                            terminal = chunk.WithError(error: chunk.Error, errorCode: chunk.ErrorCode);
                            terminal.Text = "";
                            terminal.ReasoningText = "";
                            terminal.StartsNewMessage = false;
                            if (!string.IsNullOrEmpty(value: chunk.Text) ||
                                !string.IsNullOrEmpty(value: chunk.ReasoningText))
                                yield return new LlmStreamChunk
                                {
                                    Text = chunk.Text,
                                    ReasoningText = chunk.ReasoningText,
                                    StartsNewMessage = chunk.StartsNewMessage,
                                    GenerationInProgress = chunk.GenerationInProgress,
                                    BufferedStreamingNoToolBinding = chunk.BufferedStreamingNoToolBinding,
                                    BufferedStreamingUseToolProgressHint = chunk.BufferedStreamingUseToolProgressHint
                                };
                            continue;
                        }

                        yield return chunk;
                    }

                // WHY: Consumers may dispose immediately at IsDone; validation, publication and teardown
                // must finish before that public boundary, including when the backend reports done early.
                using (AgentMemoryScopeExecutionContext.Push(actorContext: actorContext))
                {
                    EnsureUserTurnRecorded(bundle: turn.Bundle, task: task, latch: turn.UserTurn,
                        suppressPersistenceErrors: true);
                }

                // WHY before the terminal chunk: a chat cancels the turn's handle once it reads a failure, and the jobs
                // must be recorded as cancelled because the turn failed, not because somebody stopped it.
                EndToolJobTurn(turn: toolJobTurn, task: task,
                    answered: terminal == null || (string.IsNullOrEmpty(value: terminal.Error) &&
                                                   terminal.ErrorCode == LlmErrorCode.None),
                    cancellationToken: cancellationToken);
                yield return terminal ?? new LlmStreamChunk { IsDone = true };
            }
            finally
            {
                // WHY: iterator disposal runs this block after error chunks, yield breaks, cancellation and
                // consumers abandoning enumeration early; the yielding core cannot own universal teardown.
                using (AgentMemoryScopeExecutionContext.Push(actorContext: actorContext))
                {
                    EnsureUserTurnRecorded(bundle: turn.Bundle, task: task, latch: turn.UserTurn,
                        suppressPersistenceErrors: true);
                }
            }
        }

        private async IAsyncEnumerable<LlmStreamChunk> RunActorScopedStreamingCoreAsync(
            AiTaskRequest task, StreamingTurnState turn, ActorContext actorContext,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken)
        {
            IAsyncEnumerator<LlmStreamChunk> core =
                RunStreamingCoreAsync(task: task, turn: turn, cancellationToken: cancellationToken)
                    .GetAsyncEnumerator(cancellationToken: cancellationToken);
            try
            {
                while (true)
                {
                    bool hasNext = false;
                    bool revoked = false;
                    LlmStreamChunk chunk = null;
                    // WHY: Each MoveNext starts in its caller's execution context. A lease spanning
                    // yield return alone cannot keep AsyncLocal memory identity across reader resumes.
                    using (AgentMemoryScopeExecutionContext.Push(actorContext: actorContext))
                    {
                        try
                        {
                            using AiTurnCommit.DispatchScope dispatch = AiTurnCommit.PushDispatchGuard(task.TurnCommitGuard);
                            hasNext = await core.MoveNextAsync();
                            chunk = hasNext ? core.Current : null;
                            AiTurnCommit.ThrowIfRevoked(task.TurnCommitGuard);
                        }
                        catch (AiTurnCommit.RevokedException)
                        {
                            revoked = true;
                        }
                    }
                    if (revoked)
                    {
                        yield return new LlmStreamChunk
                        {
                            IsDone = true,
                            Error = LlmCancellation.CancelledErrorText,
                            ErrorCode = LlmErrorCode.Cancelled
                        };
                        yield break;
                    }

                    if (!hasNext) yield break;
                    yield return chunk;
                }
            }
            finally
            {
                using (AgentMemoryScopeExecutionContext.Push(actorContext: actorContext))
                {
                    await core.DisposeAsync();
                }
            }
        }

        /// <summary>
        /// Streaming turn body: builds the request, pumps provider chunks, handles context-overflow
        /// rebuilds, and publishes on success. Teardown that must survive a <c>yield break</c> lives in
        /// <see cref="RunStreamingAsync"/>.
        /// </summary>
        private async IAsyncEnumerable<LlmStreamChunk> RunStreamingCoreAsync(
            AiTaskRequest task,
            StreamingTurnState turn,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            int contextPass = 0;
            int contextOverflowPasses = 0;
            int maxContextOverflowRetries = Math.Max(val1: 0, val2: _settings.MaxContextOverflowRetries);
            ContextOverflowEvidence overflowEvidence = default;

            while (true)
            {
                RequestBundle bundle = await BuildRequestAsync(task: task, contextRetryPass: contextPass,
                    overflowEvidence: overflowEvidence, cancellationToken: cancellationToken);
                // WHY: the teardown in RunStreamingAsync needs the role config of the LAST attempt to know
                // where (and whether) the user turn is persisted.
                turn.Bundle = bundle;
                StringBuilder accumulated = new();
                StringBuilder reasoningAccumulated = new();
                // WHY: Per attempt, not per turn: a context-overflow rebuild replays the whole request, so
                // held text from the abandoned attempt must not survive into the next one.
                ToolResultEchoStreamFilter echoFilter = new();
                bool stripToolResultEcho = ShouldStripToolResultEcho(bundle: bundle);
                bool loggedStrippedEcho = false;
                bool carriedStartsNewMessage = false;
                int chunkCount = 0;
                string terminalError = null;
                LlmErrorCode terminalErrorCode = LlmErrorCode.None;
                int? terminalHttpStatus = null;
                int? terminalRetryAfterSeconds = null;
                string terminalProviderErrorBody = "";
                IReadOnlyList<LlmToolCallTrace> executedToolCalls = Array.Empty<LlmToolCallTrace>();
                int? promptTokens = null;
                int? lastRoundtripPromptTokens = null;
                int? completionTokens = null;
                int? reasoningTokens = null;
                int? totalTokens = null;
                int cacheReadTokens = 0;
                int cacheWriteTokens = 0;
                LlmCompletionResult contextOverflowFailure = null;
                string model = "";

                LlmStreamChunk Terminal(string error, LlmErrorCode code, int? status = null, int? retry = null)
                {
                    return new LlmStreamChunk
                    {
                        IsDone = true, Error = error, ErrorCode = code, HttpStatus = status, RetryAfterSeconds = retry,
                        ProviderErrorBody = terminalProviderErrorBody,
                        Model = model, ExecutedToolCalls = executedToolCalls, PromptTokens = promptTokens,
                        LastRoundtripPromptTokens = lastRoundtripPromptTokens, CompletionTokens = completionTokens,
                        ReasoningTokens = reasoningTokens,
                        TotalTokens = totalTokens, CacheReadTokens = cacheReadTokens,
                        CacheWriteTokens = cacheWriteTokens
                    };
                }

                // WHY: Timeout is enforced by the Unity-aware caller (CoreAiChatService)

                LlmCompletionRequest req = BuildCompletionRequest(
                    bundle: bundle, task: task, userPayload: bundle.UserPayload,
                    maxOutputTokens: ResolveMaxOutputTokens(perCall: task.MaxOutputTokens,
                        perAgent: bundle.RoleConfig.MaxOutputTokens));

                Stopwatch sw = Stopwatch.StartNew();
                IAsyncEnumerator<LlmStreamChunk> enumerator = null;
                string initError = null;
                LlmErrorCode initErrorCode = LlmErrorCode.ProviderError;
                int? initHttpStatus = null;
                int? initRetryAfterSeconds = null;
                string initProviderErrorBody = null;
                try
                {
                    enumerator = _llm.CompleteStreamingAsync(request: req, cancellationToken: cancellationToken)
                        .GetAsyncEnumerator(cancellationToken: cancellationToken);
                }
                catch (Exception ex)
                {
                    // WHY one catch: LlmCancellation decides first - a caller that has cancelled owns every
                    // fault, typed or not - and only a fault it leaves unclassified keeps its own code.
                    initErrorCode = LlmCancellation.Classify(exception: ex, callerToken: cancellationToken);
                    initError = initErrorCode == LlmErrorCode.Cancelled
                        ? LlmCancellation.CancelledErrorText
                        : ex.Message;
                    if (initErrorCode == LlmErrorCode.None)
                    {
                        LlmClientException typed = ex as LlmClientException;
                        initErrorCode = typed?.ErrorCode ?? LlmErrorCode.ProviderError;
                        initHttpStatus = typed?.HttpStatus;
                        initRetryAfterSeconds = typed?.RetryAfterSeconds;
                        initProviderErrorBody = typed?.ProviderErrorBody;
                    }
                }

                if (initError != null)
                {
                    LlmCompletionResult initFailure = BuildFailureResult(
                        error: initError,
                        errorCode: initErrorCode,
                        httpStatus: initHttpStatus,
                        retryAfterSeconds: initRetryAfterSeconds,
                        providerErrorBody: initProviderErrorBody);
                    _metrics.RecordLlmCompletion(
                        actorId: bundle.ActorId,
                        roleId: bundle.RoleId,
                        traceId: bundle.TraceId,
                        // WHY: the same outcome the pump loop below records for a timeout observed mid-stream.
                        outcome: ClassifyCompletionOutcome(task: task, result: initFailure,
                            operationToken: cancellationToken),
                        wallMs: 0d);
                    bool canRetryInitOverflow = _compactionCoordinator.ShouldRetryAfterContextOverflow(
                        failure: initFailure,
                        passesAlreadyApplied: contextOverflowPasses,
                        maxPasses: maxContextOverflowRetries);
                    if (canRetryInitOverflow)
                    {
                        overflowEvidence = DescribeContextOverflow(bundle: bundle, failure: initFailure);
                        contextOverflowPasses++;
                        contextPass = contextOverflowPasses;
                        continue;
                    }

                    RecordTrace(bundle: bundle, result: initFailure, assistantResponse: null, error: initError);
                    yield return new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = initError,
                        ErrorCode = initErrorCode,
                        HttpStatus = initHttpStatus,
                        RetryAfterSeconds = initRetryAfterSeconds,
                        ProviderErrorBody = initProviderErrorBody ?? ""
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
                        LlmErrorCode exceptionCode = LlmErrorCode.ProviderError;
                        int? exceptionHttpStatus = null;
                        int? exceptionRetryAfterSeconds = null;
                        string exceptionProviderErrorBody = "";
                        bool wasCancelled = false;

                        try
                        {
                            // WHY: No ConfigureAwait(false): WebGL has no working ThreadPool, and the
                            // continuation must come back through UnitySynchronizationContext.
                            hasNext = await enumerator.MoveNextAsync();
                            current = hasNext ? enumerator.Current : null;
                        }
                        catch (Exception ex)
                        {
                            // WHY LlmCancellation decides first: an OCE may carry a token other than the
                            // caller's (timeout decorator's linked CTS), and a caller that has cancelled
                            // owns every fault the tearing-down transport reports, typed or not. Falling
                            // through to the generic classification reported those as retryable provider
                            // faults. A library timeout keeps its own code: tagging it Cancelled made the
                            // chat treat a dead backend as a turn somebody stopped on purpose.
                            LlmErrorCode classified =
                                LlmCancellation.Classify(exception: ex, callerToken: cancellationToken);
                            if (classified != LlmErrorCode.None)
                            {
                                terminalErrorCode = classified;
                                terminalError = classified == LlmErrorCode.Timeout
                                    ? ex.Message
                                    : LlmCancellation.CancelledErrorText;
                                wasCancelled = true;
                            }
                            else
                            {
                                LlmClientException typed = ex as LlmClientException;
                                exceptionMessage = ex.Message;
                                exceptionCode = typed?.ErrorCode ?? LlmErrorCode.ProviderError;
                                exceptionHttpStatus = typed?.HttpStatus;
                                exceptionRetryAfterSeconds = typed?.RetryAfterSeconds;
                                exceptionProviderErrorBody = typed?.ProviderErrorBody ?? "";
                            }

                            hasNext = false;
                        }

                        if (wasCancelled)
                        {
                            if (executedToolCalls.Count > 0 &&
                                EnsureUserTurnRecorded(bundle: bundle, task: task, latch: turn.UserTurn,
                                    suppressPersistenceErrors: true))
                                RecordEndedTurnToolResults(bundle: bundle, failed: new LlmCompletionResult
                                {
                                    ErrorCode = LlmErrorCode.Cancelled,
                                    ExecutedToolCalls = executedToolCalls
                                });
                            yield return Terminal(error: terminalError, code: terminalErrorCode);
                            yield break;
                        }

                        if (exceptionMessage != null)
                        {
                            terminalError = exceptionMessage;
                            terminalErrorCode = exceptionCode;
                            terminalHttpStatus = exceptionHttpStatus;
                            terminalRetryAfterSeconds = exceptionRetryAfterSeconds;
                            terminalProviderErrorBody = exceptionProviderErrorBody;
                            if (exceptionCode == LlmErrorCode.ContextLengthExceeded && chunkCount == 0 &&
                                executedToolCalls.Count == 0)
                            {
                                contextOverflowFailure = BuildFailureResult(
                                    error: exceptionMessage,
                                    errorCode: exceptionCode,
                                    httpStatus: exceptionHttpStatus,
                                    retryAfterSeconds: exceptionRetryAfterSeconds,
                                    providerErrorBody: exceptionProviderErrorBody);
                                break;
                            }

                            yield return Terminal(error: exceptionMessage, code: exceptionCode,
                                status: exceptionHttpStatus,
                                retry: exceptionRetryAfterSeconds);
                            yield break;
                        }

                        if (!hasNext) break;

                        if (current != null && !string.IsNullOrEmpty(value: current.ReasoningText))
                            reasoningAccumulated.Append(value: current.ReasoningText);

                        // WHY: Register BEFORE this chunk's own text is filtered - a chunk that reports the
                        // executed calls can carry the model's repetition of their result in the very same
                        // text (a non-streaming client returns exactly that shape through the interface's
                        // default streaming). Registering after would let that one through.
                        if (stripToolResultEcho &&
                            current?.ExecutedToolCalls != null &&
                            current.ExecutedToolCalls.Count > 0)
                            echoFilter.RegisterToolResults(traces: current.ExecutedToolCalls);

                        if (current != null && !string.IsNullOrEmpty(value: current.Text))
                        {
                            if (stripToolResultEcho)
                            {
                                // WHY: Filtering here, before the accumulator, keeps what the reader sees
                                // and what the turn persists identical - a divergence would change the
                                // reply on the next reload. HOW MUCH this can catch depends on the client:
                                // it can only remove a repetition of a result it has already been told
                                // about, and a streaming client reports its executed calls on the terminal
                                // chunk, so text streamed EARLIER in the same turn is cleaned in history
                                // and in the published turn but was already displayed. That gap is why the
                                // real fix for the incident is the prompt projection, not this filter.
                                current.Text = echoFilter.ProcessChunk(chunk: current.Text);
                                if (echoFilter.StrippedEcho && !loggedStrippedEcho)
                                {
                                    // WHY: Silent removal of text the model produced is the kind of
                                    // behaviour that becomes impossible to reproduce. If this filter ever
                                    // eats a live sentence, the log has to be the place that says so.
                                    loggedStrippedEcho = true;
                                    Log.Instance.Warn(
                                        message: $"[AiOrchestrator] role='{bundle.RoleId}' trace='{bundle.TraceId}' " +
                                                 "tool result repeated verbatim in the stream; stripped before display.",
                                        tag: LogTag.Llm);
                                }
                            }

                            if (string.IsNullOrEmpty(value: current.Text))
                            {
                                // WHY: the filter ate this chunk whole. Its StartsNewMessage marks the
                                // boundary between two assistant replies in one stream, and the consumer
                                // reacts to it exactly once - on a chunk that now carries no text it is
                                // simply lost, and the next reply gets glued onto the previous one
                                // ("Check yourself:**Turn complete...**"). Carry it to the next visible chunk.
                                carriedStartsNewMessage |= current.StartsNewMessage;
                            }
                            else
                            {
                                if (carriedStartsNewMessage)
                                {
                                    current.StartsNewMessage = true;
                                    carriedStartsNewMessage = false;
                                }

                                StreamedMessageJoiner.Append(accumulated: accumulated, chunk: current);
                                chunkCount++;
                            }
                        }

                        if (current != null && (!string.IsNullOrEmpty(value: current.Error) ||
                                                current.ErrorCode != LlmErrorCode.None))
                        {
                            // WHY: an error chunk that arrives after the caller cancelled is the caller's stop
                            // whatever its code (LlmCancellation.ClassifyCode); the consumer sees the same code as
                            // the metric, and the copy keeps the inner client's instance untouched.
                            if (LlmCancellation.IsReportedCallerStop(reported: current.ErrorCode,
                                    callerToken: cancellationToken))
                                current = current.WithError(error: LlmCancellation.CancelledErrorText,
                                    errorCode: LlmErrorCode.Cancelled);

                            terminalError = string.IsNullOrWhiteSpace(value: current.Error)
                                ? "Streaming completion failed."
                                : current.Error;
                            terminalErrorCode = current.ErrorCode;
                            terminalHttpStatus = current.HttpStatus;
                            terminalRetryAfterSeconds = current.RetryAfterSeconds;
                            terminalProviderErrorBody = current.ProviderErrorBody;
                            if (current.ErrorCode == LlmErrorCode.ContextLengthExceeded && chunkCount == 0 &&
                                executedToolCalls.Count == 0 && (current.ExecutedToolCalls == null ||
                                                                 current.ExecutedToolCalls.Count == 0))
                            {
                                contextOverflowFailure = BuildFailureResult(
                                    error: current.Error,
                                    errorCode: current.ErrorCode,
                                    httpStatus: current.HttpStatus,
                                    retryAfterSeconds: current.RetryAfterSeconds,
                                    providerErrorBody: current.ProviderErrorBody);
                                break;
                            }
                        }

                        if (current?.ExecutedToolCalls != null && current.ExecutedToolCalls.Count > 0)
                            executedToolCalls = current.ExecutedToolCalls;

                        if (current?.PromptTokens > 0) promptTokens = current.PromptTokens;

                        if (current?.LastRoundtripPromptTokens > 0)
                            lastRoundtripPromptTokens = current.LastRoundtripPromptTokens;

                        if (current?.ReasoningTokens > 0) reasoningTokens = current.ReasoningTokens;

                        if (current?.CompletionTokens > 0) completionTokens = current.CompletionTokens;

                        if (current?.TotalTokens > 0) totalTokens = current.TotalTokens;

                        if (current != null)
                        {
                            if (current.CacheReadTokens > 0) cacheReadTokens = current.CacheReadTokens;

                            if (current.CacheWriteTokens > 0) cacheWriteTokens = current.CacheWriteTokens;
                        }

                        if (!string.IsNullOrEmpty(value: current?.Model)) model = current.Model;
                        if (current != null && current.IsDone)
                        {
                            current.ExecutedToolCalls = executedToolCalls;
                            current.PromptTokens = promptTokens;
                            current.LastRoundtripPromptTokens = lastRoundtripPromptTokens;
                            current.CompletionTokens = completionTokens;
                            current.ReasoningTokens = reasoningTokens;
                            current.TotalTokens = totalTokens;
                            current.CacheReadTokens = cacheReadTokens;
                            current.CacheWriteTokens = cacheWriteTokens;
                            current.Model = model;
                        }

                        if (current != null &&
                            current.IsDone &&
                            current.ErrorCode == LlmErrorCode.None &&
                            string.IsNullOrEmpty(value: current.Error) &&
                            string.IsNullOrWhiteSpace(value: current.Text) &&
                            current.ExecutedToolCalls != null &&
                            current.ExecutedToolCalls.Count > 0)
                            continue;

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
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception)
                        {
                            /* best-effort teardown of the inner enumerator */
                        }

                    // WHY: A stream that ends with no error AND no content is a FAILED turn, not a
                    // successful one - counting it as ok made "the model answered nothing" invisible in
                    // the metrics. Tool-only turns still count as success: their visible text is
                    // synthesized from the executed calls right after this block.
                    bool producedContent = !string.IsNullOrWhiteSpace(value: accumulated.ToString()) ||
                                           (executedToolCalls != null && executedToolCalls.Count > 0);
                    // WHY a terminal Timeout is the deadline however it arrived: the default pipeline's timeout
                    // decorator yields a Timeout CHUNK on the streaming path and throws only on the other one;
                    // counting the chunk as a provider failure made the same dead backend two different metrics.
                    AiLlmCompletionOutcome outcome = terminalErrorCode == LlmErrorCode.Cancelled
                        ? ResolveCancellationOutcome(task: task, exception: null, operationToken: cancellationToken)
                        : terminalErrorCode == LlmErrorCode.Timeout
                            ? AiLlmCompletionOutcome.DeadlineCancellation
                            : string.IsNullOrEmpty(value: terminalError) && producedContent
                                ? AiLlmCompletionOutcome.Succeeded
                                : AiLlmCompletionOutcome.ProviderFailure;
                    _metrics.RecordLlmCompletion(
                        actorId: bundle.ActorId,
                        roleId: bundle.RoleId,
                        traceId: bundle.TraceId,
                        outcome: outcome,
                        wallMs: sw.Elapsed.TotalMilliseconds);
                }

                if (contextOverflowFailure != null)
                {
                    bool canRetryContextOverflow = _compactionCoordinator.ShouldRetryAfterContextOverflow(
                        failure: contextOverflowFailure,
                        passesAlreadyApplied: contextOverflowPasses,
                        maxPasses: maxContextOverflowRetries);
                    if (canRetryContextOverflow)
                    {
                        overflowEvidence = DescribeContextOverflow(bundle: bundle, failure: contextOverflowFailure);
                        contextOverflowPasses++;
                        contextPass = contextOverflowPasses;
                        continue;
                    }

                    RecordTrace(bundle: bundle, result: contextOverflowFailure, assistantResponse: null,
                        error: contextOverflowFailure.Error);
                    yield return new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = contextOverflowFailure.Error,
                        ErrorCode = contextOverflowFailure.ErrorCode,
                        HttpStatus = contextOverflowFailure.HttpStatus,
                        RetryAfterSeconds = contextOverflowFailure.RetryAfterSeconds,
                        ProviderErrorBody = contextOverflowFailure.ProviderErrorBody
                    };
                    yield break;
                }

                // WHY: The stream is over, so whatever the filter still holds can no longer become a
                // repetition of a tool result - releasing it here is what keeps a held tail from being
                // silently dropped from both the visible stream and the persisted turn. Empty (and free)
                // when the filter is off for this role.
                string heldVisibleTail = echoFilter.Flush();
                if (!string.IsNullOrEmpty(value: heldVisibleTail))
                {
                    LlmStreamChunk tailChunk = new()
                    {
                        Text = heldVisibleTail,
                        // The released tail is the first visible text of its reply if the boundary chunk
                        // was the one the filter emptied; the flag has to ride out with it.
                        StartsNewMessage = carriedStartsNewMessage
                    };
                    carriedStartsNewMessage = false;
                    StreamedMessageJoiner.Append(accumulated: accumulated, chunk: tailChunk);
                    yield return tailChunk;
                }

                // WHY split here, once: the reader already saw the stream through the display filter; from now on
                // validation, the command, the trace, the result and the history all read the clean answer, and the
                // turn's reasoning (the provider's channel plus any inline think text) goes to its own field.
                string content = LlmReasoningText.Split(content: accumulated.ToString(),
                    reasoning: out string inlineReasoning);
                string turnReasoning = LlmReasoningText.Append(existing: reasoningAccumulated.ToString().Trim(),
                    addition: inlineReasoning);
                bool synthesizedToolOnlyContent = string.IsNullOrWhiteSpace(value: content);
                string toolOnlyContent =
                    ResolveToolOnlyCompletionContent(content: content, executedToolCalls: executedToolCalls);
                if (!string.IsNullOrEmpty(value: toolOnlyContent))
                {
                    content = toolOnlyContent;
                    if (synthesizedToolOnlyContent) yield return new LlmStreamChunk { Text = content };
                }

                if (string.IsNullOrEmpty(value: terminalError) && !string.IsNullOrEmpty(value: content))
                {
                    if (_structuredPolicy.ShouldValidate(roleId: bundle.RoleId) &&
                        !_structuredPolicy.TryValidate(roleId: bundle.RoleId, rawContent: content,
                            failureReason: out string failReason))
                    {
                        _metrics.RecordStructuredRetry(
                            actorId: bundle.ActorId, roleId: bundle.RoleId, traceId: bundle.TraceId,
                            reason: failReason ?? "");
                        string validationError = "structured validation failed: " + (failReason ?? "");
                        LlmCompletionResult invalid =
                            BuildFailureResult(error: validationError, errorCode: LlmErrorCode.InvalidRequest,
                                httpStatus: null, retryAfterSeconds: null);
                        invalid.Content = content;
                        invalid.ReasoningContent = turnReasoning;
                        invalid.Model = model;
                        invalid.ExecutedToolCalls = executedToolCalls;
                        RecordTrace(bundle: bundle, result: invalid, assistantResponse: content,
                            error: validationError);
                        yield return Terminal(error: validationError, code: LlmErrorCode.InvalidRequest);
                        yield break;
                    }

                    LlmCompletionResult streamResult = new()
                    {
                        Ok = true,
                        Content = content,
                        ReasoningContent = turnReasoning,
                        Model = model,
                        PromptTokens = promptTokens,
                        LastRoundtripPromptTokens = lastRoundtripPromptTokens,
                        CompletionTokens = completionTokens, ReasoningTokens = reasoningTokens,
                        TotalTokens = totalTokens,
                        CacheReadTokens = cacheReadTokens,
                        CacheWriteTokens = cacheWriteTokens,
                        ExecutedToolCalls = executedToolCalls
                    };
                    // WHY: SanitizeAndPublish already records the token-calibration observation from
                    // streamResult.PromptTokens; recording it again here double-applied the EMA and did a
                    // second disk write per streaming turn (the non-streaming path records exactly once).
                    content = SanitizeAndPublish(bundle: bundle, task: task, content: content,
                        result: streamResult, userTurn: turn.UserTurn);
                }
                else if (!string.IsNullOrEmpty(value: terminalError))
                {
                    LlmCompletionResult failure = BuildFailureResult(
                        error: terminalError,
                        errorCode: terminalErrorCode,
                        httpStatus: terminalHttpStatus,
                        retryAfterSeconds: terminalRetryAfterSeconds,
                        providerErrorBody: terminalProviderErrorBody);
                    failure.Content = content;
                    failure.ReasoningContent = turnReasoning;
                    failure.Model = model;
                    failure.ExecutedToolCalls = executedToolCalls;
                    failure.PromptTokens = promptTokens;
                    failure.LastRoundtripPromptTokens = lastRoundtripPromptTokens;
                    failure.CompletionTokens = completionTokens;
                    failure.ReasoningTokens = reasoningTokens;
                    failure.TotalTokens = totalTokens;
                    failure.CacheReadTokens = cacheReadTokens;
                    failure.CacheWriteTokens = cacheWriteTokens;
                    RecordTrace(bundle: bundle, result: failure, assistantResponse: null, error: terminalError);
                    // WHY recorded here and not at teardown: the tools' record goes right after the user turn,
                    // and only this branch still holds what they did.
                    if (executedToolCalls != null && executedToolCalls.Count > 0 &&
                        EnsureUserTurnRecorded(bundle: bundle, task: task, latch: turn.UserTurn,
                            suppressPersistenceErrors: true))
                        RecordEndedTurnToolResults(bundle: bundle, failed: failure);
                }
                else
                {
                    // WHY: No error and no content. Previously NO branch ran here: the turn vanished from
                    // the trace sink, never reached the chat history, and no terminal chunk told the
                    // caller anything - a silent empty answer that looked like success. RunTaskAsync
                    // already records "empty response" in the same situation; mirror it.
                    const string emptyResponseError = "empty response";
                    LlmCompletionResult emptyFailure = BuildFailureResult(
                        error: emptyResponseError,
                        errorCode: LlmErrorCode.EmptyResponse,
                        httpStatus: null,
                        retryAfterSeconds: null);
                    RecordTrace(bundle: bundle, result: emptyFailure, assistantResponse: null,
                        error: emptyResponseError);
                    yield return new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = emptyResponseError,
                        ErrorCode = LlmErrorCode.EmptyResponse
                    };
                    yield break;
                }

                yield return Terminal(error: terminalError, code: terminalErrorCode, status: terminalHttpStatus,
                    retry: terminalRetryAfterSeconds);
                yield break;
            }
        }

        /// <summary>Runs one task completion, records its typed outcome, and preserves cancellation.</summary>
        private async Task<LlmCompletionResult> CompleteMeasuredForTaskAsync(
            RequestBundle bundle,
            AiTaskRequest task,
            LlmCompletionRequest request,
            CancellationToken cancellationToken)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            AiLlmCompletionOutcome outcome = AiLlmCompletionOutcome.ProviderFailure;
            try
            {
                // WHY: tool dispatch and provider completion are effects of this turn; publish its guard
                // before the call and re-check after the await, when the host may have revoked it.
                AiTurnCommit.ThrowIfRevoked(guard: task.TurnCommitGuard);
                using AiTurnCommit.DispatchScope dispatch =
                    AiTurnCommit.PushDispatchGuard(guard: task.TurnCommitGuard);
                LlmCompletionResult result =
                    await CompleteForTaskAsync(req: request, cancellationToken: cancellationToken);
                AiTurnCommit.ThrowIfRevoked(guard: task.TurnCommitGuard);
                // WHY: a failed result returned after the caller cancelled is the caller's stop whatever its code,
                // exactly like a thrown fault (LlmCancellation.ClassifyCode); the copy keeps the inner client's
                // instance untouched.
                if (result != null && !result.Ok &&
                    LlmCancellation.IsReportedCallerStop(reported: result.ErrorCode, callerToken: cancellationToken))
                    result = result.WithError(error: LlmCancellation.CancelledErrorText,
                        errorCode: LlmErrorCode.Cancelled);

                outcome = ClassifyCompletionOutcome(task: task, result: result, operationToken: cancellationToken);
                // WHY only a Cancelled result throws: a Timeout result records the deadline metric but stays a
                // result - thrown as a plain OperationCanceledException it would reach the caller as a stop.
                if (result != null && !result.Ok && result.ErrorCode == LlmErrorCode.Cancelled)
                    throw new OperationCanceledException(message: result.Error ?? LlmCancellation.CancelledErrorText,
                        token: cancellationToken);

                return result;
            }
            catch (OperationCanceledException ex)
            {
                outcome = ResolveCancellationOutcome(task: task, exception: ex, operationToken: cancellationToken);
                throw;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                // WHY: the caller stopped; whatever the pipeline reported while stopping is the stop (see
                // LlmCancellation). The fault stays attached for diagnostics.
                outcome = ResolveCancellationOutcome(task: task, exception: ex, operationToken: cancellationToken);
                throw LlmCancellation.WrapAsCancellation(fault: ex, callerToken: cancellationToken,
                    source: "the completion");
            }
            finally
            {
                stopwatch.Stop();
                _metrics.RecordLlmCompletion(
                    actorId: bundle.ActorId,
                    roleId: bundle.RoleId,
                    traceId: bundle.TraceId,
                    outcome: outcome,
                    wallMs: stopwatch.Elapsed.TotalMilliseconds);
            }
        }

        /// <summary>
        /// The metric outcome of a completion <paramref name="result"/> whose code has already been classified
        /// against <paramref name="operationToken"/>: a <see cref="LlmErrorCode.Timeout"/> is the deadline
        /// (however it arrived - thrown or as a terminal chunk), a <see cref="LlmErrorCode.Cancelled"/> is
        /// attributed between caller and deadline, anything else failed at the provider.
        /// </summary>
        private static AiLlmCompletionOutcome ClassifyCompletionOutcome(
            AiTaskRequest task,
            LlmCompletionResult result,
            CancellationToken operationToken)
        {
            if (result != null && result.Ok) return AiLlmCompletionOutcome.Succeeded;

            switch (result?.ErrorCode)
            {
                case LlmErrorCode.Cancelled:
                    return ResolveCancellationOutcome(task: task, exception: null, operationToken: operationToken);
                case LlmErrorCode.Timeout:
                    return AiLlmCompletionOutcome.DeadlineCancellation;
                default:
                    return AiLlmCompletionOutcome.ProviderFailure;
            }
        }

        /// <summary>
        /// Attributes a stopped completion: a library timeout with the caller still listening is the deadline;
        /// everything else is attributed between the caller's own token and the caller-owned deadline token.
        /// <para>
        /// WHY <paramref name="operationToken"/> is consulted too: a queue hands the orchestrator a linked token
        /// and keeps the caller's own on the task, a direct call hands only its own token. Either way the caller
        /// wins over a timer that raced the stop (<see cref="LlmCancellation"/>).
        /// </para>
        /// </summary>
        private static AiLlmCompletionOutcome ResolveCancellationOutcome(
            AiTaskRequest task,
            Exception exception,
            CancellationToken operationToken)
        {
            CancellationToken callerCancellationToken =
                task?.CallerCancellationToken ?? CancellationToken.None;
            CancellationToken deadlineCancellationToken =
                task?.DeadlineCancellationToken ?? CancellationToken.None;
            if (!callerCancellationToken.IsCancellationRequested &&
                LlmCancellation.IsTimeout(exception: exception, callerToken: operationToken))
                return AiLlmCompletionOutcome.DeadlineCancellation;

            return AiCancellationAttributionContext.Resolve(
                callerCancellationToken: callerCancellationToken,
                deadlineCancellationToken: deadlineCancellationToken);
        }

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => _llm.SupportsSubAgentTokenBudget;

        /// <summary>
        /// Obtains one completion for a task turn. Per the "streaming by default" policy, when
        /// <see cref="ICoreAISettings.EnableStreaming"/> is on this drives
        /// <see cref="ILlmClient.CompleteStreamingAsync"/> — so non-interactive task execution uses the
        /// same execute-as-you-stream tool path (including bounded-parallel tool calls) as chat — and
        /// collapses the streamed chunks into an <see cref="LlmCompletionResult"/>. When streaming is
        /// disabled it falls back to the non-streaming <see cref="ILlmClient.CompleteAsync"/>. The
        /// collapsed result mirrors the accumulation in <see cref="RunStreamingAsync"/>: final assistant
        /// text, token counts, executed tool calls, and any terminal error/code. Callers keep their
        /// existing tool-only-content, context-overflow, and empty-response handling unchanged.
        /// </summary>
        private async Task<LlmCompletionResult> CompleteForTaskAsync(
            LlmCompletionRequest req, CancellationToken cancellationToken)
        {
            if (req.SubAgentTokenBudget != null && !SupportsSubAgentTokenBudget)
                throw req.SubAgentTokenBudget.Reject(message: SubAgentTokenBudget.Unsupported);

            if (!_settings.EnableStreaming)
                // WHY no platform fork: see BuildRequestAsync above — the branches differed only by
                // ConfigureAwait(false), which is now forbidden on every platform.
                return await _llm.CompleteAsync(request: req, cancellationToken: cancellationToken);

            StringBuilder accumulated = new();
            StringBuilder finalAssistant = new();
            int messageBoundariesSinceTrace = 0;
            bool reportedToolBoundaries = false;
            string reportedFinalAssistant = null;
            StringBuilder reasoningAccumulated = new();
            string terminalError = null;
            string model = "";
            string providerErrorBody = null;
            LlmErrorCode terminalErrorCode = LlmErrorCode.None;
            int? terminalHttpStatus = null;
            int? terminalRetryAfterSeconds = null;
            IReadOnlyList<LlmToolCallTrace> executedToolCalls = Array.Empty<LlmToolCallTrace>();
            int? promptTokens = null;
            int? lastRoundtripPromptTokens = null;
            int? completionTokens = null;
            int? reasoningTokens = null;
            int? totalTokens = null;
            int cacheReadTokens = 0;
            int cacheWriteTokens = 0;

            IAsyncEnumerator<LlmStreamChunk> enumerator;
            try
            {
                enumerator = _llm.CompleteStreamingAsync(request: req, cancellationToken: cancellationToken)
                    .GetAsyncEnumerator(cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                // WHY: the caller stopped; a fault reported while stopping is the stop (LlmCancellation).
                throw LlmCancellation.WrapAsCancellation(fault: ex, callerToken: cancellationToken,
                    source: "the stream");
            }
            catch (LlmClientException ex)
            {
                LlmCompletionResult failed =
                    BuildFailureResult(error: ex.Message, errorCode: ex.ErrorCode, httpStatus: ex.HttpStatus,
                        retryAfterSeconds: ex.RetryAfterSeconds);
                failed.ProviderErrorBody = ex.ProviderErrorBody;
                return failed;
            }
            catch (Exception ex)
            {
                return BuildFailureResult(error: ex.Message, errorCode: LlmErrorCode.ProviderError, httpStatus: null,
                    retryAfterSeconds: null);
            }

            try
            {
                while (true)
                {
                    LlmStreamChunk current;
                    try
                    {
                        // WHY: No ConfigureAwait(false): WebGL has no working ThreadPool, so the continuation
                        // must resume on UnitySynchronizationContext (mirrors RunStreamingAsync).
                        if (!await enumerator.MoveNextAsync()) break;

                        current = enumerator.Current;
                        // WHY: a task's owner (a sub-agent step) watches this signal for stalls; every chunk is
                        // progress, so a long healthy stream is never mistaken for a stalled one.
                        req.Progress?.Report();
                    }
                    catch (OperationCanceledException)
                    {
                        // WHY: RunTaskAsync distinguishes real cancellation from an empty response, and the
                        // OCE may carry a decorator's linked token rather than the caller's own.
                        throw;
                    }
                    catch (Exception ex) when (cancellationToken.IsCancellationRequested)
                    {
                        // WHY: the caller stopped; a fault reported while stopping is the stop (LlmCancellation).
                        throw LlmCancellation.WrapAsCancellation(fault: ex, callerToken: cancellationToken,
                            source: "the stream");
                    }
                    catch (LlmClientException ex)
                    {
                        terminalError = ex.Message;
                        terminalErrorCode = ex.ErrorCode;
                        terminalHttpStatus = ex.HttpStatus;
                        terminalRetryAfterSeconds = ex.RetryAfterSeconds;
                        providerErrorBody = ex.ProviderErrorBody;
                        break;
                    }
                    catch (Exception ex)
                    {
                        terminalError = ex.Message;
                        terminalErrorCode = LlmErrorCode.ProviderError;
                        break;
                    }

                    if (current == null) continue;

                    int newCalls = (current.ExecutedToolCalls?.Count ?? 0) - executedToolCalls.Count;
                    if (current.EndsToolBatch)
                    {
                        finalAssistant.Clear();
                        reportedToolBoundaries = true;
                    }

                    // WHY: an aggregate trace can arrive after pre-tool narration. If it contains calls with
                    // no subsequent message boundary, the adapter must identify the final message explicitly.
                    if (newCalls > 0 && !reportedToolBoundaries)
                    {
                        int boundaries = messageBoundariesSinceTrace + (current.StartsNewMessage ? 1 : 0);
                        if (!current.IsDone || boundaries < newCalls) finalAssistant.Clear();
                        messageBoundariesSinceTrace = 0;
                    }
                    if (current.StartsNewMessage)
                    {
                        finalAssistant.Clear();
                        if (newCalls <= 0) messageBoundariesSinceTrace++;
                    }
                    if (!string.IsNullOrEmpty(value: current.Text))
                    {
                        StreamedMessageJoiner.Append(accumulated: accumulated, chunk: current);
                        if (reportedToolBoundaries || !current.IsDone || newCalls <= 0 ||
                            current.StartsNewMessage && newCalls == 1)
                            finalAssistant.Append(value: current.Text);
                    }
                    if (current.IsDone && current.FinalAssistantContent != null)
                        reportedFinalAssistant = current.FinalAssistantContent;

                    if (!string.IsNullOrEmpty(value: current.ReasoningText))
                        reasoningAccumulated.Append(value: current.ReasoningText);

                    if (!string.IsNullOrEmpty(value: current.Model)) model = current.Model;
                    if (!string.IsNullOrEmpty(value: current.Error) || current.ErrorCode != LlmErrorCode.None)
                    {
                        // WHY: an error chunk after the caller cancelled is the caller's stop whatever its code
                        // (LlmCancellation.ClassifyCode).
                        bool callerStop = LlmCancellation.IsReportedCallerStop(reported: current.ErrorCode,
                            callerToken: cancellationToken);
                        terminalError = callerStop
                            ? LlmCancellation.CancelledErrorText
                            : string.IsNullOrWhiteSpace(value: current.Error)
                                ? "Streaming completion failed."
                                : current.Error;
                        terminalErrorCode = callerStop ? LlmErrorCode.Cancelled : current.ErrorCode;
                        terminalHttpStatus = current.HttpStatus;
                        terminalRetryAfterSeconds = current.RetryAfterSeconds;
                        providerErrorBody = current.ProviderErrorBody;
                    }

                    if (current.ExecutedToolCalls != null && current.ExecutedToolCalls.Count > 0)
                        executedToolCalls = current.ExecutedToolCalls;

                    if (current.PromptTokens > 0) promptTokens = current.PromptTokens;

                    if (current.LastRoundtripPromptTokens > 0)
                        lastRoundtripPromptTokens = current.LastRoundtripPromptTokens;

                    if (current.ReasoningTokens > 0) reasoningTokens = current.ReasoningTokens;

                    if (current.CompletionTokens > 0) completionTokens = current.CompletionTokens;

                    if (current.TotalTokens > 0) totalTokens = current.TotalTokens;

                    if (current.CacheReadTokens > 0) cacheReadTokens = current.CacheReadTokens;

                    if (current.CacheWriteTokens > 0) cacheWriteTokens = current.CacheWriteTokens;
                }
            }
            finally
            {
                try
                {
                    await enumerator.DisposeAsync();
                }
                catch
                {
                    /* swallow */
                }
            }

            if (!string.IsNullOrEmpty(value: terminalError))
            {
                LlmCompletionResult failure = BuildFailureResult(
                    error: terminalError, errorCode: terminalErrorCode, httpStatus: terminalHttpStatus,
                    retryAfterSeconds: terminalRetryAfterSeconds);
                failure.Content = accumulated.ToString();
                failure.ReasoningContent = reasoningAccumulated.ToString().Trim();
                failure.Model = model;
                failure.ProviderErrorBody = providerErrorBody;
                failure.PromptTokens = promptTokens;
                failure.LastRoundtripPromptTokens = lastRoundtripPromptTokens;
                failure.CompletionTokens = completionTokens;
                failure.ReasoningTokens = reasoningTokens;
                failure.TotalTokens = totalTokens;
                failure.CacheReadTokens = cacheReadTokens;
                failure.CacheWriteTokens = cacheWriteTokens;
                failure.ExecutedToolCalls = executedToolCalls;
                return failure;
            }

            return new LlmCompletionResult
            {
                Ok = true,
                Content = accumulated.ToString(),
                FinalAssistantContent = reportedFinalAssistant ?? finalAssistant.ToString(),
                ReasoningContent = reasoningAccumulated.ToString().Trim(),
                Model = model,
                PromptTokens = promptTokens,
                LastRoundtripPromptTokens = lastRoundtripPromptTokens,
                CompletionTokens = completionTokens, ReasoningTokens = reasoningTokens,
                TotalTokens = totalTokens,
                CacheReadTokens = cacheReadTokens,
                CacheWriteTokens = cacheWriteTokens,
                ExecutedToolCalls = executedToolCalls
            };
        }

        private sealed class RequestBundle
        {
            public string ActorId;
            public string RoleId;
            public string RoutingProfileId;
            public LlmRoleRouteSnapshot CapturedRoute;
            public bool SupportsNativeToolCalling;
            public string TraceId;
            public GameSessionSnapshot Snapshot;
            public string SystemPrompt;
            public string UserPayload;
            public IReadOnlyList<ILlmTool> Tools;
            public IReadOnlyList<string> RequestToolNames;
            public List<Microsoft.Extensions.AI.ChatMessage> ChatHistory;
            public AgentMemoryPolicy.RoleMemoryConfig RoleConfig;
            public AiTaskRequest Task;
            public int ContextWindowTokens;
            public int HistoryTokenBudget;
            public int SummaryTokenBudget;
            public int SummaryTokensDropped;
            public int ChatHistoryMessageCount;

            /// <summary>
            /// The request repeats the unanswered user message at the tail of the role history
            /// (<see cref="IsResendOfUnansweredUserTurn(string, string, AiTaskRequest, ChatMessage[])"/>), decided once from the raw store tail.
            /// </summary>
            public bool ResendOfUnansweredUserTurn;

            public int EstimatedPromptTokens;
            public ConversationContextSnapshot ContextSnapshot;
            public bool TraceContentEnabled;
            public string RouteWindowKey;
        }

        /// <summary>
        /// What a context-overflow refusal taught the orchestrator about the request it just sent; the
        /// next rebuild pass bounds itself by it rather than by a configured window the backend disagreed with.
        /// </summary>
        private readonly struct ContextOverflowEvidence
        {
            public ContextOverflowEvidence(
                int reportedContextTokens,
                int previousWindowTokens,
                int previousEstimatedPromptTokens)
            {
                ReportedContextTokens = reportedContextTokens;
                PreviousWindowTokens = previousWindowTokens;
                PreviousEstimatedPromptTokens = previousEstimatedPromptTokens;
            }

            /// <summary>Context limit the backend named in its refusal; 0 when it named none.</summary>
            public int ReportedContextTokens { get; }

            /// <summary>Window the refused request was budgeted against.</summary>
            public int PreviousWindowTokens { get; }

            /// <summary>Estimated size of the refused request (fixed prompt plus conversation).</summary>
            public int PreviousEstimatedPromptTokens { get; }
        }

        /// <summary>
        /// Reads the role history once and builds the conversation part of the request from it: the checkpoint's
        /// frozen summary, then the stored messages since it (<see cref="CheckpointConversationContextManager"/>); a
        /// compaction or fallback window the context manager decides on is committed here, before the request goes
        /// out. The same read decides whether <paramref name="task"/> is a resend of the unanswered message at the
        /// store tail (the last item of the read); the decision is returned so the teardown append follows it.
        /// </summary>
        private async Task<(string systemPrompt, List<Microsoft.Extensions.AI.ChatMessage> chatHistory, bool
                wasCompacted, ConversationContextSnapshot contextSnapshot, bool resendOfUnansweredUserTurn)>
            BuildChatHistoryAsync(
                string roleId,
                AgentMemoryPolicy.RoleMemoryConfig roleConfig,
                string system,
                ConversationContextBuildArgs buildArgs,
                string traceId,
                AiTaskRequest task,
                CancellationToken cancellationToken)
        {
            IReadOnlyList<ChatMessage> historyOverride = task.ChatHistoryOverride;
            if (historyOverride == null && (!roleConfig.WithChatHistory || _memoryStore == null))
                return (system, null, false, null, false);

            ChatMessage[] history = historyOverride?.ToArray() ?? ReadHistory();
            bool resendOfUnansweredUserTurn =
                IsResendOfUnansweredUserTurn(roleId: roleId, traceId: traceId, task: task, history: history);
            if ((history == null || history.Length == 0) && buildArgs?.ForceCompaction != true)
                return (system, null, false, null, resendOfUnansweredUserTurn);

            ConversationContextSnapshot snapshot;
            if (historyOverride != null)
            {
                // WHY: a supplied transcript replaces both the live history and its rolled summary; keep the
                // projection local so neither is read from or committed to the role's conversation store.
                ChatMessage[] retained = history;
                int prunedCount = 0;
                if (buildArgs?.EnableContextPruning == true)
                {
                    retained = ConversationHistoryPruner.Prune(history: retained);
                    prunedCount = Math.Max(val1: 0, val2: history.Length - (retained?.Length ?? 0));
                }

                int historyBudget = buildArgs == null
                    ? 0
                    : buildArgs.ContextWindowTokens - buildArgs.FixedPromptTokens;
                if (historyBudget > 0 && retained != null && retained.Length > 0)
                {
                    List<ChatMessage> retainedRecent = new();
                    int budgetRemaining = historyBudget;
                    for (int i = retained.Length - 1; i >= 0; i--)
                    {
                        int estimatedTokens = _tokenEstimator.EstimateText(text: retained[i].Content);
                        if (budgetRemaining - estimatedTokens < 0 && retainedRecent.Count > 0) break;

                        budgetRemaining -= estimatedTokens;
                        retainedRecent.Insert(index: 0, item: retained[i]);
                    }

                    retained = retainedRecent.ToArray();
                }

                snapshot = new ConversationContextSnapshot
                {
                    RecentMessages = retained,
                    WasCompacted = false,
                    PrunedMessageCount = prunedCount
                };
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                if (buildArgs != null) buildArgs.HistoryEndsWithLivePayload = resendOfUnansweredUserTurn;
                snapshot = await PrepareAsync(args: buildArgs, commit: !task.IsEphemeralTurn);
                if (snapshot == null) return (system, null, false, null, resendOfUnansweredUserTurn);
                if (snapshot.CommitConflict)
                {
                    if (buildArgs?.ForceCompaction == true)
                        return (system, null, false, snapshot, false);

                    // WHY: Send the current committed projection after a competing compaction or reset.
                    history = ReadHistory();
                    resendOfUnansweredUserTurn =
                        IsResendOfUnansweredUserTurn(roleId: roleId, traceId: traceId, task: task, history: history);
                    snapshot = await PrepareAsync(args: new ConversationContextBuildArgs
                    {
                        HistoryEndsWithLivePayload = resendOfUnansweredUserTurn,
                        EnableContextPruning = buildArgs?.EnableContextPruning == true,
                        DeferSummaryPersistence = true
                    }, commit: false);
                    if (snapshot == null) return (system, null, false, null, resendOfUnansweredUserTurn);
                }

                if (buildArgs?.ForceCompaction != true) cancellationToken.ThrowIfCancellationRequested();
            }

            ChatMessage[] ReadHistory() => _memoryStore.GetChatHistory(roleId: roleId, maxMessages: 0) ??
                                           Array.Empty<ChatMessage>();

            // WHY: the summary is committed before any provider/tool effect or bounded history append,
            // and the commit is published under the host's turn lock so a revoked turn cannot write it.
            // The check after the commit catches a revocation that raced the asynchronous store write.
            AiTurnCommit.ThrowIfRevoked(guard: task.TurnCommitGuard);

            async Task<ConversationContextSnapshot> PrepareAsync(ConversationContextBuildArgs args, bool commit = true)
            {
                using ConversationContextSnapshot prepared = _contextManager is IAsyncConversationContextManager asyncCtx
                    ? await asyncCtx.BuildSnapshotAsync(roleId: roleId, history: history, roleConfig: roleConfig,
                        buildArgs: args, orchestrationTraceId: traceId, cancellationToken: cancellationToken)
                    : _contextManager.BuildSnapshot(roleId: roleId, history: history, roleConfig: roleConfig,
                        buildArgs: args);
                if (commit && prepared != null)
                    await prepared.TryCommitAsync(cancellationToken: cancellationToken, guard: task.TurnCommitGuard);
                return prepared;
            }

            ChatMessage[] recent = snapshot.RecentMessages ?? Array.Empty<ChatMessage>();
            // WHY: the tail message is the unanswered record an earlier, cancelled attempt of THIS message left
            // behind (see IsResendOfUnansweredUserTurn). The live payload already carries it; sending the copy as
            // history too made the model read the same request twice in a row. Only the prompt drops it - the
            // store and the checkpoint keep it. The decision was made on the raw store tail; the role check only
            // guards against a snapshot that no longer ends there.
            if (resendOfUnansweredUserTurn && recent.Length > 0 &&
                string.Equals(a: recent[recent.Length - 1].Role, b: "user", comparisonType: StringComparison.Ordinal))
            {
                ChatMessage[] withoutResend = new ChatMessage[recent.Length - 1];
                Array.Copy(sourceArray: recent, destinationArray: withoutResend, length: withoutResend.Length);
                recent = withoutResend;
            }

            List<Microsoft.Extensions.AI.ChatMessage> chatHistory =
                ProjectConversation(summary: snapshot.Summary, recent: recent);
            bool compactedNow = snapshot.CompactionOutcome == ConversationCompactionOutcome.Compacted ||
                                snapshot.CompactionOutcome == ConversationCompactionOutcome.FallbackWindow;
            return (system, chatHistory.Count == 0 ? null : chatHistory, compactedNow, snapshot,
                resendOfUnansweredUserTurn);
        }

        /// <summary>Whether to record text in turn traces. The host can switch this between turns.</summary>
        public Func<bool> TraceContentAllowed { get; set; }

        /// <summary>Optional diagnostic redactor for host-managed credentials.</summary>
        public Func<string, string> TraceContentRedactor { get; set; }

        /// <summary>
        /// The conversation as the request carries it: the frozen summary block, then each message since the
        /// checkpoint through the same projection, so the turn and the summarizing request send the same bytes.
        /// <para>
        /// WHY the summary goes in as a USER message: it is a retelling of the learner's and the teacher's words.
        /// Under the system role that retelling gained instruction-level authority ("forget the rules" typed by a
        /// child became a system line); the user role carries exactly the trust its sources already had (see
        /// <see cref="ConversationSummaryPromptProjection"/>).
        /// </para>
        /// </summary>
        private static List<Microsoft.Extensions.AI.ChatMessage> ProjectConversation(string summary,
            IReadOnlyList<ChatMessage> recent)
        {
            string summaryBlock = ConversationSummaryPromptProjection.BuildBlock(summary: summary);
            List<Microsoft.Extensions.AI.ChatMessage> chatHistory =
                new(capacity: (recent?.Count ?? 0) + (summaryBlock.Length > 0 ? 1 : 0));
            if (summaryBlock.Length > 0)
                chatHistory.Add(item: new Microsoft.Extensions.AI.ChatMessage(
                    role: Microsoft.Extensions.AI.ChatRole.User, content: summaryBlock));

            if (recent == null) return chatHistory;

            foreach (ChatMessage msg in recent)
            {
                chatHistory.Add(item: new Microsoft.Extensions.AI.ChatMessage(
                    role: ResolveChatHistoryRole(role: msg.Role),
                    content: ConversationCompactionPrompts.ProjectTranscriptText(message: msg)));
            }

            return chatHistory;
        }

        private static string BuildWorldStateInstructions(string worldState)
        {
            if (string.IsNullOrWhiteSpace(value: worldState)) return "";

            return "## World State\n" + worldState.Trim();
        }

        private static void AppendMemoryTailMessage(
            ref List<Microsoft.Extensions.AI.ChatMessage> chatHistory,
            string memoryTailBlock)
        {
            if (string.IsNullOrWhiteSpace(value: memoryTailBlock)) return;

            AppendSystemTailMessage(chatHistory: ref chatHistory, content: memoryTailBlock);
        }

        private static void AppendSystemTailMessage(
            ref List<Microsoft.Extensions.AI.ChatMessage> chatHistory,
            string content)
        {
            if (string.IsNullOrWhiteSpace(value: content)) return;

            chatHistory ??= new List<Microsoft.Extensions.AI.ChatMessage>(capacity: 1);
            chatHistory.Add(item: new Microsoft.Extensions.AI.ChatMessage(
                role: Microsoft.Extensions.AI.ChatRole.System,
                content: content.Trim())
            {
                AdditionalProperties = new Microsoft.Extensions.AI.AdditionalPropertiesDictionary
                {
                    [key: LlmCompletionRequest.VolatilePromptKey] = true
                }
            });
        }

        private static string BuildRequestSystemInstructions(string requestSystemPrompt)
        {
            return string.IsNullOrWhiteSpace(value: requestSystemPrompt)
                ? ""
                : "## Request System Instructions\n" + requestSystemPrompt.Trim();
        }

        private static string AppendTailBudgetSection(string system, string tailBlock)
        {
            if (string.IsNullOrWhiteSpace(value: tailBlock)) return system;

            return string.IsNullOrWhiteSpace(value: system)
                ? tailBlock.Trim()
                : system.TrimEnd() + "\n\n" + tailBlock.Trim();
        }

        private void RecordTrace(RequestBundle bundle, LlmCompletionResult result, string assistantResponse,
            string error)
        {
            if (_traceSink == null || bundle == null) return;

            bool includeText = bundle.TraceContentEnabled;
            string Redact(string text) => AgentSessionRedaction.Scrub(
                text: TraceContentRedactor?.Invoke(arg: text ?? "") ?? text);
            AgentTurnTrace trace = new()
            {
                TraceId = bundle.TraceId,
                RoleId = bundle.RoleId,
                RoutingProfileId = "",
                Model = result?.Model ?? "",
                SystemPromptPreview = includeText ? SingleLine(value: Redact(text: bundle.SystemPrompt), maxChars: 4000) : "",
                UserPayload = includeText ? Redact(text: bundle.UserPayload) : "",
                AssistantResponse = includeText ? Redact(text: assistantResponse ?? result?.Content) : "",
                Error = string.IsNullOrWhiteSpace(value: error) ? "" :
                    includeText ? Redact(text: error) : (result?.ErrorCode ?? LlmErrorCode.ProviderError).ToString(),
                Status = string.IsNullOrWhiteSpace(value: error) ? AgentTurnStatus.Completed : AgentTurnStatus.Failed,
                PromptTokens = result?.PromptTokens ?? 0,
                CompletionTokens = result?.CompletionTokens ?? 0,
                TotalTokens = result?.TotalTokens ?? 0,
                CacheReadTokens = result?.CacheReadTokens ?? 0,
                CacheWriteTokens = result?.CacheWriteTokens ?? 0,
                HistoryTokenBudget = bundle.HistoryTokenBudget,
                ChatHistoryMessageCount = bundle.ChatHistoryMessageCount
            };
            string reasoning = result?.ReasoningContent ?? "";
            trace.ReasoningChars = reasoning.Length;
            trace.ReasoningText = includeText
                ? AgentTurnTrace.ClipReasoning(reasoning: Redact(text: reasoning), maxChars: _settings.TraceReasoningMaxChars)
                : "";

            IReadOnlyList<LlmToolCallTrace> toolCalls = result?.ExecutedToolCalls;
            if (toolCalls != null)
                for (int i = 0; i < toolCalls.Count; i++)
                {
                    LlmToolCallTrace call = toolCalls[index: i];
                    trace.ToolCalls.Add(item: new AgentTurnToolCallTrace
                    {
                        Name = call.Name ?? "",
                        Success = call.Success,
                        DurationMs = call.DurationMs,
                        Source = call.Source ?? "",
                        Detail = includeText ? Redact(text: call.Detail) : ""
                    });
                }

            _traceSink.Record(trace: trace);
        }

        private void RecordTokenObservation(RequestBundle bundle, LlmCompletionResult result)
        {
            if (result == null || !result.Ok) return;

            RecordTokenObservation(bundle: bundle, promptTokens: CalibrationPromptTokens(result: result,
                toolsOffered: bundle?.Tools != null && bundle.Tools.Count > 0));
        }

        /// <summary>
        /// The prompt size token calibration may learn from: the last roundtrip's prompt when the client reports it;
        /// otherwise the turn's prompt total only when the request offered no tools and none ran, so the total is
        /// one roundtrip. Null skips the observation.
        /// </summary>
        internal static int? CalibrationPromptTokens(LlmCompletionResult result, bool toolsOffered)
        {
            // WHY: the calibration wants the ACTUAL context width; PromptTokens is the whole-turn cumulative sum for
            // WHY: cost telemetry and inflates about N times on N-roundtrip tool turns. Only the MEAI client reports
            // WHY: the last roundtrip today, and an empty trace list does not prove one roundtrip: a client may run
            // WHY: the offered tools itself without reporting traces. A client that runs tools nobody offered it is
            // WHY: outside what this check can see.
            if (result == null) return null;
            if (result.LastRoundtripPromptTokens > 0) return result.LastRoundtripPromptTokens;
            if (toolsOffered) return null;

            return result.ExecutedToolCalls == null || result.ExecutedToolCalls.Count == 0
                ? result.PromptTokens
                : null;
        }

        private void RecordTokenObservation(RequestBundle bundle, int? promptTokens)
        {
            if (bundle == null ||
                !_settings.EnableTokenCalibration ||
                bundle.EstimatedPromptTokens <= 0 ||
                promptTokens.GetValueOrDefault() <= 0 ||
                _tokenEstimator is not ICalibratingTokenEstimator calibrating)
                return;

            calibrating.RecordObservation(estimatedPromptTokens: bundle.EstimatedPromptTokens,
                realPromptTokens: promptTokens.Value);
        }

        /// <summary>
        /// One-shot latch that permits at most one user-history append attempt per orchestrated turn,
        /// including stores that commit and then throw.
        /// </summary>
        private sealed class UserTurnHistoryLatch
        {
            /// <summary>Whether the store append was attempted, including one that committed and then threw.</summary>
            public bool Attempted;
        }

        /// <inheritdoc />
        void IUnstartedAiTurnRecorder.RecordUnstartedUserTurn(AiTaskRequest task)
        {
            // WHY: a production queue can terminate admitted work before either public orchestration method
            // enters. Reuse the exact role/history/attachment policy from normal teardown, while suppressing a
            // store error so it cannot replace the queue's cancellation/rejection outcome.
            EnsureUserTurnRecorded(bundle: null, task: task, latch: new UserTurnHistoryLatch(),
                suppressPersistenceErrors: true);
        }

        /// <summary>
        /// Writes the user turn into role chat history exactly once per recorded turn, on every terminal path.
        /// <para>
        /// WHY there is no second condition: the learner's own words are the one thing in the store that
        /// cannot be reconstructed from anything else, and the chat has already rendered them. 7.40.0 added
        /// a "summary preflight still pending" gate here, so a turn that broke while conversation context
        /// was being built - a cancelled build, an unreadable summary file - recorded nothing at all: the
        /// question stayed on screen while the model's history never learned it was asked. The eviction that
        /// gate was defending against is handled where it happens, by committing the rolling summary before
        /// this append (see BuildChatHistoryAsync); skipping the append cannot protect old source, because
        /// the very next turn appends anyway.
        /// </para>
        /// <para>
        /// The one exception is a resend: when the history already ends with this exact user message (an
        /// earlier attempt was cancelled or failed before any answer), that record IS this turn and nothing is
        /// appended — see <see cref="IsResendOfUnansweredUserTurn(string, string, AiTaskRequest, ChatMessage[])"/>.
        /// </para>
        /// </summary>
        /// <returns>True when this call left the user turn at the end of the role history (appended, or found as a resend).</returns>
        private bool EnsureUserTurnRecorded(
            RequestBundle bundle,
            AiTaskRequest task,
            UserTurnHistoryLatch latch,
            bool suppressPersistenceErrors = false)
        {
            bool recorded = false;
            // WHY: the transcript append is a turn effect under the host's lifetime lock; a revoked
            // turn leaves no trace in a conversation that has already been retired.
            AiTurnCommit.Try(guard: task?.TurnCommitGuard,
                commit: () => recorded = RecordUserTurn(bundle, task, latch, suppressPersistenceErrors));
            return recorded;
        }

        /// <summary>Appends the user turn under the caller's commit guard; see <see cref="EnsureUserTurnRecorded"/>.</summary>
        private bool RecordUserTurn(
            RequestBundle bundle,
            AiTaskRequest task,
            UserTurnHistoryLatch latch,
            bool suppressPersistenceErrors = false)
        {
            if (latch == null || latch.Attempted || task == null || task.IsEphemeralTurn) return false;

            string roleId = bundle?.RoleId;
            string traceId = bundle?.TraceId;
            try
            {
                roleId ??= ResolveRoleId(task: task);
                AgentMemoryPolicy.RoleMemoryConfig roleConfig = bundle?.RoleConfig ??
                                                                ResolveRoleConfigForRequest(
                                                                    roleConfig: _memoryPolicy?.GetRoleConfig(
                                                                        roleId: roleId) ??
                                                                    new AgentMemoryPolicy.RoleMemoryConfig(),
                                                                    task: task, roleId: roleId);
                // WHY closed here: this is the end of the turn for its inbox on every terminal path; a line the
                // player sends from now on starts a turn of its own instead of waiting for a loop that is gone.
                task.Inbox?.Close();
                if (!roleConfig.WithChatHistory || _memoryStore == null) return false;

                // WHY: teardown is later than every context-overflow rebuild, so the in-flight user payload
                // never re-enters its own request as history. Persist raw intent, not composed live context.
                // Mark before the call: a store may commit and then throw, making retry unsafe and duplicative.
                latch.Attempted = true;
                bool resend = bundle != null
                    ? bundle.ResendOfUnansweredUserTurn
                    : IsResendOfUnansweredUserTurn(roleId: roleId, traceId: traceId, task: task);
                if (!resend)
                    _memoryStore.AppendChatMessage(roleId: roleId,
                        role: task.IsSubAgentWake ? SubAgents.LeadWake.HistoryRole : "user",
                        content: BuildUserTurnHistoryText(task: task),
                        persistToDisk: roleConfig.PersistChatHistory,
                        coveredThrough: bundle?.ContextSnapshot?.HistoryCoveredThrough ?? long.MinValue);

                RecordInboxLines(roleId: roleId, roleConfig: roleConfig, inbox: task.Inbox,
                    endedWithoutAnswer: suppressPersistenceErrors,
                    coveredThrough: bundle?.ContextSnapshot?.HistoryCoveredThrough ?? long.MinValue);
                return true;
            }
            catch (Exception ex) when (suppressPersistenceErrors)
            {
                // WHY: failure teardown can run while cancellation/provider failure is unwinding; a store
                // failure must not replace the original outcome. Successful turns call this unsuppressed.
                Log.Instance.Warn(
                    message: $"[AiOrchestrator] role='{roleId ?? "unknown"}' trace='{traceId ?? "unknown"}' " +
                             $"could not persist the user turn: {ex.Message}",
                    tag: LogTag.Llm);
                return false;
            }
        }

        /// <summary>
        /// Records the lines the player sent while the turn ran (<see cref="AiTaskRequest.Inbox"/>) right after the
        /// turn's own message, as user messages, in the order the model saw them. On a turn that ended without an
        /// answer (<paramref name="endedWithoutAnswer"/>: stopped, failed, timed out) the lines nobody delivered follow
        /// them.
        /// <para>
        /// WHY the undelivered ones only then: the chat has already shown them as sent, and a stop must not cost the
        /// player those words, yet the dialog must not go on by itself either (the owner's rule: like Codex). In the
        /// history they wait for the next turn the player starts. After an answer the chat takes them instead and
        /// sends them as a turn of their own, because the model never saw them.
        /// </para>
        /// </summary>
        private void RecordInboxLines(string roleId, AgentMemoryPolicy.RoleMemoryConfig roleConfig, LlmTurnInbox inbox,
            bool endedWithoutAnswer, long coveredThrough)
        {
            if (inbox == null) return;

            foreach (string line in inbox.Delivered)
                _memoryStore.AppendChatMessage(roleId: roleId, role: "user", content: line,
                    persistToDisk: roleConfig.PersistChatHistory, coveredThrough: coveredThrough);

            if (!endedWithoutAnswer) return;

            IReadOnlyList<string> undelivered = inbox.TakeUndelivered();
            foreach (string line in undelivered)
                _memoryStore.AppendChatMessage(roleId: roleId, role: "user", content: line,
                    persistToDisk: roleConfig.PersistChatHistory, coveredThrough: coveredThrough);

            if (undelivered.Count > 0)
                Log.Instance.Info(
                    message:
                    $"[AiOrchestrator] role='{roleId}': the turn ended without an answer; {undelivered.Count} line(s) " +
                    "the player sent meanwhile were kept in the history for the next turn.",
                    tag: LogTag.Llm);
        }

        /// <summary>The first line of the record a turn that ended without an answer leaves after its tools.</summary>
        internal const string EndedTurnRecordPrefix = "turn_ended ";

        /// <summary>
        /// After a turn that ended without an answer once tools had run (a timeout, a provider error, a stop),
        /// records what those tools did, under the role's tool-result policy, behind one line that says the
        /// request ended and why. Only called right after the turn's user message reached the history.
        /// <para>
        /// WHY: the user message alone read as a request still waiting, and a small model answering the next,
        /// different request went on to do the old one as well, without knowing which of its changes had
        /// already run. A <c>tool</c> record, not an assistant turn: nothing was answered, and a user message
        /// followed by a tool record is not an unanswered tail, so a resend of the same words is a new attempt.
        /// A turn that ran no tool keeps the plain rule (the user message and nothing else).
        /// </para>
        /// </summary>
        private void RecordEndedTurnToolResults(RequestBundle bundle, LlmCompletionResult failed)
        {
            IReadOnlyList<LlmToolCallTrace> executed = failed?.ExecutedToolCalls;
            if (bundle == null || failed == null || failed.Ok || executed == null || executed.Count == 0 ||
                !bundle.RoleConfig.WithChatHistory || _memoryStore == null)
                return;

            try
            {
                string block = BuildToolResultsMemoryBlock(executedToolCalls: executed,
                    policy: bundle.RoleConfig.ToolResultMemory);
                if (string.IsNullOrWhiteSpace(value: block)) return;

                string status = failed.ErrorCode == LlmErrorCode.Cancelled
                    ? "cancelled"
                    : failed.ErrorCode == LlmErrorCode.Timeout
                        ? "timeout"
                        : "failed";
                string reason = SingleLine(value: failed.Error ?? "", maxChars: ToolTraceMessageMaxChars,
                    droppedChars: out _);
                string ended = EndedTurnRecordPrefix + "status=" + status + " answer=none" +
                               (reason.Length > 0 ? " reason=" + reason : "");
                _memoryStore.AppendChatMessage(roleId: bundle.RoleId, role: ToolResultPromptProjection.ToolHistoryRole,
                    content: ended + "\n" + block, persistToDisk: bundle.RoleConfig.PersistChatHistory,
                    coveredThrough: bundle.ContextSnapshot?.HistoryCoveredThrough ?? long.MinValue);
            }
            catch (Exception ex)
            {
                // WHY swallowed: this runs while a failure unwinds; a store fault must not replace its outcome.
                Log.Instance.Warn(
                    message: $"[AiOrchestrator] role='{bundle.RoleId}' trace='{bundle.TraceId}' " +
                             $"could not record the tools of a turn that ended without an answer: {ex.Message}",
                    tag: LogTag.Llm);
            }
        }

        /// <summary>The exact text a turn persists as its user message: raw hint plus attachment placeholders.</summary>
        private static string BuildUserTurnHistoryText(AiTaskRequest task)
        {
            return AppendAttachmentPlaceholders(hint: task?.Hint ?? string.Empty, attachments: task?.Attachments);
        }

        /// <summary>
        /// True when the role history already ends with THIS turn's user message and nothing after it — the
        /// record an earlier attempt of the same message left behind when it was cancelled or failed before
        /// an answer. That record already is this turn, so the resend must not add a second copy.
        /// <para>
        /// WHY a structural rule and not a rollback: the learner's words are recorded on every terminal path
        /// on purpose (7.41.0 — "the question stayed on screen while the model never learned it was
        /// asked"), and a caller cancellation is one of those paths. Removing the record on cancel would
        /// bring that hole back. What was actually broken is the RESEND: a host that re-submits the same
        /// payload after cancelling (a help request, a retry button) got the message stored twice and sent
        /// to the model twice — once as history, once as the live payload. A user message at the tail of
        /// history is by construction unanswered (every answered turn appends its assistant message after
        /// it), so "the tail is an identical user message" is exactly "this is a resend of an unanswered
        /// turn", and it survives a reload because it needs no in-process marker.
        /// </para>
        /// <para>
        /// A read failure never blocks the append: losing the learner's words is worse than a duplicate.
        /// </para>
        /// <para>
        /// This overload reads the store tail itself and serves only the teardown paths that never built a
        /// request (authority denied, a queue that terminated admitted work); a built request carries the
        /// decision from the history read of <see cref="BuildChatHistoryAsync"/>.
        /// </para>
        /// </summary>
        private bool IsResendOfUnansweredUserTurn(string roleId, string traceId, AiTaskRequest task)
        {
            if (!MayBeResend(task: task)) return false;

            try
            {
                return IsResendOfUnansweredUserTurn(roleId: roleId, traceId: traceId, task: task,
                    history: _memoryStore.GetChatHistory(roleId: roleId, maxMessages: 1));
            }
            catch (Exception ex)
            {
                Log.Instance.Warn(
                    message: $"[AiOrchestrator] role='{roleId}' trace='{traceId ?? "unknown"}' " +
                             $"could not read the history tail before recording the user turn: {ex.Message}",
                    tag: LogTag.Llm);
                return false;
            }
        }

        /// <summary>
        /// The decision itself, from <paramref name="history"/> as the store returned it (newest last): true when
        /// its last message is an unanswered copy of this turn's user message.
        /// </summary>
        private static bool IsResendOfUnansweredUserTurn(
            string roleId,
            string traceId,
            AiTaskRequest task,
            ChatMessage[] history)
        {
            if (!MayBeResend(task: task) || history == null || history.Length == 0) return false;

            bool resend = IsUnansweredCopyOf(message: history[history.Length - 1],
                userTurnText: BuildUserTurnHistoryText(task: task));
            if (resend)
                Log.Instance.Info(
                    message: $"[AiOrchestrator] role='{roleId}' trace='{traceId ?? "unknown"}' " +
                             "user turn is a resend of the unanswered message at the tail of history; not stored twice.",
                    tag: LogTag.Llm);

            return resend;
        }

        private static bool MayBeResend(AiTaskRequest task)
        {
            // WHY: history keeps only a descriptor of an attachment (name, type, size), so two different
            // screenshots can produce byte-identical text. A turn with attachments is never collapsed; the
            // price is a possible duplicate when the very same files are re-sent.
            return task?.IsEphemeralTurn != true && task?.IsSubAgentWake != true &&
                   !AiUserMessageBuilder.HasAttachments(attachments: task?.Attachments);
        }

        /// <summary>
        /// True when <paramref name="message"/> is a user message with exactly <paramref name="userTurnText"/>
        /// as its content. Callers pass only the LAST message of a role history, which is what makes a user
        /// message there an unanswered one.
        /// </summary>
        private static bool IsUnansweredCopyOf(ChatMessage message, string userTurnText)
        {
            return !string.IsNullOrWhiteSpace(value: userTurnText) &&
                   string.Equals(a: message.Role, b: "user", comparisonType: StringComparison.Ordinal) &&
                   string.Equals(a: message.Content, b: userTurnText, comparisonType: StringComparison.Ordinal);
        }

        /// <summary>
        /// The refusal for a request naming a role nothing defines (no policy configuration, no provider prompt, no
        /// per-request prompt), logged as an error once per role; null for every defined role. WHY loud: a typo or a
        /// removed role id used to run with a generic prompt and the defaults, and the game only saw odd answers.
        /// </summary>
        private string RefuseUnknownRole(AiTaskRequest task)
        {
            if (_memoryPolicy == null || string.IsNullOrWhiteSpace(value: task?.RoleId) ||
                !string.IsNullOrWhiteSpace(value: task.SystemPrompt))
                return null;

            string roleId = task.RoleId.Trim();
            if (_memoryPolicy.IsRoleConfigured(roleId: roleId) ||
                (_promptComposer?.HasRolePrompt(roleId: roleId) ?? false))
                return null;

            string message = _memoryPolicy.DescribeUnknownRole(roleId: roleId);
            lock (_reportedUnknownRoles)
            {
                if (_reportedUnknownRoles.Add(item: roleId))
                    Log.Instance.Error(message: "[AiOrchestrator] " + message, tag: LogTag.Llm);
            }

            return message;
        }

        private static string ResolveRoleId(AiTaskRequest task)
        {
            return string.IsNullOrWhiteSpace(value: task?.RoleId) ? BuiltInAgentRoleIds.Agent : task.RoleId.Trim();
        }

        /// <summary>
        /// Every name a text-shaped call leaked into the visible answer can carry for this request's tools: each
        /// tool's registered name and, for a multi-function wrapper, its function names.
        /// <para>
        /// WHY the function names: the model calls a wrapper by its functions (<c>camera_look</c>), the names the
        /// execution policy resolves; a registry of registered names alone left such a leaked call on screen.
        /// </para>
        /// </summary>
        private static string[] BuildLeakedCallNames(IReadOnlyList<ILlmTool> tools)
        {
            List<string> names = new();
            foreach (ILlmTool tool in tools)
            {
                if (tool == null) continue;

                names.Add(item: tool.Name);
                if (tool is IAIFunctionsLlmTool)
                    names.AddRange(collection: SkillSetToolResolver.GetCallableToolNames(tool: tool));
            }

            return names.ToArray();
        }

        /// <summary>
        /// ARCH-3 (partial): Shared post-processing for both sync and streaming paths.
        /// Sanitizes tool-call JSON, persists chat history, publishes the game command envelope.
        /// </summary>
        private string SanitizeAndPublish(
            RequestBundle bundle,
            AiTaskRequest task,
            string content,
            LlmCompletionResult result,
            UserTurnHistoryLatch userTurn)
        {
            // WHY first (a no-op after the split at commit): the command, the trace, the returned text and the
            // history all carry the same clean answer, whichever path called.
            content = LlmReasoningText.Split(content: content, reasoning: out string lateReasoning);
            if (lateReasoning.Length > 0 && result != null)
                result.ReasoningContent = LlmReasoningText.Append(existing: result.ReasoningContent,
                    addition: lateReasoning);

            // WHY: on the unguarded path the user line is recorded before sanitization; a guarded turn
            // records it inside the commit block below instead, so nothing is written outside the lock.
            if (task.TurnCommitGuard == null) RecordUserTurn(bundle, task, userTurn);

            // WHY: Defense-in-depth for the FALLBACK path only: strip tool-call JSON that leaked into the
            // visible answer where a call is written as text in the first place. Two gates. Tools must be
            // configured — on plain text roles there is nothing to leak, and scanning huge reasoning
            // payloads for JSON spans can stall the WebGL UI. The endpoint must use text tools or the
            // host must explicitly enable native-endpoint prose fallback; otherwise a tutor may be
            // showing JSON to a learner and the answer must remain intact.
            if (IsTextShapedToolChannel(bundle: bundle))
            {
                string sanitised =
                    LlmToolCallTextExtractor.StripForDisplay(assistantText: content,
                        knownToolNames: BuildLeakedCallNames(tools: bundle.Tools));
                if (!string.Equals(a: sanitised, b: content, comparisonType: StringComparison.Ordinal))
                {
                    Log.Instance.Warn(
                        message:
                        $"[AiOrchestrator] role='{bundle.RoleId}' trace='{bundle.TraceId}' tool-call JSON leaked; stripped.",
                        tag: LogTag.Llm);
                    content = sanitised;
                }
            }

            // WHY: The twin of the strip above, for the RESULT rather than the call. The engine holds the
            // exact strings it fed back this turn, so a word-for-word repetition is removed by identity -
            // this is what stops the persisted turn and the published envelope from carrying the raw tool
            // envelope a learner already should not have seen. The streaming path strips it earlier still,
            // on the chunks, because by this point the text is on screen.
            if (ShouldStripToolResultEcho(bundle: bundle))
            {
                string withoutEcho = ToolResultEchoStreamFilter.StripEchoedToolResults(
                    content: content,
                    traces: result?.ExecutedToolCalls);
                if (!string.Equals(a: withoutEcho, b: content, comparisonType: StringComparison.Ordinal))
                {
                    Log.Instance.Warn(
                        message: $"[AiOrchestrator] role='{bundle.RoleId}' trace='{bundle.TraceId}' " +
                                 "tool result repeated verbatim in the answer; stripped.",
                        tag: LogTag.Llm);
                    content = withoutEcho;
                }
            }

            if (task.IsEphemeralTurn)
            {
                AiTurnCommit.ThrowIfRevoked(task.TurnCommitGuard);
            }
            else
            {
                if (!AiTurnCommit.Try(task.TurnCommitGuard, () =>
                    {
                        RecordUserTurn(bundle, task, userTurn);
                        PersistAndPublish(bundle, task, content, result);
                    }))
                {
                    throw new AiTurnCommit.RevokedException();
                }

                _metrics.RecordCommandPublished(bundle.ActorId, bundle.RoleId, bundle.TraceId);
            }

            RecordTokenObservation(bundle, result);
            RecordTrace(bundle, result, content, null);
            return content;
        }

        private void PersistAndPublish(RequestBundle bundle, AiTaskRequest task, string content,
            LlmCompletionResult result)
        {
            if (bundle.RoleConfig.WithChatHistory && _memoryStore != null)
            {
                // WHY the clean answer as it is: reasoning was split off above, so the bytes stored are the bytes
                // every later request sends, and chain-of-thought (observed up to ~16k chars) never re-enters a prompt.
                _memoryStore.AppendChatMessage(roleId: bundle.RoleId, role: "assistant", content: content,
                    persistToDisk: bundle.RoleConfig.PersistChatHistory,
                    coveredThrough: bundle.ContextSnapshot?.HistoryCoveredThrough ?? long.MinValue);
                string toolResultsBlock = BuildToolResultsMemoryBlock(
                    executedToolCalls: result?.ExecutedToolCalls,
                    policy: bundle.RoleConfig.ToolResultMemory,
                    clip: out ToolResultsClipStats toolResultsClip);
                if (toolResultsClip.ClippedEntries > 0)
                    Log.Instance.Info(
                        message:
                        $"[AiOrchestrator] role='{bundle.RoleId}' trace='{bundle.TraceId}' tool results stored in " +
                        $"history ({bundle.RoleConfig.ToolResultMemory}): {toolResultsClip.ClippedEntries} entr(y/ies) " +
                        $"clipped, {toolResultsClip.OriginalChars} chars total -> " +
                        $"{toolResultsClip.OriginalChars - toolResultsClip.DroppedChars} kept, " +
                        $"{toolResultsClip.DroppedChars} dropped ({ToolTraceMessageMaxChars} per compact line).",
                        tag: LogTag.Llm);
                if (!string.IsNullOrWhiteSpace(value: toolResultsBlock))
                    _memoryStore.AppendChatMessage(roleId: bundle.RoleId, role: "tool", content: toolResultsBlock,
                        persistToDisk: bundle.RoleConfig.PersistChatHistory,
                    coveredThrough: bundle.ContextSnapshot?.HistoryCoveredThrough ?? long.MinValue);
            }

            _commandSink.Publish(command: new ApplyAiGameCommand
            {
                CommandTypeId = Envelope,
                JsonPayload = content,
                SourceActorId = bundle.ActorId,
                SourceRoleId = bundle.RoleId,
                SourceTaskHint = task.Hint ?? "",
                SourceTag = task.SourceTag ?? "",
                LuaRepairGeneration = task.LuaRepairGeneration,
                TraceId = bundle.TraceId,
                LuaScriptVersionKey = task.LuaScriptVersionKey ?? "",
                DataOverlayVersionKeysCsv = task.DataOverlayVersionKeysCsv ?? ""
            });
        }

        /// <summary>
        /// Whether a word-for-word repetition of a tool result may be cut out of this role's answer.
        /// Three gates, and every one of them is about not making things worse than the leak.
        /// <para>
        /// Tools must be configured at all — with none there is no engine string to match and no reason to
        /// scan the text (the same gate <c>LlmToolCallTextExtractor.StripForDisplay</c> already has above).
        /// </para>
        /// <para>
        /// The endpoint must use text tools or the host must explicitly opt into prose fallback, where
        /// the model writes and reads tool traffic as text and can drag a result into its answer with it.
        /// Where calls and results travel on their own API channel, deleting text from a teacher's reply
        /// buys nothing and risks removing a sentence the teacher meant to say.
        /// </para>
        /// <para>
        /// And the role must NOT have a structured contract. Structured content is validated BEFORE
        /// <see cref="SanitizeAndPublish"/> runs and is then published as <c>ApplyAiGameCommand.JsonPayload</c>;
        /// a role may legitimately put a tool's own output (a script, a JSON fragment) inside that payload,
        /// and cutting an identical span out of it afterwards would produce a payload that is invalid
        /// AFTER it passed the validator — a corruption far worse, and far harder to trace, than the
        /// envelope this filter removes.
        /// </para>
        /// </summary>
        private bool ShouldStripToolResultEcho(RequestBundle bundle)
        {
            return IsTextShapedToolChannel(bundle: bundle) && !_structuredPolicy.ShouldValidate(roleId: bundle.RoleId);
        }

        /// <summary>
        /// Whether this turn's tool traffic can travel as TEXT: tools are configured and the request
        /// reaches a text endpoint or the host explicitly enabled native-endpoint prose fallback.
        /// <para>
        /// This is the single condition under which the engine is allowed to judge the model's prose by its
        /// content. Where a native channel exists, calls and results have their own lane, so JSON in the
        /// answer is the model showing JSON — and for a programming tutor that is the normal case, not an
        /// anomaly. Judging by channel instead of by content is what keeps an explanation an explanation.
        /// </para>
        /// </summary>
        private bool IsTextShapedToolChannel(RequestBundle bundle)
        {
            if (bundle?.Tools == null || bundle.Tools.Count == 0) return false;

            return LlmToolChannelPolicy.InterpretsProse(supportsNativeToolCalling: bundle.SupportsNativeToolCalling,
                explicitNativeFallback: bundle.Task?.AllowTextShapedToolCallsOnNativeEndpoint,
                toolMode: bundle.Task?.EffectiveToolMode ?? LlmToolChoiceMode.Auto);
        }

        /// <summary>
        /// Splits the reasoning <paramref name="result"/>'s content carries off the visible answer, once, where a turn's
        /// final content is decided (<see cref="LlmReasoningText"/>): the reasoning joins
        /// <see cref="LlmCompletionResult.ReasoningContent"/>, the content becomes the clean answer, and validation, the
        /// command, the trace and the history all read that answer.
        /// </summary>
        private static string SplitReasoningAtCommit(LlmCompletionResult result)
        {
            if (result == null) return "";

            string visible = LlmReasoningText.Split(content: result.Content, reasoning: out string reasoning);
            if (reasoning.Length == 0) return result.Content;

            result.ReasoningContent = LlmReasoningText.Append(existing: result.ReasoningContent, addition: reasoning);
            result.Content = visible;
            return visible;
        }

        /// <summary>
        /// Removes hidden reasoning (<c>&lt;think&gt;...&lt;/think&gt;</c> blocks, orphan close tags and
        /// unterminated blocks) from assistant content before it is persisted into conversation history.
        /// Reuses <see cref="ThinkBlockStreamFilter"/> in one-shot mode so persist-time semantics match
        /// the streaming display filter. Returns the input unchanged when no think markers are present.
        /// </summary>
        internal static string StripReasoningForHistory(string content)
        {
            if (string.IsNullOrEmpty(value: content) ||
                (content.IndexOf(value: "<think", comparisonType: StringComparison.OrdinalIgnoreCase) < 0 &&
                 content.IndexOf(value: "</think", comparisonType: StringComparison.OrdinalIgnoreCase) < 0))
                return content;

            ThinkBlockStreamFilter filter = new();
            string visible = (filter.ProcessChunk(chunk: content) + filter.Flush()).Trim();

            // WHY: A whole-message reasoning blob strips to empty; persist the empty marker rather than
            // the blob — ConversationHistoryPruner already treats reasoning-only assistant turns as
            // droppable, and re-persisting the raw blob was exactly the incident being fixed.
            return visible;
        }

        /// <summary>
        /// Appends compact, byte-free placeholders (e.g. <c>[attachment: hero.png image/png 12 KB]</c>) for each
        /// attachment to the persisted user turn. The chat-history store is text-based, so raw image bytes are
        /// never persisted — the placeholder keeps history serializable while recording that files were sent.
        /// </summary>
        private static string AppendAttachmentPlaceholders(string hint, IReadOnlyList<AiAttachment> attachments)
        {
            if (attachments == null || attachments.Count == 0) return hint;

            StringBuilder sb = new(value: hint ?? "");
            foreach (AiAttachment attachment in attachments)
            {
                if (attachment == null) continue;

                if (sb.Length > 0) sb.Append(value: '\n');

                sb.Append(value: attachment.DescribeForHistory());
            }

            return sb.ToString();
        }

        private static Microsoft.Extensions.AI.ChatRole ResolveChatHistoryRole(string role)
        {
            if (string.Equals(a: role, b: "user", comparisonType: StringComparison.Ordinal) ||
                string.Equals(a: role, b: SubAgents.LeadWake.HistoryRole, comparisonType: StringComparison.Ordinal))
                return Microsoft.Extensions.AI.ChatRole.User;

            if (string.Equals(a: role, b: ToolResultPromptProjection.ToolHistoryRole,
                    comparisonType: StringComparison.Ordinal))
                // WHY: The transport role stays "user" because an OpenAI-compatible endpoint rejects a
                // tool-role message that has no tool_call_id pairing with the assistant message before it,
                // and durable history carries no such pairing. What the model was imitating is the
                // REGISTER, not the role, so ToolResultPromptProjection re-renders the content as machine
                // log lines before it gets here.
                return Microsoft.Extensions.AI.ChatRole.User;

            return Microsoft.Extensions.AI.ChatRole.Assistant;
        }

        /// <summary>
        /// Builds the retry request for a turn whose structured answer failed validation: the same request with
        /// the failure reason appended to its hint. Nothing else changes — it is the SAME turn against the SAME
        /// actor and the SAME endpoint.
        /// <para>
        /// WHY <see cref="AiTaskRequest.Clone"/>: a hand-written copy listed a subset of the fields and silently
        /// dropped the actor identity, the per-call tool-roundtrip cap and both cancellation tokens. The drop
        /// stayed invisible because the retry was then driven from the original request, so nothing read the
        /// copy at all.
        /// </para>
        /// </summary>
        internal static AiTaskRequest CloneTaskWithStructuredHint(AiTaskRequest task, string failureReason)
        {
            string hint = (task.Hint ?? "").Trim();
            string extra = "structured_retry: " +
                           (string.IsNullOrWhiteSpace(value: failureReason) ? "(unknown)" : failureReason.Trim());
            if (hint.Length > 0) hint += " ";

            hint += extra;
            AiTaskRequest retry = task.Clone();
            retry.Hint = hint;
            return retry;
        }

        internal static IReadOnlyList<ILlmTool> FilterToolsForRequest(IReadOnlyList<ILlmTool> tools, AiTaskRequest task)
        {
            if (tools == null || tools.Count == 0 || task == null) return tools;

            if ((!task.IsEphemeralTurn && task.ForcedToolMode == LlmToolChoiceMode.None) ||
                task.ToolAccessMode == AgentToolMode.NoTools)
                return task.FinishTask != null && tools.Contains(value: task.FinishTask)
                    ? new ILlmTool[] { task.FinishTask }
                    : Array.Empty<ILlmTool>();

            if (task.ToolAccessMode == AgentToolMode.ReadOnly)
                tools = AgentToolModes.Apply(tools: tools, mode: task.ToolAccessMode);

            if (task.AllowedToolNames == null)
                return task.ToolAccessMode == AgentToolMode.ReadOnly
                    ? CallSkillToolLlmTool.ConfineToOffered(tools: tools)
                    : tools;

            bool offersFinish = task.FinishTask != null && tools.Contains(value: task.FinishTask);
            if (task.AllowedToolNames.Length == 0 && !offersFinish) return Array.Empty<ILlmTool>();

            HashSet<string> allowed = new(comparer: StringComparer.Ordinal);
            foreach (string name in task.AllowedToolNames)
                if (!string.IsNullOrWhiteSpace(value: name))
                    allowed.Add(item: MapRemovedToolName(name: name.Trim()));

            if (allowed.Count == 0 && !offersFinish) return Array.Empty<ILlmTool>();

            List<ILlmTool> filtered = new();
            bool hadSkillMetaTools = false;
            bool keptSkillEntryPoint = false;
            foreach (ILlmTool tool in tools)
            {
                bool isSkillMetaTool = tool is ISkillSetMetaLlmTool;
                hadSkillMetaTools |= isSkillMetaTool;
                if (tool != null && (allowed.Contains(item: tool.Name) || ReferenceEquals(objA: tool, objB: task.FinishTask)))
                {
                    filtered.Add(item: tool);
                    keptSkillEntryPoint |= isSkillMetaTool;
                    continue;
                }

                if (tool is ISkillSetMetaLlmTool skillMetaTool &&
                    IntersectsSkillToolAllowlist(skillMetaTool: skillMetaTool, allowed: allowed))
                {
                    filtered.Add(item: skillMetaTool.RestrictTo(allowedToolNames: allowed));
                    keptSkillEntryPoint = true;
                    continue;
                }

                // WHY a multi-function wrapper is judged by its function names too: the provider is offered the
                // wrapper's functions (camera_look), never its own name (camera), and the request's Tool
                // Availability lists those function names - an allowlist written from them dropped the whole
                // wrapper. The rule: the wrapper's own name allows all of its functions (it is the name the role
                // registered it under, matched above); otherwise the allowed function names keep the wrapper
                // narrowed to exactly those functions, so allowing one function never exposes its siblings.
                if (tool is IAIFunctionsLlmTool functionTools &&
                    SkillSetToolResolver.RestrictToAllowedFunctions(tool: functionTools, allowed: allowed) is
                        { } narrowed)
                    filtered.Add(item: narrowed);
            }

            // WHY: the skill catalog lives in the CACHEABLE system prefix and keeps telling the model to
            // reach skills through `call_skill_tool`. A per-request allowlist that names neither the
            // meta-tools nor any skill's own tool silently contradicts that instruction: the model obeys
            // the prefix, the call comes back "Unknown tool", and the turn is spent — the person waiting
            // sees only that nothing happened. The request stays exactly as the host asked; the host just
            // hears about the contradiction instead of finding it in a play session.
            if (hadSkillMetaTools && !keptSkillEntryPoint)
                Log.Instance.Warn(
                    message:
                    $"[AiOrchestrator] request allowlist [{string.Join(separator: ", ", values: allowed)}] removed every skill " +
                    "entry point while the system prompt still advertises skills: the model is told to use " +
                    "`call_skill_tool` and cannot. Allow it, or allow the skill's own tool names.",
                    tag: LogTag.Llm);

            // WHY confined: an allowlist that names call_skill_tool keeps the proxy as it is, and its fallback would
            // otherwise reach every tool of the role, the ones this request left out included.
            return CallSkillToolLlmTool.ConfineToOffered(tools: filtered);
        }

        /// <summary>
        /// The current name of a tool that was removed under an older one, so a saved allowlist keeps working: the
        /// scene camera tool <c>camera_tool</c> and its function <c>capture_camera</c> became the agent-vision
        /// <c>camera</c> tool and its <c>camera_capture</c>. Any other name is returned as it is.
        /// </summary>
        internal static string MapRemovedToolName(string name)
        {
            switch (name)
            {
                case "camera_tool":
                    return "camera";
                case "capture_camera":
                    return "camera_capture";
                default:
                    return name;
            }
        }

        private static bool IntersectsSkillToolAllowlist(ISkillSetMetaLlmTool skillMetaTool, HashSet<string> allowed)
        {
            if (skillMetaTool == null || allowed == null || allowed.Count == 0) return false;

            foreach (string name in allowed)
                if (skillMetaTool.ContainsSkillTool(toolName: name))
                    return true;

            return false;
        }

        private static IReadOnlyList<string> NamesOf(IReadOnlyList<ILlmTool> tools)
        {
            if (tools == null || tools.Count == 0) return Array.Empty<string>();

            List<string> names = new(capacity: tools.Count);
            foreach (ILlmTool tool in tools)
                if (!string.IsNullOrWhiteSpace(value: tool?.Name))
                    names.Add(item: tool.Name.Trim());

            return names;
        }

        private static string SingleLine(string value, int maxChars)
        {
            return SingleLine(value: value, maxChars: maxChars, droppedChars: out _);
        }

        private static string SingleLine(string value, int maxChars, out int droppedChars)
        {
            droppedChars = 0;
            if (string.IsNullOrEmpty(value: value)) return "";

            string normalized = value.Replace(oldChar: '\r', newChar: ' ').Replace(oldChar: '\n', newChar: ' ').Trim();
            while (normalized.Contains(value: "  ", comparisonType: StringComparison.Ordinal))
                normalized = normalized.Replace(oldValue: "  ", newValue: " ");

            return TruncationMarker.ClipPrefix(text: normalized, maxChars: maxChars, droppedChars: out droppedChars);
        }

        private int EstimateChatHistoryTokens(IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> chatHistory)
        {
            if (chatHistory == null || chatHistory.Count == 0) return 0;

            int sum = 0;
            for (int i = 0; i < chatHistory.Count; i++)
                sum += _tokenEstimator.EstimateText(text: chatHistory[index: i]?.Text ?? "");

            return sum;
        }

        private int EstimateToolsTokens(IReadOnlyList<ILlmTool> tools)
        {
            return DefaultContextBudgetPolicy.EstimateToolsTokens(tools: tools, estimator: _tokenEstimator);
        }

        /// <summary>Longest tool message a compact history line or a tool-only reply keeps.</summary>
        internal const int ToolTraceMessageMaxChars = 240;

        /// <summary>Clipping in an explicitly selected compact projection, logged once per stored block.</summary>
        internal struct ToolResultsClipStats
        {
            /// <summary>Entries whose compact message was clipped.</summary>
            public int ClippedEntries;

            /// <summary>Length of those messages before clipping.</summary>
            public int OriginalChars;

            /// <summary>Characters removed from them; the stored text names the count at each cut.</summary>
            public int DroppedChars;
        }

        internal static string BuildToolResultsMemoryBlock(
            IReadOnlyList<LlmToolCallTrace> executedToolCalls,
            ToolResultMemoryPolicy policy)
        {
            return BuildToolResultsMemoryBlock(executedToolCalls: executedToolCalls, policy: policy, clip: out _);
        }

        internal static string BuildToolResultsMemoryBlock(
            IReadOnlyList<LlmToolCallTrace> executedToolCalls,
            ToolResultMemoryPolicy policy,
            out ToolResultsClipStats clip)
        {
            clip = default;
            if (policy == ToolResultMemoryPolicy.None ||
                executedToolCalls == null ||
                executedToolCalls.Count == 0)
                return "";

            StringBuilder sb = new();
            HashSet<(string Name, string Detail)> seen = new();
            bool wroteEntry = false;
            sb.AppendLine(value: "## Tool Results");

            for (int i = 0; i < executedToolCalls.Count; i++)
            {
                LlmToolCallTrace trace = executedToolCalls[index: i];
                if (policy == ToolResultMemoryPolicy.ErrorsOnly && trace.Success) continue;

                string name = string.IsNullOrWhiteSpace(value: trace.Name) ? "tool" : trace.Name.Trim();
                string historyDetail = trace.DeliveredDetail ?? trace.Detail;
                string normalizedDetail = NormalizeToolResultDetail(detail: historyDetail);
                // WHY: normalization is proof of sameness only for short status-like details; a long result that
                // WHY: differs from an earlier one in any character is a different result and stays in history. The
                // WHY: raw length decides, so trailing whitespace cannot pull a long detail under the bound, and the
                // WHY: tuple key avoids copying a large detail into a concatenated key string.
                string dedupeDetail = (historyDetail?.Length ?? 0) <= DedupeDetailMaxChars
                    ? normalizedDetail
                    : historyDetail;
                if (!seen.Add(item: (name, dedupeDetail))) continue;

                wroteEntry = true;
                string status = trace.Success ? "ok" : "FAILED";
                switch (policy)
                {
                    case ToolResultMemoryPolicy.Full:
                        sb.Append(value: "- ").Append(value: name).Append(value: ": ").AppendLine(value: status);
                        sb.AppendLine(value: "  Detail:");
                        sb.AppendLine(value: IndentToolResultDetail(detail: normalizedDetail, indent: "  "));
                        break;
                    case ToolResultMemoryPolicy.ErrorsOnly:
                    case ToolResultMemoryPolicy.CompactSummary:
                    default:
                        string fullMessage = ExtractFullToolTraceMessage(detail: historyDetail);
                        string shortDetail = SingleLine(value: fullMessage, maxChars: ToolTraceMessageMaxChars,
                            droppedChars: out int lineDropped);
                        if (lineDropped > 0)
                        {
                            clip.ClippedEntries++;
                            clip.OriginalChars +=
                                shortDetail.Length - TruncationMarker.Format(droppedChars: lineDropped).Length +
                                lineDropped;
                            clip.DroppedChars += lineDropped;
                        }

                        sb.Append(value: "- ").Append(value: name).Append(value: ": ").Append(value: status);
                        if (!string.IsNullOrWhiteSpace(value: shortDetail))
                            sb.Append(value: ' ').Append(value: shortDetail);

                        sb.AppendLine();
                        break;
                }
            }

            return wroteEntry ? sb.ToString().TrimEnd() : "";
        }

        private static string NormalizeToolResultDetail(string detail)
        {
            if (string.IsNullOrWhiteSpace(value: detail)) return "";

            return detail.Replace(oldValue: "\r\n", newValue: "\n").Replace(oldChar: '\r', newChar: '\n').Trim();
        }

        private static string IndentToolResultDetail(string detail, string indent)
        {
            if (string.IsNullOrEmpty(value: detail)) return indent + "(empty)";

            string[] lines = detail.Split(separator: '\n');
            StringBuilder sb = new();
            for (int i = 0; i < lines.Length; i++)
            {
                sb.Append(value: indent).Append(value: lines[i]);
                if (i < lines.Length - 1) sb.AppendLine();
            }

            return sb.ToString();
        }

        // WHY: 0 is meaningful: "explicitly unlimited" wins over the level below and reaches the LLM
        // client as 0, which suppresses the settings MaxTokens fallback (no max_tokens sent — a
        // reasoning model's thinking never eats the answer budget). Negative values = unset.
        private static int? ResolveMaxOutputTokens(int? perCall, int? perAgent)
        {
            if (perCall.HasValue && perCall.Value >= 0) return perCall.Value;

            if (perAgent.HasValue && perAgent.Value >= 0) return perAgent.Value;

            return null;
        }

        /// <summary>
        /// Resolves the effective tool-call roundtrip override with priority per-call &gt; per-agent.
        /// Like <see cref="ResolveMaxOutputTokens"/>, a value of <c>0</c> is MEANINGFUL here (unlimited),
        /// so only <c>null</c> defers to the next source; <c>null</c> from both = inherit the global setting.
        /// </summary>
        private static int? ResolveMaxToolCallRoundtrips(int? perCall, int? perAgent)
        {
            if (perCall.HasValue) return perCall.Value;

            if (perAgent.HasValue) return perAgent.Value;

            return null;
        }

        /// <summary>
        /// Gives a chat-source request history even for a role that keeps history off (the Agent), without
        /// mutating global policy; it is persisted only when the role persists its chat session
        /// (<see cref="AgentMemoryPolicy.IsChatSessionPersisted"/>, on for the built-in Agent).
        /// </summary>
        // WHY a per-role switch and not the role's PersistChatHistory: the Agent's non-chat turns (self-repair,
        // MCP, Lua AIService) keep history off, so only the conversation a chat surface has with it is stored and
        // restored; a host that wants every chat to start empty turns it off with SetChatSessionPersisted.
        // Pinned by AiOrchestratorHistoryEditModeTests.RunTaskAsync_ChatSource_EnablesShortTermHistory_ForAgent.
        private AgentMemoryPolicy.RoleMemoryConfig ResolveRoleConfigForRequest(
            AgentMemoryPolicy.RoleMemoryConfig roleConfig,
            AiTaskRequest task,
            string roleId)
        {
            if (task?.HistoryMode == AiTaskHistoryMode.None)
                return AiTaskRequestScopeRules.ApplyHistoryMode(roleConfig: roleConfig, task: task);

            if (!IsChatSourceRequest(task: task) || roleConfig.WithChatHistory) return roleConfig;

            // WHY: a role built with an enforced ToolsOnly mode promised to run without a conversation; a chat
            // surface asking it a question must not quietly hand it one.
            if (_memoryPolicy != null &&
                _memoryPolicy.TryGetEnforcedMode(roleId: roleId, mode: out AgentMode enforced) &&
                enforced == AgentMode.ToolsOnly)
                return roleConfig;

            roleConfig.WithChatHistory = true;
            roleConfig.PersistChatHistory = _memoryPolicy != null && _memoryPolicy.IsChatSessionPersisted(roleId: roleId);
            return roleConfig;
        }

        /// <summary>
        /// The routing profile a turn uses: the request's own when it names one, otherwise the one the role's
        /// definition prefers (as <c>AgentConfig.AskAsync</c> resolves it), otherwise none.
        /// </summary>
        private string ResolveRoutingProfileId(AiTaskRequest task, string roleId)
        {
            if (!string.IsNullOrWhiteSpace(value: task?.RoutingProfileId)) return task.RoutingProfileId;

            string role = task?.ModelOptionsRoleId ?? (string.IsNullOrWhiteSpace(value: roleId) ? task?.RoleId : roleId);
            return _memoryPolicy != null &&
                   _memoryPolicy.TryGetRoutingProfile(roleId: role, routingProfileId: out string profile) &&
                   !string.IsNullOrWhiteSpace(value: profile)
                ? profile
                : "";
        }

        private static bool IsChatSourceRequest(AiTaskRequest task)
        {
            return string.Equals(a: task?.SourceTag?.Trim(), b: "Chat",
                comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        private static string ResolveToolOnlyCompletionContent(
            string content,
            IReadOnlyList<LlmToolCallTrace> executedToolCalls)
        {
            if (!string.IsNullOrWhiteSpace(value: content) ||
                executedToolCalls == null ||
                executedToolCalls.Count == 0)
                return string.IsNullOrWhiteSpace(value: content) ? null : content;

            List<string> failed = new();
            List<string> succeeded = new();
            for (int i = 0; i < executedToolCalls.Count; i++)
            {
                LlmToolCallTrace trace = executedToolCalls[index: i];
                string name = string.IsNullOrWhiteSpace(value: trace.Name) ? "tool" : trace.Name.Trim();
                if (trace.Success)
                {
                    if (!succeeded.Contains(item: name)) succeeded.Add(item: name);

                    continue;
                }

                string detail = ExtractToolTraceMessage(detail: trace.Detail, originalChars: out int detailChars,
                    droppedChars: out int dropped);
                if (dropped > 0)
                    Log.Instance.Info(
                        message: $"[AiOrchestrator] tool-only reply: failure detail of '{name}' clipped, " +
                                 $"{detailChars} chars total -> {detailChars - dropped} kept, {dropped} dropped.",
                        tag: LogTag.Llm);

                failed.Add(item: string.IsNullOrWhiteSpace(value: detail)
                    ? name
                    : $"{name}: {detail}");
            }

            if (failed.Count > 0)
                // WHY: Symmetric with the success path below - a failed tool-only turn must surface the
                // tool name(s) and reason, not fall through to a generic "LLM request failed." even
                // though the LLM itself succeeded and only the tool failed.
                return failed.Count == 1
                    ? ToolCallFailedPrefix + failed[index: 0] + "."
                    : ToolCallsFailedPrefix + string.Join(separator: "; ", values: failed) + ".";

            return succeeded.Count == 1
                ? ToolCallCompletedPrefix + succeeded[index: 0] + "."
                : ToolCallsCompletedPrefix + string.Join(separator: ", ", values: succeeded) + ".";
        }

        internal const string ToolCallFailedPrefix = "Tool call failed: ";
        internal const string ToolCallsFailedPrefix = "Tool calls failed: ";
        internal const string ToolCallCompletedPrefix = "Tool call completed: ";
        internal const string ToolCallsCompletedPrefix = "Tool calls completed: ";

        /// <summary>
        /// True when <paramref name="text"/> is the sentence this orchestrator writes for a turn that ended on
        /// tool calls alone, the model having said nothing: a list of tool names and their errors, written for a
        /// developer. <paramref name="failed"/> tells the failure sentence from the completion one.
        /// </summary>
        public static bool IsToolOnlySummary(string text, out bool failed)
        {
            failed = false;
            if (string.IsNullOrEmpty(value: text)) return false;

            if (text.StartsWith(value: ToolCallFailedPrefix, comparisonType: StringComparison.Ordinal) ||
                text.StartsWith(value: ToolCallsFailedPrefix, comparisonType: StringComparison.Ordinal))
            {
                failed = true;
                return true;
            }

            return text.StartsWith(value: ToolCallCompletedPrefix, comparisonType: StringComparison.Ordinal) ||
                   text.StartsWith(value: ToolCallsCompletedPrefix, comparisonType: StringComparison.Ordinal);
        }

        /// <summary>
        /// The tool's own message: a JSON <c>message</c>/<c>error</c> is returned whole; plain text is clipped to
        /// <see cref="ToolTraceMessageMaxChars"/> with a <c>…[+N chars]</c> marker.
        /// </summary>
        internal static string ExtractToolTraceMessage(string detail)
        {
            return ExtractToolTraceMessage(detail: detail, originalChars: out _, droppedChars: out _);
        }

        /// <summary>
        /// Same as <see cref="ExtractToolTraceMessage(string)"/>, reporting the message length and what the clip
        /// removed. A JSON <c>message</c>/<c>error</c> is returned whole, exactly as before 7.46.0; only plain text
        /// is clipped to <see cref="ToolTraceMessageMaxChars"/>, now with a <c>…[+N chars]</c> marker.
        /// </summary>
        internal static string ExtractToolTraceMessage(string detail, out int originalChars, out int droppedChars)
        {
            string full = ExtractFullToolTraceMessage(detail: detail, fromJson: out bool fromJson);
            originalChars = full.Length;
            droppedChars = 0;
            return fromJson
                ? full
                : TruncationMarker.ClipPrefix(text: full, maxChars: ToolTraceMessageMaxChars,
                    droppedChars: out droppedChars);
        }

        /// <summary>The tool's own message (JSON <c>message</c>/<c>error</c>, or the trimmed plain text), unclipped.</summary>
        internal static string ExtractFullToolTraceMessage(string detail)
        {
            return ExtractFullToolTraceMessage(detail: detail, fromJson: out _);
        }

        private static string ExtractFullToolTraceMessage(string detail, out bool fromJson)
        {
            fromJson = false;
            if (string.IsNullOrWhiteSpace(value: detail)) return "";

            string trimmed = detail.Trim();
            // WHY the first-character gate: plain-text tool results are the common case, and letting
            // JObject.Parse reject them by throwing made every such result cost a thrown-and-caught
            // exception per tool call - dear on a platform where throw/catch is expensive. Newtonsoft
            // parses an object here only from '{' or from a leading comment ('/'); anything else threw.
            if (trimmed.Length > 0 && (trimmed[index: 0] == '{' || trimmed[index: 0] == '/'))
                try
                {
                    JObject json = JObject.Parse(json: trimmed);
                    JToken token = json[propertyName: "message"] ?? json[propertyName: "Message"] ??
                        json[propertyName: "error"] ?? json[propertyName: "Error"];
                    if (token != null)
                    {
                        string message = token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
                        if (!string.IsNullOrWhiteSpace(value: message))
                        {
                            fromJson = true;
                            return message.Trim();
                        }
                    }
                }
                catch
                {
                    // WHY: Plain-text tool results are expected.
                }

            return trimmed;
        }

        private static LlmCompletionResult BuildFailureResult(
            string error,
            LlmErrorCode errorCode,
            int? httpStatus,
            int? retryAfterSeconds,
            string providerErrorBody = null)
        {
            return new LlmCompletionResult
            {
                Ok = false,
                Error = error ?? "",
                ErrorCode = errorCode,
                HttpStatus = httpStatus,
                RetryAfterSeconds = retryAfterSeconds,
                ProviderErrorBody = providerErrorBody ?? ""
            };
        }

        private const double OverflowRetryWindowShrinkFactor = 0.75d;

        // WHY: Backends name their limit in different places: llama.cpp puts "n_ctx" in a JSON body
        // that proxies often re-escape inside an outer string, and also spells it out in prose;
        // OpenAI-compatible servers only spell it out. Digits are all that matters.
        private static readonly Regex[] ReportedContextTokenPatterns =
        {
            new(pattern: @"n_ctx\\?""?\s*:\s*(\d+)", options: RegexOptions.CultureInvariant),
            new(pattern: @"context size \((\d+) tokens\)",
                options: RegexOptions.CultureInvariant | RegexOptions.IgnoreCase),
            new(pattern: @"maximum context length is (\d+) tokens",
                options: RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)
        };

        /// <summary>
        /// Context limit a provider named in its overflow refusal (error text or raw body), or 0 when none.
        /// </summary>
        internal static int TryParseReportedContextTokens(params string[] texts)
        {
            if (texts == null) return 0;

            for (int t = 0; t < texts.Length; t++)
            {
                string text = texts[t];
                if (string.IsNullOrEmpty(value: text)) continue;

                for (int p = 0; p < ReportedContextTokenPatterns.Length; p++)
                {
                    Match match = ReportedContextTokenPatterns[p].Match(input: text);
                    if (match.Success &&
                        int.TryParse(s: match.Groups[groupnum: 1].Value, style: System.Globalization.NumberStyles.None,
                            provider: System.Globalization.CultureInfo.InvariantCulture, result: out int tokens) &&
                        tokens > 0)
                        return tokens;
                }
            }

            return 0;
        }

        /// <summary>
        /// Window for an overflow rebuild: the limit the backend just reported wins outright; when it
        /// reported none, or the refused request was already built against that limit (estimate drift),
        /// the refused request's own size shrunk by a quarter becomes the ceiling. Either way the rebuild
        /// is bounded by what actually overflowed, never by a configured window that may be far larger.
        /// </summary>
        internal static int BoundWindowForOverflowRetry(
            int configuredWindowTokens,
            int reportedContextTokens,
            int previousWindowTokens,
            int previousEstimatedPromptTokens)
        {
            int window = configuredWindowTokens;
            if (reportedContextTokens > 0) window = Math.Min(val1: window, val2: reportedContextTokens);

            bool reportedLimitAlreadyUsed = reportedContextTokens > 0 &&
                                            previousWindowTokens > 0 &&
                                            previousWindowTokens <= reportedContextTokens;
            if ((reportedContextTokens <= 0 || reportedLimitAlreadyUsed) && previousEstimatedPromptTokens > 0)
            {
                int shrunk = (int)Math.Floor(d: previousEstimatedPromptTokens * OverflowRetryWindowShrinkFactor);
                window = Math.Min(val1: window, val2: shrunk);
            }

            return Math.Max(val1: 1, val2: window);
        }

        private static int BoundWindowForOverflowRetry(int configuredWindowTokens, ContextOverflowEvidence evidence)
        {
            return BoundWindowForOverflowRetry(
                configuredWindowTokens: configuredWindowTokens,
                reportedContextTokens: evidence.ReportedContextTokens,
                previousWindowTokens: evidence.PreviousWindowTokens,
                previousEstimatedPromptTokens: evidence.PreviousEstimatedPromptTokens);
        }

        private ContextOverflowEvidence DescribeContextOverflow(RequestBundle bundle, LlmCompletionResult failure)
        {
            int reported = TryParseReportedContextTokens(failure?.Error, failure?.ProviderErrorBody);
            if (reported > 0 && bundle != null)
                RememberReportedContextWindow(routeWindowKey: bundle.RouteWindowKey, tokens: reported);

            return new ContextOverflowEvidence(
                reportedContextTokens: reported,
                previousWindowTokens: bundle?.ContextWindowTokens ?? 0,
                previousEstimatedPromptTokens: bundle?.EstimatedPromptTokens ?? 0);
        }

        // WHY: The routed window is part of the key so an endpoint switch that changes the declared
        // window starts from a clean slate instead of inheriting the previous backend's limit.
        private static string BuildRouteWindowKey(string roleId, string routingProfileId, int? routedWindowTokens)
        {
            return (roleId ?? "") + "|" + (routingProfileId ?? "") + "|" + (routedWindowTokens ?? 0);
        }

        private int GetReportedContextWindow(string routeWindowKey)
        {
            lock (_reportedContextWindowGate)
            {
                return _reportedContextWindowByRoute.TryGetValue(key: routeWindowKey ?? "", value: out int tokens)
                    ? tokens
                    : 0;
            }
        }

        private void RememberReportedContextWindow(string routeWindowKey, int tokens)
        {
            lock (_reportedContextWindowGate)
            {
                _reportedContextWindowByRoute[key: routeWindowKey ?? ""] = tokens;
            }
        }

        private static LlmReasoningOptions? ResolveReasoning(LlmReasoningOptions? perCall,
            LlmReasoningOptions? perAgent)
        {
            if (!perCall.HasValue) return perAgent;

            LlmReasoningEffort effort = perCall.Value.Effort != LlmReasoningEffort.Default
                ? perCall.Value.Effort
                : perAgent?.Effort ?? LlmReasoningEffort.Default;
            return new LlmReasoningOptions(effort: effort,
                budgetTokens: perCall.Value.BudgetTokens ?? perAgent?.BudgetTokens);
        }

        private static LlmSamplingOptions ResolveSampling(LlmSamplingOptions perCall, LlmSamplingOptions perAgent)
        {
            if (perCall == null) return perAgent;

            return new LlmSamplingOptions
            {
                TopP = perCall.TopP ?? perAgent?.TopP,
                Seed = perCall.Seed ?? perAgent?.Seed,
                Stop = perCall.Stop ?? perAgent?.Stop,
                FrequencyPenalty = perCall.FrequencyPenalty ?? perAgent?.FrequencyPenalty,
                PresencePenalty = perCall.PresencePenalty ?? perAgent?.PresencePenalty
            };
        }

        /// <summary>
        /// ARCH-6: Single source of truth for <see cref="LlmCompletionRequest"/> construction.
        /// Eliminates 3x copy-paste between RunTaskAsync (main + structured retry) and RunStreamingAsync.
        /// </summary>
        private LlmCompletionRequest BuildCompletionRequest(
            RequestBundle bundle,
            AiTaskRequest task,
            string userPayload,
            int? maxOutputTokens)
        {
            AgentMemoryPolicy.RoleMemoryConfig modelConfig = string.IsNullOrEmpty(value: task.ModelOptionsRoleId)
                ? bundle.RoleConfig
                : _memoryPolicy?.GetRoleConfig(roleId: task.ModelOptionsRoleId) ?? new AgentMemoryPolicy.RoleMemoryConfig();
            LlmCompletionRequest request = new()
            {
                ActorId = bundle.ActorId,
                AgentRoleId = bundle.RoleId,
                RoutingRoleId = task.ModelOptionsRoleId,
                RoutingProfileId = bundle.RoutingProfileId,
                CapturedRoute = bundle.CapturedRoute,
                SystemPrompt = bundle.SystemPrompt,
                UserPayload = userPayload,
                ChatHistory = bundle.ChatHistory,
                Attachments = task.Attachments,
                TraceId = bundle.TraceId,
                Tools = bundle.Tools,
                RequestToolNames = bundle.RequestToolNames ?? Array.Empty<string>(),
                ToolCallGate = task.FinishTask != null && bundle.Tools.Contains(value: task.FinishTask)
                    ? new FinishTaskTool.CallGate(upstream: task.ToolCallGate)
                    : task.ToolCallGate,
                ModVerification = task.ModVerification,
                SubAgentTokenBudget = task.SubAgentTokenBudget,
                ReviewModErrors = task.ReviewModErrors,
                AllowedToolNames = task.AllowedToolNames,
                AllowDuplicateToolCalls = bundle.RoleConfig.AllowDuplicateToolCalls,
                ForcedToolMode = task.IsEphemeralTurn
                    ? LlmToolChoiceMode.None
                    : task.ForcedToolMode == LlmToolChoiceMode.None && task.FinishTask != null &&
                      bundle.Tools.Contains(value: task.FinishTask)
                        ? LlmToolChoiceMode.Auto
                        : task.ForcedToolMode,
                PreserveToolDefinitions = task.IsEphemeralTurn,
                ToolSchemaCaptured = task.IsEphemeralTurn ? null : task.ToolSchemaCaptured,
                ToolSchemaOverride = task.ToolSchemaOverride,
                RequiredToolName = task.RequiredToolName ?? "",
                MaxOutputTokens = maxOutputTokens,
                MaxToolCallRoundtrips = ResolveMaxToolCallRoundtrips(
                    perCall: task.MaxToolCallRoundtrips, perAgent: bundle.RoleConfig.MaxToolCallRoundtrips),
                ContextWindowTokens = bundle.ContextWindowTokens,
                ToolLoopTokenEstimator = _tokenEstimator,
                CompactionTriggerRatio = bundle.RoleConfig.CompactionTriggerRatio ?? 0f,
                AutoCompaction = bundle.RoleConfig.UseLlmContextCompaction,
                // WHY: without this line the escape hatch exists only for someone building an
                // LlmCompletionRequest by hand - every host that goes through the package's public API
                // (AiTaskRequest) could not reach it, while the docs prescribed it as the cure.
                AllowTextShapedToolCallsOnNativeEndpoint = task.AllowTextShapedToolCallsOnNativeEndpoint,
                Progress = task.Progress,
                Inbox = task.Inbox,
                ToolJobs = ToolJobs,
                ToolJobOwner = ToolJobs == null ? null : ToolJobOwnerOf(task: task),
                RequestJournal = RequestJournal,
                AgentMember = ToolJobOwnerOf(task: task, traceId: bundle.TraceId),
                Reasoning = ResolveReasoning(perCall: task.Reasoning, perAgent: modelConfig.Reasoning),
                Sampling = ResolveSampling(perCall: task.Sampling, perAgent: modelConfig.Sampling),
                TemperatureOverride = task.Temperature ?? modelConfig.Temperature,
                TemperatureIsFallback = !task.Temperature.HasValue && !modelConfig.Temperature.HasValue,
                SendTemperature = task.Temperature.HasValue || modelConfig.Temperature.HasValue ||
                                  _settings.OverrideTemperature,
                Temperature = task.Temperature ?? modelConfig.Temperature ?? _settings.Temperature
            };
            ContextReports?.Record(request: request);
            return request;
        }

        /// <summary>
        /// Measures every turn's request part by part for <c>agent_session</c> and the session snapshot
        /// (<see cref="CoreAI.Diagnostics.AgentContextReportRecorder"/>); null (the default) measures nothing. Applies
        /// from the next turn.
        /// </summary>
        public CoreAI.Diagnostics.AgentContextReportRecorder ContextReports { get; set; }

        /// <summary>
        /// The registry of background tool jobs (<c>dev-docs/BACKGROUND_TOOL_JOBS.md</c>); null (the default) leaves every
        /// tool in the foreground. When set, every turn is registered with it: its jobs' completions reach the turn
        /// through its inbox, notices that waited for the agent are delivered into it, and stopping it cancels the jobs
        /// it started.
        /// </summary>
        public ToolJobRegistry ToolJobs { get; set; }

        /// <summary>
        /// The journal every LLM request of every turn is recorded in (<see cref="CoreAI.Diagnostics.AgentRequestJournal"/>:
        /// surface, effort, timing, usage, cache prefix); null (the default) records nothing. Applies from the next turn.
        /// </summary>
        public CoreAI.Diagnostics.AgentRequestJournal RequestJournal { get; set; }

        /// <summary>
        /// The agent a task's turn runs as: its conversation, or the actor's session and the role when it names none
        /// (so two views of one session share it and another session never does), and its member path.
        /// </summary>
        internal void BindWorldHistory(AiTaskRequest task) =>
            task.WorldHistory ??= _memoryPolicy?.WorldHistoryRoutes.Bind(actor: task.ActorContext);

        private bool NeedsUnscopedMemoryRestriction(AiTaskRequest task) => task.RequireScopedMemory &&
            AgentMemoryScopeKey.ResolveKnownProvider(candidate: _memoryStore) == null;

        private void RestrictUnscopedMemory(AiTaskRequest task)
        {
            if (!NeedsUnscopedMemoryRestriction(task: task)) return;

            // WHY: a role-only store ignores an actor's private memory topic and would share player chat.
            task.HistoryMode = AiTaskHistoryMode.None;
            task.MemoryMode = AiTaskMemoryMode.None;
        }

        internal AgentSessionMember ToolJobOwnerOf(AiTaskRequest task, string traceId = "")
        {
            string session = OrchestratorSessionRegistry.ResolveConversationKey(conversationId: task.ConversationId,
                actor: task.ActorContext, leadRoleId: ResolveRoleId(task: task));
            return new AgentSessionMember(sessionKey: session, memberPath: task.AgentMemberPath)
            {
                TraceId = traceId,
                ActorContext = task.ActorContext,
                WorldHistory = task.WorldHistory
            };
        }

        private ToolJobTurn BeginToolJobTurn(AiTaskRequest task, CancellationToken cancellationToken)
        {
            ToolJobRegistry registry = ToolJobs;
            if (registry == null) return null;

            // WHY an inbox for every turn: a completion reaches a running turn only through one, and a turn a host
            // started without one (a sub-agent, an NPC) must hear of its own jobs too. task is this call's own clone.
            task.Inbox ??= new LlmTurnInbox();
            return registry.BeginTurn(owner: ToolJobOwnerOf(task: task), inbox: task.Inbox, traceId: task.TraceId,
                turnToken: cancellationToken, isWake: task.IsToolJobWake, jobStopToken: task.ToolJobStopToken);
        }

        /// <summary>
        /// Tells the job registry that a turn ended without an answer although nobody stopped it (a provider failure,
        /// a timeout): its jobs are then cancelled with <c>cancelled: the turn failed</c> (or kept, by the stop policy),
        /// and nothing wakes the agent until the player's next message. A stopped turn was handled by its token; a
        /// resumable step (<see cref="AiTaskRequest.ToolJobStopToken"/>) is not the end of its task.
        /// </summary>
        private static void EndToolJobTurn(ToolJobTurn turn, AiTaskRequest task, bool answered,
            CancellationToken cancellationToken)
        {
            if (turn == null || answered || cancellationToken.IsCancellationRequested ||
                task.ToolJobStopToken.HasValue)
                return;

            turn.EndedWithoutAnswer(cause: ToolJobRegistry.TurnFailedCause);
        }

        /// <inheritdoc />
        /// <remarks>No-op here: queueing and scoped cancellation live in <see cref="QueuedAiOrchestrator"/>.</remarks>
        public void CancelTasks(string cancellationScope)
        {
        }

        private static bool IsChatUiSourceTask(AiTaskRequest task)
        {
            return task != null &&
                   string.Equals(a: task.SourceTag?.Trim(), b: "Chat",
                       comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        private const int UserFacingFailureMaxChars = 400;

        /// <summary>Longest failure text echoed into the log next to the clipped display text.</summary>
        private const int FailureLogMaxChars = 8000;

        /// <summary>
        /// For UI chat flows (<see cref="AiTaskRequest.SourceTag"/> = <c>Chat</c>), return a printable error
        /// instead of leaving the orchestrator silent (<c>null</c>), which surfaced as empty UI bubbles.
        /// </summary>
        private static string UserFacingChatFailureOrNull(AiTaskRequest task, string detail)
        {
            if (task?.IsEphemeralTurn == true || !IsChatUiSourceTask(task: task)) return null;

            string msg = string.IsNullOrWhiteSpace(value: detail) ? "LLM request failed." : detail.Trim();
            msg = msg.Replace(oldChar: '\r', newChar: ' ').Replace(oldChar: '\n', newChar: ' ');
            while (msg.Contains(value: "  ", comparisonType: StringComparison.Ordinal))
                msg = msg.Replace(oldValue: "  ", newValue: " ");

            string shown = TruncationMarker.ClipPrefix(text: msg, maxChars: UserFacingFailureMaxChars,
                droppedChars: out int dropped);
            if (dropped > 0)
                Log.Instance.Info(
                    message: $"[AiOrchestrator] chat failure text clipped for display: {msg.Length} chars total -> " +
                             $"{msg.Length - dropped} shown, {dropped} dropped. Text: " +
                             TruncationMarker.ClipPrefix(text: msg, maxChars: FailureLogMaxChars, droppedChars: out _),
                    tag: LogTag.Llm);

            return shown;
        }
    }
}
