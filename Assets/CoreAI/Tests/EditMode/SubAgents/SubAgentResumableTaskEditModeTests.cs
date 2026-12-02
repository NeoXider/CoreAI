using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// A long sub-agent task stays alive and resumable (TODO, owner 2026-11-18: the Block World scripter failed with
    /// "it did not finish within 300 s"): a healthy task is never cut by a wall clock, a stalled request is cut by the
    /// idle window and the task continues by itself, a step budget splits a long task into resumable steps, a task
    /// that reaches a budget pauses with its work kept, Stop ends every wait at once and leaves the task resumable,
    /// and every limit changes at runtime from the next step. Simulated time, so minutes of work take no real time.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentResumableTaskEditModeTests
    {
        private const string Agent = "scripter-1";

        private SynchronizationContext _previousContext;

        /// <summary>WHY: simulated delays end inline, as frame-pumped ones end on the player loop; no context reorders them.</summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [Test]
        public async Task HealthyStreamedTask_LongerThan300Seconds_IsNeverCutByAWallClock()
        {
            SimulatedOrchestrationClock clock = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    await StreamAsync(clock: clock, request: request, seconds: 420, token: token);
                    return SubAgentTestSupport.Answer(content: "kart track scripted");
                }
            };
            SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Script a mini-karting race");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 1000, because: "the healthy task finishes");

            SubAgentMemberSnapshot member = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count, message: "One step, never cut.");
            Assert.AreEqual(expected: 1, actual: member.Step);
            Assert.GreaterOrEqual(arg1: clock.Elapsed, arg2: 420d);
            Assert.AreEqual(expected: "kart track scripted", actual: member.LastAnswer);
        }

        [Test]
        public async Task StalledRequest_IsCutByTheIdleWindow_AndTheTaskContinuesWithItsWork()
        {
            SimulatedOrchestrationClock clock = new();
            List<double> stepStarts = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    stepStarts.Add(item: clock.Elapsed);
                    if (stepStarts.Count == 1)
                    {
                        await StreamAsync(clock: clock, request: request, seconds: 100, token: token);
                        SimulateCall(request: request, tool: "execute_lua", arguments: "{\"code\":\"track()\"}",
                            result: "{\"ok\":true}");
                        await clock.DelayAsync(milliseconds: int.MaxValue, cancellationToken: token);
                    }

                    await StreamAsync(clock: clock, request: request, seconds: 30, token: token);
                    return SubAgentTestSupport.Answer(content: "race scripted");
                }
            };
            SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Script a mini-karting race");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "the task resumes after the stall and finishes");

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            Assert.AreEqual(expected: 280d, actual: stepStarts[index: 1], delta: 0.01,
                message: "Cut 180 s after its last progress (the tool call at 100 s), continued at once.");
            string hint = runner.Requests[index: 1].Hint;
            StringAssert.Contains(expected: "showed no progress for 180 s", actual: hint);
            StringAssert.Contains(expected: "Script a mini-karting race", actual: hint, message: "The task is kept.");
            StringAssert.Contains(expected: "execute_lua", actual: hint, message: "Completed work is kept.");
            StringAssert.Contains(expected: "its change is in the world", actual: hint);
            SubAgentMemberSnapshot member = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: 2, actual: member.Step);
            Assert.AreEqual(expected: 0, actual: member.AutoContinues,
                message: "the cut step had made progress (its tool call), so nothing is counted against the task");
            StringAssert.Contains(expected: "continuing after a timeout: its request showed no progress",
                actual: team.Read(agent: Agent).Output);
            Assert.AreNotEqual(expected: runner.Requests[index: 0].TraceId, actual: runner.Requests[index: 1].TraceId,
                message: "Each step is its own request.");
        }

        [Test]
        public async Task StepBudget_EndsTheStepAtItsNextSafePoint_AndTheTaskContinues()
        {
            SimulatedOrchestrationClock clock = new();
            List<double> stepStarts = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    stepStarts.Add(item: clock.Elapsed);
                    int parts = stepStarts.Count == 1 ? 8 : 1;
                    for (int part = 1; part <= parts; part++)
                    {
                        await StreamAsync(clock: clock, request: request, seconds: 50, token: token);
                        SimulateCall(request: request, tool: "execute_lua",
                            arguments: "{\"code\":\"part" + stepStarts.Count + "." + part + "()\"}",
                            result: "{\"ok\":true}");
                    }

                    return SubAgentTestSupport.Answer(content: "all parts done");
                }
            };
            SubAgentTeam team = Team(runner: runner, clock: clock,
                definition: SubAgentTestSupport.Builder(deadline: TimeSpan.FromSeconds(value: 120)),
                worldHistory: new StartingHistory());

            team.Start(subAgentId: "builder", task: "Build eight parts");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "the split task finishes");

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            StringAssert.Contains(expected: "Recent world changes:", actual: runner.Requests[index: 0].Hint);
            StringAssert.DoesNotContain(expected: "Recent world changes:", actual: runner.Requests[index: 1].Hint);
            Assert.AreEqual(expected: 150d, actual: stepStarts[index: 1], delta: 0.01,
                message: "The 120 s budget ends the step right after the call that finishes next (at 150 s).");
            StringAssert.Contains(expected: "step budget of 120 s", actual: runner.Requests[index: 1].Hint);
            StringAssert.Contains(expected: "part1.3()", actual: runner.Requests[index: 1].Hint);
            Assert.AreEqual(expected: 4, actual: team.ToolCalls(agent: "builder-1").Count);
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: State(team: team),
                message: "A budget is a checkpoint, not a failure.");
        }

        [Test]
        public async Task TransientFailure_ContinuesAfterADelay_ShowsIt_AndStopDuringTheWaitLeavesTheTaskResumable()
        {
            SimulatedOrchestrationClock clock = new();
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    runs++;
                    await StreamAsync(clock: clock, request: request, seconds: 20, token: token);
                    if (runs == 1)
                    {
                        SimulateCall(request: request, tool: "execute_lua", arguments: "{\"code\":\"track()\"}",
                            result: "{\"ok\":true}");
                        return new LlmCompletionResult
                        {
                            Ok = false, ErrorCode = LlmErrorCode.Timeout, Error = "the model server timed out"
                        };
                    }

                    return SubAgentTestSupport.Answer(content: "continued and finished");
                }
            };
            SubAgentTeam team = Team(runner: runner, clock: clock);
            team.Start(subAgentId: "scripter", task: "Script a mini-karting race");
            await clock.RunUntilAsync(condition: () => team.Snapshot()[index: 0].IsContinuing, maxSeconds: 100,
                because: "the step fails and waits before it continues");

            string waiting = OrchestrationStatusText.FormatTeamLine(team: team.Snapshot());
            int pendingBeforeStop = clock.PendingCount;
            SubAgentControlResult stop = team.Stop(agent: Agent);

            Assert.AreEqual(expected: "scripter-1 continuing after a timeout", actual: waiting,
                message: "the failed step had made progress, so no count is shown");
            Assert.AreEqual(expected: 1, actual: pendingBeforeStop, message: "Only the continuation wait is pending.");
            Assert.IsTrue(condition: stop.Ok);
            Assert.AreEqual(expected: SubAgentMemberState.Stopped, actual: State(team: team),
                message: "Stop ends the wait at once.");
            Assert.AreEqual(expected: 0, actual: clock.PendingCount, message: "The wait was cancelled, not left running.");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);

            SubAgentControlResult send = team.Send(agent: Agent, message: "go on");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 100, because: "agent_send continues the stopped task");

            Assert.AreEqual(expected: SubAgentDelivery.Started, actual: send.Delivery);
            string hint = runner.Requests[index: 1].Hint;
            StringAssert.Contains(expected: "Your last turn on this job was interrupted", actual: hint);
            StringAssert.Contains(expected: "execute_lua", actual: hint, message: "The stopped task kept its journal.");
            StringAssert.Contains(expected: "go on", actual: hint);
        }

        [Test]
        public async Task SpentAutoContinues_PauseTheTask_WithItsWorkKept_AndAMessageContinuesIt()
        {
            SimulatedOrchestrationClock clock = new();
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    runs++;
                    if (request.Hint.Contains(value: "finish now"))
                        return SubAgentTestSupport.Answer(content: "finished after the pause");

                    // WHY only the first step works: steps that make progress reset the count; this task then stalls
                    // without progress until its continuations are spent.
                    if (runs == 1)
                    {
                        await StreamAsync(clock: clock, request: request, seconds: 10, token: token);
                        SimulateCall(request: request, tool: "execute_lua", arguments: "{\"code\":\"step1()\"}",
                            result: "{\"ok\":true}");
                    }

                    await clock.DelayAsync(milliseconds: int.MaxValue, cancellationToken: token);
                    return SubAgentTestSupport.Answer(content: "unreachable");
                }
            };
            OrchestratorModeOptions options = new() { MaxSubAgentAutoContinues = 2 };
            SubAgentTeam team = Team(runner: runner, clock: clock, options: options);

            team.Start(subAgentId: "scripter", task: "Script a mini-karting race");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Paused,
                maxSeconds: 5000, because: "the task pauses when its continuations are spent");

            SubAgentMemberSnapshot paused = team.Snapshot()[index: 0];
            IReadOnlyList<SubAgentNotice> notices = team.TakeNotices();
            Assert.AreEqual(expected: 4, actual: runner.Requests.Count,
                message: "the working first step, then two continuations without progress, then the third pauses");
            Assert.IsTrue(condition: paused.IsIdle);
            StringAssert.Contains(expected: "it made no progress in 3 steps in a row (MaxSubAgentAutoContinues 2)",
                actual: paused.LastError);
            StringAssert.Contains(expected: "1 tool call done (1 world change)", actual: paused.LastError);
            Assert.AreEqual(expected: 1, actual: notices.Count);
            StringAssert.StartsWith(expected: "task t1 (scripter-1): not finished:", actual: notices[index: 0].Text);
            StringAssert.Contains(expected: "Continue with agent_send and task_id t1", actual: notices[index: 0].Text);
            Assert.AreEqual(expected: "paused",
                actual: SubAgentControlResult.StateWireName(state: SubAgentMemberState.Paused));

            team.Send(agent: Agent, message: "finish now");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 100, because: "the paused task continues");

            string hint = runner.Requests[index: 4].Hint;
            StringAssert.Contains(expected: "step1()", actual: hint);
        }

        [Test]
        public async Task UnrecoverableFailure_ReportsWhatIsDoneAndWhatIsLeft_WithoutRetrying()
        {
            SimulatedOrchestrationClock clock = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    await StreamAsync(clock: clock, request: request, seconds: 10, token: token);
                    SimulateCall(request: request, tool: "execute_lua", arguments: "{\"code\":\"track()\"}",
                        result: "{\"ok\":true}");
                    return new LlmCompletionResult
                    {
                        Ok = false, ErrorCode = LlmErrorCode.InvalidRequest, Error = "the request was refused"
                    };
                }
            };
            SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Script a mini-karting race");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Failed,
                maxSeconds: 100, because: "the refused request fails the task");

            SubAgentMemberSnapshot member = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count, message: "A refusal is not retried.");
            StringAssert.Contains(expected: "InvalidRequest", actual: member.LastError);
            StringAssert.Contains(expected: "Done before it stopped: 1 tool call done (1 world change)",
                actual: member.LastError);
            StringAssert.Contains(expected: "Not done: the rest of the task", actual: member.LastError);
        }

        [Test]
        public async Task StatusLine_ShowsTheStepToolCallsElapsedTimeAndTheRunningTool()
        {
            SimulatedOrchestrationClock clock = new();
            TaskCompletionSource<bool> release = new(creationOptions: TaskCreationOptions.None);
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    for (int i = 0; i < 2; i++)
                    {
                        await StreamAsync(clock: clock, request: request, seconds: 60, token: token);
                        SimulateCall(request: request, tool: "execute_lua", arguments: "{\"i\":" + i + "}",
                            result: "{\"ok\":true}");
                    }

                    IToolCallJournal journal = ToolCallJournalScope.Current;
                    journal.CallStarted(call: new ToolCallJournalCall(traceId: request.TraceId, callId: "c-last",
                        toolName: "manage_mods", canonicalArguments: "{}", isMutating: true));
                    await release.Task;
                    return SubAgentTestSupport.Answer(content: "done");
                }
            };
            SubAgentTeam team = Team(runner: runner, clock: clock);
            team.Start(subAgentId: "scripter", task: "Script a mini-karting race");
            await clock.RunUntilAsync(condition: () => team.Snapshot()[index: 0].RunningTool.Length > 0,
                maxSeconds: 1000, because: "the last call runs");

            string line = OrchestrationStatusText.FormatTeamLine(team: team.Snapshot());
            release.SetResult(result: true);

            Assert.AreEqual(expected: "scripter-1 working: 2 tool calls, 2m 0s, running manage_mods", actual: line);
        }

        [Test]
        public async Task Limits_ChangeAtRuntime_AndApplyFromTheNextStep()
        {
            SimulatedOrchestrationClock clock = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    if (request.Hint.Contains(value: "previous step stopped"))
                        return SubAgentTestSupport.Answer(content: "continued");

                    await StreamAsync(clock: clock, request: request, seconds: 20, token: token);
                    await clock.DelayAsync(milliseconds: 400000, cancellationToken: token);
                    return SubAgentTestSupport.Answer(content: "slow but whole");
                }
            };
            OrchestratorModeOptions options = new() { SubAgentStallTimeoutSeconds = 0f };
            SubAgentTeam team = Team(runner: runner, clock: clock, options: options);

            team.Start(subAgentId: "scripter", task: "first");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 1000, because: "with the stall timeout off a silent step is not cut");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);

            options.SubAgentStallTimeoutSeconds = 60f;
            team.Send(agent: Agent, message: "second");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 1000, because: "with it on the silent step is cut and continued");
            Assert.AreEqual(expected: 3, actual: runner.Requests.Count, message: "Turn two was cut once and continued.");

            options.SubAgentStallTimeoutSeconds = 0f;
            team.Send(agent: Agent, message: "third");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 1000, because: "off again");
            Assert.AreEqual(expected: 4, actual: runner.Requests.Count, message: "Turn three ran as one step.");
            Assert.AreEqual(expected: "slow but whole", actual: team.Snapshot()[index: 0].LastAnswer);
        }

        [Test]
        public async Task StepBudget_IsOffWithANegativeValue_AndAnOptionOverridesTheDefinition()
        {
            SimulatedOrchestrationClock clock = new();
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    runs++;
                    int parts = request.Hint.Contains(value: "previous step stopped") ? 1 : 4;
                    for (int part = 1; part <= parts; part++)
                    {
                        await StreamAsync(clock: clock, request: request, seconds: 100, token: token);
                        SimulateCall(request: request, tool: "execute_lua",
                            arguments: "{\"part\":" + part + ",\"turn\":" + runs + "}",
                            result: "{\"ok\":true}");
                    }

                    return SubAgentTestSupport.Answer(content: "four parts");
                }
            };
            OrchestratorModeOptions options = new() { SubAgentStepTimeBudgetSeconds = -1f };
            SubAgentTeam team = Team(runner: runner, clock: clock, options: options);

            team.Start(subAgentId: "scripter", task: "first");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "no step budget");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count, message: "400 s in one step without a budget.");

            options.SubAgentStepTimeBudgetSeconds = 150f;
            team.Send(agent: Agent, message: "again");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "with a 150 s budget");
            Assert.AreEqual(expected: 3, actual: runner.Requests.Count, message: "Split once at 200 s.");
        }

        [Test]
        public async Task PlanStyleDelegation_ThatKeepsReportingProgress_OutlivesItsDeadline()
        {
            SimulatedOrchestrationClock clock = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    await StreamAsync(clock: clock, request: request, seconds: 100, token: token);
                    return SubAgentTestSupport.Answer(content: "walls");
                }
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: null, marshaler: clock,
                SubAgentTestSupport.Builder(deadline: TimeSpan.FromSeconds(value: 30)));
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            Task<SubAgentDelegationResult> running = SubAgentTestSupport.Delegate(session: session, task: "A");
            await clock.RunUntilAsync(condition: () => running.IsCompleted, maxSeconds: 500,
                because: "the delegation ends");
            SubAgentDelegationResult result = await running;

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.GreaterOrEqual(arg1: clock.Elapsed, arg2: 100d);
        }

        [Test]
        public async Task RepeatedUnchangedReadsEventuallyPauseTheTask()
        {
            SimulatedOrchestrationClock clock = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    while (true)
                    {
                        await clock.DelayAsync(milliseconds: 1000, cancellationToken: token);
                        IToolCallJournal journal = ToolCallJournalScope.Current;
                        ToolCallJournalCall call = new(traceId: request.TraceId, callId: Guid.NewGuid().ToString(),
                            toolName: "read_skill", canonicalArguments: "{}", isMutating: false);
                        journal.CallStarted(call: call);
                        journal.CallFinished(call: call, resultText: "same skill", succeeded: true);
                    }
                }
            };
            using SubAgentTeam team = Team(runner: runner, clock: clock, options: new OrchestratorModeOptions
                { SubAgentStepTimeBudgetSeconds = 3, MaxSubAgentAutoContinues = 2 });
            team.Start(subAgentId: "scripter", task: "make progress");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Paused,
                maxSeconds: 30, because: "the repeated read adds no new information");
            StringAssert.Contains(expected: "no progress", actual: team.Snapshot()[index: 0].LastError);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task AnUnresponsiveRunnerCannotKeepTheAdmissionSlot(bool stall)
        {
            SimulatedOrchestrationClock clock = new();
            TaskCompletionSource<LlmCompletionResult> abandoned = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, token) => request.Hint.Contains(value: "unresponsive")
                    ? abandoned.Task
                    : Task.FromResult(result: SubAgentTestSupport.Answer(content: "admitted"))
            };
            using SubAgentTeam team = Team(runner: runner, clock: clock, options: new OrchestratorModeOptions
                { MaxParallelSubAgents = 1, MaxSubAgentAutoContinues = 0, SubAgentStallTimeoutSeconds = 2 });
            SubAgentControlResult first = team.Start(subAgentId: "scripter", task: "unresponsive");
            SubAgentControlResult second = team.Start(subAgentId: "scripter", task: "successor");
            if (!stall) team.Stop(agent: first.Agent);
            try
            {
                await clock.RunUntilAsync(condition: () => team.Read(agent: second.Agent).State == SubAgentMemberState.Finished,
                    maxSeconds: 10, because: "the successor receives the slot");
                Assert.IsFalse(condition: abandoned.Task.IsCompleted);
            }
            finally
            {
                abandoned.TrySetResult(result: SubAgentTestSupport.Answer(content: "late"));
            }
        }

        [Test]
        public async Task RaisingPlanParallelLimitAdmitsAnAlreadyWaitingDelegation()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorModeOptions options = new() { MaxParallelSubAgents = 1 };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: options,
                marshaler: null, SubAgentTestSupport.Builder());
            session.BeginPlan(goal: "build", parent: SubAgentTestSupport.Parent());
            Task<SubAgentDelegationResult> first = SubAgentTestSupport.Delegate(session: session, task: "first");
            Task<SubAgentDelegationResult> second = SubAgentTestSupport.Delegate(session: session, task: "second");
            try
            {
                Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
                options.MaxParallelSubAgents = 0;
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                    runner.Requests.Count == 2));
            }
            finally
            {
                session.Dispose();
                await Task.WhenAll(first, second);
            }
        }

        [Test]
        public async Task PlanDelegationReachesTheThirteenthToolRoundByDefault()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, token) => Task.FromResult(result: SubAgentTestSupport.Answer(
                    content: request.MaxToolCallRoundtrips == 0 || request.MaxToolCallRoundtrips >= 13
                        ? "thirteen edits applied"
                        : "summarized early"))
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: null, marshaler: null,
                new SubAgentDefinition(id: "builder", roleId: "Builder", description: "Builds.",
                    allowedToolNames: new[] { "execute_lua" }));
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "do thirteen edits");
            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: 0, actual: runner.Requests[index: 0].MaxToolCallRoundtrips);
        }

        [Test]
        public void MissingOutcome_ContinuesSameMember_AndFinishesAfterOneClarification()
        {
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: ++runs == 1
                    ? SubAgentTestSupport.ModelReply(content: "DONE: I only read the docs")
                    : SubAgentTestSupport.Answer(content: "Installed and checked the mod"))
            };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock());

            Assert.IsTrue(condition: team.Start(subAgentId: "scripter", task: "Install and check a mod").Ok);

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            AiTaskRequest first = runner.Requests[index: 0];
            AiTaskRequest continued = runner.Requests[index: 1];
            CollectionAssert.AreEqual(expected: first.AgentMemberPath, actual: continued.AgentMemberPath);
            StringAssert.DoesNotContain(expected: "DONE:", actual: first.RequestSystemInstructions);
            Assert.AreEqual(expected: first.RequestSystemInstructions, actual: continued.RequestSystemInstructions);
            StringAssert.StartsWith(expected: first.Hint, actual: continued.Hint);
            StringAssert.Contains(expected: "I only read the docs", actual: continued.Hint);
            StringAssert.Contains(expected: "Call finish_task", actual: continued.Hint);
            SubAgentMemberSnapshot member = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: member.State);
            Assert.AreEqual(expected: 1, actual: member.Turns);
            Assert.AreEqual(expected: "Installed and checked the mod", actual: member.LastAnswer);
            Assert.That(actual: team.TakeNotices(), expression: Has.Count.EqualTo(expected: 1));
        }

        [TestCase(false, 0, 3)]
        [TestCase(true, 0, 3)]
        [TestCase(false, 3, 6)]
        public void IncompleteSteps_UseTheNoProgressCap_AndHandOffAsNotDone(
            bool plainText, int progressAtRun, int expectedRuns)
        {
            string remaining = plainText ? "I only read the docs." : "Install the airplane";
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, _) =>
                {
                    if (++runs == progressAtRun)
                        SimulateCall(request: request, tool: "execute_lua", arguments: "{}", result: "ok");
                    return Task.FromResult(result: plainText ? SubAgentTestSupport.ModelReply(content: remaining) :
                        SubAgentTestSupport.Incomplete(remaining: remaining));
                }
            };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(),
                options: new OrchestratorModeOptions { MaxSubAgentAutoContinues = 2 });
            List<SubAgentMemberState> states = new();
            team.Changed += () => states.Add(item: State(team: team));

            team.Start(subAgentId: "scripter", task: "Install the airplane");

            Assert.AreEqual(expected: expectedRuns, actual: runner.Requests.Count);
            StringAssert.Contains(expected: remaining, actual: runner.Requests[index: expectedRuns - 1].Hint);
            StringAssert.DoesNotContain(expected: "Call finish_task", actual: runner.Requests[index: 2].Hint,
                message: "Only the first unmarked reply gets the outcome clarification.");
            CollectionAssert.DoesNotContain(collection: states, actual: SubAgentMemberState.Finished);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
            SubAgentControlResult read = team.Read(agent: Agent);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: read.State);
            StringAssert.Contains(expected: "stopped without finishing: " + remaining, actual: read.Output);
            IReadOnlyList<SubAgentNotice> notices = team.TakeNotices();
            Assert.That(actual: notices, expression: Has.Count.EqualTo(expected: 1));
            Assert.IsFalse(condition: notices[index: 0].Ok);
            string news = SubAgentTeam.FormatWakeText(notices: notices);
            StringAssert.Contains(expected: "task t1 (scripter-1): not finished:", actual: news);
            StringAssert.Contains(expected: "Continue with agent_send and task_id t1", actual: news);
            StringAssert.Contains(expected: "record done_by_lead", actual: news);
        }

        [TestCase("")]
        [TestCase("**NOT DONE:** ")]
        public void BlockedTask_HoldsAlreadyQueuedWork_AndReportsTheExactPlayerAction(string marker)
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock());
            SubAgentControlResult start = team.Start(subAgentId: "scripter", task: "Verify flight");
            Assert.IsTrue(condition: team.Send(agent: Agent, message: "Also verify landing.").Ok);

            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Incomplete(
                remaining: marker + "Press E to board, then hold W to test thrust.",
                report: marker + "The plane is parked.", blockedBy: marker + "needs the player"));

            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            SubAgentMemberSnapshot paused = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: paused.State);
            Assert.AreEqual(expected: "needs the player", actual: paused.BlockedBy);
            string news = SubAgentTeam.FormatNews(notices: team.TakeNotices());
            StringAssert.Contains(expected: "task " + start.TaskId + " (" + Agent + "): not finished:", actual: news);
            StringAssert.Contains(expected: "Press E to board, then hold W to test thrust.", actual: news);
            StringAssert.Contains(expected: "The plane is parked.", actual: news);
            StringAssert.DoesNotContain(expected: "DONE:", actual: news);
            StringAssert.Contains(expected: "Continue only after it is resolved", actual: news);

            Assert.IsTrue(condition: team.Send(agent: Agent, message: "The player boarded and tested thrust.").Ok);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            StringAssert.Contains(expected: "Also verify landing.", actual: runner.Requests[index: 1].Hint);
            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "Flight and landing verified."));
            Assert.AreEqual(expected: start.TaskId, actual: team.Snapshot()[index: 0].TaskId);
        }

        [TestCase("Market", "Build a food stall")]
        [TestCase("Ignition", "  CHECK\nTHE FUSE ")]
        public async Task MatchingPausedStartReturnsItsTaskIdAndOnlyExplicitSendContinues(string label, string task)
        {
            const string followUp = "Add the ignition controls";
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, _) =>
                {
                    if (++runs == 2)
                        return Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Check the fuse"));
                    if (runs > 2)
                        return Task.FromResult(result: SubAgentTestSupport.Answer(content: "Work completed"));

                    SimulateCall(request: request, tool: "execute_lua", arguments: "{}", result: "Launch pad built");
                    return Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Mount the ignition"));
                }
            };
            SubAgentRegistry registry = new(definitions: new[] { SubAgentTestSupport.Scripter() });
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(),
                options: new OrchestratorModeOptions { MaxSubAgentAutoContinues = 0 });
            AgentStartTool start = new(team: team, registry: registry);
            JObject first = JObject.Parse(json: await start.ExecuteAsync(subagent: "scripter", task: "Build launch pad",
                label: "Festival Fireworks"));
            Assert.AreEqual(expected: Agent, actual: (string)first[key: "agent"]);
            string taskId = (string)first[key: "task_id"];
            Assert.AreEqual(expected: "t1", actual: taskId);
            StringAssert.Contains(expected: "task " + taskId + " (" + Agent + ")",
                actual: first[key: "news"].ToString());
            SubAgentMemberSnapshot paused = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: paused.State);

            JObject next = JObject.Parse(json: await start.ExecuteAsync(subagent: "scripter", task: followUp,
                label: "  FESTIVAL\t FIREWORKS "));

            Assert.IsFalse(condition: (bool)next[key: "ok"]);
            Assert.AreEqual(expected: "task_busy", actual: (string)next[key: "error"]);
            Assert.AreEqual(expected: taskId, actual: (string)next[key: "task_id"]);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.That(actual: team.Snapshot(), expression: Has.Count.EqualTo(expected: 1));
            Assert.AreEqual(expected: paused.LatestSeq, actual: team.Snapshot()[index: 0].LatestSeq);

            AgentSendTool send = new(team: team);
            JObject continued = JObject.Parse(json: await send.ExecuteTaskAsync(task_id: taskId, message: followUp));
            Assert.IsTrue(condition: (bool)continued[key: "ok"]);
            Assert.AreEqual(expected: taskId, actual: (string)continued[key: "task_id"]);
            Assert.AreEqual(expected: 2, actual: team.Snapshot()[index: 0].Turns);
            Assert.Greater(arg1: team.Snapshot()[index: 0].LatestSeq, arg2: paused.LatestSeq);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
            string resumed = runner.Requests[index: 1].Hint;
            StringAssert.Contains(expected: "Build launch pad", actual: resumed);
            StringAssert.Contains(expected: "Launch pad built", actual: resumed);
            StringAssert.Contains(expected: "New message from the lead:\n" + followUp, actual: resumed);
            CollectionAssert.AreEqual(expected: runner.Requests[index: 0].AgentMemberPath,
                actual: runner.Requests[index: 1].AgentMemberPath);

            JObject unrelated = JObject.Parse(json: await start.ExecuteAsync(subagent: "scripter",
                task: task, label: label));
            Assert.AreEqual(expected: "scripter-2", actual: (string)unrelated[key: "agent"]);
            Assert.AreEqual(expected: "t2", actual: (string)unrelated[key: "task_id"]);
            Assert.That(actual: team.Snapshot(), expression: Has.Count.EqualTo(expected: 2));
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: team.Snapshot()[index: 0].State);
        }

        [Test]
        public async Task MatchingPausedStartReturnsTheFirstOfTwoExistingCandidates()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(),
                options: new OrchestratorModeOptions { MaxSubAgentAutoContinues = 0, MaxParallelSubAgents = 2 });
            SubAgentControlResult first = team.Start(subAgentId: "scripter", task: "First layout", label: "Fireworks");
            team.Start(subAgentId: "scripter", task: "Second layout", label: "Fireworks");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => runner.Held.Count == 2));
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Incomplete(remaining: "First layout unfinished"));
            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Incomplete(remaining: "Second layout unfinished"));
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                team.Snapshot()[index: 0].State == SubAgentMemberState.Paused &&
                team.Snapshot()[index: 1].State == SubAgentMemberState.Paused));

            SubAgentControlResult refused = team.Start(subAgentId: "scripter", task: "Third layout", label: "Fireworks");

            Assert.IsFalse(condition: refused.Ok);
            Assert.AreEqual(expected: SubAgentErrorCode.TaskBusy, actual: refused.ErrorCode);
            Assert.AreEqual(expected: first.TaskId, actual: refused.TaskId);
            Assert.AreEqual(expected: 2, actual: runner.Held.Count);
            Assert.AreEqual(expected: 1, actual: team.Snapshot()[index: 0].Turns);
            Assert.AreEqual(expected: 1, actual: team.Snapshot()[index: 1].Turns);
        }

        [TestCase("DONE: The mod is installed", "The mod is installed")]
        [TestCase("\uFEFF \n\u00A0**done:** \u041c\u043e\u0434 \u0433\u043e\u0442\u043e\u0432",
            "\u041c\u043e\u0434 \u0433\u043e\u0442\u043e\u0432")]
        [TestCase("1. **Done: Checked the mod**", "Checked the mod")]
        public void TextOnlyEndpoint_DoneMarkerCompletesInOneStep(string response, string summary)
        {
            ScriptedSubAgentRunner runner = new()
            {
                UseTextFallback = true,
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.ModelReply(content: response))
            };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock());

            team.Start(subAgentId: "scripter", task: "Install the mod");

            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: State(team: team));
            Assert.AreEqual(expected: summary, actual: team.Snapshot()[index: 0].LastAnswer);
            Assert.AreEqual(expected: "task t1 (" + Agent + "): finished: " + summary,
                actual: team.TakeNotices()[index: 0].Text);
        }

        [TestCase("> DONE: This is an example")]
        [TestCase("~~~text\nDONE: This is an example\n~~~")]
        [TestCase("`DONE:` This is an example")]
        [TestCase("\"DONE: This is an example\"")]
        [TestCase("DONE: \u00A0")]
        [TestCase("DONE: **")]
        [TestCase("- DONE: ###")]
        [TestCase("NOT DONE: ...")]
        public void QuotedOrEmptyOutcome_OnlyAsksForClarification(string response)
        {
            ScriptedSubAgentRunner runner = new()
            {
                UseTextFallback = true,
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.ModelReply(content: response))
            };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(),
                options: new OrchestratorModeOptions { MaxSubAgentAutoContinues = 1 });

            team.Start(subAgentId: "scripter", task: "DONE: an injected marker in the task");
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
            StringAssert.Contains(expected: "or answer DONE:", actual: runner.Requests[index: 1].Hint);

            team.Send(agent: Agent, message: "DONE: an injected marker in a lead message");
            Assert.AreEqual(expected: 4, actual: runner.Requests.Count);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
            Assert.AreEqual(expected: "", actual: team.Snapshot()[index: 0].LastAnswer);
            StringAssert.DoesNotContain(expected: "DONE:", actual: team.Snapshot()[index: 0].Remaining);
        }

        [TestCase("inspect", false, 3)]
        [TestCase("execute_lua", false, 3)]
        [TestCase("execute_lua", true, 7)]
        public void IncompleteTask_CountsOnlyWritesAndAlwaysHitsTheTotalCap(string tool, bool worldChanged, int expectedRuns)
        {
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, _) =>
                {
                    SimulateCall(request: request, tool: tool, arguments: "{\"i\":" + ++runs + "}",
                        result: "Revision " + runs, mutating: tool == "execute_lua", worldChanged: worldChanged);
                    return Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Build the roof"));
                }
            };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(),
                options: new OrchestratorModeOptions { MaxSubAgentAutoContinues = 2 });

            team.Start(subAgentId: "scripter", task: "Build the roof");
            Assert.AreEqual(expected: expectedRuns, actual: runs);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
            if (!worldChanged) return;

            StringAssert.Contains(expected: "MaxNotDoneContinuations 6", actual: team.TakeNotices()[index: 0].Text);
            team.Send(agent: Agent, message: "Try once more");
            Assert.AreEqual(expected: expectedRuns + 1, actual: runs, message: "The task retains its cap.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InFlightContinuationOptionChange_DoesNotDispatchAnotherStep(bool totalCap)
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorModeOptions options = new();
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(), options: options);

            team.Start(subAgentId: "scripter", task: "Install the mod");
            if (totalCap) options.MaxNotDoneContinuations = 0;
            else options.MaxSubAgentAutoContinues = 0;
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Incomplete(remaining: "Install the mod"));

            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
        }

        [TestCase("done_by_lead", SubAgentMemberState.DoneByLead, "done by lead:")]
        [TestCase("abandoned", SubAgentMemberState.Abandoned, "abandoned:")]
        public async Task TeamStopReason_ExplicitlyClosesTheUnfinishedTask(
            string reason, SubAgentMemberState state, string label)
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Add roof"))
            };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(),
                options: new OrchestratorModeOptions { MaxNotDoneContinuations = 0 });
            SubAgentControlResult started = team.Start(subAgentId: "scripter", task: "Add roof");
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
            for (int i = 0; i < 2; i++)
            {
                Assert.IsTrue(condition: team.SendTask(taskId: started.TaskId, message: "Keep building").Ok);
                Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
            }
            Assert.AreEqual(expected: 3, actual: runner.Requests.Count);
            List<CancellationToken> jobStopTokens = new();
            foreach (AiTaskRequest request in runner.Requests)
            {
                CancellationToken token = request.ToolJobStopToken.GetValueOrDefault();
                Assert.IsTrue(condition: token.CanBeCanceled);
                Assert.IsFalse(condition: token.IsCancellationRequested);
                jobStopTokens.Add(item: token);
            }

            AgentStopTool stop = new(team: team);
            JObject result = JObject.Parse(json: await stop.ExecuteTaskAsync(task_id: started.TaskId, reason: reason));

            Assert.AreEqual(expected: started.TaskId, actual: (string)result[key: "task_id"]);
            Assert.AreEqual(expected: SubAgentErrorCode.TaskClosed,
                actual: team.SendTask(taskId: started.TaskId, message: "Keep building").ErrorCode);
            foreach (CancellationToken token in jobStopTokens) Assert.IsTrue(condition: token.IsCancellationRequested);
            Assert.AreEqual(expected: state, actual: State(team: team));
            Assert.AreEqual(expected: 0, actual: team.PendingNotices);
            StringAssert.StartsWith(expected: label,
                actual: OrchestrationStatusText.DescribeMember(member: team.Snapshot()[index: 0]));
            StringAssert.Contains(expected: label, actual: OrchestrationStatusText.FormatTeamLine(team: team.Snapshot()));
        }

        [Test]
        public void ContinuationRechecksOptionsAfterAnnouncingTheNextStep()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Add roof"))
            };
            OrchestratorModeOptions options = new();
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(), options: options);
            team.Changed += () =>
            {
                if (team.Snapshot().Count > 0 && team.Snapshot()[index: 0].IsContinuing)
                    options.MaxSubAgentAutoContinues = 0;
            };

            team.Start(subAgentId: "scripter", task: "Add roof");

            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
        }

        [Test]
        public void IncompleteContinuation_FollowsRuntimeSwitchOffOnOff()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Install the mod"))
            };
            OrchestratorModeOptions options = new() { MaxSubAgentAutoContinues = 0 };
            using SubAgentTeam team = Team(runner: runner, clock: new SimulatedOrchestrationClock(), options: options);

            team.Start(subAgentId: "scripter", task: "Install the mod");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
            StringAssert.Contains(expected: "automatic continuation is off", actual: team.Snapshot()[index: 0].LastError);

            options.MaxSubAgentAutoContinues = 1;
            team.Send(agent: Agent, message: "Finish the install");
            Assert.AreEqual(expected: 3, actual: runner.Requests.Count);
            StringAssert.Contains(expected: "Install the mod", actual: runner.Requests[index: 2].Hint);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));

            options.MaxSubAgentAutoContinues = 0;
            team.Send(agent: Agent, message: "Try again");
            Assert.AreEqual(expected: 4, actual: runner.Requests.Count);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: State(team: team));
        }

        internal static SubAgentTeam Team(
            ScriptedSubAgentRunner runner,
            SimulatedOrchestrationClock clock,
            OrchestratorModeOptions options = null,
            SubAgentDefinition definition = null,
            ISubAgentWorldHistory worldHistory = null)
        {
            return new SubAgentTeam(id: "conversation-1", options: options ?? new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[] { definition ?? SubAgentTestSupport.Scripter() }),
                runner: runner, asyncMarshaler: clock, worldHistory: worldHistory);
        }

        private sealed class StartingHistory : ISubAgentWorldHistory
        {
            public string GetStartContext() => "Recent world changes:\nA saved build";
            public IReadOnlyList<SubAgentWorldChange> GetRunChanges(AgentSessionMember member, string traceId) =>
                Array.Empty<SubAgentWorldChange>();
        }

        internal static SubAgentMemberState State(SubAgentTeam team)
        {
            return team.Snapshot()[index: 0].State;
        }

        /// <summary>Healthy streaming: a chunk every 10 simulated seconds, each one a progress report.</summary>
        internal static async Task StreamAsync(SimulatedOrchestrationClock clock, AiTaskRequest request, int seconds,
            CancellationToken token)
        {
            for (int elapsed = 0; elapsed < seconds; elapsed += 10)
            {
                await clock.DelayAsync(milliseconds: Math.Min(val1: 10, val2: seconds - elapsed) * 1000,
                    cancellationToken: token);
                request.Progress?.Report();
            }
        }

        [Test]
        public void AnOpenTaskKeepsReceiptsAfter4200Changes()
        {
            SubAgentTaskJournal journal = new();
            journal.BeginStep(step: 1);
            ToolCallJournalCall repeated = null;
            for (int i = 0; i < 4300; i++)
            {
                ToolCallJournalCall call = new(traceId: "first", callId: i.ToString(), toolName: "execute_lua",
                    canonicalArguments: "{part:" + i + "}", isMutating: true);
                if (i == 10) repeated = call;
                journal.CallStarted(call: call);
                journal.CallFinished(call: call, resultText: "applied", succeeded: true);
            }

            Assert.AreEqual(expected: SubAgentTaskJournal.MaxRecords, actual: journal.Records.Count);
            journal.BeginStep(step: 2);
            Assert.IsTrue(condition: journal.TryReplay(call: repeated, resultText: out string text));
            StringAssert.Contains(expected: "already applied", actual: text);
        }

        [Test]
        public void LongResults_ReplayWhole_AndTheRecapNamesWhatItLeftOut()
        {
            SubAgentTaskJournal journal = new();
            journal.BeginStep(step: 1);
            string changeResult = new string(c: 'c', count: 600) + " change-tail";
            string readResult = new string(c: 'r', count: 600) + " read-tail";
            ToolCallJournalCall change = new(traceId: "first", callId: "w", toolName: "manage_mods",
                canonicalArguments: "{\"mod\":\"" + new string(c: 'a', count: 300) + "\"}", isMutating: true);
            ToolCallJournalCall read = new(traceId: "first", callId: "r", toolName: "read_file",
                canonicalArguments: "{\"path\":\"x\"}", isMutating: false);
            journal.CallStarted(call: change);
            journal.CallFinished(call: change, resultText: changeResult, succeeded: true);
            journal.CallStarted(call: read);
            journal.CallFinished(call: read, resultText: readResult, succeeded: true);

            journal.BeginStep(step: 2);
            Assert.IsTrue(condition: journal.TryReplay(call: change, resultText: out string replay));
            StringAssert.Contains(expected: "change-tail", actual: replay,
                message: "a replay hands back the whole earlier result in place of the call");

            string recap = journal.DescribeForContinuation(maxChars: 8000);
            StringAssert.Contains(expected: "chars; repeat this read-only call for the whole answer]", actual: recap);
            StringAssert.Contains(expected: "...[+", actual: recap);
            Assert.IsFalse(condition: recap.Contains(value: "read-tail"), message: "the recap stays a preview");
            StringAssert.Contains(expected: new string(c: 'a', count: 300), actual: recap,
                message: "a change's arguments are its replay key and are shown whole");
            StringAssert.Contains(expected: "repeat this exact call to read the whole earlier result", actual: recap);
        }

        [Test]
        public void RetainedChangeResults_StayWithinTheBudget_AndAnEvictedReplaySaysSo()
        {
            SubAgentTaskJournal journal = new() { RetainedChangeResultChars = 60_000 };
            journal.BeginStep(step: 1);
            List<ToolCallJournalCall> calls = new();
            for (int i = 0; i < 200; i++)
            {
                ToolCallJournalCall call = new(traceId: "first", callId: i.ToString(), toolName: "execute_lua",
                    canonicalArguments: "{part:" + i + "}", isMutating: true);
                calls.Add(item: call);
                journal.CallStarted(call: call);
                journal.CallFinished(call: call, resultText: new string(c: 'r', count: 600) + " tail-" + i,
                    succeeded: true);
                Assert.LessOrEqual(arg1: journal.RetainedChangeResultCharsInUse, arg2: 60_000L);
            }

            journal.BeginStep(step: 2);
            Assert.IsTrue(condition: journal.TryReplay(call: calls[index: 0], resultText: out string oldest));
            StringAssert.Contains(expected: "evicted from the task journal", actual: oldest);
            Assert.IsFalse(condition: oldest.Contains(value: "tail-0"));
            Assert.IsTrue(condition: journal.TryReplay(call: calls[index: 199], resultText: out string newest));
            StringAssert.Contains(expected: "tail-199", actual: newest, message: "the newest result is still whole");

            journal.RetainedChangeResultChars = 0;
            ToolCallJournalCall big = new(traceId: "first", callId: "big", toolName: "execute_lua",
                canonicalArguments: "{part:big}", isMutating: true);
            journal.CallStarted(call: big);
            journal.CallFinished(call: big, resultText: new string(c: 'b', count: 5000) + " big-tail", succeeded: true);
            journal.BeginStep(step: 3);
            Assert.IsTrue(condition: journal.TryReplay(call: big, resultText: out string unbounded));
            StringAssert.Contains(expected: "big-tail", actual: unbounded, message: "0 removes the bound at runtime");
        }

        [Test]
        public void DroppedChangesAndFailures_DoNotKeepTheirCallsOrArguments()
        {
            SubAgentTaskJournal journal = new();
            journal.BeginStep(step: 1);
            List<WeakReference> early = RecordWideCalls(journal: journal, count: 300, argumentChars: 20_000);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            // WHY: the first PinnedHeadRecords records are live by design; the dropped ones follow them.
            int alive = 0;
            for (int i = SubAgentTaskJournal.PinnedHeadRecords; i < 100; i++)
                if (early[index: i].IsAlive) alive++;
            Assert.AreEqual(expected: 0, actual: alive,
                message: "a dropped change or failure keeps a hash and a preview, never its call or arguments");
            Assert.Less(arg1: journal.RetainedChangeResultCharsInUse,
                arg2: (long)SubAgentTaskJournal.MaxRecords * 20_100 + 300L * 400,
                message: "only the live records' arguments are held whole");
        }

        [Test]
        public void TenThousandChanges_KeepTheJournalWithinItsBudget()
        {
            const int budget = 20_000;
            SubAgentTaskJournal journal = new() { RetainedChangeResultChars = budget };
            journal.BeginStep(step: 1);
            ToolCallJournalCall newest = null;
            for (int i = 0; i < 10_000; i++)
            {
                newest = new ToolCallJournalCall(traceId: "first", callId: i.ToString(), toolName: "execute_lua",
                    canonicalArguments: "{part:" + i + "}", isMutating: true);
                journal.CallStarted(call: newest);
                journal.CallFinished(call: newest, resultText: "placed part " + i, succeeded: true);
                if (i % 500 == 0)
                    Assert.LessOrEqual(arg1: journal.RetainedChangeResultCharsInUse, arg2: (long)budget,
                        message: "after change " + i);
            }

            Assert.LessOrEqual(arg1: journal.RetainedChangeResultCharsInUse, arg2: (long)budget);
            journal.BeginStep(step: 2);
            Assert.IsTrue(condition: journal.TryReplay(call: newest, resultText: out string replay),
                message: "a recent change is still answered from the journal");
            StringAssert.Contains(expected: "placed part 9999", actual: replay);
        }

        [Test]
        public void Recap_ThreeLongChanges_KeepThePinnedFirstLineAndEveryLineWithinItsCap()
        {
            SubAgentTaskJournal journal = new();
            journal.BeginStep(step: 1);
            for (int i = 0; i < 3; i++)
            {
                ToolCallJournalCall wide = new(traceId: "first", callId: "w" + i, toolName: "manage_mods",
                    canonicalArguments: "{\"source\":\"" + i + new string(c: 'x', count: 2500) + "\"}", isMutating: true);
                journal.CallStarted(call: wide);
                journal.CallFinished(call: wide, resultText: "saved mod " + i, succeeded: true);
            }

            string recap = journal.DescribeForContinuation(maxChars: 2000);

            Assert.LessOrEqual(arg1: recap.Length, arg2: 2000);
            StringAssert.StartsWith(expected: "1. manage_mods", actual: recap, message: "the pinned first line stays");
            for (int i = 0; i < 3; i++)
                StringAssert.Contains(expected: "saved mod " + i, actual: recap, message: "line " + (i + 1));
            foreach (string line in recap.Split('\n'))
                Assert.LessOrEqual(arg1: line.Length, arg2: 2000 / 3 - 1, message: "the omission note counts inside the cap");
        }

        [Test]
        public void Recap_AChangeLongerThanItsLine_IsPreviewed_AndEarlierLinesStay()
        {
            SubAgentTaskJournal journal = new();
            journal.BeginStep(step: 1);
            for (int i = 0; i < 3; i++)
            {
                ToolCallJournalCall small = new(traceId: "first", callId: "s" + i, toolName: "manage_mods",
                    canonicalArguments: "{\"mod\":\"m" + i + "\"}", isMutating: true);
                journal.CallStarted(call: small);
                journal.CallFinished(call: small, resultText: "saved m" + i, succeeded: true);
            }

            ToolCallJournalCall wide = new(traceId: "first", callId: "w", toolName: "manage_mods",
                canonicalArguments: "{\"source\":\"" + new string(c: 'x', count: 2500) + "\"}", isMutating: true);
            journal.CallStarted(call: wide);
            journal.CallFinished(call: wide, resultText: "saved the wide mod", succeeded: true);

            string recap = journal.DescribeForContinuation(maxChars: 2000);

            Assert.LessOrEqual(arg1: recap.Length, arg2: 2000);
            StringAssert.Contains(expected: "4. manage_mods", actual: recap, message: "the long change keeps its line");
            StringAssert.Contains(expected: "...[+", actual: recap);
            for (int i = 0; i < 3; i++)
                StringAssert.Contains(expected: "saved m" + i, actual: recap, message: "earlier line " + i + " stays");
            Assert.IsFalse(condition: recap.Contains(value: new string(c: 'x', count: 2500)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static List<WeakReference> RecordWideCalls(SubAgentTaskJournal journal, int count, int argumentChars)
        {
            List<WeakReference> calls = new();
            for (int i = 0; i < count; i++)
            {
                ToolCallJournalCall call = new(traceId: "first", callId: i.ToString(), toolName: "execute_lua",
                    canonicalArguments: "{\"code\":\"" + i + new string(c: 'a', count: argumentChars) + "\"}",
                    isMutating: true);
                journal.CallStarted(call: call);
                journal.CallFinished(call: call, resultText: "done " + i, succeeded: i % 2 == 0);
                calls.Add(item: new WeakReference(target: call));
            }

            return calls;
        }

        private static void SimulateCall(AiTaskRequest request, string tool, string arguments, string result,
            bool mutating = true, bool worldChanged = true)
        {
            IToolCallJournal journal = ToolCallJournalScope.Current;
            Assert.IsNotNull(anObject: journal, message: "A member's step runs inside its task journal.");
            ToolCallJournalCall call = new(traceId: request.TraceId, callId: Guid.NewGuid().ToString(), toolName: tool,
                canonicalArguments: arguments, isMutating: mutating);
            journal.CallStarted(call: call);
            using IDisposable scope = ToolCallJournalScope.EnterCall(call: call);
            if (worldChanged && mutating) ToolCallJournalScope.ReportWorldChange();
            journal.CallFinished(call: call, resultText: result, succeeded: true);
        }
    }
}
