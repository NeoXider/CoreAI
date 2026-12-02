using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Hub;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure.World;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Hub view ownership, keyboard input, and operation-receipt regressions.</summary>
    public sealed class HubContractRegressionTests
    {
        internal sealed class PanelHost : EditorWindow
        {
        }

        internal sealed class TestWindow : CoreAiHubWindow
        {
            public void EnableView()
            {
                OnEnable();
            }

            public void DisableView()
            {
                OnDisable();
            }

            public void DestroyView()
            {
                OnDestroy();
            }
        }

        private sealed class RecordingPage : HubPageBase
        {
            public RecordingPage(string id) : base(pageId: id, displayName: id, order: 0)
            {
            }

            public int Builds { get; private set; }
            public int Activations { get; private set; }
            public int Deactivations { get; private set; }
            public int Destructions { get; private set; }

            public override Func<object> CreatePageContent => () =>
            {
                Builds++;
                return new Label(text: PageId) { name = "content-" + PageId };
            };

            public override void OnActivated()
            {
                Activations++;
            }

            public override void OnDeactivated()
            {
                Deactivations++;
            }

            public override void OnDestroyed()
            {
                Destructions++;
            }
        }

        internal sealed class WindowHarness : IDisposable
        {
            private readonly GameObject _owner;
            private readonly List<CoreAiChatPanel> _embeddedPanels = new();
            public PanelHost Host { get; }
            public TestWindow Window { get; }

            public WindowHarness(HubPageRegistry registry)
            {
                Host = ScriptableObject.CreateInstance<PanelHost>();
                EditorWindowTestShow.Show(window: Host);
                _owner = new GameObject(name: "HubContractRegression");
                _owner.SetActive(value: false);
                _owner.AddComponent<UIDocument>();
                Window = _owner.AddComponent<TestWindow>();
                string shellPath = "Assets/CoreAIHub/Runtime/CoreAiHub.uxml";
                UnityEditor.PackageManager.PackageInfo package =
                    UnityEditor.PackageManager.PackageInfo.FindForAssembly(assembly: typeof(CoreAiHubWindow).Assembly);
                if (package != null) shellPath = package.assetPath + "/Runtime/CoreAiHub.uxml";

                VisualTreeAsset shell = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(assetPath: shellPath);
                Assert.IsNotNull(anObject: shell, message: "The Hub test requires the installed shell resource.");
                Set(target: Window, name: "shellUxml", value: shell);
                Set(target: Window, name: "requireVisibleCursor", value: false);
                Window.Registry = registry;
                Resume();
            }

            public void Resume()
            {
                Window.EnableView();
                Invoke(target: Window, name: "Rebuild", Host.rootVisualElement);
            }

            public CoreAiChatPanel OpenEmbeddedChat(HubChatPage page)
            {
                Window.ActivatePage(pageId: page.PageId);
                CoreAiChatPanel panel = (CoreAiChatPanel)typeof(HubChatPage)
                    .GetField(name: "_panel", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(obj: page);
                Assert.IsNotNull(anObject: panel, message: "The active Hub page must create its chat panel.");
                bool enabled = (bool)typeof(CoreAiChatPanel)
                    .GetField(name: "_lifecycleActive", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(obj: panel);
                if (!enabled)
                {
                    // WHY: mounting attaches the UI, but EditMode does not invoke this MonoBehaviour's lifecycle.
                    _embeddedPanels.Add(item: panel);
                    Invoke(target: panel, name: "OnEnable");
                }
                Assert.IsNotNull(anObject: Window.PopupBounds.Q(name: "coreai-chat-scroll"),
                    message: "The embedded chat must be attached and bound before sending input.");
                return panel;
            }

            public void Dispose()
            {
                foreach (CoreAiChatPanel panel in _embeddedPanels)
                {
                    if (panel == null) continue;
                    Invoke(target: panel, name: "OnDisable");
                    Invoke(target: panel, name: "OnDestroy");
                }
                Window.DestroyView();
                UnityEngine.Object.DestroyImmediate(obj: _owner);
                UnityEngine.Object.DestroyImmediate(obj: Host);
            }
        }

        [Test]
        public void ControlGallery_OptInRegistersSharedControlExamplesAndCanBeRemoved()
        {
            HubPageRegistry registry = new();
            HubBuiltInPages.RegisterAll(registry: registry);
            Assert.IsFalse(condition: registry.TryGet(pageId: HubControlGalleryPage.DefaultPageId, factory: out _));

            HubControlGalleryPage.Register(registry: registry);
            Assert.IsTrue(condition: registry.TryGet(pageId: HubControlGalleryPage.DefaultPageId,
                factory: out Func<IHubPage> factory));
            ScrollView gallery = (ScrollView)factory().CreatePageContent();
            Assert.AreEqual(expected: ScrollerVisibility.AlwaysVisible, actual: gallery.verticalScrollerVisibility);
            Assert.IsTrue(condition: gallery.Q<Toggle>().ClassListContains(cls: "coreai-hub-field"));
            Assert.IsTrue(condition: gallery.Q<DropdownField>().ClassListContains(cls: "coreai-hub-field"));
            Assert.IsTrue(condition: gallery.Q<Foldout>().ClassListContains(cls: "coreai-hub-foldout"));
            Assert.IsTrue(condition: gallery.Q<Button>(className: "coreai-hub-action-button").enabledSelf);
            foreach (string section in HubControlGalleryPage.SectionNames)
                Assert.IsNotNull(anObject: gallery.Q(name: section), message: "Missing gallery section " + section);

            VisualElement normal = gallery.Q(name: "coreai-gallery-normal");
            VisualElement disabled = gallery.Q(name: "coreai-gallery-disabled");
            foreach (Type kind in new[]
                     {
                         typeof(Toggle), typeof(DropdownField), typeof(TextField), typeof(IntegerField), typeof(Slider),
                         typeof(HubReasoningEffortField), typeof(Button)
                     })
            {
                Assert.IsTrue(condition: Has(root: normal, kind: kind, enabled: true), message: "Normal " + kind.Name);
                Assert.IsTrue(condition: Has(root: disabled, kind: kind, enabled: false), message: "Disabled " + kind.Name);
            }

            VisualElement switches = gallery.Q(name: "coreai-gallery-toggles");
            Assert.IsFalse(condition: switches.Q<Toggle>(name: "coreai-gallery-toggle-off").value);
            Assert.IsTrue(condition: switches.Q<Toggle>(name: "coreai-gallery-toggle-on").value);
            Assert.IsFalse(condition: switches.Q<Toggle>(name: "coreai-gallery-toggle-disabled-off").enabledSelf);
            Assert.IsTrue(condition: switches.Q<Toggle>(name: "coreai-gallery-toggle-disabled-on").value);
            Assert.IsFalse(condition: switches.Q<Toggle>(name: "coreai-gallery-toggle-disabled-on").enabledSelf);
            Assert.IsTrue(condition: switches.Q<Toggle>(name: "coreai-gallery-toggle-focused")
                .ClassListContains(cls: "coreai-hub-toggle--focus-sample"));

            VisualElement selected = gallery.Q(name: "coreai-gallery-selected");
            Assert.IsTrue(condition: selected.Query<Toggle>().ToList().Exists(toggle => toggle.value &&
                toggle.ClassListContains(cls: "coreai-hub-field")));
            Assert.IsNotNull(anObject: selected.Q<HubSubTabView>());
            Assert.IsNotNull(anObject: selected.Q(className: "coreai-hub-tab-active"));
            Assert.IsTrue(condition: selected.Query<Foldout>().ToList().Exists(foldout => foldout.value));
            ScrollView both = gallery.Q<ScrollView>(name: "coreai-gallery-scroll");
            Assert.AreEqual(expected: ScrollerVisibility.AlwaysVisible, actual: both.verticalScrollerVisibility);
            Assert.AreEqual(expected: ScrollerVisibility.AlwaysVisible, actual: both.horizontalScrollerVisibility);
            Assert.IsTrue(condition: gallery.Q(name: "coreai-gallery-narrow").ClassListContains(cls: "coreai-hub-gallery-narrow"));
            Assert.IsNotNull(anObject: gallery.Q(name: "coreai-gallery-narrow").Q<HubReasoningEffortField>());
            VisualElement progress = gallery.Q(name: "coreai-gallery-progress");
            Assert.IsNotNull(anObject: progress.Q<ProgressBar>(), message: "The reserved mod-start row is on the sheet.");
            Assert.IsNotNull(anObject: progress.Q<Button>(className: "coreai-mod-tree__progress-cancel"));
            Assert.IsNotNull(anObject: gallery.Q(className: "coreai-hub-draft-state--incomplete"));
            Assert.IsNotNull(anObject: gallery.Q<TextField>(name: "coreai-gallery-search"));

            Assert.IsTrue(condition: registry.Unregister(pageId: HubControlGalleryPage.DefaultPageId));
            Assert.IsFalse(condition: registry.TryGet(pageId: HubControlGalleryPage.DefaultPageId, factory: out _));
        }

        private static bool Has(VisualElement root, Type kind, bool enabled)
        {
            foreach (VisualElement element in root.Query<VisualElement>().ToList())
                if (kind.IsInstanceOfType(o: element) && element.enabledSelf == enabled)
                    return true;
            return false;
        }

        [UnityTest]
        public IEnumerator ModelSettings_WheelStepOverridesTheLivePageAndResetsToTheSharedStep()
        {
            HubPageRegistry registry = new();
            registry.Register(pageId: HubSettingsPage.DefaultPageId, factory: () => new HubSettingsPage());
            using WindowHarness harness = new(registry: registry);
            harness.Window.ActivatePage(pageId: HubSettingsPage.DefaultPageId);
            yield return null;

            VisualElement pageRoot = harness.Host.rootVisualElement.Q(name: "coreai-settings-root");
            VisualElement model = pageRoot.Q(name: "coreai-settings-current");
            Assert.AreEqual(expected: "Model the chats use", actual: model.ElementAt(index: 0).Q<Label>().text);
            Assert.IsNull(anObject: model.Q<Label>(className: "coreai-hub-page-title"));
            VisualElement interfaceSettings = model.ElementAt(index: model.childCount - 1);
            Assert.AreEqual(expected: "Hub interface", actual: interfaceSettings.Q<Label>(
                className: "coreai-hub-settings-group-title").text);
            FloatField step = interfaceSettings.Q<FloatField>(name: "coreai-settings-wheel-step");
            ScrollView page = pageRoot.Q<ScrollView>();
            Assert.IsNotNull(anObject: step);
            float shared = harness.Window.MouseWheelScrollSize;
            Assert.AreEqual(expected: shared, actual: step.value);
            step.value = shared * 4;
            Assert.AreEqual(expected: shared * 4, actual: harness.Window.MouseWheelScrollSize);
            Assert.AreEqual(expected: shared * 4, actual: page.mouseWheelScrollSize);
            step.value = 0;
            Assert.AreEqual(expected: shared, actual: harness.Window.MouseWheelScrollSize);
            Assert.AreEqual(expected: shared, actual: page.mouseWheelScrollSize);
        }

        [UnityTest]
        public IEnumerator HubPopup_DismissesOnItsTriggerEscapeFocusLossAndCollapse()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(message: "Popup placement and focus need a graphics device; headless structure tests run separately.");
            HubPageRegistry registry = new();
            registry.Register(pageId: "popup-fixture", factory: () => new RecordingPage(id: "popup-fixture"));
            using WindowHarness window = new(registry: registry);
            window.Window.SetCollapsed(collapsed: false);
            VisualElement bounds = window.Window.PopupBounds;
            DropdownField first = new(choices: new List<string> { "A", "B" }, defaultIndex: 0);
            DropdownField second = new(choices: new List<string> { "C", "D" }, defaultIndex: 0);
            bounds.Add(child: first);
            bounds.Add(child: second);
            yield return null;

            Submit(control: first);
            yield return null;
            Assert.IsNotNull(anObject: bounds.Q(name: "coreai-anchored-menu"));
            using (PointerDownEvent down = PointerDownEvent.GetPooled(systemEvent: new Event { type = EventType.MouseDown, button = 0 }))
            {
                down.target = first;
                first.SendEvent(e: down);
            }
            using (PointerUpEvent up = PointerUpEvent.GetPooled(systemEvent: new Event { type = EventType.MouseUp, button = 0 }))
            {
                up.target = first;
                first.SendEvent(e: up);
            }
            Assert.IsNull(anObject: bounds.Q(name: "coreai-anchored-menu"));
            Assert.AreSame(expected: first, actual: bounds.focusController.focusedElement);

            Submit(control: first);
            yield return null;
            SendKey(target: bounds.Q(name: "coreai-anchored-menu").Q<Button>(), key: KeyCode.Escape);
            Assert.IsNull(anObject: bounds.Q(name: "coreai-anchored-menu"));
            Assert.IsFalse(condition: window.Window.IsCollapsed);
            Assert.AreSame(expected: first, actual: bounds.focusController.focusedElement);
            yield return null;
            SendKey(target: first, key: KeyCode.Escape);
            Assert.IsTrue(condition: window.Window.IsCollapsed);
            window.Window.SetCollapsed(collapsed: false);

            Submit(control: first);
            yield return null;
            second.Focus();
            Assert.IsNull(anObject: bounds.Q(name: "coreai-anchored-menu"));
            Submit(control: first);
            Submit(control: second);
            yield return null;
            Assert.AreEqual(expected: 1, actual: bounds.Query(name: "coreai-anchored-menu").ToList().Count);
            Assert.AreEqual(expected: "C", actual: bounds.Q<Label>(className: "coreai-anchored-menu-title").text);
            window.Window.SetCollapsed(collapsed: true);
            window.Window.SetCollapsed(collapsed: false);
            Assert.IsNull(anObject: bounds.Q(name: "coreai-anchored-menu"));
            Submit(control: first);
            window.Window.DisableView();
            window.Resume();
            Assert.IsNull(anObject: window.Window.PopupBounds.Q(name: "coreai-anchored-menu"));
        }

        [UnityTest]
        public IEnumerator ChatAndSettingsDropdownsLeaveRoomForDescendersAtBothWidths()
        {
            PanelHost host = ScriptableObject.CreateInstance<PanelHost>();
            try
            {
                EditorWindowTestShow.Show(window: host);
                StyleSheet hub = AssetDatabase.LoadAssetAtPath<StyleSheet>(assetPath: "Assets/CoreAIHub/Runtime/CoreAiHubUss.uss");
                StyleSheet chat = AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    assetPath: "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat.uss");
                VisualTreeAsset chatLayout = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                    assetPath: "Assets/CoreAiUnity/Runtime/Source/Features/Chat/UI/CoreAiChat.uxml");
                Assert.IsNotNull(anObject: hub);
                Assert.IsNotNull(anObject: chat);
                Assert.IsNotNull(anObject: chatLayout);

                foreach (Vector2Int viewport in new[] { new Vector2Int(x: 1280, y: 720), new Vector2Int(x: 420, y: 800) })
                {
                    VisualElement root = new();
                    root.AddToClassList(className: "coreai-hub-content");
                    root.style.width = viewport.x;
                    root.style.height = viewport.y;
                    root.styleSheets.Add(styleSheet: hub);
                    root.styleSheets.Add(styleSheet: chat);
                    host.rootVisualElement.Add(child: root);
                    chatLayout.CloneTree(target: root);
                    VisualElement chatRoot = root.Q(name: "coreai-chat-root");
                    chatRoot.EnableInClassList(className: "coreai-mobile", enable: viewport.x == 420);
                    VisualElement header = chatRoot.Q(name: "coreai-chat-header");
                    header.AddToClassList(className: "coreai-chat-header--with-api");
                    Label title = header.Q<Label>(name: "coreai-chat-header-title");
                    title.text = "AI Chat";
                    string[] roles = { BuiltInAgentRoleIds.Agent, "FieldGuide" };
                    DropdownField role = new()
                    {
                        choices = new List<string>(collection: roles),
                        value = BuiltInAgentRoleIds.Agent
                    };
                    role.AddToClassList(className: "coreai-chat-agent-dropdown");
                    header.Insert(index: 2, element: role);
                    const string longRoute = "Agent · 127.0.0.1:1234 - swift-1.5-abliterated-iq3_xxs-long-endpoint-name";
                    Button route = new() { text = longRoute, tooltip = longRoute };
                    route.AddToClassList(className: "coreai-chat-api-toggle");
                    header.Insert(index: 3, element: route);
                    Button clear = header.Q<Button>(name: "coreai-chat-clear");
                    Button collapse = header.Q<Button>(name: "coreai-chat-collapse");
                    role.RegisterCallback<NavigationSubmitEvent>(evt => CoreAiPopupMenu.OpenDropdown(evt: evt, bounds: root),
                        useTrickleDown: TrickleDown.TrickleDown);
                    DropdownField endpoint = new(label: "Endpoint") { choices = new() { "Original" }, value = "Original" };
                    endpoint.AddToClassList(className: "coreai-hub-field");
                    root.Add(child: endpoint);
                    HubReasoningEffortField effort = new(label: "Thinking");
                    effort.SetValueWithoutNotify(newValue: "High");
                    root.Add(child: effort);
                    yield return null;
                    yield return null;

                    VisualElement[] controls = { title, role, route, clear, collapse };
                    for (int i = 0; i < controls.Length; i++)
                    {
                        // WHY: a batchmode editor has no graphics device, so the layout pass leaves worldBound NaN.
                        // The neighbouring resolved-style fixtures are already gated for headless runs; this one
                        // measures real geometry, so ONLY a NaN measurement is ignored - a zero, overlapping or
                        // otherwise wrong layout still fails the assertions below.
                        if (float.IsNaN(f: controls[i].worldBound.width))
                            Assert.Ignore(message: "Resolved layout is unavailable without a graphics device at " + viewport);
                        Assert.Greater(arg1: controls[i].worldBound.width, arg2: 0, message: controls[i].name + " at " + viewport);
                        if (i > 0) Assert.LessOrEqual(arg1: controls[i - 1].worldBound.xMax, arg2: controls[i].worldBound.xMin,
                            message: "Chat header controls overlap at " + viewport);
                    }
                    Assert.LessOrEqual(arg1: collapse.worldBound.xMax, arg2: header.worldBound.xMax);
                    Assert.LessOrEqual(arg1: role.Q(className: "unity-base-popup-field__input").worldBound.xMax,
                        arg2: route.worldBound.xMin);
                    Assert.AreEqual(expected: TextOverflow.Ellipsis, actual: route.resolvedStyle.textOverflow);
                    Assert.Less(arg1: route.contentRect.width, arg2: TextWidth(text: route, value: longRoute));
                    TextElement roleText = role.Q<TextElement>(className: "unity-base-popup-field__text");
                    VisualElement arrow = role.Q(className: "unity-base-popup-field__arrow");
                    Assert.AreEqual(expected: TextOverflow.Ellipsis, actual: roleText.resolvedStyle.textOverflow);
                    Assert.AreEqual(expected: WhiteSpace.NoWrap, actual: roleText.resolvedStyle.whiteSpace);
                    Assert.AreEqual(expected: TextAnchor.MiddleCenter, actual: roleText.resolvedStyle.unityTextAlign);
                    Assert.AreEqual(expected: TextAnchor.MiddleCenter, actual: route.resolvedStyle.unityTextAlign);
                    Assert.AreEqual(expected: route.resolvedStyle.fontSize, actual: roleText.resolvedStyle.fontSize);
                    Assert.AreEqual(expected: route.resolvedStyle.unityFontStyleAndWeight, actual: roleText.resolvedStyle.unityFontStyleAndWeight);
                    VisualElement roleInput = role.Q(className: "unity-base-popup-field__input");
                    Assert.AreEqual(expected: roleInput.worldBound.center.y, actual: roleText.worldBound.center.y, delta: 1f);
                    Assert.Greater(arg1: roleText.worldBound.xMin, arg2: roleInput.worldBound.xMin + 4);
                    Assert.LessOrEqual(arg1: roleText.worldBound.xMax, arg2: arrow.worldBound.xMin);
                    foreach (string roleId in roles)
                    {
                        role.SetValueWithoutNotify(newValue: roleId);
                        Assert.AreEqual(expected: roleId, actual: roleText.text);
                        float width = TextWidth(text: roleText, value: roleId);
                        Assert.Greater(arg1: width, arg2: 0, message: "Role text measurement must use the resolved font.");
                        Assert.GreaterOrEqual(arg1: roleText.contentRect.width, arg2: width, message: roleId + " at " + viewport);
                    }
                    Submit(control: role);
                    yield return null;
                    yield return null;
                    VerifyPopup(bounds: root, expectedRows: roles.Length);
                    CoreAiPopupMenu.CloseWithin(bounds: root);
                    foreach (DropdownField field in new[] { role, endpoint })
                    {
                        TextElement text = field.Q<TextElement>(className: "unity-base-popup-field__text");
                        Assert.IsNotNull(anObject: text);
                        Assert.GreaterOrEqual(arg1: text.contentRect.height, arg2: text.resolvedStyle.fontSize + 4,
                            message: field.value + " at " + viewport);
                    }
                    VisualElement effortInput = effort.Q(name: "coreai-effort-value").Q(className: "unity-base-text-field__input");
                    Assert.GreaterOrEqual(arg1: effortInput.contentRect.height, arg2: 20, message: "Thinking at " + viewport);
                    root.RemoveFromHierarchy();
                }
            }
            finally
            {
                EditorWindowTestShow.Close(window: host);
            }
        }

        private static float TextWidth(TextElement text, string value) => text.MeasureTextSize(textToMeasure: value,
            width: 0, widthMode: VisualElement.MeasureMode.Undefined, height: 0,
            heightMode: VisualElement.MeasureMode.Undefined).x;

        internal static void Submit(VisualElement control)
        {
            Assert.IsNotNull(anObject: control, message: "The target control must exist before sending a submit event.");
            using NavigationSubmitEvent evt = NavigationSubmitEvent.GetPooled();
            evt.target = control;
            control.SendEvent(e: evt);
        }

        internal static VisualElement VerifyPopup(VisualElement bounds, int expectedRows, float minimumWidth = 0,
            bool expectVerticalScroll = false)
        {
            VisualElement popup = bounds.Q(name: "coreai-anchored-menu");
            Assert.IsNotNull(anObject: popup);
            Assert.AreEqual(expected: 1, actual: bounds.Query(name: "coreai-anchored-menu").ToList().Count);
            Assert.IsNull(anObject: popup.Q<DropdownField>());
            Rect box = popup.worldBound;
            Rect window = bounds.worldBound;
            Assert.That(actual: box.xMin, expression: Is.GreaterThanOrEqualTo(expected: window.xMin - 1));
            Assert.That(actual: box.xMax, expression: Is.LessThanOrEqualTo(expected: window.xMax + 1));
            Assert.That(actual: box.yMin, expression: Is.GreaterThanOrEqualTo(expected: window.yMin - 1));
            Assert.That(actual: box.yMax, expression: Is.LessThanOrEqualTo(expected: window.yMax + 1));
            Assert.GreaterOrEqual(arg1: box.width, arg2: minimumWidth);
            ScrollView scroll = popup.Q<ScrollView>();
            Assert.AreEqual(expected: ScrollerVisibility.Hidden, actual: scroll.horizontalScrollerVisibility);
            Assert.AreEqual(expected: DisplayStyle.None, actual: scroll.horizontalScroller.resolvedStyle.display);
            Assert.AreEqual(expected: expectVerticalScroll ? DisplayStyle.Flex : DisplayStyle.None,
                actual: scroll.verticalScroller.resolvedStyle.display);
            Assert.LessOrEqual(arg1: scroll.contentContainer.worldBound.width, arg2: scroll.contentViewport.worldBound.width + 1);
            List<Button> rows = popup.Query<Button>(className: "coreai-anchored-menu-row").ToList();
            Assert.AreEqual(expected: expectedRows, actual: rows.Count);
            float widest = 0;
            foreach (Button row in rows)
            {
                Label text = row.Q<Label>(className: "coreai-anchored-menu-title");
                Assert.IsNotEmpty(aString: text.text);
                Assert.AreEqual(expected: WhiteSpace.NoWrap, actual: text.resolvedStyle.whiteSpace);
                Assert.GreaterOrEqual(arg1: row.worldBound.width, arg2: Mathf.Min(a: minimumWidth, b: box.width) - 20);
                widest = Mathf.Max(a: widest, b: TextWidth(text: text, value: text.text));
            }
            Assert.GreaterOrEqual(arg1: box.width + 1, arg2: Mathf.Min(a: widest, b: bounds.contentRect.width));

            return popup;
        }

        [UnityTest]
        public IEnumerator ControlGallery_AttachedWithHubStyles_KeepsLabelsLightAndTheNarrowColumnInside()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(message: "Resolved styles need an attached panel and a graphics device.");
            PanelHost host = ScriptableObject.CreateInstance<PanelHost>();
            try
            {
                EditorWindowTestShow.Show(window: host);
                StyleSheet hubStyles =
                    AssetDatabase.LoadAssetAtPath<StyleSheet>(assetPath: "Assets/CoreAIHub/Runtime/CoreAiHubUss.uss");
                Assert.IsNotNull(anObject: hubStyles);
                VisualElement hubRoot = new();
                hubRoot.AddToClassList(className: "coreai-hub-root");
                hubRoot.style.position = Position.Relative;
                hubRoot.style.width = 720;
                hubRoot.style.height = 720;
                hubRoot.styleSheets.Add(styleSheet: hubStyles);
                VisualElement content = new();
                content.AddToClassList(className: "coreai-hub-content");
                content.style.flexGrow = 1;
                hubRoot.Add(child: content);
                ScrollView gallery = (ScrollView)new HubControlGalleryPage().CreatePageContent();
                content.Add(child: gallery);
                host.rootVisualElement.Add(child: hubRoot);
                yield return null;
                yield return null;

                ScrollView both = gallery.Q<ScrollView>(name: "coreai-gallery-scroll");
                foreach (Scroller scroller in new[] { both.horizontalScroller, both.verticalScroller })
                {
                    VisualElement scrollbarTrack = scroller.Q(className: "unity-base-slider__tracker");
                    VisualElement thumb = scroller.Q(className: "unity-base-slider__dragger");
                    Assert.Less(arg1: scrollbarTrack.resolvedStyle.backgroundColor.grayscale, arg2: 0.2f);
                    Assert.Greater(arg1: thumb.resolvedStyle.backgroundColor.g, arg2: 0.45f);
                    Assert.AreEqual(expected: DisplayStyle.None,
                        actual: scroller.Q(className: "unity-scroller__low-button").resolvedStyle.display);
                    Assert.AreEqual(expected: DisplayStyle.None,
                        actual: scroller.Q(className: "unity-scroller__high-button").resolvedStyle.display);
                }

                foreach (string section in new[] { "coreai-gallery-normal", "coreai-gallery-disabled" })
                foreach (Label label in gallery.Q(name: section).Query<Label>(className: "unity-base-field__label")
                             .ToList())
                    Assert.Greater(arg1: label.resolvedStyle.color.grayscale, arg2: 0.45f,
                        message: "Readable label on the dark Hub: " + label.text + " in " + section);
                VisualElement track = gallery.Q(name: "coreai-gallery-toggle-off").Q(className: "unity-toggle__input");
                Assert.Less(arg1: track.resolvedStyle.backgroundColor.grayscale, arg2: 0.3f,
                    message: "An off switch is a dark track with a light border, not a white box.");
                foreach (string name in new[]
                         {
                             "coreai-gallery-toggle-off", "coreai-gallery-toggle-on", "coreai-gallery-toggle-disabled-off",
                             "coreai-gallery-toggle-disabled-on", "coreai-gallery-toggle-focused", "coreai-gallery-toggle-long"
                         })
                {
                    VisualElement input = gallery.Q(name: name).Q(className: "unity-toggle__input");
                    VisualElement knob = input.Q(className: "unity-toggle__checkmark");
                    Assert.AreEqual(expected: 36f, actual: input.layout.width, delta: 0.5f,
                        message: "A switch keeps its size whatever the row: " + name);
                    Assert.AreEqual(expected: 20f, actual: input.layout.height, delta: 0.5f, message: name);
                    Assert.AreEqual(expected: 14f, actual: knob.layout.width, delta: 0.5f, message: "Knob of " + name);
                    Assert.AreEqual(expected: 14f, actual: knob.layout.height, delta: 0.5f, message: "Knob of " + name);
                }

                VisualElement offKnob = gallery.Q(name: "coreai-gallery-toggle-off").Q(className: "unity-toggle__checkmark");
                VisualElement onKnob = gallery.Q(name: "coreai-gallery-toggle-on").Q(className: "unity-toggle__checkmark");
                Assert.Less(arg1: offKnob.layout.x, arg2: 6f, message: "Off: the knob sits left");
                Assert.Greater(arg1: onKnob.layout.x, arg2: 14f, message: "On: the knob sits right, not only a colour");
                Assert.Greater(arg1: onKnob.resolvedStyle.backgroundColor.grayscale, arg2: 0.9f, message: "On: a white knob");
                VisualElement switchRow = gallery.Q(name: "coreai-gallery-toggle-on");
                Assert.Less(arg1: switchRow.resolvedStyle.backgroundColor.a, arg2: 0.05f,
                    message: "The row itself is never filled");
                VisualElement foldoutArrow = gallery.Q<Foldout>().Q(className: "unity-foldout__checkmark");
                Assert.AreEqual(expected: 0f, actual: foldoutArrow.resolvedStyle.borderLeftWidth,
                    message: "A foldout header keeps its arrow, not a switch knob");
                Assert.Less(arg1: foldoutArrow.resolvedStyle.backgroundColor.a, arg2: 0.05f);
                VisualElement narrow = gallery.Q(name: "coreai-gallery-narrow");
                Assert.LessOrEqual(arg1: narrow.worldBound.width, arg2: 281f);
                foreach (VisualElement child in narrow.Query<VisualElement>().ToList())
                    if (child.resolvedStyle.display == DisplayStyle.Flex && child.worldBound.width > 0)
                        Assert.LessOrEqual(arg1: child.worldBound.xMax, arg2: narrow.worldBound.xMax + 1f,
                            message: "Nothing runs past the narrow column: " + child.name + " " + child.GetType().Name);
                HubReasoningEffortField effort = narrow.Q<HubReasoningEffortField>();
                Assert.IsTrue(condition: effort.ClassListContains(cls: "coreai-effort-field--narrow"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: host);
            }
        }

        [Test]
        public void Window_DisableReenable_PreservesPageAndDraftContentUntilFinalDestruction()
        {
            HubPageRegistry registry = new();
            RecordingPage page = new(id: "draft");
            registry.Register(pageId: "draft", () => page);
            using (WindowHarness harness = new(registry: registry))
            {
                Label content = harness.Host.rootVisualElement.Q<Label>(name: "content-draft");
                content.text = "unsaved draft";
                harness.Window.DisableView();
                Assert.AreEqual(expected: 0, actual: page.Destructions);
                Assert.AreEqual(expected: 1, actual: page.Deactivations);

                harness.Resume();

                Assert.AreSame(expected: content,
                    actual: harness.Host.rootVisualElement.Q<Label>(name: "content-draft"));
                Assert.AreEqual(expected: "unsaved draft", actual: content.text);
                Assert.AreEqual(expected: 1, actual: page.Builds);
                Assert.AreEqual(expected: 2, actual: page.Activations);
            }

            Assert.AreEqual(expected: 1, actual: page.Destructions);
        }

        [UnityTest]
        public IEnumerator Window_EscapeOptOut_DoesNotCollapseAndKeepsFocus()
        {
            HubPageRegistry registry = new();
            registry.Register(pageId: "first", () => new RecordingPage(id: "first"), order: 0);
            using (WindowHarness harness = new(registry: registry))
            {
                VisualElement root = harness.Host.rootVisualElement;
                Button tab = root.Q<Button>(name: "coreai-hub-tab-first");
                Assert.IsNotNull(anObject: tab);
                tab.Focus();
                FieldInfo escapeField = typeof(CoreAiHubWindow).GetField(
                    name: "escapeCollapses", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(anObject: escapeField);
                escapeField.SetValue(obj: harness.Window, value: false);

                Assert.IsFalse(condition: Get<bool>(target: harness.Window, name: "_collapsed"));
                Focusable focusedBefore = root.focusController.focusedElement;
                SendKey(target: tab, key: KeyCode.Escape);

                Assert.IsFalse(condition: Get<bool>(target: harness.Window, name: "_collapsed"),
                    message: "escapeCollapses=false must not collapse the Hub.");
                Assert.AreSame(expected: focusedBefore, actual: root.focusController.focusedElement,
                    message: "Escape must remain available to the focused element.");
                yield return null;
            }
        }

        /// <summary>
        /// PR-09-002 through the real root KeyDown handler: an Escape the Hub does not handle must keep
        /// bubbling to the host, and an Escape that collapses the Hub must stop there.
        /// <para>
        /// WHY an ancestor observer rather than the handler's return value: the original defect consumed
        /// Escape in <c>OnRootKeyDown</c> even when nothing handled it, and a test of the private handler's
        /// result stays green if the consume moves back into the event callback.
        /// </para>
        /// </summary>
        [Test]
        public void Window_RootKeyDown_ConsumesEscapeOnlyWhenTheHubHandlesIt(
            [Values(arg1: false, arg2: true)]
            bool collapses)
        {
            HubPageRegistry registry = new();
            registry.Register(pageId: "first", () => new RecordingPage(id: "first"), order: 0);
            using (WindowHarness harness = new(registry: registry))
            {
                VisualElement host = harness.Host.rootVisualElement;
                Button tab = host.Q<Button>(name: "coreai-hub-tab-first");
                Assert.IsNotNull(anObject: tab);
                tab.Focus();
                Set(target: harness.Window, name: "escapeCollapses", value: collapses);
                int bubbledToHost = 0;
                EventCallback<KeyDownEvent> observer = evt =>
                {
                    if (evt.keyCode == KeyCode.Escape) bubbledToHost++;
                };
                host.RegisterCallback(callback: observer);
                try
                {
                    SendKey(target: tab, key: KeyCode.Escape);
                }
                finally
                {
                    host.UnregisterCallback(callback: observer);
                }

                Assert.AreEqual(expected: collapses, actual: Get<bool>(target: harness.Window, name: "_collapsed"));
                Assert.AreEqual(expected: collapses ? 0 : 1, actual: bubbledToHost,
                    message: collapses
                        ? "An Escape that collapsed the Hub is handled and must not reach the host as well."
                        : "An Escape the Hub did not handle must stay available to the host and focused UI.");
            }
        }

        [UnityTest]
        public IEnumerator Window_RegistrySwapWithSameId_FencesAlreadyQueuedOldNotification()
        {
            HubPageRegistry first = new();
            HubPageRegistry second = new();
            RecordingPage oldPage = new(id: "shared");
            RecordingPage newPage = new(id: "shared");
            first.Register(pageId: "shared", () => oldPage);
            second.Register(pageId: "shared", () => newPage);
            using (WindowHarness harness = new(registry: first))
            {
                first.Register(pageId: "shared", () => new RecordingPage(id: "shared"));
                harness.Window.Registry = second;
                yield return null;
                yield return null;

                Assert.AreEqual(expected: 1, actual: oldPage.Deactivations);
                Assert.AreEqual(expected: 1, actual: oldPage.Destructions);
                Assert.AreEqual(expected: 1, actual: newPage.Builds);
                Assert.AreEqual(expected: 1, actual: newPage.Activations);
                Assert.AreEqual(expected: 0, actual: newPage.Destructions,
                    message: "A notification queued by the old registry must not destroy its replacement.");
                Assert.AreEqual(expected: "shared", actual: harness.Window.ActivePageId);
            }
        }

        [UnityTest]
        public IEnumerator Window_KeyboardMovesTabs_AndEscapeThenSubmitReopensWithRestoredFocus()
        {
            HubPageRegistry registry = new();
            registry.Register(pageId: "first", () => new RecordingPage(id: "first"), order: 0);
            registry.Register(pageId: "second", () => new RecordingPage(id: "second"), order: 1);
            using (WindowHarness harness = new(registry: registry))
            {
                VisualElement root = harness.Host.rootVisualElement;
                Button first = root.Q<Button>(name: "coreai-hub-tab-first");
                Button second = root.Q<Button>(name: "coreai-hub-tab-second");
                Assert.IsTrue(condition: first.focusable);
                first.Focus();
                SendKey(target: first, key: KeyCode.RightArrow);
                Assert.AreEqual(expected: "second", actual: harness.Window.ActivePageId);
                Assert.AreSame(expected: second, actual: root.focusController.focusedElement);

                SendKey(target: second, key: KeyCode.Escape);
                Button toggle = root.Q<Button>(name: "coreai-hub-collapse");
                Assert.IsTrue(condition: Get<bool>(target: harness.Window, name: "_collapsed"));
                Assert.IsTrue(condition: toggle.focusable);
                Assert.AreEqual(expected: "Expand CoreAI Hub", actual: toggle.tooltip);
                Assert.AreSame(expected: toggle, actual: root.focusController.focusedElement);
                using (NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled())
                {
                    toggle.SendEvent(e: submit);
                }

                yield return null;
                Assert.IsFalse(condition: Get<bool>(target: harness.Window, name: "_collapsed"));
                Assert.AreSame(expected: second, actual: root.focusController.focusedElement);
                Assert.AreEqual(expected: "Collapse CoreAI Hub", actual: toggle.tooltip);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void WorldPage_LegacyManager_CannotPromoteGlobalArmingToAnOperationReceipt(bool reset)
        {
            LegacyManager manager = new();
            WorldStateHubPage page = new(manager: manager);
            VisualElement root = (VisualElement)page.CreatePageContent();
            try
            {
                Invoke(target: page, name: reset ? "OnResetClicked" : "OnSaveClicked");
                if (reset) Invoke(target: page, name: "OnConfirmResetClicked");
                Assert.AreEqual(expected: 1, actual: manager.WriteCalls);
                Assert.AreEqual(expected: 0, actual: manager.ConfirmationCalls);
                StringAssert.Contains(expected: "unconfirmed",
                    actual: root.Q<Label>(name: "coreai-hub-worldstate-durability").text);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [TestCase(arg1: WorldStateWriteStatus.Failed, arg2: true, arg3: "unconfirmed")]
        [TestCase(arg1: WorldStateWriteStatus.Cancelled, arg2: true, arg3: "cancelled")]
        [TestCase(arg1: WorldStateWriteStatus.Unsupported, arg2: true, arg3: "unconfirmed")]
        [TestCase(arg1: WorldStateWriteStatus.Succeeded, arg2: false, arg3: "NOT armed")]
        [TestCase(arg1: WorldStateWriteStatus.Succeeded, arg2: true, arg3: "Browser completion is not confirmed")]
        public void WorldPage_UsesThisOperationsReceipt_WithoutClaimingBrowserCommit(
            WorldStateWriteStatus status, bool armed, string expected)
        {
            ReceiptManager manager = new()
            {
                Result = new WorldStateWriteResult(status: status, persistenceArmed: armed, error: "test receipt")
            };
            WorldStateHubPage page = new(manager: manager);
            VisualElement root = (VisualElement)page.CreatePageContent();
            try
            {
                Invoke(target: page, name: "OnSaveClicked");
                string text = root.Q<Label>(name: "coreai-hub-worldstate-durability").text;
                StringAssert.Contains(expected: expected, actual: text);
                StringAssert.DoesNotContain(expected: "survives a reload", actual: text);
                Assert.AreEqual(expected: 1, actual: manager.ReceiptCalls);
                Assert.AreEqual(expected: 0, actual: manager.WriteCalls);
                Assert.AreEqual(expected: 0, actual: manager.ConfirmationCalls);
                Assert.IsTrue(condition: root.Q<Button>(name: "coreai-hub-worldstate-save").enabledSelf);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [Test]
        public void WorldPage_LocalExceptionOrCancellation_RemainsRetryableAndNeverCallsGlobalArming()
        {
            ReceiptManager manager = new() { Failure = new InvalidOperationException(message: "write refused") };
            WorldStateHubPage page = new(manager: manager);
            VisualElement root = (VisualElement)page.CreatePageContent();
            try
            {
                Invoke(target: page, name: "OnResetClicked");
                Invoke(target: page, name: "OnConfirmResetClicked");
                StringAssert.Contains(expected: "write refused",
                    actual: root.Q<Label>(name: "coreai-hub-worldstate-durability").text);
                manager.Failure = new OperationCanceledException();
                Invoke(target: page, name: "OnSaveClicked");
                StringAssert.Contains(expected: "cancelled",
                    actual: root.Q<Label>(name: "coreai-hub-worldstate-durability").text);
                manager.Failure = null;
                manager.Result =
                    new WorldStateWriteResult(status: WorldStateWriteStatus.Succeeded, persistenceArmed: true);
                Invoke(target: page, name: "OnSaveClicked");
                Assert.AreEqual(expected: WorldStateHubPage.FlushConfirmedText,
                    actual: root.Q<Label>(name: "coreai-hub-worldstate-durability").text);
                Assert.AreEqual(expected: 0, actual: manager.ConfirmationCalls);
            }
            finally
            {
                page.OnDestroyed();
            }
        }

        [TestCase(arg1: null, arg2: "Assets/CoreAIHub/Runtime/CoreAiHub.uxml")]
        [TestCase(arg1: "Packages/com.neoxider.coreaihub",
            arg2: "Packages/com.neoxider.coreaihub/Runtime/CoreAiHub.uxml")]
        public void Setup_ResourceResolutionSupportsSourceAndInstalledUpmPaths(string packagePath, string expected)
        {
            Type menu = Type.GetType(typeName: "CoreAI.Hub.UI.Editor.CoreAiHubSetupMenu, CoreAI.Hub.UI.Editor",
                throwOnError: true);
            MethodInfo resolve = menu.GetMethod(name: "ResolveSourcePath",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            Assert.AreEqual(expected: expected, actual: resolve.Invoke(obj: null, parameters: new object[]
            {
                packagePath, "Assets/CoreAIHub", "Runtime/CoreAiHub.uxml"
            }));
        }

        [Test]
        public void Setup_BuildHub_ComposesTheCoreRuntimeComponents()
        {
            Type menu = Type.GetType(typeName: "CoreAI.Hub.UI.Editor.CoreAiHubSetupMenu, CoreAI.Hub.UI.Editor",
                throwOnError: true);
            MethodInfo build =
                menu.GetMethod(name: "BuildHub", bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: build, message: "BuildHub");

            GameObject authored = (GameObject)build.Invoke(obj: null, parameters: null);
            try
            {
                Assert.IsNotNull(anObject: authored.GetComponent<PanelRenderer>(), message: "PanelRenderer");
                Assert.IsNotNull(anObject: authored.GetComponent<CoreAiHubWindow>(), message: "CoreAiHubWindow");
                Assert.IsNotNull(anObject: authored.GetComponent<CoreAiHubDemo>(), message: "CoreAiHubDemo");
                Type worldBinder = Type.GetType(typeName: "CoreAI.Ai.Hub.WorldStateHubBinder, CoreAI.Mods.Hub",
                    throwOnError: false);
                if (worldBinder != null)
                {
                    Assert.IsNull(anObject: authored.GetComponent(type: worldBinder));
                    GameObject shipped = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath: "Assets/CoreAIHub/Runtime/CoreAiHub.prefab");
                    Assert.IsNotNull(anObject: shipped);
                    Assert.IsNull(anObject: shipped.GetComponent(type: worldBinder));
                    UnityEngine.SceneManagement.Scene fullAccess = UnityEditor.SceneManagement.EditorSceneManager.OpenPreviewScene(
                        scenePath: "Assets/CoreAI.Demos/FullAccess/FullAccessDemo.unity");
                    try
                    {
                        Assert.IsTrue(condition: fullAccess.IsValid());
                        Assert.IsFalse(condition: fullAccess.GetRootGameObjects().Any(predicate: root =>
                            root.GetComponentInChildren(type: worldBinder, includeInactive: true) != null));
                    }
                    finally
                    {
                        UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene: fullAccess);
                    }
                }

                HubPageRegistry pages = new();
                HubBuiltInPages.RegisterAll(registry: pages);
                CollectionAssert.AreEqual(expected: new[] { HubBuiltInPages.ChatPageId, HubBuiltInPages.SettingsPageId,
                    HubBuiltInPages.GraphicsPageId, HubBuiltInPages.StatisticsPageId },
                    actual: pages.List().Select(entry => entry.pageId));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: authored);
            }
        }

        private class LegacyManager : IWorldStateManager
        {
            public int WriteCalls { get; private set; }
            public int ConfirmationCalls { get; private set; }
            public bool HasSavedState => false;
            public bool WorldRestoreCompleted => true;

            public event Action StateReset
            {
                add { }
                remove { }
            }

            public event Action RestoreCompleted
            {
                add { }
                remove { }
            }

            public void Save()
            {
                WriteCalls++;
            }

            public void Reset()
            {
                WriteCalls++;
            }

            public bool TryLoad(string sceneName = null)
            {
                return false;
            }

            public void StartAutoSave(float intervalSeconds)
            {
            }

            public void ConfirmDurability(Action<bool> onConfirmed)
            {
                ConfirmationCalls++;
                onConfirmed(obj: true);
            }
        }

        private sealed class ReceiptManager : LegacyManager, IWorldStateWriteResults
        {
            public WorldStateWriteResult Result { get; set; }
            public Exception Failure { get; set; }
            public int ReceiptCalls { get; private set; }

            public WorldStateWriteResult SaveWithResult()
            {
                return WriteReceipt();
            }

            public WorldStateWriteResult ResetWithResult()
            {
                return WriteReceipt();
            }

            private WorldStateWriteResult WriteReceipt()
            {
                ReceiptCalls++;
                if (Failure != null) throw Failure;

                return Result;
            }
        }

        private static void SendKey(VisualElement target, KeyCode key)
        {
            using (KeyDownEvent input =
                   KeyDownEvent.GetPooled(systemEvent: new Event { type = EventType.KeyDown, keyCode = key }))
            {
                target.SendEvent(e: input);
            }
        }

        private static void Set(object target, string name, object value)
        {
            FieldInfo field = typeof(CoreAiHubWindow).GetField(name: name,
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: name);
            field.SetValue(obj: target, value: value);
        }

        private static T Get<T>(object target, string name)
        {
            return (T)typeof(CoreAiHubWindow)
                .GetField(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(obj: target);
        }

        private static void Invoke(object target, string name, params object[] arguments)
        {
            Type owner = target is CoreAiHubWindow ? typeof(CoreAiHubWindow) : target.GetType();
            MethodInfo method =
                owner.GetMethod(name: name, bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: method, message: name);
            method.Invoke(obj: target, parameters: arguments);
        }
    }
}
