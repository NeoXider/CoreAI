using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// The host side of the player autopilot and its <c>/autopilot</c> command: engagement gated by the character's
    /// readiness, a fresh goal list per engagement, the instant hand-back on player input, and a status that says
    /// which model decides, or that the fallback does and why. Deterministic without any decision endpoint.
    /// </summary>
    [TestFixture]
    public sealed class AutopilotControllerEditModeTests
    {
        private sealed class State : IAutopilotStateProvider
        {
            public string DescribeState()
            {
                return "You stand in a forest. Oak logs 6 studs north.";
            }
        }

        private sealed class Actuator : IAutopilotActuator, IAutopilotAvailability
        {
            public readonly List<string> Pursued = new();

            public int Releases;

            public string Unavailable = "";

            public void Pursue(AutopilotDecision decision)
            {
                Pursued.Add(item: decision.GoalId);
            }

            public void Release()
            {
                Releases++;
            }

            public bool CanDrive(out string reason)
            {
                reason = Unavailable;
                return Unavailable.Length == 0;
            }
        }

        private sealed class Messages : IChatOverlayMessages
        {
            public readonly List<string> Lines = new();

            public void PostSystemMessage(string text)
            {
                Lines.Add(item: text);
            }

            public void PostMessage(string speaker, string text, ChatFeedLineKind kind = ChatFeedLineKind.System)
            {
                Lines.Add(item: text);
            }
        }

        private sealed class FixedFactory : IDecisionClientFactory
        {
            public readonly ScriptedDecisionClient Client = new();

            public IDecisionClient Create(LlmEndpointDescriptor endpoint)
            {
                return Client;
            }
        }

        private static readonly DecisionActionSet Goals = new(actions: new[]
        {
            new DecisionActionDefinition(id: "gather", description: "Collect wood and stone."),
            new DecisionActionDefinition(id: "build", description: "Place blocks for a shelter."),
            new DecisionActionDefinition(id: "follow", description: "Follow the nearest friend.")
        });

        private sealed class Rig
        {
            public Rig(bool routed, Func<DecisionActionSet> goals = null)
            {
                Clock = new ManualDecisionClock();
                List<LlmEndpointDescriptor> endpoints = new()
                {
                    DecisionFixtures.Endpoint(id: "local-decisions", protocol: LlmDecisionProtocol.SystemOne)
                };
                Router = new DecisionRouter(
                    table: routed ? DecisionRouteTable.AllTo(endpointId: "local-decisions") : new DecisionRouteTable(),
                    endpoints: new StaticDecisionEndpointSource(endpoints: endpoints));
                Factory = new FixedFactory();
                Factory.Client.Answer = r => DecisionFixtures.Answer(request: r, optionId: "build", confidence: 0.86d);
                Provider = new DecisionClientProvider(router: Router, factory: Factory, clock: Clock);
                Actuator = new Actuator();
                Trace = new InMemoryDecisionTraceSink();
                Controller = new AutopilotController(options: new PlayerAutopilotOptions { Goals = Goals },
                    client: Provider.ForConsumer(consumerId: DecisionConsumers.Autopilot), state: new State(),
                    actuator: Actuator, clock: Clock, trace: Trace,
                    fallback: new KeepGoalAutopilotFallbackPolicy(defaultGoalId: "gather"), router: Router,
                    goals: goals);
            }

            public ManualDecisionClock Clock { get; }

            public DecisionRouter Router { get; }

            public FixedFactory Factory { get; }

            public DecisionClientProvider Provider { get; }

            public Actuator Actuator { get; }

            public InMemoryDecisionTraceSink Trace { get; }

            public AutopilotController Controller { get; }
        }

        private static string Run(IChatCommandRegistry registry, string line)
        {
            ChatDispatchResult result = new ChatCommandDispatcher(registry: registry).Dispatch(text: line);
            return result.Kind + ": " + result.Reply;
        }

        [Test]
        public async Task WithoutADecisionEndpoint_TheFallbackDecides_AndTheStatusSaysWhy()
        {
            Rig rig = new(routed: false);

            Assert.IsTrue(condition: rig.Controller.Engage().Engaged);
            await rig.Controller.Tick();

            CollectionAssert.AreEqual(expected: new[] { "gather" }, actual: rig.Actuator.Pursued);
            Assert.AreEqual(expected: 0, actual: rig.Factory.Client.Calls, message: "nothing was sent anywhere");
            AutopilotStatus status = rig.Controller.GetStatus();
            Assert.AreEqual(expected: DecisionSource.Fallback, actual: status.LastDecision.Source);
            Assert.AreEqual(expected: DecisionErrorReasons.NoRoute, actual: status.LastDecision.ErrorReason);
            string text = AutopilotChatCommand.DescribeStatus(status: status);
            StringAssert.Contains(
                expected: "goal 'gather', chosen by the fallback: the decision call failed (RoutingError/no_route)",
                actual: text);
            StringAssert.Contains(
                expected: "the built-in fallback, because no decision model is available (no_route: " +
                          "No decision route matches consumer 'autopilot')", actual: text);
            Assert.AreEqual(expected: 1, actual: rig.Trace.FallbackCount);
        }

        [Test]
        public async Task WithARoutedModel_TheModelDecides_AndTheStatusNamesIt()
        {
            Rig rig = new(routed: true);

            rig.Controller.Engage();
            await rig.Controller.Tick();

            CollectionAssert.AreEqual(expected: new[] { "build" }, actual: rig.Actuator.Pursued);
            AutopilotStatus status = rig.Controller.GetStatus();
            Assert.AreEqual(expected: DecisionSource.Model, actual: status.LastDecision.Source);
            string text = AutopilotChatCommand.DescribeStatus(status: status);
            StringAssert.Contains(expected: "goal 'build', chosen by the model, confidence 0.86", actual: text);
            StringAssert.Contains(expected: "the decision model d1-2B on endpoint 'local-decisions'", actual: text);
        }

        [Test]
        public async Task ALowConfidenceAnswer_IsHandedToTheFallback_AndTheStatusSaysHowSureTheModelWas()
        {
            Rig rig = new(routed: true);
            rig.Factory.Client.Answer = r => DecisionFixtures.Answer(request: r, optionId: "build", confidence: 0.41d);

            rig.Controller.Engage();
            await rig.Controller.Tick();

            CollectionAssert.AreEqual(expected: new[] { "gather" }, actual: rig.Actuator.Pursued);
            StringAssert.Contains(expected: "the model was only 0.41 sure (it needs 0.70)",
                actual: AutopilotChatCommand.DescribeStatus(status: rig.Controller.GetStatus()));
        }

        [Test]
        public void ACharacterThatCannotBeDriven_RefusesTheEngagement_WithTheReason()
        {
            Rig rig = new(routed: false);
            rig.Actuator.Unavailable = "Your character has not spawned yet.";

            AutopilotEngageResult result = rig.Controller.Engage();

            Assert.IsFalse(condition: result.Engaged);
            Assert.AreEqual(expected: "Your character has not spawned yet.", actual: result.Message);
            Assert.IsFalse(condition: rig.Controller.Engaged);
            StringAssert.Contains(expected: "Your character has not spawned yet.",
                actual: AutopilotChatCommand.DescribeStatus(status: rig.Controller.GetStatus()));
        }

        [Test]
        public void EngagingTwice_KeepsTheEngagement()
        {
            Rig rig = new(routed: false);
            int changes = 0;
            rig.Controller.EngagedChanged += (_, _) => changes++;

            rig.Controller.Engage();
            AutopilotEngageResult again = rig.Controller.Engage();

            Assert.IsTrue(condition: again.Engaged);
            Assert.IsTrue(condition: again.WasEngaged);
            Assert.AreEqual(expected: 1, actual: changes);
        }

        [Test]
        public async Task PlayerInput_HandsControlBackAtOnce_AndTheStatusRemembersWhy()
        {
            Rig rig = new(routed: false);
            List<string> reasons = new();
            rig.Controller.EngagedChanged += (engaged, reason) => reasons.Add(item: engaged + ":" + reason);
            rig.Controller.Engage();
            await rig.Controller.Tick();

            rig.Controller.NotifyPlayerInput();

            Assert.IsFalse(condition: rig.Controller.Engaged);
            Assert.AreEqual(expected: 1, actual: rig.Actuator.Releases);
            CollectionAssert.AreEqual(expected: new[] { "True:engaged", "False:player_input" }, actual: reasons);
            StringAssert.StartsWith(expected: "Autopilot off (you took control).",
                actual: AutopilotChatCommand.DescribeStatus(status: rig.Controller.GetStatus()));
        }

        [Test]
        public async Task PlayerInput_WhileDisengaged_DoesNothing()
        {
            Rig rig = new(routed: false);

            rig.Controller.NotifyPlayerInput();
            await rig.Controller.Tick();

            Assert.AreEqual(expected: 0, actual: rig.Actuator.Releases);
            CollectionAssert.IsEmpty(collection: rig.Actuator.Pursued);
            Assert.IsFalse(condition: rig.Controller.Disengage());
        }

        [Test]
        public async Task TheGoalList_IsReadAtEveryEngagement()
        {
            DecisionActionSet current = DecisionActionSet.Of("gather", "build");
            Rig rig = new(routed: false, () => current);
            rig.Controller.Engage();
            await rig.Controller.Tick();
            rig.Controller.Disengage();
            current = DecisionActionSet.Of("flee", "follow");

            rig.Controller.Engage();
            await rig.Controller.Tick();

            CollectionAssert.AreEqual(expected: new[] { "gather", "flee" }, actual: rig.Actuator.Pursued);
            CollectionAssert.AreEqual(expected: new[] { "flee", "follow" }, actual: rig.Controller.GetStatus().GoalIds);
        }

        [Test]
        public void AnEmptyGoalList_IsRefused()
        {
            Rig rig = new(routed: false, () => DecisionActionSet.Of());

            AutopilotEngageResult result = rig.Controller.Engage();

            Assert.IsFalse(condition: result.Engaged);
            StringAssert.Contains(expected: "The goal list is invalid", actual: result.Message);
        }

        [Test]
        public void ABrokenGoalSource_FallsBackToTheConfiguredGoals()
        {
            Rig rig = new(routed: false, () => throw new InvalidOperationException(message: "no world"));

            Assert.IsTrue(condition: rig.Controller.Engage().Engaged);
            CollectionAssert.AreEqual(expected: new[] { "gather", "build", "follow" },
                actual: rig.Controller.GetStatus().GoalIds);
        }

        [Test]
        public void Dispose_HandsControlBack_AndRefusesLaterEngagements()
        {
            Rig rig = new(routed: false);
            rig.Controller.Engage();

            rig.Controller.Dispose();

            Assert.AreEqual(expected: 1, actual: rig.Actuator.Releases);
            Assert.IsFalse(condition: rig.Controller.Engage().Engaged);
        }

        [Test]
        public void Command_On_EngagesAndSaysWhatDecides()
        {
            Rig rig = new(routed: false);
            ChatCommandRegistry registry = new();
            using IDisposable registration =
                AutopilotChatCommand.Register(registry: registry, autopilot: rig.Controller);

            string reply = Run(registry: registry, line: "/autopilot on");

            Assert.IsTrue(condition: rig.Controller.Engaged);
            StringAssert.StartsWith(expected: "Handled: Autopilot on: decisions come from the built-in fallback",
                actual: reply);
            StringAssert.Contains(expected: "Goals: gather, build, follow.", actual: reply);
            StringAssert.Contains(expected: "Press any movement key, or type /autopilot off, to take control back.",
                actual: reply);
        }

        [Test]
        public void Command_On_WithARoutedModel_NamesTheModel()
        {
            Rig rig = new(routed: true);
            ChatCommandRegistry registry = new();
            using IDisposable registration =
                AutopilotChatCommand.Register(registry: registry, autopilot: rig.Controller);

            StringAssert.Contains(
                expected: "decisions come from the decision model d1-2B on endpoint 'local-decisions'",
                actual: Run(registry: registry, line: "/autopilot on"));
        }

        [Test]
        public void Command_On_WhenTheCharacterCannotBeDriven_Fails()
        {
            Rig rig = new(routed: false);
            rig.Actuator.Unavailable = "Your character has not spawned yet.";
            ChatCommandRegistry registry = new();
            using IDisposable registration =
                AutopilotChatCommand.Register(registry: registry, autopilot: rig.Controller);

            Assert.AreEqual(expected: "Failed: Autopilot not started: Your character has not spawned yet.",
                actual: Run(registry: registry, line: "/autopilot on"));
        }

        [Test]
        public void Command_Off_AndStatus_AndBadArguments()
        {
            Rig rig = new(routed: false);
            ChatCommandRegistry registry = new();
            using IDisposable registration =
                AutopilotChatCommand.Register(registry: registry, autopilot: rig.Controller);

            Assert.AreEqual(expected: "Handled: Autopilot is already off.",
                actual: Run(registry: registry, line: "/autopilot off"));
            StringAssert.StartsWith(expected: "Handled: Autopilot off. Decisions would come from",
                actual: Run(registry: registry, line: "/autopilot"));
            StringAssert.StartsWith(expected: "Handled: Autopilot off.",
                actual: Run(registry: registry, line: "/AUTOPILOT status"));
            Run(registry: registry, line: "/autopilot on");
            StringAssert.StartsWith(expected: "Handled: Autopilot on, no goal chosen yet.",
                actual: Run(registry: registry, line: "/autopilot status"));
            Assert.AreEqual(expected: "Handled: Autopilot off: you have control.",
                actual: Run(registry: registry, line: "/autopilot off"));
            Assert.AreEqual(expected: "Failed: Usage: /autopilot [on|off|status]",
                actual: Run(registry: registry, line: "/autopilot fly"));
            Assert.AreEqual(expected: "Failed: Usage: /autopilot [on|off|status]",
                actual: Run(registry: registry, line: "/autopilot on now"));
        }

        [Test]
        public void Registration_PostsALine_WhenThePlayerTakesControl_ButNotForTheirOwnOff()
        {
            Rig rig = new(routed: false);
            ChatCommandRegistry registry = new();
            Messages messages = new();
            IDisposable registration =
                AutopilotChatCommand.Register(registry: registry, autopilot: rig.Controller, messages: messages);

            Run(registry: registry, line: "/autopilot on");
            Run(registry: registry, line: "/autopilot off");
            Run(registry: registry, line: "/autopilot on");
            rig.Controller.NotifyPlayerInput();
            registration.Dispose();
            rig.Controller.Engage();
            rig.Controller.NotifyPlayerInput();

            CollectionAssert.AreEqual(expected: new[] { "Autopilot off: you took control." }, actual: messages.Lines);
            Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "autopilot", command: out IChatCommand _),
                message: "disposing removes the command");
        }
    }
}
