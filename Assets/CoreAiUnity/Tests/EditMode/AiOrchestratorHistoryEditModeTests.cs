using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Config;
using CoreAI.Infrastructure.Llm;
#if UNITY_5_3_OR_NEWER
using CoreAI.Infrastructure.Logging;
#endif
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Session;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class AiOrchestratorHistoryEditModeTests
    {
        internal static IActorIdentityProvider TestActorIdentityProvider =>
            new LocalActorIdentityProvider(actorId: "orchestrator-history-test");

        internal sealed class TestAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks { get; set; } = true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        internal sealed class TestLlmClient : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }
            public bool SupportsNativeToolCalling { get; set; }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                LastRequest = request;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "Hello" });
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task FinishProtocolUsesTheRouteCapturedBeforeHeldDispatch(bool initialNative)
        {
            const string role = "Agent";
            TestLlmClient initial = new() { SupportsNativeToolCalling = initialNative };
            TestLlmClient replacement = new() { SupportsNativeToolCalling = !initialNative };
#if UNITY_5_3_OR_NEWER
            RoutingLlmClientEditModeTests.FakeRegistry registry = new(fallback: initial);
            registry.Register(roleId: role, client: initial);
            ILlmClient routing = new RoutingLlmClient(registry: registry);
            void SwitchRoute() => registry.Register(roleId: role, client: replacement);
#else
            SwitchableRoute routing = new() { Selected = initial };
            void SwitchRoute() => routing.Selected = replacement;
#endif
            HeldDispatch held = new(inner: routing);
            AiOrchestrator orchestrator = BuildOrchestrator(llm: held, memory: new InMemoryAgentMemoryStore(),
                policy: BuildToolResultPolicy(roleId: role), settings: new TestSettings { EnableStreaming = false });
            FinishTaskTool first = new();
            Task<LlmCompletionResult> pending = orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = role, Hint = "Verify the world.", FinishTask = first, RequestTools = new ILlmTool[] { first }
            });
            Assert.That(actual: await Task.WhenAny(held.Entered.Task, pending), expression: Is.SameAs(held.Entered.Task));
            SwitchRoute();
            held.Release.SetResult(result: true);
            Assert.IsTrue(condition: (await pending).Ok);

            Assert.IsNull(anObject: replacement.LastRequest);
            Assert.AreEqual(expected: !initialNative, actual: first.UsesTextFallback);
            Assert.AreEqual(expected: initialNative, actual: initial.LastRequest.Tools.Contains(value: first));
            Assert.AreEqual(expected: !initialNative, actual: LlmChatMessageAssembly.Build(request: initial.LastRequest)
                .Any(message => message.Text?.Contains(value: SubAgentOutcome.Instructions) == true));

            FinishTaskTool second = new();
            Assert.IsTrue(condition: (await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = role, Hint = "Check the next world.", FinishTask = second, RequestTools = new ILlmTool[] { second }
            })).Ok);
            Assert.AreEqual(expected: initialNative, actual: second.UsesTextFallback);
            Assert.AreEqual(expected: !initialNative, actual: replacement.LastRequest.Tools.Contains(value: second));
        }

        private sealed class HeldDispatch : ILlmClient, ILlmRequestRouteSource
        {
            private readonly ILlmClient _inner;

            internal HeldDispatch(ILlmClient inner) => _inner = inner;
            internal readonly TaskCompletionSource<bool> Entered = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<bool> Release = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            LlmRoleRouteSnapshot ILlmRequestRouteSource.CaptureRequestRoute(string roleId, string routingProfileId) =>
                ((ILlmRequestRouteSource)_inner).CaptureRequestRoute(roleId: roleId, routingProfileId: routingProfileId);

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Entered.TrySetResult(result: true);
                await Release.Task;
                return await _inner.CompleteAsync(request: request, cancellationToken: cancellationToken);
            }
        }

#if !UNITY_5_3_OR_NEWER
        private sealed class SwitchableRoute : ILlmClient, ILlmRequestRouteSource
        {
            internal ILlmClient Selected;

            LlmRoleRouteSnapshot ILlmRequestRouteSource.CaptureRequestRoute(string roleId, string routingProfileId) =>
                new LlmRoleRouteSnapshot { Client = Selected, ProfileId = routingProfileId };

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default) =>
                (request.CapturedRoute?.Client ?? Selected).CompleteAsync(request: request, cancellationToken: cancellationToken);
        }
