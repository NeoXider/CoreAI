#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Exercises request-local discovery and disabled tools through the production MEAI client.</summary>
    public sealed class PrReviewToolBindingEditModeTests
    {
        [TestCase(arg1: false, arg2: false, arg3: "")]
        [TestCase(arg1: false, arg2: true, arg3: "")]
        [TestCase(arg1: true, arg2: false, arg3: "")]
        [TestCase(arg1: true, arg2: true, arg3: "")]
        [TestCase(arg1: false, arg2: false, arg3: "Teacher")]
        [TestCase(arg1: false, arg2: true, arg3: "Teacher")]
        [TestCase(arg1: true, arg2: false, arg3: "Teacher")]
        [TestCase(arg1: true, arg2: true, arg3: "Teacher")]
        public async Task LLM001_NoneModeDoesNotBindUnusedSkillFactories(bool streaming, bool native, string role)
        {
            CountingBindingTool nested = new();
            SkillSet[] catalog =
                { new(name: "unused", description: "Unused skill", instructions: "Do not call this skill.", nested) };
            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: catalog);
            nested.BindingAttempts = 0;
            EchoChatClient provider = new();
            MeaiLlmClient client = new(innerClient: provider, logger: GameLoggerUnscopedFallback.Instance,
                settings: QuietSettings(), supportsNativeToolCalling: native,
                memoryStore: new InMemoryAgentMemoryStore());
            LlmCompletionRequest request = new()
            {
                AgentRoleId = role,
                UserPayload = "Explain a fact without tools.",
                Tools = new[] { proxy },
                ForcedToolMode = LlmToolChoiceMode.None
            };
            string text = "";
            Exception failure = await Capture(async () =>
            {
                if (streaming)
                {
                    await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                    {
                        Assert.AreEqual(expected: LlmErrorCode.None, actual: chunk.ErrorCode, message: chunk.Error);
                        Assert.IsTrue(condition: chunk.ExecutedToolCalls == null || chunk.ExecutedToolCalls.Count == 0);
                        text += chunk.Text;
                    }
                }
                else
                {
                    LlmCompletionResult result = await client.CompleteAsync(request: request);
                    Assert.IsTrue(condition: result.Ok, message: result.Error);
                    Assert.IsTrue(condition: result.ExecutedToolCalls == null || result.ExecutedToolCalls.Count == 0);
                    text = result.Content;
                }
            });
            Assert.IsNull(anObject: failure,
                message: "Explicit no-tool mode must not require a role binding: " + failure);
            Assert.AreEqual(expected: 1, actual: provider.Calls);
            Assert.IsTrue(condition: provider.ToolsWereAbsent);
            Assert.AreEqual(expected: 0, actual: nested.BindingAttempts,
                message: "A disabled skill must not reconstruct nested factories.");
            Assert.AreEqual(expected: 0, actual: nested.Invocations);
            Assert.AreEqual(expected: "tool-free answer", actual: text);
        }

        [Test]
        public async Task MEM002_DiscoveryAndInvocationAgreeForIndependentRequestBindings()
        {
            MemoryLlmTool declaration = new();
            SkillSet[] catalog =
            {
                new(name: "notes", description: "Memory notes", instructions: "Use memory to keep notes.", declaration)
            };
            ILlmTool originalRead = ReadSkillLlmTool.Create(skills: catalog);
            ILlmTool originalCall = CallSkillToolLlmTool.Create(skills: catalog);
            ILlmTool[] tools = { originalRead, originalCall };
            InMemoryAgentMemoryStore firstStore = new();
            InMemoryAgentMemoryStore secondStore = new();
            TaskCompletionSource<bool> release = new();
            DiscoveryChatClient firstProvider = new(fact: "first fact", start: release.Task);
            DiscoveryChatClient secondProvider = new(fact: "second fact", start: release.Task);
            MeaiLlmClient first = new(innerClient: firstProvider, logger: GameLoggerUnscopedFallback.Instance,
                settings: QuietSettings(), supportsNativeToolCalling: true, memoryStore: firstStore);
            MeaiLlmClient second = new(innerClient: secondProvider, logger: GameLoggerUnscopedFallback.Instance,
                settings: QuietSettings(), supportsNativeToolCalling: true, memoryStore: secondStore);
            Task<LlmCompletionResult> firstTurn =
                first.CompleteAsync(request: Request(role: "first", actor: "actor-a", tools: tools));
            Task<LlmCompletionResult> secondTurn =
                second.CompleteAsync(request: Request(role: "second", actor: "actor-b", tools: tools));
            release.TrySetResult(result: true);
            LlmCompletionResult[] completed = await Task.WhenAll(firstTurn, secondTurn);
            Assert.IsTrue(condition: completed.All(result => result.Ok));
            Assert.AreEqual(expected: 3, actual: firstProvider.Calls);
            Assert.AreEqual(expected: 3, actual: secondProvider.Calls);

            AssertBoundDiscovery(discovery: firstProvider.Discovery, store: firstStore, role: "first");
            AssertBoundDiscovery(discovery: secondProvider.Discovery, store: secondStore, role: "second");
            Assert.IsTrue(condition: firstStore.TryLoad(roleId: "first", state: out AgentMemoryState firstState));
            Assert.IsTrue(condition: secondStore.TryLoad(roleId: "second", state: out AgentMemoryState secondState));
            StringAssert.Contains(expected: "first fact", actual: firstState.Memory);
            StringAssert.DoesNotContain(expected: "second fact", actual: firstState.Memory);
            StringAssert.Contains(expected: "second fact", actual: secondState.Memory);
            StringAssert.DoesNotContain(expected: "first fact", actual: secondState.Memory);
            Assert.IsFalse(condition: firstStore.TryLoad(roleId: "second", state: out _));
            Assert.IsFalse(condition: secondStore.TryLoad(roleId: "first", state: out _));
            Assert.IsTrue(condition: firstProvider.InvocationResult.Value<bool>(key: "Success"),
                message: firstProvider.InvocationResult.ToString());
            Assert.IsTrue(condition: secondProvider.InvocationResult.Value<bool>(key: "Success"),
                message: secondProvider.InvocationResult.ToString());

            JObject raw = JObject.Parse(json: ReadSkillLlmTool.ReadSkillJson(skills: catalog, skillName: "notes"));
            Assert.IsFalse(condition: raw[propertyName: "tools"].Single().Value<bool>(key: "invocable"),
                message: "A request binding must not mutate the original unbound discovery catalog.");
            Assert.IsFalse(condition: ((IResolvedLlmToolCallProvider)originalCall).TryResolveInvocation(
                arguments: Call(name: "memory", json: "{\"action\":\"read\"}"), invocation: out _, error: out _));
        }

        [Test]
        public async Task MEM002_DeniedTargetRemainsUnavailableForDiscoveryAndInvocation()
        {
            SkillSet[] catalog =
                { new(name: "notes", description: "Memory notes", instructions: "Use memory.", new MemoryLlmTool()) };
            ILlmTool read =
                ((ISkillSetMetaLlmTool)ReadSkillLlmTool.Create(skills: catalog)).RestrictTo(
                    allowedToolNames: new[] { "other" });
            ILlmTool call =
                ((ISkillSetMetaLlmTool)CallSkillToolLlmTool.Create(skills: catalog)).RestrictTo(
                    allowedToolNames: new[] { "other" });
            InMemoryAgentMemoryStore store = new();
            ILlmTool boundRead = CallSkillToolLlmTool.BindForRole(proxy: read, store: store, roleId: "denied");
            object payload = await ((IAIFunctionLlmTool)boundRead).CreateAIFunction().InvokeAsync(
                arguments: new MEAI.AIFunctionArguments(arguments: new Dictionary<string, object>
                    { [key: "skill_name"] = "notes" }),
                cancellationToken: CancellationToken.None);
            JObject discovery = DiscoveryChatClient.ParseFeedback(value: payload);
            Assert.IsFalse(condition: discovery.Value<bool>(key: "success"));
            Assert.IsFalse(condition: store.TryLoad(roleId: "denied", state: out _));
            ILlmTool boundCall = CallSkillToolLlmTool.BindForRole(proxy: call, store: store, roleId: "denied");
            Assert.IsFalse(condition: ((IResolvedLlmToolCallProvider)boundCall).TryResolveInvocation(
                arguments: Call(name: "memory", json: "{\"action\":\"append\",\"content\":\"denied\"}"),
                invocation: out _, error: out _));
        }

        private static void AssertBoundDiscovery(JObject discovery, IAgentMemoryStore store, string role)
        {
            Assert.IsNotNull(anObject: discovery, message: "The real read_skill roundtrip must return a payload.");
            Assert.IsTrue(condition: discovery.Value<bool>(key: "success"));
            JToken memory = discovery[propertyName: "tools"]
                .Single(tool => tool.Value<string>(key: "tool_name") == "memory");
            Assert.IsTrue(condition: memory.Value<bool>(key: "invocable"),
                message: "The discovery result must describe the memory target that the same request can execute.");
            JToken expected = JToken.Parse(json: new MemoryTool(store: store, roleId: role).CreateAIFunction()
                .JsonSchema.GetRawText());
            Assert.IsTrue(condition: JToken.DeepEquals(t1: expected, t2: memory[key: "parameters_schema"]),
                message: "The admitted callable schema must be the schema taught by read_skill.");
        }

        private static CoreAISettingsOptions QuietSettings()
        {
            return new CoreAISettingsOptions
            {
                LogToolCalls = false, LogToolCallArguments = false, LogToolCallResults = false,
                LogMeaiToolCallingSteps = false, EnableMeaiDebugLogging = false,
                DefaultToolTimeoutMs = 0, MaxToolCallRetries = 0
            };
        }

        private static LlmCompletionRequest Request(string role, string actor, IReadOnlyList<ILlmTool> tools)
        {
            return new LlmCompletionRequest
            {
                AgentRoleId = role, ActorId = actor, TraceId = "discovery-" + actor,
                UserPayload = "Read the notes skill and append one fact.", Tools = tools
            };
        }

        private static IDictionary<string, object> Call(string name, string json)
        {
            return new Dictionary<string, object> { [key: "tool_name"] = name, [key: "arguments_json"] = json };
        }

        private static async Task<Exception> Capture(Func<Task> action)
        {
            try
            {
                await action();
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        private sealed class CountingBindingTool : LlmToolBase, IAIFunctionLlmTool
        {
            internal int BindingAttempts;
            internal int Invocations;
            public override string Name => "unused_factory";
            public override string Description => "A binding that must remain untouched in disabled mode.";
            public override string ParametersSchema => "{}";

            public MEAI.AIFunction CreateAIFunction()
            {
                BindingAttempts++;
                return MEAI.AIFunctionFactory.Create(method: (Func<string>)Invoke,
                    options: new MEAI.AIFunctionFactoryOptions { Name = Name });
            }

            private string Invoke()
            {
                Invocations++;
                return "executed";
            }
        }

        private sealed class EchoChatClient : MEAI.IChatClient
        {
            internal int Calls;
            internal bool ToolsWereAbsent = true;

            private void Observe(MEAI.ChatOptions options)
            {
                Calls++;
                ToolsWereAbsent &= options?.Tools == null || options.Tools.Count == 0;
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                Observe(options: options);
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "tool-free answer")));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Observe(options: options);
                await Task.CompletedTask;
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "tool-free answer");
            }

            public object GetService(Type type, object key = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class DiscoveryChatClient : MEAI.IChatClient
        {
            private readonly string _fact;
            private readonly Task _start;
            internal int Calls;
            internal JObject Discovery;
            internal JObject InvocationResult;

            internal DiscoveryChatClient(string fact, Task start)
            {
                _fact = fact;
                _start = start;
            }

            public async Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                Calls++;
                if (Calls == 1)
                {
                    await _start;
                    cancellationToken.ThrowIfCancellationRequested();
                    return ToolCall(id: "read-call", name: "read_skill",
                        arguments: new Dictionary<string, object> { [key: "skill_name"] = "notes" });
                }

                MEAI.FunctionResultContent feedback = messages.SelectMany(message => message.Contents)
                    .OfType<MEAI.FunctionResultContent>().Last();
                if (Calls == 2)
                {
                    Discovery = ParseFeedback(value: feedback.Result);
                    return ToolCall(id: "memory-call", name: "call_skill_tool", arguments: Call(name: "memory",
                        json: new JObject { [propertyName: "action"] = "append", [propertyName: "content"] = _fact }
                            .ToString()));
                }

                InvocationResult = ParseFeedback(value: feedback.Result);
                return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                    content: "done"));
            }

            internal static JObject ParseFeedback(object value)
            {
                JToken parsed = JToken.Parse(json: value.ToString());
                return parsed.Type == JTokenType.String ? JObject.Parse(json: parsed.Value<string>()) : (JObject)parsed;
            }

            private static MEAI.ChatResponse ToolCall(string id, string name, IDictionary<string, object> arguments)
            {
                return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                    contents: new List<MEAI.AIContent>
                        { new MEAI.FunctionCallContent(callId: id, name: name, arguments: arguments) }));
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(message: "This fixture drives the real buffered tool loop.");
            }

            public object GetService(Type type, object key = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }
    }
}
#endif
