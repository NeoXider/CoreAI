using System;
using System.Globalization;

namespace CoreAI.Look
{
    /// <summary>
    /// The player's stored graphics choice: an optional preset plus optional per-option overrides. A null
    /// member means "no choice made"; <see cref="GraphicsOptionsResolver"/> fills it from the preset, and
    /// an absent preset from the platform default. Immutable: every change returns a new instance.
    /// </summary>
    public sealed class GraphicsOptions : IEquatable<GraphicsOptions>
    {
        /// <summary>No preset and no overrides: everything follows the platform default preset.</summary>
        public static readonly GraphicsOptions Default = new();

        /// <summary>Creates options; every argument is optional and null means "not overridden".</summary>
        public GraphicsOptions(
            GraphicsQualityPreset? preset = null,
            bool? postProcessing = null,
            GraphicsShadowQuality? shadows = null,
            GraphicsAntiAliasing? antiAliasing = null,
            float? renderScale = null,
            bool? fog = null,
            bool? sky = null,
            float? mouseLookSensitivity = null,
            bool? cutoutLeaves = null,
            int? terrainMeshBudgetMegabytes = null,
            bool? leafSway = null)
        {
            Preset = preset;
            PostProcessing = postProcessing;
            Shadows = shadows;
            AntiAliasing = antiAliasing;
            RenderScale = renderScale;
            Fog = fog;
            Sky = sky;
            MouseLookSensitivity = mouseLookSensitivity;
            CutoutLeaves = cutoutLeaves;
            TerrainMeshBudgetMegabytes = terrainMeshBudgetMegabytes;
            LeafSway = leafSway;
        }

        /// <summary>The chosen preset, or null for the platform default.</summary>
        public GraphicsQualityPreset? Preset { get; }

        /// <summary>Post-processing (tonemapping, bloom, colour grading) override.</summary>
        public bool? PostProcessing { get; }

        /// <summary>Directional-light shadow override.</summary>
        public GraphicsShadowQuality? Shadows { get; }

        /// <summary>Camera anti-aliasing override.</summary>
        public GraphicsAntiAliasing? AntiAliasing { get; }

        /// <summary>Render-scale override; the resolver clamps it into the supported range.</summary>
        public float? RenderScale { get; }

        /// <summary>Distance fog override.</summary>
        public bool? Fog { get; }

        /// <summary>Sky override; off replaces the skybox with a flat ambient.</summary>
        public bool? Sky { get; }

        /// <summary>Player's sensitivity multiplier for the default camera's mouse look.</summary>
        public float? MouseLookSensitivity { get; }

        /// <summary>"Leaves: Solid / Cutout" for voxel terrain: true draws leaf blocks with see-through gaps; null is Solid.</summary>
        public bool? CutoutLeaves { get; }

        /// <summary>Terrain chunk mesh memory in megabytes; 0 or null keeps the platform default.</summary>
        public int? TerrainMeshBudgetMegabytes { get; }

        /// <summary>
        /// "Leaf sway: Off / On" for voxel terrain: false keeps leaf blocks still; null is the default, On
        /// (<see cref="GraphicsOptionsResolver.DefaultLeafSway"/>).
        /// </summary>
        public bool? LeafSway { get; }

        /// <summary>True when at least one option is overridden on top of the preset.</summary>
        public bool HasOverrides => PostProcessing.HasValue || Shadows.HasValue || AntiAliasing.HasValue ||
                                    RenderScale.HasValue || Fog.HasValue || Sky.HasValue;

        /// <summary>Options that select <paramref name="preset"/> and drop every override.</summary>
        public static GraphicsOptions ForPreset(GraphicsQualityPreset? preset)
        {
            return new GraphicsOptions(preset: preset);
        }

        /// <summary>A copy with the post-processing override replaced.</summary>
        public GraphicsOptions WithPostProcessing(bool? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: value, shadows: Shadows,
                antiAliasing: AntiAliasing, renderScale: RenderScale, fog: Fog, sky: Sky,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: LeafSway);
        }

