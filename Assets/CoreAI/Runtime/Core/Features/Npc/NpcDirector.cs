using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Logging;

namespace CoreAI.Ai.Npc
{
    /// <summary>The director's answer to one heard or asked line.</summary>
    public readonly struct NpcHearResult
    {
        /// <summary>Creates the answer.</summary>
        public NpcHearResult(NpcAddressDecision decision, long turnId, bool started)
        {
            Decision = decision;
            TurnId = turnId;
            Started = started;
        }

        /// <summary>Which NPC took the line, or why none did.</summary>
        public NpcAddressDecision Decision { get; }

        /// <summary>The turn that will answer; 0 when no NPC took the line.</summary>
        public long TurnId { get; }

        /// <summary>True when the turn started at once; false when it waits for a cooldown or a free slot.</summary>
        public bool Started { get; }

        /// <summary>True when an NPC took the line.</summary>
        public bool IsTaken => Decision.IsAddressed && TurnId > 0;
    }

    /// <summary>
    /// The NPCs of one world and the rules between them: who answers a heard line (exactly one NPC or none),
    /// per-NPC cooldowns, the world's calls-per-minute and concurrent-turn budgets, one in-flight turn per NPC
    /// (a newer line cancels the older), in-character fallback lines on failure, and the events quest rules
    /// react to. Call it from one thread at a time (the game thread). A turn's results are applied inside the
    /// director call that produced them or on the next <see cref="Tick"/>, never on a thread of their own, so
    /// <see cref="Tick"/> once per frame also starts turns whose cooldown passed and stops turns that ran out of
    /// time.
    /// </summary>
    public interface INpcDirector : IDisposable
    {
        /// <summary>Reserves admission for an agent turn with no speech output.</summary>
        bool TryBeginExternalTurn(NpcAgent agent) => true;

        /// <summary>Releases a matching reservation made by <see cref="TryBeginExternalTurn"/>.</summary>
        void EndExternalTurn() { }

        /// <summary>An NPC took a line; raised before its turn starts.</summary>
        event Action<NpcAddressed> NpcAddressed;

        /// <summary>An NPC spoke: a reply, a fallback line or a scripted line.</summary>
        event Action<NpcSaid> NpcSaid;

        /// <summary>A model turn ended, whatever the outcome.</summary>
        event Action<NpcTurnEnded> TurnEnded;

        /// <summary>A heard line no NPC took.</summary>
        event Action<NpcLineIgnored> LineIgnored;

        /// <summary>The NPCs, in the order they were added.</summary>
        IReadOnlyList<NpcAgent> Agents { get; }

        /// <summary>Model turns running now.</summary>
        int RunningTurnCount { get; }

        /// <summary>Adds an NPC; its persona id must be new to this director.</summary>
        NpcAgent Add(NpcAgentDefinition definition);

        /// <summary>Removes an NPC, cancelling its turn; false when the id is unknown.</summary>
        bool Remove(string npcId);

        /// <summary>Finds an NPC by id.</summary>
        bool TryGet(string npcId, out NpcAgent agent);

        /// <summary>Routes a heard line through the arbiter; at most one NPC answers it.</summary>
        NpcHearResult Hear(NpcHeardLine line);

        /// <summary>Sends a line straight to one NPC (a script or an interaction), skipping the addressing rules but not the budgets.</summary>
        NpcHearResult Ask(string npcId, NpcHeardLine line);

        /// <summary>Makes an NPC say a fixed line without the model; false when the id is unknown or the text empty.</summary>
        bool Say(string npcId, string text);

        /// <summary>Applies results from other threads, starts waiting turns and stops expired ones. Call once per frame.</summary>
        void Tick();
    }

    /// <summary>
    /// The default <see cref="INpcDirector"/>. Turns run through <see cref="IAiOrchestrationService"/> with the typed
    /// result path (a failed turn is data, never an exception and never provider text in front of a player).
    /// Engine-free and WebGL-safe: no threads, no blocking waits; the turn timeout is checked on <see cref="Tick"/>.
    /// </summary>
    public sealed class NpcDirector : INpcDirector
    {
        private const double MinutesWindowSeconds = 60d;
        private const double FailureLogIntervalSeconds = 10d;

