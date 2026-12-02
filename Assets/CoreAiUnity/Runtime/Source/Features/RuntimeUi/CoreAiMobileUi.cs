using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.UIElements;

namespace CoreAI.RuntimeUi
{
    /// <summary>Mobile UI capability and screen-to-panel conversion for toolkit surfaces.</summary>
    public static class CoreAiMobileUi
    {
        /// <summary>Marks a pickable element that observes pointer input without owning the hit.</summary>
        public const string PointerPassThroughClass = "coreai-pointer-pass-through";
        private static readonly List<VisualElement> PointerCandidates = new(capacity: 16);
        private static readonly List<VisualElement> TouchSurfaces = new();
        private static readonly Func<IList> ReadOverlayPanels = CreateOverlayPanelReader();
        private static readonly Comparison<RaycastResult> CompareRaycast = CreateRaycastComparer();
        private static readonly List<RaycastResult> TouchRaycasts = new(capacity: 16);
        private static EventSystem _touchEventSystem;
        private static PointerEventData _touchPointer;

        /// <summary>
        /// Lets the host decide touch for the device: true lays panels out for a phone, false for a desktop, null
        /// (the default) follows the device. Set it before panels are created (an editor's phone preview sets it before
        /// the scene loads); panels made earlier keep their scale.
        /// </summary>
        public static bool? TouchOverride { get; set; }

        public static bool TouchAvailable
        {
            get
            {
                if (TouchOverride.HasValue) return TouchOverride.Value;
#if UNITY_WEBGL && !UNITY_EDITOR
                return CoreAiWebGlTextInput.HasTouch;
#else
                return Application.isMobilePlatform || SystemInfo.deviceType == DeviceType.Handheld;
#endif
            }
        }

