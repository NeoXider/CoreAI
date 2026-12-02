using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.UIElements;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
using System.Collections.Generic;
using AOT;
#endif

namespace CoreAI.RuntimeUi
{
    /// <summary>Uses a browser text field for the mobile WebGL keyboard while a Toolkit field has focus.</summary>
    public sealed class CoreAiWebGlTextInput : IDisposable
    {
        internal static bool CanEdit(TextField field) => field.enabledInHierarchy && !field.isReadOnly;

        internal static void ApplyDomEdit(TextField field, string text)
        {
            if (text != null && CanEdit(field: field) && field.value != text) field.value = text;
        }

        // WHY: IResolvedStyle exposes no overflow, and a USS `overflow: hidden` (scroll viewports, Hub and chat
        // panels) never reaches the inline style. The computed value is read through Toolkit's own clip test,
        // bound once so the per-tick visibility walk allocates nothing.
        private static readonly Func<VisualElement, bool> ReadShouldClip = CreateClipReader();

        internal static bool IsActuallyVisible(TextField field) => TryGetVisibleBounds(field: field, bounds: out _);

        /// <summary>The part of <paramref name="field"/> left on screen after every clipping ancestor; false when none is.</summary>
        internal static bool TryGetVisibleBounds(TextField field, out Rect bounds)
        {
            bounds = field.worldBound;
            if (field.panel == null || !ClipBounds(bounds: ref bounds, clip: field.panel.visualTree.worldBound)) return false;
            for (VisualElement element = field; element != null; element = element.parent)
            {
                if (!element.visible || element.style.display.value == DisplayStyle.None ||
                    element.resolvedStyle.display == DisplayStyle.None) return false;
                if (element != field && ClipsChildren(element: element) &&
                    !ClipBounds(bounds: ref bounds, clip: element.worldBound)) return false;
            }
            return true;
        }

        private static bool ClipsChildren(VisualElement element)
        {
            if (ReadShouldClip != null) return ReadShouldClip(arg: element);
            return element.style.overflow.value == Overflow.Hidden ||
                   element.ClassListContains(cls: ScrollView.viewportUssClassName);
        }

        private static Func<VisualElement, bool> CreateClipReader()
        {
            MethodInfo method = typeof(VisualElement).GetMethod(name: "ShouldClip",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic, binder: null, types: Type.EmptyTypes,
                modifiers: null);
            return method == null || method.ReturnType != typeof(bool) ? null
                : (Func<VisualElement, bool>)Delegate.CreateDelegate(type: typeof(Func<VisualElement, bool>),
                    method: method, throwOnBindFailure: false);
        }

        private static bool ClipBounds(ref Rect bounds, Rect clip)
        {
            float left = Mathf.Max(a: bounds.xMin, b: clip.xMin);
            float top = Mathf.Max(a: bounds.yMin, b: clip.yMin);
            float right = Mathf.Min(a: bounds.xMax, b: clip.xMax);
            float bottom = Mathf.Min(a: bounds.yMax, b: clip.yMax);
            bounds = Rect.MinMaxRect(xmin: left, ymin: top, xmax: right, ymax: bottom);
            return right > left && bottom > top;
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport(dllName: "__Internal")]
        private static extern int CoreAiMobileHasTouch();

        [DllImport(dllName: "__Internal")]
        private static extern float CoreAiMobileCanvasCssWidth();

        [DllImport(dllName: "__Internal")]
        private static extern void CoreAiMobileTextOpen(string value, bool password, bool multiline, int maxLength);

        [DllImport(dllName: "__Internal")]
        private static extern void CoreAiMobileTextPlace(float x, float y, float width, float height);

        [DllImport(dllName: "__Internal")]
        private static extern int CoreAiMobileTextPoll();

        [DllImport(dllName: "__Internal")]
        private static extern IntPtr CoreAiMobileTextRead();

        [DllImport(dllName: "__Internal")]
        private static extern void CoreAiMobileTextFree(IntPtr value);

        [DllImport(dllName: "__Internal")]
        private static extern void CoreAiMobileTextClose();

