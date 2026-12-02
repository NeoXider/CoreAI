using System;
using CoreAI.Chat;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode tests for <see cref="CoreAiChatPanel.ClampAssistantForRender"/> — the WebGL GPU-buffer
    /// backstop that hard-caps oversized assistant text before it is rendered into a single bubble.
    /// Pure string logic, so these run on any supported Unity (6.0+).
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatPanelRenderLimitTests
    {
        [Test]
        public void ClampAssistantForRender_ShortText_ReturnedUnchanged()
        {
            const string text = "A normal answer with `code`.";
            Assert.AreEqual(expected: text, actual: CoreAiChatPanel.ClampAssistantForRender(text: text));
        }

        [Test]
        public void ClampAssistantForRender_NullOrEmpty_PassesThrough()
        {
            Assert.IsNull(anObject: CoreAiChatPanel.ClampAssistantForRender(text: null));
            Assert.AreEqual(expected: string.Empty,
                actual: CoreAiChatPanel.ClampAssistantForRender(text: string.Empty));
        }

        [Test]
        public void ClampAssistantForRender_AtLimit_NotTruncated()
        {
            string text = new(c: 'a', count: CoreAiChatPanel.MaxAssistantRenderChars);
            Assert.AreEqual(expected: text, actual: CoreAiChatPanel.ClampAssistantForRender(text: text));
        }

        [Test]
        public void ClampAssistantForRender_OverLimit_Shortened()
        {
            // Mimics the prod incident: a ~16k-char model dump.
            string text = new(c: 'x', count: 16002);
            string result = CoreAiChatPanel.ClampAssistantForRender(text: text);

            Assert.Less(arg1: result.Length, arg2: text.Length, message: "Oversized assistant text must be shortened.");
            StringAssert.StartsWith(expected: new string(c: 'x', count: CoreAiChatPanel.MaxAssistantRenderChars),
                actual: result);
        }

        [Test]
        public void ClampAssistantForRender_TruncationInsideCodeFence_ClosesFence()
        {
            string text = "```python\n" + new string(c: 'y', count: CoreAiChatPanel.MaxAssistantRenderChars);
            string result = CoreAiChatPanel.ClampAssistantForRender(text: text);

            int fences = CountOccurrences(haystack: result, needle: "```");
            Assert.AreEqual(expected: 0, actual: fences % 2,
                message: "A truncated code fence must be closed so markdown stays valid.");
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0;
            int index = 0;
            while ((index = haystack.IndexOf(value: needle, startIndex: index,
                       comparisonType: StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }

            return count;
        }
    }
}
