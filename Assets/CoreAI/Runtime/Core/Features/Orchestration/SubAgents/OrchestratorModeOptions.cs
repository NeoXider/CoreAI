namespace CoreAI.Ai.SubAgents
{
    /// <summary>How orchestrator mode treats a chat turn.</summary>
    public enum OrchestrationStyle
    {
        /// <summary>
        /// The chat agent keeps answering every message itself and decides on its own when a job is big enough to
        /// hand to background sub-agents (<c>agent_start</c>, <c>agent_send</c>, <c>agent_read</c>,
        /// <c>agent_stop</c>). Sub-agents outlive the turn that started them; the player keeps talking meanwhile.
        /// </summary>
        Team = 0,

        /// <summary>
        /// Every chat message becomes the lead turn of a plan (<c>declare_tasks</c>, <c>delegate_task</c>): the lead
        /// waits for each delegation, and a message sent meanwhile waits in the queue until the plan ends.
        /// </summary>
        Plan = 1
    }

    /// <summary>
    /// Host options for orchestrator mode, registered as an instance in the container (the same shape as
    /// <see cref="AiOrchestrationQueueOptions"/>) rather than read from static settings. A plan (or, in
    /// <see cref="OrchestrationStyle.Team"/>, a player message) copies the budget fields when it begins, so a change
    /// made meanwhile applies from the next one on.
    /// </summary>
    public sealed class OrchestratorModeOptions
    {
        /// <summary>
        /// Whether a chat may run in orchestrator mode at all. Off by default: with it off nothing offers the
        /// sub-agent tools and a single-agent turn is exactly what it was.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>How a chat turn is treated; <see cref="OrchestrationStyle.Team"/> by default.</summary>
        public OrchestrationStyle Style { get; set; } = OrchestrationStyle.Team;

        /// <summary>Name the delegate tool is offered under.</summary>
        public string DelegateToolName { get; set; } = DelegateTaskTool.DefaultName;

        /// <summary>Name the plan tool (declare the tasks up front) is offered under.</summary>
        public string DeclareToolName { get; set; } = DeclareTasksTool.DefaultName;

        /// <summary>
        /// A runaway guard: most sub-agent runs one plan may start, 64 by default; <c>0</c> is no cap. A further
        /// delegation is refused with a typed reason that names the count. In <see cref="OrchestrationStyle.Team"/> it
        /// is the runs one player message may lead to (starts, continuations and extra turns for messages, including
        /// those started from wake turns). WHY 64: one message must be able to reach every one of the
        /// <see cref="MaxTeamMembers"/> sub-agents with room for their continuations; the guard only stops a loop.
        /// Read when each player message opens its budget.
        /// </summary>
        public int MaxSubAgentCallsPerPlan { get; set; } = 64;

        /// <summary>
        /// Shared token cap of one plan (in <see cref="OrchestrationStyle.Team"/>, of one player message).
        /// Each provider attempt reserves its prompt estimate and finite output ceiling before dispatch.
        /// Usage settles the reservation; missing usage keeps the charge. <c>0</c> means no token cap.
        /// </summary>
        public int MaxTokensPerPlan { get; set; }

        /// <summary>
        /// Lead model requests after which an unacted queued line is repeated once. Set to zero to disable reminders.
        /// Changes apply on the next chat turn.
        /// </summary>
        public int QueuedPlayerReminderRequests { get; set; } = 3;

        /// <summary>Checks live errors for mods edited by the lead or its workers before the next lead reply.</summary>
        public bool VerifyLeadModLogs { get; set; } = true;

        /// <summary>
        /// An optional cap on sub-agents of one plan (or one conversation's team) that send requests at the same time;
        /// <c>0</c>, the default, is no cap: every working sub-agent may have a request in flight, and
        /// <see cref="MaxTeamMembers"/> is the limit. WHY no default cap: a cloud endpoint answers many requests at
        /// once, and a cap of one made sub-agents take turns. A host whose endpoint answers one request at a time (a
        /// one-slot local server) sets <c>1</c>, or the queue's <c>AiOrchestrationQueueOptions.MaxConcurrent</c>. Read
        /// at every admission, so a change applies to the next sub-agent step. In Plan style the delegations of one
        /// batch are started by the tool policy, so a value above <c>ICoreAISettings.MaxParallelToolCalls</c> has no
        /// effect there.
        /// </summary>
        public int MaxParallelSubAgents
        {
            get => System.Threading.Volatile.Read(location: ref _maxParallelSubAgents);
            set
            {
                if (System.Threading.Interlocked.Exchange(location1: ref _maxParallelSubAgents, value: value) != value)
                    ParallelLimitChanged?.Invoke();
            }
        }

        private int _maxParallelSubAgents;
        internal event System.Action ParallelLimitChanged;

        /// <summary>
        /// Largest <c>context</c> text the lead may hand a sub-agent; longer text is clipped with a marker, and
        /// <c>0</c> or less keeps it whole (the default).
        /// </summary>
        public int MaxContextChars { get; set; }

        /// <summary>Player instructions that may wait behind a running plan; one more is refused (Plan style).</summary>
        public int MaxQueuedInstructions { get; set; } = 8;

        /// <summary>
        /// The one cap over the whole tree of a session (Team style): sub-agents working or queued at once, at every
        /// depth, the chat agent's and theirs; 16 by default. A finished sub-agent is kept for <c>agent_send</c> and is
        /// dropped to make room, so the cap counts the ones still at work. Mod-owned agents (<c>AIService:CreateAgent</c>,
        /// NPC agents) are counted elsewhere (<c>CoreAiLuaAiOptions.MaxAgentsPerMod</c>, <c>NpcDirectorOptions.MaxAgents</c>)
        /// and never take a place here. Read at every start.
        /// </summary>
        public int MaxTeamMembers { get; set; } = 16;

        /// <summary>Messages that may wait for one working sub-agent; one more is refused (Team style).</summary>
        public int MaxInboxMessages { get; set; } = 4;

        /// <summary>Most characters of a sub-agent's own output one <c>agent_read</c> returns (Team style).</summary>
        public int MaxReadChars { get; set; } = 1200;

        /// <summary>
        /// Most characters of a sub-agent's earlier conversation sent with a continuation; the first task and the
        /// newest turns are kept (Team style).
        /// </summary>
        public int MaxContinuationChars { get; set; } = 6000;

        /// <summary>
        /// Optional lead wake limit per player message (Team style). A negative value allows every report that
        /// advances work. Zero disables automatic wakes. With a positive limit, later reports wait for the next
        /// player message.
        /// </summary>
        public int MaxWakeTurnsPerInstruction { get; set; } = -1;

        /// <summary>
        /// Stall timeout of one sub-agent step, in seconds: the step is cut when its request shows no progress (no
        /// streamed chunk, no tool call starting or ending, no retry countdown) for this long. It is an idle window,
        /// re-armed by every progress report, so a step that keeps streaming or calling tools is never cut by it. A
        /// cut step is a recoverable interruption: the task continues in a new step (see
        /// <see cref="MaxSubAgentAutoContinues"/>). <c>0</c> or less turns it off. Read when each step starts. Keep it
        /// above the longest retry backoff and the longest silent prompt processing of the slowest endpoint.
        /// </summary>
        public float SubAgentStallTimeoutSeconds { get; set; } = 180f;

        /// <summary>
        /// Time budget of one sub-agent step, in seconds: <c>0</c> (the default) uses the sub-agent's
        /// <see cref="SubAgentDefinition.Deadline"/>, a positive value overrides it for every sub-agent, a negative
        /// value turns the step budget off. Reaching it does not fail anything: the step ends at its next safe point
        /// (right after the tool call that finishes next) and the task continues in a new step with what it has done,
        /// so a long task is split into resumable steps. Read when each step starts (Team style).
        /// </summary>
        public float SubAgentStepTimeBudgetSeconds { get; set; }

        /// <summary>
        /// Steps in a row that one sub-agent turn may continue by itself after a recoverable interruption (a stalled
        /// request, a step budget reached, a transient provider failure that outlived its retries, or a reply
        /// without a DONE outcome) when the
        /// interrupted step made no progress (no tool call finished in it). A step that made progress resets the
        /// count, so a healthy task is never ended by how many steps it took; only steps without progress are counted.
        /// When they are spent the task pauses (<see cref="SubAgentMemberState.Paused"/>) with its work kept and the
        /// lead is told why; <c>agent_send</c> continues it. <c>0</c> turns automatic continuation off (the task pauses
        /// at its first interruption). Team style reads it each step. In Plan style a positive value allows one
        /// clarification of an unmarked reply, while a NOT DONE reply returns the remaining work to the lead.
        /// </summary>
        public int MaxSubAgentAutoContinues { get; set; } = 5;

        /// <summary>Total automatic continuations after incomplete answers per open Team task. Zero disables them.</summary>
        public int MaxNotDoneContinuations { get; set; } = 6;

        /// <summary>
        /// An optional time budget of one sub-agent turn across all its steps, in seconds; reaching it pauses the task
        /// at its next step boundary instead of failing it. <c>0</c>, the default, is none. WHY off by default: a clock
        /// would pause a healthy long task; only a lack of progress, Stop or a budget the host sets ends one. Read at
        /// every step boundary (Team style).
        /// </summary>
        public float SubAgentTaskTimeBudgetSeconds { get; set; }

        /// <summary>
        /// An optional cap on tool-call roundtrips in one sub-agent step (Team style); <c>0</c>, the default, is none.
        /// It replaces <see cref="SubAgentDefinition.MaxToolCallRoundtrips"/>, which bounds Plan-style requests.
        /// Reaching the cap ends the step with a summary. If the answer is incomplete, the task follows the
        /// continuation budget. Read when each step starts.
        /// </summary>
        public int SubAgentMaxToolRoundtripsPerStep { get; set; }

        /// <summary>
        /// Wait in seconds before a step continues after a provider failure (not after a stall or a budget pause),
        /// so a struggling endpoint is not hit again at once. Stop ends the wait immediately. <c>0</c> continues at
        /// once (Team style).
        /// </summary>
        public float SubAgentAutoContinueDelaySeconds { get; set; } = 2f;

        /// <summary>
        /// Whether a repeat of a change an earlier step of the same task already applied is answered from the task's
        /// journal instead of being applied a second time. On by default: it is what makes a continued task apply
        /// each of its edits once. Read on every tool call (Team style).
        /// </summary>
        public bool ReplayAppliedSubAgentChanges { get; set; } = true;

        /// <summary>The deepest <see cref="MaxSubAgentDepth"/> takes effect at; a larger value is read as this one.</summary>
        public const int HardMaxSubAgentDepth = 4;

        /// <summary>
        /// Levels of sub-agents (Team style). <c>1</c>, the default: the lead may start sub-agents, a sub-agent may not
        /// start its own (with <see cref="SubAgentToolSet.SameAsLead"/> it still sees the controls, which refuse with
        /// the reason, so its request shares the lead's cached start). <c>2</c> lets a sub-agent start, message,
        /// read and stop sub-agents of its own; <c>3</c> one level more; values above <see cref="HardMaxSubAgentDepth"/>
        /// are read as it. A child reports to the sub-agent that started it, never to the chat agent. Read when a
        /// sub-agent starts one and when each step's request is built, so a change applies from the next step.
        /// </summary>
        public int MaxSubAgentDepth { get; set; } = 1;

        /// <summary>
        /// An optional cap on the sub-agents one sub-agent may have at work at once when nesting is on
        /// (<see cref="MaxSubAgentDepth"/> above 1); <c>0</c>, the default, is none: the one limit by count is
        /// <see cref="MaxTeamMembers"/> over the whole tree. It never applies to the chat agent. Read at every start
        /// (Team style).
        /// </summary>
        public int MaxSubAgentsPerSubAgent { get; set; }

        /// <summary>
        /// How a sub-agent's tools are offered: <see cref="SubAgentToolSet.SameAsLead"/> (the default) gives a
        /// sub-agent of the lead's role the lead's exact tool list and decides what it may call at call time, so lead and
        /// copies share the provider's prompt cache; <see cref="SubAgentToolSet.Reduced"/> offers only what it may call.
        /// Read when each step's request is built, so a change applies from the next step.
        /// </summary>
        public SubAgentToolSet SubAgentToolSet { get; set; } = SubAgentToolSet.SameAsLead;

        /// <summary><see cref="MaxSubAgentDepth"/> clamped to 1..<see cref="HardMaxSubAgentDepth"/>.</summary>
        public int EffectiveMaxSubAgentDepth =>
            MaxSubAgentDepth < 1 ? 1 : MaxSubAgentDepth > HardMaxSubAgentDepth ? HardMaxSubAgentDepth : MaxSubAgentDepth;

        /// <summary>Name of the tool that starts a background sub-agent (Team style).</summary>
        public string StartToolName { get; set; } = SubAgentTeamToolNames.Start;

        /// <summary>Name of the tool that messages or continues a sub-agent (Team style).</summary>
        public string SendToolName { get; set; } = SubAgentTeamToolNames.Send;

        /// <summary>Name of the tool that lists the sub-agents or reads one (Team style).</summary>
        public string ReadToolName { get; set; } = SubAgentTeamToolNames.Read;

        /// <summary>Name of the tool that stops a sub-agent (Team style).</summary>
        public string StopToolName { get; set; } = SubAgentTeamToolNames.Stop;

        /// <summary>The per-plan (Team style: per player message) budget these options describe (values below the minimum are clamped).</summary>
        public OrchestrationBudget CreateBudget()
        {
            return new OrchestrationBudget(
                maxSubAgentCalls: MaxSubAgentCallsPerPlan < 0 ? 0 : MaxSubAgentCallsPerPlan,
                maxTotalTokens: MaxTokensPerPlan < 0 ? 0 : MaxTokensPerPlan,
                maxParallelSubAgents: MaxParallelSubAgents < 0 ? 0 : MaxParallelSubAgents);
        }
    }
}
