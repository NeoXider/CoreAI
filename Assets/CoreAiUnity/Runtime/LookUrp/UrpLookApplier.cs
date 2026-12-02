using System.Collections.Generic;
using CoreAI.Look;
using CoreAI.Infrastructure.Logging;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CoreAI.Look.Urp
{
    /// <summary>
    /// URP default look: everything <see cref="RenderSettingsLookApplier"/> does, plus a global Volume
    /// (tonemapping, bloom, colour adjustments) built at runtime from the profile, URP camera data with
    /// post-processing and anti-aliasing on every base game camera (including cameras created later), and
    /// the pipeline render scale. The Volume sits at <see cref="VolumePriority"/>, so every Volume a scene
    /// authors at priority 0 or above wins.
    /// </summary>
    public sealed class UrpLookApplier : RenderSettingsLookApplier
    {
        /// <summary>Priority of the default Volume, below every scene-authored default of 0.</summary>
        public const float VolumePriority = -100f;

        /// <summary>Name of the object that holds the default Volume.</summary>
        public const string VolumeObjectName = "CoreAI Look Volume";

        private readonly Dictionary<Camera, CameraState> _cameras = new();
        private GameObject _volumeObject;
        private Volume _volume;
        private VolumeProfile _volumeProfile;
        private ResolvedGraphicsOptions _options;
        private LookMode _mode = LookMode.Off;
        private bool _subscribed;
        private UniversalRenderPipelineAsset _scaledPipeline;
        private float _originalRenderScale;
        private bool _allowSoftShadowQualityFallback = true;
        private int _originalQualityLevel = -1;
        private int _softShadowQualityLevel = -1;

        /// <summary>
        /// Creates the applier; <paramref name="logger"/> defaults to the unscoped CoreAI logger and
        /// <paramref name="ambientOwnership"/> to <see cref="LookAmbientOwnership.Shared"/>.
        /// </summary>
        public UrpLookApplier(IGameLogger logger = null, LookAmbientOwnership ambientOwnership = null)
            : base(logger: logger, ambientOwnership: ambientOwnership)
        {
        }

        /// <summary>The default Volume, or null when none was created.</summary>
        public Volume Volume => _volume;

        /// <summary>Allows Soft shadows to select an authored URP quality level that supports them.</summary>
        public bool AllowSoftShadowQualityFallback
        {
            get => _allowSoftShadowQualityFallback;
            set
            {
                if (_allowSoftShadowQualityFallback == value) return;

                _allowSoftShadowQualityFallback = value;
                if (_mode == LookMode.Apply) ApplyRenderScale(options: _options, mode: _mode);
            }
        }

        /// <inheritdoc />
        public override void Apply(CoreAiLookProfile profile, ResolvedGraphicsOptions options, LookMode mode)
        {
            base.Apply(profile: profile, options: options, mode: mode);
            if (mode == LookMode.Off || profile == null || options == null) return;

            _options = options;
            _mode = mode;
            ApplyVolume(profile: profile, mode: mode);
            ApplyRenderScale(options: options, mode: mode);
            PruneDestroyedCameras();
            foreach (Camera camera in Camera.allCameras) ApplyCamera(camera: camera);

            foreach (KeyValuePair<Camera, CameraState> entry in _cameras) WriteOptions(state: entry.Value);

            if (!_subscribed)
            {
                RenderPipelineManager.beginCameraRendering += HandleBeginCameraRendering;
                _subscribed = true;
            }
        }

        /// <inheritdoc />
        public override void Revert()
        {
            if (_subscribed)
            {
                RenderPipelineManager.beginCameraRendering -= HandleBeginCameraRendering;
                _subscribed = false;
            }

            foreach (KeyValuePair<Camera, CameraState> entry in _cameras)
                if (entry.Key != null)
                    entry.Value.Restore();

            _cameras.Clear();
            RestoreRenderScale();
            RestoreShadowQualityLevel();
            DestroyOwned(owned: _volumeObject);
            _volumeObject = null;
            _volume = null;
            if (_volumeProfile != null)
            {
                foreach (VolumeComponent component in _volumeProfile.components) DestroyOwned(owned: component);

                DestroyOwned(owned: _volumeProfile);
                _volumeProfile = null;
            }

            _options = null;
            _mode = LookMode.Off;
            base.Revert();
        }

        private void HandleBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (camera != null && !_cameras.ContainsKey(key: camera)) ApplyCamera(camera: camera);
        }

        private void ApplyVolume(CoreAiLookProfile profile, LookMode mode)
        {
            if (_volume == null && mode == LookMode.FillMissing && SceneHasGlobalVolume()) return;

            if (_volume == null)
            {
                _volumeObject = new GameObject(name: VolumeObjectName) { hideFlags = OwnedHideFlags };
                _volumeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
                _volumeProfile.name = "CoreAI Look Volume Profile";
                _volumeProfile.hideFlags = OwnedHideFlags;
                _volume = _volumeObject.AddComponent<Volume>();
                _volume.isGlobal = true;
                _volume.priority = VolumePriority;
                _volume.weight = 1f;
                _volume.sharedProfile = _volumeProfile;
            }

            Tonemapping tonemapping = GetOrAdd<Tonemapping>(profile: _volumeProfile);
            tonemapping.mode.Override(x: ToUrp(tonemapping: profile.Tonemapping));

            Bloom bloom = GetOrAdd<Bloom>(profile: _volumeProfile);
            bloom.active = profile.BloomIntensity > 0f;
            bloom.intensity.Override(x: profile.BloomIntensity);
            bloom.threshold.Override(x: profile.BloomThreshold);
            bloom.scatter.Override(x: profile.BloomScatter);

            ColorAdjustments colorAdjustments = GetOrAdd<ColorAdjustments>(profile: _volumeProfile);
            colorAdjustments.postExposure.Override(x: profile.PostExposure);
            colorAdjustments.contrast.Override(x: profile.Contrast);
            colorAdjustments.saturation.Override(x: profile.Saturation);
        }

        private bool SceneHasGlobalVolume()
        {
            // WHY: FillMissing must know whether the scene authored its own global Volume, and only the
            // loaded scene can answer that; this runs once per apply, never per frame.
            foreach (Volume volume in Object.FindObjectsByType<Volume>(findObjectsInactive: FindObjectsInactive.Exclude,
                         sortMode: FindObjectsSortMode.None))
                if (volume != _volume && volume.isGlobal && volume.enabled && volume.sharedProfile != null)
                    return true;

            return false;
        }

        private void ApplyRenderScale(ResolvedGraphicsOptions options, LookMode mode)
        {
            if (mode != LookMode.Apply)
            {
                RestoreRenderScale();
                RestoreShadowQualityLevel();
                return;
            }

            ApplyShadowQualityLevel(shadows: options.Shadows);
            UniversalRenderPipelineAsset pipeline =
                GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null)
            {
                RestoreRenderScale();
                return;
            }

            if (!ReferenceEquals(objA: pipeline, objB: _scaledPipeline))
            {
                RestoreRenderScale();
                _scaledPipeline = pipeline;
                _originalRenderScale = pipeline.renderScale;
            }

            // WHY: render scale lives on the pipeline asset, which in the Editor is a project asset; the
            // original value is restored by Revert when the scope is disposed (leaving Play Mode).
            pipeline.renderScale = options.RenderScale;
        }

        private void ApplyShadowQualityLevel(GraphicsShadowQuality shadows)
        {
            int current = QualitySettings.GetQualityLevel();
            if (_softShadowQualityLevel >= 0 && current != _softShadowQualityLevel)
            {
                _originalQualityLevel = -1;
                _softShadowQualityLevel = -1;
            }

            if (!_allowSoftShadowQualityFallback || shadows != GraphicsShadowQuality.Soft)
            {
                RestoreShadowQualityLevel();
                return;
            }

            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset active ||
                active.supportsSoftShadows)
                return;

            int count = QualitySettings.names.Length;
            for (int index = 0; index < count; index++)
            {
                RenderPipelineAsset asset = QualitySettings.GetRenderPipelineAssetAt(index: index)
                                            ?? GraphicsSettings.defaultRenderPipeline;
                if (index != current && asset is UniversalRenderPipelineAsset urp && urp.supportsSoftShadows)
                {
                    _originalQualityLevel = current;
                    _softShadowQualityLevel = index;
                    QualitySettings.SetQualityLevel(index: index, applyExpensiveChanges: true);
                    return;
                }
            }
        }

        private void RestoreShadowQualityLevel()
        {
            if (_softShadowQualityLevel >= 0 && QualitySettings.GetQualityLevel() == _softShadowQualityLevel)
                QualitySettings.SetQualityLevel(index: _originalQualityLevel, applyExpensiveChanges: true);

            _originalQualityLevel = -1;
            _softShadowQualityLevel = -1;
        }

        private void RestoreRenderScale()
        {
            if (_scaledPipeline != null) _scaledPipeline.renderScale = _originalRenderScale;

            _scaledPipeline = null;
        }

        private void ApplyCamera(Camera camera)
        {
            if (camera == null || _options == null || _mode == LookMode.Off ||
                camera.cameraType != CameraType.Game) return;

            if (!_cameras.TryGetValue(key: camera, value: out CameraState state))
            {
                UniversalAdditionalCameraData existing = camera.GetComponent<UniversalAdditionalCameraData>();
                if (_mode == LookMode.FillMissing && existing != null)
                {
                    state = CameraState.Untouched;
                }
                else
                {
                    UniversalAdditionalCameraData data = existing != null
                        ? existing
                        : camera.GetUniversalAdditionalCameraData();
                    state = new CameraState(data: data);
                }

                _cameras.Add(key: camera, value: state);
            }

            WriteOptions(state: state);
        }

        private void WriteOptions(CameraState state)
        {
            if (_options == null || !state.Managed || state.Data == null ||
                state.Data.renderType != CameraRenderType.Base)
                return;

            state.Data.renderPostProcessing = _options.PostProcessing;
            state.Data.antialiasing = ToUrp(antiAliasing: _options.AntiAliasing);
            state.Data.antialiasingQuality = _options.AntiAliasing == GraphicsAntiAliasing.Smaa
                ? AntialiasingQuality.High
                : AntialiasingQuality.Medium;
        }

        private void PruneDestroyedCameras()
        {
            List<Camera> destroyed = null;
            foreach (KeyValuePair<Camera, CameraState> entry in _cameras)
                if (entry.Key == null)
                {
                    destroyed ??= new List<Camera>();
                    destroyed.Add(item: entry.Key);
                }

            if (destroyed == null) return;

            foreach (Camera camera in destroyed) _cameras.Remove(key: camera);
        }

        private static T GetOrAdd<T>(VolumeProfile profile) where T : VolumeComponent
        {
            if (profile.TryGet(component: out T component)) return component;

            T added = profile.Add<T>();
            added.hideFlags = OwnedHideFlags;
            return added;
        }

        private static TonemappingMode ToUrp(CoreAiLookTonemapping tonemapping)
        {
            switch (tonemapping)
            {
                case CoreAiLookTonemapping.None:
                    return TonemappingMode.None;
                case CoreAiLookTonemapping.Neutral:
                    return TonemappingMode.Neutral;
                default:
                    return TonemappingMode.ACES;
            }
        }

        private static AntialiasingMode ToUrp(GraphicsAntiAliasing antiAliasing)
        {
            switch (antiAliasing)
            {
                case GraphicsAntiAliasing.Fxaa:
                    return AntialiasingMode.FastApproximateAntialiasing;
                case GraphicsAntiAliasing.Smaa:
                    return AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                default:
                    return AntialiasingMode.None;
            }
        }

        /// <summary>One camera's URP data as found, so <see cref="Revert"/> can put it back.</summary>
        private sealed class CameraState
        {
            public static readonly CameraState Untouched = new(data: null);

            private readonly bool _postProcessing;
            private readonly AntialiasingMode _antialiasing;
            private readonly AntialiasingQuality _antialiasingQuality;

            public CameraState(UniversalAdditionalCameraData data)
            {
                Data = data;
                if (data == null) return;

                _postProcessing = data.renderPostProcessing;
                _antialiasing = data.antialiasing;
                _antialiasingQuality = data.antialiasingQuality;
            }

            public UniversalAdditionalCameraData Data { get; }

            public bool Managed => Data != null;

            public void Restore()
            {
                if (Data == null) return;

                Data.renderPostProcessing = _postProcessing;
                Data.antialiasing = _antialiasing;
                Data.antialiasingQuality = _antialiasingQuality;
            }
        }
    }
}
