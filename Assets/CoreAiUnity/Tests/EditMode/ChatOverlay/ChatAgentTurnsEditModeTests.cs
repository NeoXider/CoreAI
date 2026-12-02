using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The player's agent for a chat drawn elsewhere (<see cref="ChatAgentTurns"/>): one turn at a time through the
    /// overlay's sender, visible text piece by piece, the status as a stream of changes (thinking, composing a tool
    /// call, running a tool, answering, retrying, the step count and the token estimate), tool-only turns, failures
    /// and cancel. Plus the two pieces the overlay gained for it: the surface switch and the line router, and the
    /// composing state and token count in the overlay's own status line.
    /// </summary>
    [TestFixture]
    public sealed class ChatAgentTurnsEditModeTests
    {
        private ScriptedTurnSender _sender;
        private FakeToolEventSource _tools;
        private ManualChatClock _clock;
        private ChatAgentSelector _agents;
        private ChatAgentTurns _turns;

        [SetUp]
        public void SetUp()
        {
            _sender = new ScriptedTurnSender();
            _tools = new FakeToolEventSource();
            _clock = new ManualChatClock();
            _agents = new ChatAgentSelector(initialRoleId: BuiltInAgentRoleIds.Agent,
                () => new[] { BuiltInAgentRoleIds.Agent, BuiltInAgentRoleIds.SmartChat });
            _turns = new ChatAgentTurns(sender: _sender, agents: _agents, models: new FakeModelSelector(),
                toolEvents: _tools, options: null, log: null,
                () => _clock.NowSeconds);
        }

        [TearDown]
        public void TearDown()
        {
            _turns.Dispose();
        }

        [Test]
        public async Task AskUserPostReturnsFalseForRejectedTextWithoutPostingToInbox()
        {
            AskUserSession questions = new();
            using ChatAgentTurns turns = new(sender: _sender, agents: _agents, questions: questions);
            ChatAgentTurn turn = turns.Start(text: "Choose a mode");
            AskUserTool tool = new(session: questions);
            Task<object> result = tool.InvokeJsonAsync(argumentsJson:
                "{\"questions\":[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]}");
            Assert.IsFalse(condition: turn.Post(text: new string(c: 'x', count: AskUserSession.MaxTextLength + 1)));
            Assert.IsNotNull(anObject: questions.Current);
            Assert.IsEmpty(collection: turn.Inbox.TakeUndelivered());
            Assert.IsTrue(condition: turn.Post(text: "Solo"));
            StringAssert.Contains(expected: "\"text\":\"Solo\"", actual: (string)await result);
            Assert.IsEmpty(collection: turn.Inbox.TakeUndelivered());
        }

        private sealed class Recorder
        {
            public readonly List<(string Text, bool StartsNew)> Pieces = new();
            public readonly List<ChatAgentStatus> Statuses = new();
            public readonly List<ChatAgentTurnResult> Ends = new();

            public Recorder(ChatAgentTurn turn)
            {
                turn.TextAdded += (text, startsNew) => Pieces.Add(item: (text, startsNew));
                turn.StatusChanged += Statuses.Add;
                turn.Ended += Ends.Add;
            }

            public ChatAgentStatus Last => Statuses[index: Statuses.Count - 1];
        }

        [Test]
        public void Start_SendsTheLineAsTheActiveRole_AndTheStatusIsThinking()
        {
            ChatAgentTurn turn = _turns.Start(text: "  build a tower  ");

            Assert.AreEqual(expected: 1, actual: _sender.Requests.Count);
            Assert.AreEqual(expected: "build a tower", actual: _sender.Requests[index: 0].Text);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: _sender.Requests[index: 0].RoleId);
            Assert.AreEqual(expected: turn.TraceId, actual: _sender.Requests[index: 0].TraceId,
                message: "tool events find the turn by this id");
            Assert.IsTrue(condition: _turns.IsBusy);
            Assert.AreEqual(expected: AgentStatusKind.Thinking, actual: turn.Status.State);
        }

        [Test]
        public void RoleOverride_AnswersThisTurnOnly()
        {
            _turns.Start(text: "hi", roleOverride: BuiltInAgentRoleIds.SmartChat);

            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: _sender.Requests[index: 0].RoleId);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: _turns.ActiveRoleId);
        }

        [Test]
        public void Text_ArrivesPieceByPiece_WithoutThinkBlocks_AndTheFirstPieceTrimmed()
        {
            Recorder recorder = new(turn: _turns.Start(text: "hi"));

            _sender.Stream(text: "<think>plan</think>  Hel");
            _sender.Stream(text: "lo");
            _sender.Stream(text: "Next part.", startsNewMessage: true);
            _sender.Complete();

            Assert.AreEqual(expected: "Hel", actual: recorder.Pieces[index: 0].Text);
            Assert.IsFalse(condition: recorder.Pieces[index: 0].StartsNew,
                message: "the first piece never starts a new message");
            Assert.AreEqual(expected: "lo", actual: recorder.Pieces[index: 1].Text);
            Assert.AreEqual(expected: ("Next part.", true), actual: recorder.Pieces[index: 2]);
            Assert.AreEqual(expected: 1, actual: recorder.Ends.Count);
            Assert.AreEqual(expected: ChatAgentTurnOutcome.Completed, actual: recorder.Ends[index: 0].Outcome);
            Assert.IsTrue(condition: recorder.Ends[index: 0].AnyText);
            Assert.IsFalse(condition: _turns.IsBusy, message: "the slot is free again");
        }

        [Test]
        public void Status_FollowsThisTurnsToolEvents_OnTheTick_AndCountsSteps()
        {
            ChatAgentTurn turn = _turns.Start(text: "build");
            Recorder recorder = new(turn: turn);

            _tools.Start(traceId: "someone-else", tool: "execute_lua");
            _tools.Start(traceId: turn.TraceId, tool: "execute_lua");
            Assert.AreEqual(expected: 0, actual: recorder.Statuses.Count,
                message: "events apply on the tick, on the chat's thread");
            _turns.Tick();

            Assert.AreEqual(expected: AgentStatusKind.RunningTool, actual: recorder.Last.State);
            Assert.AreEqual(expected: "execute_lua", actual: recorder.Last.Tool);
            Assert.AreEqual(expected: 1, actual: recorder.Last.Step);

            _tools.Fail(traceId: turn.TraceId, tool: "execute_lua");
            _turns.Tick();
            Assert.AreEqual(expected: AgentStatusKind.Retrying, actual: recorder.Last.State);
            Assert.AreEqual(expected: 1, actual: recorder.Last.Attempt);

            _tools.Start(traceId: turn.TraceId, tool: "execute_lua");
            _turns.Tick();
            Assert.AreEqual(expected: AgentStatusKind.RunningTool, actual: recorder.Last.State);
            Assert.AreEqual(expected: 2, actual: recorder.Last.Step);
            Assert.AreEqual(expected: 1, actual: recorder.Last.Attempt, message: "the repeated attempt is numbered");
        }

        [Test]
        public void ComposingChunk_ShowsTheToolBeingWritten_WithItsSize()
        {
            Recorder recorder = new(turn: _turns.Start(text: "build"));

            _sender.Observer.OnChunk(chunk: new LlmStreamChunk
            {
                GenerationInProgress = true, ComposingToolName = "execute_lua", ComposingToolCharacters = 512
            });

            Assert.AreEqual(expected: AgentStatusKind.ComposingTool, actual: recorder.Last.State);
            Assert.AreEqual(expected: "execute_lua", actual: recorder.Last.Tool);
            Assert.AreEqual(expected: 512, actual: recorder.Last.Characters);
            Assert.Greater(arg1: recorder.Last.Tokens, arg2: 0,
                message: "the arguments count towards the output tokens");
        }

        [Test]
        public void StreamedText_GrowsTheTokenEstimate()
        {
            Recorder recorder = new(turn: _turns.Start(text: "hi"));

            _sender.Stream(text: new string(c: 'a', count: 400));

            Assert.AreEqual(expected: AgentStatusKind.Answering, actual: recorder.Last.State);
            Assert.AreEqual(expected: 100, actual: recorder.Last.Tokens, message: "four characters a token by default");
        }

        [Test]
        public void ToolOnlyTurn_IsHeldBack_AndReportedAsDoneOrFailed()
        {
            Recorder done = new(turn: _turns.Start(text: "place a block"));
            _sender.Stream(text: "Tool call completed: execute_lua.");
            _sender.Complete();

            Assert.AreEqual(expected: 0, actual: done.Pieces.Count,
                message: "the orchestrator's sentence is not answer text");
            Assert.AreEqual(expected: ChatAgentToolOnly.Done, actual: done.Ends[index: 0].ToolOnly);
            Assert.AreEqual(expected: "Tool call completed: execute_lua.", actual: done.Ends[index: 0].ToolSummary);

            Recorder failed = new(turn: _turns.Start(text: "place a block"));
            _sender.Stream(text: "Tool calls failed: execute_lua: syntax error.");
            _sender.Complete();
            Assert.AreEqual(expected: ChatAgentToolOnly.Failed, actual: failed.Ends[index: 0].ToolOnly);
        }

        [Test]
        public void Negative_HeldToolSummary_ThenAFailure_EndsAsTheFailureAlone()
        {
            Recorder recorder = new(turn: _turns.Start(text: "place a block"));
            _sender.Stream(text: "Tool call completed: execute_lua.");
            _sender.Fail(kind: ChatOverlayTurnFailureKind.Timeout, message: "The assistant took too long to answer.");

            Assert.AreEqual(expected: ChatAgentTurnOutcome.TimedOut, actual: recorder.Ends[index: 0].Outcome);
            Assert.AreEqual(expected: "The assistant took too long to answer.",
                actual: recorder.Ends[index: 0].Message);
            Assert.AreEqual(expected: ChatAgentToolOnly.None, actual: recorder.Ends[index: 0].ToolOnly);
        }

        [Test]
        public void FailureChunk_EndsTheTurn_AndCancelsTheRequest()
        {
            Recorder recorder = new(turn: _turns.Start(text: "hi"));

            _sender.Observer.OnChunk(
                chunk: new LlmStreamChunk { ErrorCode = LlmErrorCode.ProviderError, Error = "bad" });

            Assert.AreEqual(expected: ChatAgentTurnOutcome.Failed, actual: recorder.Ends[index: 0].Outcome);
            Assert.IsNotEmpty(aString: recorder.Ends[index: 0].Message);
            Assert.AreEqual(expected: 1, actual: _sender.LastTurn.CancelCalls);
        }

        [Test]
        public void OfferedRoleSwitchCancelsThePreviousTurnAndAppliesToTheNextOne()
        {
            const string guide = "FieldGuide";
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: guide));
            using ChatAgentTurns turns = new(sender: _sender, agents: new ChatAgentSelector(
                initialRoleId: BuiltInAgentRoleIds.Agent, availableRoles: policy.GetPlayerChatRoles), options: null);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent }, actual: turns.AvailableRoles);
            Assert.IsFalse(condition: turns.TrySelectRole(roleId: BuiltInAgentRoleIds.SmartChat, selectedRoleId: out _));
            policy.SetPlayerChatRoleOffered(roleId: guide, offered: true);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent, guide }, actual: turns.AvailableRoles);
            ChatAgentTurn pending = turns.Start(text: "first");
            Assert.IsTrue(condition: turns.TrySelectRole(roleId: guide, selectedRoleId: out _));
            Assert.AreEqual(expected: ChatAgentTurnOutcome.Cancelled, actual: pending.Result.Outcome);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent }, actual: _sender.StoppedRoles);
            ChatAgentTurn withdrawn = turns.Start(text: "next");
            Assert.AreEqual(expected: guide, actual: withdrawn.RoleId);
            policy.SetPlayerChatRoleOffered(roleId: guide, offered: false);
            turns.Tick();
            Assert.AreEqual(expected: ChatAgentTurnOutcome.Cancelled, actual: withdrawn.Result.Outcome);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent, guide }, actual: _sender.StoppedRoles);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent }, actual: turns.AvailableRoles);
            Assert.IsFalse(condition: turns.TrySelectRole(roleId: guide, selectedRoleId: out _));
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: turns.ActiveRoleId);
        }

        [Test]
        public void ConfiguredRoleOutsidePickerOffers_AnswersWithoutPersistingAPlayerChoice()
        {
            using ChatAgentTurns turns = new(sender: _sender, agents: new ChatAgentSelector(
                initialRoleId: BuiltInAgentRoleIds.PlainChat, availableRoles: () => AgentMemoryPolicy.DefaultPlayerChatRoles));
            Assert.IsFalse(condition: turns.TrySelectRole(roleId: BuiltInAgentRoleIds.PlainChat, selectedRoleId: out _));
            Assert.AreEqual(expected: BuiltInAgentRoleIds.PlainChat, actual: turns.Start(text: "Plain answer").RoleId);
        }

        [Test]
        public void WithdrawingPlayerRole_DoesNotCancelAnExplicitHostTurn()
        {
            string role = BuiltInAgentRoleIds.SmartChat;
            AgentMemoryPolicy policy = new();
            policy.SetPlayerChatRoleOffered(roleId: role, offered: true);
            using ChatAgentTurns turns = new(sender: _sender, agents: new ChatAgentSelector(
                initialRoleId: BuiltInAgentRoleIds.Agent, availableRoles: policy.GetPlayerChatRoles));
            Assert.IsTrue(condition: turns.TrySelectRole(roleId: role, selectedRoleId: out _));
            ChatAgentTurn host = turns.Start(text: "Host message", roleOverride: role);
            policy.SetPlayerChatRoleOffered(roleId: role, offered: false);
            turns.Tick();
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: turns.ActiveRoleId);
            Assert.IsNull(anObject: host.Result);
            Assert.IsEmpty(collection: _sender.StoppedRoles);
        }

        [Test]
        public void Cancel_StopsTheRequest_AsksTheAgentToStop_AndFreesTheSlot()
        {
            ChatAgentTurn turn = _turns.Start(text: "hi");
            Recorder recorder = new(turn: turn);

            Assert.IsTrue(condition: _turns.StopCurrent());

            Assert.AreEqual(expected: ChatAgentTurnOutcome.Cancelled, actual: recorder.Ends[index: 0].Outcome);
            Assert.AreEqual(expected: 1, actual: _sender.LastTurn.CancelCalls);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.Agent }, actual: _sender.StoppedRoles);
            Assert.IsFalse(condition: _turns.IsBusy);
            Assert.IsFalse(condition: _turns.StopCurrent(), message: "twin: nothing runs now");

            _sender.Stream(text: "late");
            _sender.Complete();
            Assert.AreEqual(expected: 1, actual: recorder.Ends.Count,
                message: "a stopped turn ends once; later callbacks are ignored");
            Assert.AreEqual(expected: 0, actual: recorder.Pieces.Count);
        }

        [Test]
        public void Negative_ASecondStartWhileBusy_IsRefused()
        {
            _turns.Start(text: "one");

            Assert.Throws<InvalidOperationException>(() => _turns.Start(text: "two"));
            Assert.AreEqual(expected: 1, actual: _sender.Requests.Count);
        }

        [Test]
        public void Negative_NoAi_StartIsRefused_AndAnEmptyLineToo()
        {
            Assert.Throws<ArgumentException>(() => _turns.Start(text: "   "));
            _sender.IsAvailable = false;

            Assert.IsFalse(condition: _turns.IsAvailable);
            Assert.Throws<InvalidOperationException>(() => _turns.Start(text: "hi"));
            Assert.AreEqual(expected: 0, actual: _sender.Requests.Count);
        }

        [Test]
        public void Negative_ALineOverTheInputLimit_IsRefusedWhole_NotCut()
        {
            using ChatAgentTurns capped = new(sender: _sender, agents: _agents, models: new FakeModelSelector(),
                toolEvents: _tools, options: new ChatOverlayOptions { MaxInputLength = 8 }, log: null,
                () => _clock.NowSeconds);

            Assert.Throws<ArgumentException>(() => capped.Start(text: "a message longer than eight"));
            Assert.AreEqual(expected: 0, actual: _sender.Requests.Count,
                message: "the sender never sees a truncated message");
        }

        [Test]
        public void TrySelectRole_SwitchesTheSharedSelector()
        {
            Assert.IsTrue(condition: _turns.TrySelectRole(roleId: "smartchat", selectedRoleId: out string selected));
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: selected);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: _agents.ActiveRoleId);
            Assert.IsFalse(condition: _turns.TrySelectRole(roleId: "nobody", selectedRoleId: out _));
        }

        [Test]
        public void Overlay_ComposingChunk_ShowsWritingAScript()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a tower");

            harness.Sender.Observer.OnChunk(chunk: new LlmStreamChunk
            {
                GenerationInProgress = true, ComposingToolName = "execute_lua", ComposingToolCharacters = 300
            });
            harness.Controller.Tick();

            Assert.AreEqual(expected: AgentStatusKind.ComposingTool, actual: harness.View.StatusKind);
            Assert.AreEqual(expected: "writing a script", actual: harness.View.StatusText);
        }

        [Test]
        public void Overlay_TextChunks_GrowTheTokenCount_ShownAfterTheFirstSecond()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Sender.Stream(text: new string(c: 'a', count: 400));
            harness.Controller.Tick();
            Assert.AreEqual(expected: "answering", actual: harness.View.StatusText,
                message: "nothing is added before the first second");

            harness.Clock.Advance(seconds: 2.2d);
            harness.Controller.Tick();
            Assert.AreEqual(expected: "answering \u00b7 2s \u00b7 ~100 tokens", actual: harness.View.StatusText);
        }

        [Test]
        public void OfferPlayerLine_AsksTheHooks_AndSaysWhetherOneTookIt()
        {
            using ChatOverlayHarness harness = new();
            Assert.IsFalse(condition: harness.Controller.OfferPlayerLine(text: "hello"),
                message: "twin: no hook, nobody takes it");

            List<string> heard = new();
            using IDisposable hook = harness.Controller.AddPreSendHook(hook: new DelegateHook(line =>
            {
                heard.Add(item: line.Text);
                return line.Text.StartsWith(value: "Bob", comparisonType: StringComparison.Ordinal);
            }));

            Assert.IsTrue(condition: harness.Controller.OfferPlayerLine(text: "  Bob, hi  "));
            Assert.IsFalse(condition: harness.Controller.OfferPlayerLine(text: "build a tower"));
            CollectionAssert.AreEqual(expected: new[] { "Bob, hi", "build a tower" }, actual: heard);
            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count,
                message: "offering never sends anything to the agent");
            Assert.AreEqual(expected: 0, actual: harness.Controller.Feed.Lines.Count,
                message: "nor writes into the overlay's feed");
        }

        private static LlmStreamChunk Composing(int characters)
        {
            return new LlmStreamChunk
            {
                GenerationInProgress = true, ComposingToolName = "execute_lua", ComposingToolCharacters = characters
            };
        }

        [Test]
        public void Overlay_AComposingChunkRightAfterAToolFinished_ShowsComposingAtOnce()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a tower");
            string trace = harness.Controller.ActiveTraceId;
            harness.ToolEvents.Start(traceId: trace, tool: "execute_lua");
            harness.Controller.Tick();

            harness.ToolEvents.Complete(traceId: trace, tool: "execute_lua");
            harness.Sender.Observer.OnChunk(chunk: Composing(characters: 300));
            harness.Controller.Tick();

            Assert.AreEqual(expected: AgentStatusKind.ComposingTool, actual: harness.View.StatusKind,
                message: "the queued completion is applied before the chunk, so the next call shows as being written");
        }

        [Test]
        public void Turns_AComposingChunkRightAfterAToolFinished_ShowsComposingAtOnce()
        {
            ChatAgentTurn turn = _turns.Start(text: "build");
            _tools.Start(traceId: turn.TraceId, tool: "execute_lua");
            _turns.Tick();

            _tools.Complete(traceId: turn.TraceId, tool: "execute_lua");
            _sender.Observer.OnChunk(chunk: Composing(characters: 300));

            Assert.AreEqual(expected: AgentStatusKind.ComposingTool, actual: turn.Status.State);
            Assert.AreEqual(expected: 1, actual: turn.Status.Step);
        }

        [Test]
        public void SharedSlot_AScriptChatsTurn_HoldsTheOverlaysSlot()
        {
            using ChatOverlayHarness harness = new();
            using ChatAgentTurns turns = new(sender: harness.Sender, agents: harness.Agents, models: null,
                toolEvents: harness.ToolEvents, options: null, log: null,
                () => harness.Clock.NowSeconds, slot: harness.Controller);

            ChatAgentTurn turn = turns.Start(text: "build a tower");

            Assert.IsTrue(condition: harness.Controller.IsTurnActive,
                message: "the overlay sees the script chat's turn");
            Assert.AreEqual(expected: turn.TraceId, actual: harness.Controller.ActiveTraceId,
                message: "orchestration finds the turn by it");
            Assert.IsFalse(
                condition: harness.Controller.TryStartHostTurn(request: new ChatOverlayHostTurnRequest
                    { Text = "repair" }),
                message: "a host turn waits for it");
            harness.Controller.Submit(text: "hello");
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count,
                message: "a line typed in the overlay waits for the slot");

            Assert.IsTrue(condition: harness.Controller.StopActiveTurn(), message: "the overlay's /stop stops it");
            Assert.IsFalse(condition: turn.IsActive);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void SharedSlot_PlayerStopStopsBackgroundWorkBeforeTheScriptTurn(bool playerStop)
        {
            using ChatOverlayHarness harness = new();
            using ChatAgentTurns turns = new(sender: harness.Sender, agents: harness.Agents, models: null,
                toolEvents: harness.ToolEvents, options: null, log: null,
                clock: () => harness.Clock.NowSeconds, slot: harness.Controller);
            ChatAgentTurn turn = turns.Start(text: "build a tower", roleOverride: "builder");
            string stoppedRole = null;
            harness.Controller.BackgroundWorkStopper = role =>
            {
                Assert.IsTrue(condition: turn.IsActive);
                stoppedRole = role;
                return "Stopped one background job.";
            };

            Assert.IsTrue(condition: playerStop ? turns.StopForPlayer() : turns.StopCurrent());
            Assert.IsFalse(condition: turn.IsActive);
            Assert.AreEqual(expected: playerStop ? "builder" : null, actual: stoppedRole);
        }

        [Test]
        public void SharedSlot_AHostTurn_HoldsTheSlotForTheScriptChat_AndItsStatusIsReported()
        {
            using ChatOverlayHarness harness = new();
            using ChatAgentTurns turns = new(sender: harness.Sender, agents: harness.Agents, models: null,
                toolEvents: harness.ToolEvents, options: null, log: null,
                () => harness.Clock.NowSeconds, slot: harness.Controller);
            List<ChatAgentStatus> statuses = new();
            turns.StatusChanged += statuses.Add;

            Assert.IsTrue(condition: harness.Controller.TryStartHostTurn(request: new ChatOverlayHostTurnRequest
            {
                Text = "repair the mod", Announcement = "Repairing a mod."
            }));
            turns.Tick();

            Assert.IsTrue(condition: turns.IsBusy);
            Assert.IsTrue(condition: turns.IsHostTurnActive);
            Assert.IsTrue(condition: statuses[index: statuses.Count - 1].Host);
            Assert.AreEqual(expected: AgentStatusKind.Thinking, actual: statuses[index: statuses.Count - 1].State);
            Assert.Throws<InvalidOperationException>(() => turns.Start(text: "hello"),
                message: "the player's turn waits for it");

            harness.Sender.Observer.OnChunk(chunk: Composing(characters: 256));
            turns.Tick();
            Assert.AreEqual(expected: AgentStatusKind.ComposingTool, actual: statuses[index: statuses.Count - 1].State,
                message: "the host turn's own progress reaches the script chat");

            Assert.IsTrue(condition: turns.StopCurrent(), message: "the script chat's /stop stops a host turn too");
            turns.Tick();
            Assert.IsFalse(condition: turns.IsBusy);
            Assert.AreEqual(expected: AgentStatusKind.Idle, actual: statuses[index: statuses.Count - 1].State);
        }

        [Test]
        public void SharedSlot_BackgroundWork_IsReportedWhileIdle()
        {
            using ChatOverlayHarness harness = new();
            using ChatAgentTurns turns = new(sender: harness.Sender, agents: harness.Agents, models: null,
                toolEvents: harness.ToolEvents, options: null, log: null,
                () => harness.Clock.NowSeconds, slot: harness.Controller);
            List<ChatAgentStatus> statuses = new();
            turns.StatusChanged += statuses.Add;

            harness.Controller.Status.SetBackgroundDetail(detail: "builder-1 working (2 steps)");
            turns.Tick();

            ChatAgentStatus idle = statuses[index: statuses.Count - 1];
            Assert.AreEqual(expected: AgentStatusKind.Idle, actual: idle.State);
            Assert.AreEqual(expected: "builder-1 working (2 steps)", actual: idle.Background);
            Assert.IsFalse(condition: idle.Host);

            int count = statuses.Count;
            turns.Tick();
            Assert.AreEqual(expected: count, actual: statuses.Count,
                message: "twin: nothing changed, nothing is reported");
        }

        [Test]
        public void SharedSlot_TheOrchestratorsDetail_ReachesTheScriptChatsTurn()
        {
            using ChatOverlayHarness harness = new();
            using ChatAgentTurns turns = new(sender: harness.Sender, agents: harness.Agents, models: null,
                toolEvents: harness.ToolEvents, options: null, log: null,
                () => harness.Clock.NowSeconds, slot: harness.Controller);
            ChatAgentTurn turn = turns.Start(text: "build a castle");

            harness.Controller.Status.SetDetail(detail: "builder: walls 2/5");
            turns.Tick();

            Assert.AreEqual(expected: "builder: walls 2/5", actual: turns.Status.Detail,
                message: "the orchestrator writes into the shared tracker for the slot's active trace");
            Assert.AreEqual(expected: turn.TraceId, actual: harness.Controller.ActiveTraceId);
        }

        [Test]
        public void KeyboardHold_HeldThroughTheNextTick_OutlastsTheOpenInputByOneTick()
        {
            using ChatOverlayHarness harness = new();
            List<bool> holds = new();
            harness.Controller.KeyboardHoldChanged += holds.Add;

            harness.Controller.OpenInput();
            Assert.IsTrue(condition: harness.Controller.HoldsKeyboard);
            harness.Controller.Submit(text: "");
            harness.Controller.HoldKeyboardThroughNextTick();
            harness.Controller.Tick();

            Assert.IsFalse(condition: harness.Controller.IsInputOpen,
                message: "the input state drops on the first tick, as before");
            Assert.IsTrue(condition: harness.Controller.HoldsKeyboard,
                message:
                "the keyboard stays held, so the closing Enter is the chat's in the world's input step of this frame");

            harness.Controller.Tick();
            Assert.IsFalse(condition: harness.Controller.HoldsKeyboard);
            CollectionAssert.AreEqual(expected: new[] { true, false }, actual: holds);
        }

        [Test]
        public void Negative_KeyboardHold_WithoutTheExtension_EndsWithTheInputState_AndAnOpenInputIgnoresIt()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.OpenInput();
            harness.Controller.HoldKeyboardThroughNextTick();
            harness.Controller.Submit(text: "");
            harness.Controller.Tick();

            Assert.IsFalse(condition: harness.Controller.HoldsKeyboard,
                message: "an extension asked while open is not kept for the close");
            harness.Controller.HoldKeyboardThroughNextTick();
            harness.Controller.Tick();
            Assert.IsFalse(condition: harness.Controller.HoldsKeyboard, message: "twin: nor once the hold has ended");
        }

        [Test]
        public void SurfaceSwitch_ClaimsNest_AndChangedFiresOnFlipsOnly()
        {
            ChatOverlaySurfaceSwitch surface = new();
            int changes = 0;
            surface.Changed += () => changes++;

            IDisposable first = surface.Claim(owner: "lua chat");
            IDisposable second = surface.Claim(owner: "another");
            Assert.IsFalse(condition: surface.IsDefaultSurfaceShown);
            Assert.AreEqual(expected: "another", actual: surface.Claimant);
            Assert.AreEqual(expected: 1, actual: changes);

            second.Dispose();
            Assert.IsFalse(condition: surface.IsDefaultSurfaceShown, message: "one claim still holds");
            first.Dispose();
            first.Dispose();
            Assert.IsTrue(condition: surface.IsDefaultSurfaceShown);
            Assert.AreEqual(expected: "", actual: surface.Claimant);
            Assert.AreEqual(expected: 2, actual: changes);
        }

        private sealed class DelegateHook : IChatOverlayPreSendHook
        {
            private readonly Func<ChatOverlayPlayerLine, bool> _take;

            public DelegateHook(Func<ChatOverlayPlayerLine, bool> take)
            {
                _take = take;
            }

            public bool TryTake(ChatOverlayPlayerLine line)
            {
                return _take(arg: line);
            }
        }
    }
}
