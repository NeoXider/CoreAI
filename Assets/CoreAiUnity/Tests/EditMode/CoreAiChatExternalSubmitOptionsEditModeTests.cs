using CoreAI.Chat;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Field-contract coverage for <see cref="CoreAiChatExternalSubmitOptions"/> used by
    /// <see cref="CoreAiChatPanel.SubmitMessageFromExternalAsync"/>.
    /// </summary>
    public sealed class CoreAiChatExternalSubmitOptionsEditModeTests
    {
        [Test]
        public void Defaults_AppendUserTrue_SimulatedNull()
        {
            CoreAiChatExternalSubmitOptions o = new();
            Assert.IsTrue(condition: o.AppendUserMessageToChat);
            Assert.IsNull(anObject: o.SimulatedAssistantReply);
        }

        [Test]
        public void Overrides_Persist()
        {
            CoreAiChatExternalSubmitOptions o = new()
            {
                AppendUserMessageToChat = false,
                SimulatedAssistantReply = "NPC line"
            };
            Assert.IsFalse(condition: o.AppendUserMessageToChat);
            Assert.AreEqual(expected: "NPC line", actual: o.SimulatedAssistantReply);
        }
    }
}
