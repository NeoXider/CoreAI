using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Authority;

namespace CoreAI.Ai
{
    /// <summary>Per-call options of <see cref="CoreAiAgent"/>; every member is optional.</summary>
    public sealed class AgentAskOptions
    {
        /// <summary>
        /// True (the default): the turn is part of the agent's chat session, the one its chat windows show: it reads
        /// and extends that history. False: a one-off turn with no history read or written and its own cancellation
        /// scope, so it never waits for, nor is stopped with, the session's turn.
        /// </summary>
        public bool UseSession { get; set; } = true;

        /// <summary>
        /// Tools for this call only: <see cref="AgentToolMode.NoTools"/> turns them off, <see cref="AgentToolMode.ReadOnly"/>
        /// keeps those that do not change the game; null uses <see cref="CoreAiAgent.Mode"/>.
        /// </summary>
        public AgentToolMode? Mode { get; set; }

        /// <summary>Reasoning effort for this call; null uses <see cref="CoreAiAgent.Thinking"/>.</summary>
        public LlmReasoningEffort? Thinking { get; set; }

        /// <summary>Routing profile (model and endpoint) for this call; empty uses the role's routing.</summary>
        public string RoutingProfileId { get; set; } = "";

        /// <summary>Images or text files sent with the message.</summary>
        public IReadOnlyList<AiAttachment> Attachments { get; set; }

        /// <summary>Instructions added for this call only, after the cached system prompt.</summary>
        public string SystemPromptAddition { get; set; } = "";
    }

    /// <summary>Thrown by <see cref="CoreAiAgent.AskAsync"/> when no model endpoint is configured.</summary>
    public sealed class AgentNotConfiguredException : InvalidOperationException
    {
        /// <summary>Creates the exception with the sentence that says how to configure a model.</summary>
        public AgentNotConfiguredException(string message) : base(message: message)
        {
        }
    }

    /// <summary>What changed in a turn of <see cref="CoreAiAgent"/>.</summary>
    public enum AgentAskPhase
    {
        /// <summary>A turn started.</summary>
        Started,

        /// <summary>A turn answered.</summary>
        Completed,

        /// <summary>A turn failed; the change carries the error.</summary>
        Failed,

        /// <summary>A turn was stopped or cancelled.</summary>
        Stopped
    }

    /// <summary>One status change of <see cref="CoreAiAgent"/>.</summary>
    public readonly struct AgentAskStatus
    {
        /// <summary>Creates a change.</summary>
        public AgentAskStatus(AgentAskPhase phase, bool usesSession, string text, string error)
        {
            Phase = phase;
            UsesSession = usesSession;
            Text = text ?? "";
            Error = error ?? "";
        }

        /// <summary>What happened.</summary>
        public AgentAskPhase Phase { get; }

        /// <summary>Whether the turn belongs to the chat session (false for a one-off).</summary>
        public bool UsesSession { get; }

        /// <summary>The answer of a completed turn.</summary>
        public string Text { get; }

        /// <summary>The error of a failed turn.</summary>
        public string Error { get; }
    }

    /// <summary>A copy of the agent's session at one moment.</summary>
    public sealed class AgentSessionCopy
    {
        /// <summary>The role the session runs.</summary>
        public string RoleId { get; internal set; } = "";

        /// <summary>The conversation, oldest first.</summary>
        public IReadOnlyList<ChatMessage> History { get; internal set; } = Array.Empty<ChatMessage>();

        /// <summary>The agent's tool mode.</summary>
        public AgentToolMode Mode { get; internal set; }

        /// <summary>The agent's reasoning effort.</summary>
        public LlmReasoningEffort Thinking { get; internal set; }

        /// <summary>Whether a session turn runs.</summary>
        public bool IsBusy { get; internal set; }

        /// <summary>Whether the session survives a restart.</summary>
        public bool IsPersisted { get; internal set; }
    }

    /// <summary>
    /// What <see cref="CoreAiAgent"/> runs on: the chat service of a CoreAI scene (<c>CoreAi.Agent</c>), or an
    /// orchestrator in plain C# (<see cref="OrchestratorAgentPort"/>).
    /// </summary>
    public interface IAgentPort
    {
        /// <summary>Empty when a model endpoint is configured; otherwise the sentence that says how to set one.</summary>
        string MissingEndpointMessage { get; }

        /// <summary>The policy that holds the agent's role.</summary>
        AgentMemoryPolicy Policy { get; }

        /// <summary>A chat-session request for <paramref name="roleId"/>: the chat windows' source, actor and scope.</summary>
        AiTaskRequest CreateSessionRequest(string text, string roleId);

