using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.AgentMemory;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Tests the three-layer prompt architecture, streaming API, and <see cref="AgentMemoryPolicy"/>.
    /// </summary>
    public class StreamingAndPromptsEditModeTests
    {
        // ===================== 3-Layer Prompt Architecture =====================

        [Test]
        public void AiPromptComposer_GetSystemPrompt_Combines3Layers()
        {
            // Arrange
            TestSystemPromptProvider provider = new(roleId: "Teacher", prompt: "Ты учитель.");
            AgentMemoryPolicy policy = new();
            policy.SetAdditionalSystemPrompt(roleId: "Teacher", prompt: "Используй аналогии из игр.");

            TestCoreAISettings settings = new() { UniversalSystemPromptPrefix = "Отвечай кратко." };

            AiPromptComposer composer = new(systemPrompts: provider,
                userTemplates: new NullUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore(), dataOverlayVersions: null, memoryPolicy: policy,
                settings: settings);

            // Act
            string result = composer.GetSystemPrompt(roleId: "Teacher");

            // Assert
            Assert.That(actual: result, expression: Does.Contain(expected: "Отвечай кратко."),
                message: "Layer 1: universalPrefix");
            Assert.That(actual: result, expression: Does.Contain(expected: "Ты учитель."),
                message: "Layer 2: base from provider");
            Assert.That(actual: result, expression: Does.Contain(expected: "Используй аналогии из игр."),
                message: "Layer 3: additional from AgentBuilder");

            // Order: prefix -> base -> additional
            int prefixIdx = result.IndexOf(value: "Отвечай кратко.");
            int baseIdx = result.IndexOf(value: "Ты учитель.");
            int additionalIdx = result.IndexOf(value: "Используй аналогии из игр.");
            Assert.Less(arg1: prefixIdx, arg2: baseIdx, message: "Prefix should come before base");
            Assert.Less(arg1: baseIdx, arg2: additionalIdx, message: "Base should come before additional");
        }

        [Test]
        public void AiPromptComposer_BuiltInProvider_UniversalPrefixNotDuplicated()
        {
            BuiltInDefaultAgentSystemPromptProvider provider = new();
            TestCoreAISettings settings = new() { UniversalSystemPromptPrefix = "UNIQUE_PREFIX_LINE." };
            AiPromptComposer composer = new(systemPrompts: provider,
                userTemplates: new NullUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore(), dataOverlayVersions: null, memoryPolicy: null,
                settings: settings);

            string result = composer.GetSystemPrompt(roleId: BuiltInAgentRoleIds.SmartChat);

            int idx = 0;
            int count = 0;
            while ((idx = result.IndexOf(value: "UNIQUE_PREFIX_LINE.", startIndex: idx,
                       comparisonType: System.StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx++;
            }

            Assert.AreEqual(expected: 1, actual: count,
                message: "Built-in provider must return raw role text; composer adds universal prefix once.");
        }

        [Test]
        public void AiPromptComposer_GetSystemPrompt_WorksWithoutPolicy()
        {
            // No policy, no settings — should still return base prompt
            TestSystemPromptProvider provider = new(roleId: "Creator", prompt: "Ты создатель.");
            AiPromptComposer composer = new(systemPrompts: provider,
                userTemplates: new NullUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());

            string result = composer.GetSystemPrompt(roleId: "Creator");
            Assert.That(actual: result, expression: Does.Contain(expected: "Ты создатель."));
        }

        [Test]
        public void AiPromptComposer_GetSystemPrompt_FallbackForUnknownRole()
        {
            TestSystemPromptProvider provider = new(roleId: "Known", prompt: "Known prompt.");
            AiPromptComposer composer = new(systemPrompts: provider,
                userTemplates: new NullUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());

            string result = composer.GetSystemPrompt(roleId: "UnknownRole");
            Assert.That(actual: result, expression: Does.Contain(expected: "You are agent \"UnknownRole\""));
        }

        [Test]
        public void AiPromptComposer_GetSystemPrompt_UniversalPrefixAppliedToAllRoles()
        {
            TestSystemPromptProvider provider = new(roleId: "RoleA", prompt: "Base A.");
            TestCoreAISettings settings = new() { UniversalSystemPromptPrefix = "GLOBAL RULES" };
            AiPromptComposer composer = new(systemPrompts: provider,
                userTemplates: new NullUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore(), dataOverlayVersions: null, memoryPolicy: null,
                settings: settings);

            string resultA = composer.GetSystemPrompt(roleId: "RoleA");
            string resultB = composer.GetSystemPrompt(roleId: "RoleB"); // unknown role

            Assert.That(actual: resultA, expression: Does.Contain(expected: "GLOBAL RULES"),
                message: "Prefix applied to known role");
            Assert.That(actual: resultB, expression: Does.Contain(expected: "GLOBAL RULES"),
                message: "Prefix applied to unknown role too");
        }

        // ===================== AgentMemoryPolicy — Additional Prompts =====================

        [Test]
        public void AgentMemoryPolicy_SetAndGetAdditionalSystemPrompt()
        {
            AgentMemoryPolicy policy = new();

            // Initially empty
            Assert.False(condition: policy.TryGetAdditionalSystemPrompt(roleId: "Teacher", prompt: out _));

            // Set
            policy.SetAdditionalSystemPrompt(roleId: "Teacher", prompt: "Be creative.");
            Assert.True(condition: policy.TryGetAdditionalSystemPrompt(roleId: "Teacher", prompt: out string prompt));
            Assert.AreEqual(expected: "Be creative.", actual: prompt);

            // Clear
            policy.SetAdditionalSystemPrompt(roleId: "Teacher", prompt: null);
            Assert.False(condition: policy.TryGetAdditionalSystemPrompt(roleId: "Teacher", prompt: out _));
        }

        [Test]
        public void AgentMemoryPolicy_AdditionalPrompts_TrimsWhitespace()
        {
            AgentMemoryPolicy policy = new();
            policy.SetAdditionalSystemPrompt(roleId: "  Teacher  ", prompt: "  Trimmed prompt  ");

            Assert.True(condition: policy.TryGetAdditionalSystemPrompt(roleId: "Teacher", prompt: out string prompt));
            Assert.AreEqual(expected: "Trimmed prompt", actual: prompt);
        }

        [Test]
        public void AgentMemoryPolicy_AdditionalPrompts_EmptyStringClears()
        {
            AgentMemoryPolicy policy = new();
            policy.SetAdditionalSystemPrompt(roleId: "Teacher", prompt: "Something");
            policy.SetAdditionalSystemPrompt(roleId: "Teacher", prompt: "   ");

            Assert.False(condition: policy.TryGetAdditionalSystemPrompt(roleId: "Teacher", prompt: out _));
        }

        // ===================== AgentConfig.ApplyToPolicy — Registers Prompt =====================

        [Test]
        public void AgentConfig_ApplyToPolicy_RegistersAdditionalPrompt()
        {
            AgentBuilder builder = new AgentBuilder(roleId: "TestRole")
                .WithSystemPrompt(prompt: "My custom prompt.")
                .WithMode(mode: AgentMode.ChatOnly);

            AgentConfig config = builder.Build();
            AgentMemoryPolicy policy = new();

            config.ApplyToPolicy(policy: policy);

            Assert.True(condition: policy.TryGetAdditionalSystemPrompt(roleId: "TestRole", prompt: out string prompt));
            Assert.AreEqual(expected: "My custom prompt.", actual: prompt);
        }

        [Test]
        public void AgentConfig_ApplyToPolicy_NoPrompt_DoesNotRegister()
        {
            AgentBuilder builder = new AgentBuilder(roleId: "NoPromptRole")
            {
                SuppressBuildWarnings = true
            }.WithMode(mode: AgentMode.ChatOnly);

            AgentConfig config = builder.Build();
            AgentMemoryPolicy policy = new();

            config.ApplyToPolicy(policy: policy);

            Assert.False(condition: policy.TryGetAdditionalSystemPrompt(roleId: "NoPromptRole", prompt: out _));
        }

        [Test]
        public void AgentBuilder_Build_DoesNotPrependUniversalPrefix()
        {
            // AgentBuilder no longer prepends universalPrefix — that's AiPromptComposer's job
            CoreAISettings.ResetOverrides();

            TestCoreAISettings settings = new() { UniversalSystemPromptPrefix = "PREFIX:" };
            AgentBuilder builder = new AgentBuilder(roleId: "TestRole", settings: settings)
                .WithSystemPrompt(prompt: "My prompt");

            AgentConfig config = builder.Build();

            Assert.AreEqual(expected: "My prompt", actual: config.SystemPrompt,
                message: "Build should NOT prepend universalPrefix — composer handles it");
        }

        // ===================== LlmStreamChunk =====================

        [Test]
        public void LlmStreamChunk_DefaultValues()
        {
            LlmStreamChunk chunk = new();
            Assert.AreEqual(expected: "", actual: chunk.Text, message: "Default Text should be empty string");
            Assert.IsFalse(condition: chunk.IsDone);
            Assert.IsNull(anObject: chunk.Error);
            Assert.IsFalse(condition: chunk.BufferedStreamingNoToolBinding);
            Assert.IsFalse(condition: chunk.BufferedStreamingUseToolProgressHint);
        }

        [Test]
        public void LlmStreamChunk_FinalChunk()
        {
            LlmStreamChunk chunk = new() { IsDone = true, Text = "" };
            Assert.IsTrue(condition: chunk.IsDone);
            Assert.AreEqual(expected: "", actual: chunk.Text);
        }

        // ===================== ILlmClient.CompleteStreamingAsync — Default Fallback =====================

        [Test]
        public async Task ILlmClient_DefaultStreamingFallback_ReturnsSingleChunk()
        {
            ILlmClient client = new FakeLlmClient(response: "Hello, world!");

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { UserPayload = "test" },
                               cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            // Default fallback: first chunk with text, then done chunk
            Assert.GreaterOrEqual(arg1: chunks.Count, arg2: 1);
            Assert.That(actual: chunks[index: 0].Text, expression: Does.Contain(expected: "Hello, world!"));

            // Last chunk should be done
            Assert.IsTrue(condition: chunks[index: chunks.Count - 1].IsDone);
        }

        // ===================== Streaming Toggle =====================

        [Test]
        public void AgentMemoryPolicy_Streaming_GlobalFallback_True()
        {
            CoreAISettings.ResetOverrides();
            AgentMemoryPolicy policy = new();
            TestCoreAISettings settings = new() { EnableStreaming = true };

            Assert.IsTrue(condition: policy.IsStreamingEnabled(roleId: "AnyRole", globalFallback: settings));
        }

        [Test]
        public void AgentMemoryPolicy_Streaming_GlobalFallback_False()
        {
            CoreAISettings.ResetOverrides();
            AgentMemoryPolicy policy = new();
            TestCoreAISettings settings = new() { EnableStreaming = false };

            Assert.IsFalse(condition: policy.IsStreamingEnabled(roleId: "AnyRole", globalFallback: settings));
        }

        [Test]
        public void AgentMemoryPolicy_Streaming_PerRoleOverride_WinsOverGlobal()
        {
            CoreAISettings.ResetOverrides();
            AgentMemoryPolicy policy = new();
            TestCoreAISettings settings = new() { EnableStreaming = false };

            policy.SetStreamingEnabled(roleId: "FastChat", enabled: true);

            Assert.IsTrue(condition: policy.IsStreamingEnabled(roleId: "FastChat", globalFallback: settings),
                message: "Per-role override must win over global settings");
            Assert.IsFalse(condition: policy.IsStreamingEnabled(roleId: "OtherRole", globalFallback: settings),
                message: "Other roles should follow global");
        }

        [Test]
        public void AgentMemoryPolicy_Streaming_PerRoleDisable_WinsOverGlobal()
        {
            CoreAISettings.ResetOverrides();
            AgentMemoryPolicy policy = new();
            TestCoreAISettings settings = new() { EnableStreaming = true };

            policy.SetStreamingEnabled(roleId: "StrictJsonRole", enabled: false);

            Assert.IsFalse(condition: policy.IsStreamingEnabled(roleId: "StrictJsonRole", globalFallback: settings));
            Assert.IsTrue(condition: policy.IsStreamingEnabled(roleId: "AnyOther", globalFallback: settings));
        }

        [Test]
        public void AgentMemoryPolicy_Streaming_ClearOverride_FallsBackToGlobal()
        {
            CoreAISettings.ResetOverrides();
            AgentMemoryPolicy policy = new();
            TestCoreAISettings settings = new() { EnableStreaming = true };

            policy.SetStreamingEnabled(roleId: "Role", enabled: false);
            Assert.IsFalse(condition: policy.IsStreamingEnabled(roleId: "Role", globalFallback: settings));

            policy.SetStreamingEnabled(roleId: "Role", enabled: null);
            Assert.IsTrue(condition: policy.IsStreamingEnabled(roleId: "Role", globalFallback: settings),
                message: "null override should clear the per-role value");
        }

        [Test]
        public void AgentBuilder_WithStreaming_RegistersInPolicy()
        {
            CoreAISettings.ResetOverrides();
            AgentMemoryPolicy policy = new();
            TestCoreAISettings settings = new() { EnableStreaming = true };

            new AgentBuilder(roleId: "SilentRole") { SuppressBuildWarnings = true }
                .WithStreaming(enabled: false)
                .Build()
                .ApplyToPolicy(policy: policy);
            new AgentBuilder(roleId: "NoisyRole") { SuppressBuildWarnings = true }
                .WithStreaming(enabled: true)
                .Build()
                .ApplyToPolicy(policy: policy);

            Assert.IsFalse(condition: policy.IsStreamingEnabled(roleId: "SilentRole", globalFallback: settings));
            Assert.IsTrue(condition: policy.IsStreamingEnabled(roleId: "NoisyRole", globalFallback: settings));
        }

        [Test]
        public void CoreAISettings_Static_EnableStreaming_Default_True()
        {
            CoreAISettings.ResetOverrides();
            CoreAISettings.Instance = null;

            Assert.IsTrue(condition: CoreAISettings.EnableStreaming, message: "Default should be true");

            CoreAISettings.EnableStreaming = false;
            Assert.IsFalse(condition: CoreAISettings.EnableStreaming);

            CoreAISettings.ResetOverrides();
            Assert.IsTrue(condition: CoreAISettings.EnableStreaming, message: "ResetOverrides should restore default");
        }

        [Test]
        public async Task ILlmClient_DefaultStreamingFallback_Error_ReturnsErrorChunk()
        {
            ILlmClient client = new FakeLlmClient(response: null, error: "Connection failed");

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { UserPayload = "test" },
                               cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: "Connection failed", actual: chunks[index: 0].Error);
        }

        // ===================== Test Helpers =====================

        private class TestSystemPromptProvider : IAgentSystemPromptProvider
        {
            private readonly string _roleId;
            private readonly string _prompt;

            public TestSystemPromptProvider(string roleId, string prompt)
            {
                _roleId = roleId;
                _prompt = prompt;
            }

            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                if (roleId == _roleId)
                {
                    prompt = _prompt;
                    return true;
                }

                prompt = null;
                return false;
            }
        }

        private class NullUserPromptTemplateProvider : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private class TestCoreAISettings : ICoreAISettings
        {
            public string UniversalSystemPromptPrefix { get; set; } = "";
            public float Temperature { get; set; } = 0.1f;
            public int ContextWindowTokens => 8192;
            public int MaxLuaRepairRetries => 3;
            public int MaxToolCallRetries => 3;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 15f;
            public int MaxLlmRequestRetries => 2;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming { get; set; } = true;
        }

        private class FakeLlmClient : ILlmClient
        {
            private readonly string _response;
            private readonly string _error;

            public FakeLlmClient(string response = "OK", string error = null)
            {
                _response = response;
                _error = error;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken ct = default)
            {
                if (_error != null)
                    return Task.FromResult(result: new LlmCompletionResult { Ok = false, Error = _error });

                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = _response });
            }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }
        }
    }
}
