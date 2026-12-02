using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The orchestrator's end of a turn for background jobs (<c>dev-docs/BACKGROUND_TOOL_JOBS.md</c>, "Stop"): a turn that
    /// failed without being stopped cancels the jobs it started with the record "cancelled: the turn failed", in the
    /// streaming path before the failure reaches the consumer (a chat cancels the turn once it reads one). A failed
    /// step of a resumable task (<see cref="AiTaskRequest.ToolJobStopToken"/>) leaves its jobs to the next step, and an
    /// answered turn leaves them running.
    /// </summary>
    [TestFixture]
    public sealed class ToolJobOrchestratorEditModeTests
    {
        private SynchronizationContext _previousContext;
        private ToolJobRegistry _jobs;
        private double _now;

        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _now = 0d;
            _jobs = new ToolJobRegistry(clock: () => _now);
        }

        [TearDown]
        public void TearDown()
        {
            _jobs.Dispose();
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task AFailedTurn_CancelsTheJobsItStarted_BecauseTheTurnFailed_AndNothingWakes(bool streaming)
        {
            List<AgentSessionMember> wakes = new();
            _jobs.WakeRequested += wakes.Add;
            JobStartingClient client = new(registry: _jobs, fail: true);
            AiOrchestrator orchestrator = Create(client: client);
            AiTaskRequest task = new() { RoleId = "Teacher", Hint = "build the city" };

            if (streaming)
                await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(task: task))
                {
                    if (!chunk.IsDone) continue;

                    Assert.AreEqual(expected: ToolJobState.Cancelled, actual: client.Job().State,
                        message: "the jobs are settled before the failure reaches the consumer");
                }
            else
                Assert.IsFalse(condition: (await orchestrator.RunTaskResultAsync(task: task)).Ok);

            _now += 20d;
            _jobs.Pump();
            Assert.AreEqual(expected: ToolJobState.Cancelled, actual: client.Job().State);
            CollectionAssert.IsEmpty(collection: wakes);
            LlmTurnInbox next = new();
            using (_jobs.BeginTurn(owner: client.Owner, inbox: next, traceId: "next"))
            {
                IReadOnlyList<string> lines = next.TakeForDelivery();
                Assert.AreEqual(expected: 1, actual: lines.Count);
                StringAssert.StartsWith(expected: "[background job j1 cancelled: the turn failed] wait 'the city'",
                    actual: lines[index: 0]);
            }
        }

        [Test]
        public async Task AFailedStepOfAResumableTask_LeavesItsJobsRunningForTheNextStep()
        {
            using CancellationTokenSource taskStop = new();
            JobStartingClient client = new(registry: _jobs, fail: true);
            AiOrchestrator orchestrator = Create(client: client);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher", Hint = "build the city", AgentMemberPath = new[] { "X" },
                ToolJobStopToken = taskStop.Token
            });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: ToolJobState.Running, actual: client.Job().State);
            Assert.IsFalse(condition: client.Owner.IsLead);
            taskStop.Cancel();
            Assert.AreEqual(expected: ToolJobState.Cancelled, actual: client.Job().State,
                message: "stopping the task stops its jobs");
        }

        [Test]
        public async Task AnAnsweredTurn_LeavesItsJobsRunning()
        {
            JobStartingClient client = new(registry: _jobs, fail: false);
            AiOrchestrator orchestrator = Create(client: client);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
                { RoleId = "Teacher", Hint = "build the city" });

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: ToolJobState.Running, actual: client.Job().State);
        }

        private AiOrchestrator Create(ILlmClient client)
        {
            AgentMemoryPolicy memoryPolicy = new();
            memoryPolicy.ConfigureChatHistory(roleId: "Teacher", enabled: true, tokens: 4096, persist: false);
            return new AiOrchestrator(authority: new Authority(), llm: client, commandSink: new Sink(),
                telemetry: new Telemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                    userTemplates: new NoAgentUserPromptTemplateProvider(), luaScriptVersions: null),
                memoryStore: new InMemoryAgentMemoryStore(), memoryPolicy: memoryPolicy, structuredPolicy: null,
                metrics: null, settings: new CoreAISettingsOptions(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "jobs-test"),
                traceSink: new InMemoryAgentTurnTraceSink())
            {
                ToolJobs = _jobs
            };
        }

        /// <summary>A provider whose request starts a 30 s background wait, as a tool call would, then answers or fails.</summary>
        private sealed class JobStartingClient : ILlmClient
        {
            private readonly ToolJobRegistry _registry;
            private readonly bool _fail;

            public JobStartingClient(ToolJobRegistry registry, bool fail)
            {
                _registry = registry;
                _fail = fail;
            }

            public AgentSessionMember Owner { get; private set; }

            public ToolJobSnapshot Job()
            {
                Assert.IsTrue(condition: _registry.TryGet(caller: Owner, id: "j1", job: out ToolJobSnapshot job,
                    refusal: out string refusal), message: refusal);
                return job;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                StartJob(request: request);
                return Task.FromResult(result: _fail
                    ? new LlmCompletionResult { Ok = false, Error = "the provider is down", ErrorCode = LlmErrorCode.ProviderError }
                    : new LlmCompletionResult { Ok = true, Content = "I started the city in the background." });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                StartJob(request: request);
                yield return new LlmStreamChunk { Text = "Building " };
                yield return _fail
                    ? new LlmStreamChunk
                        { IsDone = true, Error = "the provider is down", ErrorCode = LlmErrorCode.ProviderError }
                    : new LlmStreamChunk { IsDone = true, Text = "the city." };
            }

            private void StartJob(LlmCompletionRequest request)
            {
                Owner = request.ToolJobOwner;
                using (ToolJobScope.Enter(registry: request.ToolJobs, owner: request.ToolJobOwner, traceId: "t"))
                {
                    Assert.IsTrue(condition: ToolJobScope.TryStartInBackground(kind: "wait", label: "the city",
                        work: ToolJobWorks.Timer(seconds: 30d, note: "the city"), toolResult: out _,
                        refusal: out string refusal), message: refusal);
                }
            }
        }

        private sealed class Authority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class Sink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class Telemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }
    }
}
