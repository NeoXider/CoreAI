using System;
using CoreAI.PanelFonts;
using CoreAI.RuntimeUi;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// The overlay's own UI Toolkit document: a GameObject with a <see cref="UIDocument"/> on the assigned panel, or
    /// on a panel created at runtime (scale with screen size, 1920x1080 reference). Works in a built player, WebGL
    /// included; nothing here needs the editor. Dispose destroys what it created.
    /// </summary>
    public sealed class CoreAiChatOverlaySurface : IDisposable
    {
        /// <summary>Name of the GameObject that holds the overlay document.</summary>
        public const string GameObjectName = "CoreAI Chat Overlay";

        private GameObject _gameObject;
        // WHY PanelRenderer: Unity 6.5+ replaces UIDocument; the root arrives through the reload callback.
        private PanelRenderer _renderer;
        private VisualElement _root;
        private PanelSettings _ownedPanelSettings;

        private CoreAiChatOverlaySurface()
        {
        }

        /// <summary>The panel's root element; null once disposed or before the renderer loaded its UI.</summary>
        public VisualElement Root => _renderer != null ? _root : null;

        /// <summary>The renderer component; null once disposed.</summary>
        public PanelRenderer Renderer => _renderer;

        /// <summary>True when the panel settings were created by this surface rather than assigned.</summary>
        public bool OwnsPanelSettings => _ownedPanelSettings != null;

        /// <summary>Creates the document described by <paramref name="settings"/>.</summary>
        public static CoreAiChatOverlaySurface Create(CoreAiChatOverlaySettings settings)
        {
            CoreAiChatOverlaySettings resolved = settings ?? new CoreAiChatOverlaySettings();
            CoreAiChatOverlaySurface surface = new();
            PanelSettings panel = resolved.PanelSettings;
            if (panel == null)
            {
                panel = CreateRuntimePanelSettings(settings: resolved);
                surface._ownedPanelSettings = panel;
            }

            GameObject gameObject = new(name: GameObjectName);
            gameObject.SetActive(value: false);
            CoreAiPanelFonts.ApplyTo(panel: panel);
            CoreAiPanelBlending.ApplyTo(panel: panel);
            PanelRenderer renderer = gameObject.AddComponent<PanelRenderer>();
            renderer.panelSettings = panel;
            surface._renderer = renderer;
            renderer.RegisterUIReloadCallback(callback: (_, root) => surface._root = root);
            if (resolved.DontDestroyOnLoad && Application.isPlaying) Object.DontDestroyOnLoad(target: gameObject);

            // WHY: activating after the panel is assigned builds the root once, on the right panel.
            gameObject.SetActive(value: true);
            surface._gameObject = gameObject;
            return surface;
        }

        /// <summary>Destroys the document GameObject and a panel this surface created.</summary>
        public void Dispose()
        {
            GameObject gameObject = _gameObject;
            PanelSettings owned = _ownedPanelSettings;
            _gameObject = null;
            _renderer = null;
            _root = null;
            _ownedPanelSettings = null;
            DestroyObject(target: gameObject);
            DestroyObject(target: owned);
        }

        internal static PanelSettings CreateRuntimePanelSettings(CoreAiChatOverlaySettings settings)
        {
            PanelSettings panel = ScriptableObject.CreateInstance<PanelSettings>();
            panel.name = "CoreAI Chat Overlay Panel";
            panel.scaleMode = CoreAiMobileUi.TouchAvailable ? PanelScaleMode.ConstantPixelSize : PanelScaleMode.ScaleWithScreenSize;
            panel.referenceResolution = new Vector2Int(x: 1920, y: 1080);
            panel.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
            panel.match = 0.5f;
            if (CoreAiMobileUi.TouchAvailable) CoreAiMobileUi.ConfigureTouchPanel(panel: panel);
            panel.sortingOrder = settings.SortingOrder;
            ThemeStyleSheet theme = settings.ThemeStyleSheet;
            if (theme == null)
                theme = Resources.Load<ThemeStyleSheet>(path: CoreAiChatOverlaySettings.DefaultThemeResourcePath);

            if (theme != null) panel.themeStyleSheet = theme;

            return panel;
        }

        private static void DestroyObject(Object target)
        {
            if (target == null) return;

            if (Application.isPlaying)
                Object.Destroy(obj: target);
            else
                Object.DestroyImmediate(obj: target);
        }
    }
}
