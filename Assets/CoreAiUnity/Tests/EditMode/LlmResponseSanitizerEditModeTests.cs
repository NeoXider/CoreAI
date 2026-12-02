using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class LlmStructuredPayloadSanitizerEditModeTests
    {
        [Test]
        public void TryPrepareJsonObject_StripsJsonFence()
        {
            const string raw = "```json\n{\"a\":1}\n```";
            Assert.IsTrue(
                condition: LlmStructuredPayloadSanitizer.TryPrepareJsonObject(raw: raw, jsonObject: out string j));
            Assert.AreEqual(expected: "{\"a\":1}", actual: j);
        }

        [Test]
        public void TryPrepareJsonObject_BalancedInsideStringWithBraces()
        {
            const string raw = "{\"x\":\"}\"}";
            Assert.IsTrue(
                condition: LlmStructuredPayloadSanitizer.TryPrepareJsonObject(raw: raw, jsonObject: out string j));
            Assert.AreEqual(expected: raw, actual: j);
        }

        [Test]
        public void TryPrepareJsonObject_PreambleBeforeObject()
        {
            const string raw = "Here you go:\n{\"ok\":true}";
            Assert.IsTrue(
                condition: LlmStructuredPayloadSanitizer.TryPrepareJsonObject(raw: raw, jsonObject: out string j));
            Assert.AreEqual(expected: "{\"ok\":true}", actual: j);
        }

        [Test]
        public void TryPrepareJsonObject_DoubleFence()
        {
            const string raw = "```\n```json\n{\"n\":2}\n```\n```";
            Assert.IsTrue(
                condition: LlmStructuredPayloadSanitizer.TryPrepareJsonObject(raw: raw, jsonObject: out string j));
            Assert.AreEqual(expected: "{\"n\":2}", actual: j);
        }

        [Test]
        public void TryPrepareJsonObject_NoJson_ReturnsFalse()
        {
            Assert.IsFalse(
                condition: LlmStructuredPayloadSanitizer.TryPrepareJsonObject(raw: "no braces here",
                    jsonObject: out _));
            Assert.IsFalse(condition: LlmStructuredPayloadSanitizer.TryPrepareJsonObject(raw: null, jsonObject: out _));
        }

        [Test]
        public void TryPrepareJsonObject_FirstObjectWhenTwoSequential()
        {
            const string raw = "{\"a\":1}{\"b\":2}";
            Assert.IsTrue(
                condition: LlmStructuredPayloadSanitizer.TryPrepareJsonObject(raw: raw, jsonObject: out string j));
            Assert.AreEqual(expected: "{\"a\":1}", actual: j);
        }

        [Test]
        public void StripMarkdownCodeFence_NoFence_Unchanged()
        {
            const string raw = "{\"x\":1}";
            Assert.AreEqual(expected: raw, actual: LlmStructuredPayloadSanitizer.StripMarkdownCodeFences(s: raw));
        }
    }
}