        /// <summary>A one-off request for <paramref name="roleId"/>: same actor, no history, its own scope.</summary>
        AiTaskRequest CreateOneShotRequest(string text, string roleId);

        /// <summary>Runs one turn and returns its outcome.</summary>
        Task<LlmCompletionResult> RunAsync(AiTaskRequest request, CancellationToken cancellationToken);

        /// <summary>Runs one turn as a stream of chunks.</summary>
        IAsyncEnumerable<LlmStreamChunk> StreamAsync(AiTaskRequest request, CancellationToken cancellationToken);

        /// <summary>The session's conversation for <paramref name="roleId"/>, oldest first.</summary>
        IReadOnlyList<ChatMessage> GetHistory(string roleId);

        /// <summary>Clears the session's conversation for <paramref name="roleId"/>.</summary>
        void ClearHistory(string roleId);

        /// <summary>Stops the role's running work the port knows of (the chat windows' turns included).</summary>
        void Stop(string roleId);
    }

    /// <summary>The agent's session: its conversation, shared with its chat windows.</summary>
    public sealed class AgentSessionView
    {
        private readonly CoreAiAgent _agent;

        internal AgentSessionView(CoreAiAgent agent)
        {
            _agent = agent;
        }

        /// <summary>The conversation, oldest first.</summary>
        public IReadOnlyList<ChatMessage> History =>
            _agent.Port.GetHistory(roleId: _agent.RoleId) ?? Array.Empty<ChatMessage>();

        /// <summary>Clears the conversation; the next session turn starts empty.</summary>
        public void Clear()
        {
            _agent.Port.ClearHistory(roleId: _agent.RoleId);
        }

        /// <summary>A copy of the session now.</summary>
        public AgentSessionCopy Snapshot()
        {
            return new AgentSessionCopy
            {
                RoleId = _agent.RoleId,
                History = new List<ChatMessage>(collection: History).AsReadOnly(),
                Mode = _agent.Mode,
                Thinking = _agent.Thinking,
                IsBusy = _agent.IsBusy,
                IsPersisted = _agent.Port.Policy?.IsChatSessionPersisted(roleId: _agent.RoleId) ?? false
            };
        }
    }

    /// <summary>
    /// The player's agent through one front door: the same role, history and orchestrator session as the in-world
    /// chat windows, from code. <see cref="AskAsync"/> answers (throws on failure), <see cref="AskResultAsync"/>
    /// returns the outcome, <see cref="StreamAsync"/> streams the text, <see cref="Send"/> starts a turn and reports
    /// through <see cref="StatusChanged"/>; <see cref="Stop"/>, <see cref="IsBusy"/>, <see cref="Session"/>,
    /// <see cref="Mode"/> and <see cref="Thinking"/> manage it. A call with <see cref="AgentAskOptions.UseSession"/>
    /// false is a one-off that leaves the session untouched and runs beside it.
    /// <para>
    /// Concurrency: session turns are the chat's turns, so start one at a time (a second while one runs is sent
    /// as well and the orchestrator queues it). A one-off has its own cancellation scope and no history, so it never
    /// waits for the session's turn; it only takes one of the orchestrator's concurrent slots. Everything is async
    /// and never blocks a thread, so it runs on WebGL: await the tasks, never <c>.Result</c>.
    /// </para>
    /// </summary>
    public sealed class CoreAiAgent
    {
        private readonly object _gate = new();
        private CancellationTokenSource _sessionStop = new();
        private int _sessionTurns;
        private LlmReasoningEffort _thinking = LlmReasoningEffort.Default;

        /// <summary>Creates the agent over <paramref name="port"/> for <paramref name="roleId"/> (the Agent by default).</summary>
        public CoreAiAgent(IAgentPort port, string roleId = BuiltInAgentRoleIds.Agent)
        {
            Port = port ?? throw new ArgumentNullException(paramName: nameof(port));
            RoleId = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            Session = new AgentSessionView(agent: this);
        }

        /// <summary>Raised on the thread that runs the turn whenever a turn starts, answers, fails or stops.</summary>
        public event Action<AgentAskStatus> StatusChanged;

        /// <summary>The role this agent runs.</summary>
        public string RoleId { get; }

        /// <summary>The agent's session: its history, shared with the chat windows.</summary>
        public AgentSessionView Session { get; }

        /// <summary>True while a session turn this agent started runs.</summary>
        public bool IsBusy => Volatile.Read(location: ref _sessionTurns) > 0;

