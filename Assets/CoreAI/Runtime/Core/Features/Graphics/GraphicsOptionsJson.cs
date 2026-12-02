using System;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Look
{
    /// <summary>
    /// The versioned JSON contract of stored graphics options. An absent key means "not overridden", so
    /// a file written today stays valid when a later version adds an option, and an unknown preset or
    /// option name (a value a newer version wrote) reads as absent: an unknown preset becomes the
    /// platform default. A malformed document (not an object, an unsupported schema version, a value of
    /// the wrong type) is reported as an error and the caller falls back to
    /// <see cref="GraphicsOptions.Default"/>.
    /// </summary>
    public static class GraphicsOptionsJson
    {
        /// <summary>The schema version this reader and writer understand.</summary>
        public const int CurrentSchemaVersion = 1;

        /// <summary>JSON key of the schema version.</summary>
        public const string SchemaVersionKey = "schemaVersion";

        private const string PresetKey = "preset";
        private const string PostProcessingKey = "postProcessing";
        private const string ShadowsKey = "shadows";
        private const string AntiAliasingKey = "antiAliasing";
        private const string RenderScaleKey = "renderScale";
        private const string FogKey = "fog";
        private const string SkyKey = "sky";
        private const string MouseLookSensitivityKey = "mouseLookSensitivity";
        private const string CutoutLeavesKey = "cutoutLeaves";
        private const string TerrainMeshBudgetKey = "terrainMeshBudgetMegabytes";
        private const string LeafSwayKey = "leafSway";

        /// <summary>Writes <paramref name="options"/> as an indented JSON document.</summary>
        public static string Serialize(GraphicsOptions options)
        {
            GraphicsOptions source = options ?? GraphicsOptions.Default;
            JObject root = new() { [propertyName: SchemaVersionKey] = CurrentSchemaVersion };
            if (source.Preset.HasValue) root[propertyName: PresetKey] = source.Preset.Value.ToString();

            if (source.PostProcessing.HasValue) root[propertyName: PostProcessingKey] = source.PostProcessing.Value;

            if (source.Shadows.HasValue) root[propertyName: ShadowsKey] = source.Shadows.Value.ToString();

            if (source.AntiAliasing.HasValue)
                root[propertyName: AntiAliasingKey] = source.AntiAliasing.Value.ToString();

            if (source.RenderScale.HasValue)
                root[propertyName: RenderScaleKey] = Math.Round(value: source.RenderScale.Value, digits: 3);

            if (source.Fog.HasValue) root[propertyName: FogKey] = source.Fog.Value;

            if (source.Sky.HasValue) root[propertyName: SkyKey] = source.Sky.Value;

            if (source.MouseLookSensitivity.HasValue)
                root[propertyName: MouseLookSensitivityKey] = Math.Round(
                    value: GraphicsOptionsResolver.ResolveMouseLookSensitivity(value: source.MouseLookSensitivity),
                    digits: 3);

            if (source.CutoutLeaves.HasValue) root[propertyName: CutoutLeavesKey] = source.CutoutLeaves.Value;

            if (source.TerrainMeshBudgetMegabytes.HasValue)
                root[propertyName: TerrainMeshBudgetKey] = GraphicsOptionsResolver.ResolveTerrainMeshBudgetMegabytes(
                    value: source.TerrainMeshBudgetMegabytes);

            if (source.LeafSway.HasValue) root[propertyName: LeafSwayKey] = source.LeafSway.Value;

            return root.ToString(formatting: Formatting.Indented);
        }

        /// <summary>
        /// Parses a stored document. Returns false with a one-line <paramref name="error"/> when the text
        /// is not a JSON object of a supported schema version or a value has the wrong type; then
        /// <paramref name="options"/> is <see cref="GraphicsOptions.Default"/>.
        /// </summary>
        public static bool TryDeserialize(string json, out GraphicsOptions options, out string error)
        {
            options = GraphicsOptions.Default;
            error = null;
            if (string.IsNullOrWhiteSpace(value: json))
            {
                error = "the file is empty";
                return false;
            }

            JObject root;
            try
            {
                JToken token = JToken.Parse(json: json);
                root = token as JObject;
                if (root == null)
                {
                    error = "the document is not a JSON object";
                    return false;
                }
            }
            catch (JsonException ex)
            {
                error = "the document is not valid JSON (" + ex.Message + ")";
                return false;
            }

            JToken version = root[propertyName: SchemaVersionKey];
            if (version == null || version.Type != JTokenType.Integer)
            {
                error = "'" + SchemaVersionKey + "' is missing or not an integer";
                return false;
            }

            if (version.Value<long>() != CurrentSchemaVersion)
            {
                error = "schema version " + version.Value<long>().ToString(provider: CultureInfo.InvariantCulture) +
                        " is not supported (expected " +
                        CurrentSchemaVersion.ToString(provider: CultureInfo.InvariantCulture) + ")";
                return false;
            }

            if (!TryReadEnum(root: root, key: PresetKey, value: out GraphicsQualityPreset? preset, error: ref error) ||
                !TryReadBool(root: root, key: PostProcessingKey, value: out bool? postProcessing, error: ref error) ||
                !TryReadEnum(root: root, key: ShadowsKey, value: out GraphicsShadowQuality? shadows,
                    error: ref error) ||
                !TryReadEnum(root: root, key: AntiAliasingKey, value: out GraphicsAntiAliasing? antiAliasing,
                    error: ref error) ||
                !TryReadFloat(root: root, key: RenderScaleKey, value: out float? renderScale, error: ref error) ||
                !TryReadBool(root: root, key: FogKey, value: out bool? fog, error: ref error) ||
                !TryReadBool(root: root, key: SkyKey, value: out bool? sky, error: ref error) ||
                !TryReadFloat(root: root, key: MouseLookSensitivityKey, value: out float? mouseLookSensitivity,
                    error: ref error) ||
                !TryReadBool(root: root, key: CutoutLeavesKey, value: out bool? cutoutLeaves, error: ref error) ||
                !TryReadInt(root: root, key: TerrainMeshBudgetKey, value: out int? meshBudget, error: ref error) ||
                !TryReadBool(root: root, key: LeafSwayKey, value: out bool? leafSway, error: ref error))
                return false;

            options = new GraphicsOptions(preset: preset, postProcessing: postProcessing, shadows: shadows,
                antiAliasing: antiAliasing, renderScale: renderScale, fog: fog, sky: sky,
                mouseLookSensitivity: mouseLookSensitivity, cutoutLeaves: cutoutLeaves,
                terrainMeshBudgetMegabytes: meshBudget, leafSway: leafSway);
            return true;
        }

        private static bool TryReadInt(JObject root, string key, out int? value, ref string error)
        {
            value = null;
            JToken token = root[propertyName: key];
            if (token == null || token.Type == JTokenType.Null) return true;

            if (token.Type != JTokenType.Integer)
            {
                error = "'" + key + "' must be a whole number";
                return false;
            }

            long number = token.Value<long>();
            value = (int)Math.Max(val1: int.MinValue, val2: Math.Min(val1: int.MaxValue, val2: number));
            return true;
        }

        private static bool TryReadBool(JObject root, string key, out bool? value, ref string error)
        {
            value = null;
            JToken token = root[propertyName: key];
            if (token == null || token.Type == JTokenType.Null) return true;

            if (token.Type != JTokenType.Boolean)
            {
                error = "'" + key + "' must be true or false";
                return false;
            }

            value = token.Value<bool>();
            return true;
        }

        private static bool TryReadFloat(JObject root, string key, out float? value, ref string error)
        {
            value = null;
            JToken token = root[propertyName: key];
            if (token == null || token.Type == JTokenType.Null) return true;

            if (token.Type != JTokenType.Float && token.Type != JTokenType.Integer)
            {
                error = "'" + key + "' must be a number";
                return false;
            }

            double number = token.Value<double>();
            if (double.IsNaN(d: number) || double.IsInfinity(d: number))
            {
                error = "'" + key + "' must be a finite number";
                return false;
            }

            value = (float)number;
            return true;
        }

        private static bool TryReadEnum<TEnum>(JObject root, string key, out TEnum? value, ref string error)
            where TEnum : struct
        {
            value = null;
            JToken token = root[propertyName: key];
            if (token == null || token.Type == JTokenType.Null) return true;

            if (token.Type != JTokenType.String)
            {
                error = "'" + key + "' must be a name";
                return false;
            }

            string name = token.Value<string>();
            foreach (TEnum candidate in (TEnum[])Enum.GetValues(enumType: typeof(TEnum)))
                if (string.Equals(a: candidate.ToString(), b: name, comparisonType: StringComparison.Ordinal))
                {
                    value = candidate;
                    return true;
                }

            return true;
        }
    }
}
