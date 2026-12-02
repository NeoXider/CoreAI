using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class DeterministicToolContractEditModeTests
    {
        [Test]
        public async Task BuildRequest_SameToolsDifferentInsertionOrder_RendersCanonicalPrefix()
        {
            CapturingLlmClient firstLlm = new();
            CapturingLlmClient secondLlm = new();

            AgentMemoryPolicy firstPolicy = BuildPolicy(new StubTool(name: "z_tool"), new StubTool(name: "a_tool"));
            AgentMemoryPolicy secondPolicy = BuildPolicy(new StubTool(name: "a_tool"), new StubTool(name: "z_tool"));
            TestSettings firstSettings = new();
            TestSettings secondSettings = new();

            AiOrchestrator first = BuildOrchestrator(llm: firstLlm, policy: firstPolicy, settings: firstSettings);
            AiOrchestrator second = BuildOrchestrator(llm: secondLlm, policy: secondPolicy, settings: secondSettings);

            await first.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "same input" });
            await second.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "same input" });

            Assert.AreEqual(expected: firstLlm.LastRequest.SystemPrompt, actual: secondLlm.LastRequest.SystemPrompt);
            CollectionAssert.AreEqual(
                expected: new[] { "a_tool", "memory", "z_tool" },
                actual: AiToolOrder.Canonical(tools: firstLlm.LastRequest.Tools).Select(t => t.Name).ToArray());
            CollectionAssert.AreEqual(
                expected: AiToolOrder.Canonical(tools: firstLlm.LastRequest.Tools).Select(t => t.Name).ToArray(),
                actual: AiToolOrder.Canonical(tools: secondLlm.LastRequest.Tools).Select(t => t.Name).ToArray());
            AssertNoGuidOrTimestamp(value: firstLlm.LastRequest.SystemPrompt);
            AssertNoGuidOrTimestamp(value: secondLlm.LastRequest.SystemPrompt);
        }

        [Test]
        public void ToolOrder_PutsTheRolesToolsFirst_AndTheRequestsOwnAfterThem_EachByName_Idempotent()
        {
            ILlmTool[] tools =
            {
                new StubTool(name: "agent_start"), new StubTool(name: "z_tool"), new StubTool(name: "a_tool"),
                new StubTool(name: "agent_read")
            };
            string[] carried = { "agent_start", "agent_read" };

            IReadOnlyList<ILlmTool> ordered = AiToolOrder.Of(tools: tools, requestToolNames: carried);

            CollectionAssert.AreEqual(expected: new[] { "a_tool", "z_tool", "agent_read", "agent_start" },
                actual: ordered.Select(t => t.Name).ToArray(),
                message: "a per-request tool never sorts in between the role's tools, so it cannot move them");
            CollectionAssert.AreEqual(expected: ordered.Select(t => t.Name).ToArray(),
                actual: AiToolOrder.Of(tools: ordered, requestToolNames: carried).Select(t => t.Name).ToArray());
            CollectionAssert.AreEqual(expected: new[] { "a_tool", "agent_read", "agent_start", "z_tool" },
                actual: AiToolOrder.Canonical(tools: tools).Select(t => t.Name).ToArray(),
                message: "without request tools every tool is the role's");
        }

        [Test]
        public void AppendToolContract_CanonicalizesSchemaObjectKeysRecursively()
        {
            const string schemaA =
                "{\"type\":\"object\",\"required\":[\"b\",\"a\"],\"properties\":{\"b\":{\"type\":\"string\",\"description\":\"B\"},\"a\":{\"type\":\"number\",\"description\":\"A\"}}}";
            const string schemaB =
                "{\"properties\":{\"a\":{\"description\":\"A\",\"type\":\"number\"},\"b\":{\"description\":\"B\",\"type\":\"string\"}},\"required\":[\"b\",\"a\"],\"type\":\"object\"}";

            string first = AiToolContractPromptFormatter.AppendToolContract(
                system: "sys",
                tools: new[] { new StubTool(name: "same_tool", schema: schemaA) },
                task: new AiTaskRequest { RoleId = "Teacher" },
                settings: new TestSettings());
            string second = AiToolContractPromptFormatter.AppendToolContract(
                system: "sys",
                tools: new[] { new StubTool(name: "same_tool", schema: schemaB) },
                task: new AiTaskRequest { RoleId = "Teacher" },
                settings: new TestSettings());

            Assert.AreEqual(expected: first, actual: second);
            StringAssert.Contains(
                expected:
                "schema: {\"properties\":{\"a\":{\"description\":\"A\",\"type\":\"number\"},\"b\":{\"description\":\"B\",\"type\":\"string\"}},\"required\":[\"b\",\"a\"],\"type\":\"object\"}",
                actual: first);
        }

        [Test]
        public async Task BuildRequest_FixedInputs_ProduceIdenticalSystemPrefixWithoutGeneratedIds()
        {
            AgentMemoryPolicy policy = BuildPolicy(new StubTool(name: "z_tool"), new StubTool(name: "a_tool"));
            TestSettings settings = new();
            CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = BuildOrchestrator(llm: llm, policy: policy, settings: settings);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "same input" });
            string first = llm.LastRequest.SystemPrompt;

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Teacher", Hint = "same input" });
            string second = llm.LastRequest.SystemPrompt;

            Assert.AreEqual(expected: first, actual: second);
            AssertNoGuidOrTimestamp(value: first);
        }

        [Test]
        public void AppendToolContract_NativeToolCallingWithMemoryTool_IncludesMemoryImperative()
        {
            // Regression: the memory instruction used to live only on the text-shaped path, after the
            // native early-return, so native tool-calling roles (e.g. Creator) got no memory guidance and
            // ignored "remember the ..." tasks.
            string native = AiToolContractPromptFormatter.AppendToolContract(
                system: "sys",
                tools: new[] { new StubTool(name: "memory") },
                task: new AiTaskRequest { RoleId = "Creator" },
                settings: new TestSettings(),
                supportsNativeToolCalling: true);

            StringAssert.Contains(expected: "call the memory tool", actual: native,
                message:
                "Native tool-calling roles with the memory tool must receive the positive memory instruction.");
        }

        [Test]
        public void AppendToolContract_NativeToolCallingWithoutMemoryTool_OmitsMemoryImperative()
        {
            string native = AiToolContractPromptFormatter.AppendToolContract(
                system: "sys",
                tools: new[] { new StubTool(name: "world_command") },
                task: new AiTaskRequest { RoleId = "Creator" },
                settings: new TestSettings(),
                supportsNativeToolCalling: true);

            StringAssert.DoesNotContain(expected: "call the memory tool", actual: native,
                message: "Roles without the memory tool must not receive memory guidance.");
        }

        /// <summary>
        /// The availability list ends with "do not call any tool not listed", so a multi-function wrapper
        /// must be listed under the function names the provider is offered, not under its own name.
        /// </summary>
        [Test]
        public void BuildRequestToolAvailabilityMessage_MultiFunctionWrapper_ListsItsFunctionNames()
        {
            string message = AiToolContractPromptFormatter.BuildRequestToolAvailabilityMessage(
                requestTools: new ILlmTool[] { new StubTool(name: "greet"), new MultiFunctionStubTool() },
                task: new AiTaskRequest { RoleId = "Teacher" });

            StringAssert.Contains(expected: "Available tools:\n- camera_look\n- camera_list\n- greet\n",
                actual: message.Replace(oldValue: "\r\n", newValue: "\n"));
            StringAssert.DoesNotContain(expected: "- camera\n",
                actual: message.Replace(oldValue: "\r\n", newValue: "\n"));
        }

        /// <summary>
        /// WHY: the prompt formatter, every <c>ToolExecutionPolicy</c> and the request allowlist ask for a
        /// wrapper's names on each request, and every ask ran <c>AIFunctionFactory.Create</c> (reflection and
        /// schema generation) for every function. The names are built once per wrapper instance.
        /// </summary>
        [Test]
        public void GetCallableToolNames_Wrapper_BuildsItsFunctionsOncePerInstance()
        {
            CountingWrapperTool wrapper = new();
            ILlmTool[] tools = { new StubTool(name: "greet"), wrapper };
            for (int i = 0; i < 3; i++)
            {
                AiToolContractPromptFormatter.BuildRequestToolAvailabilityMessage(
                    requestTools: tools, task: new AiTaskRequest { RoleId = "Teacher" });
#if COREAI_LLM
                _ = new Infrastructure.Llm.ToolExecutionPolicy(logger: null, settings: new TestSettings(),
                    originalTools: tools, allowDuplicateToolCalls: false, roleId: "Teacher");
#endif
                SkillSetToolResolver.RestrictToAllowedFunctions(tool: wrapper, allowed: new[] { "camera_look" });
                CollectionAssert.AreEqual(expected: new[] { "camera_look", "camera_list" },
                    actual: SkillSetToolResolver.GetCallableToolNames(tool: wrapper));
            }

            Assert.AreEqual(expected: 1, actual: wrapper.Enumerations);

            CountingWrapperTool another = new();
            CollectionAssert.AreEqual(expected: new[] { "camera_look", "camera_list" },
                actual: SkillSetToolResolver.GetCallableToolNames(tool: another));
            Assert.AreEqual(expected: 1, actual: another.Enumerations, message: "The cache is per instance.");
        }

        [Test]
        public void GetCallableToolNames_FailedEnumeration_KeepsPartialNames_AndIsNotCached()
        {
            CountingWrapperTool wrapper = new() { FailuresLeft = 1 };

            CollectionAssert.AreEqual(expected: new[] { "camera_look" },
                actual: SkillSetToolResolver.GetCallableToolNames(tool: wrapper),
                message: "The functions built before the failure are still reported.");
            CollectionAssert.AreEqual(expected: new[] { "camera_look", "camera_list" },
                actual: SkillSetToolResolver.GetCallableToolNames(tool: wrapper),
                message: "A failed enumeration is not cached; the next ask builds the names again.");
            CollectionAssert.AreEqual(expected: new[] { "camera_look", "camera_list" },
                actual: SkillSetToolResolver.GetCallableToolNames(tool: wrapper));
            Assert.AreEqual(expected: 2, actual: wrapper.Enumerations, message: "The complete enumeration is cached.");
        }

        [Test]
        public void RestrictToAllowedFunctions_NarrowsOnlyWhenSomeFunctionsAreAllowed()
        {
            CountingWrapperTool wrapper = new() { TimeoutOverride = 4321 };

            Assert.IsNull(
                anObject: SkillSetToolResolver.RestrictToAllowedFunctions(tool: wrapper, allowed: new[] { "greet" }));
            Assert.AreSame(expected: wrapper,
                actual: SkillSetToolResolver.RestrictToAllowedFunctions(tool: wrapper,
                    allowed: new[] { "camera_list", "camera_look" }));

            ILlmTool narrowed =
                SkillSetToolResolver.RestrictToAllowedFunctions(tool: wrapper,
                    allowed: new[] { "camera_list", "greet" });

            Assert.IsNotNull(anObject: narrowed);
            Assert.AreNotSame(expected: wrapper, actual: narrowed);
            Assert.AreEqual(expected: "camera", actual: narrowed.Name);
            Assert.AreEqual(expected: wrapper.Description, actual: narrowed.Description);
            Assert.AreEqual(expected: 4321, actual: narrowed.ToolTimeoutMsOverride);
            Assert.IsTrue(condition: narrowed.EndsTurn);
            Assert.IsTrue(condition: narrowed.IsMutating);
            Assert.IsTrue(condition: narrowed.AllowDuplicates);
            CollectionAssert.AreEqual(expected: new[] { "camera_list" },
                actual: SkillSetToolResolver.GetCallableToolNames(tool: narrowed));
            CollectionAssert.AreEqual(expected: new[] { "camera_list" },
                actual: ((IAIFunctionsLlmTool)narrowed).CreateAIFunctions().Select(f => f.Name).ToArray());
            string message = AiToolContractPromptFormatter.BuildRequestToolAvailabilityMessage(
                    requestTools: new[] { narrowed }, task: new AiTaskRequest { RoleId = "Teacher" })
                .Replace(oldValue: "\r\n", newValue: "\n");
            StringAssert.Contains(expected: "Available tools:\n- camera_list\n", actual: message);
            StringAssert.DoesNotContain(expected: "camera_look", actual: message);
        }

        private static AgentMemoryPolicy BuildPolicy(params ILlmTool[] tools)
        {
            AgentMemoryPolicy policy = new();
            policy.SetToolsForRole(roleId: "Teacher", tools: tools);
            policy.SetRuntimeContextProvider(roleId: "Teacher", provider: new TraceEchoRuntimeContextProvider());
            return policy;
        }

        private static AiOrchestrator BuildOrchestrator(
            ILlmClient llm,
            AgentMemoryPolicy policy,
            TestSettings settings)
        {
            return new AiOrchestrator(
                authority: new TestAuthority(),
                llm: llm,
                commandSink: new TestSink(),
                telemetry: new TestTelemetry(),
                promptComposer: new AiPromptComposer(systemPrompts: new StaticSystemPromptProvider(),
                    userTemplates: new NullUserPromptProvider(), luaScriptVersions: null, dataOverlayVersions: null,
                    memoryPolicy: policy, settings: settings),
                memoryStore: new TestMemoryStore(),
                memoryPolicy: policy,
                structuredPolicy: null,
                metrics: null,
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "tool-contract-test"));
        }

        private static void AssertNoGuidOrTimestamp(string value)
        {
            Assert.IsFalse(condition: Regex.IsMatch(input: value ?? "", pattern: @"\b[0-9a-fA-F]{32}\b"),
                message: "Generated compact GUIDs must not appear in the frozen system prefix.");
            Assert.IsFalse(condition: Regex.IsMatch(input: value ?? "", pattern: @"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}"),
                message: "Timestamp-shaped values must not appear in the frozen system prefix.");
        }

        /// <summary>
        /// Regression: a tool description over 500 chars ended in a bare "..." in the tool contract and nothing was
        /// logged. The clip now names its count; because the marker depends only on the description, the cacheable
        /// prefix stays byte-identical from one turn to the next, and the cut is logged once, not every turn.
        /// </summary>
        [Test]
        public void AppendToolContract_LongDescription_ClippedWithCount_ByteIdenticalAcrossCalls_LoggedOnce()
        {
            TruncationMarker.ResetLogOnce();
            using ContractLogCapture log = new();
            string description = "Describes the tool. " + new string(c: 'd', count: 700);
            ILlmTool[] tools = { new DescribedTool(name: "verbose_tool", description: description) };

            string first = AiToolContractPromptFormatter.AppendToolContract(
                system: "sys", tools: tools, task: new AiTaskRequest { RoleId = "Teacher" },
                settings: new TestSettings());
            string second = AiToolContractPromptFormatter.AppendToolContract(
                system: "sys", tools: tools, task: new AiTaskRequest { RoleId = "Teacher" },
                settings: new TestSettings());

            Assert.AreEqual(expected: System.Text.Encoding.UTF8.GetBytes(s: first),
                actual: System.Text.Encoding.UTF8.GetBytes(s: second),
                message: "the clipped contract must be byte-identical across turns, or the prompt cache breaks");
            int dropped = description.Length - AiToolContractPromptFormatter.ToolDescriptionMaxChars;
            StringAssert.Contains(
                expected: description.Substring(startIndex: 0,
                              length: AiToolContractPromptFormatter.ToolDescriptionMaxChars) + "…[+" + dropped +
                          " chars]",
                actual: first);
            string[] lines = log.Lines.Where(l => l.Contains(value: "Tool 'verbose_tool' description clipped"))
                .ToArray();
            Assert.AreEqual(expected: 1, actual: lines.Length,
                message: "one log line per description, not one per turn");
            StringAssert.Contains(expected: $"{description.Length} chars total -> 500 shown, {dropped} dropped",
                actual: lines[0]);
        }

        [Test]
        public void ClipToolDescription_ShortDescription_Unchanged_AndNotLogged()
        {
            TruncationMarker.ResetLogOnce();
            using ContractLogCapture log = new();

            Assert.AreEqual(expected: "short and sweet",
                actual: AiToolContractPromptFormatter.ClipToolDescription(toolName: "t",
                    description: "short\nand  sweet"));
            Assert.IsEmpty(collection: log.Lines);
        }

        [Test]
        public void VersioningFormatters_LongSnapshots_ClipInsideTheFence_WithCount_LoggedOncePerSnapshot()
        {
            TruncationMarker.ResetLogOnce();
            using ContractLogCapture log = new();
            string lua = "-- start\n" + new string(c: 'l', count: 7000);
            string data = "{\"k\":\"" + new string(c: 'j', count: 9000) + "\"}";
            LuaScriptVersionRecord luaRecord = new(scriptKey: "script_a", originalLua: lua, currentLua: lua,
                history: null);
            DataOverlayVersionRecord dataRecord = new(overlayKey: "overlay_a", originalPayload: data,
                currentPayload: data, history: null);

            string luaPrompt = LuaScriptVersionPromptFormatter.Format(scriptKey: "script_a", snapshot: luaRecord);
            string luaPromptAgain = LuaScriptVersionPromptFormatter.Format(scriptKey: "script_a", snapshot: luaRecord);
            string dataPrompt = DataOverlayVersionPromptFormatter.Format(overlayKey: "overlay_a", snapshot: dataRecord);
            string mutationPrompt = MutationStatePromptFormatter.Format(
                luaKey: "script_a", luaSnapshot: luaRecord, dataKeys: new[] { "overlay_a" },
                dataSnapshots: new[] { dataRecord });

            Assert.AreEqual(expected: luaPrompt, actual: luaPromptAgain);
            StringAssert.Contains(
                expected: lua.Substring(startIndex: 0, length: 6000) + "\n…[+" + (lua.Length - 6000) + " chars]\n```",
                actual: luaPrompt);
            StringAssert.Contains(
                expected: data.Substring(startIndex: 0, length: 8000) + "\n…[+" + (data.Length - 8000) + " chars]\n```",
                actual: dataPrompt);
            StringAssert.Contains(
                expected: lua.Substring(startIndex: 0, length: 5000) + "\n…[+" + (lua.Length - 5000) + " chars]\n```",
                actual: mutationPrompt);
            StringAssert.Contains(
                expected: data.Substring(startIndex: 0, length: 5000) + "\n…[+" + (data.Length - 5000) + " chars]\n```",
                actual: mutationPrompt);
            Assert.AreEqual(expected: 2,
                actual: log.Lines.Count(l => l.Contains(value: "[LuaScriptVersionPromptFormatter] 'script_a'")),
                message: "original and current each log once, and the second Format call adds nothing");
            StringAssert.Contains(expected: $"{lua.Length} chars total -> 6000 shown, {lua.Length - 6000} dropped",
                actual: log.Lines.First(l => l.Contains(value: "[LuaScriptVersionPromptFormatter]")));
            Assert.AreEqual(expected: 2,
                actual: log.Lines.Count(l => l.Contains(value: "[DataOverlayVersionPromptFormatter] 'overlay_a'")));
            Assert.AreEqual(expected: 4,
                actual: log.Lines.Count(l => l.Contains(value: "[MutationStatePromptFormatter]")));
        }

        private sealed class DescribedTool : ILlmTool
        {
            public DescribedTool(string name, string description)
            {
                Name = name;
                Description = description;
            }

            public string Name { get; }
            public string Description { get; }
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
        }

        /// <summary>Captures CoreAI log lines for one test and restores the previous log.</summary>
        private sealed class ContractLogCapture : ILog, IDisposable
        {
            private readonly ILog _previous = Log.Instance;

            public ContractLogCapture()
            {
                Log.Instance = this;
            }

            public List<string> Lines { get; } = new();

            public void Debug(string message, string tag = null)
            {
                Lines.Add(item: message);
            }

            public void Info(string message, string tag = null)
            {
                Lines.Add(item: message);
            }

            public void Warn(string message, string tag = null)
            {
                Lines.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
                Lines.Add(item: message);
            }

            public void Dispose()
            {
                Log.Instance = _previous;
            }
        }

        private sealed class StubTool : ILlmTool
        {
            public StubTool(string name, string schema = "{}")
            {
                Name = name;
                ParametersSchema = schema;
            }

            public string Name { get; }
            public string Description => "stub tool";
            public string ParametersSchema { get; }
            public bool AllowDuplicates => false;
        }

        private sealed class MultiFunctionStubTool : ILlmTool, IAIFunctionsLlmTool
        {
            public string Name => "camera";
            public string Description => "camera functions";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public IEnumerable<Microsoft.Extensions.AI.AIFunction> CreateAIFunctions()
            {
                yield return Microsoft.Extensions.AI.AIFunctionFactory.Create(method: (Func<string>)(() => "looked"),
                    options: new Microsoft.Extensions.AI.AIFunctionFactoryOptions { Name = "camera_look" });
                yield return Microsoft.Extensions.AI.AIFunctionFactory.Create(method: (Func<string>)(() => "listed"),
                    options: new Microsoft.Extensions.AI.AIFunctionFactoryOptions { Name = "camera_list" });
            }
        }

        /// <summary>
        /// A <c>camera</c> wrapper that counts how often its functions are built; while
        /// <see cref="FailuresLeft"/> is positive an enumeration throws after the first function.
        /// </summary>
        private sealed class CountingWrapperTool : ILlmTool, IAIFunctionsLlmTool
        {
            public int Enumerations;
            public int FailuresLeft;
            public int? TimeoutOverride;
            public string Name => "camera";
            public string Description => "camera functions";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;
            public int? ToolTimeoutMsOverride => TimeoutOverride;
            public bool EndsTurn => true;
            public bool IsMutating => true;

            public IEnumerable<Microsoft.Extensions.AI.AIFunction> CreateAIFunctions()
            {
                Enumerations++;
                yield return Microsoft.Extensions.AI.AIFunctionFactory.Create(method: (Func<string>)(() => "looked"),
                    options: new Microsoft.Extensions.AI.AIFunctionFactoryOptions { Name = "camera_look" });
                if (FailuresLeft > 0)
                {
                    FailuresLeft--;
                    throw new InvalidOperationException(message: "the second function cannot be built yet");
                }

                yield return Microsoft.Extensions.AI.AIFunctionFactory.Create(method: (Func<string>)(() => "listed"),
                    options: new Microsoft.Extensions.AI.AIFunctionFactoryOptions { Name = "camera_list" });
            }
        }

        private sealed class CapturingLlmClient : ILlmClient
        {
            public LlmCompletionRequest LastRequest { get; private set; }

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
                prompt = "Stable teacher prompt.";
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

        private sealed class TraceEchoRuntimeContextProvider : IAgentRuntimeContextProvider
        {
            public string BuildContext(AiTaskRequest request, string roleId, string traceId)
            {
                return "trace=" + traceId;
            }
        }

        private sealed class TestMemoryStore : IAgentMemoryStore
        {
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
                return Array.Empty<ChatMessage>();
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
    }
}
