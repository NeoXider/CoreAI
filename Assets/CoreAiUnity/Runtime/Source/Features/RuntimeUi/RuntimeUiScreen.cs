using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.RuntimeUi
{
    /// <summary>
    /// One runtime screen: a UI Toolkit tree built from UXML text (or element by element), styled by the
    /// interpreter from USS text plus the host theme, and kept correct while the game runs. Replacing the
    /// USS restyles the same tree in place; replacing the UXML rebuilds it and carries over the values
    /// and handle state of elements whose names match. Nothing here runs per frame: styles change only
    /// on a replace, an API call or an interaction-state event.
    /// </summary>
    public sealed class RuntimeUiScreen
    {
        /// <summary>Class on every screen root.</summary>
        public const string ScreenClass = "cai-screen";

        /// <summary>Class on every list view row the host creates.</summary>
        public const string ListItemClass = "cai-list-item";

        private static readonly EventCallback<PointerEnterEvent, RuntimeUiNodeRecord> PointerEnterCallback =
            OnPointerEnter;

        private static readonly EventCallback<PointerLeaveEvent, RuntimeUiNodeRecord> PointerLeaveCallback =
            OnPointerLeave;

        private static readonly EventCallback<PointerDownEvent, RuntimeUiNodeRecord> PointerDownCallback =
            OnPointerDown;

        private static readonly EventCallback<PointerUpEvent, RuntimeUiNodeRecord> PointerUpCallback = OnPointerUp;

        private static readonly EventCallback<PointerCancelEvent, RuntimeUiNodeRecord> PointerCancelCallback =
            OnPointerCancel;

        private static readonly EventCallback<PointerCaptureOutEvent, RuntimeUiNodeRecord> CaptureOutCallback =
            OnCaptureOut;

        private static readonly EventCallback<FocusInEvent, RuntimeUiNodeRecord> FocusInCallback = OnFocusIn;

        private static readonly EventCallback<FocusOutEvent, RuntimeUiNodeRecord> FocusOutCallback = OnFocusOut;

        private static readonly EventCallback<ChangeEvent<bool>, RuntimeUiNodeRecord> CheckedCallback =
            OnCheckedChange;

        private readonly RuntimeUiHost _host;
        private readonly VisualElement _container;
        private readonly CoreAiWebGlTextInput _webText;
        private readonly bool _useScreenPixels;
        private float _panelUnitsPerPixel;
        private Vector2 _pixelViewport;
        private readonly List<UssStyleSheet> _sheets = new(capacity: 3);
        private readonly Dictionary<VisualElement, RuntimeUiNodeRecord> _byElement = new();
        private readonly List<RuntimeUiNodeRecord> _authored = new();
        private readonly List<RuntimeUiElement> _handles = new();
        private readonly Dictionary<string, UssComplexSelector> _selectorCache = new(comparer: StringComparer.Ordinal);
        private readonly UssResolvedStyle _scratch = new();
        private readonly List<string> _applyFailures = new();
        private readonly Dictionary<VisualElement, Label> _listRowLabels = new();
        private readonly HashSet<ListView> _configuredLists = new();
        private RuntimeUiDiagnosticList _diagnostics;
        private bool _buildingListRow;
        private UssStyleSheet _sheet = UssStyleSheet.Empty;
        private UxmlDocument _document;
        private UssStyleResolver _resolver;
        private EventCallback<GeometryChangedEvent> _onGeometryChanged;
        private Action<RuntimeUiScreen> _resized;

        internal RuntimeUiScreen(RuntimeUiHost host, string id, RuntimeUiScreenOptions options, long sequence)
        {
            _host = host;
            Id = id;
            Owner = options?.Owner;
            SortOrder = options?.SortOrder ?? 0;
            Sequence = sequence;
            _useScreenPixels = options?.UseScreenPixels ?? false;
            _container = new VisualElement { name = "cai-screen-layer-" + id, pickingMode = PickingMode.Ignore };
            _container.style.position = Position.Absolute;
            _container.style.left = 0f;
            _container.style.top = 0f;
            _container.style.right = 0f;
            _container.style.bottom = 0f;
            Root = new VisualElement { name = id, pickingMode = PickingMode.Ignore };
            _webText = CoreAiWebGlTextInput.Attach(root: Root);
            Root.AddToClassList(className: ScreenClass);
            _container.Add(child: Root);
            IsVisible = options?.Visible ?? true;
            _container.style.display = IsVisible ? DisplayStyle.Flex : DisplayStyle.None;
            _diagnostics = new RuntimeUiDiagnosticList(capacity: host.Limits.MaxDiagnostics);
            _resolver = new UssStyleResolver(diagnostics: _diagnostics);
        }

        /// <summary>Raised after a UXML replace rebuilt the tree (handles of matching names are already rebound).</summary>
        public event Action<RuntimeUiScreen> Rebuilt;

        /// <summary>Raised once when the screen is destroyed.</summary>
        public event Action<RuntimeUiScreen> Destroyed;

        /// <summary>
        /// Raised when the panel lays the screen root out at a new size (the panel was resized). Layers that
        /// place elements in pixels themselves (the Roblox GUI classes) lay out again on it.
        /// </summary>
        public event Action<RuntimeUiScreen> Resized
        {
            add
            {
                if (value == null || IsDestroyed) return;

                bool first = _resized == null;
                _resized += value;
                if (first)
                {
                    _onGeometryChanged ??= OnRootGeometryChanged;
                    Root.RegisterCallback(callback: _onGeometryChanged);
                }
            }
            remove
            {
                if (value == null || _resized == null) return;

                _resized -= value;
                if (_resized == null) Root.UnregisterCallback(callback: _onGeometryChanged);
            }
        }

        /// <summary>The viewport width in this screen's layout units, including while hidden.</summary>
        public float Width =>
            IsDestroyed ? 0f : _useScreenPixels ? ReadPixelViewport().x
                : ViewportDimension(root: Root.layout.width, layer: _host.LayerRootElement.layout.width);

        /// <summary>The viewport height in this screen's layout units, including while hidden.</summary>
        public float Height =>
            IsDestroyed ? 0f : _useScreenPixels ? ReadPixelViewport().y
                : ViewportDimension(root: Root.layout.height, layer: _host.LayerRootElement.layout.height);

        private Vector4 _deviceSafeClip;

        /// <summary>Applies a clip in screen pixels while preserving the root's full viewport origin.</summary>
        public void SetDeviceSafeClip(float left, float top, float right, float bottom)
        {
            if (!_useScreenPixels || IsDestroyed) return;
            _deviceSafeClip = new Vector4(x: left, y: top, z: right, w: bottom);
            float scale = _host.LayerRootElement.panel?.scaledPixelsPerPoint ?? 1f;
            ApplyDeviceSafeClip(unitsPerPixel: scale > 0f ? 1f / scale : 1f);
        }

        private void ApplyDeviceSafeClip(float unitsPerPixel)
        {
            Vector4 clip = _deviceSafeClip * unitsPerPixel;
            _container.style.left = clip.x;
            _container.style.top = clip.y;
            _container.style.right = clip.z;
            _container.style.bottom = clip.w;
            _container.style.overflow = clip == Vector4.zero ? Overflow.Visible : Overflow.Hidden;
            Root.style.left = -clip.x;
            Root.style.top = -clip.y;
        }

        private Vector2 ReadPixelViewport()
        {
            VisualElement layer = _host.LayerRootElement;
            float pixelsPerPoint = FiniteOrZero(value: layer.panel?.scaledPixelsPerPoint ?? 0f);
            float unitsPerPixel = pixelsPerPoint > 0f ? 1f / pixelsPerPoint : 1f;
            PanelSettings settings = _host.RenderPanelSettings;
            Vector2 viewport;
            if (settings != null)
            {
                RenderTexture target = settings.targetTexture;
                viewport = target != null
                    ? new Vector2(x: target.width, y: target.height)
                    : new Vector2(x: Screen.width, y: Screen.height);
            }
            else
            {
                viewport = new Vector2(x: Mathf.Round(f: FiniteOrZero(value: layer.layout.width) / unitsPerPixel),
                    y: Mathf.Round(f: FiniteOrZero(value: layer.layout.height) / unitsPerPixel));
            }

            if (_panelUnitsPerPixel != unitsPerPixel || !_pixelViewport.Equals(other: viewport))
            {
                _panelUnitsPerPixel = unitsPerPixel;
                _pixelViewport = viewport;
                // WHY: layout, scrolling and text measurement all stay in screen pixels below this root.
                Root.style.position = Position.Absolute;
                ApplyDeviceSafeClip(unitsPerPixel: unitsPerPixel);
                Root.style.width = viewport.x;
                Root.style.height = viewport.y;
                Root.style.transformOrigin = new TransformOrigin(x: 0f, y: 0f);
                Root.style.scale = new Scale(scale: new Vector3(x: unitsPerPixel, y: unitsPerPixel, z: 1f));
            }

            return viewport;
        }

        private float ViewportDimension(float root, float layer)
        {
            float measured = IsVisible ? FiniteOrZero(value: root) : 0f;
            return measured > 0f ? measured : FiniteOrZero(value: layer);
        }

        /// <summary>Screen id, unique in its host.</summary>
        public string Id { get; }

        /// <summary>Owner tag given at creation (a mod id, say), or null.</summary>
        public string Owner { get; }

        /// <summary>Draw order against other screens; higher is on top.</summary>
        public int SortOrder { get; private set; }

        /// <summary>True while shown.</summary>
        public bool IsVisible { get; private set; }

        /// <summary>True after <see cref="Destroy"/>.</summary>
        public bool IsDestroyed { get; private set; }

        /// <summary>The styled root of the screen (class <see cref="ScreenClass"/>, matched by <c>:root</c>).</summary>
        public VisualElement Root { get; }

        /// <summary>Tests visual ownership against the topmost screen overlay.</summary>
        public bool OwnsTouchAt(VisualElement element, float x, float y)
        {
            if (element?.panel == null || !_host.TryPickPointer(x: x, y: y, target: out VisualElement picked))
                return false;
            return picked != null && (ReferenceEquals(objA: element, objB: picked) || element.Contains(child: picked));
        }

        /// <summary>The handle of the screen root, to create elements under it or style it.</summary>
        public RuntimeUiElement RootElement => RootRecord == null ? null : GetHandle(record: RootRecord);

        /// <summary>The current UXML text.</summary>
        public string UxmlText { get; private set; } = string.Empty;

        /// <summary>The current USS text.</summary>
        public string UssText { get; private set; } = string.Empty;

        /// <summary>Reports of the last replace (parsers and cascade) plus API reports since.</summary>
        public IReadOnlyList<RuntimeUiDiagnostic> Diagnostics => _diagnostics.Items;

        /// <summary>Authored elements (markup and API-created), the root excluded.</summary>
        public int ElementCount => _authored.Count;

        /// <summary>Increments on every rebuild of the tree.</summary>
        public int BuildVersion { get; private set; }

        /// <summary>Increments on every full restyle.</summary>
        public int StyleVersion { get; private set; }

        internal long Sequence { get; }

        internal int StackIndex { get; set; } = -1;

        internal bool HiddenByStack { get; set; }

        internal VisualElement Container => _container;

        internal RuntimeUiNodeRecord RootRecord { get; private set; }

        internal RuntimeUiElementFactory Factory => _host.Factory;

        internal int LiveCallbackCount { get; private set; }

        internal int LiveHandleRegistrationCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _handles.Count; i++)
                    if (_handles[index: i].HasRegisteredEvents)
                        count++;

                return count;
            }
        }

        internal int LiveSubscriberCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _handles.Count; i++) count += _handles[index: i].SubscriberCount;

                return count;
            }
        }

        /// <summary>Replaces the USS: the same tree is restyled; element state, classes and handles are untouched.</summary>
        public RuntimeUiResult ReplaceUss(string uss)
        {
            if (IsDestroyed) return DestroyedResult();

            if (!_host.CheckTextSize(text: uss, refused: out RuntimeUiResult refused)) return refused;

            ResetDiagnostics();
            _sheet = UssStyleSheet.Parse(text: uss, limits: _host.Limits);
            UssText = uss ?? string.Empty;
            _diagnostics.AddRange(other: _document?.Diagnostics);
            _diagnostics.AddRange(other: _sheet.Diagnostics);
            RebuildSheetList();
            RefreshTrackingAll();
            RestyleAll();
            _host.LogOperation(screen: this, operation: "ReplaceUss", diagnostics: _diagnostics);
            return RuntimeUiResult.Ok(screen: this, diagnostics: _diagnostics.ToArray());
        }

        /// <summary>Replaces the UXML: the tree is rebuilt, values and handles of matching names carry over.</summary>
        public RuntimeUiResult ReplaceUxml(string uxml)
        {
            return Replace(uxml: uxml, uss: null, replaceUss: false);
        }

        /// <summary>Replaces both texts in one rebuild.</summary>
        public RuntimeUiResult Replace(string uxml, string uss)
        {
            return Replace(uxml: uxml, uss: uss, replaceUss: true);
        }

        /// <summary>The first authored element matching a selector (document order), or null.</summary>
        public RuntimeUiElement Query(string selector)
        {
            return RootRecord == null ? null : QueryFrom(start: RootRecord, selector: selector, includeStart: true);
        }

        /// <summary>Appends every authored element matching a selector to <paramref name="results"/>; returns how many.</summary>
        public int QueryAll(string selector, List<RuntimeUiElement> results)
        {
            if (results == null || RootRecord == null ||
                !TryGetSelector(selector: selector, parsed: out UssComplexSelector parsed)) return 0;

            int before = results.Count;
            CollectMatches(record: RootRecord, selector: parsed, results: results, includeSelf: true);
            return results.Count - before;
        }

        /// <summary>The first authored element with a name, or null.</summary>
        public RuntimeUiElement GetElement(string name)
        {
            if (string.IsNullOrEmpty(value: name)) return null;

            for (int i = 0; i < _authored.Count; i++)
                if (_authored[index: i].Name == name)
                    return GetHandle(record: _authored[index: i]);

            return null;
        }

        /// <summary>
        /// Creates an element of a kind under <paramref name="parent"/> (the screen root when null) without
        /// any markup. It is styled by the current USS and theme like a markup element; a UXML replace
        /// rebuilds the tree from the markup, so API-created elements live until the next one.
        /// </summary>
        /// <returns>The handle, or null when the screen is full, destroyed or the parent is detached (reported).</returns>
        public RuntimeUiElement CreateElement(RuntimeUiElementKind kind, RuntimeUiElement parent = null,
            string name = null)
        {
            if (IsDestroyed || RootRecord == null) return null;

            RuntimeUiNodeRecord parentRecord = parent == null ? RootRecord : parent.Record;
            if (parentRecord == null || parentRecord.Screen != this)
            {
                AddDiagnostic(code: RuntimeUiDiagnosticCodes.UiElementDetached, source: RuntimeUiSource.Api,
                    message: "CreateElement: the parent " + parent + " is not a live element of screen '" + Id + "'");
                return null;
            }

            if (kind == RuntimeUiElementKind.Placeholder || kind == RuntimeUiElementKind.TemplateContainer)
            {
                AddDiagnostic(code: RuntimeUiDiagnosticCodes.UiUnsupportedOperation, source: RuntimeUiSource.Api,
                    message: "CreateElement: " + kind + " is created by markup only");
                return null;
            }

            if (_authored.Count >= _host.Options.MaxElementsPerScreen)
            {
                AddDiagnostic(code: RuntimeUiDiagnosticCodes.UiElementLimit, source: RuntimeUiSource.Api,
                    message: "screen '" + Id + "' already holds " + _authored.Count + " elements");
                return null;
            }

            VisualElement element = Factory.Create(kind: kind);
            if (!string.IsNullOrEmpty(value: name)) element.name = name;

            parentRecord.Element.Add(child: element);
            VisualElement physicalParent = element.hierarchy.parent;
            if (physicalParent == null ||
                !_byElement.TryGetValue(key: physicalParent, value: out RuntimeUiNodeRecord recordParent))
                recordParent = parentRecord;

            Dictionary<VisualElement, RuntimeUiAuthoredElement> authored = new()
            {
                { element, new RuntimeUiAuthoredElement(kind: kind, inlineStyle: null, node: null) }
            };
            RuntimeUiNodeRecord record = AddRecord(element: element, parent: recordParent, authored: authored);
            record.NameOccurrence = CountNamed(name: record.Name, except: record);
            RefreshTrackingSubtree(record: record);
            Restyle(record: record, subtree: true);
            return GetHandle(record: record);
        }

        /// <summary>Removes an element and its subtree; the screen root cannot be removed.</summary>
        public bool RemoveElement(RuntimeUiElement element)
        {
            RuntimeUiNodeRecord record = element?.Record;
            if (IsDestroyed || record == null || record.Screen != this || record == RootRecord) return false;

            ReleaseSubtree(record: record, detachHandles: true);
            record.Parent?.Children.Remove(item: record);
            record.Element.RemoveFromHierarchy();
            return true;
        }

        /// <summary>Shows the screen.</summary>
        public void Show()
        {
            SetVisible(visible: true);
        }

        /// <summary>Hides the screen (it keeps its state and stays queryable).</summary>
        public void Hide()
        {
            SetVisible(visible: false);
        }

        /// <summary>Changes the draw order against other screens.</summary>
        public void SetSortOrder(int sortOrder)
        {
            if (IsDestroyed || SortOrder == sortOrder) return;

            SortOrder = sortOrder;
            _host.SortScreens();
        }

        /// <summary>Destroys the screen: callbacks, handles and elements are released.</summary>
        public void Destroy()
        {
            if (!IsDestroyed) _host.DestroyScreen(screen: this);
        }

        internal void InitialBuild(string uxml, string uss)
        {
            Replace(uxml: uxml, uss: uss, replaceUss: true);
        }

        internal RuntimeUiResult Replace(string uxml, string uss, bool replaceUss)
        {
            if (IsDestroyed) return DestroyedResult();

            if (!_host.CheckTextSize(text: uxml, refused: out RuntimeUiResult refused)
                || (replaceUss && !_host.CheckTextSize(text: uss, refused: out refused)))
                return refused;

            UxmlDocument document = UxmlParser.Parse(text: uxml, options: new UxmlParseOptions
            {
                Limits = _host.Limits,
                TemplateResolver = _host.Templates
            });
            if (document.ElementCount > _host.Options.MaxElementsPerScreen)
                return RuntimeUiResult.Fail(errorCode: RuntimeUiDiagnosticCodes.UiElementLimit,
                    error: "the markup builds " + document.ElementCount + " elements; a screen holds at most " +
                           _host.Options.MaxElementsPerScreen, screen: this, diagnostics: document.Diagnostics);

            ResetDiagnostics();
            if (replaceUss)
            {
                _sheet = UssStyleSheet.Parse(text: uss, limits: _host.Limits);
                UssText = uss ?? string.Empty;
            }

            _document = document;
            UxmlText = uxml ?? string.Empty;
            _diagnostics.AddRange(other: document.Diagnostics);
            _diagnostics.AddRange(other: _sheet.Diagnostics);
            RebuildSheetList();
            Rebuild(document: document);
            _host.LogOperation(screen: this, operation: replaceUss ? "Replace" : "ReplaceUxml",
                diagnostics: _diagnostics);
            Rebuilt?.Invoke(obj: this);
            return RuntimeUiResult.Ok(screen: this, diagnostics: _diagnostics.ToArray());
        }

        internal void OnThemeChanged()
        {
            if (IsDestroyed) return;

            RebuildSheetList();
            RefreshTrackingAll();
            RestyleAll();
        }

        internal void SetStackPosition(int index)
        {
            StackIndex = index;
        }

        internal void SetVisible(bool visible)
        {
            if (!visible) _webText?.CloseWhenHidden();
            if (IsDestroyed || IsVisible == visible) return;

            IsVisible = visible;
            _container.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            if (!visible) _host.ReleaseFocusWithin(container: _container);
        }

        internal void DestroyInternal()
        {
            _webText?.Dispose();
            if (IsDestroyed) return;

            _host.ReleaseFocusWithin(container: _container);
            if (_resized != null)
            {
                Root.UnregisterCallback(callback: _onGeometryChanged);
                _resized = null;
            }

            for (int i = 0; i < _handles.Count; i++) _handles[index: i].Detach(clearSubscribers: true);

            _handles.Clear();
            if (RootRecord != null) ReleaseSubtree(record: RootRecord, detachHandles: false);

            _configuredLists.Clear();
            _authored.Clear();
            _byElement.Clear();
            _listRowLabels.Clear();
            RootRecord = null;
            Root.Clear();
            _container.RemoveFromHierarchy();
            IsDestroyed = true;
            Rebuilt = null;
            Action<RuntimeUiScreen> destroyed = Destroyed;
            Destroyed = null;
            destroyed?.Invoke(obj: this);
        }

        internal RuntimeUiElement GetHandle(RuntimeUiNodeRecord record)
        {
            if (record.Handle != null) return record.Handle;

            RuntimeUiElement handle = new(screen: this, record: record);
            record.Handle = handle;
            _handles.Add(item: handle);
            return handle;
        }

        internal RuntimeUiElement QueryFrom(RuntimeUiNodeRecord start, string selector)
        {
            return QueryFrom(start: start, selector: selector, includeStart: false);
        }

        internal void AddDiagnostic(string code, RuntimeUiSource source, string message)
        {
            _diagnostics.Add(code: code, severity: RuntimeUiDiagnosticSeverity.Warning, source: source, line: 0,
                column: 0, message: message);
        }

        internal void AddDiagnostics(RuntimeUiDiagnosticList reports)
        {
            _diagnostics.AddRange(other: reports.Items);
        }

        internal void Raise(Action<RuntimeUiElement> handlers, RuntimeUiElement element, string eventName)
        {
            if (handlers == null) return;

            Delegate[] list = handlers.GetInvocationList();
            for (int i = 0; i < list.Length; i++)
                try
                {
                    ((Action<RuntimeUiElement>)list[i])(obj: element);
                }
                catch (Exception exception)
                {
                    _host.ReportHandlerException(screen: this, element: element, eventName: eventName,
                        exception: exception);
                }
        }

        internal void RestyleSubtree(RuntimeUiNodeRecord record)
        {
            Restyle(record: record, subtree: true);
        }

        internal void RestyleAfterOverride(RuntimeUiNodeRecord record, bool subtree)
        {
            Restyle(record: record, subtree: subtree);
        }

        /// <summary>How many times an element ran the whole cascade (selector matching and every property applied).</summary>
        internal int RestyleCount { get; private set; }

        /// <summary>How many typed writes were applied as the one property they set, without the cascade.</summary>
        internal int TypedOverrideCount { get; private set; }

        /// <summary>
        /// Applies a typed override of one longhand: an override wins over every rule, pseudo-state and inline
        /// style, so the cascade would resolve exactly this value, and only this property is written onto the
        /// element's inline style. <c>display</c> still restyles, because it decides <see cref="RuntimeUiNodeRecord.DisplayNone"/>.
        /// </summary>
        /// <remarks>
        /// WHY not the cascade: the Roblox GUI layer writes typed styles every frame (a minimap's colours, a tween),
        /// and a restyle matches every candidate rule of three sheets and re-applies every resolved property, about
        /// 17 microseconds per write on desktop .NET before the applier runs; a thousand cells repainted a frame paid
        /// that a thousand times. A colour write now touches one inline property, so UI Toolkit repaints the element
        /// and lays nothing out.
        /// </remarks>
        internal void ApplyTypedOverride(RuntimeUiNodeRecord record, UssPropertyId property, UssValue value)
        {
            if (property == UssPropertyId.Display)
            {
                Restyle(record: record, subtree: false);
                return;
            }

            TypedOverrideCount++;
            if (_host.Applier.Apply(style: record.Element.style, id: property, value: value, error: out string error))
            {
                record.Applied.Add(id: property);
                return;
            }

            if (error != null)
                _diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssUnresolvedAsset,
                    severity: RuntimeUiDiagnosticSeverity.Warning, source: RuntimeUiSource.Api, line: 0, column: 0,
                    message: error);
        }

        internal void RefreshTrackingAndRestyle(RuntimeUiNodeRecord record)
        {
            RefreshTracking(record: record);
            Restyle(record: record, subtree: true);
        }

        internal void OnCheckedChanged(RuntimeUiNodeRecord record, bool isChecked)
        {
            if ((record.TrackedStates & UssPseudoState.Checked) == 0) return;

            SetState(record: record, state: UssPseudoState.Checked, on: isChecked);
        }

        internal bool TryResolveStyle(RuntimeUiNodeRecord record, UssPropertyId property, out UssValue value)
        {
            UssCustomProperties inherited = record.Parent?.Scope ?? _host.Theme.Scope;
            _resolver.Resolve(sheets: _sheets, defaultSheetCount: 2, element: record, inherited: inherited,
                inline: record.Authored?.InlineStyle,
                overrides: record.Handle?.StyleOverrides, output: _scratch);
            return _scratch.TryGet(id: property, value: out value);
        }

        internal void SortSiblings(RuntimeUiNodeRecord record)
        {
            VisualElement parent = record.Element.hierarchy.parent;
            if (parent == null) return;

            int count = parent.hierarchy.childCount;
            List<((int Z, int SiblingIndex, int PhysicalIndex) Key, VisualElement Element)> order = new(capacity: count);
            for (int i = 0; i < count; i++)
            {
                VisualElement child = parent.hierarchy[key: i];
                _byElement.TryGetValue(key: child, value: out RuntimeUiNodeRecord childRecord);
                int z = childRecord?.Handle?.GetZOrderOrDefault() ?? 0;
                int siblingIndex = childRecord?.Handle?.SiblingOrder ?? i;
                order.Add(item: ((z, siblingIndex, i), child));
            }

            order.Sort(comparison: static (left, right) => left.Key.CompareTo(other: right.Key));

            for (int i = 0; i < order.Count; i++) order[index: i].Element.BringToFront();
        }

        internal void ConfigureListView(RuntimeUiNodeRecord record)
        {
            if (record.Element is not ListView list || _configuredLists.Contains(item: list)) return;

            UxmlNode template = record.Authored?.Node?.ItemTemplate;
            _configuredLists.Add(item: list);
            list.makeItem = () => MakeListItem(listRecord: record, template: template);
            list.bindItem = (item, index) => BindListItem(listRecord: record, row: item, index: index);
            list.destroyItem = item => DestroyListItem(row: item);
        }

        /// <summary>Drives an interaction state the way the pointer and focus callbacks do (tests only).</summary>
        internal void SetPseudoStateForTesting(RuntimeUiElement element, UssPseudoState state, bool on)
        {
            if (element?.Record != null && element.Record.Screen == this)
                SetState(record: element.Record, state: state, on: on);
        }

        internal static bool IsFocusWithin(RuntimeUiNodeRecord record, VisualElement focused)
        {
            if (record == null || focused == null) return false;

            VisualElement element = record.Element;
            if (focused == element) return true;

            bool composite = element is TextField || element is Slider || element is Toggle;
            return composite && element.Contains(child: focused);
        }

        private void OnRootGeometryChanged(GeometryChangedEvent evt)
        {
            if (evt.oldRect.width.Equals(obj: evt.newRect.width) &&
                evt.oldRect.height.Equals(obj: evt.newRect.height)) return;

            _resized?.Invoke(obj: this);
        }

        private static float FiniteOrZero(float value)
        {
            return float.IsNaN(f: value) || float.IsInfinity(f: value) ? 0f : value;
        }

        private RuntimeUiResult DestroyedResult()
        {
            return RuntimeUiResult.Fail(errorCode: RuntimeUiDiagnosticCodes.UiScreenDestroyed,
                error: "the screen '" + Id + "' was destroyed");
        }

        private void ResetDiagnostics()
        {
            _diagnostics = new RuntimeUiDiagnosticList(capacity: _host.Limits.MaxDiagnostics);
            _resolver = new UssStyleResolver(diagnostics: _diagnostics);
        }

        private void RebuildSheetList()
        {
            _sheets.Clear();
            _sheets.Add(item: _host.HostBaseSheet);
            _sheets.Add(item: _host.Theme.BaseSheet);
            _sheets.Add(item: _sheet);
        }

        private void Rebuild(UxmlDocument document)
        {
            Dictionary<string, List<SavedState>> saved = SnapshotState();
            RuntimeUiPropertyMask rootApplied = default;
            if (RootRecord != null)
            {
                rootApplied = RootRecord.Applied;
                ReleaseSubtree(record: RootRecord, detachHandles: false);
            }

            _authored.Clear();
            _byElement.Clear();
            _listRowLabels.Clear();
            _configuredLists.Clear();
            Root.Clear();

            Dictionary<VisualElement, RuntimeUiAuthoredElement> authored = new();
            authored[key: Root] = new RuntimeUiAuthoredElement(kind: RuntimeUiElementKind.VisualElement,
                inlineStyle: null, node: null);
            for (int i = 0; i < document.Root.Children.Count; i++)
                Root.Add(child: Factory.Build(node: document.Root.Children[index: i], authored: authored,
                    diagnostics: _diagnostics));

            // WHY: the root element survives the rebuild with the inline styles of the last pass, so its
            // record must inherit that mask - otherwise a rule dropped by the new texts would linger on it.
            RootRecord =
                new RuntimeUiNodeRecord(screen: this, element: Root, parent: null, authored: authored[key: Root])
                {
                    PseudoStates = UssPseudoState.Root,
                    Applied = rootApplied
                };
            _byElement[key: Root] = RootRecord;
            BuildChildRecords(parent: RootRecord, authored: authored);
            AssignNameOccurrences();
            RebindHandles();
            RestoreState(saved: saved);
            for (int i = 0; i < _authored.Count; i++)
                if (_authored[index: i].Kind == RuntimeUiElementKind.ListView)
                    ConfigureListView(record: _authored[index: i]);

            RefreshTrackingAll();
            RestyleAll();
            for (int i = 0; i < _handles.Count; i++)
                if (_handles[index: i].HasZOrder && _handles[index: i].Record != null)
                    SortSiblings(record: _handles[index: i].Record);

            BuildVersion++;
        }

        private void BuildChildRecords(RuntimeUiNodeRecord parent,
            Dictionary<VisualElement, RuntimeUiAuthoredElement> authored)
        {
            VisualElement element = parent.Element;
            int count = element.hierarchy.childCount;
            for (int i = 0; i < count; i++)
                AddRecord(element: element.hierarchy[key: i], parent: parent, authored: authored);
        }

        private RuntimeUiNodeRecord AddRecord(VisualElement element, RuntimeUiNodeRecord parent,
            Dictionary<VisualElement, RuntimeUiAuthoredElement> authored)
        {
            authored.TryGetValue(key: element, value: out RuntimeUiAuthoredElement info);
            RuntimeUiNodeRecord record = new(screen: this, element: element, parent: parent, authored: info);
            parent.Children.Add(item: record);
            _byElement[key: element] = record;
            if (info != null && !_buildingListRow) _authored.Add(item: record);

            BuildChildRecords(parent: record, authored: authored);
            return record;
        }

        private void AssignNameOccurrences()
        {
            Dictionary<string, int> counts = new(comparer: StringComparer.Ordinal);
            for (int i = 0; i < _authored.Count; i++)
            {
                string name = _authored[index: i].Name;
                if (string.IsNullOrEmpty(value: name)) continue;

                counts.TryGetValue(key: name, value: out int occurrence);
                _authored[index: i].NameOccurrence = occurrence;
                counts[key: name] = occurrence + 1;
            }
        }

        private int CountNamed(string name, RuntimeUiNodeRecord except)
        {
            if (string.IsNullOrEmpty(value: name)) return 0;

            int count = 0;
            for (int i = 0; i < _authored.Count; i++)
                if (_authored[index: i] != except && _authored[index: i].Name == name)
                    count++;

            return count;
        }

        private void RebindHandles()
        {
            for (int i = _handles.Count - 1; i >= 0; i--)
            {
                RuntimeUiElement handle = _handles[index: i];
                RuntimeUiNodeRecord target = null;
                if (handle.Record != null && handle.Record.Element == Root)
                {
                    target = RootRecord;
                }
                else if (handle.BindName != null)
                {
                    target = FindNamed(name: handle.BindName, occurrence: handle.BindOccurrence);
                    if (target != null && target.Kind != handle.Kind) target = null;
                }

                if (target == null || target.Handle != null)
                {
                    handle.Detach(clearSubscribers: true);
                    _handles.RemoveAt(index: i);
                    continue;
                }

                handle.Retarget(record: target);
            }
        }

        private RuntimeUiNodeRecord FindNamed(string name, int occurrence)
        {
            for (int i = 0; i < _authored.Count; i++)
            {
                RuntimeUiNodeRecord record = _authored[index: i];
                if (record.Name == name && record.NameOccurrence == occurrence) return record;
            }

            return null;
        }

        private Dictionary<string, List<SavedState>> SnapshotState()
        {
            Dictionary<string, List<SavedState>> saved = new(comparer: StringComparer.Ordinal);
            for (int i = 0; i < _authored.Count; i++)
            {
                RuntimeUiNodeRecord record = _authored[index: i];
                string name = record.Name;
                if (string.IsNullOrEmpty(value: name)) continue;

                SavedState state = new() { Kind = record.Kind, Occurrence = record.NameOccurrence };
                switch (record.Element)
                {
                    case Toggle toggle:
                        state.Bool = toggle.value;
                        break;
                    case Slider slider:
                        state.Number = slider.value;
                        break;
                    case TextField field:
                        state.Text = field.value;
                        break;
                    case ScrollView view:
                        state.Scroll = view.scrollOffset;
                        break;
                    default:
                        continue;
                }

                if (!saved.TryGetValue(key: name, value: out List<SavedState> list))
                {
                    list = new List<SavedState>();
                    saved[key: name] = list;
                }

                list.Add(item: state);
            }

            return saved;
        }

        private void RestoreState(Dictionary<string, List<SavedState>> saved)
        {
            if (saved.Count == 0) return;

            for (int i = 0; i < _authored.Count; i++)
            {
                RuntimeUiNodeRecord record = _authored[index: i];
                string name = record.Name;
                if (string.IsNullOrEmpty(value: name) ||
                    !saved.TryGetValue(key: name, value: out List<SavedState> states)) continue;

                for (int s = 0; s < states.Count; s++)
                {
                    SavedState state = states[index: s];
                    if (state.Occurrence != record.NameOccurrence || state.Kind != record.Kind) continue;

                    switch (record.Element)
                    {
                        case Toggle toggle:
                            toggle.SetValueWithoutNotify(newValue: state.Bool);
                            break;
                        case Slider slider:
                            slider.SetValueWithoutNotify(newValue: state.Number);
                            break;
                        case TextField field:
                            field.SetValueWithoutNotify(newValue: state.Text ?? string.Empty);
                            break;
                        case ScrollView view:
                            view.scrollOffset = state.Scroll;
                            break;
                    }

                    break;
                }
            }
        }

        private void RefreshTrackingAll()
        {
            if (RootRecord != null) RefreshTrackingSubtree(record: RootRecord);
        }

        private void RefreshTrackingSubtree(RuntimeUiNodeRecord record)
        {
            RefreshTracking(record: record);
            for (int i = 0; i < record.Children.Count; i++) RefreshTrackingSubtree(record: record.Children[index: i]);
        }

        private void RefreshTracking(RuntimeUiNodeRecord record)
        {
            UssPseudoState tracked = UssPseudoState.None;
            bool affectsDescendants = false;
            for (int i = 0; i < _sheets.Count; i++)
            {
                tracked |= _sheets[index: i].TrackedStatesFor(element: record, affectsDescendants: out bool affects);
                affectsDescendants |= affects;
            }

            record.StateAffectsDescendants = affectsDescendants;
            if (tracked == record.TrackedStates &&
                record.CallbacksRegistered == (tracked != UssPseudoState.None)) return;

            UnregisterStateCallbacks(record: record);
            record.TrackedStates = tracked;
            RegisterStateCallbacks(record: record);
        }

        private void RegisterStateCallbacks(RuntimeUiNodeRecord record)
        {
            UssPseudoState tracked = record.TrackedStates;
            if (tracked == UssPseudoState.None) return;

            VisualElement element = record.Element;
            if ((tracked & (UssPseudoState.Hover | UssPseudoState.Active)) != 0)
            {
                element.RegisterCallback(callback: PointerEnterCallback, userArgs: record);
                element.RegisterCallback(callback: PointerLeaveCallback, userArgs: record);
                LiveCallbackCount += 2;
            }

            if ((tracked & UssPseudoState.Active) != 0)
            {
                element.RegisterCallback(callback: PointerDownCallback, userArgs: record,
                    useTrickleDown: TrickleDown.TrickleDown);
                element.RegisterCallback(callback: PointerUpCallback, userArgs: record,
                    useTrickleDown: TrickleDown.TrickleDown);
                element.RegisterCallback(callback: PointerCancelCallback, userArgs: record);
                element.RegisterCallback(callback: CaptureOutCallback, userArgs: record);
                LiveCallbackCount += 4;
            }

            if ((tracked & UssPseudoState.Focus) != 0)
            {
                element.RegisterCallback(callback: FocusInCallback, userArgs: record);
                element.RegisterCallback(callback: FocusOutCallback, userArgs: record);
                LiveCallbackCount += 2;
            }

            if ((tracked & UssPseudoState.Checked) != 0 && element is Toggle toggle)
            {
                element.RegisterCallback(callback: CheckedCallback, userArgs: record);
                LiveCallbackCount++;
                record.PseudoStates = toggle.value
                    ? record.PseudoStates | UssPseudoState.Checked
                    : record.PseudoStates & ~UssPseudoState.Checked;
            }

            record.CallbacksRegistered = true;
        }

        private void UnregisterStateCallbacks(RuntimeUiNodeRecord record)
        {
            if (!record.CallbacksRegistered) return;

            UssPseudoState tracked = record.TrackedStates;
            VisualElement element = record.Element;
            if ((tracked & (UssPseudoState.Hover | UssPseudoState.Active)) != 0)
            {
                element.UnregisterCallback(callback: PointerEnterCallback);
                element.UnregisterCallback(callback: PointerLeaveCallback);
                LiveCallbackCount -= 2;
            }

            if ((tracked & UssPseudoState.Active) != 0)
            {
                element.UnregisterCallback(callback: PointerDownCallback, useTrickleDown: TrickleDown.TrickleDown);
                element.UnregisterCallback(callback: PointerUpCallback, useTrickleDown: TrickleDown.TrickleDown);
                element.UnregisterCallback(callback: PointerCancelCallback);
                element.UnregisterCallback(callback: CaptureOutCallback);
                LiveCallbackCount -= 4;
            }

            if ((tracked & UssPseudoState.Focus) != 0)
            {
                element.UnregisterCallback(callback: FocusInCallback);
                element.UnregisterCallback(callback: FocusOutCallback);
                LiveCallbackCount -= 2;
            }

            if ((tracked & UssPseudoState.Checked) != 0 && element is Toggle)
            {
                element.UnregisterCallback(callback: CheckedCallback);
                LiveCallbackCount--;
            }

            record.CallbacksRegistered = false;
            record.PseudoStates &= UssPseudoState.Root | UssPseudoState.Disabled;
        }

        private void ReleaseSubtree(RuntimeUiNodeRecord record, bool detachHandles)
        {
            UnregisterStateCallbacks(record: record);
            if (record.Handle != null && detachHandles)
            {
                RuntimeUiElement handle = record.Handle;
                handle.Detach(clearSubscribers: true);
                _handles.Remove(item: handle);
            }

            if (detachHandles)
            {
                _authored.Remove(item: record);
                _byElement.Remove(key: record.Element);
                _listRowLabels.Remove(key: record.Element);
            }

            if (record.Element is ListView list && _configuredLists.Remove(item: list)) list.itemsSource = null;

            for (int i = 0; i < record.Children.Count; i++)
                ReleaseSubtree(record: record.Children[index: i], detachHandles: detachHandles);
        }

        private void RestyleAll()
        {
            if (RootRecord == null) return;

            Restyle(record: RootRecord, subtree: true);
            StyleVersion++;
        }

        private void Restyle(RuntimeUiNodeRecord record, bool subtree)
        {
            RestyleCount++;
            UssCustomProperties before = record.Scope;
            UssCustomProperties inherited = record.Parent?.Scope ?? _host.Theme.Scope;
            bool disabled = !record.Element.enabledInHierarchy;
            record.PseudoStates = disabled
                ? record.PseudoStates | UssPseudoState.Disabled
                : record.PseudoStates & ~UssPseudoState.Disabled;
            _resolver.Resolve(sheets: _sheets, defaultSheetCount: 2, element: record, inherited: inherited,
                inline: record.Authored?.InlineStyle,
                overrides: record.Handle?.StyleOverrides, output: _scratch);
            _applyFailures.Clear();
            record.DisplayNone = _host.Applier.Apply(element: record.Element, resolved: _scratch,
                applied: ref record.Applied, failures: _applyFailures);
            for (int i = 0; i < _applyFailures.Count; i++)
                _diagnostics.Add(code: RuntimeUiDiagnosticCodes.UssUnresolvedAsset,
                    severity: RuntimeUiDiagnosticSeverity.Warning,
                    source: RuntimeUiSource.Uss, line: 0, column: 0, message: _applyFailures[index: i]);

            record.Scope = _scratch.CustomProperties;
            if (!subtree && ReferenceEquals(objA: before, objB: record.Scope)) return;

            for (int i = 0; i < record.Children.Count; i++) Restyle(record: record.Children[index: i], subtree: true);
        }

        private void SetState(RuntimeUiNodeRecord record, UssPseudoState state, bool on)
        {
            UssPseudoState next = on ? record.PseudoStates | state : record.PseudoStates & ~state;
            if (next == record.PseudoStates) return;

            record.PseudoStates = next;
            Restyle(record: record, subtree: record.StateAffectsDescendants);
        }

        private RuntimeUiElement QueryFrom(RuntimeUiNodeRecord start, string selector, bool includeStart)
        {
            if (!TryGetSelector(selector: selector, parsed: out UssComplexSelector parsed)) return null;

            RuntimeUiNodeRecord match = FindFirst(record: start, selector: parsed, includeSelf: includeStart);
            return match == null ? null : GetHandle(record: match);
        }

        private bool TryGetSelector(string selector, out UssComplexSelector parsed)
        {
            parsed = null;
            if (string.IsNullOrWhiteSpace(value: selector)) return false;

            if (_selectorCache.TryGetValue(key: selector, value: out parsed)) return parsed != null;

            if (!UssComplexSelector.TryParse(text: selector, line: 0, column: 0, selector: out parsed,
                    error: out string error))
            {
                AddDiagnostic(code: RuntimeUiDiagnosticCodes.UiInvalidSelector, source: RuntimeUiSource.Api,
                    message: "'" + selector + "': " + error);
                parsed = null;
            }

            if (_selectorCache.Count >= 128) _selectorCache.Clear();

            _selectorCache[key: selector] = parsed;
            return parsed != null;
        }

        private RuntimeUiNodeRecord FindFirst(RuntimeUiNodeRecord record, UssComplexSelector selector, bool includeSelf)
        {
            if (record.IsListItem) return null;

            if (includeSelf && record.IsAuthored && record != RootRecord &&
                UssSelectorMatcher.Matches(selector: selector, element: record)) return record;

            for (int i = 0; i < record.Children.Count; i++)
            {
                RuntimeUiNodeRecord found = FindFirst(record: record.Children[index: i], selector: selector,
                    includeSelf: true);
                if (found != null) return found;
            }

            return null;
        }

        private void CollectMatches(RuntimeUiNodeRecord record, UssComplexSelector selector,
            List<RuntimeUiElement> results, bool includeSelf)
        {
            if (record.IsListItem) return;

            if (includeSelf && record.IsAuthored && record != RootRecord &&
                UssSelectorMatcher.Matches(selector: selector, element: record))
                results.Add(item: GetHandle(record: record));

            for (int i = 0; i < record.Children.Count; i++)
                CollectMatches(record: record.Children[index: i], selector: selector, results: results,
                    includeSelf: true);
        }

        private VisualElement MakeListItem(RuntimeUiNodeRecord listRecord, UxmlNode template)
        {
            VisualElement row;
            Dictionary<VisualElement, RuntimeUiAuthoredElement> authored = new();
            if (template != null)
            {
                row = Factory.Build(node: template, authored: authored, diagnostics: _diagnostics);
            }
            else
            {
                row = new Label();
                authored[key: row] =
                    new RuntimeUiAuthoredElement(kind: RuntimeUiElementKind.Label, inlineStyle: null, node: null);
            }

            row.AddToClassList(className: ListItemClass);
            if (IsDestroyed || listRecord.Screen != this || !_byElement.ContainsKey(key: listRecord.Element))
                return row;

            authored.TryGetValue(key: row, value: out RuntimeUiAuthoredElement rowInfo);
            RuntimeUiNodeRecord rowRecord = new(screen: this, element: row, parent: listRecord, authored: rowInfo)
                { IsListItem = true };
            listRecord.Children.Add(item: rowRecord);
            _byElement[key: row] = rowRecord;

            // WHY: rows belong to the list view, not to the screen's markup: they are pooled and recycled by
            // the list, so they neither count toward the element limit nor show up in queries.
            _buildingListRow = true;
            BuildChildRecords(parent: rowRecord, authored: authored);
            _buildingListRow = false;
            _listRowLabels[key: row] = row as Label ?? FirstLabel(element: row);
            RefreshTrackingSubtree(record: rowRecord);
            Restyle(record: rowRecord, subtree: true);
            return row;
        }

        private static Label FirstLabel(VisualElement element)
        {
            int count = element.hierarchy.childCount;
            for (int i = 0; i < count; i++)
            {
                VisualElement child = element.hierarchy[key: i];
                if (child is Label label) return label;

                Label nested = FirstLabel(element: child);
                if (nested != null) return nested;
            }

            return null;
        }

        private void BindListItem(RuntimeUiNodeRecord listRecord, VisualElement row, int index)
        {
            IReadOnlyList<string> items = listRecord.Handle?.ListItems;
            if (items == null || index < 0 || index >= items.Count) return;

            if (_listRowLabels.TryGetValue(key: row, value: out Label label) && label != null)
                label.text = items[index: index];
        }

        private void DestroyListItem(VisualElement row)
        {
            if (!_byElement.TryGetValue(key: row, value: out RuntimeUiNodeRecord record)) return;

            ReleaseSubtree(record: record, detachHandles: true);
            record.Parent?.Children.Remove(item: record);
        }

        private static void OnPointerEnter(PointerEnterEvent evt, RuntimeUiNodeRecord record)
        {
            record.Screen.SetState(record: record, state: UssPseudoState.Hover, on: true);
        }

        private static void OnPointerLeave(PointerLeaveEvent evt, RuntimeUiNodeRecord record)
        {
            UssPseudoState next = record.PseudoStates & ~(UssPseudoState.Hover | UssPseudoState.Active);
            if (next == record.PseudoStates) return;

            record.PseudoStates = next;
            record.Screen.Restyle(record: record, subtree: record.StateAffectsDescendants);
        }

        private static void OnPointerDown(PointerDownEvent evt, RuntimeUiNodeRecord record)
        {
            record.Screen.SetState(record: record, state: UssPseudoState.Active, on: true);
        }

        private static void OnPointerUp(PointerUpEvent evt, RuntimeUiNodeRecord record)
        {
            record.Screen.SetState(record: record, state: UssPseudoState.Active, on: false);
        }

        private static void OnPointerCancel(PointerCancelEvent evt, RuntimeUiNodeRecord record)
        {
            record.Screen.SetState(record: record, state: UssPseudoState.Active, on: false);
        }

        private static void OnCaptureOut(PointerCaptureOutEvent evt, RuntimeUiNodeRecord record)
        {
            record.Screen.SetState(record: record, state: UssPseudoState.Active, on: false);
        }

        private static void OnFocusIn(FocusInEvent evt, RuntimeUiNodeRecord record)
        {
            if (IsFocusWithin(record: record, focused: evt.target as VisualElement))
                record.Screen.SetState(record: record, state: UssPseudoState.Focus, on: true);
        }

        private static void OnFocusOut(FocusOutEvent evt, RuntimeUiNodeRecord record)
        {
            if (!IsFocusWithin(record: record, focused: evt.relatedTarget as VisualElement))
                record.Screen.SetState(record: record, state: UssPseudoState.Focus, on: false);
        }

        private static void OnCheckedChange(ChangeEvent<bool> evt, RuntimeUiNodeRecord record)
        {
            if (evt.target == record.Element)
                record.Screen.SetState(record: record, state: UssPseudoState.Checked, on: evt.newValue);
        }

        private struct SavedState
        {
            public RuntimeUiElementKind Kind;
            public int Occurrence;
            public bool Bool;
            public float Number;
            public string Text;
            public Vector2 Scroll;
        }
    }
}
