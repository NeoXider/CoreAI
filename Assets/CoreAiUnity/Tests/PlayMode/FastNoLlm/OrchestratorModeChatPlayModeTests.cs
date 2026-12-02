using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Chat;
using CoreAI.Messaging;
using CoreAI.Session;
using Microsoft.Extensions.AI;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Orchestrator mode through the chat service the chat panel and the overlay share, in the player loop, with
    /// a scripted model in place of a provider: a chat turn plans, declares three tasks and delegates them, and
    /// finishes; and the same plan stopped mid-way (Stop as both chat surfaces send it) ends, empties the queue,
    /// cancels the instruction waiting behind it, and runs nothing further.
    /// </summary>
    public sealed class OrchestratorModeChatPlayModeTests
    {
        private const int FrameBudget = 1200;

        [UnityTest]
        public IEnumerator ChatTurn_InOrchestratorMode_RunsAThreeTaskPlanToTheEnd()
        {
            Harness harness = new(holdTask: 0);

            Task<string> turn = harness.Chat.SendMessageAsync(request: ChatTurn(text: "build a castle"));
            yield return AwaitTask(task: turn);

            Assert.IsTrue(condition: turn.Status == TaskStatus.RanToCompletion, message: turn.Exception?.ToString());
            Assert.AreEqual(expected: "castle built", actual: turn.Result);
            OrchestrationPlanSnapshot plan = harness.SingleSession().Current.Plan;
            Assert.AreEqual(expected: OrchestrationPlanState.Completed, actual: plan.State);
            Assert.AreEqual(expected: 3, actual: plan.CompletedTasks);
            Assert.AreEqual(expected: 3, actual: harness.Model.SubAgentRequests.Count);
            Assert.AreEqual(expected: "done 3/3",
                actual: OrchestrationStatusText.FormatLine(status: harness.SingleSession().Current));
        }

        [UnityTest]
        public IEnumerator StopMidPlan_EndsThePlan_EmptiesTheQueue_AndNothingFurtherRuns()
        {
            Harness harness = new(holdTask: 2);

            Task<string> lead = harness.Chat.SendMessageAsync(request: ChatTurn(text: "build a castle"));
            yield return WaitUntil(() => harness.Model.SubAgentRequests.Count == 2);
            Task<string> queued = harness.Chat.SendMessageAsync(request: ChatTurn(text: "then add a moat"));
            yield return WaitUntil(() => harness.Driver.WaitingTurns == 1);
            OrchestratorSession session = harness.SingleSession();
            Assert.AreEqual(expected: 1, actual: session.Queue.Snapshot().Count,
                message: "The second instruction waits behind the plan.");

            harness.Chat.StopAgent(roleId: ExampleAgentRoleIds.Creator, actorContext: Harness.Actor());
            yield return AwaitTask(task: lead);
            yield return AwaitTask(task: queued);
            for (int i = 0; i < 30; i++) yield return null;

            Assert.AreNotEqual(expected: TaskStatus.RanToCompletion, actual: queued.Status,
                message: "The waiting instruction never runs.");
            Assert.IsEmpty(collection: session.Queue.Snapshot());
            Assert.AreEqual(expected: 0, actual: harness.Driver.WaitingTurns);
            Assert.AreEqual(expected: OrchestrationPlanState.Cancelled, actual: session.LastPlan.Snapshot().State);
            Assert.AreEqual(expected: 2, actual: harness.Model.SubAgentRequests.Count,
                message: "The third task never starts.");
            Assert.AreEqual(expected: 1, actual: harness.Model.LeadRequests.Count,
                message: "No queued plan starts after Stop.");
        }

        private static AiTaskRequest ChatTurn(string text)
        {
            return new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = text,
                SourceTag = OrchestratorChatDriver.ChatSourceTag,
                ActorContext = Harness.Actor()
            };
        }

        private static IEnumerator AwaitTask(Task task)
        {
            int frames = 0;
            while (!task.IsCompleted && frames++ < FrameBudget) yield return null;

            Assert.IsTrue(condition: task.IsCompleted, message: "Task did not complete within the test frame budget.");
        }

        private static IEnumerator WaitUntil(Func<bool> condition)
        {
            int frames = 0;
            while (!condition() && frames++ < FrameBudget) yield return null;

            Assert.IsTrue(condition: condition(), message: "Condition not reached within the test frame budget.");
        }

        private sealed class Harness
        {
            private const string ActorId = "player-1";

            public Harness(int holdTask)
            {
                Model = new ScriptedModel { HoldTask = holdTask };
                AgentMemoryPolicy policy = new();
                InMemoryAgentMemoryStore memory = new();
                AiOrchestrator orchestrator = new(
                    authority: new SoloAuthorityHost(),
                    llm: Model,
                    commandSink: new NoOpCommandSink(),
                    telemetry: new SessionTelemetryCollector(),
                    promptComposer: new AiPromptComposer(systemPrompts: new StubSystemPrompts(),
                        userTemplates: new StubUserTemplates(), luaScriptVersions: null),
                    memoryStore: memory,
                    memoryPolicy: policy,
                    structuredPolicy: null,
                    metrics: null,
                    settings: new CoreAISettingsOptions(),
                    actorIdentityProvider: Identity);
                QueuedAiOrchestrator queue = new(inner: orchestrator,
                    options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });
                Driver = new OrchestratorChatDriver(sessions: new OrchestratorSessionRegistry(
                    options: new OrchestratorModeOptions { Enabled = true, Style = OrchestrationStyle.Plan },
                    subAgents: new SubAgentRegistry(definitions: new[]
                    {
                        new SubAgentDefinition(id: "builder", roleId: "Builder",
                            description: "Builds structures.", allowedToolNames: null),
                        new SubAgentDefinition(id: "scripter", roleId: BuiltInAgentRoleIds.Agent,
                            description: "Writes game logic.", allowedToolNames: null)
                    }),
                    subAgentRunner: orchestrator));
                Chat = new CoreAiChatService(orchestrator: queue, memoryPolicy: policy, settings: null,
                    memoryStore: memory, logger: null, llmClient: null, cameraService: null,
                    actorIdentityProvider: Identity)
                {
                    OrchestratorMode = Driver
                };
            }

            public ScriptedModel Model { get; }

            public OrchestratorChatDriver Driver { get; }

            public CoreAiChatService Chat { get; }

            private static readonly LocalActorIdentityProvider Identity = new(actorId: ActorId);

            /// <summary>WHY one provider: its session id is part of the conversation key, as a host's identity is stable.</summary>
            public static ActorContext Actor()
            {
                return Identity.GetActorContext(roleId: ExampleAgentRoleIds.Creator);
            }

            public OrchestratorSession SingleSession()
            {
                Assert.AreEqual(expected: 1, actual: Driver.Sessions.Sessions.Count);
                return Driver.Sessions.Sessions[index: 0];
            }
        }

        /// <summary>
        /// The scripted model: on a lead request it calls the request's own tools as a provider's tool loop would
        /// (declare three tasks, then delegate them in order) and reports; on a sub-agent request it answers at
        /// once, or holds task <see cref="HoldTask"/> until its run is cancelled.
        /// </summary>
        private sealed class ScriptedModel : ILlmClient
        {
            private readonly object _lock = new();

            public int HoldTask { get; set; }

            public List<LlmCompletionRequest> LeadRequests { get; } = new();

            public List<LlmCompletionRequest> SubAgentRequests { get; } = new();
            public bool SupportsNativeToolCalling => true;

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                ILlmTool delegateTool = Find(request: request, name: DelegateTaskTool.DefaultName);
                // WHY by trace: a sub-agent's request carries the lead's plan tools too (SameAsLead), refused at call
                // time, so the tool list no longer tells a sub-agent from the lead.
                string trace = request.TraceId ?? "";
                if (delegateTool == null || trace.Contains(value: ".sub.") ||
                    trace.StartsWith(value: "sub.", comparisonType: StringComparison.Ordinal))
                {
                    int ordinal;
                    lock (_lock)
                    {
                        SubAgentRequests.Add(item: request);
                        ordinal = SubAgentRequests.Count;
                    }

                    if (ordinal == HoldTask)
                    {
                        TaskCompletionSource<bool> never = new();
                        using (cancellationToken.Register(() => never.TrySetCanceled()))
                        {
                            await never.Task;
                        }
                    }

                    AIFunction finish = ((IAIFunctionLlmTool)Find(request: request, name: "finish_task")).CreateAIFunction();
                    await finish.InvokeAsync(arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                    {
                        ["done"] = true,
                        ["report"] = "done " + ordinal
                    }), cancellationToken: cancellationToken);
                    return new LlmCompletionResult { Ok = true };
                }

                lock (_lock)
                {
                    LeadRequests.Add(item: request);
                }

                AIFunction declare =
                    ((IAIFunctionLlmTool)Find(request: request, name: DeclareTasksTool.DefaultName)).CreateAIFunction();
                await declare.InvokeAsync(arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                {
                    [key: "tasks"] =
                        "builder: Build four walls\nbuilder: Add two towers\nscripter: Open the gate on touch"
                }), cancellationToken: cancellationToken);
                AIFunction delegation = ((IAIFunctionLlmTool)delegateTool).CreateAIFunction();
                string[] subAgents = { "builder", "builder", "scripter" };
                string[] tasks = { "Build four walls", "Add two towers", "Open the gate on touch" };
                for (int i = 0; i < tasks.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await delegation.InvokeAsync(arguments: new AIFunctionArguments(
                        arguments: new Dictionary<string, object>
                        {
                            [key: "subagent"] = subAgents[i],
                            [key: "task"] = tasks[i],
                            [key: "task_id"] = "t" + (i + 1)
                        }), cancellationToken: cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return new LlmCompletionResult { Ok = true, Content = "castle built" };
            }

            private static ILlmTool Find(LlmCompletionRequest request, string name)
            {
                foreach (ILlmTool tool in request.Tools ?? Array.Empty<ILlmTool>())
                    if (tool.Name == name)
                        return tool;

                return null;
            }
        }

        private sealed class StubSystemPrompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
            {
                systemPrompt = "You are " + roleId + ".";
                return true;
            }
        }

        private sealed class StubUserTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = "{hint}";
                return true;
            }
        }

        private sealed class NoOpCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
}
