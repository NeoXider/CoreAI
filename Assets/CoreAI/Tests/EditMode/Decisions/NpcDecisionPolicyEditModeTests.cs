using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// The NPC brain with a scripted decision client and a fake clock: its tick rate over a minute of frames,
    /// never per frame, events, the confidence threshold and every failure going to the deterministic fallback,
    /// which is marked as such.
    /// </summary>
    [TestFixture]
    public sealed class NpcDecisionPolicyEditModeTests
    {
        private const double Frame = 1d / 60d;

        private static NpcDecisionPolicyOptions Options(double minSpacing = 2d, double idleTick = 2d)
        {
            return new NpcDecisionPolicyOptions
            {
                NpcId = "goblin-1",
                Actions = new DecisionActionSet(actions: new[]
                {
                    new DecisionActionDefinition(id: "attack", description: "Hit the player."),
                    new DecisionActionDefinition(id: "flee", description: "Run away."),
                    new DecisionActionDefinition(id: "trade", description: "Offer a deal."),
                    new DecisionActionDefinition(id: "idle")
                }),
                MinSecondsBetweenAsks = minSpacing,
                IdleTickSeconds = idleTick
            };
        }

        private static NpcDecisionPolicy Policy(ScriptedDecisionClient client, ManualDecisionClock clock,
            RecordingNpcActuator actuator, IDecisionTraceSink trace = null, NpcDecisionPolicyOptions options = null,
            INpcFallbackPolicy fallback = null)
        {
            return new NpcDecisionPolicy(options: options ?? Options(), client: client,
                state: new FixedState(state: "hp 3/10, player 4 m away"),
                fallback: fallback ?? new RuleTableNpcFallbackPolicy(defaultActionId: "idle",
                    actionByEventKind: new Dictionary<string, string>
                    {
                        { NpcDecisionEventKinds.Attacked, "flee" },
                        { NpcDecisionEventKinds.TradeOffered, "trade" }
                    }), actuator: actuator, clock: clock, trace: trace);
        }

        [Test]
        public async Task SixtySecondsOfFrames_AskAtMostOncePerTick()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new()
                { Answer = r => DecisionFixtures.Answer(request: r, optionId: "attack", confidence: 0.9) };
            RecordingNpcActuator actuator = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator);

            for (int frame = 0; frame < 3600; frame++)
            {
                await policy.Tick();
                clock.Advance(seconds: Frame);
            }

            Assert.LessOrEqual(arg1: client.Calls, arg2: 31,
                message: "60 s at one ask per 2 s, counting the ask at t = 0");
            Assert.GreaterOrEqual(arg1: client.Calls, arg2: 30);
            Assert.AreEqual(expected: client.Calls, actual: policy.AskCount);
            Assert.AreEqual(expected: client.Calls, actual: actuator.Applied.Count);
        }

        [Test]
        public async Task ManyTicksInOneFrame_AskOnce()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: new RecordingNpcActuator());

            for (int i = 0; i < 100; i++) await policy.Tick();

            Assert.AreEqual(expected: 1, actual: client.Calls);
        }

        [Test]
        public async Task EventFlood_StillRespectsTheSpacing()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: new RecordingNpcActuator());

            for (int frame = 0; frame < 3600; frame++)
            {
                policy.Notify(decisionEvent: new NpcDecisionEvent(kind: NpcDecisionEventKinds.Attacked,
                    description: "hit"));
                await policy.Tick();
                clock.Advance(seconds: Frame);
            }

            Assert.LessOrEqual(arg1: client.Calls, arg2: 31);
        }

        [Test]
        public async Task Event_AsksBeforeTheIdleTick_WhenTheSpacingAllows()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: new RecordingNpcActuator(),
                options: Options(minSpacing: 1d, idleTick: 5d));

            await policy.Tick();
            clock.Advance(seconds: 1.2);
            await policy.Tick();
            Assert.AreEqual(expected: 1, actual: client.Calls, message: "no event: the idle tick waits 5 s");

            policy.Notify(decisionEvent: new NpcDecisionEvent(kind: NpcDecisionEventKinds.PlayerApproached,
                description: "the player is 1 m away"));
            await policy.Tick();

            Assert.AreEqual(expected: 2, actual: client.Calls);
            StringAssert.Contains(expected: "player_approached: the player is 1 m away",
                actual: client.Requests[index: 1].State);
            StringAssert.Contains(expected: "hp 3/10", actual: client.Requests[index: 1].State);
        }

        [Test]
        public async Task Request_IsAChoiceOverTheClosedActionList()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: new RecordingNpcActuator());

            await policy.Tick();

            DecisionRequest request = client.Requests[index: 0];
            Assert.AreEqual(expected: DecisionConsumers.NpcBrain, actual: request.ConsumerId);
            DecisionQuestion question = request.Questions[index: 0];
            Assert.AreEqual(expected: DecisionQuestionKind.Choice, actual: question.Kind);
            Assert.AreEqual(expected: 4, actual: question.Options.Count);
            Assert.AreEqual(expected: "Hit the player.", actual: question.Options[index: 0].Description);
        }

        [Test]
        public async Task ConfidentAnswer_IsAppliedAsAModelDecision()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new()
                { Answer = r => DecisionFixtures.Answer(request: r, optionId: "trade", confidence: 0.85) };
            RecordingNpcActuator actuator = new();
            InMemoryDecisionTraceSink trace = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator, trace: trace);

            await policy.Tick();

            Assert.AreEqual(expected: "trade", actual: actuator.Applied[index: 0].ActionId);
            Assert.AreEqual(expected: DecisionSource.Model, actual: actuator.Applied[index: 0].Source);
            Assert.AreEqual(expected: 0.85, actual: actuator.Applied[index: 0].Confidence, delta: 1e-9);
            Assert.AreEqual(expected: 0, actual: trace.FallbackCount);
            Assert.AreSame(expected: actuator.Applied[index: 0], actual: policy.Current);
        }

        [Test]
        public async Task AnswerBelowTheThreshold_GoesToTheFallback_AndIsMarked()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new()
                { Answer = r => DecisionFixtures.Answer(request: r, optionId: "attack", confidence: 0.55) };
            RecordingNpcActuator actuator = new();
            InMemoryDecisionTraceSink trace = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator, trace: trace);
            policy.Notify(decisionEvent: new NpcDecisionEvent(kind: NpcDecisionEventKinds.Attacked,
                description: "the player hit you"));

            await policy.Tick();

            NpcDecision decision = actuator.Applied[index: 0];
            Assert.AreEqual(expected: "flee", actual: decision.ActionId,
                message: "the rule table maps attacked to flee");
            Assert.AreEqual(expected: DecisionSource.Fallback, actual: decision.Source);
            Assert.AreEqual(expected: DecisionFallbackReasons.LowConfidence, actual: decision.FallbackReason);
            Assert.AreEqual(expected: 0.55, actual: decision.Confidence, delta: 1e-9);
            Assert.AreEqual(expected: new[] { NpcDecisionEventKinds.Attacked }, actual: decision.TriggerEventKinds);
            Assert.AreEqual(expected: 1, actual: trace.FallbackCount);
            StringAssert.Contains(expected: "Fallback: low_confidence", actual: trace.Snapshot()[index: 0].ToString());
        }

        [Test]
        public async Task FailedCall_GoesToTheFallback_WithTheErrorCode()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new()
            {
                Answer = r => DecisionResult.Failure(errorCode: LlmErrorCode.ClientLimitExceeded,
                    errorReason: DecisionErrorReasons.RateBudgetExceeded, error: "spent")
            };
            RecordingNpcActuator actuator = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator);

            await policy.Tick();

            NpcDecision decision = actuator.Applied[index: 0];
            Assert.AreEqual(expected: DecisionSource.Fallback, actual: decision.Source);
            Assert.AreEqual(expected: DecisionFallbackReasons.CallFailed, actual: decision.FallbackReason);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: decision.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.RateBudgetExceeded, actual: decision.ErrorReason);
            Assert.AreEqual(expected: "idle", actual: decision.ActionId, message: "the rule table's default");
        }

        [Test]
        public async Task ThrowingClient_GoesToTheFallback()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new() { Throw = new InvalidOperationException(message: "bug") };
            RecordingNpcActuator actuator = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator);

            await policy.Tick();

            Assert.AreEqual(expected: DecisionErrorReasons.ClientThrew, actual: actuator.Applied[index: 0].ErrorReason);
            Assert.AreEqual(expected: DecisionSource.Fallback, actual: actuator.Applied[index: 0].Source);
            Assert.IsFalse(condition: policy.Asking);
        }

        [Test]
        public async Task ModelChoiceOutsideTheList_GoesToTheFallback()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new()
            {
                Answer = r => DecisionResult.Success(answers: new[]
                {
                    new DecisionAnswer(questionId: "action", kind: DecisionQuestionKind.Choice,
                        optionIds: new[] { "dance" }, probabilities: new[] { 1d }, chosenIndex: 0, confidence: 0.99,
                        calibrated: true)
                }, usage: new LlmUsageRecord(), model: "m", backend: "scripted")
            };
            RecordingNpcActuator actuator = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator);

            await policy.Tick();

            Assert.AreEqual(expected: DecisionFallbackReasons.UnknownAction,
                actual: actuator.Applied[index: 0].FallbackReason);
            Assert.AreEqual(expected: "idle", actual: actuator.Applied[index: 0].ActionId);
        }

        [Test]
        public async Task FallbackReturningAnUnknownAction_IsClampedToTheList()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new()
                { Answer = r => DecisionFixtures.Answer(request: r, optionId: "attack", confidence: 0.1) };
            RecordingNpcActuator actuator = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator,
                fallback: new FixedFallback(action: "teleport"));

            await policy.Tick();

            Assert.AreEqual(expected: "attack", actual: actuator.Applied[index: 0].ActionId,
                message: "the first action of the list");
        }

        [Test]
        public async Task WhileACallIsInFlight_NoSecondCallStarts()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new() { HoldAnswers = true };
            RecordingNpcActuator actuator = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator);

            Task first = policy.Tick();
            clock.Advance(seconds: 10);
            await policy.Tick();
            Assert.AreEqual(expected: 1, actual: client.Calls);
            Assert.IsTrue(condition: policy.Asking);

            client.CompleteNext(result: DecisionFixtures.Answer(request: client.Requests[index: 0], optionId: "flee",
                confidence: 0.9));
            await first;
            Task second = policy.Tick();

            Assert.AreEqual(expected: 2, actual: client.Calls, message: "due again once the first call finished");
            Assert.IsFalse(condition: second.IsCompleted, message: "the second call is held by the script");
            Assert.AreEqual(expected: "flee", actual: actuator.Applied[index: 0].ActionId);
        }

        [Test]
        public async Task Dispose_CancelsTheCall_AndAppliesNothing()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new() { HoldAnswers = true };
            RecordingNpcActuator actuator = new();
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: actuator);

            Task pending = policy.Tick();
            policy.Dispose();
            await pending;
            await policy.Tick();

            Assert.IsTrue(condition: client.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: 0, actual: actuator.Applied.Count);
            Assert.AreEqual(expected: 1, actual: client.Calls);
        }

        [Test]
        public void ZeroSpacing_IsRefused_TheModelIsNeverAskedPerFrame()
        {
            Assert.Throws<ArgumentException>(() => Policy(client: new ScriptedDecisionClient(),
                clock: new ManualDecisionClock(),
                actuator: new RecordingNpcActuator(), options: Options(minSpacing: 0d)));
        }

        [Test]
        public async Task OldEvents_AreDroppedBeyondTheMemory()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            NpcDecisionPolicyOptions options = Options();
            options.MaxRememberedEvents = 2;
            NpcDecisionPolicy policy = Policy(client: client, clock: clock, actuator: new RecordingNpcActuator(),
                options: options);

            policy.Notify(decisionEvent: new NpcDecisionEvent(kind: "e1"));
            policy.Notify(decisionEvent: new NpcDecisionEvent(kind: "e2"));
            policy.Notify(decisionEvent: new NpcDecisionEvent(kind: "e3"));
            await policy.Tick();

            StringAssert.DoesNotContain(expected: "e1", actual: client.Requests[index: 0].State);
            StringAssert.Contains(expected: "e2", actual: client.Requests[index: 0].State);
            StringAssert.Contains(expected: "e3", actual: client.Requests[index: 0].State);
        }

        private sealed class FixedState : INpcStateProvider
        {
            private readonly string _state;

            public FixedState(string state)
            {
                _state = state;
            }

            public string DescribeState()
            {
                return _state;
            }
        }

        private sealed class FixedFallback : INpcFallbackPolicy
        {
            private readonly string _action;

            public FixedFallback(string action)
            {
                _action = action;
            }

            public string ChooseAction(NpcFallbackContext context)
            {
                return _action;
            }
        }

        internal sealed class RecordingNpcActuator : INpcActuator
        {
            public List<NpcDecision> Applied { get; } = new();

            public void Apply(NpcDecision decision)
            {
                Applied.Add(item: decision);
            }
        }
    }
}
