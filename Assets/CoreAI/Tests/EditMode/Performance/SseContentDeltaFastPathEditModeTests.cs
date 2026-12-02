#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode.Performance
{
    /// <summary>
    /// The streamed content-delta fast path (<c>SseContentDeltaReader</c>): every chunk it accepts must produce
    /// exactly the update the full Newtonsoft parse produces, every chunk it declines must still be parsed by
    /// the full path, and the accepted shape has an allocation budget with a negative twin (the full parse
    /// of the same line, which must break it).
    /// </summary>
    [TestFixture]
    public sealed class SseContentDeltaFastPathEditModeTests
    {
        private const string Content =
            "data: {\"id\":\"chatcmpl-9x\",\"object\":\"chat.completion.chunk\",\"created\":1731300000," +
            "\"model\":\"gpt-4o-mini-2024-07-18\",\"system_fingerprint\":\"fp_0ba0d124f1\"," +
            "\"choices\":[{\"index\":0,\"delta\":{\"content\":\" world\"},\"logprobs\":null,\"finish_reason\":null}]}";

        /// <summary>Chunks the fast path must accept: the shapes that carry the tokens of a turn.</summary>
        private static readonly string[] Accepted =
        {
            Content,
            "data: {\"id\":\"chatcmpl-9x\",\"object\":\"chat.completion.chunk\",\"created\":1731300000,\"model\":\"m\"," +
            "\"service_tier\":\"default\",\"system_fingerprint\":null,\"usage\":null,\"obfuscation\":\"Zx1\"," +
            "\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"Hi\",\"refusal\":null}," +
            "\"logprobs\":null,\"finish_reason\":null}]}",
            "data:{\"id\":\"ds-1\",\"model\":\"deepseek-reasoner\",\"choices\":[{\"index\":0,\"delta\":" +
            "{\"content\":null,\"reasoning_content\":\"Let me think\"},\"finish_reason\":null}]}",
            "data: {\"id\":\"lm-1\",\"model\":\"qwen3\",\"choices\":[{\"index\":0,\"delta\":" +
            "{\"content\":\"Answer\",\"reasoning\":\"why\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"\",\"reasoning\":null,\"reasoningContent\":\"camel\"," +
            "\"reasoning_text\":\"text\"}}]}",
            "data: {\"model\":\"  padded-model  \",\"choices\":[{\"delta\":{\"content\":\"esc \\\" \\\\ \\/ \\b \\f \\n \\r \\t \\u00e9\\u4e2d\"}}]}",
            "  data:   { \"choices\" : [ { \"index\" : 3 , \"delta\" : { \"content\" : \"spaced\" } } ] }   ",
            "data: {\"choices\":[{\"delta\":{\"content\":\"<think>raw</think> kept verbatim\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"\",\"reasoning_content\":\"reasoning only, empty content\"}}]}",
            "data: {\"id\":\"\",\"choices\":[{\"delta\":{\"content\":\"empty id\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"emoji 😀 raw\"}}]}"
        };

        /// <summary>Chunks the fast path must decline, so the full parse decides them (some of them throw there).</summary>
        private static readonly string[] Declined =
        {
            "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}",
            "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"x\"},\"finish_reason\":\"length\"}]}",
            "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"\"}}]}",
            "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\"," +
            "\"type\":\"function\",\"function\":{\"name\":\"spawn\",\"arguments\":\"{\\\"a\\\":\"}}]}}]}",
            "data: {\"id\":\"c\",\"choices\":[],\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":7,\"total_tokens\":18}}",
            "data: {\"id\":\"c\",\"choices\":[{\"delta\":{\"content\":\"x\"}}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2,\"total_tokens\":3}}",
            "data: {\"error\":{\"code\":\"429\",\"message\":\"slow down\"}}",
            "data: {\"generation_progress\":{\"phase\":\"processing\"},\"choices\":[]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"a\",\"content\":\"b\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"lone \\ud83d surrogate\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"pair \\ud83d\\ude00 escaped\"}}]}",
            "data: {\"created\":0123,\"choices\":[{\"delta\":{\"content\":\"octal\"}}]}",
            "data: {\"created\":1.5,\"choices\":[{\"delta\":{\"content\":\"float\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"one\"}},{\"delta\":{\"content\":\"two\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"x\"},\"text\":\"legacy\"}]}",
            "data: {\"choices\":[{\"message\":{\"content\":\"whole message\"}}]}",
            "data: {\"choices\":[{\"text\":\"legacy text\"}]}",
            "data: {\"x_groq\":{\"usage\":{}},\"choices\":[{\"delta\":{\"content\":\"x\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":7}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]} trailing",
            "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}{\"second\":1}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}} ]",
            "data: {\"choices\":{\"delta\":{\"content\":\"x\"}}}",
            "data: {\"id\":null,\"choices\":[{\"delta\":{\"content\":\"null id\"}}]}",
            "data: {\"model\":null,\"choices\":[{\"delta\":{\"content\":\"null model\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"bad \\x escape\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"raw\ttab\"}}]}",
            "data: {/*c*/\"choices\":[{\"delta\":{\"content\":\"comment\"}}]}",
            "data: {}",
            "data: [DONE]",
            ": keep-alive",
            ""
        };

        [Test]
        public void FastPath_AcceptsTheTokenShapes()
        {
            for (int index = 0; index < Accepted.Length; index++)
                Assert.IsTrue(condition: MeaiOpenAiChatClient.SseContentFastPathAcceptsForTests(line: Accepted[index]),
                    message: "accepted shape " + index + " fell back to the full parse: " + Accepted[index]);
        }

        [Test]
        public void FastPath_DeclinesEverythingElse()
        {
            for (int index = 0; index < Declined.Length; index++)
                Assert.IsFalse(condition: MeaiOpenAiChatClient.SseContentFastPathAcceptsForTests(line: Declined[index]),
                    message: "declined shape " + index + " was taken by the fast path: " + Declined[index]);
        }

        [Test]
        public void EveryShape_ProducesTheSameUpdateOnBothPaths()
        {
            foreach (string line in Accepted.Concat(second: Declined))
                AssertSameOnBothPaths(lines: new[] { line }, what: line);
        }

        [Test]
        public void AStreamedTurn_ProducesTheSameUpdatesOnBothPaths()
        {
            string[] turn =
            {
                "data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"m\"," +
                "\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"\"},\"finish_reason\":null}]}",
                "data: {\"id\":\"chatcmpl-1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"plan\"}}]}",
                "data: {\"id\":\"chatcmpl-1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hel\"}}]}",
                "data: {\"id\":\"chatcmpl-1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"lo\"}}]}",
                "data: {\"id\":\"chatcmpl-1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0," +
                "\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"spawn\",\"arguments\":\"{}\"}}]}}]}",
                "data: {\"id\":\"chatcmpl-1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}",
                "data: {\"id\":\"chatcmpl-1\",\"model\":\"m\",\"choices\":[],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":4,\"total_tokens\":9}}",
                "data: [DONE]"
            };
            AssertSameOnBothPaths(lines: turn,
                what: "an OpenAI-shaped turn with reasoning, text, a tool call and usage");

            string[] idless =
            {
                "data: {\"choices\":[{\"delta\":{\"content\":\"one\"}}]}",
                "data: {\"choices\":[{\"delta\":{\"content\":\"two\"}}]}",
                "data: {\"id\":\"late-id\",\"choices\":[{\"delta\":{\"content\":\"three\"}}]}"
            };
            AssertSameOnBothPaths(lines: idless, what: "an id-less provider that names an id late");
        }

        /// <summary>Upper bound of what an accepted token may allocate: the update, its contents and the text.</summary>
        private const long ContentDeltaBudgetBytes = 512;

        [Test]
        public void ContentDelta_StaysWithinItsAllocationBudget()
        {
            if (!CounterWorks(reason: out string reason)) Assert.Ignore(message: reason);

            long perLine = MeasurePerLine(fastPath: true);
            TestContext.WriteLine(value: "content delta, fast path: " + perLine + " B per line");
            Assert.LessOrEqual(arg1: perLine, arg2: ContentDeltaBudgetBytes,
                message: "a streamed content token allocated " + perLine + " B against a budget of " +
                         ContentDeltaBudgetBytes +
                         " B");
        }

        [Test]
        public void ContentDelta_FullParseTwin_BreaksTheBudget()
        {
            if (!CounterWorks(reason: out string reason)) Assert.Ignore(message: reason);

            long perLine = MeasurePerLine(fastPath: false);
            TestContext.WriteLine(value: "content delta, full parse: " + perLine + " B per line");
            Assert.Greater(arg1: perLine, arg2: ContentDeltaBudgetBytes,
                message: "the full JObject parse of the same line must break the budget the fast path meets (measured "
                         + perLine + " B)");
        }

        private static long MeasurePerLine(bool fastPath)
        {
            const int lines = 2000;
            List<string> stream = new(capacity: lines);
            for (int index = 0; index < lines; index++) stream.Add(item: Content);

            MeaiOpenAiChatClient.ParseSseLinesForTests(lines: stream, contentFastPath: fastPath);
            MeaiOpenAiChatClient.ParseSseLinesForTests(lines: stream, contentFastPath: fastPath);
            long fixedBefore = GC.GetAllocatedBytesForCurrentThread();
            MeaiOpenAiChatClient.ParseSseLinesForTests(lines: new List<string>(), contentFastPath: fastPath);
            long fixedCost = GC.GetAllocatedBytesForCurrentThread() - fixedBefore;
            long before = GC.GetAllocatedBytesForCurrentThread();
            List<MEAI.ChatResponseUpdate> updates =
                MeaiOpenAiChatClient.ParseSseLinesForTests(lines: stream, contentFastPath: fastPath);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before - fixedCost;
            GC.KeepAlive(obj: updates);
            // WHY the result list is subtracted: it holds the updates for the test, the streaming loop yields
            // each update instead of keeping it.
            long listBytes = IntPtr.Size * (long)lines;
            return (allocated - listBytes) / lines;
        }

        private static bool CounterWorks(out string reason)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            object[] probe = new object[32];
            GC.KeepAlive(obj: probe);
            long seen = GC.GetAllocatedBytesForCurrentThread() - before;
            reason = seen >= 32 * IntPtr.Size
                ? null
                : "GC.GetAllocatedBytesForCurrentThread did not count a known allocation (Unity's Mono answers 0); " +
                  "the budget is enforced on the portable .NET leg";
            return reason == null;
        }

        private static void AssertSameOnBothPaths(IReadOnlyList<string> lines, string what)
        {
            List<MEAI.ChatResponseUpdate> fast = Run(lines: lines, fastPath: true, failure: out string fastFailure);
            List<MEAI.ChatResponseUpdate> full = Run(lines: lines, fastPath: false, failure: out string fullFailure);
            Assert.AreEqual(expected: fullFailure, actual: fastFailure,
                message: "both paths must fail the same way for " + what);
            if (fullFailure != null) return;

            string fastSynthetic = null;
            string fullSynthetic = null;
            Assert.AreEqual(expected: full.Count, actual: fast.Count, message: what);
            for (int index = 0; index < full.Count; index++)
            {
                string at = what + " (update " + index + ")";
                MEAI.ChatResponseUpdate expected = full[index: index];
                MEAI.ChatResponseUpdate actual = fast[index: index];
                if (expected == null || actual == null)
                {
                    Assert.AreEqual(expected: expected == null, actual: actual == null, message: at);
                    continue;
                }

                Assert.AreEqual(expected: expected.Role, actual: actual.Role, message: at);
                Assert.AreEqual(expected: expected.Text, actual: actual.Text, message: at);
                Assert.AreEqual(expected: expected.ModelId, actual: actual.ModelId, message: at);
                Assert.AreEqual(expected: expected.FinishReason, actual: actual.FinishReason, message: at);
                AssertSameId(lines: lines, expected: expected.ResponseId, actual: actual.ResponseId,
                    fullSynthetic: ref fullSynthetic, fastSynthetic: ref fastSynthetic,
                    at: "ResponseId, " + at);
                AssertSameId(lines: lines, expected: expected.MessageId, actual: actual.MessageId,
                    fullSynthetic: ref fullSynthetic, fastSynthetic: ref fastSynthetic,
                    at: "MessageId, " + at);
                Assert.AreEqual(expected: Describe(contents: expected.Contents),
                    actual: Describe(contents: actual.Contents), message: at);
                Assert.AreEqual(expected: Describe(properties: expected.AdditionalProperties),
                    actual: Describe(properties: actual.AdditionalProperties), message: at);
            }
        }

        /// <summary>
        /// A wire id (one that appears in the lines) must match exactly; a synthetic one is random per attempt,
        /// so each path must use one synthetic id consistently wherever the other path used its own.
        /// </summary>
        private static void AssertSameId(IReadOnlyList<string> lines, string expected, string actual,
            ref string fullSynthetic, ref string fastSynthetic, string at)
        {
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: actual), message: at);
            bool expectedIsWire = lines.Any(line => line.Contains(value: "\"" + expected + "\""));
            if (expectedIsWire)
            {
                Assert.AreEqual(expected: expected, actual: actual, message: at);
                return;
            }

            Assert.IsFalse(condition: lines.Any(line => line.Contains(value: "\"" + actual + "\"")),
                message: "the fast path used a wire id where the full parse synthesized one, " + at);
            fullSynthetic ??= expected;
            fastSynthetic ??= actual;
            Assert.AreEqual(expected: fullSynthetic, actual: expected,
                message: "one synthetic id per attempt (full parse), " + at);
            Assert.AreEqual(expected: fastSynthetic, actual: actual,
                message: "one synthetic id per attempt (fast path), " + at);
        }

        private static List<MEAI.ChatResponseUpdate> Run(IReadOnlyList<string> lines, bool fastPath, out string failure)
        {
            failure = null;
            try
            {
                return MeaiOpenAiChatClient.ParseSseLinesForTests(lines: lines, contentFastPath: fastPath);
            }
            catch (Exception exception)
            {
                failure = exception.GetType().FullName + ": " + exception.Message;
                return null;
            }
        }

        private static string Describe(IList<MEAI.AIContent> contents)
        {
            if (contents == null) return "<null>";

            List<string> parts = new();
            foreach (MEAI.AIContent content in contents)
                switch (content)
                {
                    case MEAI.TextContent text:
                        parts.Add(item: "text:" + text.Text);
                        break;
                    case MEAI.TextReasoningContent reasoning:
                        parts.Add(item: "reasoning:" + reasoning.Text);
                        break;
                    case MEAI.UsageContent usage:
                        parts.Add(item: "usage:" + usage.Details.InputTokenCount + "/" +
                                        usage.Details.OutputTokenCount + "/"
                                        + usage.Details.TotalTokenCount);
                        break;
                    case MEAI.FunctionCallContent call:
                        parts.Add(item: "call:" + call.CallId + ":" + call.Name + ":" + (call.Arguments == null
                            ? "<null>"
                            : string.Join(separator: ",",
                                values: call.Arguments.Select(pair => pair.Key + "=" + pair.Value))));
                        break;
                    default:
                        parts.Add(item: content.GetType().Name);
                        break;
                }

            return string.Join(separator: " | ", values: parts);
        }

        private static string Describe(MEAI.AdditionalPropertiesDictionary properties)
        {
            if (properties == null) return "<null>";

            return string.Join(separator: ",", values: properties
                .OrderBy(pair => pair.Key, comparer: StringComparer.Ordinal)
                .Select(pair =>
                    pair.Key + "=" + Convert.ToString(value: pair.Value, provider: CultureInfo.InvariantCulture)));
        }
    }
}
#endif
