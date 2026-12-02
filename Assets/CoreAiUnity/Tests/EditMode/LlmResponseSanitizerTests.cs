using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class LlmResponseSanitizerTests
    {
        [Test]
        public void StripLeadingSystemPromptEcho_NoSystem_ReturnsOriginal()
        {
            string c = "Привет!";
            Assert.AreEqual(expected: c,
                actual: LlmResponseSanitizer.StripLeadingSystemPromptEcho(content: c, systemPrompt: null));
            Assert.AreEqual(expected: c,
                actual: LlmResponseSanitizer.StripLeadingSystemPromptEcho(content: c, systemPrompt: ""));
        }

        [Test]
        public void StripLeadingSystemPromptEcho_ShortPrefixMatch_DoesNotStrip()
        {
            string system = "Hi";
            string content = "Hello there";
            Assert.AreEqual(expected: content,
                actual: LlmResponseSanitizer.StripLeadingSystemPromptEcho(content: content, systemPrompt: system));
        }

        [Test]
        public void StripLeadingSystemPromptEcho_LongEcho_StripsOnce()
        {
            string system = new string(c: 'a', count: 250) + " SYSTEM";
            string content = system + " visible reply";
            string got = LlmResponseSanitizer.StripLeadingSystemPromptEcho(content: content, systemPrompt: system);
            Assert.AreEqual(expected: "visible reply", actual: got);
        }

        [Test]
        public void StripLeadingSystemPromptEcho_DoubleEcho_StripsTwice()
        {
            string system = new string(c: 'b', count: 220) + "X";
            string content = system + system + "tail";
            string got = LlmResponseSanitizer.StripLeadingSystemPromptEcho(content: content, systemPrompt: system);
            Assert.AreEqual(expected: "tail", actual: got);
        }

        [Test]
        public void StripLeadingSystemPromptEcho_TrimsLeadingWhitespaceBeforeCompare()
        {
            string system = new string(c: 'c', count: 200) + "Y";
            string content = "  \n" + system + " ok";
            string got = LlmResponseSanitizer.StripLeadingSystemPromptEcho(content: content, systemPrompt: system);
            Assert.AreEqual(expected: "ok", actual: got);
        }
    }
}
