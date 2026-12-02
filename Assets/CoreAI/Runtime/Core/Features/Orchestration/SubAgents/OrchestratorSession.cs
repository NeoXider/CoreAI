using System;
using System.Collections.Generic;
using System.Threading;
using System.Text;
using CoreAI.Logging;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>What happened to a player instruction handed to <see cref="OrchestratorSession.Submit"/>.</summary>
    public enum InstructionDisposition
    {
        /// <summary>No plan was running: a new plan started; run the lead turn for it now.</summary>
        Started = 0,

        /// <summary>A plan is running: the instruction waits in the queue and does not touch the running work.</summary>
        Queued = 1,

        /// <summary>The instruction was refused (blank, or the queue is full).</summary>
        Refused = 2
    }

    /// <summary>The answer to <see cref="OrchestratorSession.Submit"/>.</summary>
    public sealed class InstructionSubmission
    {
        internal InstructionSubmission(
            InstructionDisposition disposition,
            OrchestrationPlan plan,
            QueuedInstructionSnapshot queued,
            string refusal)
        {
            Disposition = disposition;
            Plan = plan;
            Queued = queued;
            Refusal = refusal ?? "";
        }

        /// <summary>What happened.</summary>
        public InstructionDisposition Disposition { get; }

        /// <summary>The plan that started; <c>null</c> unless <see cref="InstructionDisposition.Started"/>.</summary>
        public OrchestrationPlan Plan { get; }

        /// <summary>The queued entry; <c>null</c> unless <see cref="InstructionDisposition.Queued"/>.</summary>
        public QueuedInstructionSnapshot Queued { get; }

        /// <summary>Why it was refused; empty otherwise.</summary>
        public string Refusal { get; }
    }

    /// <summary>
    /// Orchestrator mode for one conversation: in Plan style at most one running plan, the queue of player
    /// instructions that arrived meanwhile, and the delegate tool bound to this session; in Team style the
    /// conversation's background sub-agents (<see cref="Team"/>) and the four tools that control them. It is the
    /// <see cref="IOrchestrationStatusSource"/> the HUD and the chat read.
    /// <para>
    /// Team style: build each chat turn's request with <see cref="CreateTeamLeadRequest"/>; the
    /// <see cref="OrchestratorChatDriver"/> also opens the player message's budget window, folds waiting notices
    /// in and asks for wake turns. Stop is <see cref="Stop"/> as in Plan style.
    /// </para>
    /// <para>
    /// The host's loop is: <see cref="Submit"/> a player instruction; on
    /// <see cref="InstructionDisposition.Started"/> run the lead turn built by <see cref="CreateLeadRequest"/>
    /// (the lead tools and instructions added to the host's own request) with its token linked to the plan's
    /// <see cref="OrchestrationScope.Token"/>; when the lead
    /// turn returns call <see cref="CompletePlan"/> (which also stops any run the lead left behind); then
    /// <see cref="TryStartNext"/> for a queued instruction. Stop is <see cref="Stop"/>.
    /// </para>
    /// </summary>
    public sealed class OrchestratorSession : IOrchestrationStatusSource, IDisposable
    {
        private readonly object _lock = new();
        private readonly ILog _log;
        private readonly ILeadInstructionsProvider _leadInstructions;
        private readonly SubAgentRunMarker _marker = new();
        private OrchestrationPlan _activePlan;
        private OrchestrationPlan _lastPlan;
        private const int MaximumInterruptedReceipts = 4;
        private const int MaximumInterruptedIds = 8;
        private readonly List<SubAgentWorldChangeReceipt> _interruptedReceipts = new();
        private long _revision;
        private bool _disposed;

        /// <summary>Creates a session.</summary>
        /// <param name="conversationId">The conversation this session serves.</param>
        /// <param name="options">Mode options; budgets are copied when each plan begins.</param>
        /// <param name="registry">Sub-agents the lead may delegate to.</param>
        /// <param name="subAgentRunner">
        /// Runs one sub-agent turn. Compose it with the orchestrator BELOW the admission queue (the
        /// <see cref="AiOrchestrator"/> itself): the lead's turn already holds a queue slot and is idle while it
        /// waits for the tool result, and a queued sub-agent would need a second slot the lead may never free.
        /// </param>
        /// <param name="asyncMarshaler">Host delay for deadlines; a Unity host passes its frame-driven marshaler.</param>
        /// <param name="log">Log for observer failures; null logs nothing.</param>
        /// <param name="leadInstructions">Lead instructions; null uses <see cref="DefaultLeadInstructionsProvider"/>.</param>
        /// <param name="clock">Time of sub-agent steps; null as for <see cref="SubAgentTeam"/>.</param>
        public OrchestratorSession(
            string conversationId,
            OrchestratorModeOptions options,
            ISubAgentRegistry registry,
            IAiTaskResultService subAgentRunner,
            ILlmAsyncMarshaler asyncMarshaler = null,
            ILog log = null,
            ILeadInstructionsProvider leadInstructions = null,
            IOrchestrationClock clock = null)
            : this(conversationId: conversationId, options: options, registry: registry, subAgentRunner: subAgentRunner,
                worldHistory: null, asyncMarshaler: asyncMarshaler, log: log, leadInstructions: leadInstructions, clock: clock)
        {
        }

        /// <summary>Creates an orchestrator with an optional world history provider.</summary>
        public OrchestratorSession(
            ISubAgentWorldHistory worldHistory,
            string conversationId,
            OrchestratorModeOptions options,
            ISubAgentRegistry registry,
            IAiTaskResultService subAgentRunner,
            ILlmAsyncMarshaler asyncMarshaler = null,
            ILog log = null,
            ILeadInstructionsProvider leadInstructions = null,
            IOrchestrationClock clock = null,
            SubAgentWorldHistoryRoutes worldHistoryRoutes = null)
        {
            ConversationId = conversationId?.Trim() ?? "";
            Options = options ?? throw new ArgumentNullException(paramName: nameof(options));
            Registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
            _log = log ?? NullLog.Instance;
            _leadInstructions = leadInstructions ?? new DefaultLeadInstructionsProvider();
            Queue = new PlayerInstructionQueue(capacity: options.MaxQueuedInstructions);
            Queue.Changed += NotifyChanged;
            Delegator = new SubAgentDelegator(session: this, registry: registry, runner: subAgentRunner,
                asyncMarshaler: asyncMarshaler, marker: _marker, clock: clock);
            DelegateTool =
                new DelegateTaskTool(delegator: Delegator, registry: registry, name: options.DelegateToolName);
            DeclareTool = new DeclareTasksTool(session: this, registry: registry, name: options.DeclareToolName);
            LeadTools = new ILlmTool[] { DelegateTool, DeclareTool };
            Team = new SubAgentTeam(id: ConversationId, options: options, registry: registry, runner: subAgentRunner,
                asyncMarshaler: asyncMarshaler, log: _log, marker: _marker, clock: clock, worldHistory: worldHistory,
                worldHistoryRoutes: worldHistoryRoutes);
            Team.Changed += NotifyChanged;
            TeamTools = new ILlmTool[]
            {
                new AgentStartTool(team: Team, registry: registry, name: options.StartToolName),
                new AgentSendTool(team: Team, name: options.SendToolName),
                new AgentReadTool(team: Team, name: options.ReadToolName),
                new AgentStopTool(team: Team, name: options.StopToolName)
            };
            Options.ParallelLimitChanged += OnParallelLimitChanged;
        }

        /// <summary>The conversation's background sub-agents (Team style).</summary>
        public SubAgentTeam Team { get; }

        internal ISubAgentWorldHistory WorldHistory
        {
            get => Team.WorldHistory;
            set => Team.WorldHistory = value;
        }

        internal SubAgentWorldHistoryRoutes.Binding AdmitWorldHistory(CoreAI.Authority.ActorContext? actor) =>
            Team.AdmitWorldHistory(actor: actor);

        /// <summary>
        /// The tools a Team-style chat turn gets as request tools: start, send, read and stop. Offer them on the
        /// chat agent's request only; they are never registered on a role, so a sub-agent request never carries them.
        /// </summary>
        public IReadOnlyList<ILlmTool> TeamTools { get; }

        /// <summary>The conversation this session serves.</summary>
        public string ConversationId { get; }

        /// <summary>Mode options.</summary>
        public OrchestratorModeOptions Options { get; }

        /// <summary>Player instructions waiting behind the running plan.</summary>
        public PlayerInstructionQueue Queue { get; }

        /// <summary>Runs delegations for this session's plans.</summary>
        public SubAgentDelegator Delegator { get; }

        /// <summary>
        /// The <c>delegate_task</c> tool bound to this session. Offer it on the lead turn's request only; it is
        /// never registered on a role, so a sub-agent request never carries it.
        /// </summary>
        public DelegateTaskTool DelegateTool { get; }

        /// <summary>The <c>declare_tasks</c> tool bound to this session; lead request only, like <see cref="DelegateTool"/>.</summary>
        public DeclareTasksTool DeclareTool { get; }

        /// <summary>The tools a lead turn of this session gets as request tools: delegate and declare.</summary>
        public IReadOnlyList<ILlmTool> LeadTools { get; }

        /// <summary>Sub-agents the lead may delegate to.</summary>
        public ISubAgentRegistry Registry { get; }

        /// <summary>The running plan, or <c>null</c>.</summary>
        public OrchestrationPlan ActivePlan
        {
            get
            {
                lock (_lock)
                {
                    return _activePlan;
                }
            }
        }

        /// <summary>The most recent finished plan, or <c>null</c>.</summary>
        public OrchestrationPlan LastPlan
        {
            get
            {
                lock (_lock)
                {
                    return _lastPlan;
                }
            }
        }

        /// <inheritdoc />
        public event Action<OrchestrationStatus> Changed;

        internal long Revision => Interlocked.Read(location: ref _revision);

        /// <inheritdoc />
        public OrchestrationStatus Current
        {
            get
            {
                OrchestrationPlan plan;
                long revision;
                lock (_lock)
                {
                    plan = _activePlan ?? _lastPlan;
                }

                revision = Revision;

                return new OrchestrationStatus(conversationId: ConversationId, revision: revision,
                    plan: plan?.Snapshot(), queue: Queue.Snapshot(),
                    team: Team.Snapshot());
            }
        }

        /// <summary>
        /// Hands a player instruction to the session: it starts a plan when none is running, and otherwise
        /// waits in <see cref="Queue"/> without touching the running plan.
        /// </summary>
        /// <param name="text">The player's instruction.</param>
        /// <param name="parent">The lead turn that would start now (its trace, scope and actor).</param>
        public InstructionSubmission Submit(string text, SubAgentParentContext parent)
        {
            if (string.IsNullOrWhiteSpace(value: text))
                return new InstructionSubmission(disposition: InstructionDisposition.Refused, plan: null, queued: null,
                    refusal: PlayerInstructionQueue.EmptyInstructionRefusal);

            if (TryBeginPlanCore(goal: text, parent: parent, planId: null, plan: out OrchestrationPlan plan))
                return new InstructionSubmission(disposition: InstructionDisposition.Started, plan: plan, queued: null,
                    refusal: "");

            InstructionQueueResult queued = Queue.Enqueue(text: text);
            return queued.Accepted
                ? new InstructionSubmission(disposition: InstructionDisposition.Queued, plan: null,
                    queued: queued.Entry, refusal: "")
                : new InstructionSubmission(disposition: InstructionDisposition.Refused, plan: null, queued: null,
                    refusal: queued.Refusal);
        }

        /// <summary>
        /// The lead turn's request for <paramref name="plan"/>: a copy of the host's own request (its role, hint,
        /// actor, history and routing stay as they are) with <see cref="LeadTools"/> added to its request tools
        /// and the lead instructions appended to its request system instructions; a host allowlist gets the lead
        /// tools subject to the host request's allowlist. A request without a trace id
        /// takes the plan's lead trace, so status, deadlines and sub-agent traces agree, and the request's progress
        /// is the plan's <see cref="OrchestrationPlan.Progress"/>. Cancellation is the host's: pass a token linked to
        /// <see cref="OrchestrationScope.Token"/> when running it (<see cref="OrchestratorChatDriver"/> does).
        /// </summary>
        public AiTaskRequest CreateLeadRequest(AiTaskRequest hostRequest, OrchestrationPlan plan)
        {
            if (hostRequest == null) throw new ArgumentNullException(paramName: nameof(hostRequest));

            if (plan == null) throw new ArgumentNullException(paramName: nameof(plan));

            AiTaskRequest request = hostRequest.Clone();
            SubAgentWorldHistoryRoutes.Binding history = plan.Parent.WorldHistory;
            request.WorldHistory = history;
            plan.Parent.ModVerification ??= new LeadModVerification();
            request.ModVerification = plan.Parent.ModVerification;
            request.ReviewModErrors = Options.VerifyLeadModLogs;
            List<ILlmTool> tools = new();
            if (hostRequest.RequestTools != null)
                foreach (ILlmTool tool in hostRequest.RequestTools)
                    if (tool != null && !IsLeadToolName(name: tool.Name))
                        tools.Add(item: tool);

            tools.AddRange(collection: LeadTools);
            request.RequestTools = tools;
            if (Registry.Definitions.Count > 0)
            {
                request.ShareWorkerToolPrefix = true;
                request.Inbox?.ConfigureLead(delegateTool: DelegateTool.Name,
                    remindAfter: Options.QueuedPlayerReminderRequests);
            }

            string instructions = _leadInstructions.BuildInstructions(context: new LeadInstructionsContext(
                subAgents: Registry.Definitions,
                delegateToolName: DelegateTool.Name,
                declareToolName: DeclareTool.Name,
                maxSubAgentCallsPerPlan: plan.Budget.MaxSubAgentCalls,
                maxParallelSubAgents: plan.Budget.MaxParallelSubAgents, hasWorldHistory: history.Provider != null))?.Trim() ?? "";
            string existing = hostRequest.RequestSystemInstructions?.Trim() ?? "";
            request.RequestSystemInstructions = existing.Length == 0
                ? instructions
                : instructions.Length == 0
                    ? existing
                    : existing + "\n\n" + instructions;

            string receipts = ReadInterruptedReceipts(binding: history);
            if (receipts.Length != 0)
                request.RequestSystemInstructions += "\n\n" + receipts;

            if (string.IsNullOrWhiteSpace(value: request.TraceId) && plan.Parent.LeadTraceId.Length > 0)
                request.TraceId = plan.Parent.LeadTraceId;

            // WHY: the lead streams nothing while a delegation runs; the plan's progress (every task start, step
            // and finish) keeps its idle deadline from cutting it off, while a stalled plan still times out.
            request.Progress = plan.Progress;

            return request;
        }

        /// <summary>
        /// A Team-style chat turn's request: a copy of the host's own request (role, hint, actor, history, routing and
        /// progress stay as they are) with <see cref="TeamTools"/> added subject to the host's allowlist
        /// and the Team-style instructions, followed by <paramref name="news"/> (see
        /// <see cref="SubAgentTeam.FormatNews"/>), appended to its request system instructions. With no sub-agent
        /// registered nothing is added, so the turn costs exactly what it cost without the mode.
        /// </summary>
        public AiTaskRequest CreateTeamLeadRequest(AiTaskRequest hostRequest, string news = "")
        {
            if (hostRequest == null) throw new ArgumentNullException(paramName: nameof(hostRequest));

            AiTaskRequest request = hostRequest.Clone();
            request.ModVerification = Team.ModVerification;
            request.ReviewModErrors = Options.VerifyLeadModLogs;
            if (Registry.Definitions.Count == 0) return request;

            request.WorldHistory ??= AdmitWorldHistory(actor: request.ActorContext);
            List<ILlmTool> tools = new();
            if (hostRequest.RequestTools != null)
                foreach (ILlmTool tool in hostRequest.RequestTools)
                    if (tool != null && !IsLeadToolName(name: tool.Name))
                        tools.Add(item: tool);

            tools.AddRange(collection: TeamTools);
            request.RequestTools = tools;
            request.ShareWorkerToolPrefix = true;
            request.Inbox?.ConfigureLead(delegateTool: TeamTools[index: 0].Name,
                remindAfter: Options.QueuedPlayerReminderRequests);

            OrchestrationBudget budget = Options.CreateBudget();
            string instructions = _leadInstructions.BuildInstructions(context: new LeadInstructionsContext(
                subAgents: Registry.Definitions,
                delegateToolName: DelegateTool.Name,
                declareToolName: DeclareTool.Name,
                maxSubAgentCallsPerPlan: budget.MaxSubAgentCalls,
                maxParallelSubAgents: budget.MaxParallelSubAgents,
                style: OrchestrationStyle.Team,
                startToolName: TeamTools[index: 0].Name,
                sendToolName: TeamTools[index: 1].Name,
                readToolName: TeamTools[index: 2].Name,
                stopToolName: TeamTools[index: 3].Name,
                hasWorldHistory: request.WorldHistory.Provider != null))?.Trim() ?? "";
            // WHY a count in the lead's tail: it is the one place the lead learns how many of the session's sub-agents
            // are at work, so it does not spend a start on the cap's refusal.
            string position = $"Sub-agents working now: {Team.CountWorking()} of {Math.Max(val1: 1, val2: Options.MaxTeamMembers)}.";
            request.RequestSystemInstructions = JoinBlocks(hostRequest.RequestSystemInstructions,
                instructions.Length == 0 ? "" : instructions + "\n" + position, news);
            return request;
        }

        internal void RememberInterruptedReceipt(SubAgentWorldChangeReceipt receipt)
        {
            if (receipt == null || receipt.Count == 0 && !receipt.Unavailable && receipt.Omitted == 0) return;

            lock (_lock)
            {
                if (_disposed) return;
                if (_interruptedReceipts.Count == MaximumInterruptedReceipts)
                    _interruptedReceipts.RemoveAt(index: 0);
                _interruptedReceipts.Add(item: receipt);
            }
        }

        private string ReadInterruptedReceipts(SubAgentWorldHistoryRoutes.Binding binding)
        {
            if (binding?.Provider == null) return binding?.WorldHistoryNotice ?? "";
            SubAgentWorldChangeReceipt[] receipts;
            lock (_lock)
            {
                if (_interruptedReceipts.Count == 0) return "";
                receipts = _interruptedReceipts.ToArray();
            }

            StringBuilder text = new();
            foreach (SubAgentWorldChangeReceipt receipt in receipts)
            {
                bool retired = receipt.World.Retired;
                if (!retired && !binding.Lifetime.Matches(other: receipt.World)) continue;

                lock (_lock)
                    if (!_interruptedReceipts.Remove(item: receipt)) continue;
                if (retired) continue;

                SubAgentWorldChangeReceipt.Payload payload = receipt.ReadPayload();
                if (text.Length == 0)
                    text.Append(value: "Interrupted copy receipts. Read retained IDs with world_history before delegating again.");
                text.Append(value: '\n').Append(value: payload?.Label ??
                    (receipt.Evicted ? "Receipt left shared storage" : "Interrupted copy")).Append(value: ":");
                int count = Math.Min(val1: MaximumInterruptedIds, val2: payload?.Rows.Length ?? 0);
                for (int index = 0; index < count; index++)
                {
                    SubAgentWorldChange change = payload.Rows[index];
                    text.Append(value: FormattableString.Invariant($" #{change.Id}"));
                    if (change.Expired) text.Append(value: " (expired)");
                    else if (change.Status == "running")
                        text.Append(value: change.ObservedWrites == false ? " (running, no writes observed yet)" : " (running)");
                }
                long omitted = receipt.OmittedFor(payload: payload) + (payload?.Rows.Length ?? 0) - count;
                if (omitted > 0)
                    text.Append(value: FormattableString.Invariant($" {omitted} more not shown."));
                if (receipt.Unavailable) text.Append(value: " Receipt tracking was limited.");
            }
            return binding.Retired ? binding.WorldHistoryNotice : text.ToString();
        }

        /// <summary>Starts a plan for <paramref name="goal"/>; throws when one is already running.</summary>
        public OrchestrationPlan BeginPlan(string goal, SubAgentParentContext parent, string planId = null)
        {
            if (!TryBeginPlanCore(goal: goal, parent: parent, planId: planId, plan: out OrchestrationPlan plan))
                throw new InvalidOperationException(
                    message: $"Conversation '{ConversationId}' already runs a plan; queue the instruction instead.");

            return plan;
        }

        /// <summary>
        /// When no plan is running and an instruction is queued, takes the front one and starts its plan.
        /// </summary>
        public bool TryStartNext(
            SubAgentParentContext parent,
            out OrchestrationPlan plan,
            out QueuedInstructionSnapshot instruction)
        {
            plan = null;
            instruction = null;
            if (ActivePlan != null || !Queue.TryDequeue(next: out instruction)) return false;

            if (TryBeginPlanCore(goal: instruction.Text, parent: parent, planId: null, plan: out plan)) return true;

            // WHY: a plan started between the check and the dequeue; the instruction goes back to the front
            // rather than being lost.
            InstructionQueueResult requeued = Queue.Enqueue(text: instruction.Text);
            if (requeued.Accepted) Queue.Promote(id: requeued.Entry.Id);

            instruction = null;
            return false;
        }

        /// <summary>
        /// Ends the running plan with <paramref name="outcome"/> once the lead turn has returned, and stops every
        /// run the lead left behind. Returns false when no plan was running.
        /// </summary>
        public bool CompletePlan(OrchestrationPlanState outcome)
        {
            OrchestrationPlan plan = DetachActivePlan();
            if (plan == null) return false;

            OrchestrationPlanState terminal = outcome == OrchestrationPlanState.Running
                ? OrchestrationPlanState.Completed
                : outcome;
            plan.TryFinish(state: terminal);
            plan.Scope.Cancel(reason: terminal == OrchestrationPlanState.Failed
                ? OrchestrationStopReason.LeadFailed
                : terminal == OrchestrationPlanState.Cancelled
                    ? OrchestrationStopReason.PlayerStop
                    : OrchestrationStopReason.PlanCompleted);
            NotifyChanged();
            return true;
        }

        /// <summary>
        /// Stop: cancels the lead (when linked) and every sub-agent run of the running plan through its one
        /// scope, and by default also drops the queued instructions. Returns whether anything was stopped.
        /// </summary>
        public bool Stop(bool clearQueue = true)
        {
            bool stopped = StopCore(reason: OrchestrationStopReason.PlayerStop, clearQueue: clearQueue);
            return Team.StopAll() || stopped;
        }

        /// <summary>Stops everything and detaches the queue observer.</summary>
        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;

                _disposed = true;
            }

            Options.ParallelLimitChanged -= OnParallelLimitChanged;
            StopCore(reason: OrchestrationStopReason.SessionDisposed, clearQueue: true);
            Team.Dispose();
            Queue.Changed -= NotifyChanged;
            Team.Changed -= NotifyChanged;
        }

        private void OnParallelLimitChanged() => ActivePlan?.Gate.CapacityChanged();

        private bool StopCore(OrchestrationStopReason reason, bool clearQueue)
        {
            OrchestrationPlan plan = DetachActivePlan();
            bool stopped = false;
            if (plan != null)
            {
                plan.TryFinish(state: OrchestrationPlanState.Cancelled);
                plan.Scope.Cancel(reason: reason);
                stopped = true;
            }

            if (clearQueue && Queue.CancelAll().Count > 0) stopped = true;

            if (plan != null) NotifyChanged();

            return stopped;
        }

        private bool TryBeginPlanCore(string goal, SubAgentParentContext parent, string planId,
            out OrchestrationPlan plan)
        {
            if (parent == null) throw new ArgumentNullException(paramName: nameof(parent));

            parent.WorldHistory ??= AdmitWorldHistory(actor: parent.ActorContext);
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(objectName: nameof(OrchestratorSession));

                if (_activePlan != null)
                {
                    plan = null;
                    return false;
                }

                plan = new OrchestrationPlan(id: planId, conversationId: ConversationId, goal: goal, parent: parent,
                    options: Options,
                    onChanged: NotifyChanged, previousContinuations: _lastPlan?.KeepContinuations());
                _activePlan = plan;
            }

            NotifyChanged();
            return true;
        }

        private bool IsLeadToolName(string name)
        {
            if (string.Equals(a: name, b: DelegateTool.Name, comparisonType: StringComparison.Ordinal) ||
                string.Equals(a: name, b: DeclareTool.Name, comparisonType: StringComparison.Ordinal))
                return true;

            foreach (ILlmTool tool in TeamTools)
                if (string.Equals(a: name, b: tool.Name, comparisonType: StringComparison.Ordinal))
                    return true;

            return false;
        }

        private static string JoinBlocks(params string[] blocks)
        {
            List<string> parts = new(capacity: blocks.Length);
            foreach (string block in blocks)
            {
                string trimmed = block?.Trim() ?? "";
                if (trimmed.Length > 0) parts.Add(item: trimmed);
            }

            return string.Join(separator: "\n\n", values: parts);
        }

        private OrchestrationPlan DetachActivePlan()
        {
            lock (_lock)
            {
                OrchestrationPlan plan = _activePlan;
                if (plan != null)
                {
                    _lastPlan = plan;
                    _activePlan = null;
                }

                return plan;
            }
        }

        private void NotifyChanged()
        {
            Interlocked.Increment(location: ref _revision);
            Action<OrchestrationStatus> handlers = Changed;
            if (handlers == null) return;

            OrchestrationStatus status = Current;
            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((Action<OrchestrationStatus>)handler)(obj: status);
                }
                catch (Exception ex)
                {
                    // WHY: an observer runs inside a delegation's bookkeeping (slot release, task state); letting
                    // a HUD exception escape there would leak the slot and wedge every later delegation.
                    _log.Warn(message: $"[OrchestratorSession] status observer failed: {ex.Message}", tag: LogTag.Llm);
                }
        }
    }
}
