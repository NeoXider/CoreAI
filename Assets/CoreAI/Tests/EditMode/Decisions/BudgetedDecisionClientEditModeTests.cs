using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// Per-consumer budgets with a fake clock: calls per second, the in-flight cap and the per-call deadline, each
    /// refusal immediate and typed, with the twin that passes.
    /// </summary>
    [TestFixture]
    public sealed class BudgetedDecisionClientEditModeTests
    {
        private static DecisionRequest Request()
        {
            return new DecisionRequest(state: "s",
                DecisionQuestion.Choice(id: "action", instructions: "pick", "attack", "flee"));
        }

        [Test]
        public async Task Rate_OverTheBucket_IsRefusedAtOnce_AndRefillsWithTime()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient inner = new();
            BudgetedDecisionClient client = new(inner: inner,
                budget: new DecisionBudget { MaxCallsPerSecond = 2, MaxInFlight = 0, DeadlineMilliseconds = 0 },
                clock: clock);

            DecisionResult first = await client.DecideAsync(request: Request());
            DecisionResult second = await client.DecideAsync(request: Request());
            DecisionResult third = await client.DecideAsync(request: Request());
            clock.Advance(seconds: 0.5);
            DecisionResult fourth = await client.DecideAsync(request: Request());

            Assert.IsTrue(condition: first.Ok);
            Assert.IsTrue(condition: second.Ok);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: third.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.RateBudgetExceeded, actual: third.ErrorReason);
            Assert.IsTrue(condition: fourth.Ok, message: "half a second refills one call at 2/s");
            Assert.AreEqual(expected: 3, actual: inner.Calls, message: "a refused call never reaches the backend");
        }

        [Test]
        public async Task FractionalRate_AllowsOneCallPerInterval()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient inner = new();
            BudgetedDecisionClient client = new(inner: inner,
                budget: new DecisionBudget { MaxCallsPerSecond = 0.5, MaxInFlight = 0, DeadlineMilliseconds = 0 },
                clock: clock);

            Assert.IsTrue(condition: (await client.DecideAsync(request: Request())).Ok);
            clock.Advance(seconds: 1.9);
            Assert.IsFalse(condition: (await client.DecideAsync(request: Request())).Ok);
            clock.Advance(seconds: 0.1);
            Assert.IsTrue(condition: (await client.DecideAsync(request: Request())).Ok);
        }

        [Test]
        public async Task InFlight_OverTheCap_IsRefused_UntilTheCallFinishes()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient inner = new() { HoldAnswers = true };
            BudgetedDecisionClient client = new(inner: inner,
                budget: new DecisionBudget { MaxCallsPerSecond = 0, MaxInFlight = 1, DeadlineMilliseconds = 0 },
                clock: clock);

            Task<DecisionResult> first = client.DecideAsync(request: Request());
            DecisionResult second = await client.DecideAsync(request: Request());
            inner.CompleteNext(result: DecisionFixtures.Answer(request: Request(), optionId: "flee", confidence: 0.9));
            DecisionResult firstResult = await first;
            inner.HoldAnswers = false;
            DecisionResult third = await client.DecideAsync(request: Request());

            Assert.AreEqual(expected: DecisionErrorReasons.InFlightBudgetExceeded, actual: second.ErrorReason);
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: second.ErrorCode);
            Assert.IsTrue(condition: firstResult.Ok);
            Assert.IsTrue(condition: third.Ok);
            Assert.AreEqual(expected: 0, actual: client.InFlight);
        }

        [Test]
        public async Task Deadline_Missed_IsATimeout_AndCancelsTheInnerCall()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient inner = new() { HoldAnswers = true };
            BudgetedDecisionClient client = new(inner: inner,
                budget: new DecisionBudget { MaxCallsPerSecond = 0, MaxInFlight = 0, DeadlineMilliseconds = 900 },
                clock: clock);

            Task<DecisionResult> call = client.DecideAsync(request: Request());
            clock.Advance(seconds: 0.5);
            Assert.IsFalse(condition: call.IsCompleted, message: "before the deadline the call is still waiting");
            clock.Advance(seconds: 0.4);
            DecisionResult result = await call;

            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.DeadlineExceeded, actual: result.ErrorReason);
            Assert.IsTrue(condition: inner.Tokens[index: 0].IsCancellationRequested,
                message: "the abandoned call is told to stop");
        }

        [Test]
        public async Task Deadline_Met_PassesTheResultThrough_AndStopsTheDeadline()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient inner = new() { HoldAnswers = true };
            BudgetedDecisionClient client = new(inner: inner,
                budget: new DecisionBudget { MaxCallsPerSecond = 0, MaxInFlight = 0, DeadlineMilliseconds = 900 },
                clock: clock);

            Task<DecisionResult> call = client.DecideAsync(request: Request());
            clock.Advance(seconds: 0.3);
            inner.CompleteNext(result: DecisionFixtures.Answer(request: Request(), optionId: "attack",
                confidence: 0.8));
            DecisionResult result = await call;

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "attack", actual: result.Find(questionId: "action").ChosenOptionId);
            Assert.AreEqual(expected: 0, actual: clock.PendingDelays,
                message: "the deadline delay is cancelled once the call answers");
        }

        [Test]
        public async Task AbandonedCall_KeepsItsSlot_UntilItReallyFinishes()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient inner = new() { HoldAnswers = true, HonourCancellation = false };
            BudgetedDecisionClient client = new(inner: inner,
                budget: new DecisionBudget { MaxCallsPerSecond = 0, MaxInFlight = 1, DeadlineMilliseconds = 100 },
                clock: clock);

            Task<DecisionResult> call = client.DecideAsync(request: Request());
            clock.Advance(seconds: 0.1);
            DecisionResult timedOut = await call;
            DecisionResult whileStuck = await client.DecideAsync(request: Request());
            inner.CompleteNext(result: DecisionFixtures.Answer(request: Request(), optionId: "flee", confidence: 0.9));

            Assert.AreEqual(expected: DecisionErrorReasons.DeadlineExceeded, actual: timedOut.ErrorReason);
            Assert.AreEqual(expected: DecisionErrorReasons.InFlightBudgetExceeded, actual: whileStuck.ErrorReason);
            Assert.AreEqual(expected: 0, actual: client.InFlight,
                message: "the slot frees when the backend finally answers");
        }

        [Test]
        public async Task CallerCancellation_BeforeTheDeadline_Throws()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient inner = new() { HoldAnswers = true, HonourCancellation = false };
            BudgetedDecisionClient client = new(inner: inner, budget: new DecisionBudget { DeadlineMilliseconds = 900 },
                clock: clock);
            using CancellationTokenSource cancellation = new();

            Task<DecisionResult> call = client.DecideAsync(request: Request(), cancellationToken: cancellation.Token);
            cancellation.Cancel();

            await DecisionAsserts.AwaitThrows<OperationCanceledException>(() => call);
            Assert.IsTrue(condition: inner.Tokens[index: 0].IsCancellationRequested);
        }

        [Test]
        public async Task Budget_IsReadOnEveryCall()
        {
            ManualDecisionClock clock = new();
            DecisionBudget budget = new() { MaxCallsPerSecond = 0, MaxInFlight = 0, DeadlineMilliseconds = 0 };
            ScriptedDecisionClient inner = new() { HoldAnswers = true };
            BudgetedDecisionClient client = new(inner: inner, () => budget, clock: clock);

            Task<DecisionResult> first = client.DecideAsync(request: Request());
            budget = new DecisionBudget { MaxCallsPerSecond = 0, MaxInFlight = 1, DeadlineMilliseconds = 0 };
            DecisionResult second = await client.DecideAsync(request: Request());
            inner.CompleteNext(result: DecisionFixtures.Answer(request: Request(), optionId: "flee", confidence: 0.9));
            await first;

            Assert.AreEqual(expected: DecisionErrorReasons.InFlightBudgetExceeded, actual: second.ErrorReason);
        }

        [Test]
        public async Task NullBudget_IsUnlimited()
        {
            ManualDecisionClock clock = new();
            ScriptedDecisionClient inner = new();
            BudgetedDecisionClient client = new(inner: inner, () => null, clock: clock);

            for (int i = 0; i < 50; i++) Assert.IsTrue(condition: (await client.DecideAsync(request: Request())).Ok);

            Assert.AreEqual(expected: 0, actual: clock.PendingDelays);
        }
    }
}
