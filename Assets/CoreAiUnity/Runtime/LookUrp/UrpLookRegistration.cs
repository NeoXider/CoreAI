using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Scripting;

namespace CoreAI.Look.Urp
{
    /// <summary>
    /// Offers <see cref="UrpLookApplier"/> as the default look applier while URP is the active render
    /// pipeline. A project that installs URP but renders with another pipeline keeps the
    /// render-settings-only default.
    /// </summary>
    public static class UrpLookRegistration
    {
        /// <summary>
        /// Creates the URP applier when URP is the active pipeline, otherwise null (the registry then falls
        /// back to the render-settings applier).
        /// </summary>
        public static ICoreAiLookApplier CreateWhenUrpActive()
        {
            return GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset
                ? new UrpLookApplier()
                : null;
        }

        private static readonly UnityEngine.Pool.ObjectPool<UniversalRenderPipeline.SingleCameraRequest> CaptureRequests =
            new(createFunc: () => new UniversalRenderPipeline.SingleCameraRequest(), collectionCheck: false);

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void RegisterSingleCameraCapture() =>
            AiAttachmentUnityExtensions.RegisterSingleCameraRenderer(renderer: RenderSingleCamera);

        private static bool RenderSingleCamera(Camera camera, RenderTexture destination)
        {
            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset) return false;
            if (camera.TryGetComponent(component: out UniversalAdditionalCameraData data) &&
                data.renderType != CameraRenderType.Base)
                throw new System.NotSupportedException(message: "URP Overlay cameras cannot be captured on their own. Select a Base camera or capture the player display with include_ui=true.");

            UniversalRenderPipeline.SingleCameraRequest request = CaptureRequests.Get();
            try
            {
                request.destination = destination;
                if (!RenderPipeline.SupportsRenderRequest(camera: camera, data: request)) return false;
                RenderPipeline.SubmitRenderRequest(camera: camera, data: request);
                return true;
            }
            finally
            {
                request.destination = null;
                CaptureRequests.Release(element: request);
            }
        }

        [Preserve]
        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void Register()
        {
            CoreAiLookApplierRegistry.RegisterPipelineDefault(factory: CreateWhenUrpActive);
        }
    }
}
