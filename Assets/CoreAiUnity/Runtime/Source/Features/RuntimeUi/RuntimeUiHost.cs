using System;
using System.Collections.Generic;
using CoreAI.Infrastructure.Logging;
using UnityEngine.UIElements;

namespace CoreAI.RuntimeUi
{
    /// <summary>
    /// The default <see cref="IRuntimeUiHost"/>. It keeps every screen under one layer element, which it
    /// parents to its own auto-created panel on first use or to any root a host game hands it through
    /// <see cref="AttachTo"/>. It tracks keyboard focus on that layer to answer "is a text field focused"
    /// and restyles every screen when the theme changes. It has no per-frame work.
    /// </summary>
    public sealed class RuntimeUiHost : IRuntimeUiHost, IDisposable
    {
        /// <summary>Class of the layer element that holds every screen.</summary>
        public const string LayerClass = "cai-runtime-ui-layer";

        /// <summary>Rules the host itself needs: screens fill the layer, placeholders are visible.</summary>
        public const string HostBaseUss =
            ".cai-screen { position: absolute; left: 0; top: 0; right: 0; bottom: 0; }\n" +
            ".cai-ui-placeholder { border-width: 1px; border-color: rgb(255, 90, 90); " +
            "background-color: rgba(255, 90, 90, 0.15); padding: 2px; min-height: 16px; }\n" +
            ".cai-ui-placeholder__label { color: rgb(255, 140, 140); font-size: 11px; }\n";

        private readonly List<RuntimeUiScreen> _screens = new();
        private readonly Dictionary<string, RuntimeUiScreen> _byId = new(comparer: StringComparer.Ordinal);
        private readonly List<RuntimeUiScreen> _stack = new();
        private readonly List<RuntimeUiScreen> _sortBuffer = new();
        private readonly IGameLogger _logger;
        private readonly EventCallback<FocusInEvent> _onFocusIn;
        private readonly EventCallback<FocusOutEvent> _onFocusOut;
        private readonly EventCallback<PointerEnterEvent> _onPointerEnter;
        private readonly EventCallback<PointerLeaveEvent> _onPointerLeave;
        private RuntimeUiDocumentSurface _surface;
        private VisualElement _attachedRoot;
        private PanelSettings _attachedPanelSettings;
        private long _sequence;
        private bool _textFocused;
        private bool _pointerOver;
        private bool _disposed;

        /// <summary>Creates a host.</summary>
        /// <param name="options">Configuration; null uses the defaults.</param>
        /// <param name="logger">Log sink for operation summaries and handler exceptions; may be null.</param>
        public RuntimeUiHost(RuntimeUiHostOptions options = null, IGameLogger logger = null)
        {
            Options = options ?? new RuntimeUiHostOptions();
            _logger = logger;
            Limits = Options.ParseLimits ?? RuntimeUiParseLimits.Default;
            // WHY: the host's own sheet and the default theme are trusted package text; the parse limits
            // guard against oversized mod or AI input and must not truncate them.
            Theme = Options.Theme ?? new RuntimeUiTheme();
            Assets = Options.Assets ?? new RuntimeUiAssetRegistry();
            Templates = Options.Templates ?? new UxmlTemplateRegistry();
            HostBaseSheet = UssStyleSheet.Parse(text: HostBaseUss);
            Factory = new RuntimeUiElementFactory(assets: Assets);
            Applier = new RuntimeUiStyleApplier(assets: Assets);
            LayerRootElement = new VisualElement { name = "cai-runtime-ui", pickingMode = PickingMode.Ignore };
            LayerRootElement.AddToClassList(className: LayerClass);
            LayerRootElement.style.position = Position.Absolute;
            LayerRootElement.style.left = 0f;
            LayerRootElement.style.top = 0f;
            LayerRootElement.style.right = 0f;
            LayerRootElement.style.bottom = 0f;
            _onFocusIn = OnLayerFocusIn;
            _onFocusOut = OnLayerFocusOut;
            _onPointerEnter = OnLayerPointerEnter;
            _onPointerLeave = OnLayerPointerLeave;
            LayerRootElement.RegisterCallback(callback: _onFocusIn);
            LayerRootElement.RegisterCallback(callback: _onFocusOut);
            LayerRootElement.RegisterCallback(callback: _onPointerEnter);
            LayerRootElement.RegisterCallback(callback: _onPointerLeave);
            Theme.Changed += OnThemeChanged;
        }

