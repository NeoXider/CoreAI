using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using ChatRole = Microsoft.Extensions.AI.ChatRole;

namespace CoreAI.Tests.EditMode
{
    public sealed class PromptCacheLayeringEditModeTests
    {
        private const string RoleId = "Teacher";

        [Test]
        public async Task DifferentStudentContexts_KeepSharedPrefixByteIdentical_AndUseOrderedSystemTail()
        {
            CapturingLlmClient firstLlm = new();
            CapturingLlmClient secondLlm = new();
            AgentMemoryPolicy firstPolicy = BuildPolicy();
            AgentMemoryPolicy secondPolicy = BuildPolicy();

            AiOrchestrator first = BuildOrchestrator(
                llm: firstLlm,
                policy: firstPolicy,
                memoryStore: new TestMemoryStore(
                    memory: "Student A remembers fractions.",
                    new ChatMessage(role: "user", content: "Student A earlier question."),
                    new ChatMessage(role: "assistant", content: "Student A earlier answer.")));
            AiOrchestrator second = BuildOrchestrator(
                llm: secondLlm,
                policy: secondPolicy,
                memoryStore: new TestMemoryStore(
                    memory: "Student B remembers geometry.",
                    new ChatMessage(role: "user", content: "Student B earlier question."),
                    new ChatMessage(role: "assistant", content: "Student B earlier answer.")));

            await first.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = RoleId,
                RequestSystemInstructions = "Adapt explanations for Student A.",
                Hint = "Explain fractions.",
                SourceTag = "world-a",
                AllowedToolNames = new[] { "tool_alpha" },
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = "tool_alpha",
                MaxOutputTokens = 111,
                MaxToolCallRoundtrips = 3
            });
            await second.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = RoleId,
                RequestSystemInstructions = "Adapt explanations for Student B.",
                Hint = "Explain geometry.",
                SourceTag = "world-b",
                AllowedToolNames = new[] { "tool_beta" },
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = "tool_beta",
                MaxOutputTokens = 222,
                MaxToolCallRoundtrips = 7
            });

            LlmCompletionRequest firstRequest = firstLlm.LastRequest;
            LlmCompletionRequest secondRequest = secondLlm.LastRequest;
            Assert.IsNotNull(anObject: firstRequest);
            Assert.IsNotNull(anObject: secondRequest);
            Assert.AreEqual(expected: firstRequest.SystemPrompt, actual: secondRequest.SystemPrompt,
                message: "Per-student state or request tool filtering changed the provider-cache prefix.");
            StringAssert.Contains(expected: "Universal shared rules.", actual: firstRequest.SystemPrompt);
            StringAssert.Contains(expected: "Stable teacher role instructions.", actual: firstRequest.SystemPrompt);
            StringAssert.Contains(expected: "Role tool definitions:", actual: firstRequest.SystemPrompt);
            StringAssert.Contains(expected: "tool_alpha", actual: firstRequest.SystemPrompt);
            StringAssert.Contains(expected: "alpha_field", actual: firstRequest.SystemPrompt);
            StringAssert.Contains(expected: "tool_beta", actual: firstRequest.SystemPrompt);
            StringAssert.Contains(expected: "beta_field", actual: firstRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Student A", actual: firstRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Student B", actual: firstRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "world-a", actual: firstRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "world-b", actual: firstRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Student A earlier question.", actual: firstRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Student B earlier question.", actual: firstRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "## Tool Availability (current request)",
                actual: firstRequest.SystemPrompt);

            AssertOrderedTail(
                request: firstRequest,
                requestInstructions: "Adapt explanations for Student A.",
                memory: "Student A remembers fractions.",
                availableTool: "tool_alpha",
                unavailableTool: "tool_beta",
                worldState: "world-a");
            AssertOrderedTail(
                request: secondRequest,
                requestInstructions: "Adapt explanations for Student B.",
                memory: "Student B remembers geometry.",
                availableTool: "tool_beta",
                unavailableTool: "tool_alpha",
                worldState: "world-b");

            CollectionAssert.AreEqual(expected: new[] { "tool_alpha" },
                actual: firstRequest.Tools.Select(tool => tool.Name));
            CollectionAssert.AreEqual(expected: new[] { "tool_beta" },
                actual: secondRequest.Tools.Select(tool => tool.Name));
            StringAssert.Contains(expected: "Student A earlier question.",
                actual: firstRequest.ChatHistory[index: 0].Text);
            StringAssert.Contains(expected: "Student B earlier question.",
                actual: secondRequest.ChatHistory[index: 0].Text);
            Assert.AreEqual(expected: 111, actual: firstRequest.MaxOutputTokens);
            Assert.AreEqual(expected: 222, actual: secondRequest.MaxOutputTokens);
            Assert.AreEqual(expected: 3, actual: firstRequest.MaxToolCallRoundtrips);
            Assert.AreEqual(expected: 7, actual: secondRequest.MaxToolCallRoundtrips);
        }

        [Test]
        public async Task NativeBackend_OmitsTextualToolDefinitions_ButFiltersNativeRequestTools()
        {
            CapturingLlmClient llm = new() { SupportsNativeToolCalling = true };
            AgentMemoryPolicy policy = BuildPolicy();
            AiOrchestrator orchestrator = BuildOrchestrator(
                llm: llm,
                policy: policy,
                memoryStore: new TestMemoryStore(memory: "Student C remembers equations."));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = RoleId,
                RequestSystemInstructions = "Use the current lesson pace.",
                Hint = "Solve an equation.",
                SourceTag = "world-c",
                AllowedToolNames = new[] { "tool_beta" },
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = "tool_beta"
            });

            // Native endpoint: the tool definitions (names AND schemas) travel in the provider's tool
            // list, generated from the delegate signature. The stable prefix carries the calling rules
            // only — a second hand-written schema in it diverged from the native one and doubled the
            // tokens. The prefix stays byte-stable: it depends on the role and the channel, not on the
            // per-request filter below.
            StringAssert.Contains(expected: "## Tool Contract", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Role tool definitions:", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "alpha_field", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "beta_field", actual: llm.LastRequest.SystemPrompt);
            CollectionAssert.AreEqual(expected: new[] { "tool_beta" },
                actual: llm.LastRequest.Tools.Select(tool => tool.Name));
            AssertOrderedTail(
                request: llm.LastRequest,
                requestInstructions: "Use the current lesson pace.",
                memory: "Student C remembers equations.",
                availableTool: "tool_beta",
                unavailableTool: "tool_alpha",
                worldState: "world-c");
        }

        [Test]
        public async Task LegacySystemPrompt_StillReplacesRoleBase_WhileRequestInstructionsStayInTail()
        {
            CapturingLlmClient llm = new();
            AgentMemoryPolicy policy = BuildPolicy();
            AiOrchestrator orchestrator =
                BuildOrchestrator(llm: llm, policy: policy, memoryStore: new TestMemoryStore(memory: ""));

            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = RoleId,
                SystemPrompt = "Legacy request role override.",
                RequestSystemInstructions = "Current student guidance.",
                Hint = "Explain fractions."
            });

            StringAssert.Contains(expected: "Universal shared rules.", actual: llm.LastRequest.SystemPrompt);
            StringAssert.Contains(expected: "Legacy request role override.", actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Stable teacher role instructions.",
                actual: llm.LastRequest.SystemPrompt);
            StringAssert.DoesNotContain(expected: "Current student guidance.", actual: llm.LastRequest.SystemPrompt);
            Assert.IsTrue(condition: llm.LastRequest.ChatHistory.Any(message =>
                message.Role == ChatRole.System &&
                (message.Text ?? "").Contains(value: "Current student guidance.",
                    comparisonType: StringComparison.Ordinal)));
        }

        [Test]
        public void StableRoleToolContract_PreservesLargeCanonicalJsonSchemaWithoutTruncation()
        {
            JObject propertiesAscending = new();
            JObject propertiesDescending = new();
            for (int i = 0; i < 48; i++)
            {
                string name = "property_" + i.ToString(format: "D2");
                propertiesAscending.Add(propertyName: name, value: new JObject
                {
                    [propertyName: "type"] = "string",
                    [propertyName: "description"] = new string(c: (char)('a' + i % 26), count: 24)
                });
            }

            foreach (JProperty property in propertiesAscending.Properties().Reverse())
                propertiesDescending.Add(propertyName: property.Name, value: property.Value.DeepClone());

            JObject firstSchema = new()
            {
                [propertyName: "type"] = "object",
                [propertyName: "required"] = new JArray(content: "property_47"),
                [propertyName: "properties"] = propertiesAscending
            };
            JObject secondSchema = new()
            {
                [propertyName: "properties"] = propertiesDescending,
                [propertyName: "required"] = new JArray(content: "property_47"),
                [propertyName: "type"] = "object"
            };
            TestSettings settings = new();

            string first = AiToolContractPromptFormatter.AppendStableRoleToolContract(
                system: "stable",
                roleTools: new ILlmTool[] { new StubTool(name: "large_tool", schema: firstSchema.ToString()) },
                settings: settings);
            string second = AiToolContractPromptFormatter.AppendStableRoleToolContract(
                system: "stable",
                roleTools: new ILlmTool[] { new StubTool(name: "large_tool", schema: secondSchema.ToString()) },
                settings: settings);

            string firstJson = ExtractSchemaJson(contract: first);
            string secondJson = ExtractSchemaJson(contract: second);
            Assert.Greater(arg1: firstJson.Length, arg2: 800,
                message: "Fixture must cross the former truncation boundary.");
            Assert.AreEqual(expected: firstJson, actual: secondJson,
                message: "Object key order must not change shared-prefix bytes.");
            JObject parsed = JObject.Parse(json: firstJson);
            Assert.AreEqual(expected: "property_47",
                actual: parsed[propertyName: "required"]?[0]?.Value<string>());
            Assert.AreEqual(expected: "string",
                actual: parsed[propertyName: "properties"]?["property_47"]?["type"]?.Value<string>());
        }

        private static string ExtractSchemaJson(string contract)
        {
            const string marker = "  schema: ";
            int start = contract.IndexOf(value: marker, comparisonType: StringComparison.Ordinal);
            Assert.GreaterOrEqual(arg1: start, arg2: 0);
            start += marker.Length;
            int end = contract.IndexOf(value: '\n', startIndex: start);
            return (end < 0
                ? contract.Substring(startIndex: start)
                : contract.Substring(startIndex: start, length: end - start)).TrimEnd(trimChar: '\r');
        }

        private static void AssertOrderedTail(
            LlmCompletionRequest request,
            string requestInstructions,
            string memory,
            string availableTool,
            string unavailableTool,
            string worldState)
        {
            Assert.IsNotNull(anObject: request.ChatHistory);
            Assert.GreaterOrEqual(arg1: request.ChatHistory.Count, arg2: 4);
            Microsoft.Extensions.AI.ChatMessage[] tail = request.ChatHistory
                .Skip(count: request.ChatHistory.Count - 4)
                .ToArray();
            Assert.IsTrue(condition: tail.All(message => message.Role == ChatRole.System));

            StringAssert.StartsWith(expected: "## Request System Instructions", actual: tail[0].Text);
            StringAssert.Contains(expected: requestInstructions, actual: tail[0].Text);
            StringAssert.StartsWith(expected: "## Memory", actual: tail[1].Text);
            StringAssert.Contains(expected: memory, actual: tail[1].Text);
            StringAssert.StartsWith(expected: "## Tool Availability (current request)", actual: tail[2].Text);
            StringAssert.Contains(expected: "Available tools:", actual: tail[2].Text);
            StringAssert.Contains(expected: "- " + availableTool, actual: tail[2].Text);
            StringAssert.Contains(expected: "Required tool: '" + availableTool + "'.", actual: tail[2].Text);
            StringAssert.DoesNotContain(expected: "- " + unavailableTool, actual: tail[2].Text);
            StringAssert.StartsWith(expected: "## World State", actual: tail[3].Text);
            StringAssert.Contains(expected: worldState, actual: tail[3].Text);
        }

        private static AgentMemoryPolicy BuildPolicy()
        {
            AgentMemoryPolicy policy = new();
            policy.SetToolsForRole(roleId: RoleId, tools: new ILlmTool[]
            {
                new StubTool(
                    name: "tool_beta",
                    schema: "{\"type\":\"object\",\"properties\":{\"beta_field\":{\"type\":\"string\"}}}"),
                new StubTool(
                    name: "tool_alpha",
                    schema: "{\"type\":\"object\",\"properties\":{\"alpha_field\":{\"type\":\"string\"}}}")
            });
            policy.SetRuntimeContextProvider(roleId: RoleId, provider: new StudentWorldContextProvider());
            return policy;
        }

        private static AiOrchestrator BuildOrchestrator(
            CapturingLlmClient llm,
            AgentMemoryPolicy policy,
            IAgentMemoryStore memoryStore)
        {
            TestSettings settings = new();
            return new AiOrchestrator(
                authority: new TestAuthority(),
                llm: llm,
                commandSink: new TestSink(),
                telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(
                    systemPrompts: new StaticSystemPromptProvider(),
                    userTemplates: new NullUserPromptProvider(),
                    luaScriptVersions: null,
                    dataOverlayVersions: null,
                    memoryPolicy: policy,
                    settings: settings),
                memoryStore: memoryStore,
                memoryPolicy: policy,
                structuredPolicy: null,
                metrics: null,
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "prompt-cache-test"));
        }

        private sealed class StubTool : ILlmTool
        {
            public StubTool(string name, string schema)
            {
                Name = name;
                ParametersSchema = schema;
            }

            public string Name { get; }
            public string Description => "Stable role tool.";
            public string ParametersSchema { get; }
            public bool AllowDuplicates => false;
        }

        private sealed class CapturingLlmClient : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }

            public bool SupportsNativeToolCalling { get; set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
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

        private sealed class StaticSystemPromptProvider : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = "Stable teacher role instructions.";
                return true;
            }
        }

        private sealed class NullUserPromptProvider : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }

        private sealed class StudentWorldContextProvider : IAgentRuntimeContextProvider
        {
            public string BuildContext(AiTaskRequest request, string roleId, string traceId)
            {
                return "current-world=" + request.SourceTag;
            }
        }

        private sealed class TestMemoryStore : IAgentMemoryStore
        {
            private readonly AgentMemoryState _state;
            private readonly ChatMessage[] _history;

            public TestMemoryStore(string memory, params ChatMessage[] history)
            {
                _state = new AgentMemoryState { Memory = memory };
                _history = history ?? Array.Empty<ChatMessage>();
            }

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = _state;
                return true;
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
                return _history;
            }
        }

        private sealed class TestSettings : ICoreAISettings
        {
            public float Temperature => 0.1f;
            public int ContextWindowTokens => 8192;
            public int MaxLlmRequestRetries => 1;
            public int MaxContextOverflowRetries => 3;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxToolCallRetries => 1;
            public bool AllowDuplicateToolCalls => false;
            public string UniversalSystemPromptPrefix => "Universal shared rules.";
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
            public bool EnableStreaming => false;
        }
    }
}
