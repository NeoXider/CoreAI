using System.Collections.Generic;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for AgentBuilder chat history and context-window options.
    /// </summary>
    public sealed class AgentBuilderChatHistoryEditModeTests
    {
        private string _savedUniversalPrefix;

        [SetUp]
        public void SetUp()
        {
            _savedUniversalPrefix = CoreAISettings.UniversalSystemPromptPrefix;
            CoreAISettings.UniversalSystemPromptPrefix = string.Empty;
        }

        [TearDown]
        public void TearDown()
        {
            CoreAISettings.UniversalSystemPromptPrefix = _savedUniversalPrefix;
        }

        [Test]
        public void WithChatHistory_Default_ShouldUseSettingsContext()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithChatHistory()
                .Build();

            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.AreEqual(expected: CoreAISettings.ContextWindowTokens, actual: config.ContextWindowTokens);
        }

        [Test]
        public void WithChatHistory_WithCustomTokens_ShouldOverride()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithChatHistory(contextWindowTokens: 4096)
                .Build();

            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.AreEqual(expected: 4096, actual: config.ContextWindowTokens);
        }

        [Test]
        public void WithChatHistory_ZeroTokens_ShouldUseZero()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithChatHistory(contextWindowTokens: 0)
                .Build();

            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.AreEqual(expected: 0, actual: config.ContextWindowTokens);
        }

        [Test]
        public void WithChatHistory_WithPersist_ShouldSetPersistFlag()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithChatHistory(contextWindowTokens: 4096, persistBetweenSessions: true)
                .Build();

            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.AreEqual(expected: 4096, actual: config.ContextWindowTokens);
            Assert.IsTrue(condition: config.PersistChatHistoryBetweenSessions);
        }

        [Test]
        public void DefaultBuilder_ShouldEnableChatHistoryWithoutPersistence()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .Build();

            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.IsFalse(condition: config.PersistChatHistoryBetweenSessions);
            Assert.AreEqual(expected: 30, actual: config.MaxChatHistoryMessages);
            Assert.AreEqual(expected: ToolResultMemoryPolicy.Full, actual: config.ToolResultMemory);
        }

        [Test]
        public void WithoutChatHistory_ShouldOptOutOfDefaultHistory()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithoutChatHistory()
                .Build();

            Assert.IsFalse(condition: config.WithChatHistory);
            Assert.IsFalse(condition: config.PersistChatHistoryBetweenSessions);
        }

        [Test]
        public void AgentMemoryPolicy_Default_PlainChat_PersistsChatHistory_WithoutMemoryTool()
        {
            AgentMemoryPolicy policy = new();
            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.PlainChat);

            Assert.IsFalse(condition: config.UseMemoryTool,
                message: "PlainChat should not expose MemoryTool by default");
            Assert.IsTrue(condition: config.WithChatHistory,
                message: "PlainChat should keep conversation context by default");
            Assert.IsTrue(condition: config.PersistChatHistory,
                message: "PlainChat should restore session after app restart by default");
        }

        [Test]
        public void AgentMemoryPolicy_Default_SmartChat_UsesMemoryTool_And_PersistsChatHistory()
        {
            AgentMemoryPolicy policy = new();
            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.SmartChat);

            Assert.IsTrue(condition: config.UseMemoryTool, message: "SmartChat should expose MemoryTool by default");
            Assert.AreEqual(expected: MemoryToolAction.Append, actual: config.DefaultAction);
            Assert.IsTrue(condition: config.WithChatHistory,
                message: "SmartChat should keep conversation context by default");
            Assert.IsTrue(condition: config.PersistChatHistory,
                message: "SmartChat should restore session after app restart by default");
        }

        [Test]
        public void AgentMemoryPolicy_Default_Creator_UsesMemoryToolAndChatHistory()
        {
            AgentMemoryPolicy policy = new();
            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: ExampleAgentRoleIds.Creator);

            Assert.IsTrue(condition: config.UseMemoryTool);
            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.IsFalse(condition: config.PersistChatHistory);
            Assert.AreEqual(expected: 30, actual: config.MaxChatHistoryMessages);
        }

        [Test]
        public void RoleMemoryConfig_DefaultContextTokens_ShouldInheritGlobalContextWindow()
        {
            CoreAISettingsOptions settings = new();
            AgentMemoryPolicy.RoleMemoryConfig
                config = new(useMemoryTool: true, defaultAction: MemoryToolAction.Append);

            Assert.AreEqual(expected: 0, actual: config.ContextTokens);
            Assert.AreEqual(expected: CoreAISettings.DefaultContextWindowTokens, actual: settings.ContextWindowTokens);

            int effectiveContextTokens = config.ContextTokens > 0
                ? config.ContextTokens
                : settings.ContextWindowTokens;
            ContextBudget budget = new DefaultContextBudgetPolicy().Compute(
                request: new ContextBudgetRequest
                {
                    MaxContextTokens = effectiveContextTokens
                },
                estimator: new HeuristicTokenEstimator());

            Assert.AreEqual(expected: CoreAISettings.DefaultContextWindowTokens, actual: budget.MaxContextTokens);
        }

        [Test]
        public void AgentMemoryPolicy_Default_AINpc_HasChatHistoryOn()
        {
            AgentMemoryPolicy policy = new();
            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.AiNpc);

            Assert.IsTrue(condition: config.UseMemoryTool);
            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.IsFalse(condition: config.PersistChatHistory);
            Assert.AreEqual(expected: 30, actual: config.MaxChatHistoryMessages);
        }

        [Test]
        public void AgentMemoryPolicy_Default_ToolResultMemory_ByBuiltInRole()
        {
            AgentMemoryPolicy policy = new();
            ExampleAgentRoles.Apply(policy: policy);

            Assert.AreEqual(expected: ToolResultMemoryPolicy.Full,
                actual: policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.Agent).ToolResultMemory);
            Assert.AreEqual(expected: ToolResultMemoryPolicy.Full,
                actual: policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.AiNpc).ToolResultMemory);
            Assert.AreEqual(expected: ToolResultMemoryPolicy.Full,
                actual: policy.GetRoleConfig(roleId: ExampleAgentRoleIds.Creator).ToolResultMemory);
            Assert.AreEqual(expected: ToolResultMemoryPolicy.Full,
                actual: policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.SmartChat).ToolResultMemory);
        }

        [Test]
        public void WithChatHistory_OnlyPersist_ShouldUseDefaultTokens()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithChatHistory(persistBetweenSessions: true)
                .Build();

            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.AreEqual(expected: CoreAISettings.ContextWindowTokens, actual: config.ContextWindowTokens);
            Assert.IsTrue(condition: config.PersistChatHistoryBetweenSessions);
        }

        [Test]
        public void WithToolResultMemoryPolicy_ShouldFlowToPolicy()
        {
            AgentConfig config = new AgentBuilder(roleId: "ToolMemoryAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithToolResultMemoryPolicy(policy: ToolResultMemoryPolicy.ErrorsOnly)
                .BuildDetached();
            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);

            Assert.AreEqual(expected: ToolResultMemoryPolicy.ErrorsOnly, actual: config.ToolResultMemory);
            Assert.AreEqual(expected: ToolResultMemoryPolicy.ErrorsOnly,
                actual: policy.GetRoleConfig(roleId: "ToolMemoryAgent").ToolResultMemory);
        }

        [Test]
        public void WithCompactionTriggerRatio_ShouldFlowToPolicy()
        {
            AgentConfig config = new AgentBuilder(roleId: "CompactionRatioAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithCompactionTriggerRatio(ratio: 0.6f)
                .BuildDetached();
            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);

            Assert.AreEqual(expected: 0.6f, actual: config.CompactionTriggerRatio);
            Assert.AreEqual(expected: 0.6f,
                actual: policy.GetRoleConfig(roleId: "CompactionRatioAgent").CompactionTriggerRatio);
        }

        [Test]
        public void WithCompactionTriggerRatio_InvalidValue_ShouldClearOverride()
        {
            AgentConfig config = new AgentBuilder(roleId: "CompactionRatioAgent")
                .WithSystemPrompt(prompt: "Test prompt")
                .WithCompactionTriggerRatio(ratio: 2f)
                .BuildDetached();
            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);

            Assert.IsNull(anObject: config.CompactionTriggerRatio);
            Assert.IsNull(anObject: policy.GetRoleConfig(roleId: "CompactionRatioAgent").CompactionTriggerRatio);
        }

        [Test]
        public void WithSystemPrompt_DefaultMode_ShouldReplacePreviousPrompt()
        {
            AgentConfig config = new AgentBuilder(roleId: "PromptAgent")
                .WithSystemPrompt(prompt: "first")
                .WithSystemPrompt(prompt: "second")
                .BuildDetached();

            Assert.AreEqual(expected: "second", actual: config.SystemPrompt);
        }

        [Test]
        public void AppendSystemPrompt_ShouldPreservePreviousPrompt()
        {
            AgentConfig config = new AgentBuilder(roleId: "PromptAgent")
                .WithSystemPrompt(prompt: "first")
                .AppendSystemPrompt(prompt: "second")
                .BuildDetached();

            Assert.AreEqual(expected: "first\n\nsecond", actual: config.SystemPrompt);
        }

        [Test]
        public void WithSystemPrompt_AppendMode_ShouldPreservePreviousPrompt()
        {
            AgentConfig config = new AgentBuilder(roleId: "PromptAgent")
                .WithSystemPrompt(prompt: "first")
                .WithSystemPrompt(prompt: "second", mode: SystemPromptWriteMode.Append)
                .BuildDetached();

            Assert.AreEqual(expected: "first\n\nsecond", actual: config.SystemPrompt);
        }

        [Test]
        public void Builder_Chaining_ShouldWorkCorrectly()
        {
            AgentConfig config = new AgentBuilder(roleId: "Merchant")
                .WithSystemPrompt(prompt: "You are a merchant")
                .WithTool(tool: new MemoryLlmTool())
                .WithChatHistory(contextWindowTokens: 8192, persistBetweenSessions: true)
                .WithMemory()
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            Assert.AreEqual(expected: "Merchant", actual: config.RoleId);
            Assert.AreEqual(expected: "You are a merchant", actual: config.SystemPrompt);
            Assert.AreEqual(expected: 2, actual: config.Tools.Count); // MemoryLlmTool + MemoryLlmTool from WithMemory
            Assert.AreEqual(expected: AgentMode.ToolsAndChat, actual: config.Mode);
            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.AreEqual(expected: 8192, actual: config.ContextWindowTokens);
            Assert.IsTrue(condition: config.PersistChatHistoryBetweenSessions);
        }
    }
}