        private readonly IAiOrchestrationService _orchestrator;
        private readonly INpcSpeechSink _sink;
        private readonly NpcDirectorOptions _options;
        private readonly INpcClock _clock;
        private readonly INpcAddressArbiter _arbiter;
        private readonly INpcLineOfSight _lineOfSight;
        private readonly INpcActorContextFactory _actors;
        private readonly INpcTurnPromptBuilder _prompts;
        private readonly ITextModerationFilter _moderation;
        private readonly ILog _log;
        private readonly List<NpcAgent> _agents = new();
        private readonly Dictionary<string, NpcAgent> _byId = new(comparer: StringComparer.Ordinal);
        private readonly Queue<double> _callStamps = new();
        private readonly object _queueGate = new();
        private readonly List<Action> _queued = new();
        private readonly List<Action> _drained = new();
        private long _nextTurnId;
        private int _running;
        private double _lastFailureLogAt = double.NegativeInfinity;
        private int _entryThreadId;
        private int _entryDepth;
        private bool _disposed;

        /// <summary>Creates a director. Only <paramref name="orchestrator"/> is required.</summary>
        public NpcDirector(
            IAiOrchestrationService orchestrator,
            INpcSpeechSink sink = null,
            NpcDirectorOptions options = null,
            INpcClock clock = null,
            INpcAddressArbiter arbiter = null,
            INpcLineOfSight lineOfSight = null,
            INpcActorContextFactory actors = null,
            INpcTurnPromptBuilder prompts = null,
            ITextModerationFilter moderation = null,
            ILog log = null)
        {
            _orchestrator = orchestrator ?? throw new ArgumentNullException(paramName: nameof(orchestrator));
            _sink = sink ?? new CompositeNpcSpeechSink();
            _options = options ?? new NpcDirectorOptions();
            _clock = clock ?? new StopwatchNpcClock();
            _arbiter = arbiter ?? new NpcAddressArbiter();
            _lineOfSight = lineOfSight ?? OpenNpcLineOfSight.Instance;
            _actors = actors ?? new NpcActorContextFactory();
            _prompts = prompts ?? new NpcTurnPromptBuilder();
            _moderation = moderation ?? PassThroughTextModerationFilter.Instance;
            _log = log ?? NullLog.Instance;
        }

        /// <inheritdoc />
        public event Action<NpcAddressed> NpcAddressed;

        /// <inheritdoc />
        public event Action<NpcSaid> NpcSaid;

        /// <inheritdoc />
        public event Action<NpcTurnEnded> TurnEnded;

        /// <inheritdoc />
        public event Action<NpcLineIgnored> LineIgnored;

        /// <summary>The options this director was built with.</summary>
        public NpcDirectorOptions Options => _options;

        /// <summary>The speech sink every line goes to.</summary>
        public INpcSpeechSink Sink => _sink;

        /// <inheritdoc />
        public IReadOnlyList<NpcAgent> Agents => _agents;

        /// <inheritdoc />
        public int RunningTurnCount => _running;

        /// <inheritdoc />
        public bool TryBeginExternalTurn(NpcAgent agent)
        {
            double now = _clock.NowSeconds;
            if (_disposed || agent.IsRemoved || now - agent.LastTurnStartedAt < agent.Budget.CooldownSeconds ||
                (_options.MaxConcurrentTurns > 0 && _running >= _options.MaxConcurrentTurns) || !TryTakeCall(now: now))
                return false;

            _running++;
            agent.LastTurnStartedAt = now;
            return true;
        }

        /// <inheritdoc />
        public void EndExternalTurn() => _running--;

        /// <summary>Model calls started inside the current one-minute window.</summary>
        public int CallsInLastMinute
        {
            get
            {
                PruneCallStamps(now: _clock.NowSeconds);
                return _callStamps.Count;
            }
        }

