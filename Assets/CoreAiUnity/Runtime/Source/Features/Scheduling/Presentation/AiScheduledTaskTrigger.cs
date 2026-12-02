using System;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure.Logging;
using UnityEngine;
using VContainer;

namespace CoreAI.Presentation
{
    /// <summary>
    /// Unity component that triggers scheduled AI tasks.
    /// </summary>
    public sealed class AiScheduledTaskTrigger : MonoBehaviour
    {
        [Tooltip(tooltip: "Empty value resolves through GetComponentInParent or FindAnyObjectByType.")]
        [SerializeField]
        private CoreAILifetimeScope lifetimeScope;

        [SerializeField]
        private string agentRoleId = BuiltInAgentRoleIds.Agent;

        [TextArea(minLines: 2, maxLines: 8)]
        [SerializeField]
        private string taskHint = "periodic_timer";

        [SerializeField]
        private int priority;

        [SerializeField]
        private string cancellationScope = "";

        [Tooltip(tooltip: "Source tag for logs and dashboard entries, for example scheduled_timer:my_id.")]
        [SerializeField]
        private string sourceTag = "scheduled_timer";

        [Header(header: "Timer")]
        [SerializeField]
        private bool timerEnabled = true;

        [Min(min: 0.1f)]
        [SerializeField]
        private float intervalSeconds = 30f;

        [Tooltip(tooltip: "When enabled, the timer starts counting from OnEnable.")]
        [SerializeField]
        private bool startTimerOnEnable = true;

        private float _accum;
        private bool _timerPaused;
        private bool _timerStopped;

        private void OnEnable()
        {
            _accum = 0f;
            if (timerEnabled && startTimerOnEnable)
            {
                _timerStopped = false;
                _timerPaused = false;
            }
        }

        private void Update()
        {
            if (!timerEnabled || _timerStopped || _timerPaused) return;

            _accum += Time.deltaTime;
            if (_accum < intervalSeconds) return;

            _accum = 0f;
            FireNowInternal();
        }

        /// <summary>Immediately triggers the scheduled AI task regardless of timer state.</summary>
        public void FireNow()
        {
            FireNowInternal();
        }

        private void FireNowInternal()
        {
            CoreAILifetimeScope scope =
                lifetimeScope != null ? lifetimeScope : GetComponentInParent<CoreAILifetimeScope>();
            if (scope == null) scope = FindAnyObjectByType<CoreAILifetimeScope>();

            IGameLogger log = GameLoggerUnscopedFallback.Instance;
            if (scope != null && scope.Container != null &&
                scope.Container.TryResolve<IGameLogger>(resolved: out IGameLogger lg)) log = lg;

            if (scope == null)
            {
                log.LogWarning(feature: GameLogFeature.Composition,
                    message: "AiScheduledTaskTrigger: IAiOrchestrationService is not registered.");
                return;
            }

            if (!scope.Container.TryResolve<IAiOrchestrationService>(resolved: out IAiOrchestrationService orch))
            {
                log.LogWarning(
                    feature: GameLogFeature.Composition,
                    message: "AiScheduledTaskTrigger: IAiOrchestrationService is not registered.");
                return;
            }

            if (!scope.Container.TryResolve<IActorIdentityProvider>(
                    resolved: out IActorIdentityProvider actorIdentityProvider))
            {
                log.LogWarning(
                    feature: GameLogFeature.Composition,
                    message: "AiScheduledTaskTrigger: IActorIdentityProvider is not registered.");
                return;
            }

            string roleId = string.IsNullOrWhiteSpace(value: agentRoleId)
                ? BuiltInAgentRoleIds.Agent
                : agentRoleId.Trim();
            ActorContext actorContext = actorIdentityProvider.GetActorContext(roleId: roleId);

            AiTaskRequest request = new()
            {
                RoleId = roleId,
                Hint = taskHint ?? "",
                Priority = priority,
                SourceTag = string.IsNullOrWhiteSpace(value: sourceTag) ? "scheduled_timer" : sourceTag.Trim(),
                ActorContext = actorContext,
                CancellationScope = string.IsNullOrWhiteSpace(value: cancellationScope) ? "" : actorContext.SessionId
            };
            _ = RunObservedAsync(orchestrator: orch, request: request, log: log);
        }

        /// <summary>
        /// Runs the scheduled task and reports its outcome instead of discarding it.
        /// <para>
        /// WHY: the timer used to drop the task with <c>_ = orch.RunTaskAsync(...)</c>. A faulted task
        /// nobody awaits is never observed - Unity does not surface unobserved task exceptions - so a
        /// scheduled agent that failed on every tick (bad role id, provider down, tool exception)
        /// failed silently for the whole session and the designer saw a timer that "does nothing".
        /// Cancellation is the normal end of a superseded task and is logged at debug level only.
        /// Internal so a test can drive it with a failing orchestrator.
        /// </para>
        /// </summary>
        internal static async Task RunObservedAsync(
            IAiOrchestrationService orchestrator,
            AiTaskRequest request,
            IGameLogger log)
        {
            try
            {
                await orchestrator.RunTaskAsync(task: request);
            }
            catch (OperationCanceledException)
            {
                log.LogDebug(feature: GameLogFeature.Composition,
                    message:
                    $"AiScheduledTaskTrigger: scheduled task '{request.SourceTag}' for role '{request.RoleId}' was cancelled.");
            }
            catch (Exception ex)
            {
                log.LogWarning(feature: GameLogFeature.Composition,
                    message:
                    $"AiScheduledTaskTrigger: scheduled task '{request.SourceTag}' for role '{request.RoleId}' failed: {ex.Message}");
            }
        }

        /// <summary>Pauses the scheduled task countdown without clearing elapsed state.</summary>
        public void PauseTimer()
        {
            _timerPaused = true;
        }

        public void ResumeTimer()
        {
            _timerPaused = false;
        }

        /// <summary>Stops the scheduled task countdown and clears active timer state.</summary>
        public void StopTimer()
        {
            _timerStopped = true;
            _accum = 0f;
        }

        /// <summary>Starts the scheduled task countdown if the trigger is enabled.</summary>
        public void StartTimer()
        {
            _timerStopped = false;
            _timerPaused = false;
            _accum = 0f;
        }

        /// <summary>Restarts the scheduled task countdown from its initial delay.</summary>
        public void RestartTimerCountdown()
        {
            _accum = 0f;
        }
    }
}
