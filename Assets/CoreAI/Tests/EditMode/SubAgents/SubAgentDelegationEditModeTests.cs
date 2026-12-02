using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// The delegate tool body with scripted sub-agent runners: context isolation, no nested delegation,
    /// parallelism and budget caps, the result as the tool result, deadlines and the cancellation fan-out.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentDelegationEditModeTests
    {
        [Test]
        public void OriginalOrchestrationSignaturesStillBindToMethodGroups()
        {
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            Func<string, SubAgentControlResult> stop = session.Team.Stop;
            Func<string, CancellationToken, Task<string>> stopTool = new AgentStopTool(team: session.Team).ExecuteAsync;
            Func<string, CancellationToken, Task<string>> declare = session.DeclareTool.ExecuteAsync;

            Assert.AreEqual(expected: 1, actual: stop.Method.GetParameters().Length);
            Assert.AreEqual(expected: 2, actual: stopTool.Method.GetParameters().Length);
            Assert.AreEqual(expected: 2, actual: declare.Method.GetParameters().Length);
        }

        [TestCase("", OrchestrationPlanState.Incomplete, PlanTaskState.Incomplete)]
        [TestCase("done_by_lead", OrchestrationPlanState.Completed, PlanTaskState.DoneByLead)]
        [TestCase("abandoned", OrchestrationPlanState.Incomplete, PlanTaskState.Abandoned)]
        public async Task LeadProseCannotCloseAnIncompleteTask_AndFailedRetryKeepsIt(
            string resolution, OrchestrationPlanState planState, PlanTaskState taskState)
        {
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: ++runs == 1
                    ? SubAgentTestSupport.Incomplete(remaining: "Finish the walls")
                    : new LlmCompletionResult { Ok = false, Error = "Provider refused the retry" })
            };
            using OrchestratorSessionRegistry sessions = new(
                options: new OrchestratorModeOptions { Enabled = true, Style = OrchestrationStyle.Plan },
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner);
            OrchestratorChatDriver driver = new(sessions: sessions);
            OrchestratorSession session = sessions.GetOrCreate(conversationKey: "outcome");
            AiTaskRequest request = new() { RoleId = "Agent", SourceTag = "Chat", ConversationId = "outcome",
                Hint = "Build walls" };

            IReadOnlyList<string> unfinishedRows = Array.Empty<string>();
            request.ReportUnfinishedWork = rows => unfinishedRows = rows;
            string reply = await driver.RunAsync(request: request, runLead: async (_, token) =>
            {
                SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session,
                    task: "Build walls", taskId: "walls", cancellationToken: token);
                Assert.IsFalse(condition: first.Done);
                SubAgentDelegationResult retry = await SubAgentTestSupport.Delegate(session: session,
                    task: "Finish the walls", taskId: "walls", cancellationToken: token);
                Assert.IsFalse(condition: retry.Done);
                PlanTaskSnapshot unfinished = session.Current.Plan.Tasks[index: 0];
                Assert.AreEqual(expected: PlanTaskState.Incomplete, actual: unfinished.State);
                Assert.AreEqual(expected: "Finish the walls", actual: unfinished.ResultSummary);
                if (resolution.Length > 0)
                {
                    object result = await session.DeclareTool.CreateAIFunction().InvokeAsync(
                        arguments: new AIFunctionArguments
                        {
                            [key: "task_id"] = "walls", [key: "resolution"] = resolution
                        }, cancellationToken: token);
                    Assert.IsTrue(condition: (bool)JObject.Parse(json: SubAgentTestSupport.AsText(raw: result))["ok"]);
                }

                return "The walls are built.";
            }, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: "The walls are built.", actual: reply);
            CollectionAssert.AreEqual(expected: resolution.Length == 0
                ? new[] { "builder: not finished: Finish the walls" }
                : Array.Empty<string>(), actual: unfinishedRows);
            Assert.AreEqual(expected: planState, actual: session.Current.Plan.State);
            Assert.AreEqual(expected: taskState, actual: session.Current.Plan.Tasks[index: 0].State);
            StringAssert.StartsWith(expected: resolution == "done_by_lead" ? "done " : "not done ",
                actual: OrchestrationStatusText.FormatLine(status: session.Current));
        }

        [TestCase("NOT DONE: Install the airplane", "Install the airplane", 5, 1)]
        [TestCase("  **not done**: \u0423\u0441\u0442\u0430\u043d\u043e\u0432\u0438\u0442\u044c \u043c\u043e\u0434",
            "\u0423\u0441\u0442\u0430\u043d\u043e\u0432\u0438\u0442\u044c \u043c\u043e\u0434", 5, 1)]
        [TestCase("I only read the docs", "I only read the docs", 5, 2)]
        [TestCase("I only read the docs", "I only read the docs", 0, 1)]
        [TestCase("DONE: **", "(the worker gave no description)", 5, 2)]
        [TestCase("- DONE: ###", "(the worker gave no description)", 5, 2)]
        [TestCase("NOT DONE: ...", "(the worker gave no description)", 5, 2)]
        [TestCase("DONE: NOT DONE: Fit the fuse", "Fit the fuse", 5, 1)]
        [TestCase("DONE: **NOT DONE:** Fit the fuse", "Fit the fuse", 5, 1)]
        [TestCase("DONE: DONE:", "(the worker gave no description)", 5, 2)]
        [TestCase("DONE: DONE: Fitted the fuse", "Fitted the fuse", 5, 2)]
        public async Task PlanDelegation_ExposesUnfinishedWorkToTheLead(
            string response, string remaining, int maxAutoContinues, int expectedRuns)
        {
            ScriptedSubAgentRunner runner = new()
            {
                UseTextFallback = true,
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.ModelReply(content: response, totalTokens: 7))
            };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentAutoContinues = maxAutoContinues });
            OrchestrationPlan plan = session.BeginPlan(goal: "Install the airplane", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Install the airplane");

            Assert.AreEqual(expected: expectedRuns, actual: runner.Requests.Count);
            Assert.IsFalse(condition: result.Ok);
            Assert.IsFalse(condition: result.Done);
            Assert.AreEqual(expected: remaining, actual: result.Remaining);
            Assert.AreEqual(expected: SubAgentErrorCode.TaskIncomplete, actual: result.ErrorCode);
            Assert.AreEqual(expected: PlanTaskState.Incomplete, actual: plan.Snapshot().Tasks[index: 0].State);
            Assert.AreEqual(expected: expectedRuns * 7, actual: result.TotalTokens);
            JObject wire = JObject.Parse(json: result.ToToolResultJson());
            Assert.AreEqual(expected: false, actual: (bool)wire[key: "done"]);
            Assert.AreEqual(expected: remaining, actual: (string)wire[key: "remaining"]);
            StringAssert.Contains(expected: "done_by_lead", actual: (string)wire[key: "message"]);
        }

        [TestCase("id")]
        [TestCase("label")]
        [TestCase("later_plan")]
        [TestCase("failed_retry")]
        public async Task PlanRetryCarriesThePreviousReportAndToolWork(string retry)
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, _) =>
                {
                    bool first = request.Hint.StartsWith(value: "Build the fireworks", comparisonType: StringComparison.Ordinal);
                    bool failed = request.Hint.StartsWith(value: "Wire the ignition", comparisonType: StringComparison.Ordinal);
                    if (!first && !failed)
                        return Task.FromResult(result: SubAgentTestSupport.Answer(content: "Work completed"));

                    IToolCallJournal journal = ToolCallJournalScope.Current;
                    ToolCallJournalCall call = new(traceId: request.TraceId, callId: "build",
                        toolName: "build_part", canonicalArguments: "{}", isMutating: true);
                    journal.CallStarted(call: call);
                    journal.CallFinished(call: call, resultText: first ? "Launch pad anchored" : "Ignition wires placed",
                        succeeded: true);
                    if (first)
                        return Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Mount the fuse"));
                    return Task.FromResult(result: new LlmCompletionResult { Ok = false, Error = "Provider ended the turn" });
                }
            };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan firstPlan = session.BeginPlan(goal: "Fireworks", parent: SubAgentTestSupport.Parent());
            SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session,
                task: "Build the fireworks", taskId: "fireworks", context: "Use blue casing");
            Assert.IsFalse(condition: first.Done);

            if (retry == "later_plan")
            {
                session.CompletePlan(outcome: OrchestrationPlanState.Completed);
                session.BeginPlan(goal: "Prepare the market", parent: SubAgentTestSupport.Parent());
                await SubAgentTestSupport.Delegate(session: session, task: "Build the food stall");
                StringAssert.DoesNotContain(expected: "Launch pad anchored", actual: runner.Requests[index: 1].Hint);
                session.CompletePlan(outcome: OrchestrationPlanState.Completed);
                session.BeginPlan(goal: "Finish setup", parent: SubAgentTestSupport.Parent());
            }
            if (retry == "failed_retry")
            {
                SubAgentDelegationResult failed = await SubAgentTestSupport.Delegate(session: session,
                    task: "Wire the ignition", taskId: first.TaskId);
                Assert.IsFalse(condition: failed.Done);
                Assert.AreEqual(expected: PlanTaskState.Incomplete, actual: firstPlan.Snapshot().Tasks[index: 0].State);
            }

            if (retry == "label")
            {
                SubAgentDelegationResult conflict = await SubAgentTestSupport.Delegate(session: session,
                    task: "  BUILD\tTHE FIREWORKS ");
                Assert.AreEqual(expected: SubAgentErrorCode.TaskBusy, actual: conflict.ErrorCode);
                Assert.AreEqual(expected: first.TaskId, actual: conflict.TaskId);
                Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            }

            SubAgentDelegationResult completed = await SubAgentTestSupport.Delegate(session: session,
                task: "Mount the fuse", taskId: first.TaskId);

            Assert.IsTrue(condition: completed.Done);
            Assert.AreEqual(expected: first.TaskId, actual: completed.TaskId);
            string hint = runner.Requests[index: runner.Requests.Count - 1].Hint;
            StringAssert.Contains(expected: "Last reported remaining work: Mount the fuse", actual: hint);
            StringAssert.Contains(expected: "Use blue casing", actual: hint);
            StringAssert.Contains(expected: "Launch pad anchored", actual: hint);
            if (retry == "failed_retry") StringAssert.Contains(expected: "Ignition wires placed", actual: hint);
            StringAssert.Contains(expected: "with its previous work",
                actual: (string)JObject.Parse(json: completed.ToToolResultJson())[key: "message"]);
            if (retry != "later_plan")
            {
                Assert.AreEqual(expected: first.TaskId, actual: completed.TaskId);
                Assert.That(actual: firstPlan.Snapshot().Tasks, expression: Has.Count.EqualTo(expected: 1));
            }
        }

        [Test]
        public async Task LaterPlanCanCloseTheRetainedTaskById()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Finish the walls"))
            };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "Build", parent: SubAgentTestSupport.Parent());
            SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");
            session.CompletePlan(outcome: OrchestrationPlanState.Completed);
            OrchestrationPlan next = session.BeginPlan(goal: "Close the task", parent: SubAgentTestSupport.Parent());

            object result = await session.DeclareTool.CreateAIFunction().InvokeAsync(arguments: new AIFunctionArguments
            {
                [key: "task_id"] = first.TaskId, [key: "resolution"] = "done_by_lead"
            });
            Assert.IsTrue(condition: (bool)JObject.Parse(json: SubAgentTestSupport.AsText(raw: result))["ok"]);
            IReadOnlyList<PlanTaskSnapshot> tasks = next.Snapshot().Tasks;
            Assert.That(actual: tasks, expression: Has.Count.EqualTo(expected: 1));
            PlanTaskSnapshot task = tasks[index: 0];
            Assert.AreEqual(expected: first.TaskId, actual: task.Id);
            Assert.AreEqual(expected: PlanTaskState.DoneByLead, actual: task.State);
            SubAgentDelegationResult refused = await SubAgentTestSupport.Delegate(session: session,
                task: "Reopen", taskId: first.TaskId);
            Assert.AreEqual(expected: SubAgentErrorCode.TaskClosed, actual: refused.ErrorCode);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
        }

        [Test]
        public async Task BlockedPlanTask_ReturnsTheExactBlockerAndWillNotAllocateAnAlias()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Incomplete(
                    remaining: "Add the Seat API before verifying boarding.", report: "Parked the plane.",
                    blockedBy: "missing API"))
            };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "Verify boarding", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Verify boarding");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            JObject wire = JObject.Parse(json: result.ToToolResultJson());
            Assert.AreEqual(expected: "missing API", actual: wire.Value<string>(key: "blocked_by"));
            Assert.AreEqual(expected: "Add the Seat API before verifying boarding.",
                actual: wire.Value<string>(key: "remaining"));
            Assert.AreEqual(expected: "Parked the plane.", actual: wire.Value<string>(key: "report"));

            SubAgentDelegationResult conflict = await SubAgentTestSupport.Delegate(session: session, task: "Verify boarding",
                taskId: "another");
            Assert.AreEqual(expected: SubAgentErrorCode.TaskBusy, actual: conflict.ErrorCode);
            Assert.AreEqual(expected: result.TaskId, actual: conflict.TaskId);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);

            SubAgentDelegationResult distinct = await SubAgentTestSupport.Delegate(session: session,
                task: "Add the Seat API before verifying boarding.");
            Assert.That(actual: distinct.TaskId, expression: Is.Not.EqualTo(expected: result.TaskId));
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
        }

        [Test]
        public async Task PlanDelegation_UnmarkedReplyCanConfirmDoneAfterOneClarification()
        {
            int runs = 0;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: ++runs == 1
                    ? SubAgentTestSupport.ModelReply(content: "I only read the docs")
                    : SubAgentTestSupport.Answer(content: "Installed the mod"))
            };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan plan = session.BeginPlan(goal: "Install the mod", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Install the mod");

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            AiTaskRequest first = runner.Requests[index: 0];
            AiTaskRequest second = runner.Requests[index: 1];
            CollectionAssert.AreEqual(expected: first.AgentMemberPath, actual: second.AgentMemberPath);
            StringAssert.StartsWith(expected: first.Hint, actual: second.Hint);
            StringAssert.Contains(expected: "Call finish_task", actual: second.Hint);
            Assert.IsTrue(condition: result.Done);
            Assert.AreEqual(expected: "Installed the mod", actual: result.Content);
            Assert.AreEqual(expected: 1, actual: plan.Snapshot().Tasks[index: 0].Attempts);
        }

        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY: the scripted runs complete inline; without a context their continuations run on the completing
        /// call, so an assertion right after a completion sees the next run already started.
        /// </summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        [Test]
        public async Task SubAgentRequest_CarriesOnlyTheTaskAndThePassedContext()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "make me a survival game PARENT-GOAL-MARKER", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result =
                await SubAgentTestSupport.Delegate(session: session, task: "Build four walls",
                    context: "Origin is 0,0,0");

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            AiTaskRequest captured = runner.Requests[index: 0];
            Assert.AreEqual(
                expected: "Build four walls\n\n" + SubAgentRequestFactory.ContextHeading + "\nOrigin is 0,0,0",
                actual: captured.Hint);
            string everythingSent = captured.Hint + captured.SystemPrompt + captured.RequestSystemInstructions;
            StringAssert.DoesNotContain(expected: "PARENT-GOAL-MARKER", actual: everythingSent,
                message: "The plan goal is the lead's conversation; a sub-agent only sees what the lead passes.");
            Assert.IsNull(anObject: captured.Attachments);
            Assert.AreEqual(expected: "", actual: captured.SystemPrompt);
            Assert.AreEqual(expected: "Report what you built.", actual: captured.RequestSystemInstructions);
            StringAssert.DoesNotContain(expected: "DONE:", actual: captured.RequestSystemInstructions);
            Assert.AreEqual(expected: "Builder", actual: captured.RoleId);
            Assert.AreEqual(expected: "fast", actual: captured.RoutingProfileId);
            Assert.AreEqual(expected: SubAgentRequestFactory.SourceTag, actual: captured.SourceTag);
            Assert.AreEqual(expected: 512, actual: captured.MaxOutputTokens);
            Assert.AreEqual(expected: 6, actual: captured.MaxToolCallRoundtrips);
            Assert.IsNull(anObject: captured.AllowedToolNames,
                message: "the role's tools are offered; the allowlist decides at call time");
            CollectionAssert.AreEquivalent(expected: new[] { "world_command" },
                actual: ((SubAgentToolCallGate)captured.ToolCallGate).CallableToolNames);
            Assert.IsTrue(condition: captured.ActorContext.HasValue);
            Assert.AreEqual(expected: SubAgentTestSupport.ActorId, actual: captured.ActorContext.Value.ActorId);
            Assert.AreEqual(expected: 3, actual: captured.Priority);
            StringAssert.StartsWith(expected: SubAgentTestSupport.LeadTrace + ".sub.", actual: captured.TraceId);
            Assert.AreNotEqual(expected: SubAgentTestSupport.LeadScope, actual: captured.CancellationScope);
        }

        [Test]
        public async Task SecondSubAgent_DoesNotSeeTheFirstResult_UnlessTheLeadPassesIt()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (task, ct) =>
                    Task.FromResult(result: SubAgentTestSupport.Answer(content: "FIRST-RESULT-MARKER"))
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            await SubAgentTestSupport.Delegate(session: session, task: "Build walls");
            await SubAgentTestSupport.Delegate(session: session, task: "Script a door", subAgent: "scripter");
            await SubAgentTestSupport.Delegate(session: session, task: "Script a gate", subAgent: "scripter",
                context: "The walls report: FIRST-RESULT-MARKER");

            StringAssert.DoesNotContain(expected: "FIRST-RESULT-MARKER", actual: runner.Requests[index: 1].Hint);
            StringAssert.Contains(expected: "FIRST-RESULT-MARKER", actual: runner.Requests[index: 2].Hint,
                message: "Context the lead chooses to pass is the one way a fact crosses between sub-agents.");
        }

        [Test]
        public async Task EveryRun_GetsItsOwnTraceAndCancellationScope()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            await SubAgentTestSupport.Delegate(session: session, task: "one");
            await SubAgentTestSupport.Delegate(session: session, task: "two");
            await SubAgentTestSupport.Delegate(session: session, task: "one again", taskId: "t1");

            HashSet<string> traces = new();
            HashSet<string> scopes = new();
            foreach (AiTaskRequest request in runner.Requests)
            {
                Assert.IsTrue(condition: traces.Add(item: request.TraceId),
                    message: "A retried task must not reuse a trace id.");
                Assert.IsTrue(condition: scopes.Add(item: request.CancellationScope),
                    message: "A shared scope is latest-wins in the queue and would cancel a sibling.");
                Assert.AreNotEqual(expected: SubAgentTestSupport.LeadScope, actual: request.CancellationScope);
            }
        }

        [Test]
        public async Task SubAgentCallingDelegate_IsRefused_AndNoSecondRunStarts()
        {
            OrchestratorSession session = null;
            SubAgentDelegationResult nested = null;
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (task, ct) =>
            {
                nested = await SubAgentTestSupport.Delegate(session: session, task: "delegate further",
                    cancellationToken: ct);
                return SubAgentTestSupport.Answer(content: "done myself");
            };
            session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult outer = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.IsTrue(condition: outer.Ok, message: outer.Message);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count,
                message: "The nested call must never reach the runner.");
            Assert.IsNotNull(anObject: nested);
            Assert.AreEqual(expected: SubAgentErrorCode.NestedDelegation, actual: nested.ErrorCode);
            StringAssert.Contains(expected: "\"error\":\"nested_delegation_refused\"",
                actual: nested.ToToolResultJson());
        }

        [Test]
        public async Task SubAgentCallingTheDelegateFunction_IsRefusedThroughTheToolBinding()
        {
            OrchestratorSession session = null;
            string nestedJson = null;
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (task, ct) =>
            {
                AIFunction function = session.DelegateTool.CreateAIFunction();
                object raw = await function.InvokeAsync(
                    arguments: new AIFunctionArguments
                        { [key: "subagent"] = "builder", [key: "task"] = "delegate further" }, cancellationToken: ct);
                nestedJson = SubAgentTestSupport.AsText(raw: raw);
                return SubAgentTestSupport.Answer(content: "done myself");
            };
            session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult outer = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.IsTrue(condition: outer.Ok, message: outer.Message);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            JObject parsed = JObject.Parse(json: nestedJson);
            Assert.AreEqual(expected: false, actual: (bool)parsed[propertyName: "ok"]);
            Assert.AreEqual(expected: "nested_delegation_refused", actual: (string)parsed[propertyName: "error"]);
        }

        [Test]
        public async Task Lead_SequentialDelegations_AreNotMistakenForNesting()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session, task: "one");
            SubAgentDelegationResult second = await SubAgentTestSupport.Delegate(session: session, task: "two");

            Assert.IsTrue(condition: first.Ok, message: first.Message);
            Assert.IsTrue(condition: second.Ok, message: second.Message);
            Assert.IsFalse(condition: session.Delegator.IsInsideSubAgentRun);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
        }

        [Test]
        public async Task OneSlot_RunsOneSubAgentAtATime_InCallOrder()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxParallelSubAgents = 1 });
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            Task<SubAgentDelegationResult> a = SubAgentTestSupport.Delegate(session: session, task: "A");
            Task<SubAgentDelegationResult> b = SubAgentTestSupport.Delegate(session: session, task: "B");
            Task<SubAgentDelegationResult> c = SubAgentTestSupport.Delegate(session: session, task: "C");

            Assert.AreEqual(expected: 1, actual: runner.Requests.Count,
                message: "A one-slot host sets parallelism 1.");
            OrchestrationPlanSnapshot snapshot = plan.Snapshot();
            Assert.AreEqual(expected: PlanTaskState.Running, actual: snapshot.Tasks[index: 0].State);
            Assert.AreEqual(expected: PlanTaskState.Waiting, actual: snapshot.Tasks[index: 1].State);
            Assert.AreEqual(expected: PlanTaskState.Waiting, actual: snapshot.Tasks[index: 2].State);

            runner.Held[index: 0].TrySetResult(result: SubAgentTestSupport.Answer(content: "a"));
            await a;
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => runner.Requests.Count == 2));
            Assert.AreEqual(expected: "B", actual: runner.Requests[index: 1].Hint);
            runner.Held[index: 1].TrySetResult(result: SubAgentTestSupport.Answer(content: "b"));
            await b;
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => runner.Requests.Count == 3));
            Assert.AreEqual(expected: "C", actual: runner.Requests[index: 2].Hint);
            runner.Held[index: 2].TrySetResult(result: SubAgentTestSupport.Answer(content: "c"));
            await c;

            Assert.AreEqual(expected: 1, actual: runner.MaxActive);
            Assert.AreEqual(expected: 3, actual: plan.Snapshot().CompletedTasks);
        }

        [Test]
        public async Task ParallelismTwo_RunsTwoSubAgentsAtOnce_AndNoMore()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxParallelSubAgents = 2 });
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            Task<SubAgentDelegationResult> a = SubAgentTestSupport.Delegate(session: session, task: "A");
            Task<SubAgentDelegationResult> b = SubAgentTestSupport.Delegate(session: session, task: "B");
            Task<SubAgentDelegationResult> c = SubAgentTestSupport.Delegate(session: session, task: "C");

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            runner.Held[index: 1].TrySetResult(result: SubAgentTestSupport.Answer(content: "b"));
            await b;
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => runner.Requests.Count == 3));
            runner.Held[index: 0].TrySetResult(result: SubAgentTestSupport.Answer(content: "a"));
            runner.Held[index: 2].TrySetResult(result: SubAgentTestSupport.Answer(content: "c"));
            await Task.WhenAll(a, c);

            Assert.AreEqual(expected: 2, actual: runner.MaxActive);
        }

        [Test]
        public async Task CallBudget_RefusesTheCallPastIt_WithATypedReason_AndThePlanReportsIt()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentCallsPerPlan = 2 });
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session, task: "one");
            SubAgentDelegationResult second = await SubAgentTestSupport.Delegate(session: session, task: "two");
            SubAgentDelegationResult third = await SubAgentTestSupport.Delegate(session: session, task: "three");
            SubAgentDelegationResult fourth = await SubAgentTestSupport.Delegate(session: session, task: "four");

            Assert.IsTrue(condition: first.Ok && second.Ok);
            Assert.AreEqual(expected: SubAgentErrorCode.CallBudgetExhausted, actual: third.ErrorCode);
            Assert.AreEqual(expected: SubAgentErrorCode.CallBudgetExhausted, actual: fourth.ErrorCode);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count,
                message: "A refused delegation never reaches the runner.");
            JObject json = JObject.Parse(json: third.ToToolResultJson());
            Assert.AreEqual(expected: false, actual: (bool)json[propertyName: "ok"]);
            Assert.AreEqual(expected: "call_budget_exhausted", actual: (string)json[propertyName: "error"]);
            OrchestrationPlanSnapshot snapshot = plan.Snapshot();
            Assert.AreEqual(expected: OrchestrationPlanState.BudgetExhausted, actual: snapshot.State);
            Assert.AreEqual(expected: SubAgentErrorCode.CallBudgetExhausted, actual: snapshot.ExhaustedBudget);
            StringAssert.StartsWith(expected: "budget exhausted (calls)",
                actual: OrchestrationStatusText.FormatLine(status: session.Current));
        }

        [Test]
        public async Task CallsWithinTheBudget_AreNotRefused()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentCallsPerPlan = 2 });
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session, task: "one");
            SubAgentDelegationResult second = await SubAgentTestSupport.Delegate(session: session, task: "two");

            Assert.IsTrue(condition: first.Ok && second.Ok);
            Assert.AreEqual(expected: OrchestrationPlanState.Running, actual: plan.State);
            Assert.AreEqual(expected: 2, actual: plan.Snapshot().Budget.CallsStarted);
        }

        [Test]
        public async Task TokenBudget_RefusesDispatchUntilPromptAndMaxOutputAreCovered()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (task, ct) =>
                    Task.FromResult(result: SubAgentTestSupport.Answer(content: "done", totalTokens: 4))
            };
            OrchestratorModeOptions options = new() { MaxTokensPerPlan = 5 };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: options);
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult refused = await SubAgentTestSupport.Delegate(session: session, task: "one");
            Assert.AreEqual(expected: SubAgentErrorCode.TokenBudgetExhausted, actual: refused.ErrorCode);
            StringAssert.Contains(expected: "token_budget_exhausted", actual: refused.ToToolResultJson());
            Assert.IsEmpty(collection: runner.Requests);

            options.MaxTokensPerPlan = 6;
            SubAgentDelegationResult admitted = await SubAgentTestSupport.Delegate(session: session, task: "two");
            Assert.IsTrue(condition: admitted.Ok, message: admitted.Message);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: 4, actual: plan.Snapshot().Budget.TokensUsed);
        }

        [Test]
        public async Task TokenBudget_NotReached_RefusesNothing()
        {
            ScriptedSubAgentRunner runner = new()
            {
                BudgetOutputLimit = 48,
                OnRun = (task, ct) =>
                    Task.FromResult(result: SubAgentTestSupport.Answer(content: "small", totalTokens: 40))
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxTokensPerPlan = 100 });
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session, task: "one");
            SubAgentDelegationResult second = await SubAgentTestSupport.Delegate(session: session, task: "two");

            Assert.IsTrue(condition: first.Ok && second.Ok);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
        }

        [Test]
        public async Task SharedTokenBudget_ChargesMissingUsageBeforeAnotherPlanStepDispatches()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxTokensPerPlan = 6, MaxParallelSubAgents = 2 });
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            Task<SubAgentDelegationResult> first = SubAgentTestSupport.Delegate(session: session, task: "one");
            Task<SubAgentDelegationResult> second = SubAgentTestSupport.Delegate(session: session, task: "two");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);

            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "done"));

            Assert.IsTrue(condition: (await first).Ok);
            Assert.AreEqual(expected: SubAgentErrorCode.TokenBudgetExhausted, actual: (await second).ErrorCode);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: 1, actual: plan.Snapshot().Budget.CallsWithoutUsage);
        }

        [Test]
        public async Task SharedTokenBudget_AllowsConcurrentStepsWhenBothReservationsFit()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true, BudgetPromptEstimate = 1, BudgetOutputLimit = 2 };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxTokensPerPlan = 8, MaxParallelSubAgents = 2 });
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            Task<SubAgentDelegationResult> sample = SubAgentTestSupport.Delegate(session: session, task: "sample");
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "done", totalTokens: 2));
            await sample;

            Task<SubAgentDelegationResult> first = SubAgentTestSupport.Delegate(session: session, task: "one");
            Task<SubAgentDelegationResult> second = SubAgentTestSupport.Delegate(session: session, task: "two");
            Assert.AreEqual(expected: 3, actual: runner.Requests.Count);
            Assert.AreEqual(expected: 2, actual: runner.MaxActive);

            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "done", totalTokens: 2));
            runner.Held[index: 2].SetResult(result: SubAgentTestSupport.Answer(content: "done", totalTokens: 2));
            await Task.WhenAll(tasks: new[] { first, second });
            Assert.AreEqual(expected: 6, actual: plan.Snapshot().Budget.TokensUsed);
        }

        [Test]
        public async Task TokenBudget_StopsTheNextToolRoundtripBeforeSendingIt()
        {
            // WHY captured: the refused roundtrip logs its error on purpose, which a Unity run treats as unexpected.
            using LogCapture log = new();
            const int outputCap = 64;
            PromptPrefixHarness harness = new(cacheStable: true, agentPrompt: true);
            OrchestratorModeOptions options = new() { MaxTokensPerPlan = int.MaxValue };
            harness.Transport.Reply = body =>
            {
                Assert.AreEqual(expected: outputCap, actual: body.Value<int>(key: "max_tokens"));
                options.MaxTokensPerPlan = Encoding.UTF8.GetByteCount(s: harness.Transport.Bodies[index: 0]) + outputCap;
                return harness.Transport.ToolCall(name: "get_stock", argumentsJson: "{\"item\":\"ore\"}");
            };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: harness.Orchestrator, options: options,
                definitions: new[] { new SubAgentDefinition(id: "builder", roleId: harness.CopyRoleId,
                    description: "Check stock.", allowedToolNames: new[] { "get_stock" }, maxOutputTokens: outputCap) });
            OrchestrationPlan plan = session.BeginPlan(goal: "Check stock", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Check the ore");

            Assert.AreEqual(expected: SubAgentErrorCode.TokenBudgetExhausted, actual: result.ErrorCode);
            Assert.AreEqual(expected: 1, actual: harness.Transport.Bodies.Count);
            Assert.AreEqual(expected: 110, actual: plan.Snapshot().Budget.TokensUsed);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void TokenBudget_ChargesAnUnreportedHttpAttemptBeforeRetry(bool streaming)
        {
            const int outputCap = 64;
            OrchestratorModeOptions settings = new() { MaxTokensPerPlan = int.MaxValue };
            OrchestrationBudgetLedger ledger = new(options: settings);
            SubAgentTokenBudget budget = ledger.BeginStep();
            CapturingTransport transport = new();
            transport.RespondAsync = (_, _) =>
            {
                settings.MaxTokensPerPlan = Encoding.UTF8.GetByteCount(s: transport.Bodies[index: 0]) + outputCap;
                return Task.FromResult(result: new OpenAiHttpPostResult { StatusCode = 429, BodyText = "Rate limit" });
            };
            using MeaiOpenAiChatClient provider = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "http://127.0.0.1:1234/v1", Model = "fixture-model", OverrideTemperature = false
            }, transport: transport, log: NullLog.Instance);
            Microsoft.Extensions.AI.ChatMessage[] messages = { new(role: ChatRole.User, content: "Check stock.") };
            ChatOptions options = new()
            {
                MaxOutputTokens = outputCap,
                AdditionalProperties = new AdditionalPropertiesDictionary { [SubAgentProviderBudget.MetadataKey] = budget }
            };

            LlmClientException error = Assert.ThrowsAsync<LlmClientException>(async () =>
            {
                if (streaming)
                {
                    await foreach (ChatResponseUpdate _ in provider.GetStreamingResponseAsync(chatMessages: messages,
                                       options: options)) { }
                }
                else await provider.GetResponseAsync(chatMessages: messages, options: options);
            });

            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: error.ErrorCode);
            Assert.AreEqual(expected: 1, actual: transport.Bodies.Count);
            Assert.IsTrue(condition: budget.MissingUsage);
            Assert.IsTrue(condition: ledger.IsTokenBudgetExhausted);
        }

        [Test]
        public async Task CancelledWhileWaiting_RefundsItsCall()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentCallsPerPlan = 2, MaxParallelSubAgents = 1 });
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            using CancellationTokenSource leadCall = new();

            Task<SubAgentDelegationResult> running = SubAgentTestSupport.Delegate(session: session, task: "A");
            Task<SubAgentDelegationResult> waiting =
                SubAgentTestSupport.Delegate(session: session, task: "B", cancellationToken: leadCall.Token);
            leadCall.Cancel();
            bool threwCancellation = false;
            try
            {
                await waiting;
            }
            catch (OperationCanceledException)
            {
                threwCancellation = true;
            }

            Assert.IsTrue(condition: threwCancellation,
                message: "A cancelled lead invocation surfaces as cancellation, not a result.");
            Assert.AreEqual(expected: 1, actual: plan.Snapshot().Budget.CallsStarted,
                message: "The call that never ran is refunded.");
            runner.Held[index: 0].TrySetResult(result: SubAgentTestSupport.Answer(content: "a"));
            await running;
            SubAgentDelegationResult third =
                await RunHeldAsync(runner: runner, () => SubAgentTestSupport.Delegate(session: session, task: "C"));
            Assert.IsTrue(condition: third.Ok, message: third.Message);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
        }

        [Test]
        public async Task Result_IsReturnedAsTheToolResult()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (task, ct) =>
                    Task.FromResult(
                        result: SubAgentTestSupport.Answer(content: "Built 4 walls at 0,0,0", totalTokens: 20))
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            AIFunction function = session.DelegateTool.CreateAIFunction();

            object raw = await function.InvokeAsync(arguments: new AIFunctionArguments
            {
                [key: "subagent"] = "builder",
                [key: "task"] = "Build walls",
                [key: "context"] = "origin 0,0,0"
            });

            string json = SubAgentTestSupport.AsText(raw: raw);
            JObject parsed = JObject.Parse(json: json);
            Assert.AreEqual(expected: true, actual: (bool)parsed[propertyName: "ok"]);
            Assert.AreEqual(expected: "Built 4 walls at 0,0,0", actual: (string)parsed[propertyName: "result"]);
            Assert.AreEqual(expected: "builder", actual: (string)parsed[propertyName: "subagent"]);
            Assert.AreEqual(expected: "t1", actual: (string)parsed[propertyName: "task_id"]);
            Assert.AreEqual(expected: false, actual: (bool)parsed[propertyName: "truncated"]);
            Assert.AreEqual(expected: "Build walls\n\n" + SubAgentRequestFactory.ContextHeading + "\norigin 0,0,0",
                actual: runner.Requests[index: 0].Hint);
