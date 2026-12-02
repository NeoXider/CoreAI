using System;
using System.Collections;
using System.Reflection;
using CoreAI.Hub;
using CoreAI.Hub.UI;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="CoreAiHubWindow"/>'s Escape/hotkey routing: the pure
    /// cursor-gating and "what should Escape do" decisions, plus the glue that asks the active page
    /// first via <see cref="IHubEscapeHandler"/> before collapsing the Hub.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiHubWindowEscapeEditModeTests
    {
        [Test]
        public void IsHubInputAllowed_TruthTable()
        {
            Assert.IsTrue(condition: CoreAiHubWindow.IsHubInputAllowed(requireVisibleCursor: false, cursorVisible: true,
                lockMode: CursorLockMode.None));
            Assert.IsTrue(condition: CoreAiHubWindow.IsHubInputAllowed(requireVisibleCursor: false,
                cursorVisible: false, lockMode: CursorLockMode.Locked));

            Assert.IsTrue(condition: CoreAiHubWindow.IsHubInputAllowed(requireVisibleCursor: true, cursorVisible: true,
                lockMode: CursorLockMode.None));
            Assert.IsTrue(condition: CoreAiHubWindow.IsHubInputAllowed(requireVisibleCursor: true, cursorVisible: true,
                lockMode: CursorLockMode.Confined));
            Assert.IsFalse(condition: CoreAiHubWindow.IsHubInputAllowed(requireVisibleCursor: true, cursorVisible: true,
                lockMode: CursorLockMode.Locked));
            Assert.IsFalse(condition: CoreAiHubWindow.IsHubInputAllowed(requireVisibleCursor: true,
                cursorVisible: false, lockMode: CursorLockMode.None));
            Assert.IsFalse(condition: CoreAiHubWindow.IsHubInputAllowed(requireVisibleCursor: true,
                cursorVisible: false, lockMode: CursorLockMode.Locked));
            Assert.IsFalse(condition: CoreAiHubWindow.IsHubInputAllowed(requireVisibleCursor: true,
                cursorVisible: false, lockMode: CursorLockMode.Confined));
        }

        [Test]
        public void ShouldCollapseOnEscape_ActivePageHandles_DoesNotCollapse()
        {
            Assert.IsFalse(condition: CoreAiHubWindow.ShouldCollapseOnEscape(
                escapeCollapses: true, isExpanded: true, pageHandledEscape: true));
        }

        [Test]
        public void ShouldCollapseOnEscape_EscapeCollapsesDisabled_DoesNotCollapse()
        {
            Assert.IsFalse(condition: CoreAiHubWindow.ShouldCollapseOnEscape(
                escapeCollapses: false, isExpanded: true, pageHandledEscape: false));
        }

        [Test]
        public void ShouldCollapseOnEscape_NotExpanded_DoesNotCollapse()
        {
            Assert.IsFalse(condition: CoreAiHubWindow.ShouldCollapseOnEscape(
                escapeCollapses: true, isExpanded: false, pageHandledEscape: false));
        }

        [Test]
        public void ShouldCollapseOnEscape_ExpandedAndUnhandled_Collapses()
        {
            Assert.IsTrue(condition: CoreAiHubWindow.ShouldCollapseOnEscape(
                escapeCollapses: true, isExpanded: true, pageHandledEscape: false));
        }

        [Test]
        public void TryActivePageHandleEscape_PageImplementsHandler_ReturnsHandlerResultAndInvokesIt()
        {
            GameObject go = new(name: "CoreAiHubWindow_TryActivePageHandleEscape_Test");
            try
            {
                go.AddComponent<UIDocument>();
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                FakeEscapeHandlerPage page = new(handlesEscape: true);
                RegisterActivePage(window: window, page: page);

                bool result = InvokePrivate<bool>(window: window, methodName: "TryActivePageHandleEscape");

                Assert.IsTrue(condition: result);
                Assert.IsTrue(condition: page.WasCalled);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void TryActivePageHandleEscape_PageWithoutHandler_ReturnsFalse()
        {
            GameObject go = new(name: "CoreAiHubWindow_TryActivePageHandleEscape_NoHandler_Test");
            try
            {
                go.AddComponent<UIDocument>();
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                RegisterActivePage(window: window, page: new PlainPage());

                bool result = InvokePrivate<bool>(window: window, methodName: "TryActivePageHandleEscape");

                Assert.IsFalse(condition: result);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void HandleEscapeRequested_ActivePageHandlesEscape_DoesNotCollapseHub()
        {
            GameObject go = new(name: "CoreAiHubWindow_HandleEscapeRequested_PageHandles_Test");
            try
            {
                go.AddComponent<UIDocument>();
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                FakeEscapeHandlerPage page = new(handlesEscape: true);
                RegisterActivePage(window: window, page: page);
                SetPrivateField(window: window, fieldName: "requireVisibleCursor", value: false);
                SetPrivateField(window: window, fieldName: "_uiReady", value: true);
                SetPrivateField(window: window, fieldName: "_collapsed", value: false);

                InvokePrivate(window: window, methodName: "HandleEscapeRequested");

                Assert.IsTrue(condition: page.WasCalled);
                Assert.IsFalse(condition: GetPrivateField<bool>(window: window, fieldName: "_collapsed"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void PhysicalAndPanelEscapeInTheSameFrame_AskThePageOnlyOnce()
        {
            GameObject go = new(name: "Hub Escape");
            try
            {
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                FakeEscapeHandlerPage page = new(handlesEscape: true);
                RegisterActivePage(window: window, page: page);
                SetPrivateField(window: window, fieldName: "_uiReady", value: true);
                SetPrivateField(window: window, fieldName: "_collapsed", value: false);
                SetPrivateField(window: window, fieldName: "requireVisibleCursor", value: false);

                Assert.IsTrue(condition: InvokePrivate<bool>(window: window, methodName: "HandleEscapeRequested"));
                Assert.IsTrue(condition: window.RequestEscape());
                Assert.AreEqual(expected: 1, actual: page.Calls);
                Assert.IsFalse(condition: window.IsCollapsed);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void HandleEscapeRequested_NoPageHandler_CollapsesHub()
        {
            GameObject go = new(name: "CoreAiHubWindow_HandleEscapeRequested_Collapses_Test");
            try
            {
                go.AddComponent<UIDocument>();
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                RegisterActivePage(window: window, page: new PlainPage());
                SetPrivateField(window: window, fieldName: "requireVisibleCursor", value: false);
                SetPrivateField(window: window, fieldName: "_uiReady", value: true);
                SetPrivateField(window: window, fieldName: "_collapsed", value: false);

                InvokePrivate(window: window, methodName: "HandleEscapeRequested");

                Assert.IsTrue(condition: GetPrivateField<bool>(window: window, fieldName: "_collapsed"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void HandleEscapeRequested_EscapeCollapsesDisabled_DoesNotCollapseHub()
        {
            GameObject go = new(name: "CoreAiHubWindow_HandleEscapeRequested_Disabled_Test");
            try
            {
                go.AddComponent<UIDocument>();
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                RegisterActivePage(window: window, page: new PlainPage());
                SetPrivateField(window: window, fieldName: "requireVisibleCursor", value: false);
                SetPrivateField(window: window, fieldName: "escapeCollapses", value: false);
                SetPrivateField(window: window, fieldName: "_uiReady", value: true);
                SetPrivateField(window: window, fieldName: "_collapsed", value: false);

                bool handled = InvokePrivate<bool>(window: window, methodName: "HandleEscapeRequested");

                Assert.IsFalse(condition: handled,
                    message: "Unhandled Escape with collapse disabled must not be consumed.");
                Assert.IsFalse(condition: GetPrivateField<bool>(window: window, fieldName: "_collapsed"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void HandleEscapeRequested_PageHandlerReturnsTrue_IsConsumedEvenWhenCollapseDisabled()
        {
            GameObject go = new(name: "CoreAiHubWindow_HandleEscapeRequested_PageHandlesDisabled_Test");
            try
            {
                go.AddComponent<UIDocument>();
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                FakeEscapeHandlerPage page = new(handlesEscape: true);
                RegisterActivePage(window: window, page: page);
                SetPrivateField(window: window, fieldName: "requireVisibleCursor", value: false);
                SetPrivateField(window: window, fieldName: "escapeCollapses", value: false);
                SetPrivateField(window: window, fieldName: "_uiReady", value: true);
                SetPrivateField(window: window, fieldName: "_collapsed", value: false);

                bool handled = InvokePrivate<bool>(window: window, methodName: "HandleEscapeRequested");

                Assert.IsTrue(condition: handled, message: "A page that handles Escape consumes it.");
                Assert.IsTrue(condition: page.WasCalled);
                Assert.IsFalse(condition: GetPrivateField<bool>(window: window, fieldName: "_collapsed"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void HandleEscapeRequested_CollapseOccurs_IsConsumed()
        {
            GameObject go = new(name: "CoreAiHubWindow_HandleEscapeRequested_CollapseConsumed_Test");
            try
            {
                go.AddComponent<UIDocument>();
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                RegisterActivePage(window: window, page: new PlainPage());
                SetPrivateField(window: window, fieldName: "requireVisibleCursor", value: false);
                SetPrivateField(window: window, fieldName: "escapeCollapses", value: true);
                SetPrivateField(window: window, fieldName: "_uiReady", value: true);
                SetPrivateField(window: window, fieldName: "_collapsed", value: false);

                bool handled = InvokePrivate<bool>(window: window, methodName: "HandleEscapeRequested");

                Assert.IsTrue(condition: handled, message: "An actual collapse consumes Escape.");
                Assert.IsTrue(condition: GetPrivateField<bool>(window: window, fieldName: "_collapsed"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        [Test]
        public void HandleEscapeRequested_NoHandlerAndCollapseEnabled_UnhandledReturnsFalse()
        {
            // Sanity: when collapse is disabled and there is no handler, the result is false.
            GameObject go = new(name: "CoreAiHubWindow_HandleEscapeRequested_NoHandlerDisabled_Test");
            try
            {
                go.AddComponent<UIDocument>();
                CoreAiHubWindow window = go.AddComponent<CoreAiHubWindow>();
                RegisterActivePage(window: window, page: new PlainPage());
                SetPrivateField(window: window, fieldName: "requireVisibleCursor", value: false);
                SetPrivateField(window: window, fieldName: "escapeCollapses", value: false);
                SetPrivateField(window: window, fieldName: "_uiReady", value: true);
                SetPrivateField(window: window, fieldName: "_collapsed", value: false);

                bool handled = InvokePrivate<bool>(window: window, methodName: "HandleEscapeRequested");

                Assert.IsFalse(condition: handled);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: go);
            }
        }

        private sealed class PlainPage : HubPageBase
        {
            public PlainPage() : base(pageId: "plain", displayName: "Plain", order: 0)
            {
            }

            public override Func<object> CreatePageContent => () => null;
        }

        private sealed class FakeEscapeHandlerPage : HubPageBase, IHubEscapeHandler
        {
            private readonly bool _handlesEscape;

            public FakeEscapeHandlerPage(bool handlesEscape) : base(pageId: "fake-escape", displayName: "Fake",
                order: 0)
            {
                _handlesEscape = handlesEscape;
            }

            public bool WasCalled { get; private set; }
            public int Calls { get; private set; }

            public override Func<object> CreatePageContent => () => null;

            public bool TryHandleEscape()
            {
                WasCalled = true;
                Calls++;
                return _handlesEscape;
            }
        }

        private static void RegisterActivePage(CoreAiHubWindow window, IHubPage page)
        {
            FieldInfo pagesField =
                typeof(CoreAiHubWindow).GetField(name: "_pages",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            IDictionary pages = (IDictionary)pagesField.GetValue(obj: window);
            pages[key: page.PageId] = page;

            SetPrivateField(window: window, fieldName: "_activePageId", value: page.PageId);
        }

        private static void SetPrivateField<T>(CoreAiHubWindow window, string fieldName, T value)
        {
            typeof(CoreAiHubWindow)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(obj: window, value: value);
        }

        private static T GetPrivateField<T>(CoreAiHubWindow window, string fieldName)
        {
            return (T)typeof(CoreAiHubWindow)
                .GetField(name: fieldName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: window);
        }

        private static void InvokePrivate(CoreAiHubWindow window, string methodName)
        {
            typeof(CoreAiHubWindow)
                .GetMethod(name: methodName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(obj: window, parameters: null);
        }

        private static T InvokePrivate<T>(CoreAiHubWindow window, string methodName)
        {
            return (T)typeof(CoreAiHubWindow)
                .GetMethod(name: methodName, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(obj: window, parameters: null);
        }
    }
}