        /// <inheritdoc />
        public event Action<bool> TextInputFocusChanged;

        /// <inheritdoc />
        public event Action<bool> PointerOverUiChanged;

        /// <inheritdoc />
        public event Action<RuntimeUiScreen> ScreenCreated;

        /// <inheritdoc />
        public event Action<RuntimeUiScreen> ScreenDestroyed;

        /// <inheritdoc />
        public bool IsEnabled => !_disposed;

        /// <inheritdoc />
        public RuntimeUiTheme Theme { get; }

        /// <inheritdoc />
        public IUxmlTemplateResolver Templates { get; }

        /// <inheritdoc />
        public IRuntimeUiAssetResolver Assets { get; }

        /// <inheritdoc />
        public IReadOnlyList<RuntimeUiScreen> Screens => _screens;

        /// <inheritdoc />
        public VisualElement LayerRoot => LayerRootElement.parent != null ? LayerRootElement : null;

        /// <inheritdoc />
        public bool IsTextInputFocused => _textFocused;

        /// <inheritdoc />
        public bool IsPointerOverUi => _pointerOver;

        public bool IsUiAt(float x, float y) => TryPickPointer(x: x, y: y, target: out _);

        public bool TryPickPointer(float x, float y, out VisualElement target) =>
            TryPickPointer(x: x, y: y, target: out target, sink: out _);

        /// <summary>The input target under the point and the element that sinks input there (null when none does).</summary>
        public bool TryPickPointer(float x, float y, out VisualElement target, out VisualElement sink)
        {
            bool ugui = CoreAiMobileUi.IsUguiAt(x: x, y: y);
            sink = null;
            target = ugui ? null : CoreAiMobileUi.PickTouch(localPanel: LayerRootElement.panel,
                ignored: LayerRootElement.parent, x: x, y: y, sink: out sink);
            return ugui || sink != null;
        }

        /// <summary>The configuration in effect.</summary>
        public RuntimeUiHostOptions Options { get; }

        /// <summary>The factory screens build with (usable on its own for markup-free elements).</summary>
        public RuntimeUiElementFactory Factory { get; }

        /// <summary>The applier screens style with.</summary>
        public RuntimeUiStyleApplier Applier { get; }

        internal RuntimeUiParseLimits Limits { get; }

        internal UssStyleSheet HostBaseSheet { get; }

        internal VisualElement LayerRootElement { get; }

        internal PanelSettings RenderPanelSettings => _surface != null ? _surface.PanelSettings : _attachedPanelSettings;

        /// <inheritdoc />
        public RuntimeUiResult CreateScreen(string id, string uxml, string uss, RuntimeUiScreenOptions options = null)
        {
            if (_disposed)
                return RuntimeUiResult.Fail(errorCode: RuntimeUiDiagnosticCodes.UiDisabled,
                    error: "the runtime UI host was disposed");

            if (string.IsNullOrWhiteSpace(value: id))
                return RuntimeUiResult.Fail(errorCode: RuntimeUiDiagnosticCodes.UiInvalidArgument,
                    error: "a screen needs an id");

            string key = id.Trim();
            if (_byId.ContainsKey(key: key))
                return RuntimeUiResult.Fail(errorCode: RuntimeUiDiagnosticCodes.UiScreenExists,
                    error: "a screen with the id '" + key + "' already exists; replace its UXML or USS instead",
                    screen: _byId[key: key]);

            if (_screens.Count >= Options.MaxScreens)
                return RuntimeUiResult.Fail(errorCode: RuntimeUiDiagnosticCodes.UiScreenLimit,
                    error: "the host already holds " + _screens.Count + " screens");

            if (!CheckTextSize(text: uxml, refused: out RuntimeUiResult refused) ||
                !CheckTextSize(text: uss, refused: out refused)) return refused;

            RuntimeUiScreen screen = new(host: this, id: key, options: options, sequence: _sequence++);
            RuntimeUiResult built = screen.Replace(uxml: uxml, uss: uss, replaceUss: true);
            if (!built.Success)
            {
                screen.DestroyInternal();
                return built;
            }

            _screens.Add(item: screen);
            _byId[key: key] = screen;
            LayerRootElement.Add(child: screen.Container);
            SortScreens();
            EnsureAttached();
            ScreenCreated?.Invoke(obj: screen);
            return built;
        }

