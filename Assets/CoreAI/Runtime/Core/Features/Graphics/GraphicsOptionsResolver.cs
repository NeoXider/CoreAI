using System;

namespace CoreAI.Look
{
    /// <summary>
    /// Pure combination rules for graphics options: preset table, override layering and validation.
    /// Engine-free, so the same rules hold in a player, a test and a plain .NET host.
    /// </summary>
    public static class GraphicsOptionsResolver
    {
        /// <summary>The lowest render scale a stored option can request.</summary>
        public const float MinimumRenderScale = 0.5f;

        /// <summary>The highest render scale a stored option can request.</summary>
        public const float MaximumRenderScale = 1f;

        /// <summary>Default multiplier for mouse look when a player has not chosen a sensitivity.</summary>
        public const float DefaultMouseLookSensitivity = 0.8f;

        /// <summary>Smallest supported mouse look multiplier.</summary>
        public const float MinimumMouseLookSensitivity = 0.25f;

        /// <summary>Largest supported mouse look multiplier.</summary>
        public const float MaximumMouseLookSensitivity = 2f;

        /// <summary>Resolves the preference independently of the graphics preset.</summary>
        public static float ResolveMouseLookSensitivity(float? value)
        {
            if (!value.HasValue || !IsFinite(value: value.Value)) return DefaultMouseLookSensitivity;

            return Math.Min(val1: MaximumMouseLookSensitivity,
                val2: Math.Max(val1: MinimumMouseLookSensitivity, val2: value.Value));
        }

        /// <summary>The largest terrain mesh memory a stored option can request, in megabytes.</summary>
        public const int MaximumTerrainMeshBudgetMegabytes = 4096;

        /// <summary>The leaf-block choice: Solid unless the player chose Cutout.</summary>
        public static bool ResolveCutoutLeaves(bool? value)
        {
            return value ?? false;
        }

        /// <summary>
        /// "Leaf sway" when the player made no choice: On, the one default the terrain presenter starts with too
        /// (<c>RbxTerrainPresenter.LeafSway</c>).
        /// </summary>
        public const bool DefaultLeafSway = true;

        /// <summary>The leaf sway choice: <see cref="DefaultLeafSway"/> (On) unless the player chose Off.</summary>
        public static bool ResolveLeafSway(bool? value)
        {
            return value ?? DefaultLeafSway;
        }

        /// <summary>Terrain mesh memory in megabytes, 0 (the platform default) when unset or not positive.</summary>
        public static int ResolveTerrainMeshBudgetMegabytes(int? value)
        {
            if (!value.HasValue || value.Value <= 0) return 0;

            return Math.Min(val1: MaximumTerrainMeshBudgetMegabytes, val2: value.Value);
        }

        /// <summary>The preset used when neither the options nor the caller name a valid one.</summary>
        public const GraphicsQualityPreset FallbackPreset = GraphicsQualityPreset.Medium;

        /// <summary>The values a preset stands for, with no overrides applied.</summary>
        public static ResolvedGraphicsOptions PresetValues(GraphicsQualityPreset preset)
        {
            switch (preset)
            {
                case GraphicsQualityPreset.Low:
                    return new ResolvedGraphicsOptions(preset: GraphicsQualityPreset.Low, postProcessing: false,
                        shadows: GraphicsShadowQuality.Hard, antiAliasing: GraphicsAntiAliasing.Off, renderScale: 0.75f,
                        fog: true, sky: true);
                case GraphicsQualityPreset.High:
                    return new ResolvedGraphicsOptions(preset: GraphicsQualityPreset.High, postProcessing: true,
                        shadows: GraphicsShadowQuality.Soft, antiAliasing: GraphicsAntiAliasing.Smaa, renderScale: 1f,
                        fog: true, sky: true);
                case GraphicsQualityPreset.Medium:
                    return new ResolvedGraphicsOptions(preset: GraphicsQualityPreset.Medium, postProcessing: true,
                        shadows: GraphicsShadowQuality.Soft, antiAliasing: GraphicsAntiAliasing.Fxaa, renderScale: 1f,
                        fog: true, sky: true);
                default:
                    return PresetValues(preset: FallbackPreset);
            }
        }

        /// <summary>
        /// Combines <paramref name="options"/> with the preset it names, or with
        /// <paramref name="platformDefault"/> when it names none (or an undefined one). An override that
        /// is out of range is ignored for enums and clamped for the render scale.
        /// </summary>
        public static ResolvedGraphicsOptions Resolve(GraphicsOptions options,
            GraphicsQualityPreset platformDefault)
        {
            GraphicsOptions source = options ?? GraphicsOptions.Default;
            GraphicsQualityPreset fallback = IsDefined(preset: platformDefault) ? platformDefault : FallbackPreset;
            GraphicsQualityPreset preset = source.Preset.HasValue && IsDefined(preset: source.Preset.Value)
                ? source.Preset.Value
                : fallback;
            ResolvedGraphicsOptions basis = PresetValues(preset: preset);

            GraphicsShadowQuality shadows = source.Shadows.HasValue && IsDefined(value: source.Shadows.Value)
                ? source.Shadows.Value
                : basis.Shadows;
            GraphicsAntiAliasing antiAliasing =
                source.AntiAliasing.HasValue && IsDefined(value: source.AntiAliasing.Value)
                    ? source.AntiAliasing.Value
                    : basis.AntiAliasing;
            float renderScale = source.RenderScale.HasValue && IsFinite(value: source.RenderScale.Value)
                ? ClampRenderScale(value: source.RenderScale.Value)
                : basis.RenderScale;

            return new ResolvedGraphicsOptions(
                preset: preset,
                postProcessing: source.PostProcessing ?? basis.PostProcessing,
                shadows: shadows,
                antiAliasing: antiAliasing,
                renderScale: renderScale,
                fog: source.Fog ?? basis.Fog,
                sky: source.Sky ?? basis.Sky);
        }

        /// <summary>Clamps a finite render scale into the supported range.</summary>
        public static float ClampRenderScale(float value)
        {
            if (!IsFinite(value: value)) return MaximumRenderScale;

            return Math.Min(val1: MaximumRenderScale, val2: Math.Max(val1: MinimumRenderScale, val2: value));
        }

        /// <summary>True when <paramref name="preset"/> is a declared preset value.</summary>
        public static bool IsDefined(GraphicsQualityPreset preset)
        {
            return preset == GraphicsQualityPreset.Low || preset == GraphicsQualityPreset.Medium ||
                   preset == GraphicsQualityPreset.High;
        }

        private static bool IsDefined(GraphicsShadowQuality value)
        {
            return value == GraphicsShadowQuality.Off || value == GraphicsShadowQuality.Hard ||
                   value == GraphicsShadowQuality.Soft;
        }

        private static bool IsDefined(GraphicsAntiAliasing value)
        {
            return value == GraphicsAntiAliasing.Off || value == GraphicsAntiAliasing.Fxaa ||
                   value == GraphicsAntiAliasing.Smaa;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(f: value) && !float.IsInfinity(f: value);
        }
    }
}