        /// <summary>Canvas width in CSS pixels in WebGL, otherwise the host screen width.</summary>
        public static float ViewportWidth
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                float width = CoreAiWebGlTextInput.CssWidth;
                return width > 0f ? width : Screen.width;
#else
                return Screen.width;
#endif
            }
        }

        public static void ConfigureTouchPanel(PanelSettings panel)
        {
            panel.scaleMode = PanelScaleMode.ConstantPixelSize;
            panel.scale = TouchPanelScale;
        }

        internal static float TouchPanelScale => Mathf.Max(a: 1f, b: Screen.width / Mathf.Max(a: 1f, b: ViewportWidth));

        internal static bool TryPickPointerTarget(IRuntimeUiHost host, float x, float y, out object target)
        {
            bool hit = host.TryPickPointer(x: x, y: y, target: out VisualElement visual);
            target = visual;
            return hit;
        }

        internal static bool TryPickPointerTarget(IRuntimeUiHost host, float x, float y, out object target, out object sink)
        {
            bool hit = host.TryPickPointer(x: x, y: y, target: out VisualElement visual, sink: out VisualElement sunk);
            target = visual;
            sink = sunk;
            return hit;
        }

        public static void AttachStyles(VisualElement root)
        {
            StyleSheet sheet = Resources.Load<StyleSheet>(path: "CoreAI/UI/CoreAiMobileUi");
            if (sheet != null && !root.styleSheets.Contains(styleSheet: sheet)) root.styleSheets.Add(styleSheet: sheet);
        }

        /// <summary>Registers a touch target drawn on a different panel from the game UI.</summary>
        public static void RegisterTouchSurface(VisualElement element)
        {
            if (element != null && !TouchSurfaces.Contains(item: element)) TouchSurfaces.Add(item: element);
        }

        /// <summary>Removes a touch target when its panel is retired.</summary>
        public static void UnregisterTouchSurface(VisualElement element)
        {
            if (element != null) TouchSurfaces.Remove(item: element);
        }

        private static Func<IList> CreateOverlayPanelReader()
        {
            // WHY: Unity's player event system owns the live panel ordering.
            // WHY: bind its accessor once to avoid discovery scans and reflection per sample.
            Type utility = typeof(IPanel).Assembly.GetType(name: "UnityEngine.UIElements.UIElementsRuntimeUtility");
            MethodInfo method = utility?.GetMethod(name: "GetSortedScreenOverlayPlayerPanels",
                bindingAttr: BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            return method == null ? null : (Func<IList>)Delegate.CreateDelegate(type: typeof(Func<IList>),
                method: method, throwOnBindFailure: false);
        }

        internal static bool IsUguiAt(float x, float y)
        {
            EventSystem system = EventSystem.current;
            if (system == null || !system.isActiveAndEnabled) return false;
            if (_touchEventSystem != system)
            {
                _touchEventSystem = system;
                _touchPointer = new PointerEventData(eventSystem: system);
            }
            _touchPointer.Reset();
            _touchPointer.position = new Vector2(x: x, y: Screen.height - y);
            List<BaseRaycaster> raycasters = RaycasterManager.GetRaycasters();
            for (int index = 0; index < raycasters.Count; index++)
            {
                BaseRaycaster raycaster = raycasters[index];
                if ((raycaster is not GraphicRaycaster && raycaster is not PanelRaycaster) ||
                    !raycaster.isActiveAndEnabled) continue;
                if (raycaster is GraphicRaycaster graphics &&
                    graphics.blockingObjects is GraphicRaycaster.BlockingObjects.TwoD or GraphicRaycaster.BlockingObjects.All)
                {
                    // WHY: GraphicRaycaster uses GetRayIntersectionAll for TwoD, even when no collider is hit.
                    GraphicRaycaster.BlockingObjects original = graphics.blockingObjects;
                    graphics.blockingObjects = original == GraphicRaycaster.BlockingObjects.All
                        ? GraphicRaycaster.BlockingObjects.ThreeD : GraphicRaycaster.BlockingObjects.None;
                    try
                    {
                        graphics.Raycast(eventData: _touchPointer, resultAppendList: TouchRaycasts);
                    }
                    finally
                    {
                        graphics.blockingObjects = original;
                    }
                }
                else raycaster.Raycast(eventData: _touchPointer, resultAppendList: TouchRaycasts);
            }
            int best = 0;
            if (CompareRaycast != null)
                for (int index = 1; index < TouchRaycasts.Count; index++)
                    if (CompareRaycast(x: TouchRaycasts[index], y: TouchRaycasts[best]) < 0) best = index;
            bool hit = TouchRaycasts.Count != 0 && TouchRaycasts[best].module is GraphicRaycaster;
            TouchRaycasts.Clear();
            return hit;
        }

        private static Comparison<RaycastResult> CreateRaycastComparer()
        {
            // WHY: EventSystem.RaycastAll includes allocating scene physics raycasters. UI ownership needs only graphics.
            MethodInfo method = typeof(EventSystem).GetMethod(name: "RaycastComparer",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            return method == null ? null : (Comparison<RaycastResult>)Delegate.CreateDelegate(type: typeof(Comparison<RaycastResult>),
                method: method, throwOnBindFailure: false);
        }

        /// <summary>The topmost element that owns the hit (sinks input), skipping observe-only elements above it.</summary>
        internal static VisualElement PickTouch(IPanel localPanel, VisualElement ignored, float x, float y)
        {
            PickTouch(localPanel: localPanel, ignored: ignored, x: x, y: y, sink: out VisualElement sink);
            return sink;
        }

        /// <summary>
        /// The event target under the point: the topmost observe-only element when one lies above the first element that
        /// sinks input, else that element. <paramref name="sink"/> is the sinking element, null when nothing sinks.
        /// </summary>
        internal static VisualElement PickTouch(IPanel localPanel, VisualElement ignored, float x, float y,
            out VisualElement sink)
        {
            Vector2 position = new(x: x, y: y);
            VisualElement observer = null;
            sink = null;
            IList panels = ReadOverlayPanels?.Invoke();
            if (panels != null)
            {
                for (int index = panels.Count - 1; index >= 0 && sink == null; index--)
                {
                    if (panels[index] is not IPanel panel) continue;
                    sink = PickPanel(panel: panel, position: position, ignored: ignored, observer: ref observer);
                }
            }
            for (int index = 0; index < TouchSurfaces.Count && sink == null; index++)
            {
                VisualElement surface = TouchSurfaces[index];
                IPanel panel = surface.panel;
                if (panel == null || !surface.visible || surface.resolvedStyle.display == DisplayStyle.None) continue;
                Vector2 point = RuntimePanelUtils.ScreenToPanel(panel: panel, screenPosition: position);
                if (!surface.worldBound.Contains(point: point)) continue;
                sink = PickPanel(panel: panel, position: position, ignored: ignored, observer: ref observer,
                    surface: surface);
            }
            if (sink == null && localPanel != null)
                sink = PickPanel(panel: localPanel, position: position, ignored: ignored, observer: ref observer);
            // WHY the observer stays the target: Roblox fires InputBegan and InputEnded on a GuiObject whatever its
            // Active, while Active only decides whether the input also sinks; the sink under it, its own ancestors
            // included, still marks the input processed.
            return observer ?? sink;
        }

        private static VisualElement PickPanel(IPanel panel, Vector2 position, VisualElement ignored,
            ref VisualElement observer, VisualElement surface = null)
        {
            Vector2 point = RuntimePanelUtils.ScreenToPanel(panel: panel, screenPosition: position);
            VisualElement target = panel.Pick(point);
            if (!IsPointerCandidate(element: target, panel: panel, ignored: ignored, surface: surface)) return null;
            if (!target.ClassListContains(cls: PointerPassThroughClass)) return target;
            observer ??= target;
            panel.PickAll(point: point, picked: PointerCandidates);
            VisualElement sink = null;
            foreach (VisualElement candidate in PointerCandidates)
            {
                if (!IsPointerCandidate(element: candidate, panel: panel, ignored: ignored, surface: surface) ||
                    candidate.ClassListContains(cls: PointerPassThroughClass)) continue;
                sink = candidate;
                break;
            }
            PointerCandidates.Clear();
            return sink;
        }

        private static bool IsPointerCandidate(VisualElement element, IPanel panel, VisualElement ignored, VisualElement surface) =>
            element != null && element != panel.visualTree && element != ignored &&
            (surface == null || element == surface || surface.Contains(child: element));

        public static void ApplySafeArea(VisualElement element)
        {
            VisualElement viewport = element.panel?.visualTree;
            if (viewport == null || Screen.width <= 0 || Screen.height <= 0) return;
            float scaleX = viewport.layout.width / Screen.width;
            float scaleY = viewport.layout.height / Screen.height;
            if (!(scaleX > 0) || !(scaleY > 0) || float.IsInfinity(f: scaleX) || float.IsInfinity(f: scaleY)) return;
            Rect area = Screen.safeArea;
            element.style.paddingLeft = area.xMin * scaleX;
            element.style.paddingRight = (Screen.width - area.xMax) * scaleX;
            element.style.paddingTop = (Screen.height - area.yMax) * scaleY;
            element.style.paddingBottom = area.yMin * scaleY;
        }
    }
}
