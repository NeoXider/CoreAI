using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Presentation;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// A scheduled task the timer fires and forgets used to vanish when it failed: nobody awaited the
    /// task, Unity does not report unobserved task exceptions, so a timer agent that failed on every tick
    /// looked like a timer that did nothing. Every outcome must now be observed and a failure reported.
    /// </summary>
    [Category(name: "Scheduling")]
    public sealed class AiScheduledTaskTriggerObservedTaskEditModeTests
    {
        [Test]
        public async Task FaultedTask_IsReportedAsWarning_AndDoesNotEscape()
        {
            CapturingLogger log = new();
            FaultingOrchestrator orchestrator =
                new(exception: new InvalidOperationException(message: "provider exploded"));

            await AiScheduledTaskTrigger.RunObservedAsync(orchestrator: orchestrator,
                request: new AiTaskRequest { RoleId = "Creator", SourceTag = "scheduled_timer:test" }, log: log);

            Assert.AreEqual(expected: 1, actual: log.Warnings.Count,
                message: "A failed scheduled task must be reported exactly once.");
            StringAssert.Contains(expected: "provider exploded", actual: log.Warnings[index: 0]);
            StringAssert.Contains(expected: "scheduled_timer:test", actual: log.Warnings[index: 0]);
            Assert.AreEqual(expected: 0, actual: log.Errors.Count);
        }

        [Test]
        public async Task SynchronousThrow_IsObservedToo()
        {
            CapturingLogger log = new();
            ThrowingOrchestrator orchestrator = new();

            await AiScheduledTaskTrigger.RunObservedAsync(orchestrator: orchestrator,
                request: new AiTaskRequest { RoleId = "Creator", SourceTag = "scheduled_timer" }, log: log);

            Assert.AreEqual(expected: 1, actual: log.Warnings.Count);
            StringAssert.Contains(expected: "sync boom", actual: log.Warnings[index: 0]);
        }

        [Test]
        public async Task CancelledTask_IsNotAFailure()
        {
            CapturingLogger log = new();
            FaultingOrchestrator orchestrator = new(exception: new OperationCanceledException());

            await AiScheduledTaskTrigger.RunObservedAsync(orchestrator: orchestrator,
                request: new AiTaskRequest { RoleId = "Creator", SourceTag = "scheduled_timer" }, log: log);

            Assert.AreEqual(expected: 0, actual: log.Warnings.Count,
                message: "Cancellation is the normal end of a superseded task.");
            Assert.AreEqual(expected: 1, actual: log.Debugs.Count);
        }

        [Test]
        public async Task SuccessfulTask_LogsNothing()
        {
            CapturingLogger log = new();
            SucceedingOrchestrator orchestrator = new();

            await AiScheduledTaskTrigger.RunObservedAsync(orchestrator: orchestrator,
                request: new AiTaskRequest { RoleId = "Creator", SourceTag = "scheduled_timer" }, log: log);

            Assert.AreEqual(expected: 0, actual: log.Warnings.Count);
            Assert.AreEqual(expected: 0, actual: log.Errors.Count);
            Assert.AreEqual(expected: 0, actual: log.Debugs.Count);
        }

        private sealed class CapturingLogger : IGameLogger
        {
            public List<string> Debugs { get; } = new();
            public List<string> Warnings { get; } = new();
            public List<string> Errors { get; } = new();

            public void LogDebug(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Debugs.Add(item: message);
            }

            public void LogInfo(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Warnings.Add(item: message);
            }

            public void LogError(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Errors.Add(item: message);
            }
        }

        private abstract class OrchestratorBase : IAiOrchestrationService
        {
            public abstract Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default);

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                yield return new LlmStreamChunk { Text = await RunTaskAsync(request: request, ct: ct), IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        private sealed class FaultingOrchestrator : OrchestratorBase
        {
            private readonly Exception _exception;

            public FaultingOrchestrator(Exception exception)
            {
                _exception = exception;
            }

            public override Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromException<string>(exception: _exception);
            }
        }

        private sealed class ThrowingOrchestrator : OrchestratorBase
        {
            public override Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                throw new InvalidOperationException(message: "sync boom");
            }
        }

        private sealed class SucceedingOrchestrator : OrchestratorBase
        {
            public override Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: "done");
            }
        }
    }
}
