using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode tests for the ForcedToolMode pipeline introduced in v0.25.0.
    /// Validates that <see cref="AiTaskRequest.ForcedToolMode"/> + <see cref="AiTaskRequest.RequiredToolName"/>
    /// reach <see cref="LlmCompletionRequest"/> verbatim through both the orchestrator and the
    /// streaming/structured-retry paths.
    /// Backend-level mapping to <c>ChatOptions.ToolMode</c> is exercised by the live LLM tests;
    /// here we only assert the in-process plumbing so the contract can't silently break.
    /// </summary>
    [TestFixture]
    public sealed class ForcedToolModeEditModeTests
    {
        private sealed class CapturingLlmClient : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }

            public bool SupportsNativeToolCalling { get; set; }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                LastRequest = request;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }
        }

        private sealed class TestAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class TestSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class TestTelemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class TestSettings : ICoreAISettings
        {
            public float Temperature => 0.1f;
            public int ContextWindowTokens => 8192;
            public int MaxLlmRequestRetries => 1;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxToolCallRetries => 1;
            public bool AllowDuplicateToolCalls => false;
            public string UniversalSystemPromptPrefix => "";
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public int MaxLuaRepairRetries => 1;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming => true;
        }

        private sealed class NullSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = null;
                return false;
            }
        }

        private sealed class NullUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private sealed class StubTool : ILlmTool
        {
            public string Name { get; set; }
            public string Description { get; set; }
            public string ParametersSchema { get; set; } = "{}";
            public bool AllowDuplicates { get; set; }
        }

        /// <summary>Registers the game roles these tests send: an empty definition is a role with the defaults.</summary>
        private static AgentMemoryPolicy WithTestRoles(AgentMemoryPolicy policy)
        {
            foreach (string roleId in new[] { "Teacher", "Merchant", "DefaultNpc" })
                if (!policy.IsRoleConfigured(roleId: roleId))
                    policy.ApplyRoleDefinition(definition: new RoleDefinition(id: roleId));

            return policy;
        }

        private static AiOrchestrator BuildOrchestrator(CapturingLlmClient llm, AgentMemoryPolicy policy = null)
        {
            return new AiOrchestrator(
                authority: new TestAuthority(), llm: llm, commandSink: new TestSink(), telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null),
                memoryStore: null, memoryPolicy: WithTestRoles(policy: policy ?? new AgentMemoryPolicy()),
                structuredPolicy: null, metrics: null, settings: new TestSettings(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "forced-tool-test"));
        }

        [Test]
        public void Defaults_AreAuto_AndEmptyName()
        {
            AiTaskRequest task = new();
            Assert.AreEqual(expected: LlmToolChoiceMode.Auto, actual: task.ForcedToolMode);
            Assert.AreEqual(expected: string.Empty, actual: task.RequiredToolName);

            LlmCompletionRequest req = new();
            Assert.AreEqual(expected: LlmToolChoiceMode.Auto, actual: req.ForcedToolMode);
            Assert.AreEqual(expected: string.Empty, actual: req.RequiredToolName);
        }

        [Test]
        public async Task RunTaskAsync_PropagatesForcedToolMode_RequireAny()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm);

            AiTaskRequest task = new()
            {
                RoleId = "Teacher",
                Hint = "make me a test",
                ForcedToolMode = LlmToolChoiceMode.RequireAny
            };

            await orchestrator.RunTaskAsync(task: task);

            Assert.IsNotNull(anObject: llm.LastRequest, message: "Orchestrator must have called the LLM client.");
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireAny, actual: llm.LastRequest.ForcedToolMode,
                message: "ForcedToolMode must propagate verbatim from AiTaskRequest to LlmCompletionRequest.");
        }

        [Test]
        public async Task RunTaskAsync_PropagatesExplicitRoutingProfile()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "route this",
                RoutingProfileId = "request-profile"
            });

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.AreEqual(expected: "request-profile", actual: llm.LastRequest.RoutingProfileId);
        }

        [Test]
        public async Task RunTaskAsync_PropagatesRequiredToolName_RequireSpecific()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Teacher",
                Hint = "spawn",
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = "spawn_quiz"
            });

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireSpecific, actual: llm.LastRequest.ForcedToolMode);
            Assert.AreEqual(expected: "spawn_quiz", actual: llm.LastRequest.RequiredToolName);
        }

        [Test]
        public async Task RunTaskAsync_DefaultsToAuto_WhenNothingSet()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "hi" });

            Assert.AreEqual(expected: LlmToolChoiceMode.Auto, actual: llm.LastRequest.ForcedToolMode,
                message:
                "Existing call sites that don't set ForcedToolMode must continue to behave as v0.24.x (Auto).");
        }

        [Test]
        public async Task RunTaskAsync_AppendsToolContract_WhenRoleHasTools()
        {
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: "Merchant");
            policy.SetToolsForRole(roleId: "Merchant", tools: new ILlmTool[]
            {
                new StubTool
                {
                    Name = "buy_item",
                    Description = "Buy an item for the player.",
                    ParametersSchema =
                        "{\"type\":\"object\",\"properties\":{\"itemName\":{\"type\":\"string\"},\"quantity\":{\"type\":\"integer\"}},\"required\":[\"itemName\",\"quantity\"]}"
                }
            });

            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Merchant",
                Hint = "buy potion",
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = "buy_item"
            });

            Assert.IsNotNull(anObject: llm.LastRequest);
            StringAssert.Contains(expected: "## Tool Contract", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "Role tool definitions:", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "schema:", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "buy_item", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "do not claim that the tool is unavailable",
                actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "itemName", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Available tools:", actual: llm.LastRequest.SystemPrompt);
            string availability = RequestToolAvailability(request: llm.LastRequest);
            StringAssert.Contains(expected: "Available tools:", actual: availability);
            StringAssert.Contains(expected: "- buy_item", actual: availability);
            StringAssert.Contains(expected: "Required tool: 'buy_item'.", actual: availability);
        }

        [Test]
        public async Task RunTaskAsync_TextShapedBackend_KeepsFullToolContract()
        {
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: "Merchant");
            policy.SetToolsForRole(roleId: "Merchant", tools: new ILlmTool[]
            {
                new StubTool
                {
                    Name = "memory",
                    Description = "Persist a fact.",
                    ParametersSchema =
                        "{\"type\":\"object\",\"properties\":{\"action\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"}},\"required\":[\"action\",\"content\"]}"
                }
            });

            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Merchant",
                Hint = "remember the player likes tea"
            });

            Assert.IsNotNull(anObject: llm.LastRequest);
            StringAssert.Contains(expected: "## Tool Contract", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "Role tool definitions:", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "schema:", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "Example memory tool call for text-shaped backends",
                actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "{\"name\":\"memory\",\"arguments\"", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Available tools:", actual: llm.LastRequest.SystemPrompt);
            string availability = RequestToolAvailability(request: llm.LastRequest);
            StringAssert.Contains(expected: "Available tools:", actual: availability);
            StringAssert.Contains(expected: "- memory", actual: availability);
        }

        [Test]
        public async Task RunTaskAsync_NativeToolBackend_UsesMinimalToolContract()
        {
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: "Merchant");
            policy.SetToolsForRole(roleId: "Merchant", tools: new ILlmTool[]
            {
                new StubTool
                {
                    Name = "buy_item",
                    Description = "Buy an item for the player.",
                    ParametersSchema =
                        "{\"type\":\"object\",\"properties\":{\"itemName\":{\"type\":\"string\"},\"quantity\":{\"type\":\"integer\"}},\"required\":[\"itemName\",\"quantity\"]}"
                }
            });

            CapturingLlmClient llm = new() { SupportsNativeToolCalling = true };
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Merchant",
                Hint = "buy potion"
            });

            Assert.IsNotNull(anObject: llm.LastRequest);
            StringAssert.Contains(expected: "## Tool Contract", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "call the matching tool through the tool interface",
                actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "Pass arguments as structured tool arguments",
                actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "After a tool succeeds", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Available tools:", actual: llm.LastRequest.SystemPrompt);
            // On a native endpoint the definitions travel in the provider's tool list; a second,
            // hand-written copy in the prefix diverged from it and was paid for on every request.
            StringAssert.DoesNotContain(expected: "Role tool definitions:", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "schema:", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "itemName", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "include a parseable JSON object",
                actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Example memory tool call", actual: llm.LastRequest.SystemPrompt);
            string availability = RequestToolAvailability(request: llm.LastRequest);
            StringAssert.Contains(expected: "Available tools:", actual: availability);
            StringAssert.Contains(expected: "- buy_item", actual: availability);
            StringAssert.Contains(expected: "Tool selection mode: auto.", actual: availability);
        }

        private static string RequestToolAvailability(LlmCompletionRequest request)
        {
            if (request?.ChatHistory != null)
                foreach (ChatMessage message in request.ChatHistory)
                    if ((message.Text ?? "").StartsWith(
                            value: "## Tool Availability (current request)",
                            comparisonType: StringComparison.Ordinal))
                        return message.Text;

            Assert.Fail(message: "Expected current-request tool availability in the volatile system tail.");
            return "";
        }

        [Test]
        public async Task RunTaskAsync_UsesPerAgentMaxOutputTokens_WhenPerCallMissing()
        {
            AgentMemoryPolicy policy = new();
            AgentConfig agent = new AgentBuilder(roleId: "ShortNpc")
                .WithMaxOutputTokens(tokens: 256)
                .Build();
            agent.ApplyToPolicy(policy: policy);

            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "ShortNpc", Hint = "hi" });

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.AreEqual(expected: 256, actual: llm.LastRequest.MaxOutputTokens,
                message: "Per-agent MaxOutputTokens must be forwarded when the call does not override it.");
        }

        [Test]
        public async Task RunTaskAsync_PerCallMaxOutputTokens_WinsOverPerAgent()
        {
            AgentMemoryPolicy policy = new();
            AgentConfig agent = new AgentBuilder(roleId: "ShortNpc")
                .WithMaxOutputTokens(tokens: 256)
                .Build();
            agent.ApplyToPolicy(policy: policy);

            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: policy);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "ShortNpc",
                Hint = "hi",
                MaxOutputTokens = 99
            });

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.AreEqual(expected: 99, actual: llm.LastRequest.MaxOutputTokens,
                message: "Per-call MaxOutputTokens has higher priority than the agent default.");
        }

        [Test]
        public async Task RunTaskAsync_NoPerAgentMaxOutputTokens_LeavesRequestUnset()
        {
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "DefaultNpc", Hint = "hi" });

            Assert.IsNotNull(anObject: llm.LastRequest);
            Assert.IsNull(anObject: llm.LastRequest.MaxOutputTokens,
                message: "Without per-call or per-agent override, the LLM client applies settings/provider fallback.");
        }
    }
}