        /// <summary>The agent's tool mode, from its next request (the role's runtime setting).</summary>
        public AgentToolMode Mode
        {
            get => Port.Policy?.GetToolMode(roleId: RoleId) ?? AgentToolMode.Full;
            set => Port.Policy?.SetToolMode(roleId: RoleId, mode: value);
        }

        /// <summary>The reasoning effort of the agent's calls; <see cref="LlmReasoningEffort.Default"/> inherits.</summary>
        public LlmReasoningEffort Thinking
        {
            get
            {
                lock (_gate)
                {
                    return _thinking;
                }
            }
            set
            {
                lock (_gate)
                {
                    _thinking = value;
                }
            }
        }

        internal IAgentPort Port { get; }

        /// <summary>Asks and returns the answer; a failed turn throws <see cref="LlmRequestFailedException"/>.</summary>
        /// <exception cref="AgentNotConfiguredException">No model endpoint is configured.</exception>
        public async Task<string> AskAsync(string message, AgentAskOptions options = null,
            CancellationToken cancellationToken = default)
        {
            string missing = Port.MissingEndpointMessage;
            if (!string.IsNullOrEmpty(value: missing)) throw new AgentNotConfiguredException(message: missing);

            LlmCompletionResult result = await AskResultAsync(message: message, options: options,
                cancellationToken: cancellationToken);
            return LlmTurnFailure.ContentOrThrow(result: result, operation: "CoreAi.Agent.AskAsync");
        }

        /// <summary>
        /// Asks and returns the whole outcome: the answer, or <c>Ok = false</c> with the error (also when no model
        /// endpoint is configured). A stopped turn throws <see cref="OperationCanceledException"/>.
        /// </summary>
        public async Task<LlmCompletionResult> AskResultAsync(string message, AgentAskOptions options = null,
            CancellationToken cancellationToken = default)
        {
            AgentAskOptions effective = options ?? new AgentAskOptions();
            string missing = Port.MissingEndpointMessage;
            if (!string.IsNullOrEmpty(value: missing))
            {
                Raise(status: new AgentAskStatus(phase: AgentAskPhase.Failed, usesSession: effective.UseSession,
                    text: "", error: missing));
                return new LlmCompletionResult { Ok = false, Error = missing, ErrorCode = LlmErrorCode.InvalidRequest };
            }

            AiTaskRequest request = BuildRequest(message: message, options: effective);
            using CancellationTokenSource linked = Link(options: effective, cancellationToken: cancellationToken);
            Begin(options: effective);
            try
            {
                LlmCompletionResult result = await Port.RunAsync(request: request, cancellationToken: linked.Token);
                End(options: effective, result: result);
                return result;
            }
            catch (OperationCanceledException)
            {
                Raise(status: new AgentAskStatus(phase: AgentAskPhase.Stopped, usesSession: effective.UseSession,
                    text: "", error: ""));
                throw;
            }
            finally
            {
                Finish(options: effective);
            }
        }

        /// <summary>Asks and streams the answer's text as it arrives; a failed turn throws at its end.</summary>
        /// <exception cref="AgentNotConfiguredException">No model endpoint is configured.</exception>
        public async IAsyncEnumerable<string> StreamAsync(string message, AgentAskOptions options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            AgentAskOptions effective = options ?? new AgentAskOptions();
            string missing = Port.MissingEndpointMessage;
            if (!string.IsNullOrEmpty(value: missing)) throw new AgentNotConfiguredException(message: missing);

            AiTaskRequest request = BuildRequest(message: message, options: effective);
            using CancellationTokenSource linked = Link(options: effective, cancellationToken: cancellationToken);
            Begin(options: effective);
            System.Text.StringBuilder text = new();
            string error = "";
            try
            {
                await foreach (LlmStreamChunk chunk in Port.StreamAsync(request: request,
                                   cancellationToken: linked.Token))
                {
                    if (chunk == null) continue;

                    if (!string.IsNullOrEmpty(value: chunk.Text))
                    {
                        text.Append(value: chunk.Text);
                        yield return chunk.Text;
                    }

                    if (chunk.IsDone && !string.IsNullOrEmpty(value: chunk.Error)) error = chunk.Error;
                }
            }
            finally
            {
                Finish(options: effective);
            }

            if (error.Length > 0)
            {
                Raise(status: new AgentAskStatus(phase: AgentAskPhase.Failed, usesSession: effective.UseSession,
                    text: "", error: error));
                throw new InvalidOperationException(message: "CoreAi.Agent.StreamAsync failed: " + error);
            }

            Raise(status: new AgentAskStatus(phase: AgentAskPhase.Completed, usesSession: effective.UseSession,
                text: text.ToString(), error: ""));
        }