#if COREAI_LLM
            Assert.IsTrue(condition: Infrastructure.Llm.ToolExecutionPolicy.IsToolResultSuccess(resultText: json));
#endif
        }

        [Test]
        public async Task FailedSubAgent_IsAFailedToolResult()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (task, ct) => Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = false,
                    Error = "backend down",
                    ErrorCode = LlmErrorCode.BackendUnavailable
                })
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: SubAgentErrorCode.SubAgentFailed, actual: result.ErrorCode);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: result.ProviderErrorCode);
            string json = result.ToToolResultJson();
            StringAssert.StartsWith(expected: "{\"ok\":false", actual: json,
                message: "ok comes first so a size cut never hides it.");
            StringAssert.Contains(expected: "backend down", actual: json);
            Assert.AreEqual(expected: PlanTaskState.Failed, actual: plan.Snapshot().Tasks[index: 0].State);
            Assert.AreEqual(expected: OrchestrationPlanState.Running, actual: plan.State,
                message: "One failed task does not end the plan.");
#if COREAI_LLM
            Assert.IsFalse(condition: Infrastructure.Llm.ToolExecutionPolicy.IsToolResultSuccess(resultText: json));
#endif
        }

        [Test]
        public async Task ThrowingSubAgent_IsAFailedToolResult()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (task, ct) =>
                    Task.FromException<LlmCompletionResult>(exception: new InvalidOperationException(message: "kaput"))
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.AreEqual(expected: SubAgentErrorCode.SubAgentFailed, actual: result.ErrorCode);
            StringAssert.Contains(expected: "kaput", actual: result.Message);
        }

        [Test]
        public async Task LongResult_IsClippedToTheDefinitionCap()
        {
            string answer = new(c: 'x', count: 500);
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (task, ct) => Task.FromResult(result: SubAgentTestSupport.Answer(content: answer))
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: null, marshaler: null,
                SubAgentTestSupport.Builder(maxResultChars: 60));
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.IsTrue(condition: result.Ok);
            Assert.IsTrue(condition: result.Truncated);
            Assert.LessOrEqual(arg1: result.Content.Length, arg2: 60);
            StringAssert.Contains(expected: "clipped", actual: result.Content);
            Assert.AreEqual(expected: true,
                actual: (bool)JObject.Parse(json: result.ToToolResultJson())[propertyName: "truncated"]);
        }

        [Test]
        public async Task ShortResult_IsNotClipped()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (task, ct) => Task.FromResult(result: SubAgentTestSupport.Answer(content: "short"))
            };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: null, marshaler: null,
                SubAgentTestSupport.Builder(maxResultChars: 60));
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.AreEqual(expected: "short", actual: result.Content);
            Assert.IsFalse(condition: result.Truncated);
        }

        [Test]
        public async Task DefaultDelegation_KeepsLongContextAndReportsWhole()
        {
            string report = new string(c: 'r', count: 4100) + " report tail";
            string context = new string(c: 'c', count: 4100) + " context tail";
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Answer(content: report))
            };
            OrchestratorModeOptions options = new();
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: options);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session, task: "Build walls",
                context: context);
            options.MaxContextChars = 40;
            await SubAgentTestSupport.Delegate(session: session, task: "Paint walls", context: context);
            options.MaxContextChars = 0;
            await SubAgentTestSupport.Delegate(session: session, task: "Inspect walls", context: context);

            Assert.AreEqual(expected: report, actual: first.Content);
            Assert.IsFalse(condition: first.Truncated);
            StringAssert.EndsWith(expected: context, actual: runner.Requests[index: 0].Hint);
            StringAssert.DoesNotContain(expected: "context tail", actual: runner.Requests[index: 1].Hint);
            StringAssert.EndsWith(expected: context, actual: runner.Requests[index: 2].Hint);
        }

        [Test]
        public async Task LongContext_IsClippedToTheOptionsCap()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxContextChars = 40 });
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            await SubAgentTestSupport.Delegate(session: session, task: "Build walls",
                context: new string(c: 'c', count: 400));

            string hint = runner.Requests[index: 0].Hint;
            string context = hint.Substring(startIndex: hint.IndexOf(value: SubAgentRequestFactory.ContextHeading,
                comparisonType: StringComparison.Ordinal) + SubAgentRequestFactory.ContextHeading.Length + 1);
            Assert.LessOrEqual(arg1: context.Length, arg2: 40);
            StringAssert.Contains(expected: "clipped", actual: context);
        }

        [Test]
        public async Task Stop_CancelsEveryInFlightRequest_AndTheWaitingOne_WithinOneSecond()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner,
                options: new OrchestratorModeOptions { MaxParallelSubAgents = 2 });
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            Task<SubAgentDelegationResult> a = SubAgentTestSupport.Delegate(session: session, task: "A");
            Task<SubAgentDelegationResult> b =
                SubAgentTestSupport.Delegate(session: session, task: "B", subAgent: "scripter");
            Task<SubAgentDelegationResult> c = SubAgentTestSupport.Delegate(session: session, task: "C");
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);

            bool stopped = session.Stop();

            Assert.IsTrue(condition: stopped);
            foreach (CancellationToken token in runner.Tokens)
                Assert.IsTrue(condition: token.IsCancellationRequested,
                    message: "Stop reaches every in-flight request at once.");

            Task all = Task.WhenAll(a, b, c);
            Task first = await Task.WhenAny(all, Task.Delay(delay: TimeSpan.FromSeconds(value: 1)));
            Assert.AreSame(expected: all, actual: first, message: "Every delegation ends within one second of Stop.");
            foreach (Task<SubAgentDelegationResult> delegation in new[] { a, b, c })
            {
                SubAgentDelegationResult result = await delegation;
                Assert.AreEqual(expected: SubAgentErrorCode.PlanCancelled, actual: result.ErrorCode);
            }

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count,
                message: "The waiting delegation never started.");
            OrchestrationPlanSnapshot snapshot = plan.Snapshot();
            Assert.AreEqual(expected: OrchestrationPlanState.Cancelled, actual: snapshot.State);
            Assert.AreEqual(expected: OrchestrationStopReason.PlayerStop, actual: snapshot.StopReason);
            Assert.IsNull(anObject: session.ActivePlan);
            Assert.AreEqual(expected: 0, actual: snapshot.Budget.CallsStarted - snapshot.Budget.CallsCompleted,
                message: "No reservation is left behind.");
            Assert.AreEqual(expected: "stopped 0/3",
                actual: OrchestrationStatusText.FormatLine(status: session.Current));
        }

        [Test]
        public async Task StopInOneConversation_LeavesAnotherConversationRunning()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            using OrchestratorSessionRegistry sessions = new(options: new OrchestratorModeOptions(),
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner);
            OrchestratorSession first = sessions.GetOrCreate(conversationKey: "chat-a");
            OrchestratorSession second = sessions.GetOrCreate(conversationKey: "chat-b");
            first.BeginPlan(goal: "goal a", parent: SubAgentTestSupport.Parent(trace: "trace-a", scope: "scope-a"));
            second.BeginPlan(goal: "goal b", parent: SubAgentTestSupport.Parent(trace: "trace-b", scope: "scope-b"));
            Task<SubAgentDelegationResult> a = SubAgentTestSupport.Delegate(session: first, task: "A");
            Task<SubAgentDelegationResult> b = SubAgentTestSupport.Delegate(session: second, task: "B");

            first.Stop();

            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested);
            Assert.IsFalse(condition: runner.Tokens[index: 1].IsCancellationRequested,
                message: "Two conversations never share a scope.");
            runner.Held[index: 1].TrySetResult(result: SubAgentTestSupport.Answer(content: "b"));
            Assert.IsTrue(condition: (await b).Ok);
            Assert.AreEqual(expected: SubAgentErrorCode.PlanCancelled, actual: (await a).ErrorCode);
            Assert.AreEqual(expected: OrchestrationPlanState.Running, actual: second.ActivePlan.State);
        }

        [Test]
        public async Task CompletePlan_StopsARunTheLeadLeftBehind()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            Task<SubAgentDelegationResult> orphan = SubAgentTestSupport.Delegate(session: session, task: "A");

            session.CompletePlan(outcome: OrchestrationPlanState.Completed);

            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: SubAgentErrorCode.PlanCancelled, actual: (await orphan).ErrorCode);
            Assert.AreEqual(expected: OrchestrationPlanState.Completed, actual: plan.State);
            Assert.AreEqual(expected: OrchestrationStopReason.PlanCompleted, actual: plan.Scope.StopReason);
        }

        [Test]
        public async Task LeadInvocationCancelled_RethrowsCancellation()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            using CancellationTokenSource leadCall = new();
            Task<SubAgentDelegationResult> running =
                SubAgentTestSupport.Delegate(session: session, task: "A", cancellationToken: leadCall.Token);

            leadCall.Cancel();
            bool threwCancellation = false;
            try
            {
                await running;
            }
            catch (OperationCanceledException)
            {
                threwCancellation = true;
            }

            Assert.IsTrue(condition: threwCancellation);
            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: PlanTaskState.Cancelled, actual: plan.Snapshot().Tasks[index: 0].State);
        }

        [Test]
        public async Task Deadline_EndsTheRunWithATypedReason_AndThePlanGoesOn()
        {
            ManualDelayMarshaler delays = new();
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: null, marshaler: delays,
                SubAgentTestSupport.Builder(deadline: TimeSpan.FromSeconds(value: 30)));
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            Task<SubAgentDelegationResult> running = SubAgentTestSupport.Delegate(session: session, task: "A");
            Assert.AreEqual(expected: 1, actual: delays.Delays.Count);
            Assert.AreEqual(expected: 30000, actual: delays.Delays[index: 0].Milliseconds);

            delays.ElapseAll();
            SubAgentDelegationResult result = await running;

            Assert.AreEqual(expected: SubAgentErrorCode.DeadlineExceeded, actual: result.ErrorCode);
            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: PlanTaskState.Failed, actual: plan.Snapshot().Tasks[index: 0].State);
            Assert.AreEqual(expected: OrchestrationPlanState.Running, actual: plan.State);
        }

        [Test]
        public async Task FinishedRun_ReleasesItsDeadline()
        {
            ManualDelayMarshaler delays = new();
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: null, marshaler: delays,
                SubAgentTestSupport.Builder(deadline: TimeSpan.FromSeconds(value: 30)));
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "A");
            delays.ElapseAll();

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.IsTrue(condition: delays.Delays[index: 0].Token.IsCancellationRequested,
                message: "The host delay is released, not left running.");
            Assert.IsFalse(condition: runner.Tokens[index: 0].IsCancellationRequested);
        }

        [Test]
        public async Task WithoutARunningPlan_DelegationIsRefused()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.AreEqual(expected: SubAgentErrorCode.PlanNotActive, actual: result.ErrorCode);
            Assert.AreEqual(expected: 0, actual: runner.Requests.Count);
        }

        [Test]
        public async Task UnknownSubAgent_IsRefused_NamingTheKnownOnes()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result =
                await SubAgentTestSupport.Delegate(session: session, task: "Build walls", subAgent: "painter");

            Assert.AreEqual(expected: SubAgentErrorCode.UnknownSubAgent, actual: result.ErrorCode);
            StringAssert.Contains(expected: "builder", actual: result.Message);
            StringAssert.Contains(expected: "scripter", actual: result.Message);
            Assert.AreEqual(expected: 0, actual: runner.Requests.Count);
        }

        [Test]
        public async Task BlankTask_IsRefusedAsInvalidArguments()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "  ");

            Assert.AreEqual(expected: SubAgentErrorCode.InvalidArguments, actual: result.ErrorCode);
            Assert.AreEqual(expected: 0, actual: runner.Requests.Count);
        }

        [Test]
        public async Task BusyTask_IsRefused_WhileItRuns()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            string walls = plan.DeclareTask(title: "walls", subAgentId: "builder");
            Task<SubAgentDelegationResult>
                running = SubAgentTestSupport.Delegate(session: session, task: "Build walls", taskId: walls);

            SubAgentDelegationResult again =
                await SubAgentTestSupport.Delegate(session: session, task: "Build walls", taskId: walls);

            Assert.AreEqual(expected: SubAgentErrorCode.TaskBusy, actual: again.ErrorCode);
            runner.Held[index: 0].TrySetResult(result: SubAgentTestSupport.Answer(content: "done"));
            Assert.IsTrue(condition: (await running).Ok);
            Assert.AreEqual(expected: 1, actual: plan.Snapshot().Tasks.Count,
                message: "The declared task was reused, not duplicated.");
        }

        [Test]
        public void DelegateTool_Contract_SuitsALongDelegation()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            DelegateTaskTool tool = session.DelegateTool;

            Assert.AreEqual(expected: DelegateTaskTool.DefaultName, actual: tool.Name);
            Assert.AreEqual(expected: 0, actual: tool.ToolTimeoutMsOverride,
                message: "The 30 s default tool budget would cut every delegation.");
            Assert.IsFalse(condition: tool.IsMutating,
                message: "Read-only, so the plan's parallelism decides, not the mutation chain.");
            Assert.IsTrue(condition: tool.AllowDuplicates);
            Assert.IsFalse(condition: tool.EndsTurn);
            StringAssert.Contains(expected: "- builder: Builds structures in the world.", actual: tool.Description);
            StringAssert.Contains(expected: "- scripter:", actual: tool.Description);
            JObject schema = JObject.Parse(json: tool.ParametersSchema);
            CollectionAssert.AreEquivalent(expected: new[] { "subagent", "task" },
                actual: schema[propertyName: "required"].ToObject<string[]>());
            StringAssert.Contains(expected: "\"task_id\"", actual: tool.ParametersSchema);
            Assert.AreEqual(expected: "delegate_task", actual: tool.CreateAIFunction().Name);
        }

        [Test]
        public void DelegateTool_Description_IsStableUntilTheRegistryChanges()
        {
            SubAgentRegistry registry = new(definitions: new[] { SubAgentTestSupport.Builder() });
            OrchestratorSession session = new(conversationId: "c", options: new OrchestratorModeOptions(),
                registry: registry,
                subAgentRunner: new ScriptedSubAgentRunner());
            string first = session.DelegateTool.Description;

            Assert.AreSame(expected: first, actual: session.DelegateTool.Description,
                message: "An unchanged registry reuses the same text.");
            registry.Register(definition: SubAgentTestSupport.Scripter());
            StringAssert.Contains(expected: "- scripter:", actual: session.DelegateTool.Description);
        }

        private static async Task<SubAgentDelegationResult> RunHeldAsync(
            ScriptedSubAgentRunner runner,
            Func<Task<SubAgentDelegationResult>> start)
        {
            int index = runner.Held.Count;
            Task<SubAgentDelegationResult> delegation = start();
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => runner.Held.Count > index));
            runner.Held[index: index].TrySetResult(result: SubAgentTestSupport.Answer(content: "ok"));
            return await delegation;
        }
    }
}