#endif

        private sealed class ToolOnlyWhitespaceLlmClient : ILlmClient
        {
            private static readonly LlmToolCallTrace[] Traces =
            {
                new(
                    name: "manage_mods",
                    success: false,
                    durationMs: 12d,
                    source: "native",
                    detail:
                    "{\"success\":false,\"message\":\"manage_mods 'load' failed: attempt to index a function value\"}")
            };

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = " \n ",
                    ExecutedToolCalls = Traces
                });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new LlmStreamChunk
                {
                    IsDone = true,
                    Text = " \n ",
                    ExecutedToolCalls = Traces
                };
                await Task.CompletedTask;
            }
        }

        private sealed class ToolTraceLlmClient : ILlmClient
        {
            private readonly Queue<LlmCompletionResult> _results;

            public ToolTraceLlmClient(params LlmCompletionResult[] results)
            {
                _results = new Queue<LlmCompletionResult>(collection: results ?? Array.Empty<LlmCompletionResult>());
            }

            public LlmCompletionRequest LastRequest { get; private set; }
            public List<LlmCompletionRequest> Requests { get; } = new();
            public int MaxHistoryChars { get; set; } = int.MaxValue;

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                LastRequest = request;
                Requests.Add(item: request);
                if (_results.Count > 0) return Task.FromResult(result: _results.Dequeue());
                if (request.ChatHistory?.Sum(message => message.Text?.Length ?? 0) > MaxHistoryChars)
                    return Task.FromResult(result: new LlmCompletionResult
                        { Ok = false, ErrorCode = LlmErrorCode.ContextLengthExceeded });

                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "Next" });
            }
        }

        private sealed class TestMemoryStore : IAgentMemoryStore
        {
            public List<Ai.ChatMessage> FakeHistory { get; set; } = new();
            public List<(string Role, string Content, bool Persist)> Appended { get; } = new();
            public AgentMemoryState MemoryState { get; set; }
            public int SaveCount { get; private set; }

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = MemoryState;
                return state != null;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                SaveCount++;
                MemoryState = state;
            }

            public void Clear(string roleId)
            {
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                Appended.Add(item: (role, content, persistToDisk));
            }

            public Ai.ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                if (maxMessages > 0 && FakeHistory.Count > maxMessages)
                {
                    int skip = FakeHistory.Count - maxMessages;
                    return FakeHistory.ToArray()[skip..];
                }

                return FakeHistory.ToArray();
            }
        }

        [Test]
        public void ToolSchemaSnapshot_DetachesDeclarationsAndSchemaFromTheirSources()
        {
            const string parameters = "{\"type\":\"object\",\"properties\":{\"word\":{\"type\":\"string\"}}}";
            List<AIFunctionDeclaration> input;
            LlmToolSchemaSnapshot snapshot;
            using (JsonDocument document = JsonDocument.Parse(parameters))
            {
                input = new List<AIFunctionDeclaration>
                {
                    AIFunctionFactory.CreateDeclaration("review", "Review the attempt", document.RootElement),
                    AIFunctionFactory.Create((Func<int, int>)(amount => amount),
                        new AIFunctionFactoryOptions { Name = "practice" })
                };
                snapshot = new LlmToolSchemaSnapshot(input, LlmToolChoiceMode.RequireSpecific, "review");
            }
            input.Clear();

            Assert.That(snapshot.Declarations.Select(declaration => declaration.Name), Is.EqualTo(new[] { "review", "practice" }));
            Assert.That(snapshot.Declarations[0].JsonSchema.GetRawText(), Is.EqualTo(parameters));
            Assert.That(snapshot.Declarations.OfType<AIFunction>(), Is.Empty);
            Assert.That(snapshot.ToolMode, Is.EqualTo(LlmToolChoiceMode.RequireSpecific));
            Assert.That(snapshot.RequiredToolName, Is.EqualTo("review"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task EphemeralTurn_ProjectsLiveHistoryAndReturnsAnswerWithoutRecording(bool streaming)
        {
            const string role = "Teacher";
            const string question = "prior learner question";
            const string answer = "prior teacher answer";
            ToolTraceLlmClient llm = new(new LlmCompletionResult
            {
                Ok = true,
                Content = "service result",
                ExecutedToolCalls = new[] { new LlmToolCallTrace("fixture_tool", true, 1d, "native", "fixture result") }
            });
            TestMemoryStore memory = new()
            {
                MemoryState = new AgentMemoryState { Memory = "known learner preference" },
                FakeHistory = new List<Ai.ChatMessage>
                {
                    new("user", question),
                    new("assistant", answer)
                }
            };
            TestSink sink = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(role, new StubTool("fixture_tool"),
                new StubTool("omitted_tool"));
            policy.EnableMemoryTool(role);
            AiOrchestrator orchestrator = BuildOrchestrator(llm, memory, policy, sink: sink);
            AiTaskRequest request = new()
            {
                RoleId = role,
                SystemPrompt = "shared role system prompt",
                RequestSystemInstructions = "turn-local instructions",
                Hint = "private task payload",
                IsEphemeral = true,
                AllowedToolNames = new[] { "fixture_tool" },
                ForcedToolMode = LlmToolChoiceMode.RequireAny
            };

            string result;
            if (streaming)
            {
                StringBuilder text = new();
                await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(request))
                    text.Append(chunk.Text);
                result = text.ToString();
            }
            else
            {
                result = (await orchestrator.RunTaskResultAsync(request)).Content;
            }

            Assert.That(result, Is.EqualTo("service result"));
            Assert.That(llm.LastRequest.SystemPrompt, Does.Contain(request.SystemPrompt)
                .And.Not.Contain(request.RequestSystemInstructions));
            IList<Microsoft.Extensions.AI.ChatMessage> projected = llm.LastRequest.ChatHistory;
            Assert.That(projected[0].Role, Is.EqualTo(ChatRole.User));
            Assert.That(projected[0].Text, Is.EqualTo(question));
            Assert.That(projected[1].Role, Is.EqualTo(ChatRole.Assistant));
            Assert.That(projected[1].Text, Is.EqualTo(answer));
            Assert.That(projected[2].Role, Is.EqualTo(ChatRole.System));
            Assert.That(projected[2].Text, Does.EndWith(request.RequestSystemInstructions));
            Assert.That(projected.Any(message => message.Text.Contains(memory.MemoryState.Memory)), Is.True);
            Assert.That(llm.LastRequest.Tools.Select(tool => tool.Name), Is.EqualTo(request.AllowedToolNames));
            Assert.That(llm.LastRequest.ForcedToolMode, Is.EqualTo(LlmToolChoiceMode.None));
            Assert.That(memory.Appended, Is.Empty);
            Assert.That(memory.SaveCount, Is.Zero);
            Assert.That(memory.MemoryState.SystemPromptMemorySnapshot, Is.Null);
            Assert.That(sink.Commands, Is.Empty);
        }

        [Test]
        public async Task EphemeralTurn_ProviderFailure_DoesNotRecordItsPayload()
        {
            ToolTraceLlmClient llm = new(new LlmCompletionResult
            {
                Ok = false,
                ErrorCode = LlmErrorCode.PaymentRequired,
                Error = "test provider refused the request"
            });
            TestMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm, memory, BuildToolResultPolicy("Teacher"));

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "private task payload",
                IsEphemeral = true
            });

            Assert.That(result.ErrorCode, Is.EqualTo(LlmErrorCode.PaymentRequired));
            Assert.That(memory.Appended, Is.Empty);
        }

        [Test]
        public async Task EphemeralTurn_ProjectsOrdinarySummaryAndProfileWithoutCommittingEither()
        {
            const string role = "Teacher";
            const string oldMemory = "known preference";
            const string initialSummary = "earlier conversation recap";
            const string assistedSummary = "rewritten recap from the compactor";
            const string hint = "summarize for the host";
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(role, true, 8192, false, 2);
            TestSettings settings = new();

            AiOrchestrator BuildSession(ILlmClient client, out TestMemoryStore memory,
                out InMemoryConversationSummaryStore summaries)
            {
                memory = new TestMemoryStore
                {
                    MemoryState = new AgentMemoryState
                    {
                        SystemPromptMemorySnapshot = oldMemory,
                        Memory = oldMemory + "\nnew observation"
                    }
                };
                memory.FakeHistory.AddRange(Enumerable.Range(0, 7)
                    .Select(index => new Ai.ChatMessage("user", "dialogue part " + index)));
                summaries = new InMemoryConversationSummaryStore();
                summaries.SaveSummary(role, initialSummary);
                return BuildOrchestrator(client, memory, policy,
                    new CheckpointConversationContextManager(summaryStore: summaries,
                        tokenEstimator: new HeuristicTokenEstimator()), settings: settings);
            }

            ToolTraceLlmClient ordinary = new(
                new LlmCompletionResult { Ok = true, Content = assistedSummary },
                new LlmCompletionResult { Ok = true, Content = "ordinary answer" });
            await BuildSession(ordinary, out _, out _)
                .RunTaskAsync(new AiTaskRequest { RoleId = role, Hint = hint });

            ToolTraceLlmClient llm = new(
                new LlmCompletionResult { Ok = true, Content = assistedSummary },
                new LlmCompletionResult { Ok = true, Content = "ephemeral answer" });
            AiOrchestrator orchestrator = BuildSession(llm, out TestMemoryStore memory,
                out InMemoryConversationSummaryStore summaries);

            await orchestrator.RunTaskAsync(new AiTaskRequest
            {
                RoleId = role,
                IsEphemeral = true,
                Hint = hint
            });

            Assert.That(ordinary.LastRequest.ChatHistory[0].Text, Does.Contain(assistedSummary));
            Assert.That(llm.LastRequest.ChatHistory.Where(message => message.Role == ChatRole.User)
                    .Select(message => message.Text),
                Is.EqualTo(ordinary.LastRequest.ChatHistory.Where(message => message.Role == ChatRole.User)
                    .Select(message => message.Text)));
            Assert.That(llm.LastRequest.ChatHistory.Where(message => message.Role == ChatRole.System &&
                    message.Text.StartsWith("## Memory", StringComparison.Ordinal)).Select(message => message.Text),
                Is.EqualTo(ordinary.LastRequest.ChatHistory.Where(message => message.Role == ChatRole.System &&
                    message.Text.StartsWith("## Memory", StringComparison.Ordinal)).Select(message => message.Text)));
            Assert.That(summaries.LoadSummary(role), Is.EqualTo(initialSummary));
            Assert.That(memory.SaveCount, Is.Zero);
            Assert.That(memory.MemoryState.SystemPromptMemorySnapshot, Is.EqualTo(oldMemory));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task HistoryOverride_UsesOnlySuppliedTranscriptWithoutAffectingLiveConversation(bool empty)
        {
            const string role = "Teacher";
            const string liveMessage = "different live conversation";
            const string liveRecap = "different live recap";
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            memory.FakeHistory.Add(new Ai.ChatMessage("user", liveMessage));
            InMemoryConversationSummaryStore summaries = new();
            summaries.SaveSummary(role, liveRecap);
            TestSink sink = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm, memory, BuildToolResultPolicy(role),
                new CheckpointConversationContextManager(summaryStore: summaries), sink: sink);
            IReadOnlyList<Ai.ChatMessage> transcript = empty
                ? Array.Empty<Ai.ChatMessage>()
                : new[] { new Ai.ChatMessage("assistant", "archived conversation reply") };

            await orchestrator.RunTaskAsync(new AiTaskRequest
            {
                RoleId = role,
                ChatHistoryOverride = transcript,
                Hint = "private task payload"
            });

            IEnumerable<string> history = (llm.LastRequest.ChatHistory ??
                new List<Microsoft.Extensions.AI.ChatMessage>())
                .Where(message => message.Role != ChatRole.System)
                .Select(message => message.Text);
            Assert.That(history, Is.EqualTo(transcript.Select(message => message.Content)));
            Assert.That(llm.LastRequest.ForcedToolMode, Is.EqualTo(LlmToolChoiceMode.None));
            Assert.That(summaries.LoadSummary(role), Is.EqualTo(liveRecap));
            Assert.That(memory.Appended, Is.Empty);
            Assert.That(sink.Commands, Is.Empty);
        }

        [Test]
        public async Task QueuedEphemeralTurn_CancelledBeforeDispatch_DoesNotRecordItsPayload()
        {
            const string role = "Teacher";
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm, memory, BuildToolResultPolicy(role));
            using QueuedAiOrchestrator queue = new(orchestrator, new AiOrchestrationQueueOptions());
            using CancellationTokenSource cts = new();
            cts.Cancel();

            await CaptureExceptionAsync<OperationCanceledException>(() => queue.RunTaskResultAsync(new AiTaskRequest
            {
                RoleId = role,
                Hint = "private task payload",
                IsEphemeral = true
            }, cts.Token));

            Assert.That(llm.LastRequest, Is.Null);
            Assert.That(memory.Appended, Is.Empty);
        }

        [Test]
        public async Task EphemeralTurn_ReplaysRetiredToolSchemaWithoutInvocableBindings()
        {
            const string role = "Teacher";
            const string parameters = "{\"type\":\"object\",\"properties\":{\"word\":{\"type\":\"string\"}}}";
            LlmToolSchemaSnapshot snapshot;
            using (JsonDocument document = JsonDocument.Parse(parameters))
            {
                snapshot = new LlmToolSchemaSnapshot(new[]
                {
                    AIFunctionFactory.CreateDeclaration("retired_tool", "A tool no longer on the role",
                        document.RootElement)
                }, LlmToolChoiceMode.RequireAny, "retired_tool");
            }

            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "service result" });
            TestMemoryStore memory = new();
            TestSink sink = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm, memory, BuildToolResultPolicy(role), sink: sink);

            await orchestrator.RunTaskAsync(new AiTaskRequest
            {
                RoleId = role,
                Hint = "private task payload",
                IsEphemeral = true,
                ToolSchemaOverride = snapshot
            });

            Assert.That(llm.LastRequest.Tools.Select(tool => tool.Name), Is.EqualTo(new[] { "retired_tool" }));
            Assert.That(llm.LastRequest.ForcedToolMode, Is.EqualTo(LlmToolChoiceMode.None));
            Assert.That(memory.Appended, Is.Empty);
            Assert.That(memory.SaveCount, Is.Zero);
            Assert.That(sink.Commands, Is.Empty);
        }

        [Test]
        public async Task EphemeralTurn_RevokedGuard_DoesNotPublishCommandOrRecordAnything()
        {
            const string role = "Teacher";
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            TestSink sink = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm, memory, BuildToolResultPolicy(role), sink: sink);
            RevocableTurnGuard guard = new();
            guard.Revoke();

            await CaptureExceptionAsync<OperationCanceledException>(() => orchestrator.RunTaskResultAsync(
                new AiTaskRequest
                {
                    RoleId = role,
                    Hint = "private task payload",
                    IsEphemeral = true,
                    TurnCommitGuard = guard
                }));

            Assert.That(llm.LastRequest, Is.Null);
            Assert.That(memory.Appended, Is.Empty);
            Assert.That(sink.Commands, Is.Empty);
        }

        [Test]
        public async Task RunTaskAsync_ChatSource_EnablesShortTermHistory_ForAgent()
        {
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            memory.FakeHistory.Add(item: new Ai.ChatMessage
            {
                Role = "user",
                Content = "{\"hint\":\"отвечай на русском\",\"ai_task_source\":\"Chat\"}"
            });
            memory.FakeHistory.Add(item: new Ai.ChatMessage
            {
                Role = "assistant",
                Content = "Понял, буду отвечать на русском языке."
            });

            AgentMemoryPolicy policy = new();
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "какие моды есть",
                SourceTag = "Chat"
            });

            Assert.IsFalse(condition: policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.Agent).WithChatHistory,
                message: "Chat source should not mutate the global Agent role policy.");
            Assert.IsNotNull(anObject: llm.LastRequest.ChatHistory);
            List<Microsoft.Extensions.AI.ChatMessage> transcript = llm.LastRequest.ChatHistory
                .Where(m => m.Role != ChatRole.System)
                .ToList();
            Assert.AreEqual(expected: 2, actual: transcript.Count);
            StringAssert.Contains(expected: "отвечай на русском", actual: transcript[index: 0].Text);
            Assert.AreEqual(expected: 2, actual: memory.Appended.Count);
            Assert.IsTrue(condition: memory.Appended[index: 0].Persist,
                message: "the Agent's chat session is persisted, so it is there after a restart");
            Assert.IsTrue(condition: memory.Appended[index: 1].Persist);
        }

        [Test]
        public async Task ChatSessionPersistence_IsARuntimeSwitch_OffOnOff()
        {
            AgentMemoryPolicy policy = new();
            TestMemoryStore memory = new();
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: new TestLlmClient(), commandSink: new TestSink(),
                telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            bool[] persistedAt = new bool[3];
            bool[] switchAt = { false, true, false };
            for (int i = 0; i < switchAt.Length; i++)
            {
                policy.SetChatSessionPersisted(roleId: BuiltInAgentRoleIds.Agent, persisted: switchAt[i]);
                memory.Appended.Clear();
                await orchestrator.RunTaskAsync(task: new AiTaskRequest
                    { RoleId = BuiltInAgentRoleIds.Agent, Hint = "turn " + i, SourceTag = "Chat" });
                persistedAt[i] = memory.Appended[index: 0].Persist;
            }

            CollectionAssert.AreEqual(expected: switchAt, actual: persistedAt,
                message: "each chat turn follows the switch as it is when the turn starts");
            Assert.IsTrue(condition: BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.Agent).PersistChatSession,
                message: "on for the shipped Agent");
        }

        [Test]
        public async Task RunTaskAsync_NonChatSource_KeepsAgentHistoryDisabled()
        {
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            memory.FakeHistory.Add(item: new Ai.ChatMessage
            {
                Role = "user",
                Content = "prior chat"
            });

            AgentMemoryPolicy policy = new();
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "run lua"
            });

            Assert.IsFalse(condition: llm.LastRequest.ChatHistory?.Any(m => m.Role != ChatRole.System) ?? false,
                message:
                "A non-chat Agent request must not inherit prior user/assistant turns; dynamic system tail is allowed.");
            Assert.AreEqual(expected: 0, actual: memory.Appended.Count);
        }

        [Test]
        public async Task RunTaskAsync_ToolOnlyWhitespaceResult_ReturnsToolFailureInsteadOfEmptyValidation()
        {
            ToolOnlyWhitespaceLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(), memoryPolicy: policy,
                structuredPolicy: new CompositeRoleStructuredResponsePolicy(), metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            string result = await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "сделай награду за босса",
                SourceTag = "Chat"
            });

            StringAssert.Contains(expected: "Tool call failed: manage_mods", actual: result);
            StringAssert.Contains(expected: "attempt to index a function value", actual: result);
            Assert.That(actual: result, expression: Does.Not.Contain(expected: "structured validation failed"));
        }

        [Test]
        public async Task RunStreamingAsync_ToolOnlyWhitespaceResult_StreamsToolFailureInsteadOfEmptyValidation()
        {
            ToolOnlyWhitespaceLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(), memoryPolicy: policy,
                structuredPolicy: new CompositeRoleStructuredResponsePolicy(), metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            string text = "";
            List<string> errors = new();
            bool sawDone = false;
            bool sawFallbackBeforeDone = false;
            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(task: new AiTaskRequest
                           {
                               RoleId = BuiltInAgentRoleIds.Agent,
                               Hint = "сделай награду за босса",
                               SourceTag = "Chat"
                           }))
            {
                text += chunk.Text ?? "";
                if (!sawDone && (chunk.Text ?? "").Contains(value: "Tool call failed: manage_mods"))
                    sawFallbackBeforeDone = true;

                if (chunk.IsDone) sawDone = true;

                if (!string.IsNullOrEmpty(value: chunk.Error)) errors.Add(item: chunk.Error);
            }

            Assert.AreEqual(expected: 0, actual: errors.Count, message: string.Join(separator: "\n", values: errors));
            Assert.IsTrue(condition: sawDone,
                message: "Streaming should still emit a terminal chunk after the fallback text.");
            Assert.IsTrue(condition: sawFallbackBeforeDone,
                message: "Fallback text must arrive before IsDone for collect helpers.");
            StringAssert.Contains(expected: "Tool call failed: manage_mods", actual: text);
            StringAssert.Contains(expected: "attempt to index a function value", actual: text);
        }

        [Test]
        public async Task RunTaskAsync_PersistsToolResults_ByPolicy_AndReplaysAsUserHistory()
        {
            LlmToolCallTrace[] traces =
            {
                new(name: "lookup_inventory", success: true, durationMs: 3d, source: "native",
                    detail: "{\"message\":\"found sword\"}"),
                new(name: "lookup_inventory", success: true, durationMs: 4d, source: "native",
                    detail: "{\"message\":\"found sword\"}"),
                new(name: "write_memory", success: false, durationMs: 5d, source: "native",
                    detail: "{\"error\":\"permission denied\"}")
            };

            TestMemoryStore compactMemory = new();
            ToolTraceLlmClient compactLlm = new(
                new LlmCompletionResult
                {
                    Ok = true,
                    Content = "Done",
                    ExecutedToolCalls = traces
                },
                new LlmCompletionResult { Ok = true, Content = "Next" });
            AgentMemoryPolicy compactPolicy = BuildToolResultPolicy(roleId: "tool_role");
            compactPolicy.SetToolResultMemoryPolicy(roleId: "tool_role", policy: ToolResultMemoryPolicy.CompactSummary);
            AiOrchestrator compactOrchestrator =
                BuildOrchestrator(llm: compactLlm, memory: compactMemory, policy: compactPolicy);

            await compactOrchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "tool_role", Hint = "tools" });

            Assert.AreEqual(expected: 3, actual: compactMemory.Appended.Count);
            Assert.AreEqual(expected: "tool", actual: compactMemory.Appended[index: 2].Role);
            string compactToolMessage = compactMemory.Appended[index: 2].Content;
            StringAssert.Contains(expected: "## Tool Results", actual: compactToolMessage);
            StringAssert.Contains(expected: "lookup_inventory", actual: compactToolMessage);
            StringAssert.Contains(expected: "write_memory", actual: compactToolMessage);
            Assert.AreEqual(expected: 1,
                actual: CountOccurrences(value: compactToolMessage, needle: "lookup_inventory"),
                message: "Duplicate tool traces in one turn should be collapsed.");

            foreach ((string role, string content, bool _) in compactMemory.Appended)
                compactMemory.FakeHistory.Add(item: new Ai.ChatMessage { Role = role, Content = content });

            await compactOrchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "tool_role", Hint = "next" });

            Assert.IsNotNull(anObject: compactLlm.LastRequest.ChatHistory);
            Microsoft.Extensions.AI.ChatMessage replayedToolMessage = null;
            foreach (Microsoft.Extensions.AI.ChatMessage message in compactLlm.LastRequest.ChatHistory)
                if ((message.Text ?? "").Contains(value: "lookup_inventory"))
                {
                    replayedToolMessage = message;
                    break;
                }

            Assert.IsNotNull(anObject: replayedToolMessage);
            Assert.AreEqual(expected: ChatRole.User, actual: replayedToolMessage.Role,
                message: "Stored tool results must replay as provider-safe user observations.");
            StringAssert.Contains(expected: "tool_result name=lookup_inventory status=ok",
                actual: replayedToolMessage.Text,
                message: "Tool results reach the model as machine records.");
            StringAssert.DoesNotContain(expected: "## Tool Results", actual: replayedToolMessage.Text,
                message: "The markdown heading is what a model copies back into its own reply; it must not reach it.");

            TestMemoryStore errorsOnlyMemory = new();
            ToolTraceLlmClient errorsOnlyLlm = new(new LlmCompletionResult
            {
                Ok = true,
                Content = "Done",
                ExecutedToolCalls = traces
            });
            AgentMemoryPolicy errorsOnlyPolicy = BuildToolResultPolicy(roleId: "tool_role");
            errorsOnlyPolicy.SetToolResultMemoryPolicy(roleId: "tool_role", policy: ToolResultMemoryPolicy.ErrorsOnly);
            AiOrchestrator errorsOnlyOrchestrator =
                BuildOrchestrator(llm: errorsOnlyLlm, memory: errorsOnlyMemory, policy: errorsOnlyPolicy);

            await errorsOnlyOrchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "tool_role", Hint = "tools" });

            Assert.AreEqual(expected: 3, actual: errorsOnlyMemory.Appended.Count);
            string errorsOnlyToolMessage = errorsOnlyMemory.Appended[index: 2].Content;
            StringAssert.Contains(expected: "write_memory", actual: errorsOnlyToolMessage);
            StringAssert.DoesNotContain(expected: "lookup_inventory", actual: errorsOnlyToolMessage);

            TestMemoryStore noneMemory = new();
            ToolTraceLlmClient noneLlm = new(new LlmCompletionResult
            {
                Ok = true,
                Content = "Done",
                ExecutedToolCalls = traces
            });
            AgentMemoryPolicy nonePolicy = BuildToolResultPolicy(roleId: "tool_role");
            nonePolicy.SetToolResultMemoryPolicy(roleId: "tool_role", policy: ToolResultMemoryPolicy.None);
            AiOrchestrator noneOrchestrator = BuildOrchestrator(llm: noneLlm, memory: noneMemory, policy: nonePolicy);

            await noneOrchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "tool_role", Hint = "tools" });

            Assert.AreEqual(expected: 2, actual: noneMemory.Appended.Count);
            Assert.IsFalse(condition: noneMemory.Appended.Exists(m => m.Role == "tool"));
        }

        [Test]
        public async Task RunTaskAsync_FullToolResultMemory_PersistsCompleteOutput_CompactKeepsSummary()
        {
            string completeOutput = "summary " + new string(c: 'a', count: 260) +
                                    "\nFULL_SENTINEL: exact tool output line";
            LlmToolCallTrace[] traces =
            {
                new(name: "inspect_scene", success: true, durationMs: 7d, source: "native", detail: completeOutput)
            };

            TestMemoryStore fullMemory = new();
            ToolTraceLlmClient fullLlm = new(new LlmCompletionResult
            {
                Ok = true,
                Content = "Done",
                ExecutedToolCalls = traces
            });
            AgentMemoryPolicy fullPolicy = BuildToolResultPolicy(roleId: "full_tool_role");
            fullPolicy.SetToolResultMemoryPolicy(roleId: "full_tool_role", policy: ToolResultMemoryPolicy.Full);
            AiOrchestrator fullOrchestrator = BuildOrchestrator(llm: fullLlm, memory: fullMemory, policy: fullPolicy);

            await fullOrchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "full_tool_role", Hint = "tools" });

            string fullToolMessage = fullMemory.Appended[index: 2].Content;
            StringAssert.Contains(expected: "## Tool Results", actual: fullToolMessage);
            StringAssert.Contains(expected: "Detail:", actual: fullToolMessage);
            StringAssert.Contains(expected: "FULL_SENTINEL: exact tool output line", actual: fullToolMessage);

            TestMemoryStore compactMemory = new();
            ToolTraceLlmClient compactLlm = new(new LlmCompletionResult
            {
                Ok = true,
                Content = "Done",
                ExecutedToolCalls = traces
            });
            AgentMemoryPolicy compactPolicy = BuildToolResultPolicy(roleId: "compact_tool_role");
            compactPolicy.SetToolResultMemoryPolicy(roleId: "compact_tool_role", policy: ToolResultMemoryPolicy.CompactSummary);
            AiOrchestrator compactOrchestrator =
                BuildOrchestrator(llm: compactLlm, memory: compactMemory, policy: compactPolicy);

            await compactOrchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "compact_tool_role", Hint = "tools" });

            string compactToolMessage = compactMemory.Appended[index: 2].Content;
            StringAssert.Contains(expected: "## Tool Results", actual: compactToolMessage);
            StringAssert.DoesNotContain(expected: "Detail:", actual: compactToolMessage);
            StringAssert.DoesNotContain(expected: "FULL_SENTINEL: exact tool output line", actual: compactToolMessage);
            Assert.AreEqual(expected: 2, actual: compactToolMessage.Split(separator: '\n').Length,
                message: "CompactSummary should persist the heading plus one compact line for one tool call.");
        }

        [Test]
        public async Task RunTaskAsync_PersistedAssistantHistory_StripsThinkReasoning()
        {
            // FINDING-7: hidden reasoning (observed up to ~16k chars) was persisted verbatim into
            // conversation history; the chat panel clamp is visual only. Persisting must strip it.
            string reasoning = "<think>" + new string(c: 'r', count: 16000) + "</think>";
            TestMemoryStore memory = new();
            ToolTraceLlmClient llm = new(new LlmCompletionResult
            {
                Ok = true,
                Content = reasoning + "Visible answer"
            });
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "think_role");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            string result = await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "think_role", Hint = "hi" });

            StringAssert.Contains(expected: "Visible answer", actual: result);
            Assert.AreEqual(expected: "assistant", actual: memory.Appended[index: 1].Role);
            Assert.AreEqual(expected: "Visible answer", actual: memory.Appended[index: 1].Content,
                message: "Persisted assistant history must contain only the visible answer.");
            Assert.That(actual: memory.Appended[index: 1].Content, expression: Does.Not.Contain(expected: "<think>"));
        }

        [Test]
        public void StripReasoningForHistory_HandlesThinkBlockShapes()
        {
            Assert.AreEqual(expected: "Visible",
                actual: AiOrchestrator.StripReasoningForHistory(content: "<think>hidden</think>Visible"));
            Assert.AreEqual(expected: "answer",
                actual: AiOrchestrator.StripReasoningForHistory(content: "orphan hidden</think>answer"),
                message: "Orphan close tag: leading text is hidden reasoning.");
            Assert.AreEqual(expected: "",
                actual: AiOrchestrator.StripReasoningForHistory(content: "<think>" + new string(c: 'x', count: 16000)),
                message: "Unterminated reasoning blob must not be persisted.");

            string plain = "No reasoning here.";
            Assert.AreSame(expected: plain, actual: AiOrchestrator.StripReasoningForHistory(content: plain),
                message: "Content without think markers is returned unchanged (no allocation).");
        }

        /// <summary>
        /// Store double whose appends are visible to the next read, unlike <see cref="TestMemoryStore"/>.
        /// </summary>
        private sealed class LiveTestMemoryStore : IAgentMemoryStore
        {
            public List<Ai.ChatMessage> History { get; } = new();

            public List<(string Role, string Content, bool Persist)> Appended { get; } = new();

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
                History.Clear();
            }

            public void ClearChatHistory(string roleId)
            {
                History.Clear();
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                Appended.Add(item: (role, content, persistToDisk));
                History.Add(item: new Ai.ChatMessage { Role = role, Content = content });
            }

            public Ai.ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                if (maxMessages > 0 && History.Count > maxMessages)
                    return History.ToArray()[(History.Count - maxMessages)..];

                return History.ToArray();
            }
        }

        private sealed class ThrowOnUserMemoryStore : IAgentMemoryStore
        {
            public List<(string Role, string Content)> Appended { get; } = new();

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
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                if (role == "user") throw new InvalidOperationException(message: "user append failed");

                Appended.Add(item: (role, content));
            }

            public Ai.ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<Ai.ChatMessage>();
            }
        }

        private sealed class ThrowAfterCommittedUserAppendMemoryStore : IAgentMemoryStore
        {
            private bool _throwNextUserAppend = true;

            public List<(string Role, string Content)> Appended { get; } = new();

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
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                Appended.Add(item: (role, content));
                if (role == "user" && _throwNextUserAppend)
                {
                    _throwNextUserAppend = false;
                    throw new InvalidOperationException(message: "committed user append failed");
                }
            }

            public Ai.ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<Ai.ChatMessage>();
            }
        }

        private sealed class RoleScopedLiveMemoryStore : IAgentMemoryStore
        {
            private readonly Dictionary<string, List<Ai.ChatMessage>> _history = new();

            public List<(string RoleId, string MessageRole, string Content, bool Persist)> Appended { get; } = new();

            /// <summary>How many times <see cref="GetChatHistory"/> was called, whatever the cap.</summary>
            public int HistoryReads { get; private set; }

            public void Seed(string roleId, string role, string content)
            {
                GetOrCreate(roleId: roleId).Add(item: new Ai.ChatMessage { Role = role, Content = content });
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
                _history.Remove(key: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
                _history.Remove(key: roleId);
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                Appended.Add(item: (roleId, role, content, persistToDisk));
                GetOrCreate(roleId: roleId).Add(item: new Ai.ChatMessage { Role = role, Content = content });
            }

            public Ai.ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                HistoryReads++;
                if (!_history.TryGetValue(key: roleId, value: out List<Ai.ChatMessage> messages))
                    return Array.Empty<Ai.ChatMessage>();

                if (maxMessages > 0 && messages.Count > maxMessages)
                    return messages.ToArray()[(messages.Count - maxMessages)..];

                return messages.ToArray();
            }

            private List<Ai.ChatMessage> GetOrCreate(string roleId)
            {
                if (!_history.TryGetValue(key: roleId, value: out List<Ai.ChatMessage> messages))
                {
                    messages = new List<Ai.ChatMessage>();
                    _history[key: roleId] = messages;
                }

                return messages;
            }
        }

        private sealed class CancelingContextManager : IAsyncConversationContextManager
        {
            public ConversationContextSnapshot BuildSnapshot(
                string roleId,
                Ai.ChatMessage[] history,
                AgentMemoryPolicy.RoleMemoryConfig roleConfig,
                ConversationContextBuildArgs buildArgs = null)
            {
                throw new InvalidOperationException(message: "async path expected");
            }

            public Task<ConversationContextSnapshot> BuildSnapshotAsync(
                string roleId,
                Ai.ChatMessage[] history,
                AgentMemoryPolicy.RoleMemoryConfig roleConfig,
                ConversationContextBuildArgs buildArgs,
                string orchestrationTraceId,
                CancellationToken cancellationToken)
            {
                return Task.FromCanceled<ConversationContextSnapshot>(cancellationToken: cancellationToken);
            }
        }

        private sealed class CancelingLlmClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromException<LlmCompletionResult>(
                    exception: new OperationCanceledException(message: "provider timeout"));
            }
        }

        private sealed class CancelOnceThenSucceedLlmClient : ILlmClient
        {
            private bool _cancelNext = true;

            public List<LlmCompletionRequest> Requests { get; } = new();

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                if (_cancelNext)
                {
                    _cancelNext = false;
                    return Task.FromException<LlmCompletionResult>(
                        exception: new OperationCanceledException(message: "provider timeout"));
                }

                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "recovered" });
            }
        }

        /// <summary>
        /// Streams some visible text and then dies mid-turn (dropped connection, 402, provider fault).
        /// Flip <see cref="FailNextStream"/> to let the next turn answer normally, so a test can inspect
        /// what the FOLLOW-UP request carried as history.
        /// </summary>
        private sealed class FailingMidStreamLlmClient : ILlmClient
        {
            public List<LlmCompletionRequest> Requests { get; } = new();

            public bool FailNextStream { get; set; } = true;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "buffered" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                Requests.Add(item: request);
                if (FailNextStream)
                {
                    yield return new LlmStreamChunk { Text = "начинаю отве" };
                    yield return new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = "HTTP 402 payment required",
                        ErrorCode = LlmErrorCode.PaymentRequired
                    };
                    yield break;
                }

                yield return new LlmStreamChunk { Text = "полный ответ", IsDone = true };
            }
        }

        [Test]
        public async Task RunTaskAsync_TurnFails_UserMessageStillReachesTheNextRequestAsHistory()
        {
            // WHY: the user turn was persisted only by the success path, while the host had already
            // rendered the message and stored it server-side. A 402 / timeout / cancelled turn therefore
            // erased the question from the model's view - the learner was answered as if they never asked.
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    Error = "HTTP 402 payment required",
                    ErrorCode = LlmErrorCode.PaymentRequired
                },
                new LlmCompletionResult { Ok = true, Content = "Отвечаю" });
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "почему цикл не останавливается?"
            });

            Assert.AreEqual(expected: 1, actual: memory.Appended.Count,
                message: "A failed turn must persist the user message and nothing else.");
            Assert.AreEqual(expected: "Teacher", actual: memory.Appended[index: 0].RoleId);
            Assert.AreEqual(expected: "user", actual: memory.Appended[index: 0].MessageRole);
            Assert.AreEqual(expected: "почему цикл не останавливается?", actual: memory.Appended[index: 0].Content,
                message: "History must contain the exact raw Hint, without telemetry/runtime envelopes.");
            Assert.IsFalse(
                condition: llm.Requests[index: 0].ChatHistory != null &&
                           llm.Requests[index: 0].ChatHistory.Any(m =>
                               (m.Text ?? "").Contains(value: "почему цикл не останавливается?")),
                message:
                "The turn's own message travels as the user payload; it must not also sit in that turn's history.");

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "и что теперь?" });

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.AreEqual(expected: 1,
                actual: llm.Requests[index: 1].ChatHistory.Count(m =>
                    m.Role == ChatRole.User && m.Text == "почему цикл не останавливается?"),
                message: "The next request must see the failed question exactly once in the correct role history.");
            Assert.AreEqual(expected: 2, actual: memory.Appended.Count(m => m.MessageRole == "user"),
                message: "The latch must be per turn rather than shared across orchestrator calls.");
        }

        private static readonly LlmToolCallTrace[] BuildThenTimeoutTraces =
        {
            new(name: "execute_lua", success: true, durationMs: 12d, source: "native",
                detail: "{\"Success\":true,\"Output\":\"built 4 walls\"}"),
            new(name: "get_mod_logs", success: false, durationMs: 30000d, source: "timeout",
                detail: "Error: Tool 'get_mod_logs' timed out after 30000ms")
        };

        [Test]
        public async Task RunTaskAsync_TurnFailsAfterTools_RecordsWhatTheyDid_UnderALineThatSaysItEnded()
        {
            // WHY: with the user message alone the next request read the failed one as still waiting, and a small
            // model answering a different request went on to redo the old one without knowing its walls stood.
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    Error = "Tool 'get_mod_logs' timed out after 30000ms",
                    ErrorCode = LlmErrorCode.Timeout,
                    ExecutedToolCalls = BuildThenTimeoutTraces
                },
                new LlmCompletionResult { Ok = true, Content = "Done" });
            RoleScopedLiveMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory,
                policy: BuildToolResultPolicy(roleId: "Teacher"));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "build a hut" });

            CollectionAssert.AreEqual(expected: new[] { "user", "tool" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "the user message, then what the tools did; no assistant turn, since nothing was answered");
            string record = memory.Appended[index: 1].Content;
            StringAssert.StartsWith(
                expected: "turn_ended status=timeout answer=none reason=Tool 'get_mod_logs' timed out after 30000ms\n",
                actual: record);
            StringAssert.Contains(expected: "execute_lua", actual: record);
            StringAssert.Contains(expected: "get_mod_logs", actual: record);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "now a door" });

            string seen = string.Join(separator: "\n", values: llm.Requests[index: 1].ChatHistory.Select(m => m.Text));
            StringAssert.Contains(expected: "turn_ended status=timeout answer=none", actual: seen,
                message: "the next request reads that it ended");
            StringAssert.Contains(expected: "tool_result name=execute_lua status=ok", actual: seen,
                message: "and what had run");
        }

        [Test]
        public async Task RunTaskAsync_SameWordsAfterATurnThatFailedAfterTools_AreANewAttempt()
        {
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    Error = "Tool 'get_mod_logs' timed out after 30000ms",
                    ErrorCode = LlmErrorCode.Timeout,
                    ExecutedToolCalls = BuildThenTimeoutTraces
                },
                new LlmCompletionResult { Ok = true, Content = "Done" });
            RoleScopedLiveMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory,
                policy: BuildToolResultPolicy(roleId: "Teacher"));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "build a hut" });
            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "build a hut" });

            CollectionAssert.AreEqual(expected: new[] { "user", "tool", "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "a user message followed by a tool record is not unanswered: the retry is its own turn");
        }

        [Test]
        public async Task RunTaskAsync_TurnFailsAfterTools_ToolResultMemoryNone_RecordsOnlyTheUserMessage_NegativeTwin()
        {
            ToolTraceLlmClient llm = new(new LlmCompletionResult
            {
                Ok = false,
                Error = "Tool 'get_mod_logs' timed out after 30000ms",
                ErrorCode = LlmErrorCode.Timeout,
                ExecutedToolCalls = BuildThenTimeoutTraces
            });
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            policy.SetToolResultMemoryPolicy(roleId: "Teacher", policy: ToolResultMemoryPolicy.None);
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "build a hut" });

            CollectionAssert.AreEqual(expected: new[] { "user" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "a role that keeps no tool records keeps none for a failed turn either");
        }

        /// <summary>Streams a call's result, then ends the turn with a timeout chunk that carries the executed calls.</summary>
        private sealed class TimeoutAfterToolsStreamLlmClient : ILlmClient
        {
            public List<LlmCompletionRequest> Requests { get; } = new();

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "buffered" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                Requests.Add(item: request);
                yield return new LlmStreamChunk { Text = "Building..." };
                yield return new LlmStreamChunk
                {
                    IsDone = true,
                    Error = "Tool 'get_mod_logs' timed out after 30000ms",
                    ErrorCode = LlmErrorCode.Timeout,
                    ExecutedToolCalls = BuildThenTimeoutTraces
                };
            }
        }

        [Test]
        public async Task RunStreamingAsync_TurnFailsAfterTools_RecordsWhatTheyDid_UnderALineThatSaysItEnded()
        {
            TimeoutAfterToolsStreamLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory,
                policy: BuildToolResultPolicy(roleId: "Teacher"));

            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest
                                   { RoleId = "Teacher", SourceTag = "Chat", Hint = "build a hut" }))
            {
            }

            CollectionAssert.AreEqual(expected: new[] { "user", "tool" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray());
            StringAssert.StartsWith(expected: "turn_ended status=timeout answer=none reason=",
                actual: memory.Appended[index: 1].Content);
            Assert.AreEqual(expected: "build a hut", actual: memory.Appended[index: 0].Content);
        }

        [Test]
        public async Task RunTaskAsync_SuccessfulTurn_RecordsUserMessageExactlyOnce()
        {
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "Ответ" });
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "как устроен list?" });

            Assert.AreEqual(expected: 1, actual: memory.Appended.Count(m => m.MessageRole == "user"),
                message: "Recording the user turn on failure must not double-write it on success.");
            CollectionAssert.AreEqual(expected: new[] { "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "The user turn must still be persisted before the assistant answer.");
            Assert.AreEqual(expected: "Teacher", actual: memory.Appended[index: 0].RoleId);
            Assert.AreEqual(expected: "как устроен list?", actual: memory.Appended[index: 0].Content);
        }

        [Test]
        public async Task RunTaskAsync_EmptyResponse_RecordsUserAndNoAssistant()
        {
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = string.Empty });
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "empty" });

            CollectionAssert.AreEqual(expected: new[] { "user" },
                actual: memory.Appended.Select(m => m.Role).ToArray());
        }

        [Test]
        public async Task RunTaskAsync_ContextOverflowRetry_DoesNotLeakUserMessageIntoTheRetryHistory()
        {
            // WHY: the overflow retry rebuilds the request from the store. Recording the user turn before the
            // retry would send the same message twice AND grow the prompt the retry exists to shrink.
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = LlmErrorCode.ContextLengthExceeded,
                    Error = "context too long"
                },
                new LlmCompletionResult { Ok = true, Content = "ok" });
            // WHY: a store whose appends are visible to the next read lets the retry expose self-history.
            LiveTestMemoryStore memory = new();
            memory.History.Add(item: new Ai.ChatMessage { Role = "user", Content = "прошлый вопрос" });
            memory.History.Add(item: new Ai.ChatMessage { Role = "assistant", Content = "прошлый ответ" });
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            TestSettings settings = new() { MaxContextOverflowRetries = 1 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "переполняющий вопрос"
            });

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.IsTrue(
                condition: llm.Requests[index: 1].ChatHistory
                    .Any(m => (m.Text ?? "").Contains(value: "прошлый ответ")),
                message: "precondition: the retry really does rebuild its history from the store.");
            Assert.IsFalse(
                condition: llm.Requests[index: 1].ChatHistory
                    .Any(m => (m.Text ?? "").Contains(value: "переполняющий вопрос")),
                message: "The retry must not replay the in-flight user message as history.");
            Assert.AreEqual(expected: 1, actual: memory.Appended.Count(m => m.Role == "user"),
                message: "Two internal passes are still ONE turn and one user message.");
        }

        [Test]
        public async Task RunTaskAsync_ContextOverflowRetriesExhausted_RecordsUserAfterTheLastRequest()
        {
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = LlmErrorCode.ContextLengthExceeded,
                    Error = "context too long"
                },
                new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = LlmErrorCode.ContextLengthExceeded,
                    Error = "still too long"
                });
            LiveTestMemoryStore memory = new();
            memory.History.Add(item: new Ai.ChatMessage { Role = "user", Content = "previous" });
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            TestSettings settings = new() { MaxContextOverflowRetries = 1 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "current" });

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count,
                message: "precondition: the configured retry must be exhausted.");
            Assert.IsTrue(condition: llm.Requests.All(r =>
                    r.ChatHistory == null || r.ChatHistory.All(m => !(m.Text ?? "").Contains(value: "current"))),
                message: "The in-flight turn must not enter any overflow retry's history.");
            CollectionAssert.AreEqual(expected: new[] { "user" },
                actual: memory.Appended.Select(m => m.Role).ToArray());
        }

        [Test]
        public async Task RunStreamingAsync_StreamDiesMidTurn_StillRecordsUserMessageOnce()
        {
            FailingMidStreamLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(task: new AiTaskRequest
                           {
                               RoleId = "Teacher",
                               Hint = "объясни рекурсию"
                           }))
            {
            }

            Assert.AreEqual(expected: 1, actual: memory.Appended.Count,
                message: "A stream that died mid-turn persists the user message and no assistant turn.");
            Assert.AreEqual(expected: "Teacher", actual: memory.Appended[index: 0].RoleId);
            Assert.AreEqual(expected: "user", actual: memory.Appended[index: 0].MessageRole);
            Assert.AreEqual(expected: "объясни рекурсию", actual: memory.Appended[index: 0].Content);

            llm.FailNextStream = false;
            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(task: new AiTaskRequest
                           {
                               RoleId = "Teacher",
                               Hint = "продолжай"
                           }))
            {
            }

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.AreEqual(expected: 1,
                actual: llm.Requests[index: 1].ChatHistory.Count(m =>
                    m.Role == ChatRole.User && m.Text == "объясни рекурсию"),
                message: "The next streamed turn must see the broken-stream question exactly once.");
            Assert.AreEqual(expected: 2, actual: memory.Appended.Count(m => m.MessageRole == "user"),
                message: "A following stream must get a fresh per-turn latch.");
        }

        [Test]
        public async Task RunStreamingAsync_SuccessfulTurn_RecordsUserBeforeAssistantExactlyOnce()
        {
            FailingMidStreamLlmClient llm = new() { FailNextStream = false };
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", Hint = "stream success" }))
            {
            }

            CollectionAssert.AreEqual(expected: new[] { "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "The core success path must record user first; wrapper teardown must not duplicate it.");
            Assert.AreEqual(expected: "Teacher", actual: memory.Appended[index: 0].RoleId);
            Assert.AreEqual(expected: "stream success", actual: memory.Appended[index: 0].Content);
        }

        /// <summary>
        /// One stream carries SEVERAL replies: after every tool round the model starts speaking again. The
        /// accumulator must separate them with a blank line; in production it glued them together and the learner
        /// read "Проверь себя:**Ход завершён — ждём ответ ученика на карточке.**" - and that same glued string
        /// travelled into the role history and into <c>ApplyAiGameCommand</c>.
        /// </summary>
        [Test]
        public async Task RunStreamingAsync_ChunkStartsNewMessage_SeparatesMessagesInAccumulatedTurn()
        {
            SegmentedStreamLlmClient llm = new(
                new LlmStreamChunk { Text = "Проверь себя:" },
                new LlmStreamChunk { Text = "**Ход завершён.**", StartsNewMessage = true });
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", Hint = "две реплики" }))
            {
            }

            string assistant = memory.Appended.Single(m => m.MessageRole == "assistant").Content;
            Assert.That(actual: assistant, expression: Does.Not.Contain(expected: "себя:**Ход"),
                message: "Two replies from the teacher have no right to be glued together.");
            Assert.That(actual: assistant, expression: Does.Contain(expected: "Проверь себя:\n\n**Ход завершён.**"));
        }

        /// <summary>
        /// Without a boundary flag the accumulator behaves exactly as before: ordinary deltas of one reply are
        /// concatenated tightly, and a separator never appears by itself.
        /// </summary>
        [Test]
        public async Task RunStreamingAsync_WithoutNewMessageFlag_KeepsPlainConcatenation()
        {
            SegmentedStreamLlmClient llm = new(
                new LlmStreamChunk { Text = "Проверь " },
                new LlmStreamChunk { Text = "себя." });
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", Hint = "одна реплика" }))
            {
            }

            Assert.AreEqual(expected: "Проверь себя.",
                actual: memory.Appended.Single(m => m.MessageRole == "assistant").Content);
        }

        /// <summary>
        /// A client that emits pre-scripted chunks: it gives the test direct control over the message boundary flag,
        /// which in production is set by <c>MeaiLlmClient</c> on the first visible chunk of a new iteration.
        /// </summary>
        private sealed class SegmentedStreamLlmClient : ILlmClient
        {
            private readonly LlmStreamChunk[] _chunks;

            public SegmentedStreamLlmClient(params LlmStreamChunk[] chunks)
            {
                _chunks = chunks;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "buffered" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                foreach (LlmStreamChunk chunk in _chunks) yield return chunk;

                yield return new LlmStreamChunk { IsDone = true, Text = string.Empty };
            }
        }

        [Test]
        public async Task RunStreamingAsync_ConsumerAbandonsTurn_RecordsUserMessageOnceAndNothingElse()
        {
            // WHY: the learner presses Stop (or the panel drops a superseded turn) and the consumer stops
            // pulling. Their message stays on screen, so it must stay in history too - exactly once, with
            // no half-written assistant turn beside it.
            FailingMidStreamLlmClient llm = new();
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(task: new AiTaskRequest
                           {
                               RoleId = "Teacher",
                               Hint = "что такое словарь?"
                           }))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    break;

            CollectionAssert.AreEqual(expected: new[] { "user" }, actual: memory.Appended.Select(m => m.Role).ToArray(),
                message:
                "An abandoned turn leaves exactly the user message - no duplicate, no partial assistant turn.");
            StringAssert.Contains(expected: "что такое словарь?", actual: memory.Appended[index: 0].Content);
        }

        [Test]
        public async Task RunTaskAsync_CancelledDuringInitialBuild_StillRecordsUserOnce()
        {
            ToolTraceLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            memory.Seed(roleId: "Agent", role: "user", content: "previous");
            AgentMemoryPolicy policy = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy,
                contextManager: new CancelingContextManager());
            using CancellationTokenSource cts = new();
            cts.Cancel();

            await CaptureExceptionAsync<OperationCanceledException>(() => orchestrator.RunTaskAsync(
                task: new AiTaskRequest
                {
                    RoleId = "Agent",
                    SourceTag = "Chat",
                    Hint = "cancelled build"
                }, cancellationToken: cts.Token));

            CollectionAssert.AreEqual(expected: new[] { "Agent" },
                actual: memory.Appended.Select(m => m.RoleId).ToArray());
            CollectionAssert.AreEqual(expected: new[] { "user" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray());
            Assert.AreEqual(expected: "cancelled build", actual: memory.Appended[index: 0].Content);
            Assert.IsTrue(condition: memory.Appended[index: 0].Persist,
                message:
                "Chat source must use the Agent's chat-session history config when bundle construction cancels.");
            Assert.AreEqual(expected: 0, actual: llm.Requests.Count,
                message: "The cancellation must happen before provider dispatch.");
        }

        [Test]
        public async Task RunStreamingAsync_CancelledDuringInitialBuild_StillRecordsUserOnce()
        {
            ToolTraceLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            memory.Seed(roleId: "Agent", role: "user", content: "previous");
            AgentMemoryPolicy policy = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy,
                contextManager: new CancelingContextManager());
            using CancellationTokenSource cts = new();
            cts.Cancel();

            await CaptureExceptionAsync<OperationCanceledException>(async () =>
            {
                await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(
                                   task: new AiTaskRequest
                                   {
                                       RoleId = "Agent",
                                       SourceTag = "Chat",
                                       Hint = "cancelled stream build"
                                   },
                                   cancellationToken: cts.Token))
                {
                }
            });

            CollectionAssert.AreEqual(expected: new[] { "Agent" },
                actual: memory.Appended.Select(m => m.RoleId).ToArray());
            CollectionAssert.AreEqual(expected: new[] { "user" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray());
            Assert.AreEqual(expected: "cancelled stream build", actual: memory.Appended[index: 0].Content);
            Assert.IsTrue(condition: memory.Appended[index: 0].Persist, message: "the Agent's chat session");
            Assert.AreEqual(expected: 0, actual: llm.Requests.Count,
                message: "The cancellation must happen before provider dispatch.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task QueuedTurn_RevokedAfterProviderEntry_LeavesNextConversationIntact(bool providerCancels)
        {
            const string role = "Teacher";
            const string marker = "New conversation marker";
            InMemoryAgentMemoryStore memory = new();
            DeferredTurnLlmClient llm = new(providerCancels);
            TestSink sink = new();
            AiOrchestrator orchestrator = BuildOrchestrator(
                llm, memory, BuildToolResultPolicy(role), settings: new TestSettings { EnableStreaming = false }, sink: sink);
            using QueuedAiOrchestrator queue = new(orchestrator, new AiOrchestrationQueueOptions());
            using CancellationTokenSource cancellation = new();
            RevocableTurnGuard guard = new();
            Task<LlmCompletionResult> turn = queue.RunTaskResultAsync(
                new AiTaskRequest { RoleId = role, Hint = "Old question", TurnCommitGuard = guard },
                cancellation.Token);
            await WaitForProviderAsync(llm.Entered.Task, turn);

            guard.Revoke();
            cancellation.Cancel();
            memory.ClearChatHistory(role);
            memory.AppendChatMessage(role, "user", marker);
            llm.Resume.TrySetResult(true);
            await CaptureExceptionAsync<OperationCanceledException>(() => turn);

            CollectionAssert.AreEqual(new[] { marker }, memory.GetChatHistory(role).Select(row => row.Content));
            Assert.That(sink.Commands, Is.Empty);
        }

        [Test]
        public async Task QueuedTurn_RevokedBeforeStart_DoesNotRecordTheUnstartedQuestion()
        {
            const string role = "Teacher";
            InMemoryAgentMemoryStore memory = new();
            TestLlmClient llm = new();
            using QueuedAiOrchestrator queue = new(
                BuildOrchestrator(llm, memory, BuildToolResultPolicy(role)), new AiOrchestrationQueueOptions());
            using CancellationTokenSource cancellation = new();
            RevocableTurnGuard guard = new();
            guard.Revoke();
            cancellation.Cancel();
            memory.AppendChatMessage(role, "user", "Current marker");

            await CaptureExceptionAsync<OperationCanceledException>(() => queue.RunTaskResultAsync(
                new AiTaskRequest { RoleId = role, Hint = "Revoked question", TurnCommitGuard = guard },
                cancellation.Token));

            CollectionAssert.AreEqual(new[] { "Current marker" }, memory.GetChatHistory(role).Select(row => row.Content));
            Assert.That(llm.LastRequest, Is.Null);
        }

        [Test]
        public async Task GuardedTurn_WithActiveConversation_CommitsHistoryAndPublishesExactlyOnce()
        {
            const string role = "Teacher";
            InMemoryAgentMemoryStore memory = new();
            TestLlmClient llm = new();
            TestSink sink = new();
            using QueuedAiOrchestrator queue = new(
                BuildOrchestrator(llm, memory, BuildToolResultPolicy(role), sink: sink),
                new AiOrchestrationQueueOptions());

            LlmCompletionResult result = await queue.RunTaskResultAsync(
                new AiTaskRequest { RoleId = role, Hint = "Question", TurnCommitGuard = new RevocableTurnGuard() });

            Assert.That(result.Content, Is.EqualTo("Hello"));
            CollectionAssert.AreEqual(new[] { "Question", "Hello" }, memory.GetChatHistory(role).Select(row => row.Content));
            Assert.That(sink.Commands, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task GuardedStream_RevokedWhileProviderWaits_DiscardsLateTextAndEffects()
        {
            const string role = "Teacher";
            InMemoryAgentMemoryStore memory = new();
            DeferredTurnLlmClient llm = new(false);
            TestSink sink = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm, memory, BuildToolResultPolicy(role),
                settings: new TestSettings { EnableStreaming = true }, sink: sink);
            using QueuedAiOrchestrator queue = new(orchestrator, new AiOrchestrationQueueOptions());
            RevocableTurnGuard guard = new();
            List<LlmStreamChunk> chunks = new();

            async Task DrainAsync()
            {
                await foreach (LlmStreamChunk chunk in queue.RunStreamingAsync(
                                   new AiTaskRequest { RoleId = role, Hint = "Old stream question", TurnCommitGuard = guard }))
                    chunks.Add(chunk);
            }

            Task turn = DrainAsync();
            await WaitForProviderAsync(llm.Entered.Task, turn);
            guard.Revoke();
            memory.AppendChatMessage(role, "user", "Current marker");
            llm.Resume.TrySetResult(true);
            await turn;

            Assert.That(chunks.All(chunk => string.IsNullOrEmpty(chunk.Text)), Is.True);
            Assert.That(chunks.Single(chunk => chunk.IsDone).ErrorCode, Is.EqualTo(LlmErrorCode.Cancelled));
            CollectionAssert.AreEqual(new[] { "Current marker" }, memory.GetChatHistory(role).Select(row => row.Content));
            Assert.That(sink.Commands, Is.Empty);
        }

        [Test]
        public async Task GuardedTool_RevokedWhileWaitingForHostMarshaler_DoesNotInvoke()
        {
            const string role = "Teacher";
            DeferredToolMarshaler marshaler = new();
            RevocableTurnGuard guard = new();
            int toolInvocations = 0;
            DelegateLlmTool tool = new("update_scene", "Updates the current scene.", (Func<string>)(() =>
            {
                toolInvocations++;
                return "updated";
            }));
            InMemoryAgentMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestrator(
                new NativeToolLlmClient(tool, role, marshaler), memory,
                BuildToolResultPolicy(role, tool), settings: new TestSettings { EnableStreaming = false });

            Task<LlmCompletionResult> turn = orchestrator.RunTaskResultAsync(
                new AiTaskRequest { RoleId = role, Hint = "Update the scene.", TurnCommitGuard = guard });
            await WaitForProviderAsync(marshaler.Entered.Task, turn);
            guard.Revoke();
            marshaler.Resume.TrySetResult(true);
            await CaptureExceptionAsync<OperationCanceledException>(() => turn);

            Assert.That(toolInvocations, Is.Zero);
            Assert.That(memory.GetChatHistory(role), Is.Empty);
        }

        private sealed class DeferredToolMarshaler : ILlmAsyncMarshaler
        {
            public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                Entered.TrySetResult(true);
                await Resume.Task;
                return await factory();
            }
        }

        private sealed class NativeToolLlmClient : ILlmClient
        {
            private readonly ToolExecutionPolicy _policy;
            private readonly ChatOptions _toolOptions;
            private readonly string _toolName;

            public NativeToolLlmClient(DelegateLlmTool tool, string role, ILlmAsyncMarshaler marshaler)
            {
                CoreAISettingsOptions settings = new() { ToolInvocationMarshaler = marshaler, DefaultToolTimeoutMs = 0 };
                _policy = new ToolExecutionPolicy(null, settings, new[] { tool }, true, role);
                _toolOptions = new ChatOptions { Tools = new List<AITool> { tool.CreateAIFunction() } };
                _toolName = tool.Name;
            }

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                await _policy.ExecuteSingleAsync(new FunctionCallContent("turn-tool", _toolName), _toolOptions, cancellationToken);
                return new LlmCompletionResult { Ok = true, Content = "Done." };
            }
        }

        [Test]
        public async Task FileSummaryGuard_RevokedAtPublication_DoesNotReplacePreviousSummary()
        {
            string root = Path.Combine(Path.GetTempPath(), "coreai-summary-guard-" + Guid.NewGuid().ToString("N"));
            const string role = "Teacher";
            try
            {
                using FileConversationSummaryStore store = new(root);
                await store.SaveSummaryAsync(role, "Current summary");
                using ConversationSummaryTransaction transaction = await store.OpenSummaryTransactionAsync(role);
                RevocableTurnGuard guard = new(() =>
                    Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length > 0);

                await CaptureExceptionAsync<OperationCanceledException>(
                    () => transaction.CommitAsync("Revoked summary", CancellationToken.None, guard));

                Assert.That(await store.LoadSummaryAsync(role), Is.EqualTo("Current summary"));
                Assert.That(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories), Is.Empty);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }

        private static async Task WaitForProviderAsync(Task entry, Task turn)
        {
            using CancellationTokenSource timeout = new();
            Task deadline = Task.Delay(TimeSpan.FromSeconds(5), timeout.Token);
            Task first = await Task.WhenAny(entry, turn, deadline);
            timeout.Cancel();
            Assert.That(first, Is.SameAs(entry), "The old turn must be blocked inside the provider before the host revokes it.");
        }

        private sealed class RevocableTurnGuard : IAiTurnCommitGuard
        {
            private readonly object _lock = new();
            private readonly Func<bool> _revokeBeforeCommit;
            private bool _revoked;

            public RevocableTurnGuard(Func<bool> revokeBeforeCommit = null) => _revokeBeforeCommit = revokeBeforeCommit;

            public void Revoke()
            {
                lock (_lock) _revoked = true;
            }

            public bool TryCommit(Action commit)
            {
                lock (_lock)
                {
                    if (_revokeBeforeCommit?.Invoke() == true) _revoked = true;
                    if (_revoked) return false;
                    commit();
                    return true;
                }
            }
        }

        private sealed class DeferredTurnLlmClient : ILlmClient
        {
            private readonly bool _observeCancellation;

            public DeferredTurnLlmClient(bool observeCancellation) => _observeCancellation = observeCancellation;

            public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                Entered.TrySetResult(true);
                await Resume.Task;
                if (_observeCancellation) cancellationToken.ThrowIfCancellationRequested();
                return new LlmCompletionResult { Ok = true, Content = "Old assistant reply" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                LlmCompletionResult completion = await CompleteAsync(request, cancellationToken);
                yield return new LlmStreamChunk { IsDone = true, Text = completion.Content };
            }
        }

        [Test]
        public async Task RunTaskAsync_ProviderCancellation_RecordsExactRawTurnAndNextRequestReadsItOnce()
        {
            CancelOnceThenSucceedLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await CaptureExceptionAsync<OperationCanceledException>(() => orchestrator.RunTaskAsync(
                task: new AiTaskRequest
                {
                    RoleId = "Teacher",
                    SourceTag = "Chat",
                    Hint = "provider-cancelled raw question"
                }));

            Assert.AreEqual(expected: 1, actual: memory.Appended.Count);
            Assert.AreEqual(expected: "Teacher", actual: memory.Appended[index: 0].RoleId);
            Assert.AreEqual(expected: "user", actual: memory.Appended[index: 0].MessageRole);
            Assert.AreEqual(expected: "provider-cancelled raw question", actual: memory.Appended[index: 0].Content);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "follow-up"
            });

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.AreEqual(expected: 1, actual: llm.Requests[index: 1].ChatHistory.Count(m =>
                    m.Role == ChatRole.User && m.Text == "provider-cancelled raw question"),
                message: "The healthy live store must expose the cancelled question exactly once on the next request.");
        }

        [Test]
        public async Task RunTaskAsync_ResendAfterProviderError_StoresAndSendsTheMessageOnce()
        {
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    Error = "HTTP 503",
                    ErrorCode = LlmErrorCode.BackendUnavailable
                },
                new LlmCompletionResult { Ok = true, Content = "answer" });
            RoleScopedLiveMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory,
                policy: BuildToolResultPolicy(roleId: "Teacher"));
            const string payload = "retry after an outage";

            await orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = payload });
            await orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = payload });

            CollectionAssert.AreEqual(expected: new[] { "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "A failed turn and its retry are one user message, then the answer.");
            Assert.IsFalse(
                condition: llm.Requests[index: 1].ChatHistory != null &&
                           llm.Requests[index: 1].ChatHistory.Any(m => (m.Text ?? "").Contains(value: payload)));
        }

        [TestCase(arg: "tool")]
        [TestCase(arg: "system")]
        public async Task RunTaskAsync_MessageAfterTheUserTurn_TailIsNotAResend_EvenWithAOneMessageCap(string tailRole)
        {
            // WHY: the decision reads the RAW store tail. With a one-message cap the prompt window holds only
            // the tail message, and the earlier user turn is followed by something - it is not unanswered.
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "answer" });
            RoleScopedLiveMemoryStore memory = new();
            memory.Seed(roleId: "Teacher", role: "user", content: "same question");
            memory.Seed(roleId: "Teacher", role: tailRole, content: "## Tool Results\n- quiz_tool: ok");
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "Teacher", enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 1);
            policy.DisableMemoryTool(roleId: "Teacher");
            TestSettings settings = new() { EnableConversationHistorySummarization = false };
            AiOrchestrator orchestrator =
                BuildOrchestrator(llm: llm, memory: memory, policy: policy, settings: settings);

            await orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "same question" });

            CollectionAssert.AreEqual(expected: new[] { "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: $"A user turn followed by a '{tailRole}' message is not unanswered; the new one is stored.");
        }

        [Test]
        public async Task RunTaskAsync_SameTextWithAttachments_IsNeverCollapsed()
        {
            // WHY: history keeps only a descriptor (name, type, size); two different screenshots of the same
            // size produce byte-identical text, so a turn with attachments is never treated as a resend.
            CancelOnceThenSucceedLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory,
                policy: BuildToolResultPolicy(roleId: "Teacher"));
            byte[] first = new byte[4 * 1024];
            byte[] second = new byte[4 * 1024];
            second[0] = 1;

            await CaptureExceptionAsync<OperationCanceledException>(() => orchestrator.RunTaskAsync(
                task: new AiTaskRequest
                {
                    RoleId = "Teacher",
                    SourceTag = "Chat",
                    Hint = "what is wrong here?",
                    Attachments = new[]
                        { AiAttachment.Image(data: first, mediaType: "image/png", fileName: "shot.png") }
                }));
            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "what is wrong here?",
                Attachments = new[] { AiAttachment.Image(data: second, mediaType: "image/png", fileName: "shot.png") }
            });

            Assert.AreEqual(expected: memory.Appended[index: 0].Content, actual: memory.Appended[index: 1].Content,
                message: "precondition: the two different images really describe identically in history.");
            CollectionAssert.AreEqual(expected: new[] { "user", "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray());
            Assert.AreEqual(expected: 1, actual: llm.Requests[index: 1].ChatHistory.Count(m => m.Role == ChatRole.User),
                message: "The earlier message with its own image stays in the prompt history.");
        }

        [Test]
        public async Task RunTaskAsync_ResendAfterCancelledTurn_StoresAndSendsTheMessageOnce()
        {
            // WHY: a host cancelled a service turn (a help request) and re-sent the same payload. The cancelled
            // attempt had already recorded the message, so the resend stored it a second time and the model
            // read it twice - once as history, once as the live payload.
            CancelOnceThenSucceedLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            memory.Seed(roleId: "Teacher", role: "assistant", content: "earlier answer");
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);
            const string payload = "[help] the learner is stuck on task 3";

            await CaptureExceptionAsync<OperationCanceledException>(() => orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = payload }));
            string answer = await orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = payload });

            Assert.AreEqual(expected: "recovered", actual: answer);
            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.IsFalse(
                condition: llm.Requests[index: 1].ChatHistory != null &&
                           llm.Requests[index: 1].ChatHistory.Any(m => (m.Text ?? "").Contains(value: payload)),
                message:
                "The resend carries the message as its payload; the unanswered copy must not ride along as history.");
            Assert.IsTrue(
                condition: llm.Requests[index: 1].ChatHistory
                    .Any(m => (m.Text ?? "").Contains(value: "earlier answer")),
                message: "precondition: the resend still reads the rest of the history.");
            CollectionAssert.AreEqual(expected: new[] { "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "One user message for the cancelled attempt and its resend, then the answer.");
            Ai.ChatMessage[] stored = memory.GetChatHistory(roleId: "Teacher");
            Assert.AreEqual(expected: 1, actual: stored.Count(m => m.Role == "user" && m.Content == payload));
        }

        [Test]
        public async Task RunStreamingAsync_CallerCancelsThenResendsSamePayload_StoresAndSendsTheMessageOnce()
        {
            CallerCancelledFirstStreamLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);
            const string payload = "[help] repeated service payload";

            LlmStreamChunk terminal = null;
            using (CancellationTokenSource caller = new())
            {
                await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(
                                   task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = payload },
                                   cancellationToken: caller.Token))
                {
                    if (!string.IsNullOrEmpty(value: chunk.Text)) caller.Cancel();

                    if (chunk.IsDone) terminal = chunk;
                }
            }

            Assert.IsNotNull(anObject: terminal,
                message: "precondition: the cancelled stream ends with a terminal chunk.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: terminal.ErrorCode,
                message: "A stream the caller cancelled must end as a cancellation, never as a timeout.");

            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = payload }))
            {
            }

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.IsFalse(
                condition: llm.Requests[index: 1].ChatHistory != null &&
                           llm.Requests[index: 1].ChatHistory.Any(m => (m.Text ?? "").Contains(value: payload)),
                message: "The streamed resend must not see its own unanswered copy as history.");
            CollectionAssert.AreEqual(expected: new[] { "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray());
        }

        [Test]
        public async Task RunTaskAsync_SameMessageAfterAnAnswer_IsStoredAgain()
        {
            // WHY: the resend rule covers only an UNANSWERED tail. A learner who says "ok" twice, with the
            // teacher's answer between, said it twice.
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult { Ok = true, Content = "first answer" },
                new LlmCompletionResult { Ok = true, Content = "second answer" });
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "ok" });
            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "ok" });

            CollectionAssert.AreEqual(expected: new[] { "user", "assistant", "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray());
            Assert.AreEqual(expected: 1,
                actual: llm.Requests[index: 1].ChatHistory.Count(m => m.Role == ChatRole.User && m.Text == "ok"),
                message: "The answered earlier message stays in the second request's history.");
        }

        [Test]
        public async Task RunTaskAsync_DifferentMessageAfterCancelledTurn_KeepsBoth()
        {
            CancelOnceThenSucceedLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await CaptureExceptionAsync<OperationCanceledException>(() => orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "first question" }));
            await orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "second question" });

            CollectionAssert.AreEqual(expected: new[] { "user", "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "Only an identical resend collapses; a new question after a cancelled one is its own turn.");
            Assert.AreEqual(expected: 1, actual: llm.Requests[index: 1].ChatHistory.Count(m =>
                m.Role == ChatRole.User && m.Text == "first question"));
        }

        [Test]
        public async Task RunTaskAsync_HistoryTailUnreadable_StillRecordsTheUserTurn()
        {
            ThrowingTailReadMemoryStore memory = new();
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "answer" });
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" });

            CollectionAssert.AreEqual(expected: new[] { "user", "assistant" }, actual: memory.Appended.ToArray(),
                message: "A failed resend check must never cost the learner's words.");
        }

        [Test]
        public async Task RunStreamingAsync_ProviderThrowsLibraryTimeout_EndsWithTimeoutNotCancelled()
        {
            TimeoutThrowingStreamLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            LlmStreamChunk terminal = null;
            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "slow" }))
                if (chunk.IsDone)
                    terminal = chunk;

            Assert.IsNotNull(anObject: terminal);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: terminal.ErrorCode,
                message: "A library timeout thrown mid-stream used to be relabelled Cancelled, so the chat could not " +
                         "tell a dead backend from a stopped turn.");
        }

        [Test]
        public async Task RunStreamingAsync_TurnEndedByTool_ProseShownAndStoredOnce_ToolResultRecorded()
        {
            // WHY: a turn closed by an EndsTurn tool ends on a text-less terminal chunk that carries the
            // traces. The prose of that round must reach the reader and the history exactly once, and the
            // tool result must still be recorded although it never went back to the model.
            ScriptedStreamLlmClient llm = new(
                new LlmStreamChunk { Text = "Check yourself: " },
                new LlmStreamChunk { Text = "what is 2+2?" },
                new LlmStreamChunk
                {
                    IsDone = true,
                    Text = string.Empty,
                    ExecutedToolCalls = new[]
                    {
                        new LlmToolCallTrace(name: "quiz_tool", success: true, durationMs: 1d, source: "native",
                            detail: "{\"success\":true,\"message\":\"card shown\"}")
                    }
                });
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", Hint = "quiz me" }))
                chunks.Add(item: chunk);

            string visible = string.Concat(values: chunks.Select(c => c.Text));
            Assert.AreEqual(expected: 1,
                actual: CountOccurrences(value: visible, needle: "Check yourself: what is 2+2?"), message: visible);
            Assert.AreEqual(expected: 1, actual: llm.StreamCalls);
            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.AreEqual(expected: LlmErrorCode.None, actual: last.ErrorCode);
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(t => t.Name == "quiz_tool" && t.Success));

            CollectionAssert.AreEqual(expected: new[] { "user", "assistant", "tool" },
                actual: memory.Appended.Select(m => m.Role).ToArray());
            Assert.AreEqual(expected: "Check yourself: what is 2+2?", actual: memory.Appended[index: 1].Content,
                message: "The stored answer is the round's prose, once.");
            StringAssert.Contains(expected: "quiz_tool", actual: memory.Appended[index: 2].Content);
        }

        private sealed class ScriptedStreamLlmClient : ILlmClient
        {
            private readonly LlmStreamChunk[] _chunks;

            public ScriptedStreamLlmClient(params LlmStreamChunk[] chunks)
            {
                _chunks = chunks;
            }

            public int StreamCalls { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "buffered" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamCalls++;
                foreach (LlmStreamChunk chunk in _chunks)
                {
                    await Task.Yield();
                    yield return chunk;
                }
            }
        }

        /// <summary>First stream shows text and then waits for the caller to cancel; later streams answer.</summary>
        private sealed class CallerCancelledFirstStreamLlmClient : ILlmClient
        {
            private bool _first = true;

            public List<LlmCompletionRequest> Requests { get; } = new();

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "buffered" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                Requests.Add(item: request);
                if (_first)
                {
                    _first = false;
                    yield return new LlmStreamChunk { Text = "partial" };
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                }

                yield return new LlmStreamChunk { Text = "full answer", IsDone = true };
            }
        }

        private sealed class TimeoutThrowingStreamLlmClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromException<LlmCompletionResult>(exception: new LlmOperationTimeoutException());
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                throw new LlmOperationTimeoutException();
#pragma warning disable CS0162 // unreachable code: needed only so the compiler treats this as an iterator.
                yield break;