        /// <summary>A copy with the shadow override replaced.</summary>
        public GraphicsOptions WithShadows(GraphicsShadowQuality? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: value,
                antiAliasing: AntiAliasing, renderScale: RenderScale, fog: Fog, sky: Sky,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: LeafSway);
        }

        /// <summary>A copy with the anti-aliasing override replaced.</summary>
        public GraphicsOptions WithAntiAliasing(GraphicsAntiAliasing? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: Shadows,
                antiAliasing: value, renderScale: RenderScale, fog: Fog, sky: Sky,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: LeafSway);
        }

        /// <summary>A copy with the render-scale override replaced.</summary>
        public GraphicsOptions WithRenderScale(float? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: Shadows,
                antiAliasing: AntiAliasing, renderScale: value, fog: Fog, sky: Sky,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: LeafSway);
        }

        /// <summary>A copy with the fog override replaced.</summary>
        public GraphicsOptions WithFog(bool? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: Shadows,
                antiAliasing: AntiAliasing, renderScale: RenderScale, fog: value, sky: Sky,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: LeafSway);
        }

        /// <summary>A copy with the sky override replaced.</summary>
        public GraphicsOptions WithSky(bool? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: Shadows,
                antiAliasing: AntiAliasing, renderScale: RenderScale, fog: Fog, sky: value,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: LeafSway);
        }

        /// <summary>A copy with the player camera's mouse sensitivity preference replaced.</summary>
        public GraphicsOptions WithMouseLookSensitivity(float? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: Shadows,
                antiAliasing: AntiAliasing, renderScale: RenderScale, fog: Fog, sky: Sky,
                mouseLookSensitivity: value, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: LeafSway);
        }

        /// <summary>A copy with the leaf-block choice replaced.</summary>
        public GraphicsOptions WithCutoutLeaves(bool? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: Shadows,
                antiAliasing: AntiAliasing, renderScale: RenderScale, fog: Fog, sky: Sky,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: value,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: LeafSway);
        }

        /// <summary>A copy with the terrain mesh memory replaced.</summary>
        public GraphicsOptions WithTerrainMeshBudgetMegabytes(int? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: Shadows,
                antiAliasing: AntiAliasing, renderScale: RenderScale, fog: Fog, sky: Sky,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: value, leafSway: LeafSway);
        }

        /// <summary>A copy with the leaf sway choice replaced.</summary>
        public GraphicsOptions WithLeafSway(bool? value)
        {
            return new GraphicsOptions(preset: Preset, postProcessing: PostProcessing, shadows: Shadows,
                antiAliasing: AntiAliasing, renderScale: RenderScale, fog: Fog, sky: Sky,
                mouseLookSensitivity: MouseLookSensitivity, cutoutLeaves: CutoutLeaves,
                terrainMeshBudgetMegabytes: TerrainMeshBudgetMegabytes, leafSway: value);
        }

        /// <inheritdoc />
        public bool Equals(GraphicsOptions other)
        {
            if (ReferenceEquals(objA: this, objB: other)) return true;

            return other != null &&
                   Preset == other.Preset &&
                   PostProcessing == other.PostProcessing &&
                   Shadows == other.Shadows &&
                   AntiAliasing == other.AntiAliasing &&
                   Nullable.Equals(n1: RenderScale, n2: other.RenderScale) &&
                   Fog == other.Fog &&
                   Sky == other.Sky &&
                   Nullable.Equals(n1: MouseLookSensitivity, n2: other.MouseLookSensitivity) &&
                   CutoutLeaves == other.CutoutLeaves &&
                   TerrainMeshBudgetMegabytes == other.TerrainMeshBudgetMegabytes &&
                   LeafSway == other.LeafSway;
        }

        /// <inheritdoc />
        public override bool Equals(object obj)
        {
            return Equals(other: obj as GraphicsOptions);
        }

        /// <inheritdoc />
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + Preset.GetHashCode();
                hash = hash * 31 + PostProcessing.GetHashCode();
                hash = hash * 31 + Shadows.GetHashCode();
                hash = hash * 31 + AntiAliasing.GetHashCode();
                hash = hash * 31 + RenderScale.GetHashCode();
                hash = hash * 31 + Fog.GetHashCode();
                hash = hash * 31 + Sky.GetHashCode();
                hash = hash * 31 + MouseLookSensitivity.GetHashCode();
                hash = hash * 31 + CutoutLeaves.GetHashCode();
                hash = hash * 31 + TerrainMeshBudgetMegabytes.GetHashCode();
                hash = hash * 31 + LeafSway.GetHashCode();
                return hash;
            }
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return "GraphicsOptions(preset=" + Format(value: Preset) +
                   ", postProcessing=" + Format(value: PostProcessing) +
                   ", shadows=" + Format(value: Shadows) +
                   ", antiAliasing=" + Format(value: AntiAliasing) +
                   ", renderScale=" + (RenderScale.HasValue
                       ? RenderScale.Value.ToString(format: "0.###", provider: CultureInfo.InvariantCulture)
                       : "default") +
                   ", fog=" + Format(value: Fog) +
                   ", sky=" + Format(value: Sky) +
                   ", cutoutLeaves=" + Format(value: CutoutLeaves) +
                   ", terrainMeshBudgetMegabytes=" + Format(value: TerrainMeshBudgetMegabytes) +
                   ", leafSway=" + Format(value: LeafSway) + ")";
        }

        private static string Format<T>(T? value) where T : struct
        {
            return value.HasValue ? value.Value.ToString() : "default";
        }
    }
}
