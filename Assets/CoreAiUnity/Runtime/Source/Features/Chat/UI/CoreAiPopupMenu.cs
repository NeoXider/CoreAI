using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.Chat
{
    /// <summary>A runtime UI Toolkit menu anchored and clamped to a host window.</summary>
    public static class CoreAiPopupMenu
    {
        private static readonly ConditionalWeakTable<DropdownField, object> PromptFields = new();
        private static readonly ConditionalWeakTable<DropdownField, object> SuppressedReleases = new();
        private static StyleSheet _style;

        /// <summary>A selectable one-line item with an optional status and check mark.</summary>
        public readonly struct Item
        {
            public Item(string label, Action select, bool selected = false, string status = "")
            {
                Label = label;
                Select = select;
                Selected = selected;
                Status = status;
            }

            public string Label { get; }
            public Action Select { get; }
            public bool Selected { get; }
            public string Status { get; }
        }

        /// <summary>Uses the first choice as the closed field's prompt, leaving it out of the menu.</summary>
        public static void UsePrompt(DropdownField field) => PromptFields.GetValue(key: field, createValueCallback: _ => new object());

        /// <summary>Intercepts native dropdown pointer down before its default menu is scheduled.</summary>
        public static void BeginDropdown(PointerDownEvent evt)
        {
            if (evt.button != 0 || DropdownAt(target: evt.target) is not DropdownField field) return;
            SuppressedReleases.Remove(key: field);
            evt.PreventDefault();
            evt.StopImmediatePropagation();
            field.Focus();
        }

        /// <summary>Opens a dropdown's items on pointer release.</summary>
        public static void OpenDropdown(PointerUpEvent evt, VisualElement bounds)
        {
            if (evt.button != 0 || DropdownAt(target: evt.target) is not DropdownField field) return;
            evt.PreventDefault();
            evt.StopImmediatePropagation();
            if (SuppressedReleases.Remove(key: field)) return;
            ShowDropdown(field: field, bounds: bounds);
        }

        /// <summary>Opens a focused dropdown's items on keyboard or gamepad submit.</summary>
        public static void OpenDropdown(NavigationSubmitEvent evt, VisualElement bounds)
        {
            if (DropdownAt(target: evt.target) is not DropdownField field) return;
            evt.PreventDefault();
            evt.StopImmediatePropagation();
            ShowDropdown(field: field, bounds: bounds);
        }

        private static DropdownField DropdownAt(IEventHandler target)
        {
            VisualElement element = target as VisualElement;
            while (element != null && element is not DropdownField) element = element.parent;
            return element is DropdownField { enabledInHierarchy: true } field &&
                   !field.labelElement.Contains(child: target as VisualElement) && target != field.labelElement ? field : null;
        }

        private static void ShowDropdown(DropdownField field, VisualElement bounds)
        {
            if (bounds?.Q<Popup>() is Popup open && open.ReturnFocus == field)
            {
                open.Close(restoreFocus: true);
                return;
            }

            List<Item> items = new();
            int start = PromptFields.TryGetValue(key: field, value: out _) ? 1 : 0;
            for (int i = start; i < field.choices.Count; i++)
            {
                string choice = field.choices[index: i];
                string label = field.formatListItemCallback?.Invoke(arg: choice) ?? choice;
                if (!string.IsNullOrWhiteSpace(value: label))
                    items.Add(item: new Item(label: label, select: () => field.value = choice, selected: field.value == choice));
            }

            Show(anchor: field.Q(className: "unity-base-popup-field__input") ?? field, bounds: bounds, items: items,
                returnFocus: field);
        }

        /// <summary>Closes an open popup, returning keyboard focus to its trigger by default.</summary>
        public static bool CloseWithin(VisualElement bounds, bool restoreFocus = true)
        {
            Popup popup = bounds?.Q<Popup>();
            if (popup == null) return false;
            popup.Close(restoreFocus: restoreFocus);
            return true;
        }

        /// <summary>Opens one menu inside <paramref name="bounds"/>. A positive minimum also preserves anchor width.</summary>
        public static void Show(VisualElement anchor, VisualElement bounds, IReadOnlyList<Item> items,
            float minimumWidth = 0, VisualElement returnFocus = null, Action closed = null)
        {
            if (anchor == null || bounds == null) return;
            CloseWithin(bounds: bounds, restoreFocus: false);
            if (items == null || items.Count == 0) return;
            Popup popup = new(anchor: anchor, items: items, minimumWidth: minimumWidth, returnFocus: returnFocus ?? anchor,
                closed: closed);
            bounds.Add(child: popup);
            popup.Open();
        }

        private sealed class Popup : VisualElement
        {
            private readonly VisualElement _anchor;
            private readonly VisualElement _returnFocus;
            private readonly Action _closed;
            private readonly float _minimumWidth;
            private readonly List<(Button Row, Label Check, Label Title, Label Status)> _rows = new();
            private readonly ScrollView _scroll;
            private VisualElement _panelRoot;
            private Button _initialFocus;
            private bool _open;
            public VisualElement ReturnFocus => _returnFocus;

            public Popup(VisualElement anchor, IReadOnlyList<Item> items, float minimumWidth, VisualElement returnFocus, Action closed)
            {
                _anchor = anchor;
                _minimumWidth = minimumWidth;
                _returnFocus = returnFocus;
                _closed = closed;
                name = "coreai-anchored-menu";
                AddToClassList(className: "coreai-anchored-menu");
                _style ??= Resources.Load<StyleSheet>(path: "CoreAiAnchoredMenu");
                if (_style != null) styleSheets.Add(styleSheet: _style);
                _scroll = new ScrollView(scrollViewMode: ScrollViewMode.Vertical)
                {
                    name = "coreai-anchored-menu-scroll",
                    mouseWheelScrollSize = CoreAiWheelScroll.Current,
                    horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                    verticalScrollerVisibility = ScrollerVisibility.Auto
                };
                _scroll.AddToClassList(className: "coreai-anchored-menu-scroll");
                Add(child: _scroll);
                foreach (Item item in items) AddItem(item: item);
                RegisterCallback<AttachToPanelEvent>(_ => Listen());
                RegisterCallback<DetachFromPanelEvent>(_ => Close(restoreFocus: false));
                RegisterCallback<FocusOutEvent>(evt =>
                {
                    if (evt.relatedTarget is not VisualElement next || !Contains(child: next)) Close(restoreFocus: false);
                });
                RegisterCallback<KeyDownEvent>(evt =>
                {
                    if (evt.keyCode != KeyCode.Escape) return;
                    Close(restoreFocus: true);
                    evt.StopImmediatePropagation();
                });
                RegisterCallback<NavigationCancelEvent>(evt =>
                {
                    Close(restoreFocus: true);
                    evt.StopImmediatePropagation();
                });
            }

            private void AddItem(Item item)
            {
                Button row = new(clickEvent: () =>
                {
                    Close(restoreFocus: true);
                    item.Select?.Invoke();
                });
                row.SetEnabled(value: item.Select != null);
                row.AddToClassList(className: "coreai-anchored-menu-row");
                row.EnableInClassList(className: "coreai-anchored-menu-row--selected", enable: item.Selected);
                Label check = Part(text: item.Selected ? "\u2713" : "", kind: "check");
                Label title = Part(text: item.Label, kind: "title");
                Label status = string.IsNullOrEmpty(value: item.Status) ? null : Part(text: item.Status, kind: "status");
                row.Add(child: check);
                row.Add(child: title);
                if (status != null) row.Add(child: status);
                _rows.Add(item: (row, check, title, status));
                if (item.Select != null && (_initialFocus == null || item.Selected)) _initialFocus = row;
                _scroll.Add(child: row);
            }

            private static Label Part(string text, string kind)
            {
                Label part = new(text: text) { pickingMode = PickingMode.Ignore, enableRichText = false };
                part.AddToClassList(className: "coreai-anchored-menu-" + kind);
                return part;
            }

            public void Open()
            {
                _open = true;
                Listen();
            }

            private void Listen()
            {
                if (!_open || panel == null || _panelRoot != null) return;
                _panelRoot = panel.visualTree;
                _panelRoot.RegisterCallback<PointerDownEvent>(callback: OnOutside, useTrickleDown: TrickleDown.TrickleDown);
                parent.RegisterCallback<GeometryChangedEvent>(callback: OnGeometry);
                _anchor.RegisterCallback<GeometryChangedEvent>(callback: OnGeometry);
                _scroll.contentContainer.RegisterCallback<GeometryChangedEvent>(callback: OnGeometry);
                _anchor.RegisterCallback<DetachFromPanelEvent>(callback: OnAnchorDetached);
                schedule.Execute(() =>
                {
                    Place();
                    _initialFocus?.Focus();
                });
            }

            public void Close(bool restoreFocus)
            {
                if (!_open) return;
                _open = false;
                _panelRoot?.UnregisterCallback<PointerDownEvent>(callback: OnOutside, useTrickleDown: TrickleDown.TrickleDown);
                parent?.UnregisterCallback<GeometryChangedEvent>(callback: OnGeometry);
                _anchor.UnregisterCallback<GeometryChangedEvent>(callback: OnGeometry);
                _scroll.contentContainer.UnregisterCallback<GeometryChangedEvent>(callback: OnGeometry);
                _anchor.UnregisterCallback<DetachFromPanelEvent>(callback: OnAnchorDetached);
                _panelRoot = null;
                RemoveFromHierarchy();
                _closed?.Invoke();
                if (restoreFocus) _returnFocus.Focus();
            }

            private void OnAnchorDetached(DetachFromPanelEvent evt) => Close(restoreFocus: false);
            private void OnGeometry(GeometryChangedEvent evt) => Place();

            private void OnOutside(PointerDownEvent evt)
            {
                if (evt.target is VisualElement target && (target == this || Contains(child: target))) return;
                bool onTrigger = evt.target is VisualElement origin && (origin == _returnFocus || _returnFocus.Contains(child: origin));
                if (onTrigger && _returnFocus is DropdownField field)
                    SuppressedReleases.GetValue(key: field, createValueCallback: _ => new object());
                Close(restoreFocus: onTrigger);
                if (onTrigger) evt.StopImmediatePropagation();
            }

            private void Place()
            {
                if (!_open || parent == null) return;
                Rect limit = parent.contentRect;
                if (limit.width <= 0 || limit.height <= 0) return;
                Rect anchor = parent.WorldToLocal(r: _anchor.worldBound);
                float width = _minimumWidth > 0 ? Mathf.Max(a: anchor.width, b: _minimumWidth) : 0;
                float desiredHeight = 2;
                foreach ((Button row, Label check, Label title, Label status) in _rows)
                {
                    if (float.IsNaN(f: row.resolvedStyle.height)) return;
                    float columns = Measure(text: title) + check.resolvedStyle.width + check.resolvedStyle.marginRight;
                    if (status != null) columns += Measure(text: status) + status.resolvedStyle.marginLeft;
                    width = Mathf.Max(a: width, b: columns + row.resolvedStyle.paddingLeft + row.resolvedStyle.paddingRight + 2);
                    desiredHeight += row.resolvedStyle.height;
                }

                float top = Mathf.Clamp(value: anchor.yMin, min: limit.yMin, max: limit.yMax);
                float bottom = Mathf.Clamp(value: anchor.yMax, min: limit.yMin, max: limit.yMax);
                float below = limit.yMax - bottom;
                float above = top - limit.yMin;
                bool flip = desiredHeight > below && above > below;
                float height = Mathf.Min(a: desiredHeight, b: flip ? above : below);
                if (desiredHeight > height) width += 16;
                width = Mathf.Min(a: Mathf.Ceil(f: width), b: limit.width);
                style.left = Mathf.Clamp(value: anchor.xMin, min: limit.xMin, max: limit.xMax - width);
                style.top = flip ? top - height : bottom;
                style.width = width;
                style.height = height;
                AddToClassList(className: "coreai-anchored-menu--placed");
            }

            private static float Measure(Label text)
            {
                float width = text.MeasureTextSize(textToMeasure: text.text, width: 0, widthMode: MeasureMode.Undefined,
                    height: 0, heightMode: MeasureMode.Undefined).x;
                return float.IsNaN(f: width) ? 0 : width;
            }
        }
    }
}
