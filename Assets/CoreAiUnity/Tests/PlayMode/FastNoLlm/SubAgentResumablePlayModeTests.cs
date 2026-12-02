using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Infrastructure.Llm;
using Microsoft.Extensions.AI;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// A resumable sub-agent task on the host's own frame-pumped delay (<see cref="UnityMainThreadLlmAsyncMarshaler"/>,
    /// the one a WebGL player has): a stalled step is cut by the stall window on the player loop and the task continues
    /// and finishes by itself, and Stop ends the wait before a continuation at once. The simulated-clock fixtures
    /// (<c>SubAgentResumableTaskEditModeTests</c>, <c>SubAgentExactlyOnceToolLoopEditModeTests</c>) prove the logic;
    /// this proves the deadlines exist on the frame loop.
    /// </summary>
    public sealed class SubAgentResumablePlayModeTests
    {
        private const float RealTimeBudgetSeconds = 15f;

        [UnityTest]
        public IEnumerator StalledStep_IsCutOnThePlayerLoop_AndTheTaskContinuesAndFinishes()
        {
            StepRunner runner = new(firstStep: FirstStep.Hang);
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions
            {
                SubAgentStallTimeoutSeconds = 0.5f,
                SubAgentStepTimeBudgetSeconds = -1f
            });
            float started = Time.realtimeSinceStartup;

            team.Start(subAgentId: "scripter", task: "Script a race");
            yield return WaitUntil(condition: () => State(team: team) == SubAgentMemberState.Finished);

            Assert.AreEqual(expected: 2, actual: runner.Hints.Count, message: "Cut once, continued once.");
            Assert.GreaterOrEqual(arg1: Time.realtimeSinceStartup - started, arg2: 0.45f,
                message: "The stall window ran on the frame loop.");
            StringAssert.Contains(expected: "showed no progress for 0.5 s", actual: runner.Hints[index: 1]);
            Assert.AreEqual(expected: "race scripted", actual: team.Snapshot()[index: 0].LastAnswer);
            team.Dispose();
        }

        [UnityTest]
        public IEnumerator Stop_DuringTheWaitBeforeAContinuation_EndsItAtOnce_AndAMessageContinues()
        {
            StepRunner runner = new(firstStep: FirstStep.TransientFailure);
            SubAgentTeam team = Team(runner: runner, options: new OrchestratorModeOptions
            {
                SubAgentAutoContinueDelaySeconds = 30f
            });

            team.Start(subAgentId: "scripter", task: "Script a race");
            yield return WaitUntil(condition: () => team.Snapshot()[index: 0].IsContinuing);
            SubAgentControlResult stop = team.Stop(agent: "scripter-1");

            Assert.IsTrue(condition: stop.Ok);
            Assert.AreEqual(expected: SubAgentMemberState.Stopped, actual: State(team: team));
            yield return null;
            Assert.AreEqual(expected: 1, actual: runner.Hints.Count, message: "The 30 s wait ended without a second step.");

            team.Send(agent: "scripter-1", message: "go on");
            yield return WaitUntil(condition: () => State(team: team) == SubAgentMemberState.Finished);
            StringAssert.Contains(expected: "Script a race", actual: runner.Hints[index: 1],
                message: "The stopped task is continued with its conversation.");
            StringAssert.Contains(expected: "go on", actual: runner.Hints[index: 1]);
            team.Dispose();
        }

        private static SubAgentTeam Team(StepRunner runner, OrchestratorModeOptions options)
        {
            return new SubAgentTeam(id: "playmode-conversation", options: options,
                registry: new SubAgentRegistry(definitions: new[]
                {
                    new SubAgentDefinition(id: "scripter", roleId: BuiltInAgentRoleIds.Agent,
                        description: "Writes game logic in Lua.", allowedToolNames: new[] { "execute_lua" })
                }),
                runner: runner, asyncMarshaler: UnityMainThreadLlmAsyncMarshaler.Instance);
        }

        private static SubAgentMemberState State(SubAgentTeam team)
        {
            return team.Snapshot()[index: 0].State;
        }

        private static IEnumerator WaitUntil(Func<bool> condition)
        {
            float started = Time.realtimeSinceStartup;
            while (!condition() && Time.realtimeSinceStartup - started < RealTimeBudgetSeconds) yield return null;

            Assert.IsTrue(condition: condition(), message: "Condition not reached within the real-time budget.");
        }

        private enum FirstStep
        {
            Hang,
            TransientFailure
        }

        /// <summary>The first step hangs until it is cut or fails transiently; every later step answers.</summary>
        private sealed class StepRunner : IAiTaskResultService
        {
            private readonly FirstStep _firstStep;

            public StepRunner(FirstStep firstStep)
            {
                _firstStep = firstStep;
            }

            public List<string> Hints { get; } = new();

            public Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                Hints.Add(item: task.Hint);
                if (Hints.Count > 1)
                    return FinishAsync(task: task, cancellationToken: cancellationToken);

                if (_firstStep == FirstStep.TransientFailure)
                    return Task.FromResult(result: new LlmCompletionResult
                    {
                        Ok = false, ErrorCode = LlmErrorCode.Timeout, Error = "the model server timed out"
                    });

                TaskCompletionSource<LlmCompletionResult> hung = new(creationOptions: TaskCreationOptions.None);
                cancellationToken.Register(() => hung.TrySetCanceled(cancellationToken: cancellationToken));
                return hung.Task;
            }

            private static async Task<LlmCompletionResult> FinishAsync(AiTaskRequest task, CancellationToken cancellationToken)
            {
                ILlmTool tool = task.RequestTools.Single(predicate: candidate => candidate.Name == "finish_task");
                AIFunction finish = ((IAIFunctionLlmTool)tool).CreateAIFunction();
                await finish.InvokeAsync(arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                {
                    ["done"] = true,
                    ["report"] = "race scripted"
                }), cancellationToken: cancellationToken);
                return new LlmCompletionResult { Ok = true };
            }
        }
    }
}
