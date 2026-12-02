using System;
using CoreAI.Vision;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Verifies the agent-vision capture path: a real camera renders to non-empty, valid image bytes.
    /// Runs in PlayMode because <see cref="Camera.Render"/> + <c>ReadPixels</c> require a live render
    /// pipeline. Gating / rate-limit logic is covered in EditMode by <c>AgentCameraServiceEditModeTests</c>.
    /// </summary>
    public sealed class AgentCameraCapturePlayModeTests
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
        public void CaptureToBytes_Jpeg_ProducesValidFrame()
        {
            IgnoreWithoutAGraphicsDevice();
            GameObject camObj = new(name: "AgentVisionTestCam");
            Camera cam = camObj.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.magenta;

            try
            {
                byte[] jpg = AgentCameraService.CaptureToBytes(camera: cam, maxSize: 256,
                    format: CaptureImageFormat.Jpeg,
                    width: out int width, height: out int height);

                Assert.IsNotNull(anObject: jpg);
                Assert.Greater(arg1: jpg.Length, arg2: 0, message: "Capture must produce JPEG bytes.");
                Assert.Greater(arg1: width, arg2: 0);
                Assert.Greater(arg1: height, arg2: 0);
                Assert.LessOrEqual(arg1: Mathf.Max(a: width, b: height), arg2: 1024,
                    message: "Long edge must respect the size cap.");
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
        public void CaptureToBytes_Png_ProducesValidFrame()
        {
            IgnoreWithoutAGraphicsDevice();
            GameObject camObj = new(name: "AgentVisionTestCamPng");
            Camera cam = camObj.AddComponent<Camera>();

            try
            {
                byte[] png = AgentCameraService.CaptureToBytes(camera: cam, maxSize: 128,
                    format: CaptureImageFormat.Png,
                    width: out _, height: out _);

                Assert.IsNotNull(anObject: png);
                Assert.Greater(arg1: png.Length, arg2: 0, message: "Capture must produce PNG bytes.");
                // PNG 8-byte signature.
                Assert.AreEqual(expected: 0x89, actual: png[0]);
                Assert.AreEqual(expected: 0x50, actual: png[1]); // 'P'
                Assert.AreEqual(expected: 0x4E, actual: png[2]); // 'N'
                Assert.AreEqual(expected: 0x47, actual: png[3]); // 'G'
            }
            finally
            {
                UnityEngine.Object.Destroy(obj: camObj);
            }
        }

        [Test]
        public void CaptureToBytes_ClampsResolution_AndDoesNotThrow()
        {
            IgnoreWithoutAGraphicsDevice();
            GameObject camObj = new(name: "AgentVisionTestCamClamp");
            Camera cam = camObj.AddComponent<Camera>();

            try
            {
                byte[] tiny =
                    AgentCameraService.CaptureToBytes(camera: cam, maxSize: 1, format: CaptureImageFormat.Jpeg,
                        width: out int tw, height: out int th);
                byte[] huge =
                    AgentCameraService.CaptureToBytes(camera: cam, maxSize: 8000, format: CaptureImageFormat.Jpeg,
                        width: out int hw, height: out int hh);

                Assert.Greater(arg1: tiny.Length, arg2: 0);
                Assert.Greater(arg1: huge.Length, arg2: 0);
                Assert.GreaterOrEqual(arg1: Mathf.Max(a: tw, b: th), arg2: AgentCameraService.MinSize);
                Assert.LessOrEqual(arg1: Mathf.Max(a: hw, b: hh), arg2: AgentCameraService.MaxSize);
            }
            finally
            {
                UnityEngine.Object.Destroy(obj: camObj);
            }
        }

        [Test]
        public void CaptureToBytes_NullCamera_Throws()
        {
            Assert.Throws<ArgumentNullException>(() =>
                AgentCameraService.CaptureToBytes(camera: null, maxSize: 64, format: CaptureImageFormat.Jpeg,
                    width: out _, height: out _));
        }
    }
}