        private delegate int TouchRelease(float x, float y, int phase);

        [DllImport(dllName: "__Internal")]
        private static extern void CoreAiMobileTextWatch(TouchRelease callback);

        internal static bool HasTouch => CoreAiMobileHasTouch() != 0;
        internal static float CssWidth => CoreAiMobileCanvasCssWidth();
        private static readonly List<CoreAiWebGlTextInput> Bridges = new();
        private static readonly TouchRelease OnTrustedRelease = OpenOnTrustedRelease;
        private static TextField _trustedTouchField;
        private static CoreAiWebGlTextInput _current;
        private readonly VisualElement _root;
        private readonly Action _submit;
        private readonly Action _cancel;
        private readonly IVisualElementScheduledItem _read;
        private TextField _field;
        private Rect _lastBounds;
        private bool _previousCapture;

        private CoreAiWebGlTextInput(VisualElement root, Action submit, Action cancel)
        {
            _root = root;
            _submit = submit;
            _cancel = cancel;
            _read = root.schedule.Execute(updateEvent: Read).Every(intervalMs: 16);
            _read.Pause();
            root.RegisterCallback<FocusOutEvent>(callback: OnFocusOut);
            root.RegisterCallback<DetachFromPanelEvent>(callback: OnDetach);
            if (Bridges.Count == 0) CoreAiMobileTextWatch(callback: OnTrustedRelease);
            Bridges.Add(item: this);
        }

        public static CoreAiWebGlTextInput Attach(VisualElement root, Action submit = null, Action cancel = null)
        {
            return HasTouch ? new CoreAiWebGlTextInput(root: root, submit: submit, cancel: cancel) : null;
        }

        [MonoPInvokeCallback(typeof(TouchRelease))]
        private static int OpenOnTrustedRelease(float x, float y, int phase)
        {
            TextField down = _trustedTouchField;
            _trustedTouchField = null;
            x *= Screen.width;
            y *= Screen.height;
            if (CoreAiMobileUi.IsUguiAt(x: x, y: y)) return 0;
            VisualElement target = CoreAiMobileUi.PickTouch(localPanel: null, ignored: null, x: x, y: y);
            TextField field = null;
            for (VisualElement ancestor = target; ancestor != null; ancestor = ancestor.parent)
            {
                if (field == null && ancestor is TextField textField) field = textField;
                if (field == null) continue;
                foreach (CoreAiWebGlTextInput bridge in Bridges)
                {
                    if (bridge._root != ancestor) continue;
                    if (!CanEdit(field: field) || !IsActuallyVisible(field: field)) return 0;
                    if (phase == 0)
                    {
                        _trustedTouchField = field;
                        return 1;
                    }
                    if (!ReferenceEquals(objA: down, objB: field)) return 0;
                    field.Focus();
                    bridge.OpenFor(element: field);
                    return 1;
                }
            }
            return 0;
        }

        private void OpenFor(VisualElement element)
        {
            while (element != null && element != _root && element is not TextField) element = element.parent;
            if (element is not TextField field || !CanEdit(field: field) ||
                ReferenceEquals(objA: field, objB: _current?._field))
                return;
            _current?.Close();
            _current = this;
            _field = field;
            _lastBounds = default;
            _previousCapture = WebGLInput.captureAllKeyboardInput;
            WebGLInput.captureAllKeyboardInput = false;
            CoreAiMobileTextOpen(value: field.value ?? "", password: field.isPasswordField,
                multiline: field.multiline, maxLength: field.maxLength);
            if (TryGetVisibleBounds(field: field, bounds: out Rect bounds)) Place(field: bounds);
            _read.Resume();
        }

        private void OnFocusOut(FocusOutEvent evt)
        {
            if (_field == null || evt.relatedTarget is VisualElement next && _field.Contains(child: next)) return;
            if (evt.relatedTarget != null) Close();
        }