        /// <inheritdoc />
        public bool TryGetScreen(string id, out RuntimeUiScreen screen)
        {
            screen = null;
            return id != null && _byId.TryGetValue(key: id.Trim(), value: out screen);
        }

        /// <inheritdoc />
        public bool DestroyScreen(string id)
        {
            return TryGetScreen(id: id, screen: out RuntimeUiScreen screen) && DestroyScreen(screen: screen);
        }

        /// <inheritdoc />
        public int DestroyScreensOwnedBy(string owner)
        {
            if (owner == null) return 0;

            int count = 0;
            for (int i = _screens.Count - 1; i >= 0; i--)
                if (string.Equals(a: _screens[index: i].Owner, b: owner, comparisonType: StringComparison.Ordinal) &&
                    DestroyScreen(screen: _screens[index: i]))
                    count++;

            return count;
        }

        /// <inheritdoc />
        public RuntimeUiResult PushScreen(RuntimeUiScreen screen, bool hidePrevious = false)
        {
            if (screen == null || screen.IsDestroyed || !_byId.ContainsKey(key: screen.Id))
                return RuntimeUiResult.Fail(errorCode: RuntimeUiDiagnosticCodes.UiScreenNotFound,
                    error: "the screen is not live");

            _stack.Remove(item: screen);
            if (hidePrevious && _stack.Count > 0)
            {
                RuntimeUiScreen previous = _stack[index: _stack.Count - 1];
                if (previous.IsVisible)
                {
                    previous.HiddenByStack = true;
                    previous.SetVisible(visible: false);
                }
            }

            _stack.Add(item: screen);
            screen.HiddenByStack = false;
            RenumberStack();
            screen.SetVisible(visible: true);
            SortScreens();
            return RuntimeUiResult.Ok(screen: screen, diagnostics: null);
        }

        /// <inheritdoc />
        public RuntimeUiScreen PopScreen()
        {
            if (_stack.Count == 0) return null;

            RuntimeUiScreen top = _stack[index: _stack.Count - 1];
            _stack.RemoveAt(index: _stack.Count - 1);
            top.SetStackPosition(index: -1);
            top.SetVisible(visible: false);
            if (_stack.Count > 0)
            {
                RuntimeUiScreen previous = _stack[index: _stack.Count - 1];
                if (previous.HiddenByStack)
                {
                    previous.HiddenByStack = false;
                    previous.SetVisible(visible: true);
                }
            }

            RenumberStack();
            SortScreens();
            return top;
        }

        /// <inheritdoc />
        public void AttachTo(VisualElement root)
        {
            AttachTo(root: root, panelSettings: null);
        }

        /// <summary>
        /// Attaches to a full runtime panel using its live settings to resolve the pixel viewport.
        /// Pass the owning document's settings for a panel that renders to a texture.
        /// </summary>
        public void AttachTo(VisualElement root, PanelSettings panelSettings)
        {
            if (root == null || _disposed) return;

            if (_surface != null)
            {
                RuntimeUiDocumentSurface surface = _surface;
                DetachSurface();
                surface.DestroySurface();
            }

            _attachedRoot = root;
            _attachedPanelSettings = panelSettings;
            Reparent(root: root);
        }

        /// <summary>Takes keyboard focus away from any element of any screen (a controller calls this on Escape).</summary>
        public void ReleaseTextInputFocus()
        {
            ReleaseFocusWithin(container: LayerRootElement);
        }

