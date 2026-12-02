using System.Reflection;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The messenger-style feed: by default the view never moves for assistant content
    /// (<see cref="ChatScrollAnchor.KeepPosition"/>), the jump-to-latest button and unread badge announce what
    /// arrived below the edge, and a reader's own scroll is never undone by a snap still in flight.
    /// </summary>
    [Category(name: "Chat")]
    public sealed class CoreAiChatScrollToLatestEditModeTests
    {
        [Test]
        public void UnreadCounter_CountsOnlyMessagesThatArriveAwayFromTheBottom()
        {
            CoreAiChatUnreadCounter counter = new();

            counter.Observe(readerAtBottom: true);
            Assert.AreEqual(expected: 0, actual: counter.Count, message: "A message read as it arrives is not unread.");

            counter.Observe(readerAtBottom: false);
            counter.Observe(readerAtBottom: false);
            Assert.AreEqual(expected: 2, actual: counter.Count);

            counter.MarkRead();
            Assert.AreEqual(expected: 0, actual: counter.Count);
        }

        [Test]
        public void UnreadCounter_StopsAtTheBadgeLimit()
        {
            CoreAiChatUnreadCounter counter = new();
            for (int i = 0; i < CoreAiChatUnreadCounter.MaxCount + 20; i++) counter.Observe(readerAtBottom: false);

            Assert.AreEqual(expected: CoreAiChatUnreadCounter.MaxCount, actual: counter.Count);
        }

        [TestCase(true, 0, false, false)]
        [TestCase(true, 3, false, false)]
        [TestCase(false, 0, true, false)]
        [TestCase(false, 2, true, true)]
        public void ButtonAndBadge_FollowReaderPositionAndUnreadCount(
            bool readerAtBottom,
            int unread,
            bool expectButton,
            bool expectBadge)
        {
            Assert.AreEqual(expected: expectButton,
                actual: CoreAiChatScrollToLatest.ShouldShowButton(readerAtBottom: readerAtBottom));
            Assert.AreEqual(expected: expectBadge,
                actual: CoreAiChatScrollToLatest.ShouldShowBadge(readerAtBottom: readerAtBottom, unreadCount: unread));
        }

        [Test]
        public void FeedScroll_MatchingAValueThePanelSet_IsProgrammatic()
        {
            float[] recent = { float.NaN, 420f, 900f, float.NaN };

            Assert.AreEqual(expected: CoreAiChatPanel.FeedScrollChange.Programmatic,
                actual: CoreAiChatPanel.ClassifyFeedScroll(value: 420.3f, highValue: 900f,
                    recentProgrammaticValues: recent));
        }

        [Test]
        public void FeedScroll_AtTheBottom_IsAtBottom_EvenOnAValueThePanelSet()
        {
            float[] recent = { float.NaN, 420f, 900f, float.NaN };

            Assert.AreEqual(expected: CoreAiChatPanel.FeedScrollChange.AtBottom,
                actual: CoreAiChatPanel.ClassifyFeedScroll(value: 900f, highValue: 900f,
                    recentProgrammaticValues: recent),
                message: "A reader who returns exactly onto the bottom the panel once set must release the hold.");
        }

        [Test]
        public void FeedScroll_ReaderMove_IsClassifiedByWhereItEnded()
        {
            float[] recent = { 900f, float.NaN, float.NaN, float.NaN };

            Assert.AreEqual(expected: CoreAiChatPanel.FeedScrollChange.ReaderAway,
                actual: CoreAiChatPanel.ClassifyFeedScroll(value: 300f, highValue: 900f,
                    recentProgrammaticValues: recent));
            Assert.AreEqual(expected: CoreAiChatPanel.FeedScrollChange.ReaderAway,
                actual: CoreAiChatPanel.ClassifyFeedScroll(value: 895f, highValue: 1000f,
                    recentProgrammaticValues: recent),
                message: "895 of 1000 is further than the at-bottom epsilon - the reader is away.");
            Assert.AreEqual(expected: CoreAiChatPanel.FeedScrollChange.AtBottom,
                actual: CoreAiChatPanel.ClassifyFeedScroll(value: 996f, highValue: 1000f,
                    recentProgrammaticValues: recent));
            Assert.AreEqual(expected: CoreAiChatPanel.FeedScrollChange.AtBottom,
                actual: CoreAiChatPanel.ClassifyFeedScroll(value: 0f, highValue: 0f, recentProgrammaticValues: null),
                message: "A feed without overflow is always at the bottom.");
        }

        [Test]
        public void DefaultScrollAnchor_KeepsPosition()
        {
            GameObject go = new(name: "CoreAiChatPanel_DefaultAnchor_Test");
            try
            {
                AnchorProbePanel panel = go.AddComponent<AnchorProbePanel>();
                Assert.AreEqual(expected: ChatScrollAnchor.KeepPosition, actual: panel.Anchor);
                Assert.IsFalse(
                    condition: CoreAiChatPanel.MovesViewForAssistantContent(anchor: panel.Anchor, readerAtBottom: true),
                    message: "Messenger default: an answer does not move the feed even for a reader at the bottom.");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void ReaderScrollingAway_CancelsPendingSnapsAndStopsFollowing()
        {
            GameObject go = new(name: "CoreAiChatPanel_ReaderScrollAway_Test");
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                Scroller scroller = new(lowValue: 0f, highValue: 900f, _ => { }, direction: SliderDirection.Vertical);
                SetPrivateField(panel: panel, fieldName: "_feedScroller", value: scroller);
                SetPrivateField(panel: panel, fieldName: "_readerFollowsBottom", value: true);

                InvokePrivate(panel: panel, methodName: "OnFeedScrollValueChanged", 250f);

                Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_readerFollowsBottom"));
                Assert.IsTrue(condition: GetPrivateField<bool>(panel: panel, fieldName: "_pendingBottomSnapsCancelled"),
                    message: "The settle tail of an earlier ScrollToBottom must not drag the reader back down.");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void PanelOwnSnap_IsNotMistakenForTheReader()
        {
            GameObject go = new(name: "CoreAiChatPanel_ProgrammaticSnap_Test");
            try
            {
                CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
                Scroller scroller = new(lowValue: 0f, highValue: 900f, _ => { }, direction: SliderDirection.Vertical);
                SetPrivateField(panel: panel, fieldName: "_feedScroller", value: scroller);
                SetPrivateField(panel: panel, fieldName: "_readerFollowsBottom", value: false);

                InvokePrivate(panel: panel, methodName: "SetFeedScrollValue", scroller, 400f);
                InvokePrivate(panel: panel, methodName: "OnFeedScrollValueChanged", 400f);

                Assert.IsFalse(
                    condition: GetPrivateField<bool>(panel: panel, fieldName: "_pendingBottomSnapsCancelled"));
                Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_readerFollowsBottom"),
                    message: "A snap the panel made itself says nothing about the reader.");
            }
            finally
            {
                Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void Affordance_ShowsButtonAndCountsUnread_WhileReaderIsAway()
        {
            PanelSettings panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            GameObject host = new(name: "CoreAiChatScrollToLatest_Host_Test");
            try
            {
                host.SetActive(value: false);
                UIDocument document = host.AddComponent<UIDocument>();
                document.panelSettings = panelSettings;
                host.SetActive(value: true);

                VisualElement root = document.rootVisualElement;
                ScrollView feed = new();
                Button button = new() { name = CoreAiChatScrollToLatest.ButtonName };
                Label badge = new() { name = CoreAiChatScrollToLatest.BadgeName };
                root.Add(child: feed);
                root.Add(child: button);
                root.Add(child: badge);

                bool atBottom = false;
                CoreAiChatScrollToLatest affordance = new(() => atBottom, () => { });
                affordance.Bind(root: root, view: feed);
                Assert.IsTrue(condition: affordance.IsBound);
                Assert.IsTrue(condition: button.ClassListContains(cls: CoreAiChatScrollToLatest.VisibleClassName));
                Assert.IsFalse(condition: badge.ClassListContains(cls: CoreAiChatScrollToLatest.VisibleClassName),
                    message: "Nothing unread yet - no badge.");

                affordance.ObserveAssistantMessage(readerSeesIt: false);
                Assert.AreEqual(expected: 1, actual: affordance.UnreadCount);
                Assert.AreEqual(expected: "1", actual: badge.text);
                Assert.IsTrue(condition: badge.ClassListContains(cls: CoreAiChatScrollToLatest.VisibleClassName));

                atBottom = true;
                affordance.Refresh();
                Assert.AreEqual(expected: 0, actual: affordance.UnreadCount,
                    message: "Reaching the bottom reads everything.");
                Assert.IsFalse(condition: button.ClassListContains(cls: CoreAiChatScrollToLatest.VisibleClassName));
                Assert.AreEqual(expected: PickingMode.Ignore, actual: button.pickingMode,
                    message: "A hidden button must not eat clicks.");

                affordance.Unbind(ignoreReleasedElements: false);
                Assert.IsFalse(condition: affordance.IsBound);
            }
            finally
            {
                Object.DestroyImmediate(obj: host);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void Affordance_MessageBelowTheEdge_StaysUnreadUntilLayoutConfirmsItIsOnScreen()
        {
            PanelSettings panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            GameObject host = new(name: "CoreAiChatScrollToLatest_KeepPosition_Test");
            try
            {
                host.SetActive(value: false);
                UIDocument document = host.AddComponent<UIDocument>();
                document.panelSettings = panelSettings;
                host.SetActive(value: true);

                VisualElement root = document.rootVisualElement;
                ScrollView feed = new();
                Button button = new() { name = CoreAiChatScrollToLatest.ButtonName };
                Label badge = new() { name = CoreAiChatScrollToLatest.BadgeName };
                root.Add(child: feed);
                root.Add(child: button);
                root.Add(child: badge);

                // WHY: the reader stands at the bottom, but KeepPosition will not move the feed - the new row is
                // not seen, and the pre-layout "at the bottom" must not mark it read.
                bool atBottom = true;
                CoreAiChatScrollToLatest affordance = new(() => atBottom, () => { });
                affordance.Bind(root: root, view: feed);

                affordance.ObserveAssistantMessage(readerSeesIt: false);
                Assert.AreEqual(expected: 1, actual: affordance.UnreadCount);

                // WHY: after layout the row is below the edge.
                atBottom = false;
                affordance.Refresh();
                Assert.AreEqual(expected: "1", actual: badge.text);
                Assert.IsTrue(condition: badge.ClassListContains(cls: CoreAiChatScrollToLatest.VisibleClassName));
                Assert.IsTrue(condition: button.ClassListContains(cls: CoreAiChatScrollToLatest.VisibleClassName));
            }
            finally
            {
                Object.DestroyImmediate(obj: host);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void Affordance_TreeReinsertedWithoutRebind_KeepsWorking()
        {
            PanelSettings panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            GameObject host = new(name: "CoreAiChatScrollToLatest_Reinsert_Test");
            try
            {
                host.SetActive(value: false);
                UIDocument document = host.AddComponent<UIDocument>();
                document.panelSettings = panelSettings;
                host.SetActive(value: true);

                VisualElement root = document.rootVisualElement;
                VisualElement chat = new();
                ScrollView feed = new();
                Button button = new() { name = CoreAiChatScrollToLatest.ButtonName };
                Label badge = new() { name = CoreAiChatScrollToLatest.BadgeName };
                chat.Add(child: feed);
                chat.Add(child: button);
                chat.Add(child: badge);
                root.Add(child: chat);

                int jumps = 0;
                bool atBottom = false;
                CoreAiChatScrollToLatest affordance = new(() => atBottom, () => jumps++);
                affordance.Bind(root: chat, view: feed);

                // WHY: a host tab switch takes the chat tree out and puts the same tree back without BindUI.
                chat.RemoveFromHierarchy();
                Assert.IsTrue(condition: affordance.IsDetached);
                affordance.ObserveAssistantMessage(readerSeesIt: false);
                Assert.AreEqual(expected: 1, actual: affordance.UnreadCount,
                    message: "A message that lands while the tab is hidden still counts.");

                // WHY: attach runs before layout - the stale range says "at the bottom" for the row that landed
                // while the tab was hidden. It must stay unread until a geometry pass confirms it is on screen.
                atBottom = true;
                root.Add(child: chat);
                Assert.IsFalse(condition: affordance.IsDetached);
                Assert.AreEqual(expected: 1, actual: affordance.UnreadCount,
                    message: "Re-attach before layout must not mark the answer read.");
                atBottom = false;
                affordance.ObserveAssistantMessage(readerSeesIt: false);
                Assert.AreEqual(expected: 2, actual: affordance.UnreadCount);
                Assert.IsTrue(condition: affordance.IsBound,
                    message: "The same tree came back - the button must still work.");
                Assert.AreEqual(expected: "2", actual: badge.text);
                Assert.IsTrue(condition: badge.ClassListContains(cls: CoreAiChatScrollToLatest.VisibleClassName));

                using (ClickEvent click = ClickEvent.GetPooled())
                {
                    click.target = button;
                    button.SendEvent(e: click);
                }

                Assert.AreEqual(expected: 1, actual: jumps, message: "A click after re-insertion reaches the panel.");
            }
            finally
            {
                Object.DestroyImmediate(obj: host);
                Object.DestroyImmediate(obj: panelSettings);
            }
        }

        [Test]
        public void Affordance_WithoutButtonInMarkup_StaysUnbound()
        {
            VisualElement root = new();
            ScrollView feed = new();
            root.Add(child: feed);

            CoreAiChatScrollToLatest affordance = new(() => false, () => { });
            affordance.Bind(root: root, view: feed);
            affordance.ObserveAssistantMessage(readerSeesIt: false);

            Assert.IsFalse(condition: affordance.IsBound);
            Assert.AreEqual(expected: 0, actual: affordance.UnreadCount,
                message: "Without a button nothing could ever mark it read.");
        }

        private sealed class AnchorProbePanel : CoreAiChatPanel
        {
            public ChatScrollAnchor Anchor => ScrollAnchor;
        }

        private static void SetPrivateField<T>(CoreAiChatPanel panel, string fieldName, T value)
        {
            FieldInfo field =
                typeof(CoreAiChatPanel).GetField(name: fieldName,
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Field {fieldName} not found.");
            field.SetValue(obj: panel, value: value);
        }

        private static T GetPrivateField<T>(CoreAiChatPanel panel, string fieldName)
        {
            FieldInfo field =
                typeof(CoreAiChatPanel).GetField(name: fieldName,
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Field {fieldName} not found.");
            return (T)field.GetValue(obj: panel);
        }

        private static void InvokePrivate(CoreAiChatPanel panel, string methodName, params object[] args)
        {
            MethodInfo method =
                typeof(CoreAiChatPanel).GetMethod(name: methodName,
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: method, message: $"Method {methodName} not found.");
            method.Invoke(obj: panel, parameters: args);
        }
    }
}
