using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.Llm;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using static CoreAI.Messaging.AiGameCommandTypeIds;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Shared PlayMode runner: every built-in role through <see cref="AiOrchestrator"/> with a supplied <see cref="ILlmClient"/>.
    /// </summary>
    public static class AiOrchestratorBuiltInRolesPlayModeHarness
    {
        private sealed class ListSink : IAiGameCommandSink
        {
            public readonly List<ApplyAiGameCommand> Commands = new();

            public void Publish(ApplyAiGameCommand command)
            {
                Commands.Add(item: command);
            }
        }

        /// <summary>
        /// Runs every built-in role once through a fresh <see cref="AiOrchestrator"/> over <paramref name="llm"/>.
        /// Live callers pass their <see cref="LiveTestRequestScope"/> so each role's source is cancelled by the
        /// fixture teardown and each wait is capped to the test budget; stub callers omit it.
        /// </summary>
        public static IEnumerator RunEachBuiltInRoleScenario(ILlmClient llm, LiveTestRequestScope requests = null)
        {
            ListSink sink = new();
            SoloAuthorityHost host = new();
            SessionTelemetryCollector telemetry = new();
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());
            AiOrchestrator orch = new(
                authority: host,
                llm: llm,
                commandSink: sink,
                telemetry: telemetry,
                promptComposer: composer,
                memoryStore: new NullAgentMemoryStore(),
                memoryPolicy: new AgentMemoryPolicy(),
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "built-in-role-test"));

            List<string> failedRoles = new();

            foreach (string role in BuiltInAgentRoleIds.AllBuiltInRoles)
            {
                sink.Commands.Clear();
                Debug.Log(message: $"[Test] Testing role: {role}");

                // WHY: a slow model can blow the per-role budget, and without a token the abandoned
                // request keeps holding the single live backend — the next roles then fail for lack of a
                // free model rather than for anything of their own. Cancelling on timeout keeps one slow
                // role from cascading into the rest of the sweep. A caller's scope owns and disposes its
                // sources; without one this method owns the per-role source.
                using CancellationTokenSource ownedRoleCts = requests == null ? new CancellationTokenSource() : null;
                CancellationTokenSource roleCts = ownedRoleCts ?? requests.CreateCancellation();
                Task task = orch.RunTaskAsync(
                    task: new AiTaskRequest
                    {
                        RoleId = role,
                        Hint =
                            "playmode test: reply with a single short line of plain text (for example the word OK). No empty reply."
                    },
                    cancellationToken: roleCts.Token);

                float timeout = role == BuiltInAgentRoleIds.Agent ? 300f : 180f;
                if (requests != null)
                {
                    requests.Track(task: task);
                    timeout = requests.Cap(desiredSeconds: timeout);
                }

                yield return PlayModeTestAwait.WaitTask(task: task, timeoutSeconds: timeout,
                    operationName: $"orchestrator role '{role}'", cancellationOnTimeout: roleCts);

                if (sink.Commands.Count == 0)
                {
                    Debug.LogWarning(message: $"[Test] Role {role} produced no commands, continuing...");
                    failedRoles.Add(item: role);
                    continue;
                }

                Assert.AreEqual(expected: 1, actual: sink.Commands.Count, message: role);
                Assert.AreEqual(expected: Envelope, actual: sink.Commands[index: 0].CommandTypeId);
                Assert.IsFalse(condition: string.IsNullOrEmpty(value: sink.Commands[index: 0].JsonPayload),
                    message: role);
                Debug.Log(message: $"[Test] Role {role} passed, response: {sink.Commands[index: 0].JsonPayload}");
            }

            // WHY: a role that publishes no envelope is a real regression (LLM produced nothing usable),
            // not a warning. Fail the sweep so zero-output roles cannot pass green.
            Assert.AreEqual(
                expected: 0,
                actual: failedRoles.Count,
                message:
                $"Built-in roles produced no command envelope: {string.Join(separator: ", ", values: failedRoles)}");
        }
    }
}
