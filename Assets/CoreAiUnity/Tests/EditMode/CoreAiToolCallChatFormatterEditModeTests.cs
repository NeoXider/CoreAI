using System.Collections.Generic;
using CoreAI.Chat;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class CoreAiToolCallChatFormatterEditModeTests
    {
        [Test]
        public void BuildDisplayText_EmptyToolName_UsesPlaceholder()
        {
            string s = CoreAiToolCallChatFormatter.BuildDisplayText(toolName: " ", arguments: null, result: null);
            StringAssert.StartsWith(expected: "[Tool] (tool)", actual: s);
        }

        [Test]
        public void BuildDisplayText_IncludesArgsAndResult()
        {
            Dictionary<string, object> args = new() { [key: "action"] = "write", [key: "content"] = "hello" };
            string s = CoreAiToolCallChatFormatter.BuildDisplayText(toolName: "memory", arguments: args,
                result: "{\"ok\":true}", maxCharsPerSection: 200);
            StringAssert.Contains(expected: "memory", actual: s);
            StringAssert.Contains(expected: "args:", actual: s);
            StringAssert.Contains(expected: "action", actual: s);
            StringAssert.Contains(expected: "result:", actual: s);
            StringAssert.Contains(expected: "ok", actual: s);
        }

        [Test]
        public void BuildDisplayText_TruncatesLongResult()
        {
            string longText = new(c: 'x', count: 500);
            string s = CoreAiToolCallChatFormatter.BuildDisplayText(toolName: "t", arguments: null, result: longText,
                maxCharsPerSection: 80);
            StringAssert.Contains(expected: "...", actual: s);
            Assert.LessOrEqual(arg1: s.Length, arg2: 200);
        }
    }
}
