using System;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Collections;
#endif
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
#if !UNITY_WEBGL || UNITY_EDITOR
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
#endif

namespace CoreAI.Vision
{
    internal sealed class ComposedFrameCapture : MonoBehaviour
    {
        private static readonly Queue<Request> Pending = new(capacity: 4);
        private static readonly Stack<Request> Spare = new(capacity: 4);
        private static readonly Func<double> Realtime = ReadRealtime;
        private static ComposedFrameCapture _watchdog;
#if UNITY_WEBGL && !UNITY_EDITOR
        private static readonly WaitForEndOfFrame EndOfFrame = new();
        private Coroutine _endOfFrame;
        internal static bool HoldEndOfFrame { get; set; }
#else
        private static readonly Type HookType = typeof(ComposedFrameCapture);
        private static readonly Type PostLateUpdateType = typeof(PostLateUpdate);
        private static readonly Type FinishFrameRenderingType = typeof(PostLateUpdate.FinishFrameRendering);
        private static readonly PlayerLoopSystem.UpdateFunction FinishFrameHook = CompletePendingFrame;
        private static int _lastFinishFrame = -2;
        private static int _lastInspectionFrame = -1;
        private static int _firstPendingFrame;
        private static int _missingPhaseFrame = -1;
        private static bool _hookKnown;

        internal static int LastFinishFrame => _lastFinishFrame;
#endif
        internal const string WatchdogName = "CoreAI Composed Frame Capture";
        internal static int PendingCount => Pending.Count;

        internal static UniTask<bool> WaitForDrawAsync(CancellationToken cancellationToken,
            double deadline = double.PositiveInfinity, Func<double> clockSeconds = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureWatchdog();
#if !UNITY_WEBGL || UNITY_EDITOR
            int frame = Time.frameCount;
            if (PendingCount == 0)
            {
                if (!_hookKnown && !EnsureHookForFrame(frame: frame)) throw MissingFinishPhase();
                _firstPendingFrame = frame;
                _missingPhaseFrame = -1;
            }
#endif

            Request request = Spare.Count > 0 ? Spare.Pop() : new Request();
            request.Token = cancellationToken;
            request.Deadline = deadline;
            request.ClockSeconds = clockSeconds ?? Realtime;
            request.Completion = AutoResetUniTaskCompletionSource<bool>.Create();
            Pending.Enqueue(item: request);
#if UNITY_WEBGL && !UNITY_EDITOR
            _watchdog._endOfFrame ??= _watchdog.StartCoroutine(routine: _watchdog.CaptureAtEndOfFrame());
#endif
            return request.Completion.Task;
        }

#if UNITY_EDITOR
        /// <summary>Waits for the end of the current frame on the capture's host (Editor composed captures).</summary>
        internal static UniTask WaitForEndOfFrameAsync(CancellationToken cancellationToken)
        {
            EnsureWatchdog();
            return UniTask.WaitForEndOfFrame(coroutineRunner: _watchdog, cancellationToken: cancellationToken);
        }
#endif

