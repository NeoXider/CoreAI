using System.Collections;
using CoreAI.Hub.UI;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    public sealed class HubReasoningEffortFieldEditModeTests
    {
        [Test]
        public void Modes_KeepOffDistinctAndRestoreWithoutNotifications()
        {
            HubReasoningEffortField field = new(label: "Thinking");
            CollectionAssert.AreEqual(expected: new[] { "None", "Low", "Medium", "High", "XHigh", "Max" },
                actual: field.ModeNames);
            Assert.AreEqual(expected: "Medium", actual: field.value);
            TextField visibleMode = field.Q<TextField>(name: "coreai-effort-value");
            string[] displayModes = { "Off", "Low", "Medium", "High", "Extra high", "Max" };
            int changes = 0;
            field.RegisterValueChangedCallback(_ => changes++);
            for (int index = 0; index < field.ModeNames.Count; index++)
            {
                string mode = field.ModeNames[index: index];
                field.SetValueWithoutNotify(newValue: mode);
                Assert.AreEqual(expected: mode, actual: field.value);
                Assert.AreEqual(expected: displayModes[index], actual: visibleMode.text);
                Assert.IsTrue(condition: field.Q(name: "coreai-effort-" + mode.ToLowerInvariant())
                    .ClassListContains(cls: "coreai-effort-selected"));
                for (int other = 0; other < field.ModeNames.Count; other++)
                {
                    Label mark = field.Q<Label>(name: "coreai-effort-mark-" +
                                                      field.ModeNames[index: other].ToLowerInvariant());
                    Assert.AreEqual(expected: displayModes[other], actual: mark.text,
                        message: "Each tick is named the way the player reads it.");
                    Assert.AreEqual(expected: other == index,
                        actual: mark.ClassListContains(cls: "coreai-effort-mark--selected"));
                }
            }

            Assert.AreEqual(expected: 6, actual: field.Q(name: "coreai-effort-marks").childCount,
                message: "One marked track: six names under six ticks.");

            field.SetValueWithoutNotify(newValue: "Default");
            Assert.AreEqual(expected: "Default", actual: field.value,
                message: "Restoration must preserve the serialized inheritance sentinel.");
            Assert.AreEqual(expected: "Medium", actual: visibleMode.text);
            Assert.IsTrue(condition: field.Q(name: "coreai-effort-medium")
                .ClassListContains(cls: "coreai-effort-selected"));
            field.SetValueWithoutNotify(newValue: "Minimal");
            Assert.AreEqual(expected: "Minimal", actual: field.value,
                message: "A previously saved wire setting survives a visual restore.");
            Assert.AreEqual(expected: "Low", actual: visibleMode.text);
            field.SetInheritedValueWithoutNotify(effectiveMode: "Minimal");
            Assert.AreEqual(expected: "Default", actual: field.value);
            Assert.AreEqual(expected: "Low", actual: visibleMode.text);
            Assert.IsNull(anObject: field.Q(name: "coreai-effort-minimal"));
            Assert.AreEqual(expected: 0, actual: changes);
            Assert.IsNull(anObject: field.Q<DropdownField>());
            Assert.IsNull(anObject: field.Q<Button>(), message: "The native track provides a single keyboard stop.");
            Assert.IsTrue(condition: field.Q<SliderInt>().fill);
        }

        [UnityTest]
        public IEnumerator AttachedPanel_ClickDragKeyboardDisabledAndNarrowLayout()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(
                    message:
                    "This fixture requires a native UI panel and graphics; source compilation is not UI verification.");
            PanelSettings settings = ScriptableObject.CreateInstance<PanelSettings>();
            GameObject host = new(name: "Effort slider test");
            host.SetActive(value: false);
            UIDocument document = host.AddComponent<UIDocument>();
            document.panelSettings = settings;
            host.SetActive(value: true);
            HubReasoningEffortField field = new(label: "Thinking");
            field.style.width = 240;
            StyleSheet hubStyles =
                AssetDatabase.LoadAssetAtPath<StyleSheet>(assetPath: "Assets/CoreAIHub/Runtime/CoreAiHubUss.uss");
            Assert.IsNotNull(anObject: hubStyles);
            field.styleSheets.Add(styleSheet: hubStyles);
            document.rootVisualElement.Add(child: field);
            try
            {
                yield return null;
                yield return null;
                Assert.IsNotNull(anObject: field.panel);
                Assert.Greater(arg1: field.worldBound.width, arg2: 0);
                int changes = 0;
                field.RegisterValueChangedCallback(_ => changes++);
                SliderInt slider = field.Q<SliderInt>();
                Assert.IsTrue(condition: slider.canGrabFocus,
                    message: "The native slider must remain focusable inside its composite field.");
                VisualElement track = slider.Q(name: "unity-drag-container");
                VisualElement off = field.Q(name: "coreai-effort-none");
                Pointer(target: track, type: EventType.MouseDown, position: off.worldBound.center);
                Pointer(target: track, type: EventType.MouseUp, position: off.worldBound.center);
                Assert.AreEqual(expected: "None", actual: field.value);
                Assert.AreEqual(expected: 1, actual: changes,
                    message: "A track click must emit one semantic change, without label text events.");
                Key(target: slider, key: KeyCode.RightArrow);
                Assert.AreEqual(expected: "Low", actual: field.value);
                Key(target: slider, key: KeyCode.End);
                Assert.AreEqual(expected: "Max", actual: field.value);
                Key(target: slider, key: KeyCode.LeftArrow);
                Assert.AreEqual(expected: "XHigh", actual: field.value);
                Key(target: slider, key: KeyCode.Home);
                Assert.AreEqual(expected: "None", actual: field.value);
                TextField effortText = field.Q<TextField>(name: "coreai-effort-value");
                effortText.value = "mEdIuM";
                Assert.AreEqual(expected: "Medium", actual: field.value);
                Assert.AreEqual(expected: 2, actual: slider.value);
                effortText.value = "unknown";
                Assert.AreEqual(expected: "Medium", actual: effortText.value);
                Key(target: slider, key: KeyCode.Home);
                VisualElement dragger = slider.Q(name: "unity-dragger");
                yield return null;
                Vector2 start = dragger.worldBound.center;
                Vector2 end = new(x: track.worldBound.xMax, y: start.y);
                Pointer(target: dragger, type: EventType.MouseDown, position: start);
                Pointer(target: dragger, type: EventType.MouseDrag, position: end);
                Pointer(target: dragger, type: EventType.MouseUp, position: end);
                Assert.AreEqual(expected: "Max", actual: field.value,
                    message: "Dragging the native slider to its right edge must select Max.");
                int beforeRestore = changes;
                field.SetValueWithoutNotify(newValue: "Medium");
                Assert.AreEqual(expected: beforeRestore, actual: changes);
                field.SetEnabled(value: false);
                Key(target: slider, key: KeyCode.End);
                VisualElement max = field.Q(name: "coreai-effort-max");
                Pointer(target: track, type: EventType.MouseDown, position: max.worldBound.center);
                Pointer(target: track, type: EventType.MouseUp, position: max.worldBound.center);
                Assert.AreEqual(expected: "Medium", actual: field.value);
                Assert.AreEqual(expected: beforeRestore, actual: changes);
                field.SetEnabled(value: true);
                slider.Focus();
                yield return null;
                Key(target: slider, key: KeyCode.End);
                Assert.AreEqual(expected: "Max", actual: field.value);
                foreach (VisualElement dot in field.Q(name: "coreai-effort-modes").Children())
                {
                    Assert.Greater(arg1: dot.worldBound.width, arg2: 0);
                    Assert.GreaterOrEqual(arg1: dot.worldBound.xMin, arg2: field.worldBound.xMin - 1);
                    Assert.LessOrEqual(arg1: dot.worldBound.xMax, arg2: field.worldBound.xMax + 1);
                    Assert.AreEqual(expected: PickingMode.Ignore, actual: dot.pickingMode);
                }
            }
            finally
            {
                Object.DestroyImmediate(obj: host);
                Object.DestroyImmediate(obj: settings);
            }
        }

        private static void Key(VisualElement target, KeyCode key)
        {
            using KeyDownEvent input =
                KeyDownEvent.GetPooled(systemEvent: new Event { type = EventType.KeyDown, keyCode = key });
            target.SendEvent(e: input);
        }

        private static void Pointer(VisualElement target, EventType type, Vector2 position)
        {
            Event source = new() { type = type, mousePosition = position, button = 0 };
            if (type == EventType.MouseDown)
            {
                using PointerDownEvent input = PointerDownEvent.GetPooled(systemEvent: source);
                target.SendEvent(e: input);
            }
            else if (type == EventType.MouseUp)
            {
                using PointerUpEvent input = PointerUpEvent.GetPooled(systemEvent: source);
                target.SendEvent(e: input);
            }
            else
            {
                using PointerMoveEvent input = PointerMoveEvent.GetPooled(systemEvent: source);
                target.SendEvent(e: input);
            }
        }
    }
}
