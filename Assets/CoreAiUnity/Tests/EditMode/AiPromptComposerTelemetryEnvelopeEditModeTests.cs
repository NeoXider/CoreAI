using CoreAI.Ai;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Verifies the telemetry gate in <see cref="AiPromptComposer.BuildUserPayload"/>: the JSON envelope
    /// (<c>{"telemetry":..,"hint":..,"ai_task_source":..}</c>) is emitted only when the game has published
    /// telemetry; a turn with no telemetry (plain chat) sends the raw hint text so the model is not handed a
    /// confusing JSON wrapper.
    /// </summary>
    public sealed class AiPromptComposerTelemetryEnvelopeEditModeTests
    {
        private static AiPromptComposer NewComposer()
        {
            return new AiPromptComposer(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());
        }

        [Test]
        public void EmptyTelemetry_SendsPlainHint_NoEnvelope()
        {
            AiPromptComposer composer = NewComposer();
            GameSessionSnapshot snap = new(); // game published no telemetry

            string u = composer.BuildUserPayload(snap: snap, task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.PlainChat,
                Hint = "привет",
                SourceTag = "Chat"
            });

            Assert.AreEqual(expected: "привет", actual: u,
                message: "Plain chat must send the raw hint, not a JSON envelope.");
            StringAssert.DoesNotContain(expected: "telemetry", actual: u);
            StringAssert.DoesNotContain(expected: "ai_task_source", actual: u);
        }

        [Test]
        public void WithTelemetry_WrapsEnvelope_ForAutonomousAgents()
        {
            AiPromptComposer composer = NewComposer();
            GameSessionSnapshot snap = new();
            snap.Telemetry[key: "wave"] = "3";

            string u = composer.BuildUserPayload(snap: snap, task: new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "plan the next wave",
                SourceTag = "Arena"
            });

            StringAssert.Contains(expected: "\"telemetry\":", actual: u);
            StringAssert.Contains(expected: "\"wave\":\"3\"", actual: u);
            StringAssert.Contains(expected: "\"hint\":\"plan the next wave\"", actual: u);
            StringAssert.Contains(expected: "\"ai_task_source\":\"Arena\"", actual: u);
        }
    }
}
