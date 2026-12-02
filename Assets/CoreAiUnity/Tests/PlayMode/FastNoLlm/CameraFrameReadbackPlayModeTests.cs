using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Threading.Tasks;
#endif
using CoreAI.Ai;
using CoreAI.Vision;
using Cysharp.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
#if !UNITY_WEBGL || UNITY_EDITOR
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
#endif
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// The two readback paths on a real GPU: <see cref="AsyncGpuCameraFrameReadback"/> and
    /// <see cref="SyncCameraFrameReadback"/> each produce a decodable JPEG/PNG of the requested size, they agree on
    /// orientation and colour (a frame whose top half is blue and bottom half red decodes the same way through both),
    /// and the <c>camera</c> tool orbits its free camera and captures it end to end. Self-skips without a graphics
    /// device, and the async cases skip where the platform has no async readback.
    /// </summary>
    public sealed class CameraFrameReadbackPlayModeTests
    {
        private readonly List<Object> _created = new();

        [UnityTest]
        public IEnumerator CameraCapture_WebGlDefaultReturnsAnOffscreenWorldImage()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                Camera camera = NewSolidCamera(name: "WebGlPolicyCamera", background: Color.magenta);
                camera.enabled = false;
                camera.cullingMask = 0;
                using AgentCameraService service = new(options: null,
                    readback: CameraFrameReadback.CreateDefault(isWebGl: true), rig: null, clockSeconds: null);

                CameraCaptureResult result = await service.CaptureAsync(camera: camera, isMain: false,
                    maxSize: 128, format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);

                Assert.IsTrue(condition: result.Ok, message: result.Message);
                Assert.AreEqual(expected: CameraReadbackMode.Sync, actual: result.ReadbackMode);
                AssertJpeg(bytes: result.Bytes);
                Texture2D decoded = Decode(bytes: result.Bytes);
                Assert.AreEqual(expected: 128, actual: Mathf.Max(a: decoded.width, b: decoded.height));
                Color center = decoded.GetPixel(x: decoded.width / 2, y: decoded.height / 2);
                Assert.Greater(arg1: center.r, arg2: center.g + 0.5f);
                Assert.Greater(arg1: center.b, arg2: center.g + 0.5f);
                TestContext.WriteLine(value: $"World {result.Width}x{result.Height}: {result.MainThreadMilliseconds:F2} ms.");
            });
        }

#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator ComposedFrameCapture_SceneViewFocusedStillCapturesPlayerPixels()
        {
            IgnoreWithoutAGraphicsDevice();
            if (Application.isBatchMode) Assert.Ignore(message: "Run in a visible Editor with Scene view available.");

            UnityEditor.EditorWindow previous = UnityEditor.EditorWindow.focusedWindow;
            UnityEditor.SceneView sceneView = UnityEditor.SceneView.lastActiveSceneView ??
                                              UnityEditor.EditorWindow.GetWindow<UnityEditor.SceneView>();
            Camera player = NewSolidCamera(name: "SceneFocusPlayer", background: Color.magenta);
            player.depth = 1000f;
            player.cullingMask = 0;
            using AgentCameraService service = new();
            try
            {
                sceneView.Show();
                sceneView.Focus();
                for (int frame = 0; frame < 4 && UnityEditor.EditorWindow.focusedWindow != sceneView; frame++)
                    yield return null;
                Assert.AreSame(expected: sceneView, actual: UnityEditor.EditorWindow.focusedWindow);

                UniTask<CameraCaptureResult> capture = service.CaptureDisplayAsync(playerCamera: player,
                    maxSize: 128, format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);
                for (int frame = 0; frame < 6 && capture.Status == UniTaskStatus.Pending; frame++)
                    yield return null;

                Assert.AreEqual(expected: UniTaskStatus.Succeeded, actual: capture.Status);
                CameraCaptureResult result = capture.GetAwaiter().GetResult();
                Assert.IsTrue(condition: result.Ok, message: result.Message);
                Texture2D image = Decode(bytes: result.Bytes);
                Color center = image.GetPixel(x: image.width / 2, y: image.height / 2);
                Assert.Greater(arg1: center.r, arg2: center.g + 0.5f);
                Assert.Greater(arg1: center.b, arg2: center.g + 0.5f);
                Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
            }
            finally
            {
                previous?.Focus();
            }
        }
