using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class LlmCompactionPerRoleEditModeTests
    {
        private sealed class TestAuthority : IAuthorityHost
        {
            public bool CanRunAiTasks => true;
            public bool IsServer => true;
            public bool IsClient => true;
        }

        private sealed class FlatTokenEstimator : ITokenEstimator
        {
            private readonly int _n;

            public FlatTokenEstimator(int n)
            {
                _n = Math.Max(val1: 1, val2: n);
            }

            public int EstimateText(string text)
            {
                return _n;
            }
        }

        private sealed class FixedHistoryBudgetPolicy : IContextBudgetPolicy
        {
            private readonly int _historyBudget;

            public FixedHistoryBudgetPolicy(int historyBudget)
            {
                _historyBudget = Math.Max(val1: 1, val2: historyBudget);
            }

            public ContextBudget Compute(ContextBudgetRequest request, ITokenEstimator estimator)
            {
                return new ContextBudget(maxContextTokens: 8192, reservedForCompletion: 256,
                    estimatedFixedPromptTokens: 50, historyTokenBudget: _historyBudget, reservedSlackTokens: 0);
            }
        }

        /// <summary>Counts the summarizing requests of compactions apart from the turns' own requests.</summary>
        private sealed class SplitCountingLlm : ILlmClient
        {
            private readonly ILlmClient _inner;
            public int CompactionCompletes { get; private set; }

            public SplitCountingLlm(ILlmClient inner)
            {
                _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
            }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
                _inner.SetTools(tools: tools);
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                if ((request.TraceId ?? "").EndsWith(value: ":compact", comparisonType: StringComparison.Ordinal))
                {
                    CompactionCompletes++;
                    return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "rollup-text" });
                }

                return _inner.CompleteAsync(request: request, cancellationToken: cancellationToken);
            }
        }

        private sealed class TestMemoryStore : IAgentMemoryStore
        {
            public List<ChatMessage> FakeHistory { get; } = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
            }

            public void Clear(string roleId)
            {
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                if (maxMessages > 0 && FakeHistory.Count > maxMessages)
                {
                    int skip = FakeHistory.Count - maxMessages;
                    return FakeHistory.GetRange(index: skip, count: maxMessages).ToArray();
                }

                return FakeHistory.ToArray();
            }
        }

        private sealed class CapturingContextManager : IConversationContextManager
        {
            public int BuildCalls { get; private set; }
            public ConversationContextBuildArgs LastBuildArgs { get; private set; }
            public AgentMemoryPolicy.RoleMemoryConfig LastRoleConfig { get; private set; }

            public ConversationContextSnapshot BuildSnapshot(
                string roleId,
                ChatMessage[] history,
                AgentMemoryPolicy.RoleMemoryConfig roleConfig,
                ConversationContextBuildArgs buildArgs = null)
            {
                BuildCalls++;
                LastRoleConfig = roleConfig;
                LastBuildArgs = buildArgs;
                return new ConversationContextSnapshot
                {
                    RecentMessages = history ?? Array.Empty<ChatMessage>()
                };
            }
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

        private sealed class NullSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = "";
                return true;
            }
        }

        private sealed class NullUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = "{hint}";
                return true;
            }
        }

        private sealed class StubCoreSettingsWithCompaction : ICoreAISettings
        {
            public int MaxLuaRepairRetries => 1;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 60f;
            public int MaxLlmRequestRetries => 1;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public int ContextWindowTokens => 8192;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.1f;
            public int MaxToolCallRetries => 2;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableStreaming => false;
            public float ConversationCompactionTriggerRatio { get; set; } = 0.8f;
        }

        private static AgentMemoryPolicy MakePolicyForRole(string roleId, bool chatHistory = true)
        {
            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: roleId);
            policy.SetToolsForRole(roleId: roleId, tools: Array.Empty<ILlmTool>());
            if (chatHistory)
                policy.ConfigureChatHistory(roleId: roleId, enabled: true, tokens: 8192, persist: false,
                    maxChatHistoryMessages: 50);

            return policy;
        }

        private static void SeedHistory(TestMemoryStore mem, int count)
        {
            for (int i = 0; i < count; i++)
                mem.FakeHistory.Add(item: new ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = $"m{i}-".PadRight(totalWidth: 40, paddingChar: 'x')
                });
        }

        [Test]
        public void AgentMemoryPolicy_Agent_CompactsLikeEveryRole_ByDefault()
        {
            AgentMemoryPolicy policy = new();
            Assert.IsTrue(condition: policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.Agent)
                .UseLlmContextCompaction, message: "The window is only the fallback; the Agent compacts.");
        }

        [Test]
        public void AgentMemoryPolicy_Creator_EnablesLlmCompaction_ByDefault()
        {
            AgentMemoryPolicy policy = new();
            Assert.IsTrue(condition: policy.GetRoleConfig(roleId: ExampleAgentRoleIds.Creator).UseLlmContextCompaction);
        }

        [Test]
        public void AgentBuilder_WithLlmContextCompaction_False_WrittenToPolicy()
        {
            AgentMemoryPolicy policy = new();
            new AgentBuilder(roleId: "CustomNoSmart")
                .WithSystemPrompt(prompt: "x")
                .WithChatHistory(contextWindowTokens: 4096)
                .WithLlmContextCompaction(enabled: false)
                .Build()
                .ApplyToPolicy(policy: policy);

            Assert.IsFalse(condition: policy.GetRoleConfig(roleId: "CustomNoSmart").UseLlmContextCompaction);
        }

        [Test]
        public async Task Orchestrator_PerRole_UseLlmContextCompaction_OffOnOff_AppliesFromTheNextTurn()
        {
            const string role = "smart_role_compact";
            AgentMemoryPolicy policy = MakePolicyForRole(roleId: role);
            policy.ConfigureChatHistory(roleId: role, enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 4);
            StubCoreSettingsWithCompaction settings = new();
            SplitCountingLlm counting = new(inner: new StubLlmClient());
            InMemoryConversationSummaryStore summaryStore = new();

            async Task<int> TurnAsync(bool compacts)
            {
                policy.ConfigureLlmContextCompaction(roleId: role, enabled: compacts);
                TestMemoryStore memory = new();
                SeedHistory(mem: memory, count: 8);
                summaryStore.ClearSummary(roleId: role);
                AiOrchestrator orchestrator = new(
                    authority: new TestAuthority(), llm: counting, commandSink: new TestSink(),
                    telemetry: new TestTelemetry(),
                    promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                        luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                    memoryStore: memory, memoryPolicy: policy, structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                    metrics: new NullAiOrchestrationMetrics(), settings: settings,
                    actorIdentityProvider: new LocalActorIdentityProvider(actorId: "compaction-role-test"),
                    contextManager: new CheckpointConversationContextManager(summaryStore: summaryStore,
                        tokenEstimator: new FlatTokenEstimator(n: 10)),
                    traceSink: null, contextBudgetPolicy: new FixedHistoryBudgetPolicy(historyBudget: 25));
                int before = counting.CompactionCompletes;
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = role, Hint = "hi" });
                return counting.CompactionCompletes - before;
            }

            Assert.AreEqual(expected: 0, actual: await TurnAsync(compacts: false),
                message: "Off: eight messages over the role's limit of four take the fallback window, no summary.");
            StringAssert.Contains(expected: "u=", actual: summaryStore.LoadSummary(roleId: role),
                message: "The fallback window is anchored in the checkpoint.");
            Assert.AreEqual(expected: 1, actual: await TurnAsync(compacts: true),
                message: "On at runtime: the next turn writes one summary.");
            StringAssert.StartsWith(expected: "rollup-text", actual: summaryStore.LoadSummary(roleId: role));
            Assert.AreEqual(expected: 0, actual: await TurnAsync(compacts: false),
                message: "Off again: the next turn takes the fallback.");
        }

        [Test]
        public async Task Orchestrator_PerRole_CompactionTriggerRatio_OverridesGlobalRatio()
        {
            const string globalRole = "global_threshold_role";
            const string overrideRole = "override_threshold_role";
            StubCoreSettingsWithCompaction settings = new() { ConversationCompactionTriggerRatio = 0.8f };

            TestMemoryStore globalMem = new();
            SeedHistory(mem: globalMem, count: 2);
            CapturingContextManager globalCtxMgr = new();
            AgentMemoryPolicy globalPolicy = MakePolicyForRole(roleId: globalRole);
            AiOrchestrator globalOrchestrator = new(
                authority: new TestAuthority(),
                llm: new StubLlmClient(),
                commandSink: new TestSink(),
                telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: globalPolicy, settings: settings),
                memoryStore: globalMem,
                memoryPolicy: globalPolicy,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "compaction-global-test"),
                contextManager: globalCtxMgr,
                traceSink: null,
                contextBudgetPolicy: new FixedHistoryBudgetPolicy(historyBudget: 25));

            await globalOrchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = globalRole, Hint = "hi" })
                .ConfigureAwait(continueOnCapturedContext: false);
            Assert.AreEqual(expected: 1, actual: globalCtxMgr.BuildCalls);
            Assert.IsNotNull(anObject: globalCtxMgr.LastBuildArgs);
            Assert.AreEqual(
                expected: 0.8f,
                actual: globalCtxMgr.LastBuildArgs.CompactionTriggerRatio,
                message: "Global ratio should be used when the role has no override.");
            Assert.IsNull(anObject: globalCtxMgr.LastRoleConfig.CompactionTriggerRatio);

            TestMemoryStore overrideMem = new();
            SeedHistory(mem: overrideMem, count: 2);
            CapturingContextManager overrideCtxMgr = new();
            AgentMemoryPolicy overridePolicy = MakePolicyForRole(roleId: overrideRole);
            overridePolicy.SetCompactionTriggerRatio(roleId: overrideRole, ratio: 1f);
            AiOrchestrator overrideOrchestrator = new(
                authority: new TestAuthority(),
                llm: new StubLlmClient(),
                commandSink: new TestSink(),
                telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new NullSys(), userTemplates: new NullUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: overridePolicy,
                    settings: settings),
                memoryStore: overrideMem,
                memoryPolicy: overridePolicy,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "compaction-override-test"),
                contextManager: overrideCtxMgr,
                traceSink: null,
                contextBudgetPolicy: new FixedHistoryBudgetPolicy(historyBudget: 25));

            await overrideOrchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = overrideRole, Hint = "hi" })
                .ConfigureAwait(continueOnCapturedContext: false);
            Assert.AreEqual(
                expected: 1,
                actual: overrideCtxMgr.BuildCalls);
            Assert.IsNotNull(anObject: overrideCtxMgr.LastBuildArgs);
            Assert.AreEqual(
                expected: 1f,
                actual: overrideCtxMgr.LastBuildArgs.CompactionTriggerRatio,
                message: "Per-role ratio should override the global ratio for this request.");
            Assert.AreEqual(expected: 1f, actual: overrideCtxMgr.LastRoleConfig.CompactionTriggerRatio);
        }
    }
}