        private void Read()
        {
            TextField field = _field;
            if (field == null) return;
            if (!CanEdit(field: field))
            {
                Close(flush: false);
                field.Blur();
                return;
            }
            if (!TryGetVisibleBounds(field: field, bounds: out Rect bounds))
            {
                CloseOffscreen(field: field);
                return;
            }
            int state = CoreAiMobileTextPoll();
            string edit = (state & 1) != 0 ? ReadText() : null;
            if ((state & 62) != 0)
            {
                Close(flush: false);
                ApplyDomEdit(field: field, text: edit);
                if ((state & 48) != 0)
                {
                    SendKey(field: field, key: KeyCode.Tab, callback: null, shift: (state & 32) != 0);
                    return;
                }
                if ((state & 8) != 0) SendKey(field: field, key: KeyCode.Escape, callback: _cancel);
                else if ((state & 2) != 0) SendKey(field: field, key: KeyCode.Return, callback: _submit);
                field.Blur();
                return;
            }
            ApplyDomEdit(field: field, text: edit);
            if (!ReferenceEquals(objA: field, objB: _field)) return;
            if (TryGetVisibleBounds(field: field, bounds: out bounds)) Place(field: bounds);
            else CloseOffscreen(field: field);
        }

        // WHY commit, then blur: the field is still editable, so the text typed so far is kept, but the browser editor
        // must not stay over other controls for a field the player can no longer see, and the Toolkit focus would
        // otherwise keep gameplay input captured.
        private void CloseOffscreen(TextField field)
        {
            Close();
            field.Blur();
        }

        internal void CloseWhenHidden() => Close();

        private static void SendKey(TextField field, KeyCode key, Action callback, bool shift = false)
        {
            if (callback != null)
            {
                callback();
                return;
            }
            using KeyDownEvent evt = KeyDownEvent.GetPooled(systemEvent: new Event
            {
                keyCode = key, character = key == KeyCode.Tab ? '\t' : '\0', type = EventType.KeyDown,
                modifiers = shift ? EventModifiers.Shift : EventModifiers.None
            });
            evt.target = field;
            field.SendEvent(e: evt);
        }

        private static string ReadText()
        {
            IntPtr value = CoreAiMobileTextRead();
            try
            {
                return Marshal.PtrToStringUTF8(ptr: value) ?? string.Empty;
            }
            finally
            {
                CoreAiMobileTextFree(value: value);
            }
        }

        private void Place(Rect field)
        {
            Rect viewport = _field.panel.visualTree.worldBound;
            if (viewport.width <= 0f || viewport.height <= 0f || field.width <= 0f || field.height <= 0f) return;
            Rect bounds = new(x: (field.x - viewport.x) / viewport.width,
                y: (field.y - viewport.y) / viewport.height,
                width: field.width / viewport.width, height: field.height / viewport.height);
            if (_lastBounds == bounds) return;
            _lastBounds = bounds;
            CoreAiMobileTextPlace(x: bounds.x, y: bounds.y, width: bounds.width, height: bounds.height);
        }

        private void OnDetach(DetachFromPanelEvent evt) => Close();

        private void Close(bool flush = true)
        {
            if (_field == null) return;
            TextField field = _field;
            _field = null;
            _read.Pause();
            _current = null;
            string edit = flush && CanEdit(field: field) && (CoreAiMobileTextPoll() & 1) != 0 ? ReadText() : null;
            CoreAiMobileTextClose();
            WebGLInput.captureAllKeyboardInput = _previousCapture;
            ApplyDomEdit(field: field, text: edit);
        }

        public void Dispose()
        {
            Close();
            Bridges.Remove(item: this);
            if (_trustedTouchField != null && _root.Contains(child: _trustedTouchField)) _trustedTouchField = null;
            if (Bridges.Count == 0) CoreAiMobileTextWatch(callback: null);
            _root.UnregisterCallback<FocusOutEvent>(callback: OnFocusOut);
            _root.UnregisterCallback<DetachFromPanelEvent>(callback: OnDetach);
        }
#else
        public static CoreAiWebGlTextInput Attach(VisualElement root, Action submit = null, Action cancel = null) => null;
        internal void CloseWhenHidden()
        {
        }
        public void Dispose()
        {
        }
#endif
    }
}
