using System;
using System.Collections.Generic;
using CoreAI.Hub;
using CoreAI.Hub.UI;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    public sealed class HubSubTabLifecycleEditModeTests
    {
        [Test]
        public void SubTabPage_FirstSelection_ActivatesFirstChildOnly()
        {
            RecordingPage first = new(pageId: "a", displayName: "A");
            RecordingPage second = new(pageId: "b", displayName: "B");
            HubSubTabPage page = new(pageId: "group", displayName: "Group", order: 0, first, second);

            page.CreatePageContent();

            CollectionAssert.AreEqual(expected: new[] { "activated", "content" }, actual: first.Events);
            CollectionAssert.IsEmpty(collection: second.Events);
        }

        [Test]
        public void SubTabPage_RevisitingATab_StillFiresLifecycleOnTheRightChild()
        {
            RecordingPage first = new(pageId: "a", displayName: "A");
            RecordingPage second = new(pageId: "b", displayName: "B");
            HubSubTabPage page = new(pageId: "group", displayName: "Group", order: 0, first, second);
            HubSubTabView view = (HubSubTabView)page.CreatePageContent();
            first.Events.Clear();
            second.Events.Clear();

            view.Select(index: 1);
            view.Select(index: 0);

            // The A → B → A round trip must deactivate/activate both children each way; content is cached,
            // so the second visit to A builds nothing but must still receive OnActivated.
            CollectionAssert.AreEqual(expected: new[] { "deactivated", "activated" }, actual: first.Events);
            CollectionAssert.AreEqual(expected: new[] { "activated", "content", "deactivated" }, actual: second.Events);
        }

        [Test]
        public void SubTabPage_ForwardsTopTabLifecycleToTheVisibleChild()
        {
            RecordingPage first = new(pageId: "a", displayName: "A");
            RecordingPage second = new(pageId: "b", displayName: "B");
            HubSubTabPage page = new(pageId: "group", displayName: "Group", order: 0, first, second);
            HubSubTabView view = (HubSubTabView)page.CreatePageContent();
            view.Select(index: 1);
            first.Events.Clear();
            second.Events.Clear();

            page.OnDeactivated();
            page.OnActivated();

            CollectionAssert.IsEmpty(collection: first.Events);
            CollectionAssert.AreEqual(expected: new[] { "deactivated", "activated" }, actual: second.Events);
        }

        private sealed class RecordingPage : HubPageBase
        {
            public RecordingPage(string pageId, string displayName)
                : base(pageId: pageId, displayName: displayName, order: 0)
            {
            }

            public List<string> Events { get; } = new();

            public override Func<object> CreatePageContent => Build;

            public override void OnActivated()
            {
                Events.Add(item: "activated");
            }

            public override void OnDeactivated()
            {
                Events.Add(item: "deactivated");
            }

            private object Build()
            {
                Events.Add(item: "content");
                return new Label(text: DisplayName);
            }
        }
    }
}