#endif

        [Test]
        public void ComposedFrameCapture_NoGraphicsFailsBeforeQueueing()
        {
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(message: "Run without a graphics device to exercise the display guard.");

            Camera player = NewSolidCamera(name: "UnavailableDisplayPlayer", background: Color.black);
            using AgentCameraService service = new();
            int pending = ComposedFrameCapture.PendingCount;
            UniTask<CameraCaptureResult> capture = service.CaptureDisplayAsync(playerCamera: player,
                maxSize: 128, format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: UniTaskStatus.Succeeded, actual: capture.Status);
            CameraCaptureResult result = capture.GetAwaiter().GetResult();
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "display_unavailable", actual: result.Error);
            StringAssert.Contains(expected: "graphics device", actual: result.Message);
            Assert.AreEqual(expected: pending, actual: ComposedFrameCapture.PendingCount);
        }

        [UnityTest]
        public IEnumerator ComposedFrameCapture_GraphicalStandaloneBatchCapturesPixels()
        {
            if (Application.isEditor || !Application.isBatchMode)
                Assert.Ignore(message: "Run a graphical standalone test player with -batchmode.");
            IgnoreWithoutAGraphicsDevice();

            Camera player = NewSolidCamera(name: "BatchCapturePlayer", background: Color.magenta);
            player.depth = 1000f;
            player.cullingMask = 0;
            using AgentCameraService service = new();
            UniTask<CameraCaptureResult> capture = service.CaptureDisplayAsync(playerCamera: player,
                maxSize: 128, format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);
            for (int frame = 0; frame < 6 && capture.Status == UniTaskStatus.Pending; frame++)
                yield return null;

            Assert.AreEqual(expected: UniTaskStatus.Succeeded, actual: capture.Status);
            CameraCaptureResult result = capture.GetAwaiter().GetResult();
            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Texture2D image = Decode(bytes: result.Bytes);
            Color center = image.GetPixel(x: image.width / 2, y: image.height / 2);
            Assert.Greater(arg1: center.r, arg2: center.g + 0.5f);
            Assert.Greater(arg1: center.b, arg2: center.g + 0.5f);
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [UnityTest]
        public IEnumerator CameraCapture_WebGlMissingDisplayFrameReturnsTimeoutFromPublicTool()
        {
            IgnoreWithoutAGraphicsDevice();
            Camera player = NewSolidCamera(name: "WebGlMissingDisplayFrame", background: Color.black);
            player.tag = "MainCamera";
            player.depth = 1000f;
            AgentCameraOptions options = AgentCameraOptions.CreateDefault();
            options.MinCaptureIntervalSeconds = 0;
            double clock = 0d;
            using AgentCameraService service = new(options: options, readback: null, rig: null,
                clockSeconds: () => clock);
            using AgentCameraService otherService = new(options: options);
            CameraLlmTool tool = new(service: service, agentRoleId: "test");
            AIFunction capture = tool.CreateAIFunctions().Single(function => function.Name == "camera_capture");
            AIFunctionArguments args = new(arguments: new Dictionary<string, object>
                { ["cameraName"] = player.name, ["include_ui"] = true, ["maxSize"] = 128 });

            ComposedFrameCapture.HoldEndOfFrame = true;
            try
            {
                Task<object> pending = capture.InvokeAsync(arguments: args).AsTask();
                for (int frame = 0; frame < 6 && ComposedFrameCapture.PendingCount == 0; frame++)
                    yield return null;
                Assert.AreEqual(expected: 1, actual: ComposedFrameCapture.PendingCount);

                CameraLlmTool otherTool = new(service: otherService, agentRoleId: "other");
                AIFunction overlap = otherTool.CreateAIFunctions().Single(function => function.Name == "camera_capture");
                Task<object> busy = overlap.InvokeAsync(arguments: args).AsTask();
                yield return PlayModeTestAwait.WaitTask(task: busy, timeoutSeconds: 1f, operationName: "busy capture");
                JObject busyReply = JObject.Parse(json: busy.Result.ToString());
                Assert.AreEqual(expected: "capture_failed", actual: (string)busyReply["error"]);
                StringAssert.Contains(expected: "already in progress", actual: (string)busyReply["message"]);
                Assert.AreEqual(expected: 1, actual: ComposedFrameCapture.PendingCount);

                clock = options.CaptureTimeout.TotalSeconds - 0.001d;
                yield return null;
                Assert.IsFalse(condition: pending.IsCompleted);
                clock = options.CaptureTimeout.TotalSeconds;
                yield return PlayModeTestAwait.WaitTask(task: pending, timeoutSeconds: 2f,
                    operationName: "composed capture timeout");
                JObject reply = JObject.Parse(json: pending.Result.ToString());
                Assert.AreEqual(expected: "capture_timeout", actual: (string)reply["error"]);
                StringAssert.Contains(expected: "capture deadline", actual: (string)reply["message"]);
                Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
            }
            finally
            {
                ComposedFrameCapture.HoldEndOfFrame = false;
            }

            Task<object> recovered = capture.InvokeAsync(arguments: args).AsTask();
            yield return PlayModeTestAwait.WaitTask(task: recovered, timeoutSeconds: 2f,
                operationName: "composed capture after timeout");
            AssertJpeg(bytes: ((LlmToolImageResult)recovered.Result).Images[0].Data);
            Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
        }

        [UnityTest]
        public IEnumerator CameraCapture_WebGlCallerCancellationReleasesTheDisplayRequest()
        {
            IgnoreWithoutAGraphicsDevice();
            Camera player = NewSolidCamera(name: "WebGlCanceledFrame", background: Color.black);
            player.depth = 1000f;
            using AgentCameraService service = new();
            using CancellationTokenSource cancellation = new();
            ComposedFrameCapture.HoldEndOfFrame = true;
            try
            {
                UniTask<CameraCaptureResult> capture = service.CaptureDisplayAsync(playerCamera: player, maxSize: 128,
                    format: CaptureImageFormat.Jpeg, cancellationToken: cancellation.Token);
                Assert.AreEqual(expected: 1, actual: ComposedFrameCapture.PendingCount);
                cancellation.Cancel();
                for (int frame = 0; frame < 6 && ComposedFrameCapture.PendingCount != 0; frame++)
                    yield return null;

                Assert.AreEqual(expected: UniTaskStatus.Canceled, actual: capture.Status);
                Assert.Throws<System.OperationCanceledException>(code: () => capture.GetAwaiter().GetResult());
                Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
            }
            finally
            {
                ComposedFrameCapture.HoldEndOfFrame = false;
            }
        }
#else
        [UnityTest]
        public IEnumerator ComposedFrameCapture_UsingOnlyUpdateCompletesTimeoutAndCancellation() =>
            VerifyWatchdogWithoutPhase(removedPhase: typeof(PreLateUpdate.ScriptRunBehaviourLateUpdate));

        [UnityTest]
        public IEnumerator ComposedFrameCapture_UsingOnlyLateUpdateCompletesTimeoutAndCancellation() =>
            VerifyWatchdogWithoutPhase(removedPhase: typeof(Update.ScriptRunBehaviourUpdate));

        private IEnumerator VerifyWatchdogWithoutPhase(System.Type removedPhase)
        {
            IgnoreWithoutAGraphicsDevice();
            return UniTask.ToCoroutine(async () =>
            {
                Camera player = NewSolidCamera(name: "StrandedCapturePlayer", background: Color.black);
                double clock = 0;
                AgentCameraOptions options = AgentCameraOptions.CreateDefault();
                options.CaptureTimeout = System.TimeSpan.FromSeconds(value: 1);
                using AgentCameraService service = new(options: options, readback: null, rig: null,
                    clockSeconds: () => clock);
                using CancellationTokenSource cancellation = new();
                PlayerLoopSystem previous = PlayerLoop.GetCurrentPlayerLoop();
                try
                {
                    // WHY: enqueue after the current finish dispatch has taken its queue snapshot.
                    Assert.IsTrue(condition: await ComposedFrameCapture.WaitForDrawAsync(
                        cancellationToken: CancellationToken.None));
                    UniTask<CameraCaptureResult> expired = service.CaptureDisplayAsync(playerCamera: player,
                        maxSize: 128, format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);
                    UniTask<CameraCaptureResult> canceled = service.CaptureDisplayAsync(playerCamera: player,
                        maxSize: 128, format: CaptureImageFormat.Jpeg, cancellationToken: cancellation.Token);
                    previous = PlayerLoop.GetCurrentPlayerLoop();
                    PlayerLoopSystem replacement = PlayerLoop.GetCurrentPlayerLoop();
                    Assert.IsTrue(condition: RemovePlayerLoopNode(parent: ref replacement, type: removedPhase));
                    Assert.IsTrue(condition: RemovePlayerLoopNode(parent: ref replacement,
                        type: typeof(ComposedFrameCapture)));
                    PlayerLoop.SetPlayerLoop(loop: replacement);

                    Assert.AreEqual(expected: 2, actual: ComposedFrameCapture.PendingCount);
                    clock = 2;
                    cancellation.Cancel();
                    for (int frame = 0; frame < 4 && (expired.Status == UniTaskStatus.Pending ||
                        canceled.Status == UniTaskStatus.Pending); frame++)
                        await UniTask.NextFrame();

                    Assert.AreEqual(expected: UniTaskStatus.Succeeded, actual: expired.Status);
                    CameraCaptureResult result = expired.GetAwaiter().GetResult();
                    Assert.AreEqual(expected: "capture_timeout", actual: result.Error);
                    Assert.AreEqual(expected: UniTaskStatus.Canceled, actual: canceled.Status);
                    Assert.Throws<System.OperationCanceledException>(code: () => canceled.GetAwaiter().GetResult());
                    PlayerLoopSystem current = PlayerLoop.GetCurrentPlayerLoop();
                    Assert.IsFalse(condition: RemovePlayerLoopNode(parent: ref current,
                        type: typeof(ComposedFrameCapture)));
                    Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
                }
                finally
                {
                    PlayerLoop.SetPlayerLoop(loop: previous);
                }
            });
        }

        [UnityTest]
        public IEnumerator ComposedFrameCapture_RetriesWhenNativeFinishPhaseReturns() =>
            VerifyMissingFinishPhase(restorePhase: true);

        [UnityTest]
        public IEnumerator ComposedFrameCapture_ReportsMissingNativeFinishPhaseBeforeDeadline() =>
            VerifyMissingFinishPhase(restorePhase: false);

        private IEnumerator VerifyMissingFinishPhase(bool restorePhase)
        {
            return UniTask.ToCoroutine(async () =>
            {
                Assert.IsTrue(condition: await ComposedFrameCapture.WaitForDrawAsync(
                    cancellationToken: CancellationToken.None));
                PlayerLoopSystem previous = PlayerLoop.GetCurrentPlayerLoop();
                PlayerLoopSystem renderingWithoutHook = PlayerLoop.GetCurrentPlayerLoop();
                Assert.IsTrue(condition: RemovePlayerLoopNode(parent: ref renderingWithoutHook,
                    type: typeof(ComposedFrameCapture)));
                PlayerLoopSystem withoutFinish = PlayerLoop.GetCurrentPlayerLoop();
                Assert.IsTrue(condition: RemovePlayerLoopNode(parent: ref withoutFinish,
                    type: typeof(ComposedFrameCapture)));
                Assert.IsTrue(condition: RemovePlayerLoopNode(parent: ref withoutFinish,
                    type: typeof(PostLateUpdate.FinishFrameRendering)));

                UniTask<bool> capture = ComposedFrameCapture.WaitForDrawAsync(
                    cancellationToken: CancellationToken.None, deadline: 10, clockSeconds: FixedClock);
                try
                {
                    PlayerLoop.SetPlayerLoop(loop: withoutFinish);
                    await UniTask.NextFrame();
                    await UniTask.NextFrame();
                    ComposedFrameCapture.UpdatePendingRequests();
                    Assert.AreEqual(expected: UniTaskStatus.Pending, actual: capture.Status);
                    Assert.AreEqual(expected: 1, actual: ComposedFrameCapture.PendingCount);

                    if (restorePhase) PlayerLoop.SetPlayerLoop(loop: renderingWithoutHook);
                    for (int frame = 0; frame < 4 && capture.Status == UniTaskStatus.Pending; frame++)
                        await UniTask.NextFrame();

                    if (restorePhase)
                    {
                        Assert.AreEqual(expected: UniTaskStatus.Succeeded, actual: capture.Status);
                        Assert.IsTrue(condition: capture.GetAwaiter().GetResult());
                    }
                    else
                    {
                        Assert.AreEqual(expected: UniTaskStatus.Faulted, actual: capture.Status);
                        System.NotSupportedException failure = Assert.Throws<System.NotSupportedException>(
                            code: () => capture.GetAwaiter().GetResult());
                        StringAssert.Contains(expected: "no FinishFrameRendering phase", actual: failure.Message);
                    }

                    Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
                }
                finally
                {
                    PlayerLoop.SetPlayerLoop(loop: previous);
                }
            });
        }

        private static bool RemovePlayerLoopNode(ref PlayerLoopSystem parent, System.Type type)
        {
            PlayerLoopSystem[] nodes = parent.subSystemList;
            if (nodes == null) return false;
            for (int i = 0; i < nodes.Length; i++)
            {
                if (nodes[i].type == type)
                {
                    parent.subSystemList = nodes.Where(node => node.type != type).ToArray();
                    return true;
                }

                if (RemovePlayerLoopNode(parent: ref nodes[i], type: type)) return true;
            }

            return false;
        }

        [UnityTest]
        public IEnumerator ComposedFrameCapture_IdleFramesDoNotRecordHeartbeat()
        {
            Assert.IsTrue(condition: ComposedFrameCapture.PendingCount == 0);
            UniTask<bool> warm = ComposedFrameCapture.WaitForDrawAsync(cancellationToken: CancellationToken.None);
            InstalledFinishHook().Invoke();
            Assert.IsTrue(condition: warm.GetAwaiter().GetResult());
            int lastFinish = ComposedFrameCapture.LastFinishFrame;

            for (int frame = 0; frame < 3; frame++) yield return null;

            Assert.AreEqual(expected: lastFinish, actual: ComposedFrameCapture.LastFinishFrame);
            Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
        }

        [UnityTest]
        public IEnumerator ComposedFrameCapture_RestoreDefaultLoopThenCaptureTenFramesWithEmptyQueue()
        {
            IgnoreWithoutAGraphicsDevice();
            if (Application.isEditor && Application.isBatchMode)
                Assert.Ignore(message: "Run in a visible graphical Game view.");

            Camera player = NewSolidCamera(name: "RestoredLoopPlayer", background: Color.magenta);
            player.cullingMask = 0;
            player.depth = 1000f;
            using AgentCameraService service = new();
            PlayerLoopSystem previous = PlayerLoop.GetCurrentPlayerLoop();
            try
            {
                for (int shot = 0; shot <= 10; shot++)
                {
                    if (shot == 1) PlayerLoop.SetPlayerLoop(loop: PlayerLoop.GetDefaultPlayerLoop());
                    UniTask<CameraCaptureResult> capture = service.CaptureDisplayAsync(playerCamera: player,
                        maxSize: 128, format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);
                    for (int frame = 0; frame < 4 && capture.Status == UniTaskStatus.Pending; frame++)
                        yield return null;

                    Assert.AreEqual(expected: UniTaskStatus.Succeeded, actual: capture.Status,
                        message: $"Capture {shot} must finish even after restoring the player loop.");
                    CameraCaptureResult result = capture.GetAwaiter().GetResult();
                    Assert.IsTrue(condition: result.Ok, message: result.Message);
                    AssertJpeg(bytes: result.Bytes);
                    Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
                    if (shot == 0) previous = PlayerLoop.GetCurrentPlayerLoop();
                }
            }
            finally
            {
                PlayerLoop.SetPlayerLoop(loop: previous);
            }
        }

        [Test]
        public void ComposedFrameCapture_FinishHookPollsCancellationAndDeadlineAndDrainsQueue()
        {
            using CancellationTokenSource cancellation = new();
            UniTask<bool> canceled = ComposedFrameCapture.WaitForDrawAsync(cancellationToken: cancellation.Token);
            UniTask<bool> expired = ComposedFrameCapture.WaitForDrawAsync(cancellationToken: CancellationToken.None,
                deadline: 1, clockSeconds: FixedClock);
            Assert.AreEqual(expected: 2, actual: ComposedFrameCapture.PendingCount);

            cancellation.Cancel();
            Assert.AreEqual(expected: UniTaskStatus.Pending, actual: canceled.Status);
            InstalledFinishHook().Invoke();

            Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
            Assert.AreEqual(expected: UniTaskStatus.Canceled, actual: canceled.Status);
            Assert.Throws<System.OperationCanceledException>(code: () => canceled.GetAwaiter().GetResult());
            Assert.IsFalse(condition: expired.GetAwaiter().GetResult());
        }

#if !ENABLE_IL2CPP
        [Test]
        public void ComposedFrameCapture_IdleAndWarmedCancellableDispatchAllocateZero()
        {
            using CancellationTokenSource cancellation = new();
            CancellationToken token = cancellation.Token;
            System.Func<double> clock = FixedClock;
            UniTask<bool> warm = ComposedFrameCapture.WaitForDrawAsync(cancellationToken: token,
                deadline: 10, clockSeconds: clock);
            PlayerLoopSystem.UpdateFunction hook = InstalledFinishHook();
            hook.Invoke();
            Assert.IsTrue(condition: warm.GetAwaiter().GetResult());
            for (int i = 0; i < 8; i++) Assert.IsTrue(condition: DispatchOneCapture(hook: hook, token: token, clock: clock));

            long before = System.GC.GetAllocatedBytesForCurrentThread();
            bool completed = true;
            for (int i = 0; i < 64; i++)
            {
                hook.Invoke();
                ComposedFrameCapture.UpdatePendingRequests();
                ComposedFrameCapture.UpdatePendingRequests();
                completed &= DispatchOneCapture(hook: hook, token: token, clock: clock);
            }
            long bytes = System.GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.IsTrue(condition: completed);
            Assert.AreEqual(expected: 0L, actual: bytes);
            Assert.AreEqual(expected: 0, actual: ComposedFrameCapture.PendingCount);
        }

        private static bool DispatchOneCapture(PlayerLoopSystem.UpdateFunction hook, CancellationToken token,
            System.Func<double> clock)
        {
            UniTask<bool> capture = ComposedFrameCapture.WaitForDrawAsync(cancellationToken: token,
                deadline: 10, clockSeconds: clock);
            ComposedFrameCapture.UpdatePendingRequests();
            ComposedFrameCapture.UpdatePendingRequests();
            hook.Invoke();
            return capture.GetAwaiter().GetResult();
        }
#endif

        private static double FixedClock() => 2d;

        private static PlayerLoopSystem.UpdateFunction InstalledFinishHook()
        {
            foreach (PlayerLoopSystem group in PlayerLoop.GetCurrentPlayerLoop().subSystemList)
            {
                if (group.type != typeof(PostLateUpdate)) continue;
                PlayerLoopSystem[] phases = group.subSystemList;
                for (int i = 0; i + 1 < phases.Length; i++)
                    if (phases[i].type == typeof(PostLateUpdate.FinishFrameRendering) &&
                        phases[i + 1].type == typeof(ComposedFrameCapture))
                        return phases[i + 1].updateDelegate;
            }

            throw new System.InvalidOperationException(message: "Capture hook was not installed after FinishFrameRendering.");
        }
#endif

        [UnityTest]
        public IEnumerator CameraCapture_RecreatesReleasedTargetAndReadsNewCaptureSize()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                Camera camera = NewSolidCamera(name: "RecreatedCaptureTarget", background: Color.magenta);
                camera.allowHDR = false;
                camera.cullingMask = 0;
                camera.enabled = false;
                RenderTexture previous = RenderTexture.active;
                RenderTexture released = new(width: 64, height: 64, depth: 24, format: RenderTextureFormat.ARGB32);
                _created.Add(item: released);
                Assert.IsTrue(condition: released.Create());
                released.Release();
                Assert.IsFalse(condition: released.IsCreated());
                try
                {
                    AiAttachmentUnityExtensions.RenderCamera(camera: camera, target: released);
                    Assert.IsTrue(condition: released.IsCreated());
                }
                finally
                {
                    camera.targetTexture = null;
                    RenderTexture.active = previous;
                }

                ICameraFrameReadback readback = CameraFrameReadback.CreateDefault(isWebGl: true);
                CameraFrameReadbackResult small = await readback.CaptureAsync(camera: camera, width: 64, height: 64,
                    format: CaptureImageFormat.Jpeg, jpegQuality: 75, cancellationToken: CancellationToken.None);
                CameraFrameReadbackResult resized = await readback.CaptureAsync(camera: camera, width: 128, height: 72,
                    format: CaptureImageFormat.Jpeg, jpegQuality: 75, cancellationToken: CancellationToken.None);
                Assert.AreEqual(expected: 64, actual: Decode(bytes: small.Bytes).width);
                Texture2D frame = Decode(bytes: resized.Bytes);
                Assert.AreEqual(expected: 128, actual: frame.width);
                Assert.AreEqual(expected: 72, actual: frame.height);
                Color center = frame.GetPixel(x: 64, y: 36);
                Assert.Greater(arg1: center.r, arg2: center.g + 0.5f);
                Assert.Greater(arg1: center.b, arg2: center.g + 0.5f);
                Assert.IsNull(anObject: camera.targetTexture);
                Assert.AreSame(expected: previous, actual: RenderTexture.active);
            });
        }

        [UnityTest]
        public IEnumerator CameraCapture_PlayerDisplayIncludesOverlayCanvasAndToolkit()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                if (Application.isEditor && Application.isBatchMode)
                    Assert.Ignore(message: "Run with a visible Game view or a graphical player for end-of-frame capture.");

                Camera player = NewSolidCamera(name: "VisionPlayerDisplay", background: Color.red);
                player.tag = "MainCamera";
                player.cullingMask = 0;
                player.depth = 1000f;
                player.allowHDR = false;
                GameObject canvasObject = new(name: "VisionOverlayCanvas");
                _created.Add(item: canvasObject);
                Canvas canvas = canvasObject.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                GameObject swatch = new(name: "GreenOverlay", components: new[] { typeof(RectTransform), typeof(UnityEngine.UI.Image) });
                _created.Add(item: swatch);
                RectTransform rect = swatch.GetComponent<RectTransform>();
                rect.SetParent(parent: canvas.transform, worldPositionStays: false);
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = new Vector2(x: 0.5f, y: 0.5f);
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;
                swatch.GetComponent<UnityEngine.UI.Image>().color = Color.green;

                PanelSettings settings = ScriptableObject.CreateInstance<PanelSettings>();
                _created.Add(item: settings);
                // WHY: a panel without a theme does not render at all ("No Theme Style Sheet set"), so the capture
                // would miss the UI Toolkit swatch for a reason that has nothing to do with the capture.
                settings.themeStyleSheet = Resources.Load<ThemeStyleSheet>(
                    path: CoreAI.ChatOverlay.CoreAiChatOverlaySettings.DefaultThemeResourcePath);
                Assert.IsNotNull(anObject: settings.themeStyleSheet, message: "the packaged runtime theme loads");
                GameObject documentObject = new(name: "VisionToolkitOverlay");
                _created.Add(item: documentObject);
                documentObject.SetActive(value: false);
                UIDocument document = documentObject.AddComponent<UIDocument>();
                document.panelSettings = settings;
                documentObject.SetActive(value: true);
                document.rootVisualElement.Add(child: new VisualElement
                {
                    style =
                    {
                        position = Position.Absolute,
                        top = 0f,
                        right = 0f,
                        width = Length.Percent(value: 50f),
                        height = Length.Percent(value: 50f),
                        backgroundColor = Color.blue
                    }
                });

                AgentCameraOptions options = AgentCameraOptions.CreateDefault();
                options.MinCaptureIntervalSeconds = 0;
                using AgentCameraService service = new(options: options,
                    readback: CameraFrameReadback.CreateDefault(isWebGl: true), rig: null, clockSeconds: null);
                CameraLlmTool tool = new(service: service, agentRoleId: "test");
                AIFunction capture = tool.CreateAIFunctions().Single(f => f.Name == "camera_capture");
                AIFunction screenshot = tool.CreateAIFunctions().Single(f => f.Name == "screenshot");
                Dictionary<string, object> args = new() { ["cameraName"] = player.name, ["maxSize"] = 512 };
                await UniTask.NextFrame();
                CameraCaptureResult timedDisplay = await service.CaptureDisplayAsync(playerCamera: player, maxSize: 512,
                    format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);
                Assert.IsTrue(condition: timedDisplay.Ok, message: timedDisplay.Message);
                Assert.AreEqual(expected: CameraReadbackMode.Sync, actual: timedDisplay.ReadbackMode);
                TestContext.WriteLine(value: $"Composed {timedDisplay.Width}x{timedDisplay.Height}: {timedDisplay.MainThreadMilliseconds:F2} ms.");

                object display = await capture.InvokeAsync(arguments: new AIFunctionArguments(arguments: args));
                await UniTask.SwitchToMainThread();
                Texture2D displayed = DecodeToolImage(result: display);
                Color bottomLeft = displayed.GetPixel(x: displayed.width / 4, y: displayed.height / 4);
                Color topRight = displayed.GetPixel(x: displayed.width * 3 / 4, y: displayed.height * 3 / 4);
                Assert.Greater(arg1: bottomLeft.g, arg2: bottomLeft.r + 0.5f, message: "Screen Space Overlay");
                Assert.Greater(arg1: topRight.b, arg2: topRight.r + 0.5f, message: "UI Toolkit");

                args["include_ui"] = false;
                object world = await screenshot.InvokeAsync(arguments: new AIFunctionArguments(arguments: args));
                await UniTask.SwitchToMainThread();
                Texture2D offscreen = DecodeToolImage(result: world);
                Color corner = offscreen.GetPixel(x: offscreen.width / 4, y: offscreen.height / 4);
                Assert.Greater(arg1: corner.r, arg2: corner.g + 0.5f);
                Color oppositeCorner = offscreen.GetPixel(x: offscreen.width * 3 / 4, y: offscreen.height * 3 / 4);
                Assert.Greater(arg1: oppositeCorner.r, arg2: oppositeCorner.b + 0.5f);

                args["cameraName"] = "agent";
                args["include_ui"] = true;
                object pair = await capture.InvokeAsync(arguments: new AIFunctionArguments(arguments: args));
                Assert.IsInstanceOf<LlmToolImageResult>(actual: pair, message: pair?.ToString());
                Assert.AreEqual(expected: 2, actual: ((LlmToolImageResult)pair).Images.Count);
            });
        }

        [UnityTest]
        [Explicit(reason: "Requires a graphical player or Game view with at least a 1920 by 1080 surface.")]
        public IEnumerator CameraCapture_WarmLargeCanvasStaysWithinFrameAndAllocationBudgets()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                if ((Application.isEditor && Application.isBatchMode) || Screen.width < 1920 || Screen.height < 1080)
                    Assert.Ignore(message: "A visible game surface at 1920 by 1080 or larger is required.");

                const int warmups = 3;
                const int sampleCount = 12;
                const double budgetMilliseconds = 50;
                const double longestFrameBudgetMilliseconds = 100;
                const long overheadBudgetBytes = 16 * 1024;
                Camera player = NewSolidCamera(name: "VisionCaptureBudget", background: Color.red);
                player.depth = 1000;
                player.cullingMask = 0;
                GameObject overlayObject = new(name: "Capture Budget Canvas");
                _created.Add(item: overlayObject);
                overlayObject.AddComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                GameObject imageObject = new(name: "Canvas surface", components:
                    new[] { typeof(RectTransform), typeof(UnityEngine.UI.Image) });
                _created.Add(item: imageObject);
                RectTransform rect = imageObject.GetComponent<RectTransform>();
                rect.SetParent(parent: overlayObject.transform, worldPositionStays: false);
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;
                imageObject.GetComponent<UnityEngine.UI.Image>().color = Color.green;

                using AgentCameraService service = new(options: null,
                    readback: new SyncCameraFrameReadback(), rig: null, clockSeconds: null);
                double maxMs = 0;
                double longestFrameMs = 0;
                long maxOverhead = 0;
                long maxOffscreenOverhead = 0;
                using ProfilerRecorder allocations = ProfilerRecorder.StartNew(category: ProfilerCategory.Memory,
                    statName: "GC Allocated In Frame", capacity: 1);
                for (int i = 0; i < 2 * (warmups + sampleCount); i++)
                {
                    await UniTask.NextFrame();
                    await UniTask.NextFrame();
                    long idleFrameBytes = allocations.Valid ? allocations.LastValue : 0;
                    bool offscreen = i % 2 == 1;
                    CameraCaptureResult frame = offscreen
                        ? await service.CaptureAsync(camera: player, isMain: false, maxSize: 512,
                            format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None)
                        : await service.CaptureDisplayAsync(playerCamera: player, maxSize: 512,
                            format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);
                    Assert.IsTrue(condition: frame.Ok, message: frame.Message);
                    Assert.AreEqual(expected: 512, actual: Mathf.Max(a: frame.Width, b: frame.Height));
                    await UniTask.NextFrame();
                    if (i < 2 * warmups) continue;
                    longestFrameMs = System.Math.Max(val1: longestFrameMs, val2: Time.unscaledDeltaTime * 1000d);
                    maxMs = System.Math.Max(val1: maxMs, val2: frame.MainThreadMilliseconds);
                    if (!allocations.Valid) continue;
                    long overhead = allocations.LastValue - idleFrameBytes - frame.SizeBytes;
                    if (offscreen)
                        maxOffscreenOverhead = System.Math.Max(val1: maxOffscreenOverhead, val2: overhead);
                    else
                        maxOverhead = System.Math.Max(val1: maxOverhead, val2: overhead);
                }

                TestContext.WriteLine(value: $"{Screen.width}x{Screen.height}, {sampleCount} warm captures. Max capture {maxMs:F2} ms, longest frame {longestFrameMs:F2} ms, {maxOverhead} managed bytes above the idle frame and JPEG.");
                TestContext.WriteLine(value: $"Warm offscreen allocation overhead: {maxOffscreenOverhead} bytes.");
                Assert.LessOrEqual(arg1: maxMs, arg2: budgetMilliseconds);
                Assert.LessOrEqual(arg1: longestFrameMs, arg2: longestFrameBudgetMilliseconds);
                if (!allocations.Valid)
                    Assert.Inconclusive(message: "Run a Development player with the GC Allocated In Frame profiler counter.");
                Assert.LessOrEqual(arg1: maxOverhead, arg2: overheadBudgetBytes);
                Assert.LessOrEqual(arg1: maxOffscreenOverhead, arg2: overheadBudgetBytes);
            });
        }

        [UnityTest]
        public IEnumerator CameraLook_RobloxNegativePitchSeesTheGround()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                Camera player = NewSolidCamera(name: "VisionGroundPlayer", background: Color.red);
                player.tag = "MainCamera";
                player.cullingMask = 1 << 30;
                GameObject ground = GameObject.CreatePrimitive(type: PrimitiveType.Cube);
                _created.Add(item: ground);
                ground.layer = 30;
                ground.transform.localScale = new Vector3(x: 64, y: 1, z: 64);
                Shader shader = Shader.Find(name: "Universal Render Pipeline/Unlit") ?? Shader.Find(name: "Unlit/Color");
                Assert.IsNotNull(anObject: shader);
                Material material = new(shader: shader) { color = Color.green };
                _created.Add(item: material);
                ground.GetComponent<MeshRenderer>().sharedMaterial = material;
                using AgentCameraService service = new(options: null,
                    readback: CameraFrameReadback.CreateDefault(isWebGl: true), rig: null, clockSeconds: null);
                CameraLlmTool tool = new(service: service, agentRoleId: "ground");
                AIFunction[] functions = tool.CreateAIFunctions().ToArray();
                AIFunction look = functions.Single(function => function.Name == "camera_look");
                object pose = await look.InvokeAsync(arguments: new AIFunctionArguments(arguments:
                    new Dictionary<string, object> { ["cameraName"] = "agent", ["posY"] = 80, ["rotX"] = -90 }));
                await UniTask.SwitchToMainThread();
                Assert.IsTrue(condition: (bool)JObject.Parse(json: pose.ToString())["ok"], message: pose.ToString());
                Assert.IsTrue(condition: service.TryGetFreeCamera(agentRoleId: "ground", create: false, camera: out Camera own));
                Assert.Greater(arg1: Vector3.Dot(lhs: own.transform.forward, rhs: Vector3.down), arg2: 0.99f);

                AIFunction capture = functions.Single(function => function.Name == "camera_capture");
                object image = await capture.InvokeAsync(arguments: new AIFunctionArguments(arguments:
                    new Dictionary<string, object> { ["cameraName"] = "agent", ["maxSize"] = 128 }));
                await UniTask.SwitchToMainThread();
                Texture2D decoded = DecodeToolImage(result: image);
                Color center = decoded.GetPixel(x: decoded.width / 2, y: decoded.height / 2);
                Assert.Greater(arg1: center.g, arg2: center.r + 0.5f);
            });
        }

        private Texture2D DecodeToolImage(object result)
        {
            Assert.IsInstanceOf<LlmToolImageResult>(actual: result, message: result?.ToString());
            return Decode(bytes: ((LlmToolImageResult)result).Images.Single().Memory.ToArray());
        }

        [UnityTest]
        public IEnumerator CameraCapture_NeverCompletingReadbackTimesOut()
        {
            return UniTask.ToCoroutine(async () =>
            {
                Camera camera = NewSolidCamera(name: "NoFrameCamera", background: Color.black);
                AgentCameraOptions options = AgentCameraOptions.CreateDefault();
                using AgentCameraService service = new(options: options, readback: new NoFrameReadback(), rig: null,
                    clockSeconds: null);
                options.CaptureTimeout = System.TimeSpan.FromMilliseconds(value: 40d);
                CameraCaptureResult result = await service.CaptureAsync(camera: camera, isMain: false,
                    maxSize: 128, format: CaptureImageFormat.Jpeg, cancellationToken: CancellationToken.None);
                Assert.AreEqual(expected: "capture_timeout", actual: result.Error);
                StringAssert.Contains(expected: "capture deadline", actual: result.Message);
            });
        }

        [UnityTest]
        public IEnumerator CameraCapture_SynchronousDeadlineOverrunReturnsTimeoutFromPublicTool()
        {
            return UniTask.ToCoroutine(async () =>
            {
                Camera camera = NewSolidCamera(name: "LateFrameCamera", background: Color.black);
                AgentCameraOptions options = AgentCameraOptions.CreateDefault();
                double clock = 0d;
                using AgentCameraService service = new(options: options,
                    readback: new LateSyncReadback(finish: () => clock = options.CaptureTimeout.TotalSeconds + 1d),
                    rig: null, clockSeconds: () => clock);
                CameraLlmTool tool = new(service: service, agentRoleId: "test");
                AIFunction capture = tool.CreateAIFunctions().Single(function => function.Name == "camera_capture");

                object result = await capture.InvokeAsync(arguments: new AIFunctionArguments(arguments:
                    new Dictionary<string, object> { ["cameraName"] = camera.name, ["include_ui"] = false }));
                JObject reply = JObject.Parse(json: result.ToString());

                Assert.AreEqual(expected: "capture_timeout", actual: (string)reply["error"]);
                StringAssert.Contains(expected: "Synchronous readback and encoding finished after the capture deadline",
                    actual: (string)reply["message"]);
            });
        }

        private sealed class LateSyncReadback : ICameraFrameReadback
        {
            private readonly System.Action _finish;

            internal LateSyncReadback(System.Action finish) => _finish = finish;

            public UniTask<CameraFrameReadbackResult> CaptureAsync(Camera camera, int width, int height,
                CaptureImageFormat format, int jpegQuality, CancellationToken cancellationToken)
            {
                _finish();
                return UniTask.FromResult(value: new CameraFrameReadbackResult(bytes: new byte[] { 1 },
                    mode: CameraReadbackMode.Sync, framesWaited: 0, mainThreadMilliseconds: 6000d));
            }
        }

        private sealed class NoFrameReadback : ICameraFrameReadback
        {
            public UniTask<CameraFrameReadbackResult> CaptureAsync(Camera camera, int width, int height,
                CaptureImageFormat format, int jpegQuality, CancellationToken cancellationToken)
            {
                return new UniTaskCompletionSource<CameraFrameReadbackResult>().Task;
            }
        }

        [TearDown]
        public void TearDown()
        {
            foreach (Object created in _created)
                if (created != null)
                    Object.Destroy(obj: created);

            _created.Clear();
        }

        private static void IgnoreWithoutAGraphicsDevice()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore(
                    message: "No graphics device (batchmode -nographics): a RenderTexture cannot be created.");
        }

        private static void IgnoreWithoutAsyncReadback()
        {
            if (!SystemInfo.supportsAsyncGPUReadback)
                Assert.Ignore(message: "This device has no AsyncGPUReadback; the sync path covers it.");
        }

        private Camera NewSolidCamera(string name, Color background)
        {
            GameObject go = new(name: name);
            _created.Add(item: go);
            Camera camera = go.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = background;
            return camera;
        }

        /// <summary>An orthographic camera that sees a red background with an unlit blue quad over its top half.</summary>
        private Camera NewTopBlueBottomRedScene()
        {
            Camera camera = NewSolidCamera(name: "ReadbackOrientationCam", background: Color.red);
            camera.orthographic = true;
            camera.orthographicSize = 1f;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 10f;
            camera.transform.SetPositionAndRotation(position: Vector3.zero, rotation: Quaternion.identity);

            GameObject quad = GameObject.CreatePrimitive(type: PrimitiveType.Quad);
            _created.Add(item: quad);
            quad.transform.position = new Vector3(x: 0f, y: 0.5f, z: 2f);
            quad.transform.localScale = new Vector3(x: 20f, y: 1f, z: 1f);
            Shader unlit = Shader.Find(name: "Universal Render Pipeline/Unlit") ?? Shader.Find(name: "Unlit/Color");
            if (unlit != null)
            {
                Material material = new(shader: unlit) { color = Color.blue };
                _created.Add(item: material);
                quad.GetComponent<MeshRenderer>().sharedMaterial = material;
            }

            return camera;
        }

        private Texture2D Decode(byte[] bytes)
        {
            Texture2D texture = new(width: 2, height: 2);
            _created.Add(item: texture);
            Assert.IsTrue(condition: texture.LoadImage(data: bytes), message: "the frame must decode");
            return texture;
        }

        private static Color MeanOfRows(Texture2D texture, int fromRow, int toRow)
        {
            Color sum = Color.clear;
            int count = 0;
            for (int y = fromRow; y < toRow; y++)
            for (int x = 0; x < texture.width; x++)
            {
                sum += texture.GetPixel(x: x, y: y);
                count++;
            }

            return count == 0 ? Color.clear : sum / count;
        }

        private static void AssertJpeg(byte[] bytes)
        {
            Assert.IsNotNull(anObject: bytes);
            Assert.Greater(arg1: bytes.Length, arg2: 2);
            Assert.AreEqual(expected: 0xFF, actual: bytes[0]);
            Assert.AreEqual(expected: 0xD8, actual: bytes[1]);
        }

        [UnityTest]
        public IEnumerator AsyncReadback_ProducesAValidJpegOfTheRequestedSize()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                IgnoreWithoutAsyncReadback();
                Camera camera = NewSolidCamera(name: "AsyncReadbackCam", background: Color.magenta);
                AsyncGpuCameraFrameReadback readback = new();

                CameraFrameReadbackResult frame = await readback.CaptureAsync(camera: camera, width: 128, height: 72,
                    format: CaptureImageFormat.Jpeg, jpegQuality: 75, cancellationToken: CancellationToken.None);

                Assert.AreEqual(expected: CameraReadbackMode.AsyncGpu, actual: frame.Mode,
                    message: "this device supports async readback");
                AssertJpeg(bytes: frame.Bytes);
                Texture2D decoded = Decode(bytes: frame.Bytes);
                Assert.AreEqual(expected: 128, actual: decoded.width);
                Assert.AreEqual(expected: 72, actual: decoded.height);
            });
        }

        [UnityTest]
        public IEnumerator AsyncReadback_Png_IsOpaque()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                IgnoreWithoutAsyncReadback();
                Camera camera = NewSolidCamera(name: "AsyncPngCam",
                    background: new Color(r: 0.2f, g: 0.4f, b: 0.6f, a: 0f));
                AsyncGpuCameraFrameReadback readback = new();

                CameraFrameReadbackResult frame = await readback.CaptureAsync(camera: camera, width: 32, height: 32,
                    format: CaptureImageFormat.Png, jpegQuality: 75, cancellationToken: CancellationToken.None);

                Assert.AreEqual(expected: 0x89, actual: frame.Bytes[0]);
                Assert.AreEqual(expected: 0x50, actual: frame.Bytes[1]);
                Texture2D decoded = Decode(bytes: frame.Bytes);
                Assert.AreEqual(expected: 1f, actual: decoded.GetPixel(x: 16, y: 16).a, delta: 0.01f,
                    message: "a camera frame is opaque even when the clear colour has no alpha");
            });
        }

        [UnityTest]
        public IEnumerator SyncReadback_ProducesAValidJpegOfTheRequestedSize()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                Camera camera = NewSolidCamera(name: "SyncReadbackCam", background: Color.cyan);
                SyncCameraFrameReadback readback = new();

                CameraFrameReadbackResult frame = await readback.CaptureAsync(camera: camera, width: 96, height: 64,
                    format: CaptureImageFormat.Jpeg, jpegQuality: 75, cancellationToken: CancellationToken.None);

                Assert.AreEqual(expected: CameraReadbackMode.Sync, actual: frame.Mode);
                AssertJpeg(bytes: frame.Bytes);
                Texture2D decoded = Decode(bytes: frame.Bytes);
                Assert.AreEqual(expected: 96, actual: decoded.width);
                Assert.AreEqual(expected: 64, actual: decoded.height);
            });
        }

        [UnityTest]
        public IEnumerator AsyncAndSync_AgreeOnOrientationAndColour()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                IgnoreWithoutAsyncReadback();
                Camera camera = NewTopBlueBottomRedScene();

                CameraFrameReadbackResult fromSync = await new SyncCameraFrameReadback().CaptureAsync(camera: camera,
                    width: 64, height: 64,
                    format: CaptureImageFormat.Jpeg, jpegQuality: 90, cancellationToken: CancellationToken.None);
                CameraFrameReadbackResult fromAsync = await new AsyncGpuCameraFrameReadback().CaptureAsync(
                    camera: camera, width: 64,
                    height: 64, format: CaptureImageFormat.Jpeg, jpegQuality: 90,
                    cancellationToken: CancellationToken.None);

                Assert.AreEqual(expected: CameraReadbackMode.AsyncGpu, actual: fromAsync.Mode);
                Texture2D syncImage = Decode(bytes: fromSync.Bytes);
                Texture2D asyncImage = Decode(bytes: fromAsync.Bytes);
                // WHY: Texture2D row 0 is the bottom of the image, so rows 48..64 are the top quarter.
                Color syncTop = MeanOfRows(texture: syncImage, fromRow: 48, toRow: 64);
                Color syncBottom = MeanOfRows(texture: syncImage, fromRow: 0, toRow: 16);
                Color asyncTop = MeanOfRows(texture: asyncImage, fromRow: 48, toRow: 64);
                Color asyncBottom = MeanOfRows(texture: asyncImage, fromRow: 0, toRow: 16);

                Assert.Greater(arg1: syncBottom.r, arg2: syncBottom.b,
                    message: $"the sync bottom is the red background: {syncBottom}");
                Assert.Greater(arg1: syncTop.b, arg2: syncTop.r, message: $"the sync top is the blue quad: {syncTop}");
                Assert.Greater(arg1: asyncBottom.r, arg2: asyncBottom.b,
                    message: $"the async frame is not upside down: {asyncBottom}");
                Assert.Greater(arg1: asyncTop.b, arg2: asyncTop.r,
                    message: $"the async frame is not upside down: {asyncTop}");
                foreach ((Color a, Color s, string region) in new[]
                         {
                             (asyncTop, syncTop, "top"), (asyncBottom, syncBottom, "bottom")
                         })
                {
                    Assert.AreEqual(expected: s.r, actual: a.r, delta: 0.08f,
                        message: $"{region} red: same colour space through both paths");
                    Assert.AreEqual(expected: s.g, actual: a.g, delta: 0.08f, message: $"{region} green");
                    Assert.AreEqual(expected: s.b, actual: a.b, delta: 0.08f, message: $"{region} blue");
                }
            });
        }

        [UnityTest]
        public IEnumerator CameraTool_OrbitsTheFreeCamera_ThenCapturesIt_PlayerCameraUntouched()
        {
            return UniTask.ToCoroutine(async () =>
            {
                IgnoreWithoutAGraphicsDevice();
                GameObject player = new(name: "ReadbackPlayerCamera") { tag = "MainCamera" };
                _created.Add(item: player);
                player.AddComponent<Camera>();
                player.transform.SetPositionAndRotation(position: new Vector3(x: 0f, y: 2f, z: -8f),
                    rotation: Quaternion.identity);
                Vector3 playerPosition = player.transform.position;
                GameObject build = GameObject.CreatePrimitive(type: PrimitiveType.Cube);
                build.name = "ReadbackBlockBuild";
                _created.Add(item: build);
                AgentCameraOptions options = AgentCameraOptions.CreateDefault();
                options.MinCaptureIntervalSeconds = 0;
                AgentCameraService service = new(options: options);
                CameraLlmTool tool = new(service: service, agentRoleId: "Agent");
                try
                {
                    AIFunction orbit = tool.CreateAIFunctions().Single(f => f.Name == "camera_orbit");
                    AIFunction capture = tool.CreateAIFunctions().Single(f => f.Name == "camera_capture");

                    object orbitResult = await orbit.InvokeAsync(arguments: new AIFunctionArguments(
                        arguments: new Dictionary<string, object>
                        {
                            [key: "target"] = build.name, [key: "yaw"] = 45.0, [key: "pitch"] = 30.0,
                            [key: "distance"] = 6.0
                        }), cancellationToken: CancellationToken.None);
                    await UniTask.SwitchToMainThread();
                    JObject orbitJson = JObject.Parse(json: orbitResult.ToString());
                    Assert.IsTrue(condition: (bool)orbitJson[propertyName: "ok"], message: orbitJson.ToString());
                    Assert.AreEqual(expected: 45f, actual: (float)orbitJson[propertyName: "yaw"], delta: 0.01f);
                    Assert.AreEqual(expected: 30f, actual: (float)orbitJson[propertyName: "pitch"], delta: 0.01f);
                    Assert.AreEqual(expected: 6f, actual: (float)orbitJson[propertyName: "distance"], delta: 0.01f);

                    object captureResult = await capture.InvokeAsync(arguments: new AIFunctionArguments(
                            arguments: new Dictionary<string, object> { [key: "maxSize"] = 256 }),
                        cancellationToken: CancellationToken.None);
                    await UniTask.SwitchToMainThread();

                    LlmToolImageResult image = captureResult as LlmToolImageResult;
                    Assert.IsNotNull(anObject: image, message: captureResult?.ToString());
                    byte[] jpeg = image.Images[index: 0].Memory.ToArray();
                    AssertJpeg(bytes: jpeg);
                    JObject summary = JObject.Parse(json: image.Text);
                    Assert.IsTrue(condition: service.TryGetFreeCamera(agentRoleId: "Agent", create: false,
                        camera: out Camera free));
                    Assert.AreEqual(expected: free.name, actual: (string)summary[propertyName: "camera"],
                        message: "an empty name captures the orbited camera");
                    Assert.IsFalse(condition: (bool)summary[propertyName: "isMain"]);
                    Assert.AreEqual(expected: playerPosition, actual: player.transform.position,
                        message: "the player's camera never moves");
                }
                finally
                {
                    service.Dispose();
                }
            });
        }
    }
}