        /// <inheritdoc />
        public NpcAgent Add(NpcAgentDefinition definition)
        {
            ThrowIfDisposed();
            NpcAgent agent = new(definition: definition, defaultSourceTag: _options.SourceTag);
            if (_byId.ContainsKey(key: agent.Id))
                throw new InvalidOperationException(message: $"An NPC with id '{agent.Id}' already exists.");

            if (_options.MaxAgents > 0 && _agents.Count >= _options.MaxAgents)
                throw new InvalidOperationException(
                    message:
                    $"The NPC capacity of {_options.MaxAgents} is reached; remove an NPC before adding another.");

            _agents.Add(item: agent);
            _byId.Add(key: agent.Id, value: agent);
            return agent;
        }

        /// <inheritdoc />
        public bool Remove(string npcId)
        {
            using EntryScope entry = Enter();
            if (_disposed || !_byId.TryGetValue(key: (npcId ?? "").Trim(), value: out NpcAgent agent)) return false;

            _byId.Remove(key: agent.Id);
            _agents.Remove(item: agent);
            agent.IsRemoved = true;
            DropPending(agent: agent, outcome: NpcTurnOutcome.Cancelled);
            if (agent.ActiveRun != null)
                CancelRun(run: agent.ActiveRun, outcome: NpcTurnOutcome.Cancelled, raiseEnded: true);

            StartWaitingTurns();
            return true;
        }

        /// <inheritdoc />
        public bool TryGet(string npcId, out NpcAgent agent)
        {
            return _byId.TryGetValue(key: (npcId ?? "").Trim(), value: out agent);
        }

        /// <inheritdoc />
        public NpcHearResult Hear(NpcHeardLine line)
        {
            using EntryScope entry = Enter();
            if (_disposed)
                return Ignore(line: line, decision: NpcAddressDecision.Ignored(reason: NpcIgnoreReason.Disposed));

            double now = _clock.NowSeconds;
            List<NpcAddressCandidate> candidates = new(capacity: _agents.Count);
            foreach (NpcAgent agent in _agents)
            {
                if (line?.CanAddressNpc?.Invoke(obj: agent.Id) == false) continue;
                candidates.Add(item: new NpcAddressCandidate(npcId: agent.Id, names: agent.Names,
                    rules: agent.Addressing, position: agent.Position,
                    conversationPartnerId: agent.ConversationPartnerId,
                    conversationAtSeconds: agent.ConversationAtSeconds));
            }

            NpcAddressDecision decision = _arbiter.Decide(line: line, candidates: candidates, nowSeconds: now,
                lineOfSight: _lineOfSight);
            if (!decision.IsAddressed || !_byId.TryGetValue(key: decision.NpcId, value: out NpcAgent chosen))
                return Ignore(line: line, decision: decision.IsAddressed
                    ? NpcAddressDecision.Ignored(reason: NpcIgnoreReason.UnknownNpc, npcId: decision.NpcId)
                    : decision);

            return Accept(agent: chosen, line: line, decision: decision);
        }

        /// <inheritdoc />
        public NpcHearResult Ask(string npcId, NpcHeardLine line)
        {
            using EntryScope entry = Enter();
            if (_disposed)
                return Ignore(line: line, decision: NpcAddressDecision.Ignored(reason: NpcIgnoreReason.Disposed));

            if (line == null || string.IsNullOrWhiteSpace(value: line.Text))
                return Ignore(line: line,
                    decision: NpcAddressDecision.Ignored(reason: NpcIgnoreReason.EmptyLine, npcId: npcId));

            if (!_byId.TryGetValue(key: (npcId ?? "").Trim(), value: out NpcAgent agent))
                return Ignore(line: line,
                    decision: NpcAddressDecision.Ignored(reason: NpcIgnoreReason.UnknownNpc, npcId: npcId));

            return Accept(agent: agent, line: line,
                decision: NpcAddressDecision.Addressed(npcId: agent.Id, reason: NpcAddressReason.Interaction));
        }

