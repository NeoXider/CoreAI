using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Play Mode mirror of compaction per-role gates (runs under Unity lifecycle; uses stub LLM only).
    /// </summary>
    public sealed class LlmCompactionPerRolePlayModeTests
    {
        private sealed class FlatTok : ITokenEstimator
        {
            private readonly int _n;

            public FlatTok(int n)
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
            private readonly int _h;

            public FixedHistoryBudgetPolicy(int h)
            {
                _h = Math.Max(val1: 1, val2: h);
            }

            public ContextBudget Compute(ContextBudgetRequest req, ITokenEstimator e)
            {
                return new ContextBudget(maxContextTokens: 8192, reservedForCompletion: 256,
                    estimatedFixedPromptTokens: 50, historyTokenBudget: _h, reservedSlackTokens: 0);
            }
        }

        private sealed class SplitCountingLlm : ILlmClient
        {
            private readonly ILlmClient _inner;

            public int CompactionCompletes;

            /// <summary>The last summarizing request of a compaction (its trace id ends with <c>:compact</c>).</summary>
            public LlmCompletionRequest LastCompactionRequest { get; private set; }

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
                System.Threading.CancellationToken ct = default)
            {
                if ((request.TraceId ?? "").EndsWith(value: ":compact", comparisonType: StringComparison.Ordinal))
                {
                    CompactionCompletes++;
                    LastCompactionRequest = request;
                    return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "rollup" });
                }

                return _inner.CompleteAsync(request: request, cancellationToken: ct);
            }
        }

        private sealed class CaptureLlm : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                System.Threading.CancellationToken ct = default)
            {
                LastRequest = request;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }
        }

        private sealed class Mem : IAgentMemoryStore
        {
            public readonly List<ChatMessage> Rows = new();
            public readonly List<(string Role, string Content, bool Persist)> Appended = new();

            public bool TryLoad(string roleId, out AgentMemoryState s)
            {
                s = null;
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
                Appended.Add(item: (role, content, persistToDisk));
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return maxMessages > 0 && Rows.Count > maxMessages
                    ? Rows.GetRange(index: Rows.Count - maxMessages, count: maxMessages).ToArray()
                    : Rows.ToArray();
            }
        }

        private sealed class Sink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand c)
            {
            }
        }

        private sealed class Telemetry : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        private sealed class PromptSys : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = "";
                return true;
            }
        }

        private sealed class PromptUsr : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string t)
            {
                t = "{hint}";
                return true;
            }
        }

        private sealed class StubSet : ICoreAISettings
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
        }

        private static AgentMemoryPolicy MakePolicy(string roleId)
        {
            AgentMemoryPolicy p = new();
            p.DisableMemoryTool(roleId: roleId);
            p.SetToolsForRole(roleId: roleId, tools: Array.Empty<ILlmTool>());
            p.ConfigureChatHistory(roleId: roleId, enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 50);
            return p;
        }

        private static void Seed(Mem mem, int count)
        {
            for (int i = 0; i < count; i++)
                mem.Rows.Add(item: new ChatMessage
                {
                    Role = i % 2 == 0 ? "user" : "assistant",
                    Content = $"{i}: ".PadRight(totalWidth: 36, paddingChar: '-')
                });
        }

        [UnityTest]
        public IEnumerator Orchestrator_PlayMode_ChatSource_EnablesAgentShortTermHistory()
        {
            StubSet settings = new();
            CaptureLlm llm = new();
            Mem mem = new();
            mem.Rows.Add(item: new ChatMessage
            {
                Role = "user",
                Content = "{\"hint\":\"отвечай на русском\",\"ai_task_source\":\"Chat\"}"
            });
            mem.Rows.Add(item: new ChatMessage
            {
                Role = "assistant",
                Content = "Понял, буду отвечать на русском языке."
            });

            AgentMemoryPolicy policy = new();
            policy.DisableMemoryTool(roleId: BuiltInAgentRoleIds.Agent);
            policy.SetToolsForRole(roleId: BuiltInAgentRoleIds.Agent, tools: Array.Empty<ILlmTool>());
            AiOrchestrator orchestrator = new(
                authority: new SoloAuthorityHost(),
                llm: llm,
                commandSink: new Sink(),
                telemetry: new Telemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new PromptSys(), userTemplates: new PromptUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy, settings: settings),
                memoryStore: mem,
                memoryPolicy: policy,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "compaction-history-test"));

            Task task = orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "какие моды есть",
                SourceTag = "Chat"
            });
            yield return PlayModeTestAwait.WaitTask(task: task, timeoutSeconds: 60f,
                operationName: "agent chat history");

            Assert.IsNotNull(anObject: llm.LastRequest?.ChatHistory);
            Assert.AreEqual(expected: 2, actual: llm.LastRequest.ChatHistory.Count);
            StringAssert.Contains(expected: "отвечай на русском", actual: llm.LastRequest.ChatHistory[index: 0].Text);
            Assert.AreEqual(expected: 2, actual: mem.Appended.Count);
            // WHY persisted: the Agent's chat session is kept between starts by default since the universal agent.
            Assert.IsTrue(condition: mem.Appended[index: 0].Persist);
            Assert.IsTrue(condition: mem.Appended[index: 1].Persist);
        }

        [UnityTest]
        public IEnumerator Orchestrator_PlayMode_PerRole_CompactionGate()
        {
            const string smartRole = "pm_smart_compact";
            StubSet settings = new();
            ITokenEstimator compactEst = new FlatTok(n: 10);

            StubLlmClient stubMain = new();
            SplitCountingLlm counting1 = new(inner: stubMain);
            Mem mem1 = new();
            Seed(mem: mem1, count: 9);
            AgentMemoryPolicy policy1 = MakePolicy(roleId: smartRole);
            // WHY a limit of four: nine stored messages are over it, so the turn compacts before it is sent.
            policy1.ConfigureChatHistory(roleId: smartRole, enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 4);
            AiOrchestrator o1 = new(
                authority: new SoloAuthorityHost(),
                llm: counting1,
                commandSink: new Sink(),
                telemetry: new Telemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new PromptSys(), userTemplates: new PromptUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy1, settings: settings),
                memoryStore: mem1,
                memoryPolicy: policy1,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "compaction-smart-playmode-test"),
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new InMemoryConversationSummaryStore(), tokenEstimator: compactEst),
                traceSink: null,
                contextBudgetPolicy: new FixedHistoryBudgetPolicy(h: 28));

            Task t1 = o1.RunTaskAsync(task: new AiTaskRequest { RoleId = smartRole, Hint = "playmode" });
            yield return PlayModeTestAwait.WaitTask(task: t1, timeoutSeconds: 120f,
                operationName: "smart role compaction");

            Assert.AreEqual(expected: 1, actual: counting1.CompactionCompletes,
                message: "One summarizing request for a role that compacts.");
            Assert.IsNotNull(anObject: counting1.LastCompactionRequest);
            Assert.AreEqual(expected: smartRole, actual: counting1.LastCompactionRequest.AgentRoleId,
                message: "The summary goes through the session's own route, so it reads the conversation's cache.");
            Assert.IsNotNull(anObject: counting1.LastCompactionRequest.ChatHistory,
                message: "The summarizing request repeats the conversation's own prefix.");
            Assert.AreEqual(expected: LlmToolChoiceMode.None, actual: counting1.LastCompactionRequest.ForcedToolMode);
            StringAssert.StartsWith(expected: "COMPACTION REQUEST",
                actual: counting1.LastCompactionRequest.UserPayload.TrimStart());

            StubLlmClient stub2 = new();
            SplitCountingLlm counting2 = new(inner: stub2);
            Mem mem2 = new();
            Seed(mem: mem2, count: 9);
            string prog = BuiltInAgentRoleIds.Agent;
            AgentMemoryPolicy policy2 = MakePolicy(roleId: prog);
            policy2.ConfigureChatHistory(roleId: prog, enabled: true, tokens: 8192, persist: false,
                maxChatHistoryMessages: 4);
            policy2.ConfigureLlmContextCompaction(roleId: prog, enabled: false);
            AiOrchestrator o2 = new(
                authority: new SoloAuthorityHost(),
                llm: counting2,
                commandSink: new Sink(),
                telemetry: new Telemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new PromptSys(), userTemplates: new PromptUsr(),
                    luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy2, settings: settings),
                memoryStore: mem2,
                memoryPolicy: policy2,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "compaction-agent-playmode-test"),
                contextManager: new CheckpointConversationContextManager(
                    summaryStore: new InMemoryConversationSummaryStore(), tokenEstimator: compactEst),
                traceSink: null,
                contextBudgetPolicy: new FixedHistoryBudgetPolicy(h: 28));

            Task t2 = o2.RunTaskAsync(task: new AiTaskRequest { RoleId = prog, Hint = "playmode" });
            yield return PlayModeTestAwait.WaitTask(task: t2, timeoutSeconds: 120f,
                operationName: "role without automatic compaction");

            Assert.AreEqual(expected: 0, actual: counting2.CompactionCompletes,
                message: "A role that opted out of automatic compaction takes the fallback window instead.");
        }
    }
}
