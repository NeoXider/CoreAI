using System;
using System.Collections.Generic;
using System.Diagnostics;
using CoreAI.Ai;
using CoreAI.Logging;
using CoreAI.Messaging;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// One snapshot of what the player's agent is doing, as a chat draws its status line. Fields that do not apply
    /// to <see cref="State"/> are empty or 0.
    /// </summary>
    public readonly struct ChatAgentStatus
    {
        /// <summary>Creates a snapshot; null strings become empty.</summary>
        public ChatAgentStatus(AgentStatusKind state, string tool, int characters, int tokens, int attempt,
            int maxAttempts, int step, string detail, bool host = false, string background = "",
            string requestStatus = "")
        {
            Host = host;
            Background = background ?? "";
            RequestStatus = requestStatus ?? "";
            State = state;
            Tool = tool ?? "";
            Characters = characters;
            Tokens = tokens;
            Attempt = attempt;
            MaxAttempts = maxAttempts;
            Step = step;
            Detail = detail ?? "";
        }

        /// <summary>The activity: thinking, composing a tool call, running a tool, answering, retrying, idle.</summary>
        public AgentStatusKind State { get; }

        /// <summary>The tool while composing, running or retrying one.</summary>
        public string Tool { get; }

        /// <summary>While composing a tool call: the characters of its arguments written so far.</summary>
        public int Characters { get; }

        /// <summary>Output tokens of the turn so far (an estimate); 0 when unknown.</summary>
        public int Tokens { get; }

        /// <summary>The repeated attempt of <see cref="Tool"/> (1 is the first retry); 0 on a first attempt.</summary>
        public int Attempt { get; }

        /// <summary>How many attempts the pipeline allows; 0 when unknown.</summary>
        public int MaxAttempts { get; }

        /// <summary>1-based count of the tool calls the turn started; 0 before the first.</summary>
        public int Step { get; }

        /// <summary>The orchestrator's plan line ("builder: walls 2/5"); empty when none.</summary>
        public string Detail { get; }

        /// <summary>
        /// True for a turn the host started instead of the player (a mod's self-repair, an orchestrator wake): the chat
        /// shows its status, and it holds the turn slot like the player's own.
        /// </summary>
        public bool Host { get; }

        /// <summary>
        /// Work going on with no turn running (sub-agents in the background, <see cref="AgentStatusTracker.BackgroundDetail"/>);
        /// empty when none.
        /// </summary>
        public string Background { get; }

        /// <summary>The provider retry owner's ephemeral status, separate from tool retries and transcript text.</summary>
        public string RequestStatus { get; }

        /// <summary>
        /// The one mapping point from the HUD tracker to the snapshot a chat reads: a state the tracker gains reaches
        /// every script chat through this method.
        /// </summary>
        public static ChatAgentStatus From(AgentStatusTracker tracker, int step, bool host = false,
            string requestStatus = "")
        {
            if (tracker == null) return default;

            return new ChatAgentStatus(state: tracker.Kind, tool: tracker.ToolName,
                characters: tracker.ComposingCharacters,
                tokens: tracker.OutputTokens,
                attempt: tracker.RetryAttempt, maxAttempts: 0, step: step, detail: tracker.Detail, host: host,
                background: tracker.BackgroundDetail, requestStatus: requestStatus);
        }

        /// <summary>True when every field equals <paramref name="other"/>'s.</summary>
        public bool SameAs(ChatAgentStatus other)
        {
            return State == other.State && Characters == other.Characters && Tokens == other.Tokens
                   && Attempt == other.Attempt && MaxAttempts == other.MaxAttempts && Step == other.Step
                   && Host == other.Host
                   && string.Equals(a: Tool, b: other.Tool, comparisonType: StringComparison.Ordinal)
                   && string.Equals(a: Detail, b: other.Detail, comparisonType: StringComparison.Ordinal)
                   && string.Equals(a: Background, b: other.Background, comparisonType: StringComparison.Ordinal)
                   && string.Equals(a: RequestStatus, b: other.RequestStatus, comparisonType: StringComparison.Ordinal);
        }
    }

    /// <summary>How a turn of the player's agent ended.</summary>
    public enum ChatAgentTurnOutcome
    {
        /// <summary>The answer is complete.</summary>
        Completed = 0,

        /// <summary>A provider, transport or pipeline failure.</summary>
        Failed = 1,

        /// <summary>The turn made no progress within its deadline.</summary>
        TimedOut = 2,

        /// <summary>Somebody stopped the turn.</summary>
        Cancelled = 3
    }

    /// <summary>Whether a completed turn was tool calls alone, the model saying nothing.</summary>
    public enum ChatAgentToolOnly
    {
        /// <summary>The model said something (or nothing at all, without tools).</summary>
        None = 0,

        /// <summary>Every tool call succeeded.</summary>
        Done = 1,

        /// <summary>At least one tool call failed.</summary>
        Failed = 2
    }

    /// <summary>The end of one turn.</summary>
    public sealed class ChatAgentTurnResult
    {
        /// <summary>Creates the result; null strings become empty.</summary>
        public ChatAgentTurnResult(ChatAgentTurnOutcome outcome, string message, LlmErrorCode errorCode,
            ChatAgentToolOnly toolOnly, string toolSummary, bool anyText)
        {
            Outcome = outcome;
            Message = message ?? "";
            ErrorCode = errorCode;
            ToolOnly = toolOnly;
            ToolSummary = toolSummary ?? "";
            AnyText = anyText;
        }

        /// <summary>How the turn ended.</summary>
        public ChatAgentTurnOutcome Outcome { get; }

        /// <summary>The player-facing sentence of a failure (<see cref="LlmErrorPresentation"/>); empty otherwise.</summary>
        public string Message { get; }

        /// <summary>The typed failure category; <see cref="LlmErrorCode.None"/> on success.</summary>
        public LlmErrorCode ErrorCode { get; }

        /// <summary>Set when the turn was tool calls alone; the chat words that line itself.</summary>
        public ChatAgentToolOnly ToolOnly { get; }

        /// <summary>The orchestrator's sentence about a tool-only turn (tool names and errors), for logs.</summary>
        public string ToolSummary { get; }

        /// <summary>True when the turn showed any answer text.</summary>
        public bool AnyText { get; }
    }

    /// <summary>
    /// One running turn of the player's agent, reported as typed events on the chat's thread: visible answer text
    /// piece by piece (think blocks removed, a tool-only summary held back), every status change, and the end
    /// exactly once.
    /// </summary>
    public sealed class ChatAgentTurn : IChatOverlayTurnObserver
    {
        private readonly ChatAgentTurns _owner;
        private readonly ThinkBlockStreamFilter _think = new(allowOrphanClose: false);
        private IChatOverlayTurn _handle;
        private bool _anyText;
        private bool _ended;
        private string _heldToolSummary;
        private bool _heldToolSummaryFailed;

        internal ChatAgentTurn(ChatAgentTurns owner, string roleId, string traceId)
        {
            _owner = owner;
            RoleId = roleId;
            TraceId = traceId;
        }

        /// <summary>Visible answer text: the new piece, and true when it starts a new message of the agent.</summary>
        public event Action<string, bool> TextAdded;

        /// <summary>Raised after every status change of this turn.</summary>
        public event Action<ChatAgentStatus> StatusChanged;

        /// <summary>Raised once when the turn ended.</summary>
        public event Action<ChatAgentTurnResult> Ended;

        /// <summary>The role that answers.</summary>
        public string RoleId { get; }

        /// <summary>The correlation id of the turn's tool events.</summary>
        public string TraceId { get; }

        /// <summary>True until the turn ended.</summary>
        public bool IsActive => !_ended;

        /// <summary>The status now.</summary>
        public ChatAgentStatus Status { get; private set; }

        /// <summary>Tool calls this turn started.</summary>
        internal int Step { get; set; }

        /// <summary>The result once ended; null before.</summary>
        public ChatAgentTurnResult Result { get; private set; }

        /// <summary>
        /// The player's lines posted with <see cref="Post"/> that the model never took because it answered first, in
        /// order; filled when the turn completed, empty otherwise (a stopped or failed turn leaves them to the
        /// orchestrator, which records them in the history). The chat sends them as the next turn.
        /// </summary>
        public IReadOnlyList<string> Undelivered { get; private set; } = Array.Empty<string>();

        internal LlmTurnInbox Inbox { get; } = new();

        /// <summary>The question channel of the player chat running this turn.</summary>
        public IAskUserSession Questions => IsActive ? _owner.Questions : null;

        /// <summary>
        /// Gives the running turn another line of the player without touching the stream or the thinking: the model
        /// reads it at its next step. False, and nothing taken, for a blank line or once the turn ended.
        /// </summary>
        public bool Post(string text)
        {
            if (_ended || string.IsNullOrWhiteSpace(value: text)) return false;
            IAskUserSession questions = Questions;
            AskUserBatch batch = questions?.Current;
            return batch == null ? Inbox.TryPost(text: text) : questions.TrySubmitText(batch: batch, text: text);
        }

        /// <summary>Stops the turn: the request is cancelled and the agent is asked to stop its work.</summary>
        public void Cancel()
        {
            if (_ended) return;

            Finish(result: new ChatAgentTurnResult(outcome: ChatAgentTurnOutcome.Cancelled, message: "",
                errorCode: LlmErrorCode.Cancelled,
                toolOnly: ChatAgentToolOnly.None, toolSummary: "", anyText: _anyText));
            _handle?.Cancel();
            _owner.StopAgent(roleId: RoleId);
        }

        internal void AttachHandle(IChatOverlayTurn handle)
        {
            _handle = handle;
            if (_ended) handle?.Cancel();
        }

        internal void PublishStatus(ChatAgentStatus status)
        {
            if (_ended || status.SameAs(other: Status)) return;

            Status = status;
            _owner.Raise(handler: StatusChanged, value: status, name: "StatusChanged");
        }

        /// <inheritdoc />
        void IChatOverlayTurnObserver.OnChunk(LlmStreamChunk chunk)
        {
            if (_ended || chunk == null) return;

            // WHY first: a tool's completion is queued until the tick, and the chunk after it (the next response
            // composing a tool call) must not be read against a tool that has already finished.
            _owner.Tick();
            if (_ended) return;
            if (!string.IsNullOrEmpty(value: chunk.Error) || chunk.ErrorCode != LlmErrorCode.None)
            {
                AppendVisible(visible: _think.Flush(), startsNewMessage: false);
                Finish(result: FailureResult(failure: ChatOverlayTurnFailure.FromErrorCode(
                    errorCode: chunk.ErrorCode == LlmErrorCode.None ? LlmErrorCode.ProviderError : chunk.ErrorCode,
                    retryAfterSeconds: chunk.RetryAfterSeconds)));
                _handle?.Cancel();
                return;
            }

            AgentStatusTracker tracker = _owner.Tracker;
            tracker.AddStreamedCharacters(characters: (chunk.Text?.Length ?? 0) + (chunk.ReasoningText?.Length ?? 0));
            if (chunk.BufferedStreamingNoToolBinding)
            {
                if (chunk.BufferedStreamingUseToolProgressHint) tracker.MarkThinking();

                _owner.PublishStatus(turn: this);
                return;
            }

            if (!string.IsNullOrEmpty(value: chunk.Text))
            {
                if (!TryHoldToolSummary(text: chunk.Text))
                    AppendVisible(visible: _think.ProcessChunk(chunk: chunk.Text),
                        startsNewMessage: chunk.StartsNewMessage);
            }
            else if (!string.IsNullOrEmpty(value: chunk.ReasoningText) || chunk.GenerationInProgress)
            {
                if (chunk.ComposingToolCharacters > 0)
                    tracker.ToolComposing(toolName: chunk.ComposingToolName, characters: chunk.ComposingToolCharacters);
                else
                    tracker.MarkThinking();
            }

            _owner.PublishStatus(turn: this);
        }

        /// <inheritdoc />
        void IChatOverlayTurnObserver.OnCompleted()
        {
            _ = _owner.ActiveRoleId;
            if (_ended) return;

            AppendVisible(visible: _think.Flush(), startsNewMessage: false);
            ChatAgentToolOnly toolOnly = _heldToolSummary == null
                ? ChatAgentToolOnly.None
                : _heldToolSummaryFailed
                    ? ChatAgentToolOnly.Failed
                    : ChatAgentToolOnly.Done;
            Finish(result: new ChatAgentTurnResult(outcome: ChatAgentTurnOutcome.Completed, message: "",
                errorCode: LlmErrorCode.None, toolOnly: toolOnly,
                toolSummary: _heldToolSummary, anyText: _anyText));
        }

        /// <inheritdoc />
        void IChatOverlayTurnObserver.OnFailed(ChatOverlayTurnFailure failure)
        {
            _ = _owner.ActiveRoleId;
            if (_ended) return;

            AppendVisible(visible: _think.Flush(), startsNewMessage: false);
            Finish(result: FailureResult(failure: failure));
        }

        internal void Abandon()
        {
            _ended = true;
            _handle?.Cancel();
        }

        // WHY held to the end of the turn: the orchestrator writes this sentence before it reports how the turn ended;
        // when the turn then fails, the failure alone tells the player what happened (the overlay's rule).
        private bool TryHoldToolSummary(string text)
        {
            if (_anyText || !AiOrchestrator.IsToolOnlySummary(text: text, failed: out bool failed)) return false;

            _heldToolSummary = text;
            _heldToolSummaryFailed = failed;
            _owner.Log.Info(message: $"[ChatAgentTurns] A turn of tool calls alone: {text}", tag: LogTag.Llm);
            _owner.Tracker.MarkThinking();
            return true;
        }

        private void AppendVisible(string visible, bool startsNewMessage)
        {
            if (string.IsNullOrEmpty(value: visible)) return;

            if (!_anyText)
            {
                visible = visible.TrimStart();
                if (visible.Length == 0) return;

                startsNewMessage = false;
            }

            _anyText = true;
            _owner.Tracker.MarkAnswering();
            _owner.Raise(handler: TextAdded, first: visible, second: startsNewMessage, name: "TextAdded");
        }

        private ChatAgentTurnResult FailureResult(ChatOverlayTurnFailure failure)
        {
            ChatAgentTurnOutcome outcome = failure.Kind switch
            {
                ChatOverlayTurnFailureKind.Cancelled => ChatAgentTurnOutcome.Cancelled,
                ChatOverlayTurnFailureKind.Timeout => ChatAgentTurnOutcome.TimedOut,
                _ => ChatAgentTurnOutcome.Failed
            };
            return new ChatAgentTurnResult(outcome: outcome, message: failure.Message, errorCode: failure.ErrorCode,
                toolOnly: ChatAgentToolOnly.None, toolSummary: "",
                anyText: _anyText);
        }

        private void Finish(ChatAgentTurnResult result)
        {
            if (_ended) return;

            _ended = true;
            Result = result;
            Inbox.Close();
            // WHY only after an answer: the model never saw these lines, so they become a turn of their own; a stopped
            // or failed turn leaves them in the inbox, where the orchestrator records them for the next turn.
            if (result.Outcome == ChatAgentTurnOutcome.Completed) Undelivered = Inbox.TakeUndelivered();

            _owner.OnTurnEnded(turn: this);
            _owner.Raise(handler: Ended, value: result, name: "Ended");
        }
    }

    /// <summary>
    /// The player's own agent for a chat surface other than the overlay (a script's chat): one turn at a time,
    /// sent through the same <see cref="IChatOverlayTurnSender"/> the overlay uses (one orchestrator, one per-role
    /// history), with the overlay's role and model selectors, and the agent's status as a stream of changes. Tool
    /// events may arrive on any thread; they are applied on <see cref="Tick"/>, which the surface calls once per
    /// frame. Everything else runs on the thread that owns the chat.
    /// </summary>
    public sealed class ChatAgentTurns : IChatExternalTurnSlot, IDisposable
    {
        private readonly IChatOverlayTurnSender _sender;
        private readonly IChatAgentSelector _agents;
        private ChatAgentTurn _selectedRoleTurn;
        private readonly IAgentToolEventSource _toolEvents;
        private readonly ChatOverlayOptions _options;
        private readonly Func<double> _clock;
        private readonly object _gate = new();
        private readonly List<(int Phase, string TraceId, string Tool)> _pending = new();
        private readonly List<(int Phase, string TraceId, string Tool)> _drained = new();
        private readonly ChatOverlayController _slot;
        private ChatAgentTurn _current;
        private ChatAgentStatus _published;
        private bool _disposed;

        /// <summary>
        /// Creates the service; everything after <paramref name="agents"/> may be null. With <paramref name="slot"/> (the
        /// overlay's controller) the two share one turn slot and one status tracker: a host turn of the overlay (a mod's
        /// self-repair, an orchestrator wake) and a turn of this service never overlap, the orchestrator's lines reach
        /// this service's status, and <see cref="StatusChanged"/> reports the host turns too.
        /// </summary>
        public ChatAgentTurns(IChatOverlayTurnSender sender, IChatAgentSelector agents,
            IChatModelSelector models = null,
            IAgentToolEventSource toolEvents = null, ChatOverlayOptions options = null, ILog log = null,
            Func<double> clock = null, ChatOverlayController slot = null, IAskUserSession questions = null)
        {
            _slot = slot;
            Questions = questions;
            _sender = sender ?? throw new ArgumentNullException(paramName: nameof(sender));
            _agents = agents ?? throw new ArgumentNullException(paramName: nameof(agents));
            _agents.ActiveRoleChanged += OnPlayerRoleChanged;
            Models = models;
            _toolEvents = toolEvents;
            _options = options ?? new ChatOverlayOptions();
            Log = log ?? NullLog.Instance;
            Stopwatch watch = Stopwatch.StartNew();
            _clock = clock ?? (() => watch.Elapsed.TotalSeconds);
            Tracker = slot?.Status ?? new AgentStatusTracker(options: _options);
            slot?.AttachExternalTurns(slot: this);
            if (_toolEvents != null)
            {
                _toolEvents.ToolCallStarted += OnToolStarted;
                _toolEvents.ToolCallCompleted += OnToolCompleted;
                _toolEvents.ToolCallFailed += OnToolFailed;
            }
        }

        /// <summary>Raised when a turn begins.</summary>
        public event Action<ChatAgentTurn> TurnStarted;

        /// <summary>The question channel rendered by a chat outside the built-in overlay.</summary>
        public IAskUserSession Questions { get; }

        /// <summary>
        /// Raised on the chat's thread whenever the status a chat shows changes, whoever runs the turn: this service's
        /// own turn, a host turn of the shared slot (<see cref="ChatAgentStatus.Host"/>), or nothing but background work
        /// (<see cref="ChatAgentStatus.Background"/> with the state idle).
        /// </summary>
        public event Action<ChatAgentStatus> StatusChanged;

        /// <summary>False when no AI service is connected.</summary>
        public bool IsAvailable => !_disposed && _sender.IsAvailable;

        /// <summary>True while a turn runs: this service's own, or a host turn of the shared slot.</summary>
        public bool IsBusy => _current != null || IsHostTurnActive;

        /// <summary>True while the shared slot runs a host turn (one this service did not start).</summary>
        public bool IsHostTurnActive => _slot != null && _slot.IsOwnTurnActive;

        /// <summary>The status a chat shows now (see <see cref="StatusChanged"/>).</summary>
        public ChatAgentStatus Status => CurrentStatus();

        /// <summary>Live host-formatted usage from the sender's existing tracker; empty without diagnostics support.</summary>
        public string UsageText => (_sender as IChatOverlayDiagnosticsSource)?.UsageText ?? "";

        /// <inheritdoc />
        bool IChatExternalTurnSlot.IsTurnActive => _current != null;

        /// <inheritdoc />
        string IChatExternalTurnSlot.ActiveTraceId => _current?.TraceId ?? "";

        /// <inheritdoc />
        string IChatExternalTurnSlot.ActiveRoleId => _current?.RoleId ?? "";

        /// <inheritdoc />
        bool IChatExternalTurnSlot.StopActiveTurn()
        {
            ChatAgentTurn turn = _current;
            if (turn == null) return false;

            turn.Cancel();
            return true;
        }

        /// <summary>The running turn, or null.</summary>
        public ChatAgentTurn Current => _current;

        /// <summary>The role that answers the next turn.</summary>
        public string ActiveRoleId => _agents.ActiveRoleId ?? "";

        /// <summary>Restored-history status and any migration notice for the current player role.</summary>
        public string ReadSessionText()
        {
            if (_sender is not IChatOverlaySessionSource session) return "";
            string role = session.ResolveChatRole(roleId: ActiveRoleId, notice: out string notice);
            if (_agents is ChatAgentSelector selector)
            {
                if (notice.Length > 0) selector.UseConfiguredFallback(roleId: role);
                string pending = selector.TakeMigrationNotice();
                if (notice.Length == 0) notice = pending;
            }
            else if (notice.Length > 0) TrySelectRole(roleId: role, selectedRoleId: out _);
            string history = session.DescribeChatSession(roleId: role);
            return notice.Length == 0 ? history : notice + "\n" + history;
        }

        /// <summary>The roles a chat may switch to.</summary>
        public IReadOnlyList<string> AvailableRoles => _agents.AvailableRoles ?? Array.Empty<string>();

        /// <summary>The model-profile seam of the active role; null when the host has none.</summary>
        public IChatModelSelector Models { get; }

        internal AgentStatusTracker Tracker { get; }

        internal ILog Log { get; }

        /// <summary>Switches the role that answers; false (and the current role) for an unknown one.</summary>
        public bool TrySelectRole(string roleId, out string selectedRoleId)
        {
            return _agents.TrySelect(roleId: roleId, selectedRoleId: out selectedRoleId);
        }

        private void OnPlayerRoleChanged(string roleId)
        {
            ChatAgentTurn turn = _selectedRoleTurn;
            if (turn != null && ReferenceEquals(objA: _current, objB: turn) && turn.RoleId != roleId) turn.Cancel();
        }

        /// <summary>
        /// Starts a turn of <paramref name="roleOverride"/> (empty: the active role) with <paramref name="text"/>.
        /// Throws <see cref="InvalidOperationException"/> while a turn runs or when no AI is connected, and
        /// <see cref="ArgumentException"/> for an empty or over-limit line. An over-limit line is refused whole,
        /// never truncated: callers that accept free-form text should validate it before starting a turn.
        /// A model failure arrives as the turn's end, never as a throw.
        /// </summary>
        public ChatAgentTurn Start(string text, string roleOverride = "")
        {
            return Start(text: text, roleOverride: roleOverride, beforeSend: null);
        }

        internal int MaxInputLength => _options.MaxInputLength;

        internal bool IsInputWithinLimit(string text)
        {
            return MaxInputLength <= 0 || (text ?? "").Trim().Length <= MaxInputLength;
        }

        internal bool HasRetainedConversation()
        {
            return _sender is IChatOverlayRetainedConversation reader &&
                   reader.HasRetainedConversation(roleId: ActiveRoleId);
        }

        internal ChatAgentTurn Start(string text, string roleOverride, Action<ChatAgentTurn> beforeSend)
        {
            string line = (text ?? "").Trim();
            if (line.Length == 0)
                throw new ArgumentException(message: "A turn needs a non-empty line.", paramName: nameof(text));

            if (_disposed || !_sender.IsAvailable)
                throw new InvalidOperationException(message: _options.ServiceUnavailableText);

            if (IsBusy) throw new InvalidOperationException(message: _options.WithPrefix(template: _options.BusyText));

            // WHY (TODO 103): a programmatic caller bypasses the control's length check; silently cutting its text
            // sent a different message than the caller asked for. Refuse it instead so the caller can show the limit.
            if (!IsInputWithinLimit(text: line))
                throw new ArgumentException(message: "The line is longer than the input limit.", paramName: nameof(text));

            bool followsSelection = string.IsNullOrWhiteSpace(value: roleOverride);
            string roleId = followsSelection ? ActiveRoleId : roleOverride.Trim();
            ChatAgentTurn turn = new(owner: this, roleId: roleId, traceId: Guid.NewGuid().ToString(format: "N"));
            _current = turn;
            _selectedRoleTurn = followsSelection ? turn : null;
            Tracker.BeginTurn(now: _clock());
            PublishStatus(turn: turn);
            Raise(handler: TurnStarted, value: turn, name: "TurnStarted");
            ChatOverlayTurnRequest request = new()
            {
                Text = line,
                RoleId = roleId,
                TraceId = turn.TraceId,
                StreamingOverride = _options.EnableStreaming ? (bool?)null : false,
                Inbox = turn.Inbox,
                Questions = Questions
            };

            try
            {
                beforeSend?.Invoke(obj: turn);
                turn.AttachHandle(handle: _sender.Send(request: request, observer: turn));
            }
            catch (Exception ex)
            {
                Log.Error(message: $"[ChatAgentTurns] The turn sender threw: {ex}", tag: LogTag.Llm);
                ((IChatOverlayTurnObserver)turn).OnFailed(failure: new ChatOverlayTurnFailure(
                    kind: ChatOverlayTurnFailureKind.Error,
                    message: LlmErrorPresentation.ToUserMessage(exception: ex), errorCode: LlmErrorCode.ProviderError,
                    exception: ex));
            }

            return turn;
        }

        /// <summary>Stops the running turn, this service's own or a host turn of the shared slot; false when none runs.</summary>
        public bool StopCurrent()
        {
            ChatAgentTurn turn = _current;
            if (turn == null) return IsHostTurnActive && _slot.CancelActiveTurn();

            turn.Cancel();
            return true;
        }

        internal bool StopForPlayer()
        {
            return _slot != null ? _slot.StopActiveTurn() : StopCurrent();
        }

        /// <summary>
        /// Applies queued tool events to the running turn's status and reports a changed status (also of a host turn and
        /// of background work); call once per frame on the chat's thread.
        /// </summary>
        public void Tick()
        {
            _ = ActiveRoleId;
            DrainToolEvents();
            if (_current != null) _current.PublishStatus(status: CurrentStatus());
            PublishOverall();
        }

        private void DrainToolEvents()
        {
            lock (_gate)
            {
                if (_pending.Count == 0) return;

                _drained.AddRange(collection: _pending);
                _pending.Clear();
            }

            ChatAgentTurn turn = _current;
            foreach ((int phase, string traceId, string tool) in _drained)
            {
                if (turn == null ||
                    !string.Equals(a: (traceId ?? "").Trim(), b: turn.TraceId,
                        comparisonType: StringComparison.Ordinal)) continue;

                switch (phase)
                {
                    case 0:
                        turn.Step++;
                        Tracker.ToolStarted(toolName: tool);
                        break;
                    case 1:
                        Tracker.ToolCompleted(toolName: tool);
                        break;
                    default:
                        Tracker.ToolFailed(toolName: tool);
                        break;
                }

                PublishStatus(turn: turn);
            }

            _drained.Clear();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            _agents.ActiveRoleChanged -= OnPlayerRoleChanged;
            _selectedRoleTurn = null;
            ChatAgentTurn turn = _current;
            _current = null;
            turn?.Abandon();
            if (turn != null) Tracker.EndTurn();

            if (_slot != null && ReferenceEquals(objA: _slot.ExternalTurns, objB: this))
                _slot.AttachExternalTurns(slot: null);
            if (_toolEvents != null)
            {
                _toolEvents.ToolCallStarted -= OnToolStarted;
                _toolEvents.ToolCallCompleted -= OnToolCompleted;
                _toolEvents.ToolCallFailed -= OnToolFailed;
            }
        }

        internal void PublishStatus(ChatAgentTurn turn)
        {
            if (ReferenceEquals(objA: turn, objB: _current)) turn.PublishStatus(status: CurrentStatus());

            PublishOverall();
        }

        private ChatAgentStatus CurrentStatus()
        {
            string requestStatus = IsBusy ? (_sender as IChatOverlayDiagnosticsSource)?.RequestStatus ?? "" : "";
            if (_current != null)
                return ChatAgentStatus.From(tracker: Tracker, step: _current.Step, requestStatus: requestStatus);

            return ChatAgentStatus.From(tracker: Tracker, step: 0, host: IsHostTurnActive,
                requestStatus: requestStatus);
        }

        private void PublishOverall()
        {
            if (_disposed) return;

            ChatAgentStatus status = CurrentStatus();
            if (status.SameAs(other: _published)) return;

            _published = status;
            Raise(handler: StatusChanged, value: status, name: "StatusChanged");
        }

        internal void OnTurnEnded(ChatAgentTurn turn)
        {
            if (ReferenceEquals(objA: turn, objB: _current))
            {
                _current = null;
                if (ReferenceEquals(objA: _selectedRoleTurn, objB: turn)) _selectedRoleTurn = null;
                Tracker.EndTurn();
                PublishOverall();
            }
        }

        internal void StopAgent(string roleId)
        {
            try
            {
                _sender.StopAgent(roleId: roleId);
            }
            catch (Exception ex)
            {
                Log.Warn(message: $"[ChatAgentTurns] StopAgent({roleId}) threw: {ex.Message}", tag: LogTag.Llm);
            }
        }

        internal void Raise<T>(Action<T> handler, T value, string name)
        {
            try
            {
                handler?.Invoke(obj: value);
            }
            catch (Exception ex)
            {
                Log.Error(message: $"[ChatAgentTurns] A {name} handler threw: {ex}", tag: LogTag.Core);
            }
        }

        internal void Raise<T1, T2>(Action<T1, T2> handler, T1 first, T2 second, string name)
        {
            try
            {
                handler?.Invoke(arg1: first, arg2: second);
            }
            catch (Exception ex)
            {
                Log.Error(message: $"[ChatAgentTurns] A {name} handler threw: {ex}", tag: LogTag.Core);
            }
        }

        private void OnToolStarted(LlmToolCallStarted evt)
        {
            Queue(phase: 0, traceId: evt.TraceId, tool: evt.ToolName);
        }

        private void OnToolCompleted(LlmToolCallCompleted evt)
        {
            Queue(phase: 1, traceId: evt.TraceId, tool: evt.ToolName);
        }

        private void OnToolFailed(LlmToolCallFailed evt)
        {
            Queue(phase: 2, traceId: evt.TraceId, tool: evt.ToolName);
        }

        private void Queue(int phase, string traceId, string tool)
        {
            lock (_gate)
            {
                _pending.Add(item: (phase, traceId, tool));
            }
        }
    }
}