        /// <inheritdoc />
        public bool Say(string npcId, string text)
        {
            using EntryScope entry = Enter();
            if (_disposed || !_byId.TryGetValue(key: (npcId ?? "").Trim(), value: out NpcAgent agent)) return false;

            string line = NpcText.CleanReply(raw: text, npcName: agent.Name,
                maxCharacters: agent.Budget.MaxReplyCharacters);
            if (line.Length == 0) return false;

            NpcSpeech speech = new(npcId: agent.Id, npcName: agent.Name, speakerId: "", speakerName: "", turnId: 0,
                originTag: agent.OriginTag);
            _sink.SpeechCompleted(speech: speech, text: line, isFallback: false);
            Raise(handler: NpcSaid,
                value: new NpcSaid(npcId: agent.Id, npcName: agent.Name, speakerId: "", speakerName: "", text: line,
                    isFallback: false, isScripted: true, turnId: 0, originTag: agent.OriginTag));
            return true;
        }

        /// <inheritdoc />
        public void Tick()
        {
            using EntryScope entry = Enter();
            if (_disposed) return;

            DrainQueued();
            double now = _clock.NowSeconds;
            if (_options.TurnTimeoutSeconds > 0d && _running > 0)
            {
                List<NpcTurnRun> expired = null;
                foreach (NpcAgent agent in _agents)
                {
                    NpcTurnRun run = agent.ActiveRun;
                    if (run != null && !run.Ended && now - run.LastProgressAt > _options.TurnTimeoutSeconds)
                        (expired ??= new List<NpcTurnRun>()).Add(item: run);
                }

                if (expired != null)
                    foreach (NpcTurnRun run in expired)
                    {
                        CancelRun(run: run, outcome: NpcTurnOutcome.FallbackLine, raiseEnded: false);
                        SpeakFallback(agent: run.Agent, pending: run.Pending, speech: run.Speech,
                            failure: LlmErrorCode.Timeout, persona: run.Persona);
                    }
            }

            StartWaitingTurns();
        }

        /// <summary>Cancels every turn and forgets every NPC.</summary>
        public void Dispose()
        {
            using EntryScope entry = Enter();
            if (_disposed) return;

            foreach (NpcAgent agent in _agents.ToArray())
            {
                agent.IsRemoved = true;
                DropPending(agent: agent, outcome: NpcTurnOutcome.Cancelled);
                if (agent.ActiveRun != null)
                    CancelRun(run: agent.ActiveRun, outcome: NpcTurnOutcome.Cancelled, raiseEnded: true);
            }

            _disposed = true;
            _agents.Clear();
            _byId.Clear();
            lock (_queueGate)
            {
                _queued.Clear();
            }
        }

        private NpcHearResult Accept(NpcAgent agent, NpcHeardLine line, NpcAddressDecision decision)
        {
            NpcAgentDefinition configuration = agent.CaptureTurnConfiguration();
            string text = NpcText.Clamp(text: (line.Text ?? "").Trim(), maxCharacters: agent.Budget.MaxHeardCharacters);
            long turnId = ++_nextTurnId;
            double now = _clock.NowSeconds;
            Raise(handler: NpcAddressed, value: new NpcAddressed(npcId: agent.Id, npcName: agent.Name,
                speakerId: line.SpeakerId, speakerName: line.EffectiveSpeakerName,
                text: text, reason: decision.Reason, turnId: turnId, originTag: agent.OriginTag));
            if (agent.IsRemoved || _disposed) return new NpcHearResult(decision: decision, turnId: 0, started: false);

            if (agent.ActiveRun != null)
                CancelRun(run: agent.ActiveRun, outcome: NpcTurnOutcome.Superseded, raiseEnded: true);

            DropPending(agent: agent, outcome: NpcTurnOutcome.Superseded);
            NpcPendingTurn pending = new(line: line, text: text, turnId: turnId, reason: decision.Reason,
                requestedAt: now, configuration: configuration);
            if (!_moderation.TryFilter(text: text, direction: TextModerationDirection.Input,
                    filtered: out string filtered))
            {
                NpcSpeech refused = SpeechFor(agent: agent, pending: pending);
                _sink.SpeechStarted(speech: refused);
                SpeakFallback(agent: agent, pending: pending, speech: refused, failure: LlmErrorCode.InvalidRequest);
                return new NpcHearResult(decision: decision, turnId: turnId, started: true);
            }

            pending.Text = filtered ?? "";
            agent.Pending = pending;
            bool started = TryStart(agent: agent, now: now);
            if (started) StartWaitingTurns();

            return new NpcHearResult(decision: decision, turnId: turnId, started: started);
        }

