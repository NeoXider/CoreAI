using CoreAI.Ai;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Verifies the on-demand <c>game_state</c> tool serializes the live telemetry snapshot so an agent can
    /// pull current state instead of relying on stale values baked into history.
    /// </summary>
    public sealed class GameStateLlmToolEditModeTests
    {
        [Test]
        public void BuildStateJson_SerializesCurrentTelemetry()
        {
            SessionTelemetryCollector col = new();
            col.SetTelemetry(key: "wave", value: 3);
            col.SetTelemetry(key: "mode", value: "arena");

            string json = GameStateLlmTool.BuildStateJson(snap: col.BuildSnapshot());

            StringAssert.StartsWith(expected: "{\"telemetry\":{", actual: json);
            StringAssert.Contains(expected: "\"wave\":\"3\"", actual: json);
            StringAssert.Contains(expected: "\"mode\":\"arena\"", actual: json);
        }

        [Test]
        public void BuildStateJson_EmptyTelemetry_ReturnsEmptyObject()
        {
            SessionTelemetryCollector col = new();
            string json = GameStateLlmTool.BuildStateJson(snap: col.BuildSnapshot());
            Assert.AreEqual(expected: "{\"telemetry\":{}}", actual: json);
        }

        [Test]
        public void Tool_ExposesGameStateName_AndAllowsDuplicates()
        {
            GameStateLlmTool tool = new(telemetry: new SessionTelemetryCollector());
            Assert.AreEqual(expected: "game_state", actual: tool.Name);
            Assert.IsTrue(condition: tool.AllowDuplicates,
                message: "Re-reading live state must be allowed on every call.");
        }
    }
}
