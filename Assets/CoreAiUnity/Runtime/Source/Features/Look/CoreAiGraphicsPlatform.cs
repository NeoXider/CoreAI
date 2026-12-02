using UnityEngine;
using UnityEngine.Rendering;

namespace CoreAI.Look
{
    /// <summary>Graphics defaults per runtime platform.</summary>
    public static class CoreAiGraphicsPlatform
    {
        /// <summary>
        /// <see cref="GraphicsQualityPreset.Medium"/> on WebGL and mobile,
        /// <see cref="GraphicsQualityPreset.High"/> everywhere else.
        /// </summary>
        public static GraphicsQualityPreset DefaultPresetFor(RuntimePlatform platform)
        {
            switch (platform)
            {
                case RuntimePlatform.WebGLPlayer:
                case RuntimePlatform.Android:
                case RuntimePlatform.IPhonePlayer:
                    return GraphicsQualityPreset.Medium;
                default:
                    return GraphicsQualityPreset.High;
            }
        }

        internal static ReflectionProbeTimeSlicingMode SkyProbeTimeSlicingFor(RuntimePlatform platform)
        {
            // WHY: the browser shares its render thread with input and the rest of the player loop.
            return platform == RuntimePlatform.WebGLPlayer
                ? ReflectionProbeTimeSlicingMode.IndividualFaces
                : ReflectionProbeTimeSlicingMode.NoTimeSlicing;
        }
    }
}
