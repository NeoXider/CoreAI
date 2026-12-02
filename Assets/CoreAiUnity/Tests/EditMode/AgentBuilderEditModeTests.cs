using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Logging;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="AgentBuilder"/> custom-agent configuration.
    /// </summary>
    [TestFixture]
    public sealed class AgentBuilderEditModeTests
    {
        [Test]
        public void RequestClone_PreservesReasoningTemperatureAndSampling()
        {
            LlmSamplingOptions sampling = new() { TopP = 0.75f, Seed = 42 };
            AiTaskRequest request = new()
            {
                Temperature = 0.1f,
                Reasoning = new LlmReasoningOptions(effort: LlmReasoningEffort.High, budgetTokens: 4096),
                Sampling = sampling
            };

            AiTaskRequest clone = request.CloneForRole(roleId: "copied-role");

            Assert.That(actual: clone.Temperature, expression: Is.EqualTo(expected: 0.1f));
            Assert.That(actual: clone.Reasoning.Value.Effort,
                expression: Is.EqualTo(expected: LlmReasoningEffort.High));
            Assert.That(actual: clone.Reasoning.Value.BudgetTokens, expression: Is.EqualTo(expected: 4096));
            Assert.That(actual: clone.Sampling, expression: Is.SameAs(expected: sampling));
        }

        [Test]
        public void Build_ReasoningAndSamplingReachPublishedRoleAndSurviveRoleReconfiguration()
        {
            LlmSamplingOptions sampling = new()
            {
                TopP = 0.8f,
                Seed = 23,
                Stop = new[] { "END" },
                FrequencyPenalty = 0.3f,
                PresencePenalty = 0.2f
            };
            AgentMemoryPolicy policy = new();
            AgentConfig config = new AgentBuilder(roleId: "RequestSettingsAgent")
                .WithSystemPrompt(prompt: "Configure request settings.")
                .WithReasoning(effort: LlmReasoningEffort.Low, budgetTokens: 2048)
                .WithSampling(sampling: sampling)
                .BuildDetached();

            config.ApplyToPolicy(policy: policy);
            policy.ConfigureRole(roleId: "RequestSettingsAgent", useMemoryTool: false);
            AgentMemoryPolicy.RoleMemoryConfig role = policy.GetRoleConfig(roleId: "RequestSettingsAgent");

            Assert.That(actual: config.Reasoning.Value.Effort,
                expression: Is.EqualTo(expected: LlmReasoningEffort.Low));
            Assert.That(actual: role.Reasoning.Value.Effort, expression: Is.EqualTo(expected: LlmReasoningEffort.Low));
            Assert.That(actual: role.Reasoning.Value.BudgetTokens, expression: Is.EqualTo(expected: 2048));
            Assert.That(actual: role.Sampling, expression: Is.SameAs(expected: sampling));
        }

        [Test]
        public void Policy_RequestSettingsCanBeClearedWithoutChangingTemperature()
        {
            AgentMemoryPolicy policy = new();
            policy.SetTemperature(roleId: "MutableRequestSettingsAgent", temperature: 0.4f);
            policy.SetReasoning(roleId: "MutableRequestSettingsAgent",
                reasoning: new LlmReasoningOptions(effort: LlmReasoningEffort.None));
            policy.SetSampling(roleId: "MutableRequestSettingsAgent", sampling: new LlmSamplingOptions { TopP = 0.5f });
            policy.SetReasoning(roleId: "MutableRequestSettingsAgent", reasoning: null);
            policy.SetSampling(roleId: "MutableRequestSettingsAgent", sampling: null);

            AgentMemoryPolicy.RoleMemoryConfig role = policy.GetRoleConfig(roleId: "MutableRequestSettingsAgent");

            Assert.That(actual: role.Reasoning, expression: Is.Null);
            Assert.That(actual: role.Sampling, expression: Is.Null);
            Assert.That(actual: role.Temperature, expression: Is.EqualTo(expected: 0.4f));
        }

        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: a test here waits on a Task from the calling thread
        /// (Assert.ThrowsAsync/CatchAsync does exactly that). Under Unity's SynchronizationContext the
        /// awaited continuation is posted back to the very thread the wait is holding, and the whole
        /// EditMode run hangs at this fixture with no results file - not a failure, silence.
        /// </summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        private string _savedUniversalPrefix;

        [SetUp]
        public void SetUp()
        {
            _savedUniversalPrefix = CoreAISettings.UniversalSystemPromptPrefix;
            CoreAISettings.UniversalSystemPromptPrefix = string.Empty;
            CoreAIAgent.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAISettings.UniversalSystemPromptPrefix = _savedUniversalPrefix;
            CoreAIAgent.Reset();
        }

        [Test]
        public void Build_AppliesToPolicyByDefault_WhenPolicyIsRegistered()
        {
            AgentMemoryPolicy policy = new();
            CoreAIAgent.Initialize(orchestrator: null, policy: policy, memoryStore: null);

            AgentConfig config = new AgentBuilder(roleId: "PolicyAwareAgent")
                .WithSystemPrompt(prompt: "You are a test agent.")
                .WithMemory()
                .Build();

            Assert.IsTrue(condition: policy.HasRole(roleId: "PolicyAwareAgent"),
                message: "Build() should register role config on CoreAIAgent.Policy when it exists.");
            Assert.AreEqual(expected: 1, actual: policy.GetToolsForRole(roleId: "PolicyAwareAgent").Count);
            Assert.AreEqual(expected: "memory", actual: config.Tools[index: 0].Name);
        }

        [Test]
        public void BuildDetached_DoesNotMutateGlobalPolicy()
        {
            AgentMemoryPolicy policy = new();
            CoreAIAgent.Initialize(orchestrator: null, policy: policy, memoryStore: null);

            _ = new AgentBuilder(roleId: "DetachedAgent")
                .WithSystemPrompt(prompt: "You are a test agent.")
                .WithMemory()
                .BuildDetached();

            Assert.IsFalse(condition: policy.HasRole(roleId: "DetachedAgent"),
                message: "BuildDetached() should not add role config to CoreAIAgent.Policy.");
        }

        [Test]
        public async Task AskAsync_Fails_WhenCoreAiNotInitialized()
        {
            // With auto-registration, an unregistered role no longer fails on "not registered" — the first
            // Ask registers it into the global policy. It still fails when CoreAI itself was never
            // initialized (no policy), with a message that points at the missing lifetime scope.
            CoreAIAgent.Reset();
            AgentConfig config = new AgentBuilder(roleId: "UnregisteredAgent")
                .WithSystemPrompt(prompt: "You are unregistered.")
                .BuildDetached();

            InvalidOperationException ex = null;
            try
            {
                await config.AskAsync(message: "Hello");
            }
            catch (InvalidOperationException e)
            {
                ex = e;
            }

            Assert.NotNull(anObject: ex, message: "expected InvalidOperationException");
            StringAssert.Contains(expected: "Initialize CoreAI", actual: ex.Message);
        }

        [Test]
        public void AskWithCallback_DoesNotThrow_AndLegacyAskIsObsolete()
        {
            CoreAIAgent.Reset();
            AgentConfig config = new AgentBuilder(roleId: "CallbackAgent")
                .WithSystemPrompt(prompt: "You are a callback agent.")
                .BuildDetached();

            // Fire-and-forget convenience must never throw into the caller; failures are logged.
            // Silence the logger so the expected "not initialized" error does not trip Unity's
            // log assertions in EditMode.
            ILog savedLog = Log.Instance;
            Log.Instance = NullLog.Instance;
            try
            {
                Assert.DoesNotThrow(() => config.AskWithCallback(message: "Hello", _ => { }));
            }
            finally
            {
                Log.Instance = savedLog;
            }

            MethodInfo askMethod = typeof(AgentConfigExtensions).GetMethod(name: nameof(AgentConfigExtensions.Ask));
            Assert.IsNotNull(anObject: askMethod);
            Assert.IsTrue(condition: askMethod.IsDefined(attributeType: typeof(ObsoleteAttribute), inherit: false),
                message:
                "Ask(callback) is a legacy alias and must carry [Obsolete] pointing to AskAsync/AskWithCallback.");
        }

        [Test]
        public void Builder_CreatesBasicAgent_WithDefaults()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "You are a test agent.")
                .Build();

            Assert.AreEqual(expected: "TestAgent", actual: config.RoleId);
            Assert.AreEqual(expected: "You are a test agent.", actual: config.SystemPrompt);
            Assert.AreEqual(expected: 0, actual: config.Tools.Count);
            Assert.AreEqual(expected: AgentMode.ToolsAndChat, actual: config.Mode);
            Assert.IsTrue(condition: config.UseLlmContextCompaction,
                message: "Smart compaction should default on for AgentBuilder agents.");
        }

        [Test]
        public void Builder_WithLlmContextCompaction_OverridesDefault()
        {
            AgentConfig config = new AgentBuilder(roleId: "NoSmart")
                .WithSystemPrompt(prompt: "x")
                .WithLlmContextCompaction(enabled: false)
                .Build();
            Assert.IsFalse(condition: config.UseLlmContextCompaction);
        }

        [Test]
        public void Builder_AddsTools_Correctly()
        {
            AgentConfig config = new AgentBuilder(roleId: "ToolAgent")
                .WithSystemPrompt(prompt: "You use tools.")
                .WithTool(tool: new MemoryLlmTool())
                .Build();

            Assert.AreEqual(expected: 1, actual: config.Tools.Count);
            Assert.AreEqual(expected: "memory", actual: config.Tools[index: 0].Name);
        }

        [Test]
        public void Builder_AddsMultipleTools_Correctly()
        {
            AgentConfig config = new AgentBuilder(roleId: "MultiToolAgent")
                .WithSystemPrompt(prompt: "You use many tools.")
                .WithTool(tool: new MemoryLlmTool())
                .WithTool(tool: new MemoryLlmTool())
                .WithTool(tool: new MemoryLlmTool())
                .Build();

            Assert.AreEqual(expected: 3, actual: config.Tools.Count);
        }

        [Test]
        public void Builder_WithMemory_AddsMemoryTool()
        {
            AgentConfig config = new AgentBuilder(roleId: "MemoryAgent")
                .WithSystemPrompt(prompt: "You remember things.")
                .WithMemory()
                .Build();

            Assert.AreEqual(expected: 1, actual: config.Tools.Count);
            Assert.AreEqual(expected: "memory", actual: config.Tools[index: 0].Name);
        }

        [Test]
        public void Builder_WithWaitTool_AddsWaitTool()
        {
            AgentConfig config = new AgentBuilder(roleId: "WaitAgent")
                .WithSystemPrompt(prompt: "You can wait for external state.")
                .WithWaitTool(maxSeconds: 5d)
                .Build();

            Assert.AreEqual(expected: 1, actual: config.Tools.Count);
            Assert.AreEqual(expected: "wait", actual: config.Tools[index: 0].Name);
            Assert.IsTrue(condition: config.Tools[index: 0].AllowDuplicates);
        }

        [Test]
        public void Builder_WithMode_SetsCorrectMode()
        {
            AgentConfig toolsOnly = new AgentBuilder(roleId: "ToolsOnly")
                .WithMode(mode: AgentMode.ToolsOnly)
                .Build();

            AgentConfig toolsAndChat = new AgentBuilder(roleId: "ToolsAndChat")
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            AgentConfig chatOnly = new AgentBuilder(roleId: "ChatOnly")
                .WithMode(mode: AgentMode.ChatOnly)
                .Build();

            Assert.AreEqual(expected: AgentMode.ToolsOnly, actual: toolsOnly.Mode);
            Assert.AreEqual(expected: AgentMode.ToolsAndChat, actual: toolsAndChat.Mode);
            Assert.AreEqual(expected: AgentMode.ChatOnly, actual: chatOnly.Mode);
        }

        [Test]
        public void Builder_FullConfiguration_AllFieldsSet()
        {
            AgentConfig config = new AgentBuilder(roleId: "FullAgent")
                .WithSystemPrompt(prompt: "You are a full configured agent.")
                .WithMemory(defaultAction: MemoryToolAction.Append)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            Assert.AreEqual(expected: "FullAgent", actual: config.RoleId);
            Assert.AreEqual(expected: "You are a full configured agent.", actual: config.SystemPrompt);
            Assert.AreEqual(expected: 1, actual: config.Tools.Count);
            Assert.AreEqual(expected: AgentMode.ToolsAndChat, actual: config.Mode);
        }

        [Test]
        public void Config_ApplyToPolicy_SetsToolsOnPolicy()
        {
            AgentMemoryPolicy policy = new();

            AgentConfig config = new AgentBuilder(roleId: "PolicyAgent")
                .WithSystemPrompt(prompt: "Test")
                .WithMemory()
                .Build();

            config.ApplyToPolicy(policy: policy);

            IReadOnlyList<ILlmTool> tools = policy.GetToolsForRole(roleId: "PolicyAgent");
            Assert.Greater(arg1: tools.Count, arg2: 0, message: "Should have tools after ApplyToPolicy");
        }

        [Test]
        public void Builder_ChainCalls_ReturnsSameBuilder()
        {
            AgentBuilder builder = new(roleId: "ChainAgent");

            AgentBuilder result1 = builder.WithSystemPrompt(prompt: "Test");
            AgentBuilder result2 = builder.WithMemory();
            AgentBuilder result3 = builder.WithMode(mode: AgentMode.ChatOnly);

            Assert.AreSame(expected: builder, actual: result1);
            Assert.AreSame(expected: builder, actual: result2);
            Assert.AreSame(expected: builder, actual: result3);
        }

        [Test]
        public void Builder_WithLlmProfile_TrimsAndStoresProfile()
        {
            AgentConfig config = new AgentBuilder(roleId: "RoutedAgent")
                .WithLlmProfile(profileId: "  local-magic  ")
                .BuildDetached();

            Assert.AreEqual(expected: "local-magic", actual: config.LlmProfileId);
        }

        [Test]
        public void ApplyToPolicy_ToolsAndChat_DefaultsStreamingOverrideToTrue()
        {
            AgentMemoryPolicy policy = new();
            AgentConfig config = new AgentBuilder(roleId: "ChatWithToolsRole")
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            config.ApplyToPolicy(policy: policy);

            Assert.IsTrue(
                condition: policy.TryGetStreamingOverride(roleId: "ChatWithToolsRole", enabled: out bool enabled));
            Assert.IsTrue(condition: enabled);
        }

        [Test]
        public void ApplyToPolicy_ChatOnly_LeavesStreamingOnGlobalFallback()
        {
            AgentMemoryPolicy policy = new();
            AgentConfig config = new AgentBuilder(roleId: "ChatOnlyRole")
                .WithMode(mode: AgentMode.ChatOnly)
                .Build();

            config.ApplyToPolicy(policy: policy);

            Assert.IsFalse(condition: policy.TryGetStreamingOverride(roleId: "ChatOnlyRole", enabled: out _));
        }

        [Test]
        public void ApplyToPolicy_ExplicitWithStreamingFalse_WinsOverModeDefault()
        {
            AgentMemoryPolicy policy = new();
            AgentConfig config = new AgentBuilder(roleId: "ExplicitOffRole")
                .WithMode(mode: AgentMode.ToolsAndChat)
                .WithStreaming(enabled: false)
                .Build();

            config.ApplyToPolicy(policy: policy);

            Assert.IsTrue(
                condition: policy.TryGetStreamingOverride(roleId: "ExplicitOffRole", enabled: out bool enabled));
            Assert.IsFalse(condition: enabled);
        }

        [Test]
        public void ValidateOnBuild_CustomRole_WithoutSystemPrompt_ReportsMissingPrompt()
        {
            AgentBuilder builder = new(roleId: "CustomNpc")
            {
                SuppressBuildWarnings = true
            };
            IReadOnlyList<AgentBuilderIssue> issues = builder.ValidateOnBuild();

            Assert.That(actual: issues.Any(i => i.Code == AgentBuilderIssueCode.MissingSystemPrompt),
                expression: Is.True);
        }

        [Test]
        public void ValidateOnBuild_CustomRole_WithPerRequestSystemPrompt_SkipsMissingPrompt()
        {
            AgentBuilder builder = new(roleId: "CustomNpc")
            {
                SuppressBuildWarnings = true
            };
            builder.WithPerRequestSystemPrompt();

            IReadOnlyList<AgentBuilderIssue> issues = builder.ValidateOnBuild();

            Assert.That(actual: issues.Any(i => i.Code == AgentBuilderIssueCode.MissingSystemPrompt),
                expression: Is.False);
        }

        [Test]
        public void ValidateOnBuild_BuiltInRole_WithoutSystemPrompt_SkipsMissingPrompt()
        {
            AgentBuilder builder = new(roleId: ExampleAgentRoleIds.Creator)
            {
                SuppressBuildWarnings = true
            };
            IReadOnlyList<AgentBuilderIssue> issues = builder.ValidateOnBuild();

            Assert.That(actual: issues.Any(i => i.Code == AgentBuilderIssueCode.MissingSystemPrompt),
                expression: Is.False);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        public void Constructor_RejectsAnEmptyRoleId(string roleId)
        {
            Assert.Throws<ArgumentException>(code: () => _ = new AgentBuilder(roleId: roleId));
        }

        [Test]
        public void ClearMemory_ClearsLongTermMemoryAndChatHistory()
        {
            FieldInfo field = typeof(CoreAIAgent).GetField(name: "_memoryStore",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            IAgentMemoryStore prior = CoreAIAgent.MemoryStore;
            InMemoryAgentMemoryStore store = new();
            store.Save(roleId: "ClearMe", state: new AgentMemoryState { Memory = "remembered" });
            store.AppendChatMessage(roleId: "ClearMe", role: "user", content: "hello");
            try
            {
                field.SetValue(obj: null, value: store);

                new AgentConfig { RoleId = "ClearMe" }.ClearContext();

                Assert.IsFalse(condition: store.TryLoad(roleId: "ClearMe", state: out AgentMemoryState after));
                Assert.IsEmpty(collection: store.GetChatHistory(roleId: "ClearMe"));
            }
            finally
            {
                field.SetValue(obj: null, value: prior);
            }
        }

        [Test]
        public void ClearContext_CanClearOnlyOneStore()
        {
            FieldInfo field = typeof(CoreAIAgent).GetField(name: "_memoryStore",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            IAgentMemoryStore prior = CoreAIAgent.MemoryStore;
            InMemoryAgentMemoryStore store = new();
            store.Save(roleId: "ClearChatOnly", state: new AgentMemoryState { Memory = "remembered" });
            store.AppendChatMessage(roleId: "ClearChatOnly", role: "user", content: "hello");
            try
            {
                field.SetValue(obj: null, value: store);

                new AgentConfig { RoleId = "ClearChatOnly" }.ClearContext(
                    clearChatHistory: true, clearLongTermMemory: false);

                Assert.IsTrue(condition: store.TryLoad(roleId: "ClearChatOnly", state: out AgentMemoryState after));
                Assert.AreEqual(expected: "remembered", actual: after.Memory);
                Assert.IsEmpty(collection: store.GetChatHistory(roleId: "ClearChatOnly"));
            }
            finally
            {
                field.SetValue(obj: null, value: prior);
            }
        }

        [Test]
        public void ConfigureChatHistory_EmptyRole_UsesTheFallbackRole()
        {
            AgentMemoryPolicy policy = new();

            policy.ConfigureChatHistory(roleId: "  ", enabled: true, tokens: 1234, persist: true);

            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.Agent);
            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.AreEqual(expected: 1234, actual: config.ContextTokens);
        }

        [Test]
        public void ValidateOnBuild_ToolsOnlyWithoutTools_ReportsNoTools()
        {
            AgentBuilder builder = new(roleId: "Npc")
            {
                SuppressBuildWarnings = true
            };
            builder.WithMode(mode: AgentMode.ToolsOnly);

            IReadOnlyList<AgentBuilderIssue> issues = builder.ValidateOnBuild();

            Assert.That(actual: issues.Any(i => i.Code == AgentBuilderIssueCode.NoToolsForToolMode),
                expression: Is.True);
        }

        [Test]
        public void ValidateOnBuild_CompactionTrue_GlobalGateOff_ReportsCompactionGate()
        {
            try
            {
                // Ensure static override is deterministic for the test body
                CoreAISettings.ResetOverrides();
                CoreAISettings.EnableConversationHistorySummarization = false;

                AgentBuilder builder = new(roleId: "CompactionRole")
                {
                    SuppressBuildWarnings = true
                };
                builder.WithSystemPrompt(prompt: "x");
                builder.WithMode(mode: AgentMode.ChatOnly);
                builder.WithLlmContextCompaction(enabled: true);

                IReadOnlyList<AgentBuilderIssue> issues = builder.ValidateOnBuild();

                Assert.That(actual: issues.Any(i => i.Code == AgentBuilderIssueCode.CompactionGateDisabled),
                    expression: Is.True);
            }
            finally
            {
                CoreAISettings.ResetOverrides();
            }
        }

        [Test]
        public async Task ApplyToPolicyAsync_WithAuthoring_PublishesRoleOnlyAfterHydration()
        {
            GatedAsyncSkillStore store = new();
            store.GateListAsync = true;
            store.Seed(record: new SkillRecord(id: "gated-skill", description: "Gated skill",
                instructions: "Do gated things.",
                toolNames: new[] { "memory" }));
            AgentMemoryPolicy policy = new();
            AgentConfig config = new AgentBuilder(roleId: "GatedRole") { SuppressBuildWarnings = true }
                .WithMemory()
                .WithSkillAuthoring(store: store)
                .BuildDetached();

            Task apply = config.ApplyToPolicyAsync(policy: policy);
            await CompletesPromptly(operation: store.ListEntered);
            Assert.IsFalse(condition: apply.IsCompleted, message: "Apply must wait for store hydration.");
            Assert.IsFalse(condition: policy.HasRole(roleId: "GatedRole"),
                message: "Role must stay unready until asynchronous hydration completes.");

            store.ReleaseList();
            await apply;

            Assert.IsTrue(condition: policy.HasRole(roleId: "GatedRole"),
                message: "Role must be ready after hydration completes.");
            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: "GatedRole", skillName: "gated-skill"),
                message: "Hydrated store skill must be visible through the policy.");
            Assert.AreEqual(expected: 1, actual: store.ListAsyncCalls, message: "Hydration must run exactly once.");
            Assert.AreEqual(expected: 0, actual: store.SyncListCalls,
                message: "The async apply path must not use synchronous hydration.");
        }

        [Test]
        public async Task AskAsync_ConcurrentFirstAsk_HydratesStoreOnce()
        {
            GatedAsyncSkillStore store = new();
            store.GateListAsync = true;
            store.Seed(record: new SkillRecord(id: "shared-skill", description: "Shared skill",
                instructions: "Do shared things.",
                toolNames: new[] { "memory" }));
            AgentMemoryPolicy policy = new();
            StubOrchestrationService orch = new();
            CoreAIAgent.Initialize(orchestrator: orch, policy: policy, memoryStore: null);
            try
            {
                AgentConfig config = new AgentBuilder(roleId: "SingleHydrateRole") { SuppressBuildWarnings = true }
                    .WithMemory()
                    .WithSkillAuthoring(store: store)
                    .BuildDetached();

                List<Task<string>> asks = new();
                for (int i = 0; i < 8; i++)
                    asks.Add(item: config.AskAsync(orchestrator: orch, message: "hello " + i, priority: 0,
                        cancellationToken: CancellationToken.None));

                await CompletesPromptly(operation: store.ListEntered);
                Assert.IsFalse(condition: policy.HasRole(roleId: "SingleHydrateRole"),
                    message: "Concurrent first asks must wait for the shared hydration.");
                Assert.AreEqual(expected: 0, actual: orch.Calls,
                    message: "No orchestration may run before the role is ready.");

                store.ReleaseList();
                string[] results = await Task.WhenAll(tasks: asks);

                Assert.AreEqual(expected: 8, actual: orch.Calls,
                    message: "Every waiter must reach orchestration after readiness.");
                Assert.AreEqual(expected: 1, actual: store.ListAsyncCalls,
                    message: "Concurrent first asks must share a single hydration.");
                foreach (string result in results) StringAssert.Contains(expected: "SingleHydrateRole", actual: result);
            }
            finally
            {
                CoreAIAgent.Reset();
            }
        }

        [Test]
        public async Task ApplyToPolicyAsync_FailedReplacement_PreservesPreviousRole()
        {
            GatedAsyncSkillStore good = new();
            good.Seed(record: new SkillRecord(id: "v1-skill", description: "V1 skill", instructions: "Do v1 things.",
                toolNames: new[] { "memory" }));
            AgentMemoryPolicy policy = new();
            AgentConfig first = new AgentBuilder(roleId: "ReplaceRole") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "First prompt.")
                .WithMemory()
                .WithSkillAuthoring(store: good)
                .BuildDetached();
            await first.ApplyToPolicyAsync(policy: policy);
            int toolsBefore = policy.GetToolsForRole(roleId: "ReplaceRole").Count;
            Assert.Greater(arg1: toolsBefore, arg2: 0, message: "First apply must publish tools.");
            Assert.IsTrue(
                condition: policy.TryGetAdditionalSystemPrompt(roleId: "ReplaceRole", prompt: out string promptBefore));

            GatedAsyncSkillStore bad =
                new(listFailure: new InvalidOperationException(message: "Simulated hydration failure."));
            AgentConfig second = new AgentBuilder(roleId: "ReplaceRole") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Second prompt.")
                .WithMemory()
                .WithSkillAuthoring(store: bad)
                .BuildDetached();
            Exception fault = null;
            try
            {
                await second.ApplyToPolicyAsync(policy: policy);
            }
            catch (Exception ex)
            {
                fault = ex;
            }

            Assert.NotNull(anObject: fault,
                message: "Failed hydration must surface instead of publishing a partial role.");
            Assert.IsTrue(condition: policy.HasRole(roleId: "ReplaceRole"),
                message: "Previous ready role must stay registered.");
            Assert.AreEqual(expected: toolsBefore, actual: policy.GetToolsForRole(roleId: "ReplaceRole").Count,
                message: "Failed replacement must preserve the previous tool list.");
            Assert.IsTrue(
                condition: policy.TryGetAdditionalSystemPrompt(roleId: "ReplaceRole", prompt: out string promptAfter));
            Assert.AreEqual(expected: promptBefore, actual: promptAfter,
                message: "Failed replacement must preserve the previous prompt.");
            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: "ReplaceRole", skillName: "v1-skill"),
                message: "Failed replacement must preserve the previous skills.");
        }

        [Test]
        public async Task ApplyToPolicyAsync_CanceledReplacement_PreservesPreviousRoleAndStaysRetryable()
        {
            GatedAsyncSkillStore good = new();
            good.Seed(record: new SkillRecord(id: "v1-skill", description: "V1 skill", instructions: "Do v1 things.",
                toolNames: new[] { "memory" }));
            AgentMemoryPolicy policy = new();
            AgentConfig first = new AgentBuilder(roleId: "RetryRole") { SuppressBuildWarnings = true }
                .WithMemory()
                .WithSkillAuthoring(store: good)
                .BuildDetached();
            await first.ApplyToPolicyAsync(policy: policy);
            int toolsBefore = policy.GetToolsForRole(roleId: "RetryRole").Count;

            GatedAsyncSkillStore gated = new();
            gated.GateListAsync = true;
            AgentConfig second = new AgentBuilder(roleId: "RetryRole") { SuppressBuildWarnings = true }
                .WithMemory()
                .WithSkillAuthoring(store: gated)
                .BuildDetached();
            using (CancellationTokenSource quitter = new())
            {
                Task apply = second.ApplyToPolicyAsync(policy: policy, cancellationToken: quitter.Token);
                await CompletesPromptly(operation: gated.ListEntered);
                quitter.Cancel();
                bool canceled = false;
                try
                {
                    await CompletesPromptly(operation: apply);
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }

                Assert.IsTrue(condition: canceled, message: "A canceled replacement must surface cancellation.");
            }

            Assert.IsTrue(condition: policy.HasRole(roleId: "RetryRole"),
                message: "Previous ready role must stay registered.");
            Assert.AreEqual(expected: toolsBefore, actual: policy.GetToolsForRole(roleId: "RetryRole").Count,
                message: "Canceled replacement must preserve the previous tool list.");
            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: "RetryRole", skillName: "v1-skill"),
                message: "Canceling hydration must preserve the old catalog, not just an equal tool count.");

            GatedAsyncSkillStore recovery = new();
            recovery.Seed(record: new SkillRecord(id: "v2-skill", description: "V2 skill",
                instructions: "Do v2 things.",
                toolNames: new[] { "memory" }));
            AgentConfig third = new AgentBuilder(roleId: "RetryRole") { SuppressBuildWarnings = true }
                .WithMemory()
                .WithSkillAuthoring(store: recovery)
                .BuildDetached();
            await third.ApplyToPolicyAsync(policy: policy);

            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: "RetryRole", skillName: "v2-skill"),
                message: "A canceled initialization must stay retryable.");
        }

        [Test]
        public async Task AskAsync_WaiterCancel_DoesNotPoisonOtherCallers()
        {
            GatedAsyncSkillStore store = new();
            store.GateListAsync = true;
            store.Seed(record: new SkillRecord(id: "waiter-skill", description: "Waiter skill",
                instructions: "Do waiter things.",
                toolNames: new[] { "memory" }));
            AgentMemoryPolicy policy = new();
            StubOrchestrationService orch = new();
            CoreAIAgent.Initialize(orchestrator: orch, policy: policy, memoryStore: null);
            try
            {
                AgentConfig config = new AgentBuilder(roleId: "WaiterRole") { SuppressBuildWarnings = true }
                    .WithMemory()
                    .WithSkillAuthoring(store: store)
                    .BuildDetached();

                Task<string> worker;
                using (CancellationTokenSource quitter = new())
                {
                    Task<string> waiter = config.AskAsync(orchestrator: orch, message: "waiter", priority: 0,
                        cancellationToken: quitter.Token);
                    worker = config.AskAsync(orchestrator: orch, message: "worker", priority: 0,
                        cancellationToken: CancellationToken.None);
                    await CompletesPromptly(operation: store.ListEntered);
                    quitter.Cancel();
                    bool waiterCanceled = false;
                    try
                    {
                        await CompletesPromptly(operation: waiter);
                    }
                    catch (OperationCanceledException)
                    {
                        waiterCanceled = true;
                    }

                    Assert.IsTrue(condition: waiterCanceled,
                        message: "Canceling one waiter must cancel only that waiter.");
                    Assert.AreEqual(expected: 0, actual: orch.Calls,
                        message: "No orchestration may run before the role is ready.");
                }

                store.ReleaseList();
                string result = await worker;
                StringAssert.Contains(expected: "WaiterRole", actual: result);

                int reads = store.ListAsyncCalls;
                string again = await config.AskAsync(orchestrator: orch, message: "again", priority: 0,
                    cancellationToken: CancellationToken.None);
                StringAssert.Contains(expected: "WaiterRole", actual: again);
                Assert.AreEqual(expected: reads, actual: store.ListAsyncCalls,
                    message: "A ready role must reuse the existing registration without rereading storage.");
            }
            finally
            {
                CoreAIAgent.Reset();
            }
        }

        [Test]
        public async Task AskAsync_RepeatedReadyAsk_DoesNotRereadStore()
        {
            GatedAsyncSkillStore store = new();
            store.Seed(record: new SkillRecord(id: "ready-skill", description: "Ready skill",
                instructions: "Do ready things.",
                toolNames: new[] { "memory" }));
            AgentMemoryPolicy policy = new();
            StubOrchestrationService orch = new();
            CoreAIAgent.Initialize(orchestrator: orch, policy: policy, memoryStore: null);
            try
            {
                AgentConfig config = new AgentBuilder(roleId: "ReadyRole") { SuppressBuildWarnings = true }
                    .WithMemory()
                    .WithSkillAuthoring(store: store)
                    .BuildDetached();

                await config.AskAsync(orchestrator: orch, message: "first", priority: 0,
                    cancellationToken: CancellationToken.None);
                Assert.AreEqual(expected: 1, actual: store.ListAsyncCalls,
                    message: "First ask hydrates the role once.");

                await config.AskAsync(orchestrator: orch, message: "second", priority: 0,
                    cancellationToken: CancellationToken.None);
                await config.AskAsync(message: "third");

                Assert.AreEqual(expected: 1, actual: store.ListAsyncCalls,
                    message: "Repeated ready asks must not reread storage.");
                Assert.AreEqual(expected: 0, actual: store.SyncListCalls,
                    message: "Repeated ready asks must not fall back to synchronous hydration.");
                Assert.AreEqual(expected: 3, actual: orch.Calls, message: "Every ask must still reach orchestration.");
            }
            finally
            {
                CoreAIAgent.Reset();
            }
        }

        [Test]
        public async Task ApplyToPolicyAsync_SameCatalogObservedByPolicyAndAgent()
        {
            GatedAsyncSkillStore store = new();
            store.Seed(record: new SkillRecord(id: "catalog-skill", description: "Catalog skill",
                instructions: "Do catalog things.",
                toolNames: new[] { "memory" }));
            AgentMemoryPolicy policy = new();
            AgentConfig config = new AgentBuilder(roleId: "CatalogRole") { SuppressBuildWarnings = true }
                .WithMemory()
                .WithSkillAuthoring(store: store)
                .BuildDetached();
            await config.ApplyToPolicyAsync(policy: policy);

            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: "CatalogRole", skillName: "catalog-skill"),
                message: "Policy lookup must serve the hydrated skill.");

            policy.AddSkillForRole(roleId: "CatalogRole",
                skill: SkillSet.FromTextContent(name: "extra-skill", description: "Extra skill",
                    instructionsContent: "Extra instructions."));
            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: "CatalogRole", skillName: "extra-skill"),
                message: "Policy lookup must serve skills added after publication.");

            ILlmTool readSkill = null;
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: "CatalogRole"))
                if (string.Equals(a: tool.Name, b: "read_skill", comparisonType: StringComparison.OrdinalIgnoreCase))
                    readSkill = tool;

            Assert.NotNull(anObject: readSkill, message: "Agent must keep the read_skill proxy after publication.");
            IAIFunctionLlmTool readable = readSkill as IAIFunctionLlmTool;
            Assert.NotNull(anObject: readable, message: "read_skill proxy must expose a function binding.");
            AIFunction function = readable.CreateAIFunction();
            AIFunctionArguments arguments = new() { { "skill_name", "extra-skill" } };
            object result = await function.InvokeAsync(arguments: arguments, cancellationToken: CancellationToken.None);
            string json = result?.ToString();
            Assert.NotNull(anObject: json, message: "read_skill must answer with skill JSON.");
            StringAssert.Contains(expected: "extra-skill", actual: json);
            StringAssert.Contains(expected: "Extra instructions.", actual: json);
        }

        [Test]
        public async Task ApplyToPolicyAsync_PreCanceledOwner_DoesNotBlockNextReplacement()
        {
            AgentMemoryPolicy policy = new();
            GatedAsyncSkillStore store = new();
            AgentConfig config = new AgentBuilder(roleId: "PreCanceled") { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: store).BuildDetached();
            using (CancellationTokenSource canceled = new())
            {
                canceled.Cancel();
                Assert.That(async () =>
                        await config.ApplyToPolicyAsync(policy: policy, cancellationToken: canceled.Token),
                    expr: Throws.InstanceOf<OperationCanceledException>());
            }

            Assert.IsFalse(condition: policy.HasRole(roleId: config.RoleId));
            Assert.AreEqual(expected: 0, actual: store.ListAsyncCalls, message: "Pre-cancel must not access storage.");
            await CompletesPromptly(operation: config.ApplyToPolicyAsync(policy: policy));
            Assert.IsTrue(condition: policy.HasRole(roleId: config.RoleId),
                message: "Cancellation must not leave an owned gate behind.");
        }

        [Test]
        public async Task ApplyToPolicyAsync_CancellationInsidePreparation_ReleasesOwnership()
        {
            AgentMemoryPolicy policy = new();
            GatedAsyncSkillStore store = new();
            AgentConfig config = new AgentBuilder(roleId: "RaceCanceled") { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: store).BuildDetached();
            using (CancellationTokenSource canceled = new())
            {
                store.OnListEntered = canceled.Cancel;
                Assert.That(async () =>
                        await config.ApplyToPolicyAsync(policy: policy, cancellationToken: canceled.Token),
                    expr: Throws.InstanceOf<OperationCanceledException>());
            }

            Assert.IsFalse(condition: policy.HasRole(roleId: config.RoleId));
            store.OnListEntered = null;
            await CompletesPromptly(operation: config.ApplyToPolicyAsync(policy: policy));
            Assert.IsTrue(condition: policy.HasRole(roleId: config.RoleId));
        }

        [Test]
        public async Task ApplyToPolicyAsync_QueuedReplacements_RemainOrderedAfterWaiterCancellation()
        {
            AgentMemoryPolicy policy = new();
            GatedAsyncSkillStore blocked = new() { GateListAsync = true };
            GatedAsyncSkillStore last = new();
            AgentConfig first = new AgentBuilder(roleId: "OrderedRole") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "First config").WithSkillAuthoring(store: blocked).BuildDetached();
            AgentConfig final = new AgentBuilder(roleId: "OrderedRole") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Final config").WithSkillAuthoring(store: last).BuildDetached();
            Task firstApply = first.ApplyToPolicyAsync(policy: policy);
            await CompletesPromptly(operation: blocked.ListEntered);
            using (CancellationTokenSource canceled = new())
            {
                Task rejected = final.ApplyToPolicyAsync(policy: policy, cancellationToken: canceled.Token);
                canceled.Cancel();
                Assert.That(async () => await CompletesPromptly(operation: rejected),
                    expr: Throws.InstanceOf<OperationCanceledException>());
                Task finalApply = final.ApplyToPolicyAsync(policy: policy);
                Assert.AreEqual(expected: 0, actual: last.ListAsyncCalls,
                    message: "A canceled waiter must not release another owner's registration.");
                blocked.ReleaseList();
                await CompletesPromptly(operation: Task.WhenAll(firstApply, finalApply));
            }

            Assert.IsTrue(
                condition: policy.TryGetAdditionalSystemPrompt(roleId: final.RoleId, prompt: out string prompt));
            Assert.AreEqual(expected: final.SystemPrompt + "\n" + AgentConfig.SkillAuthoringPromptHint, actual: prompt,
                message: "Explicit apply must run after the prior owner and include its enabled authoring hint.");
        }

        [Test]
        public async Task AskAsync_FailedFirstHydration_CanRetryWithAnotherConfig()
        {
            AgentMemoryPolicy policy = new();
            StubOrchestrationService orchestrator = new();
            CoreAIAgent.Initialize(orchestrator: orchestrator, policy: policy, memoryStore: null);
            GatedAsyncSkillStore bad =
                new(listFailure: new InvalidOperationException(message: "Expected storage failure"));
            AgentConfig first = new AgentBuilder(roleId: "FailedFirst") { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: bad).BuildDetached();
            Assert.ThrowsAsync<InvalidOperationException>(async () => await first.AskAsync(message: "first"));
            Assert.IsFalse(condition: policy.HasRole(roleId: first.RoleId));
            AgentConfig retry = new AgentBuilder(roleId: first.RoleId) { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: new GatedAsyncSkillStore()).BuildDetached();
            await CompletesPromptly(operation: retry.AskAsync(message: "retry"));
            Assert.AreEqual(expected: 1, actual: orchestrator.Calls,
                message: "Only the successful ready role may reach orchestration.");
        }

        [Test]
        public async Task BuildAsync_HydratesBeforeReturning_AndPreservesRuntimeProvider()
        {
            AgentMemoryPolicy policy = new();
            CoreAIAgent.Initialize(orchestrator: null, policy: policy, memoryStore: null);
            GatedAsyncSkillStore store = new() { GateListAsync = true };
            ConstantRuntimeProvider provider = new();
            policy.SetRuntimeContextProvider(roleId: "BuildAsyncRole", provider: provider);
            Task<AgentConfig> build = new AgentBuilder(roleId: "BuildAsyncRole") { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: store).BuildAsync();
            await CompletesPromptly(operation: store.ListEntered);
            Assert.IsFalse(condition: build.IsCompleted);
            Assert.IsFalse(condition: policy.HasRole(roleId: "BuildAsyncRole"));
            store.ReleaseList();
            await CompletesPromptly(operation: build);
            Assert.IsTrue(condition: policy.HasRole(roleId: "BuildAsyncRole"));
            Assert.IsTrue(
                condition: policy.TryGetRuntimeContextProvider(roleId: "BuildAsyncRole",
                    provider: out IAgentRuntimeContextProvider after));
            Assert.AreSame(expected: provider, actual: after,
                message: "Role publication must preserve unrelated context providers.");
        }

        [Test]
        public async Task ApplyToPolicyAsync_WhitespaceAliases_SerializeOneRole()
        {
            AgentMemoryPolicy policy = new();
            GatedAsyncSkillStore blocked = new() { GateListAsync = true };
            GatedAsyncSkillStore replacement = new();
            AgentConfig first = new AgentBuilder(roleId: " WhitespaceRole ") { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: blocked).BuildDetached();
            AgentConfig next = new AgentBuilder(roleId: "WhitespaceRole") { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: replacement).BuildDetached();
            Task firstApply = first.ApplyToPolicyAsync(policy: policy);
            await CompletesPromptly(operation: blocked.ListEntered);
            Task nextApply = next.ApplyToPolicyAsync(policy: policy);
            try
            {
                Assert.AreEqual(expected: 0, actual: replacement.ListAsyncCalls,
                    message: "Whitespace aliases must not prepare competing generations concurrently.");
            }
            finally
            {
                blocked.ReleaseList();
                await CompletesPromptly(operation: Task.WhenAll(firstApply, nextApply));
            }
        }

        [Test]
        public async Task AskAsync_CaseDistinctRoles_DoNotShareReadiness()
        {
            AgentMemoryPolicy policy = new();
            StubOrchestrationService orchestrator = new();
            CoreAIAgent.Initialize(orchestrator: orchestrator, policy: policy, memoryStore: null);
            GatedAsyncSkillStore upperStore = new() { GateListAsync = true };
            GatedAsyncSkillStore lowerStore = new();
            AgentConfig upper = new AgentBuilder(roleId: "CaseRole") { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: upperStore).BuildDetached();
            AgentConfig lower = new AgentBuilder(roleId: "caserole") { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: lowerStore).BuildDetached();
            Task upperAsk = upper.AskAsync(message: "upper");
            await CompletesPromptly(operation: upperStore.ListEntered);
            Task lowerAsk = lower.AskAsync(message: "lower");
            try
            {
                await CompletesPromptly(operation: lowerAsk);
                Assert.IsTrue(condition: policy.HasRole(roleId: lower.RoleId),
                    message: "Readiness must use the policy's case-sensitive role identity.");
                Assert.IsFalse(condition: policy.HasRole(roleId: upper.RoleId));
                Assert.AreEqual(expected: 1, actual: orchestrator.Calls);
            }
            finally
            {
                upperStore.ReleaseList();
                await CompletesPromptly(operation: Task.WhenAll(upperAsk, lowerAsk));
            }
        }

        [Test]
        public async Task ApplyToPolicyAsync_ExplicitSkillReplacement_RemovesOldToolAuthority()
        {
            AgentMemoryPolicy policy = new();
            int removedCalls = 0;
            DelegateLlmTool removed = new(name: "removed_action", description: "Old phase action",
                action: (Action)(() => removedCalls++));
            SkillSet oldSkill = new(name: "old-phase", description: "Old phase", instructions: "Use the old action.",
                removed);
            AgentConfig first = new AgentBuilder(roleId: "PhaseRole") { SuppressBuildWarnings = true }
                .WithSkill(skill: oldSkill).BuildDetached();
            await first.ApplyToPolicyAsync(policy: policy);
            IResolvedLlmToolCallProvider firstProxy = policy.GetToolsForRole(roleId: first.RoleId)
                .OfType<IResolvedLlmToolCallProvider>().Single();
            Dictionary<string, object> arguments = new()
            {
                { "tool_name", removed.Name }, { "arguments_json", "{}" }
            };
            Assert.IsTrue(condition: firstProxy.TryResolveInvocation(arguments: arguments,
                    invocation: out ResolvedLlmToolInvocation before, error: out string initialError),
                message: initialError);
            await before.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 1, actual: removedCalls,
                message: "The original generation must prove its tool is executable.");

            AgentConfig replacement = new AgentBuilder(roleId: first.RoleId) { SuppressBuildWarnings = true }
                .WithSkillAuthoring(store: new GatedAsyncSkillStore()).BuildDetached();
            await replacement.ApplyToPolicyAsync(policy: policy);
            Assert.IsFalse(condition: policy.GetToolsForRole(roleId: first.RoleId)
                    .Any(tool => tool.Name == "call_skill_tool"),
                message: "No skill of the replacement has tools, so call_skill_tool is not offered.");
            IResolvedLlmToolCallProvider currentProxy = policy.GetToolsForSkillResolution(roleId: first.RoleId)
                .OfType<IResolvedLlmToolCallProvider>().Single();
            Assert.IsFalse(condition: currentProxy.TryResolveInvocation(arguments: arguments,
                    invocation: out ResolvedLlmToolInvocation after, error: out string rejection),
                message: "An explicit replacement must not inherit removed skill permissions.");
            Assert.IsNull(anObject: after);
            Assert.IsFalse(condition: HasSkill(policy: policy, roleId: first.RoleId, skillName: oldSkill.Name));
            Assert.AreEqual(expected: 1, actual: removedCalls,
                message: "Resolving a removed tool must not enter its body.");
        }

        [Test]
        public async Task ApplyToPolicyAsync_CaseDistinctRoles_KeepSeparateSkillCatalogs()
        {
            AgentMemoryPolicy policy = new();
            SkillSet upperSkill = SkillSet.FromTextContent(name: "upper-skill", description: "Upper skill",
                instructionsContent: "Upper instructions.");
            SkillSet lowerSkill = SkillSet.FromTextContent(name: "lower-skill", description: "Lower skill",
                instructionsContent: "Lower instructions.");
            AgentConfig upper = new AgentBuilder(roleId: "CatalogCase") { SuppressBuildWarnings = true }
                .WithSkill(skill: upperSkill).BuildDetached();
            AgentConfig lower = new AgentBuilder(roleId: "catalogcase") { SuppressBuildWarnings = true }
                .WithSkill(skill: lowerSkill).BuildDetached();
            await upper.ApplyToPolicyAsync(policy: policy);
            await lower.ApplyToPolicyAsync(policy: policy);
            policy.AddSkillForRole(roleId: upper.RoleId,
                skill: SkillSet.FromTextContent(name: "added-upper", description: "Added upper skill",
                    instructionsContent: "Additional instructions."));

            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: upper.RoleId, skillName: upperSkill.Name));
            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: upper.RoleId, skillName: "added-upper"));
            Assert.IsFalse(condition: HasSkill(policy: policy, roleId: upper.RoleId, skillName: lowerSkill.Name));
            Assert.IsTrue(condition: HasSkill(policy: policy, roleId: lower.RoleId, skillName: lowerSkill.Name));
            Assert.IsFalse(condition: HasSkill(policy: policy, roleId: lower.RoleId, skillName: upperSkill.Name));
            Assert.IsFalse(condition: HasSkill(policy: policy, roleId: lower.RoleId, skillName: "added-upper"),
                message: "Adding a skill to one case-sensitive role must not change another role's catalog.");
        }

        private static async Task CompletesPromptly(Task operation)
        {
            Task completed = await Task.WhenAny(operation, Task.Delay(delay: TimeSpan.FromSeconds(value: 3)));
            Assert.AreSame(expected: operation, actual: completed,
                message: "The operation remained blocked beyond the bounded test deadline.");
            await operation;
        }

        private sealed class ConstantRuntimeProvider : IAgentRuntimeContextProvider
        {
            public string BuildContext(AiTaskRequest request, string roleId, string traceId)
            {
                return "host context";
            }
        }

        private static bool HasSkill(AgentMemoryPolicy policy, string roleId, string skillName)
        {
            foreach (SkillSet skill in policy.GetSkillsForRole(roleId: roleId))
                if (string.Equals(a: skill.Name, b: skillName, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        private sealed class StubOrchestrationService : IAiOrchestrationService
        {
            public int Calls;

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(location: ref Calls);
                return Task.FromResult(result: "stub-response:" + task.RoleId);
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class GatedAsyncSkillStore : ISkillStore, IAsyncSkillStore
        {
            private readonly Dictionary<string, SkillRecord> _records =
                new(comparer: StringComparer.OrdinalIgnoreCase);

            private readonly InlineAsyncSkillStoreAdapter _async;

            private readonly TaskCompletionSource<bool> _listGate =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly Exception _listFailure;

            public int ListAsyncCalls;
            public int SyncListCalls;
            public bool GateListAsync;
            public Action OnListEntered;

            private readonly TaskCompletionSource<bool> _listEntered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            public Task ListEntered => _listEntered.Task;

            public GatedAsyncSkillStore(Exception listFailure = null)
            {
                _listFailure = listFailure;
                _async = new InlineAsyncSkillStoreAdapter(store: this);
            }

            public void Seed(SkillRecord record)
            {
                _records[key: record.Id] = record;
            }

            public void ReleaseList()
            {
                _listGate.TrySetResult(result: true);
            }

            public void Save(SkillRecord record)
            {
                _records[key: record.Id] = record;
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                return _records.TryGetValue(key: id ?? "", value: out record);
            }

            public IReadOnlyList<SkillRecord> List()
            {
                Interlocked.Increment(location: ref SyncListCalls);
                return new List<SkillRecord>(collection: _records.Values);
            }

            public void Delete(string id)
            {
                _records.Remove(key: id ?? "");
            }

            public Task<SkillRecord> LoadAsync(string id, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TryLoad(id: id, record: out SkillRecord record);
                return Task.FromResult(result: record == null
                    ? null
                    : new SkillRecord(id: record.Id, description: record.Description, instructions: record.Instructions,
                        toolNames: record.ToolNames, version: record.Version, sections: record.Sections));
            }

            public async Task<IReadOnlyList<SkillRecord>> ListAsync(
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(location: ref ListAsyncCalls);
                _listEntered.TrySetResult(result: true);
                OnListEntered?.Invoke();
                if (_listFailure != null) throw _listFailure;

                if (GateListAsync)
                    await AwaitGateAsync(cancellationToken: cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);

                cancellationToken.ThrowIfCancellationRequested();
                return new List<SkillRecord>(collection: _records.Values);
            }

            public Task<TResult> MutateAndPublishAsync<TResult>(string id,
                Func<SkillRecord, SkillStoreMutation<TResult>> prepare,
                Func<TResult, CancellationToken, Task> publish, ILlmAsyncMarshaler callbackContext,
                CancellationToken cancellationToken = default)
            {
                return _async.MutateAndPublishAsync(id: id, prepare: prepare, publish: publish,
                    callbackContext: callbackContext,
                    cancellationToken: cancellationToken);
            }

            private async Task AwaitGateAsync(CancellationToken cancellationToken)
            {
                if (_listGate.Task.IsCompleted)
                {
                    await _listGate.Task.ConfigureAwait(continueOnCapturedContext: false);
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                TaskCompletionSource<bool> canceled =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(
                           state => ((TaskCompletionSource<bool>)state).TrySetResult(result: true),
                           state: canceled, useSynchronizationContext: false))
                {
                    await Task.WhenAny(_listGate.Task, canceled.Task).ConfigureAwait(continueOnCapturedContext: false);
                    cancellationToken.ThrowIfCancellationRequested();
                    await _listGate.Task.ConfigureAwait(continueOnCapturedContext: false);
                }
            }
        }
    }
}
