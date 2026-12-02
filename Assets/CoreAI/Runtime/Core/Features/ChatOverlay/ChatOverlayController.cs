using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using CoreAI.Ai;
using CoreAI.Logging;
using CoreAI.Messaging;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// Engine-free core of the in-world chat: the input state, the feed, slash-command routing, the agent turn
    /// and the agent HUD. It owns no UI; it drives an <see cref="IChatOverlayView"/> and sends through an
    /// <see cref="IChatOverlayTurnSender"/>. Everything runs on the thread that constructed it (the Unity main
    /// thread); tool events and messages from other threads are queued and applied on <see cref="Tick"/>.
    /// A plain line the player types is offered to the pre-send hooks (<see cref="AddPreSendHook"/>) first; only a
    /// line no hook takes reaches the agent.
    /// </summary>
    public sealed class ChatOverlayController : IChatOverlayInputState, IChatOverlayKeyboardHold, IChatOverlayMessages,
        IChatOverlayTaskStatus,
        IChatTurnControl, IChatOverlayPreSendHooks, IChatOverlayPlayerLineRouter, IDisposable
    {
        private readonly ChatOverlayOptions _options;
        private readonly IChatOverlayView _view;
        private readonly IChatOverlayTurnSender _sender;
        private readonly IChatAgentSelector _agents;
        private readonly IChatOverlayClock _clock;
        private readonly IAgentToolEventSource _toolEvents;
        private readonly ILog _log;
        private readonly ChatCommandDispatcher _dispatcher;
        private readonly int _ownerThreadId;
        private readonly object _queueGate = new();
        private readonly List<PendingToolEvent> _pendingToolEvents = new();
        private readonly List<PendingToolEvent> _drainedToolEvents = new();
        private readonly List<PendingMessage> _pendingMessages = new();
        private readonly List<PendingMessage> _drainedMessages = new();
        private readonly HashSet<ChatFeedLine> _dirtyLines = new();
        private readonly List<ChatFeedLine> _dirtyScratch = new();
        private readonly Dictionary<long, bool> _shownVisible = new();
        private readonly List<PreSendHookRegistration> _preSendHooks = new();
        private bool _inputOpen;
        private bool _closeReleasePending;
        private bool _publishedOpen;
        private int _pushedStatusVersion = -1;
        private int _pushedStatusSecond = -1;
        private string _pushedStatusText = "";
        private TurnState _turn;
        private CancellationTokenSource _pendingCompaction;
        private bool _disposed;
        private IChatExternalTurnSlot _external;
        private int _holdTicks;
        private bool _publishedHold;
        private readonly List<WaitingLine> _waitingLines = new();

        /// <summary>Creates the controller and subscribes to the view and the tool events.</summary>
        public ChatOverlayController(
            ChatOverlayOptions options,
            IChatOverlayView view,
            IChatOverlayTurnSender sender,
            IChatCommandRegistry commands,
            IChatAgentSelector agents,
            IChatOverlayClock clock,
            IAgentToolEventSource toolEvents = null,
            ILog log = null)
        {
            _options = options ?? new ChatOverlayOptions();
            _view = view ?? throw new ArgumentNullException(paramName: nameof(view));
            _sender = sender ?? throw new ArgumentNullException(paramName: nameof(sender));
            Commands = commands ?? throw new ArgumentNullException(paramName: nameof(commands));
            _agents = agents ?? throw new ArgumentNullException(paramName: nameof(agents));
            _agents.ActiveRoleChanged += OnPlayerRoleChanged;
            _clock = clock ?? throw new ArgumentNullException(paramName: nameof(clock));
            _toolEvents = toolEvents;
            _log = log ?? NullLog.Instance;
            _ownerThreadId = Environment.CurrentManagedThreadId;
            _dispatcher = new ChatCommandDispatcher(registry: commands, options: _options, messages: this, log: _log);
            Feed = new ChatFeed(maxLines: _options.MaxFeedLines, maxLineCharacters: _options.MaxLineCharacters);
            Status = new AgentStatusTracker(options: _options);

            Feed.LineAdded += HandleLineAdded;
            Feed.LineChanged += HandleLineChanged;
            Feed.LineRemoved += HandleLineRemoved;
            _view.Submitted += Submit;
            _view.CloseRequested += HandleCloseRequested;
            if (_view is IChatOverlayQuestionView questionView) questionView.InputFocusMoved += CloseInput;
            if (_toolEvents != null)
            {
                _toolEvents.ToolCallStarted += HandleToolStarted;
                _toolEvents.ToolCallCompleted += HandleToolCompleted;
                _toolEvents.ToolCallFailed += HandleToolFailed;
            }

            if (_sender is IChatOverlaySessionSource session && _sender.IsAvailable)
            {
                ChatAgentSelector selector = _agents as ChatAgentSelector;
                string roleId = session.ResolveChatRole(roleId: _agents.ActiveRoleId, notice: out string notice);
                if (notice.Length > 0)
                {
                    if (selector == null) _agents.TrySelect(roleId: roleId, selectedRoleId: out _);
                    else selector.UseConfiguredFallback(roleId: roleId);
                    selector?.RememberMigrationNotice(notice: notice);
                }
                else notice = selector?.MigrationNotice ?? "";

                if (notice.Length > 0) PostSystemMessage(text: notice);

                PostSystemMessage(text: session.DescribeChatSession(roleId: roleId));
            }
        }

        /// <inheritdoc />
        public event Action<bool> InputOpenChanged;

        /// <inheritdoc />
        public event Action<bool> KeyboardHoldChanged;

        /// <inheritdoc />
        public bool HoldsKeyboard => !_disposed && (_inputOpen || _holdTicks > 0);

        /// <summary>The lines of the chat.</summary>
        public ChatFeed Feed { get; }

        /// <summary>The agent HUD state.</summary>
        public AgentStatusTracker Status { get; }

        /// <summary>The commands this chat understands.</summary>
        public IChatCommandRegistry Commands { get; }

        /// <summary>The options this chat was built with.</summary>
        public ChatOverlayOptions Options => _options;

        /// <summary>The role that answers the next message.</summary>
        public string ActiveRoleId => _agents.ActiveRoleId;

        /// <inheritdoc />
        public bool IsInputOpen => _inputOpen || _closeReleasePending;

        /// <summary>True only while the input is shown; unlike <see cref="IsInputOpen"/> it drops at once on close.</summary>
        public bool IsInputVisible => _inputOpen;

        /// <inheritdoc />
        public bool IsTurnActive => _turn != null || (_external?.IsTurnActive ?? false);

        /// <summary>True while a turn of this controller runs (a player's line typed here, or a host turn).</summary>
        public bool IsOwnTurnActive => _turn != null;

        /// <summary>Trace id of the running turn; empty when idle.</summary>
        public string ActiveTraceId => _turn?.TraceId
                                       ?? (_external != null && _external.IsTurnActive
                                           ? _external.ActiveTraceId ?? ""
                                           : "");

        /// <summary>
        /// Shares this chat's turn slot with a chat drawn elsewhere (a Lua mod's, through <see cref="ChatAgentTurns"/>):
        /// while its turn runs, <see cref="IsTurnActive"/> and <see cref="ActiveTraceId"/> report it, a host turn and a
        /// line typed here are refused as busy, and <see cref="StopActiveTurn"/> stops it, so host turns (a mod's
        /// self-repair, an orchestrator wake) never overlap it. Null detaches.
        /// </summary>
        public void AttachExternalTurns(IChatExternalTurnSlot slot)
        {
            _external = slot;
        }

        /// <summary>The slot attached with <see cref="AttachExternalTurns"/>, or null.</summary>
        public IChatExternalTurnSlot ExternalTurns => _external;

        /// <summary>Opens the input with <paramref name="prefill"/> in it; reopening replaces the text.</summary>
        public void OpenInput(string prefill = "")
        {
            if (_disposed) return;

            _inputOpen = true;
            _closeReleasePending = false;
            _holdTicks = 0;
            _view.SetInputOpen(open: true, prefill: prefill ?? "");
            RefreshVisibility(now: _clock.NowSeconds);
            PublishInputState();
            PublishKeyboardHold();
        }

        /// <summary>Opens the input with the command prefix already typed.</summary>
        public void OpenCommandInput()
        {
            OpenInput(prefill: _options.CommandPrefix.ToString());
        }

        /// <summary>Closes the input; game keys stay blocked until the next <see cref="Tick"/>.</summary>
        public void CloseInput()
        {
            if (_disposed || !_inputOpen) return;

            _inputOpen = false;
            _closeReleasePending = true;
            _holdTicks = 1;
            _view.SetInputOpen(open: false, prefill: "");
            RefreshVisibility(now: _clock.NowSeconds);
        }

        /// <summary>
        /// Keeps <see cref="HoldsKeyboard"/> through one more <see cref="Tick"/> after a close. A ticker that runs before
        /// the game's input step calls it in the frame the input closed, so the key that closed the chat (Enter,
        /// Escape) is still the chat's when the game reads it later in that frame. Does nothing while the input is
        /// open or once the hold has ended.
        /// </summary>
        public void HoldKeyboardThroughNextTick()
        {
            if (!_disposed && !_inputOpen && _holdTicks > 0) _holdTicks = 2;
        }

        /// <summary>
        /// Handles one submitted line as the Enter key does: commands run locally, plain text goes to the agent.
        /// An empty line only closes the input.
        /// </summary>
        public void Submit(string text)
        {
            if (_disposed) return;

            string trimmed = (text ?? "").Trim();
            IAskUserSession questions = Questions;
            AskUserBatch batch = questions?.Current;
            if (trimmed.Length > 0 && batch != null)
            {
                if (questions.TrySubmitText(batch: batch, text: trimmed) && _options.CloseInputOnSubmit) CloseInput();
                return;
            }

            if (trimmed.Length == 0 || _options.CloseInputOnSubmit) CloseInput();

            if (trimmed.Length == 0) return;

            bool inputCapped = _options.MaxInputLength > 0 && trimmed.Length > _options.MaxInputLength;
            if (inputCapped)
                trimmed = trimmed.Substring(startIndex: 0, length: _options.MaxInputLength);

            double now = _clock.NowSeconds;
            ChatDispatchResult result = _dispatcher.Dispatch(text: trimmed);
            switch (result.Kind)
            {
                case ChatDispatchKind.Handled:
                    if (result.Reply.Length > 0)
                        Feed.Add(kind: ChatFeedLineKind.Command, speaker: "", text: result.Reply, now: now);

                    break;
                case ChatDispatchKind.Failed:
                case ChatDispatchKind.UnknownCommand:
                    Feed.Add(kind: ChatFeedLineKind.Error, speaker: "", text: result.Reply, now: now);
                    break;
                case ChatDispatchKind.SendToModel:
                    if (result.Reply.Length > 0)
                        Feed.Add(kind: ChatFeedLineKind.Command, speaker: "", text: result.Reply, now: now);

                    bool playerLineShown = false;
                    if (result.CommandName.Length == 0 && _preSendHooks.Count > 0)
                    {
                        // WHY the line is shown before the hooks run: an NPC that answers at once (a fallback
                        // line without a model) must speak after the line it answers, not before it.
                        Feed.Add(kind: ChatFeedLineKind.Player, speaker: _options.PlayerSpeakerName,
                            text: result.ModelText, now: now);
                        playerLineShown = true;
                        if (OfferToPreSendHooks(line: new ChatOverlayPlayerLine(text: result.ModelText,
                                speakerName: _options.PlayerSpeakerName, atSeconds: now,
                                isVerifiedPlayerInput: !inputCapped &&
                                    string.Equals(a: trimmed, b: result.ModelText, comparisonType: StringComparison.Ordinal))))
                            break;
                    }

                    SendToModel(text: result.ModelText, roleOverride: result.RoleId, playerLineShown: playerLineShown);
                    break;
            }
        }

        /// <inheritdoc />
        public IDisposable AddPreSendHook(IChatOverlayPreSendHook hook)
        {
            if (hook == null) throw new ArgumentNullException(paramName: nameof(hook));

            PreSendHookRegistration registration = new(owner: this, hook: hook);
            if (!_disposed) _preSendHooks.Add(item: registration);

            return registration;
        }

        /// <inheritdoc />
        public bool OfferPlayerLine(string text)
        {
            string trimmed = (text ?? "").Trim();
            if (_disposed || trimmed.Length == 0 || _preSendHooks.Count == 0) return false;

            if (_options.MaxInputLength > 0 && trimmed.Length > _options.MaxInputLength)
                trimmed = trimmed.Substring(startIndex: 0, length: _options.MaxInputLength);

            return OfferToPreSendHooks(line: new ChatOverlayPlayerLine(text: trimmed,
                speakerName: _options.PlayerSpeakerName,
                atSeconds: _clock.NowSeconds));
        }

        /// <summary>
        /// Stops an agent's background work when the player stops the chat: called with the role id before its turn is
        /// cancelled (or, with no turn running, for the active role), it returns the sentence the Stopped line adds, such
        /// as <c>Cancelled 2 background jobs: building the city, a 10 s wait.</c>, or empty. Null (the default) stops
        /// nothing more. The CoreAI installer sets it to the job registry's session stop
        /// (<see cref="ToolJobChatWakeBridge.StopForPlayer"/>).
        /// </summary>
        public Func<string, string> BackgroundWorkStopper { get; set; }

        /// <summary>
        /// The player's Stop (the <c>/stop</c> command, the Stop control): stops the running turn and, through
        /// <see cref="BackgroundWorkStopper"/>, the agent's background jobs, also when no turn runs. False when there was
        /// nothing to stop.
        /// </summary>
        public bool StopActiveTurn()
        {
            return StopActiveTurnCore(stopBackgroundWork: true);
        }

        /// <summary>
        /// Stops the running turn for the host, not for the player (a repair turn that timed out, a mod that stops a
        /// host turn): background jobs are left to the turn's own rules (the jobs that turn started follow the stop
        /// policy as a stopped turn's). False when no turn ran.
        /// </summary>
        public bool CancelActiveTurn()
        {
            return StopActiveTurnCore(stopBackgroundWork: false);
        }

        internal CancellationTokenSource BeginCompaction()
        {
            CancellationTokenSource source = new();
            if (Interlocked.CompareExchange(location1: ref _pendingCompaction, value: source, comparand: null) == null)
                return source;

            source.Dispose();
            return null;
        }

        internal void EndCompaction(CancellationTokenSource source)
        {
            Interlocked.CompareExchange(location1: ref _pendingCompaction, value: null, comparand: source);
            source.Dispose();
        }

        private bool StopCompaction()
        {
            CancellationTokenSource source = Interlocked.Exchange(location1: ref _pendingCompaction, value: null);
            if (source == null) return false;

            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            return true;
        }

        private bool StopActiveTurnCore(bool stopBackgroundWork)
        {
            bool stoppedCompaction = stopBackgroundWork && StopCompaction();
            TurnState turn = _turn;
            if (turn == null)
            {
                _waitingLines.Clear();
                if (_external != null && _external.IsTurnActive)
                {
                    string roleId = _external.ActiveRoleId;
                    string note = stopBackgroundWork
                        ? StopBackgroundWork(roleId: string.IsNullOrEmpty(value: roleId) ? _agents.ActiveRoleId : roleId)
                        : "";
                    bool stoppedTurn = _external.StopActiveTurn();
                    if (note.Length > 0)
                        Feed.Add(kind: ChatFeedLineKind.System, speaker: "", text: StoppedLine(note: note),
                            now: _clock.NowSeconds);
                    return stoppedTurn || stoppedCompaction || note.Length > 0;
                }

                if (!stopBackgroundWork) return false;

                // WHY with no turn: background jobs are what the AI is doing to the world too, and Stop ends them.
                string idleNote = StopBackgroundWork(roleId: _agents.ActiveRoleId);
                if (idleNote.Length == 0) return stoppedCompaction;

                Feed.Add(kind: ChatFeedLineKind.System, speaker: "", text: StoppedLine(note: idleNote),
                    now: _clock.NowSeconds);
                return true;
            }

            // WHY the waiting lines go into the stopped turn: a stop ends the dialog for now, so nothing may start by
            // itself afterwards; a player turn's inbox hands them to the history, a host turn has none to keep them.
            foreach (WaitingLine waiting in _waitingLines) turn.Inbox?.TryPost(text: waiting.Text);

            _waitingLines.Clear();
            // WHY before the turn is cancelled: the jobs' records then name the player's Stop, and the Stopped line
            // can say which jobs ended.
            if (stopBackgroundWork) turn.StopNote = StopBackgroundWork(roleId: turn.RoleId);

            turn.Stop();
            return true;
        }

        private string StopBackgroundWork(string roleId)
        {
            Func<string, string> stopper = BackgroundWorkStopper;
            if (stopper == null) return "";

            try
            {
                return stopper(arg: roleId)?.Trim() ?? "";
            }
            catch (Exception ex)
            {
                _log.Warn(message: $"[ChatOverlay] Stopping the background work of {roleId} threw: {ex.Message}",
                    tag: LogTag.Llm);
                return "";
            }
        }

        private string StoppedLine(string note)
        {
            string stopped = _options.StoppedText ?? "";
            if (string.IsNullOrEmpty(value: note)) return stopped;

            return stopped.Length == 0 ? note : stopped + " " + note;
        }

        private void StartWaitingTurn()
        {
            if (_waitingLines.Count == 0 || IsTurnActive || !_sender.IsAvailable) return;

            string roleId = _waitingLines[index: 0].RoleId;
            bool usesSelectedRole = _waitingLines[index: 0].UsesSelectedRole;
            StringBuilder text = new();
            int taken = 0;
            while (taken < _waitingLines.Count &&
                   _waitingLines[index: taken].UsesSelectedRole == usesSelectedRole &&
                   string.Equals(a: _waitingLines[index: taken].RoleId, b: roleId,
                       comparisonType: StringComparison.Ordinal))
            {
                if (text.Length > 0) text.Append(value: '\n');

                text.Append(value: _waitingLines[index: taken].Text);
                taken++;
            }

            _waitingLines.RemoveRange(index: 0, count: taken);
            StartPlayerTurn(text: text.ToString(), roleId: roleId, now: _clock.NowSeconds, usesSelectedRole: usesSelectedRole);
        }

        /// <summary>
        /// Lines the player sent that wait for the turn slot (typed while a host turn or another chat's turn ran, or
        /// left over after a turn that answered before it could take them); they start a turn of their own on the next
        /// <see cref="Tick"/> once the slot is free.
        /// </summary>
        public int WaitingLineCount => _waitingLines.Count;

        /// <summary>
        /// Starts a turn the host asks for instead of the player (<see cref="ChatOverlayHostTurnRequest"/>): it takes the
        /// chat's turn slot, so the status line follows it and <c>/stop</c> stops it. False, with no callback, when a turn
        /// already runs, lines of the player wait for the slot (<see cref="WaitingLineCount"/>), no AI service is
        /// connected, the request has no text or the chat is disposed; the host tries again later.
        /// </summary>
        public bool TryStartHostTurn(ChatOverlayHostTurnRequest request)
        {
            if (_disposed || request == null || string.IsNullOrWhiteSpace(value: request.Text) || IsTurnActive ||
                _waitingLines.Count > 0 || !_sender.IsAvailable)
                return false;

            double now = _clock.NowSeconds;
            if (!string.IsNullOrWhiteSpace(value: request.Announcement))
                Feed.Add(kind: ChatFeedLineKind.System, speaker: "", text: request.Announcement.Trim(), now: now);

            string roleId = string.IsNullOrWhiteSpace(value: request.RoleId)
                ? _agents.ActiveRoleId
                : request.RoleId.Trim();
            string traceId = string.IsNullOrWhiteSpace(value: request.TraceId)
                ? Guid.NewGuid().ToString(format: "N")
                : request.TraceId.Trim();
            TurnState turn = new(owner: this, roleId: roleId, traceId: traceId);
            _turn = turn;
            Status.BeginTurn(now: now);
            PushStatus(now: now);
            HostTurnObserver observer = new(owner: this, turn: turn, request: request);
            ChatOverlayTurnRequest send = new()
            {
                Text = request.Text,
                RoleId = roleId,
                IsHostTurn = true,
                IsSubAgentWake = request.IsSubAgentWake,
                TraceId = traceId,
                StreamingOverride = _options.EnableStreaming ? (bool?)null : false,
                HistoryMode = request.HistoryMode
            };

            try
            {
                turn.AttachHandle(handle: _sender.Send(request: send, observer: observer));
            }
            catch (Exception ex)
            {
                _log.Error(message: $"[ChatOverlay] The turn sender threw on a host turn: {ex}", tag: LogTag.Llm);
                observer.OnFailed(failure: new ChatOverlayTurnFailure(kind: ChatOverlayTurnFailureKind.Error,
                    message: LlmErrorPresentation.ToUserMessage(exception: ex), errorCode: LlmErrorCode.ProviderError,
                    exception: ex));
            }

            return true;
        }

        /// <inheritdoc />
        public void PostSystemMessage(string text)
        {
            PostMessage(speaker: "", text: text, kind: ChatFeedLineKind.System);
        }

        /// <inheritdoc />
        public void UpsertTaskStatus(string key, string speaker, string text, string details)
        {
            if (!_disposed)
                Feed.UpsertTaskStatus(key: key, speaker: speaker, text: text, details: details, now: _clock.NowSeconds);
        }

        /// <inheritdoc />
        public void PostMessage(string speaker, string text, ChatFeedLineKind kind = ChatFeedLineKind.System)
        {
            if (_disposed || string.IsNullOrWhiteSpace(value: text)) return;

            if (Environment.CurrentManagedThreadId != _ownerThreadId)
            {
                lock (_queueGate)
                {
                    _pendingMessages.Add(item: new PendingMessage(speaker: speaker, text: text, kind: kind));
                }

                return;
            }

            Feed.Add(kind: kind, speaker: speaker, text: text, now: _clock.NowSeconds);
        }

        /// <summary>
        /// Applies queued tool events and messages, renders changed lines once per tick, fades lines, refreshes
        /// the status line and releases the keyboard after a close. Call once per frame.
        /// </summary>
        public void Tick()
        {
            if (_disposed) return;

            _ = _agents.ActiveRoleId;
            double now = _clock.NowSeconds;
            DrainMessages(now: now);
            DrainToolEvents();
            StartWaitingTurn();
            FlushDirtyLines();
            RefreshVisibility(now: now);
            PushStatus(now: now);
            if (_closeReleasePending)
            {
                _closeReleasePending = false;
                PublishInputState();
            }

            if (!_inputOpen && _holdTicks > 0)
            {
                _holdTicks--;
                PublishKeyboardHold();
            }
        }

        private void OnPlayerRoleChanged(string roleId)
        {
            if (_turn is { UsesSelectedRole: true } turn && turn.RoleId != roleId) turn.Stop();
        }

        /// <summary>Cancels the running turn without a feed line and detaches from the view and events.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _agents.ActiveRoleChanged -= OnPlayerRoleChanged;

            TurnState turn = _turn;
            _turn = null;
            turn?.Abandon();
            _disposed = true;
            StopCompaction();
            Feed.LineAdded -= HandleLineAdded;
            Feed.LineChanged -= HandleLineChanged;
            Feed.LineRemoved -= HandleLineRemoved;
            _view.Submitted -= Submit;
            _view.CloseRequested -= HandleCloseRequested;
            if (_view is IChatOverlayQuestionView questionView) questionView.InputFocusMoved -= CloseInput;
            if (_toolEvents != null)
            {
                _toolEvents.ToolCallStarted -= HandleToolStarted;
                _toolEvents.ToolCallCompleted -= HandleToolCompleted;
                _toolEvents.ToolCallFailed -= HandleToolFailed;
            }

            _inputOpen = false;
            _closeReleasePending = false;
            _holdTicks = 0;
            _preSendHooks.Clear();
            _waitingLines.Clear();
            PublishInputState();
            PublishKeyboardHold();
        }

        private bool OfferToPreSendHooks(ChatOverlayPlayerLine line)
        {
            PreSendHookRegistration[] hooks = _preSendHooks.ToArray();
            foreach (PreSendHookRegistration registration in hooks)
            {
                if (!registration.Active) continue;

                try
                {
                    if (registration.Hook.TryTake(line: line)) return true;
                }
                catch (Exception ex)
                {
                    // WHY skipped rather than rethrown: a broken hook must never swallow the player's line; the
                    // next hook, or the agent, still gets it.
                    _log.Error(message: $"[ChatOverlay] Pre-send hook {registration.Hook.GetType().Name} threw: {ex}",
                        tag: LogTag.Core);
                }
            }

            return false;
        }

        private IAskUserSession Questions => (_view as IChatOverlayQuestionView)?.Questions;

        /// <summary>Dismisses open questions while leaving the agent turn running.</summary>
        public bool TryDismissQuestion()
        {
            IAskUserSession questions = Questions;
            return questions?.TryDecline(batch: questions.Current) == true;
        }

        private void HandleCloseRequested()
        {
            if (!TryDismissQuestion()) CloseInput();
        }

        private void SendToModel(string text, string roleOverride, bool playerLineShown = false)
        {
            double now = _clock.NowSeconds;
            if (!_sender.IsAvailable)
            {
                if (!playerLineShown)
                    Feed.Add(kind: ChatFeedLineKind.Player, speaker: _options.PlayerSpeakerName, text: text, now: now);

                Feed.Add(kind: ChatFeedLineKind.Error, speaker: "", text: _options.ServiceUnavailableText, now: now);
                return;
            }

            if (!playerLineShown)
                Feed.Add(kind: ChatFeedLineKind.Player, speaker: _options.PlayerSpeakerName, text: text, now: now);

            bool usesSelectedRole = string.IsNullOrWhiteSpace(value: roleOverride);
            string roleId = usesSelectedRole ? _agents.ActiveRoleId : roleOverride.Trim();
            if (IsTurnActive || _waitingLines.Count > 0)
            {
                // WHY no busy refusal: the line is the player's at once and never interrupts the running stream or
                // thinking; the running turn of this role takes it at its next step, anything else (a host turn,
                // another chat's turn, lines already waiting) lets it wait for the slot.
                TurnState running = _turn;
                if (_waitingLines.Count == 0 && running?.Inbox != null &&
                    string.Equals(a: running.RoleId, b: roleId, comparisonType: StringComparison.Ordinal) &&
                    running.Inbox.TryPost(text: text))
                    return;

                _waitingLines.Add(item: new WaitingLine(text: text, roleId: roleId, usesSelectedRole: usesSelectedRole));
                return;
            }

            StartPlayerTurn(text: text, roleId: roleId, now: now, usesSelectedRole: usesSelectedRole);
        }

        private void StartPlayerTurn(string text, string roleId, double now, bool usesSelectedRole)
        {
            TurnState turn = new(owner: this, roleId: roleId, traceId: Guid.NewGuid().ToString(format: "N"))
                { Inbox = new LlmTurnInbox(), UsesSelectedRole = usesSelectedRole };
            _turn = turn;
            Status.BeginTurn(now: now);
            PushStatus(now: now);

            ChatOverlayTurnRequest request = new()
            {
                Text = text,
                RoleId = roleId,
                TraceId = turn.TraceId,
                StreamingOverride = _options.EnableStreaming ? (bool?)null : false,
                Inbox = turn.Inbox,
                Questions = Questions
            };

            try
            {
                turn.AttachHandle(handle: _sender.Send(request: request, observer: turn));
            }
            catch (Exception ex)
            {
                _log.Error(message: $"[ChatOverlay] The turn sender threw: {ex}", tag: LogTag.Llm);
                turn.OnFailed(failure: new ChatOverlayTurnFailure(kind: ChatOverlayTurnFailureKind.Error,
                    message: LlmErrorPresentation.ToUserMessage(exception: ex), errorCode: LlmErrorCode.ProviderError,
                    exception: ex));
            }
        }

        private void EndTurn(TurnState turn, ChatOverlayTurnFailure? failure)
        {
            if (!ReferenceEquals(objA: _turn, objB: turn)) return;

            _turn = null;
            double now = _clock.NowSeconds;
            LlmTurnInbox inbox = turn.Inbox;
            if (inbox != null)
            {
                inbox.Close();
                // WHY only after an answer: the model never saw these lines, so they become a turn of their own. A
                // stopped or failed turn leaves them in the inbox, where the orchestrator records them in the history
                // for the next turn the player starts - the dialog does not go on by itself.
                if (!failure.HasValue)
                {
                    IReadOnlyList<string> leftover = inbox.TakeUndelivered();
                    for (int i = leftover.Count - 1; i >= 0; i--)
                        _waitingLines.Insert(index: 0,
                            item: new WaitingLine(text: leftover[index: i], roleId: turn.RoleId,
                                usesSelectedRole: turn.UsesSelectedRole));
                }
            }

            if (failure.HasValue)
            {
                ChatOverlayTurnFailure value = failure.Value;
                switch (value.Kind)
                {
                    case ChatOverlayTurnFailureKind.Cancelled:
                        string stopped = StoppedLine(note: turn.StopNote);
                        if (!string.IsNullOrEmpty(value: stopped))
                            Feed.Add(kind: ChatFeedLineKind.System, speaker: "", text: stopped, now: now);

                        break;
                    default:
                        Feed.Add(kind: ChatFeedLineKind.Error, speaker: "",
                            text: (_options.ErrorPrefix ?? "") + value.Message, now: now);
                        break;
                }
            }

            Status.EndTurn();
            PushStatus(now: now);
        }

        private void HandleLineAdded(ChatFeedLine line)
        {
            _view.AddLine(line: line);
            _shownVisible[key: line.Id] = true;
        }

        private void HandleLineChanged(ChatFeedLine line)
        {
            _dirtyLines.Add(item: line);
        }

        private void HandleLineRemoved(ChatFeedLine line)
        {
            _dirtyLines.Remove(item: line);
            _shownVisible.Remove(key: line.Id);
            _view.RemoveLine(line: line);
        }

        private void FlushDirtyLines()
        {
            if (_dirtyLines.Count == 0) return;

            _dirtyScratch.Clear();
            _dirtyScratch.AddRange(collection: _dirtyLines);
            _dirtyLines.Clear();
            foreach (ChatFeedLine line in _dirtyScratch)
                if (!line.IsRemoved)
                    _view.UpdateLine(line: line);

            _dirtyScratch.Clear();
        }

        private void RefreshVisibility(double now)
        {
            IReadOnlyList<ChatFeedLine> lines = Feed.Lines;
            for (int i = 0; i < lines.Count; i++)
            {
                ChatFeedLine line = lines[index: i];
                bool visible = ChatFeedVisibility.IsVisible(line: line, now: now, inputOpen: _inputOpen,
                    fadeDelaySeconds: _options.FadeDelaySeconds);
                if (!_shownVisible.TryGetValue(key: line.Id, value: out bool shown) || shown != visible)
                {
                    _shownVisible[key: line.Id] = visible;
                    _view.SetLineVisible(line: line, visible: visible);
                }
            }
        }

        private void PushStatus(double now)
        {
            int second = Status.ElapsedSeconds(now: now);
            if (Status.Version == _pushedStatusVersion && second == _pushedStatusSecond) return;

            _pushedStatusVersion = Status.Version;
            _pushedStatusSecond = second;
            string text = Status.Format(now: now);
            if (string.Equals(a: text, b: _pushedStatusText, comparisonType: StringComparison.Ordinal)) return;

            _pushedStatusText = text;
            _view.SetStatus(kind: Status.Kind, text: text);
        }

        private void PublishKeyboardHold()
        {
            bool holds = HoldsKeyboard;
            if (holds == _publishedHold) return;

            _publishedHold = holds;
            try
            {
                KeyboardHoldChanged?.Invoke(obj: holds);
            }
            catch (Exception ex)
            {
                _log.Error(message: $"[ChatOverlay] KeyboardHoldChanged handler threw: {ex}", tag: LogTag.Core);
            }
        }

        private void PublishInputState()
        {
            bool open = IsInputOpen;
            if (open == _publishedOpen) return;

            _publishedOpen = open;
            try
            {
                InputOpenChanged?.Invoke(obj: open);
            }
            catch (Exception ex)
            {
                _log.Error(message: $"[ChatOverlay] InputOpenChanged handler threw: {ex}", tag: LogTag.Core);
            }
        }

        private void HandleToolStarted(LlmToolCallStarted evt)
        {
            QueueToolEvent(evt: new PendingToolEvent(phase: ToolPhase.Started, traceId: evt.TraceId,
                toolName: evt.ToolName));
        }

        private void HandleToolCompleted(LlmToolCallCompleted evt)
        {
            QueueToolEvent(evt: new PendingToolEvent(phase: ToolPhase.Completed, traceId: evt.TraceId,
                toolName: evt.ToolName));
        }

        private void HandleToolFailed(LlmToolCallFailed evt)
        {
            QueueToolEvent(evt: new PendingToolEvent(phase: ToolPhase.Failed, traceId: evt.TraceId,
                toolName: evt.ToolName));
        }

        private void QueueToolEvent(PendingToolEvent evt)
        {
            lock (_queueGate)
            {
                _pendingToolEvents.Add(item: evt);
            }
        }

        private void DrainToolEvents()
        {
            lock (_queueGate)
            {
                if (_pendingToolEvents.Count == 0) return;

                _drainedToolEvents.AddRange(collection: _pendingToolEvents);
                _pendingToolEvents.Clear();
            }

            foreach (PendingToolEvent evt in _drainedToolEvents)
            {
                TurnState turn = _turn;
                if (turn == null || !turn.Owns(traceId: evt.TraceId)) continue;

                switch (evt.Phase)
                {
                    case ToolPhase.Started:
                        Status.ToolStarted(toolName: evt.ToolName);
                        break;
                    case ToolPhase.Completed:
                        Status.ToolCompleted(toolName: evt.ToolName);
                        break;
                    default:
                        Status.ToolFailed(toolName: evt.ToolName);
                        break;
                }
            }

            _drainedToolEvents.Clear();
        }

        private void DrainMessages(double now)
        {
            lock (_queueGate)
            {
                if (_pendingMessages.Count == 0) return;

                _drainedMessages.AddRange(collection: _pendingMessages);
                _pendingMessages.Clear();
            }

            foreach (PendingMessage message in _drainedMessages)
                Feed.Add(kind: message.Kind, speaker: message.Speaker, text: message.Text, now: now);

            _drainedMessages.Clear();
        }

        private string AssistantSpeaker(string roleId)
        {
            return (_options.AssistantSpeakerName ?? "").Replace(oldValue: "{role}", newValue: roleId ?? "");
        }

        private static bool IsFailureChunk(LlmStreamChunk chunk)
        {
            return !string.IsNullOrEmpty(value: chunk.Error) || chunk.ErrorCode != LlmErrorCode.None;
        }

        private enum ToolPhase
        {
            Started,
            Completed,
            Failed
        }

        private readonly struct PendingToolEvent
        {
            public PendingToolEvent(ToolPhase phase, string traceId, string toolName)
            {
                Phase = phase;
                TraceId = traceId ?? "";
                ToolName = toolName ?? "";
            }

            public ToolPhase Phase { get; }

            public string TraceId { get; }

            public string ToolName { get; }
        }

        private sealed class PreSendHookRegistration : IDisposable
        {
            private ChatOverlayController _owner;

            public PreSendHookRegistration(ChatOverlayController owner, IChatOverlayPreSendHook hook)
            {
                _owner = owner;
                Hook = hook;
            }

            public IChatOverlayPreSendHook Hook { get; }

            public bool Active => _owner != null;

            public void Dispose()
            {
                ChatOverlayController owner = _owner;
                _owner = null;
                owner?._preSendHooks.Remove(item: this);
            }
        }

        private readonly struct WaitingLine
        {
            public WaitingLine(string text, string roleId, bool usesSelectedRole)
            {
                Text = text ?? "";
                RoleId = roleId ?? "";
                UsesSelectedRole = usesSelectedRole;
            }

            public string Text { get; }

            public string RoleId { get; }
            public bool UsesSelectedRole { get; }
        }

        private readonly struct PendingMessage
        {
            public PendingMessage(string speaker, string text, ChatFeedLineKind kind)
            {
                Speaker = speaker ?? "";
                Text = text ?? "";
                Kind = kind;
            }

            public string Speaker { get; }

            public string Text { get; }

            public ChatFeedLineKind Kind { get; }
        }

        /// <summary>Ends a host turn without a feed line; the host reports the outcome itself.</summary>
        private void EndHostTurn(TurnState turn)
        {
            if (!ReferenceEquals(objA: _turn, objB: turn)) return;

            turn.Abandon();
            EndTurn(turn: turn, failure: null);
        }

        /// <summary>
        /// Feeds a host turn's progress into its turn state. Unless the host asked for the answer, text becomes a
        /// progress hint, so the status line moves and the feed stays quiet. Reports the end exactly once.
        /// </summary>
        private sealed class HostTurnObserver : IChatOverlayTurnObserver, IChatOverlayUnfinishedWorkObserver
        {
            private static readonly LlmStreamChunk ProgressOnly = new() { GenerationInProgress = true };

            private readonly ChatOverlayController _owner;
            private readonly TurnState _turn;
            private readonly ChatOverlayHostTurnRequest _request;
            private readonly ThinkBlockStreamFilter _think = new(allowOrphanClose: false);
            private readonly StringBuilder _answer = new();
            private bool _ended;

            public HostTurnObserver(ChatOverlayController owner, TurnState turn, ChatOverlayHostTurnRequest request)
            {
                _owner = owner;
                _turn = turn;
                _request = request;
            }

            public void OnChunk(LlmStreamChunk chunk)
            {
                if (_ended || chunk == null) return;

                if (IsFailureChunk(chunk: chunk))
                {
                    Finish(failure: ChatOverlayTurnFailure.FromErrorCode(
                        errorCode: chunk.ErrorCode == LlmErrorCode.None ? LlmErrorCode.ProviderError : chunk.ErrorCode,
                        retryAfterSeconds: chunk.RetryAfterSeconds));
                    return;
                }

                if (!string.IsNullOrEmpty(value: chunk.Text))
                    KeepAnswer(visible: _think.ProcessChunk(chunk: chunk.Text));

                _turn.OnChunk(chunk: _request.ShowAnswer || string.IsNullOrEmpty(value: chunk.Text)
                    ? chunk
                    : ProgressOnly);
            }

            private void KeepAnswer(string visible)
            {
                if (string.IsNullOrEmpty(value: visible)) return;
                if (_request.MaximumAnswerCharacters <= 0)
                {
                    _answer.Append(value: visible);
                    return;
                }

                int room = _request.MaximumAnswerCharacters - _answer.Length;
                if (room <= 0) return;

                _answer.Append(value: visible.Length <= room
                    ? visible
                    : visible.Substring(startIndex: 0, length: room));
            }

            public void OnUnfinishedWork(IReadOnlyList<string> rows)
            {
                if (!_ended && _request.ShowAnswer) _turn?.OnUnfinishedWork(rows: rows);
            }

            public void OnCompleted()
            {
                if (_ended) return;

                bool answered = false;
                if (_request.ShowAnswer && ReferenceEquals(objA: _owner._turn, objB: _turn))
                {
                    _turn.OnCompleted();
                    answered = true;
                }

                Finish(failure: null, answered: answered);
            }

            public void OnFailed(ChatOverlayTurnFailure failure)
            {
                Finish(failure: failure);
            }

            private void Finish(ChatOverlayTurnFailure? failure, bool answered = false)
            {
                if (_ended) return;

                _ended = true;
                bool stillCurrent = ReferenceEquals(objA: _owner._turn, objB: _turn);
                ChatOverlayHostTurnResult result;
                if (!stillCurrent && !answered)
                {
                    result = new ChatOverlayHostTurnResult(end: ChatOverlayHostTurnEnd.Cancelled,
                        message: _owner._options.StoppedText, errorCode: LlmErrorCode.Cancelled);
                }
                else if (failure.HasValue)
                {
                    ChatOverlayTurnFailure value = failure.Value;
                    ChatOverlayHostTurnEnd end = value.Kind switch
                    {
                        ChatOverlayTurnFailureKind.Cancelled => ChatOverlayHostTurnEnd.Cancelled,
                        ChatOverlayTurnFailureKind.Timeout => ChatOverlayHostTurnEnd.TimedOut,
                        _ => ChatOverlayHostTurnEnd.Failed
                    };
                    result = new ChatOverlayHostTurnResult(end: end, message: value.Message,
                        errorCode: value.ErrorCode);
                }
                else
                {
                    KeepAnswer(visible: _think.Flush());
                    result = new ChatOverlayHostTurnResult(end: ChatOverlayHostTurnEnd.Completed, message: "",
                        errorCode: LlmErrorCode.None,
                        answer: _answer.ToString());
                }

                _owner.EndHostTurn(turn: _turn);
                try
                {
                    _request.Ended?.Invoke(obj: result);
                }
                catch (Exception ex)
                {
                    _owner._log.Error(message: $"[ChatOverlay] A host turn's end callback threw: {ex}",
                        tag: LogTag.Core);
                }
            }
        }

        /// <summary>One turn's observer; callbacks for a turn that is no longer current are ignored.</summary>
        private sealed class TurnState : IChatOverlayTurnObserver, IChatOverlayUnfinishedWorkObserver
        {
            private IReadOnlyList<string> _unfinishedWork;
            private readonly ChatOverlayController _owner;
            private readonly ThinkBlockStreamFilter _think = new(allowOrphanClose: false);
            private IChatOverlayTurn _handle;
            private ChatFeedLine _line;
            private bool _anyVisibleText;
            private bool _ended;
            private string _heldToolSummary;
            private bool _heldToolSummaryFailed;

            public TurnState(ChatOverlayController owner, string roleId, string traceId)
            {
                _owner = owner;
                RoleId = roleId;
                TraceId = traceId;
            }

            public string RoleId { get; }
            public bool UsesSelectedRole { get; set; }

            public string TraceId { get; }

            /// <summary>The player's lines for this turn; null for a host turn, which takes none.</summary>
            public LlmTurnInbox Inbox { get; set; }

            /// <summary>What the player's Stop did to the agent's background jobs; the Stopped line adds it.</summary>
            public string StopNote { get; set; } = "";

            private bool IsCurrent => !_ended && ReferenceEquals(objA: _owner._turn, objB: this);

            public bool Owns(string traceId)
            {
                return string.Equals(a: (traceId ?? "").Trim(), b: TraceId, comparisonType: StringComparison.Ordinal);
            }

            public void AttachHandle(IChatOverlayTurn handle)
            {
                _handle = handle;
                if (_ended) handle?.Cancel();
            }

            public void OnChunk(LlmStreamChunk chunk)
            {
                if (!IsCurrent || chunk == null) return;

                // WHY first: a tool's completion is queued until the tick, and the chunk after it (the next
                // response composing a tool call) must not be read against a tool that has already finished.
                _owner.DrainToolEvents();
                if (IsFailureChunk(chunk: chunk))
                {
                    AppendVisible(visible: _think.Flush(), startsNewMessage: false);
                    Finish(failure: ChatOverlayTurnFailure.FromErrorCode(
                        errorCode: chunk.ErrorCode == LlmErrorCode.None ? LlmErrorCode.ProviderError : chunk.ErrorCode,
                        retryAfterSeconds: chunk.RetryAfterSeconds));
                    _handle?.Cancel();
                    return;
                }

                _owner.Status.AddStreamedCharacters(characters: (chunk.Text?.Length ?? 0) +
                                                                (chunk.ReasoningText?.Length ?? 0));
                if (chunk.BufferedStreamingNoToolBinding)
                {
                    if (chunk.BufferedStreamingUseToolProgressHint) _owner.Status.MarkThinking();

                    return;
                }

                if (!string.IsNullOrEmpty(value: chunk.Text))
                {
                    if (TryHoldToolSummary(text: chunk.Text)) return;

                    AppendVisible(visible: _think.ProcessChunk(chunk: chunk.Text),
                        startsNewMessage: chunk.StartsNewMessage);
                }
                else if (!string.IsNullOrEmpty(value: chunk.ReasoningText) || chunk.GenerationInProgress)
                {
                    if (chunk.ComposingToolCharacters > 0)
                        _owner.Status.ToolComposing(toolName: chunk.ComposingToolName,
                            characters: chunk.ComposingToolCharacters);
                    else
                        _owner.Status.MarkThinking();
                }
            }

            public void OnUnfinishedWork(IReadOnlyList<string> rows) => _unfinishedWork = rows;

            public void OnCompleted()
            {
                if (!IsCurrent) return;

                AppendVisible(visible: _think.Flush(), startsNewMessage: false);
                ShowHeldToolSummary();
                if (!_anyVisibleText)
                    _owner.Feed.Add(kind: ChatFeedLineKind.System, speaker: "", text: _owner._options.NoResponseText,
                        now: _owner._clock.NowSeconds);

                if (_unfinishedWork != null)
                    foreach (string row in _unfinishedWork)
                        _owner.Feed.Add(kind: ChatFeedLineKind.System, speaker: "", text: row,
                            now: _owner._clock.NowSeconds);
                Finish(failure: null);
            }

            // WHY held to the end of the turn: the orchestrator writes this sentence before it reports how the
            // turn ended. When the turn then fails, the failure line alone tells the player what happened.
            private bool TryHoldToolSummary(string text)
            {
                if (_anyVisibleText || _line != null ||
                    !AiOrchestrator.IsToolOnlySummary(text: text, failed: out bool failed))
                    return false;

                _heldToolSummary = text;
                _heldToolSummaryFailed = failed;
                _owner._log.Info(message: $"[ChatOverlay] A turn of tool calls alone, kept out of the feed: {text}",
                    tag: LogTag.Llm);
                _owner.Status.MarkThinking();
                return true;
            }

            private void ShowHeldToolSummary()
            {
                if (_heldToolSummary == null) return;

                string sentence = _heldToolSummaryFailed
                    ? _owner._options.ToolOnlyFailedText
                    : _owner._options.ToolOnlyDoneText;
                AppendVisible(visible: string.IsNullOrEmpty(value: sentence) ? _heldToolSummary : sentence,
                    startsNewMessage: false);
                _heldToolSummary = null;
            }

            public void OnFailed(ChatOverlayTurnFailure failure)
            {
                if (!IsCurrent) return;

                AppendVisible(visible: _think.Flush(), startsNewMessage: false);
                Finish(failure: failure);
            }

            public void Stop()
            {
                if (!IsCurrent) return;

                Finish(failure: new ChatOverlayTurnFailure(kind: ChatOverlayTurnFailureKind.Cancelled,
                    message: _owner._options.StoppedText, errorCode: LlmErrorCode.Cancelled));
                _handle?.Cancel();
                try
                {
                    _owner._sender.StopAgent(roleId: RoleId);
                }
                catch (Exception ex)
                {
                    _owner._log.Warn(message: $"[ChatOverlay] StopAgent({RoleId}) threw: {ex.Message}",
                        tag: LogTag.Llm);
                }
            }

            public void Abandon()
            {
                _ended = true;
                CompleteLine();
                _handle?.Cancel();
            }

            private void AppendVisible(string visible, bool startsNewMessage)
            {
                if (string.IsNullOrEmpty(value: visible)) return;

                double now = _owner._clock.NowSeconds;
                if (startsNewMessage && _line != null) CompleteLine();

                if (_line == null || _line.IsRemoved)
                {
                    if (!_anyVisibleText)
                    {
                        visible = visible.TrimStart();
                        if (visible.Length == 0) return;
                    }

                    _line = _owner.Feed.BeginStreaming(kind: ChatFeedLineKind.Assistant,
                        speaker: _owner.AssistantSpeaker(roleId: RoleId), now: now);
                }

                _owner.Feed.Append(line: _line, text: visible, now: now);
                _anyVisibleText = true;
                _owner.Status.MarkAnswering();
            }

            private void CompleteLine()
            {
                if (_line != null)
                {
                    _owner.Feed.Complete(line: _line, now: _owner._clock.NowSeconds);
                    _line = null;
                }
            }

            private void Finish(ChatOverlayTurnFailure? failure)
            {
                CompleteLine();
                _ended = true;
                _owner.EndTurn(turn: this, failure: failure);
            }
        }
    }
}
