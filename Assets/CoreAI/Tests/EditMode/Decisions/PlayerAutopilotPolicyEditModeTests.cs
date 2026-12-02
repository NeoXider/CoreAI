using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// The player autopilot: opt-in, goal choice on the slow tick, the threshold fallback, and the instant hand-back
    /// on player input with the late answer dropped.
    /// </summary>
    [TestFixture]
    public sealed class PlayerAutopilotPolicyEditModeTests
    {
        private static PlayerAutopilotPolicy Policy(ScriptedDecisionClient client, ManualDecisionClock clock,
            RecordingAutopilotActuator actuator, InMemoryDecisionTraceSink trace = null)
        {
            return new PlayerAutopilotPolicy(options: new PlayerAutopilotOptions
                {
                    Goals = new DecisionActionSet(actions: new[]
                    {
                        new DecisionActionDefinition(id: "gather", description: "Collect wood and stone."),
                        new DecisionActionDefinition(id: "build", description: "Place blocks for a shelter."),
                        new DecisionActionDefinition(id: "follow", description: "Follow the nearest friend."),
                        new DecisionActionDefinition(id: "flee", description: "Run from danger.")
                    })
                }, client: client, state: new FixedState(),
                fallback: new KeepGoalAutopilotFallbackPolicy(defaultGoalId: "gather"), actuator: actuator,
                clock: clock,
                trace: trace);
        }

        [Test]
        public async Task Disengaged_ByDefault_NeverAsks()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            RecordingAutopilotActuator actuator = new();
            PlayerAutopilotPolicy policy = Policy(client: client, clock: clock, actuator: actuator);

            for (int frame = 0; frame < 600; frame++)
            {
                await policy.Tick();
                clock.Advance(seconds: 1d / 60d);
            }

            Assert.IsFalse(condition: policy.Engaged);
            Assert.AreEqual(expected: 0, actual: client.Calls);
            Assert.AreEqual(expected: 0, actual: actuator.Pursued.Count);
        }

        [Test]
        public async Task Engaged_AsksOnTheSlowTick_AndPursuesTheGoal()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new()
                { Answer = r => DecisionFixtures.Answer(request: r, optionId: "build", confidence: 0.8) };
            RecordingAutopilotActuator actuator = new();
            PlayerAutopilotPolicy policy = Policy(client: client, clock: clock, actuator: actuator);

            policy.Engage();
            for (int frame = 0; frame < 600; frame++)
            {
                await policy.Tick();
                clock.Advance(seconds: 1d / 60d);
            }

            Assert.LessOrEqual(arg1: client.Calls, arg2: 6, message: "10 s at one ask per 2 s");
            Assert.AreEqual(expected: "build", actual: actuator.Pursued[index: 0].GoalId);
            Assert.AreEqual(expected: DecisionSource.Model, actual: actuator.Pursued[index: 0].Source);
            Assert.AreEqual(expected: DecisionConsumers.Autopilot, actual: client.Requests[index: 0].ConsumerId);
            Assert.AreEqual(expected: "goal", actual: client.Requests[index: 0].Questions[index: 0].Id);
        }

        [Test]
        public async Task PlayerInput_ReleasesBeforeReturning_AndDropsTheLateAnswer()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new() { HoldAnswers = true, HonourCancellation = false };
            RecordingAutopilotActuator actuator = new();
            List<string> released = new();
            PlayerAutopilotPolicy policy = Policy(client: client, clock: clock, actuator: actuator);
            policy.Released += released.Add;
            policy.Engage();

            Task asking = policy.Tick();
            policy.NotifyPlayerInput();
            int releasesAtReturn = actuator.Releases;
            client.CompleteNext(result: DecisionFixtures.Answer(request: client.Requests[index: 0], optionId: "flee",
                confidence: 0.95));
            await asking;

            Assert.AreEqual(expected: 1, actual: releasesAtReturn,
                message: "control is back before NotifyPlayerInput returns");
            Assert.IsFalse(condition: policy.Engaged);
            Assert.IsTrue(condition: client.Tokens[index: 0].IsCancellationRequested,
                message: "the call in flight is cancelled");
            Assert.AreEqual(expected: 0, actual: actuator.Pursued.Count,
                message: "a late answer never takes control back");
            Assert.AreEqual(expected: new[] { PlayerAutopilotPolicy.ReleasedByPlayerInput }, actual: released);
        }

        [Test]
        public async Task PlayerInput_StopsFurtherAsks_UntilReEngaged()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            RecordingAutopilotActuator actuator = new();
            PlayerAutopilotPolicy policy = Policy(client: client, clock: clock, actuator: actuator);
            policy.Engage();
            await policy.Tick();

            policy.NotifyPlayerInput();
            clock.Advance(seconds: 10);
            await policy.Tick();
            Assert.AreEqual(expected: 1, actual: client.Calls);

            policy.Engage();
            await policy.Tick();
            Assert.AreEqual(expected: 2, actual: client.Calls, message: "re-engaging asks at once");
        }

        [Test]
        public void PlayerInput_WhenDisengaged_DoesNothing()
        {
            RecordingAutopilotActuator actuator = new();
            PlayerAutopilotPolicy policy = Policy(client: new ScriptedDecisionClient(),
                clock: new ManualDecisionClock(), actuator: actuator);

            policy.NotifyPlayerInput();

            Assert.AreEqual(expected: 0, actual: actuator.Releases);
        }

        [Test]
        public async Task LowConfidence_KeepsTheCurrentGoal_AndIsMarked()
        {
            ManualDecisionClock clock = new();
            double confidence = 0.9;
            string goal = "follow";
            ScriptedDecisionClient client = new()
                { Answer = r => DecisionFixtures.Answer(request: r, optionId: goal, confidence: confidence) };
            RecordingAutopilotActuator actuator = new();
            InMemoryDecisionTraceSink trace = new();
            PlayerAutopilotPolicy policy = Policy(client: client, clock: clock, actuator: actuator, trace: trace);
            policy.Engage();
            await policy.Tick();

            confidence = 0.4;
            goal = "flee";
            clock.Advance(seconds: 2);
            await policy.Tick();

            AutopilotDecision second = actuator.Pursued[index: 1];
            Assert.AreEqual(expected: "follow", actual: second.GoalId, message: "the fallback keeps the current goal");
            Assert.AreEqual(expected: DecisionSource.Fallback, actual: second.Source);
            Assert.AreEqual(expected: DecisionFallbackReasons.LowConfidence, actual: second.FallbackReason);
            Assert.AreEqual(expected: 1, actual: trace.FallbackCount);
        }

        [Test]
        public async Task Events_ReachTheNextAsk()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient client = new();
            PlayerAutopilotPolicy policy = Policy(client: client, clock: clock,
                actuator: new RecordingAutopilotActuator());
            policy.Engage();
            policy.Notify(eventLine: "a creeper is 3 blocks away");

            await policy.Tick();

            StringAssert.Contains(expected: "a creeper is 3 blocks away", actual: client.Requests[index: 0].State);
        }

        [Test]
        public async Task Dispose_ReleasesControl()
        {
            RecordingAutopilotActuator actuator = new();
            PlayerAutopilotPolicy policy = Policy(client: new ScriptedDecisionClient(),
                clock: new ManualDecisionClock(), actuator: actuator);
            policy.Engage();
            await policy.Tick();

            policy.Dispose();
            policy.Engage();

            Assert.AreEqual(expected: 1, actual: actuator.Releases);
            Assert.IsFalse(condition: policy.Engaged, message: "a disposed autopilot cannot be engaged");
        }

        private sealed class FixedState : IAutopilotStateProvider
        {
            public string DescribeState()
            {
                return "wood 2, stone 0, night falls in 30 s";
            }
        }

        internal sealed class RecordingAutopilotActuator : IAutopilotActuator
        {
            public List<AutopilotDecision> Pursued { get; } = new();

            public int Releases { get; private set; }

            public void Pursue(AutopilotDecision decision)
            {
                Pursued.Add(item: decision);
            }

            public void Release()
            {
                Releases++;
            }
        }
    }
}
