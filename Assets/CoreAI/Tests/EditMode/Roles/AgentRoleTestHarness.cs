using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Session;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Engine-free composition for role, tool-profile and prompt tests: a real <see cref="AiOrchestrator"/> over a
    /// real policy and prompt composer, with an LLM client that records every request it is sent.
    /// </summary>
    internal static class AgentRoleTestHarness
    {
        internal static AiOrchestrator BuildOrchestrator(
            ILlmClient llm,
            AgentMemoryPolicy policy,
            IAgentMemoryStore memory = null,
            IAgentSystemPromptProvider systemPrompts = null,
            ICoreAISettings settings = null)
        {
            ICoreAISettings effectiveSettings =
                settings ?? new CoreAISettingsOptions { UniversalSystemPromptPrefix = "" };
            return new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: llm,
                commandSink: new NullCommandSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: new AiPromptComposer(systemPrompts: systemPrompts ?? new NoSystemPrompts(),
                    userTemplates: new NoUserTemplates(), luaScriptVersions: null, dataOverlayVersions: null,
                    memoryPolicy: policy, settings: effectiveSettings),
                memoryStore: memory ?? new NullAgentMemoryStore(),
                memoryPolicy: policy,
                structuredPolicy: null,
                metrics: null,
                settings: effectiveSettings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "agent-role-tests"));
        }

        internal static string[] ToolNames(IReadOnlyList<ILlmTool> tools)
        {
            return (tools ?? Array.Empty<ILlmTool>()).Select(tool => tool?.Name ?? "<null>").ToArray();
        }

        internal static string[] ToolNames(LlmCompletionRequest request)
        {
            return ToolNames(tools: request?.Tools);
        }

        /// <summary>User and assistant turns the request carries from earlier turns (system tail excluded).</summary>
        internal static int HistoryTurnCount(LlmCompletionRequest request)
        {
            return request?.ChatHistory?.Count(message => message.Role != MEAI.ChatRole.System) ?? 0;
        }

        internal static ILlmTool Stub(string name)
        {
            return new DelegateLlmTool(name: name, description: "Stand-in for " + name + ".",
                action: (Func<string, string>)(input => name));
        }

        internal sealed class CapturingLlmClient : ILlmClient
        {
            public List<LlmCompletionRequest> Requests { get; } = new();

            public LlmCompletionRequest LastRequest => Requests.Count == 0 ? null : Requests[index: Requests.Count - 1];

            public string Reply { get; set; } = "ok";

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = Reply });
            }
        }

        internal sealed class RecordingLog : ILog
        {
            public List<string> Warnings { get; } = new();
            public List<string> Errors { get; } = new();

            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
            }

            public void Warn(string message, string tag = null)
            {
                Warnings.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
                Errors.Add(item: message);
            }
        }

        private sealed class NullCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class NoSystemPrompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
            {
                systemPrompt = null;
                return false;
            }
        }

        private sealed class NoUserTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }
    }
}
