using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// Integration change I7: the overlay's status line carries the plan line of its own lead turn, the feed gets
    /// one line per sub-agent task start and finish and one when the plan ends (never repeated), and the
    /// <c>/orchestrator</c> command switches the mode. Also the overlay member the bridge needs,
    /// <see cref="AgentStatusTracker.SetDetail"/>.
    /// </summary>
    [TestFixture]
    public sealed class OrchestrationChatOverlayBridgeEditModeTests
    {
        [Test]
        public async Task StatusLine_ShowsThePlanOfTheOverlaysOwnTurn_AndClearsForAnotherTurn()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            LeadTurn turn = await driver.BeginTurnAsync(request: ChatTurn(text: "castle", trace: "overlay-trace"),
                cancellationToken: CancellationToken.None);
            turn.Session.DeclareTool.Declare(tasks: "builder: walls\nbuilder: towers");
            Task<SubAgentDelegationResult> delegation =
                SubAgentTestSupport.Delegate(session: turn.Session, task: "Build the walls", taskId: "t1");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => runner.Requests.Count == 1));
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0);
            status.ToolStarted(toolName: DelegateTaskTool.DefaultName);
            string activeTrace = "overlay-trace";
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: status, () => activeTrace,
                messages: null);

            bridge.Tick();
            string planLine = status.Format(now: 0);
            activeTrace = "another-turn";
            bridge.Tick();
            string otherLine = status.Format(now: 0);

            StringAssert.Contains(expected: "builder", actual: planLine);
            StringAssert.Contains(expected: "0/2", actual: planLine);
            StringAssert.DoesNotContain(expected: DelegateTaskTool.DefaultName, actual: planLine,
                message: "The plan line replaces the tool name.");
            StringAssert.Contains(expected: DelegateTaskTool.DefaultName, actual: otherLine,
                message: "Another turn keeps its own status.");

            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "walls up"));
            await delegation;
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
        }

        [TestCase(true, "builder|done: walls", "|Plan done 1/1.")]
        [TestCase(false, "builder|not done: Finish the walls", "|Plan not done 0/1.")]
        public async Task Feed_GetsOneLinePerTaskChange_AndOneWhenThePlanEnds(
            bool done, string finalTaskRow, string finalPlanRow)
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            RecordingMessages messages = new();
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: messages);
            LeadTurn turn = await driver.BeginTurnAsync(request: ChatTurn(text: "castle", trace: "lead"),
                cancellationToken: CancellationToken.None);
            turn.Session.DeclareTool.Declare(tasks: "builder: walls");

            bridge.Tick();
            Task<SubAgentDelegationResult> delegation =
                SubAgentTestSupport.Delegate(session: turn.Session, task: "Build the walls", taskId: "t1");
            await SubAgentTestSupport.EventuallyAsync(() => runner.Requests.Count == 1);
            bridge.Tick();
            bridge.Tick();
            runner.Held[index: 0].SetResult(result: done
                ? SubAgentTestSupport.Answer(content: "walls up")
                : SubAgentTestSupport.Incomplete(remaining: "Finish the walls"));
            await delegation;
            bridge.Tick();
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
            bridge.Tick();
            bridge.Tick();

            CollectionAssert.AreEqual(expected: new[]
            {
                "builder|planned: walls",
                "builder|working on: walls",
                finalTaskRow,
                finalPlanRow
            }, actual: messages.Lines);
        }

        [TestCase("done_by_lead", "done by lead: walls", "Plan done 1/1.")]
        [TestCase("abandoned", "abandoned: walls", "Plan not done 0/1.")]
        public async Task ResolvingABudgetExhaustedPlan_ReplacesStatusAndEmitsTheResolution(
            string resolution, string taskRow, string finalRow)
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Finish the walls"))
            };
            OrchestratorChatDriver driver = CreateDriver(runner: runner, maxCalls: 1);
            RecordingMessages messages = new();
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0);
            using OrchestrationChatOverlayBridge bridge = new(driver: driver, status: status,
                activeTraceId: () => "lead", messages: messages);
            LeadTurn turn = await driver.BeginTurnAsync(request: ChatTurn(text: "castle", trace: "lead"),
                cancellationToken: CancellationToken.None);
            turn.Session.DeclareTool.Declare(tasks: "builder: walls");
            await SubAgentTestSupport.Delegate(session: turn.Session, task: "Build the walls", taskId: "t1");
            await SubAgentTestSupport.Delegate(session: turn.Session, task: "Finish the walls", taskId: "t1");
            bridge.Tick();
            StringAssert.Contains(expected: "budget exhausted", actual: status.Detail);

            await turn.Session.DeclareTool.ExecuteAsync(tasks: "", cancellationToken: CancellationToken.None,
                task_id: "t1", resolution: resolution);
            bridge.Tick();
            StringAssert.DoesNotContain(expected: "budget exhausted", actual: status.Detail);
            CollectionAssert.Contains(collection: messages.Lines, actual: "builder|" + taskRow);
            SubAgentDelegationResult refused =
                await SubAgentTestSupport.Delegate(session: turn.Session, task: "Build a gate");
            Assert.AreEqual(expected: SubAgentErrorCode.CallBudgetExhausted, actual: refused.ErrorCode);
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
            bridge.Tick();
            CollectionAssert.Contains(collection: messages.Lines, actual: "|" + finalRow);
            Assert.IsFalse(condition: messages.Lines.Exists(match: line => line.Contains(value: "budget exhausted")));
        }

        [Test]
        public void Command_SwitchesTheModeOnAndOff_AndRefusesAnUnknownArgument()
        {
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: null);
            ChatCommandRegistry registry = new();
            bridge.RegisterCommand(registry: registry);

            ChatCommandResult off = bridge.HandleCommand(argument: "off");
            bool afterOff = driver.IsActive;
            ChatCommandResult on = bridge.HandleCommand(argument: "ON");
            ChatCommandResult status = bridge.HandleCommand(argument: "");
            ChatCommandResult unknown = bridge.HandleCommand(argument: "maybe");

            Assert.IsFalse(condition: afterOff);
            Assert.IsTrue(condition: driver.IsActive);
            Assert.AreEqual(expected: ChatCommandOutcome.Handled, actual: off.Outcome);
            Assert.AreEqual(expected: ChatCommandOutcome.Handled, actual: on.Outcome);
            StringAssert.Contains(expected: "is on", actual: status.Reply);
            Assert.AreEqual(expected: ChatCommandOutcome.Failed, actual: unknown.Outcome);
            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "lead", command: out IChatCommand command),
                message: "The alias /lead is registered too.");
            Assert.AreEqual(expected: OrchestrationChatOverlayBridge.CommandName, actual: command.Name);
            bridge.Dispose();
            Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: OrchestrationChatOverlayBridge.CommandName,
                command: out _));
        }

        [Test]
        public void StatusDetail_ReplacesThinkingAndTools_ButNotAnswering_AndClearsWithTheTurn()
        {
            AgentStatusTracker status = new();
            status.SetDetail(detail: "ignored while idle");
            Assert.AreEqual(expected: "", actual: status.Detail);

            status.BeginTurn(now: 0);
            status.SetDetail(detail: "builder: walls 1/3");
            string thinking = status.Format(now: 0);
            status.ToolStarted(toolName: "delegate_task");
            string tool = status.Format(now: 0);
            status.ToolCompleted(toolName: "delegate_task");
            status.MarkAnswering();
            string answering = status.Format(now: 0);
            int version = status.Version;
            status.SetDetail(detail: "builder: walls 1/3");
            int unchanged = status.Version;
            status.EndTurn();

            Assert.AreEqual(expected: "builder: walls 1/3", actual: thinking);
            Assert.AreEqual(expected: "builder: walls 1/3", actual: tool);
            Assert.AreEqual(expected: new ChatOverlayOptions().AnsweringText, actual: answering);
            Assert.AreEqual(expected: version, actual: unchanged, message: "Setting the same detail changes nothing.");
            Assert.AreEqual(expected: "", actual: status.Detail);
        }

        private static AiTaskRequest ChatTurn(string text, string trace)
        {
            return new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = text,
                SourceTag = OrchestratorChatDriver.ChatSourceTag,
                TraceId = trace,
                ActorContext = SubAgentTestSupport.Actor()
            };
        }

        private static OrchestratorChatDriver CreateDriver(IAiTaskResultService runner, int maxCalls = 64)
        {
            return new OrchestratorChatDriver(sessions: new OrchestratorSessionRegistry(
                options: new OrchestratorModeOptions { Enabled = true, Style = OrchestrationStyle.Plan,
                    MaxSubAgentCallsPerPlan = maxCalls },
                subAgents: new SubAgentRegistry(definitions: new[]
                    { SubAgentTestSupport.Builder(), SubAgentTestSupport.Scripter() }),
                subAgentRunner: runner));
        }

        private sealed class RecordingMessages : IChatOverlayMessages
        {
            public List<string> Lines { get; } = new();

            public void PostSystemMessage(string text)
            {
                Lines.Add(item: "|" + text);
            }

            public void PostMessage(string speaker, string text, ChatFeedLineKind kind = ChatFeedLineKind.System)
            {
                Lines.Add(item: speaker + "|" + text);
            }
        }
    }
}