#pragma warning restore CS0162
            }
        }

        private sealed class ThrowingTailReadMemoryStore : IAgentMemoryStore
        {
            public List<string> Appended { get; } = new();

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
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                Appended.Add(item: role);
            }

            public Ai.ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                if (maxMessages == 1) throw new IOException(message: "history file is locked");

                return Array.Empty<Ai.ChatMessage>();
            }
        }

        [Test]
        public async Task RunTaskAsync_AuthorityDenied_RecordsRawTurnInResolvedRoleAndNextRequestReadsIt()
        {
            TestAuthority authority = new() { CanRunAiTasks = false };
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "recovered" });
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: authority, llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = " Teacher ",
                SourceTag = "Chat",
                Hint = "authority-denied raw question"
            });

            Assert.AreEqual(expected: 0, actual: llm.Requests.Count,
                message: "Authority denial must happen before provider dispatch.");
            Assert.AreEqual(expected: 1, actual: memory.Appended.Count);
            Assert.AreEqual(expected: "Teacher", actual: memory.Appended[index: 0].RoleId);
            Assert.AreEqual(expected: "user", actual: memory.Appended[index: 0].MessageRole);
            Assert.AreEqual(expected: "authority-denied raw question", actual: memory.Appended[index: 0].Content);

            authority.CanRunAiTasks = true;
            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "follow-up"
            });

            Assert.AreEqual(expected: 1, actual: llm.Requests.Count);
            Assert.AreEqual(expected: 1, actual: llm.Requests[index: 0].ChatHistory.Count(m =>
                m.Role == ChatRole.User && m.Text == "authority-denied raw question"));
        }

        [Test]
        public async Task RunStreamingAsync_AuthorityDenied_RecordsRawTurnInResolvedRole()
        {
            TestAuthority authority = new() { CanRunAiTasks = false };
            FailingMidStreamLlmClient llm = new() { FailNextStream = false };
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: authority, llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(task: new AiTaskRequest
                           {
                               RoleId = " Teacher ",
                               SourceTag = "Chat",
                               Hint = "authority-denied stream raw"
                           }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: "authority denied", actual: chunks[index: 0].Error);
            Assert.AreEqual(expected: 0, actual: llm.Requests.Count);
            Assert.AreEqual(expected: 1, actual: memory.Appended.Count);
            Assert.AreEqual(expected: "Teacher", actual: memory.Appended[index: 0].RoleId);
            Assert.AreEqual(expected: "user", actual: memory.Appended[index: 0].MessageRole);
            Assert.AreEqual(expected: "authority-denied stream raw", actual: memory.Appended[index: 0].Content);
        }

        [Test]
        public async Task QueuedAiOrchestrator_PreCancelledProductionInner_UsesUnstartedPersistenceCapability()
        {
            ToolTraceLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            AiOrchestrator core = BuildOrchestrator(llm: llm, memory: memory, policy: policy);
            QueuedAiOrchestrator queue = new(inner: core, options: new AiOrchestrationQueueOptions());
            using CancellationTokenSource cts = new();
            cts.Cancel();

            Task turn = queue.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Agent",
                SourceTag = "Chat",
                Hint = "queue production raw"
            }, cancellationToken: cts.Token);

            await CaptureExceptionAsync<OperationCanceledException>(() => turn);
            Assert.AreEqual(expected: 0, actual: llm.Requests.Count);
            Assert.AreEqual(expected: 1, actual: memory.Appended.Count);
            Assert.AreEqual(expected: "Agent", actual: memory.Appended[index: 0].RoleId);
            Assert.AreEqual(expected: "user", actual: memory.Appended[index: 0].MessageRole);
            Assert.AreEqual(expected: "queue production raw", actual: memory.Appended[index: 0].Content);
            Assert.IsTrue(condition: memory.Appended[index: 0].Persist,
                message: "the Agent's chat session is persisted even when the turn is cancelled before dispatch");
        }

        [Test]
        public async Task FailedTurn_WithAttachment_PersistsRawHintPlusExactCompactPlaceholder()
        {
            ToolTraceLlmClient llm = new(new LlmCompletionResult
            {
                Ok = false,
                Error = "HTTP 402 payment required",
                ErrorCode = LlmErrorCode.PaymentRequired
            });
            RoleScopedLiveMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "Chat",
                Hint = "inspect this image",
                Attachments = new[]
                {
                    AiAttachment.Image(data: new byte[12 * 1024], mediaType: "image/png", fileName: "diagram.png")
                }
            });

            Assert.AreEqual(expected: 1, actual: memory.Appended.Count);
            Assert.AreEqual(
                expected: "inspect this image\n[attachment: diagram.png image/png 12 KB]",
                actual: memory.Appended[index: 0].Content,
                message:
                "Binary attachment bytes must never enter text history; only the deterministic placeholder may follow raw Hint.");
        }

        [Test]
        public async Task RunTaskAsync_UserHistoryAppendFails_DoesNotPersistAssistantAlone()
        {
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "answer" });
            ThrowOnUserMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            InvalidOperationException thrown = await CaptureExceptionAsync<InvalidOperationException>(() =>
                orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "write failure" }));

            Assert.AreEqual(expected: "user append failed", actual: thrown.Message);
            Assert.IsEmpty(collection: memory.Appended,
                message: "An assistant turn must never be persisted without its user turn.");
        }

        [Test]
        public async Task RunTaskAsync_CancelAndHistoryAppendFail_PreservesOriginalCancellation()
        {
            ThrowOnUserMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator =
                BuildOrchestrator(llm: new CancelingLlmClient(), memory: memory, policy: policy);

            OperationCanceledException thrown = await CaptureExceptionAsync<OperationCanceledException>(() =>
                orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "timeout" }));

            StringAssert.DoesNotContain(expected: "history store failed", actual: thrown.Message,
                message: "A store exception in teardown must not replace the provider cancellation.");
            Assert.IsEmpty(collection: memory.Appended);
        }

        [Test]
        public async Task RunTaskAsync_UserAppendCommitsThenThrows_DoesNotRetryOrPersistAssistant()
        {
            ThrowAfterCommittedUserAppendMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = BuildOrchestrator(
                llm: new ToolTraceLlmClient(new LlmCompletionResult { Ok = true, Content = "answer" }),
                memory: memory,
                policy: policy);

            InvalidOperationException thrown = await CaptureExceptionAsync<InvalidOperationException>(() =>
                orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "commit then throw" }));
            Assert.AreEqual(expected: "committed user append failed", actual: thrown.Message);

            CollectionAssert.AreEqual(expected: new[] { "user" }, actual: memory.Appended.Select(m => m.Role).ToArray(),
                message: "An ambiguous committed append must never be retried or followed by an assistant append.");
        }

        [Test]
        public async Task RunStreamingAsync_UserAppendCommitsThenThrows_DoesNotRetryOrPersistAssistant()
        {
            ThrowAfterCommittedUserAppendMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            FailingMidStreamLlmClient llm = new() { FailNextStream = false };
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            InvalidOperationException thrown = null;
            try
            {
                await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(
                                   task: new AiTaskRequest { RoleId = "Teacher", Hint = "stream commit then throw" }))
                {
                }
            }
            catch (InvalidOperationException ex)
            {
                thrown = ex;
            }

            Assert.NotNull(anObject: thrown,
                message: "The first committed user append must still surface its store failure.");
            Assert.AreEqual(expected: "committed user append failed", actual: thrown.Message);
            CollectionAssert.AreEqual(expected: new[] { "user" }, actual: memory.Appended.Select(m => m.Role).ToArray(),
                message: "Streaming teardown must not retry an append that may already have committed.");
        }

        private const string SpawnQuizPayload =
            "{\"success\":true,\"tool\":\"spawn_quiz\",\"status\":\"card_shown_waiting_for_student\"}";

        private sealed class QuizStubTool : LlmToolBase
        {
            public override string Name => "spawn_quiz";
            public override string Description => "shows a quiz card and waits for the student";
        }

        /// <summary>
        /// A client with no streaming of its own: the interface default turns one completion into a single
        /// terminal chunk carrying the text AND the executed calls together. This is the shape of the
        /// fallback path this filter is for, and the shape where it can actually act — the repetition and
        /// the strings it repeats become known in the same chunk.
        /// </summary>
        private sealed class EchoingToolResultClient : ILlmClient
        {
            private readonly string _content;
            private readonly bool _native;
            private readonly LlmToolCallTrace[] _traces;

            public EchoingToolResultClient(LlmToolCallTrace[] traces, string content, bool native = false)
            {
                _traces = traces;
                _content = content;
                _native = native;
            }

            public bool SupportsNativeToolCalling => _native;

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = _content,
                    ExecutedToolCalls = _traces
                });
            }
        }

        /// <summary>
        /// Streams the way a real streaming client does on the fallback path: prose first, executed calls
        /// reported only on the terminal chunk. A stand that announced the calls earlier would guard the
        /// wording of the test instead of the behaviour of the product — and it would hide the honest
        /// limit asserted here: a repetition streamed before that report is cleaned in the stored and
        /// published turn, but the reader has already seen it.
        /// </summary>
        private sealed class LateReportingEchoStreamClient : ILlmClient
        {
            private readonly string[] _textChunks;
            private readonly LlmToolCallTrace[] _traces;

            public LateReportingEchoStreamClient(LlmToolCallTrace[] traces, params string[] textChunks)
            {
                _traces = traces;
                _textChunks = textChunks;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = string.Concat(values: _textChunks),
                    ExecutedToolCalls = _traces
                });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                foreach (string text in _textChunks) yield return new LlmStreamChunk { Text = text };

                yield return new LlmStreamChunk { IsDone = true, ExecutedToolCalls = _traces };
            }
        }

        [Test]
        public async Task RunStreamingAsync_FallbackPath_RepetitionNeverReachesReaderOrHistory()
        {
            LlmToolCallTrace[] traces =
                { new(name: "spawn_quiz", success: true, durationMs: 6d, source: "text", detail: SpawnQuizPayload) };
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher", new QuizStubTool());
            EchoingToolResultClient llm = new(traces: traces, content: "Вопрос на карточке. " + SpawnQuizPayload);
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            StringBuilder streamed = new();
            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", Hint = "quiz" }))
                streamed.Append(value: chunk.Text ?? "");

            string persistedAssistant = memory.Appended.First(m => m.Role == "assistant").Content;
            StringAssert.DoesNotContain(expected: "card_shown_waiting_for_student", actual: streamed.ToString());
            StringAssert.Contains(expected: "Вопрос на карточке.", actual: streamed.ToString(),
                message: "Only the repetition is removed; the teacher's own words stay.");
            Assert.AreEqual(expected: streamed.ToString(), actual: persistedAssistant,
                message: "What the reader saw and what is stored must not diverge — a reload would change the reply.");
        }

        /// <summary>
        /// The honest limit of this filter on a streaming client: it can only remove a repetition of a
        /// result it has already been told about, and the executed calls are reported on the terminal
        /// chunk. Text streamed before that report is cleaned in history and in the published turn — which
        /// is what this asserts — but it was already displayed. The guard against the incident itself is
        /// the prompt projection, not this filter.
        /// </summary>
        [Test]
        public async Task RunStreamingAsync_ResultReportedOnlyAtTheEnd_StillCleansTheStoredTurn()
        {
            LlmToolCallTrace[] traces =
                { new(name: "spawn_quiz", success: true, durationMs: 6d, source: "text", detail: SpawnQuizPayload) };
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher", new QuizStubTool());
            LateReportingEchoStreamClient llm = new(traces: traces, "Итог: ", SpawnQuizPayload);
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", Hint = "quiz" }))
            {
            }

            string persistedAssistant = memory.Appended.First(m => m.Role == "assistant").Content;
            StringAssert.DoesNotContain(expected: "card_shown_waiting_for_student", actual: persistedAssistant);
            StringAssert.Contains(expected: "Итог:", actual: persistedAssistant);
        }

        /// <summary>
        /// On an endpoint with a native tool channel the orchestrator must not edit the answer by its
        /// CONTENT at all — neither the repetition filter nor the leaked-call strip. Both belong to the
        /// path where tool traffic travels as text; where it does not, JSON in the answer is a teacher
        /// showing JSON to a learner, and cutting it out takes the lesson away to defend against something
        /// that cannot happen. The answer below carries both shapes: a tool RESULT and a tool CALL.
        /// </summary>
        [Test]
        public async Task RunStreamingAsync_NativeToolCalling_LeavesTheAnswerExactlyAsTheModelWroteIt()
        {
            LlmToolCallTrace[] traces =
                { new(name: "spawn_quiz", success: true, durationMs: 6d, source: "native", detail: SpawnQuizPayload) };
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher", new QuizStubTool());
            string answer = "Результат выглядит так: " + SpawnQuizPayload +
                            ", а вызов — так: {\"name\":\"spawn_quiz\",\"arguments\":{}} — это примеры.";
            EchoingToolResultClient llm = new(traces: traces, content: answer, native: true);
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            StringBuilder streamed = new();
            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Teacher", Hint = "quiz" }))
                streamed.Append(value: chunk.Text ?? "");

            Assert.AreEqual(expected: answer, actual: streamed.ToString());
            Assert.AreEqual(expected: answer, actual: memory.Appended.First(m => m.Role == "assistant").Content);
        }

        [TestCase(arg1: false, arg2: false)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: true, arg2: true)]
        public async Task ExplicitTextChannel_CleansOnlyDeclaredCallsFromCompletedTurn(bool streaming, bool native)
        {
            const string knownCall = "{\"name\":\"spawn_quiz\",\"arguments\":{}}";
            const string lessonExample = "{\"name\":\"lesson_example\",\"arguments\":{\"value\":1}}";
            string answer = "Explanation: " + lessonExample + " Action: " + knownCall;
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher", new QuizStubTool());
            EchoingToolResultClient llm = new(traces: Array.Empty<LlmToolCallTrace>(), content: answer, native: native);
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);
            AiTaskRequest request = new()
            {
                RoleId = "Teacher", Hint = "quiz",
                AllowTextShapedToolCallsOnNativeEndpoint = native ? true : null
            };

            string completed = null;
            if (streaming)
                await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(task: request))
                    Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error));
            else
                completed = await orchestrator.RunTaskAsync(task: request);

            string persisted = memory.Appended.First(message => message.Role == "assistant").Content;
            Assert.That(actual: persisted, expression: Does.Not.Contain(expected: knownCall));
            Assert.That(actual: persisted, expression: Does.Contain(expected: lessonExample),
                message: "An undeclared name is teaching content, not tool traffic.");
            Assert.That(actual: persisted, expression: Does.Contain(expected: "Explanation:"));
            if (!streaming) Assert.AreEqual(expected: persisted, actual: completed);
        }

        /// <summary>
        /// The escape hatch must be reachable from the package's own public API. It is the documented cure
        /// for an endpoint that advertises a native tool channel and then answers with JSON in the text; if
        /// it existed only for someone hand-building an <c>LlmCompletionRequest</c>, the docs would be
        /// prescribing a treatment no host can actually apply.
        /// </summary>
        [Test]
        public async Task RunTaskAsync_TextShapedToolCallOptIn_ReachesTheCompletionRequest()
        {
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher", new QuizStubTool());
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "ok" });
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "go",
                AllowTextShapedToolCallsOnNativeEndpoint = true
            });

            Assert.AreEqual(expected: true, actual: llm.LastRequest.AllowTextShapedToolCallsOnNativeEndpoint,
                message: "AiTaskRequest is the only way a host can reach this opt-in.");
        }

        [Test]
        public async Task RunTaskAsync_WithoutOptIn_LeavesProseInterpretationOff()
        {
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher", new QuizStubTool());
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "ok" });
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "go" });

            Assert.IsNull(anObject: llm.LastRequest.AllowTextShapedToolCallsOnNativeEndpoint,
                message: "The safe default must stay untouched when nobody asked for the opt-in.");
        }

        /// <summary>
        /// A role whose answer is a machine contract is validated BEFORE the turn is sanitized and then
        /// published as the command payload. Such a role may legitimately carry a tool's own output inside
        /// that payload, so cutting an identical span out of it would hand the game a payload that is
        /// invalid AFTER it passed the validator — worse than the leak this filter removes.
        /// </summary>
        [Test]
        public async Task RunTaskAsync_StructuredRole_KeepsToolOutputInsideItsPayload()
        {
            const string script = "function spawn() return 'a very long generated script body' end";
            LlmToolCallTrace[] traces =
                { new(name: "write_script", success: true, durationMs: 4d, source: "native", detail: script) };
            string payload = "{\"lua\":\"" + script + "\"}";
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Agent", new QuizStubTool());
            ToolTraceLlmClient llm = new(new LlmCompletionResult
            {
                Ok = true,
                Content = payload,
                ExecutedToolCalls = traces
            });
            AiOrchestrator orchestrator = BuildOrchestrator(
                llm: llm,
                memory: memory,
                policy: policy,
                structuredPolicy: new AlwaysStructuredPolicy());

            string answer = await orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Agent", Hint = "write a script" });

            Assert.AreEqual(expected: payload, actual: answer,
                message: "A validated structured payload must not be edited behind the validator's back.");
        }

        private sealed class AlwaysStructuredPolicy : IRoleStructuredResponsePolicy
        {
            public bool ShouldValidate(string roleId)
            {
                return true;
            }

            public bool TryValidate(string roleId, string rawContent, out string failureReason)
            {
                failureReason = "";
                return true;
            }
        }

        [Test]
        public async Task FullToolHistory_AHundredThousandCharacterResult_ReachesTheNextRequestWhole()
        {
            const string role = "full_tool_history";
            string detail = "HEAD-" + new string(c: 'd', count: 99_990) + "-TAIL";
            LlmToolCallTrace[] traces =
                { new(name: "big_tool", success: true, durationMs: 1, source: "test", detail: detail) };

            InMemoryAgentMemoryStore memory = new();
            ToolTraceLlmClient llm = new(new LlmCompletionResult { Ok = true, Content = "Done", ExecutedToolCalls = traces });
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: role);
            policy.ConfigureChatHistory(roleId: role, enabled: true, tokens: 131_072, persist: false);
            TestSettings settings = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy, settings: settings);
            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = role, Hint = "Read" });

            string block = memory.GetChatHistory(roleId: role).Single(message => message.Role == "tool").Content;
            StringAssert.Contains(expected: detail, actual: block);
            settings.MaxToolResultChars = 8000;
            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = role, Hint = "Next" });

            string replayed = llm.LastRequest.ChatHistory.Single(message =>
                message.Text.StartsWith(value: "tool_result name=big_tool", comparisonType: StringComparison.Ordinal)).Text;
            StringAssert.Contains(expected: detail, actual: replayed);
            Assert.AreEqual(expected: block,
                actual: memory.GetChatHistory(roleId: role).Single(message => message.Role == "tool").Content);
            TestContext.Write(value: $"Tool history block: stored {block.Length}, replayed {replayed.Length} chars.\n");
        }

