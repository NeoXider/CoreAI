using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// Team-style sub-agents (<see cref="SubAgentTeam"/>): each control's contract (start, send, read, stop), the
    /// lifecycle (start, read while running, message, finish, continue, stop returning the answer), the budget
    /// window, parallelism, the member limit, the deadline, no recursion and the player's Stop.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentTeamEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>WHY: the team resumes on the captured context; the fixture runs continuations inline.</summary>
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
        public void Start_ReturnsAtOnceWithAName_WhileTheRunIsStillWorking()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner);
            team.SetLeadContext(parent: SubAgentTestSupport.Parent());

            SubAgentControlResult started = team.Start(subAgentId: "builder", task: "Build a stone tower at the spawn",
                label: "tower");

            Assert.IsTrue(condition: started.Ok, message: started.Message);
            Assert.AreEqual(expected: "builder-1", actual: started.Agent);
            Assert.AreEqual(expected: SubAgentMemberState.Working, actual: started.State,
                message: "The start did not wait for the run.");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            AiTaskRequest request = runner.Requests[index: 0];
            Assert.AreEqual(expected: "Build a stone tower at the spawn", actual: request.Hint,
                message: "The task is the whole brief.");
            Assert.AreEqual(expected: SubAgentRequestFactory.SourceTag, actual: request.SourceTag);
            Assert.AreEqual(expected: AiTaskHistoryMode.None, actual: request.HistoryMode,
                message: "A sub-agent starts from a clean slate.");
            Assert.AreEqual(expected: SubAgentTestSupport.ActorId, actual: request.ActorContext?.ActorId,
                message: "It runs as the player.");
            StringAssert.StartsWith(expected: SubAgentTestSupport.LeadTrace + ".sub.builder-1.1",
                actual: request.TraceId);
            Assert.AreEqual(expected: "tower", actual: team.Snapshot()[index: 0].Label);
            Assert.AreEqual(expected: "{\"ok\":true,\"task_id\":\"t1\",\"agent\":\"builder-1\",\"state\":\"working\"}",
                actual: started.ToToolResultJson());

            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "tower built"));
        }

        [Test]
        public void Start_RefusesAnUnknownTypeOrABlankTask_AndNamesTheTypes()
        {
            SubAgentTeam team = Team(runner: new ScriptedSubAgentRunner());

            SubAgentControlResult unknown = team.Start(subAgentId: "painter", task: "Paint the walls");
            SubAgentControlResult blank = team.Start(subAgentId: "builder", task: "  ");

            Assert.AreEqual(expected: SubAgentErrorCode.UnknownSubAgent, actual: unknown.ErrorCode);
            StringAssert.Contains(expected: "builder, scripter", actual: unknown.Message);
            Assert.AreEqual(expected: SubAgentErrorCode.InvalidArguments, actual: blank.ErrorCode);
            StringAssert.StartsWith(expected: "{\"ok\":false,\"error\":\"unknown_subagent\"",
                actual: unknown.ToToolResultJson());
            Assert.IsEmpty(collection: team.Snapshot());
        }

        [Test]
        public void Lifecycle_StartReadMessageFinishContinueStop()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner);
            List<SubAgentNotice> notified = new();
            team.NoticeQueued += notice => notified.Add(item: notice);

            team.Start(subAgentId: "builder", task: "Build four walls");
            string trace = team.Snapshot()[index: 0].TraceId;
            Assert.IsTrue(condition: team.TryRecordActivity(traceId: trace, toolName: "world_command", succeeded: null),
                message: "A started step re-arms the run.");
            Assert.IsTrue(
                condition: team.TryRecordActivity(traceId: trace, toolName: "world_command", succeeded: true));
            SubAgentControlResult whileRunning = team.Read(agent: "builder-1");
            SubAgentControlResult message = team.Send(agent: "builder-1", message: "Make them two blocks high");
            Assert.AreEqual(expected: SubAgentDelivery.Queued, actual: message.Delivery,
                message: "A working member gets it at its next turn.");
            Assert.AreEqual(expected: 1, actual: message.PendingMessages);

            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "four walls up"));

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count,
                message: "The waiting message started the next turn at once.");
            Assert.IsEmpty(collection: notified, message: "No notice while the member still has work.");
            string continuation = runner.Requests[index: 1].Hint;
            StringAssert.Contains(expected: "[lead, task] Build four walls", actual: continuation);
            StringAssert.Contains(expected: "[you] four walls up", actual: continuation);
            StringAssert.EndsWith(expected: "New message from the lead:\nMake them two blocks high",
                actual: continuation);
            Assert.AreNotEqual(expected: runner.Requests[index: 0].TraceId, actual: runner.Requests[index: 1].TraceId);

            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "walls are two blocks high"));

            SubAgentMemberSnapshot finished = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: finished.State);
            Assert.AreEqual(expected: 2, actual: finished.Turns);
            Assert.AreEqual(expected: 1, actual: notified.Count, message: "One notice when it went idle.");
            Assert.AreEqual(expected: "task t1 (builder-1): finished: walls are two blocks high",
                actual: notified[index: 0].Text);
            Assert.AreEqual(expected: 1, actual: team.PendingNotices);

            SubAgentControlResult resumed = team.Send(agent: "builder-1", message: "Add a door on the south side");
            Assert.AreEqual(expected: SubAgentDelivery.Started, actual: resumed.Delivery,
                message: "An idle member continues at once.");
            Assert.AreEqual(expected: 3, actual: runner.Requests.Count);
            StringAssert.Contains(expected: "[lead] Make them two blocks high", actual: runner.Requests[index: 2].Hint);
            StringAssert.Contains(expected: "[you] walls are two blocks high", actual: runner.Requests[index: 2].Hint);

            SubAgentControlResult stopped = team.Stop(agent: "builder-1");

            Assert.IsTrue(condition: stopped.Ok);
            Assert.AreEqual(expected: SubAgentMemberState.Working, actual: stopped.WasState);
            Assert.AreEqual(expected: SubAgentMemberState.Stopped, actual: stopped.State);
            Assert.AreEqual(expected: "walls are two blocks high", actual: stopped.Answer,
                message: "A stop returns what it had.");
            Assert.IsTrue(condition: runner.Tokens[index: 2].IsCancellationRequested,
                message: "The running turn is cancelled.");
            Assert.AreEqual(expected: 1, actual: notified.Count,
                message: "A stop asked for by the lead sends no notice.");
            Assert.AreEqual(expected: SubAgentMemberState.Stopped, actual: team.Snapshot()[index: 0].State);

            StringAssert.Contains(expected: "[tool] world_command ok", actual: whileRunning.Output);
            Assert.AreEqual(expected: SubAgentMemberState.Working, actual: whileRunning.State,
                message: "Reading did not end it.");
        }

        [Test]
        public void Read_ReturnsOnlyOutputAfterTheCursor_AndKeepsTheNewestWithinTheBound()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, token) =>
                    Task.FromResult(
                        result: SubAgentTestSupport.Answer(content: new string(c: 'a', count: 300) + " done"))
            };
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions { MaxReadChars = 120 });
            team.Start(subAgentId: "builder", task: "Build");

            SubAgentControlResult first = team.Read(agent: "builder-1");
            SubAgentControlResult again = team.Read(agent: "builder-1", cursor: first.Cursor);
            SubAgentControlResult list = team.Read();

            Assert.IsTrue(condition: first.Output.Length <= 120, message: first.Output);
            StringAssert.EndsWith(expected: "done", actual: first.Output, message: "The newest characters are kept.");
            Assert.Greater(arg1: first.Skipped, arg2: 0);
            Assert.AreEqual(expected: "", actual: again.Output, message: "Nothing new after the cursor.");
            Assert.AreEqual(expected: first.Cursor, actual: again.Cursor);
            Assert.AreEqual(expected: SubAgentControlAction.List, actual: list.Action);
            JObject json = JObject.Parse(json: list.ToToolResultJson());
            Assert.AreEqual(expected: "builder-1", actual: (string)json[propertyName: "agents"][key: 0][key: "agent"]);
            Assert.AreEqual(expected: "finished", actual: (string)json[propertyName: "agents"][key: 0][key: "state"]);
        }

        [Test]
        public void Stop_OfAnIdleMember_ChangesNothing_AndReturnsItsFinalAnswer()
        {
            SubAgentTeam team = Team(runner: new ScriptedSubAgentRunner());
            team.Start(subAgentId: "builder", task: "Build a hut");

            SubAgentControlResult stop = team.Stop(agent: "builder");

            Assert.IsTrue(condition: stop.Ok, message: "The type name finds the only member of that type.");
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: stop.WasState);
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: stop.State);
            Assert.AreEqual(expected: "answer to: Build a hut", actual: stop.Answer);
            JObject json = JObject.Parse(json: stop.ToToolResultJson());
            Assert.AreEqual(expected: "finished", actual: (string)json[propertyName: "was"]);
        }

        [Test]
        public void Stop_DropsWaitingMessages_RefundsTheirRuns_AndAMessageLaterContinuesWithoutThem()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentCallsPerPlan = 3 });
            team.Start(subAgentId: "builder", task: "Build walls");
            team.Send(agent: "builder-1", message: "dropped message");
            Assert.AreEqual(expected: 2, actual: team.Budget.CallsStarted,
                message: "The extra turn was reserved when the message arrived.");

            team.Stop(agent: "builder-1");
            Assert.AreEqual(expected: 1, actual: team.Budget.CallsStarted, message: "The unstarted turn was refunded.");

            team.Send(agent: "builder-1", message: "Build only one wall");
            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "one wall"));

            StringAssert.DoesNotContain(expected: "dropped message", actual: runner.Requests[index: 1].Hint);
            StringAssert.Contains(expected: "[stopped by the lead]", actual: runner.Requests[index: 1].Hint);
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: team.Snapshot()[index: 0].State);
        }

        [Test]
        public void Send_RefusesAnUnknownAgent_AndAFullInbox()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions { MaxInboxMessages = 1 });
            team.Start(subAgentId: "builder", task: "Build");

            SubAgentControlResult unknown = team.Send(agent: "builder-9", message: "hello");
            SubAgentControlResult first = team.Send(agent: "builder-1", message: "one");
            SubAgentControlResult full = team.Send(agent: "builder-1", message: "two");

            Assert.AreEqual(expected: SubAgentErrorCode.UnknownAgent, actual: unknown.ErrorCode);
            StringAssert.Contains(expected: "builder-1", actual: unknown.Message,
                message: "The refusal names the members.");
            Assert.IsTrue(condition: first.Ok);
            Assert.AreEqual(expected: SubAgentErrorCode.InboxFull, actual: full.ErrorCode);
            Assert.AreEqual(expected: "inbox_full", actual: SubAgentErrorCodes.ToWireName(code: full.ErrorCode));
            team.StopAll();
        }

        [Test]
        public void BudgetWindow_RefusesRunsPastTheCap_AndTheNextPlayerMessageOpensANewOne()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { MaxSubAgentCallsPerPlan = 2 });

            Assert.IsTrue(condition: team.Start(subAgentId: "builder", task: "one").Ok);
            Assert.IsTrue(condition: team.Send(agent: "builder-1", message: "and more").Ok);
            SubAgentControlResult refused = team.Start(subAgentId: "scripter", task: "two");
            team.BeginInstructionWindow();
            SubAgentControlResult opened = team.Start(subAgentId: "scripter", task: "two");

            Assert.AreEqual(expected: SubAgentErrorCode.CallBudgetExhausted, actual: refused.ErrorCode);
            StringAssert.Contains(expected: "next message opens a new budget", actual: refused.Message);
            Assert.IsTrue(condition: opened.Ok);
            team.StopAll();
        }

        [Test]
        public void TokenBudget_RefusesTheNextRunOnceReportedTokensReachTheCap()
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, token) =>
                    Task.FromResult(result: SubAgentTestSupport.Answer(content: "ok", totalTokens: 6))
            };
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions { MaxTokensPerPlan = 6 });

            SubAgentControlResult first = team.Start(subAgentId: "builder", task: "one");
            SubAgentControlResult second = team.Start(subAgentId: "builder", task: "two");

            Assert.IsTrue(condition: first.Ok);
            Assert.AreEqual(expected: SubAgentErrorCode.TokenBudgetExhausted, actual: second.ErrorCode);
            Assert.AreEqual(expected: 6, actual: team.Budget.TokensUsed);
        }

        [Test]
        public void SharedTokenBudget_SettlesBeforeAnotherWorkerCanSpendTheRemainder()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { MaxTokensPerPlan = 6, MaxParallelSubAgents = 2 });

            team.Start(subAgentId: "builder", task: "one");
            SubAgentControlResult second = team.Start(subAgentId: "scripter", task: "two");
            Assert.IsTrue(condition: second.Ok);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);

            LlmCompletionResult partialUsage = SubAgentTestSupport.Answer(content: "done", totalTokens: 0);
            partialUsage.PromptTokens = 3;
            partialUsage.CompletionTokens = 1;
            runner.Held[index: 0].SetResult(result: partialUsage);

            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: 4, actual: team.Budget.TokensUsed);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: team.Snapshot()[index: 1].State);
        }

        [Test]
        public void TokenBudget_RuntimeSwitchRefusesAnAdapterWithoutAdmissionSupport()
        {
            ScriptedSubAgentRunner runner = new() { SupportsSubAgentTokenBudget = false };
            OrchestratorModeOptions options = new();
            using SubAgentTeam team = Team(runner: runner, options: options);

            team.Start(subAgentId: "builder", task: "First");
            options.MaxTokensPerPlan = 100;
            team.Start(subAgentId: "builder", task: "Second");
            options.MaxTokensPerPlan = 0;
            team.Start(subAgentId: "builder", task: "Third");

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            IReadOnlyList<SubAgentMemberSnapshot> members = team.Snapshot();
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: members[index: 0].State);
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: members[index: 1].State);
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: members[index: 2].State);
        }

        [Test]
        public void Parallelism_OneSlot_RunsTheSecondMemberAfterTheFirst()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions { MaxParallelSubAgents = 1 });

            team.Start(subAgentId: "builder", task: "one");
            SubAgentControlResult second = team.Start(subAgentId: "scripter", task: "two");

            Assert.AreEqual(expected: SubAgentMemberState.Queued, actual: second.State,
                message: "It waits for the one model slot.");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: "scripter-1 started", actual: OrchestrationStatusText
                .FormatTeamLine(team: team.Snapshot())
                .Split(separator: new[] { "; " }, options: StringSplitOptions.None)[1]);

            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "one done"));

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count,
                message: "The slot went to the waiting member.");
            Assert.AreEqual(expected: 1, actual: runner.MaxActive);
            team.StopAll();
        }

        [Test]
        public void MemberLimit_RefusesWhileAllAreBusy_AndForgetsTheOldestIdleOne()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner,
                options: new OrchestratorModeOptions { MaxTeamMembers = 2, MaxParallelSubAgents = 2 });
            team.Start(subAgentId: "builder", task: "one");
            team.Start(subAgentId: "builder", task: "two");

            SubAgentControlResult refused = team.Start(subAgentId: "builder", task: "three");
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "one done"));
            SubAgentControlResult admitted = team.Start(subAgentId: "builder", task: "three");

            Assert.AreEqual(expected: SubAgentErrorCode.AgentLimitReached, actual: refused.ErrorCode);
            Assert.IsTrue(condition: admitted.Ok);
            Assert.AreEqual(expected: "builder-3", actual: admitted.Agent);
            CollectionAssert.AreEqual(expected: new[] { "builder-2", "builder-3" },
                actual: new[] { team.Snapshot()[index: 0].Name, team.Snapshot()[index: 1].Name });
            team.StopAll();
        }

        [Test]
        public void Deadlines_AreHostDelays_AndAStalledStepContinuesTheTaskInsteadOfFailingIt()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            ManualDelayMarshaler marshaler = new();
            SubAgentTeam team = new(id: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[]
                    { SubAgentTestSupport.Builder(deadline: TimeSpan.FromSeconds(value: 30)) }),
                runner: runner, asyncMarshaler: marshaler);

            team.Start(subAgentId: "builder", task: "Build slowly");
            CollectionAssert.AreEquivalent(expected: new[] { 180000, 30000 },
                actual: new[] { marshaler.Delays[index: 0].Milliseconds, marshaler.Delays[index: 1].Milliseconds },
                message: "The stall window and the step budget are host delays, not timers.");
            marshaler.ElapseAll();

            SubAgentMemberSnapshot member = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: SubAgentMemberState.Working, actual: member.State,
                message: "A stall is not a failure: the task continues.");
            Assert.AreEqual(expected: 2, actual: member.Step);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested,
                message: "The stalled request was cut.");
            Assert.AreEqual(expected: 0, actual: team.PendingNotices, message: "The lead is not told of a failure.");

            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "built slowly"));

            IReadOnlyList<SubAgentNotice> notices = team.TakeNotices();
            Assert.AreEqual(expected: 1, actual: notices.Count);
            StringAssert.StartsWith(expected: "task t1 (builder-1): finished:", actual: notices[index: 0].Text);
        }

        [Test]
        public void NoRecursion_AMembersRunCannotUseAnyControl_OrThePlanDelegateTool()
        {
            List<SubAgentControlResult> attempts = new();
            SubAgentDelegationResult delegation = null;
            OrchestratorSession session = null;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    attempts.Add(item: session.Team.Start(subAgentId: "builder", task: "nested"));
                    attempts.Add(item: session.Team.Send(agent: "builder-1", message: "nested"));
                    attempts.Add(item: session.Team.Read());
                    attempts.Add(item: session.Team.Stop(agent: "builder-1"));
                    delegation = await SubAgentTestSupport.Delegate(session: session, task: "nested");
                    return SubAgentTestSupport.Answer(content: "did it myself");
                }
            };
            session = SubAgentTestSupport.Session(runner: runner);

            SubAgentControlResult outer = session.Team.Start(subAgentId: "builder", task: "Build");

            Assert.IsTrue(condition: outer.Ok);
            Assert.AreEqual(expected: 4, actual: attempts.Count);
            foreach (SubAgentControlResult attempt in attempts)
                Assert.AreEqual(expected: SubAgentErrorCode.NestedDelegation, actual: attempt.ErrorCode,
                    message: attempt.Action.ToString());

            Assert.AreEqual(expected: SubAgentErrorCode.NestedDelegation, actual: delegation.ErrorCode);
            Assert.IsFalse(condition: session.Team.IsInsideMemberRun, message: "The lead's own flow is not marked.");
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
        }

        [Test]
        public void NoRecursion_TheTeamToolsNeverReachASubAgentRequest()
        {
            SubAgentDefinition sneaky = new(id: "helper", roleId: "Builder", description: "Helps.",
                allowedToolNames: new[] { "world_command", "renamed_start" });
            AiTaskRequest request = SubAgentRequestFactory.Create(definition: sneaky, task: "task", context: "",
                parent: SubAgentTestSupport.Parent(),
                planId: "plan", taskId: "helper-1", attempt: 1, delegateToolName: DelegateTaskTool.DefaultName,
                guardedToolNames: new[] { "renamed_start" });

            CollectionAssert.AreEquivalent(expected: new[] { "world_command" },
                actual: ((SubAgentToolCallGate)request.ToolCallGate).CallableToolNames);
            Assert.AreEqual(expected: SubAgentToolCallGate.NotThisAgentsToolCode,
                actual: request.ToolCallGate.Check(toolName: "renamed_start").Code);
            ArgumentException refused = Assert.Throws<ArgumentException>(() =>
                new SubAgentDefinition(id: "helper", roleId: "Builder", description: "Helps.",
                    allowedToolNames: new[] { SubAgentTeamToolNames.Start }));
            StringAssert.Contains(expected: SubAgentTeamToolNames.Start, actual: refused.Message);
        }

        [Test]
        public void StopAll_StopsEveryMember_DropsTheNotices_AndCancelsTheLeadToken()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions { MaxParallelSubAgents = 2 });
            team.Start(subAgentId: "builder", task: "one");
            team.Start(subAgentId: "scripter", task: "two");
            CancellationToken lead = team.LeadToken;
            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "two done"));
            Assert.AreEqual(expected: 1, actual: team.PendingNotices);

            bool stopped = team.StopAll();

            Assert.IsTrue(condition: stopped);
            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested);
            Assert.AreEqual(expected: 0, actual: team.PendingNotices,
                message: "Nothing of the stopped work reaches the lead.");
            Assert.IsTrue(condition: lead.IsCancellationRequested,
                message: "A lead turn linked to the team stops too.");
            Assert.IsFalse(condition: team.LeadToken.IsCancellationRequested,
                message: "The next lead turn gets a live token.");
            Assert.AreEqual(expected: SubAgentMemberState.Stopped, actual: team.Snapshot()[index: 0].State);
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: team.Snapshot()[index: 1].State,
                message: "A finished member stays finished.");
            Assert.IsFalse(condition: team.StopAll(), message: "A second Stop finds nothing.");
        }

        [Test]
        public void Tools_ReturnTheContractJson_AndCarryTheWaitingNoticesOnce()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            AgentStartTool start = (AgentStartTool)session.TeamTools[index: 0];
            AgentReadTool read = (AgentReadTool)session.TeamTools[index: 2];

            JObject started = JObject.Parse(json: start.ExecuteAsync(subagent: "builder", task: "Build a hut").Result);
            JObject listed = JObject.Parse(json: read.ExecuteAsync().Result);

            Assert.AreEqual(expected: true, actual: (bool)started[propertyName: "ok"]);
            Assert.AreEqual(expected: "builder-1", actual: (string)started[propertyName: "agent"]);
            Assert.AreEqual(expected: "t1", actual: (string)started[propertyName: "task_id"]);
            Assert.AreEqual(expected: "t1", actual: (string)listed[propertyName: "agents"][key: 0][key: "task_id"]);
            Assert.AreEqual(expected: "finished", actual: (string)started[propertyName: "state"],
                message: "This runner answers at once.");
            Assert.AreEqual(expected: "task t1 (builder-1): finished: answer to: Build a hut",
                actual: (string)started[propertyName: "news"][key: 0],
                message: "The notice rides on the next tool result.");
            Assert.IsNull(anObject: listed[propertyName: "news"], message: "A notice is delivered once.");
            Assert.AreEqual(expected: SubAgentTeamToolNames.Start, actual: start.Name);
            StringAssert.Contains(expected: "- builder: Builds structures in the world.", actual: start.Description);
            Assert.IsFalse(condition: start.IsMutating, message: "Several starts of one batch may run together.");
        }

        [Test]
        public async Task ModelTools_SendReadAndCloseTheTaskId()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            using SubAgentTeam team = Team(runner: runner);
            SubAgentControlResult started = team.Start(subAgentId: "builder", task: "Build a hut");
            AgentSendTool send = new(team: team);
            AgentReadTool read = new(team: team);
            AgentStopTool stop = new(team: team);
            AIFunction sendFunction = send.CreateAIFunction();
            AIFunction stopFunction = stop.CreateAIFunction();
            StringAssert.Contains(expected: "\"task_id\"", actual: sendFunction.JsonSchema.GetRawText());
            StringAssert.DoesNotContain(expected: "\"agent\"", actual: stopFunction.JsonSchema.GetRawText());

            object reply = await sendFunction.InvokeAsync(arguments: new AIFunctionArguments
            {
                [key: "task_id"] = started.TaskId,
                [key: "message"] = "Use stone."
            });
            JObject sent = JObject.Parse(json: SubAgentTestSupport.AsText(raw: reply));
            Assert.AreEqual(expected: true, actual: (bool)sent[propertyName: "ok"]);
            Assert.AreEqual(expected: started.TaskId, actual: (string)sent[propertyName: "task_id"]);

            reply = await read.CreateAIFunction().InvokeAsync(arguments: new AIFunctionArguments
                { [key: "task_id"] = started.TaskId });
            JObject current = JObject.Parse(json: SubAgentTestSupport.AsText(raw: reply));
            Assert.AreEqual(expected: 1, actual: (int)current[propertyName: "pending"]);
            Assert.AreEqual(expected: started.TaskId, actual: (string)current[propertyName: "task_id"]);

            reply = await stopFunction.InvokeAsync(arguments: new AIFunctionArguments
            {
                [key: "task_id"] = started.TaskId,
                [key: "reason"] = "abandoned"
            });
            JObject closed = JObject.Parse(json: SubAgentTestSupport.AsText(raw: reply));
            Assert.AreEqual(expected: "abandoned", actual: (string)closed[propertyName: "state"]);
            Assert.AreEqual(expected: started.TaskId, actual: (string)closed[propertyName: "task_id"]);
            Assert.AreEqual(expected: SubAgentErrorCode.TaskClosed,
                actual: team.SendTask(taskId: started.TaskId, message: "Try again.").ErrorCode);
        }

        [Test]
        public void ClosedTaskIdCannotControlAWorkerReusedByTheHost()
        {
            ScriptedSubAgentRunner runner = new();
            using SubAgentTeam team = Team(runner: runner);
            SubAgentControlResult first = team.Start(subAgentId: "builder", task: "Build a hut");
            SubAgentControlResult next = team.Send(agent: first.Agent, message: "Build a tower");
            Assert.IsTrue(condition: next.Ok);
            Assert.AreEqual(expected: first.Agent, actual: next.Agent);
            Assert.AreNotEqual(expected: first.TaskId, actual: next.TaskId);

            Assert.AreEqual(expected: SubAgentErrorCode.UnknownTask,
                actual: team.StopTask(taskId: first.TaskId, reason: "abandoned").ErrorCode);
            Assert.AreEqual(expected: SubAgentErrorCode.UnknownTask,
                actual: team.SendTask(taskId: first.TaskId, message: "Try again.").ErrorCode);
            Assert.AreEqual(expected: SubAgentErrorCode.UnknownTask,
                actual: team.SendTask(taskId: first.Agent, message: "Try the worker name.").ErrorCode);
            Assert.AreEqual(expected: SubAgentMemberState.Finished,
                actual: team.ReadTask(taskId: next.TaskId).State);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
        }

        /// <summary>
        /// WebGL-safe scheduling: a start made with the host context cleared (a tool body continuing inline after a
        /// MEAI await) does not run there; the turn starts on the context the team was created on and resumes there
        /// after its await, with no thread and no timer, under a single-threaded pumped context like a player's.
        /// </summary>
        [Test]
        public void Scheduling_AStartWithTheHostContextCleared_RunsAndResumesOnTheHostContext()
        {
            PumpedSynchronizationContext.Run(body: SchedulingAsync);
        }

        private async Task SchedulingAsync()
        {
            SynchronizationContext home = SynchronizationContext.Current;
            List<SynchronizationContext> runContexts = new();
            TaskCompletionSource<LlmCompletionResult> model = new(creationOptions: TaskCreationOptions.None);
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, token) =>
                {
                    runContexts.Add(item: SynchronizationContext.Current);
                    return model.Task;
                }
            };
            SubAgentTeam team = Team(runner: runner);
            SynchronizationContext noticeContext = null;
            team.NoticeQueued += _ => noticeContext = SynchronizationContext.Current;

            SubAgentControlResult started;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            try
            {
                started = team.Start(subAgentId: "builder", task: "Build");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: home);
            }

            Assert.AreEqual(expected: SubAgentMemberState.Queued, actual: started.State,
                message: "The turn was handed to the host context.");
            Assert.AreEqual(expected: 0, actual: runner.Requests.Count);
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => runner.Requests.Count == 1));
            Assert.AreSame(expected: home, actual: runContexts[index: 0],
                message: "The run started on the host context.");

            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            try
            {
                model.SetResult(result: SubAgentTestSupport.Answer(content: "built"));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: home);
            }

            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => noticeContext != null));
            Assert.AreSame(expected: home, actual: noticeContext,
                message: "After its await the member resumed on the host context.");
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: team.Snapshot()[index: 0].State);
        }

        private static SubAgentTeam Team(ScriptedSubAgentRunner runner, OrchestratorModeOptions options = null)
        {
            return new SubAgentTeam(id: "conversation-1", options: options ?? new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[]
                    { SubAgentTestSupport.Builder(), SubAgentTestSupport.Scripter() }),
                runner: runner);
        }
    }
}
