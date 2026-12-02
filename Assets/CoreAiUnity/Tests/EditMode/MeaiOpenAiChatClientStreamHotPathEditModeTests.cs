#if COREAI_LLM
using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using MEAI = Microsoft.Extensions.AI;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Pins the per-line SSE hot path. Everything here runs once per streamed token on WebGL's single
    /// thread, so the guarantees are about work NOT done: the line is framed without copies, and the
    /// "are these tool arguments a complete JSON object?" question is answered from an incremental scan
    /// instead of re-materialising and re-parsing the whole buffer on every line.
    /// </summary>
    public sealed class MeaiOpenAiChatClientStreamHotPathEditModeTests
    {
        private const string TextDelta =
            "{\"id\":\"resp_1\",\"model\":\"m\",\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}";

        // ---- SSE line framing -------------------------------------------------------------------

        /// <summary>
        /// The allocation-free framing must extract exactly what
        /// <c>line.Trim().Substring(5).TrimStart()</c> extracted, including the shapes local servers
        /// produce (no space after the colon, stray indentation, upper-case prefix).
        /// </summary>
        [TestCase(arg1: "data: {\"a\":1}", arg2: "{\"a\":1}")]
        [TestCase(arg1: "data:{\"a\":1}", arg2: "{\"a\":1}")]
        [TestCase(arg1: "   data:   {\"a\":1}   ", arg2: "{\"a\":1}")]
        [TestCase(arg1: "DATA: [DONE]", arg2: "[DONE]")]
        [TestCase(arg1: "data:", arg2: "")]
        [TestCase(arg1: "data:    ", arg2: "")]
        [TestCase(arg1: "\tdata:\t{\"a\":1}\t", arg2: "{\"a\":1}")]
        public void SseDataPayload_MatchesTheTrimAndSubstringItReplaced(string line, string expected)
        {
            Assert.AreEqual(expected: expected, actual: MeaiOpenAiChatClient.SseDataPayloadForTests(line: line));
        }

        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        [TestCase(arg: ": keep-alive")]
        [TestCase(arg: "event: message")]
        [TestCase(arg: "dat: {\"a\":1}")]
        [TestCase(arg: "xdata: {\"a\":1}")]
        public void SseDataPayload_IsNullForEveryNonDataLine(string line)
        {
            Assert.IsNull(anObject: MeaiOpenAiChatClient.SseDataPayloadForTests(line: line));
        }

        [TestCase(arg1: "data: [DONE]", arg2: true)]
        [TestCase(arg1: "data:[DONE]", arg2: true)]
        [TestCase(arg1: "  DATA:  [DONE]  ", arg2: true)]
        [TestCase(arg1: "data: [done]", arg2: false)]
        [TestCase(arg1: "data: [DONE] extra", arg2: false)]
        [TestCase(arg1: "data: {\"a\":1}", arg2: false)]
        [TestCase(arg1: ": keep-alive", arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        public void IsSseDoneLine_KeepsItsOrdinalExactMatch(string line, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: MeaiOpenAiChatClient.IsSseDoneLineForTests(line: line));
        }

        /// <summary>
        /// The streaming loop now parses ONE line directly instead of building <c>line + "\n"</c> and
        /// splitting it. Both entry points must see the same delta.
        /// </summary>
        [TestCase(arg: "data: " + TextDelta)]
        [TestCase(arg: "data:" + TextDelta)]
        [TestCase(arg: "   data:   " + TextDelta + "   ")]
        public void ParseSseLine_AgreesWithTheMultiLineParser(string line)
        {
            MEAI.ChatResponseUpdate single = MeaiOpenAiChatClient.ParseSseLineForTests(line: line);
            List<MEAI.ChatResponseUpdate> multi =
                MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: line + "\n").ToList();

            Assert.IsNotNull(anObject: single);
            Assert.AreEqual(expected: 1, actual: multi.Count);
            Assert.AreEqual(expected: multi[index: 0].Text, actual: single.Text);
            Assert.AreEqual(expected: multi[index: 0].ModelId, actual: single.ModelId);
        }

        [TestCase(arg: "data: [DONE]")]
        [TestCase(arg: ": keep-alive")]
        [TestCase(arg: "")]
        [TestCase(arg: "data:")]
        public void ParseSseLine_ReturnsNullWhereTheLoopMustSkip(string line)
        {
            Assert.IsNull(anObject: MeaiOpenAiChatClient.ParseSseLineForTests(line: line));
        }

        [Test]
        public void ParseSseLine_MalformedPayload_RaisesTypedFailure()
        {
            LlmClientException failure = Assert.Throws<LlmClientException>(() =>
                MeaiOpenAiChatClient.ParseSseLineForTests(line: "data: not json"));
            Assert.AreEqual(expected: LlmErrorCode.ProviderError, actual: failure.ErrorCode);
        }

        // ---- Incremental tool-argument completeness ---------------------------------------------

        private static readonly string[] ArgumentPayloads =
        {
            "{}",
            "{\"a\":1}",
            "{\"a\":{\"b\":[1,2,3]},\"c\":\"}\"}",
            "{\"path\":\"C:\\\\tmp\\\\x.txt\"}",
            "{\"quote\":\"he said \\\"hi\\\"\"}",
            "{\"trailing\":1}   ",
            "{\"unclosed\":1",
            "{\"junk\":1} tail",
            "{}{}",
            "   {\"lead\":1}",
            "not json",
            "",
            "   "
        };

        /// <summary>
        /// The incremental verdict must equal the batch scan for EVERY payload and EVERY way the
        /// provider could split it across deltas — including a split inside a string and a split right
        /// after a backslash, where the scanner has to carry its state across the boundary.
        /// </summary>
        [Test]
        public void IncrementalCompleteness_EqualsBatchScan_ForEverySplitPoint()
        {
            foreach (string payload in ArgumentPayloads)
            {
                bool expected = MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: payload);

                Assert.AreEqual(expected: expected,
                    actual: MeaiOpenAiChatClient.IncrementalArgumentsCompleteForTests(
                        argumentFragments: new[] { payload }),
                    message: $"whole payload: {payload}");

                for (int split = 1; split < payload.Length; split++)
                {
                    string[] fragments =
                        { payload.Substring(startIndex: 0, length: split), payload.Substring(startIndex: split) };
                    Assert.AreEqual(expected: expected,
                        actual: MeaiOpenAiChatClient.IncrementalArgumentsCompleteForTests(argumentFragments: fragments),
                        message: $"payload '{payload}' split at {split}");
                }

                // Character by character: the worst fragmentation a provider can produce.
                string[] perChar = payload.Select(symbol => symbol.ToString()).ToArray();
                Assert.AreEqual(expected: expected,
                    actual: MeaiOpenAiChatClient.IncrementalArgumentsCompleteForTests(argumentFragments: perChar),
                    message: $"payload '{payload}' one char per delta");
            }
        }

        // ---- Cost of the drain loop -------------------------------------------------------------

        /// <summary>
        /// The measurable claim: a tool call whose arguments arrive in many deltas materialises its
        /// buffer ONCE (at the drain that emits it), not once per delta. Before the incremental scan
        /// every streamed line cost a full <c>StringBuilder.ToString()</c> plus a full re-parse of
        /// everything accumulated so far, which is quadratic in the argument length.
        /// </summary>
        [Test]
        public void LongToolCall_MaterialisesItsArgumentBufferOnce()
        {
            List<string> chunks = new()
            {
                ToolCallDelta(index: 0, id: "call_a", name: "build", argumentsFragment: "{\"items\":[")
            };
            for (int i = 0; i < 40; i++)
                chunks.Add(item: ToolCallDelta(index: 0, id: null, name: null, argumentsFragment: $"\"item-{i}\","));

            chunks.Add(item: ToolCallDelta(index: 0, id: null, name: null, argumentsFragment: "\"last\"]}"));

            Assert.AreEqual(expected: 1,
                actual: MeaiOpenAiChatClient.ArgumentMaterialisationsForTests(dataJsonChunks: chunks));
        }

        /// <summary>Two parallel calls: one materialisation each, still independent of line count.</summary>
        [Test]
        public void ParallelToolCalls_MaterialiseOncePerCall()
        {
            List<string> chunks = new()
            {
                ToolCallDelta(index: 0, id: "call_a", name: "first", argumentsFragment: "{\"x\":"),
                ToolCallDelta(index: 1, id: "call_b", name: "second", argumentsFragment: "{\"y\":"),
                ToolCallDelta(index: 0, id: null, name: null, argumentsFragment: "1}"),
                ToolCallDelta(index: 1, id: null, name: null, argumentsFragment: "2}")
            };

            Assert.AreEqual(expected: 2,
                actual: MeaiOpenAiChatClient.ArgumentMaterialisationsForTests(dataJsonChunks: chunks));
        }

        /// <summary>A pure-text turn never touches the argument machinery at all.</summary>
        [Test]
        public void TextOnlyStream_MaterialisesNothing()
        {
            List<string> chunks = Enumerable.Repeat(element: TextDelta, count: 50).ToList();
            Assert.AreEqual(expected: 0,
                actual: MeaiOpenAiChatClient.ArgumentMaterialisationsForTests(dataJsonChunks: chunks));
        }

        private static string ToolCallDelta(int index, string id, string name, string argumentsFragment)
        {
            string idField = id == null ? "" : $"\"id\":\"{id}\",";
            string nameField = name == null ? "" : $"\"name\":\"{name}\",";
            string escapedArguments = argumentsFragment
                .Replace(oldValue: "\\", newValue: "\\\\")
                .Replace(oldValue: "\"", newValue: "\\\"");
            return "{\"id\":\"resp_1\",\"model\":\"m\",\"choices\":[{\"delta\":{\"tool_calls\":[{" +
                   $"\"index\":{index},{idField}\"type\":\"function\",\"function\":{{{nameField}" +
                   $"\"arguments\":\"{escapedArguments}\"}}}}]}}}}]}}";
        }
    }
}
#endif