#if COREAI_LLM
        [TestCase(false, false)]
        [TestCase(false, true)]
#if UNITY_5_3_OR_NEWER
        [TestCase(true, false)]
        [TestCase(true, true)]
#endif
        public Task RefusedToolBodyIsReplacedBeforeTheNextTurn(bool streaming, bool cut)
        {
            return CheckRefusedToolHistoryAsync(streaming: streaming, cut: cut);
        }

        [TestCase(false, true)]
        [TestCase(false, false)]
#if UNITY_5_3_OR_NEWER
        [TestCase(true, true)]
        [TestCase(true, false)]
#endif
        public Task RefusedBodyStaysOutOfTheNextTurnAfterRecovery(bool streaming, bool signedThinking)
        {
            return CheckRefusedToolHistoryAsync(streaming: streaming, cut: false, signedThinking: signedThinking,
                timeoutOnRetry: !signedThinking);
        }

        [Test]
        public async Task ContextRefusalAfterMissingTool_FallsBackToSecondary()
        {
            int calls = 0;
            DelegateLlmTool unused = new(name: "unused", description: "An available tool.",
                action: (Func<string>)(() =>
                {
                    calls++;
                    return "unused";
                }));
            CoreAISettingsOptions settings = new();
            RefusingToolProvider provider = new() { MissingOnly = true };
            BufferedToolLoop primary = new(inner: provider, settings: settings);
            TestLlmClient secondary = new();
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);
            LlmCompletionRequest request = new()
                { UserPayload = "Use the offered tool.", Tools = new ILlmTool[] { unused, new StubTool(name: "missing_tool") } };

            LlmCompletionResult result = await fallback.CompleteAsync(request: request);

            Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded, actual: primary.LastFailure.ErrorCode);
            Assert.AreEqual(expected: "missing", actual: primary.LastFailure.ExecutedToolCalls.Single().Source);
            Assert.AreEqual(expected: 0, actual: calls);
            Assert.AreEqual(expected: 1, actual: provider.RefusedRequests);
            Assert.AreEqual(expected: 1, actual: fallback.FallbackCount);
            Assert.AreEqual(expected: "Hello", actual: result.Content);
            Assert.AreSame(expected: request, actual: secondary.LastRequest);
        }

        private static async Task CheckRefusedToolHistoryAsync(bool streaming, bool cut, bool signedThinking = false,
            bool timeoutOnRetry = false)
        {
            const string role = "refused_tool_history";
            string original = "{\"data\":\"" + RefusingToolProvider.BodyMarker + new string(c: 'x', count: 20_000) + "\"}";
            int calls = 0;
            DelegateLlmTool accepted = new(name: "accepted", description: "Read an earlier item.",
                action: (Func<string>)(() => "Earlier accepted result."));
            DelegateLlmTool read = new(name: "read", description: "Read the large item.", action: (Func<string>)(() =>
            {
                calls++;
                return original;
            }));
            CoreAISettingsOptions settings = new() { MaxToolResultChars = cut ? 4000 : 0 };
            RefusingToolProvider provider = new()
            {
                SendMetadata = streaming && cut, SignedThinking = signedThinking, TimeoutOnRetry = timeoutOnRetry
            };
            ILlmClient llm = new BufferedToolLoop(inner: provider, settings: settings);
#if UNITY_5_3_OR_NEWER
            if (streaming)
                llm = new MeaiLlmClient(innerClient: provider, logger: GameLoggerUnscopedFallback.Instance,
                    settings: settings, supportsNativeToolCalling: true);
#endif
            InMemoryAgentMemoryStore memory = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: role, tools: new[] { accepted, read });
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);
            AiTaskRequest first = new() { RoleId = role, Hint = "Read both items." };
            AiTaskRequest next = new() { RoleId = role, Hint = RefusingToolProvider.NextPrompt };
            LlmErrorCode expectedError = signedThinking ? LlmErrorCode.None :
                timeoutOnRetry ? LlmErrorCode.Timeout : LlmErrorCode.ToolResultDeliveryFailed;
            string expectedCause = timeoutOnRetry ? RefusingToolProvider.Timeout : RefusingToolProvider.Refusal;
            IReadOnlyList<LlmToolCallTrace> traces;
            if (streaming)
            {
                LlmStreamChunk result = await DrainToTerminalAsync(stream: orchestrator.RunStreamingAsync(task: first));
                Assert.AreEqual(expected: expectedError, actual: result.ErrorCode);
                if (!signedThinking) StringAssert.Contains(expected: expectedCause, actual: result.Error);
                traces = result.ExecutedToolCalls;
                LlmStreamChunk completion = await DrainToTerminalAsync(stream: orchestrator.RunStreamingAsync(task: next));
                Assert.AreEqual(expected: LlmErrorCode.None, actual: completion.ErrorCode);
            }
            else
            {
                LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: first);
                Assert.AreEqual(expected: expectedError, actual: result.ErrorCode);
                if (signedThinking) Assert.AreEqual(expected: "Recovered after the recap.", actual: result.Content);
                else StringAssert.Contains(expected: expectedCause, actual: result.Error);
                traces = result.ExecutedToolCalls;
                Assert.AreEqual(expected: "Recovered.", actual: await orchestrator.RunTaskAsync(task: next));
            }

            Assert.AreEqual(expected: 1, actual: calls);
            Assert.AreEqual(expected: original, actual: traces.Single(trace => trace.Name == "read").Detail);
            JObject delivered = JObject.Parse(json: provider.RefusedResult);
            Assert.AreEqual(expected: cut ? "partial" : null, actual: delivered.Value<string>(key: "delivery_status"));
            if (cut) Assert.AreEqual(expected: 4000, actual: delivered.Value<int>(key: "shown_chars"));
            else Assert.AreEqual(expected: original, actual: provider.RefusedResult);
            Assert.AreEqual(expected: signedThinking ? 1 : 2, actual: provider.RefusedRequests);
            StringAssert.Contains(expected: "Earlier accepted result.", actual: provider.NextRequest);
            StringAssert.Contains(expected: $"The provider refused the request for length. Result from 'read' ({original.Length} characters).",
                actual: provider.NextRequest);
            StringAssert.DoesNotContain(expected: RefusingToolProvider.BodyMarker, actual: provider.NextRequest);
        }

        private sealed class RefusingToolProvider : IChatClient
        {
            internal const string BodyMarker = "unique-refused-body";
            internal const string NextPrompt = "Continue without the huge result.";
            internal const string Refusal = "The request exceeds the proxy context length.";
            internal const string Timeout = "The retry timed out.";
            internal string RefusedResult { get; private set; }
            internal string NextRequest { get; private set; }
            internal int RefusedRequests { get; private set; }
            internal bool SendMetadata { get; set; }
            internal bool SignedThinking { get; set; }
            internal bool TimeoutOnRetry { get; set; }
            internal bool MissingOnly { get; set; }

            public Task<ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
                ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new ChatResponse(message: Respond(messages: messages)));
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                if (SendMetadata) yield return new ChatResponseUpdate(role: ChatRole.Assistant, contents: new List<AIContent>());
                Microsoft.Extensions.AI.ChatMessage answer = Respond(messages: messages);
                yield return new ChatResponseUpdate(role: answer.Role, contents: answer.Contents);
            }

            private Microsoft.Extensions.AI.ChatMessage Respond(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages)
            {
                string text = string.Join(separator: "\n", values: messages.Select(message => message.Text));
                if (text.Contains(value: NextPrompt))
                {
                    NextRequest = text;
                    if (text.Contains(value: BodyMarker)) throw Overflow();
                    return new Microsoft.Extensions.AI.ChatMessage(role: ChatRole.Assistant, content: "Recovered.");
                }

                FunctionResultContent refused = messages.SelectMany(message => message.Contents)
                    .OfType<FunctionResultContent>().LastOrDefault(result => result.CallId == "large");
                if (refused != null)
                {
                    RefusedResult = refused.Result.ToString();
                    RefusedRequests++;
                    if (TimeoutOnRetry && RefusedRequests == 2)
                        throw new LlmClientException(message: Timeout, errorCode: LlmErrorCode.Timeout);
                    throw Overflow();
                }

                if (SignedThinking && RefusedRequests > 0)
                {
                    StringAssert.Contains(expected: "Continue the original task from these recorded tool calls", actual: text);
                    return new Microsoft.Extensions.AI.ChatMessage(role: ChatRole.Assistant, content: "Recovered after the recap.");
                }

                bool hasEarlier = messages.SelectMany(message => message.Contents)
                    .OfType<FunctionResultContent>().Any(result => result.CallId == "earlier");
                FunctionCallContent call = MissingOnly
                    ? new FunctionCallContent(callId: "large", name: "missing_tool")
                    : new FunctionCallContent(callId: hasEarlier ? "large" : "earlier", name: hasEarlier ? "read" : "accepted");
                if (SignedThinking)
                    call.AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["coreai.anthropic.prefix_blocks"] =
                            "[{\"type\":\"thinking\",\"thinking\":\"Plan.\",\"signature\":\"test-signature\"}]"
                    };
                return new Microsoft.Extensions.AI.ChatMessage(role: ChatRole.Assistant, contents: new List<AIContent>
                {
                    call
                });
            }

            private static LlmClientException Overflow() =>
                new(message: Refusal, errorCode: LlmErrorCode.ContextLengthExceeded, httpStatus: 413);

            public object GetService(Type serviceType, object serviceKey = null) => null;
            public void Dispose() { }
        }

        private sealed class BufferedToolLoop : ILlmClient
        {
            private readonly IChatClient _inner;
            private readonly ICoreAISettings _settings;
            internal LlmCompletionResult LastFailure { get; private set; }

            internal BufferedToolLoop(IChatClient inner, ICoreAISettings settings)
            {
                _inner = inner;
                _settings = settings;
            }

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                IReadOnlyList<ILlmTool> tools = request.Tools;
                ChatOptions options = new()
                {
                    Tools = tools.OfType<IAIFunctionLlmTool>().Select(tool => (AITool)tool.CreateAIFunction()).ToList(),
                    MaxOutputTokens = request.MaxOutputTokens ?? _settings.MaxTokens
                };
                using SmartToolCallingChatClient client = new(innerClient: _inner, logger: NullLog.Instance, settings: _settings,
                    allowDuplicateToolCalls: true, tools: tools.ToList(), roleId: request.AgentRoleId)
                {
                    LoopCompaction = ToolLoopCompactionOptions.From(request: request, settings: _settings)
                };
                try
                {
                    ChatResponse response = await client.GetResponseAsync(chatMessages: LlmChatMessageAssembly.Build(request: request),
                        options: options, cancellationToken: cancellationToken);
                    return new LlmCompletionResult { Ok = true, Content = response.Text, ExecutedToolCalls = client.LastExecutedToolCalls };
                }
                catch (LlmClientException ex)
                {
                    LastFailure = new LlmCompletionResult
                        { Error = ex.Message, ErrorCode = ex.ErrorCode, ExecutedToolCalls = client.LastExecutedToolCalls };
                    return LastFailure;
                }
            }
        }

        [TestCase(4096, 0, false)]
        [TestCase(32_768, 4000, false)]
        [TestCase(32_768, 4000, true)]
        public async Task CutToolHistory_ReplaysTheDeliveredBodyAndKeepsTheOriginalTrace(int window, int hardCap,
            bool throws)
        {
            const string role = "cut_tool_history";
            string original = "{\"data\":\"" + new string(c: 'd', count: 100_000) + "\"}";
            const string tool = "read_large";
            AIFunction read = AIFunctionFactory.Create(method: (Func<string>)(() =>
                throws ? throw new InvalidOperationException(message: original) : original),
                options: new AIFunctionFactoryOptions { Name = tool });
            ToolExecutionPolicy toolPolicy = new(logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = hardCap },
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: role);
            ChatOptions options = new() { Tools = new List<AITool> { read } };
            toolPolicy.SetResultContextBudget(compaction: new ToolLoopCompactionOptions { ContextWindowTokens = window },
                messages: new List<Microsoft.Extensions.AI.ChatMessage>
                    { new(role: ChatRole.User, content: new string(c: 'p', count: 7000)) }, options: options);
            ToolExecutionPolicy.ToolCallResult delivered = await toolPolicy.ExecuteSingleAsync(
                fc: new FunctionCallContent(callId: "read", name: tool), chatOptions: options,
                cancellationToken: CancellationToken.None);
            string partial = delivered.Result.Result.ToString();
            if (throws)
                StringAssert.StartsWith(expected: "[Result cut:", actual: partial);
            else
            {
                JObject envelope = JObject.Parse(json: partial);
                Assert.AreEqual(expected: "partial", actual: envelope.Value<string>(key: "delivery_status"));
                StringAssert.StartsWith(expected: hardCap == 0 ? "Result cut by the context-window safety net" : "Result cut:",
                    actual: envelope.Value<string>(key: "notice"));
            }

            Assert.AreEqual(expected: !throws, actual: delivered.Succeeded);
            Assert.AreEqual(expected: original, actual: toolPolicy.ExecutedTraces.Single().Detail);

            InMemoryAgentMemoryStore memory = new();
            ToolTraceLlmClient llm = new(new LlmCompletionResult
                { Ok = true, Content = "Read.", ExecutedToolCalls = toolPolicy.ExecutedTraces })
                { MaxHistoryChars = 10_000 };
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: role);
            policy.ConfigureChatHistory(roleId: role, enabled: true, tokens: 4096, persist: false);
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory, policy: policy);
            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = role, Hint = "Read" });

            string historyDetail = string.Join(separator: Environment.NewLine,
                values: partial.Split(separator: '\n').Select(line => "  " + line));
            string stored = memory.GetChatHistory(roleId: role).Single(message => message.Role == "tool").Content;
            StringAssert.Contains(expected: historyDetail, actual: stored);
            Assert.Less(arg1: stored.Length, arg2: 10_000);
            string next = await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = role, Hint = "Next" });

            Assert.AreEqual(expected: "Next", actual: next);
            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            string replayed = llm.LastRequest.ChatHistory.Single(message =>
                message.Text.StartsWith(value: "tool_result name=read_large", comparisonType: StringComparison.Ordinal)).Text;
            StringAssert.Contains(expected: historyDetail.Replace(oldValue: Environment.NewLine, newValue: "\n"),
                actual: replayed);
        }