        private NpcHearResult Ignore(NpcHeardLine line, NpcAddressDecision decision)
        {
            Raise(handler: LineIgnored,
                value: new NpcLineIgnored(speakerId: line?.SpeakerId, text: line?.Text, reason: decision.IgnoreReason,
                    npcId: decision.NpcId));
            return new NpcHearResult(decision: decision, turnId: 0, started: false);
        }

        private bool TryStart(NpcAgent agent, double now)
        {
            NpcPendingTurn pending = agent.Pending;
            if (pending == null || agent.ActiveRun != null || agent.IsRemoved || _disposed) return false;

            if (now - agent.LastTurnStartedAt < (pending.Configuration?.Budget ?? agent.Budget).CooldownSeconds)
                return false;

            if (_options.MaxConcurrentTurns > 0 && _running >= _options.MaxConcurrentTurns) return false;

            agent.Pending = null;
            agent.LastTurnStartedAt = now;
            NpcSpeech speech = SpeechFor(agent: agent, pending: pending);
            if (!TryTakeCall(now: now))
            {
                if (_options.WhenBudgetExceeded == NpcBudgetExceededBehavior.Silence)
                {
                    Raise(handler: TurnEnded, value: new NpcTurnEnded(npcId: agent.Id, turnId: pending.TurnId,
                        outcome: NpcTurnOutcome.Cancelled, text: "",
                        errorCode: LlmErrorCode.QuotaExceeded));
                    return true;
                }

                _sink.SpeechStarted(speech: speech);
                SpeakFallback(agent: agent, pending: pending, speech: speech, failure: LlmErrorCode.QuotaExceeded);
                return true;
            }

            AiTaskRequest request;
            try
            {
                request = BuildRequest(agent: agent.WithTurnConfiguration(configuration: pending.Configuration), pending: pending);
            }
            catch (Exception ex)
            {
                LogFailure(
                    message: $"[Npc] Building the turn of '{agent.Id}' failed: {ex.GetType().Name}: {ex.Message}");
                _sink.SpeechStarted(speech: speech);
                SpeakFallback(agent: agent, pending: pending, speech: speech, failure: LlmErrorCode.InvalidRequest);
                return true;
            }

            // WHY never disposed: a source with no timer and no wait handle needs no disposal, and disposing it
            // from the turn's own completion could run inside its Cancel() callbacks (a supersede that the
            // orchestrator observes synchronously). Dispose cancels every running turn explicitly instead.
            CancellationTokenSource cancellation = new();
            request.CallerCancellationToken = cancellation.Token;
            NpcTurnRun run = new(agent: agent, pending: pending, speech: speech, cancellation: cancellation,
                startedAt: now);
            agent.ActiveRun = run;
            _running++;
            _sink.SpeechStarted(speech: speech);
            _ = ExecuteAsync(run: run, request: request);
            return true;
        }

        private void StartWaitingTurns()
        {
            if (_disposed) return;

            double now = _clock.NowSeconds;
            List<NpcAgent> waiting = null;
            foreach (NpcAgent agent in _agents)
                if (agent.Pending != null && agent.ActiveRun == null)
                    (waiting ??= new List<NpcAgent>()).Add(item: agent);

            if (waiting == null) return;

            waiting.Sort((a, b) => a.Pending.RequestedAt.CompareTo(value: b.Pending.RequestedAt));
            foreach (NpcAgent agent in waiting)
            {
                if (_options.MaxConcurrentTurns > 0 && _running >= _options.MaxConcurrentTurns) return;

                TryStart(agent: agent, now: now);
            }
        }

