using System;

namespace CoreAI.Infrastructure.Llm
{
    internal interface IDefaultVisionRoute
    {
        VisionSupportMode VisionMode { get; }
    }

    /// <summary>Explicit capability policy. Unscoped model names are only discovery hints.</summary>
    public static class VisionCapability
    {
        // WHY: these names are UI hints. An alias or quantized deployment can have different capabilities.
        private static readonly string[] VisionModelMarkers =
        {
            "gpt-4o", // gpt-4o, gpt-4o-mini (multimodal)
            "gpt-4.1", // gpt-4.1 family
            "gpt-4-turbo", // gpt-4-turbo (vision)
            "gpt-4-vision",
            "o1", // o1 / o1-mini reasoning (vision-capable)
            "o3",
            "o4",
            "vision",
            "-vl", // qwen-vl, qwen2-vl, internvl, etc.
            "vl-",
            "llava",
            "gemini", // gemini 1.5/2.x are multimodal
            "claude-3", // claude 3 / 3.5 / 3.7 are multimodal
            "claude-4",
            "claude-opus",
            "claude-sonnet",
            "pixtral",
            "llama-3.2", // llama 3.2 vision variants
            "phi-3-vision",
            "phi-4-multimodal"
        };

        /// <summary>Resolves the explicit default-route setting. Auto requires route evidence.</summary>
        public static bool IsEnabled(VisionSupportMode mode) => mode == VisionSupportMode.On;

        /// <summary>Resolves the explicit setting. The model name alone cannot prove the route accepts images.</summary>
        public static bool IsEnabled(VisionSupportMode mode, string modelName) => IsEnabled(mode: mode);

        /// <summary>Returns whether a model name alone permits image input in Auto mode.</summary>
        public static bool AutoAssumesVisionCapable(string modelName) => false;

        /// <summary>
        /// Heuristic: returns <c>true</c> when <paramref name="modelName"/> contains a known
        /// vision-capable marker. Conservative — unknown models are treated as text-only.
        /// </summary>
        public static bool ModelLooksVisionCapable(string modelName)
        {
            if (string.IsNullOrWhiteSpace(value: modelName)) return false;

            foreach (string marker in VisionModelMarkers)
                if (modelName.IndexOf(value: marker, comparisonType: StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

            return false;
        }
    }
}
