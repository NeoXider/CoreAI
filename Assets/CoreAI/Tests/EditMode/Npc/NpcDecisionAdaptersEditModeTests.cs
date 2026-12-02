using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.Core.Tests.EditMode.Decisions;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Npc
{
    /// <summary>
    /// The two adapters between the NPC block and decision models: a dialogue actuator that turns a <c>talk</c>
    /// decision into a model turn and a <c>greet</c> decision into a fixed line, and the feed of
    /// <see cref="INpcDirector.NpcAddressed"/> into the NPC's decision policy.
    /// </summary>
    [TestFixture]
    public sealed class NpcDecisionAdaptersEditModeTests
    {
        private sealed class State : INpcStateProvider
        {
            public string DescribeState()
            {
                return "You are Bob, the baker. Steve stands next to you.";
            }
        }

        private sealed class RecordingActuator : INpcActuator
        {
            public readonly List<string> Applied = new();

            public bool Throw;

            public void Apply(NpcDecision decision)
            {
                Applied.Add(item: decision.ActionId);
                if (Throw) throw new InvalidOperationException(message: "broken body");
            }
        }

        private static NpcDecision Decision(string npcId, string actionId)
        {
            return new NpcDecision { NpcId = npcId, ActionId = actionId, Source = DecisionSource.Model };
        }

        private static (NpcDirector Director, ScriptedNpcOrchestrator Orchestrator, RecordingNpcSink Sink) Village(
            params NpcAgentDefinition[] npcs)
        {
            ScriptedNpcOrchestrator orchestrator = new() { Script = _ => ScriptedNpcTurn.Reply(text: "Morning, lad.") };
            RecordingNpcSink sink = new();
            NpcDirector director =
                NpcTestWorld.Director(orchestrator: orchestrator, sink: sink, clock: new ManualNpcClock());
            foreach (NpcAgentDefinition npc in npcs) director.Add(definition: npc);

            return (director, orchestrator, sink);
        }

        [Test]
        public void Talk_StartsAModelTurnAimedAtThePartner()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            NpcDialogueActuator actuator = new(director: director, options: null,
                () => new NpcDialoguePartner(id: "steve-id", name: "Steve",
                    position: new NpcPosition(x: 1d, y: 0d, z: 0d)));

            actuator.Apply(decision: Decision(npcId: "bob", actionId: "talk"));

            Assert.AreEqual(expected: NpcDialogueOutcome.Asked, actual: actuator.LastOutcome);
            Assert.AreEqual(expected: 1, actual: orchestrator.Requests.Count);
            StringAssert.Contains(expected: "Steve is standing next to you",
                actual: orchestrator.Requests[index: 0].Hint);
            Assert.AreEqual(expected: "steve-id", actual: orchestrator.Requests[index: 0].ActorContext.Value.ActorId);
            CollectionAssert.Contains(collection: sink.Completed, actual: "bob:Morning, lad.");
        }

        [Test]
        public void Greet_SaysAFixedLineInRotation_WithoutTheModel()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            NpcDialogueActuator actuator = new(director: director, options: null,
                () => new NpcDialoguePartner(id: "steve-id", name: "Steve"));
            List<NpcSaid> said = new();
            director.NpcSaid += said.Add;

            actuator.Apply(decision: Decision(npcId: "bob", actionId: "greet"));
            actuator.Apply(decision: Decision(npcId: "bob", actionId: "greet"));
            actuator.Apply(decision: Decision(npcId: "bob", actionId: "greet"));

            Assert.AreEqual(expected: NpcDialogueOutcome.Said, actual: actuator.LastOutcome);
            CollectionAssert.IsEmpty(collection: orchestrator.Requests, message: "a greeting never calls the model");
            Assert.AreEqual(expected: 3, actual: said.Count);
            Assert.AreEqual(expected: "Hello, Steve!", actual: said[index: 0].Text);
            Assert.AreEqual(expected: "Good day, Steve.", actual: said[index: 1].Text);
            Assert.AreEqual(expected: "Hello, Steve!", actual: said[index: 2].Text);
            Assert.IsTrue(condition: said[index: 0].IsScripted);
        }

        [Test]
        public void NonDialogueAction_IsLeftToTheOtherActuators()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            NpcDialogueActuator actuator = new(director: director);

            actuator.Apply(decision: Decision(npcId: "bob", actionId: "wander"));

            Assert.AreEqual(expected: NpcDialogueOutcome.NotDialogue, actual: actuator.LastOutcome);
            Assert.IsFalse(condition: actuator.Handles(actionId: "wander"));
            CollectionAssert.IsEmpty(collection: orchestrator.Requests);
            CollectionAssert.IsEmpty(collection: sink.Calls);
        }

        [Test]
        public void DialogueDecision_WhileTheNpcIsAnsweringSomeone_IsSkipped_SoTheReplyIsNotCutShort()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            orchestrator.Script = _ => ScriptedNpcTurn.Held();
            director.Hear(line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve",
                text: "Bob, what is the price of rye?"));
            Assert.IsTrue(condition: director.Agents[index: 0].IsSpeaking);
            NpcDialogueActuator actuator = new(director: director);

            actuator.Apply(decision: Decision(npcId: "bob", actionId: "talk"));
            actuator.Apply(decision: Decision(npcId: "bob", actionId: "greet"));

            Assert.AreEqual(expected: NpcDialogueOutcome.SkippedBusy, actual: actuator.LastOutcome);
            Assert.AreEqual(expected: 1, actual: orchestrator.Requests.Count);
            Assert.IsTrue(condition: director.Agents[index: 0].IsSpeaking,
                message: "the reply to the player is still running");
        }

        [Test]
        public void DialogueDecision_WhenAllowedWhileSpeaking_SupersedesTheReply()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            orchestrator.Script = _ => ScriptedNpcTurn.Held();
            director.Hear(line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve",
                text: "Bob, what is the price of rye?"));
            NpcDialogueActuator actuator = new(director: director,
                options: new NpcDialogueActuatorOptions { SkipWhileSpeaking = false });

            actuator.Apply(decision: Decision(npcId: "bob", actionId: "talk"));

            Assert.AreEqual(expected: NpcDialogueOutcome.Asked, actual: actuator.LastOutcome);
            Assert.AreEqual(expected: 2, actual: orchestrator.Requests.Count);
        }

        [Test]
        public void UnknownNpc_IsRefused()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) = Village();
            using NpcDirector owned = director;
            NpcDialogueActuator actuator = new(director: director);

            actuator.Apply(decision: Decision(npcId: "ghost", actionId: "greet"));

            Assert.AreEqual(expected: NpcDialogueOutcome.Refused, actual: actuator.LastOutcome);
            CollectionAssert.IsEmpty(collection: sink.Calls);
        }

        [Test]
        public void WithoutAPartner_TheNpcGreetsAGenericTraveller()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            NpcDialogueActuator actuator = new(director: director, options: null,
                () => throw new InvalidOperationException(message: "no world"));
            List<NpcSaid> said = new();
            director.NpcSaid += said.Add;

            actuator.Apply(decision: Decision(npcId: "bob", actionId: "greet"));

            Assert.AreEqual(expected: "Hello, the traveller!", actual: said[index: 0].Text);
        }

        [Test]
        public void Composite_AppliesEveryActuatorInOrder_AndSurvivesOneThatThrows()
        {
            RecordingActuator broken = new() { Throw = true };
            RecordingActuator body = new();
            CompositeNpcActuator composite = new(actuators: new INpcActuator[] { broken, null, body });

            Assert.DoesNotThrow(() => composite.Apply(decision: Decision(npcId: "bob", actionId: "wander")));

            CollectionAssert.AreEqual(expected: new[] { "wander" }, actual: broken.Applied);
            CollectionAssert.AreEqual(expected: new[] { "wander" }, actual: body.Applied);
            Assert.AreEqual(expected: 2, actual: composite.Actuators.Count);
        }

        [Test]
        public async Task Feed_ReportsThatTheNpcWasSpokenTo_IntoItsNextAsk()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            RecordingActuator body = new();
            using NpcDecisionPolicy policy = new(options: new NpcDecisionPolicyOptions
            {
                NpcId = "bob", Actions = DecisionActionSet.Of("idle", "greet")
            }, client: client, state: new State(), fallback: null, actuator: body, clock: clock);
            using NpcAddressedDecisionFeed feed = new(director: director);
            feed.Attach(npcId: "bob", policy: policy);
            await policy.Tick();
            clock.Advance(seconds: 2.5d);

            director.Hear(line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve",
                text: "Bob, any bread today?"));
            await policy.Tick();

            Assert.AreEqual(expected: 1, actual: feed.FedCount);
            Assert.AreEqual(expected: 2, actual: client.Calls);
            StringAssert.Contains(expected: "spoken_to: Steve spoke to you by name: \"Bob, any bread today?\"",
                actual: client.Requests[index: 1].State);
        }

        [Test]
        public async Task Feed_IgnoresNpcsWithoutAPolicy_AndStopsWhenDetachedOrDisposed()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"), NpcTestWorld.Npc(id: "alice", name: "Alice"));
            using NpcDirector owned = director;
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            using NpcDecisionPolicy policy = new(options: new NpcDecisionPolicyOptions
            {
                NpcId = "bob", Actions = DecisionActionSet.Of("idle")
            }, client: client, state: new State(), fallback: null, actuator: new RecordingActuator(), clock: clock);
            NpcAddressedDecisionFeed feed = new(director: director);
            IDisposable attachment = feed.Attach(npcId: "bob", policy: policy);

            director.Hear(line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve", text: "Alice, hello"));
            Assert.AreEqual(expected: 0, actual: feed.FedCount, message: "Alice has no brain to feed");
            attachment.Dispose();
            director.Hear(line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve", text: "Bob, hello"));
            Assert.AreEqual(expected: 0, actual: feed.FedCount, message: "a detached policy hears nothing");
            feed.Attach(npcId: "bob", policy: policy);
            feed.Dispose();
            director.Hear(
                line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve", text: "Bob, hello again"));

            Assert.AreEqual(expected: 0, actual: feed.FedCount);
            await policy.Tick();
            StringAssert.DoesNotContain(expected: "spoken_to", actual: client.Requests[index: 0].State);
        }

        [Test]
        public void Feed_ReplacingAPolicy_FeedsOnlyTheNewOne_AndTheOldHandleCannotRemoveIt()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            ManualDecisionClock clock = new();
            NpcDecisionPolicyOptions options = new() { NpcId = "bob", Actions = DecisionActionSet.Of("idle") };
            using NpcDecisionPolicy first = new(options: options, client: new ScriptedDecisionClient(),
                state: new State(), fallback: null,
                actuator: new RecordingActuator(), clock: clock);
            using NpcDecisionPolicy second = new(options: options, client: new ScriptedDecisionClient(),
                state: new State(), fallback: null,
                actuator: new RecordingActuator(), clock: clock);
            using NpcAddressedDecisionFeed feed = new(director: director);
            IDisposable old = feed.Attach(npcId: "bob", policy: first);
            feed.Attach(npcId: "bob", policy: second);

            old.Dispose();
            director.Hear(line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve", text: "Bob, hello"));

            Assert.AreEqual(expected: 1, actual: feed.FedCount);
        }

        [Test]
        public void Feed_MapCanSkipEvents()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            using NpcDecisionPolicy policy = new(options: new NpcDecisionPolicyOptions
                {
                    NpcId = "bob", Actions = DecisionActionSet.Of("idle")
                }, client: new ScriptedDecisionClient(), state: new State(), fallback: null,
                actuator: new RecordingActuator(), clock: new ManualDecisionClock());
            using NpcAddressedDecisionFeed feed = new(director: director, _ => null);
            feed.Attach(npcId: "bob", policy: policy);

            director.Hear(line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve", text: "Bob, hello"));

            Assert.AreEqual(expected: 0, actual: feed.FedCount);
        }

        [Test]
        public void DefaultEvent_NamesHowTheNpcWasAddressed()
        {
            NpcDecisionEvent byName = NpcAddressedDecisionFeed.DefaultEvent(addressed: new NpcAddressed(npcId: "bob",
                npcName: "Bob", speakerId: "steve-id",
                speakerName: "Steve", text: "Bob, hi", reason: NpcAddressReason.Name, turnId: 1, originTag: ""));
            NpcDecisionEvent followUp = NpcAddressedDecisionFeed.DefaultEvent(addressed: new NpcAddressed(npcId: "bob",
                npcName: "Bob",
                speakerId: "steve-id", speakerName: "", text: "and rye?", reason: NpcAddressReason.FollowUp, turnId: 2,
                originTag: ""));

            Assert.AreEqual(expected: NpcDialogueEventKinds.SpokenTo, actual: byName.Kind);
            Assert.AreEqual(expected: "Steve spoke to you by name: \"Bob, hi\"", actual: byName.Description);
            Assert.AreEqual(expected: "steve-id went on talking to you: \"and rye?\"", actual: followUp.Description);
        }

        [Test]
        public async Task WithoutADecisionModel_TheRuleTableGreetsBack_AndSaysItWasTheFallback()
        {
            (NpcDirector director, ScriptedNpcOrchestrator orchestrator, RecordingNpcSink sink) =
                Village(NpcTestWorld.Npc(id: "bob", name: "Bob"));
            using NpcDirector owned = director;
            ManualDecisionClock clock = new();
            DecisionRouter router = new(table: new DecisionRouteTable(), endpoints: new StaticDecisionEndpointSource());
            DecisionClientProvider provider = new(router: router, factory: new NeverBuiltFactory(), clock: clock);
            InMemoryDecisionTraceSink trace = new();
            NpcDialogueActuator dialogue = new(director: director, options: null,
                () => new NpcDialoguePartner(id: "steve-id", name: "Steve"));
            using NpcDecisionPolicy policy = new(options: new NpcDecisionPolicyOptions
                {
                    NpcId = "bob", Actions = DecisionActionSet.Of("idle", "greet", "talk")
                }, client: provider.ForConsumer(consumerId: DecisionConsumers.NpcBrain), state: new State(),
                fallback: new RuleTableNpcFallbackPolicy(defaultActionId: "idle",
                    actionByEventKind: new Dictionary<string, string>
                    {
                        [key: NpcDialogueEventKinds.SpokenTo] = "greet"
                    }),
                actuator: new CompositeNpcActuator(actuators: new INpcActuator[] { dialogue }), clock: clock,
                trace: trace);
            using NpcAddressedDecisionFeed feed = new(director: director);
            feed.Attach(npcId: "bob", policy: policy);
            List<NpcSaid> said = new();
            director.NpcSaid += said.Add;

            director.Hear(line: NpcHeardLine.Chat(speakerId: "steve-id", speakerName: "Steve", text: "Bob, hello"));
            await policy.Tick();

            Assert.AreEqual(expected: "greet", actual: policy.Current.ActionId);
            Assert.AreEqual(expected: DecisionSource.Fallback, actual: policy.Current.Source);
            Assert.AreEqual(expected: DecisionFallbackReasons.CallFailed, actual: policy.Current.FallbackReason);
            Assert.AreEqual(expected: DecisionErrorReasons.NoRoute, actual: policy.Current.ErrorReason);
            Assert.AreEqual(expected: 1, actual: trace.FallbackCount);
            Assert.AreEqual(expected: "Hello, Steve!", actual: said[index: said.Count - 1].Text);
        }

        private sealed class NeverBuiltFactory : IDecisionClientFactory
        {
            public IDecisionClient Create(LlmEndpointDescriptor endpoint)
            {
                throw new InvalidOperationException(message: "routing must refuse before a backend is built");
            }
        }
    }
}
