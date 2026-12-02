using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The status of a turn as the tracker keeps it: what the model is writing when it composes a tool call, and
    /// how much it has produced so far. A turn that writes a long script used to read "thinking" from start to end.
    /// </summary>
    [TestFixture]
    public sealed class AgentStatusTrackerEditModeTests
    {
        [Test]
        public void ToolComposing_SaysWhatIsBeingWritten_ThenTheToolRuns()
        {
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0d);

            status.ToolComposing(toolName: "execute_lua", characters: 512);

            Assert.AreEqual(expected: AgentStatusKind.ComposingTool, actual: status.Kind);
            Assert.AreEqual(expected: "execute_lua", actual: status.ToolName);
            Assert.AreEqual(expected: 512, actual: status.ComposingCharacters);
            Assert.AreEqual(expected: "writing a script", actual: status.Format(now: 0d));

            status.ToolStarted(toolName: "execute_lua");
            Assert.AreEqual(expected: AgentStatusKind.RunningTool, actual: status.Kind);
            Assert.AreEqual(expected: 0, actual: status.ComposingCharacters,
                message: "the size belongs to the composing state only");

            status.ToolCompleted(toolName: "execute_lua");
            Assert.AreEqual(expected: AgentStatusKind.Thinking, actual: status.Kind);
        }

        [Test]
        public void ToolComposing_WithoutAConfiguredText_UsesTheFormat()
        {
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0d);

            status.ToolComposing(toolName: "world_command", characters: 300);
            Assert.AreEqual(expected: "preparing world_command", actual: status.Format(now: 0d));

            status.ToolComposing(toolName: "", characters: 600);
            Assert.AreEqual(expected: "preparing tool", actual: status.Format(now: 0d),
                message: "a provider may send the name late");
        }

        [Test]
        public void ToolComposing_DoesNotHideARunningToolOrARetry()
        {
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0d);
            status.ToolStarted(toolName: "get_mod_logs");

            status.ToolComposing(toolName: "execute_lua", characters: 400);
            Assert.AreEqual(expected: AgentStatusKind.RunningTool, actual: status.Kind);

            status.ToolFailed(toolName: "get_mod_logs");
            status.ToolComposing(toolName: "execute_lua", characters: 800);
            Assert.AreEqual(expected: AgentStatusKind.Retrying, actual: status.Kind);
            Assert.AreEqual(expected: 200, actual: status.OutputTokens,
                message: "what arrived is counted whatever the line shows");
        }

        [Test]
        public void ToolComposing_WhileIdle_IsIgnored()
        {
            AgentStatusTracker status = new();

            status.ToolComposing(toolName: "execute_lua", characters: 400);
            status.AddStreamedCharacters(characters: 400);

            Assert.AreEqual(expected: AgentStatusKind.Idle, actual: status.Kind);
            Assert.AreEqual(expected: 0, actual: status.OutputTokens);
        }

        [Test]
        public void OutputTokens_CountEverythingThatArrived_AndShowAfterTheElapsedTime()
        {
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0d);

            status.AddStreamedCharacters(characters: 400);
            status.ToolComposing(toolName: "execute_lua", characters: 4000);

            Assert.AreEqual(expected: 1100, actual: status.OutputTokens);
            Assert.AreEqual(expected: "writing a script", actual: status.Format(now: 0.5d),
                message: "no elapsed time yet, so no count either");
            Assert.AreEqual(expected: "writing a script · 12s · ~1.1k tokens", actual: status.Format(now: 12d));
        }

        [Test]
        public void OutputTokens_KeepWhatAnEarlierResponseWrote()
        {
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0d);
            status.ToolComposing(toolName: "execute_lua", characters: 2000);
            status.ToolStarted(toolName: "execute_lua");
            status.ToolCompleted(toolName: "execute_lua");

            status.ToolComposing(toolName: "execute_lua", characters: 400);

            Assert.AreEqual(expected: 600, actual: status.OutputTokens,
                message: "the next response counts from zero, on top of the first");
        }

        [Test]
        public void OutputTokens_StartAgainWithTheNextTurn_AndCanBeHidden()
        {
            ChatOverlayOptions options = new() { OutputTokensFormat = "" };
            AgentStatusTracker status = new(options: options);
            status.BeginTurn(now: 0d);
            status.AddStreamedCharacters(characters: 4000);
            Assert.AreEqual(expected: "thinking · 5s", actual: status.Format(now: 5d));

            status.EndTurn();
            Assert.AreEqual(expected: 1000, actual: status.OutputTokens,
                message: "kept for whoever reads it after the turn");

            status.BeginTurn(now: 10d);
            Assert.AreEqual(expected: 0, actual: status.OutputTokens);
        }

        [Test]
        public void Version_FollowsTheShownCount_NotEveryChunk()
        {
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0d);
            status.AddStreamedCharacters(characters: 400);
            int version = status.Version;

            status.AddStreamedCharacters(characters: 4);
            Assert.AreEqual(expected: version, actual: status.Version, message: "101 tokens still reads 100");

            status.AddStreamedCharacters(characters: 40);
            Assert.Greater(arg1: status.Version, arg2: version, message: "111 tokens reads 110");
        }

        [TestCase(arg1: 0, arg2: "0")]
        [TestCase(arg1: 4, arg2: "10")]
        [TestCase(arg1: 352, arg2: "350")]
        [TestCase(arg1: 355, arg2: "360")]
        [TestCase(arg1: 996, arg2: "1.0k")]
        [TestCase(arg1: 1234, arg2: "1.2k")]
        [TestCase(arg1: 12345, arg2: "12.3k")]
        public void FormatTokens_RoundsAnEstimate(int tokens, string expected)
        {
            Assert.AreEqual(expected: expected, actual: AgentStatusTracker.FormatTokens(tokens: tokens));
        }

        [Test]
        public void BackgroundDetail_ShowsWhileIdle_AndATurnShowsItsOwnStatus()
        {
            AgentStatusTracker status = new();
            int version = status.Version;

            status.SetBackgroundDetail(detail: "builder-1 working");
            Assert.AreEqual(expected: "builder-1 working", actual: status.Format(now: 0d));
            Assert.IsFalse(condition: status.IsActive, message: "background work is not a turn");
            Assert.Greater(arg1: status.Version, arg2: version);

            status.BeginTurn(now: 1d);
            Assert.AreEqual(expected: "thinking", actual: status.Format(now: 1d));

            status.EndTurn();
            Assert.AreEqual(expected: "builder-1 working", actual: status.Format(now: 2d),
                message: "a turn does not clear it");

            status.SetBackgroundDetail(detail: "");
            Assert.AreEqual(expected: "", actual: status.Format(now: 3d));
        }

        [Test]
        public void Detail_ReplacesTheComposingText_AsItDoesThinking()
        {
            AgentStatusTracker status = new();
            status.BeginTurn(now: 0d);
            status.SetDetail(detail: "builder: walls 2/5");

            status.ToolComposing(toolName: "execute_lua", characters: 400);

            Assert.AreEqual(expected: "builder: walls 2/5", actual: status.Format(now: 0d));
        }
    }
}
