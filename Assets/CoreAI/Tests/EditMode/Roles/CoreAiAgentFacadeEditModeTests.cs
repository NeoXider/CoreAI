using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="CoreAiAgent"/>, the one front door, over a real orchestrator (<see cref="OrchestratorAgentPort"/>):
    /// a session ask is part of the chat's history, a one-off leaves it untouched, no model gives the setup sentence,
    /// mode and thinking apply per call and as runtime settings, Stop cancels the session's turn.
    /// </summary>
    public sealed class CoreAiAgentFacadeEditModeTests
    {
        private sealed class Composition
        {
            public AgentMemoryPolicy Policy { get; } = new();
            public InMemoryAgentMemoryStore Memory { get; } = new();
            public LocalActorIdentityProvider Identity { get; } = new(actorId: "player");
            public ScriptedLlm Llm { get; } = new();
            public AiOrchestrator Orchestrator { get; private set; }
            public CoreAiAgent Agent { get; private set; }

            public static Composition Create(Func<string> missingEndpoint = null)
            {
                Composition c = new();
                CoreAISettingsOptions settings = new() { UniversalSystemPromptPrefix = "" };
                c.Orchestrator = new AiOrchestrator(authority: new SoloAuthorityHost(), llm: c.Llm,
                    commandSink: new NullSink(), telemetry: new SessionTelemetryCollector(),
                    promptComposer: new AiPromptComposer(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                        userTemplates: new NoAgentUserPromptTemplateProvider(), luaScriptVersions: null,
                        dataOverlayVersions: null, memoryPolicy: c.Policy, settings: settings),
                    memoryStore: c.Memory, memoryPolicy: c.Policy, structuredPolicy: null, metrics: null,
                    settings: settings, actorIdentityProvider: c.Identity);
                c.Agent = new CoreAiAgent(port: new OrchestratorAgentPort(orchestrator: c.Orchestrator,
                    policy: c.Policy, memory: c.Memory, identity: c.Identity, missingEndpoint: missingEndpoint));
                return c;
            }

            /// <summary>A turn a chat window sends: the chat source, the same actor, the Agent.</summary>
            public Task<LlmCompletionResult> ChatTurnAsync(string text)
            {
                ActorContext actor = Identity.GetActorContext(roleId: BuiltInAgentRoleIds.Agent);
                return Orchestrator.RunTaskResultAsync(task: new AiTaskRequest
                {
                    RoleId = BuiltInAgentRoleIds.Agent, Hint = text, SourceTag = "Chat", ActorContext = actor,
                    CancellationScope = actor.SessionId
                });
            }
        }

        private static int Turns(LlmCompletionRequest request)
        {
            return request?.ChatHistory?.Count(message => message.Role != MEAI.ChatRole.System) ?? 0;
        }

        [Test]
        public async Task ASessionAsk_IsInTheChatsHistory_AndTheChatsNextTurnReadsIt()
        {
            Composition c = Composition.Create();

            string answer = await c.Agent.AskAsync(message: "the sky here is green");

            Assert.AreEqual(expected: "answer 1", actual: answer);
            Assert.AreEqual(expected: 2, actual: c.Agent.Session.History.Count, message: "the line and its answer");
            await c.ChatTurnAsync(text: "what colour is the sky?");
            Assert.AreEqual(expected: 2, actual: Turns(request: c.Llm.Requests.Last()),
                message: "the chat window's turn sees what code asked");
            StringAssert.Contains(expected: "the sky here is green",
                actual: string.Join(separator: "\n", values: c.Llm.Requests.Last().ChatHistory.Select(m => m.Text)));
            Assert.IsTrue(condition: c.Agent.Session.Snapshot().IsPersisted, message: "the Agent's session persists");
        }

        [Test]
        public async Task AOneOff_LeavesTheSessionUntouched_AndReadsNoHistory()
        {
            Composition c = Composition.Create();
            await c.Agent.AskAsync(message: "first");

            string idea = await c.Agent.AskAsync(message: "name this level",
                options: new AgentAskOptions { UseSession = false });

            Assert.AreEqual(expected: "answer 2", actual: idea);
            Assert.AreEqual(expected: 0, actual: Turns(request: c.Llm.Requests.Last()), message: "no history read");
            Assert.AreEqual(expected: 2, actual: c.Agent.Session.History.Count, message: "no history written");
        }

        [Test]
        public async Task NoModel_AskThrowsTheSetupSentence_AndNothingIsSent()
        {
            const string setup = "No model endpoint is configured: open F2 > AI Settings.";
            Composition c = Composition.Create(missingEndpoint: () => setup);

            AgentNotConfiguredException thrown = null;
            try
            {
                await c.Agent.AskAsync(message: "hi");
            }
            catch (AgentNotConfiguredException ex)
            {
                thrown = ex;
            }

            Assert.IsNotNull(anObject: thrown);
            Assert.AreEqual(expected: setup, actual: thrown.Message);
            LlmCompletionResult result = await c.Agent.AskResultAsync(message: "hi");
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: setup, actual: result.Error);
            Assert.IsEmpty(collection: c.Llm.Requests);
        }

        [Test]
        public async Task ModeAndThinking_ApplyPerCall_AndAsRuntimeSettings()
        {
            Composition c = Composition.Create();

            await c.Agent.AskAsync(message: "plain");
            CollectionAssert.Contains(collection: ToolNames(request: c.Llm.Requests.Last()), actual: "memory");

            await c.Agent.AskAsync(message: "no tools, think hard", options: new AgentAskOptions
                { Mode = AgentToolMode.NoTools, Thinking = LlmReasoningEffort.High });
            Assert.IsEmpty(collection: ToolNames(request: c.Llm.Requests.Last()));
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: c.Llm.Requests.Last().Reasoning?.Effort);

            c.Agent.Mode = AgentToolMode.NoTools;
            c.Agent.Thinking = LlmReasoningEffort.Low;
            await c.Agent.AskAsync(message: "settings");
            Assert.AreEqual(expected: AgentToolMode.NoTools, actual: c.Policy.GetToolMode(roleId: BuiltInAgentRoleIds.Agent));
            Assert.IsEmpty(collection: ToolNames(request: c.Llm.Requests.Last()));
            Assert.AreEqual(expected: LlmReasoningEffort.Low, actual: c.Llm.Requests.Last().Reasoning?.Effort);

            c.Agent.Mode = AgentToolMode.Full;
            await c.Agent.AskAsync(message: "back");
            CollectionAssert.Contains(collection: ToolNames(request: c.Llm.Requests.Last()), actual: "memory");
        }

        [Test]
        public async Task Stop_CancelsTheSessionsTurn_AndBusyFollowsIt()
        {
            Composition c = Composition.Create();
            c.Llm.Hold = true;
            List<AgentAskPhase> phases = new();
            c.Agent.StatusChanged += status => phases.Add(item: status.Phase);

            Task<LlmCompletionResult> turn = c.Agent.AskResultAsync(message: "build a castle");
            await c.Llm.Started.Task;
            Assert.IsTrue(condition: c.Agent.IsBusy);

            c.Agent.Stop();
            bool cancelled = false;
            try
            {
                LlmCompletionResult result = await turn;
                cancelled = !result.Ok && result.ErrorCode == LlmErrorCode.Cancelled;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(condition: cancelled);
            Assert.IsFalse(condition: c.Agent.IsBusy);
            Assert.AreEqual(expected: AgentAskPhase.Started, actual: phases[index: 0]);
        }

        [Test]
        public async Task PortableFacadeStopKeepsTheOneShotAlive()
        {
            Composition c = Composition.Create();
            c.Llm.Hold = true;
            using QueuedAiOrchestrator queue = new(inner: c.Orchestrator, options: new AiOrchestrationQueueOptions());
            CoreAiAgent agent = new(port: new OrchestratorAgentPort(orchestrator: queue, policy: c.Policy,
                memory: c.Memory, identity: c.Identity));
            using CancellationTokenSource stopOneShot = new();
            Task<LlmCompletionResult> chat = agent.AskResultAsync(message: "chat");
            await c.Llm.Started.Task;
            Task<LlmCompletionResult> oneShot = agent.AskResultAsync(message: "one-shot",
                options: new AgentAskOptions { UseSession = false }, cancellationToken: stopOneShot.Token);
            await c.Llm.SecondStarted.Task;
            try
            {
                agent.Stop();
                Assert.IsTrue(condition: c.Llm.Tokens[index: 0].IsCancellationRequested);
                Assert.IsFalse(condition: c.Llm.Tokens[index: 1].IsCancellationRequested);
            }
            finally
            {
                stopOneShot.Cancel();
                await AwaitCancellationAsync(task: chat);
                await AwaitCancellationAsync(task: oneShot);
            }

            static async Task AwaitCancellationAsync(Task task)
            {
                try { await task; }
                catch (OperationCanceledException) { }
            }
        }

        [Test]
        public async Task StreamAsync_YieldsTheText_AndReportsTheTurn()
        {
            Composition c = Composition.Create();
            List<AgentAskStatus> statuses = new();
            c.Agent.StatusChanged += status => statuses.Add(item: status);

            List<string> parts = new();
            await foreach (string part in c.Agent.StreamAsync(message: "hello")) parts.Add(item: part);

            Assert.AreEqual(expected: "answer 1", actual: string.Concat(values: parts));
            Assert.AreEqual(expected: AgentAskPhase.Completed, actual: statuses.Last().Phase);
            Assert.AreEqual(expected: "answer 1", actual: statuses.Last().Text);
        }

        [TestCase(arg: OrchestrationStyle.Team)]
        [TestCase(arg: OrchestrationStyle.Plan)]
        public async Task PerCallReadOnlySurvivesTheLeadDriver(OrchestrationStyle style)
        {
            Composition c = Composition.Create();
            using OrchestratorSessionRegistry sessions = new(
                options: new OrchestratorModeOptions { Enabled = true, Style = style },
                subAgents: new SubAgentRegistry(definitions: new[]
                {
                    new SubAgentDefinition(id: "worker", roleId: BuiltInAgentRoleIds.Agent,
                        description: "Builds.", allowedToolNames: new[] { "execute_lua" })
                }), subAgentRunner: c.Orchestrator);
            OrchestratorAgentPort inner = new(orchestrator: c.Orchestrator, policy: c.Policy,
                memory: c.Memory, identity: c.Identity);
            CoreAiAgent agent = new(port: new DriverPort(inner: inner, driver: new OrchestratorChatDriver(sessions: sessions)));
            string starter = style == OrchestrationStyle.Team ? SubAgentTeamToolNames.Start : DelegateTaskTool.DefaultName;

            await agent.AskAsync(message: "inspect", options: new AgentAskOptions { Mode = AgentToolMode.ReadOnly });
            CollectionAssert.DoesNotContain(collection: ToolNames(request: c.Llm.Requests.Last()), actual: starter);
            await agent.AskAsync(message: "build");
            CollectionAssert.Contains(collection: ToolNames(request: c.Llm.Requests.Last()), actual: starter);
            await agent.AskAsync(message: "inspect again", options: new AgentAskOptions { Mode = AgentToolMode.ReadOnly });
            CollectionAssert.DoesNotContain(collection: ToolNames(request: c.Llm.Requests.Last()), actual: starter);
        }

        private sealed class DriverPort : IAgentPort
        {
            private readonly OrchestratorAgentPort _inner;
            private readonly OrchestratorChatDriver _driver;

            public DriverPort(OrchestratorAgentPort inner, OrchestratorChatDriver driver)
            {
                _inner = inner;
                _driver = driver;
            }

            public string MissingEndpointMessage => _inner.MissingEndpointMessage;
            public AgentMemoryPolicy Policy => _inner.Policy;
            public AiTaskRequest CreateSessionRequest(string text, string roleId) =>
                _inner.CreateSessionRequest(text: text, roleId: roleId);
            public AiTaskRequest CreateOneShotRequest(string text, string roleId) =>
                _inner.CreateOneShotRequest(text: text, roleId: roleId);
            public async Task<LlmCompletionResult> RunAsync(AiTaskRequest request, CancellationToken cancellationToken)
            {
                LeadTurn turn = await _driver.BeginTurnAsync(request: request, cancellationToken: cancellationToken);
                try
                {
                    return await _inner.RunAsync(request: turn.Request, cancellationToken: cancellationToken);
                }
                finally
                {
                    _driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
                }
            }

            public IAsyncEnumerable<LlmStreamChunk> StreamAsync(AiTaskRequest request, CancellationToken cancellationToken) =>
                _inner.StreamAsync(request: request, cancellationToken: cancellationToken);
            public IReadOnlyList<ChatMessage> GetHistory(string roleId) => _inner.GetHistory(roleId: roleId);
            public void ClearHistory(string roleId) => _inner.ClearHistory(roleId: roleId);
            public void Stop(string roleId) => _inner.Stop(roleId: roleId);
        }

        private static string[] ToolNames(LlmCompletionRequest request)
        {
            return (request.Tools ?? Array.Empty<ILlmTool>()).Select(tool => tool.Name).ToArray();
        }

        private sealed class ScriptedLlm : ILlmClient
        {
            public List<LlmCompletionRequest> Requests { get; } = new();

            public bool Hold { get; set; }
            public List<CancellationToken> Tokens { get; } = new();
            public TaskCompletionSource<bool> SecondStarted { get; } =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> Started { get; } =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                Tokens.Add(item: cancellationToken);
                Started.TrySetResult(result: true);
                if (Requests.Count >= 2) SecondStarted.TrySetResult(result: true);
                if (Hold) await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);

                return new LlmCompletionResult { Ok = true, Content = "answer " + Requests.Count };
            }
        }

        private sealed class NullSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
}
