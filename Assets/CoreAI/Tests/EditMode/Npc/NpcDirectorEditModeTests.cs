using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.Authority;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Npc
{
    /// <summary>
    /// The NPC director over a scripted orchestration service: exactly one reply per addressed line, budgets and
    /// cooldowns, a newer line superseding the older turn, per-NPC memory scopes, and the in-character fallback
    /// line that replaces every failure.
    /// </summary>
    [TestFixture]
    public sealed class NpcDirectorEditModeTests
    {
        private static readonly NpcPosition Origin = new(x: 0d, y: 0d, z: 0d);

        private SynchronizationContext _previousContext;
        private ScriptedNpcOrchestrator _orchestrator;
        private RecordingNpcSink _sink;
        private ManualNpcClock _clock;
        private List<NpcSaid> _said;
        private List<NpcTurnEnded> _ended;
        private List<NpcLineIgnored> _ignored;

        /// <summary>WHY: the director and the fake resume on the captured context; the fixture runs them inline.</summary>
        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _orchestrator = new ScriptedNpcOrchestrator();
            _sink = new RecordingNpcSink();
            _clock = new ManualNpcClock { Now = 100d };
            _said = new List<NpcSaid>();
            _ended = new List<NpcTurnEnded>();
            _ignored = new List<NpcLineIgnored>();
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [Test]
        public void AddressingOneNpcByName_GetsExactlyOneReply_FromThatNpc()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            director.Add(definition: NpcTestWorld.Npc(id: "alice", name: "Alice", position: Origin));
            _orchestrator.Script = request =>
                ScriptedNpcTurn.Reply(text: request.TraceId.Contains(value: "bob") ? "Fresh bread!" : "Hi.");

            NpcHearResult result = director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve",
                text: "Bob, do you sell bread?", speakerPosition: Origin));

            Assert.IsTrue(condition: result.IsTaken);
            Assert.AreEqual(expected: 1, actual: _orchestrator.Requests.Count, message: "One line, one model call.");
            Assert.AreEqual(expected: 1, actual: _said.Count);
            Assert.AreEqual(expected: "bob", actual: _said[index: 0].NpcId);
            Assert.AreEqual(expected: "Fresh bread!", actual: _said[index: 0].Text);
            Assert.IsFalse(condition: _said[index: 0].IsFallback);
            CollectionAssert.AreEqual(expected: new[] { "bob:Fresh bread!" }, actual: _sink.Completed);
        }

        [Test]
        public void ALineAddressedToNobody_GetsNoReply()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));

            NpcHearResult result = director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve",
                text: "What a day.", speakerPosition: Origin));

            Assert.IsFalse(condition: result.IsTaken);
            Assert.AreEqual(expected: 0, actual: _orchestrator.Requests.Count);
            Assert.AreEqual(expected: 0, actual: _said.Count);
            Assert.AreEqual(expected: 1, actual: _ignored.Count);
            Assert.AreEqual(expected: NpcIgnoreReason.NotAddressed, actual: _ignored[index: 0].Reason);
        }

        [Test]
        public void ALineToAnNpcOutOfRange_GetsNoReply()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob",
                position: new NpcPosition(x: 500d, y: 0d, z: 0d)));

            NpcHearResult result = director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve",
                text: "Bob!", speakerPosition: Origin));

            Assert.IsFalse(condition: result.IsTaken);
            Assert.AreEqual(expected: 0, actual: _orchestrator.Requests.Count);
            Assert.AreEqual(expected: NpcIgnoreReason.OutOfRange, actual: _ignored[index: 0].Reason);
            Assert.AreEqual(expected: "bob", actual: _ignored[index: 0].NpcId);
        }

        [Test]
        public void AProviderError_IsAnsweredWithAnInCharacterFallback_NeverTheErrorText()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin,
                "Ugh, my back. Ask me later."));
            const string providerText = "HTTP 500: upstream model gpt-x crashed, request id 7f3a";
            _orchestrator.Script = _ =>
                ScriptedNpcTurn.Fail(code: LlmErrorCode.ProviderError, providerText: providerText);

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));

            Assert.AreEqual(expected: 1, actual: _said.Count);
            Assert.IsTrue(condition: _said[index: 0].IsFallback);
            Assert.AreEqual(expected: "Ugh, my back. Ask me later.", actual: _said[index: 0].Text);
            Assert.AreEqual(expected: NpcTurnOutcome.FallbackLine, actual: _ended[index: 0].Outcome);
            Assert.AreEqual(expected: LlmErrorCode.ProviderError, actual: _ended[index: 0].ErrorCode);
            foreach (string call in _sink.Calls)
            {
                StringAssert.DoesNotContain(expected: "HTTP 500", actual: call);
                StringAssert.DoesNotContain(expected: "7f3a", actual: call);
            }
        }

        [Test]
        public void ASuccessfulTurn_IsNotAFallback()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin, "fallback"));

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));

            Assert.IsFalse(condition: _said[index: 0].IsFallback);
            Assert.AreEqual(expected: NpcTurnOutcome.Replied, actual: _ended[index: 0].Outcome);
        }

        [Test]
        public void AThrowingPipeline_AndAnEmptyAnswer_BothBecomeFallbackLines()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin, "Hmm."));
            int call = 0;
            _orchestrator.Script = _ => call++ == 0
                ? new ScriptedNpcTurn { Throw = new InvalidOperationException(message: "socket closed by 10.0.0.7") }
                : ScriptedNpcTurn.Reply(text: "   ");

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob??",
                speakerPosition: Origin));

            Assert.AreEqual(expected: 2, actual: _said.Count);
            Assert.IsTrue(condition: _said[index: 0].IsFallback && _said[index: 1].IsFallback);
            Assert.AreEqual(expected: LlmErrorCode.ProviderError, actual: _ended[index: 0].ErrorCode);
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: _ended[index: 1].ErrorCode);
        }

        [Test]
        public void ANewerLine_CancelsTheTurnInFlight_AndOnlyTheNewerOneIsAnswered()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            ScriptedNpcTurn first = ScriptedNpcTurn.Held();
            _orchestrator.Script = request =>
                request.Hint.Contains(value: "first") ? first : ScriptedNpcTurn.Reply(text: "Second answer.");

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob, first question",
                speakerPosition: Origin));
            Assert.IsTrue(condition: director.TryGet(npcId: "bob", agent: out NpcAgent bob) && bob.IsSpeaking);
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob, second question",
                speakerPosition: Origin));
            first.Gate.SetResult(result: true);
            director.Tick();

            Assert.IsTrue(condition: _orchestrator.Tokens[index: 0].IsCancellationRequested,
                message: "The superseded turn's token is cancelled.");
            Assert.AreEqual(expected: NpcTurnOutcome.Superseded, actual: _ended[index: 0].Outcome);
            Assert.AreEqual(expected: 1, actual: _said.Count,
                message: "The superseded turn speaks nothing, even when its answer arrives late.");
            Assert.AreEqual(expected: "Second answer.", actual: _said[index: 0].Text);
            CollectionAssert.Contains(collection: _sink.Calls, actual: "cancel:bob:1");
        }

        [Test]
        public void ALineInsideTheCooldown_Waits_AndTheLatestLineWins()
        {
            using NpcDirector director = Create();
            NpcAgentDefinition definition = NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin);
            definition.Budget.CooldownSeconds = 5d;
            director.Add(definition: definition);

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob, one",
                speakerPosition: Origin));
            _clock.Now += 1d;
            NpcHearResult second = director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve",
                text: "Bob, two", speakerPosition: Origin));
            NpcHearResult third = director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve",
                text: "Bob, three", speakerPosition: Origin));
            director.Tick();

            Assert.IsFalse(condition: second.Started);
            Assert.IsFalse(condition: third.Started);
            Assert.AreEqual(expected: 1, actual: _orchestrator.Requests.Count,
                message: "Nothing more starts inside the cooldown.");
            Assert.AreEqual(expected: NpcTurnOutcome.Superseded, actual: _ended[index: 1].Outcome,
                message: "The waiting line was replaced by a newer one.");

            _clock.Now += 5d;
            director.Tick();

            Assert.AreEqual(expected: 2, actual: _orchestrator.Requests.Count);
            StringAssert.Contains(expected: "three", actual: _orchestrator.Requests[index: 1].Hint);
        }

        [Test]
        public void TheWorldBudget_SpeaksAFallbackWithoutCallingTheModel_UntilTheWindowPasses()
        {
            using NpcDirector director = Create(options: new NpcDirectorOptions { MaxCallsPerMinute = 1 });
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin, "Busy, busy."));

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob??",
                speakerPosition: Origin));
            _clock.Now += 61d;
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob???",
                speakerPosition: Origin));

            Assert.AreEqual(expected: 2, actual: _orchestrator.Requests.Count);
            Assert.AreEqual(expected: 3, actual: _said.Count);
            Assert.IsTrue(condition: _said[index: 1].IsFallback);
            Assert.AreEqual(expected: "Busy, busy.", actual: _said[index: 1].Text);
            Assert.AreEqual(expected: LlmErrorCode.QuotaExceeded, actual: _ended[index: 1].ErrorCode);
            Assert.IsFalse(condition: _said[index: 2].IsFallback);
        }

        [Test]
        public void TheConcurrentTurnLimit_MakesASecondNpcWait_UntilTheFirstEnds()
        {
            using NpcDirector director = Create(options: new NpcDirectorOptions { MaxConcurrentTurns = 1 });
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            director.Add(definition: NpcTestWorld.Npc(id: "alice", name: "Alice", position: Origin));
            ScriptedNpcTurn held = ScriptedNpcTurn.Held();
            _orchestrator.Script = request =>
                request.TraceId.Contains(value: "bob") ? held : ScriptedNpcTurn.Reply(text: "Alice here.");

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));
            NpcHearResult alice = director.Hear(line: NpcHeardLine.Chat(speakerId: "p2", speakerName: "Anna",
                text: "Alice?", speakerPosition: Origin));

            Assert.IsFalse(condition: alice.Started);
            Assert.AreEqual(expected: 1, actual: director.RunningTurnCount);
            Assert.AreEqual(expected: 1, actual: _orchestrator.Requests.Count);

            held.Gate.SetResult(result: true);
            director.Tick();

            Assert.AreEqual(expected: 2, actual: _orchestrator.Requests.Count,
                message: "Alice starts once Bob's slot is free.");
            CollectionAssert.AreEqual(expected: new[] { "bob", "alice" },
                actual: new[] { _said[index: 0].NpcId, _said[index: 1].NpcId });
        }

        [Test]
        public void ATurnThatRunsTooLong_IsStoppedOnTick_AndAFallbackIsSpoken()
        {
            using NpcDirector director = Create(options: new NpcDirectorOptions { TurnTimeoutSeconds = 10d });
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin, "Where was I?"));
            ScriptedNpcTurn held = ScriptedNpcTurn.Held();
            _orchestrator.Script = _ => held;

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));
            _clock.Now += 11d;
            director.Tick();

            Assert.IsTrue(condition: _orchestrator.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: "Where was I?", actual: _said[index: 0].Text);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: _ended[index: 0].ErrorCode);
            Assert.AreEqual(expected: 0, actual: director.RunningTurnCount);
        }

        [Test]
        public void AStreamingTurnThatKeepsProducing_IsNotStoppedByTheTotalDeadline()
        {
            using NpcDirector director = Create(options: new NpcDirectorOptions { TurnTimeoutSeconds = 10d });
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin, "Fallback line."));
            ScriptedNpcTurn turn = new() { Chunks = new[] { "Fresh ", "bread ", "today." } };
            turn.BeforeChunk = index =>
            {
                _clock.Now += 6d;
                if (index < 2) director.Tick();
                return Task.CompletedTask;
            };
            _orchestrator.Script = _ => turn;

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));
            director.Tick();

            Assert.IsFalse(condition: _orchestrator.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: "Fresh bread today.", actual: _said[index: 0].Text);
            Assert.IsFalse(condition: _said[index: 0].IsFallback);
            Assert.AreEqual(expected: LlmErrorCode.None, actual: _ended[index: 0].ErrorCode);
        }

        [Test]
        public void TheRequest_CarriesPersonaBudgetScopeAndALowerPriority()
        {
            using NpcDirector director = Create();
            NpcAgentDefinition definition = NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin);
            definition.Budget.MaxOutputTokens = 77;
            definition.Budget.QueuePriority = -20;
            definition.SourceTag = "Mod:village";
            director.Add(definition: definition);

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob, hi",
                speakerPosition: Origin));

            AiTaskRequest request = _orchestrator.Requests[index: 0];
            Assert.AreEqual(expected: BuiltInAgentRoleIds.AiNpc, actual: request.RoleId);
            Assert.AreEqual(expected: 77, actual: request.MaxOutputTokens);
            Assert.AreEqual(expected: -20, actual: request.Priority);
            Assert.Less(arg1: request.Priority, arg2: 0,
                message: "NPC turns rank below the player's own agents (priority 0).");
            Assert.AreEqual(expected: "npc:bob", actual: request.CancellationScope);
            Assert.AreEqual(expected: "Mod:village", actual: request.SourceTag);
            StringAssert.Contains(expected: "You are Bob", actual: request.RequestSystemInstructions);
            StringAssert.Contains(expected: "A villager named Bob.", actual: request.RequestSystemInstructions);
            StringAssert.Contains(expected: "Short, warm sentences.", actual: request.RequestSystemInstructions);
            StringAssert.Contains(expected: "Steve", actual: request.RequestSystemInstructions);
            Assert.AreEqual(expected: "Steve: Bob, hi", actual: request.Hint);
        }

        [Test]
        public void EachNpcTurn_RunsInItsOwnMemoryTopic_OverTheHostScope_WithNoGrants()
        {
            HostScopes scopes = new();
            using NpcDirector director = new(orchestrator: _orchestrator, sink: _sink,
                options: new NpcDirectorOptions(), clock: _clock,
                actors: new NpcActorContextFactory(hostIdentity: null, scopeProvider: scopes));
            Subscribe(director: director);
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            NpcAgentDefinition alice = NpcTestWorld.Npc(id: "alice", name: "Alice", position: Origin);
            alice.MemoryKey = "village/alice";
            director.Add(definition: alice);

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Alice?",
                speakerPosition: Origin));

            ActorContext bobActor = _orchestrator.Requests[index: 0].ActorContext.Value;
            ActorContext aliceActor = _orchestrator.Requests[index: 1].ActorContext.Value;
            Assert.AreEqual(expected: "npc:bob", actual: bobActor.MemoryScope.TopicId);
            Assert.AreEqual(expected: "npc:village/alice", actual: aliceActor.MemoryScope.TopicId);
            Assert.AreEqual(expected: "tenant-1", actual: bobActor.MemoryScope.TenantId,
                message: "The host's tenant is kept.");
            Assert.AreEqual(expected: "learner-9", actual: bobActor.MemoryScope.UserId,
                message: "The host's user is kept.");
            Assert.AreEqual(expected: "p1", actual: bobActor.ActorId, message: "Memory follows the speaker.");
            Assert.IsTrue(condition: bobActor.IsTrusted);
            Assert.IsFalse(condition: bobActor.Grants.IsUnrestricted);
            Assert.IsFalse(condition: bobActor.Grants.Contains(grant: "anything"));
        }

        [Test]
        public void ATrustedSpeakerActor_KeepsItsIdentity_ButLosesItsGrants()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            ActorContext speaker = new LocalActorIdentityProvider(actorId: "player-7", sessionId: "session-3",
                    worldId: "world-1",
                    grants: ActorGrantSet.Create(grants: new[] { "world:edit" }),
                    memoryScope: new AgentMemoryScope(tenantId: "t", userId: "u", sessionId: "s", topicId: "quest-1"))
                .GetActorContext(roleId: ExampleAgentRoleIds.Creator);
            NpcHeardLine line = NpcHeardLine.Chat(speakerId: "p7", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin);
            line.SpeakerActor = speaker;

            director.Hear(line: line);

            ActorContext turn = _orchestrator.Requests[index: 0].ActorContext.Value;
            Assert.AreEqual(expected: "player-7", actual: turn.ActorId);
            Assert.AreEqual(expected: "session-3", actual: turn.SessionId);
            Assert.AreEqual(expected: "world-1", actual: turn.WorldId);
            Assert.AreEqual(expected: "npc:bob", actual: turn.MemoryScope.TopicId);
            Assert.AreEqual(expected: "t", actual: turn.MemoryScope.TenantId);
            Assert.IsFalse(condition: turn.Grants.Contains(grant: "world:edit"),
                message: "An NPC turn never carries the speaker's grants.");
        }

        [Test]
        public void TheStreamedAnswer_GrowsTheSpeech_BeforeItCompletes()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            _orchestrator.Script = _ => new ScriptedNpcTurn { Chunks = new[] { "Fresh ", "bread ", "today." } };

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));

            CollectionAssert.AreEqual(expected: new[]
            {
                "start:bob:1", "grew:bob:Fresh", "grew:bob:Fresh bread", "grew:bob:Fresh bread today.",
                "done:bob:Fresh bread today."
            }, actual: _sink.Calls);
            Assert.AreEqual(expected: 1, actual: _orchestrator.StreamingCalls);
        }

        [Test]
        public void WithoutStreaming_TheTypedResultPathIsUsed()
        {
            using NpcDirector director = Create(options: new NpcDirectorOptions { UseStreaming = false });
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin, "fallback"));
            _orchestrator.Script = _ =>
                ScriptedNpcTurn.Fail(code: LlmErrorCode.RateLimited, providerText: "429 from provider");

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));

            Assert.AreEqual(expected: 1, actual: _orchestrator.TypedCalls);
            Assert.AreEqual(expected: 0, actual: _orchestrator.StreamingCalls);
            Assert.AreEqual(expected: "fallback", actual: _said[index: 0].Text);
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: _ended[index: 0].ErrorCode);
        }

        [Test]
        public void TheReply_IsCleanedIntoOneSpokenLine()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            _orchestrator.Script = _ => ScriptedNpcTurn.Reply(text: "Bob: \"*wipes hands* Fresh\n\nbread, friend.\"");

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));

            Assert.AreEqual(expected: "Fresh bread, friend.", actual: _said[index: 0].Text);
        }

        [Test]
        public void SayingAScriptedLine_GoesToTheSinksWithoutAModelCall()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));

            Assert.IsTrue(condition: director.Say(npcId: "bob", text: "Good morning!"));
            Assert.IsFalse(condition: director.Say(npcId: "ghost", text: "Boo"));

            Assert.AreEqual(expected: 0, actual: _orchestrator.Requests.Count);
            Assert.IsTrue(condition: _said[index: 0].IsScripted);
            CollectionAssert.AreEqual(expected: new[] { "done:bob:Good morning!" }, actual: _sink.Calls);
        }

        [Test]
        public void AskingAnNpcDirectly_SkipsTheAddressingRules_ButAnUnknownIdIsRefused()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob",
                position: new NpcPosition(x: 900d, y: 0d, z: 0d)));

            NpcHearResult asked = director.Ask(npcId: "bob",
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "no name in here",
                    speakerPosition: Origin));
            NpcHearResult unknown = director.Ask(npcId: "ghost",
                line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "hello", speakerPosition: Origin));

            Assert.IsTrue(condition: asked.IsTaken);
            Assert.AreEqual(expected: NpcAddressReason.Interaction, actual: asked.Decision.Reason);
            Assert.IsFalse(condition: unknown.IsTaken);
            Assert.AreEqual(expected: NpcIgnoreReason.UnknownNpc, actual: unknown.Decision.IgnoreReason);
        }

        [Test]
        public void RemovingAnNpc_CancelsItsTurn_AndSilencesItsLateAnswer()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            ScriptedNpcTurn held = ScriptedNpcTurn.Held();
            _orchestrator.Script = _ => held;
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));

            Assert.IsTrue(condition: director.Remove(npcId: "bob"));
            held.Gate.SetResult(result: true);
            director.Tick();

            Assert.IsTrue(condition: _orchestrator.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: NpcTurnOutcome.Cancelled, actual: _ended[index: 0].Outcome);
            Assert.AreEqual(expected: 0, actual: _said.Count);
            Assert.IsFalse(condition: director.TryGet(npcId: "bob", agent: out _));
        }

        [Test]
        public void AFollowUpLine_GoesToTheNpcThatJustAnswered()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            director.Add(definition: NpcTestWorld.Npc(id: "alice", name: "Alice", position: Origin));

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob, hello",
                speakerPosition: Origin));
            _clock.Now += 3d;
            NpcHearResult followUp = director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve",
                text: "how much is it?", speakerPosition: Origin));

            Assert.AreEqual(expected: NpcAddressReason.FollowUp, actual: followUp.Decision.Reason);
            Assert.AreEqual(expected: "bob", actual: followUp.Decision.NpcId);
        }

        [Test]
        public void AReplacedArbiterAndSink_AreTheOnesUsed()
        {
            AlwaysAliceArbiter arbiter = new();
            using NpcDirector director = new(orchestrator: _orchestrator, sink: _sink,
                options: new NpcDirectorOptions(), clock: _clock, arbiter: arbiter);
            Subscribe(director: director);
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            director.Add(definition: NpcTestWorld.Npc(id: "alice", name: "Alice", position: Origin));

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob!",
                speakerPosition: Origin));

            Assert.AreEqual(expected: 1, actual: arbiter.Calls);
            Assert.AreEqual(expected: "alice", actual: _said[index: 0].NpcId);
            Assert.AreEqual(expected: 1, actual: _sink.Completed.Count);
        }

        [Test]
        public void AFailingSink_DoesNotSilenceTheOthers()
        {
            CompositeNpcSpeechSink sinks = new(sinks: new INpcSpeechSink[] { new ThrowingSink(), _sink });
            using NpcDirector director = new(orchestrator: _orchestrator, sink: sinks,
                options: new NpcDirectorOptions(), clock: _clock);
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));

            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));

            CollectionAssert.AreEqual(expected: new[] { "bob:Hello there." }, actual: _sink.Completed);
        }

        [Test]
        public void AddingADuplicateId_OrPastCapacity_IsRefused()
        {
            using NpcDirector director = Create(options: new NpcDirectorOptions { MaxAgents = 1 });
            director.Add(definition: NpcTestWorld.Npc(id: "bob"));

            Assert.Throws<InvalidOperationException>(() => director.Add(definition: NpcTestWorld.Npc(id: "bob")));
            Assert.Throws<InvalidOperationException>(() => director.Add(definition: NpcTestWorld.Npc(id: "alice")));
            Assert.Throws<ArgumentException>(() => director.Add(definition: new NpcAgentDefinition()));
        }

        [Test]
        public void AResultArrivingOutsideADirectorCall_IsAppliedOnTheNextTick()
        {
            using NpcDirector director = Create();
            director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: Origin));
            ScriptedNpcTurn held = ScriptedNpcTurn.Held();
            _orchestrator.Script = _ => held;
            director.Hear(line: NpcHeardLine.Chat(speakerId: "p1", speakerName: "Steve", text: "Bob?",
                speakerPosition: Origin));

            held.Gate.SetResult(result: true);

            Assert.AreEqual(expected: 0, actual: _said.Count, message: "Nothing is applied between director calls.");
            director.Tick();
            Assert.AreEqual(expected: 1, actual: _said.Count);
        }

        private NpcDirector Create(NpcDirectorOptions options = null)
        {
            NpcDirector director = NpcTestWorld.Director(orchestrator: _orchestrator, sink: _sink, clock: _clock,
                options: options);
            Subscribe(director: director);
            return director;
        }

        private void Subscribe(INpcDirector director)
        {
            director.NpcSaid += said => _said.Add(item: said);
            director.TurnEnded += ended => _ended.Add(item: ended);
            director.LineIgnored += ignored => _ignored.Add(item: ignored);
        }

        private sealed class HostScopes : IAgentMemoryScopeProvider
        {
            public AgentMemoryScope GetScope(string roleId)
            {
                return new AgentMemoryScope(tenantId: "tenant-1", userId: "learner-9", sessionId: "session-1",
                    topicId: "");
            }
        }

        private sealed class AlwaysAliceArbiter : INpcAddressArbiter
        {
            public int Calls;

            public NpcAddressDecision Decide(NpcHeardLine line, IReadOnlyList<NpcAddressCandidate> candidates,
                double nowSeconds, INpcLineOfSight lineOfSight)
            {
                Calls++;
                return NpcAddressDecision.Addressed(npcId: "alice", reason: NpcAddressReason.Name);
            }
        }

        private sealed class ThrowingSink : INpcSpeechSink
        {
            public void SpeechStarted(NpcSpeech speech)
            {
                throw new InvalidOperationException(message: "broken bubble");
            }

            public void SpeechGrew(NpcSpeech speech, string textSoFar)
            {
                throw new InvalidOperationException(message: "broken bubble");
            }

            public void SpeechCompleted(NpcSpeech speech, string text, bool isFallback)
            {
                throw new InvalidOperationException(message: "broken bubble");
            }

            public void SpeechCancelled(NpcSpeech speech)
            {
                throw new InvalidOperationException(message: "broken bubble");
            }
        }
    }
}
