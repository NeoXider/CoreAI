using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.RuntimeUi
{
    /// <summary>
    /// A stable handle on one element of a runtime screen: read and write its text, value, visibility,
    /// classes and single style properties, arrange it, and listen to clicks, value changes and submits.
    /// A handle on a named element survives a UXML replace: it rebinds to the new element with the same
    /// name (and the same position among equal names), keeps its subscribers and replays what was set
    /// through it. A handle whose element vanished is detached: <see cref="IsAlive"/> turns false, its
    /// operations return false and its events stop.
    /// </summary>
    public sealed class RuntimeUiElement
    {
        private readonly List<KeyValuePair<string, string>> _attributeOverrides = new();
        private readonly List<KeyValuePair<string, bool>> _classLog = new();
        private readonly EventCallback<ClickEvent> _onClick;
        private readonly Action<EventBase> _onButtonClicked;
        public bool SuppressNativeTouchClicks { get; set; }
        private readonly EventCallback<ChangeEvent<bool>> _onBoolChanged;
        private readonly EventCallback<ChangeEvent<float>> _onFloatChanged;
        private readonly EventCallback<ChangeEvent<string>> _onStringChanged;
        private readonly Action<IEnumerable<int>> _onSelectionChanged;
        private readonly EventCallback<KeyDownEvent> _onKeyDown;
        private readonly EventCallback<PointerEnterEvent> _onPointerEnter;
        private readonly EventCallback<PointerLeaveEvent> _onPointerLeave;
        private readonly EventCallback<PointerDownEvent> _onSecondaryDown;
        private readonly EventCallback<PointerUpEvent> _onSecondaryUp;
        private readonly EventCallback<FocusInEvent> _onFocusIn;
        private readonly EventCallback<FocusOutEvent> _onFocusOut;
        private readonly Action<float> _onScrollerValueChanged;
        private readonly EventCallback<KeyDownEvent> _onTypingKeyDown;
        private readonly OpeningKeystrokeFilter _openingKeystroke = new();
        private VisualElement _typingKeyDownOn;

        private Action<RuntimeUiElement> _clicked;
        private Action<RuntimeUiElement> _valueChanged;
        private Action<RuntimeUiElement> _submitted;
        private Action<RuntimeUiElement> _pointerEntered;
        private Action<RuntimeUiElement> _pointerExited;
        private Action<RuntimeUiElement> _focusGained;
        private Action<RuntimeUiElement> _focusLost;
        private Action<RuntimeUiElement> _scrollChanged;
        private Action<RuntimeUiElement> _secondaryPressed;
        private Action<RuntimeUiElement> _secondaryReleased;
        private EventGroups _registered;
        private VisualElement _registeredOn;
        private string _textOverride;
        private bool _hasTextOverride;
        private bool? _enabledOverride;
        private List<string> _listItems;
        private int _zOrder;
        private bool _hasZOrder;
        internal int? SiblingOrder { get; private set; }
        private Background _image;
        private bool _hasImage;
        private Texture2D _pixelTexture;
        private byte[] _flippedPixels;
        private bool _focused;
        private Vector2 _knownScroll;
        private bool _applyingScroll;

        internal RuntimeUiElement(RuntimeUiScreen screen, RuntimeUiNodeRecord record)
        {
            Screen = screen;
            Record = record;
            Kind = record.Kind;
            BindName = string.IsNullOrEmpty(value: record.Name) ? null : record.Name;
            BindOccurrence = record.NameOccurrence;
            _onClick = OnClick;
            _onButtonClicked = OnButtonClicked;
            _onBoolChanged = OnBoolChanged;
            _onFloatChanged = OnFloatChanged;
            _onStringChanged = OnStringChanged;
            _onSelectionChanged = OnSelectionChanged;
            _onKeyDown = OnKeyDown;
            _onPointerEnter = OnPointerEnter;
            _onPointerLeave = OnPointerLeave;
            _onSecondaryDown = OnSecondaryDown;
            _onSecondaryUp = OnSecondaryUp;
            _onFocusIn = OnFocusIn;
            _onFocusOut = OnFocusOut;
            _onScrollerValueChanged = OnScrollerValueChanged;
            _onTypingKeyDown = OnTypingKeyDown;
        }

        [Flags]
        private enum EventGroups
        {
            None = 0,
            Click = 1,
            Value = 2,
            Submit = 4,
            Pointer = 8,
            Focus = 16,
            Scroll = 32,
            Secondary = 64
        }

        /// <summary>Raised when the element is clicked (a button also on keyboard or gamepad submit).</summary>
        public event Action<RuntimeUiElement> Clicked
        {
            add => Subscribe(field: ref _clicked, handler: value);
            remove => Unsubscribe(field: ref _clicked, handler: value);
        }

        /// <summary>Raised when the player changes the value (toggle, slider, text field, list selection).</summary>
        public event Action<RuntimeUiElement> ValueChanged
        {
            add => Subscribe(field: ref _valueChanged, handler: value);
            remove => Unsubscribe(field: ref _valueChanged, handler: value);
        }

        /// <summary>Raised when Enter is pressed in a single-line text field.</summary>
        public event Action<RuntimeUiElement> Submitted
        {
            add => Subscribe(field: ref _submitted, handler: value);
            remove => Unsubscribe(field: ref _submitted, handler: value);
        }

        /// <summary>Raised when the pointer enters the element or one of its descendants.</summary>
        public event Action<RuntimeUiElement> PointerEntered
        {
            add => Subscribe(field: ref _pointerEntered, handler: value);
            remove => Unsubscribe(field: ref _pointerEntered, handler: value);
        }

        /// <summary>Raised when the pointer leaves the element.</summary>
        public event Action<RuntimeUiElement> PointerExited
        {
            add => Subscribe(field: ref _pointerExited, handler: value);
            remove => Unsubscribe(field: ref _pointerExited, handler: value);
        }

        /// <summary>Raised when keyboard focus moves into the element (or into the field it is).</summary>
        public event Action<RuntimeUiElement> FocusGained
        {
            add => Subscribe(field: ref _focusGained, handler: value);
            remove => Unsubscribe(field: ref _focusGained, handler: value);
        }

        /// <summary>Raised when keyboard focus leaves the element.</summary>
        public event Action<RuntimeUiElement> FocusLost
        {
            add => Subscribe(field: ref _focusLost, handler: value);
            remove => Unsubscribe(field: ref _focusLost, handler: value);
        }

        /// <summary>
        /// Raised when a scroll view's offset changes by anything but <see cref="SetScrollOffset"/>: the mouse
        /// wheel, a touch drag, a scroll bar, the keyboard, or the view clamping the offset after its content
        /// shrank. Any other kind never raises it.
        /// </summary>
        public event Action<RuntimeUiElement> ScrollChanged
        {
            add => Subscribe(field: ref _scrollChanged, handler: value);
            remove => Unsubscribe(field: ref _scrollChanged, handler: value);
        }

        /// <summary>Raised when the secondary (right) mouse button goes down on the element.</summary>
        public event Action<RuntimeUiElement> SecondaryPressed
        {
            add => Subscribe(field: ref _secondaryPressed, handler: value);
            remove => Unsubscribe(field: ref _secondaryPressed, handler: value);
        }

        /// <summary>Raised when the secondary (right) mouse button comes up on the element.</summary>
        public event Action<RuntimeUiElement> SecondaryReleased
        {
            add => Subscribe(field: ref _secondaryReleased, handler: value);
            remove => Unsubscribe(field: ref _secondaryReleased, handler: value);
        }

        /// <summary>The screen the element belongs to.</summary>
        public RuntimeUiScreen Screen { get; }

        /// <summary>True while the handle points at a live element.</summary>
        public bool IsAlive => Record != null && !Screen.IsDestroyed;

        /// <summary>The element kind.</summary>
        public RuntimeUiElementKind Kind { get; private set; }

        /// <summary>The element name (or the name the handle rebinds by).</summary>
        public string Name => Record != null ? Record.Element.name : BindName;

        /// <summary>The UI Toolkit type name matched by type selectors.</summary>
        public string TypeName => Record?.TypeName ?? UxmlElementCatalog.TypeNameOf(kind: Kind);

        /// <summary>
        /// The underlying visual element, for adapters inside this codebase. Inline styles written on it
        /// directly are overwritten by the next restyle; use <see cref="SetStyle(string, string)"/>.
        /// </summary>
        public VisualElement VisualElement => Record?.Element;

        internal void SetPointerPassThrough(bool value) => VisualElement?.EnableInClassList(
            className: CoreAiMobileUi.PointerPassThroughClass, enable: value);

        internal bool OwnsTouchAt(float x, float y) => Screen.OwnsTouchAt(element: VisualElement, x: x, y: y);

        internal bool ContainsPointerTarget(object target)
        {
            VisualElement element = VisualElement;
            return element != null && target is VisualElement visual &&
                (ReferenceEquals(objA: element, objB: visual) || element.Contains(child: visual));
        }

        /// <summary>True when the element is displayed (its resolved <c>display</c> is not <c>none</c>).</summary>
        public bool Visible
        {
            get => Record != null && !Record.DisplayNone;
            set => SetStyle(property: UssPropertyId.Display,
                value: UssValue.FromKeyword(keyword: value ? UssKeywords.Flex : UssKeywords.None));
        }

        /// <summary>True when the element and its ancestors are enabled.</summary>
        public bool Enabled => Record != null && Record.Element.enabledInHierarchy;

        /// <summary>The text: label or button text, toggle text, text-field value, progress title, slider label.</summary>
        public string Text
        {
            get
            {
                VisualElement element = Record?.Element;
                switch (element)
                {
                    case TextField field:
                        return field.value;
                    case TextElement text:
                        return text.text;
                    case Toggle toggle:
                        return toggle.text;
                    case ProgressBar bar:
                        return bar.title;
                    case Slider slider:
                        return slider.label;
                    default:
                        return null;
                }
            }
        }

        /// <summary>Stacking order among siblings: higher draws on top; equal values keep document order.</summary>
        public int ZOrder => _zOrder;

        /// <summary>
        /// How far a scroll view's content is scrolled, in pixels (x moves it left, y up); zero for any other kind.
        /// The view's range is its content's extent minus its viewport, so a layer that places elements itself gives
        /// the content its size.
        /// </summary>
        public Vector2 ScrollOffset => Record?.Element is ScrollView view ? view.scrollOffset : Vector2.zero;

        /// <summary>The parent element's handle, or null at the screen root.</summary>
        public RuntimeUiElement Parent
        {
            get
            {
                RuntimeUiNodeRecord parent = Record?.Parent;
                while (parent != null && !parent.IsAuthored && parent != Screen.RootRecord) parent = parent.Parent;

                return parent == null ? null : Screen.GetHandle(record: parent);
            }
        }

        internal RuntimeUiNodeRecord Record { get; private set; }

        internal string BindName { get; }

        internal int BindOccurrence { get; }

        internal List<UssDeclaration> StyleOverrides { get; } = new();

        internal IReadOnlyList<string> ListItems => _listItems;

        /// <summary>Sets the text (see <see cref="Text"/> for what each kind maps it to).</summary>
        /// <returns>False when the element is detached or its kind has no text.</returns>
        public bool SetText(string text)
        {
            if (!ApplyText(text: text ?? string.Empty)) return false;

            _textOverride = text ?? string.Empty;
            _hasTextOverride = true;
            return true;
        }

        /// <summary>Reads the value as text: <c>true</c>/<c>false</c>, a number, the field text or the selected index.</summary>
        public bool TryGetValue(out string value)
        {
            value = null;
            switch (Record?.Element)
            {
                case Toggle toggle:
                    value = toggle.value ? "true" : "false";
                    return true;
                case Slider slider:
                    value = slider.value.ToString(format: "R", provider: CultureInfo.InvariantCulture);
                    return true;
                case ProgressBar bar:
                    value = bar.value.ToString(format: "R", provider: CultureInfo.InvariantCulture);
                    return true;
                case TextField field:
                    value = field.value;
                    return true;
                case ListView list:
                    value = list.selectedIndex.ToString(provider: CultureInfo.InvariantCulture);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Sets the value from text (parsed per kind). Does not raise <see cref="ValueChanged"/>.</summary>
        public bool SetValue(string value)
        {
            switch (Record?.Element)
            {
                case Toggle _:
                    return UxmlValueParsing.TryParseBool(text: value, value: out bool flag) && SetBool(value: flag);
                case Slider _:
                case ProgressBar _:
                case ListView _:
                    return UxmlValueParsing.TryParseFloat(text: value, value: out float number) &&
                           SetNumber(value: number);
                case TextField field:
                    field.SetValueWithoutNotify(newValue: value ?? string.Empty);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Reads a numeric value (slider, progress bar, list selection).</summary>
        public bool TryGetNumber(out float value)
        {
            switch (Record?.Element)
            {
                case Slider slider:
                    value = slider.value;
                    return true;
                case ProgressBar bar:
                    value = bar.value;
                    return true;
                case ListView list:
                    value = list.selectedIndex;
                    return true;
                default:
                    value = 0f;
                    return false;
            }
        }

        /// <summary>Sets a numeric value without raising <see cref="ValueChanged"/>.</summary>
        public bool SetNumber(float value)
        {
            if (float.IsNaN(f: value) || float.IsInfinity(f: value)) return false;

            switch (Record?.Element)
            {
                case Slider slider:
                    slider.SetValueWithoutNotify(newValue: value);
                    return true;
                case ProgressBar bar:
                    bar.SetValueWithoutNotify(newValue: value);
                    return true;
                case ListView list:
                    int index = Mathf.RoundToInt(f: value);
                    list.SetSelectionWithoutNotify(indices: index < 0 ? Array.Empty<int>() : new[] { index });
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Reads a toggle.</summary>
        public bool TryGetBool(out bool value)
        {
            if (Record?.Element is Toggle toggle)
            {
                value = toggle.value;
                return true;
            }

            value = false;
            return false;
        }

        /// <summary>Sets a toggle without raising <see cref="ValueChanged"/> (its <c>:checked</c> style updates).</summary>
        public bool SetBool(bool value)
        {
            if (Record?.Element is not Toggle toggle) return false;

            toggle.SetValueWithoutNotify(newValue: value);
            Screen.OnCheckedChanged(record: Record, isChecked: value);
            return true;
        }

        /// <summary>Enables or disables the element and its descendants (their <c>:disabled</c> styles update).</summary>
        public bool SetEnabled(bool enabled)
        {
            if (!IsAlive) return false;

            _enabledOverride = enabled;
            Record.Element.SetEnabled(value: enabled);
            Screen.RestyleSubtree(record: Record);
            return true;
        }

        /// <summary>Adds a class and restyles the element's subtree.</summary>
        public bool AddClass(string className)
        {
            return ChangeClass(className: className, add: true);
        }

        /// <summary>Removes a class and restyles the element's subtree.</summary>
        public bool RemoveClass(string className)
        {
            return ChangeClass(className: className, add: false);
        }

        /// <summary>Adds the class when absent, removes it when present.</summary>
        public bool ToggleClass(string className)
        {
            return IsAlive && ChangeClass(className: className, add: !Record.Element.ClassListContains(cls: className));
        }

        /// <summary>True when the element carries the class.</summary>
        public bool HasClass(string className)
        {
            return IsAlive && !string.IsNullOrEmpty(value: className) &&
                   Record.Element.ClassListContains(cls: className);
        }

        /// <summary>Copies the element's classes into <paramref name="output"/> (cleared first).</summary>
        public int GetClasses(List<string> output)
        {
            output.Clear();
            if (!IsAlive) return 0;

            foreach (string className in Record.Element.GetClasses()) output.Add(item: className);

            return output.Count;
        }

        /// <summary>
        /// Sets one style property from USS text (a longhand, a shorthand or a <c>--custom</c> property;
        /// <c>var()</c> allowed). It wins over every rule and the <c>style</c> attribute, and survives USS and
        /// UXML replaces. Problems are reported in the screen's diagnostics.
        /// </summary>
        /// <returns>False when the element is detached, the property is unsupported or the value invalid.</returns>
        public bool SetStyle(string property, string value)
        {
            if (!IsAlive) return false;

            RuntimeUiDiagnosticList reports = new(capacity: 8);
            UssDeclaration declaration = UssDeclaration.Create(property: property, value: value, line: 0, column: 0,
                source: RuntimeUiSource.Api, diagnostics: reports);
            Screen.AddDiagnostics(reports: reports);
            if (declaration == null) return false;

            ReplaceOverride(declaration: declaration);
            Screen.RestyleAfterOverride(record: Record, subtree: declaration.IsCustom);
            return true;
        }

        /// <summary>Sets one longhand to a typed value without parsing text (the zero-parse path for C# and Roblox layers).</summary>
        public bool SetStyle(UssPropertyId property, UssValue value)
        {
            if (!IsAlive || property < 0 || property >= UssPropertyId.Count || !value.HasValue) return false;

            ReplaceOverride(declaration: UssDeclaration.FromValue(id: property, value: value));
            Screen.ApplyTypedOverride(record: Record, property: property, value: value);
            return true;
        }

        /// <summary>Removes a style set through <see cref="SetStyle(string, string)"/>; rules apply again.</summary>
        public bool ClearStyle(string property)
        {
            if (!IsAlive || string.IsNullOrWhiteSpace(value: property)) return false;

            string name = property.Trim();
            string lower = UssPropertyCatalog.IsCustomProperty(name: name) ? name : name.ToLowerInvariant();
            bool removed = false;
            bool custom = UssPropertyCatalog.IsCustomProperty(name: lower);
            for (int i = StyleOverrides.Count - 1; i >= 0; i--)
                if (StyleOverrides[index: i].Property == lower)
                {
                    StyleOverrides.RemoveAt(index: i);
                    removed = true;
                }

            if (removed) Screen.RestyleAfterOverride(record: Record, subtree: custom);

            return removed;
        }

        /// <summary>Removes every style set through the API.</summary>
        public void ClearAllStyles()
        {
            if (StyleOverrides.Count == 0) return;

            StyleOverrides.Clear();
            if (IsAlive) Screen.RestyleAfterOverride(record: Record, subtree: true);
        }

        /// <summary>The value the cascade resolved for a longhand on this element right now.</summary>
        public bool TryGetResolvedStyle(UssPropertyId property, out UssValue value)
        {
            if (!IsAlive)
            {
                value = default;
                return false;
            }

            return Screen.TryResolveStyle(record: Record, property: property, value: out value);
        }

        /// <summary>Sets a UXML attribute (same names and values as in markup, such as <c>low-value</c>).</summary>
        public bool SetAttribute(string name, string value)
        {
            if (!IsAlive || string.IsNullOrWhiteSpace(value: name) || name == "name") return false;

            if (!Screen.Factory.ApplyAttribute(element: Record.Element, kind: Kind, name: name.Trim(), value: value,
                    error: out string error))
            {
                Screen.AddDiagnostic(code: RuntimeUiDiagnosticCodes.UxmlInvalidAttributeValue,
                    source: RuntimeUiSource.Api,
                    message: "SetAttribute('" + name + "') on " + Describe() + ": " + error);
                return false;
            }

            for (int i = _attributeOverrides.Count - 1; i >= 0; i--)
                if (_attributeOverrides[index: i].Key == name.Trim())
                    _attributeOverrides.RemoveAt(index: i);

            _attributeOverrides.Add(item: new KeyValuePair<string, string>(key: name.Trim(), value: value));
            if (name.Trim() == "class" || name.Trim() == "enabled") Screen.RefreshTrackingAndRestyle(record: Record);

            return true;
        }

        /// <summary>Sets the items of a list view (each item shows as text).</summary>
        public bool SetItems(IReadOnlyList<string> items)
        {
            if (!IsAlive || Kind != RuntimeUiElementKind.ListView) return false;

            _listItems ??= new List<string>();
            _listItems.Clear();
            if (items != null)
                for (int i = 0; i < items.Count; i++)
                    _listItems.Add(item: items[index: i] ?? string.Empty);

            ApplyListItems();
            return true;
        }

        /// <summary>Shows a texture in an image (or as a background for other kinds).</summary>
        public bool SetImage(Texture2D texture)
        {
            return texture != null && ApplyImage(background: Background.FromTexture2D(t: texture));
        }

        internal bool SetImagePixels(int width, int height, byte[] rgba)
        {
            if (!IsAlive || rgba == null || width < 1 || height < 1 || rgba.Length < width * height * 4)
                return false;

            // WHY: repeated uploads to an EditableImage reuse the texture and staging buffer.
            if (_pixelTexture == null || _pixelTexture.width != width || _pixelTexture.height != height)
            {
                ReleaseImagePixels();
                _pixelTexture = new Texture2D(width: width, height: height,
                    textureFormat: TextureFormat.RGBA32, mipChain: false)
                {
                    name = "CoreAI EditableImage",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                _flippedPixels = new byte[width * height * 4];
            }

            // WHY: EditableImage starts at the top row and Texture2D starts at the bottom.
            int stride = width * 4;
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(src: rgba, srcOffset: row * stride, dst: _flippedPixels,
                    dstOffset: (height - 1 - row) * stride, count: stride);

            _pixelTexture.SetPixelData(data: _flippedPixels, mipLevel: 0);
            _pixelTexture.Apply(updateMipmaps: false, makeNoLongerReadable: false);
            SetImage(texture: _pixelTexture);
            VisualElement?.MarkDirtyRepaint();
            return true;
        }

        internal bool ClearImagePixels()
        {
            if (_pixelTexture == null) return false;
            if (IsAlive && VisualElement is Image image) image.image = null;
            ReleaseImagePixels();
            return true;
        }

        internal void ReleaseImagePixels()
        {
            if (_pixelTexture == null) return;

            if (Application.isPlaying)
                UnityEngine.Object.Destroy(obj: _pixelTexture);
            else
                UnityEngine.Object.DestroyImmediate(obj: _pixelTexture);

            _pixelTexture = null;
            _flippedPixels = null;
        }

        /// <summary>Shows a sprite in an image (or as a background for other kinds).</summary>
        public bool SetImage(Sprite sprite)
        {
            return sprite != null && ApplyImage(background: Background.FromSprite(s: sprite));
        }

        /// <summary>Sets the stacking order among siblings and re-sorts them (stable for equal values).</summary>
        public bool SetZOrder(int zOrder) => SetZOrder(zOrder: zOrder, siblingOrder: null);

        internal bool SetZOrder(int zOrder, int? siblingOrder)
        {
            if (!IsAlive) return false;

            _zOrder = zOrder;
            _hasZOrder = true;
            SiblingOrder = siblingOrder;
            Screen.SortSiblings(record: Record);
            return true;
        }

        internal bool SetScrollOffset(float x, float y) => SetScrollOffset(offset: new Vector2(x: x, y: y));

        /// <summary>
        /// Scrolls a scroll view to <paramref name="offset"/> (the view clamps it to its range) without raising
        /// <see cref="ScrollChanged"/>.
        /// </summary>
        /// <returns>False when the element is detached, is not a scroll view, or the offset is not finite.</returns>
        public bool SetScrollOffset(Vector2 offset)
        {
            if (!IsAlive || !(Record.Element is ScrollView view) || !IsFinite(value: offset.x) ||
                !IsFinite(value: offset.y))
                return false;

            // WHY the flag and the read-back: the scrollers raise their change for this write too, synchronously
            // or after the event being dispatched, and only a value different from the known one is the player's.
            _applyingScroll = true;
            try
            {
                view.scrollOffset = offset;
            }
            finally
            {
                _applyingScroll = false;
            }

            _knownScroll = view.scrollOffset;
            return true;
        }

        /// <summary>Moves the element after all its siblings (drawn on top).</summary>
        public bool BringToFront()
        {
            if (!IsAlive || Record == Screen.RootRecord) return false;

            Record.Element.BringToFront();
            return true;
        }

        /// <summary>Moves the element before all its siblings (drawn below).</summary>
        public bool SendToBack()
        {
            if (!IsAlive || Record == Screen.RootRecord) return false;

            Record.Element.SendToBack();
            return true;
        }

        /// <summary>Gives the element keyboard focus.</summary>
        public bool Focus()
        {
            if (!IsAlive) return false;

            Record.Element.Focus();
            return true;
        }

        /// <summary>
        /// Gives a text field keyboard focus for typing: the caret goes after the text, focus is asked again on the
        /// next layout pass when the field could not take it yet (it was hidden a moment ago), and while
        /// <paramref name="heldKeyCodes"/> is not empty the keystroke being pressed does not type into it
        /// (<see cref="OpeningKeystrokeFilter"/>). Other elements are focused as <see cref="Focus"/> does.
        /// </summary>
        public bool FocusForTyping(IReadOnlyList<int> heldKeyCodes)
        {
            if (!IsAlive) return false;

            VisualElement element = Record.Element;
            if (!(element is TextField)) return Focus();

            if (heldKeyCodes != null && heldKeyCodes.Count > 0)
            {
                _openingKeystroke.Arm(heldKeyCodes: heldKeyCodes, frame: Time.frameCount);
                if (!ReferenceEquals(objA: _typingKeyDownOn, objB: element))
                {
                    _typingKeyDownOn?.UnregisterCallback(callback: _onTypingKeyDown,
                        useTrickleDown: TrickleDown.TrickleDown);
                    element.RegisterCallback(callback: _onTypingKeyDown, useTrickleDown: TrickleDown.TrickleDown);
                    _typingKeyDownOn = element;
                }
            }
            else
            {
                _openingKeystroke.Disarm();
            }

            FocusAtEnd(element: element);
            if (element.panel != null && element.focusController?.focusedElement != element)
                // WHY: a field that was display:none a moment ago cannot take focus until the next layout pass.
                element.schedule.Execute(() =>
                {
                    if (IsAlive && ReferenceEquals(objA: Record.Element, objB: element)) FocusAtEnd(element: element);
                });

            return true;
        }

        /// <summary>
        /// Measures <paramref name="text"/> as this label or button draws it at <paramref name="fontSize"/> pixels;
        /// <paramref name="maxWidth"/> above 0 wraps it at that width. The element's resolved style supplies the font,
        /// and the result is scaled from its resolved size to <paramref name="fontSize"/>, so a size pushed this frame is
        /// already honoured. False for an element that draws no text or is not on a panel yet.
        /// </summary>
        public bool TryMeasureText(string text, float fontSize, float maxWidth, out float width, out float height)
        {
            width = 0f;
            height = 0f;
            if (!IsAlive || !(Record.Element is TextElement element) || element.panel == null) return false;

            float resolved = element.resolvedStyle.fontSize;
            float scale = resolved > 0f && fontSize > 0f ? fontSize / resolved : 1f;
            bool wrap = maxWidth > 0f;
            Vector2 measured = element.MeasureTextSize(textToMeasure: text ?? "", width: wrap ? maxWidth / scale : 0f,
                widthMode: wrap ? VisualElement.MeasureMode.AtMost : VisualElement.MeasureMode.Undefined, height: 0f,
                heightMode: VisualElement.MeasureMode.Undefined);
            if (!IsFinite(value: measured.x) || !IsFinite(value: measured.y)) return false;

            width = measured.x * scale;
            height = measured.y * scale;
            return true;
        }

        private static void FocusAtEnd(VisualElement element)
        {
            element.Focus();
            if (element is TextField field)
            {
                int end = (field.value ?? "").Length;
                field.SelectRange(cursorIndex: end, selectionIndex: end);
            }
        }

        /// <summary>Takes keyboard focus away from the element.</summary>
        public bool Blur()
        {
            if (!IsAlive) return false;

            Record.Element.Blur();
            return true;
        }

        /// <summary>The first authored descendant matching a selector, or null.</summary>
        public RuntimeUiElement Query(string selector)
        {
            return IsAlive ? Screen.QueryFrom(start: Record, selector: selector) : null;
        }

        /// <summary>Creates a child element of a kind (see <see cref="RuntimeUiScreen.CreateElement"/>).</summary>
        public RuntimeUiElement CreateChild(RuntimeUiElementKind kind, string name = null)
        {
            return IsAlive ? Screen.CreateElement(kind: kind, parent: this, name: name) : null;
        }

        /// <summary>Removes the element (and its subtree) from the screen.</summary>
        public bool Remove()
        {
            return IsAlive && Screen.RemoveElement(element: this);
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return Describe();
        }

        internal string Describe()
        {
            string name = Name;
            return TypeName + (string.IsNullOrEmpty(value: name) ? string.Empty : "#" + name) +
                   (IsAlive ? string.Empty : " (detached)");
        }

        internal int GetZOrderOrDefault()
        {
            return _hasZOrder ? _zOrder : 0;
        }

        internal bool HasZOrder => _hasZOrder;

        internal void Retarget(RuntimeUiNodeRecord record)
        {
            UnregisterEvents();
            Record = record;
            Kind = record.Kind;
            record.Handle = this;
            ReplayOverrides();
            RegisterEvents();
        }

        internal void Detach(bool clearSubscribers)
        {
            UnregisterEvents();
            if (Record != null && Record.Handle == this) Record.Handle = null;

            Record = null;
            _focused = false;
            if (clearSubscribers)
            {
                _clicked = null;
                _valueChanged = null;
                _submitted = null;
                _pointerEntered = null;
                _pointerExited = null;
                _focusGained = null;
                _focusLost = null;
                _scrollChanged = null;
            }
        }

        internal bool HasRegisteredEvents => _registered != EventGroups.None;

        internal int SubscriberCount =>
            Count(handlers: _clicked) + Count(handlers: _valueChanged) + Count(handlers: _submitted) +
            Count(handlers: _pointerEntered) +
            Count(handlers: _pointerExited) + Count(handlers: _focusGained) + Count(handlers: _focusLost) +
            Count(handlers: _scrollChanged);

        internal void ReplayClassesAndEnabled()
        {
            if (Record == null) return;

            for (int i = 0; i < _classLog.Count; i++)
                Record.Element.EnableInClassList(className: _classLog[index: i].Key, enable: _classLog[index: i].Value);

            if (_enabledOverride.HasValue) Record.Element.SetEnabled(value: _enabledOverride.Value);
        }

        private void ReplayOverrides()
        {
            for (int i = 0; i < _attributeOverrides.Count; i++)
                Screen.Factory.ApplyAttribute(element: Record.Element, kind: Kind,
                    name: _attributeOverrides[index: i].Key,
                    value: _attributeOverrides[index: i].Value, error: out _);

            if (_hasTextOverride) ApplyText(text: _textOverride);

            ReplayClassesAndEnabled();
            if (_listItems != null) ApplyListItems();

            if (_hasImage) ApplyImage(background: _image);
        }

        private bool ApplyText(string text)
        {
            switch (Record?.Element)
            {
                case TextField field:
                    field.SetValueWithoutNotify(newValue: text);
                    return true;
                case TextElement element:
                    element.text = text;
                    return true;
                case Toggle toggle:
                    toggle.text = text;
                    return true;
                case ProgressBar bar:
                    bar.title = text;
                    return true;
                case Slider slider:
                    slider.label = text;
                    return true;
                default:
                    return false;
            }
        }

        private bool ApplyImage(Background background)
        {
            if (!IsAlive) return false;

            if (Record.Element is Image image)
            {
                if (background.sprite != null)
                    image.sprite = background.sprite;
                else
                    image.image = background.texture;
            }
            else
            {
                Record.Element.style.backgroundImage = new StyleBackground(v: background);
            }

            _image = background;
            _hasImage = true;
            return true;
        }

        private void ApplyListItems()
        {
            if (Record?.Element is ListView list)
            {
                Screen.ConfigureListView(record: Record);
                list.itemsSource = _listItems;
                list.RefreshItems();
            }
        }

        private bool ChangeClass(string className, bool add)
        {
            if (!IsAlive || string.IsNullOrWhiteSpace(value: className)) return false;

            string trimmed = className.Trim();
            for (int i = _classLog.Count - 1; i >= 0; i--)
                if (_classLog[index: i].Key == trimmed)
                    _classLog.RemoveAt(index: i);

            _classLog.Add(item: new KeyValuePair<string, bool>(key: trimmed, value: add));
            bool had = Record.Element.ClassListContains(cls: trimmed);
            if (had == add) return true;

            Record.Element.EnableInClassList(className: trimmed, enable: add);
            Screen.RefreshTrackingAndRestyle(record: Record);
            return true;
        }

        private void ReplaceOverride(UssDeclaration declaration)
        {
            for (int i = StyleOverrides.Count - 1; i >= 0; i--)
                if (StyleOverrides[index: i].Property == declaration.Property)
                    StyleOverrides.RemoveAt(index: i);

            StyleOverrides.Add(item: declaration);
        }

        private void Subscribe(ref Action<RuntimeUiElement> field, Action<RuntimeUiElement> handler)
        {
            if (handler == null) return;

            field += handler;
            RegisterEvents();
        }

        private void Unsubscribe(ref Action<RuntimeUiElement> field, Action<RuntimeUiElement> handler)
        {
            if (handler == null) return;

            field -= handler;
            RegisterEvents();
        }

        private EventGroups WantedGroups()
        {
            EventGroups wanted = EventGroups.None;
            if (_clicked != null) wanted |= EventGroups.Click;

            if (_valueChanged != null) wanted |= EventGroups.Value;

            if (_submitted != null) wanted |= EventGroups.Submit;

            if (_pointerEntered != null || _pointerExited != null) wanted |= EventGroups.Pointer;

            if (_focusGained != null || _focusLost != null) wanted |= EventGroups.Focus;

            if (_scrollChanged != null) wanted |= EventGroups.Scroll;

            if (_secondaryPressed != null || _secondaryReleased != null) wanted |= EventGroups.Secondary;

            return wanted;
        }

        private void RegisterEvents()
        {
            VisualElement element = IsAlive ? Record.Element : null;
            if (element != _registeredOn) UnregisterEvents();

            if (element == null) return;

            EventGroups wanted = WantedGroups();
            EventGroups add = wanted & ~_registered;
            EventGroups remove = _registered & ~wanted;
            if (remove != EventGroups.None) Unregister(element: element, groups: remove);

            if (add != EventGroups.None) Register(element: element, groups: add);

            _registered = wanted;
            _registeredOn = wanted == EventGroups.None ? null : element;
        }

        private void UnregisterEvents()
        {
            if (_registeredOn != null && _registered != EventGroups.None)
                Unregister(element: _registeredOn, groups: _registered);

            _registered = EventGroups.None;
            _registeredOn = null;
        }

        private void Register(VisualElement element, EventGroups groups)
        {
            if ((groups & EventGroups.Click) != 0)
            {
                if (element is Button button)
                    button.clickable.clickedWithEventInfo += _onButtonClicked;
                else
                    element.RegisterCallback(callback: _onClick);
            }

            if ((groups & EventGroups.Value) != 0)
                switch (element)
                {
                    case Toggle _:
                        element.RegisterCallback(callback: _onBoolChanged);
                        break;
                    case Slider _:
                    case ProgressBar _:
                        element.RegisterCallback(callback: _onFloatChanged);
                        break;
                    case TextField _:
                        element.RegisterCallback(callback: _onStringChanged);
                        break;
                    case ListView list:
                        list.selectedIndicesChanged += _onSelectionChanged;
                        break;
                }

            if ((groups & EventGroups.Submit) != 0 && element is TextField)
                element.RegisterCallback(callback: _onKeyDown, useTrickleDown: TrickleDown.TrickleDown);

            if ((groups & EventGroups.Pointer) != 0)
            {
                element.RegisterCallback(callback: _onPointerEnter);
                element.RegisterCallback(callback: _onPointerLeave);
            }

            if ((groups & EventGroups.Focus) != 0)
            {
                element.RegisterCallback(callback: _onFocusIn);
                element.RegisterCallback(callback: _onFocusOut);
            }

            // WHY trickle-down: a Button's click manipulator handles the pointer it presses with, and the right button
            // must reach this element whatever its children or manipulators do with the event on the way back up.
            if ((groups & EventGroups.Secondary) != 0)
            {
                element.RegisterCallback(callback: _onSecondaryDown, useTrickleDown: TrickleDown.TrickleDown);
                element.RegisterCallback(callback: _onSecondaryUp, useTrickleDown: TrickleDown.TrickleDown);
            }

            if ((groups & EventGroups.Scroll) != 0 && element is ScrollView view)
            {
                view.horizontalScroller.valueChanged += _onScrollerValueChanged;
                view.verticalScroller.valueChanged += _onScrollerValueChanged;
                _knownScroll = view.scrollOffset;
            }
        }

        private void Unregister(VisualElement element, EventGroups groups)
        {
            if ((groups & EventGroups.Click) != 0)
            {
                if (element is Button button)
                    button.clickable.clickedWithEventInfo -= _onButtonClicked;
                else
                    element.UnregisterCallback(callback: _onClick);
            }

            if ((groups & EventGroups.Value) != 0)
            {
                element.UnregisterCallback(callback: _onBoolChanged);
                element.UnregisterCallback(callback: _onFloatChanged);
                element.UnregisterCallback(callback: _onStringChanged);
                if (element is ListView list) list.selectedIndicesChanged -= _onSelectionChanged;
            }

            if ((groups & EventGroups.Submit) != 0)
                element.UnregisterCallback(callback: _onKeyDown, useTrickleDown: TrickleDown.TrickleDown);

            if ((groups & EventGroups.Pointer) != 0)
            {
                element.UnregisterCallback(callback: _onPointerEnter);
                element.UnregisterCallback(callback: _onPointerLeave);
            }

            if ((groups & EventGroups.Focus) != 0)
            {
                element.UnregisterCallback(callback: _onFocusIn);
                element.UnregisterCallback(callback: _onFocusOut);
            }

            if ((groups & EventGroups.Secondary) != 0)
            {
                element.UnregisterCallback(callback: _onSecondaryDown, useTrickleDown: TrickleDown.TrickleDown);
                element.UnregisterCallback(callback: _onSecondaryUp, useTrickleDown: TrickleDown.TrickleDown);
            }

            if ((groups & EventGroups.Scroll) != 0 && element is ScrollView view)
            {
                view.horizontalScroller.valueChanged -= _onScrollerValueChanged;
                view.verticalScroller.valueChanged -= _onScrollerValueChanged;
            }
        }

        private void OnClick(ClickEvent evt)
        {
            OnButtonClicked(evt: evt);
        }

        private void OnButtonClicked(EventBase evt)
        {
            if (SuppressNativeTouchClicks && evt is IPointerEvent pointer &&
                pointer.pointerType == UnityEngine.UIElements.PointerType.touch) return;
            Screen.Raise(handlers: _clicked, element: this, eventName: "Clicked");
        }

        private void OnBoolChanged(ChangeEvent<bool> evt)
        {
            if (evt.target == Record?.Element)
                Screen.Raise(handlers: _valueChanged, element: this, eventName: "ValueChanged");
        }

        private void OnFloatChanged(ChangeEvent<float> evt)
        {
            if (evt.target == Record?.Element)
                Screen.Raise(handlers: _valueChanged, element: this, eventName: "ValueChanged");
        }

        private void OnStringChanged(ChangeEvent<string> evt)
        {
            if (evt.target == Record?.Element)
                Screen.Raise(handlers: _valueChanged, element: this, eventName: "ValueChanged");
        }

        private void OnSelectionChanged(IEnumerable<int> indices)
        {
            Screen.Raise(handlers: _valueChanged, element: this, eventName: "ValueChanged");
        }

        private void OnTypingKeyDown(KeyDownEvent evt)
        {
            // WHY skipped then: the submit listener on the same field already filters the keystroke (so the opening
            // Enter never submits), and each event is checked once.
            if ((_registered & EventGroups.Submit) != 0 &&
                ReferenceEquals(objA: _registeredOn, objB: _typingKeyDownOn)) return;

            SwallowOpeningKeystroke(evt: evt);
        }

        private bool SwallowOpeningKeystroke(KeyDownEvent evt)
        {
            if (!_openingKeystroke.IsArmed
                || !_openingKeystroke.ShouldSwallow(keyCode: (int)evt.keyCode, character: evt.character,
                    frame: Time.frameCount))
                return false;

            evt.StopImmediatePropagation();
            VisualElement target = evt.target as VisualElement ?? Record?.Element;
            target?.focusController?.IgnoreEvent(evt: evt);
            return true;
        }

        private void OnKeyDown(KeyDownEvent evt)
        {
            if (SwallowOpeningKeystroke(evt: evt)) return;

            if (Record?.Element is TextField field && !field.multiline
                                                   && (evt.keyCode == KeyCode.Return
                                                       || evt.keyCode == KeyCode.KeypadEnter))
                Screen.Raise(handlers: _submitted, element: this, eventName: "Submitted");
        }

        private void OnSecondaryDown(PointerDownEvent evt)
        {
            if (evt.button == 1) Screen.Raise(handlers: _secondaryPressed, element: this, eventName: "SecondaryPressed");
        }

        private void OnSecondaryUp(PointerUpEvent evt)
        {
            if (evt.button == 1)
                Screen.Raise(handlers: _secondaryReleased, element: this, eventName: "SecondaryReleased");
        }

        private void OnPointerEnter(PointerEnterEvent evt)
        {
            Screen.Raise(handlers: _pointerEntered, element: this, eventName: "PointerEntered");
        }

        private void OnPointerLeave(PointerLeaveEvent evt)
        {
            Screen.Raise(handlers: _pointerExited, element: this, eventName: "PointerExited");
        }

        private void OnFocusIn(FocusInEvent evt)
        {
            if (_focused ||
                !RuntimeUiScreen.IsFocusWithin(record: Record, focused: evt.target as VisualElement)) return;

            _focused = true;
            Screen.Raise(handlers: _focusGained, element: this, eventName: "FocusGained");
        }

        private void OnFocusOut(FocusOutEvent evt)
        {
            if (!_focused ||
                RuntimeUiScreen.IsFocusWithin(record: Record, focused: evt.relatedTarget as VisualElement)) return;

            _focused = false;
            Screen.Raise(handlers: _focusLost, element: this, eventName: "FocusLost");
        }

        private void OnScrollerValueChanged(float value)
        {
            if (_applyingScroll || !(Record?.Element is ScrollView view)) return;

            Vector2 offset = view.scrollOffset;
            if (Mathf.Approximately(a: offset.x, b: _knownScroll.x) &&
                Mathf.Approximately(a: offset.y, b: _knownScroll.y)) return;

            _knownScroll = offset;
            Screen.Raise(handlers: _scrollChanged, element: this, eventName: "ScrollChanged");
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(f: value) && !float.IsInfinity(f: value);
        }

        private static int Count(Action<RuntimeUiElement> handlers)
        {
            return handlers == null ? 0 : handlers.GetInvocationList().Length;
        }
    }
}
