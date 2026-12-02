using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using CoreAI.Session;
using MEAI = Microsoft.Extensions.AI;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Pins the path from <see cref="AgentMemoryPolicy"/> registration to <see cref="LlmCompletionRequest.Tools"/>:
    /// a role composed like the production Agent (custom tools plus skills) reaches the LLM client with
    /// every tool, a request allowlist still restricts, and a memory tool the client cannot bind does not
    /// take the other tools with it.
    /// </summary>
    [TestFixture]
    public sealed class RoleToolsReachLlmRequestEditModeTests
    {
        private const string Role = "CastleAgent";

        [Test]
        public async Task RoleWithCustomToolsAndSkills_CarriesEveryToolIntoTheRequest()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: BuildAgentLikePolicy());

            await orchestrator.RunTaskAsync(
                task: new AiTaskRequest { RoleId = Role, Hint = "build a castle" },
                cancellationToken: CancellationToken.None);

            Assert.IsNotNull(anObject: llm.LastRequest, message: "the orchestrator must reach the LLM client");
            CollectionAssert.AreEquivalent(
                expected: new[] { "memory", "execute_lua", "manage_mods", "read_skill", "call_skill_tool" },
                actual: ToolNames(request: llm.LastRequest));
        }

        [Test]
        public async Task AllowedToolNames_RestrictsTheRequestToTheAllowlist()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: BuildAgentLikePolicy());

            await orchestrator.RunTaskAsync(
                task: new AiTaskRequest
                {
                    RoleId = Role,
                    Hint = "build a castle",
                    AllowedToolNames = new[] { "execute_lua" }
                },
                cancellationToken: CancellationToken.None);

            CollectionAssert.AreEqual(expected: new[] { "execute_lua" }, actual: ToolNames(request: llm.LastRequest));
        }

        [Test]
        public async Task AllowedToolNames_NamingASkillTool_KeepsOnlyTheSkillEntryPoints()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: BuildAgentLikePolicy());

            await orchestrator.RunTaskAsync(
                task: new AiTaskRequest
                {
                    RoleId = Role,
                    Hint = "build a tower",
                    AllowedToolNames = new[] { "build_tower" }
                },
                cancellationToken: CancellationToken.None);

            CollectionAssert.AreEquivalent(
                expected: new[] { "read_skill", "call_skill_tool" },
                actual: ToolNames(request: llm.LastRequest));
        }

#if COREAI_LLM
        [Test]
        public async Task UnbindableMemoryTool_DoesNotRemoveTheOtherToolsFromTheRequest()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);
            List<ILlmTool> tools = new()
            {
                new MemoryLlmTool(),
                new ExplicitFunctionTool(name: "execute_lua"),
                new DelegateLlmTool(name: "manage_mods", description: "Manages mods.",
                    action: (Func<string, string>)(action => "ok"))
            };
            LogAssert.Expect(type: LogType.Warning, message: new Regex(pattern: "IAgentMemoryStore is null"));

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = Role,
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = tools
            }, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Ok);
            Assert.IsNotNull(anObject: inner.LastOptions?.Tools,
                message: "the other tools must still be sent to the provider");
            CollectionAssert.AreEquivalent(
                expected: new[] { "execute_lua", "manage_mods" },
                actual: inner.LastOptions.Tools.Select(tool => tool.Name).ToArray());
        }
#endif

        private static string[] ToolNames(LlmCompletionRequest request)
        {
            return (request?.Tools ?? Array.Empty<ILlmTool>()).Select(tool => tool.Name).ToArray();
        }

        /// <summary>Custom tools plus a skill, the same shape CoreAiModsInstaller gives the Agent.</summary>
        private static AgentMemoryPolicy BuildAgentLikePolicy()
        {
            AgentMemoryPolicy policy = new();
            policy.AddToolForRole(roleId: Role,
                tool: new DelegateLlmTool(name: "execute_lua", description: "Runs Lua.",
                    action: (Func<string, string>)(code => "ran")));
            policy.AddToolForRole(roleId: Role,
                tool: new DelegateLlmTool(name: "manage_mods", description: "Manages mods.",
                    action: (Func<string, string>)(action => "ok")));
            policy.AddSkillForRole(roleId: Role, skill: new SkillSet(
                name: "Tower Building",
                description: "Builds towers.",
                instructions: "Call build_tower.",
                new DelegateLlmTool(name: "build_tower", description: "Builds a tower.",
                    action: (Func<string, string>)(name => "built " + name))));
            return policy;
        }

        private static AiOrchestrator BuildOrchestrator(ILlmClient llm, AgentMemoryPolicy policy)
        {
            return new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: llm,
                commandSink: new NullSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSystemPrompts(),
                    userTemplates: new NullUserTemplates(), luaScriptVersions: null),
                memoryStore: new NullAgentMemoryStore(),
                memoryPolicy: policy,
                structuredPolicy: null,
                metrics: null,
                settings: new StubCoreSettings(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "role-tools-reach-request-test"));
        }

        private sealed class CapturingLlmClient : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                LastRequest = request;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }
        }

        private sealed class NullSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class NullSystemPrompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = null;
                return false;
            }
        }

        private sealed class NullUserTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private sealed class StubCoreSettings : ICoreAISettings
        {
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.1f;
            public int ContextWindowTokens => 8192;
            public int MaxLuaRepairRetries => 1;
            public int MaxToolCallRetries => 1;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxLlmRequestRetries => 1;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming => true;
        }

#if COREAI_LLM
        private sealed class ExplicitFunctionTool : ILlmTool, IAIFunctionLlmTool
        {
            public ExplicitFunctionTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "Explicit MEAI function test tool.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public MEAI.AIFunction CreateAIFunction()
            {
                return MEAI.AIFunctionFactory.Create(
                    method: (Func<string>)(() => "{\"Success\":true}"),
                    options: new MEAI.AIFunctionFactoryOptions
                    {
                        Name = Name,
                        Description = Description
                    });
            }
        }

        private sealed class CapturingChatClient : MEAI.IChatClient
        {
            public MEAI.ChatOptions LastOptions { get; private set; }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                LastOptions = options;
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "ok")));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                LastOptions = options;
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "ok");
                await Task.Yield();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }
#endif
    }
}