        /// <summary>Destroys every screen and the auto-created panel.</summary>
        public void Dispose()
        {
            if (_disposed) return;

            for (int i = _screens.Count - 1; i >= 0; i--) DestroyScreen(screen: _screens[index: i]);

            Theme.Changed -= OnThemeChanged;
            LayerRootElement.UnregisterCallback(callback: _onFocusIn);
            LayerRootElement.UnregisterCallback(callback: _onFocusOut);
            LayerRootElement.UnregisterCallback(callback: _onPointerEnter);
            LayerRootElement.UnregisterCallback(callback: _onPointerLeave);
            LayerRootElement.RemoveFromHierarchy();
            if (_surface != null)
            {
                RuntimeUiDocumentSurface surface = _surface;
                DetachSurface();
                surface.DestroySurface();
            }

            SetTextFocus(focused: false);
            SetPointerOver(over: false);
            _disposed = true;
        }

        internal bool DestroyScreen(RuntimeUiScreen screen)
        {
            if (screen == null || !_byId.Remove(key: screen.Id)) return false;

            _screens.Remove(item: screen);
            _stack.Remove(item: screen);
            RenumberStack();
            screen.DestroyInternal();
            RefreshTextFocus();
            ScreenDestroyed?.Invoke(obj: screen);
            return true;
        }

        internal bool CheckTextSize(string text, out RuntimeUiResult refused)
        {
            if (text != null && text.Length > Limits.MaxTextLength)
            {
                refused = RuntimeUiResult.Fail(errorCode: RuntimeUiDiagnosticCodes.UiTextTooLarge,
                    error: "the text is " + text.Length + " characters; the host accepts at most " +
                           Limits.MaxTextLength);
                return false;
            }

            refused = null;
            return true;
        }

        internal void SortScreens()
        {
            _sortBuffer.Clear();
            _sortBuffer.AddRange(collection: _screens);
            for (int pass = 0; pass < _sortBuffer.Count; pass++)
            for (int i = _sortBuffer.Count - 1; i > pass; i--)
                if (CompareScreens(a: _sortBuffer[index: i - 1], b: _sortBuffer[index: i]) > 0)
                {
                    RuntimeUiScreen swap = _sortBuffer[index: i - 1];
                    _sortBuffer[index: i - 1] = _sortBuffer[index: i];
                    _sortBuffer[index: i] = swap;
                }

            for (int i = 0; i < _sortBuffer.Count; i++)
            {
                VisualElement container = _sortBuffer[index: i].Container;
                if (container.parent == LayerRootElement) container.BringToFront();
            }

            _sortBuffer.Clear();
        }

        internal void ReleaseFocusWithin(VisualElement container)
        {
            if (container == null) return;

            Focusable focused = container.focusController?.focusedElement;
            if (focused is VisualElement element && (element == container || container.Contains(child: element)))
                element.Blur();

            RefreshTextFocus();
        }

        internal void LogOperation(RuntimeUiScreen screen, string operation, RuntimeUiDiagnosticList diagnostics)
        {
            if (_logger == null || diagnostics.Count == 0) return;

            int problems = 0;
            RuntimeUiDiagnostic first = default;
            bool hasFirst = false;
            for (int i = 0; i < diagnostics.Count; i++)
            {
                RuntimeUiDiagnostic diagnostic = diagnostics.Items[index: i];
                if (diagnostic.Severity == RuntimeUiDiagnosticSeverity.Info) continue;

                problems++;
                if (!hasFirst)
                {
                    first = diagnostic;
                    hasFirst = true;
                }
            }

            if (problems > 0)
                _logger.LogInfo(feature: GameLogFeature.Core,
                    message: "[RuntimeUi] screen '" + screen.Id + "' " + operation + ": " + problems +
                             " report(s); first: " + first);
        }

        internal void ReportHandlerException(RuntimeUiScreen screen, RuntimeUiElement element, string eventName,
            Exception exception)
        {
            _logger?.LogError(feature: GameLogFeature.Core,
                message: "[RuntimeUi] a " + eventName + " handler of " + element.Describe() + " on screen '" +
                         screen.Id +
                         "' threw: " + exception.GetType().Name + ": " + exception.Message);
        }

