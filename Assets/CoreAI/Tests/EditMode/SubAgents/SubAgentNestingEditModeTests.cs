using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// Sub-agents that start sub-agents (<see cref="OrchestratorModeOptions.MaxSubAgentDepth"/>): off by default (a
    /// sub-agent gets no team controls and pays nothing for them); with depth 2 a sub-agent starts its own, their
    /// reports go to it and its report to the lead; the depth, per-parent and total caps refuse with a message the
    /// model can act on; Stop cascades down; names stay unique; each step runs under its own owner id and journal;
    /// and the switch changes at runtime from the next step. Simulated clock, no real time.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentNestingEditModeTests
    {
        private const string Delegate = "[delegate]";
        private SynchronizationContext _previousSynchronizationContext;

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

        private static SubAgentDefinition AgentCopy()
        {
            return new SubAgentDefinition(id: "agent", roleId: BuiltInAgentRoleIds.Agent,
                description: "Does one whole job with the Lua tools.", allowedToolNames: new[] { "execute_lua" });
        }

        private static SubAgentTeam Team(ScriptedSubAgentRunner runner, OrchestratorModeOptions options)
        {
            SubAgentTeam team = new(id: "conversation-1", options: options,
                registry: new SubAgentRegistry(definitions: new[] { AgentCopy() }), runner: runner,
                asyncMarshaler: new SimulatedOrchestrationClock());
            team.SetLeadContext(parent: SubAgentTestSupport.Parent());
            return team;
        }

        private static T Tool<T>(AiTaskRequest request) where T : class, ILlmTool
        {
            return request.RequestTools?.OfType<T>().FirstOrDefault();
        }

        private static string[] Names(IReadOnlyList<SubAgentMemberSnapshot> members)
        {
            return members.Select(selector: member => member.Name).ToArray();
        }

        [Test]
        public async Task DepthOne_TheDefault_ASubAgentGetsTheLeadsControls_WhichRefuseWithTheReason()
        {
            string refusal = null;
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                refusal ??= await Tool<AgentStartTool>(request: request).ExecuteAsync(subagent: "agent", task: "more");
                return SubAgentTestSupport.Answer(content: "built it myself");
            };
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions());

            Assert.AreEqual(expected: 1, actual: new OrchestratorModeOptions().MaxSubAgentDepth);
            team.Start(subAgentId: "agent", task: Delegate + " build a house");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                team.Snapshot().All(predicate: member => member.IsIdle)));

            AiTaskRequest request = runner.Requests[index: 0];
            CollectionAssert.AreEquivalent(expected: new[]
                {
                    SubAgentTeamToolNames.Start, SubAgentTeamToolNames.Send, SubAgentTeamToolNames.Read,
                    SubAgentTeamToolNames.Stop, FinishTaskTool.ToolName
                }, actual: request.RequestTools.Select(selector: tool => tool.Name));
            Assert.IsNull(anObject: request.AllowedToolNames, message: "the role's whole tool list is offered");
            Assert.IsNull(anObject: request.ToolCallGate.Check(toolName: "execute_lua"));
            StringAssert.Contains(expected: "Nesting is off here (depth 1 of 1)", actual: refusal);
            StringAssert.Contains(expected: "Your position: depth 1 of 1", actual: request.RequestSystemInstructions);
            StringAssert.DoesNotContain(expected: "## Your sub-agents", actual: request.RequestSystemInstructions);
            Assert.AreEqual(expected: 1, actual: team.Snapshot().Count, message: "no sub-agent of its own started");
        }

        [Test]
        public void DepthOne_Reduced_ASubAgentGetsNoTeamControls_AndPaysNothingForThem()
        {
            ScriptedSubAgentRunner runner = new();
            SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { SubAgentToolSet = SubAgentToolSet.Reduced });

            team.Start(subAgentId: "agent", task: Delegate + " build a house");

            AiTaskRequest request = runner.Requests[index: 0];
            CollectionAssert.AreEqual(expected: new[] { FinishTaskTool.ToolName },
                actual: request.RequestTools.Select(selector: tool => tool.Name));
            CollectionAssert.AreEqual(expected: new[] { "execute_lua" }, actual: request.AllowedToolNames);
            StringAssert.DoesNotContain(expected: "## Your sub-agents", actual: request.RequestSystemInstructions ?? "");
        }

        [TestCase(0)]
        [TestCase(5)]
        public async Task DepthTwo_LeadToAToA1_EachReportGoesOneLevelUp(int autoContinues)
        {
            List<string> parentHints = new();
            AgentOwnerId? childOwner = null;
            string childRefusal = null;
            TaskCompletionSource<bool> finishChild = new(creationOptions: TaskCreationOptions.None);
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                AgentStartTool start = Tool<AgentStartTool>(request: request);
                if (request.Hint.Contains(value: "Your sub-agents reported"))
                {
                    parentHints.Add(item: request.Hint);
                    return SubAgentTestSupport.Answer(content: "house done with the foundation");
                }

                if (request.Hint.Contains(value: Delegate))
                {
                    parentHints.Add(item: request.Hint);
                    string started = await start.ExecuteAsync(subagent: "agent", task: "lay the foundation",
                        label: "foundation");
                    StringAssert.Contains(expected: "\"agent\":\"agent-2\"", actual: started);
                    return SubAgentTestSupport.Incomplete(remaining: "The child is laying the foundation");
                }

                childOwner = AgentOwnerContext.Current;
                childRefusal = await start.ExecuteAsync(subagent: "agent", task: "deeper");
                await finishChild.Task;
                return SubAgentTestSupport.Answer(content: "foundation laid");
            };
            // WHY one slot: with parallel requests the child can finish inside the parent's agent_start, and its report
            // then rides in that tool result instead of a second parent turn; this test follows the second-turn path.
            // WHY one slot: the unfinished parent must release it before the child can report.
            SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions
                {
                    MaxSubAgentDepth = 2, MaxParallelSubAgents = 1, MaxSubAgentAutoContinues = autoContinues
                });

            team.Start(subAgentId: "agent", task: Delegate + " build a house");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                team.Snapshot()[index: 0].State == SubAgentMemberState.Paused));
            finishChild.SetResult(result: true);
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                    parentHints.Count == 2 && team.Snapshot().All(predicate: member => member.IsIdle)),
                message: "hints " + parentHints.Count + ", child: " + childRefusal);
            StringAssert.Contains(expected: "depth 2 of 2, the deepest level", actual: childRefusal,
                message: "the deepest level keeps the controls and they refuse");

            IReadOnlyList<SubAgentNotice> notices = team.TakeNotices();
            Assert.IsNotEmpty(collection: notices);
            Assert.IsFalse(condition: notices[index: 0].Ok, message: "The parent paused while the child was working.");
            Assert.IsTrue(condition: notices.All(predicate: notice => notice.Agent == "agent-1"),
                message: "the child never reports to the lead");
            StringAssert.Contains(expected: "house done with the foundation",
                actual: notices[index: notices.Count - 1].Text, message: "the parent reports the whole job upward");
            StringAssert.Contains(expected: "task t2 (agent-2): finished: foundation laid", actual: parentHints[index: 1],
                message: "the parent's next turn carries its child's report");

            SubAgentMemberSnapshot child = team.Snapshot().Single(predicate: member => member.Name == "agent-2");
            Assert.AreEqual(expected: "agent-1", actual: child.ParentName);
            Assert.AreEqual(expected: 2, actual: child.Depth);
            Assert.AreEqual(expected: "agent-1/agent-2", actual: child.Path);
            Assert.AreEqual(expected: new AgentOwnerId(conversationKey: "conversation-1",
                memberPath: "agent-1/agent-2"), actual: childOwner);
            AiTaskRequest childRequest = runner.Requests.Single(predicate: request =>
                request.AgentMemberPath[request.AgentMemberPath.Count - 1] == "agent-2");
            Assert.AreEqual(expected: "conversation-1", actual: childRequest.ConversationId);
            CollectionAssert.AreEqual(expected: new[] { "agent-1", "agent-2" }, actual: childRequest.AgentMemberPath);
            AiTaskRequest parentRequest = runner.Requests[index: 0];
            Assert.IsNull(anObject: parentRequest.ToolCallGate.Check(toolName: SubAgentTeamToolNames.Start));
            StringAssert.Contains(expected: "## Your sub-agents", actual: parentRequest.RequestSystemInstructions);
        }

        [Test]
        public async Task Caps_DepthPerParentAndTotal_RefuseWithAMessageTheModelCanActOn()
        {
            List<string> results = new();
            OrchestratorModeOptions options = new()
            {
                MaxSubAgentDepth = 2, MaxSubAgentsPerSubAgent = 1, MaxTeamMembers = 3, MaxParallelSubAgents = 1
            };
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                AgentStartTool start = Tool<AgentStartTool>(request: request);
                if (start == null || !request.Hint.Contains(value: Delegate))
                {
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                    return SubAgentTestSupport.Answer(content: "never");
                }

                results.Add(item: await start.ExecuteAsync(subagent: "agent", task: "part one"));
                results.Add(item: await start.ExecuteAsync(subagent: "agent", task: "part two"));
                options.MaxSubAgentDepth = 1;
                results.Add(item: await start.ExecuteAsync(subagent: "agent", task: "part three"));
                return SubAgentTestSupport.Answer(content: "done");
            };
            SubAgentTeam team = Team(runner: runner, options: options);

            team.Start(subAgentId: "agent", task: Delegate + " the job");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => results.Count == 3));

            Assert.IsTrue(condition: JObject.Parse(json: results[index: 0]).Value<bool>(key: "ok"));
            JObject perParent = JObject.Parse(json: results[index: 1]);
            Assert.AreEqual(expected: "agent_limit_reached", actual: perParent.Value<string>(key: "error"));
            StringAssert.Contains(expected: "1 of 1 of your sub-agents are working: wait for one with agent_read",
                actual: perParent.Value<string>(key: "message"));
            JObject depth = JObject.Parse(json: results[index: 2]);
            Assert.AreEqual(expected: "nested_delegation_refused", actual: depth.Value<string>(key: "error"));
            StringAssert.Contains(expected: "do this part yourself", actual: depth.Value<string>(key: "message"));

            team.StopAll();
        }

        [Test]
        public async Task TheWholeTree_IsBoundByTheConversationsMemberLimit()
        {
            List<string> results = new();
            OrchestratorModeOptions options = new() { MaxSubAgentDepth = 3, MaxTeamMembers = 2, MaxParallelSubAgents = 3 };
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                AgentStartTool start = Tool<AgentStartTool>(request: request);
                if (start != null && request.Hint.Contains(value: Delegate))
                    results.Add(item: await start.ExecuteAsync(subagent: "agent", task: Delegate + " deeper"));

                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                return SubAgentTestSupport.Answer(content: "never");
            };
            SubAgentTeam team = Team(runner: runner, options: options);

            team.Start(subAgentId: "agent", task: Delegate + " top");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => results.Count == 2));

            List<JObject> parsed = results.Select(selector: result => JObject.Parse(json: result)).ToList();
            Assert.AreEqual(expected: 1, actual: parsed.Count(predicate: result => result.Value<bool>(key: "ok")),
                message: "the top sub-agent's start of its child succeeds");
            Assert.AreEqual(expected: 1,
                actual: parsed.Count(predicate: result => result.Value<string>(key: "error") == "agent_limit_reached"),
                message: "no unbounded recursion: two members are the whole tree");
            Assert.AreEqual(expected: 2, actual: team.Snapshot().Count);
            team.StopAll();
        }

        [Test]
        public async Task IdleChildCannotReenterWhenItsParentIsAtTheActiveCap()
        {
            TaskCompletionSource<bool> release = new();
            string refusal = null;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    if (request.Hint.Contains(value: Delegate))
                    {
                        AgentStartTool start = Tool<AgentStartTool>(request: request);
                        await start.ExecuteAsync(subagent: "agent", task: "finish");
                        await start.ExecuteAsync(subagent: "agent", task: "hold");
                        refusal = await Tool<AgentSendTool>(request: request).ExecuteAsync(agent: "agent-2",
                            message: "another task");
                    }
                    else if (request.Hint.Contains(value: "hold")) await release.Task;

                    return SubAgentTestSupport.Answer(content: "done");
                }
            };
            using SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentDepth = 2, MaxSubAgentsPerSubAgent = 1 });
            team.Start(subAgentId: "agent", task: Delegate);
            try
            {
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => refusal != null));
                Assert.IsFalse(condition: JObject.Parse(json: refusal).Value<bool>(key: "ok"));
                StringAssert.Contains(expected: "1 of 1 of your sub-agents", actual: refusal);
            }
            finally
            {
                release.TrySetResult(result: true);
            }
        }

        [Test]
        public async Task FinishedParentWithWorkingChildDoesNotUseAnActivePlace()
        {
            TaskCompletionSource<bool> release = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    if (request.Hint.Contains(value: Delegate))
                        await Tool<AgentStartTool>(request: request).ExecuteAsync(subagent: "agent", task: "held child");
                    else await release.Task;

                    return SubAgentTestSupport.Answer(content: "done");
                }
            };
            using SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { MaxTeamMembers = 2, MaxSubAgentDepth = 2 });
            SubAgentControlResult parent = team.Start(subAgentId: "agent", task: Delegate);
            try
            {
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                    team.Read(agent: parent.Agent).State == SubAgentMemberState.Finished));
                Assert.AreEqual(expected: 1, actual: team.CountWorking());
                Assert.IsTrue(condition: team.Start(subAgentId: "agent", task: "held other").Ok);
                Assert.AreEqual(expected: 2, actual: team.CountWorking());
            }
            finally
            {
                release.TrySetResult(result: true);
            }
        }

        [Test]
        public async Task Stop_CascadesDownTheTree_AndAParentStopsOnlyItsOwnChild()
        {
            TaskCompletionSource<bool> parentMayFinish = new(creationOptions: TaskCreationOptions.None);
            string stopResult = null;
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                AgentStartTool start = Tool<AgentStartTool>(request: request);
                if (start != null && request.Hint.Contains(value: "[stop-own]"))
                {
                    await start.ExecuteAsync(subagent: "agent", task: "a part");
                    stopResult = await Tool<AgentStopTool>(request: request).ExecuteAsync(agent: "agent");
                    return SubAgentTestSupport.Answer(content: "stopped my own child");
                }

                if (start != null && request.Hint.Contains(value: Delegate))
                    await start.ExecuteAsync(subagent: "agent", task: "a part");

                // WHY the body's own catch and not a token registration: the registration raced the delay's. Under
                // Mono the delay's callback ran first, its continuation ran inline and the using disposed the
                // registration before its callback, so the stop reached the body but never the waiter.
                try
                {
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                }
                catch (OperationCanceledException)
                {
                    parentMayFinish.TrySetResult(result: true);
                    throw;
                }

                return SubAgentTestSupport.Answer(content: "never");
            };
            SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentDepth = 2, MaxParallelSubAgents = 4 });

            team.Start(subAgentId: "agent", task: Delegate + " build");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(
                condition: () => team.Snapshot().Count(predicate: member => member.State == SubAgentMemberState.Working) == 2));

            CollectionAssert.AreEqual(expected: new[] { "agent-1" }, actual: Names(members: team.Read().Members),
                message: "the lead lists only the sub-agents it started");
            Assert.AreEqual(expected: SubAgentErrorCode.UnknownAgent, actual: team.Send(agent: "agent-2",
                message: "hi").ErrorCode, message: "the lead does not address a grandchild");
            string childTaskId = team.Snapshot().Single(predicate: member => member.Name == "agent-2").TaskId;
            Assert.AreEqual(expected: SubAgentErrorCode.UnknownTask,
                actual: team.SendTask(taskId: childTaskId, message: "hi").ErrorCode);
            Assert.AreEqual(expected: SubAgentErrorCode.UnknownTask,
                actual: team.StopTask(taskId: childTaskId, reason: "abandoned").ErrorCode);

            team.Stop(agent: "agent-1");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(
                condition: () => team.Snapshot().All(predicate: member => member.State == SubAgentMemberState.Stopped)),
                message: "stopping a parent stops its child");
            Assert.IsTrue(condition: runner.Tokens.All(predicate: token => token.IsCancellationRequested));

            team.Start(subAgentId: "agent", task: "[stop-own] again");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => stopResult != null));
            JObject stopped = JObject.Parse(json: stopResult);
            Assert.IsTrue(condition: stopped.Value<bool>(key: "ok"), message: stopResult);
            Assert.AreEqual(expected: "agent-4", actual: stopped.Value<string>(key: "agent"),
                message: "names stay unique across the whole tree");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                team.Snapshot().Single(predicate: member => member.Name == "agent-3").State ==
                SubAgentMemberState.Finished), message: "agent-3 finishes: " + string.Join(separator: ", ",
                values: team.Snapshot().Select(selector: member => member.Name + " " + member.State)));
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => parentMayFinish.Task.IsCompleted),
                message: "a stopped run's cancellation reached its body; runs " + runner.Requests.Count);
        }

        [Test]
        public async Task PlayerStop_StopsEveryLevel()
        {
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                AgentStartTool start = Tool<AgentStartTool>(request: request);
                if (start != null && request.Hint.Contains(value: Delegate))
                    await start.ExecuteAsync(subagent: "agent", task: Delegate + " deeper");

                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                return SubAgentTestSupport.Answer(content: "never");
            };
            SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentDepth = 3, MaxParallelSubAgents = 4 });

            team.Start(subAgentId: "agent", task: Delegate + " top");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => team.Snapshot().Count == 3));

            Assert.IsTrue(condition: team.StopAll());
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(
                condition: () => team.Snapshot().All(predicate: member => member.State == SubAgentMemberState.Stopped)));
            Assert.AreEqual(expected: 0, actual: team.PendingNotices, message: "a stop leaves no report behind");
        }

        [Test]
        public async Task EachLevel_RunsUnderItsOwnJournal_NotTheParentsRunningCall()
        {
            Dictionary<string, IToolCallJournal> journals = new();
            Dictionary<string, ToolCallJournalCall> calls = new();
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                string who = request.Hint.Contains(value: Delegate) ? "parent" : "child";
                journals[key: who] = ToolCallJournalScope.Current;
                calls[key: who] = ToolCallJournalScope.CurrentCall;
                AgentStartTool start = Tool<AgentStartTool>(request: request);
                if (start != null && who == "parent")
                    await start.ExecuteAsync(subagent: "agent", task: "child part");

                return SubAgentTestSupport.Answer(content: who + " done");
            };
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions { MaxSubAgentDepth = 2 });

            team.Start(subAgentId: "agent", task: Delegate + " job");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => journals.Count == 2));

            Assert.IsNotNull(anObject: journals[key: "child"]);
            Assert.AreNotSame(expected: journals[key: "parent"], actual: journals[key: "child"],
                message: "a child records its tool calls in its own task journal, so its edits replay once");
            Assert.IsNull(anObject: calls[key: "child"],
                message: "the parent's running agent_start call does not leak into the child's step");
        }

        [Test]
        public void TheSwitch_ChangesAtRuntime_FromTheNextStep_OffOnOff()
        {
            OrchestratorModeOptions options = new();
            ScriptedSubAgentRunner runner = new();
            SubAgentTeam team = Team(runner: runner, options: options);

            team.Start(subAgentId: "agent", task: "one");
            options.MaxSubAgentDepth = 2;
            team.Start(subAgentId: "agent", task: "two");
            options.MaxSubAgentDepth = 1;
            team.Start(subAgentId: "agent", task: "three");

            StringAssert.Contains(expected: "depth 1 of 1", actual: runner.Requests[index: 0].RequestSystemInstructions);
            StringAssert.Contains(expected: "depth 1 of 2; you may start sub-agents",
                actual: runner.Requests[index: 1].RequestSystemInstructions);
            StringAssert.Contains(expected: "depth 1 of 1", actual: runner.Requests[index: 2].RequestSystemInstructions);
            Assert.AreEqual(expected: OrchestratorModeOptions.HardMaxSubAgentDepth,
                actual: new OrchestratorModeOptions { MaxSubAgentDepth = 99 }.EffectiveMaxSubAgentDepth);
        }

        [Test]
        public async Task StatusLine_NamesAChildsParentOnce()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions
            {
                MaxSubAgentDepth = 2, MaxParallelSubAgents = 2
            });
            team.Start(subAgentId: "agent", task: "top");
            await Tool<AgentStartTool>(request: runner.Requests[index: 0])
                .ExecuteAsync(subagent: "agent", task: "part");

            string line = OrchestrationStatusText.FormatTeamLine(team: team.Snapshot());

            StringAssert.Contains(expected: "agent-1 working", actual: line);
            StringAssert.Contains(expected: "agent-2 (for agent-1) working", actual: line);
            StringAssert.Contains(expected: "  agent-2 (agent, for agent-1)",
                actual: OrchestrationStatusText.FormatTeamList(team: team.Snapshot()));
            team.StopAll();
        }
    }
}