        private static void EnsureWatchdog()
        {
            if (_watchdog != null) return;

            GameObject host = new(name: WatchdogName) { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(target: host);
            _watchdog = host.AddComponent<ComposedFrameCapture>();
#if !UNITY_WEBGL || UNITY_EDITOR
            _lastFinishFrame = -2;
            _lastInspectionFrame = -1;
            _hookKnown = false;
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private IEnumerator CaptureAtEndOfFrame()
        {
            do
            {
                yield return EndOfFrame;
            } while (HoldEndOfFrame);

            _endOfFrame = null;
            PollPending(frameReady: true);
        }

        private void UpdatePendingFrame()
        {
            PollPending(frameReady: false);
            if (PendingCount != 0 || _endOfFrame == null) return;

            StopCoroutine(routine: _endOfFrame);
            _endOfFrame = null;
        }

#if COREAI_MCP_ALLOW_RELEASE_DEBUG
        [UnityEngine.Scripting.Preserve]
        public void SetCameraCaptureFrameHold(string value) => HoldEndOfFrame = value == "1";
#endif

        private void Update() => UpdatePendingFrame();

        private void LateUpdate() => UpdatePendingFrame();
#else
        private void Update() => UpdatePendingRequests();

        private void LateUpdate() => UpdatePendingRequests();

        internal static void UpdatePendingRequests()
        {
            if (PendingCount == 0) return;

            PollPending(frameReady: false);
            if (PendingCount == 0) return;

            int frame = Time.frameCount;
            // WHY: a quiet hook has no heartbeat. Give a newly queued request a chance to reach it.
            if (frame - _firstPendingFrame <= 1) return;
            if (EnsureHookForFrame(frame: frame))
            {
                _missingPhaseFrame = -1;
                return;
            }

            // WHY: a host may restore the native phase on the next frame. Both callbacks share the retry.
            if (_missingPhaseFrame < 0) _missingPhaseFrame = frame;
            if (_missingPhaseFrame == frame) return;

            int count = PendingCount;
            for (int i = 0; i < count && PendingCount > 0; i++)
                Recycle(request: Pending.Dequeue()).TrySetException(exception: MissingFinishPhase());
        }

        private static bool EnsureHookForFrame(int frame)
        {
            // WHY: Unity materializes the loop tree on every GetCurrentPlayerLoop call.
            if (_lastFinishFrame == frame || _lastFinishFrame == frame - 1) return true;
            if (_lastInspectionFrame == frame) return _hookKnown;

            _lastInspectionFrame = frame;
            _hookKnown = TryInstallHook();
            return _hookKnown;
        }

        private static bool TryInstallHook()
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            PlayerLoopSystem[] groups = loop.subSystemList ?? Array.Empty<PlayerLoopSystem>();
            for (int group = 0; group < groups.Length; group++)
            {
                if (!ReferenceEquals(objA: groups[group].type, objB: PostLateUpdateType)) continue;
                PlayerLoopSystem[] phases = groups[group].subSystemList ?? Array.Empty<PlayerLoopSystem>();
                for (int phase = 0; phase < phases.Length; phase++)
                {
                    if (!ReferenceEquals(objA: phases[phase].type, objB: FinishFrameRenderingType)) continue;
                    int insert = phase + 1;
                    if (insert < phases.Length && ReferenceEquals(objA: phases[insert].type, objB: HookType) &&
                        phases[insert].updateDelegate == FinishFrameHook) return true;

                    // WHY: drop stale copies from a host-loop snapshot before putting back the one finish hook.
                    int hookedCount = 1;
                    foreach (PlayerLoopSystem item in phases)
                        if (!ReferenceEquals(objA: item.type, objB: HookType)) hookedCount++;
                    PlayerLoopSystem[] updated = new PlayerLoopSystem[hookedCount];
                    int index = 0;
                    foreach (PlayerLoopSystem item in phases)
                    {
                        if (ReferenceEquals(objA: item.type, objB: HookType)) continue;
                        updated[index++] = item;
                        if (ReferenceEquals(objA: item.type, objB: FinishFrameRenderingType))
                            updated[index++] = new PlayerLoopSystem { type = HookType, updateDelegate = FinishFrameHook };
                    }
                    groups[group].subSystemList = updated;
                    PlayerLoop.SetPlayerLoop(loop: loop);
                    return true;
                }
            }

            return false;
        }

        private static void CompletePendingFrame()
        {
            if (PendingCount == 0) return;

            _lastFinishFrame = Time.frameCount;
            _hookKnown = true;
            PollPending(frameReady: true);
        }
#endif

        private static void PollPending(bool frameReady)
        {
            int count = PendingCount;
            for (int i = 0; i < count && PendingCount > 0; i++)
            {
                Request request = Pending.Dequeue();
                if (request.Token.IsCancellationRequested)
                {
                    Cancel(request: request);
                    continue;
                }

                bool withinDeadline;
                try
                {
                    withinDeadline = request.ClockSeconds() < request.Deadline;
                }
                catch (Exception ex)
                {
                    Recycle(request: request).TrySetException(exception: ex);
                    continue;
                }

                if (frameReady || !withinDeadline)
                    Recycle(request: request).TrySetResult(result: withinDeadline);
                else
                    Pending.Enqueue(item: request);
            }
        }

        private void OnDestroy()
        {
            if (!ReferenceEquals(objA: _watchdog, objB: this)) return;
            _watchdog = null;
            int count = PendingCount;
            for (int i = 0; i < count && PendingCount > 0; i++)
                Cancel(request: Pending.Dequeue());
        }

        private static void Cancel(Request request)
        {
            CancellationToken token = request.Token;
            Recycle(request: request).TrySetCanceled(cancellationToken: token);
        }

        private static AutoResetUniTaskCompletionSource<bool> Recycle(Request request)
        {
            AutoResetUniTaskCompletionSource<bool> completion = request.Completion;
            request.Token = default;
            request.ClockSeconds = null;
            request.Completion = null;
            Spare.Push(item: request);
            return completion;
        }

        private static double ReadRealtime() => Time.realtimeSinceStartupAsDouble;

#if !UNITY_WEBGL || UNITY_EDITOR
        private static NotSupportedException MissingFinishPhase() =>
            new(message: "The Unity player loop has no FinishFrameRendering phase for composed capture.");
#endif

        private sealed class Request
        {
            internal AutoResetUniTaskCompletionSource<bool> Completion;
            internal CancellationToken Token;
            internal double Deadline;
            internal Func<double> ClockSeconds;
        }
    }
}
