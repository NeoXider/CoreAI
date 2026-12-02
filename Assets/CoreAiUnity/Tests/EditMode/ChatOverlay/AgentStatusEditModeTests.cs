using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The agent HUD: the status line follows the turn's own tool events within one tick, ignores other turns,
    /// shows retries and elapsed time, and clears on done, error and cancel.
    /// </summary>
    [TestFixture]
    public sealed class AgentStatusEditModeTests
    {
        [Test]
        public void Turn_StartsThinking()
        {
            using ChatOverlayHarness harness = new();

            harness.Controller.Submit(text: "build a tower");

            Assert.AreEqual(expected: AgentStatusKind.Thinking, actual: harness.View.StatusKind);
            Assert.AreEqual(expected: "thinking", actual: harness.View.StatusText);
        }

        [Test]
        public void ToolEventOfThisTurn_ShowsTheToolOnTheNextTick()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a tower");
            string trace = harness.Controller.ActiveTraceId;

            harness.ToolEvents.Start(traceId: trace, tool: "execute_lua");
            Assert.AreEqual(expected: "thinking", actual: harness.View.StatusText,
                message: "events apply on the tick, on the owning thread");
            harness.Controller.Tick();

            Assert.AreEqual(expected: AgentStatusKind.RunningTool, actual: harness.View.StatusKind);
            Assert.AreEqual(expected: "running execute_lua", actual: harness.View.StatusText);

            harness.ToolEvents.Complete(traceId: trace, tool: "execute_lua");
            harness.Controller.Tick();
            Assert.AreEqual(expected: "thinking", actual: harness.View.StatusText);
        }

        [Test]
        public void ToolEventOfAnotherTurn_IsIgnored()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a tower");

            harness.ToolEvents.Start(traceId: "someone-else", tool: "execute_lua");
            harness.Controller.Tick();

            Assert.AreEqual(expected: "thinking", actual: harness.View.StatusText);
        }

        [Test]
        public void ToolEvent_WhileIdle_ShowsNothing()
        {
            using ChatOverlayHarness harness = new();

            harness.ToolEvents.Start(traceId: "any", tool: "execute_lua");
            harness.Controller.Tick();

            Assert.AreEqual(expected: "", actual: harness.View.StatusText);
            Assert.AreEqual(expected: 0, actual: harness.View.StatusHistory.Count);
        }

        [Test]
        public void ConfiguredToolText_ReplacesTheRunningFormat()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "load my mod");

            harness.ToolEvents.Start(traceId: harness.Controller.ActiveTraceId, tool: "manage_mods");
            harness.Controller.Tick();

            Assert.AreEqual(expected: "loading mod", actual: harness.View.StatusText);
        }

        [Test]
        public void FailedTool_ShowsRetry_ThenTheNumberedAttempt()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "build a tower");
            string trace = harness.Controller.ActiveTraceId;
            harness.ToolEvents.Start(traceId: trace, tool: "execute_lua");
            harness.ToolEvents.Fail(traceId: trace, tool: "execute_lua");
            harness.Controller.Tick();

            Assert.AreEqual(expected: AgentStatusKind.Retrying, actual: harness.View.StatusKind);
            Assert.AreEqual(expected: "execute_lua failed, retrying", actual: harness.View.StatusText);

            harness.ToolEvents.Start(traceId: trace, tool: "execute_lua");
            harness.Controller.Tick();
            Assert.AreEqual(expected: "running execute_lua (retry 1)", actual: harness.View.StatusText);
        }

        [Test]
        public void StreamingText_ShowsAnswering()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Sender.Stream(text: "Hello");
            harness.Controller.Tick();

            Assert.AreEqual(expected: AgentStatusKind.Answering, actual: harness.View.StatusKind);
        }

        [Test]
        public void ElapsedSeconds_AreShown_AndRefreshOncePerSecond()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");

            harness.Clock.Advance(seconds: 3.2d);
            harness.Controller.Tick();
            Assert.AreEqual(expected: "thinking \u00b7 3s", actual: harness.View.StatusText);
            int pushes = harness.View.StatusHistory.Count;

            harness.Clock.Advance(seconds: 0.3d);
            harness.Controller.Tick();
            Assert.AreEqual(expected: pushes, actual: harness.View.StatusHistory.Count,
                message: "no re-render inside the same second");
        }

        [Test]
        public void Status_ClearsWhenTheTurnIsDone()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");
            harness.ToolEvents.Start(traceId: harness.Controller.ActiveTraceId, tool: "execute_lua");
            harness.Controller.Tick();

            harness.Sender.Stream(text: "Built.");
            harness.Sender.Complete();

            Assert.AreEqual(expected: "", actual: harness.View.StatusText);
            Assert.AreEqual(expected: AgentStatusKind.Idle, actual: harness.View.StatusKind);
        }

        [Test]
        public void Status_ClearsWhenTheTurnFails()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");
            harness.ToolEvents.Start(traceId: harness.Controller.ActiveTraceId, tool: "execute_lua");
            harness.Controller.Tick();

            harness.Sender.Fail(kind: ChatOverlayTurnFailureKind.Error, message: "provider down");

            Assert.AreEqual(expected: "", actual: harness.View.StatusText);
        }

        [Test]
        public void Status_ClearsWhenTheTurnIsCancelled()
        {
            using ChatOverlayHarness harness = new();
            harness.Controller.Submit(text: "hi");
            harness.ToolEvents.Start(traceId: harness.Controller.ActiveTraceId, tool: "execute_lua");
            harness.Controller.Tick();

            harness.Controller.Submit(text: "/stop");

            Assert.AreEqual(expected: "", actual: harness.View.StatusText);
            Assert.IsFalse(condition: harness.Controller.IsTurnActive);
        }

        [Test]
        public void ParallelTools_ShowTheOneStillRunning()
        {
            AgentStatusTracker tracker = new();
            tracker.BeginTurn(now: 0d);

            tracker.ToolStarted(toolName: "execute_lua");
            tracker.ToolStarted(toolName: "camera_capture");
            tracker.ToolCompleted(toolName: "camera_capture");

            Assert.AreEqual(expected: AgentStatusKind.RunningTool, actual: tracker.Kind);
            Assert.AreEqual(expected: "execute_lua", actual: tracker.ToolName);
        }

        [Test]
        public void ReportRetry_FromAHost_UsesTheRetryFormat()
        {
            AgentStatusTracker tracker = new();
            tracker.BeginTurn(now: 0d);

            tracker.ReportRetry(subject: "request", attempt: 2);

            Assert.AreEqual(expected: AgentStatusKind.Retrying, actual: tracker.Kind);
            Assert.AreEqual(expected: "request failed, retrying", actual: tracker.Format(now: 0.5d));
        }

        [Test]
        public void Version_ChangesOnlyOnTransitions()
        {
            AgentStatusTracker tracker = new();
            tracker.BeginTurn(now: 0d);
            int started = tracker.Version;

            tracker.MarkThinking();
            Assert.AreEqual(expected: started, actual: tracker.Version);

            tracker.MarkAnswering();
            Assert.AreEqual(expected: started + 1, actual: tracker.Version);
        }
    }
}
