using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The engine-free core of the in-world chat, driven only through fakes of its replaceable blocks (view,
    /// sender, clock, tool events): routing before the model, the input focus state, the streamed line, the
    /// fade and the agent HUD.
    /// </summary>
    [TestFixture]
    public sealed class ChatOverlayControllerEditModeTests
    {
        private static List<ChatFeedLine> LinesOf(ChatOverlayHarness harness, ChatFeedLineKind kind)
        {
            List<ChatFeedLine> lines = new();
            foreach (ChatFeedLine line in harness.Controller.Feed.Lines)
                if (line.Kind == kind)
                    lines.Add(item: line);

            return lines;
        }

        [Test]
        public async Task ANewChatMessageWhileQuestionIsOpenBecomesTheAnswer()
        {
            using ChatOverlayHarness harness = new();
            AskUserSession session = new();
            harness.View.Questions = session;
            harness.View.RaiseSubmitted(text: "Help me choose.");
            ChatOverlayTurnRequest request = harness.Sender.Requests[0];
            Assert.AreSame(expected: session, actual: request.Questions);
            AskUserTool tool = new(session: request.Questions, progress: request.Progress);
            Task<object> result = tool.InvokeJsonAsync(argumentsJson:
                "{\"questions\":[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]}");

            harness.View.RaiseSubmitted(text: "/stop");

            StringAssert.Contains(expected: "\"text\":\"/stop\"", actual: (string)await result);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
            Assert.IsEmpty(collection: harness.Sender.StoppedRoles);
            Assert.IsTrue(condition: harness.Controller.IsTurnActive);
        }

        [Test]
        public async Task AskUserOrdinaryFocusLossKeepsTheQuestionAndExplicitCloseDeclinesIt()
        {
            using ChatOverlayHarness harness = new();
            AskUserSession session = new();
            harness.View.Questions = session;
            harness.Controller.OpenInput();
            AskUserTool tool = new(session: session);
            Task<object> result = tool.InvokeJsonAsync(argumentsJson:
                "{\"questions\":[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]}");
            AskUserBatch batch = session.Current;

            harness.View.RaiseSubmitted(text: new string(c: 'a', count: AskUserSession.MaxTextLength + 1));
            Assert.IsEmpty(collection: harness.Sender.Requests);
            Assert.IsNotEmpty(aString: batch.SubmissionError);
            Assert.IsTrue(condition: harness.Controller.IsInputVisible);
            harness.View.RaiseInputFocusMoved();

            Assert.IsFalse(condition: harness.Controller.IsInputVisible);
            Assert.AreSame(expected: batch, actual: session.Current);
            Assert.IsFalse(condition: result.IsCompleted);
            harness.View.RaiseCloseRequested();
            StringAssert.Contains(expected: "\"declined\":true", actual: (string)await result);
        }

        [Test]
        public void OpenInput_OwnsTheKeyboardAtOnce()
        {
            using ChatOverlayHarness harness = new();
            List<bool> changes = new();
            harness.Controller.InputOpenChanged += changes.Add;

            harness.Controller.OpenInput();

            Assert.IsTrue(condition: harness.Controller.IsInputOpen);
            Assert.IsTrue(condition: harness.View.InputOpen);
            CollectionAssert.AreEqual(expected: new[] { true }, actual: changes);
        }

        [Test]
        public void ClosedInput_DoesNotOwnTheKeyboard()
        {
            using ChatOverlayHarness harness = new();
            List<bool> changes = new();
            harness.Controller.InputOpenChanged += changes.Add;

            harness.Controller.Tick();

            Assert.IsFalse(condition: harness.Controller.IsInputOpen);
            Assert.IsFalse(condition: harness.View.InputOpen);
            CollectionAssert.IsEmpty(collection: changes);
        }

        [Test]
        public void CloseInput_KeepsTheKeyboardUntilTheNextTick()
        {
            using ChatOverlayHarness harness = new();
            List<bool> changes = new();
            harness.Controller.OpenInput();
            harness.Controller.InputOpenChanged += changes.Add;

            harness.Controller.CloseInput();

            Assert.IsFalse(condition: harness.View.InputOpen, message: "the field hides at once");
            Assert.IsFalse(condition: harness.Controller.IsInputVisible);
            Assert.IsTrue(condition: harness.Controller.IsInputOpen,
                message: "the closing key must not reach the game this frame");
            CollectionAssert.IsEmpty(collection: changes);

            harness.Controller.Tick();

            Assert.IsFalse(condition: harness.Controller.IsInputOpen);
            CollectionAssert.AreEqual(expected: new[] { false }, actual: changes);
        }

        [Test]
        public void ViewCloseRequest_ClosesTheInputOnly()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.OpenInput(prefill: "half typed");

            harness.View.RaiseCloseRequested();

            Assert.IsFalse(condition: harness.View.InputOpen);
            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count, message: "closing never sends");
            Assert.AreEqual(expected: 0, actual: harness.Controller.Feed.Lines.Count);
        }

        [Test]
        public void OpenCommandInput_PrefillsThePrefix()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.OpenCommandInput();

            Assert.AreEqual(expected: "/", actual: harness.View.Prefill);
        }

        [Test]
        public void Submit_PlainText_IsSentToTheActiveRole_AndEchoed()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.OpenInput();

            harness.View.RaiseSubmitted(text: "  put a red block in front of me ");

            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
            ChatOverlayTurnRequest request = harness.Sender.Requests[index: 0];
            Assert.AreEqual(expected: "put a red block in front of me", actual: request.Text);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: request.RoleId);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: request.TraceId));
            Assert.IsNull(anObject: request.StreamingOverride);
            Assert.AreEqual(expected: request.TraceId, actual: harness.Controller.ActiveTraceId);
            List<ChatFeedLine> player = LinesOf(harness: harness, kind: ChatFeedLineKind.Player);
            Assert.AreEqual(expected: 1, actual: player.Count);
            Assert.AreEqual(expected: "You", actual: player[index: 0].Speaker);
            Assert.AreEqual(expected: "put a red block in front of me", actual: player[index: 0].Text);
            Assert.IsFalse(condition: harness.View.InputOpen, message: "Enter closes the input");
        }

        [Test]
        public void Submit_UnknownCommand_AnswersLocally_AndSendsNothing()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/teleport home");

            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
            ChatFeedLine reply = harness.LastLine;
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: reply.Kind);
            StringAssert.Contains(expected: "/teleport", actual: reply.Text);
            StringAssert.Contains(expected: "/help", actual: reply.Text);
            Assert.AreEqual(expected: 0, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Player).Count,
                message: "a command is not echoed as speech");
        }

        [Test]
        public void Submit_BarePrefix_AnswersLocally_AndSendsNothing()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "/");

            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
        }

        [Test]
        public void Submit_EscapedSlash_IsSentAsText()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "//help me");

            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: "/help me", actual: harness.Sender.Requests[index: 0].Text);
        }

        [Test]
        public void Submit_EmptyLine_OnlyClosesTheInput()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.OpenInput();

            harness.View.RaiseSubmitted(text: "   ");

            Assert.IsFalse(condition: harness.View.InputOpen);
            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: 0, actual: harness.Controller.Feed.Lines.Count);
        }

        [Test]
        public void Submit_TooLong_IsCutToTheInputLimit()
        {
            using ChatOverlayHarness harness = new(options: new ChatOverlayOptions { MaxInputLength = 5 });

            harness.Controller.Submit(text: "abcdefghij");

            Assert.AreEqual(expected: "abcde", actual: harness.Sender.Requests[index: 0].Text);
        }

        [Test]
        public void Submit_CommandThatThrows_IsReportedAndNothingIsSent()
        {
            using ChatOverlayHarness harness = new();
            harness.Registry.Register(command: new ChatCommand(name: "explode", description: "Throws.",
                _ => throw new System.InvalidOperationException(message: "kaboom")));

            harness.Controller.Submit(text: "/explode");

            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
            StringAssert.Contains(expected: "kaboom", actual: harness.LastLine.Text);
        }

        [Test]
        public void Submit_CommandAskingForTheModel_SendsItsText()
        {
            using ChatOverlayHarness harness = new();
            harness.Registry.Register(command: new ChatCommand(name: "build", description: "Ask the builder.",
                ctx => ChatCommandResult.SendToModel(text: "Build " + ctx.Invocation.ArgumentText,
                    roleId: BuiltInAgentRoleIds.Agent), usage: "<what>"));

            harness.Controller.Submit(text: "/build a tower");

            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: "Build a tower", actual: harness.Sender.Requests[index: 0].Text);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: harness.Sender.Requests[index: 0].RoleId);
        }

        [Test]
        public void Submit_WhileAnswering_IsShownAtOnce_AndGoesToTheRunningTurn()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "first");

            harness.Controller.Submit(text: "second");

            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count,
                message: "the running turn is not interrupted");
            Assert.AreEqual(expected: ChatFeedLineKind.Player, actual: harness.LastLine.Kind);
            Assert.AreEqual(expected: "second", actual: harness.LastLine.Text);
            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests[index: 0].Inbox.PendingCount);
        }

        [Test]
        public void Submit_WithoutService_SaysSo_AndSendsNothing()
        {
            using ChatOverlayHarness harness = new();
            harness.Sender.IsAvailable = false;

            harness.Controller.Submit(text: "hello");

            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
            Assert.AreEqual(expected: harness.Options.ServiceUnavailableText, actual: harness.LastLine.Text);
        }

        [Test]
        public void StreamedAnswer_GrowsOneLineInPlace()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Sender.Stream(text: "Hel");
            harness.Controller.Tick();
            List<ChatFeedLine> assistant = LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant);
            Assert.AreEqual(expected: 1, actual: assistant.Count);
            long id = assistant[index: 0].Id;
            Assert.AreEqual(expected: "Hel", actual: harness.View.RenderedText[key: id]);
            Assert.IsTrue(condition: assistant[index: 0].IsStreaming);

            harness.Sender.Stream(text: "lo");
            harness.Sender.Stream(text: " there");
            harness.Controller.Tick();
            harness.Sender.Complete();
            harness.Controller.Tick();

            assistant = LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant);
            Assert.AreEqual(expected: 1, actual: assistant.Count, message: "one feed line for one streamed answer");
            Assert.AreEqual(expected: id, actual: assistant[index: 0].Id);
            Assert.AreEqual(expected: "Hello there", actual: harness.View.RenderedText[key: id]);
            Assert.AreEqual(expected: "AI", actual: assistant[index: 0].Speaker);
            Assert.IsFalse(condition: assistant[index: 0].IsStreaming);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
        }

        [Test]
        public void StreamedChunks_InOneFrame_RenderOnce()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");
            harness.Sender.Stream(text: "a");
            harness.Controller.Tick();
            int before = harness.View.UpdateCalls;

            harness.Sender.Stream(text: "b");
            harness.Sender.Stream(text: "c");
            harness.Sender.Stream(text: "d");
            harness.Controller.Tick();

            Assert.AreEqual(expected: before + 1, actual: harness.View.UpdateCalls);
        }

        [Test]
        public void NewMessageInTheSameStream_OpensANewLine()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Sender.Stream(text: "Placing the block.");
            harness.Sender.Stream(text: "Done, it is in front of you.", startsNewMessage: true);
            harness.Sender.Complete();

            List<ChatFeedLine> assistant = LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant);
            Assert.AreEqual(expected: 2, actual: assistant.Count);
            Assert.AreEqual(expected: "Placing the block.", actual: assistant[index: 0].Text);
            Assert.AreEqual(expected: "Done, it is in front of you.", actual: assistant[index: 1].Text);
        }

        [Test]
        public void ThinkBlocks_NeverReachTheFeed()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Sender.Stream(text: "<think>plan the tower</think>");
            harness.Sender.Stream(text: "Here it is.");
            harness.Sender.Complete();

            List<ChatFeedLine> assistant = LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant);
            Assert.AreEqual(expected: 1, actual: assistant.Count);
            Assert.AreEqual(expected: "Here it is.", actual: assistant[index: 0].Text);
        }

        [Test]
        public void ToolProgressHintChunk_AddsNoText()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Sender.Observer.OnChunk(chunk: new LlmStreamChunk
            {
                Text = "{\"tool\":\"execute_lua\"}",
                BufferedStreamingNoToolBinding = true,
                BufferedStreamingUseToolProgressHint = true
            });
            harness.Sender.Stream(text: "Built.");
            harness.Sender.Complete();

            List<ChatFeedLine> assistant = LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant);
            Assert.AreEqual(expected: 1, actual: assistant.Count);
            Assert.AreEqual(expected: "Built.", actual: assistant[index: 0].Text);
        }

        [Test]
        public void AnswerWithoutVisibleText_SaysNoAnswer()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Sender.Complete();

            Assert.AreEqual(expected: 0, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant).Count);
            Assert.AreEqual(expected: harness.Options.NoResponseText, actual: harness.LastLine.Text);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
        }

        /// <summary>
        /// A browser player read "Tool calls failed: execute_lua: NOT_IMPLEMENTED: Script.Source is planned for
        /// MVP4. | fix: ..." as the AI's own line: the orchestrator's sentence for a turn of tool calls alone.
        /// </summary>
        [Test]
        public void TurnOfFailedToolCallsAlone_ShowsThePlayersSentence_NotTheToolErrors()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "change the hud");

            harness.Sender.Stream(
                text: "Tool calls failed: execute_lua: NOT_IMPLEMENTED: Script.Source; execute_lua: syntax error.");
            harness.Sender.Complete();

            IReadOnlyList<ChatFeedLine> assistant = LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant);
            Assert.AreEqual(expected: 1, actual: assistant.Count);
            Assert.AreEqual(expected: harness.Options.ToolOnlyFailedText, actual: assistant[index: 0].Text);
            Assert.AreEqual(expected: 0, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.System).Count,
                message: "the turn did answer");
        }

        [Test]
        public void TurnOfSuccessfulToolCallsAlone_SaysDone()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a tower");

            harness.Sender.Stream(text: "Tool call completed: execute_lua.");
            harness.Sender.Complete();

            Assert.AreEqual(expected: harness.Options.ToolOnlyDoneText,
                actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant)[index: 0].Text);
        }

        [Test]
        public void TurnOfToolCallsAlone_ThatThenFails_ShowsOnlyTheFailure()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "change the hud");
            harness.Sender.Stream(text: "Tool calls failed: execute_lua: syntax error; execute_lua: invalid value.");

            harness.Sender.Observer.OnChunk(chunk: new LlmStreamChunk
            {
                IsDone = true,
                Error = "stream failed after 19 executed tool call(s): LLM total request timeout expired after 120s.",
                ErrorCode = LlmErrorCode.Timeout
            });

            Assert.AreEqual(expected: 0, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant).Count,
                message: "the failure line already says how the turn ended");
            Assert.AreEqual(expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.Timeout),
                actual: harness.LastLine.Text);
        }

        [Test]
        public void EmptyToolOnlyTexts_KeepTheOrchestratorsSentence()
        {
            using ChatOverlayHarness harness = new(options: new ChatOverlayOptions
                { ToolOnlyDoneText = "", ToolOnlyFailedText = "" });
            harness.Controller.Submit(text: "build a tower");

            harness.Sender.Stream(text: "Tool call completed: execute_lua.");
            harness.Sender.Complete();

            Assert.AreEqual(expected: "Tool call completed: execute_lua.",
                actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant)[index: 0].Text);
        }

        [Test]
        public void AnswerThatOnlyMentionsAToolCall_IsShownAsWritten()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "what happened");

            harness.Sender.Stream(text: "Earlier: ");
            harness.Sender.Stream(text: "Tool call failed: memory.");
            harness.Sender.Complete();

            Assert.AreEqual(expected: "Earlier: Tool call failed: memory.",
                actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant)[index: 0].Text,
                message: "only a reply that IS the orchestrator's sentence is replaced");
        }

        [Test]
        public void UnfinishedWorkFollowsTheUnchangedAssistantReplyAsASystemRow()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "Build the tower");
            harness.Sender.Stream(text: "The tower is built.");
            ((IChatOverlayUnfinishedWorkObserver)harness.Sender.Observer).OnUnfinishedWork(
                rows: new[] { "builder-1: not finished: Add the roof" });
            harness.Sender.Complete();

            IReadOnlyList<ChatFeedLine> lines = harness.Controller.Feed.Lines;
            Assert.AreEqual(expected: ChatFeedLineKind.Assistant, actual: lines[index: lines.Count - 2].Kind);
            Assert.AreEqual(expected: "The tower is built.", actual: lines[index: lines.Count - 2].Text);
            Assert.AreEqual(expected: ChatFeedLineKind.System, actual: harness.LastLine.Kind);
            Assert.AreEqual(expected: "builder-1: not finished: Add the roof", actual: harness.LastLine.Text);
        }

        [Test]
        public void FailureChunk_EndsTheTurnWithAnErrorLine_AndCancelsTheRequest()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");
            harness.Sender.Stream(text: "Partial");

            harness.Sender.Observer.OnChunk(chunk: new LlmStreamChunk
            {
                IsDone = true,
                Error = "HTTP 429",
                ErrorCode = LlmErrorCode.RateLimited,
                RetryAfterSeconds = 3
            });
            harness.Sender.Observer.OnCompleted();

            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
            Assert.AreEqual(expected: 1, actual: harness.Sender.LastTurn.CancelCalls);
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
            Assert.AreEqual(
                expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.RateLimited, retryAfterSeconds: 3),
                actual: harness.LastLine.Text);
            Assert.AreEqual(expected: "Partial",
                actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant)[index: 0].Text,
                message: "text already shown stays");
            Assert.AreEqual(expected: 0, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.System).Count,
                message: "OnCompleted after the failure is ignored");
        }

        [Test]
        public void FailedTurn_ShowsTheSentence()
        {
            using ChatOverlayHarness harness = new(options: new ChatOverlayOptions { ErrorPrefix = "Error: " });
            harness.Controller.Submit(text: "hi");

            harness.Sender.Fail(kind: ChatOverlayTurnFailureKind.Error, message: "The assistant is unavailable.");

            Assert.AreEqual(expected: "Error: The assistant is unavailable.", actual: harness.LastLine.Text);
            Assert.AreEqual(expected: ChatFeedLineKind.Error, actual: harness.LastLine.Kind);
        }

        [Test]
        public void CancelledTurn_SaysStopped()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Sender.Fail(kind: ChatOverlayTurnFailureKind.Cancelled);

            Assert.AreEqual(expected: ChatFeedLineKind.System, actual: harness.LastLine.Kind);
            Assert.AreEqual(expected: harness.Options.StoppedText, actual: harness.LastLine.Text);
        }

        [Test]
        public void StopActiveTurn_CancelsTheRequest_AndStopsTheAgent()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");
            harness.Sender.Stream(text: "Work");

            bool stopped = harness.Controller.StopActiveTurn();
            harness.Sender.Fail(kind: ChatOverlayTurnFailureKind.Cancelled);

            Assert.IsTrue(condition: stopped);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
            Assert.AreEqual(expected: 1, actual: harness.Sender.LastTurn.CancelCalls);
            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.SmartChat },
                actual: harness.Sender.StoppedRoles);
            Assert.AreEqual(expected: 1, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.System).Count,
                message: "one Stopped line, not two");
            Assert.IsFalse(condition: LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant)[index: 0]
                .IsStreaming);
        }

        [Test]
        public void StopActiveTurn_StopsTheAgentsBackgroundJobsBeforeTheTurn_AndTheStoppedLineNamesThem()
        {
            using ChatOverlayHarness harness = new();
            List<string> stoppedBefore = new();
            harness.Controller.BackgroundWorkStopper = role =>
            {
                stoppedBefore.Add(item: role + " cancels=" + harness.Sender.LastTurn.CancelCalls);
                return "Cancelled 2 background jobs: building the city, a 10 s wait.";
            };
            harness.Controller.Submit(text: "hi");
            harness.Sender.Stream(text: "Work");

            Assert.IsTrue(condition: harness.Controller.StopActiveTurn());
            harness.Sender.Fail(kind: ChatOverlayTurnFailureKind.Cancelled);

            CollectionAssert.AreEqual(expected: new[] { BuiltInAgentRoleIds.SmartChat + " cancels=0" },
                actual: stoppedBefore, message: "the jobs are stopped before the turn is cancelled");
            Assert.AreEqual(
                expected: harness.Options.StoppedText + " Cancelled 2 background jobs: building the city, a 10 s wait.",
                actual: harness.LastLine.Text);
            Assert.AreEqual(expected: 1, actual: LinesOf(harness: harness, kind: ChatFeedLineKind.System).Count);
        }

        [Test]
        public void StopWithNoTurn_StopsTheActiveAgentsBackgroundJobs_AndSaysSoOnlyWhenThereWereAny()
        {
            using ChatOverlayHarness harness = new();
            string note = "";
            harness.Controller.BackgroundWorkStopper = _ => note;

            Assert.IsFalse(condition: harness.Controller.StopActiveTurn(), message: "nothing ran, nothing to say");
            CollectionAssert.IsEmpty(collection: LinesOf(harness: harness, kind: ChatFeedLineKind.System));

            note = "Cancelled 1 background job: building the city.";
            Assert.IsTrue(condition: harness.Controller.StopActiveTurn());
            Assert.AreEqual(expected: harness.Options.StoppedText + " " + note, actual: harness.LastLine.Text);
        }

        [Test]
        public void StopActiveTurn_WhenIdle_ReturnsFalse()
        {
            using ChatOverlayHarness harness = new();

            Assert.IsFalse(condition: harness.Controller.StopActiveTurn());
            CollectionAssert.IsEmpty(collection: harness.Sender.StoppedRoles);
        }

        [Test]
        public void SenderThatFailsSynchronously_EndsTheTurnBeforeSendReturns()
        {
            using ChatOverlayHarness harness = new();
            harness.Sender.OnSend = (_, observer) => observer.OnFailed(
                failure: new ChatOverlayTurnFailure(kind: ChatOverlayTurnFailureKind.Error, message: "offline"));

            harness.Controller.Submit(text: "hi");

            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
            Assert.AreEqual(expected: 1, actual: harness.Sender.LastTurn.CancelCalls,
                message: "the handle that arrives after the end is cancelled");
            Assert.AreEqual(expected: "offline", actual: harness.LastLine.Text);
            Assert.AreEqual(expected: "", actual: harness.View.StatusText);
        }

        [Test]
        public void Lines_FadeAfterTheDelay_AndReturnWhileTheInputIsOpen()
        {
            using ChatOverlayHarness harness = new(options: new ChatOverlayOptions { FadeDelaySeconds = 10d });
            harness.Controller.PostSystemMessage(text: "Welcome to the world.");
            long id = harness.LastLine.Id;

            harness.Clock.Advance(seconds: 9.5d);
            harness.Controller.Tick();
            Assert.IsTrue(condition: harness.View.Visible[key: id]);

            harness.Clock.Advance(seconds: 1d);
            harness.Controller.Tick();
            Assert.IsFalse(condition: harness.View.Visible[key: id], message: "faded after 10 s");

            harness.Controller.OpenInput();
            Assert.IsTrue(condition: harness.View.Visible[key: id], message: "back while the input is open");

            harness.Controller.CloseInput();
            Assert.IsFalse(condition: harness.View.Visible[key: id], message: "faded again once closed");
        }

        [Test]
        public void ZeroFadeDelay_NeverFades()
        {
            using ChatOverlayHarness harness = new(options: new ChatOverlayOptions { FadeDelaySeconds = 0d });
            harness.Controller.PostSystemMessage(text: "Stays.");
            long id = harness.LastLine.Id;

            harness.Clock.Advance(seconds: 3600d);
            harness.Controller.Tick();

            Assert.IsTrue(condition: harness.View.Visible[key: id]);
        }

        [Test]
        public void StreamingLine_DoesNotFadeUntilItCompletes()
        {
            using ChatOverlayHarness harness = new(options: new ChatOverlayOptions { FadeDelaySeconds = 2d });
            harness.Controller.Submit(text: "hi");
            harness.Sender.Stream(text: "Thinking hard");
            long id = LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant)[index: 0].Id;

            harness.Clock.Advance(seconds: 30d);
            harness.Controller.Tick();
            Assert.IsTrue(condition: harness.View.Visible[key: id]);

            harness.Sender.Complete();
            harness.Clock.Advance(seconds: 2.5d);
            harness.Controller.Tick();
            Assert.IsFalse(condition: harness.View.Visible[key: id]);
        }

        [Test]
        public void Feed_DropsTheOldestLineAtTheCap()
        {
            using ChatOverlayHarness harness = new(options: new ChatOverlayOptions { MaxFeedLines = 2 });
            harness.Controller.PostSystemMessage(text: "one");
            harness.Controller.PostSystemMessage(text: "two");

            harness.Controller.PostSystemMessage(text: "three");

            Assert.AreEqual(expected: 2, actual: harness.Controller.Feed.Lines.Count);
            Assert.AreEqual(expected: "two", actual: harness.Controller.Feed.Lines[index: 0].Text);
            Assert.AreEqual(expected: 1, actual: harness.View.Removed.Count);
            Assert.AreEqual(expected: "one", actual: harness.View.Removed[index: 0].Text);
        }

        [Test]
        public void PostMessage_WithSpeaker_AddsAnNpcLine()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.PostMessage(speaker: "Guard", text: "Halt! Who goes there?");

            Assert.AreEqual(expected: "Guard", actual: harness.LastLine.Speaker);
            Assert.AreEqual(expected: ChatFeedLineKind.System, actual: harness.LastLine.Kind);
            Assert.AreSame(expected: harness.LastLine, actual: harness.View.Added[index: harness.View.Added.Count - 1]);
            Assert.AreEqual(expected: 0, actual: harness.Sender.Requests.Count,
                message: "a posted line never reaches the model");
        }

        [Test]
        public async Task PostMessage_FromAnotherThread_IsShownOnTheNextTick()
        {
            using ChatOverlayHarness harness = new();

            await Task.Run(() => harness.Controller.PostMessage(speaker: "Merchant", text: "Fresh bread!"));

            Assert.AreEqual(expected: 0, actual: harness.Controller.Feed.Lines.Count);
            harness.Controller.Tick();
            Assert.AreEqual(expected: "Fresh bread!", actual: harness.LastLine.Text);
        }

        [Test]
        public void AssistantSpeaker_CanNameTheRole()
        {
            using ChatOverlayHarness harness = new(options: new ChatOverlayOptions
                { AssistantSpeakerName = "AI ({role})" });
            harness.Controller.Submit(text: "hi");

            harness.Sender.Stream(text: "Hello");

            Assert.AreEqual(expected: "AI (SmartChat)",
                actual: LinesOf(harness: harness, kind: ChatFeedLineKind.Assistant)[index: 0].Speaker);
        }

        [Test]
        public void Dispose_DetachesFromTheView_AndAbandonsTheTurnSilently()
        {
            ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");
            int lines = harness.Controller.Feed.Lines.Count;

            harness.Dispose();
            harness.Sender.Stream(text: "late");

            Assert.AreEqual(expected: 0, actual: harness.View.SubmittedSubscribers);
            Assert.AreEqual(expected: 1, actual: harness.Sender.LastTurn.CancelCalls);
            Assert.AreEqual(expected: lines, actual: harness.Controller.Feed.Lines.Count,
                message: "no Stopped line and no late text");
        }
    }
}