        private AiTaskRequest BuildRequest(NpcAgent agent, NpcPendingTurn pending)
        {
            AiTaskRequest request = new()
            {
                RoleId = agent.Persona.EffectiveRoleId,
                RoutingProfileId = (agent.Persona.RoutingProfileId ?? "").Trim(),
                RequestSystemInstructions = _prompts.BuildInstructions(agent: agent, line: pending.Line),
                Hint = _prompts.BuildUserLine(agent: agent, line: pending.Line, text: pending.Text),
                Priority = agent.Budget.QueuePriority,
                MaxOutputTokens = agent.Budget.MaxOutputTokens > 0 ? agent.Budget.MaxOutputTokens : (int?)null,
                CancellationScope = NpcMemoryScopes.CancellationScopeFor(npcId: agent.Id),
                SourceTag = agent.SourceTag,
                ActorContext = _actors.CreateTurnActor(agent: agent, line: pending.Line),
                TraceId = "npc-" + agent.Id + "-" + pending.TurnId
            };
            return agent.PrepareRequest?.Invoke(arg1: request, arg2: pending.Line) ?? request;
        }

        private async Task ExecuteAsync(NpcTurnRun run, AiTaskRequest request)
        {
            CancellationToken token = run.Cancellation.Token;
            StringBuilder text = new(capacity: 128);
            LlmErrorCode failure = LlmErrorCode.None;
            bool cancelled = false;
            try
            {
                if (!_options.UseStreaming && _orchestrator is IAiTaskResultService typed && typed.SupportsTaskResults)
                {
                    LlmCompletionResult result =
                        await typed.RunTaskResultAsync(task: request, cancellationToken: token);
                    if (result == null)
                        failure = LlmErrorCode.EmptyResponse;
                    else if (!result.Ok)
                        failure = result.ErrorCode == LlmErrorCode.None ? LlmErrorCode.ProviderError : result.ErrorCode;
                    else
                    {
                        text.Append(value: result.Content ?? "");
                        run.MarkProgress(now: _clock.NowSeconds);
                    }
                }
                else
                {
                    await foreach (LlmStreamChunk chunk in _orchestrator.RunStreamingAsync(task: request,
                                       cancellationToken: token))
                    {
                        if (chunk == null) continue;

                        run.MarkProgress(now: _clock.NowSeconds);
                        if (LlmTurnFailure.IsFailure(chunk: chunk))
                        {
                            failure = chunk.ErrorCode == LlmErrorCode.None
                                ? LlmErrorCode.ProviderError
                                : chunk.ErrorCode;
                            break;
                        }

                        if (!string.IsNullOrEmpty(value: chunk.Text))
                        {
                            if (chunk.StartsNewMessage && text.Length > 0) text.Append(value: ' ');

                            text.Append(value: chunk.Text);
                            string soFar = text.ToString();
                            Dispatch(() => OnGrew(run: run, textSoFar: soFar));
                        }

                        if (chunk.IsDone) break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                failure = ex is LlmRequestFailedException typedFailure
                    ? typedFailure.ErrorCode
                    : LlmErrorCode.ProviderError;
                string reason = ex.GetType().Name;
                Dispatch(() => LogFailure(message: $"[Npc] The turn of '{run.Agent.Id}' threw {reason} ({failure})."));
            }

            if (failure == LlmErrorCode.Cancelled || token.IsCancellationRequested) cancelled = true;

            string final = text.ToString();
            LlmErrorCode code = failure;
            bool wasCancelled = cancelled;
            Dispatch(() => OnFinished(run: run, raw: final, failure: code, cancelled: wasCancelled));
        }

        private void OnGrew(NpcTurnRun run, string textSoFar)
        {
            if (run.Ended || _disposed) return;

            string shown = NpcText.CleanReply(raw: textSoFar, npcName: run.Agent.Name,
                maxCharacters: run.MaxReplyCharacters);
            if (shown.Length > 0) _sink.SpeechGrew(speech: run.Speech, textSoFar: shown);
        }

        private void OnFinished(NpcTurnRun run, string raw, LlmErrorCode failure, bool cancelled)
        {
            if (run.Ended || _disposed) return;

            NpcAgent agent = run.Agent;
            if (cancelled)
            {
                CancelRun(run: run, outcome: NpcTurnOutcome.Cancelled, raiseEnded: true);
                StartWaitingTurns();
                return;
            }

            EndRun(run: run);
            string reply = failure == LlmErrorCode.None
                ? NpcText.CleanReply(raw: raw, npcName: agent.Name, maxCharacters: run.MaxReplyCharacters)
                : "";
            if (failure == LlmErrorCode.None && reply.Length == 0) failure = LlmErrorCode.EmptyResponse;

            if (failure == LlmErrorCode.None &&
                (!_moderation.TryFilter(text: reply, direction: TextModerationDirection.Output, filtered: out reply) ||
                 string.IsNullOrWhiteSpace(value: reply)))
                failure = LlmErrorCode.InvalidRequest;

            if (failure != LlmErrorCode.None)
            {
                LogFailure(message: $"[Npc] The turn of '{agent.Id}' failed ({failure}); a fallback line was spoken.");
                SpeakFallback(agent: agent, pending: run.Pending, speech: run.Speech, failure: failure,
                    persona: run.Persona);
            }
            else
            {
                Speak(agent: agent, pending: run.Pending, speech: run.Speech, text: reply.Trim(), isFallback: false,
                    failure: LlmErrorCode.None);
            }

            StartWaitingTurns();
        }

        private void SpeakFallback(NpcAgent agent, NpcPendingTurn pending, NpcSpeech speech, LlmErrorCode failure,
            NpcPersona persona = null)
        {
            Speak(agent: agent, pending: pending, speech: speech,
                text: agent.NextFallbackLine(options: _options, persona: persona ?? pending.Configuration?.Persona),
                isFallback: true, failure: failure);
        }

        private void Speak(NpcAgent agent, NpcPendingTurn pending, NpcSpeech speech, string text, bool isFallback,
            LlmErrorCode failure)
        {
            agent.ConversationPartnerId = (pending.Line.SpeakerId ?? "").Trim();
            agent.ConversationAtSeconds = _clock.NowSeconds;
            _sink.SpeechCompleted(speech: speech, text: text, isFallback: isFallback);
            Raise(handler: NpcSaid, value: new NpcSaid(npcId: agent.Id, npcName: agent.Name,
                speakerId: pending.Line.SpeakerId, speakerName: pending.Line.EffectiveSpeakerName,
                text: text, isFallback: isFallback, isScripted: false, turnId: pending.TurnId,
                originTag: agent.OriginTag));
            Raise(handler: TurnEnded, value: new NpcTurnEnded(npcId: agent.Id, turnId: pending.TurnId,
                outcome: isFallback ? NpcTurnOutcome.FallbackLine : NpcTurnOutcome.Replied, text: text,
                errorCode: failure));
        }

        private void CancelRun(NpcTurnRun run, NpcTurnOutcome outcome, bool raiseEnded)
        {
            if (run.Ended) return;

            EndRun(run: run);
            try
            {
                run.Cancellation.Cancel();
            }
            catch (AggregateException ex)
            {
                _log.Warn(message: $"[Npc] Cancelling a turn ran a callback that threw: {ex.InnerException?.Message}",
                    tag: LogTag.Llm);
            }

            if (!raiseEnded) return;

            _sink.SpeechCancelled(speech: run.Speech);
            Raise(handler: TurnEnded,
                value: new NpcTurnEnded(npcId: run.Agent.Id, turnId: run.Pending.TurnId, outcome: outcome, text: "",
                    errorCode: LlmErrorCode.Cancelled));
        }

        private void EndRun(NpcTurnRun run)
        {
            run.Ended = true;
            if (ReferenceEquals(objA: run.Agent.ActiveRun, objB: run)) run.Agent.ActiveRun = null;

            _running = Math.Max(val1: 0, val2: _running - 1);
        }

        private void DropPending(NpcAgent agent, NpcTurnOutcome outcome)
        {
            NpcPendingTurn pending = agent.Pending;
            if (pending == null) return;

            agent.Pending = null;
            Raise(handler: TurnEnded,
                value: new NpcTurnEnded(npcId: agent.Id, turnId: pending.TurnId, outcome: outcome, text: "",
                    errorCode: LlmErrorCode.Cancelled));
        }

        private bool TryTakeCall(double now)
        {
            if (_options.MaxCallsPerMinute <= 0) return true;

            PruneCallStamps(now: now);
            if (_callStamps.Count >= _options.MaxCallsPerMinute) return false;

            _callStamps.Enqueue(item: now);
            return true;
        }

        private void PruneCallStamps(double now)
        {
            while (_callStamps.Count > 0 && now - _callStamps.Peek() >= MinutesWindowSeconds) _callStamps.Dequeue();
        }

        private static NpcSpeech SpeechFor(NpcAgent agent, NpcPendingTurn pending)
        {
            return new NpcSpeech(npcId: agent.Id, npcName: agent.Name, speakerId: pending.Line.SpeakerId,
                speakerName: pending.Line.EffectiveSpeakerName,
                turnId: pending.TurnId, originTag: agent.OriginTag);
        }

        /// <summary>
        /// Applies a turn result now when it arrives inside a director call on that call's thread (an orchestrator
        /// that completed synchronously), otherwise queues it for the next <see cref="Tick"/>.
        /// </summary>
        /// <remarks>
        /// WHY not "now when on the constructing thread": a continuation can run on that thread id between two
        /// director calls (a reused pool thread, or Unity resuming on the main thread), and applying it there
        /// would race with a director call made from elsewhere. Inside a call, on its thread, nothing else runs.
        /// </remarks>
        private void Dispatch(Action action)
        {
            if (Volatile.Read(location: ref _entryThreadId) == Environment.CurrentManagedThreadId)
            {
                RunContained(action: action);
                return;
            }

            lock (_queueGate)
            {
                if (!_disposed) _queued.Add(item: action);
            }
        }

        private void DrainQueued()
        {
            lock (_queueGate)
            {
                if (_queued.Count == 0) return;

                _drained.AddRange(collection: _queued);
                _queued.Clear();
            }

            try
            {
                foreach (Action action in _drained) RunContained(action: action);
            }
            finally
            {
                _drained.Clear();
            }
        }

        private void RunContained(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                // WHY contained: these actions run from a fire-and-forget turn; an exception escaping one would
                // either vanish as an unobserved task fault or abort the host's frame inside Tick.
                _log.Warn(message: $"[Npc] Applying a turn result threw: {ex.GetType().Name}: {ex.Message}",
                    tag: LogTag.Llm);
            }
        }

        private void LogFailure(string message)
        {
            double now = _clock.NowSeconds;
            if (now - _lastFailureLogAt < FailureLogIntervalSeconds) return;

            _lastFailureLogAt = now;
            _log.Warn(message: message, tag: LogTag.Llm);
        }

        private void Raise<T>(Action<T> handler, T value)
        {
            if (handler == null) return;

            try
            {
                handler(obj: value);
            }
            catch (Exception ex)
            {
                _log.Warn(message: $"[Npc] An event handler threw: {ex.GetType().Name}: {ex.Message}", tag: LogTag.Llm);
            }
        }

        private EntryScope Enter()
        {
            if (_entryDepth++ == 0)
                Volatile.Write(location: ref _entryThreadId, value: Environment.CurrentManagedThreadId);

            return new EntryScope(owner: this);
        }

        private void Exit()
        {
            if (--_entryDepth <= 0)
            {
                _entryDepth = 0;
                Volatile.Write(location: ref _entryThreadId, value: 0);
            }
        }

        private readonly struct EntryScope : IDisposable
        {
            private readonly NpcDirector _owner;

            public EntryScope(NpcDirector owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                _owner?.Exit();
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(objectName: nameof(NpcDirector));
        }
    }
}
