using System;
using CoreAI.PanelFonts;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoreAI.RuntimeUi
{
    /// <summary>
    /// The panel the runtime UI host creates for itself when nothing else was attached: a PanelRenderer (Unity 6.5+)
    /// or a <see cref="UIDocument"/> (older Unity) on a dedicated GameObject, with runtime-created panel settings and
    /// the theme stylesheet from this package's Resources. It exposes the panel's root and settings to the host.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu(menuName: "")]
    public sealed class RuntimeUiDocumentSurface : MonoBehaviour
    {
        // WHY PanelRenderer: Unity 6.5+ replaces UIDocument with it; its root arrives through the reload callback.
        private PanelRenderer _renderer;
        private VisualElement _root;
        private PanelSettings _ownedSettings;

        /// <summary>Raised when the document's root element is (re)created.</summary>
        public event Action<RuntimeUiDocumentSurface> RootChanged;

        /// <summary>Raised when the surface is destroyed (scene unload, host disposal).</summary>
        public event Action<RuntimeUiDocumentSurface> Destroyed;

        /// <summary>The panel's root, or null before the renderer has loaded its UI.</summary>
        public VisualElement Root => _root;

        internal PanelSettings PanelSettings => _renderer != null ? _renderer.panelSettings : null;

        /// <summary>Creates the surface GameObject with its document and panel settings.</summary>
        public static RuntimeUiDocumentSurface Create(RuntimeUiHostOptions options)
        {
            GameObject host = new(name: "CoreAI Runtime UI");
            host.SetActive(value: false);
            if (options.PersistAcrossScenes && Application.isPlaying) DontDestroyOnLoad(target: host);

            RuntimeUiDocumentSurface surface = host.AddComponent<RuntimeUiDocumentSurface>();
            surface._renderer = host.AddComponent<PanelRenderer>();
            surface._renderer.RegisterUIReloadCallback(callback: surface.OnUiReloaded);
            PanelSettings settings = options.PanelSettings;
            if (settings == null)
            {
                settings = ScriptableObject.CreateInstance<PanelSettings>();
                settings.name = "CoreAI Runtime UI Panel";
                settings.scaleMode = CoreAiMobileUi.TouchAvailable
                    ? PanelScaleMode.ConstantPixelSize
                    : PanelScaleMode.ScaleWithScreenSize;
                settings.referenceResolution = new Vector2Int(x: 1920, y: 1080);
                settings.match = 0.5f;
                if (CoreAiMobileUi.TouchAvailable) CoreAiMobileUi.ConfigureTouchPanel(panel: settings);
                settings.sortingOrder = options.PanelSortingOrder;
                settings.themeStyleSheet = options.ThemeStyleSheet != null
                    ? options.ThemeStyleSheet
                    : Resources.Load<ThemeStyleSheet>(path: RuntimeUiHostOptions.DefaultThemeResourcePath);
                surface._ownedSettings = settings;
            }

            CoreAiPanelFonts.ApplyTo(panel: settings);
            CoreAiPanelBlending.ApplyTo(panel: settings);
            surface._renderer.panelSettings = settings;
            host.SetActive(value: true);
            return surface;
        }

        /// <summary>Destroys the surface and the panel settings it created.</summary>
        public void DestroySurface()
        {
            if (Application.isPlaying)
                Destroy(obj: gameObject);
            else
                DestroyImmediate(obj: gameObject);
        }

        private void OnUiReloaded(PanelRenderer renderer, VisualElement root)
        {
            _root = root;
            if (_root != null) RootChanged?.Invoke(obj: this);
        }

        private void OnEnable()
        {
            if (_renderer != null) return;
            _renderer = GetComponent<PanelRenderer>();
            if (_renderer != null) _renderer.RegisterUIReloadCallback(callback: OnUiReloaded);
        }

        private void OnDestroy()
        {
            if (_renderer != null) _renderer.UnregisterUIReloadCallback(callback: OnUiReloaded);
            Destroyed?.Invoke(obj: this);
            RootChanged = null;
            Destroyed = null;
            if (_ownedSettings != null)
            {
                if (Application.isPlaying)
                    Destroy(obj: _ownedSettings);
                else
                    DestroyImmediate(obj: _ownedSettings);

                _ownedSettings = null;
            }
        }
    }
}