        /// <summary>
        /// Starts a turn without awaiting it, for a button or a UnityEvent; the answer and any failure arrive through
        /// <see cref="StatusChanged"/>.
        /// </summary>
        public void Send(string message, AgentAskOptions options = null)
        {
            _ = SendCoreAsync(message: message, options: options);
        }

        /// <summary>Stops the session's running turns (the chat windows' as well); one-offs keep running.</summary>
        public void Stop()
        {
            CancellationTokenSource previous;
            lock (_gate)
            {
                previous = _sessionStop;
                _sessionStop = new CancellationTokenSource();
            }

            previous.Cancel();
            previous.Dispose();
            Port.Stop(roleId: RoleId);
        }

        private async Task SendCoreAsync(string message, AgentAskOptions options)
        {
            try
            {
                await AskResultAsync(message: message, options: options);
            }
            catch (OperationCanceledException)
            {
                // WHY swallowed: the Stopped status was raised; a fire-and-forget turn has nobody to rethrow to.
            }
        }

        private AiTaskRequest BuildRequest(string message, AgentAskOptions options)
        {
            AiTaskRequest request = options.UseSession
                ? Port.CreateSessionRequest(text: message ?? "", roleId: RoleId)
                : Port.CreateOneShotRequest(text: message ?? "", roleId: RoleId);
            if (!options.UseSession)
            {
                request.HistoryMode = AiTaskHistoryMode.None;
                request.MemoryMode = AiTaskMemoryMode.None;
            }

            if (!string.IsNullOrWhiteSpace(value: options.RoutingProfileId))
                request.RoutingProfileId = options.RoutingProfileId.Trim();

            if (options.Attachments != null) request.Attachments = options.Attachments;

            if (!string.IsNullOrWhiteSpace(value: options.SystemPromptAddition))
                request.RequestSystemInstructions = string.IsNullOrWhiteSpace(value: request.RequestSystemInstructions)
                    ? options.SystemPromptAddition.Trim()
                    : request.RequestSystemInstructions.TrimEnd() + "\n\n" + options.SystemPromptAddition.Trim();

            LlmReasoningEffort effort = options.Thinking ?? Thinking;
            if (effort != LlmReasoningEffort.Default) request.Reasoning = new LlmReasoningOptions(effort: effort);

            if (options.Mode.HasValue) ApplyCallMode(request: request, mode: options.Mode.Value);

            return request;
        }

        private void ApplyCallMode(AiTaskRequest request, AgentToolMode mode)
        {
            if (mode > request.ToolAccessMode) request.ToolAccessMode = mode;
            if (request.ToolAccessMode == AgentToolMode.NoTools) request.ForcedToolMode = LlmToolChoiceMode.None;
        }

        private CancellationTokenSource Link(AgentAskOptions options, CancellationToken cancellationToken)
        {
            if (!options.UseSession)
                return CancellationTokenSource.CreateLinkedTokenSource(token1: cancellationToken,
                    token2: CancellationToken.None);

            lock (_gate)
            {
                return CancellationTokenSource.CreateLinkedTokenSource(token1: cancellationToken,
                    token2: _sessionStop.Token);
            }
        }

        private void Begin(AgentAskOptions options)
        {
            if (options.UseSession) Interlocked.Increment(location: ref _sessionTurns);

            Raise(status: new AgentAskStatus(phase: AgentAskPhase.Started, usesSession: options.UseSession,
                text: "", error: ""));
        }

        private void End(AgentAskOptions options, LlmCompletionResult result)
        {
            bool ok = result != null && result.Ok;
            Raise(status: new AgentAskStatus(phase: ok ? AgentAskPhase.Completed : AgentAskPhase.Failed,
                usesSession: options.UseSession, text: ok ? result.Content : "",
                error: ok ? "" : result?.Error ?? "No result."));
        }

        private void Finish(AgentAskOptions options)
        {
            if (options.UseSession) Interlocked.Decrement(location: ref _sessionTurns);
        }

        private void Raise(AgentAskStatus status)
        {
            Action<AgentAskStatus> handler = StatusChanged;
            if (handler == null) return;

            try
            {
                handler(obj: status);
            }
            catch (Exception ex)
            {
                // WHY caught: a subscriber's bug must not fail the turn that reported to it.
                Logging.Log.Instance?.Error(message: "[CoreAi.Agent] A StatusChanged handler threw: " + ex.Message,
                    tag: Logging.LogTag.Llm);
            }
        }
    }