        private static int CompareScreens(RuntimeUiScreen a, RuntimeUiScreen b)
        {
            int result = a.SortOrder.CompareTo(value: b.SortOrder);
            if (result != 0) return result;

            result = a.StackIndex.CompareTo(value: b.StackIndex);
            return result != 0 ? result : a.Sequence.CompareTo(value: b.Sequence);
        }

        private void RenumberStack()
        {
            for (int i = 0; i < _stack.Count; i++) _stack[index: i].SetStackPosition(index: i);
        }

        private void EnsureAttached()
        {
            if (LayerRootElement.parent != null || _disposed) return;

            if (_attachedRoot != null)
            {
                Reparent(root: _attachedRoot);
                return;
            }

            if (!Options.AutoCreateSurface) return;

            if (_surface == null)
            {
                _surface = RuntimeUiDocumentSurface.Create(options: Options);
                _surface.RootChanged += OnSurfaceRootChanged;
                _surface.Destroyed += OnSurfaceDestroyed;
            }

            if (_surface.Root != null) Reparent(root: _surface.Root);
        }

        private void Reparent(VisualElement root)
        {
            if (LayerRootElement.parent == root) return;

            LayerRootElement.RemoveFromHierarchy();
            root.Add(child: LayerRootElement);
        }

        private void DetachSurface()
        {
            if (_surface == null) return;

            _surface.RootChanged -= OnSurfaceRootChanged;
            _surface.Destroyed -= OnSurfaceDestroyed;
            _surface = null;
            LayerRootElement.RemoveFromHierarchy();
        }

        private void OnSurfaceRootChanged(RuntimeUiDocumentSurface surface)
        {
            if (surface == _surface && surface.Root != null) Reparent(root: surface.Root);
        }

        private void OnSurfaceDestroyed(RuntimeUiDocumentSurface surface)
        {
            if (surface == _surface)
            {
                DetachSurface();
                SetTextFocus(focused: false);
                SetPointerOver(over: false);
            }
        }

        private void OnThemeChanged(RuntimeUiTheme theme)
        {
            for (int i = 0; i < _screens.Count; i++) _screens[index: i].OnThemeChanged();
        }

        private void OnLayerFocusIn(FocusInEvent evt)
        {
            SetTextFocus(focused: IsTextInput(element: evt.target as VisualElement));
        }

        private void OnLayerFocusOut(FocusOutEvent evt)
        {
            VisualElement next = evt.relatedTarget as VisualElement;
            SetTextFocus(focused: next != null && LayerRootElement.Contains(child: next) && IsTextInput(element: next));
        }

        private void OnLayerPointerEnter(PointerEnterEvent evt)
        {
            // WHY: the layer ignores picking, so it is "entered" only when the pointer reaches a pickable
            // element of some screen, and moving between two such elements never leaves it - no flicker.
            if (evt.target == LayerRootElement) SetPointerOver(over: true);
        }

        private void OnLayerPointerLeave(PointerLeaveEvent evt)
        {
            if (evt.target == LayerRootElement) SetPointerOver(over: false);
        }

        private void SetPointerOver(bool over)
        {
            if (_pointerOver == over) return;

            _pointerOver = over;
            PointerOverUiChanged?.Invoke(obj: over);
        }

        private void RefreshTextFocus()
        {
            Focusable focused = LayerRootElement.focusController?.focusedElement;
            VisualElement element = focused as VisualElement;
            SetTextFocus(focused: element != null && LayerRootElement.Contains(child: element) &&
                                  IsTextInput(element: element));
        }

        private bool IsTextInput(VisualElement element)
        {
            for (VisualElement current = element;
                 current != null && current != LayerRootElement;
                 current = current.hierarchy.parent)
                if (current is TextField)
                    return true;

            return false;
        }

        private void SetTextFocus(bool focused)
        {
            if (_textFocused == focused) return;

            _textFocused = focused;
            TextInputFocusChanged?.Invoke(obj: focused);
        }
    }
}
