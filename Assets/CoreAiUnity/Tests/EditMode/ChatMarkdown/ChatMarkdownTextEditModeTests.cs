using System.Collections.Generic;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatMarkdown
{
    /// <summary>
    /// The engine-free Markdown rules of chat answers: plain text for the overlay feed, render-safe Markdown for the
    /// optional renderer (finished and mid-stream), the stable prefix a streaming answer is rendered in, and pipe
    /// tables. Engine-free, so it also runs in the portable suite.
    /// </summary>
    [TestFixture]
    public sealed class ChatMarkdownTextEditModeTests
    {
        private const string Zw = "​";

        [Test]
        public void ToPlainText_TextWithoutMarkdown_IsReturnedUnchanged()
        {
            const string text = "Placing the block. Done, it is in front of you.";
            Assert.AreSame(expected: text, actual: ChatMarkdownText.ToPlainText(markdown: text));
            Assert.AreEqual(expected: "Hello ", actual: ChatMarkdownText.ToPlainText(markdown: "Hello "));
            Assert.AreEqual(expected: "", actual: ChatMarkdownText.ToPlainText(markdown: null));
        }

        [Test]
        public void ToPlainText_RemovesInlineMarkers()
        {
            Assert.AreEqual(expected: "Use bold, italic and code here.",
                actual: ChatMarkdownText.ToPlainText(markdown: "Use **bold**, *italic* and `code` here."));
            Assert.AreEqual(expected: "See the docs and the logo.",
                actual: ChatMarkdownText.ToPlainText(
                    markdown: "See [the docs](https://example.com) and ![the logo](logo.png)."));
            Assert.AreEqual(expected: "gone", actual: ChatMarkdownText.ToPlainText(markdown: "~~gone~~"));
            Assert.AreEqual(expected: "https://example.com",
                actual: ChatMarkdownText.ToPlainText(markdown: "<https://example.com>"));
            Assert.AreEqual(expected: "a*b", actual: ChatMarkdownText.ToPlainText(markdown: "a\\*b"));
        }

        [Test]
        public void ToPlainText_KeepsWhatIsNotAMarker()
        {
            Assert.AreEqual(expected: "call spawn_enemy_wave now",
                actual: ChatMarkdownText.ToPlainText(markdown: "call spawn_enemy_wave now"));
            Assert.AreEqual(expected: "5 * 3 = 15", actual: ChatMarkdownText.ToPlainText(markdown: "5 * 3 = 15"));
            Assert.AreEqual(expected: "C# and C++", actual: ChatMarkdownText.ToPlainText(markdown: "C# and C++"));
            Assert.AreEqual(expected: "well-known -- really",
                actual: ChatMarkdownText.ToPlainText(markdown: "well-known -- really"));
        }

        [Test]
        public void ToPlainText_RemovesBlockPrefixes_AndKeepsTheWords()
        {
            string plain =
                ChatMarkdownText.ToPlainText(markdown: "## Plan\n\n> quoted\n- first\n* second\n1. third\n---\nend");
            Assert.AreEqual(expected: "Plan\n\nquoted\n• first\n• second\n1. third\nend", actual: plain);
        }

        [Test]
        public void ToPlainText_FencedCode_KeepsTheCodeAndDropsTheFences()
        {
            string plain = ChatMarkdownText.ToPlainText(markdown: "Run:\n```lua\nprint(\"**hi**\")\n```\nok");
            Assert.AreEqual(expected: "Run:\nprint(\"**hi**\")\nok", actual: plain);
        }

        [Test]
        public void ToPlainText_UnterminatedFence_KeepsTheCodeVerbatim()
        {
            Assert.AreEqual(expected: "Code:\nlocal x = 1 -- *not italic*",
                actual: ChatMarkdownText.ToPlainText(markdown: "Code:\n```lua\nlocal x = 1 -- *not italic*"));
        }

        [Test]
        public void ToPlainText_MidStream_DropsMarkersThatAreStillOpen()
        {
            Assert.AreEqual(expected: "This is bol", actual: ChatMarkdownText.ToPlainText(markdown: "This is **bol"));
            Assert.AreEqual(expected: "use foo", actual: ChatMarkdownText.ToPlainText(markdown: "use `foo"));
            Assert.AreEqual(expected: "see the docs",
                actual: ChatMarkdownText.ToPlainText(markdown: "see [the docs](https://exa"));
        }

        [Test]
        public void ToPlainText_Table_KeepsCellsAndDropsTheDelimiterRow()
        {
            Assert.AreEqual(expected: "Name | Score\nAda | 3",
                actual: ChatMarkdownText.ToPlainText(markdown: "| Name | Score |\n|---|--:|\n| **Ada** | 3 |"));
        }

        [Test]
        public void PrepareForRender_UnterminatedFence_IsClosed()
        {
            Assert.AreEqual(expected: "```python\nprint(1)\n```",
                actual: ChatMarkdownText.PrepareForRender(markdown: "```python\nprint(1)", streaming: false));
            Assert.AreEqual(expected: "```python\nprint(1)\n```",
                actual: ChatMarkdownText.PrepareForRender(markdown: "```python\nprint(1)", streaming: true));
            Assert.AreEqual(expected: "~~~~\nx\n~~~~",
                actual: ChatMarkdownText.PrepareForRender(markdown: "~~~~\nx", streaming: true));
        }

        [Test]
        public void PrepareForRender_ClosedFence_IsLeftAlone()
        {
            const string markdown = "Text\n\n```cs\nvar a = \"<b>\";\n```\n\nMore";
            Assert.AreEqual(expected: markdown,
                actual: ChatMarkdownText.PrepareForRender(markdown: markdown, streaming: false));
        }

        [Test]
        public void PrepareForRender_Streaming_PartialClosingFenceWaits_ButTheOpenerStays()
        {
            Assert.AreEqual(expected: "```\ncode\n\n```",
                actual: ChatMarkdownText.PrepareForRender(markdown: "```\ncode\n``", streaming: true));
            Assert.AreEqual(expected: "```\n```",
                actual: ChatMarkdownText.PrepareForRender(markdown: "```", streaming: true));
            Assert.AreEqual(expected: "```\ncode\n```",
                actual: ChatMarkdownText.PrepareForRender(markdown: "```\ncode\n```", streaming: true),
                message: "A closing fence that just arrived is not a dangling backtick run.");
        }

        [Test]
        public void PrepareForRender_Images_BecomeLinks_UnlessMediaIsAllowed()
        {
            Assert.AreEqual(expected: "Look [cat](https://example.com/cat.png)",
                actual: ChatMarkdownText.PrepareForRender(markdown: "Look ![cat](https://example.com/cat.png)",
                    streaming: false));
            Assert.AreEqual(expected: "Look ![cat](cat.png)",
                actual: ChatMarkdownText.PrepareForRender(markdown: "Look ![cat](cat.png)", streaming: false,
                    allowMedia: true));
            Assert.AreEqual(expected: "`![cat](cat.png)`",
                actual: ChatMarkdownText.PrepareForRender(markdown: "`![cat](cat.png)`", streaming: false));
        }

        [Test]
        public void PrepareForRender_TagsCannotRestyleTheUiOrHideText()
        {
            Assert.AreEqual(expected: "big <" + Zw + "size=500>x",
                actual: ChatMarkdownText.PrepareForRender(markdown: "big <size=500>x", streaming: false));
            Assert.AreEqual(expected: "<" + Zw + "#ff0000>red",
                actual: ChatMarkdownText.PrepareForRender(markdown: "<#ff0000>red", streaming: false));
            Assert.AreEqual(expected: "List<" + Zw + "int> works",
                actual: ChatMarkdownText.PrepareForRender(markdown: "List<int> works", streaming: false));
            Assert.AreEqual(expected: "<" + Zw + "div>block",
                actual: ChatMarkdownText.PrepareForRender(markdown: "<div>block", streaming: false));
            Assert.AreEqual(expected: "a b",
                actual: ChatMarkdownText.PrepareForRender(markdown: "a<br/>b", streaming: false));
            Assert.AreEqual(expected: "`<size=9>`",
                actual: ChatMarkdownText.PrepareForRender(markdown: "`<size=9>`", streaming: false));
            Assert.AreEqual(expected: "a < b",
                actual: ChatMarkdownText.PrepareForRender(markdown: "a < b", streaming: false));
        }

        [Test]
        public void PrepareForRender_AutolinksAndEntities_BecomeWhatTheRendererCanShow()
        {
            Assert.AreEqual(expected: "go [https://a.io/x\\_y](<https://a.io/x_y>)",
                actual: ChatMarkdownText.PrepareForRender(markdown: "go <https://a.io/x_y>", streaming: false));
            Assert.AreEqual(expected: "Tom \\& Jerry \\> <" + Zw + "3",
                actual: ChatMarkdownText.PrepareForRender(markdown: "Tom &amp; Jerry &gt; &lt;3", streaming: false));
        }

        [Test]
        public void PrepareForRender_FrontMatterFence_IsDefused()
        {
            Assert.AreEqual(expected: "\n---\nuss: Assets/x.uss\n---",
                actual: ChatMarkdownText.PrepareForRender(markdown: "---\nuss: Assets/x.uss\n---", streaming: false));
        }

        [Test]
        public void PrepareForRender_FenceInsideListItem_IsLiftedToTheTopLevel()
        {
            string prepared =
                ChatMarkdownText.PrepareForRender(markdown: "1. Install:\n   ```bash\n   npm i\n   ```\n2. Run",
                    streaming: false);
            Assert.AreEqual(expected: "1. Install:\n\n```bash\nnpm i\n```\n\n2. Run", actual: prepared);
        }

        [Test]
        public void PrepareForRender_Streaming_HidesMarkersStillBeingTyped()
        {
            Assert.AreEqual(expected: "This is bol",
                actual: ChatMarkdownText.PrepareForRender(markdown: "This is **bol", streaming: true));
            Assert.AreEqual(expected: "Hello ",
                actual: ChatMarkdownText.PrepareForRender(markdown: "Hello **", streaming: true));
            Assert.AreEqual(expected: "use foo",
                actual: ChatMarkdownText.PrepareForRender(markdown: "use `foo", streaming: true));
            Assert.AreEqual(expected: "see docs",
                actual: ChatMarkdownText.PrepareForRender(markdown: "see [docs](https://exa", streaming: true));
            Assert.AreEqual(expected: "**done** and more",
                actual: ChatMarkdownText.PrepareForRender(markdown: "**done** and more", streaming: true));
            Assert.AreEqual(expected: "- item one\n- it",
                actual: ChatMarkdownText.PrepareForRender(markdown: "- item one\n- *it", streaming: true));
        }

        [Test]
        public void PrepareForRender_Streaming_LoneBlockMarkerWaitsForTheNextChunk()
        {
            Assert.AreEqual(expected: "Title\n",
                actual: ChatMarkdownText.PrepareForRender(markdown: "Title\n---", streaming: true));
            Assert.AreEqual(expected: "Intro\n",
                actual: ChatMarkdownText.PrepareForRender(markdown: "Intro\n##", streaming: true));
            Assert.AreEqual(expected: "Steps\n",
                actual: ChatMarkdownText.PrepareForRender(markdown: "Steps\n1.", streaming: true));
        }

        [Test]
        public void PrepareForRender_Finished_KeepsAnUnmatchedMarkerAsText()
        {
            Assert.AreEqual(expected: "use *args here",
                actual: ChatMarkdownText.PrepareForRender(markdown: "use *args here", streaming: false));
            Assert.AreEqual(expected: "Title\n---",
                actual: ChatMarkdownText.PrepareForRender(markdown: "Title\n---", streaming: false));
        }

        [Test]
        public void FindStablePrefixLength_SingleOpenBlock_IsZero()
        {
            Assert.AreEqual(expected: 0,
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: "Only one paragraph so far"));
            Assert.AreEqual(expected: 0, actual: ChatMarkdownText.FindStablePrefixLength(markdown: "Para one.\n\n"));
            Assert.AreEqual(expected: 0, actual: ChatMarkdownText.FindStablePrefixLength(markdown: null));
        }

        [Test]
        public void FindStablePrefixLength_EndsWhereTheLastBlockAfterABlankLineStarts()
        {
            const string text = "Para one.\n\nPara two.\n\nPara thr";
            Assert.AreEqual(expected: text.IndexOf(value: "Para two.", comparisonType: System.StringComparison.Ordinal),
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: text),
                message: "The line still being typed cannot start a stable block yet.");
            Assert.AreEqual(expected: text.IndexOf(value: "Para thr", comparisonType: System.StringComparison.Ordinal),
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: text + "ee.\n"));
        }

        [Test]
        public void FindStablePrefixLength_NeverInsideAnOpenFence()
        {
            const string text = "Intro\n\n```lua\nlocal a = 1\n\nlocal b = 2\n";
            Assert.AreEqual(expected: text.IndexOf(value: "```", comparisonType: System.StringComparison.Ordinal),
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: text));
        }

        [Test]
        public void FindStablePrefixLength_AfterAClosedFence_MovesPastIt()
        {
            const string text = "```lua\nlocal a = 1\n\nlocal b = 2\n```\n\nNext\n";
            Assert.AreEqual(expected: text.IndexOf(value: "Next", comparisonType: System.StringComparison.Ordinal),
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: text));
        }

        [Test]
        public void FindStablePrefixLength_NeverSplitsAListOrAnIndentedContinuation()
        {
            Assert.AreEqual(expected: 0,
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: "1. one\n\n2. two\n\n   more of two"));
            Assert.AreEqual(expected: 0,
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: "Intro\n\n- a\n\n- b"),
                message: "A list item never starts a stable block: the renderer numbers a list on its own.");
            const string afterList = "- a\n- b\n\nAfter the list\n";
            Assert.AreEqual(
                expected: afterList.IndexOf(value: "After", comparisonType: System.StringComparison.Ordinal),
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: afterList));
        }

        [Test]
        public void EveryPrefixOfAStreamedAnswer_KeepsFencesClosed_AndTheStablePrefixOnlyGrows()
        {
            const string answer = "## Build plan\n\n1. Spawn a **red** block.\n2. Attach the `Spinner` script:\n\n" +
                                  "```lua\nlocal part = script.Parent\n\nprint(\"hit\")\n```\n\n" +
                                  "| Step | Status |\n|---|:-:|\n| Block | done |\n\n> Tip: use `/undo` and [docs](https://example.com).\n";
            int previousStable = 0;
            for (int length = 1; length <= answer.Length; length++)
            {
                string prefix = answer.Substring(startIndex: 0, length: length);
                int stable = ChatMarkdownText.FindStablePrefixLength(markdown: prefix);
                Assert.GreaterOrEqual(arg1: stable, arg2: previousStable,
                    message: "The stable prefix shrank at length " + length);
                Assert.IsTrue(
                    condition: stable == 0 || prefix.Substring(startIndex: 0, length: stable)
                        .EndsWith(value: "\n\n", comparisonType: System.StringComparison.Ordinal),
                    message: "A stable prefix ends after a blank line (length " + length + ")");
                previousStable = stable;

                string tail =
                    ChatMarkdownText.PrepareForRender(markdown: prefix.Substring(startIndex: stable), streaming: true);
                Assert.AreEqual(expected: 0, actual: CountFenceLines(markdown: tail) % 2,
                    message: "An open fence reached the renderer at length " + length);
                Assert.IsFalse(
                    condition: tail.TrimEnd().EndsWith(value: "**", comparisonType: System.StringComparison.Ordinal) &&
                               !prefix.TrimEnd().EndsWith(value: "**red**",
                                   comparisonType: System.StringComparison.Ordinal),
                    message: "A bare emphasis marker reached the renderer at length " + length);
            }

            Assert.AreEqual(expected: answer.IndexOf(value: "> Tip", comparisonType: System.StringComparison.Ordinal),
                actual: ChatMarkdownText.FindStablePrefixLength(markdown: answer));
        }

        private static int CountFenceLines(string markdown)
        {
            int count = 0;
            foreach (string line in markdown.Split(separator: '\n'))
                if (line.TrimStart().StartsWith(value: "```", comparisonType: System.StringComparison.Ordinal))
                    count++;

            return count;
        }

        [Test]
        public void StreamingRefreshSeconds_GrowsWithTheTail_WithinBounds()
        {
            Assert.AreEqual(expected: ChatMarkdownText.MinStreamingRefreshSeconds,
                actual: ChatMarkdownText.StreamingRefreshSeconds(pendingCharacters: 0),
                delta: 1e-9);
            Assert.Greater(arg1: ChatMarkdownText.StreamingRefreshSeconds(pendingCharacters: 2000),
                arg2: ChatMarkdownText.StreamingRefreshSeconds(pendingCharacters: 10));
            Assert.AreEqual(expected: ChatMarkdownText.MaxStreamingRefreshSeconds,
                actual: ChatMarkdownText.StreamingRefreshSeconds(pendingCharacters: 1000000), delta: 1e-9);
        }

        [Test]
        public void SplitTables_ReadsHeaderAlignmentAndRows()
        {
            IReadOnlyList<ChatMarkdownSegment> segments =
                ChatMarkdownText.SplitTables(
                    markdown:
                    "Scores:\n\n| Name | Score | Note |\n|:--|--:|:-:|\n| Ada | 3 | `a|b` |\n| Bo |\n\nAfter");

            Assert.AreEqual(expected: 3, actual: segments.Count);
            Assert.IsFalse(condition: segments[index: 0].IsTable);
            Assert.AreEqual(expected: "Scores:\n", actual: segments[index: 0].Markdown);
            ChatMarkdownSegment table = segments[index: 1];
            Assert.IsTrue(condition: table.IsTable);
            CollectionAssert.AreEqual(expected: new[] { "Name", "Score", "Note" }, actual: table.Header);
            CollectionAssert.AreEqual(expected: new[]
            {
                ChatMarkdownTableAlignment.Left, ChatMarkdownTableAlignment.Right, ChatMarkdownTableAlignment.Center
            }, actual: table.Alignments);
            Assert.AreEqual(expected: 2, actual: table.Rows.Count);
            CollectionAssert.AreEqual(expected: new[] { "Ada", "3", "`a|b`" }, actual: table.Rows[index: 0]);
            CollectionAssert.AreEqual(expected: new[] { "Bo", "", "" }, actual: table.Rows[index: 1],
                message: "Short rows are padded to the header.");
            Assert.AreEqual(expected: "\nAfter", actual: segments[index: 2].Markdown);
        }

        [Test]
        public void SplitTables_PipesWithoutADelimiterRow_OrInsideAFence_AreNotATable()
        {
            Assert.IsFalse(condition: ChatMarkdownText.SplitTables(markdown: "a | b\nc | d")[index: 0].IsTable);
            IReadOnlyList<ChatMarkdownSegment> fenced =
                ChatMarkdownText.SplitTables(markdown: "```\n| a | b |\n|---|---|\n```");
            Assert.AreEqual(expected: 1, actual: fenced.Count);
            Assert.IsFalse(condition: fenced[index: 0].IsTable);
            Assert.IsFalse(condition: ChatMarkdownText.SplitTables(markdown: "| a | b |\n|---|")[index: 0].IsTable,
                message: "A delimiter row with fewer cells than the header is not a table yet.");
        }
    }
}
