using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// Team style in the chat driver: a chat turn stays the chat agent's own turn with the four controls and their
    /// rules; the player's next message never waits behind sub-agents; a completion is folded into the next player
    /// turn or runs as a wake turn that opens no new budget; a player turn waits only for a running wake; Stop ends
    /// sub-agents and wakes; with the mode off or no sub-agents nothing is added; and the whole flow through the
    /// real orchestrator.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentTeamDriverEditModeTests
    {
        private static readonly ActorContext Player = SubAgentTestSupport.Actor();

        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>WHY: the driver and the team resume on the captured context; the fixture runs them inline.</summary>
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
        public void TeamTurn_IsTheChatAgentsOwnTurn_WithTheFourControlsAndTheirRules()
        {
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            AiTaskRequest chat = ChatTurn(text: "build a castle");
            chat.RequestSystemInstructions = "Host tail.";

            LeadTurn turn = driver.BeginTurnAsync(request: chat, cancellationToken: CancellationToken.None).Result;

            Assert.AreEqual(expected: LeadTurnDisposition.Team, actual: turn.Disposition);
            Assert.IsFalse(condition: turn.IsWake);
            Assert.IsNull(anObject: turn.Plan, message: "No plan: the agent decides by itself whether to delegate.");
            Assert.IsNull(anObject: turn.Session.ActivePlan);
            Assert.AreEqual(expected: "build a castle", actual: turn.Request.Hint,
                message: "The player's line is untouched.");
            CollectionAssert.AreEqual(
                expected: new[]
                {
                    SubAgentTeamToolNames.Start, SubAgentTeamToolNames.Send, SubAgentTeamToolNames.Read,
                    SubAgentTeamToolNames.Stop
                },
                actual: ToolNames(tools: turn.Request.RequestTools));
            string instructions = turn.Request.RequestSystemInstructions;
            StringAssert.StartsWith(expected: "Host tail.\n\n## Sub-agents", actual: instructions);
            StringAssert.Contains(expected: "Do it yourself when it is one or two quick tool calls", actual: instructions);
            StringAssert.Contains(expected: "writing or changing a mod", actual: instructions);
            StringAssert.Contains(expected: "Never guess its result", actual: instructions);
            StringAssert.Contains(expected: "do not check on it in a loop", actual: instructions);
            StringAssert.Contains(expected: "delegate it now and include its queue ID", actual: instructions);
            StringAssert.Contains(expected: "At most 64 sub-agent runs per player message", actual: instructions);
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void ModeOff_OrNoSubAgents_AddsNothingToTheRequest()
        {
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            driver.IsActive = false;
            AiTaskRequest off = ChatTurn(text: "hello");
            LeadTurn offTurn = driver.BeginTurnAsync(request: off, cancellationToken: CancellationToken.None).Result;
            OrchestratorChatDriver empty = new(sessions: new OrchestratorSessionRegistry(
                options: new OrchestratorModeOptions { Enabled = true }, subAgents: new SubAgentRegistry(),
                subAgentRunner: new ScriptedSubAgentRunner()));
            AiTaskRequest bare = ChatTurn(text: "hello");
            bare.RequestSystemInstructions = "Host tail.";
            LeadTurn bareTurn = empty.BeginTurnAsync(request: bare, cancellationToken: CancellationToken.None).Result;

            Assert.AreEqual(expected: LeadTurnDisposition.PassThrough, actual: offTurn.Disposition);
            Assert.AreSame(expected: off, actual: offTurn.Request,
                message: "Mode off: the request is the caller's own.");
            Assert.IsNull(anObject: bareTurn.Request.RequestTools,
                message: "No sub-agent registered: no tool is offered.");
            Assert.AreEqual(expected: "Host tail.", actual: bareTurn.Request.RequestSystemInstructions,
                message: "...and no instruction.");
            empty.EndTurn(turn: bareTurn, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void PlayerMessage_RunsAtOnce_WhileASubAgentStillWorks()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            LeadTurn first = driver.BeginTurnAsync(request: ChatTurn(text: "build a tower"),
                cancellationToken: CancellationToken.None).Result;
            string started = Start(turn: first, subAgent: "builder", task: "Build a tower at the spawn");
            driver.EndTurn(turn: first, outcome: OrchestrationPlanState.Completed);

            Task<LeadTurn> second = driver.BeginTurnAsync(request: ChatTurn(text: "what time is it"),
                cancellationToken: CancellationToken.None);

            StringAssert.Contains(expected: "\"agent\":\"builder-1\"", actual: started);
            Assert.IsTrue(condition: second.IsCompleted, message: "Nothing waits behind the sub-agent.");
            Assert.AreEqual(expected: LeadTurnDisposition.Team, actual: second.Result.Disposition);
            Assert.IsEmpty(collection: second.Result.Session.Queue.Snapshot(),
                message: "The plan queue is not used in Team style.");
            Assert.AreEqual(expected: SubAgentMemberState.Working,
                actual: second.Result.Session.Team.Snapshot()[index: 0].State);
            driver.EndTurn(turn: second.Result, outcome: OrchestrationPlanState.Completed);
            driver.StopAll();
        }

        [Test]
        public void Completion_IsFoldedIntoTheNextPlayerTurn_AsNews()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            LeadTurn first = driver.BeginTurnAsync(request: ChatTurn(text: "build a tower"),
                cancellationToken: CancellationToken.None).Result;
            Start(turn: first, subAgent: "builder", task: "Build a tower");
            driver.EndTurn(turn: first, outcome: OrchestrationPlanState.Completed);
            runner.Held[index: 0]
                .SetResult(result: SubAgentTestSupport.Answer(content: "The tower stands, 12 blocks high."));

            LeadTurn next = driver.BeginTurnAsync(request: ChatTurn(text: "nice, and now?"),
                cancellationToken: CancellationToken.None).Result;

            StringAssert.Contains(expected: SubAgentTeam.NewsHeading, actual: next.Request.RequestSystemInstructions);
            StringAssert.Contains(expected: "task t1 (builder-1): finished: The tower stands, 12 blocks high.",
                actual: next.Request.RequestSystemInstructions);
            Assert.AreEqual(expected: "nice, and now?", actual: next.Request.Hint,
                message: "The news is not put in the player's mouth.");
            Assert.AreEqual(expected: 0, actual: next.Session.Team.PendingNotices,
                message: "A notice is delivered once.");
            driver.EndTurn(turn: next, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void WakeTurn_IsDueWhenTheLeadIsIdle_OpensNoNewBudget_AndAPlayerTurnWaitsForIt()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            List<string> due = new();
            driver.WakeDue += key => due.Add(item: key);
            LeadTurn first = driver.BeginTurnAsync(request: ChatTurn(text: "build a tower"),
                cancellationToken: CancellationToken.None).Result;
            Start(turn: first, subAgent: "builder", task: "Build a tower");
            string key = first.Session.ConversationId;
            Assert.IsFalse(condition: driver.TryTakeWake(conversationKey: key, wake: out _),
                message: "No wake while the lead's own turn runs.");
            driver.EndTurn(turn: first, outcome: OrchestrationPlanState.Completed);
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "tower built"));

            Assert.AreEqual(expected: new[] { key }, actual: due.ToArray(),
                message: "The completion asked for a wake.");
            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: key, wake: out LeadWake wake));
            Assert.AreEqual(expected: ExampleAgentRoleIds.Creator, actual: wake.RoleId);
            StringAssert.Contains(expected: "task t1 (builder-1): finished: tower built", actual: wake.Text);
            StringAssert.Contains(expected: "not from the player", actual: wake.Text);
            Assert.IsFalse(condition: driver.TryTakeWake(conversationKey: key, wake: out _),
                message: "One wake at a time.");

            AiTaskRequest wakeChat = ChatTurn(text: wake.Text);
            wakeChat.TraceId = wake.TraceId;
            LeadTurn wakeTurn = driver.BeginTurnAsync(request: wakeChat, cancellationToken: CancellationToken.None)
                .Result;
            Task<LeadTurn> player = driver.BeginTurnAsync(request: ChatTurn(text: "hello?"),
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: wakeTurn.IsWake);
            Assert.AreEqual(expected: LeadTurnDisposition.Team, actual: wakeTurn.Disposition);
            Assert.AreEqual(expected: 1, actual: wakeTurn.Session.Team.Budget.CallsStarted,
                message: "A wake does not reset the budget.");
            CollectionAssert.Contains(collection: ToolNames(tools: wakeTurn.Request.RequestTools),
                actual: SubAgentTeamToolNames.Send,
                message: "A wake turn may continue the sub-agent.");
            Assert.IsFalse(condition: player.IsCompleted, message: "The player's turn waits for the one running wake.");

            driver.EndTurn(turn: wakeTurn, outcome: OrchestrationPlanState.Completed);

            Assert.IsTrue(condition: player.IsCompleted);
            Assert.AreEqual(expected: 0, actual: player.Result.Session.Team.Budget.CallsStarted,
                message: "The player message opened a window.");
            driver.EndTurn(turn: player.Result, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void WakeTurns_AreBoundedPerPlayerMessage_AndTheRestWaitsForThePlayer()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner,
                options: new OrchestratorModeOptions
                    { Enabled = true, MaxWakeTurnsPerInstruction = 1, MaxParallelSubAgents = 2 });
            LeadTurn first = driver
                .BeginTurnAsync(request: ChatTurn(text: "build"), cancellationToken: CancellationToken.None).Result;
            Start(turn: first, subAgent: "builder", task: "one");
            Start(turn: first, subAgent: "scripter", task: "two");
            string key = first.Session.ConversationId;
            driver.EndTurn(turn: first, outcome: OrchestrationPlanState.Completed);
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "one done"));
            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: key, wake: out LeadWake wake));
            AiTaskRequest wakeChat = ChatTurn(text: wake.Text);
            wakeChat.TraceId = wake.TraceId;
            LeadTurn wakeTurn = driver.BeginTurnAsync(request: wakeChat, cancellationToken: CancellationToken.None)
                .Result;
            driver.EndTurn(turn: wakeTurn, outcome: OrchestrationPlanState.Completed);

            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "two done"));

            Assert.IsFalse(condition: driver.TryTakeWake(conversationKey: key, wake: out _),
                message: "This player message's wakes are spent.");
            LeadTurn next = driver
                .BeginTurnAsync(request: ChatTurn(text: "and?"), cancellationToken: CancellationToken.None).Result;
            StringAssert.Contains(expected: "task t2 (scripter-1): finished: two done",
                actual: next.Request.RequestSystemInstructions);
            driver.EndTurn(turn: next, outcome: OrchestrationPlanState.Completed);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ToolsOffWake_IsDeferredWithoutRunningChat_AndItsIdCannotBeReplayed(bool streaming)
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner, options: new OrchestratorModeOptions
                { Enabled = true, MaxWakeTurnsPerInstruction = 1, MaxNotDoneContinuations = 0 });
            LeadTurn lead = await driver.BeginTurnAsync(request: ChatTurn(text: "Build walls"),
                cancellationToken: CancellationToken.None);
            Start(turn: lead, subAgent: "builder", task: "Build walls");
            driver.EndTurn(turn: lead, outcome: OrchestrationPlanState.Completed);
            string key = lead.Session.ConversationId;
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => runner.Held.Count == 1));
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Incomplete(remaining: "Finish the walls"));
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => lead.Session.Team.IsWakeDue));
            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: key, wake: out LeadWake wake));

            AiTaskRequest wakeChat = ChatTurn(text: wake.Text);
            wakeChat.TraceId = wake.TraceId;
            wakeChat.IsSubAgentWake = true;
            wakeChat.ForcedToolMode = LlmToolChoiceMode.None;
            int calls = 0;
            Task<string> RunAsync(AiTaskRequest _, CancellationToken __) => Task.FromResult(result: "call " + ++calls);
            async IAsyncEnumerable<LlmStreamChunk> StreamAsync(AiTaskRequest _,
                [EnumeratorCancellation] CancellationToken token)
            {
                await Task.CompletedTask;
                token.ThrowIfCancellationRequested();
                yield return new LlmStreamChunk { Text = "call " + ++calls, IsDone = true };
            }
            async Task<string> SendAsync()
            {
                if (!streaming)
                    return await driver.RunAsync(request: wakeChat, runLead: RunAsync,
                        cancellationToken: CancellationToken.None);

                string reply = null;
                await foreach (LlmStreamChunk chunk in driver.RunStreamingAsync(request: wakeChat, runLead: StreamAsync))
                    reply += chunk.Text;
                return reply;
            }
            Assert.IsNull(anObject: await SendAsync());
            Assert.IsFalse(condition: driver.TryTakeWake(conversationKey: key, wake: out _));
            Assert.AreEqual(expected: 1, actual: lead.Session.Team.PendingNotices);

            wakeChat.ForcedToolMode = LlmToolChoiceMode.Auto;
            Assert.IsNull(anObject: await SendAsync());
            Assert.AreEqual(expected: 0, actual: calls);
            LeadTurn next = await driver.BeginTurnAsync(request: ChatTurn(text: "Keep going"),
                cancellationToken: CancellationToken.None);
            StringAssert.Contains(expected: "not finished:", actual: next.Request.RequestSystemInstructions);
            Start(turn: next, subAgent: "scripter", task: "Build the roof");
            driver.EndTurn(turn: next, outcome: OrchestrationPlanState.Completed);

            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => runner.Held.Count == 2));
            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Incomplete(remaining: "Finish the roof"));
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => next.Session.Team.IsWakeDue));
            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: key, wake: out LeadWake newWake));
            wakeChat.TraceId = newWake.TraceId;
            wakeChat.Hint = newWake.Text;
            List<string> unfinished = new();
            wakeChat.ReportUnfinishedWork = rows => unfinished.AddRange(collection: rows);
            Assert.AreEqual(expected: "call 1", actual: await SendAsync());
            Assert.IsNull(anObject: await SendAsync());
            Assert.AreEqual(expected: 1, actual: calls);
            CollectionAssert.Contains(collection: unfinished, actual: "builder-1: not finished: Finish the walls");
        }

        [Test]
        public void FiveDistinctReportsCanWakeTheLeadByDefault()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "build"),
                cancellationToken: CancellationToken.None).Result;
            string key = turn.Session.ConversationId;
            for (int i = 0; i < 5; i++)
                Start(turn: turn, subAgent: "builder", task: "part " + i);

            for (int i = 0; i < 5; i++)
            {
                driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
                runner.Held[index: i].SetResult(result: SubAgentTestSupport.Answer(content: "built part " + i));
                Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: key, wake: out LeadWake wake),
                    message: "Report " + (i + 1));
                AiTaskRequest next = ChatTurn(text: wake.Text);
                next.TraceId = wake.TraceId;
                turn = driver.BeginTurnAsync(request: next, cancellationToken: CancellationToken.None).Result;
            }

            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void ReturnedWake_PutsItsNoticesBack()
        {
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            LeadTurn first = driver
                .BeginTurnAsync(request: ChatTurn(text: "build"), cancellationToken: CancellationToken.None).Result;
            OrchestratorSession session = first.Session;
            driver.EndTurn(turn: first, outcome: OrchestrationPlanState.Completed);
            session.Team.Start(subAgentId: "builder", task: "Build a hut");

            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: session.ConversationId,
                wake: out LeadWake wake));
            Assert.AreEqual(expected: 0, actual: session.Team.PendingNotices);
            driver.ReturnWake(wake: wake);

            Assert.AreEqual(expected: 1, actual: session.Team.PendingNotices);
            Assert.IsTrue(
                condition: driver.TryTakeWake(conversationKey: session.ConversationId, wake: out LeadWake again),
                message: "It is due again.");
            driver.ReturnWake(wake: again);
        }

        [Test]
        public void Stop_EndsTheSubAgents_DropsTheirNews_AndCancelsAWaitingPlayerTurn()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner,
                options: new OrchestratorModeOptions { Enabled = true, MaxParallelSubAgents = 2 });
            LeadTurn first = driver
                .BeginTurnAsync(request: ChatTurn(text: "build"), cancellationToken: CancellationToken.None).Result;
            Start(turn: first, subAgent: "builder", task: "one");
            Start(turn: first, subAgent: "scripter", task: "two");
            OrchestratorSession session = first.Session;
            driver.EndTurn(turn: first, outcome: OrchestrationPlanState.Completed);
            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "two done"));
            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: session.ConversationId,
                wake: out LeadWake wake));
            AiTaskRequest wakeChat = ChatTurn(text: wake.Text);
            wakeChat.TraceId = wake.TraceId;
            LeadTurn wakeTurn = driver.BeginTurnAsync(request: wakeChat, cancellationToken: CancellationToken.None)
                .Result;
            Task<LeadTurn> waiting = driver.BeginTurnAsync(request: ChatTurn(text: "hello?"),
                cancellationToken: CancellationToken.None);

            bool stopped = driver.Stop(roleId: ExampleAgentRoleIds.Creator, actor: Player);

            Assert.IsTrue(condition: stopped);
            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested,
                message: "The working sub-agent is stopped.");
            Assert.IsTrue(condition: wakeTurn.Token.IsCancellationRequested,
                message: "The running wake turn is stopped.");
            Assert.IsTrue(condition: waiting.IsCanceled,
                message: "The player turn waiting for it is cancelled, not started.");
            Assert.AreEqual(expected: SubAgentMemberState.Stopped, actual: session.Team.Snapshot()[index: 0].State);
            driver.EndTurn(turn: wakeTurn, outcome: OrchestrationPlanState.Cancelled);
            Assert.IsFalse(condition: driver.TryTakeWake(conversationKey: session.ConversationId, wake: out _),
                message: "Nothing of the stopped work wakes.");
        }

        [Test]
        public void PlayerCancellation_StopsAnActiveWorkerBeforeTheLeadUnwinds()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            using CancellationTokenSource player = new();
            LeadTurn lead = driver.BeginTurnAsync(request: ChatTurn(text: "build"), cancellationToken: player.Token)
                .Result;
            Start(turn: lead, subAgent: "builder", task: "Build the roof");

            player.Cancel();

            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: SubAgentMemberState.Stopped, actual: lead.Session.Team.Snapshot()[index: 0].State);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            driver.EndTurn(turn: lead, outcome: OrchestrationPlanState.Cancelled);
        }

        [Test]
        public void PlayerTurnWaitingForAWake_CancelledByItsCaller_NeverStarts()
        {
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            LeadTurn first = driver
                .BeginTurnAsync(request: ChatTurn(text: "build"), cancellationToken: CancellationToken.None).Result;
            OrchestratorSession session = first.Session;
            driver.EndTurn(turn: first, outcome: OrchestrationPlanState.Completed);
            session.Team.Start(subAgentId: "builder", task: "Build a hut");
            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: session.ConversationId,
                wake: out LeadWake wake));
            AiTaskRequest wakeChat = ChatTurn(text: wake.Text);
            wakeChat.TraceId = wake.TraceId;
            LeadTurn wakeTurn = driver.BeginTurnAsync(request: wakeChat, cancellationToken: CancellationToken.None)
                .Result;
            using CancellationTokenSource caller = new();
            Task<LeadTurn> waiting =
                driver.BeginTurnAsync(request: ChatTurn(text: "hello?"), cancellationToken: caller.Token);

            caller.Cancel();
            driver.EndTurn(turn: wakeTurn, outcome: OrchestrationPlanState.Completed);
            Task<LeadTurn> after = driver.BeginTurnAsync(request: ChatTurn(text: "again"),
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: waiting.IsCanceled);
            Assert.IsTrue(condition: after.IsCompleted, message: "The cancelled waiter left no lead turn behind.");
            driver.EndTurn(turn: after.Result, outcome: OrchestrationPlanState.Completed);
            Assert.IsFalse(condition: session.Team.IsLeadBusy);
        }

        [Test]
        public void ToolActivity_ReachesTheSubAgentsTranscript_ByItsTrace()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            LeadTurn first = driver
                .BeginTurnAsync(request: ChatTurn(text: "build"), cancellationToken: CancellationToken.None).Result;
            Start(turn: first, subAgent: "builder", task: "one");
            string trace = runner.Requests[index: 0].TraceId;

            int started = driver.RecordToolActivity(traceId: trace, toolName: "world_command", succeeded: null);
            int finished = driver.RecordToolActivity(traceId: trace, toolName: "world_command", succeeded: false);

            Assert.AreEqual(expected: 1, actual: started);
            Assert.AreEqual(expected: 1, actual: finished);
            Assert.AreEqual(expected: 1, actual: first.Session.Team.Snapshot()[index: 0].Steps);
            StringAssert.Contains(expected: "[tool] world_command failed",
                actual: first.Session.Team.Read(agent: "builder-1").Output);
            driver.EndTurn(turn: first, outcome: OrchestrationPlanState.Completed);
            driver.StopAll();
        }

        [Test]
        public void TeamInstructions_AreEmptyWithoutSubAgents_AndPlanInstructionsKeepTheirSteps()
        {
            DefaultLeadInstructionsProvider provider = new();

            string none = provider.BuildInstructions(context: new LeadInstructionsContext(
                subAgents: Array.Empty<SubAgentDefinition>(), delegateToolName: "", declareToolName: "",
                maxSubAgentCallsPerPlan: 8, maxParallelSubAgents: 1, style: OrchestrationStyle.Team, startToolName: "",
                sendToolName: "", readToolName: "", stopToolName: ""));
            string plan = provider.BuildInstructions(context: new LeadInstructionsContext(
                subAgents: new[] { SubAgentTestSupport.Builder() }, delegateToolName: "delegate_task",
                declareToolName: "declare_tasks", maxSubAgentCallsPerPlan: 8, maxParallelSubAgents: 1));

            Assert.AreEqual(expected: "", actual: none);
            StringAssert.Contains(expected: "2. Declare: call declare_tasks", actual: plan);
        }

        [Test]
        public void ThroughTheRealOrchestrator_StartReturnsAtOnce_TheSubAgentWorks_AndTheWakeReportsIt()
        {
            PumpedSynchronizationContext.Run(body: ThroughTheRealOrchestratorAsync);
        }

        private async Task ThroughTheRealOrchestratorAsync()
        {
            TeamModel model = new();
            AiOrchestrator orchestrator = CreateOrchestrator(model: model);
            OrchestratorChatDriver driver = new(sessions: new OrchestratorSessionRegistry(
                options: new OrchestratorModeOptions { Enabled = true },
                subAgents: new SubAgentRegistry(definitions: new[]
                    { SubAgentTestSupport.Builder(), SubAgentTestSupport.Scripter() }),
                subAgentRunner: orchestrator));
            List<string> due = new();
            driver.WakeDue += key => due.Add(item: key);

            LlmCompletionResult first = await driver.RunAsync(request: ChatTurn(text: "build a tower"),
                (lead, token) => orchestrator.RunTaskResultAsync(task: lead, cancellationToken: token),
                cancellationToken: CancellationToken.None, r => r.Ok);

            Assert.IsTrue(condition: first.Ok, message: first.Error);
            Assert.AreEqual(expected: "Started builder-1 on the tower.", actual: first.Content);
            StringAssert.Contains(expected: "\"agent\":\"builder-1\"", actual: model.StartResult);
            Assert.IsTrue(
                condition: await SubAgentTestSupport.EventuallyAsync(() => model.SubAgentRequests.Count == 1));
            CollectionAssert.Contains(collection: ToolNames(tools: model.SubAgentRequests[index: 0].Tools),
                actual: SubAgentTeamToolNames.Start,
                message: "A sub-agent request carries the lead's controls (the shared start); they refuse at depth 1.");

            model.ReleaseSubAgent.SetResult(result: "tower built");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => due.Count == 1),
                message: "The completion asked for a wake.");
            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: due[index: 0], wake: out LeadWake wake));
            AiTaskRequest wakeChat = ChatTurn(text: wake.Text);
            wakeChat.TraceId = wake.TraceId;
            LlmCompletionResult reported = await driver.RunAsync(request: wakeChat,
                (lead, token) => orchestrator.RunTaskResultAsync(task: lead, cancellationToken: token),
                cancellationToken: CancellationToken.None, r => r.Ok);

            Assert.IsTrue(condition: reported.Ok, message: reported.Error);
            Assert.AreEqual(expected: "Your tower is done.", actual: reported.Content);
            StringAssert.Contains(expected: "task t1 (builder-1): finished: tower built",
                actual: model.LeadRequests[index: 1].UserPayload);
        }

        private static string Start(LeadTurn turn, string subAgent, string task)
        {
            AgentStartTool start = (AgentStartTool)turn.Request.RequestTools[index: 0];
            return start.ExecuteAsync(subagent: subAgent, task: task).Result;
        }

        private static List<string> ToolNames(IReadOnlyList<ILlmTool> tools)
        {
            List<string> names = new();
            foreach (ILlmTool tool in tools ?? Array.Empty<ILlmTool>()) names.Add(item: tool.Name);

            return names;
        }

        private static AiTaskRequest ChatTurn(string text)
        {
            return new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = text,
                SourceTag = OrchestratorChatDriver.ChatSourceTag,
                TraceId = "trace-" + Guid.NewGuid().ToString(format: "N"),
                ActorContext = Player
            };
        }

        private static OrchestratorChatDriver CreateDriver(IAiTaskResultService runner,
            OrchestratorModeOptions options = null)
        {
            return new OrchestratorChatDriver(sessions: new OrchestratorSessionRegistry(
                options: options ?? new OrchestratorModeOptions { Enabled = true },
                subAgents: new SubAgentRegistry(definitions: new[]
                    { SubAgentTestSupport.Builder(), SubAgentTestSupport.Scripter() }),
                subAgentRunner: runner));
        }

        private static AiOrchestrator CreateOrchestrator(ILlmClient model)
        {
            return new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: model,
                commandSink: new NoOpCommandSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: new AiPromptComposer(systemPrompts: new StubSystemPrompts(),
                    userTemplates: new StubUserTemplates(), luaScriptVersions: null),
                memoryStore: new InMemoryAgentMemoryStore(),
                memoryPolicy: new AgentMemoryPolicy(),
                structuredPolicy: null,
                metrics: null,
                settings: new CoreAISettingsOptions(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: SubAgentTestSupport.ActorId));
        }

        /// <summary>
        /// A scripted model in place of a provider and its tool loop: a lead request with the controls calls
        /// <c>agent_start</c> as the loop would and answers; a wake request (its user message is the news) answers with
        /// the report; a sub-agent request waits until the test releases it.
        /// </summary>
        private sealed class TeamModel : ILlmClient
        {
            public bool SupportsNativeToolCalling => true;
            public List<LlmCompletionRequest> LeadRequests { get; } = new();

            public List<LlmCompletionRequest> SubAgentRequests { get; } = new();

            public TaskCompletionSource<string> ReleaseSubAgent { get; } =
                new(creationOptions: TaskCreationOptions.None);

            public string StartResult { get; private set; } = "";

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                ILlmTool start = Find(request: request, name: SubAgentTeamToolNames.Start);
                // WHY by the trace: a sub-agent carries the lead's controls too (they refuse at its depth).
                if (start == null || (request.TraceId ?? "").Contains(value: ".sub."))
                {
                    SubAgentRequests.Add(item: request);
                    string answer = await ReleaseSubAgent.Task;
                    return SubAgentTestSupport.ProviderFinish(request: request, report: answer, totalTokens: 10);
                }

                LeadRequests.Add(item: request);
                if ((request.UserPayload ?? "").Contains(value: "Sub-agent news"))
                    return new LlmCompletionResult { Ok = true, Content = "Your tower is done." };

                AIFunction function = ((IAIFunctionLlmTool)start).CreateAIFunction();
                object raw = await function.InvokeAsync(arguments: new AIFunctionArguments(
                    arguments: new Dictionary<string, object>
                    {
                        [key: "subagent"] = "builder",
                        [key: "task"] = "Build a stone tower at the spawn, 12 blocks high."
                    }), cancellationToken: cancellationToken);
                StartResult = SubAgentTestSupport.AsText(raw: raw);
                return new LlmCompletionResult { Ok = true, Content = "Started builder-1 on the tower." };
            }

            private static ILlmTool Find(LlmCompletionRequest request, string name)
            {
                foreach (ILlmTool tool in request.Tools ?? Array.Empty<ILlmTool>())
                    if (tool.Name == name)
                        return tool;

                return null;
            }
        }

        private sealed class StubSystemPrompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
            {
                systemPrompt = "You are " + roleId + ".";
                return true;
            }
        }

        private sealed class StubUserTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = "{hint}";
                return true;
            }
        }

        private sealed class NoOpCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
}
