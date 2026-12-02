using System;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using Cysharp.Threading.Tasks;
using MessagePipe;
using VContainer.Unity;
using CoreAI.Infrastructure.World;
using UnityEngine;

namespace CoreAI.Infrastructure.Messaging
{
    /// <summary>
    /// Subscribes to AI command messages on startup and routes them to the world command processor.
    /// </summary>
    public sealed class AiGameCommandRouter : IStartable, IDisposable
    {
        /// <summary>Raised after an AI command message is received by the router.</summary>
        public static event Action<ApplyAiGameCommand> CommandReceived;

        private static int _activeRouterCount;
        private static long _generation;

        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetStatics()
        {
            _activeRouterCount = 0;
            System.Threading.Interlocked.Increment(location: ref _generation);
            CommandReceived = null;
        }

        private readonly ISubscriber<ApplyAiGameCommand> _subscriber;
        private readonly IGameLogger _logger;
        private readonly ICoreAiWorldCommandExecutor _worldExecutor;
        private readonly long _generationToken;
        private IDisposable _subscription;
        private int _disposeState;

        /// <summary>Creates a router bound to MessagePipe, logging, and world-command services.</summary>
        public AiGameCommandRouter(
            ISubscriber<ApplyAiGameCommand> subscriber,
            IGameLogger logger,
            ICoreAiWorldCommandExecutor worldExecutor)
        {
            _subscriber = subscriber;
            _logger = logger;
            _worldExecutor = worldExecutor;
            _generationToken = System.Threading.Volatile.Read(location: ref _generation);
            System.Threading.Interlocked.Increment(location: ref _activeRouterCount);
        }

        public void Start()
        {
            _subscription = _subscriber.Subscribe(cmd =>
            {
                if (cmd == null) return;

                ApplyAiGameCommand captured = cmd;
                UniTask.Void(async () =>
                {
                    await UniTask.SwitchToMainThread();
                    if (System.Threading.Volatile.Read(location: ref _disposeState) != 0) return;

                    try
                    {
                        _worldExecutor?.TryExecute(cmd: captured);
                        CommandReceived?.Invoke(obj: captured);
                        string pay = captured.JsonPayload ?? "";
                        string shortPay = pay.Length > 200 ? pay.Substring(startIndex: 0, length: 200) + "..." : pay;
                        string trace = string.IsNullOrWhiteSpace(value: captured.TraceId) ? "-" : captured.TraceId;
                        _logger.LogInfo(feature: GameLogFeature.MessagePipe,
                            message:
                            $"ApplyAiGameCommand traceId={trace} type={captured.CommandTypeId} role={captured.SourceRoleId} gen={captured.LuaRepairGeneration} payload={shortPay}");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(feature: GameLogFeature.MessagePipe,
                            message: $"ApplyAiGameCommand handler: {ex.Message}");
                    }
                });
            });
        }

        /// <summary>Releases subscriptions and runtime resources held by this object.</summary>
        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(location1: ref _disposeState, value: 1) != 0) return;

            _subscription?.Dispose();

            // WHY: CommandReceived is process-global (static) while its subscribers are typically
            // scene-scoped (e.g. AiDashboardPresenter). A subscriber that misses its own unsubscribe
            // would survive a scene reload and receive commands routed by the next scene's router —
            // duplicate world mutations against destroyed objects. Additive/overlapping scopes can own
            // live subscribers concurrently, so only the last router may clear the shared event.
            // WHY: The refcount alone cannot tell generations apart: a stale router disposed after a
            // static reset (or after the next generation's router started) would observe 1 -> 0 and
            // steal the live router's subscription. The generation token confines the clear to the
            // current generation.
            if (_generationToken != System.Threading.Volatile.Read(location: ref _generation)) return;

            int observedCount = System.Threading.Volatile.Read(location: ref _activeRouterCount);
            while (observedCount > 0)
            {
                int nextCount = observedCount - 1;
                int originalCount = System.Threading.Interlocked.CompareExchange(
                    location1: ref _activeRouterCount, value: nextCount, comparand: observedCount);
                if (originalCount == observedCount)
                {
                    if (nextCount == 0) CommandReceived = null;

                    break;
                }

                observedCount = originalCount;
            }
        }
    }
}
