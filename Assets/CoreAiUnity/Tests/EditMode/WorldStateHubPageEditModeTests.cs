using System;
using System.Collections.Generic;
using System.Reflection;
using CoreAI.Hub;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure.World;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers the Hub event-subscription lifecycle fixes: <see cref="WorldStateHubPage"/> must not
    /// leak a <c>StateReset</c> handler per content rebuild (and must unsubscribe on
    /// <c>OnDestroyed</c>), and <see cref="CoreAiHubWindow"/> must re-subscribe to its registry when
    /// re-enabled after a disable.
    /// </summary>
    public sealed class WorldStateHubPageEditModeTests
    {
        private sealed class StubWorldStateManager : IWorldStateManager
        {
            private Action _stateReset;

            public int StateResetSubscriberCount { get; private set; }

            public bool HasSavedState => false;

            public bool WorldRestoreCompleted => true;

            public event Action StateReset
            {
                add
                {
                    _stateReset += value;
                    StateResetSubscriberCount++;
                }
                remove
                {
                    _stateReset -= value;
                    StateResetSubscriberCount--;
                }
            }

            public event Action RestoreCompleted
            {
                add { }
                remove { }
            }

            public void Save()
            {
            }

            public bool TryLoad(string sceneName = null)
            {
                return false;
            }

            public void Reset()
            {
                _stateReset?.Invoke();
            }

            public void StartAutoSave(float intervalSeconds)
            {
            }

            public void ConfirmDurability(Action<bool> onConfirmed)
            {
                onConfirmed?.Invoke(obj: true);
            }
        }

        [Test]
        public void CreatePageContent_CalledRepeatedly_SubscribesToStateResetOnlyOnce()
        {
            StubWorldStateManager manager = new();
            WorldStateHubPage page = new(manager: manager);

            page.CreatePageContent();
            page.CreatePageContent();
            page.CreatePageContent();

            Assert.AreEqual(expected: 1, actual: manager.StateResetSubscriberCount,
                message: "Rebuilding the page content must not add another StateReset handler each time.");
        }

        [Test]
        public void OnDestroyed_UnsubscribesFromStateReset()
        {
            StubWorldStateManager manager = new();
            WorldStateHubPage page = new(manager: manager);
            page.CreatePageContent();
            Assert.AreEqual(expected: 1, actual: manager.StateResetSubscriberCount);

            page.OnDestroyed();

            Assert.AreEqual(expected: 0, actual: manager.StateResetSubscriberCount,
                message: "Page teardown must release the StateReset handler so the DI-singleton manager " +
                         "does not pin the dead VisualElement tree.");
        }

        [Test]
        public void OnDestroyed_ThenRebuilt_SubscribesAgainExactlyOnce()
        {
            StubWorldStateManager manager = new();
            WorldStateHubPage page = new(manager: manager);
            page.CreatePageContent();
            page.OnDestroyed();

            page.CreatePageContent();

            Assert.AreEqual(expected: 1, actual: manager.StateResetSubscriberCount,
                message: "A page rebuilt after teardown must re-subscribe exactly once.");
        }

        /// <summary>
        /// The legacy page no longer passes for the world's reset: its tab and title name the AI objects it manages, its
        /// button says it removes them, and its text says it never touches Terrain, the Workspace or a kept world.
        /// </summary>
        [Test]
        public void LegacyPage_WithoutManager_DisablesBothActionsAndExplainsWhy()
        {
            WorldStateHubPage page = new(manager: null);
            VisualElement root = (VisualElement)page.CreatePageContent();

            Assert.IsFalse(condition: root.Q<Button>(name: "coreai-hub-worldstate-save").enabledSelf);
            Assert.IsFalse(condition: root.Q<Button>(name: "coreai-hub-worldstate-reset").enabledSelf);
            StringAssert.Contains(expected: "unavailable",
                actual: root.Q<Label>(name: "coreai-hub-worldstate-status").text);
        }

        [Test]
        public void LegacyPage_IsNamedForTheAiObjects_AndOffersNoWorldReset()
        {
            WorldStateHubPage page = new(manager: new StubWorldStateManager());
            VisualElement panel = (VisualElement)page.CreatePageContent();

            Assert.AreEqual(expected: "AI objects", actual: page.DisplayName);
            Assert.AreEqual(expected: "AI objects (legacy)",
                actual: panel.Q<Label>(name: "coreai-hub-worldstate-title").text);
            Button reset = panel.Q<Button>(name: "coreai-hub-worldstate-reset");
            Assert.AreEqual(expected: "Remove AI objects...", actual: reset.text);
            StringAssert.DoesNotContain(expected: "World", actual: reset.text);
            string scope = panel.Q<Label>(name: "coreai-hub-worldstate-scope").text;
            StringAssert.Contains(expected: "world_command", actual: scope);
            StringAssert.Contains(expected: "Neither touches Terrain, the Workspace or a world kept between starts",
                actual: scope);
            StringAssert.Contains(expected: "World page", actual: scope);
            page.OnDestroyed();
        }

        private sealed class TestHubWindow : CoreAiHubWindow
        {
            public void InvokeOnEnable()
            {
                OnEnable();
            }

            public void InvokeOnDisable()
            {
                OnDisable();
            }
        }

        private sealed class ThrowingDeactivationPage : IHubPage
        {
            public string PageId => "throwing";

            public string DisplayName => "Throwing";

            public int Order => 0;

            public Func<object> CreatePageContent => () => new VisualElement();

            public bool Destroyed { get; private set; }

            public void OnActivated()
            {
            }

            public void OnDeactivated()
            {
                throw new InvalidOperationException(message: "Expected deactivation failure.");
            }

            public void OnDestroyed()
            {
                Destroyed = true;
            }
        }

        [Test]
        public void HubWindow_OnEnableAfterOnDisable_ResubscribesToTheSameRegistry()
        {
            GameObject go = new(name: "hub-window-lifecycle-test");
            // WHY: keep the GameObject inactive so Unity never runs the MonoBehaviour callbacks on
            // its own — the test drives OnEnable/OnDisable explicitly for a deterministic order.
            go.SetActive(value: false);
            try
            {
                go.AddComponent<UIDocument>();
                TestHubWindow window = go.AddComponent<TestHubWindow>();
                HubPageRegistry registry = new();

                window.Registry = registry;
                Assert.IsFalse(condition: IsSubscribed(registry: registry, target: window),
                    message: "Assigning Registry while disabled must defer subscription until OnEnable.");

                window.InvokeOnDisable();
                Assert.IsFalse(condition: IsSubscribed(registry: registry, target: window),
                    message: "OnDisable should unsubscribe.");

                window.InvokeOnEnable();
                Assert.IsTrue(condition: IsSubscribed(registry: registry, target: window),
                    message: "OnEnable must re-subscribe: the Registry setter's ReferenceEquals guard skips " +
                             "re-wiring, so a hidden+re-shown window would never see new tabs otherwise.");

                window.InvokeOnEnable();
                Assert.AreEqual(expected: 1, actual: SubscriptionCount(registry: registry, target: window),
                    message: "A repeated OnEnable must not double-subscribe the same handler.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void HubWindow_RegistryAssignedWhileDisabled_DestroyLeavesNoRegistryHandler()
        {
            GameObject go = new(name: "hub-window-disabled-destroy-test");
            go.SetActive(value: false);
            HubPageRegistry registry = new();
            TestHubWindow window = null;
            try
            {
                go.AddComponent<UIDocument>();
                window = go.AddComponent<TestHubWindow>();
                window.Registry = registry;

                Assert.IsFalse(condition: IsSubscribed(registry: registry, target: window));
                UnityEngine.Object.DestroyImmediate(obj: go);
                go = null;

                Assert.IsFalse(condition: IsSubscribed(registry: registry, target: window),
                    message: "Destroying a disabled window must not leave a registry event handler.");
            }
            finally
            {
                if (go != null) UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void HubWindow_DestroyPage_WhenOnDeactivatedThrows_StillCallsOnDestroyed()
        {
            GameObject go = new(name: "hub-window-page-teardown-test");
            go.SetActive(value: false);
            try
            {
                go.AddComponent<UIDocument>();
                TestHubWindow window = go.AddComponent<TestHubWindow>();
                ThrowingDeactivationPage page = new();
                FieldInfo pagesField = typeof(CoreAiHubWindow).GetField(
                    name: "_pages", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo activePageField = typeof(CoreAiHubWindow).GetField(
                    name: "_activePageId", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo destroyPage = typeof(CoreAiHubWindow).GetMethod(
                    name: "DestroyPage", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(anObject: pagesField);
                Assert.IsNotNull(anObject: activePageField);
                Assert.IsNotNull(anObject: destroyPage);
                Dictionary<string, IHubPage> pages =
                    (Dictionary<string, IHubPage>)pagesField.GetValue(obj: window);
                pages.Add(key: page.PageId, value: page);
                activePageField.SetValue(obj: window, value: page.PageId);
                LogAssert.Expect(type: LogType.Error, message: new System.Text.RegularExpressions.Regex(
                    pattern: "Expected deactivation failure\\."));

                destroyPage.Invoke(obj: window, parameters: new object[] { page.PageId });

                Assert.IsTrue(condition: page.Destroyed,
                    message: "OnDestroyed must run even when OnDeactivated throws.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        private static bool IsSubscribed(HubPageRegistry registry, object target)
        {
            return SubscriptionCount(registry: registry, target: target) > 0;
        }

        /// <summary>
        /// Counts registry <c>PageRegistered</c> handlers bound to <paramref name="target"/> via the
        /// compiler-generated event backing field (the event exposes no public subscriber list).
        /// </summary>
        private static int SubscriptionCount(HubPageRegistry registry, object target)
        {
            FieldInfo field = typeof(HubPageRegistry).GetField(
                name: "PageRegistered", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: "HubPageRegistry.PageRegistered backing field not found.");

            if (field.GetValue(obj: registry) is not Delegate handler) return 0;

            int count = 0;
            foreach (Delegate d in handler.GetInvocationList())
                if (ReferenceEquals(objA: d.Target, objB: target))
                    count++;

            return count;
        }
    }
}
