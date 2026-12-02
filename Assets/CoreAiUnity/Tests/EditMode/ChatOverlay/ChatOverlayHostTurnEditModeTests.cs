using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// Host turns of the in-world chat (<see cref="ChatOverlayController.TryStartHostTurn"/>): a turn the host asks for
    /// takes the chat's one turn slot, shows its announcement instead of a player line, keeps the answer out of the
    /// feed unless asked, follows the status line, is stopped by <c>/stop</c> and reports its end exactly once.
    /// </summary>
    [TestFixture]
    public sealed class ChatOverlayHostTurnEditModeTests
    {
        private static ChatOverlayHostTurnRequest Request(List<ChatOverlayHostTurnResult> ended,
            bool showAnswer = false)
        {
            return new ChatOverlayHostTurnRequest
            {
                Text = "fix the tower",
                RoleId = BuiltInAgentRoleIds.Agent,
                Announcement = "AI is fixing 'tower' (try 1 of 3). /stop cancels.",
                ShowAnswer = showAnswer,
                Ended = ended.Add
            };
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HostTurn_ShowsTheAnnouncement_SendsTheText_AndKeepsTheAnswerOutOfTheFeed(bool isWake)
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();

            ChatOverlayHostTurnRequest request = Request(ended: ended);
            request.IsSubAgentWake = isWake;
            Assert.IsTrue(condition: harness.Controller.TryStartHostTurn(request: request));
            Assert.IsTrue(condition: harness.Controller.IsTurnActive);
            harness.Sender.Stream(text: "I fixed the nil check.");
            harness.Sender.Complete();
            harness.Controller.Tick();

            Assert.AreEqual(expected: "fix the tower", actual: harness.Sender.Requests[index: 0].Text);
            Assert.AreEqual(expected: isWake, actual: harness.Sender.Requests[index: 0].IsSubAgentWake);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: harness.Sender.Requests[index: 0].RoleId);
            Assert.AreEqual(expected: 1, actual: harness.Controller.Feed.Lines.Count, message: "only the announcement");
            Assert.AreEqual(expected: ChatFeedLineKind.System, actual: harness.Controller.Feed.Lines[index: 0].Kind);
            StringAssert.StartsWith(expected: "AI is fixing 'tower'",
                actual: harness.Controller.Feed.Lines[index: 0].Text);
            Assert.AreEqual(expected: 1, actual: ended.Count);
            Assert.AreEqual(expected: ChatOverlayHostTurnEnd.Completed, actual: ended[index: 0].End);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
        }

        [Test]
        public void HostTurn_ReportsTheVisibleAnswer_WithoutReasoning_EvenWhenTheFeedStaysQuiet()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            harness.Controller.TryStartHostTurn(request: Request(ended: ended));

            harness.Sender.Stream(text: "<think>the part is nil</think>Changed: the handler ");
            harness.Sender.Stream(text: "now checks that the part exists.");
            harness.Sender.Complete();

            Assert.AreEqual(expected: 1, actual: harness.Controller.Feed.Lines.Count,
                message: "the answer is not shown");
            Assert.AreEqual(expected: "Changed: the handler now checks that the part exists.",
                actual: ended[index: 0].Answer);
        }

        [Test]
        public void HostTurn_ThatFails_ReportsNoAnswer_AndALongAnswerIsBounded()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            harness.Controller.TryStartHostTurn(request: Request(ended: ended));
            harness.Sender.Stream(text: "Changed: half of it");
            harness.Sender.Fail(kind: ChatOverlayTurnFailureKind.Error);
            harness.Controller.TryStartHostTurn(request: Request(ended: ended));
            harness.Sender.Stream(text: new string(c: 'x',
                count: ChatOverlayHostTurnResult.MaximumAnswerCharacters + 50));
            harness.Sender.Complete();

            Assert.AreEqual(expected: ChatOverlayHostTurnEnd.Failed, actual: ended[index: 0].End);
            Assert.AreEqual(expected: "", actual: ended[index: 0].Answer,
                message: "a failed turn has no answer to report");
            Assert.AreEqual(expected: ChatOverlayHostTurnResult.MaximumAnswerCharacters,
                actual: ended[index: 1].Answer.Length);
        }

        [Test]
        public void HostTurn_WithNoAnswerCap_KeepsTheClosingLineOfALongAnswer()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            ChatOverlayHostTurnRequest request = Request(ended: ended);
            request.MaximumAnswerCharacters = 0;
            string answer = new string(c: 'x', count: ChatOverlayHostTurnResult.MaximumAnswerCharacters + 50) +
                            "\nChanged: the tower has a base.";

            harness.Controller.TryStartHostTurn(request: request);
            harness.Sender.Stream(text: answer);
            harness.Sender.Complete();

            Assert.AreEqual(expected: ChatOverlayHostTurnEnd.Completed, actual: ended[index: 0].End);
            Assert.AreEqual(expected: answer, actual: ended[index: 0].Answer);
        }

        [Test]
        public void HostTurn_PassesItsHistoryMode_ToTheSender_AndATypedTurnKeepsTheRoleDefault()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            ChatOverlayHostTurnRequest request = Request(ended: ended);
            request.HistoryMode = AiTaskHistoryMode.None;

            harness.Controller.TryStartHostTurn(request: request);
            harness.Sender.Complete();
            harness.Controller.Submit(text: "build a tower");

            Assert.AreEqual(expected: AiTaskHistoryMode.None, actual: harness.Sender.Requests[index: 0].HistoryMode,
                message: "a repair report the player never typed stays out of the role's history");
            Assert.AreEqual(expected: AiTaskHistoryMode.RoleDefault,
                actual: harness.Sender.Requests[index: 1].HistoryMode);
        }

        [Test]
        public void HostTurn_FollowsTheStatusLine_ByItsTraceId()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            ChatOverlayHostTurnRequest request = Request(ended: ended);
            request.TraceId = "repair-1";

            harness.Controller.TryStartHostTurn(request: request);
            harness.ToolEvents.Start(traceId: "repair-1", tool: "manage_mods");
            harness.Controller.Tick();

            Assert.AreEqual(expected: "repair-1", actual: harness.Controller.ActiveTraceId);
            StringAssert.Contains(expected: "loading mod", actual: harness.View.StatusText);
        }

        [Test]
        public void Stop_EndsAHostTurn_AsCancelled()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            harness.Controller.TryStartHostTurn(request: Request(ended: ended));

            harness.Controller.Submit(text: "/stop");
            harness.Sender.Fail(kind: ChatOverlayTurnFailureKind.Cancelled);

            Assert.AreEqual(expected: 1, actual: harness.Sender.LastTurn.CancelCalls,
                message: "the request is cancelled");
            Assert.AreEqual(expected: 1, actual: ended.Count);
            Assert.AreEqual(expected: ChatOverlayHostTurnEnd.Cancelled, actual: ended[index: 0].End);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
        }

        [Test]
        public void Stop_ThenALateCompletion_IsStillReportedAsCancelled()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            harness.Controller.TryStartHostTurn(request: Request(ended: ended));

            harness.Controller.StopActiveTurn();
            harness.Sender.Complete();

            Assert.AreEqual(expected: 1, actual: ended.Count);
            Assert.AreEqual(expected: ChatOverlayHostTurnEnd.Cancelled, actual: ended[index: 0].End);
        }

        [Test]
        public void PlayerLine_WhileAHostTurnRuns_IsShown_AndStartsItsTurnOnceTheSlotIsFree()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.TryStartHostTurn(request: Request(ended: new List<ChatOverlayHostTurnResult>()));

            harness.Controller.Submit(text: "build a castle");
            harness.Controller.Tick();

            Assert.AreEqual(expected: 1, actual: harness.Sender.Requests.Count,
                message: "the player's line does not interrupt the host turn");
            Assert.AreEqual(expected: ChatFeedLineKind.Player, actual: harness.LastLine.Kind,
                message: "the line shows at once, no busy notice");
            Assert.AreEqual(expected: "build a castle", actual: harness.LastLine.Text);
            Assert.AreEqual(expected: 1, actual: harness.Controller.WaitingLineCount);
            Assert.IsFalse(
                condition: harness.Controller.TryStartHostTurn(
                    request: new ChatOverlayHostTurnRequest { Text = "wake" }),
                message: "a waiting player line goes before the next host turn");

            harness.Sender.Complete();
            harness.Controller.Tick();

            Assert.AreEqual(expected: 2, actual: harness.Sender.Requests.Count);
            Assert.AreEqual(expected: "build a castle", actual: harness.Sender.Requests[index: 1].Text);
            Assert.AreEqual(expected: 0, actual: harness.Controller.WaitingLineCount);
        }

        [Test]
        public void SecondHostTurn_WhileOneRuns_IsRefused_WithoutACallback()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            harness.Controller.TryStartHostTurn(request: Request(ended: ended));

            Assert.IsFalse(condition: harness.Controller.TryStartHostTurn(request: Request(ended: ended)));
            Assert.IsEmpty(collection: ended);
        }

        [Test]
        public void HostTurn_IsRefused_WithNoAiConnected_OrNoText()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            ChatOverlayHostTurnRequest empty = Request(ended: ended);
            empty.Text = " ";

            Assert.IsFalse(condition: harness.Controller.TryStartHostTurn(request: empty));
            harness.Sender.IsAvailable = false;
            Assert.IsFalse(condition: harness.Controller.TryStartHostTurn(request: Request(ended: ended)));
            Assert.IsEmpty(collection: harness.Controller.Feed.Lines);
            Assert.IsEmpty(collection: ended);
        }

        [Test]
        public void FailedHostTurn_ReportsTheFailure_WithoutAFeedLine()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            harness.Controller.TryStartHostTurn(request: Request(ended: ended));

            harness.Sender.Observer.OnChunk(chunk: new LlmStreamChunk
                { IsDone = true, ErrorCode = LlmErrorCode.BackendUnavailable });

            Assert.AreEqual(expected: 1, actual: ended.Count);
            Assert.AreEqual(expected: ChatOverlayHostTurnEnd.Failed, actual: ended[index: 0].End);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: ended[index: 0].ErrorCode);
            Assert.AreEqual(expected: 1, actual: harness.Controller.Feed.Lines.Count,
                message: "the host reports the outcome itself");
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
        }

        [Test]
        public void ShowAnswer_StreamsTheAnswer_LikeATypedTurn()
        {
            using ChatOverlayHarness harness = new();
            List<ChatOverlayHostTurnResult> ended = new();
            harness.Controller.TryStartHostTurn(request: Request(ended: ended, showAnswer: true));

            harness.Sender.Stream(text: "Fixed.");
            harness.Sender.Complete();
            harness.Controller.Tick();

            Assert.AreEqual(expected: ChatFeedLineKind.Assistant, actual: harness.LastLine.Kind);
            Assert.AreEqual(expected: "Fixed.", actual: harness.LastLine.Text);
            Assert.AreEqual(expected: ChatOverlayHostTurnEnd.Completed, actual: ended[index: 0].End);
        }
    }
}
