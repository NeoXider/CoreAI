using CoreAI.Chat;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Pure scroll arithmetic behind <see cref="ChatScrollAnchor.AssistantMessageStart"/>: the host pins the
    /// first assistant row by its top and reveals cards with the minimal scroll. Values are scroller
    /// units (content pixels), highValue = contentHeight - viewportHeight.
    /// </summary>
    [Category(name: "Chat")]
    public sealed class ChatScrollAnchorEditModeTests
    {
        /// <summary>
        /// One rule covers every scroll anchor. <see cref="ChatScrollAnchor.FollowIfAtBottom"/> is
        /// messenger behaviour: a reader who scrolled UP to re-read what was already explained is not
        /// dragged back down, while a reader parked at the bottom keeps being carried along; otherwise the
        /// answer and the task card show up below the edge of the screen and look as if they never came.
        /// <see cref="ChatScrollAnchor.KeepPosition"/> never moves the view at all.
        /// </summary>
        [TestCase(arg1: ChatScrollAnchor.Bottom, arg2: true, arg3: true)]
        [TestCase(arg1: ChatScrollAnchor.Bottom, arg2: false, arg3: true)]
        [TestCase(arg1: ChatScrollAnchor.AssistantMessageStart, arg2: true, arg3: true)]
        [TestCase(arg1: ChatScrollAnchor.AssistantMessageStart, arg2: false, arg3: true)]
        [TestCase(arg1: ChatScrollAnchor.KeepPosition, arg2: true, arg3: false)]
        [TestCase(arg1: ChatScrollAnchor.KeepPosition, arg2: false, arg3: false)]
        [TestCase(arg1: ChatScrollAnchor.FollowIfAtBottom, arg2: true, arg3: true)]
        [TestCase(arg1: ChatScrollAnchor.FollowIfAtBottom, arg2: false, arg3: false)]
        public void AssistantContent_MovesTheView_ByModeAndReaderPosition(
            ChatScrollAnchor anchor,
            bool readerAtBottom,
            bool expected)
        {
            Assert.AreEqual(
                expected: expected,
                actual: CoreAiChatPanel.MovesViewForAssistantContent(anchor: anchor, readerAtBottom: readerAtBottom));
        }

        [Test]
        public void RowStart_PinsRowTop_WithinScrollerRange()
        {
            Assert.AreEqual(expected: 340f,
                actual: CoreAiChatPanel.ResolveRowStartScrollValue(rowTop: 340f, lowValue: 0f, highValue: 900f));
            Assert.AreEqual(expected: 900f,
                actual: CoreAiChatPanel.ResolveRowStartScrollValue(rowTop: 1200f, lowValue: 0f, highValue: 900f),
                message: "A row near the end cannot be pinned above the last page — clamp to highValue.");
            Assert.AreEqual(expected: 0f,
                actual: CoreAiChatPanel.ResolveRowStartScrollValue(rowTop: -5f, lowValue: 0f, highValue: 900f));
        }

        [Test]
        public void RowStart_NaNLayout_FallsBackToBottom()
        {
            Assert.AreEqual(expected: 900f,
                actual: CoreAiChatPanel.ResolveRowStartScrollValue(rowTop: float.NaN, lowValue: 0f, highValue: 900f));
        }

        [Test]
        public void Reveal_LeavesViewAlone_WhenRowAlreadyVisible()
        {
            // viewport [100, 500), row [200, 400)
            Assert.AreEqual(expected: 100f,
                actual: CoreAiChatPanel.ResolveRevealScrollValue(rowTop: 200f, rowBottom: 400f, viewportHeight: 400f,
                    currentValue: 100f, lowValue: 0f, highValue: 900f));
        }

        [Test]
        public void Reveal_ScrollsDownJustEnough_WhenRowBelowView()
        {
            // viewport [100, 500), row [450, 650) -> bottom aligned: 650 - 400 = 250
            Assert.AreEqual(expected: 250f,
                actual: CoreAiChatPanel.ResolveRevealScrollValue(rowTop: 450f, rowBottom: 650f, viewportHeight: 400f,
                    currentValue: 100f, lowValue: 0f, highValue: 900f));
        }

        [Test]
        public void Reveal_PinsTop_WhenRowAboveViewOrTallerThanViewport()
        {
            Assert.AreEqual(expected: 50f,
                actual: CoreAiChatPanel.ResolveRevealScrollValue(rowTop: 50f, rowBottom: 150f, viewportHeight: 400f,
                    currentValue: 300f, lowValue: 0f, highValue: 900f));
            Assert.AreEqual(expected: 300f,
                actual: CoreAiChatPanel.ResolveRevealScrollValue(rowTop: 300f, rowBottom: 900f, viewportHeight: 400f,
                    currentValue: 0f, lowValue: 0f, highValue: 900f));
        }

        [Test]
        public void Reveal_ClampsToScrollerRange()
        {
            // viewport [0, 400), row [1000, 1100) -> minimal scroll would be 700, but the scroller ends
            // at 600 (content shorter than the row's bottom), so the reveal clamps to highValue.
            Assert.AreEqual(expected: 600f,
                actual: CoreAiChatPanel.ResolveRevealScrollValue(rowTop: 1000f, rowBottom: 1100f, viewportHeight: 400f,
                    currentValue: 0f, lowValue: 0f, highValue: 600f));
            // Within range the minimal scroll is kept as-is (bottom aligned), consistent with
            // Reveal_ScrollsDownJustEnough_WhenRowBelowView.
            Assert.AreEqual(expected: 700f,
                actual: CoreAiChatPanel.ResolveRevealScrollValue(rowTop: 1000f, rowBottom: 1100f, viewportHeight: 400f,
                    currentValue: 0f, lowValue: 0f, highValue: 900f));
        }
    }
}
