using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The prompt copy of a history only grows at its end between compactions: the pruner may leave out an exact
    /// consecutive duplicate (a decision made once, from the message before it) and nothing else. Old tool results,
    /// repeated tool results and old reasoning stay as they were sent.
    /// </summary>
    [TestFixture]
    public sealed class ConversationHistoryPrunerEditModeTests
    {
        [Test]
        public void Prune_CollapsesExactConsecutiveDuplicates_UsingTrimmedContent()
        {
            ChatMessage[] history =
            {
                Msg(role: "user", content: "same"),
                Msg(role: "user", content: " same \n"),
                Msg(role: "assistant", content: "same"),
                Msg(role: "assistant", content: "same")
            };

            ChatMessage[] pruned = ConversationHistoryPruner.Prune(history: history);

            Assert.AreEqual(expected: 2, actual: pruned.Length);
            Assert.AreEqual(expected: "user", actual: pruned[0].Role);
            Assert.AreEqual(expected: "assistant", actual: pruned[1].Role);
        }

        [Test]
        public void Prune_WhenNothingRemoved_ReturnsOriginalArrayReference()
        {
            ChatMessage[] history = { Msg(role: "user", content: "u0"), Msg(role: "assistant", content: "a0") };

            Assert.AreSame(expected: history, actual: ConversationHistoryPruner.Prune(history: history));
        }

        [Test]
        public void Prune_IsAppendStable_ADecisionNeverChangesWhenMessagesFollow()
        {
            ChatMessage[] first =
            {
                Msg(role: "user", content: "ok"), Msg(role: "user", content: "ok"), Msg(role: "assistant", content: "a")
            };
            ChatMessage[] longer =
            {
                Msg(role: "user", content: "ok"), Msg(role: "user", content: "ok"), Msg(role: "assistant", content: "a"),
                Msg(role: "assistant", content: "a"), Msg(role: "user", content: "next")
            };

            ChatMessage[] before = ConversationHistoryPruner.Prune(history: first);
            ChatMessage[] after = ConversationHistoryPruner.Prune(history: longer);

            for (int i = 0; i < before.Length; i++)
                Assert.AreEqual(expected: before[i].Content, actual: after[i].Content,
                    message: "The pruned copy of the shorter history is a prefix of the longer one's.");
        }

        [Test]
        public void Prune_KeepsEveryToolResult_AndRepeatedOnes_AndOldReasoning()
        {
            ChatMessage[] history =
            {
                Msg(role: "user", content: "u0"),
                Msg(role: "tool", content: "## Tool Results\n- get_stock: ok 12"),
                Msg(role: "assistant", content: "<think>R</think>A"),
                Msg(role: "user", content: "u1"),
                Msg(role: "tool", content: "## Tool Results\n- get_stock: ok 12"),
                Msg(role: "assistant", content: "B")
            };

            Assert.AreSame(expected: history, actual: ConversationHistoryPruner.Prune(history: history),
                message: "A repeated tool result, an old one, and stored reasoning are not rewritten here.");
        }

        private static ChatMessage Msg(string role, string content)
        {
            return new ChatMessage { Role = role, Content = content };
        }
    }
}
