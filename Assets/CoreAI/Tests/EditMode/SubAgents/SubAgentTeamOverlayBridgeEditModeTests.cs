using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// What the player sees of Team-style sub-agents in the in-world chat: one feed line per state change (started,
    /// working, got a message, finished, stopped), the busy sub-agents on the status line between turns (the
    /// tracker's background detail) and while the agent thinks, the wake turn run as an overlay host turn (and handed
    /// back when the overlay refuses it), and <c>/agents</c>.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentTeamOverlayBridgeEditModeTests
    {
        /// <summary>WHY one actor: its session id is part of the conversation key a wake must find again.</summary>
        private static readonly ActorContext Player = SubAgentTestSupport.Actor();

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
        public void Feed_GetsOneLinePerSubAgentChange_AndNeverRepeatsOne()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            RecordingMessages messages = new();
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: messages);
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "build", trace: "lead-1"),
                cancellationToken: CancellationToken.None).Result;
            SubAgentTeam team = turn.Session.Team;

            team.Start(subAgentId: "builder", task: "Build a tower", label: "tower");
            bridge.Tick();
            team.Send(agent: "builder-1", message: "make it taller");
            bridge.Tick();
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "tower built"));
            bridge.Tick();
            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "taller now\nsecond line"));
            bridge.Tick();
            team.Send(agent: "builder-1", message: "add a flag");
            bridge.Tick();
            team.Stop(agent: "builder-1");
            bridge.Tick();
            bridge.Tick();

            CollectionAssert.AreEqual(expected: new[]
            {
                "builder-1|started: tower",
                "builder-1|got a message",
                "builder-1|working on: tower",
                "builder-1|finished: taller now",
                "builder-1|working on: tower",
                "builder-1|stopped"
            }, actual: messages.Lines);
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void IncompleteReplies_AddNotFinishedAndPausedRows()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner,
                options: new OrchestratorModeOptions { Enabled = true, MaxSubAgentAutoContinues = 1 });
            RecordingMessages messages = new();
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: messages);
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "build", trace: "lead-1"),
                cancellationToken: CancellationToken.None).Result;
            turn.Session.Team.Start(subAgentId: "builder", task: "Build a tower");
            bridge.Tick();

            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Incomplete(remaining: "Add the roof"));
            bridge.Tick();
            bridge.Tick();
            Assert.AreEqual(expected: 2, actual: messages.Lines.Count);
            Assert.AreEqual(expected: "builder-1|not finished: Add the roof", actual: messages.Lines[index: 1]);
            StringAssert.StartsWith(expected: "builder-1 not finished: Add the roof", actual: bridge.TeamLine);

            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Incomplete(remaining: "Add the roof"));
            bridge.Tick();
            Assert.AreEqual(expected: 3, actual: messages.Lines.Count);
            StringAssert.StartsWith(expected: "builder-1|paused: stopped without finishing: Add the roof",
                actual: messages.Lines[index: 2]);
            StringAssert.StartsWith(expected: "builder-1 paused: stopped without finishing: Add the roof",
                actual: bridge.TeamLine);

            turn.Session.Team.Send(agent: "builder-1", message: "Add the roof now");
            runner.Held[index: 2].SetResult(result: SubAgentTestSupport.Answer(content: "The tower has a roof"));
            bridge.Tick();
            Assert.AreEqual(expected: 4, actual: messages.Lines.Count);
            Assert.AreEqual(expected: "builder-1|finished: The tower has a roof", actual: messages.Lines[index: 3]);
            Assert.AreEqual(expected: "", actual: bridge.TeamLine);
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void TaskRows_KeepOneRowThroughIncompletePausedAndFinishedStates()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner,
                options: new OrchestratorModeOptions { Enabled = true, MaxSubAgentAutoContinues = 1 });
            RecordingTaskRows messages = new();
            using OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: messages);
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "build", trace: "lead-1"),
                cancellationToken: CancellationToken.None).Result;
            SubAgentTeam team = turn.Session.Team;
            team.Start(subAgentId: "builder", task: "Build a tower", label: "tower");
            bridge.Tick();
            ChatFeedLine row = messages.Feed.Lines[index: 0];
            Assert.AreEqual(expected: "working on: tower", actual: row.Text);
            int changes = 0;
            messages.Feed.LineChanged += line => changes++;
            string reason = "Add the roof " + new string(c: 'x', count: 200) + "\nCheck the corners.";
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Incomplete(remaining: reason));
            bridge.Tick();
            bridge.Tick();
            Assert.AreEqual(expected: 1, actual: changes);
            StringAssert.StartsWith(expected: "not finished: Add the roof", actual: row.Text);
            StringAssert.EndsWith(expected: "...", actual: row.Text);
            Assert.AreEqual(expected: "not finished: " + reason, actual: row.TaskStatusDetails);

            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Incomplete(remaining: reason));
            bridge.Tick();
            bridge.Tick();
            Assert.AreEqual(expected: 1, actual: messages.Feed.Lines.Count);
            Assert.AreSame(expected: row, actual: messages.Feed.Lines[index: 0]);
            Assert.AreEqual(expected: 2, actual: changes);
            StringAssert.StartsWith(expected: "paused: ", actual: row.Text);
            StringAssert.Contains(expected: "Check the corners.", actual: row.TaskStatusDetails);

            team.Send(agent: "builder-1", message: "Add the roof now");
            runner.Held[index: 2].SetResult(result: SubAgentTestSupport.Answer(content: "The tower has a roof"));
            bridge.Tick();
            Assert.AreEqual(expected: 1, actual: messages.Feed.Lines.Count);
            Assert.AreEqual(expected: "finished: The tower has a roof", actual: row.Text);

            team.Send(agent: "builder-1", message: "Build another tower");
            bridge.Tick();
            Assert.AreEqual(expected: 2, actual: messages.Feed.Lines.Count);
            Assert.AreEqual(expected: "finished: The tower has a roof", actual: row.Text);
            Assert.AreNotEqual(expected: row.Id, actual: messages.Feed.Lines[index: 1].Id);
            StringAssert.Contains(expected: "Build another tower", actual: messages.Feed.Lines[index: 1].Text);
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
            driver.StopAll();
        }

        [Test]
        public void TaskRows_RecreateAnEvictedRowOnTheNextChange()
        {
            ChatFeed feed = new(maxLines: 2);
            feed.UpsertTaskStatus(key: "tower", speaker: "builder-1", text: "started",
                details: "started", now: 0d);
            ChatFeedLine first = feed.Lines[index: 0];
            feed.Add(kind: ChatFeedLineKind.Player, speaker: "You", text: "first", now: 1d);
            feed.Add(kind: ChatFeedLineKind.Player, speaker: "You", text: "second", now: 2d);

            feed.UpsertTaskStatus(key: "tower", speaker: "builder-1", text: "finished",
                details: "The tower is ready.", now: 3d);

            Assert.IsTrue(condition: first.IsRemoved);
            Assert.AreEqual(expected: 2, actual: feed.Lines.Count);
            Assert.AreEqual(expected: "second", actual: feed.Lines[index: 0].Text);
            Assert.AreEqual(expected: "finished", actual: feed.Lines[index: 1].Text);
            Assert.AreEqual(expected: 3d, actual: feed.Lines[index: 1].LastActivityAt);
        }

        [TestCase(OrchestrationStyle.Team)]
        [TestCase(OrchestrationStyle.Plan)]
        public void UnchangedStatusPolling_DoesNotAllocate(OrchestrationStyle style)
        {
            long allocationCheck = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(obj: new byte[128]);
            if (GC.GetAllocatedBytesForCurrentThread() == allocationCheck)
                Assert.Ignore(message: "The runtime does not report thread allocations.");

            SimulatedOrchestrationClock clock = new();
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner,
                options: new OrchestratorModeOptions { Enabled = true, Style = style }, clock: clock);
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "build", trace: "lead-1"),
                cancellationToken: CancellationToken.None).Result;
            if (style == OrchestrationStyle.Team)
                turn.Session.Team.Start(subAgentId: "builder", task: "Build a tower", label: "tower");
            else
                turn.Session.DeclareTool.Declare(tasks: "builder: tower");

            RecordingTaskRows messages = new();
            AgentStatusTracker status = new();
            status.BeginTurn(now: clock.NowSeconds);
            using OrchestrationChatOverlayBridge bridge = new(driver: driver, status: status,
                activeTraceId: () => "lead-1", messages: messages);
            const int samples = 10_000;
            for (int i = 0; i < samples; i++) bridge.Tick();

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < samples; i++) bridge.Tick();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
            driver.StopAll();
            Assert.AreEqual(expected: 0L, actual: allocated, message: $"{style}, {samples} unchanged ticks.");
        }

        [Test]
        public void StatusPolling_RefreshesElapsedTimeAndDropsRemovedSessions()
        {
            SimulatedOrchestrationClock clock = new();
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner, clock: clock);
            OrchestratorSession session = driver.Sessions.GetOrCreate(conversationKey: "viewed");
            session.Team.Start(subAgentId: "builder", task: "Build a tower");
            using OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: new RecordingTaskRows());
            bridge.Tick();
            Assert.AreEqual(expected: "builder-1 working", actual: bridge.TeamLine);

            clock.Advance(seconds: 9d);
            bridge.Tick();
            Assert.AreEqual(expected: "builder-1 working", actual: bridge.TeamLine);

            clock.Advance(seconds: 1d);
            bridge.Tick();
            StringAssert.Contains(expected: "10s", actual: bridge.TeamLine);

            driver.Sessions.Remove(conversationKey: "viewed");
            bridge.Tick();
            Assert.AreEqual(expected: "", actual: bridge.TeamLine);
        }

        [Test]
        public async Task PlanTaskRow_KeepsFullReasonWhenTheStateAndPreviewDidNotChange()
        {
            int runs = 0;
            string commonReason = "Work left on the tower: " + new string(c: 'x', count: 200);
            string firstReason = commonReason + "\nPlace the walls.";
            string secondReason = commonReason + "\nFit the door.";
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: ++runs == 1
                    ? firstReason
                    : secondReason))
            };
            OrchestratorChatDriver driver = CreateDriver(runner: runner, options: new OrchestratorModeOptions
            {
                Enabled = true,
                Style = OrchestrationStyle.Plan,
                MaxSubAgentAutoContinues = 0
            });
            RecordingTaskRows messages = new();
            using OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: messages);
            LeadTurn turn = await driver.BeginTurnAsync(request: ChatTurn(text: "build", trace: "lead-1"),
                cancellationToken: CancellationToken.None);
            turn.Session.DeclareTool.Declare(tasks: "builder: tower");

            await SubAgentTestSupport.Delegate(session: turn.Session, task: "Build the tower", taskId: "t1");
            bridge.Tick();
            ChatFeedLine row = messages.Feed.Lines[index: 0];
            string preview = row.Text;
            Assert.Less(arg1: preview.Length, arg2: commonReason.Length);
            Assert.AreEqual(expected: "not done: " + firstReason, actual: row.TaskStatusDetails);
            await SubAgentTestSupport.Delegate(session: turn.Session, task: "Continue the tower", taskId: "t1");
            bridge.Tick();

            Assert.AreEqual(expected: 1, actual: messages.Feed.Lines.Count);
            Assert.AreSame(expected: row, actual: messages.Feed.Lines[index: 0]);
            Assert.AreEqual(expected: preview, actual: row.Text);
            Assert.AreEqual(expected: "not done: " + secondReason, actual: row.TaskStatusDetails);
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void ScopedTranscript_OnlyPostsRowsForTheRequestedConversation()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            RecordingMessages messages = new();
            using OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: messages);
            OrchestratorSession shown = driver.Sessions.GetOrCreate(conversationKey: "shown");
            OrchestratorSession hidden = driver.Sessions.GetOrCreate(conversationKey: "hidden");
            shown.Team.Start(subAgentId: "builder", task: "Show this job");
            hidden.Team.Start(subAgentId: "builder", task: "Private job");

            bridge.TickTranscript(session: shown);
            bridge.TickTranscript(session: shown);

            CollectionAssert.AreEqual(expected: new[] { "builder-1|finished: answer to: Show this job" },
                actual: messages.Lines);
        }

        [Test]
        public void StatusLine_ShowsBusySubAgentsBetweenTurns_AndWhileTheAgentThinks()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner,
                options: new OrchestratorModeOptions { Enabled = true, MaxParallelSubAgents = 1 });
            AgentStatusTracker status = new();
            string activeTrace = "";
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: status, () => activeTrace,
                messages: null);
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "build", trace: "lead-1"),
                cancellationToken: CancellationToken.None).Result;
            turn.Session.Team.Start(subAgentId: "builder", task: "Build a tower");
            turn.Session.Team.Start(subAgentId: "scripter", task: "Script the door");
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);

            bridge.Tick();
            string idle = status.Format(now: 0);
            string teamLine = bridge.TeamLine;
            LeadTurn next = driver.BeginTurnAsync(request: ChatTurn(text: "hi", trace: "lead-2"),
                cancellationToken: CancellationToken.None).Result;
            activeTrace = "lead-2";
            status.BeginTurn(now: 0);
            bridge.Tick();
            string thinking = status.Format(now: 0);
            status.ToolStarted(toolName: "execute_lua");
            bridge.Tick();
            string tool = status.Format(now: 0);
            driver.StopAll();
            status.EndTurn();
            bridge.Tick();

            Assert.AreEqual(expected: "builder-1 working; scripter-1 started", actual: idle);
            Assert.AreEqual(expected: "builder-1 working; scripter-1 started", actual: teamLine);
            Assert.AreEqual(expected: "builder-1 working; scripter-1 started", actual: thinking);
            StringAssert.Contains(expected: "execute_lua", actual: tool,
                message: "The agent's own tool call keeps its status.");
            Assert.AreEqual(expected: "", actual: status.Format(now: 0), message: "Nothing is busy after Stop.");
            driver.EndTurn(turn: next, outcome: OrchestrationPlanState.Cancelled);
        }

        [Test]
        public void WakeTurn_RunsAsAnOverlayHostTurn_AndIsHandedBackWhenTheOverlayRefuses()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            List<ChatOverlayHostTurnRequest> hostTurns = new();
            bool accept = false;
            bool overlayBusy = true;
            string activeTrace = "overlay-1";
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: new AgentStatusTracker(),
                () => activeTrace, messages: null,
                request =>
                {
                    hostTurns.Add(item: request);
                    return accept;
                },
                () => overlayBusy);
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "build", trace: "overlay-1"),
                cancellationToken: CancellationToken.None).Result;
            OrchestratorSession session = turn.Session;
            session.Team.Start(subAgentId: "builder", task: "Build a tower");
            bridge.Tick();
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
            activeTrace = "";
            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "tower built"));

            bridge.Tick();
            Assert.IsEmpty(collection: hostTurns, message: "No wake while the overlay runs a turn.");
            overlayBusy = false;
            bridge.Tick();
            Assert.AreEqual(expected: 1, actual: hostTurns.Count);
            Assert.AreEqual(expected: 1, actual: session.Team.PendingNotices,
                message: "A refused wake hands its notice back.");

            accept = true;
            bridge.Tick();

            Assert.AreEqual(expected: 2, actual: hostTurns.Count);
            ChatOverlayHostTurnRequest wake = hostTurns[index: 1];
            Assert.IsTrue(condition: wake.IsSubAgentWake);
            StringAssert.Contains(expected: "task t1 (builder-1): finished: tower built", actual: wake.Text);
            Assert.IsTrue(condition: wake.ShowAnswer, message: "The agent's report streams into the chat.");
            Assert.AreEqual(expected: ExampleAgentRoleIds.Creator, actual: wake.RoleId);
            Assert.AreEqual(expected: 0, actual: session.Team.PendingNotices);
            AiTaskRequest wakeChat = ChatTurn(text: wake.Text, trace: wake.TraceId);
            LeadTurn wakeTurn = driver.BeginTurnAsync(request: wakeChat, cancellationToken: CancellationToken.None)
                .Result;
            Assert.IsTrue(condition: wakeTurn.IsWake, message: "The host turn reaches the driver as the wake.");
            Assert.IsTrue(condition: wakeTurn.Request.IsSubAgentWake);
            driver.EndTurn(turn: wakeTurn, outcome: OrchestrationPlanState.Completed);
        }

        [Test]
        public void AgentsCommand_ListsEverySubAgentAndItsState()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: null, activeTraceId: null,
                messages: null);
            ChatCommandRegistry registry = new();
            bridge.RegisterCommand(registry: registry);
            ChatCommandResult empty = bridge.HandleAgentsCommand();
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "build", trace: "lead-1"),
                cancellationToken: CancellationToken.None).Result;
            turn.Session.Team.Start(subAgentId: "builder", task: "Build a tower", label: "tower");

            ChatCommandResult listed = bridge.HandleAgentsCommand();
            ChatCommandResult status = bridge.HandleCommand(argument: "status");

            Assert.AreEqual(expected: "No sub-agents.", actual: empty.Reply);
            Assert.AreEqual(expected: "builder-1 (builder): working on tower", actual: listed.Reply);
            StringAssert.Contains(expected: "builder-1 (builder): working on tower", actual: status.Reply);
            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "subagents", command: out IChatCommand command));
            Assert.AreEqual(expected: OrchestrationChatOverlayBridge.AgentsCommandName, actual: command.Name);

            ChatCommandResult stopOne = bridge.HandleAgentsCommand(argument: "stop builder-1");
            ChatCommandResult stopAll = bridge.HandleAgentsCommand(argument: "stop");
            ChatCommandResult unknown = bridge.HandleAgentsCommand(argument: "stop painter-1");

            Assert.AreEqual(expected: "builder-1 stopped.", actual: stopOne.Reply);
            Assert.IsTrue(condition: runner.Tokens[index: 0].IsCancellationRequested,
                message: "Between turns too, the player can stop it.");
            Assert.AreEqual(expected: "No sub-agent is working.", actual: stopAll.Reply);
            Assert.AreEqual(expected: ChatCommandOutcome.Failed, actual: unknown.Outcome);
            bridge.Dispose();
            Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: OrchestrationChatOverlayBridge.AgentsCommandName,
                command: out _));
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
            driver.StopAll();
        }

        [Test]
        public void Feed_SaysOnceWhenAJobContinuesAfterATimeout_AndWhenItPausesWithItsWorkKept()
        {
            SimulatedOrchestrationClock clock = new();
            System.Threading.Tasks.TaskCompletionSource<LlmCompletionResult> firstStep =
                new(creationOptions: System.Threading.Tasks.TaskCreationOptions.None);
            LlmCompletionResult timedOut = new()
            {
                Ok = false, ErrorCode = LlmErrorCode.Timeout, Error = "the model server timed out"
            };
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, token) => firstStep.Task.IsCompleted
                    ? System.Threading.Tasks.Task.FromResult(result: timedOut)
                    : firstStep.Task
            };
            OrchestratorChatDriver driver = new(sessions: new OrchestratorSessionRegistry(
                options: new OrchestratorModeOptions { Enabled = true, MaxSubAgentAutoContinues = 1 },
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Scripter() }),
                subAgentRunner: runner, asyncMarshaler: clock));
            RecordingMessages messages = new();
            AgentStatusTracker status = new();
            OrchestrationChatOverlayBridge bridge = new(driver: driver, status: status, activeTraceId: null,
                messages: messages);
            LeadTurn turn = driver.BeginTurnAsync(request: ChatTurn(text: "race", trace: "lead-1"),
                cancellationToken: CancellationToken.None).Result;
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);

            turn.Session.Team.Start(subAgentId: "scripter", task: "Script a race", label: "race");
            bridge.Tick();
            firstStep.SetResult(result: timedOut);
            bridge.Tick();
            string waiting = status.Format(now: 0);
            bridge.Tick();
            clock.Advance(seconds: 2);
            bridge.Tick();

            CollectionAssert.AreEqual(expected: new[]
            {
                "scripter-1|started: race",
                "scripter-1|continuing after a timeout (1/1 without progress)"
            }, actual: messages.Lines.GetRange(index: 0, count: 2));
            Assert.AreEqual(expected: "scripter-1 continuing after a timeout (1/1 without progress)", actual: waiting);
            Assert.AreEqual(expected: 3, actual: messages.Lines.Count, message: string.Join(separator: "\n",
                values: messages.Lines));
            StringAssert.StartsWith(expected: "scripter-1|paused, work kept: ", actual: messages.Lines[index: 2]);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            driver.StopAll();
        }

        private static AiTaskRequest ChatTurn(string text, string trace)
        {
            return new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = text,
                SourceTag = OrchestratorChatDriver.ChatSourceTag,
                TraceId = trace,
                ActorContext = Player
            };
        }

        private static OrchestratorChatDriver CreateDriver(IAiTaskResultService runner,
            OrchestratorModeOptions options = null, IOrchestrationClock clock = null)
        {
            return new OrchestratorChatDriver(sessions: new OrchestratorSessionRegistry(
                options: options ?? new OrchestratorModeOptions { Enabled = true },
                subAgents: new SubAgentRegistry(definitions: new[]
                    { SubAgentTestSupport.Builder(), SubAgentTestSupport.Scripter() }),
                subAgentRunner: runner, clock: clock));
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

        private sealed class RecordingTaskRows : IChatOverlayMessages, IChatOverlayTaskStatus
        {
            public ChatFeed Feed { get; } = new();

            public void PostSystemMessage(string text) =>
                Feed.Add(kind: ChatFeedLineKind.System, speaker: "", text: text, now: 0d);

            public void PostMessage(string speaker, string text, ChatFeedLineKind kind = ChatFeedLineKind.System) =>
                Feed.Add(kind: kind, speaker: speaker, text: text, now: 0d);

            public void UpsertTaskStatus(string key, string speaker, string text, string details) =>
                Feed.UpsertTaskStatus(key: key, speaker: speaker, text: text, details: details, now: 0d);
        }
    }
}
