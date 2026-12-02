using System;
using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.Authority;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Npc
{
    /// <summary>
    /// NPCs hearing the in-world chat through the overlay's pre-send hook: a line that addresses a villager (by
    /// name, as a follow-up, by proximity) is answered by that villager and never reaches the player's own agent; a
    /// line that addresses nobody, or a villager out of earshot, goes to the agent as before.
    /// </summary>
    [TestFixture]
    public sealed class NpcChatHearingPreSendEditModeTests
    {
        private sealed class Clock : IChatOverlayClock
        {
            public double NowSeconds { get; set; } = 10d;
        }

        private sealed class SilentView : IChatOverlayView
        {
            public event Action<string> Submitted
            {
                add { }
                remove { }
            }

            public event Action CloseRequested
            {
                add { }
                remove { }
            }

            public void SetInputOpen(bool open, string prefill)
            {
            }

            public void AddLine(ChatFeedLine line)
            {
            }

            public void UpdateLine(ChatFeedLine line)
            {
            }

            public void RemoveLine(ChatFeedLine line)
            {
            }

            public void SetLineVisible(ChatFeedLine line, bool visible)
            {
            }

            public void SetStatus(AgentStatusKind kind, string text)
            {
            }
        }

        private sealed class AgentSender : IChatOverlayTurnSender, IChatOverlayTurn
        {
            public readonly List<string> Sent = new();

            public IChatOverlayTurnObserver Observer;

            public bool IsAvailable { get; set; } = true;

            public IChatOverlayTurn Send(ChatOverlayTurnRequest request, IChatOverlayTurnObserver observer)
            {
                Sent.Add(item: request.Text);
                Observer = observer;
                return this;
            }

            public void StopAgent(string roleId)
            {
            }

            public void Cancel()
            {
            }

            public void Finish()
            {
                IChatOverlayTurnObserver observer = Observer;
                Observer = null;
                observer?.OnCompleted();
            }
        }

        private sealed class World : IDisposable
        {
            public World(NpcPosition? listener = null, int maxInputLength = 8192)
            {
                Sender = new AgentSender();
                Controller = new ChatOverlayController(options: new ChatOverlayOptions { MaxInputLength = maxInputLength },
                    view: new SilentView(),
                    sender: Sender,
                    commands: new ChatCommandRegistry(),
                    agents: new ChatAgentSelector(initialRoleId: BuiltInAgentRoleIds.SmartChat), clock: new Clock());
                Orchestrator = new ScriptedNpcOrchestrator { Script = r => ScriptedNpcTurn.Reply(text: "Aye, lad.") };
                NpcClock = new ManualNpcClock();
                Director = NpcTestWorld.Director(orchestrator: Orchestrator,
                    sink: new ChatOverlayNpcSpeechSink(messages: Controller), clock: NpcClock);
                ListenerAt = listener;
                Hearing = new NpcChatHearing(director: Director, playerId: "steve-id", playerName: "Steve",
                    playerPosition: () => ListenerAt, identity: new LocalActorIdentityProvider(actorId: "steve-id"));
                Hearing.AttachTo(hooks: Controller);
            }

            public NpcPosition? ListenerAt { get; set; }

            public AgentSender Sender { get; }

            public ChatOverlayController Controller { get; }

            public ScriptedNpcOrchestrator Orchestrator { get; }

            public ManualNpcClock NpcClock { get; }

            public NpcDirector Director { get; }

            public NpcChatHearing Hearing { get; }

            public List<string> Feed()
            {
                List<string> lines = new();
                foreach (ChatFeedLine line in Controller.Feed.Lines) lines.Add(item: line.Speaker + ": " + line.Text);

                return lines;
            }

            public void Dispose()
            {
                Hearing.Dispose();
                Director.Dispose();
                Controller.Dispose();
            }
        }

        [Test]
        public void LineNamingAVillager_IsAnsweredByHim_AndNeverReachesThePlayersAgent()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));

            world.Controller.Submit(text: "Bob, any bread today?");

            Assert.IsTrue(condition: world.Hearing.IsPreSendHook);
            CollectionAssert.IsEmpty(collection: world.Sender.Sent,
                message: "a line an NPC took must not reach the player's agent");
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
            Assert.AreEqual(expected: "Steve: Bob, any bread today?",
                actual: world.Orchestrator.Requests[index: 0].Hint);
            CollectionAssert.AreEqual(expected: new[] { "You: Bob, any bread today?", "Bob: Aye, lad." },
                actual: world.Feed());
        }

        [Test]
        public void OnlyDirectUntruncatedOverlayInputIsVerifiedPlayerInput()
        {
            using World world = new(maxInputLength: 16);
            List<bool> verified = new();
            NpcAgentDefinition npc = NpcTestWorld.Npc(id: "bob", name: "Bob");
            npc.PrepareRequest = (request, line) =>
            {
                Assert.That(actual: line.SpeakerActor?.ActorId, expression: Is.EqualTo(expected: "steve-id"));
                verified.Add(item: line.IsVerifiedPlayerInput);
                return request;
            };
            world.Director.Add(definition: npc);

            world.Controller.Submit(text: "Bob, bread");
            world.NpcClock.Now = 5d;
            Assert.IsTrue(condition: world.Controller.OfferPlayerLine(text: "Bob, bread"));
            world.NpcClock.Now = 10d;
            world.Controller.Submit(text: "Bob, today's bread menu");

            CollectionAssert.AreEqual(expected: new[] { true, false, false }, actual: verified);
        }

        [Test]
        public void LineNamingNobody_GoesToThePlayersAgent_AndNoVillagerAnswers()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));

            world.Controller.Submit(text: "build me a house");

            CollectionAssert.AreEqual(expected: new[] { "build me a house" }, actual: world.Sender.Sent);
            CollectionAssert.IsEmpty(collection: world.Orchestrator.Requests);
            CollectionAssert.AreEqual(expected: new[] { "You: build me a house" }, actual: world.Feed());
        }

        [Test]
        public void FollowUpLine_WithoutTheName_StaysWithTheVillager()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Controller.Submit(text: "Bob, any bread today?");
            world.NpcClock.Now = 5d;

            world.Controller.Submit(text: "and rye?");

            CollectionAssert.IsEmpty(collection: world.Sender.Sent);
            Assert.AreEqual(expected: 2, actual: world.Orchestrator.Requests.Count);
            Assert.AreEqual(expected: "Steve: and rye?", actual: world.Orchestrator.Requests[index: 1].Hint);
        }

        [Test]
        public void FollowUpLine_AfterTheConversationLapsed_GoesToTheAgent()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Controller.Submit(text: "Bob, any bread today?");
            world.NpcClock.Now = 60d;

            world.Controller.Submit(text: "and rye?");

            CollectionAssert.AreEqual(expected: new[] { "and rye?" }, actual: world.Sender.Sent);
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
        }

        [Test]
        public void FollowUpLine_WhileThePlayerStaysInEarshot_StaysWithTheVillager()
        {
            using World world = new(listener: new NpcPosition(x: 0d, y: 0d, z: 0d));
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob",
                position: new NpcPosition(x: 10d, y: 0d, z: 0d)));
            world.Controller.Submit(text: "Bob, any bread today?");
            world.NpcClock.Now = 5d;
            world.ListenerAt = new NpcPosition(x: 4d, y: 0d, z: 0d);

            world.Controller.Submit(text: "and rye?");

            CollectionAssert.IsEmpty(collection: world.Sender.Sent);
            Assert.AreEqual(expected: 2, actual: world.Orchestrator.Requests.Count);
        }

        [Test]
        public void FollowUpLine_AfterThePlayerWalkedOutOfEarshot_GoesToTheAgent_NegativeTwin()
        {
            using World world = new(listener: new NpcPosition(x: 0d, y: 0d, z: 0d));
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob",
                position: new NpcPosition(x: 10d, y: 0d, z: 0d)));
            world.Controller.Submit(text: "Bob, any bread today?");
            world.NpcClock.Now = 5d;
            world.ListenerAt = new NpcPosition(x: 100d, y: 0d, z: 0d);

            world.Controller.Submit(text: "build a tower here");

            CollectionAssert.AreEqual(expected: new[] { "build a tower here" }, actual: world.Sender.Sent,
                message: "walking away ends the conversation inside its time window");
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
        }

        [Test]
        public void AiAddressedLine_GoesToTheAgent_EvenOneSecondAfterTalkingToAVillager()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Controller.Submit(text: "Bob, any bread today?");
            world.NpcClock.Now = 1d;

            world.Controller.Submit(text: "@ai build a tower");

            CollectionAssert.AreEqual(expected: new[] { "@ai build a tower" }, actual: world.Sender.Sent);
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count,
                message: "the villager never hears it");
        }

        [Test]
        public void ALineThatOnlyBeginsWithTheLettersOfTheAlias_StaysAFollowUp_NegativeTwin()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Controller.Submit(text: "Bob, any bread today?");
            world.NpcClock.Now = 5d;

            world.Controller.Submit(text: "aim for the rye loaf");

            CollectionAssert.IsEmpty(collection: world.Sender.Sent);
            Assert.AreEqual(expected: 2, actual: world.Orchestrator.Requests.Count);
        }

        [Test]
        public void TheAisChatName_AddressesIt_WithTheAliasesCleared()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Hearing.AiAddressAliases = Array.Empty<string>();
            world.Hearing.AiDisplayName = () => "Builder";
            world.Controller.Submit(text: "Bob, any bread today?");
            world.NpcClock.Now = 1d;

            world.Controller.Submit(text: "Builder: make a wall");

            CollectionAssert.AreEqual(expected: new[] { "Builder: make a wall" }, actual: world.Sender.Sent);
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
        }

        [Test]
        public void AVillagerNamedAi_IsAnswered_WhenTheHostClearsTheAliases()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "ai-npc", name: "Ai"));
            world.Hearing.AiAddressAliases = Array.Empty<string>();
            world.Hearing.AiDisplayName = () => "AI";

            world.Controller.Submit(text: "Ai, how are you?");

            CollectionAssert.IsEmpty(collection: world.Sender.Sent,
                message: "the AI's chat name yields to a villager of that name");
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
        }

        [Test]
        public void AVillagerNamedAi_IsNotOffered_TheLine_WhileTheDefaultAliasStands_NegativeTwin()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "ai-npc", name: "Ai"));

            world.Controller.Submit(text: "Ai, how are you?");

            CollectionAssert.AreEqual(expected: new[] { "Ai, how are you?" }, actual: world.Sender.Sent);
            CollectionAssert.IsEmpty(collection: world.Orchestrator.Requests);
        }

        [TestCase(arg1: "ai build a tower", arg2: true)]
        [TestCase(arg1: "@ai build a tower", arg2: true)]
        [TestCase(arg1: "  @AI: build", arg2: true)]
        [TestCase(arg1: "Ai, hello", arg2: true)]
        [TestCase(arg1: "ai", arg2: true)]
        [TestCase(arg1: "@ai", arg2: true)]
        [TestCase(arg1: "ai-build", arg2: true)]
        [TestCase(arg1: "aim higher", arg2: false)]
        [TestCase(arg1: "air", arg2: false)]
        [TestCase(arg1: "say ai", arg2: false)]
        [TestCase(arg1: "@", arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        public void AiAddress_DefaultAlias_MatchesOnlyAWholeLeadingWord(string text, bool expected)
        {
            Assert.AreEqual(expected: expected,
                actual: NpcAiAddress.IsAddressedToAi(text: text, aliases: NpcAiAddress.DefaultAliases,
                    aiDisplayName: null), message: text);
        }

        [Test]
        public void AiAddress_AMultiWordChatName_AndEmptyNames_TheTwin()
        {
            Assert.IsTrue(condition: NpcAiAddress.StartsWithAddress(text: "build bot, make a wall", name: "Build Bot"));
            Assert.IsFalse(condition: NpcAiAddress.StartsWithAddress(text: "build botany", name: "Build Bot"));
            Assert.IsFalse(condition: NpcAiAddress.StartsWithAddress(text: "anything", name: " "));
            Assert.IsFalse(condition: NpcAiAddress.IsAddressedToAi(text: "ai, go", aliases: Array.Empty<string>(),
                aiDisplayName: ""));
        }

        [Test]
        public void UnaddressedLine_TakenByANearbyVillagerByProximity_SkipsTheAgent()
        {
            using World world = new(listener: new NpcPosition(x: 0d, y: 0d, z: 0d));
            NpcAgentDefinition bob =
                NpcTestWorld.Npc(id: "bob", name: "Bob", position: new NpcPosition(x: 3d, y: 0d, z: 0d));
            bob.Addressing.AnswerUnaddressedWithin = 5d;
            world.Director.Add(definition: bob);

            world.Controller.Submit(text: "good morning");

            CollectionAssert.IsEmpty(collection: world.Sender.Sent);
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
        }

        [Test]
        public void UnaddressedLine_OutsideTheProximityRadius_GoesToTheAgent()
        {
            using World world = new(listener: new NpcPosition(x: 0d, y: 0d, z: 0d));
            NpcAgentDefinition bob =
                NpcTestWorld.Npc(id: "bob", name: "Bob", position: new NpcPosition(x: 30d, y: 0d, z: 0d));
            bob.Addressing.AnswerUnaddressedWithin = 5d;
            world.Director.Add(definition: bob);

            world.Controller.Submit(text: "good morning");

            CollectionAssert.AreEqual(expected: new[] { "good morning" }, actual: world.Sender.Sent);
            CollectionAssert.IsEmpty(collection: world.Orchestrator.Requests);
        }

        [Test]
        public void NamedVillagerOutOfEarshot_DoesNotAnswer_AndTheLineGoesToTheAgent()
        {
            using World world = new(listener: new NpcPosition(x: 0d, y: 0d, z: 0d));
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob",
                position: new NpcPosition(x: 100d, y: 0d, z: 0d)));

            world.Controller.Submit(text: "Bob, are you there?");

            CollectionAssert.AreEqual(expected: new[] { "Bob, are you there?" }, actual: world.Sender.Sent);
            CollectionAssert.IsEmpty(collection: world.Orchestrator.Requests);
        }

        [Test]
        public void NamedVillagerWithinEarshot_Answers()
        {
            using World world = new(listener: new NpcPosition(x: 0d, y: 0d, z: 0d));
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob",
                position: new NpcPosition(x: 10d, y: 0d, z: 0d)));

            world.Controller.Submit(text: "Bob, are you there?");

            CollectionAssert.IsEmpty(collection: world.Sender.Sent);
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
        }

        [Test]
        public void ImmediateFallbackLine_IsShownAfterThePlayersLine()
        {
            using World world = new();
            world.Orchestrator.Script = _ =>
                ScriptedNpcTurn.Fail(code: LlmErrorCode.ProviderError, providerText: "upstream 500 secret");
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob", position: null,
                "Not now, lad, the oven!"));

            world.Controller.Submit(text: "Bob, bread?");

            CollectionAssert.AreEqual(expected: new[] { "You: Bob, bread?", "Bob: Not now, lad, the oven!" },
                actual: world.Feed());
            CollectionAssert.IsEmpty(collection: world.Sender.Sent);
        }

        [Test]
        public void VillagerLine_GoesThrough_WhileTheAgentIsStillAnswering()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Controller.Submit(text: "build me a house");
            Assert.IsTrue(condition: world.Controller.IsTurnActive);

            world.Controller.Submit(text: "Bob, hello");

            Assert.AreEqual(expected: 1, actual: world.Sender.Sent.Count);
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
            world.Sender.Finish();
        }

        [Test]
        public void AttachingToTheHook_StopsFeedListening_SoALineIsHeardOnce()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Hearing.AttachTo(feed: world.Controller.Feed);
            world.Hearing.AttachTo(hooks: world.Controller);

            world.Controller.Submit(text: "Bob, hello");

            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
            CollectionAssert.IsEmpty(collection: world.Sender.Sent);
        }

        [Test]
        public void FeedListening_StillSendsTheLineToTheAgentToo()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Hearing.AttachTo(feed: world.Controller.Feed);

            world.Controller.Submit(text: "Bob, hello");

            Assert.IsFalse(condition: world.Hearing.IsPreSendHook);
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count);
            CollectionAssert.AreEqual(expected: new[] { "Bob, hello" }, actual: world.Sender.Sent);
        }

        private sealed class FixedListener : INpcListenerPosition
        {
            public NpcPosition? At;

            public NpcPosition? Current => At;
        }

        [Test]
        public void Relay_AnswersWithTheLatestLiveSource_AndForgetsDisposedOnes()
        {
            NpcListenerPositionRelay relay = new();
            FixedListener first = new() { At = new NpcPosition(x: 1d, y: 0d, z: 0d) };
            FixedListener second = new() { At = new NpcPosition(x: 2d, y: 0d, z: 0d) };

            Assert.IsFalse(condition: relay.Current.HasValue);
            IDisposable a = relay.Attach(source: first);
            IDisposable b = relay.Attach(source: second);
            Assert.AreEqual(expected: 2d, actual: relay.Current.Value.X);
            b.Dispose();
            b.Dispose();
            Assert.AreEqual(expected: 1d, actual: relay.Current.Value.X);
            a.Dispose();

            Assert.IsFalse(condition: relay.HasSource);
            Assert.IsFalse(condition: relay.Current.HasValue);
            Assert.Throws<ArgumentException>(() => relay.Attach(source: relay));
        }

        [Test]
        public void Relay_FedLater_HoldsChatToTheHearingRadius_AndWithoutASourceNamesStillWork()
        {
            NpcListenerPositionRelay relay = new();
            using World world = new();
            world.Hearing.Dispose();
            NpcChatHearing hearing = new(director: world.Director, playerId: "steve-id", playerName: "Steve",
                () => relay.Current);
            hearing.AttachTo(hooks: world.Controller);
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob",
                position: new NpcPosition(x: 100d, y: 0d, z: 0d)));

            world.Controller.Submit(text: "Bob, are you there?");
            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count,
                message: "no listener position: names work at any distance");

            using IDisposable attached =
                relay.Attach(source: new FixedListener { At = new NpcPosition(x: 0d, y: 0d, z: 0d) });
            world.NpcClock.Now = 100d;
            world.Controller.Submit(text: "Bob, are you there?");

            Assert.AreEqual(expected: 1, actual: world.Orchestrator.Requests.Count,
                message: "with the listener 100 units away Bob cannot hear");
            CollectionAssert.AreEqual(expected: new[] { "Bob, are you there?" }, actual: world.Sender.Sent);
            hearing.Dispose();
        }

        [Test]
        public void ABrokenListenerSource_ReadsAsUnknown()
        {
            NpcListenerPositionRelay relay = new();
            relay.Attach(source: new ThrowingListener());

            Assert.IsFalse(condition: relay.Current.HasValue);
        }

        private sealed class ThrowingListener : INpcListenerPosition
        {
            public NpcPosition? Current => throw new InvalidOperationException(message: "world gone");
        }

        [Test]
        public void DisposedHearing_LeavesEveryLineToTheAgent()
        {
            using World world = new();
            world.Director.Add(definition: NpcTestWorld.Npc(id: "bob", name: "Bob"));
            world.Hearing.Dispose();

            world.Controller.Submit(text: "Bob, hello");

            CollectionAssert.AreEqual(expected: new[] { "Bob, hello" }, actual: world.Sender.Sent);
            CollectionAssert.IsEmpty(collection: world.Orchestrator.Requests);
        }
    }
}
