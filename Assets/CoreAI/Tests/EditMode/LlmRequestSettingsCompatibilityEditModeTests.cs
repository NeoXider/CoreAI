using System;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Messaging;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    public sealed class LlmRequestSettingsCompatibilityEditModeTests
    {
        [Test]
        public void SettingsOptions_DefaultTimeoutsAndOutputCap_MatchOwnerPolicy()
        {
            CoreAISettingsOptions settings = new();
            OpenAiHttpOptions http = new();
            Assert.AreEqual(expected: 0f, actual: settings.LlmRequestTimeoutSeconds);
            Assert.AreEqual(expected: 180f, actual: settings.LlmResponseWaitTimeoutSeconds);
            Assert.AreEqual(expected: 262144, actual: settings.MaxTokens);
            Assert.AreEqual(expected: 0, actual: http.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 262144, actual: http.MaxTokens);
            Assert.IsNull(anObject: http.ResponseWaitTimeoutSeconds);
        }

        [TestCase(arg: 0f)]
        [TestCase(arg: 73f)]
        public void SettingsOptions_Copy_PreservesExplicitTimeoutsAndUnlimitedOutput(float wait)
        {
            CoreAISettingsOptions source = new()
            {
                LlmRequestTimeoutSeconds = 0f,
                LlmResponseWaitTimeoutSeconds = wait,
                MaxTokens = 0
            };
            CoreAISettingsOptions copy = CoreAISettingsOptions.From(source: source);
            Assert.AreEqual(expected: 0f, actual: copy.LlmRequestTimeoutSeconds);
            Assert.AreEqual(expected: wait, actual: copy.LlmResponseWaitTimeoutSeconds);
            Assert.AreEqual(expected: 0, actual: copy.MaxTokens);
        }

        [Test]
        public void SettingsOptions_From_PreservesIndependentPrimaryAndSecondaryReasoning()
        {
            CoreAISettingsOptions source = new()
            {
                ReasoningEffort = LlmReasoningEffort.High,
                ReasoningDialect = LlmReasoningDialect.OpenAi,
                SecondaryReasoningEffort = LlmReasoningEffort.Minimal,
                SecondaryReasoningDialect = LlmReasoningDialect.QwenTemplate
            };

            CoreAISettingsOptions copy = CoreAISettingsOptions.From(source: source);

            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: copy.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: copy.ReasoningDialect);
            Assert.AreEqual(expected: LlmReasoningEffort.Minimal, actual: copy.SecondaryReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.QwenTemplate, actual: copy.SecondaryReasoningDialect);
        }

        [Test]
        public void RoleMemoryConfig_LegacyConstructor_PreservesSignatureAndValues()
        {
            ConstructorInfo constructor = RequireConstructor(type: typeof(AgentMemoryPolicy.RoleMemoryConfig),
                typeof(bool), typeof(MemoryToolAction), typeof(bool), typeof(bool), typeof(int),
                typeof(bool?), typeof(int), typeof(int?), typeof(bool), typeof(float?),
                typeof(ToolResultMemoryPolicy), typeof(float?));
            AgentMemoryPolicy.RoleMemoryConfig config = (AgentMemoryPolicy.RoleMemoryConfig)constructor.Invoke(
                parameters: new object[]
                {
                    false, MemoryToolAction.Write, false, true, 8192, true, 12, 700,
                    false, 0.3f, ToolResultMemoryPolicy.Full, 0.6f
                });

            Assert.IsFalse(condition: config.UseMemoryTool);
            Assert.AreEqual(expected: MemoryToolAction.Write, actual: config.DefaultAction);
            Assert.IsFalse(condition: config.WithChatHistory);
            Assert.IsTrue(condition: config.PersistChatHistory);
            Assert.AreEqual(expected: 8192, actual: config.ContextTokens);
            Assert.AreEqual(expected: true, actual: config.AllowDuplicateToolCalls);
            Assert.AreEqual(expected: 12, actual: config.MaxChatHistoryMessages);
            Assert.AreEqual(expected: 700, actual: config.MaxOutputTokens);
            Assert.IsFalse(condition: config.UseLlmContextCompaction);
            Assert.AreEqual(expected: 0.3f, actual: config.Temperature);
            Assert.AreEqual(expected: ToolResultMemoryPolicy.Full, actual: config.ToolResultMemory);
            Assert.AreEqual(expected: 0.6f, actual: config.CompactionTriggerRatio);
            Assert.IsNull(anObject: config.MaxToolCallRoundtrips);
            Assert.IsNull(anObject: config.Reasoning);
            Assert.IsNull(anObject: config.Sampling);
        }

        [Test]
        public void RoleMemoryConfig_ExtendedConstructor_KeepsReasoningAndSampling()
        {
            LlmSamplingOptions sampling = new() { TopP = 0.8f, Seed = 41 };
            AgentMemoryPolicy.RoleMemoryConfig config = new(
                temperature: 0.4f, maxOutputTokens: 321,
                reasoning: new LlmReasoningOptions(effort: LlmReasoningEffort.High, budgetTokens: 4096),
                sampling: sampling);

            Assert.AreEqual(expected: 0.4f, actual: config.Temperature);
            Assert.AreEqual(expected: 321, actual: config.MaxOutputTokens);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: config.Reasoning.Value.Effort);
            Assert.AreEqual(expected: 4096, actual: config.Reasoning.Value.BudgetTokens);
            Assert.AreSame(expected: sampling, actual: config.Sampling);
        }

        [Test]
        public void LlmRequestStarted_LegacyConstructor_PreservesSignatureAndValues()
        {
            ConstructorInfo constructor = RequireConstructor(type: typeof(LlmRequestStarted), typeof(string),
                typeof(string), typeof(string), typeof(LlmExecutionMode), typeof(bool), typeof(string));
            LlmRequestStarted message = (LlmRequestStarted)constructor.Invoke(parameters: new object[]
                { "trace", "role", "profile", LlmExecutionMode.ClientOwnedApi, true, "actor" });

            Assert.AreEqual(expected: "trace", actual: message.TraceId);
            Assert.AreEqual(expected: "role", actual: message.RoleId);
            Assert.AreEqual(expected: "profile", actual: message.RoutingProfileId);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: message.ExecutionMode);
            Assert.IsTrue(condition: message.Streaming);
            Assert.AreEqual(expected: "actor", actual: message.ActorId);
            Assert.AreEqual(expected: LlmReasoningEffort.Default, actual: message.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.Auto, actual: message.ReasoningDialect);
            Assert.IsNull(anObject: message.Temperature);
            Assert.IsNull(anObject: message.MaxOutputTokens);
        }

        [Test]
        public void LlmRequestStarted_ExtendedConstructor_KeepsEffectiveSettings()
        {
            LlmRequestStarted message = new(traceId: "trace", roleId: "role", routingProfileId: "profile",
                executionMode: LlmExecutionMode.ClientOwnedApi, streaming: false, actorId: "actor",
                reasoningEffort: LlmReasoningEffort.High,
                reasoningDialect: LlmReasoningDialect.OpenAi, temperature: 0.2f, maxOutputTokens: 512);

            Assert.AreEqual(expected: "actor", actual: message.ActorId);
            Assert.IsFalse(condition: message.Streaming);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: message.ReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenAi, actual: message.ReasoningDialect);
            Assert.AreEqual(expected: 0.2f, actual: message.Temperature);
            Assert.AreEqual(expected: 512, actual: message.MaxOutputTokens);
        }

        [Test]
        public void LlmUsageReported_LegacyConstructor_PreservesSignatureAndValues()
        {
            ConstructorInfo constructor = RequireConstructor(type: typeof(LlmUsageReported), typeof(string),
                typeof(string), typeof(string), typeof(LlmExecutionMode), typeof(string), typeof(int?),
                typeof(int?), typeof(int?), typeof(bool), typeof(bool), typeof(int?), typeof(int?));
            LlmUsageReported message = (LlmUsageReported)constructor.Invoke(parameters: new object[]
            {
                "trace", "role", "profile", LlmExecutionMode.ServerManagedApi, "model", 80, 20, 100,
                true, false, 40, 10
            });

            Assert.AreEqual(expected: "trace", actual: message.TraceId);
            Assert.AreEqual(expected: "role", actual: message.RoleId);
            Assert.AreEqual(expected: "profile", actual: message.RoutingProfileId);
            Assert.AreEqual(expected: LlmExecutionMode.ServerManagedApi, actual: message.ExecutionMode);
            Assert.AreEqual(expected: "model", actual: message.Model);
            Assert.AreEqual(expected: 80, actual: message.PromptTokens);
            Assert.AreEqual(expected: 20, actual: message.CompletionTokens);
            Assert.AreEqual(expected: 100, actual: message.TotalTokens);
            Assert.IsTrue(condition: message.Streaming);
            Assert.IsFalse(condition: message.Success);
            Assert.AreEqual(expected: 40, actual: message.CacheReadTokens);
            Assert.AreEqual(expected: 10, actual: message.CacheWriteTokens);
            Assert.IsNull(anObject: message.ReasoningTokens);
        }

        [Test]
        public void LlmUsageReported_ExtendedConstructor_KeepsReasoningUsageSeparate()
        {
            LlmUsageReported message = new(traceId: "trace", roleId: "role", routingProfileId: "profile",
                executionMode: LlmExecutionMode.ClientOwnedApi, model: "model", promptTokens: 80, completionTokens: 20,
                totalTokens: 100, streaming: false, success: true,
                cacheReadTokens: 30, cacheWriteTokens: 10, reasoningTokens: 7);

            Assert.AreEqual(expected: 20, actual: message.CompletionTokens);
            Assert.AreEqual(expected: 100, actual: message.TotalTokens);
            Assert.AreEqual(expected: 30, actual: message.CacheReadTokens);
            Assert.AreEqual(expected: 10, actual: message.CacheWriteTokens);
            Assert.AreEqual(expected: 7, actual: message.ReasoningTokens);
            Assert.IsTrue(condition: message.Success);
        }

        private static ConstructorInfo RequireConstructor(Type type, params Type[] signature)
        {
            ConstructorInfo constructor = type.GetConstructor(types: signature);
            Assert.IsNotNull(anObject: constructor,
                message: type.FullName + " must retain its original CLR constructor signature.");
            return constructor;
        }
    }
}
