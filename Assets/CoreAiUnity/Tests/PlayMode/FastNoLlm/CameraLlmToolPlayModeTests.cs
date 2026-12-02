using System;
using CoreAI.Infrastructure.World;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Verifies the camera capture path used by the vision tool: a real camera renders to a valid JPEG
    /// frame. Runs in PlayMode because <see cref="Camera.Render"/> + <c>ReadPixels</c> require a live
    /// render pipeline.
    /// </summary>
    public sealed class CameraLlmToolPlayModeTests
    {
        /// <summary>Ends the test as ignored when the editor runs with no graphics device.</summary>
        /// <remarks>
        /// WHY: these capture the screen through a RenderTexture, and a batchmode run started with
        /// -nographics has no device to create one on — "RenderTexture.Create failed" is then an
        /// unhandled error and the test fails for the machine it ran on, not for the code. The failures
        /// were invisible until 2026-09-10, because the whole PlayMode run used to abort before reaching
        /// this fixture. A graphics-capable run still exercises everything below.
        /// </remarks>
        private static void IgnoreWithoutAGraphicsDevice()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(
                    message: "No graphics device (batchmode -nographics): a RenderTexture cannot be created.");
        }

        [Test]
        public void CaptureCameraJpeg_RendersValidJpegFrame()
        {
            IgnoreWithoutAGraphicsDevice();
            GameObject camObj = new(name: "VisionTestCam");
            Camera cam = camObj.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.cyan;

            try
            {
                byte[] jpg = CameraLlmTool.CaptureCameraJpeg(targetCam: cam, width: 128, height: 96);

                Assert.IsNotNull(anObject: jpg);
                Assert.Greater(arg1: jpg.Length, arg2: 0, message: "Capture must produce JPEG bytes.");
                // JPEG SOI marker.
                Assert.AreEqual(expected: 0xFF, actual: jpg[0]);
                Assert.AreEqual(expected: 0xD8, actual: jpg[1]);
            }
            finally
            {
                UnityEngine.Object.Destroy(obj: camObj);
            }
        }

        [Test]
        public void CaptureCameraJpeg_ClampsResolutionAndDoesNotThrow()
        {
            IgnoreWithoutAGraphicsDevice();
            GameObject camObj = new(name: "VisionTestCamClamp");
            Camera cam = camObj.AddComponent<Camera>();

            try
            {
                // Below-min and above-max are clamped to 64..1024 internally; should not throw.
                byte[] tiny = CameraLlmTool.CaptureCameraJpeg(targetCam: cam, width: 1, height: 1);
                byte[] huge = CameraLlmTool.CaptureCameraJpeg(targetCam: cam, width: 8000, height: 8000);
                Assert.Greater(arg1: tiny.Length, arg2: 0);
                Assert.Greater(arg1: huge.Length, arg2: 0);
            }
            finally
            {
                UnityEngine.Object.Destroy(obj: camObj);
            }
        }

        [Test]
        public void CaptureCameraJpeg_NullCamera_Throws()
        {
            Assert.Throws<ArgumentNullException>(() =>
                CameraLlmTool.CaptureCameraJpeg(targetCam: null, width: 64, height: 64));
        }
    }
}
