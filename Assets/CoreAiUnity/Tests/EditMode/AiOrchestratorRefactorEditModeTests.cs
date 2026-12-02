using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Logging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// v1.5.5 tests for ARCH-3 (SanitizeAndPublish), ARCH-6 (BuildCompletionRequest),
    /// and ARCH-7 (#if UNITY removal).
    /// </summary>
    [TestFixture]
    public sealed class AiOrchestratorRefactorEditModeTests
    {
        #region Test doubles

        private sealed class CapturingLlmClient : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }
            public int CallCount { get; private set; }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                LastRequest = request;
                CallCount++;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }
        }

        private sealed class CapturingSink : IAiGameCommandSink
        {
            public ApplyAiGameCommand LastCommand { get; private set; }
            public int PublishCount { get; private set; }

            public void Publish(ApplyAiGameCommand command)
            {
                LastCommand = command;
                PublishCount++;
            }
        }

        private sealed class TestAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class DenyAiAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks => false;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class FailingLlmClient : ILlmClient
        {
            public string ErrorMessage { get; set; } = "llm failed";

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = false,
                    Error = ErrorMessage
                });
            }
        }

        /// <summary>Registers the game roles these tests send: an empty definition is a role with the defaults.</summary>
        private static AgentMemoryPolicy WithTestRoles(AgentMemoryPolicy policy)
        {
            foreach (string roleId in new[] { "Teacher", "Tester", "R", "Test" })
                if (!policy.IsRoleConfigured(roleId: roleId))
                    policy.ApplyRoleDefinition(definition: new RoleDefinition(id: roleId));

            return policy;
        }

        private static AiOrchestrator BuildWithAuth(IAuthorityHost auth, ILlmClient llm, CapturingSink sink = null)
        {
            return new AiOrchestrator(
                authority: auth, llm: llm, commandSink: sink ?? new CapturingSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null),
                memoryStore: null, memoryPolicy: WithTestRoles(policy: new AgentMemoryPolicy()),
                structuredPolicy: null, metrics: null, settings: new TestSettings(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "orchestrator-refactor-test"));
        }

        private sealed class TestTelemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class TestSettings : ICoreAISettings
        {
            public float Temperature => 0.1f;
            public int ContextWindowTokens => 8192;
            public int MaxLlmRequestRetries => 1;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxToolCallRetries => 1;
            public bool AllowDuplicateToolCalls => false;
            public string UniversalSystemPromptPrefix => "";
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public int MaxLuaRepairRetries => 1;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming => true;
        }

        private sealed class NullSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = null;
                return false;
            }
        }

        private sealed class NullUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private static AiOrchestrator Build(CapturingLlmClient llm, CapturingSink sink = null)
        {
            return BuildWithAuth(auth: new TestAuthority(), llm: llm, sink: sink);
        }

        #endregion

        private sealed class ExpectedSummaryFailureLog : ILog, IDisposable
        {
            private readonly ILog _previous = Log.Instance;
            private readonly string _failure;
            private int _observed;

            internal ExpectedSummaryFailureLog(string failure)
            {
                _failure = failure;
                Log.Instance = this;
            }

            public void Debug(string message, string tag = null)
            {
                _previous.Debug(message: message, tag: tag);
            }

            public void Info(string message, string tag = null)
            {
                _previous.Info(message: message, tag: tag);
            }

            public void Warn(string message, string tag = null)
            {
                _previous.Warn(message: message, tag: tag);
            }

            public void Error(string message, string tag = null)
            {
                if (message != null && message.Contains(value: _failure)) _observed++;
                else _previous.Error(message: message, tag: tag);
            }

            public void Dispose()
            {
                Log.Instance = _previous;
                Assert.AreEqual(expected: 1, actual: _observed,
                    message: "The deliberately injected summary failure must be reported once.");
            }
        }

        /// <summary>Shared real-orchestrator scenario for ordinary and streaming durability regressions.</summary>
        internal sealed class SummaryPreflightScenario
        {
            internal readonly BoundedHistory Memory = new();
            internal readonly ControlledSummary Summary = new();
            internal readonly CapturingProvider Provider = new();
            private readonly CapturingSink _sink = new();
            internal readonly AiOrchestrator Orchestrator;
            internal int Publications => _sink.PublishCount;
            internal readonly AiTaskRequest Request = new() { RoleId = "summary-preflight", Hint = "new intent" };

            internal SummaryPreflightScenario(bool denyAuthority = false)
            {
                AgentMemoryPolicy policy = new();
                policy.ConfigureChatHistory(roleId: Request.RoleId, enabled: true, tokens: 8192, persist: true,
                    maxChatHistoryMessages: 1);
                Orchestrator = new AiOrchestrator(
                    authority: denyAuthority ? new DenyAiAuthority() : new TestAuthority(), llm: Provider,
                    commandSink: _sink,
                    telemetry: new TestTelemetry(),
                    promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                        luaScriptVersions: null), memoryStore: Memory,
                    memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: new TestSettings(),
                    actorIdentityProvider: new LocalActorIdentityProvider(actorId: "summary-owner"),
                    contextManager: new CheckpointConversationContextManager(summaryStore: Summary));
            }

            /// <summary>
            /// The turn is still preparing its context: nothing has been dispatched, published, or written
            /// into history, because history is only ever touched at teardown.
            /// </summary>
            internal void AssertPreparationInFlight()
            {
                Assert.AreEqual(expected: 0, actual: Memory.Appends.Count,
                    message: "History is touched at teardown, never during preparation.");
                CollectionAssert.AreEqual(expected: Memory.Original,
                    actual: Memory.GetChatHistory(roleId: Request.RoleId));
                Assert.AreEqual(expected: 0, actual: Provider.Calls,
                    message: "The main provider must wait for durable summary confirmation.");
                Assert.AreEqual(expected: 0, actual: Publications,
                    message: "An unprepared request cannot publish an answer.");
            }

            /// <summary>
            /// A turn that broke while preparing context never reached the provider, and still left the
            /// learner's message in history exactly once.
            /// <para>
            /// WHY this replaced "a failed preflight must not append at all": that rule bought one turn of
            /// delay for the oldest stored message by destroying the newest one outright. The learner's own
            /// words are the only thing here that cannot be reconstructed - the summary is a retelling of
            /// messages the store still holds - and the chat has already rendered them. Skipping the append
            /// also does not save the old source: the next turn appends and evicts it anyway. Eviction is
            /// made safe where it happens, by committing the rolling summary before any append; when that
            /// commit is impossible the failure is reported, not hidden behind a lost question.
            /// </para>
            /// </summary>
            internal void AssertUndispatchedTurnKeptUserIntent()
            {
                Assert.AreEqual(expected: 0, actual: Provider.Calls,
                    message: "The main provider must wait for durable summary confirmation.");
                Assert.AreEqual(expected: 0, actual: Publications,
                    message: "An unprepared request cannot publish an answer.");
                Assert.AreEqual(expected: 1, actual: Memory.Appends.Count,
                    message: "The learner's message is recorded once on every terminal path.");
                Assert.AreEqual(expected: "user", actual: Memory.Appends[index: 0].Role);
                Assert.AreEqual(expected: Request.Hint, actual: Memory.Appends[index: 0].Content);

                // WHY the resulting window is asserted and not just the append: the helper this replaced
                // also checked the store, claiming the oldest source survived. It does not survive any
                // more - this fixture holds exactly two messages, so the teardown append evicts the oldest,
                // and on this path the summary that would have retold it was never confirmed. That is the
                // price of the trade and it belongs in writing. It stays affordable only because the ratio
                // is nothing like this fixture's: a shipped store trims at 500 messages while folding
                // starts around thirty, so hundreds of consecutive broken turns would have to land before
                // an eviction reached unsummarized source. If the append ever stops being last, or stops
                // evicting from the front, this is where it shows.
                ChatMessage[] window = Memory.GetChatHistory(roleId: Request.RoleId);
                Assert.AreEqual(expected: 2, actual: window.Length);
                Assert.AreEqual(expected: Memory.Original[1].Content, actual: window[0].Content,
                    message:
                    "The append lands at the end of the bounded window, so eviction takes the oldest message.");
                Assert.AreEqual(expected: Request.Hint, actual: window[1].Content);
            }

            /// <summary>
            /// The turn that follows an undispatched one reaches the provider, publishes once and commits
            /// the fold - and the learner's message is in history exactly once, answered.
            /// <para>
            /// WHY one user message and not two: the undispatched turn already recorded the message, and it is
            /// the unanswered tail of the history when the same request is re-submitted. Since 7.44.0 the
            /// orchestrator recognises that record as this very turn (a resend of an unanswered message): it
            /// appends nothing for the user, and it leaves the copy out of the retry's prompt history, so the
            /// model reads the question once. Until 7.43.0 this helper pinned a second copy as "the price of
            /// never dropping it"; the price is gone and the eviction story is unchanged - the bounded window
            /// still ends as [question, answer], now with one eviction instead of two. The count stays
            /// asserted so it cannot drift either way - back to a swallowed turn, or on to a duplicate.
            /// </para>
            /// </summary>
            internal void AssertRetryAfterUndispatchedTurnPublished()
            {
                Assert.AreEqual(expected: 1, actual: Provider.Calls,
                    message: "The retry reaches the provider once summary storage works again.");
                Assert.AreEqual(expected: 1, actual: Publications);
                // WHY no checkpoint is required here any more: the undispatched turn's own message evicted the
                // oldest one, and the resend leaves its unanswered copy out of the conversation it measures, so the
                // retry has one message (within the role's limit of one) and nothing is due.
                Assert.AreEqual(expected: 0, actual: Summary.SyncCalls,
                    message: "Async orchestration must not use sync summary storage.");
                Assert.AreEqual(expected: 2, actual: Memory.Appends.Count,
                    message:
                    "A resend of the undispatched request is the same turn: its message once, then the answer.");
                Assert.AreEqual(expected: "user", actual: Memory.Appends[index: 0].Role);
                Assert.AreEqual(expected: Request.Hint, actual: Memory.Appends[index: 0].Content);
                Assert.AreEqual(expected: "assistant", actual: Memory.Appends[index: 1].Role);
                Assert.AreEqual(expected: "ok", actual: Memory.Appends[index: 1].Content);

                ChatMessage[] window = Memory.GetChatHistory(roleId: Request.RoleId);
                Assert.AreEqual(expected: 2, actual: window.Length);
                Assert.AreEqual(expected: Request.Hint, actual: window[0].Content,
                    message: "The bounded window ends as [question, answer].");
                Assert.AreEqual(expected: "ok", actual: window[1].Content);

                Assert.IsNotNull(anObject: Provider.LastRequest);
                int copiesInHistory = 0;
                if (Provider.LastRequest.ChatHistory != null)
                    foreach (Microsoft.Extensions.AI.ChatMessage message in Provider.LastRequest.ChatHistory)
                        if ((message.Text ?? "").Contains(value: Request.Hint))
                            copiesInHistory++;

                Assert.AreEqual(expected: 0, actual: copiesInHistory,
                    message:
                    "The retry carries the question as its payload; the unanswered record must not ride along as history.");
            }

            internal void AssertPublishedOnce()
            {
                Assert.AreEqual(expected: 1, actual: Provider.Calls);
                Assert.AreEqual(expected: 1, actual: Publications);
                Assert.AreEqual(expected: 2, actual: Memory.Appends.Count);
                Assert.AreEqual(expected: "user", actual: Memory.Appends[index: 0].Role);
                Assert.AreEqual(expected: Request.Hint, actual: Memory.Appends[index: 0].Content);
                Assert.AreEqual(expected: "assistant", actual: Memory.Appends[index: 1].Role);
                Assert.AreEqual(expected: "ok", actual: Memory.Appends[index: 1].Content);
                Assert.AreEqual(expected: 0, actual: Summary.SyncCalls,
                    message: "Async orchestration must not use sync summary storage.");
                StringAssert.Contains(expected: Memory.Original[0].Content, actual: Summary.Stored,
                    message: "The source evicted by bounded appends must already exist in the committed summary.");
            }

            internal static async Task<Exception> CaptureFailure(Task operation)
            {
                try
                {
                    await operation;
                    return null;
                }
                catch (Exception failure)
                {
                    return failure;
                }
            }

            internal static async Task AwaitEntered(Task signal)
            {
                Assert.AreSame(expected: signal,
                    actual: await Task.WhenAny(signal, Task.Delay(millisecondsDelay: 5000)),
                    message: "The operation must reach the controlled async boundary without hanging.");
                await signal;
            }

            internal sealed class BoundedHistory : IAgentMemoryStore
            {
                internal readonly ChatMessage[] Original =
                {
                    new(role: "user", content: "source that must survive eviction"),
                    new(role: "assistant", content: "recent answer")
                };

                private readonly List<ChatMessage> _history;
                internal readonly List<ChatMessage> Appends = new();

                internal BoundedHistory()
                {
                    _history = new List<ChatMessage>(collection: Original);
                }

                public bool TryLoad(string roleId, out AgentMemoryState state)
                {
                    state = null;
                    return false;
                }

                public void Save(string roleId, AgentMemoryState state)
                {
                }

                public void Clear(string roleId)
                {
                }

                public void ClearChatHistory(string roleId)
                {
                    _history.Clear();
                }

                public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
                {
                    return _history.ToArray();
                }

                public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
                {
                    ChatMessage message = new(role: role, content: content);
                    Appends.Add(item: message);
                    _history.Add(item: message);
                    while (_history.Count > Original.Length) _history.RemoveAt(index: 0);
                }
            }

            internal sealed class ControlledSummary : IConversationSummaryStore, IAsyncConversationSummaryStore
            {
                internal readonly TaskCompletionSource<bool> LoadEntered =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

                internal readonly TaskCompletionSource<bool> SaveEntered =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

                internal TaskCompletionSource<bool> LoadGate;
                internal TaskCompletionSource<bool> SaveGate;
                internal const string LoadFailure = "Summary read failed.";
                internal const string SaveFailure = "Summary confirmation failed.";
                internal bool FailLoad;
                internal bool FailSave;
                internal bool SaveIgnoresCallerCancellation;
                internal string Stored = "";
                internal int SyncCalls;

                public string LoadSummary(string roleId)
                {
                    SyncCalls++;
                    throw new InvalidOperationException(message: "Sync load forbidden.");
                }

                public void SaveSummary(string roleId, string summary)
                {
                    SyncCalls++;
                    throw new InvalidOperationException(message: "Sync save forbidden.");
                }

                public void ClearSummary(string roleId)
                {
                    SyncCalls++;
                    throw new InvalidOperationException(message: "Sync clear forbidden.");
                }

                public async Task<string> LoadSummaryAsync(string roleId, CancellationToken cancellationToken = default)
                {
                    LoadEntered.TrySetResult(result: true);
                    if (LoadGate != null)
                    {
                        using CancellationTokenRegistration registration =
                            cancellationToken.Register(() => LoadGate.TrySetCanceled());
                        await LoadGate.Task;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (FailLoad) throw new IOException(message: LoadFailure);
                    return Stored;
                }

                public async Task SaveSummaryAsync(string roleId, string summary,
                    CancellationToken cancellationToken = default)
                {
                    SaveEntered.TrySetResult(result: true);
                    if (SaveGate != null) await SaveGate.Task;
                    if (!SaveIgnoresCallerCancellation) cancellationToken.ThrowIfCancellationRequested();
                    if (FailSave) throw new IOException(message: SaveFailure);
                    Stored = summary;
                }

                public Task ClearSummaryAsync(string roleId, CancellationToken cancellationToken = default)
                {
                    Stored = "";
                    return Task.CompletedTask;
                }
            }

            internal sealed class CapturingProvider : ILlmClient
            {
                /// <summary>Turn requests; the summarizing request of a compaction is counted apart.</summary>
                internal int Calls;

                internal int CompactionCalls;
                internal bool Fail;
                internal LlmCompletionRequest LastRequest;

                public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                    CancellationToken cancellationToken = default)
                {
                    // WHY apart: the role's message limit makes every turn of this scenario compact first, through
                    // the same client; the assertions are about the turn request that waits for the checkpoint.
                    if ((request.TraceId ?? "").EndsWith(value: ":compact", comparisonType: StringComparison.Ordinal))
                    {
                        CompactionCalls++;
                        return Task.FromResult(result: new LlmCompletionResult
                            { Ok = true, Content = "Summary: the learner and the teacher spoke." });
                    }

                    Calls++;
                    LastRequest = request;
                    return Task.FromResult(result: new LlmCompletionResult
                        { Ok = !Fail, Content = Fail ? null : "ok", Error = Fail ? "HTTP 503" : null });
                }
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SummaryPreflight_ConfirmationControlsProviderAndBoundedHistory(bool failConfirmation)
        {
            SummaryPreflightScenario scenario = new();
            scenario.Summary.SaveGate =
                new TaskCompletionSource<bool>(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            scenario.Summary.FailSave = failConfirmation;
            using ExpectedSummaryFailureLog failureLog = failConfirmation
                ? new ExpectedSummaryFailureLog(failure: SummaryPreflightScenario.ControlledSummary.SaveFailure)
                : null;
            Task<string> turn = scenario.Orchestrator.RunTaskAsync(task: scenario.Request);
            try
            {
                await SummaryPreflightScenario.AwaitEntered(signal: scenario.Summary.SaveEntered.Task);
                Assert.IsFalse(condition: turn.IsCompleted);
                scenario.AssertPreparationInFlight();
            }
            finally
            {
                scenario.Summary.SaveGate.TrySetResult(result: true);
            }

            await turn;
            if (failConfirmation)
            {
                scenario.AssertUndispatchedTurnKeptUserIntent();
                Assert.AreEqual(expected: "", actual: scenario.Summary.Stored,
                    message: "An unconfirmed write must leave no half-written summary behind.");
                scenario.Summary.FailSave = false;
                await scenario.Orchestrator.RunTaskAsync(task: scenario.Request);
                scenario.AssertRetryAfterUndispatchedTurnPublished();
                return;
            }

            scenario.AssertPublishedOnce();
        }

        [Test]
        public async Task SummaryPreflight_FailedLoadStopsDispatchAndCanRetry()
        {
            SummaryPreflightScenario scenario = new();
            scenario.Summary.FailLoad = true;
            using ExpectedSummaryFailureLog failureLog =
                new(failure: SummaryPreflightScenario.ControlledSummary.LoadFailure);
            await scenario.Orchestrator.RunTaskAsync(task: scenario.Request);
            scenario.AssertUndispatchedTurnKeptUserIntent();
            scenario.Summary.FailLoad = false;
            await scenario.Orchestrator.RunTaskAsync(task: scenario.Request);
            scenario.AssertRetryAfterUndispatchedTurnPublished();
        }

        [Test]
        public async Task SummaryPreflight_CancellationDuringLoadStillRecordsUserIntent()
        {
            SummaryPreflightScenario scenario = new();
            scenario.Summary.LoadGate =
                new TaskCompletionSource<bool>(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancellation = new();
            Task<string> turn =
                scenario.Orchestrator.RunTaskAsync(task: scenario.Request, cancellationToken: cancellation.Token);
            await SummaryPreflightScenario.AwaitEntered(signal: scenario.Summary.LoadEntered.Task);
            cancellation.Cancel();
            Assert.That(actual: await SummaryPreflightScenario.CaptureFailure(operation: turn),
                expression: Is.InstanceOf<OperationCanceledException>());
            scenario.AssertUndispatchedTurnKeptUserIntent();
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SummaryPreflight_CancellationAfterAcceptedWriteWaitsForConfirmationAndSkipsProvider(
            bool streaming)
        {
            SummaryPreflightScenario scenario = new();
            scenario.Summary.SaveGate =
                new TaskCompletionSource<bool>(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            scenario.Summary.SaveIgnoresCallerCancellation = true;
            using CancellationTokenSource cancellation = new();
            Task turn = streaming
                ? DrainSummaryTurn(scenario: scenario, cancellationToken: cancellation.Token)
                : scenario.Orchestrator.RunTaskAsync(task: scenario.Request, cancellationToken: cancellation.Token);
            try
            {
                await SummaryPreflightScenario.AwaitEntered(signal: scenario.Summary.SaveEntered.Task);
                cancellation.Cancel();
                Assert.IsFalse(condition: turn.IsCompleted,
                    message: "An accepted write must finish host confirmation despite caller cancellation.");
                scenario.AssertPreparationInFlight();
            }
            finally
            {
                scenario.Summary.SaveGate.TrySetResult(result: true);
            }

            Assert.That(actual: await SummaryPreflightScenario.CaptureFailure(operation: turn),
                expression: Is.InstanceOf<OperationCanceledException>());
            Assert.AreEqual(expected: 0, actual: scenario.Provider.Calls,
                message: "Cancellation must stop the main request after durability finishes.");
            Assert.AreEqual(expected: 0, actual: scenario.Publications);
            Assert.AreEqual(expected: 1, actual: scenario.Memory.Appends.Count,
                message: "Confirmed preflight preserves cancellation's write-once user intent.");
            StringAssert.Contains(expected: scenario.Memory.Original[0].Content, actual: scenario.Summary.Stored);
        }

        private static async Task DrainSummaryTurn(SummaryPreflightScenario scenario,
            CancellationToken cancellationToken)
        {
            await foreach (LlmStreamChunk chunk in scenario.Orchestrator.RunStreamingAsync(task: scenario.Request,
                               cancellationToken: cancellationToken))
            {
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SummaryPreflight_ProviderFailureAndAuthorityDenialRetainUserIntentOnce(bool denyAuthority)
        {
            SummaryPreflightScenario scenario = new(denyAuthority: denyAuthority);
            scenario.Provider.Fail = true;
            await scenario.Orchestrator.RunTaskAsync(task: scenario.Request);
            Assert.AreEqual(expected: denyAuthority ? 0 : 1, actual: scenario.Provider.Calls);
            Assert.AreEqual(expected: 0, actual: scenario.Publications);
            Assert.AreEqual(expected: 1, actual: scenario.Memory.Appends.Count);
            Assert.AreEqual(expected: scenario.Request.Hint, actual: scenario.Memory.Appends[index: 0].Content);
            if (!denyAuthority)
                StringAssert.Contains(expected: scenario.Memory.Original[0].Content, actual: scenario.Summary.Stored);
        }

        // ─────────────────────────────────────────────────
        // ARCH-6: BuildCompletionRequest — all fields forwarded
        // ─────────────────────────────────────────────────

        [Test]
        public async Task BuildCompletionRequest_ForwardsAllFields_Sync()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orch = Build(llm: llm);

            await orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Tester",
                Hint = "go",
                ForcedToolMode = LlmToolChoiceMode.RequireAny,
                RequiredToolName = "test_tool",
                MaxOutputTokens = 512,
                AllowedToolNames = new[] { "test_tool" }
            });

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.AreEqual(expected: "Tester", actual: llm.LastRequest.AgentRoleId);
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireAny, actual: llm.LastRequest.ForcedToolMode);
            Assert.AreEqual(expected: "test_tool", actual: llm.LastRequest.RequiredToolName);
            Assert.AreEqual(expected: 512, actual: llm.LastRequest.MaxOutputTokens);
        }

        [Test]
        public async Task BuildCompletionRequest_ForwardsAllFields_Streaming()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orch = Build(llm: llm);

            // Streaming also uses BuildCompletionRequest — the same LLM client
            // captures the request that goes into CompleteStreamingAsync, which
            // uses the DIM fallback to call CompleteAsync.
            await foreach (LlmStreamChunk _ in orch.RunStreamingAsync(task: new AiTaskRequest
                           {
                               RoleId = "Tester",
                               Hint = "stream-go",
                               ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                               RequiredToolName = "quiz",
                               MaxOutputTokens = 256
                           }))
            {
                // consume all chunks
            }

            Assert.IsNotNull(anObject: llm.LastRequest, message: "Streaming path must call the LLM client.");
            Assert.AreEqual(expected: "Tester", actual: llm.LastRequest.AgentRoleId);
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireSpecific, actual: llm.LastRequest.ForcedToolMode);
            Assert.AreEqual(expected: "quiz", actual: llm.LastRequest.RequiredToolName);
            Assert.AreEqual(expected: 256, actual: llm.LastRequest.MaxOutputTokens);
        }

        // ─────────────────────────────────────────────────
        // ARCH-3: SanitizeAndPublish — publishes command
        // ─────────────────────────────────────────────────

        [Test]
        public async Task SanitizeAndPublish_Sync_PublishesCommandWithContent()
        {
            CapturingLlmClient llm = new();
            CapturingSink sink = new();
            AiOrchestrator orch = Build(llm: llm, sink: sink);

            string result = await orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "R",
                Hint = "test-hint",
                SourceTag = "test-tag"
            });

            Assert.AreEqual(expected: "ok", actual: result);
            Assert.AreEqual(expected: 1, actual: sink.PublishCount, message: "Command must be published exactly once.");
            Assert.AreEqual(expected: "ok", actual: sink.LastCommand.JsonPayload);
            Assert.AreEqual(expected: "R", actual: sink.LastCommand.SourceRoleId);
            Assert.AreEqual(expected: "test-hint", actual: sink.LastCommand.SourceTaskHint);
            Assert.AreEqual(expected: "test-tag", actual: sink.LastCommand.SourceTag);
        }

        [Test]
        public async Task SanitizeAndPublish_Streaming_PublishesCommandWithContent()
        {
            CapturingLlmClient llm = new();
            CapturingSink sink = new();
            AiOrchestrator orch = Build(llm: llm, sink: sink);

            await foreach (LlmStreamChunk _ in orch.RunStreamingAsync(task: new AiTaskRequest
                           {
                               RoleId = "R",
                               Hint = "stream-hint",
                               SourceTag = "stream-tag"
                           }))
            {
                // consume
            }

            Assert.AreEqual(expected: 1, actual: sink.PublishCount,
                message: "Streaming path must also publish exactly once.");
            Assert.AreEqual(expected: "ok", actual: sink.LastCommand.JsonPayload);
            Assert.AreEqual(expected: "R", actual: sink.LastCommand.SourceRoleId);
            Assert.AreEqual(expected: "stream-hint", actual: sink.LastCommand.SourceTaskHint);
        }

        [Test]
        public async Task RunTaskAsync_ChatSource_OnLlmFailure_ReturnsErrorText()
        {
            FailingLlmClient llm = new() { ErrorMessage = "HTTP 503" };
            AiOrchestrator orch = BuildWithAuth(auth: new TestAuthority(), llm: llm);

            string result = await orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "hi",
                SourceTag = "Chat"
            });

            Assert.IsNotNull(anObject: result);
            StringAssert.Contains(expected: "503", actual: result);
        }

        [Test]
        public async Task RunTaskAsync_NonChatSource_OnLlmFailure_ReturnsNull()
        {
            FailingLlmClient llm = new() { ErrorMessage = "HTTP 503" };
            AiOrchestrator orch = BuildWithAuth(auth: new TestAuthority(), llm: llm);

            string result = await orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "hi",
                SourceTag = "Lua"
            });

            Assert.IsNull(anObject: result);
        }

        [Test]
        public async Task RunTaskAsync_ChatSource_AuthorityDenied_ReturnsMessage()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orch = BuildWithAuth(auth: new DenyAiAuthority(), llm: llm);

            string result = await orch.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "SmartChat",
                Hint = "x",
                SourceTag = "Chat"
            });

            Assert.IsNotNull(anObject: result);
            StringAssert.Contains(expected: "disabled", actual: result.ToLowerInvariant());
            Assert.AreEqual(expected: 0, actual: llm.CallCount, message: "LLM must not run when authority denies.");
        }

        // ─────────────────────────────────────────────────
        // ARCH-7: DIM availability without #if UNITY
        // ─────────────────────────────────────────────────

        [Test]
        public async Task ILlmClient_DimFallback_IsAvailable()
        {
            // This test compiles and runs only if the #if UNITY guard was removed.
            // If the guard were still present, ILlmClient would not have
            // CompleteStreamingAsync in a non-Unity test runner.
            ILlmClient client = new CapturingLlmClient();
            int chunks = 0;
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(
                               request: new LlmCompletionRequest
                               {
                                   AgentRoleId = "Test",
                                   SystemPrompt = "sys",
                                   UserPayload = "hi"
                               }))
            {
                chunks++;
                if (chunk.IsDone) break;
            }

            Assert.GreaterOrEqual(arg1: chunks, arg2: 1, message: "DIM fallback must produce at least one chunk.");
        }

        [Test]
        public async Task IAiOrchestrationService_DimFallback_IsAvailable()
        {
            // Same as above for the orchestration interface.
            IAiOrchestrationService svc = new FallbackOnlyService();
            int chunks = 0;
            await foreach (LlmStreamChunk chunk in svc.RunStreamingAsync(task: new AiTaskRequest())) chunks++;

            Assert.AreEqual(expected: 2, actual: chunks, message: "DIM fallback: 1 text + 1 terminal.");
        }

        private sealed class FallbackOnlyService : IAiOrchestrationService
        {
            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken ct = default)
            {
                return Task.FromResult(result: "dim-result");
            }

            public void CancelTasks(string scope)
            {
            }
        }
    }
}
