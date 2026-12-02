using System.Text;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="ThinkBlockStreamFilter"/> streaming filtering:
    /// split tags, multiple blocks, flush/reset behavior, case-insensitivity, and edge cases.
    /// <para>
    /// Some of the tests are phrased from the point of view of a learner reading a Python teacher's answer in
    /// Russian: in such an answer <c>&lt;</c> is a comparison operator, not the start of a tag, and must not be lost.
    /// </para>
    /// </summary>
    [TestFixture]
    public sealed class ThinkBlockStreamFilterEditModeTests
    {
        private static string FeedChunks(ThinkBlockStreamFilter filter, params string[] chunks)
        {
            StringBuilder sb = new();
            foreach (string c in chunks) sb.Append(value: filter.ProcessChunk(chunk: c));

            sb.Append(value: filter.Flush());
            return sb.ToString();
        }

        // ===================== Basic pass-through =====================

        [Test]
        public void ProcessChunk_PlainText_ReturnsAsIs()
        {
            ThinkBlockStreamFilter filter = new(allowOrphanClose: false);
            Assert.AreEqual(expected: "Hello world", actual: filter.ProcessChunk(chunk: "Hello world"));
            Assert.AreEqual(expected: string.Empty, actual: filter.Flush());
        }

        [Test]
        public void ProcessChunk_NullOrEmpty_ReturnsEmptyString()
        {
            ThinkBlockStreamFilter filter = new();
            Assert.AreEqual(expected: string.Empty, actual: filter.ProcessChunk(chunk: null));
            Assert.AreEqual(expected: string.Empty, actual: filter.ProcessChunk(chunk: ""));
            Assert.AreEqual(expected: string.Empty, actual: filter.Flush());
        }

        [Test]
        public void ProcessChunk_MultipleChunks_ConcatenatedCorrectly()
        {
            ThinkBlockStreamFilter filter = new();
            string result = FeedChunks(filter: filter, "Hel", "lo ", "world");
            Assert.AreEqual(expected: "Hello world", actual: result);
        }

        // ===================== Whole think block in one chunk =====================

        [Test]
        public void ProcessChunk_ThinkBlockInSingleChunk_Stripped()
        {
            ThinkBlockStreamFilter filter = new();
            string result = filter.ProcessChunk(chunk: "<think>secret</think>Answer: 42");
            Assert.AreEqual(expected: "Answer: 42", actual: result);
        }

        [Test]
        public void ProcessChunk_ThinkBlockInMiddle_TextAroundPreserved()
        {
            ThinkBlockStreamFilter filter = new();
            string result = filter.ProcessChunk(chunk: "Hi <think>planning</think>there!");
            Assert.AreEqual(expected: "Hi there!", actual: result);
        }

        [Test]
        public void ProcessChunk_MultipleThinkBlocksInOneChunk_AllStripped()
        {
            ThinkBlockStreamFilter filter = new();
            string result = filter.ProcessChunk(chunk: "<think>a</think>Hello <think>b</think>World");
            Assert.AreEqual(expected: "Hello World", actual: result);
        }

        [Test]
        public void ProcessChunk_ThinkBlockInEachChunk_EachStripped()
        {
            // A block in every chunk: the "inside a block" state must close correctly between calls.
            ThinkBlockStreamFilter filter = new();
            string r1 = filter.ProcessChunk(chunk: "<think>a</think>Hello ");
            string r2 = filter.ProcessChunk(chunk: "<think>b</think>World");

            Assert.AreEqual(expected: "Hello ", actual: r1);
            Assert.AreEqual(expected: "World", actual: r2);
        }

        // ===================== Split tags across chunks =====================

        [Test]
        public void ProcessChunk_OpenTagSplitAcrossChunks_BufferedAndStripped()
        {
            ThinkBlockStreamFilter filter = new();
            string result = FeedChunks(filter: filter,
                "Prefix <th",
                "ink>hidden</think>",
                "Suffix");
            Assert.AreEqual(expected: "Prefix Suffix", actual: result);
        }

        /// <summary>
        /// Not only the final result, but every individual return value: neither a piece of a tag nor the reasoning
        /// may flash on screen, not even for a single chunk.
        /// </summary>
        [Test]
        public void ProcessChunk_SplitOpenTag_NothingLeaksOnAnySingleChunk()
        {
            ThinkBlockStreamFilter filter = new();

            string r1 = filter.ProcessChunk(chunk: "<thi");
            string r2 = filter.ProcessChunk(chunk: "nk>I am thinking about this");
            string r3 = filter.ProcessChunk(chunk: "</think>");
            string r4 = filter.ProcessChunk(chunk: "The answer is 42.");

            Assert.AreEqual(expected: "", actual: r1, message: "Partial tag buffered");
            Assert.AreEqual(expected: "", actual: r2, message: "Inside think block");
            Assert.AreEqual(expected: "", actual: r3, message: "Closing tag consumed");
            Assert.AreEqual(expected: "The answer is 42.", actual: r4, message: "After think block");
        }

        [Test]
        public void ProcessChunk_CloseTagSplitAcrossChunks_Handled()
        {
            ThinkBlockStreamFilter filter = new();
            string result = FeedChunks(filter: filter,
                "<think>reasoning</th",
                "ink>Answer");
            Assert.AreEqual(expected: "Answer", actual: result);
        }

        [Test]
        public void ProcessChunk_OrphanCloseTag_DropsBufferedReasoningPrefix()
        {
            ThinkBlockStreamFilter filter = new();
            string result = filter.ProcessChunk(chunk: "reasoning text</think>Answer");

            Assert.AreEqual(expected: "Answer", actual: result);
        }

        [Test]
        public void OrphanClose_IsIndependentOfChunkBoundaries()
        {
            const string text = "private analysis</think>Answer";
            for (int split = 0; split <= text.Length; split++)
            {
                ThinkBlockStreamFilter filter = new();
                StringBuilder reasoning = new();
                filter.ReasoningSink = part => reasoning.Append(value: part);
                string answer = FeedChunks(filter: filter, text.Substring(startIndex: 0, length: split),
                    text.Substring(startIndex: split));

                Assert.AreEqual(expected: "Answer", actual: answer, message: $"Split at {split}");
                Assert.AreEqual(expected: "private analysis", actual: reasoning.ToString());
            }
        }

        [Test]
        public void ProcessChunk_OrphanCloseTagSplitAcrossChunks_DropsBufferedReasoningPrefix()
        {
            ThinkBlockStreamFilter filter = new();
            string result = FeedChunks(filter: filter,
                "reasoning text</th",
                "ink>Answer");

            Assert.AreEqual(expected: "Answer", actual: result);
        }

        /// <summary>
        /// The learner is already reading the answer when the model drops a lone <c>&lt;/think&gt;</c>. There is nothing
        /// before it to hide (the text is on screen), yet the held remainder of the chunk (" Ещё ") was lost: the
        /// learner read "Ответ: да. хвост" instead of "Ответ: да. Ещё  хвост". A lone tag after visible text is
        /// litter that is removed on its own, without the text around it.
        /// </summary>
        [Test]
        public void ProcessChunk_OrphanCloseTagAfterVisibleText_StripsOnlyTheTag()
        {
            ThinkBlockStreamFilter filter = new(allowOrphanClose: false);
            StringBuilder reasoning = new();
            filter.ReasoningSink = s => reasoning.Append(value: s);

            string result = FeedChunks(filter: filter, "Ответ: да.", " Ещё <", "/think> хвост");

            Assert.AreEqual(expected: "Ответ: да. Ещё  хвост", actual: result);
            Assert.AreEqual(expected: string.Empty, actual: reasoning.ToString(),
                message: "After visible text there is nothing to hide: nothing may go into the reasoning sink.");
        }

        /// <summary>
        /// Visible text, then a lone <c>&lt;</c> on a chunk boundary, then <c>/think&gt;</c>: what the learner has
        /// already read cannot disappear.
        /// </summary>
        [Test]
        public void ProcessChunk_VisibleTextThenLoneLessThanThenOrphanClose_KeepsVisibleText()
        {
            ThinkBlockStreamFilter filter = new(allowOrphanClose: false);
            string result = FeedChunks(filter: filter, "Сравни числа", "<", "/think>");

            Assert.AreEqual(expected: "Сравни числа", actual: result);
        }

        [Test]
        public void ProcessChunk_BothTagsHeavilySplit_Handled()
        {
            ThinkBlockStreamFilter filter = new();
            string result = FeedChunks(filter: filter,
                "hello ", "<", "th", "in", "k", ">", "deep ", "thoughts", "<", "/th", "ink", ">", " world");
            Assert.AreEqual(expected: "hello  world", actual: result);
        }

        [Test]
        public void ProcessChunk_OneCharAtATime_CorrectlyStripsBlock()
        {
            ThinkBlockStreamFilter filter = new();
            const string input = "A<think>X</think>B";
            StringBuilder sb = new();
            foreach (char ch in input) sb.Append(value: filter.ProcessChunk(chunk: ch.ToString()));

            sb.Append(value: filter.Flush());

            Assert.AreEqual(expected: "AB", actual: sb.ToString());
        }

        // ===================== Case insensitivity =====================

        [Test]
        public void ProcessChunk_UpperCaseTags_Stripped()
        {
            ThinkBlockStreamFilter filter = new();
            string result = filter.ProcessChunk(chunk: "<THINK>hidden</THINK>Visible");
            Assert.AreEqual(expected: "Visible", actual: result);
        }

        [Test]
        public void ProcessChunk_MixedCaseTags_Stripped()
        {
            ThinkBlockStreamFilter filter = new();
            string result = filter.ProcessChunk(chunk: "<ThInK>x</tHiNk>OK");
            Assert.AreEqual(expected: "OK", actual: result);
        }

        // ===================== Cyrillic =====================

        [Test]
        public void ProcessChunk_CyrillicAroundTags_HiddenSpanStrippedTextPreserved()
        {
            ThinkBlockStreamFilter filter = new();
            StringBuilder reasoning = new();
            filter.ReasoningSink = s => reasoning.Append(value: s);

            string whole = filter.ProcessChunk(chunk: "Привет!<think>думаю по-русски</think>Ответ: да");

            Assert.AreEqual(expected: "Привет!Ответ: да", actual: whole);
            Assert.AreEqual(expected: "думаю по-русски", actual: reasoning.ToString());
        }

        [Test]
        public void ProcessChunk_CyrillicAroundSplitTags_SameAsUnsplit()
        {
            ThinkBlockStreamFilter filter = new();
            StringBuilder reasoning = new();
            filter.ReasoningSink = s => reasoning.Append(value: s);

            string result = FeedChunks(filter: filter, "Прив", "ет!<th", "ink>ду", "маю</th", "ink>От", "вет: да");

            Assert.AreEqual(expected: "Привет!Ответ: да", actual: result);
            Assert.AreEqual(expected: "думаю", actual: reasoning.ToString());
        }

        // ===================== Unclosed think block =====================

        [Test]
        public void ProcessChunk_OpenedButNeverClosed_NoVisibleOutput()
        {
            ThinkBlockStreamFilter filter = new();
            string r1 = filter.ProcessChunk(chunk: "<think>still thinking...");
            string tail = filter.Flush();

            Assert.AreEqual(expected: string.Empty, actual: r1, message: "Nothing should leak while inside think");
            Assert.AreEqual(expected: string.Empty, actual: tail,
                message: "Flush inside unclosed think returns nothing");
        }

        // ===================== Flush: a tail that never became a tag =====================

        /// <summary>
        /// The teacher's answer ends with <c>&lt;</c> ("comparison operator: &lt;"). The filter holds the character
        /// back in case it starts a <c>&lt;think&gt;</c>, but the stream ended and no tag is coming.
        /// Flush used to throw such a tail away, and the learner read the answer without its last character.
        /// </summary>
        [Test]
        public void Flush_AnswerEndsWithLessThan_KeepsIt()
        {
            ThinkBlockStreamFilter separateChunk = new();
            Assert.AreEqual(expected: "Оператор сравнения: <",
                actual: FeedChunks(filter: separateChunk, "Оператор сравнения: ", "<"));

            ThinkBlockStreamFilter sameChunk = new();
            Assert.AreEqual(expected: "Оператор сравнения: <",
                actual: FeedChunks(filter: sameChunk, "Оператор сравнения: <"));
        }

        [TestCase(arg: "<")]
        [TestCase(arg: "<t")]
        [TestCase(arg: "<thin")]
        [TestCase(arg: "</")]
        [TestCase(arg: "</thin")]
        public void Flush_PartialTagAtEndOfStream_IsVisibleText(string tail)
        {
            ThinkBlockStreamFilter filter = new();
            Assert.AreEqual(expected: "Хвост " + tail, actual: FeedChunks(filter: filter, "Хвост ", tail),
                message: "The tail was held back only in case of a tag; the stream ended, so it is text.");
        }

        [Test]
        public void Flush_PartialOpenTagAlone_IsReturnedNotDropped()
        {
            // The test used to pin the opposite ("a tag cut in half means: drop the buffer"). That is wrong:
            // "<thi" without "nk>" is no different from any other text containing "<", and dropping the
            // tail is exactly what lost the "<" at the end of an answer.
            ThinkBlockStreamFilter filter = new();
            Assert.AreEqual(expected: string.Empty, actual: filter.ProcessChunk(chunk: "<thi"));
            Assert.AreEqual(expected: "<thi", actual: filter.Flush());
        }

        [Test]
        public void Flush_AfterNormalText_ReturnsEmpty()
        {
            ThinkBlockStreamFilter filter = new(allowOrphanClose: false);
            filter.ProcessChunk(chunk: "Text without any tags");
            Assert.AreEqual(expected: string.Empty, actual: filter.Flush(),
                message: "With no partial tag the buffer is already empty, so Flush returns an empty string");
        }

        [Test]
        public void ProcessChunk_LessThanNotThinkPrefix_PassedThrough()
        {
            ThinkBlockStreamFilter filter = new(allowOrphanClose: false);
            // "<y" is not a prefix of "<think>", so the filter hands everything back immediately.
            string visible = filter.ProcessChunk(chunk: "x <y");
            Assert.AreEqual(expected: "x <y", actual: visible);
            Assert.AreEqual(expected: string.Empty, actual: filter.Flush());
        }

        // ===================== Reset =====================

        [Test]
        public void Reset_AfterPartialBlock_RestoresCleanState()
        {
            ThinkBlockStreamFilter filter = new(allowOrphanClose: false);
            filter.ProcessChunk(chunk: "<think>half");
            filter.Reset();

            string result = filter.ProcessChunk(chunk: "Pure text");
            Assert.AreEqual(expected: "Pure text", actual: result);
            Assert.AreEqual(expected: string.Empty, actual: filter.Flush());
        }

        [Test]
        public void Reset_CanBeReused_ForMultipleStreams()
        {
            ThinkBlockStreamFilter filter = new();

            string first = FeedChunks(filter: filter, "<think>a</think>one");
            filter.Reset();
            string second = FeedChunks(filter: filter, "<think>b</think>two");

            Assert.AreEqual(expected: "one", actual: first);
            Assert.AreEqual(expected: "two", actual: second);
        }

        /// <summary>
        /// Reset must also forget that the previous stream already had visible text: otherwise a lone
        /// <c>&lt;/think&gt;</c> at the start of the next answer would stop hiding the reasoning.
        /// </summary>
        [Test]
        public void Reset_ForgetsThatVisibleTextWasShown()
        {
            ThinkBlockStreamFilter filter = new();
            Assert.AreEqual(expected: "first", actual: FeedChunks(filter: filter, "first"));
            filter.Reset();

            Assert.AreEqual(expected: "Answer", actual: FeedChunks(filter: filter, "reasoning</think>Answer"));
        }

        // ===================== Edge cases =====================

        [Test]
        public void ProcessChunk_LessThanNotThinkTag_PassedThrough()
        {
            ThinkBlockStreamFilter filter = new();
            string result = FeedChunks(filter: filter, "2 < 3 and 5 > 4");
            Assert.AreEqual(expected: "2 < 3 and 5 > 4", actual: result);
        }

        /// <summary>
        /// The provider cuts the stream right after <c>&lt;</c>: "2 &lt;" + " 3". The comparison must arrive whole:
        /// the character is merely delayed until the next chunk, not dropped.
        /// </summary>
        [Test]
        public void ProcessChunk_ComparisonSplitRightAfterLessThan_PassedThrough()
        {
            ThinkBlockStreamFilter filter = new();
            string result = FeedChunks(filter: filter, "2 <", " 3 and 5 > 4");
            Assert.AreEqual(expected: "2 < 3 and 5 > 4", actual: result);
        }

        [Test]
        public void ProcessChunk_UnrelatedTag_PassedThrough()
        {
            ThinkBlockStreamFilter filter = new();
            string result = FeedChunks(filter: filter, "<b>bold</b> text");
            Assert.AreEqual(expected: "<b>bold</b> text", actual: result);
        }

        [Test]
        public void ProcessChunk_EmptyThinkBlock_Removed()
        {
            ThinkBlockStreamFilter filter = new();
            string result = filter.ProcessChunk(chunk: "<think></think>Hello");
            Assert.AreEqual(expected: "Hello", actual: result);
        }

        [Test]
        public void ProcessChunk_LongThinkBlockAcrossManyChunks_Stripped()
        {
            ThinkBlockStreamFilter filter = new();
            StringBuilder sb = new();

            sb.Append(value: filter.ProcessChunk(chunk: "<think>"));
            for (int i = 0; i < 50; i++) sb.Append(value: filter.ProcessChunk(chunk: $"chunk {i} of reasoning... "));

            sb.Append(value: filter.ProcessChunk(chunk: "</think>"));
            sb.Append(value: filter.ProcessChunk(chunk: "FINAL"));
            sb.Append(value: filter.Flush());

            Assert.AreEqual(expected: "FINAL", actual: sb.ToString());
        }

        // ===================== Reasoning sink =====================

        [Test]
        public void ReasoningSink_SplitTagStreaming_EmitsHiddenSpan()
        {
            // The hidden span must surface through the sink even when both tags are split across
            // chunk boundaries, while the visible output stays clean.
            ThinkBlockStreamFilter filter = new();
            StringBuilder reasoning = new();
            filter.ReasoningSink = s => reasoning.Append(value: s);

            string visible = FeedChunks(filter: filter, "A<th", "ink>hid", "den</th", "ink>B");

            Assert.AreEqual(expected: "AB", actual: visible);
            Assert.AreEqual(expected: "hidden", actual: reasoning.ToString());
        }

        [Test]
        public void ReasoningSink_UnclosedThinkAtFlush_EmitsBufferedReasoning()
        {
            ThinkBlockStreamFilter filter = new();
            StringBuilder reasoning = new();
            filter.ReasoningSink = s => reasoning.Append(value: s);

            string visible = FeedChunks(filter: filter, "<think>never closed");

            Assert.AreEqual(expected: string.Empty, actual: visible);
            Assert.AreEqual(expected: "never closed", actual: reasoning.ToString());
        }

        [Test]
        public void ReasoningSink_OrphanCloseTag_EmitsHiddenPrefix()
        {
            ThinkBlockStreamFilter filter = new();
            StringBuilder reasoning = new();
            filter.ReasoningSink = s => reasoning.Append(value: s);

            string visible = filter.ProcessChunk(chunk: "reasoning text</think>Answer");

            Assert.AreEqual(expected: "Answer", actual: visible);
            Assert.AreEqual(expected: "reasoning text", actual: reasoning.ToString());
        }

        [Test]
        public void ReasoningSink_NotSet_SuppressOnlyBehaviorUnchanged()
        {
            ThinkBlockStreamFilter filter = new();
            string visible = FeedChunks(filter: filter, "A<think>hidden</think>B");
            Assert.AreEqual(expected: "AB", actual: visible);
        }

        [Test]
        public void ProcessChunk_ThinkInsideThink_NotNested_TreatedAsText()
        {
            // <think> up to </think>: the first </think> encountered closes the block.
            // Nested "<think>" inside it counts as text and is discarded together with the block.
            ThinkBlockStreamFilter filter = new();
            string result = filter.ProcessChunk(chunk: "<think>outer <think>inner</think>tail");
            Assert.AreEqual(expected: "tail", actual: result);
        }
    }
}
