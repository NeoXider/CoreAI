using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Npc
{
    /// <summary>
    /// The NPC director over the real <see cref="AiOrchestrator"/> and <see cref="QueuedAiOrchestrator"/> with a
    /// scripted provider: one agent role keeps a separate history per NPC, and NPC chatter never holds the
    /// player's build turn beyond its queue slot.
    /// </summary>
    [TestFixture]
    public sealed class NpcDirectorOrchestratorIntegrationEditModeTests
    {
        private SynchronizationContext _previousContext;

        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [Test]
        public async Task OneNpcRole_KeepsASeparateHistoryPerNpc()
        {
            ProviderScript provider = new();
            provider.Reply = haystack => haystack.Contains(value: "APPLE") && haystack.Contains(value: "remember")
                ? "I will remember APPLE."
                : "Hello, traveller.";
            using QueuedAiOrchestrator queue = CreateQueue(provider: provider, maxConcurrent: 2);
            using NpcDirector director = new(orchestrator: queue, sink: null, options: new NpcDirectorOptions(),
                clock: new ManualNpcClock());
            List<NpcSaid> said = new();
            director.NpcSaid += s => said.Add(item: s);
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            director.Add(definition: NpcTestWorld.Npc(id: "alice", name: "Alice"));

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve",
                text: "Bob, remember the word APPLE", speakerPosition: null));
            await PumpUntil(director: director, () => said.Count == 1, what: "Bob's first answer");
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Alice, hello",
                speakerPosition: null));
            await PumpUntil(director: director, () => said.Count == 2, what: "Alice's answer");
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve",
                text: "Bob, what was the word?", speakerPosition: null));
            await PumpUntil(director: director, () => said.Count == 3, what: "Bob's second answer");

            Assert.AreEqual(expected: 3, actual: provider.Requests.Count);
            StringAssert.DoesNotContain(expected: "APPLE", actual: provider.HistoryOf(index: 1),
                message: "Alice never sees Bob's conversation.");
            StringAssert.Contains(expected: "APPLE", actual: provider.HistoryOf(index: 2),
                message: "Bob remembers his own conversation.");
            StringAssert.DoesNotContain(expected: "Alice, hello", actual: provider.HistoryOf(index: 2),
                message: "Bob never sees Alice's.");
        }

        [Test]
        public async Task NpcChatter_NeverHoldsTheBuildTurnBeyondItsQueueSlot()
        {
            ProviderScript provider = new() { HoldNpcTurns = true };
            using QueuedAiOrchestrator queue = CreateQueue(provider: provider, maxConcurrent: 2);
            using NpcDirector director = new(orchestrator: queue, sink: null,
                options: new NpcDirectorOptions { MaxConcurrentTurns = 1 },
                clock: new ManualNpcClock());
            AddThreeNpcs(director: director);

            AddressAll(director: director);
            await PumpUntil(director: director, () => provider.NpcCallsStarted == 1, what: "the first NPC call");
            Task<LlmCompletionResult> build = queue.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "build a house",
                Priority = 0
            });
            Task finished = await Task.WhenAny(build, Task.Delay(millisecondsDelay: 5000));

            Assert.AreSame(expected: build, actual: finished,
                message: "The build turn ran while NPC calls were still held.");
            Assert.IsTrue(condition: (await build).Ok);
            Assert.AreEqual(expected: 1, actual: provider.NpcCallsStarted,
                message: "Only one NPC call ever occupied a queue slot.");
            provider.ReleaseNpcTurns();
        }

        [Test]
        public async Task WithoutTheNpcTurnLimit_NpcChatterFillsTheQueue_AndTheBuildTurnWaits()
        {
            ProviderScript provider = new() { HoldNpcTurns = true };
            using QueuedAiOrchestrator queue = CreateQueue(provider: provider, maxConcurrent: 2);
            using NpcDirector director = new(orchestrator: queue, sink: null,
                options: new NpcDirectorOptions { MaxConcurrentTurns = 0 },
                clock: new ManualNpcClock());
            AddThreeNpcs(director: director);

            AddressAll(director: director);
            await PumpUntil(director: director, () => provider.NpcCallsStarted == 2, what: "two NPC calls");
            Task<LlmCompletionResult> build = queue.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "build a house",
                Priority = 0
            });
            Task early = await Task.WhenAny(build, Task.Delay(millisecondsDelay: 300));

            Assert.AreNotSame(expected: build, actual: early,
                message: "Both slots are held by NPC chatter, so the build turn waits.");
            provider.ReleaseNpcTurns();
            Task finished = await Task.WhenAny(build, Task.Delay(millisecondsDelay: 5000));
            Assert.AreSame(expected: build, actual: finished);
            await PumpUntil(director: director, () => provider.NpcCallsStarted == 3, what: "the third NPC call");
        }

        /// <summary>
        /// WHY this twin exists: the queue picks the next ACTOR round-robin and orders by priority only inside one
        /// actor, so the NPC priority keeps chatter behind the build turn when both run as the same player (the
        /// single-player case) and the turn limit above is what protects the build turn across actors.
        /// </summary>
        [Test]
        public async Task WithinThePlayersOwnActor_TheBuildTurnRanksAheadOfAWaitingNpcTurn()
        {
            ProviderScript provider = new() { HoldNpcTurns = true };
            using QueuedAiOrchestrator queue = CreateQueue(provider: provider, maxConcurrent: 2);
            using NpcDirector director = new(orchestrator: queue, sink: null,
                options: new NpcDirectorOptions { MaxConcurrentTurns = 0 },
                clock: new ManualNpcClock());
            AddThreeNpcs(director: director);
            ActorContext player =
                new LocalActorIdentityProvider(actorId: "player-1").GetActorContext(roleId: BuiltInAgentRoleIds.AiNpc);
            foreach (string name in new[] { "Bob", "Alice", "Carl" })
            {
                NpcHeardLine line = NpcHeardLine.Chat(speakerId: "player-1", speakerName: "Steve", text: name + ", hi",
                    speakerPosition: null);
                line.SpeakerActor = player;
                director.Hear(line: line);
            }

            await PumpUntil(director: director, () => provider.NpcCallsStarted == 2, what: "two NPC calls");
            Task<LlmCompletionResult> build = queue.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "build a house",
                Priority = 0
            });
            provider.ReleaseOneNpcTurn();
            Task finished = await Task.WhenAny(build, Task.Delay(millisecondsDelay: 5000));

            Assert.AreSame(expected: build, actual: finished);
            provider.ReleaseNpcTurns();
            await PumpUntil(director: director, () => provider.NpcCallsStarted == 3, what: "the third NPC call");
            CollectionAssert.AreEqual(
                expected: new[]
                {
                    BuiltInAgentRoleIds.AiNpc, BuiltInAgentRoleIds.AiNpc, ExampleAgentRoleIds.Creator,
                    BuiltInAgentRoleIds.AiNpc
                },
                actual: provider.CallOrder(),
                message: "The freed slot went to the build turn, not to the waiting NPC turn of the same player.");
        }

        private static void AddThreeNpcs(NpcDirector director)
        {
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            director.Add(definition: NpcTestWorld.Npc(id: "alice", name: "Alice"));
            director.Add(definition: NpcTestWorld.Npc(id: "carl", name: "Carl"));
        }

        private static void AddressAll(NpcDirector director)
        {
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob, hi",
                speakerPosition: null));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p2", speakerName: "Anna", text: "Alice, hi",
                speakerPosition: null));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p3", speakerName: "Ivan", text: "Carl, hi",
                speakerPosition: null));
        }

        private static async Task PumpUntil(NpcDirector director, Func<bool> done, string what)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (!done())
            {
                director.Tick();
                if (watch.ElapsedMilliseconds > 5000) Assert.Fail(message: "Timed out waiting for " + what + ".");

                await Task.Delay(millisecondsDelay: 5);
            }
        }

        private static QueuedAiOrchestrator CreateQueue(ILlmClient provider, int maxConcurrent)
        {
            AgentMemoryPolicy policy = new();
            IAgentMemoryStore memory = new ScopedAgentMemoryStoreDecorator(inner: new InMemoryAgentMemoryStore(),
                scopeProvider: new DefaultAgentMemoryScopeProvider());
            AiPromptComposer composer = new(systemPrompts: new StubSystemPrompts(),
                userTemplates: new StubUserTemplates(), luaScriptVersions: null);
            AiOrchestrator inner = new(
                authority: new SoloAuthorityHost(),
                llm: provider,
                commandSink: new NoOpCommandSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: composer,
                memoryStore: memory,
                memoryPolicy: policy,
                structuredPolicy: null,
                metrics: null,
                settings: new CoreAISettingsOptions(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "player-1"));
            return new QueuedAiOrchestrator(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = maxConcurrent });
        }

        /// <summary>A provider that answers by a script over everything it was sent, and can hold NPC turns.</summary>
        private sealed class ProviderScript : ILlmClient
        {
            private readonly object _gate = new();
            private readonly List<TaskCompletionSource<bool>> _held = new();
            private int _npcCallsStarted;

            public readonly List<LlmCompletionRequest> Requests = new();

            public Func<string, string> Reply = _ => "Hello.";

            public bool HoldNpcTurns;

            public int NpcCallsStarted => Volatile.Read(location: ref _npcCallsStarted);

            public string[] CallOrder()
            {
                lock (_gate)
                {
                    string[] order = new string[Requests.Count];
                    for (int index = 0; index < Requests.Count; index++)
                        order[index] = Requests[index: index].AgentRoleId;

                    return order;
                }
            }

            public string HistoryOf(int index)
            {
                lock (_gate)
                {
                    StringBuilder sb = new();
                    foreach (Microsoft.Extensions.AI.ChatMessage message in Requests[index: index].ChatHistory ??
                                                                            new List<
                                                                                Microsoft.Extensions.AI.ChatMessage>())
                        sb.Append(value: message.Role).Append(value: ": ").Append(value: message.Text)
                            .Append(value: '\n');

                    return sb.ToString();
                }
            }

            public void ReleaseOneNpcTurn()
            {
                lock (_gate)
                {
                    if (_held.Count > 0)
                    {
                        _held[index: 0].TrySetResult(result: true);
                        _held.RemoveAt(index: 0);
                    }
                }
            }

            public void ReleaseNpcTurns()
            {
                lock (_gate)
                {
                    foreach (TaskCompletionSource<bool> held in _held) held.TrySetResult(result: true);

                    _held.Clear();
                    HoldNpcTurns = false;
                }
            }

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                string reply = await Answer(request: request, token: cancellationToken);
                return new LlmCompletionResult { Ok = true, Content = reply, Model = "scripted" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                string reply = await Answer(request: request, token: cancellationToken);
                yield return new LlmStreamChunk { Text = reply, Model = "scripted" };
                yield return new LlmStreamChunk { IsDone = true, Model = "scripted" };
            }

            private async Task<string> Answer(LlmCompletionRequest request, CancellationToken token)
            {
                TaskCompletionSource<bool> hold = null;
                string haystack;
                lock (_gate)
                {
                    Requests.Add(item: request);
                    StringBuilder sb = new();
                    sb.Append(value: request.SystemPrompt).Append(value: '\n').Append(value: request.UserPayload)
                        .Append(value: '\n');
                    foreach (Microsoft.Extensions.AI.ChatMessage message in request.ChatHistory ??
                                                                            new List<
                                                                                Microsoft.Extensions.AI.ChatMessage>())
                        sb.Append(value: message.Text).Append(value: '\n');

                    haystack = sb.ToString();
                    if (request.AgentRoleId == BuiltInAgentRoleIds.AiNpc)
                    {
                        Interlocked.Increment(location: ref _npcCallsStarted);
                        if (HoldNpcTurns)
                        {
                            hold = new TaskCompletionSource<bool>(
                                creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                            _held.Add(item: hold);
                        }
                    }
                }

                if (hold != null)
                    using (token.Register(() => hold.TrySetCanceled()))
                    {
                        await hold.Task;
                    }

                return Reply(arg: haystack);
            }
        }

        private sealed class StubSystemPrompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
            {
                systemPrompt = "You are " + roleId + ".";
                return true;
            }
        }

        private sealed class StubUserTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = "{hint}";
                return true;
            }
        }

        private sealed class NoOpCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
}