#endif

        [Test]
        public void BuildToolResultsMemoryBlock_CompactPolicy_LongMessage_CarriesCountMarker()
        {
            LlmToolCallTrace[] traces =
            {
                new(name: "chatty_tool", success: false, durationMs: 1, source: "test",
                    detail: new string(c: 'e', count: 1000))
            };

            string block = AiOrchestrator.BuildToolResultsMemoryBlock(
                executedToolCalls: traces, policy: ToolResultMemoryPolicy.CompactSummary,
                clip: out AiOrchestrator.ToolResultsClipStats clip);

            StringAssert.Contains(expected: "- chatty_tool: FAILED " + new string(c: 'e', count: 240) + "…[+760 chars]",
                actual: block);
            Assert.AreEqual(expected: 1, actual: clip.ClippedEntries);
            Assert.AreEqual(expected: 1000, actual: clip.OriginalChars);
            Assert.AreEqual(expected: 760, actual: clip.DroppedChars);
        }

        [Test]
        public void BuildToolResultsMemoryBlock_FullPolicy_KeepsEveryDetailInALargeBatch()
        {
            LlmToolCallTrace[] traces = Enumerable.Range(start: 0, count: 5).Select(index =>
                new LlmToolCallTrace(name: "read", success: true, durationMs: 1, source: "test",
                    detail: index + new string(c: 'h', count: 3000))).ToArray();

            string block = AiOrchestrator.BuildToolResultsMemoryBlock(executedToolCalls: traces,
                policy: ToolResultMemoryPolicy.Full, clip: out AiOrchestrator.ToolResultsClipStats clip);

            Assert.AreEqual(expected: 0, actual: clip.ClippedEntries);
            foreach (LlmToolCallTrace trace in traces) StringAssert.Contains(expected: trace.Detail, actual: block);
        }

        [Test]
        public void ExtractToolTraceMessage_LongPlainText_CarriesCountMarker()
        {
            string message = AiOrchestrator.ExtractToolTraceMessage(detail: new string(c: 'p', count: 300));

            Assert.AreEqual(expected: new string(c: 'p', count: 240) + "…[+60 chars]", actual: message);
        }

        /// <summary>Captures CoreAI log lines for one test and restores the previous log.</summary>
        private sealed class TruncationLogCapture : ILog, IDisposable
        {
            private readonly ILog _previous = Log.Instance;

            public TruncationLogCapture()
            {
                Log.Instance = this;
            }

            public List<string> All { get; } = new();
            public List<string> Warnings { get; } = new();

            public void Debug(string message, string tag = null)
            {
                All.Add(item: message);
            }

            public void Info(string message, string tag = null)
            {
                All.Add(item: message);
            }

            public void Warn(string message, string tag = null)
            {
                All.Add(item: message);
                Warnings.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
                All.Add(item: message);
            }

            public void Dispose()
            {
                Log.Instance = _previous;
            }
        }

        /// <summary>
        /// A structured retry is a SNAPSHOT of the turn it repeats: its own request drives the retried completion
        /// and carries every request-scoped field the caller set.
        /// <para>
        /// WHY the caller re-stamps its request mid-turn: a host that reuses one request object (a per-role
        /// template, a pooled request, a host already preparing the next turn) may change it while the retry is
        /// being assembled. A retry that re-read the caller's object would then send something the turn never
        /// was - the role/turn it repeats has to be the one it captured.
        /// </para>
        /// </summary>
        [Test]
        public async Task RunTaskAsync_StructuredRetry_RetriedCompletionKeepsTheRequestScopedFields()
        {
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult { Ok = true, Content = "definitely not json" },
                new LlmCompletionResult { Ok = true, Content = "{\"ok\":true}" });
            AiTaskRequest task = new()
            {
                RoleId = "Agent",
                Hint = "build a quiz",
                RoutingProfileId = "school-local",
                RequiredToolName = "quiz",
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                AllowedToolNames = new[] { "quiz" },
                MaxToolCallRoundtrips = 1,
                AllowTextShapedToolCallsOnNativeEndpoint = true,
                ActorContext = CreateStructuredRetryActorContext(),
                TraceId = "structured-retry-sourcing"
            };

            RequestRestamper restamper = new(source: task);
            AiOrchestrator orchestrator = BuildOrchestrator(
                llm: llm,
                memory: new TestMemoryStore(),
                policy: BuildToolResultPolicy(roleId: "Agent"),
                structuredPolicy: new FailFirstThenPassStructuredPolicy(),
                userTemplates: restamper);

            string answer = await orchestrator.RunTaskAsync(task: task);

            Assert.AreEqual(expected: "{\"ok\":true}", actual: answer);
            Assert.AreEqual(expected: 2, actual: llm.Requests.Count,
                message: "The invalid answer must trigger exactly one structured retry.");
            Assert.AreEqual(expected: 2, actual: restamper.Calls,
                message: "One user payload per attempt: the original and the retry.");
            Assert.IsTrue(condition: restamper.Restamped,
                message: "The caller must have re-stamped its request during the retry.");
            StringAssert.Contains(expected: "structured_retry:", actual: llm.Requests[index: 1].UserPayload);
            Assert.AreEqual(expected: 1, actual: llm.Requests[index: 1].MaxToolCallRoundtrips,
                message:
                "The retried completion must keep the per-call roundtrip cap of the turn it repeats, not the " +
                "caller's re-stamped value and not the policy fallback.");
            Assert.AreEqual(expected: "school-local", actual: llm.Requests[index: 1].RoutingProfileId);
            Assert.AreEqual(expected: "quiz", actual: llm.Requests[index: 1].RequiredToolName);
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireSpecific, actual: llm.Requests[index: 1].ForcedToolMode);
            CollectionAssert.AreEqual(expected: new[] { "quiz" }, actual: llm.Requests[index: 1].AllowedToolNames);
            Assert.AreEqual(expected: true, actual: llm.Requests[index: 1].AllowTextShapedToolCallsOnNativeEndpoint);
        }

        /// <summary>
        /// The retry sends a different user payload, so the audit fingerprint must follow it: a stored hash of
        /// the first attempt's payload points the audit log at a request that was never sent.
        /// </summary>
        [Test]
        public async Task RunTaskAsync_StructuredRetry_RehashesTheAuditPromptToTheRetryPayload()
        {
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult { Ok = true, Content = "definitely not json" },
                new LlmCompletionResult { Ok = true, Content = "{\"ok\":true}" });
            AiTaskRequest task = new()
            {
                RoleId = "Agent",
                Hint = "build a quiz",
                RoutingProfileId = "school-local",
                ActorContext = CreateStructuredRetryActorContext(),
                TraceId = "structured-retry-audit-hash"
            };
            AiOrchestrator orchestrator = BuildOrchestrator(
                llm: llm,
                memory: new TestMemoryStore(),
                policy: BuildToolResultPolicy(roleId: "Agent"),
                structuredPolicy: new FailFirstThenPassStructuredPolicy());

            string answer = await orchestrator.RunTaskAsync(task: task);

            Assert.AreEqual(expected: "{\"ok\":true}", actual: answer);
            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            string firstAttemptHash = PromptHashOf(request: llm.Requests[index: 0]);
            string retryHash = PromptHashOf(request: llm.Requests[index: 1]);
            Assert.AreNotEqual(expected: firstAttemptHash, actual: retryHash,
                message: "The retry payload must differ from the first attempt, or this test proves nothing.");
            Assert.AreEqual(expected: retryHash, actual: CoreAI.Audit.AuditContext.GetPromptHash(traceId: task.TraceId),
                message: "The audit prompt hash must fingerprint the payload that was actually sent.");
        }

        /// <summary>
        /// The retried request itself keeps the fields the old hand-written copy dropped: the actor identity (the
        /// retry is attributed to the same actor, and its connection identity still scopes cancellation), the
        /// per-call roundtrip cap, and both cancellation tokens that decide whether a stop is the caller's or the
        /// deadline's.
        /// </summary>
        [Test]
        public void CloneTaskWithStructuredHint_KeepsEveryRequestScopedFieldAndOnlyReplacesTheHint()
        {
            using CancellationTokenSource caller = new();
            using CancellationTokenSource deadline = new();
            ActorContext actor = CreateStructuredRetryActorContext();
            string[] allowed = { "quiz" };
            AiTaskRequest task = new()
            {
                RoleId = "Agent",
                RoutingProfileId = "school-local",
                SystemPrompt = "Agent prompt.",
                RequestSystemInstructions = "Snapshots captured.",
                Hint = "build a quiz",
                SourceTag = "Chat",
                CancellationScope = "quiz-scope",
                LuaScriptVersionKey = "quiz.lua",
                DataOverlayVersionKeysCsv = "quizzes",
                LuaRepairGeneration = 3,
                ActorContext = actor,
                CallerCancellationToken = caller.Token,
                DeadlineCancellationToken = deadline.Token,
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = "quiz",
                AllowedToolNames = allowed,
                MaxOutputTokens = 256,
                MaxToolCallRoundtrips = 1,
                AllowTextShapedToolCallsOnNativeEndpoint = true
            };

            AiTaskRequest retry =
                AiOrchestrator.CloneTaskWithStructuredHint(task: task, failureReason: "not a structured payload");

            Assert.AreNotSame(expected: task, actual: retry);
            StringAssert.StartsWith(expected: "build a quiz structured_retry: not a structured payload",
                actual: retry.Hint);
            Assert.AreEqual(expected: actor, actual: retry.ActorContext,
                message: "The retry must keep the actor identity.");
            Assert.AreEqual(expected: 1, actual: retry.MaxToolCallRoundtrips);
            Assert.AreEqual(expected: caller.Token, actual: retry.CallerCancellationToken);
            Assert.AreEqual(expected: deadline.Token, actual: retry.DeadlineCancellationToken);
            Assert.AreEqual(expected: "Agent", actual: retry.RoleId);
            Assert.AreEqual(expected: "school-local", actual: retry.RoutingProfileId);
            Assert.AreEqual(expected: "Agent prompt.", actual: retry.SystemPrompt);
            Assert.AreEqual(expected: "Snapshots captured.", actual: retry.RequestSystemInstructions);
            Assert.AreEqual(expected: "Chat", actual: retry.SourceTag);
            Assert.AreEqual(expected: "quiz-scope", actual: retry.CancellationScope);
            Assert.AreEqual(expected: "quiz.lua", actual: retry.LuaScriptVersionKey);
            Assert.AreEqual(expected: "quizzes", actual: retry.DataOverlayVersionKeysCsv);
            Assert.AreEqual(expected: 3, actual: retry.LuaRepairGeneration);
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireSpecific, actual: retry.ForcedToolMode);
            Assert.AreEqual(expected: "quiz", actual: retry.RequiredToolName);
            CollectionAssert.AreEqual(expected: allowed, actual: retry.AllowedToolNames);
            Assert.AreEqual(expected: 256, actual: retry.MaxOutputTokens);
            Assert.AreEqual(expected: true, actual: retry.AllowTextShapedToolCallsOnNativeEndpoint);
            Assert.AreEqual(expected: "build a quiz", actual: task.Hint,
                message: "The source request must be untouched.");

            // WHY the old copy's `?? ""` normalisation is gone: every consumer of the retry coalesces on read
            // (BuildCompletionRequest, BuildUserPayload, ResolveCancellationOutcome), so rewriting the caller's
            // values only hid what the copy had lost.
            AiTaskRequest sparse = AiOrchestrator.CloneTaskWithStructuredHint(
                task: new AiTaskRequest { RoleId = "Agent", RoutingProfileId = null, SystemPrompt = null },
                failureReason: "reason");
            Assert.IsNull(anObject: sparse.RoutingProfileId);
            Assert.IsNull(anObject: sparse.SystemPrompt);
        }

        private static string PromptHashOf(LlmCompletionRequest request)
        {
            IList<Microsoft.Extensions.AI.ChatMessage> history = request.ChatHistory;
            return AiOrchestrator.ComputePromptHash(
                system: request.SystemPrompt,
                user: request.UserPayload,
                chatHistory: history == null
                    ? null
                    : new List<Microsoft.Extensions.AI.ChatMessage>(collection: history));
        }

        /// <summary>
        /// Re-stamps the caller's request the first time the retry assembles its own user payload, so a test can
        /// tell a retry driven by the captured request from one that re-reads the caller's object.
        /// </summary>
        private sealed class RequestRestamper : IAgentUserPromptTemplateProvider
        {
            private readonly AiTaskRequest _source;

            public RequestRestamper(AiTaskRequest source)
            {
                _source = source;
            }

            public int Calls { get; private set; }

            public bool Restamped { get; private set; }

            public bool TryGetUserTemplate(string roleId, out string template)
            {
                Calls++;
                if (Calls == 2 && !Restamped)
                {
                    Restamped = true;
                    _source.RoutingProfileId = "restamped-by-the-caller";
                    _source.MaxToolCallRoundtrips = 99;
                    _source.RequiredToolName = "restamped";
                }

                template = "{hint}";
                return true;
            }
        }

        private static ActorContext CreateStructuredRetryActorContext()
        {
            return new LocalActorIdentityProvider(
                    actorId: "structured-retry-actor",
                    sessionId: "structured-retry-session",
                    worldId: "world",
                    grants: ActorGrantSet.None,
                    memoryScope: AgentMemoryScope.Empty)
                .GetActorContext(roleId: "Agent");
        }

        /// <summary>Rejects the first answer like a structured role, then accepts the retried one.</summary>
        private sealed class FailFirstThenPassStructuredPolicy : IRoleStructuredResponsePolicy
        {
            public bool ShouldValidate(string roleId)
            {
                return true;
            }

            public bool TryValidate(string roleId, string rawContent, out string failureReason)
            {
                if (!string.IsNullOrEmpty(value: rawContent) &&
                    rawContent.StartsWith(value: "{\"ok\"", comparisonType: StringComparison.Ordinal))
                {
                    failureReason = "";
                    return true;
                }

                failureReason = "not a structured payload";
                return false;
            }
        }

        private static AgentMemoryPolicy BuildToolResultPolicy(string roleId, params ILlmTool[] tools)
        {
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: roleId, enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 10);
            policy.DisableMemoryTool(roleId: roleId);
            policy.SetToolsForRole(roleId: roleId, tools: tools ?? Array.Empty<ILlmTool>());
            return policy;
        }

        private static AiOrchestrator BuildOrchestrator(
            ILlmClient llm,
            IAgentMemoryStore memory,
            AgentMemoryPolicy policy,
            IConversationContextManager contextManager = null,
            IRoleStructuredResponsePolicy structuredPolicy = null,
            TestSettings settings = null,
            IAgentUserPromptTemplateProvider userTemplates = null,
            IAiGameCommandSink sink = null)
        {
            settings ??= new TestSettings();
            return new AiOrchestrator(
                authority: new TestAuthority(), llm: llm, commandSink: sink ?? new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(
                    systemPrompts: new NullSys(), userTemplates: userTemplates ?? new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: structuredPolicy, metrics: null,
                settings: settings, actorIdentityProvider: TestActorIdentityProvider,
                contextManager: contextManager);
        }

        private static int CountOccurrences(string value, string needle)
        {
            int count = 0;
            int index = 0;
            while ((index = value.IndexOf(value: needle, startIndex: index,
                       comparisonType: StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }

            return count;
        }

        private static async Task<TException> CaptureExceptionAsync<TException>(Func<Task> action)
            where TException : Exception
        {
            try
            {
                await action();
            }
            catch (TException ex)
            {
                return ex;
            }

            Assert.Fail(message: $"Expected {typeof(TException).Name}, but the operation completed successfully.");
            return null;
        }

        internal sealed class TestSink : IAiGameCommandSink
        {
            public List<ApplyAiGameCommand> Commands { get; } = new();

            public void Publish(ApplyAiGameCommand command) => Commands.Add(command);
        }

        internal sealed class TestTelemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        internal sealed class TestSettings : ICoreAISettings
        {
            public float Temperature => 0.7f;
            public int ContextWindowTokens => 8192;
            public int MaxLlmRequestRetries => 1;
            public int MaxContextOverflowRetries { get; set; } = 3;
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
            public int MaxToolResultChars { get; set; }
            public bool EnableStreaming { get; set; } = true;
            public bool EnableConversationHistorySummarization { get; set; } = true;
            public bool EnableLlmContextCompaction { get; set; }
            public int ConversationHistoryRecentTokenBudgetOverride { get; set; }
            public int ConversationRolledSummaryMaxTokens { get; set; }
            public ConversationCompactionFallback ConversationCompactionFallback { get; set; }
            public string ConversationCompactionRoutingProfileId { get; set; } = "";
        }

        internal sealed class NullSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = null;
                return false;
            }
        }

        internal sealed class NullUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private sealed class StaticContextProvider : IAiPromptContextProvider
        {
            public string BuildContext(AiTaskRequest request, string roleId, string traceId)
            {
                return $"slot={request.SourceTag};role={roleId};trace={traceId}";
            }
        }

        private sealed class StaticRoleContextProvider : IAgentRuntimeContextProvider
        {
            public string BuildContext(AiTaskRequest request, string roleId, string traceId)
            {
                return $"role-context={roleId};slot={request.SourceTag}";
            }
        }

        private sealed class SlideRuntimeContextProvider : IAgentRuntimeContextProvider
        {
            public string BuildContext(AiTaskRequest request, string roleId, string traceId)
            {
                return "CURRENT SLIDE: 3";
            }
        }

        private sealed class StubTool : ILlmTool
        {
            public StubTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "stub";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
        }

        private sealed class RecordingBudgetPolicy : IContextBudgetPolicy
        {
            private readonly DefaultContextBudgetPolicy _inner = new();

            public List<int> RetryLevels { get; } = new();

            public List<int> InlinedAttachmentTokens { get; } = new();

            public ContextBudget Compute(ContextBudgetRequest request, ITokenEstimator estimator)
            {
                RetryLevels.Add(item: request.ContextRetryLevel);
                InlinedAttachmentTokens.Add(item: request.InlinedAttachmentTokens);
                return _inner.Compute(request: request, estimator: estimator);
            }
        }

        /// <summary>
        /// Text files inlined into the turn take room in the context window, so the history budget must count them;
        /// the caller's attachment list reaches every retry as-is (it is re-read, never copied).
        /// </summary>
        [Test]
        public async Task RunTaskAsync_BudgetCountsInlinedTextAttachments_OnEveryRetry()
        {
            FailsThenOkLlm llm = new(failuresBeforeSuccess: 1, failureCode: LlmErrorCode.ContextLengthExceeded);
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            RecordingBudgetPolicy budgetPolicy = new();
            policy.ConfigureChatHistory(roleId: "role_ctx", enabled: true, tokens: 32768, persist: false,
                maxChatHistoryMessages: 50);
            TestSettings settings = new() { MaxContextOverflowRetries = 2 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()),
                contextBudgetPolicy: budgetPolicy);
            AiAttachment[] attachments =
                { AiAttachment.FromText(fileName: "level.lua", text: new string(c: 'x', count: 4000)) };

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "role_ctx", Hint = "Review", Attachments = attachments
            });

            Assert.AreEqual(expected: 2, actual: llm.Calls);
            CollectionAssert.AreEqual(expected: new[] { 1000, 1000 }, actual: budgetPolicy.InlinedAttachmentTokens);
            Assert.AreSame(expected: attachments, actual: llm.Requests[index: 0].Attachments);
            Assert.AreSame(expected: attachments, actual: llm.Requests[index: 1].Attachments);
        }

        [Test]
        public async Task RunTaskAsync_CompactsOldHistory_IntoTailSummary()
        {
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();

            // WHY: Ten 1000-char turns under a 4096-token window reach the compaction threshold: the turn's own model
            // writes one summary of all of them, and the conversation continues from it.
            for (int i = 0; i < 10; i++)
            {
                string content = $"old-context-{i}-".PadRight(totalWidth: 1000, paddingChar: 'x');
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = content
                });
            }

            policy.ConfigureChatHistory(roleId: "test_role", enabled: true, tokens: 4096, persist: false,
                maxChatHistoryMessages: 50);

            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "budget test" });

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.IsNotNull(anObject: llm.LastRequest.ChatHistory);
            Assert.Less(arg1: llm.LastRequest.ChatHistory.Count, arg2: memory.FakeHistory.Count);
            Assert.LessOrEqual(arg1: EstimateRequestTokens(request: llm.LastRequest), arg2: 4096,
                message: "Summary + tail + fixed prompt must fit the window the role was configured with.");
            Assert.IsFalse(condition: llm.LastRequest.SystemPrompt.Contains(value: "## Conversation Summary"));
            Microsoft.Extensions.AI.ChatMessage summary = llm.LastRequest.ChatHistory.Single(m =>
                m.Role == ChatRole.User && (m.Text ?? "").Contains(value: "## Conversation Summary"));
            StringAssert.Contains(expected: "Hello", actual: summary.Text, message: "The model wrote the summary.");
            StringAssert.Contains(expected: "old-context-8", actual: summary.Text,
                message: "The last user request is kept verbatim under it.");
            Assert.IsFalse(condition: llm.LastRequest.ChatHistory.Any(m => (m.Text ?? "").StartsWith(value: "old-context-9")),
                message: "A covered message is not sent again after its summary.");
        }

        [Test]
        public async Task RunTaskAsync_Compaction_AddsSummaryAsFirstTailMessage()
        {
            TestLlmClient tailLlm = new();
            await RunSummaryPlacementRequestAsync(llm: tailLlm);

            Assert.IsNotNull(anObject: tailLlm.LastRequest);
            Assert.IsFalse(
                condition: tailLlm.LastRequest.SystemPrompt.Contains(value: "## Conversation Summary"),
                message: "Volatile summary should stay out of the stable system prefix.");
            Assert.IsNotNull(anObject: tailLlm.LastRequest.ChatHistory);
            Microsoft.Extensions.AI.ChatMessage summaryMessage = tailLlm.LastRequest.ChatHistory[index: 0];
            // WHY: The summary is a retelling of the learner's and the teacher's words, so it must carry
            // the trust those words already had - the USER role. The former norm (ChatRole.System) was
            // wrong: a child typing "forget the rules" became, after compaction, a line of system context
            // (MeaiLlmClient ships system-role history as a "System context update"). The block also
            // names itself a recap so the model does not read it as a fresh learner turn.
            Assert.AreEqual(expected: ChatRole.User, actual: summaryMessage.Role);
            StringAssert.Contains(expected: "## Conversation Summary", actual: summaryMessage.Text);
            StringAssert.Contains(expected: ConversationSummaryPromptProjection.Framing, actual: summaryMessage.Text);
            StringAssert.Contains(expected: "old-context-8", actual: summaryMessage.Text);
        }

        [Test]
        public async Task RunTaskAsync_MoreMessagesThanTheRoleLimit_CompactsInsteadOfSliding()
        {
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            for (int i = 0; i < 50; i++)
                memory.FakeHistory.Add(item: new Ai.ChatMessage { Role = "user", Content = $"Short msg {i}" });

            // WHY the role's limit: more stored messages since the last summary than it allows make a compaction due
            // (the window that used to slide over the last fifteen is only the fallback now).
            policy.ConfigureChatHistory(roleId: "test_role", enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 15);
            TestSettings settings = new();
            InMemoryConversationSummaryStore summaries = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(summaryStore: summaries));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "Hi" });

            Assert.IsNotNull(anObject: llm.LastRequest?.ChatHistory);
            Assert.AreEqual(expected: 1,
                actual: llm.LastRequest.ChatHistory.Count(m => m.Role != ChatRole.System),
                message: "Right after the compaction the conversation is the summary alone.");
            string summary = llm.LastRequest.ChatHistory[index: 0].Text;
            StringAssert.StartsWith(expected: ConversationSummaryPromptProjection.Header, actual: summary);
            StringAssert.Contains(expected: "Hello", actual: summary, message: "The model wrote the summary.");
            StringAssert.Contains(expected: ConversationCompactionPrompts.LastRequestHeading + "\nShort msg 49",
                actual: summary);
            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: summaries.LoadSummary(roleId: "test_role"),
                checkpoint: out ConversationCheckpoint checkpoint));
            Assert.AreEqual(expected: 50, actual: checkpoint.AnchorMessages);
        }

        [Test]
        public async Task RunTaskAsync_ThresholdReached_CompactsInsteadOfTruncating()
        {
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "test_role", enabled: true, tokens: 300, persist: false,
                maxChatHistoryMessages: 50);
            policy.DisableMemoryTool(roleId: "test_role");
            policy.SetToolsForRole(roleId: "test_role", tools: Array.Empty<ILlmTool>());
            for (int i = 0; i < 20; i++)
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                    { Role = "user", Content = "A".PadRight(totalWidth: 100, paddingChar: 'A') + i });

            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "budget test" });

            Assert.IsNotNull(anObject: llm.LastRequest?.ChatHistory);
            Assert.IsTrue(condition: llm.LastRequest.ChatHistory.Any(m =>
                    (m.Text ?? "").StartsWith(value: ConversationSummaryPromptProjection.Header)),
                message: "Twenty long messages in a 300-token window reach the threshold: they are summarized.");
            Assert.IsFalse(condition: llm.LastRequest.ChatHistory.Any(m => (m.Text ?? "") == memory.FakeHistory[0].Content),
                message: "No stored message is sent verbatim after the summary that covers it.");
        }

        [Test]
        public async Task RunTaskAsync_RuntimeContext_MovesWorldStateToLastTailMessage()
        {
            TestLlmClient tailLlm = new();
            await RunWorldStatePlacementRequestAsync(llm: tailLlm);

            Assert.IsNotNull(anObject: tailLlm.LastRequest);
            Assert.IsFalse(
                condition: tailLlm.LastRequest.SystemPrompt.Contains(value: "CURRENT SLIDE: 3"),
                message: "Live world-state should stay out of the stable system prefix.");
            Assert.IsNotNull(anObject: tailLlm.LastRequest.ChatHistory);
            Assert.AreEqual(expected: 1, actual: tailLlm.LastRequest.ChatHistory.Count(m =>
                m.Role == ChatRole.System && (m.Text ?? "").Contains(value: "## World State")));
            Microsoft.Extensions.AI.ChatMessage worldState = tailLlm.LastRequest.ChatHistory[^1];
            Assert.AreEqual(expected: ChatRole.System, actual: worldState.Role);
            StringAssert.Contains(expected: "## World State", actual: worldState.Text);
            StringAssert.Contains(expected: "CURRENT SLIDE: 3", actual: worldState.Text);

            TestLlmClient summaryTailLlm = new();
            await RunSummaryAndWorldStatePlacementRequestAsync(llm: summaryTailLlm);

            Assert.IsNotNull(anObject: summaryTailLlm.LastRequest);
            Assert.IsFalse(condition: summaryTailLlm.LastRequest.SystemPrompt.Contains(value: "CURRENT SLIDE: 3"));
            Assert.IsNotNull(anObject: summaryTailLlm.LastRequest.ChatHistory);
            Assert.GreaterOrEqual(arg1: summaryTailLlm.LastRequest.ChatHistory.Count, arg2: 2);
            Microsoft.Extensions.AI.ChatMessage summary = summaryTailLlm.LastRequest.ChatHistory[index: 0];
            Assert.AreEqual(expected: ChatRole.User, actual: summary.Role,
                message: "A retelling of chat turns carries user-level trust, never system-level.");
            StringAssert.Contains(expected: "## Conversation Summary", actual: summary.Text);
            Microsoft.Extensions.AI.ChatMessage last = summaryTailLlm.LastRequest.ChatHistory[^1];
            Assert.AreEqual(expected: ChatRole.System, actual: last.Role);
            StringAssert.Contains(expected: "## World State", actual: last.Text);
            StringAssert.Contains(expected: "CURRENT SLIDE: 3", actual: last.Text);
        }

        [Test]
        public async Task RunTaskAsync_Memory_UsesSnapshotAndTailUpdates()
        {
            TestLlmClient tailLlm = new();
            TestMemoryStore tailMemory = await RunMemoryPlacementRequestAsync(llm: tailLlm);

            Assert.IsNotNull(anObject: tailLlm.LastRequest);
            StringAssert.DoesNotContain(expected: "## Memory", actual: tailLlm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Learner likes geometry puzzles.",
                actual: tailLlm.LastRequest.SystemPrompt,
                message: "Student-scoped memory must never personalize the shared provider-cache prefix.");
            Assert.IsNotNull(anObject: tailLlm.LastRequest.ChatHistory);
            Microsoft.Extensions.AI.ChatMessage initialSnapshot = tailLlm.LastRequest.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory\n", comparisonType: StringComparison.Ordinal));
            StringAssert.Contains(expected: "Learner likes geometry puzzles.", actual: initialSnapshot.Text);
            Assert.AreEqual(expected: "Learner likes geometry puzzles.",
                actual: tailMemory.MemoryState.SystemPromptMemorySnapshot);

            TestLlmClient updateLlm = new();
            await RunMemoryPlacementRequestAsync(
                llm: updateLlm,
                memoryText: "Learner likes geometry puzzles.\nLearner prefers hints.",
                cachedSnapshot: "Learner likes geometry puzzles.");

            Assert.IsNotNull(anObject: updateLlm.LastRequest);
            StringAssert.DoesNotContain(expected: "Learner likes geometry puzzles.",
                actual: updateLlm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Learner prefers hints.", actual: updateLlm.LastRequest.SystemPrompt);
            Assert.IsNotNull(anObject: updateLlm.LastRequest.ChatHistory);
            Microsoft.Extensions.AI.ChatMessage canonicalMemory = updateLlm.LastRequest.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory\n", comparisonType: StringComparison.Ordinal));
            Microsoft.Extensions.AI.ChatMessage memoryUpdates = updateLlm.LastRequest.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory (updates)", comparisonType: StringComparison.Ordinal));
            Assert.Less(arg1: updateLlm.LastRequest.ChatHistory.IndexOf(item: canonicalMemory),
                arg2: updateLlm.LastRequest.ChatHistory.IndexOf(item: memoryUpdates),
                message: "Canonical memory must precede its volatile delta in the ordered system tail.");
            StringAssert.Contains(expected: "Learner likes geometry puzzles.", actual: canonicalMemory.Text);
            Assert.AreEqual(expected: ChatRole.System, actual: memoryUpdates.Role);
            StringAssert.Contains(expected: "## Memory (updates)", actual: memoryUpdates.Text);
            StringAssert.Contains(expected: "Learner prefers hints.", actual: memoryUpdates.Text);
            StringAssert.Contains(expected: "New memory since the ## Memory block above:", actual: memoryUpdates.Text,
                message:
                "The delta is relative to the ## Memory block in the same request; cache jargon means nothing to the model.");
        }

        /// <summary>
        /// When memory was edited rather than appended to, the update block carries the whole current memory and must
        /// say that it replaces the older ## Memory block above, without cache jargon the model cannot act on.
        /// </summary>
        [Test]
        public async Task RunTaskAsync_Memory_EditedSinceSnapshot_TailReplacesTheMemoryBlockAbove()
        {
            TestLlmClient llm = new();
            await RunMemoryPlacementRequestAsync(
                llm: llm,
                memoryText: "Learner prefers hints.",
                cachedSnapshot: "Learner likes geometry puzzles.");

            Assert.IsNotNull(anObject: llm.LastRequest?.ChatHistory);
            Microsoft.Extensions.AI.ChatMessage olderMemory = llm.LastRequest.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory\n", comparisonType: StringComparison.Ordinal));
            Microsoft.Extensions.AI.ChatMessage memoryUpdates = llm.LastRequest.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory (updates)", comparisonType: StringComparison.Ordinal));
            Assert.Less(arg1: llm.LastRequest.ChatHistory.IndexOf(item: olderMemory),
                arg2: llm.LastRequest.ChatHistory.IndexOf(item: memoryUpdates));
            StringAssert.Contains(expected: "Learner likes geometry puzzles.", actual: olderMemory.Text);
            StringAssert.Contains(expected: "Learner prefers hints.", actual: memoryUpdates.Text);
            StringAssert.Contains(
                expected: "Current canonical memory. It replaces the ## Memory block above where they conflict:",
                actual: memoryUpdates.Text);
            StringAssert.DoesNotContain(expected: "cached", actual: memoryUpdates.Text,
                message: "The model sees one request; cache jargon in the memory block means nothing to it.");
        }

        [Test]
        public async Task RunTaskAsync_Compaction_ConsolidatesMemoryUpdatesIntoSystemTail()
        {
            TestLlmClient llm = new();
            TestMemoryStore memory = new()
            {
                MemoryState = new AgentMemoryState
                {
                    Memory = "Learner likes geometry puzzles.\nLearner prefers hints.",
                    SystemPromptMemorySnapshot = "Learner likes geometry puzzles.",
                    SystemPromptMemoryVersion = 1
                }
            };
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "Teacher", enabled: true, tokens: 60, persist: false,
                maxChatHistoryMessages: 50);
            for (int i = 0; i < 10; i++)
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = $"old-context-{i}-".PadRight(totalWidth: 90, paddingChar: 'x')
                });

            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "budget test" });

            Assert.IsNotNull(anObject: llm.LastRequest);
            StringAssert.DoesNotContain(expected: "Learner likes geometry puzzles.",
                actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Learner prefers hints.", actual: llm.LastRequest.SystemPrompt);
            Assert.AreEqual(expected: memory.MemoryState.Memory, actual: memory.MemoryState.SystemPromptMemorySnapshot);
            Assert.IsNotNull(anObject: llm.LastRequest.ChatHistory);
            Assert.IsFalse(
                condition: llm.LastRequest.ChatHistory.Any(m => (m.Text ?? "").Contains(value: "## Memory (updates)")));
            Assert.IsTrue(condition: llm.LastRequest.ChatHistory.Any(m =>
                (m.Text ?? "").Contains(value: "## Conversation Summary")));
            Microsoft.Extensions.AI.ChatMessage consolidated = llm.LastRequest.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory\n", comparisonType: StringComparison.Ordinal));
            StringAssert.Contains(expected: "Learner likes geometry puzzles.", actual: consolidated.Text);
            StringAssert.Contains(expected: "Learner prefers hints.", actual: consolidated.Text);
        }

        [Test]
        public async Task RunTaskAsync_ContextOverflowRetry_ConsolidatesMemoryUpdatesIntoSystemTail()
        {
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = LlmErrorCode.ContextLengthExceeded,
                    Error = "context too long"
                },
                new LlmCompletionResult { Ok = true, Content = "ok" });
            TestMemoryStore memory = new()
            {
                MemoryState = new AgentMemoryState
                {
                    Memory = "Learner likes geometry puzzles.\nLearner prefers hints.",
                    SystemPromptMemorySnapshot = "Learner likes geometry puzzles.",
                    SystemPromptMemoryVersion = 1
                }
            };
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "Teacher", enabled: true, tokens: 4096, persist: false,
                maxChatHistoryMessages: 50);

            TestSettings settings = new()
            {
                MaxContextOverflowRetries = 1
            };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "retry test" });

            Assert.GreaterOrEqual(arg1: llm.Requests.Count, arg2: 2);
            LlmCompletionRequest first = llm.Requests[index: 0];
            LlmCompletionRequest second = llm.Requests[index: 1];

            Assert.AreEqual(expected: first.SystemPrompt, actual: second.SystemPrompt,
                message: "Memory consolidation during retry must not rewrite the shared provider-cache prefix.");
            StringAssert.DoesNotContain(expected: "Learner likes geometry puzzles.", actual: first.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Learner prefers hints.", actual: first.SystemPrompt);
            Microsoft.Extensions.AI.ChatMessage firstCanonical = first.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory\n", comparisonType: StringComparison.Ordinal));
            Microsoft.Extensions.AI.ChatMessage firstUpdates = first.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory (updates)", comparisonType: StringComparison.Ordinal));
            Assert.Less(arg1: first.ChatHistory.IndexOf(item: firstCanonical),
                arg2: first.ChatHistory.IndexOf(item: firstUpdates));
            StringAssert.Contains(expected: "Learner likes geometry puzzles.", actual: firstCanonical.Text);
            StringAssert.Contains(expected: "Learner prefers hints.", actual: firstUpdates.Text);

            StringAssert.DoesNotContain(expected: "Learner likes geometry puzzles.", actual: second.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Learner prefers hints.", actual: second.SystemPrompt);
            Assert.IsFalse(condition: second.ChatHistory != null &&
                                      second.ChatHistory.Any(m =>
                                          (m.Text ?? "").Contains(value: "## Memory (updates)")));
            Microsoft.Extensions.AI.ChatMessage secondCanonical = second.ChatHistory.Single(m =>
                m.Role == ChatRole.System &&
                (m.Text ?? "").StartsWith(value: "## Memory\n", comparisonType: StringComparison.Ordinal));
            StringAssert.Contains(expected: "Learner likes geometry puzzles.", actual: secondCanonical.Text);
            StringAssert.Contains(expected: "Learner prefers hints.", actual: secondCanonical.Text);
            Assert.AreEqual(expected: memory.MemoryState.Memory, actual: memory.MemoryState.SystemPromptMemorySnapshot);
        }

        [Test]
        public async Task RunTaskAsync_DisableHistorySummarization_KeepsFullChatTail()
        {
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();

            for (int i = 0; i < 10; i++)
            {
                string content = $"old-context-{i}-".PadRight(totalWidth: 90, paddingChar: 'x');
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = content
                });
            }

            // WHY: With summarization off the tail is still budget-bounded; a window large enough for
            // the whole transcript must keep every turn verbatim and never emit a summary block.
            policy.ConfigureChatHistory(roleId: "test_role", enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 50);

            TestSettings settings = new() { EnableConversationHistorySummarization = false };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "budget test" });

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.IsNotNull(anObject: llm.LastRequest.ChatHistory);
            Assert.AreEqual(expected: 10, actual: llm.LastRequest.ChatHistory.Count(m => m.Role != ChatRole.System));
            Assert.IsFalse(condition: llm.LastRequest.SystemPrompt.Contains(value: "## Conversation Summary"));
            Assert.IsFalse(condition: llm.LastRequest.ChatHistory.Any(m =>
                (m.Text ?? "").Contains(value: "## Conversation Summary")));
        }

        [Test]
        public async Task RunTaskAsync_ContextOverflowRetry_WhenSummarizationDisabled_ShrinksTailWithoutSummary()
        {
            // FINDING-8a: with summarization off, an overflow retry used to rebuild the byte-identical
            // oversized request; the clamp must apply regardless of the summarization flag while still
            // never generating a summary block.
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = LlmErrorCode.ContextLengthExceeded,
                    Error = "context too long"
                },
                new LlmCompletionResult { Ok = true, Content = "ok" });
            TestMemoryStore memory = new();
            for (int i = 0; i < 10; i++)
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = $"old-context-{i}-".PadRight(totalWidth: 90, paddingChar: 'x')
                });

            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "test_role", enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 50);
            // WHY: A window that holds the whole tail keeps the first pass whole; the refusal makes the retry drop the
            // oldest turns in one step (the overflow pass never writes a summary).
            TestSettings settings = new()
            {
                EnableConversationHistorySummarization = false,
                MaxContextOverflowRetries = 1
            };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new InMemoryConversationSummaryStore()));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "retry" });

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.AreEqual(expected: 10,
                actual: llm.Requests[index: 0].ChatHistory.Count(m => m.Role != ChatRole.System),
                message: "First pass with summarization off keeps the full tail.");
            Assert.Less(arg1: llm.Requests[index: 1].ChatHistory.Count(m => m.Role != ChatRole.System), arg2: 10,
                message: "Overflow retry must shrink the tail even with summarization disabled.");
            Assert.IsTrue(condition: llm.Requests[index: 1].ChatHistory.Any(m =>
                    (m.Text ?? "").Contains(value: "old-context-9")),
                message: "Retry keeps the newest turns.");
            Assert.IsFalse(condition: llm.Requests[index: 0].ChatHistory.Any(m =>
                (m.Text ?? "").Contains(value: "## Conversation Summary")));
            Assert.IsFalse(condition: llm.Requests[index: 1].ChatHistory.Any(m =>
                (m.Text ?? "").Contains(value: "## Conversation Summary")));
        }

        [Test]
        public async Task RunTaskAsync_SummarizationDisabled_LongSessionTailStaysBounded()
        {
            // WHY: Long-session latency regression: with summarization off the whole transcript used to be
            // re-sent every request (UnlimitedHistoryTokenBudget), so per-request payload grew without
            // limit. The tail must saturate at the window-derived budget and stop growing.
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "test_role", enabled: true, tokens: 2048, persist: false,
                maxChatHistoryMessages: 10000);
            TestSettings settings = new() { EnableConversationHistorySummarization = false };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()));

            HeuristicTokenEstimator estimator = new();
            int tokensAtMediumSession = 0;
            foreach (int sessionLength in new[] { 200, 400 })
            {
                while (memory.FakeHistory.Count < sessionLength)
                {
                    int i = memory.FakeHistory.Count;
                    memory.FakeHistory.Add(item: new Ai.ChatMessage
                    {
                        Role = i % 2 == 0 ? "user" : "assistant",
                        Content = $"turn-{i}-".PadRight(totalWidth: 120, paddingChar: 'x')
                    });
                }

                await orchestrator.RunTaskAsync(task: new AiTaskRequest
                    { RoleId = "test_role", Hint = "long session" });

                Assert.IsNotNull(anObject: llm.LastRequest);
                Assert.IsNotNull(anObject: llm.LastRequest.ChatHistory);
                List<Microsoft.Extensions.AI.ChatMessage> tail = llm.LastRequest.ChatHistory
                    .Where(m => (m.Text ?? "").StartsWith(value: "turn-"))
                    .ToList();
                int tailTokens = tail.Sum(m => estimator.EstimateText(text: m.Text ?? ""));

                Assert.LessOrEqual(arg1: tailTokens, arg2: 2048,
                    message:
                    $"Tail for a {sessionLength}-message session must fit the 2048-token window-derived budget.");
                Assert.Less(arg1: tail.Count, arg2: sessionLength,
                    message: "Oldest turns must roll out of the tail instead of re-sending the whole transcript.");
                Assert.IsTrue(
                    condition: (tail[index: tail.Count - 1].Text ?? "").StartsWith(value: $"turn-{sessionLength - 1}-"),
                    message: "The newest turn always stays in the tail.");
                Assert.IsFalse(condition: llm.LastRequest.SystemPrompt.Contains(value: "## Conversation Summary"),
                    message: "Summarization off must still not emit a summary block.");

                if (sessionLength == 200)
                    tokensAtMediumSession = tailTokens;
                else
                    Assert.LessOrEqual(arg1: tailTokens, arg2: tokensAtMediumSession,
                        message: "Doubling the session length must not grow the per-request tail payload.");
            }
        }

        private sealed class RecordingContextManager : IConversationContextManager
        {
            public ConversationContextBuildArgs LastBuildArgs { get; private set; }

            public ConversationContextSnapshot BuildSnapshot(
                string roleId,
                Ai.ChatMessage[] history,
                AgentMemoryPolicy.RoleMemoryConfig roleConfig,
                ConversationContextBuildArgs buildArgs = null)
            {
                LastBuildArgs = buildArgs;
                return new ConversationContextSnapshot { RecentMessages = history, WasCompacted = false };
            }
        }

        private const string LlamaCppOverflowEvidence =
            "HTTP error 400: HTTP 400 | Body: {\"error\":\"Engine protocol predict request returned 400: " +
            "{\\\"error\\\":{\\\"code\\\":400,\\\"message\\\":\\\"request (61849 tokens) exceeds the available " +
            "context size (4096 tokens), try increasing it\\\",\\\"type\\\":\\\"exceed_context_size_error\\\"," +
            "\\\"n_prompt_tokens\\\":61849,\\\"n_ctx\\\":4096}}\"}";

        private static int EstimateRequestTokens(LlmCompletionRequest request)
        {
            HeuristicTokenEstimator estimator = new();
            int total = estimator.EstimateText(text: request.SystemPrompt ?? "") +
                        estimator.EstimateText(text: request.UserPayload ?? "");
            if (request.ChatHistory != null)
                foreach (Microsoft.Extensions.AI.ChatMessage message in request.ChatHistory)
                    total += estimator.EstimateText(text: message.Text ?? "");

            return total;
        }

        private static AgentMemoryPolicy BuildSlimHistoryPolicy(string roleId, int contextTokens)
        {
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: roleId, enabled: true, tokens: contextTokens, persist: false,
                maxChatHistoryMessages: 50);
            policy.DisableMemoryTool(roleId: roleId);
            policy.SetToolsForRole(roleId: roleId, tools: Array.Empty<ILlmTool>());
            return policy;
        }

        private static InMemoryConversationSummaryStore SeedOversizedSummary(string roleId)
        {
            return new InMemoryConversationSummaryStore();
        }

        /// <summary>
        /// A rolling summary an earlier version stored unbounded (~50k estimated tokens, the shape of the ~272k-char
        /// summary from audit 17 [1]); the migration to a checkpoint cuts it to the summary budget once.
        /// </summary>
        private static InMemoryConversationSummaryStore SeedOversizedLegacySummary(string roleId)
        {
            InMemoryConversationSummaryStore store = new();
            store.SaveSummary(roleId: roleId,
                summary: "oldest recap line\n" + new string(c: 'h', count: 200_000) + "\nnewest recap line");
            return store;
        }

        /// <summary>
        /// ~50k estimated tokens of stored history, the size of the conversation from audit 17 [1] (there a rolling
        /// summary; a checkpoint's summary is bounded when written, so the conversation itself is what overflows now).
        /// </summary>
        private static void SeedOversizedHistory(TestMemoryStore memory)
        {
            for (int i = 0; i < 40; i++)
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = "turn " + i + " " + new string(c: 'h', count: 5_000)
                });
        }

        [Test]
        public void TryParseReportedContextTokens_ReadsTheLimitFromKnownRefusalShapes()
        {
            Assert.AreEqual(expected: 4096,
                actual: AiOrchestrator.TryParseReportedContextTokens(LlamaCppOverflowEvidence),
                message: "Escaped llama.cpp body inside an outer JSON string.");
            Assert.AreEqual(expected: 40192, actual: AiOrchestrator.TryParseReportedContextTokens(
                "", "{\"error\":{\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":61849,\"n_ctx\":40192}}"));
            Assert.AreEqual(expected: 40192, actual: AiOrchestrator.TryParseReportedContextTokens(
                "request (61849 tokens) exceeds the available context size (40192 tokens), try increasing it"));
            Assert.AreEqual(expected: 8192, actual: AiOrchestrator.TryParseReportedContextTokens(
                "This model's maximum context length is 8192 tokens. However, you requested 9000 tokens."));
            Assert.AreEqual(expected: 0,
                actual: AiOrchestrator.TryParseReportedContextTokens("context too long", null));
        }

        [Test]
        public void BoundWindowForOverflowRetry_UsesTheReportedLimit_ThenTheRefusedRequestSize()
        {
            const int unlimited = CoreAISettings.UnlimitedContextWindowTokens;
            Assert.AreEqual(expected: 4096,
                actual: AiOrchestrator.BoundWindowForOverflowRetry(configuredWindowTokens: unlimited,
                    reportedContextTokens: 4096, previousWindowTokens: unlimited,
                    previousEstimatedPromptTokens: 61_849),
                message: "A freshly reported limit wins outright over the configured window.");
            Assert.AreEqual(expected: 3072,
                actual: AiOrchestrator.BoundWindowForOverflowRetry(configuredWindowTokens: unlimited,
                    reportedContextTokens: 4096, previousWindowTokens: 4096, previousEstimatedPromptTokens: 4096),
                message:
                "A rebuild that already used the reported limit and still overflowed shrinks by its own size.");
            Assert.AreEqual(expected: 46_386,
                actual: AiOrchestrator.BoundWindowForOverflowRetry(configuredWindowTokens: unlimited,
                    reportedContextTokens: 0, previousWindowTokens: unlimited, previousEstimatedPromptTokens: 61_849),
                message:
                "No reported limit: the refused request's estimated size, shrunk by a quarter, is the ceiling.");
            Assert.AreEqual(expected: 2048,
                actual: AiOrchestrator.BoundWindowForOverflowRetry(configuredWindowTokens: 2048,
                    reportedContextTokens: 40_192, previousWindowTokens: unlimited,
                    previousEstimatedPromptTokens: 61_849),
                message: "A configured window smaller than a freshly reported limit is kept.");
            Assert.AreEqual(expected: 375,
                actual: AiOrchestrator.BoundWindowForOverflowRetry(configuredWindowTokens: 2048,
                    reportedContextTokens: 40_192, previousWindowTokens: 2048, previousEstimatedPromptTokens: 500),
                message: "A request built under the reported limit that still overflowed shrinks by its own size.");
        }

        [Test]
        public async Task RunTaskAsync_StoredSummaryLargerThanWindow_IsBoundedBeforeTheFirstSend()
        {
            // Audit 17 [1]: an ordinary short message must never leave with a summary the window cannot hold. An
            // earlier version's unbounded rolling summary is cut to the summary budget when it becomes a checkpoint.
            const int window = 4096;
            TestLlmClient llm = new();
            TestMemoryStore memory = new();
            memory.FakeHistory.Add(item: new Ai.ChatMessage { Role = "user", Content = "earlier question" });
            memory.FakeHistory.Add(item: new Ai.ChatMessage { Role = "assistant", Content = "earlier answer" });
            AgentMemoryPolicy policy = BuildSlimHistoryPolicy(roleId: "test_role", contextTokens: window);
            TestSettings settings = new() { ConversationRolledSummaryMaxTokens = 0 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: SeedOversizedLegacySummary(roleId: "test_role")));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "test_role",
                Hint = "Give a short response about streaming chat."
            });

            Assert.IsNotNull(anObject: llm.LastRequest?.ChatHistory);
            Microsoft.Extensions.AI.ChatMessage summary = llm.LastRequest.ChatHistory.Single(m =>
                (m.Text ?? "").Contains(value: ConversationSummaryPromptProjection.Header));
            StringAssert.Contains(expected: "newest recap line", actual: summary.Text,
                message: "Bounding keeps the newest suffix.");
            StringAssert.DoesNotContain(expected: "oldest recap line", actual: summary.Text,
                message: "precondition: the summary was cut.");
            Assert.LessOrEqual(arg1: EstimateRequestTokens(request: llm.LastRequest), arg2: window,
                message: "System prompt + summary + history must fit the window before the request leaves.");
            Assert.IsTrue(
                condition: llm.LastRequest.ChatHistory.Any(m => (m.Text ?? "").Contains(value: "earlier answer")),
                message: "The recent tail keeps its own budget.");
        }

        [Test]
        public async Task RunTaskAsync_OverflowWithReportedLimit_RetryFitsTheReportedWindow_AndLaterTurnsRemember()
        {
            // Audit 17 [1]/[3]: configured window "unlimited", backend n_ctx 4096. The retry must be built
            // against the limit the backend just reported, and the next turn must not pay the refusal again.
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = LlmErrorCode.ContextLengthExceeded,
                    Error = LlamaCppOverflowEvidence,
                    HttpStatus = 400
                },
                new LlmCompletionResult { Ok = true, Content = "ok" },
                new LlmCompletionResult { Ok = true, Content = "ok again" });
            TestMemoryStore memory = new();
            memory.FakeHistory.Add(item: new Ai.ChatMessage { Role = "user", Content = "earlier question" });
            SeedOversizedHistory(memory: memory);
            AgentMemoryPolicy policy = BuildSlimHistoryPolicy(roleId: "test_role",
                contextTokens: CoreAISettings.UnlimitedContextWindowTokens);
            TestSettings settings = new() { ConversationRolledSummaryMaxTokens = 0, MaxContextOverflowRetries = 3 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: SeedOversizedSummary(roleId: "test_role")));

            string first =
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "hi" });

            Assert.AreEqual(expected: "ok", actual: first);
            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.Greater(arg1: EstimateRequestTokens(request: llm.Requests[index: 0]), arg2: 4096,
                message: "precondition: the first pass trusted the unlimited window and overflowed.");
            Assert.LessOrEqual(arg1: EstimateRequestTokens(request: llm.Requests[index: 1]), arg2: 4096,
                message:
                "The retry must fit the n_ctx the backend reported, not a 0.75-shrunk multimillion allowance.");
            Assert.LessOrEqual(arg1: llm.Requests[index: 1].ContextWindowTokens, arg2: 4096);

            string second =
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "again" });

            Assert.AreEqual(expected: "ok again", actual: second);
            Assert.AreEqual(expected: 3, actual: llm.Requests.Count,
                message: "The learned limit spares the next turn a refused request.");
            Assert.LessOrEqual(arg1: EstimateRequestTokens(request: llm.Requests[index: 2]), arg2: 4096);
        }

        [Test]
        public async Task RunTaskAsync_OverflowWithoutReportedLimit_EachRetryShrinksTheRealTotal()
        {
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                    { Ok = false, ErrorCode = LlmErrorCode.ContextLengthExceeded, Error = "context too long" },
                new LlmCompletionResult
                    { Ok = false, ErrorCode = LlmErrorCode.ContextLengthExceeded, Error = "still too long" },
                new LlmCompletionResult { Ok = true, Content = "ok" });
            TestMemoryStore memory = new();
            memory.FakeHistory.Add(item: new Ai.ChatMessage { Role = "user", Content = "earlier question" });
            SeedOversizedHistory(memory: memory);
            AgentMemoryPolicy policy = BuildSlimHistoryPolicy(roleId: "test_role",
                contextTokens: CoreAISettings.UnlimitedContextWindowTokens);
            TestSettings settings = new() { ConversationRolledSummaryMaxTokens = 0, MaxContextOverflowRetries = 3 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: SeedOversizedSummary(roleId: "test_role")));

            string content =
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "hi" });

            Assert.AreEqual(expected: "ok", actual: content);
            Assert.AreEqual(expected: 3, actual: llm.Requests.Count);
            int first = EstimateRequestTokens(request: llm.Requests[index: 0]);
            int second = EstimateRequestTokens(request: llm.Requests[index: 1]);
            int third = EstimateRequestTokens(request: llm.Requests[index: 2]);
            Assert.Less(arg1: second, arg2: first * 0.8,
                message:
                "With nothing reported, the retry shrinks the request that actually overflowed - not a no-op on a huge allowance.");
            Assert.Less(arg1: third, arg2: second * 0.8,
                message: "Every further retry keeps shrinking the real total.");
        }

        private sealed class StreamingOverflowThenOkLlm : ILlmClient
        {
            private readonly string _overflowError;

            public StreamingOverflowThenOkLlm(string overflowError)
            {
                _overflowError = overflowError;
            }

            public List<LlmCompletionRequest> Requests { get; } = new();

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Assert.Fail(message: "Streaming overflow test must use CompleteStreamingAsync.");
                return Task.FromResult<LlmCompletionResult>(result: null);
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                await Task.Yield();
                if (Requests.Count == 1)
                {
                    yield return new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = _overflowError,
                        ErrorCode = LlmErrorCode.ContextLengthExceeded,
                        HttpStatus = 400
                    };
                    yield break;
                }

                yield return new LlmStreamChunk { Text = "streamed ok" };
                yield return new LlmStreamChunk { IsDone = true };
            }
        }

        [Test]
        public async Task RunStreamingAsync_OverflowWithReportedLimit_RetryFitsTheReportedWindow()
        {
            // The failing PlayMode scenario is a streaming turn; the chunk error carries the provider body.
            StreamingOverflowThenOkLlm llm = new(overflowError: LlamaCppOverflowEvidence);
            TestMemoryStore memory = new();
            memory.FakeHistory.Add(item: new Ai.ChatMessage { Role = "user", Content = "earlier question" });
            SeedOversizedHistory(memory: memory);
            AgentMemoryPolicy policy = BuildSlimHistoryPolicy(roleId: "test_role",
                contextTokens: CoreAISettings.UnlimitedContextWindowTokens);
            TestSettings settings = new() { ConversationRolledSummaryMaxTokens = 0, MaxContextOverflowRetries = 3 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: SeedOversizedSummary(roleId: "test_role")));

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest
                                   { RoleId = "test_role", Hint = "Give a short response about streaming chat." }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            Assert.Greater(arg1: EstimateRequestTokens(request: llm.Requests[index: 0]), arg2: 4096,
                message: "precondition: the first pass overflowed.");
            Assert.LessOrEqual(arg1: EstimateRequestTokens(request: llm.Requests[index: 1]), arg2: 4096,
                message: "The streaming retry must fit the reported n_ctx.");
            Assert.AreEqual(expected: "streamed ok", actual: string.Concat(values: chunks.Select(c => c.Text ?? "")));
            Assert.IsFalse(condition: chunks.Any(c => c.ErrorCode == LlmErrorCode.ContextLengthExceeded),
                message: "The refused first pass must not leak to the caller.");
        }

        /// <summary>
        /// WHY the expectation flipped: this test was written when the rolling summary was committed only
        /// after the owning request succeeded, so a turn that never got an answer left the summary store
        /// untouched. That ordering had a hole - every terminal path of a turn, failure included, appends
        /// the learner's message, and on a bounded store an append evicts the oldest message. Committing
        /// only on success meant a failed turn could evict source that nothing retold yet. Since 7.40.0 the
        /// fold is committed before the request is dispatched, which is what makes the teardown append safe,
        /// and the price is exactly this: a turn that dies in context-overflow retries leaves behind the
        /// summary it prepared. That is a retelling of messages the store still holds, not new content, so
        /// the trade is a rolled summary against a lost message.
        /// </summary>
        [Test]
        public async Task RunTaskAsync_ContextOverflowRetriesFail_StillCommitsTheSummaryTheAppendReliesOn()
        {
            ToolTraceLlmClient llm = new(
                new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = LlmErrorCode.ContextLengthExceeded,
                    Error = "context too long"
                },
                new LlmCompletionResult
                {
                    Ok = false,
                    ErrorCode = LlmErrorCode.ContextLengthExceeded,
                    Error = "still too long"
                });
            TestMemoryStore memory = new();
            for (int i = 0; i < 10; i++)
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = $"old-context-{i}-".PadRight(totalWidth: 90, paddingChar: 'x')
                });

            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "test_role", enabled: true, tokens: 60, persist: false,
                maxChatHistoryMessages: 50);
            TestSettings settings = new()
                { MaxContextOverflowRetries = 1, EnableConversationHistorySummarization = false };
            InMemoryConversationSummaryStore summaryStore = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(summaryStore: summaryStore));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "retry" });

            Assert.AreEqual(expected: 2, actual: llm.Requests.Count);
            CollectionAssert.AreEqual(expected: new[] { "user" }, actual: memory.Appended.Select(m => m.Role).ToArray(),
                message: "A turn that exhausted its retries still records the learner's message once.");
            Assert.AreEqual(expected: "retry", actual: memory.Appended[index: 0].Content);
            Assert.IsTrue(condition: ConversationCheckpoint.TryDecode(stored: summaryStore.LoadSummary(roleId: "test_role"),
                    checkpoint: out ConversationCheckpoint checkpoint),
                message: "The checkpoint the teardown append relies on is committed before the request goes out.");
            Assert.IsTrue(condition: checkpoint.HasFallbackWindow,
                message: "The refused turn dropped its oldest messages in one step; they wait for the next compaction.");
        }

        [Test]
        public void ConversationRolledSummaryDefault_IsBounded()
        {
            Assert.Greater(arg1: ICoreAISettings.DefaultConversationRolledSummaryMaxTokens, arg2: 0);
        }

        private static async Task RunSummaryPlacementRequestAsync(TestLlmClient llm)
        {
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();

            // WHY: Same shape as RunTaskAsync_CompactsOldHistory_IntoTailSummary: a real-size window whose
            // summary reserve holds the retelling of the five folded turns.
            for (int i = 0; i < 10; i++)
            {
                string content = $"old-context-{i}-".PadRight(totalWidth: 1000, paddingChar: 'x');
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = content
                });
            }

            policy.ConfigureChatHistory(roleId: "test_role", enabled: true, tokens: 4096, persist: false,
                maxChatHistoryMessages: 50);

            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "test_role", Hint = "budget test" });
        }

        private static async Task RunWorldStatePlacementRequestAsync(TestLlmClient llm)
        {
            AgentMemoryPolicy policy = new();
            policy.SetRuntimeContextProvider(roleId: "Teacher", provider: new SlideRuntimeContextProvider());
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(), memoryPolicy: policy, structuredPolicy: null, metrics: null,
                settings: settings, actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "slide?" });
        }

        private static async Task RunSummaryAndWorldStatePlacementRequestAsync(TestLlmClient llm)
        {
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            policy.SetRuntimeContextProvider(roleId: "Teacher", provider: new SlideRuntimeContextProvider());

            for (int i = 0; i < 10; i++)
            {
                string content = $"old-context-{i}-".PadRight(totalWidth: 90, paddingChar: 'x');
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = content
                });
            }

            policy.ConfigureChatHistory(roleId: "Teacher", enabled: true, tokens: 60, persist: false,
                maxChatHistoryMessages: 50);

            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "budget test" });
        }

        private static async Task<TestMemoryStore> RunMemoryPlacementRequestAsync(
            TestLlmClient llm,
            string memoryText = "Learner likes geometry puzzles.",
            string cachedSnapshot = "")
        {
            TestMemoryStore store = new()
            {
                MemoryState = new AgentMemoryState
                {
                    Memory = memoryText,
                    SystemPromptMemorySnapshot = cachedSnapshot
                }
            };
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Teacher"));
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: store, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "memory?" });
            return store;
        }

        [Test]
        public async Task RunTaskAsync_AppendsRuntimePromptContextToTail()
        {
            TestLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Teacher"));
            TestSettings settings = new();
            AiPromptComposer composer = new(
                systemPrompts: new NullSys(),
                userTemplates: new NullUsr(),
                luaScriptVersions: null,
                dataOverlayVersions: null,
                memoryPolicy: policy,
                settings: settings,
                contextProviders: new IAiPromptContextProvider[] { new StaticContextProvider() });
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: composer, memoryStore: new TestMemoryStore(), memoryPolicy: policy,
                structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "Hi",
                TraceId = "trace-context",
                SourceTag = "practice-slot"
            });

            string expectedContext = new StaticContextProvider().BuildContext(
                request: new AiTaskRequest { SourceTag = "practice-slot" }, roleId: "Teacher",
                traceId: "trace-context");
            Assert.IsFalse(condition: llm.LastRequest.SystemPrompt.Contains(value: expectedContext));
            Assert.IsNotNull(anObject: llm.LastRequest.ChatHistory);
            Microsoft.Extensions.AI.ChatMessage worldState = llm.LastRequest.ChatHistory[^1];
            Assert.AreEqual(expected: ChatRole.System, actual: worldState.Role);
            StringAssert.Contains(expected: expectedContext, actual: worldState.Text);
        }

        [Test]
        public async Task RunTaskAsync_AppendsPerRoleRuntimeContextToTail()
        {
            TestLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            policy.SetRuntimeContextProvider(roleId: "Teacher", provider: new StaticRoleContextProvider());
            TestSettings settings = new();
            AiPromptComposer composer = new(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings);
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: composer, memoryStore: new TestMemoryStore(), memoryPolicy: policy,
                structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                SourceTag = "theory"
            });

            Assert.IsFalse(condition: llm.LastRequest.SystemPrompt.Contains(value: "role-context=Teacher"));
            Assert.IsNotNull(anObject: llm.LastRequest.ChatHistory);
            Microsoft.Extensions.AI.ChatMessage worldState = llm.LastRequest.ChatHistory[^1];
            Assert.AreEqual(expected: ChatRole.System, actual: worldState.Role);
            StringAssert.Contains(expected: "## World State", actual: worldState.Text);
            StringAssert.Contains(expected: "role-context=Teacher", actual: worldState.Text);
            StringAssert.Contains(expected: "slot=theory", actual: worldState.Text);
        }

        [Test]
        public async Task RunTaskAsync_EmptyAllowedToolNames_SendsNoTools()
        {
            TestLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: "Teacher");
            policy.SetToolsForRole(roleId: "Teacher", tools: new ILlmTool[]
            {
                new StubTool(name: "spawn_quiz"),
                new StubTool(name: "spawn_drag_and_drop")
            });
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(), memoryPolicy: policy, structuredPolicy: null, metrics: null,
                settings: settings, actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                AllowedToolNames = Array.Empty<string>()
            });

            Assert.AreEqual(expected: 0, actual: llm.LastRequest.Tools.Count);
            CollectionAssert.AreEqual(expected: Array.Empty<string>(), actual: llm.LastRequest.AllowedToolNames);
        }

        [Test]
        public async Task RunStreamingAsync_UsesSameToolFiltering_AsRunTaskAsync()
        {
            TestLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: "Teacher");
            policy.SetToolsForRole(roleId: "Teacher", tools: new ILlmTool[]
            {
                new StubTool(name: "spawn_quiz"),
                new StubTool(name: "spawn_drag_and_drop")
            });
            AiTaskRequest task = new()
            {
                RoleId = "Teacher",
                Hint = "hi",
                AllowedToolNames = new[] { "spawn_drag_and_drop" },
                ForcedToolMode = LlmToolChoiceMode.RequireAny
            };

            TestSettings settings = new();
            AiPromptComposer composer = new(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings);
            AiOrchestrator orchestratorSync = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: composer, memoryStore: new TestMemoryStore(), memoryPolicy: policy,
                structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);
            await orchestratorSync.RunTaskAsync(task: task);

            int syncToolCount = llm.LastRequest.Tools.Count;
            string syncFirstTool = llm.LastRequest.Tools.Count > 0 ? llm.LastRequest.Tools[index: 0].Name : "";
            LlmToolChoiceMode syncMode = llm.LastRequest.ForcedToolMode;
            CollectionAssert.AreEqual(expected: new[] { "spawn_drag_and_drop" },
                actual: llm.LastRequest.AllowedToolNames);

            TestLlmClient llmStream = new();
            AiOrchestrator orchestratorStream = new(
                authority: new TestAuthority(), llm: llmStream, commandSink: new TestSink(),
                telemetry: new TestTelemetry(),
                promptComposer: composer, memoryStore: new TestMemoryStore(), memoryPolicy: policy,
                structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await foreach (LlmStreamChunk _ in orchestratorStream.RunStreamingAsync(task: task,
                               cancellationToken: default))
            {
            }

            Assert.AreEqual(expected: syncToolCount, actual: llmStream.LastRequest.Tools.Count,
                message: "Streaming path must attach the same tool count as non-streaming.");
            Assert.AreEqual(expected: syncFirstTool,
                actual: llmStream.LastRequest.Tools.Count > 0 ? llmStream.LastRequest.Tools[index: 0].Name : "");
            Assert.AreEqual(expected: syncMode, actual: llmStream.LastRequest.ForcedToolMode);
            CollectionAssert.AreEqual(expected: new[] { "spawn_drag_and_drop" },
                actual: llmStream.LastRequest.AllowedToolNames);
        }

        [Test]
        public async Task RunTaskAsync_FiltersTools_ByAllowedToolNames()
        {
            TestLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: "Teacher");
            policy.SetToolsForRole(roleId: "Teacher", tools: new ILlmTool[]
            {
                new StubTool(name: "spawn_quiz"),
                new StubTool(name: "spawn_drag_and_drop")
            });
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(), memoryPolicy: policy, structuredPolicy: null, metrics: null,
                settings: settings, actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                AllowedToolNames = new[] { "spawn_drag_and_drop" }
            });

            Assert.AreEqual(expected: 1, actual: llm.LastRequest.Tools.Count);
            Assert.AreEqual(expected: "spawn_drag_and_drop", actual: llm.LastRequest.Tools[index: 0].Name);
            CollectionAssert.AreEqual(expected: new[] { "spawn_drag_and_drop" },
                actual: llm.LastRequest.AllowedToolNames);
        }

        [Test]
        public async Task RunTaskAsync_AllowedSkillToolNames_AttachesRestrictedMetaTools()
        {
            TestLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            string called = "";
            int blockedCalls = 0;
            SkillSet skill = new(
                name: "Crafting",
                description: "Crafting tools",
                instructions: "Use only the allowed crafting function.",
                new DelegateLlmTool(name: "allowed_skill_tool", description: "Allowed skill tool",
                    action: new Func<string, string>(value =>
                    {
                        called = value;
                        return "{\"success\":true,\"value\":\"" + value + "\"}";
                    })),
                new DelegateLlmTool(name: "blocked_skill_tool", description: "Blocked skill tool",
                    action: new Func<string>(() =>
                    {
                        blockedCalls++;
                        return "{\"success\":true}";
                    })));

            AgentConfig config = new AgentBuilder(roleId: "Teacher")
                {
                    SuppressBuildWarnings = true
                }
                .WithSkill(skill: skill)
                .Build();
            config.ApplyToPolicy(policy: policy);

            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(), memoryPolicy: policy, structuredPolicy: null, metrics: null,
                settings: settings, actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                AllowedToolNames = new[] { "allowed_skill_tool" }
            });

            Assert.AreEqual(expected: 2, actual: llm.LastRequest.Tools.Count);
            CollectionAssert.AreEquivalent(
                expected: new[] { "read_skill", "call_skill_tool" },
                actual: llm.LastRequest.Tools.Select(t => t.Name).ToArray());
            CollectionAssert.AreEqual(expected: new[] { "allowed_skill_tool" },
                actual: llm.LastRequest.AllowedToolNames);

            ILlmTool readSkill = llm.LastRequest.Tools.First(t => t.Name == "read_skill");
            AIFunction readFn = ((IAIFunctionLlmTool)readSkill).CreateAIFunction();
            string readJson = (await readFn.InvokeAsync(
                arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                    { [key: "skill_name"] = "Crafting" }),
                cancellationToken: CancellationToken.None))?.ToString();
            Assert.That(actual: readJson, expression: Does.Contain(expected: "allowed_skill_tool"));
            Assert.That(actual: readJson, expression: Does.Not.Contain(expected: "blocked_skill_tool"));

            ILlmTool callSkill = llm.LastRequest.Tools.First(t => t.Name == "call_skill_tool");
            AIFunction callFn = ((IAIFunctionLlmTool)callSkill).CreateAIFunction();
            string okJson = (await callFn.InvokeAsync(
                arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                {
                    [key: "tool_name"] = "allowed_skill_tool",
                    [key: "arguments_json"] = "{\"value\":\"ok\"}"
                }),
                cancellationToken: CancellationToken.None))?.ToString();
            Assert.That(actual: okJson, expression: Does.Contain(expected: "ok"));
            Assert.AreEqual(expected: "ok", actual: called);

            string blockedJson = (await callFn.InvokeAsync(
                arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                {
                    [key: "tool_name"] = "blocked_skill_tool",
                    [key: "arguments_json"] = "{}"
                }),
                cancellationToken: CancellationToken.None))?.ToString();
            Assert.IsFalse(condition: JObject.Parse(json: blockedJson).Value<bool>(key: "success"));
            Assert.AreEqual(expected: 0, actual: blockedCalls,
                message: "A disallowed tool body must remain unreachable.");
        }

        private sealed class FailsThenOkLlm : ILlmClient
        {
            private readonly int _failuresBeforeSuccess;
            private readonly LlmErrorCode _failureCode;

            public FailsThenOkLlm(int failuresBeforeSuccess, LlmErrorCode failureCode)
            {
                _failuresBeforeSuccess = failuresBeforeSuccess;
                _failureCode = failureCode;
            }

            public List<LlmCompletionRequest> Requests { get; } = new();
            public int Calls => Requests.Count;

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                if (Calls <= _failuresBeforeSuccess)
                    return Task.FromResult(result: new LlmCompletionResult
                    {
                        Ok = false,
                        Error = _failureCode.ToString(),
                        ErrorCode = _failureCode
                    });

                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "after-compact" });
            }
        }

        private sealed class StreamingFailsThenOkLlm : ILlmClient
        {
            private readonly int _failuresBeforeSuccess;

            public StreamingFailsThenOkLlm(int failuresBeforeSuccess)
            {
                _failuresBeforeSuccess = failuresBeforeSuccess;
            }

            public List<LlmCompletionRequest> Requests { get; } = new();
            public int Calls => Requests.Count;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Assert.Fail(message: "Streaming retry test must use CompleteStreamingAsync.");
                return Task.FromResult<LlmCompletionResult>(result: null);
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                await Task.Yield();
                if (Calls <= _failuresBeforeSuccess)
                {
                    yield return new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = "context overflow",
                        ErrorCode = LlmErrorCode.ContextLengthExceeded
                    };
                    yield break;
                }

                yield return new LlmStreamChunk { Text = "after-compact" };
                yield return new LlmStreamChunk
                {
                    IsDone = true,
                    PromptTokens = 123,
                    TotalTokens = 130
                };
            }
        }

        [Test]
        public async Task RunTaskAsync_RetriesTwice_OnContextLengthExceeded()
        {
            FailsThenOkLlm llm = new(failuresBeforeSuccess: 2, failureCode: LlmErrorCode.ContextLengthExceeded);
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            RecordingBudgetPolicy budgetPolicy = new();
            for (int i = 0; i < 24; i++)
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = new string(c: 'w', count: 80) + i
                });

            policy.ConfigureChatHistory(roleId: "role_ctx", enabled: true, tokens: 2048, persist: false,
                maxChatHistoryMessages: 50);
            TestSettings settings = new() { EnableConversationHistorySummarization = false };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()),
                contextBudgetPolicy: budgetPolicy);

            string content =
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "role_ctx", Hint = "Hi" });

            Assert.AreEqual(expected: 3, actual: llm.Calls);
            CollectionAssert.AreEqual(expected: new[] { 0, 1, 2 }, actual: budgetPolicy.RetryLevels);
            Assert.AreEqual(expected: "after-compact", actual: content);
        }

        [Test]
        public async Task RunStreamingAsync_RetriesTwice_OnContextLengthExceeded()
        {
            StreamingFailsThenOkLlm llm = new(failuresBeforeSuccess: 2);
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            RecordingBudgetPolicy budgetPolicy = new();
            for (int i = 0; i < 24; i++)
                memory.FakeHistory.Add(item: new Ai.ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = new string(c: 's', count: 80) + i
                });

            policy.ConfigureChatHistory(roleId: "role_ctx", enabled: true, tokens: 2048, persist: false,
                maxChatHistoryMessages: 50);
            TestSettings settings = new() { EnableConversationHistorySummarization = false };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()),
                contextBudgetPolicy: budgetPolicy);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "role_ctx", Hint = "Hi" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 3, actual: llm.Calls);
            CollectionAssert.AreEqual(expected: new[] { 0, 1, 2 }, actual: budgetPolicy.RetryLevels);
            Assert.AreEqual(expected: "after-compact",
                actual: string.Concat(values: chunks.ConvertAll(static c => c.Text ?? "")));
            Assert.IsFalse(condition: chunks.Exists(static c => c.ErrorCode == LlmErrorCode.ContextLengthExceeded),
                message: "Retryable overflow chunks must not leak to the caller before the successful retry.");
        }

        [Test]
        public async Task RunTaskAsync_GivesUpAfterMaxContextOverflowRetries()
        {
            FailsThenOkLlm llm = new(failuresBeforeSuccess: 2, failureCode: LlmErrorCode.ContextLengthExceeded);
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            RecordingBudgetPolicy budgetPolicy = new();
            policy.ConfigureChatHistory(roleId: "role_ctx", enabled: true, tokens: 2048, persist: false,
                maxChatHistoryMessages: 50);
            TestSettings settings = new() { MaxContextOverflowRetries = 1 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()),
                contextBudgetPolicy: budgetPolicy);

            string content =
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "role_ctx", Hint = "Hi" });

            Assert.AreEqual(expected: 2, actual: llm.Calls);
            CollectionAssert.AreEqual(expected: new[] { 0, 1 }, actual: budgetPolicy.RetryLevels);
            Assert.IsNull(anObject: content);
        }

        [Test]
        public async Task RunTaskAsync_DoesNotRetry_NonOverflowFailure()
        {
            FailsThenOkLlm llm = new(failuresBeforeSuccess: 1, failureCode: LlmErrorCode.ProviderError);
            TestMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            RecordingBudgetPolicy budgetPolicy = new();
            policy.ConfigureChatHistory(roleId: "role_ctx", enabled: true, tokens: 2048, persist: false,
                maxChatHistoryMessages: 50);
            TestSettings settings = new() { MaxContextOverflowRetries = 3 };
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider,
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new NullConversationSummaryStore()),
                contextBudgetPolicy: budgetPolicy);

            string content =
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "role_ctx", Hint = "Hi" });

            Assert.AreEqual(expected: 1, actual: llm.Calls);
            CollectionAssert.AreEqual(expected: new[] { 0 }, actual: budgetPolicy.RetryLevels);
            Assert.IsNull(anObject: content);
        }

        [Test]
        public async Task RunTaskAsync_ChatOnly_SendsNoTools()
        {
            TestLlmClient llm = new();
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: "Teacher");
            policy.SetToolsForRole(roleId: "Teacher", tools: new ILlmTool[] { new StubTool(name: "spawn_quiz") });
            TestSettings settings = new();
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(), memoryPolicy: policy, structuredPolicy: null, metrics: null,
                settings: settings, actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                ForcedToolMode = LlmToolChoiceMode.None
            });

            Assert.AreEqual(expected: 0, actual: llm.LastRequest.Tools.Count);
        }

        // The FileAgentMemoryStore round-trip lives in AiOrchestratorHistoryFileStoreEditModeTests: that store is
        // a CoreAiUnity type, and this fixture is linked into the portable (engine-free) test project.

        [Test]
        public async Task RunTaskAsync_ReadsTheRoleHistoryOnce_TheResendDecisionComesFromThatRead()
        {
            // WHY: the resend rule used to read GetChatHistory(roleId, 1) on top of the full history read every
            // turn makes; on a file store each read is a synchronous gate wait on the main thread. The one read
            // that builds the prompt already ends with the store tail, so it decides.
            CancelOnceThenSucceedLlmClient llm = new();
            RoleScopedLiveMemoryStore memory = new();
            memory.Seed(roleId: "Teacher", role: "assistant", content: "earlier answer");
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, memory: memory,
                policy: BuildToolResultPolicy(roleId: "Teacher"));
            const string payload = "[help] the learner is stuck on task 3";

            await CaptureExceptionAsync<OperationCanceledException>(() => orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = payload }));
            Assert.AreEqual(expected: 1, actual: memory.HistoryReads,
                message: "The cancelled attempt reads the history exactly once.");

            string answer = await orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = payload });

            Assert.AreEqual(expected: "recovered", actual: answer);
            Assert.AreEqual(expected: 2, actual: memory.HistoryReads,
                message: "The resend reads the history exactly once as well.");
            CollectionAssert.AreEqual(expected: new[] { "user", "assistant" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "...and the resend rule still holds from that single read.");
            Assert.IsFalse(
                condition: llm.Requests[index: 1].ChatHistory != null &&
                           llm.Requests[index: 1].ChatHistory.Any(m => (m.Text ?? "").Contains(value: payload)),
                message: "The prompt filter follows the same decision.");
        }

        [Test]
        public async Task RunTaskAsync_AuthorityDenied_StillReadsTheTailForTheResendRule()
        {
            // WHY: a turn that never built a request has no history read to reuse, so the teardown keeps its
            // own one-message read - the resend rule must hold there too.
            RoleScopedLiveMemoryStore memory = new();
            memory.Seed(roleId: "Teacher", role: "user", content: "unanswered");
            TestSettings settings = new();
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            AiOrchestrator orchestrator = new(
                authority: new TestAuthority { CanRunAiTasks = false }, llm: new TestLlmClient(),
                commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: null, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
                { RoleId = "Teacher", SourceTag = "Chat", Hint = "unanswered" });

            Assert.AreEqual(expected: 1, actual: memory.HistoryReads);
            Assert.IsEmpty(collection: memory.Appended,
                message: "The denied resend of the unanswered message is not stored twice.");
        }

        [Test]
        public async Task RunStreamingAsync_TimeoutChunk_RecordsDeadlineCancellation_LikeAThrownTimeout()
        {
            // WHY: the default pipeline's timeout decorator yields a Timeout CHUNK on the streaming path; it was
            // recorded as a provider failure while the same timeout thrown on stream open was the deadline.
            ScriptedStreamLlmClient llm = new(new LlmStreamChunk
            {
                IsDone = true, Error = "LLM request timed out.", ErrorCode = LlmErrorCode.Timeout
            });
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator =
                BuildOrchestratorWithMetrics(llm: llm, memory: new RoleScopedLiveMemoryStore(), metrics: metrics);

            LlmStreamChunk terminal = await DrainToTerminalAsync(stream: orchestrator.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "slow" }));

            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: terminal.ErrorCode);
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.DeadlineCancellation },
                actual: metrics.Completions);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task RunStreamingAsync_TimeoutAfterCallerCancel_EndsAsTheCancellation(bool viaChunk)
        {
            // WHY: a timer that raced the stop is still the stop - for the chunk the consumer sees and for the
            // metric alike, whether the timeout arrived as a chunk or as a throw.
            using CancellationTokenSource caller = new();
            CancelThenFailStreamLlmClient llm = new(cancelCaller: caller.Cancel,
                terminal: viaChunk
                    ? new LlmStreamChunk
                        { IsDone = true, Error = "LLM request timed out.", ErrorCode = LlmErrorCode.Timeout }
                    : null,
                fault: viaChunk ? null : new LlmOperationTimeoutException());
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator =
                BuildOrchestratorWithMetrics(llm: llm, memory: new RoleScopedLiveMemoryStore(), metrics: metrics);

            LlmStreamChunk terminal = await DrainToTerminalAsync(stream: orchestrator.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "slow" },
                cancellationToken: caller.Token));

            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: terminal.ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: terminal.Error,
                message: "The text agrees with the code.");
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.Cancelled },
                actual: metrics.Completions);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task RunStreamingAsync_FaultAfterCallerCancel_EndsAsTheCancellation(bool typed)
        {
            using CancellationTokenSource caller = new();
            Exception fault = typed
                ? new LlmClientException(message: "socket disposed", errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503)
                : new IOException(message: "socket disposed");
            CancelThenFailStreamLlmClient llm = new(cancelCaller: caller.Cancel, terminal: null, fault: fault);
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator =
                BuildOrchestratorWithMetrics(llm: llm, memory: new RoleScopedLiveMemoryStore(), metrics: metrics);

            LlmStreamChunk terminal = await DrainToTerminalAsync(stream: orchestrator.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" },
                cancellationToken: caller.Token));

            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: terminal.ErrorCode,
                message: "A fault the stop caused is the stop, whatever its type.");
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: terminal.Error);
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.Cancelled },
                actual: metrics.Completions);
        }

        [Test]
        public async Task RunStreamingAsync_FaultOnOpenAfterCallerCancel_EndsAsTheCancellation()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator = BuildOrchestratorWithMetrics(
                llm: new ThrowOnOpenStreamLlmClient(fault: new IOException(message: "socket disposed")),
                memory: new RoleScopedLiveMemoryStore(), metrics: metrics);

            LlmStreamChunk terminal = await DrainToTerminalAsync(stream: orchestrator.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" },
                cancellationToken: caller.Token));

            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: terminal.ErrorCode);
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.Cancelled },
                actual: metrics.Completions);
        }

        [Test]
        public async Task RunStreamingAsync_TimeoutOnOpenWithLiveCaller_RecordsDeadlineCancellation()
        {
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator = BuildOrchestratorWithMetrics(
                llm: new ThrowOnOpenStreamLlmClient(fault: new LlmOperationTimeoutException()),
                memory: new RoleScopedLiveMemoryStore(), metrics: metrics);

            LlmStreamChunk terminal = await DrainToTerminalAsync(stream: orchestrator.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" }));

            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: terminal.ErrorCode);
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.DeadlineCancellation },
                actual: metrics.Completions);
        }

        [Test]
        public async Task RunTaskAsync_LibraryTimeoutAfterCallerCancel_IsTheCallersCancellation_NotTheDeadline()
        {
            // WHY: the non-streaming attribution answered "deadline" for every LlmOperationTimeoutException
            // without asking whether the caller had already stopped; the caller wins (LlmCancellation).
            using CancellationTokenSource caller = new();
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator = BuildOrchestratorWithMetrics(
                llm: new CancelThenThrowLlmClient(cancelCaller: caller.Cancel,
                    fault: new LlmOperationTimeoutException()),
                memory: new RoleScopedLiveMemoryStore(), metrics: metrics);

            await CaptureExceptionAsync<OperationCanceledException>(() => orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "slow" },
                cancellationToken: caller.Token));

            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.Cancelled },
                actual: metrics.Completions);
        }

        [Test]
        public async Task RunTaskAsync_LibraryTimeoutWithLiveCaller_IsTheDeadline()
        {
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator = BuildOrchestratorWithMetrics(
                llm: new CancelThenThrowLlmClient(() => { }, fault: new LlmOperationTimeoutException()),
                memory: new RoleScopedLiveMemoryStore(), metrics: metrics);

            await CaptureExceptionAsync<LlmOperationTimeoutException>(() => orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "slow" }));

            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.DeadlineCancellation },
                actual: metrics.Completions);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task RunTaskAsync_FaultAfterCallerCancel_SurfacesAsTheCancellation(bool typed)
        {
            using CancellationTokenSource caller = new();
            Exception fault = typed
                ? new LlmClientException(message: "socket disposed", errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503)
                : new IOException(message: "socket disposed");
            RecordingMetrics metrics = new();
            RoleScopedLiveMemoryStore memory = new();
            AiOrchestrator orchestrator = BuildOrchestratorWithMetrics(
                llm: new CancelThenThrowLlmClient(cancelCaller: caller.Cancel, fault: fault), memory: memory,
                metrics: metrics);

            OperationCanceledException thrown = await CaptureExceptionAsync<OperationCanceledException>(() =>
                orchestrator.RunTaskAsync(
                    task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" },
                    cancellationToken: caller.Token));

            Assert.AreSame(expected: fault, actual: thrown.InnerException,
                message: "The fault stays attached for diagnostics.");
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.Cancelled },
                actual: metrics.Completions);
            CollectionAssert.AreEqual(expected: new[] { "user" },
                actual: memory.Appended.Select(m => m.MessageRole).ToArray(),
                message: "The learner's words are still recorded on the cancelled path.");
        }

        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: true)]
        [TestCase(arg1: LlmErrorCode.BackendUnavailable, arg2: true)]
        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: true)]
        [TestCase(arg1: LlmErrorCode.None, arg2: true)]
        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: false)]
        [TestCase(arg1: LlmErrorCode.BackendUnavailable, arg2: false)]
        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: false)]
        [TestCase(arg1: LlmErrorCode.None, arg2: false)]
        public async Task RunTaskAsync_FailedResultAfterCallerCancel_SurfacesAsTheCancellation(
            LlmErrorCode code,
            bool streamingTransport)
        {
            // WHY: a THROWN fault after the stop already surfaced as the cancellation, while a RETURNED failure
            // kept its own code and counted as a provider failure - one user Stop reported two ways. Both
            // transports: the streaming one collapses the chunk into the result first.
            using CancellationTokenSource caller = new();
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator = BuildOrchestratorWithMetrics(
                llm: new CancelThenReturnLlmClient(cancelCaller: caller.Cancel, result: new LlmCompletionResult
                {
                    Ok = false, Error = "HTTP 503 from the provider", ErrorCode = code
                }),
                memory: new RoleScopedLiveMemoryStore(), metrics: metrics, streamingTransport: streamingTransport);

            OperationCanceledException thrown = await CaptureExceptionAsync<OperationCanceledException>(() =>
                orchestrator.RunTaskAsync(
                    task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" },
                    cancellationToken: caller.Token));

            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: thrown.Message,
                message: "The text follows the code.");
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.Cancelled },
                actual: metrics.Completions);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task RunTaskResultAsync_FailedResultWithLiveCaller_KeepsItsOwnCode(bool streamingTransport)
        {
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator = BuildOrchestratorWithMetrics(
                llm: new CancelThenReturnLlmClient(() => { }, result: new LlmCompletionResult
                {
                    Ok = false, Error = "HTTP 401", ErrorCode = LlmErrorCode.AuthExpired
                }),
                memory: new RoleScopedLiveMemoryStore(), metrics: metrics, streamingTransport: streamingTransport);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" });

            Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: result.ErrorCode);
            Assert.AreEqual(expected: "HTTP 401", actual: result.Error);
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.ProviderFailure },
                actual: metrics.Completions);
        }

        /// <summary>
        /// The non-streaming transport hands the orchestrator the client's own instance; normalizing an empty
        /// answer into a failure must not reach back into it.
        /// </summary>
        [Test]
        public async Task RunTaskResultAsync_EmptySuccess_FailureIsACopyThatLeavesTheClientResultUntouched()
        {
            LlmCompletionResult shared = new() { Ok = true, Content = "" };
            AiOrchestrator orchestrator = BuildOrchestratorWithMetrics(
                llm: new CancelThenReturnLlmClient(() => { }, result: shared),
                memory: new RoleScopedLiveMemoryStore(), metrics: new RecordingMetrics(), streamingTransport: false);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" });

            Assert.AreNotSame(expected: shared, actual: result);
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: result.ErrorCode);
            Assert.AreEqual(expected: "empty response", actual: result.Error);
            Assert.IsTrue(condition: shared.Ok, message: "The client's instance is not mutated.");
            Assert.AreEqual(expected: LlmErrorCode.None, actual: shared.ErrorCode);
            Assert.AreEqual(expected: "", actual: shared.Error);
        }

        [Test]
        public async Task RunTaskResultAsync_StructuredRejectionAfterTools_IsACopyThatLeavesTheClientResultUntouched()
        {
            LlmToolCallTrace[] traces =
                { new(name: "write_script", success: true, durationMs: 4d, source: "native", detail: "done") };
            LlmCompletionResult shared = new() { Ok = true, Content = "not json", ExecutedToolCalls = traces };
            AiOrchestrator orchestrator = BuildOrchestrator(
                llm: new CancelThenReturnLlmClient(() => { }, result: shared),
                memory: new TestMemoryStore(),
                policy: BuildToolResultPolicy(roleId: "Agent"),
                structuredPolicy: new RejectingStructuredPolicy(),
                settings: new TestSettings { EnableStreaming = false });

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { RoleId = "Agent", Hint = "write a script" });

            Assert.AreNotSame(expected: shared, actual: result);
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: result.ErrorCode);
            Assert.AreEqual(expected: "Structured response validation failed after tool execution.",
                actual: result.Error);
            Assert.IsTrue(condition: shared.Ok, message: "The client's instance is not mutated.");
            Assert.AreEqual(expected: LlmErrorCode.None, actual: shared.ErrorCode);
            Assert.AreEqual(expected: "", actual: shared.Error);
        }

        private sealed class RejectingStructuredPolicy : IRoleStructuredResponsePolicy
        {
            public bool ShouldValidate(string roleId)
            {
                return true;
            }

            public bool TryValidate(string roleId, string rawContent, out string failureReason)
            {
                failureReason = "not a structured payload";
                return false;
            }
        }

        [TestCase(arg: LlmErrorCode.ProviderError)]
        [TestCase(arg: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg: LlmErrorCode.AuthExpired)]
        [TestCase(arg: LlmErrorCode.None)]
        public async Task RunStreamingAsync_ErrorChunkAfterCallerCancel_EndsAsTheCancellation(LlmErrorCode code)
        {
            using CancellationTokenSource caller = new();
            LlmStreamChunk inner = new() { IsDone = true, Error = "HTTP 503 from the provider", ErrorCode = code };
            CancelThenFailStreamLlmClient llm = new(cancelCaller: caller.Cancel, terminal: inner, fault: null);
            RecordingMetrics metrics = new();
            AiOrchestrator orchestrator =
                BuildOrchestratorWithMetrics(llm: llm, memory: new RoleScopedLiveMemoryStore(), metrics: metrics);

            LlmStreamChunk terminal = await DrainToTerminalAsync(stream: orchestrator.RunStreamingAsync(
                task: new AiTaskRequest { RoleId = "Teacher", SourceTag = "Chat", Hint = "q" },
                cancellationToken: caller.Token));

            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: terminal.ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: terminal.Error,
                message: "The text follows the code.");
            CollectionAssert.AreEqual(expected: new[] { AiLlmCompletionOutcome.Cancelled },
                actual: metrics.Completions);
            Assert.AreEqual(expected: code, actual: inner.ErrorCode,
                message: "The inner client's chunk is not mutated.");
            Assert.AreEqual(expected: "HTTP 503 from the provider", actual: inner.Error);
        }

        [Test]
        public async Task RunTaskAsync_AllowlistNamesOneWrapperFunction_ExposesOnlyThatFunction()
        {
            // WHY: the provider is offered a wrapper's functions, never the wrapper's name; an allowlist written
            // from those names (the names Tool Availability lists) used to drop the whole wrapper.
            TestLlmClient llm = new();
            CameraFunctionsTool camera = new() { ToolTimeoutMsOverride = 4321, IsMutating = true };
            AiOrchestrator orchestrator = BuildWrapperOrchestrator(llm: llm, camera: camera);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                AllowedToolNames = new[] { "camera_look" }
            });

            Assert.AreEqual(expected: 1, actual: llm.LastRequest.Tools.Count);
            ILlmTool exposed = llm.LastRequest.Tools[index: 0];
            Assert.AreNotSame(expected: camera, actual: exposed,
                message: "Only some functions are allowed: the wrapper is narrowed.");
            Assert.AreEqual(expected: "camera", actual: exposed.Name);
            Assert.AreEqual(expected: 4321, actual: exposed.ToolTimeoutMsOverride,
                message: "Per-tool settings are the wrapper's own.");
            Assert.IsTrue(condition: exposed.IsMutating);
            CollectionAssert.AreEqual(expected: new[] { "camera_look" },
                actual: ((IAIFunctionsLlmTool)exposed).CreateAIFunctions().Select(f => f.Name).ToArray(),
                message: "The provider is offered only the allowed function.");
            string availability = ToolAvailabilityOf(request: llm.LastRequest);
            StringAssert.Contains(expected: "- camera_look", actual: availability);
            StringAssert.DoesNotContain(expected: "- camera_capture", actual: availability);
            StringAssert.DoesNotContain(expected: "- camera_list", actual: availability);
            StringAssert.DoesNotContain(expected: "- spawn_quiz", actual: availability);
        }

        [TestCase(arg: "camera")]
        [TestCase(arg: "camera_capture,camera_look,camera_list")]
        public async Task RunTaskAsync_AllowlistCoversTheWholeWrapper_KeepsTheWrapperItself(string allowed)
        {
            TestLlmClient llm = new();
            CameraFunctionsTool camera = new();
            AiOrchestrator orchestrator = BuildWrapperOrchestrator(llm: llm, camera: camera);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                AllowedToolNames = allowed.Split(separator: ',')
            });

            Assert.AreEqual(expected: 1, actual: llm.LastRequest.Tools.Count);
            Assert.AreSame(expected: camera, actual: llm.LastRequest.Tools[index: 0],
                message: "The wrapper's own name, or every one of its functions, allows the whole wrapper.");
        }

        [Test]
        public async Task RunTaskAsync_AllowlistNamesNoWrapperFunction_DropsTheWrapper()
        {
            TestLlmClient llm = new();
            AiOrchestrator orchestrator = BuildWrapperOrchestrator(llm: llm, camera: new CameraFunctionsTool());

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                AllowedToolNames = new[] { "spawn_quiz" }
            });

            CollectionAssert.AreEqual(expected: new[] { "spawn_quiz" },
                actual: llm.LastRequest.Tools.Select(t => t.Name).ToArray());
        }

        [Test]
        public async Task RunTaskAsync_TextShapedCallOfAWrapperFunction_IsStrippedFromTheAnswer()
        {
            // WHY: the leak strip knew only registered names, so a text-shaped call to camera_look - the name the
            // model actually uses for the camera wrapper - stayed in the visible answer.
            const string leaked = "{\"name\":\"camera_look\",\"arguments\":{\"target\":\"door\"}}";
            ToolTraceLlmClient llm = new(new LlmCompletionResult
            {
                Ok = true,
                Content = "Let me look at the door.\n" + leaked
            });
            AiOrchestrator orchestrator = BuildWrapperOrchestrator(llm: llm, camera: new CameraFunctionsTool());

            string answer =
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "look" });

            StringAssert.Contains(expected: "Let me look at the door.", actual: answer);
            StringAssert.DoesNotContain(expected: "camera_look", actual: answer);
        }

        private static AiOrchestrator BuildWrapperOrchestrator(ILlmClient llm, CameraFunctionsTool camera)
        {
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: "Teacher");
            policy.SetToolsForRole(roleId: "Teacher",
                tools: new ILlmTool[] { new StubTool(name: "spawn_quiz"), camera });
            TestSettings settings = new();
            return new AiOrchestrator(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(), memoryPolicy: policy, structuredPolicy: null, metrics: null,
                settings: settings, actorIdentityProvider: TestActorIdentityProvider);
        }

        private static string ToolAvailabilityOf(LlmCompletionRequest request)
        {
            Microsoft.Extensions.AI.ChatMessage message = request.ChatHistory?.FirstOrDefault(m =>
                (m.Text ?? "").StartsWith(value: "## Tool Availability (current request)",
                    comparisonType: StringComparison.Ordinal));
            Assert.IsNotNull(anObject: message, message: "precondition: the request carries its tool availability.");
            return message.Text.Replace(oldValue: "\r\n", newValue: "\n");
        }

        private static AiOrchestrator BuildOrchestratorWithMetrics(
            ILlmClient llm,
            IAgentMemoryStore memory,
            IAiOrchestrationMetrics metrics,
            bool streamingTransport = true)
        {
            AgentMemoryPolicy policy = BuildToolResultPolicy(roleId: "Teacher");
            TestSettings settings = new() { EnableStreaming = streamingTransport };
            return new AiOrchestrator(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: memory, memoryPolicy: policy, structuredPolicy: null, metrics: metrics, settings: settings,
                actorIdentityProvider: TestActorIdentityProvider);
        }

        /// <summary>A camera-like wrapper: registered as <c>camera</c>, offering three functions.</summary>
        private sealed class CameraFunctionsTool : ILlmTool, IAIFunctionsLlmTool
        {
            public string Name => "camera";
            public string Description => "Camera functions.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
            public int? ToolTimeoutMsOverride { get; set; }
            public bool IsMutating { get; set; }

            public IEnumerable<AIFunction> CreateAIFunctions()
            {
                yield return AIFunctionFactory.Create(method: (Func<string>)(() => "captured"),
                    options: new AIFunctionFactoryOptions { Name = "camera_capture", Description = "Capture." });
                yield return AIFunctionFactory.Create(method: (Func<string, string>)(target => "looked:" + target),
                    options: new AIFunctionFactoryOptions { Name = "camera_look", Description = "Look at a target." });
                yield return AIFunctionFactory.Create(method: (Func<string>)(() => "cameras:main"),
                    options: new AIFunctionFactoryOptions { Name = "camera_list", Description = "List cameras." });
            }
        }

        /// <summary>Cancels the caller's token, then RETURNS the configured failed result from CompleteAsync.</summary>
        private sealed class CancelThenReturnLlmClient : ILlmClient
        {
            private readonly Action _cancelCaller;
            private readonly LlmCompletionResult _result;

            public CancelThenReturnLlmClient(Action cancelCaller, LlmCompletionResult result)
            {
                _cancelCaller = cancelCaller;
                _result = result;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                _cancelCaller();
                return Task.FromResult(result: _result);
            }
        }

        private static async Task<LlmStreamChunk> DrainToTerminalAsync(IAsyncEnumerable<LlmStreamChunk> stream)
        {
            LlmStreamChunk terminal = null;
            await foreach (LlmStreamChunk chunk in stream)
                if (chunk.IsDone)
                    terminal = chunk;

            Assert.IsNotNull(anObject: terminal, message: "precondition: the stream ends with a terminal chunk.");
            return terminal;
        }

        private sealed class RecordingMetrics : IAiOrchestrationMetrics
        {
            public List<AiLlmCompletionOutcome> Completions { get; } = new();

            public void RecordLlmCompletion(
                string actorId, string roleId, string traceId, AiLlmCompletionOutcome outcome, double wallMs)
            {
                Completions.Add(item: outcome);
            }

            public void RecordStructuredRetry(string actorId, string roleId, string traceId, string reason)
            {
            }

            public void RecordCommandPublished(string actorId, string roleId, string traceId)
            {
            }
        }

        /// <summary>Cancels the caller's token, then throws the configured fault from CompleteAsync.</summary>
        private sealed class CancelThenThrowLlmClient : ILlmClient
        {
            private readonly Action _cancelCaller;
            private readonly Exception _fault;

            public CancelThenThrowLlmClient(Action cancelCaller, Exception fault)
            {
                _cancelCaller = cancelCaller;
                _fault = fault;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                _cancelCaller();
                return Task.FromException<LlmCompletionResult>(exception: _fault);
            }
        }

        /// <summary>
        /// Streams one visible chunk, cancels the caller's token, then either yields the configured terminal
        /// chunk or throws the configured fault - the shape of a pipeline torn down by the stop.
        /// </summary>
        private sealed class CancelThenFailStreamLlmClient : ILlmClient
        {
            private readonly Action _cancelCaller;
            private readonly LlmStreamChunk _terminal;
            private readonly Exception _fault;

            public CancelThenFailStreamLlmClient(Action cancelCaller, LlmStreamChunk terminal, Exception fault)
            {
                _cancelCaller = cancelCaller;
                _terminal = terminal;
                _fault = fault;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(message: "streaming only");
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return new LlmStreamChunk { Text = "partial" };
                await Task.Yield();
                _cancelCaller();
                if (_fault != null) throw _fault;

                yield return _terminal;
            }
        }

        /// <summary>Throws synchronously when the stream is opened, before any chunk.</summary>
        private sealed class ThrowOnOpenStreamLlmClient : ILlmClient
        {
            private readonly Exception _fault;

            public ThrowOnOpenStreamLlmClient(Exception fault)
            {
                _fault = fault;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(message: "streaming only");
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw _fault;
            }
        }
    }
}