    /// <summary>
    /// <see cref="IAgentPort"/> over an orchestrator, for plain C# (and tests): session turns are chat-source turns of
    /// the actor; history lives in <paramref name="memory"/> under that actor's scope.
    /// </summary>
    public sealed class OrchestratorAgentPort : IAgentPort
    {
        private const string OneShotSourceTag = "Agent.OneShot";

        private readonly IAiOrchestrationService _orchestrator;
        private readonly IAgentMemoryStore _memory;
        private readonly IActorIdentityProvider _identity;
        private readonly Func<string> _missingEndpoint;

        /// <summary>Creates the port; <paramref name="missingEndpoint"/> returns empty when a model is configured.</summary>
        public OrchestratorAgentPort(IAiOrchestrationService orchestrator, AgentMemoryPolicy policy,
            IAgentMemoryStore memory, IActorIdentityProvider identity, Func<string> missingEndpoint = null)
        {
            _orchestrator = orchestrator ?? throw new ArgumentNullException(paramName: nameof(orchestrator));
            Policy = policy;
            _memory = memory;
            _identity = identity ?? throw new ArgumentNullException(paramName: nameof(identity));
            _missingEndpoint = missingEndpoint;
        }

        /// <inheritdoc />
        public string MissingEndpointMessage => _missingEndpoint?.Invoke() ?? "";

        /// <inheritdoc />
        public AgentMemoryPolicy Policy { get; }

        /// <inheritdoc />
        public AiTaskRequest CreateSessionRequest(string text, string roleId)
        {
            ActorContext actor = _identity.GetActorContext(roleId: roleId);
            return new AiTaskRequest
            {
                RoleId = roleId, Hint = text ?? "", SourceTag = "Chat", ActorContext = actor,
                CancellationScope = actor.SessionId
            };
        }

        /// <inheritdoc />
        public AiTaskRequest CreateOneShotRequest(string text, string roleId)
        {
            ActorContext actor = _identity.GetActorContext(roleId: roleId);
            string scope = actor.SessionId + "/one-shot/" + Guid.NewGuid().ToString(format: "N");
            return new AiTaskRequest
            {
                RoleId = roleId, Hint = text ?? "", SourceTag = OneShotSourceTag, ActorContext = actor,
                CancellationScope = scope,
                ConversationId = scope,
                HistoryMode = AiTaskHistoryMode.None
            };
        }

        /// <inheritdoc />
        public Task<LlmCompletionResult> RunAsync(AiTaskRequest request, CancellationToken cancellationToken)
        {
            if (_orchestrator is IAiTaskResultService typed && typed.SupportsTaskResults)
                return typed.RunTaskResultAsync(task: request, cancellationToken: cancellationToken);

            return RunTextAsync(request: request, cancellationToken: cancellationToken);
        }

        /// <inheritdoc />
        public IAsyncEnumerable<LlmStreamChunk> StreamAsync(AiTaskRequest request, CancellationToken cancellationToken)
        {
            return _orchestrator.RunStreamingAsync(task: request, cancellationToken: cancellationToken);
        }

        /// <inheritdoc />
        public IReadOnlyList<ChatMessage> GetHistory(string roleId)
        {
            if (_memory == null) return Array.Empty<ChatMessage>();

            using (AgentMemoryActorScope.Enter(actorContext: _identity.GetActorContext(roleId: roleId)))
            {
                return _memory.GetChatHistory(roleId: roleId) ?? Array.Empty<ChatMessage>();
            }
        }

        /// <inheritdoc />
        public void ClearHistory(string roleId)
        {
            if (_memory == null) return;

            using (AgentMemoryActorScope.Enter(actorContext: _identity.GetActorContext(roleId: roleId)))
            {
                _memory.ClearChatHistory(roleId: roleId);
            }
        }

        /// <inheritdoc />
        public void Stop(string roleId)
        {
            if (_orchestrator is IActorScopedAiTaskCancellation scoped)
            {
                ActorContext actor = _identity.GetActorContext(roleId: roleId);
                scoped.CancelActorScope(actorContext: actor, roleId: roleId, cancellationScope: actor.SessionId);
            }
        }

        private async Task<LlmCompletionResult> RunTextAsync(AiTaskRequest request,
            CancellationToken cancellationToken)
        {
            string text = await _orchestrator.RunTaskAsync(task: request, cancellationToken: cancellationToken);
            return new LlmCompletionResult { Ok = text != null, Content = text ?? "", Error = text == null ? "No answer." : "" };
        }
    }
}
