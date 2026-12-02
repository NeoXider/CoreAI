using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using MEAI = Microsoft.Extensions.AI;
using NUnit.Framework;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
#if COREAI_LLM
    public sealed class MeaiLlmClientEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        [Test]
        public async Task ProviderResponseState_IsCreatedForOrdinaryRequests()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = new() { UserPayload = "hi" };
            await client.CompleteAsync(request: request);
            Assert.IsNotNull(anObject: request.ProviderResponseState);
            Assert.AreSame(expected: request.ProviderResponseState,
                actual: inner.LastOptions.AdditionalProperties[key: LlmProviderResponseState.MetadataKey]);
        }

        [Test]
        public async Task ProviderResponseState_IsPassedByReferenceOutsideTheWireBody()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true);
            LlmProviderResponseState observer = new();
            await client.CompleteAsync(
                request: new LlmCompletionRequest { UserPayload = "hi", ProviderResponseState = observer });
            Assert.AreSame(expected: observer,
                actual: inner.LastOptions.AdditionalProperties[key: LlmProviderResponseState.MetadataKey]);
        }

        [Test]
        public void OriginalConstructorSignature_InfersEndpointRequestSettings()
        {
            System.Reflection.ConstructorInfo constructor = typeof(MeaiLlmClient).GetConstructor(types: new[]
            {
                typeof(MEAI.IChatClient), typeof(IGameLogger), typeof(ICoreAISettings),
                typeof(bool), typeof(IAgentMemoryStore)
            });
            Assert.IsNotNull(anObject: constructor,
                message: "Existing compiled callers require the original constructor signature.");
            using MeaiOpenAiChatClient inner = new(settings: new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://openrouter.ai/api/v1",
                Model = "configured",
                Temperature = 0.4f,
                MaxTokens = 123,
                ReasoningEffort = LlmReasoningEffort.High,
                ReasoningDialect = LlmReasoningDialect.OpenRouter
            });
            MeaiLlmClient client = (MeaiLlmClient)constructor.Invoke(parameters: new object[]
            {
                inner, GameLoggerUnscopedFallback.Instance, new StubCoreSettings(), true, null
            });
            LlmCompletionRequest request = new();
            client.ResolveRequestSettings(request: request);
            Assert.AreEqual(expected: 0.4f, actual: request.EffectiveTemperature);
            Assert.AreEqual(expected: 123, actual: request.EffectiveMaxOutputTokens);
            Assert.AreEqual(expected: LlmReasoningEffort.High, actual: request.EffectiveReasoningEffort);
            Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: request.EffectiveReasoningDialect);
        }

        /// <summary>
        /// WHY: <see cref="CompleteAsync_ProviderCancellation_PropagatesOperationCanceledException"/> below
        /// is a synchronous [Test] that blocks on Assert.CatchAsync; detaching the context sends the
        /// awaited delegate's continuation to the thread pool instead of back onto this same blocked
        /// thread, which would deadlock.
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

        [Test]
        public async Task NoneToolMode_NeverExecutesOrBuildsBindingsAcrossChannels(
            [Values(arg1: false, arg2: true)]
            bool streaming, [Values(arg1: false, arg2: true)] bool native,
            [Values(arg1: false, arg2: true)]
            bool explicitFallback, [Values(arg1: false, arg2: true)] bool unsolicitedNativeCall)
        {
            int invocations = 0;
            string prose = "Example: {\"name\":\"save\",\"arguments\":{}}";
            DelegateLlmTool tool = new(name: "save", description: "save", action: (Func<string>)(() =>
            {
                invocations++;
                return "saved";
            }));
            ThrowingBindingTool invalid = new();
            CapturingChatClient inner = new()
            {
                ResponseText = prose,
                FunctionCallName = unsolicitedNativeCall ? tool.Name : null
            };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: native);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher", UserPayload = "Explain this JSON",
                Tools = new ILlmTool[] { tool, invalid }, ForcedToolMode = LlmToolChoiceMode.None,
                AllowTextShapedToolCallsOnNativeEndpoint = explicitFallback
            };
            List<string> text = new();
            if (streaming)
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                {
                    text.Add(item: chunk.Text ?? "");
                    Assert.IsTrue(condition: chunk.ExecutedToolCalls == null || chunk.ExecutedToolCalls.Count == 0);
                }
            }
            else
            {
                LlmCompletionResult result = await client.CompleteAsync(request: request);
                Assert.IsTrue(condition: result.Ok, message: result.Error);
                text.Add(item: result.Content);
                Assert.AreEqual(expected: prose, actual: result.FinalAssistantContent);
                Assert.IsTrue(condition: result.ExecutedToolCalls == null || result.ExecutedToolCalls.Count == 0);
            }

            Assert.AreEqual(expected: 0, actual: invocations);
            Assert.AreEqual(expected: 0, actual: invalid.BindingAttempts,
                message: "Disabled tools must not construct unused factories.");
            Assert.AreEqual(expected: 1, actual: inner.Calls);
            Assert.AreEqual(expected: prose, actual: string.Concat(values: text));
        }

        [Test]
        public async Task EphemeralWire_KeepsOrdinaryPrefixAndIgnoresUnsolicitedToolCall(
            [Values(false, true)] bool streaming, [Values(false, true)] bool requireSpecific,
            [Values(false, true)] bool replaySnapshot)
        {
            const string role = "Teacher";
            int invocations = 0;
            DelegateLlmTool lookup = new("lookup", "Look up a topic", (Func<string, string>)(topic =>
            {
                invocations++;
                return topic;
            })) { EndsTurn = true };
            DelegateLlmTool count = new("count", "Count entries", (Func<int, int>)(limit => limit));
            DelegateLlmTool excluded = new("excluded", "Unavailable this turn", (Func<string>)(() => ""));
            MeaiOpenAiChatClientSseEditModeTests.ToolOptionsCaptureTransport transport = CreateRogueLookupTransport();
            using MeaiOpenAiChatClient provider = new(new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://example.invalid/v1",
                ExecutionMode = LlmExecutionMode.ServerManagedApi
            }, transport, supportsNativeToolCalling: true);
            StubCoreSettings settings = new();
            using MeaiLlmClient client = new(provider, new SilentProgressLogger(), settings,
                supportsNativeToolCalling: true);
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(role, true, 8192, false, 30);
            policy.DisableMemoryTool(role);
            policy.SetToolsForRole(role, new ILlmTool[] { lookup, count, excluded });

            AiOrchestrator BuildSession(out InMemoryAgentMemoryStore memory)
            {
                memory = new InMemoryAgentMemoryStore();
                memory.AppendChatMessage(role, "user", "earlier question");
                memory.AppendChatMessage(role, "assistant", "earlier answer");
                return new AiOrchestrator(
                    new AiOrchestratorHistoryEditModeTests.TestAuthority(), client,
                    new AiOrchestratorHistoryEditModeTests.TestSink(),
                    new AiOrchestratorHistoryEditModeTests.TestTelemetry(),
                    new AiPromptComposer(new AiOrchestratorHistoryEditModeTests.NullSys(),
                        new AiOrchestratorHistoryEditModeTests.NullUsr(), null, null, policy, settings),
                    memory, policy, null, null, settings, AiOrchestratorHistoryEditModeTests.TestActorIdentityProvider);
            }

            async Task<IReadOnlyList<LlmToolCallTrace>> Complete(AiOrchestrator orchestrator, AiTaskRequest task)
            {
                if (!streaming)
                {
                    LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task);
                    Assert.That(result.Ok, Is.True, result.Error);
                    return result.ExecutedToolCalls;
                }

                IReadOnlyList<LlmToolCallTrace> traces = Array.Empty<LlmToolCallTrace>();
                await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(task))
                {
                    Assert.That(chunk.Error, Is.Null.Or.Empty);
                    if (chunk.ExecutedToolCalls != null)
                        traces = chunk.ExecutedToolCalls;
                }
                return traces;
            }

            LlmToolSchemaSnapshot snapshot = null;
            AiTaskRequest ordinary = new()
            {
                RoleId = role,
                SystemPrompt = "Stable Teacher layers",
                RequestSystemInstructions = "ordinary Practice guidance",
                Hint = "learner input",
                AllowedToolNames = new[] { count.Name, lookup.Name },
                ForcedToolMode = requireSpecific ? LlmToolChoiceMode.RequireSpecific : LlmToolChoiceMode.Auto,
                RequiredToolName = requireSpecific ? lookup.Name : "",
                ToolSchemaCaptured = captured => snapshot = captured
            };
            AiOrchestrator ordinarySession = BuildSession(out _);
            await Complete(ordinarySession, ordinary);
            Assert.That(invocations, Is.EqualTo(1), "The scripted provider call reaches a callable tool on an ordinary turn.");
            Assert.That(snapshot, Is.Not.Null);
            Assert.That(snapshot.ToolMode, Is.EqualTo(ordinary.ForcedToolMode));
            Assert.That(snapshot.RequiredToolName, Is.EqualTo(ordinary.RequiredToolName));
            using JsonDocument ordinaryWire = JsonDocument.Parse(transport.Request.JsonBody);
            AiTaskRequest service = ordinary.Clone();
            service.IsEphemeral = !replaySnapshot;
            service.ForcedToolMode = replaySnapshot ? LlmToolChoiceMode.RequireAny : LlmToolChoiceMode.None;
            if (replaySnapshot)
            {
                service.ToolSchemaOverride = snapshot;
                service.AllowedToolNames = new[] { excluded.Name };
                service.RequiredToolName = excluded.Name;
            }
            service.RequestSystemInstructions = "admin service instructions";
            service.Hint = "private payload";
            int serviceObservations = 0;
            service.ToolSchemaCaptured = _ => serviceObservations++;
            AiOrchestrator serviceSession = BuildSession(out InMemoryAgentMemoryStore history);
            int requestsBeforeService = transport.Requests;

            IReadOnlyList<LlmToolCallTrace> traces = await Complete(serviceSession, service);

            using JsonDocument serviceWire = JsonDocument.Parse(transport.Request.JsonBody);
            JsonElement ordinaryTools = ordinaryWire.RootElement.GetProperty("tools");
            JsonElement serviceTools = serviceWire.RootElement.GetProperty("tools");
            Assert.That(serviceTools.GetRawText(), Is.EqualTo(ordinaryTools.GetRawText()));
            Assert.That(serviceTools.GetArrayLength(), Is.EqualTo(requireSpecific ? 1 : ordinary.AllowedToolNames.Length));
            JsonElement ordinaryMessages = ordinaryWire.RootElement.GetProperty("messages");
            JsonElement serviceMessages = serviceWire.RootElement.GetProperty("messages");
            for (int i = 0; i <= history.GetChatHistory(role).Length; i++)
                Assert.That(serviceMessages[i].GetRawText(), Is.EqualTo(ordinaryMessages[i].GetRawText()));
            Assert.That(serviceMessages[3].GetProperty("content").GetString(), Does.Contain(service.RequestSystemInstructions));
            Assert.That(serviceWire.RootElement.GetProperty("tool_choice").GetString(), Is.EqualTo("none"));
            Assert.That(transport.Requests, Is.EqualTo(requestsBeforeService + 1));
            Assert.That(invocations, Is.EqualTo(1));
            Assert.That(serviceObservations, Is.Zero);
            Assert.That(traces ?? Array.Empty<LlmToolCallTrace>(), Is.Empty);
            Assert.That(history.GetChatHistory(role).Select(message => message.Content),
                Is.EqualTo(new[] { "earlier question", "earlier answer" }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DirectEphemeralSnapshot_RealMatchingDelegateNeverExecutes(bool streaming)
        {
            int invoked = 0;
            DelegateLlmTool lookup = new("lookup", "Look up a topic", (Func<string, string>)(topic =>
            {
                invoked++;
                return topic;
            })) { EndsTurn = true };
            MeaiOpenAiChatClientSseEditModeTests.ToolOptionsCaptureTransport transport = CreateRogueLookupTransport();
            using MeaiOpenAiChatClient provider = new(new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://example.invalid/v1",
                ExecutionMode = LlmExecutionMode.ServerManagedApi
            }, transport, supportsNativeToolCalling: true);
            using MeaiLlmClient client = new(provider, new SilentProgressLogger(), new StubCoreSettings(),
                supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                UserPayload = "private service payload",
                Tools = new ILlmTool[] { lookup },
                ToolSchemaOverride = new LlmToolSchemaSnapshot(new[] { lookup.CreateAIFunction() },
                    LlmToolChoiceMode.Auto)
            };

            string answer;
            IEnumerable<LlmToolCallTrace> executedCalls;
            if (streaming)
            {
                List<LlmStreamChunk> chunks = new();
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request))
                    chunks.Add(chunk);
                answer = string.Concat(chunks.Select(chunk => chunk.Text));
                executedCalls = chunks.SelectMany(chunk => chunk.ExecutedToolCalls ?? Array.Empty<LlmToolCallTrace>());
            }
            else
            {
                LlmCompletionResult result = await client.CompleteAsync(request);
                Assert.That(result.Ok, Is.True, result.Error);
                answer = result.Content;
                executedCalls = result.ExecutedToolCalls ?? Array.Empty<LlmToolCallTrace>();
            }

            Assert.That(invoked, Is.Zero, "A matching provider tool call must never invoke the live delegate.");
            Assert.That(answer, Is.EqualTo("reply"));
            Assert.That(executedCalls, Is.Empty);
            Assert.That(transport.Requests, Is.EqualTo(1));
            using JsonDocument wire = JsonDocument.Parse(transport.Request.JsonBody);
            Assert.That(wire.RootElement.GetProperty("tools")[0].GetProperty("function")
                .GetProperty("name").GetString(), Is.EqualTo(lookup.Name));
            Assert.That(wire.RootElement.GetProperty("tool_choice").GetString(), Is.EqualTo("none"));
        }

        private static MeaiOpenAiChatClientSseEditModeTests.ToolOptionsCaptureTransport CreateRogueLookupTransport()
        {
            const string assistant =
                "{\"role\":\"assistant\",\"content\":\"reply\",\"tool_calls\":[{\"index\":0,\"id\":\"call_fixture\",\"type\":\"function\"," +
                "\"function\":{\"name\":\"lookup\",\"arguments\":\"{\\\"topic\\\":\\\"fixture\\\"}\"}}]}";
            return new MeaiOpenAiChatClientSseEditModeTests.ToolOptionsCaptureTransport
            {
                NonStreamingPayload = "{\"choices\":[{\"message\":" + assistant + ",\"finish_reason\":\"tool_calls\"}]}",
                SsePayload = "data: {\"choices\":[{\"delta\":" + assistant + ",\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n"
            };
        }

        [Test]
        public async Task DirectToolSchemaOverride_EmptySnapshotBypassesCurrentToolBinding()
        {
            ThrowingBindingTool currentTool = new();
            CapturingChatClient inner = new() { FunctionCallName = currentTool.Name };
            using MeaiLlmClient client = new(inner, new SilentProgressLogger(), new StubCoreSettings(),
                supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                UserPayload = "private payload",
                Tools = new ILlmTool[] { currentTool },
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = currentTool.Name,
                ToolSchemaOverride = new LlmToolSchemaSnapshot(Array.Empty<MEAI.AIFunctionDeclaration>(),
                    LlmToolChoiceMode.None)
            };

            LlmCompletionResult result = await client.CompleteAsync(request);

            Assert.That(result.Ok, Is.True, result.Error);
            Assert.That(inner.LastOptions.ToolMode, Is.TypeOf<MEAI.NoneChatToolMode>());
            Assert.That(inner.LastOptions.Tools, Is.Null.Or.Empty);
            Assert.That(currentTool.BindingAttempts, Is.Zero);
            Assert.That(result.ExecutedToolCalls, Is.Empty);
        }

        [Test]
        public async Task NoneToolMode_EmptyStreamingReplyDoesNotStartRescueTurn()
        {
            CapturingChatClient inner = new() { ResponseText = "", FunctionCallName = "save" };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true);
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                               { UserPayload = "hi", ForcedToolMode = LlmToolChoiceMode.None }))
            {
            }

            Assert.AreEqual(expected: 1, actual: inner.Calls);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task PreservedToolDefinitions_TextChannelCannotInvokeNativeOrTextCalls(bool streaming)
        {
            int invocations = 0;
            DelegateLlmTool tool = new("save", "save", (Func<string>)(() =>
            {
                invocations++;
                return "saved";
            }));
            string prose = "{\"name\":\"save\",\"arguments\":{}}";
            CapturingChatClient inner = new() { ResponseText = prose, FunctionCallName = tool.Name };
            using MeaiLlmClient client = new(inner, new SilentProgressLogger(), new StubCoreSettings(),
                supportsNativeToolCalling: false);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                UserPayload = "private service turn",
                Tools = new ILlmTool[] { tool },
                ForcedToolMode = LlmToolChoiceMode.None,
                PreserveToolDefinitions = true,
                AllowTextShapedToolCallsOnNativeEndpoint = true
            };

            string text;
            if (streaming)
            {
                List<string> chunks = new();
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request))
                    chunks.Add(chunk.Text ?? "");
                text = string.Concat(chunks);
            }
            else
            {
                text = (await client.CompleteAsync(request)).Content;
            }

            Assert.That(text, Is.EqualTo(prose));
            Assert.That(invocations, Is.Zero);
            Assert.That(inner.Calls, Is.EqualTo(1));
            Assert.That(inner.LastOptions.Tools, Is.Null);
        }

        private sealed class ThrowingBindingTool : ILlmTool, IAIFunctionLlmTool
        {
            public string Name => "invalid";
            public string Description => "Unused factory must remain unused.";
            public bool AllowDuplicates => false;
            public string ParametersSchema => "{}";
            public int BindingAttempts { get; private set; }

            public MEAI.AIFunction CreateAIFunction()
            {
                BindingAttempts++;
                throw new InvalidOperationException(message: "Unused binding was constructed.");
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task NativeEndpoint_UnboundOptionalTool_PreservesEducationalJson(bool streaming)
        {
            string lesson =
                "Example: {\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"lesson\"}}";
            CapturingChatClient inner = new() { ResponseText = lesson };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher", UserPayload = "Explain this JSON",
                Tools = new ILlmTool[] { new MemoryLlmTool() }
            };

            string visible;
            IReadOnlyList<LlmToolCallTrace> traces;
            if (streaming)
            {
                List<string> chunks = new();
                LlmStreamChunk terminal = null;
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                {
                    chunks.Add(item: chunk.Text ?? "");
                    if (chunk.IsDone) terminal = chunk;
                }

                Assert.IsNotNull(anObject: terminal);
                Assert.IsTrue(condition: string.IsNullOrEmpty(value: terminal.Error));
                visible = string.Concat(values: chunks);
                traces = terminal.ExecutedToolCalls;
            }
            else
            {
                LlmCompletionResult result = await client.CompleteAsync(request: request);
                Assert.IsTrue(condition: result.Ok, message: result.Error);
                visible = result.Content;
                traces = result.ExecutedToolCalls;
            }

            Assert.AreEqual(expected: lesson, actual: visible);
            Assert.IsTrue(condition: traces == null || traces.Count == 0,
                message: "Teaching JSON must not become a tool invocation.");
            Assert.AreEqual(expected: 1, actual: inner.Calls,
                message: "Missing optional bindings must not trigger a prose tool loop.");
        }

        [TestCase(arg1: false, arg2: LlmToolChoiceMode.RequireAny, arg3: false)]
        [TestCase(arg1: true, arg2: LlmToolChoiceMode.RequireAny, arg3: false)]
        [TestCase(arg1: false, arg2: LlmToolChoiceMode.RequireSpecific, arg3: true)]
        [TestCase(arg1: true, arg2: LlmToolChoiceMode.RequireSpecific, arg3: true)]
        public async Task RequiredToolWithoutBinding_FailsBeforeProvider(
            bool streaming, LlmToolChoiceMode mode, bool anotherToolBound)
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true);
            List<ILlmTool> tools = new() { new LegacyDuckTypedFunctionTool(name: "unbound") };
            if (anotherToolBound) tools.Add(item: new ExplicitFunctionTool(name: "available"));
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher", UserPayload = "Run required tool", Tools = tools,
                ForcedToolMode = mode, RequiredToolName = "unbound"
            };

            LlmErrorCode errorCode = LlmErrorCode.None;
            if (streaming)
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                {
                    Assert.IsTrue(condition: chunk.IsDone);
                    Assert.IsFalse(condition: string.IsNullOrEmpty(value: chunk.Error));
                    errorCode = chunk.ErrorCode;
                }
            }
            else
            {
                LlmCompletionResult result = await client.CompleteAsync(request: request);
                Assert.IsFalse(condition: result.Ok);
                Assert.IsFalse(condition: string.IsNullOrEmpty(value: result.Error));
                errorCode = result.ErrorCode;
            }

            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: errorCode);
            Assert.AreEqual(expected: 0, actual: inner.Calls,
                message: "A required unavailable tool is a local configuration failure.");
        }

        /// <summary>
        /// The defect this guards, seen live: an HTTP 200 stream of 126 deltas / 430 characters, all of
        /// them fenced Lua TEXT describing what the model would run and not one tool call, on a request
        /// that demanded execute_lua - and the turn was reported as a clean success while the game did
        /// nothing. The non-streaming path already corrects and then refuses; streaming must match.
        /// </summary>
        [TestCase(arg: LlmToolChoiceMode.RequireSpecific)]
        [TestCase(arg: LlmToolChoiceMode.RequireAny)]
        public async Task CompleteStreamingAsync_RequiredTool_ProseWithoutCall_FailsAfterBoundedCorrections(
            LlmToolChoiceMode mode)
        {
            CapturingChatClient inner = new()
            {
                ResponseText = "Here is what I would run:\n```lua\nworkspace.Part.Color = Color3.new(1, 0, 0)\n```"
            };
            StubCoreSettings settings = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: settings,
                supportsNativeToolCalling: true);
            LlmCompletionRequest request = RequireExecuteLuaRequest();
            request.ForcedToolMode = mode;
            request.RequiredToolName = mode == LlmToolChoiceMode.RequireSpecific ? "execute_lua" : "";

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                chunks.Add(item: chunk);

            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: last.Error),
                message: "A required-tool turn that emitted zero tool calls must not complete as success.");
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: last.ErrorCode);
            StringAssert.Contains(expected: "Required tool call missing", actual: last.Error);
            Assert.IsTrue(
                condition: chunks.All(chunk => chunk.ExecutedToolCalls == null || chunk.ExecutedToolCalls.Count == 0),
                message: "Fenced code in prose is text, never a call: nothing may execute.");
            Assert.AreEqual(expected: 1 + settings.MaxToolCallRetries, actual: inner.Calls,
                message: "One forced roundtrip plus MaxToolCallRetries corrections, then the turn fails.");
            Assert.IsInstanceOf<MEAI.RequiredChatToolMode>(actual: inner.LastOptions?.ToolMode,
                message: "Corrections keep the forced mode; Auto would let the requirement evaporate.");
            Assert.IsTrue(condition: inner.LastMessages.Any(message => message.Role == MEAI.ChatRole.User &&
                                                                       (message.Text?.Contains(
                                                                            value: "Tool-call contract violation") ??
                                                                        false)),
                message: "Each correction carries the same contract-violation instruction as the non-streaming path.");
            Assert.IsTrue(condition: inner.LastMessages.Any(message => message.Role == MEAI.ChatRole.Assistant &&
                                                                       (message.Text?.Contains(value: "```lua") ??
                                                                        false)),
                message: "The violating prose goes back as history so the correction reads in context.");
            if (mode == LlmToolChoiceMode.RequireSpecific)
            {
                Assert.AreEqual(expected: 1, actual: inner.LastOptions.Tools.Count,
                    message: "RequireSpecific stays narrowed to the forced tool across corrections.");
                Assert.AreEqual(expected: "execute_lua", actual: inner.LastOptions.Tools[index: 0].Name);
            }
        }

        [Test]
        public async Task CompleteStreamingAsync_RequiredTool_CallArrivesAfterCorrection_CompletesWithTheCall()
        {
            SequencedStreamingChatClient inner = new(
                new[] { TextUpdate(text: "Let me think about the colour first.") },
                new[] { NativeCallUpdate(toolName: "execute_lua", callId: "call_1") },
                new[] { TextUpdate(text: "Done.") });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: RequireExecuteLuaRequest()))
                chunks.Add(item: chunk);

            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: last.Error),
                message: $"Unexpected error: {last.Error}");
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(trace => trace.Name == "execute_lua" && trace.Success),
                message: "The correction must lead to the real call, and that call is why the turn succeeds.");
            Assert.AreEqual(expected: 3, actual: inner.Calls);
            Assert.IsInstanceOf<MEAI.RequiredChatToolMode>(actual: inner.ObservedOptions[index: 1].ToolMode,
                message: "The correction roundtrip stays forced.");
            Assert.AreEqual(expected: 1, actual: inner.ObservedOptions[index: 1].Tools.Count);
            MEAI.ChatOptions afterCall = inner.ObservedOptions[index: 2];
            Assert.IsTrue(condition: afterCall.ToolMode == null || afterCall.ToolMode is MEAI.AutoChatToolMode,
                message: "After the required call the model may answer or use another tool.");
            Assert.AreEqual(expected: 2, actual: afterCall.Tools.Count,
                message: "The full tool set returns once the requirement is met.");
            Assert.That(actual: string.Concat(values: chunks.Select(chunk => chunk.Text)),
                expression: Does.Contain(expected: "Done."));
        }

        [Test]
        public async Task CompleteStreamingAsync_RequiredTool_CallOnFirstRoundtrip_CompletesNormally()
        {
            SequencedStreamingChatClient inner = new(
                new[]
                {
                    TextUpdate(text: "Painting it now."), NativeCallUpdate(toolName: "execute_lua", callId: "call_1")
                },
                new[] { TextUpdate(text: "Done.") });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: RequireExecuteLuaRequest()))
                chunks.Add(item: chunk);

            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: last.Error),
                message: $"Unexpected error: {last.Error}");
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(trace => trace.Name == "execute_lua" && trace.Success));
            Assert.AreEqual(expected: 2, actual: inner.Calls,
                message: "A satisfied requirement never triggers a correction roundtrip.");
            Assert.IsInstanceOf<MEAI.RequiredChatToolMode>(actual: inner.ObservedOptions[index: 0].ToolMode);
            Assert.AreEqual(expected: 1, actual: inner.ObservedOptions[index: 0].Tools.Count);
            MEAI.ChatOptions afterCall = inner.ObservedOptions[index: 1];
            Assert.IsTrue(condition: afterCall.ToolMode == null || afterCall.ToolMode is MEAI.AutoChatToolMode);
            Assert.AreEqual(expected: 2, actual: afterCall.Tools.Count);
            Assert.IsFalse(condition: inner.ObservedMessages[index: 1].Any(message =>
                    message.Text?.Contains(value: "Tool-call contract violation") ?? false),
                message: "The happy path must never see the correction.");
            string text = string.Concat(values: chunks.Select(chunk => chunk.Text));
            Assert.That(actual: text, expression: Does.Contain(expected: "Painting it now."));
            Assert.That(actual: text, expression: Does.Contain(expected: "Done."));
        }

        /// <summary>
        /// Inside one turn the rebuilt assistant tool-call message keeps that roundtrip's reasoning (provider channel
        /// and inline think text) as reasoning content, so a provider that wants it back next to the calls (DeepSeek)
        /// gets it; it is never text, and the visible stream never carries it.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_InTurnToolCallMessage_KeepsItsRoundtripReasoning()
        {
            MEAI.ChatResponseUpdate reasoning = new()
            {
                Role = MEAI.ChatRole.Assistant,
                Contents = new List<MEAI.AIContent> { new MEAI.TextReasoningContent(text: "plan the colour. ") }
            };
            SequencedStreamingChatClient inner = new(
                new[]
                {
                    reasoning, TextUpdate(text: "<think>inline step</think>Painting it now."),
                    NativeCallUpdate(toolName: "execute_lua", callId: "call_1")
                },
                new[] { TextUpdate(text: "Done.") });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: RequireExecuteLuaRequest()))
                chunks.Add(item: chunk);

            MEAI.ChatMessage toolCallMessage = inner.ObservedMessages[index: 1].Last(message =>
                message.Role == MEAI.ChatRole.Assistant && message.Contents.OfType<MEAI.FunctionCallContent>().Any());
            Assert.AreEqual(expected: "plan the colour. inline step",
                actual: string.Concat(values: toolCallMessage.Contents.OfType<MEAI.TextReasoningContent>()
                    .Select(part => part.Text)));
            StringAssert.DoesNotContain(expected: "inline step", actual: toolCallMessage.Text,
                message: "reasoning is never text in the rebuilt message");
            string visible = string.Concat(values: chunks.Select(chunk => chunk.Text));
            StringAssert.DoesNotContain(expected: "inline step", actual: visible);
            StringAssert.DoesNotContain(expected: "plan the colour", actual: visible);
        }

        /// <summary>
        /// Second exit of the same shape: at the roundtrip cap the loop runs a tools-disabled summary
        /// turn whose prose ends the stream CLEAN, so a tight cap could still turn a required-tool turn
        /// with zero calls into a success. The cap path must fail closed without that extra roundtrip.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_RequiredTool_RoundtripCapBeforeCall_FailsWithoutSummaryTurn()
        {
            CapturingChatClient inner = new() { ResponseText = "I would paint it red." };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true);
            LlmCompletionRequest request = RequireExecuteLuaRequest();
            request.MaxToolCallRoundtrips = 1;

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                chunks.Add(item: chunk);

            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: last.Error),
                message: "A capped required-tool turn without the call is a failure.");
            StringAssert.Contains(expected: "Required tool call missing", actual: last.Error);
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: last.ErrorCode);
            Assert.AreEqual(expected: 1, actual: inner.Calls,
                message: "No tools-disabled summary roundtrip may turn the missing call into a clean stop.");
        }

        [Test]
        public async Task StreamingAskUserWaitsAfterProviderClosesAndReturnsAnswerOnTheSameTurn()
        {
            using CancellationTokenSource timeout = new(delay: TimeSpan.FromSeconds(value: 5));
            AskUserSession questions = new();
            TaskCompletionSource<AskUserBatch> opened = new();
            questions.Opened += batch => opened.TrySetResult(result: batch);
            const string questionJson = "[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                                        "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]";
            MEAI.ChatResponseUpdate call = new()
            {
                Role = MEAI.ChatRole.Assistant,
                Contents = new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "question_1", name: AskUserTool.ToolName,
                        arguments: new Dictionary<string, object> { ["questions"] = JArray.Parse(json: questionJson) })
                }
            };
            SequencedStreamingChatClient inner = new(new[] { call }, new[] { TextUpdate(text: "Solo it is.") });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions { MaxParallelToolCalls = 1 }, supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                UserPayload = "Help me choose a mode.",
                Tools = new[] { new AskUserTool(session: questions) }
            };

            List<LlmStreamChunk> chunks = new();
            async Task ReadTurnAsync(CancellationToken cancellationToken)
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                                   cancellationToken: cancellationToken))
                    chunks.Add(item: chunk);
            }

            Task completion = ReadTurnAsync(cancellationToken: timeout.Token);
            Task ready = await Task.WhenAny(tasks: new[] { opened.Task, completion });
            Assert.AreSame(expected: opened.Task, actual: ready);
            Assert.IsFalse(condition: completion.IsCompleted);
            Assert.AreEqual(expected: 1, actual: inner.Calls);
            Assert.AreEqual(expected: 1, actual: inner.CompletedStreams);
            Assert.AreEqual(expected: 1, actual: inner.DisposedStreams);
            AskUserBatch batch = await opened.Task;
            Assert.IsTrue(condition: questions.TrySelect(batch: batch, questionIndex: 0, labels: new[] { "Solo" }));
            await completion;

            Assert.AreEqual(expected: 2, actual: inner.Calls);
            MEAI.FunctionResultContent result = inner.ObservedMessages[1]
                .SelectMany(message => message.Contents.OfType<MEAI.FunctionResultContent>()).Single();
            Assert.AreEqual(expected: "question_1", actual: result.CallId);
            Assert.AreEqual(expected: "{\"answers\":[{\"header\":\"Mode\",\"selected\":[\"Solo\"],\"text\":null}]}",
                actual: result.Result);
            StringAssert.Contains(expected: "Solo it is.", actual: string.Concat(values: chunks.Select(chunk => chunk.Text)));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task StreamingAskUserClosesOnStopOrExplicitDeadline(bool expireDeadline)
        {
            using CancellationTokenSource guard = new(delay: TimeSpan.FromSeconds(value: 5));
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token1: guard.Token,
                token2: CancellationToken.None);
            using CancellationTokenSource deadline = new();
            AskUserSession questions = new();
            TaskCompletionSource<AskUserBatch> opened = new();
            questions.Opened += batch => opened.TrySetResult(result: batch);
            List<string> events = new();
            questions.Answered += _ => events.Add(item: "answered");
            questions.Cancelled += _ => events.Add(item: "cancelled");
            questions.Closed += _ => events.Add(item: "closed");
            MEAI.ChatResponseUpdate call = new(role: MEAI.ChatRole.Assistant, content: "");
            call.Contents.Add(item: new MEAI.FunctionCallContent(callId: "question_1", name: AskUserTool.ToolName,
                arguments: new Dictionary<string, object>
                {
                    ["questions"] = JArray.Parse(json: "[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                                                      "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]")
                }));
            SequencedStreamingChatClient inner = new(new[] { call });
            CoreAISettingsOptions settings = new() { MaxParallelToolCalls = 1 };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: settings, supportsNativeToolCalling: true);
            CoreAiChatService service = new(orchestrator: new QuestionStreamingOrchestrator(client: client), settings: settings);
            AiTaskRequest request = new() { RoleId = "Agent", Hint = "Help me choose a mode." };
            AskUserTool.Attach(request: request, session: questions);
            Task<Exception> turn = ObserveTurnAsync();
            Assert.AreSame(expected: opened.Task, actual: await Task.WhenAny(tasks: new Task[] { opened.Task, turn }));
            AskUserBatch batch = await opened.Task;
            Assert.AreEqual(expected: 1, actual: inner.DisposedStreams);

            if (expireDeadline) deadline.Cancel();
            else stop.Cancel();

            Exception failure = await turn;
            if (expireDeadline) Assert.IsInstanceOf<LlmOperationTimeoutException>(actual: failure);
            else
            {
                Assert.IsInstanceOf<OperationCanceledException>(actual: failure);
                Assert.IsNotInstanceOf<LlmOperationTimeoutException>(actual: failure);
            }
            CollectionAssert.AreEqual(expected: new[] { "cancelled", "closed" }, actual: events);
            Assert.IsTrue(condition: batch.IsClosed);
            Assert.IsNull(anObject: questions.Current);
            Assert.AreEqual(expected: 1, actual: inner.Calls);

            async Task<Exception> ObserveTurnAsync()
            {
                try
                {
                    await foreach (LlmStreamChunk _ in service.SendMessageStreamingAsync(request: request, ct: stop.Token,
                                       deadlineToken: deadline.Token)) { }
                    return null;
                }
                catch (OperationCanceledException ex)
                {
                    return ex;
                }
            }
        }

        [Test]
        public async Task StreamingAskUserKeepsTheCardOpenForAReplyTheProviderWouldReject()
        {
            const int contextWindow = 4096;
            const int reserve = 100;
            using CancellationTokenSource guard = new(delay: TimeSpan.FromSeconds(value: 5));
            AskUserSession questions = new();
            TaskCompletionSource<AskUserBatch> opened = new();
            questions.Opened += batch => opened.TrySetResult(result: batch);
            MEAI.TextContent prose = new(text: "");
            MEAI.ChatResponseUpdate call = new() { Role = MEAI.ChatRole.Assistant };
            call.Contents.Add(item: prose);
            call.Contents.Add(item: new MEAI.FunctionCallContent(callId: "question_1", name: AskUserTool.ToolName,
                arguments: new Dictionary<string, object>
                {
                    ["questions"] = JArray.Parse(json: "[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                                                      "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]")
                }));
            ITokenEstimator estimator = new CharacterTokenEstimator();
            SequencedStreamingChatClient inner = new(new[] { call }, new[] { TextUpdate(text: "Accepted.") });
            inner.CheckRequest = (messages, options) =>
            {
                int used = ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: options, estimator: estimator);
                if (used + reserve > contextWindow)
                    throw new LlmClientException(message: "Provider context window exceeded.",
                        errorCode: LlmErrorCode.ContextLengthExceeded, httpStatus: 400);
                if (inner.Calls != 1) return;
                List<MEAI.ChatMessage> frames = new() { new(role: MEAI.ChatRole.Assistant, contents: call.Contents) };
                int framing = ToolLoopCompaction.EstimateRequest(messages: frames, chatOptions: null,
                    estimator: estimator);
                prose.Text = new string(c: 'p', count: contextWindow - reserve - used - framing - 128);
            };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions { MaxParallelToolCalls = 1 }, supportsNativeToolCalling: true);
            LlmCompletionRequest request = new()
            {
                UserPayload = "Choose a mode.",
                Tools = new[] { new AskUserTool(session: questions) },
                ContextWindowTokens = contextWindow,
                MaxOutputTokens = reserve,
                ToolLoopTokenEstimator = estimator,
                CompactionTriggerRatio = 1f
            };
            List<LlmStreamChunk> chunks = new();
            Task continuation = ReadAsync();
            Assert.AreSame(expected: opened.Task, actual: await Task.WhenAny(tasks: new[] { opened.Task, continuation }));
            AskUserBatch batch = await opened.Task;
            Assert.AreEqual(expected: 1, actual: inner.DisposedStreams);
            Assert.IsFalse(condition: questions.TrySubmitText(batch: batch, text: new string(c: 'a', count: 500)));
            Assert.AreSame(expected: batch, actual: questions.Current);
            Assert.AreEqual(expected: "Answer is too long for this conversation, please shorten it",
                actual: batch.SubmissionError);
            Assert.IsTrue(condition: questions.TrySubmitText(batch: batch, text: "Solo"));
            await continuation;

            Assert.AreEqual(expected: 2, actual: inner.Calls);
            MEAI.FunctionResultContent result = inner.ObservedMessages[1]
                .SelectMany(message => message.Contents.OfType<MEAI.FunctionResultContent>()).Single();
            Assert.AreEqual(expected: "{\"answers\":[{\"header\":\"Mode\",\"selected\":[],\"text\":\"Solo\"}]}",
                actual: result.Result);
            StringAssert.Contains(expected: "Accepted.", actual: string.Concat(values: chunks.Select(chunk => chunk.Text)));

            async Task ReadAsync()
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                                   cancellationToken: guard.Token))
                    chunks.Add(item: chunk);
            }
        }

        private sealed class CharacterTokenEstimator : ITokenEstimator
        {
            public int EstimateText(string text) => text?.Length ?? 0;
        }

        private sealed class QuestionStreamingOrchestrator : IAiOrchestrationService
        {
            private readonly MeaiLlmClient _client;

            internal QuestionStreamingOrchestrator(MeaiLlmClient client) => _client = client;

            public IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default) =>
                _client.CompleteStreamingAsync(request: new LlmCompletionRequest
                {
                    AgentRoleId = task.RoleId,
                    UserPayload = task.Hint,
                    Tools = task.RequestTools,
                    Progress = task.Progress
                }, cancellationToken: cancellationToken);

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public void CancelTasks(string cancellationScope) { }
        }

        [Test]
        public async Task StreamingSignedThinkingOverflow_ContinuesWithoutReplayingCompletedTools()
        {
            MEAI.ChatResponseUpdate first = SignedNativeCall(callId: "first");
            MEAI.ChatResponseUpdate second = SignedNativeCall(callId: "second");
            SequencedStreamingChatClient inner = new(new[] { first }, new[] { second }, null,
                new[] { TextUpdate(text: "Done.") });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = RequireExecuteLuaRequest();
            request.AllowDuplicateToolCalls = true;
            List<LlmStreamChunk> chunks = new();

            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 4, actual: inner.Calls);
            Assert.AreEqual(expected: LlmErrorCode.None, actual: chunks.Last().ErrorCode);
            Assert.AreEqual(expected: 2, actual: chunks.Last().ExecutedToolCalls.Count);
            Assert.IsFalse(condition: inner.ObservedMessages[index: 3].Any(
                predicate: MeaiOpenAiChatClient.CarriesSignedThinking));
            StringAssert.Contains(expected: "Paint the part red",
                actual: string.Join(separator: "\n", values: inner.ObservedMessages[index: 3].Select(message => message.Text)));
        }

        [Test]
        public async Task StreamingStopDuringSummary_ReportsCompletedBatchesBeforeCancellation()
        {
            using CancellationTokenSource stop = new();
            TaskCompletionSource<bool> summarizing = new();
            SequencedStreamingChatClient inner = new(
                new[] { NativeCallUpdate(toolName: "execute_lua", callId: "first") },
                new[] { NativeCallUpdate(toolName: "execute_lua", callId: "second") });
            inner.Summarize = async token =>
            {
                using CancellationTokenRegistration registration = token.Register(() => summarizing.TrySetCanceled(
                    cancellationToken: token));
                stop.Cancel();
                await summarizing.Task;
                return null;
            };
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true);
            LlmCompletionRequest request = RequireExecuteLuaRequest();
            request.AllowDuplicateToolCalls = true;
            request.ContextWindowTokens = 80;
            request.CompactionTriggerRatio = 0.5f;
            List<LlmStreamChunk> chunks = new();

            // WHY Catch: a stop may surface as TaskCanceledException, which ThrowsAsync (exact type) refuses.
            Assert.CatchAsync<OperationCanceledException>(code: async () =>
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                                   cancellationToken: stop.Token))
                    chunks.Add(item: chunk);
            });

            Assert.IsTrue(condition: summarizing.Task.IsCanceled);
            Assert.AreEqual(expected: 2, actual: chunks.Last(chunk => chunk.ExecutedToolCalls?.Count > 0)
                .ExecutedToolCalls.Count);
        }

        private static MEAI.ChatResponseUpdate SignedNativeCall(string callId)
        {
            MEAI.ChatResponseUpdate update = NativeCallUpdate(toolName: "execute_lua", callId: callId);
            MEAI.FunctionCallContent call = update.Contents.OfType<MEAI.FunctionCallContent>().Single();
            call.AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
            {
                ["coreai.anthropic.prefix_blocks"] =
                    "[{\"type\":\"thinking\",\"thinking\":\"Plan.\",\"signature\":\"dummy-signature\"}]"
            };
            return update;
        }

        private static LlmCompletionRequest RequireExecuteLuaRequest()
        {
            return new LlmCompletionRequest
            {
                AgentRoleId = "Builder",
                UserPayload = "Paint the part red",
                Tools = new List<ILlmTool>
                    { new ExplicitFunctionTool(name: "execute_lua"), new ExplicitFunctionTool(name: "memory") },
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = "execute_lua"
            };
        }

        private static MEAI.ChatResponseUpdate TextUpdate(string text)
        {
            return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: text);
        }

        private static MEAI.ChatResponseUpdate NativeCallUpdate(string toolName, string callId)
        {
            MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: string.Empty);
            update.Contents.Add(item: new MEAI.FunctionCallContent(callId: callId, name: toolName,
                arguments: new Dictionary<string, object>()));
            return update;
        }

        [Test]
        public void CreateHttp_WithOpenAiSettings_ShouldNotThrow()
        {
            OpenAiHttpLlmSettings settings = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            settings.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "http://localhost:1234/v1",
                apiKey: "", model: "test-model");

            IGameLogger logger = GameLoggerUnscopedFallback.Instance;
            MeaiLlmClient client = MeaiLlmClient.CreateHttp(openAiSettings: settings,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: logger,
                supportsNativeToolCalling: true);

            Assert.IsNotNull(anObject: client);
            UnityEngine.Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CreateHttp_CoreSettingsProviderParameters_ReachRequestBody()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            string body = null;
            settings.ConfigureHttpApi(baseUrl: "http://127.0.0.1:9/v1", key: "", model: "model");
            settings.SetProviderBodyParameter(key: "top_k", value: new JValue(value: 37));
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = () =>
                new System.Net.Http.HttpClient(handler: new RequestCaptureHandler(value => body = value));
            try
            {
                MeaiLlmClient client = MeaiLlmClient.CreateHttp(settings: settings,
                    logger: GameLoggerUnscopedFallback.Instance, supportsNativeToolCalling: true);
                LlmCompletionResult result =
                    await client.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "hi" });
                Assert.IsTrue(condition: result.Ok, message: result.Error);
                Assert.AreEqual(expected: 37, actual: (int)JObject.Parse(json: body)[propertyName: "top_k"]);
            }
            finally
            {
                MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task TextChannel_WithProviderOverrides_ExecutesToolWithoutNativeWireFields(bool streaming)
        {
            TextChannelHttpHandler handler = new();
            OpenAiHttpOptions settings = new()
            {
                ApiBaseUrl = "http://127.0.0.1:9/v1", Model = "test",
                ExtraBodyJson =
                    "{\"tools\":[{\"type\":\"function\"}],\"tool_choice\":\"required\",\"parallel_tool_calls\":true}"
            };
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory =
                () => new System.Net.Http.HttpClient(handler: handler);
            try
            {
                int executions = 0;
                DelegateLlmTool tool = new(name: "save", description: "Save progress", action: (Func<string>)(() =>
                {
                    executions++;
                    return "saved";
                }));
                MeaiLlmClient client = MeaiLlmClient.CreateHttp(openAiSettings: settings,
                    settings: new CoreAISettingsOptions(),
                    logger: GameLoggerUnscopedFallback.Instance, supportsNativeToolCalling: false);
                LlmCompletionRequest request = new() { UserPayload = "save", Tools = new List<ILlmTool> { tool } };
                if (streaming)
                {
                    LlmStreamChunk terminal = null;
                    await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                        terminal = chunk;
                    Assert.IsNotNull(anObject: terminal);
                    Assert.IsTrue(condition: terminal.IsDone);
                    Assert.IsTrue(condition: string.IsNullOrEmpty(value: terminal.Error), message: terminal.Error);
                    Assert.IsTrue(
                        condition: terminal.ExecutedToolCalls.Any(call => call.Name == "save" && call.Success));
                }
                else
                {
                    LlmCompletionResult result = await client.CompleteAsync(request: request);
                    Assert.IsTrue(condition: result.Ok, message: result.Error);
                    Assert.IsTrue(condition: result.ExecutedToolCalls.Any(call => call.Name == "save" && call.Success));
                }

                Assert.AreEqual(expected: 1, actual: executions);
                Assert.AreEqual(expected: 2, actual: handler.Bodies.Count,
                    message: "The tool result must reach the follow-up completion.");
                foreach (JObject body in handler.Bodies)
                {
                    Assert.IsNull(anObject: body[propertyName: "tools"]);
                    Assert.IsNull(anObject: body[propertyName: "tool_choice"]);
                    Assert.IsNull(anObject: body[propertyName: "parallel_tool_calls"]);
                }
            }
            finally
            {
                MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task TextChannel_ArbitraryChatClient_ReceivesNoNativeOptionsButLocalToolStillRuns(bool streaming)
        {
            TextChannelChatClient provider = new();
            int executions = 0;
            DelegateLlmTool tool = new(name: "save", description: "Save progress", action: (Func<string>)(() =>
            {
                executions++;
                return "saved";
            }));
            MeaiLlmClient client = new(innerClient: provider, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: false);
            LlmCompletionRequest request = new() { UserPayload = "save", Tools = new List<ILlmTool> { tool } };
            if (streaming)
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                    Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error), message: chunk.Error);
            }
            else
            {
                LlmCompletionResult result = await client.CompleteAsync(request: request);
                Assert.IsTrue(condition: result.Ok, message: result.Error);
            }

            Assert.AreEqual(expected: 1, actual: executions);
            Assert.AreEqual(expected: 2, actual: provider.Options.Count);
            foreach (MEAI.ChatOptions options in provider.Options)
            {
                Assert.IsNull(anObject: options.Tools);
                Assert.IsNull(anObject: options.ToolMode);
                Assert.IsNull(anObject: options.AllowMultipleToolCalls);
            }
        }

        /// <summary>
        /// The text-channel wrapper is the native <c>ConfigureOptionsChatClient</c>, so the endpoint
        /// gets a CLONE with the tool channel stripped - including the raw passthrough copies in
        /// <c>AdditionalProperties</c> - while the caller's own options object is left intact for the
        /// invocation layer above.
        /// </summary>
        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task TextChannel_StripsRawToolPassthrough_WithoutTouchingCallerOptions(bool streaming)
        {
            OptionsCapturingChatClient provider = new();
            MEAI.ChatOptions callerOptions = new()
            {
                Tools = new List<MEAI.AITool>
                {
                    MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => "ok"),
                        options: new MEAI.AIFunctionFactoryOptions { Name = "save" })
                },
                ToolMode = MEAI.ChatToolMode.Auto,
                AllowMultipleToolCalls = true,
                AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                {
                    [key: "tools"] = "raw", [key: "tool_choice"] = "required", [key: "parallel_tool_calls"] = true,
                    [key: "temperature_override"] = 0.3f
                }
            };
            MEAI.IChatClient wrapped = MeaiLlmClient.StripNativeToolChannel(innerClient: provider);
            if (streaming)
                await foreach (MEAI.ChatResponseUpdate _ in wrapped.GetStreamingResponseAsync(
                                   messages: Array.Empty<MEAI.ChatMessage>(), options: callerOptions))
                {
                }
            else
                await wrapped.GetResponseAsync(messages: Array.Empty<MEAI.ChatMessage>(), options: callerOptions);

            MEAI.ChatOptions seen = provider.Options.Single();
            Assert.AreNotSame(expected: callerOptions, actual: seen);
            Assert.IsNull(anObject: seen.Tools);
            Assert.IsNull(anObject: seen.ToolMode);
            Assert.IsNull(anObject: seen.AllowMultipleToolCalls);
            Assert.IsFalse(condition: seen.AdditionalProperties.ContainsKey(key: "tools"));
            Assert.IsFalse(condition: seen.AdditionalProperties.ContainsKey(key: "tool_choice"));
            Assert.IsFalse(condition: seen.AdditionalProperties.ContainsKey(key: "parallel_tool_calls"));
            Assert.IsTrue(condition: seen.AdditionalProperties.ContainsKey(key: "temperature_override"));

            Assert.AreEqual(expected: 1, actual: callerOptions.Tools.Count,
                message: "The caller's options must survive untouched.");
            Assert.IsNotNull(anObject: callerOptions.ToolMode);
            Assert.IsTrue(condition: callerOptions.AdditionalProperties.ContainsKey(key: "tools"));
        }

        private sealed class OptionsCapturingChatClient : MEAI.IChatClient
        {
            public List<MEAI.ChatOptions> Options { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                Options.Add(item: options);
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "ok")));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Options.Add(item: options);
                await Task.CompletedTask;
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "ok");
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class TextChannelChatClient : MEAI.IChatClient
        {
            public List<MEAI.ChatOptions> Options { get; } = new();

            private string Next(MEAI.ChatOptions options)
            {
                Options.Add(item: options);
                return Options.Count == 1 ? "{\"name\":\"save\",\"arguments\":{}}" : "done";
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: Next(options: options))));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant,
                    content: Next(options: options));
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class TextChannelHttpHandler : System.Net.Http.HttpMessageHandler
        {
            public List<JObject> Bodies { get; } = new();

            protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(
                System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                JObject body = JObject.Parse(json: await request.Content.ReadAsStringAsync());
                Bodies.Add(item: body);
                string content = Bodies.Count == 1 ? "{\"name\":\"save\",\"arguments\":{}}" : "done";
                bool streaming = body[propertyName: "stream"]?.Value<bool>() == true;
                JObject message = new() { [propertyName: "role"] = "assistant", [propertyName: "content"] = content };
                JObject choice = new()
                {
                    [propertyName: streaming ? "delta" : "message"] = message, [propertyName: "finish_reason"] = "stop"
                };
                string json = new JObject { [propertyName: "choices"] = new JArray(content: choice) }.ToString();
                return new System.Net.Http.HttpResponseMessage(statusCode: System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(content: streaming
                            ? "data: " + json.Replace(oldValue: "\r", newValue: "")
                                  .Replace(oldValue: "\n", newValue: "") +
                              "\n\ndata: [DONE]\n\n"
                            : json, encoding: System.Text.Encoding.UTF8,
                        mediaType: streaming ? "text/event-stream" : "application/json")
                };
            }
        }


        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ToolBudgetFinalSummary_PreservesTypedRequestSettingsOnWire(bool streaming)
        {
            RequestShapingHandler handler = new(toolFirst: true);
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory =
                () => new System.Net.Http.HttpClient(handler: handler);
            try
            {
                OpenAiHttpOptions endpoint = new()
                {
                    ApiBaseUrl = "http://127.0.0.1:9/v1", Model = "test",
                    ReasoningDialect = LlmReasoningDialect.PassthroughEffort
                };
                MeaiLlmClient client = MeaiLlmClient.CreateHttp(openAiSettings: endpoint,
                    settings: new CoreAISettingsOptions(),
                    logger: GameLoggerUnscopedFallback.Instance, supportsNativeToolCalling: true);
                LlmCompletionRequest request = new()
                {
                    UserPayload = "Save once, then summarize.", MaxToolCallRoundtrips = 1,
                    MaxOutputTokens = 37, TemperatureOverride = 0.31f,
                    Reasoning = new LlmReasoningOptions(effort: LlmReasoningEffort.High, budgetTokens: 2048),
                    Sampling = new LlmSamplingOptions
                    {
                        TopP = 0.77f, Seed = 17, Stop = new[] { "END" },
                        FrequencyPenalty = 0.2f, PresencePenalty = 0.3f
                    },
                    Tools = new ILlmTool[]
                    {
                        new DelegateLlmTool(name: "save", description: "Save progress",
                            action: (Func<string>)(() => "saved"))
                    }
                };
                if (streaming)
                {
                    await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                        Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error), message: chunk.Error);
                }
                else
                {
                    LlmCompletionResult result = await client.CompleteAsync(request: request);
                    Assert.IsTrue(condition: result.Ok, message: result.Error);
                }

                Assert.AreEqual(expected: 2, actual: handler.Bodies.Count,
                    message: "The final summary must use one extra request.");
                foreach (JObject body in handler.Bodies)
                {
                    Assert.AreEqual(expected: "high", actual: (string)body[propertyName: "reasoning_effort"]);
                    Assert.AreEqual(expected: 0.31f, actual: (float)body[propertyName: "temperature"], delta: 0.0001f);
                    Assert.AreEqual(expected: 37, actual: (int)body[propertyName: "max_tokens"]);
                    Assert.AreEqual(expected: 0.77f, actual: (float)body[propertyName: "top_p"], delta: 0.0001f);
                    Assert.AreEqual(expected: 17, actual: (long)body[propertyName: "seed"]);
                    Assert.AreEqual(expected: "END", actual: (string)body[propertyName: "stop"][key: 0]);
                    Assert.AreEqual(expected: 0.2f, actual: (float)body[propertyName: "frequency_penalty"],
                        delta: 0.0001f);
                    Assert.AreEqual(expected: 0.3f, actual: (float)body[propertyName: "presence_penalty"],
                        delta: 0.0001f);
                }

                Assert.IsNull(anObject: handler.Bodies[index: 1][propertyName: "tools"]);
                Assert.AreEqual(expected: "none",
                    actual: (string)handler.Bodies[index: 1][propertyName: "tool_choice"]);
            }
            finally
            {
                MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task MaxResponseChars_CapsVisibleTextAndPreservesTerminalUsage(bool streaming)
        {
            RequestShapingHandler handler = new();
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory =
                () => new System.Net.Http.HttpClient(handler: handler);
            try
            {
                MeaiLlmClient client = MeaiLlmClient.CreateHttp(openAiSettings: new OpenAiHttpOptions
                        { ApiBaseUrl = "http://127.0.0.1:9/v1", Model = "test" },
                    settings: new CoreAISettingsOptions { MaxResponseChars = 5 },
                    logger: GameLoggerUnscopedFallback.Instance,
                    supportsNativeToolCalling: true);
                LlmCompletionRequest request = new() { UserPayload = "Answer." };
                string visible;
                int? reasoningTokens;
                if (streaming)
                {
                    List<string> parts = new();
                    LlmStreamChunk terminal = null;
                    await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                    {
                        parts.Add(item: chunk.Text ?? "");
                        terminal = chunk;
                    }

                    Assert.IsNotNull(anObject: terminal);
                    Assert.IsTrue(condition: terminal.IsDone);
                    Assert.AreEqual(expected: 13, actual: terminal.TotalTokens);
                    Assert.IsTrue(condition: string.IsNullOrEmpty(value: terminal.Error), message: terminal.Error);
                    visible = string.Concat(values: parts);
                    reasoningTokens = terminal.ReasoningTokens;
                }
                else
                {
                    LlmCompletionResult result = await client.CompleteAsync(request: request);
                    Assert.IsTrue(condition: result.Ok, message: result.Error);
                    visible = result.Content;
                    reasoningTokens = result.ReasoningTokens;
                }

                Assert.AreEqual(expected: "abcde\n\u2026[response truncated at 5 chars: +6 chars]", actual: visible);
                Assert.AreEqual(expected: 3, actual: reasoningTokens);
                JToken stream = handler.Bodies.Single()[propertyName: "stream"];
                if (streaming)
                    Assert.AreEqual(expected: true, actual: stream?.Value<bool>());
                else
                    Assert.IsNull(anObject: stream, message: "Non-streaming requests omit the stream field.");
            }
            finally
            {
                MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
            }
        }

        [Test]
        public async Task MaxResponseChars_SplitSurrogateKeepsOnlyAValidTextPrefix()
        {
            StreamingScriptedChatClient inner = new(new[] { "ab\uD83D", "\uDE00xx" });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions { MaxResponseChars = 3 }, supportsNativeToolCalling: true);
            List<string> parts = new();
            LlmStreamChunk terminal = null;
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                               { UserPayload = "Answer." }))
            {
                parts.Add(item: chunk.Text ?? "");
                terminal = chunk;
            }

            Assert.IsTrue(condition: terminal.IsDone);
            string visible = string.Concat(values: parts);
            Assert.AreEqual(expected: "ab\n\u2026[response truncated at 3 chars: +4 chars]", actual: visible);
            Assert.IsFalse(condition: visible.Any(predicate: char.IsSurrogate));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RuntimeHttpEndpoint_DisabledTemperatureOverrideOmitsStoredAssetValue(bool streaming)
        {
            OpenAiHttpLlmSettings endpoint = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            endpoint.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "http://127.0.0.1:9/v1",
                apiKey: "", model: "test",
                temperature: 0.7f, overrideTemperature: false);
            RequestShapingHandler handler = new();
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory =
                () => new System.Net.Http.HttpClient(handler: handler);
            try
            {
                MeaiLlmClient client = MeaiLlmClient.CreateHttp(openAiSettings: endpoint,
                    settings: new CoreAISettingsOptions { OverrideTemperature = false },
                    logger: GameLoggerUnscopedFallback.Instance, supportsNativeToolCalling: true);
                LlmCompletionRequest request = new() { UserPayload = "Answer." };
                if (streaming)
                {
                    await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                        Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error), message: chunk.Error);
                }
                else
                {
                    LlmCompletionResult result = await client.CompleteAsync(request: request);
                    Assert.IsTrue(condition: result.Ok, message: result.Error);
                }

                Assert.AreEqual(expected: 0.7f, actual: endpoint.Temperature);
                Assert.IsFalse(condition: endpoint.OverrideTemperature);
                Assert.IsNull(anObject: request.EffectiveTemperature);
                Assert.IsNull(anObject: handler.Bodies.Single()[propertyName: "temperature"]);
            }
            finally
            {
                MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
                UnityEngine.Object.DestroyImmediate(obj: endpoint);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RuntimeHttpEndpoint_BenchmarkTemperaturePointOneReachesWire(bool streaming)
        {
            OpenAiHttpLlmSettings endpoint = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            endpoint.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "http://127.0.0.1:9/v1",
                apiKey: "", model: "benchmark", temperature: 0.1f, maxTokens: 42);
            RequestShapingHandler handler = new();
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory =
                () => new System.Net.Http.HttpClient(handler: handler);
            try
            {
                MeaiLlmClient client = MeaiLlmClient.CreateHttp(openAiSettings: endpoint,
                    settings: new CoreAISettingsOptions
                        { Temperature = 0.9f, OverrideTemperature = true, MaxTokens = 99 },
                    logger: GameLoggerUnscopedFallback.Instance, supportsNativeToolCalling: true);
                LlmCompletionRequest request = new() { UserPayload = "Answer." };
                if (streaming)
                {
                    await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                    {
                    }
                }
                else
                {
                    LlmCompletionResult result = await client.CompleteAsync(request: request);
                    Assert.IsTrue(condition: result.Ok, message: result.Error);
                }

                JObject body = handler.Bodies.Single();
                Assert.AreEqual(expected: 0.1f, actual: (float)body[propertyName: "temperature"], delta: 0.0001f);
                Assert.AreEqual(expected: 42, actual: (int)body[propertyName: "max_tokens"]);
                Assert.AreEqual(expected: 0.1f, actual: request.EffectiveTemperature);
                Assert.AreEqual(expected: 42, actual: request.EffectiveMaxOutputTokens);
            }
            finally
            {
                MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
                UnityEngine.Object.DestroyImmediate(obj: endpoint);
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ServerManagedEndpoint_PreservesReasoningAndUnsetSamplingOverridesOnWire(bool streaming)
        {
            OpenAiHttpOptions endpoint = new()
            {
                ApiBaseUrl = "http://127.0.0.1:9/v1", Model = "managed",
                Temperature = 0.8f, OverrideTemperature = false,
                MaxTokens = 44, OverrideMaxTokens = false,
                ReasoningEffort = LlmReasoningEffort.High,
                ReasoningDialect = LlmReasoningDialect.OpenRouter
            };
            RequestShapingHandler handler = new();
            MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory =
                () => new System.Net.Http.HttpClient(handler: handler);
            try
            {
                ServerManagedLlmClient client = new(settings: endpoint,
                    coreSettings: new CoreAISettingsOptions { OverrideTemperature = false, MaxTokens = 0 },
                    logger: GameLoggerUnscopedFallback.Instance);
                LlmCompletionRequest request = new() { UserPayload = "Answer." };
                client.ResolveRequestSettings(request: request);
                Assert.AreEqual(expected: LlmReasoningEffort.High, actual: request.EffectiveReasoningEffort);
                Assert.AreEqual(expected: LlmReasoningDialect.OpenRouter, actual: request.EffectiveReasoningDialect);
                Assert.IsNull(anObject: request.EffectiveTemperature);
                Assert.IsNull(anObject: request.EffectiveMaxOutputTokens);
                if (streaming)
                {
                    await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                    {
                    }
                }
                else
                {
                    LlmCompletionResult result = await client.CompleteAsync(request: request);
                    Assert.IsTrue(condition: result.Ok, message: result.Error);
                }

                JObject body = handler.Bodies.Single();
                Assert.AreEqual(expected: "high", actual: (string)body[propertyName: "reasoning"]?["effort"]);
                Assert.IsNull(anObject: body[propertyName: "temperature"]);
                Assert.IsNull(anObject: body[propertyName: "max_tokens"]);
            }
            finally
            {
                MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory = null;
            }
        }

        private sealed class RequestShapingHandler : System.Net.Http.HttpMessageHandler
        {
            private readonly bool _toolFirst;
            public List<JObject> Bodies { get; } = new();

            public RequestShapingHandler(bool toolFirst = false)
            {
                _toolFirst = toolFirst;
            }

            protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(
                System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                JObject body = JObject.Parse(json: await request.Content.ReadAsStringAsync());
                Bodies.Add(item: body);
                bool streaming = body[propertyName: "stream"]?.Value<bool>() == true;
                bool call = _toolFirst && Bodies.Count == 1;
                JObject message = new()
                    { [propertyName: "role"] = "assistant", [propertyName: "content"] = call ? "" : "abcdefghijk" };
                if (call)
                    message[propertyName: "tool_calls"] = new JArray(content: new JObject
                    {
                        [propertyName: "index"] = 0, [propertyName: "id"] = "call_save",
                        [propertyName: "type"] = "function",
                        [propertyName: "function"] = new JObject
                            { [propertyName: "name"] = "save", [propertyName: "arguments"] = "{}" }
                    });
                JObject response = new()
                {
                    [propertyName: "model"] = "test",
                    [propertyName: "choices"] = new JArray(content: new JObject
                    {
                        [propertyName: "index"] = 0,
                        [propertyName: streaming ? "delta" : "message"] = message,
                        [propertyName: "finish_reason"] = call ? "tool_calls" : "stop"
                    }),
                    [propertyName: "usage"] = new JObject
                    {
                        [propertyName: "prompt_tokens"] = 5, [propertyName: "completion_tokens"] = 8,
                        [propertyName: "total_tokens"] = 13,
                        [propertyName: "completion_tokens_details"] =
                            new JObject { [propertyName: "reasoning_tokens"] = 3 }
                    }
                };
                string json = response.ToString(formatting: Newtonsoft.Json.Formatting.None);
                return new System.Net.Http.HttpResponseMessage(statusCode: System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(
                        content: streaming ? "data: " + json + "\n\ndata: [DONE]\n\n" : json,
                        encoding: System.Text.Encoding.UTF8,
                        mediaType: streaming ? "text/event-stream" : "application/json")
                };
            }
        }

        private sealed class RequestCaptureHandler : System.Net.Http.HttpMessageHandler
        {
            private SynchronizationContext _previousSynchronizationContext;

            /// <summary>
            /// WHY: a test here waits on a Task from the calling thread (Assert.ThrowsAsync/CatchAsync, or
            /// a blocking read of a Task local). Under Unity's SynchronizationContext the awaited
            /// continuation is posted back to the very thread the wait is holding, and the EditMode batch
            /// stops with no results file - silence, not a failure.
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

            private readonly Action<string> _capture;

            public RequestCaptureHandler(Action<string> capture)
            {
                _capture = capture;
            }

            protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(
                System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                _capture(obj: await request.Content.ReadAsStringAsync());
                return new System.Net.Http.HttpResponseMessage(statusCode: System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(
                        content: "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}]}")
                };
            }
        }

        [Test]
        public void CreateHttp_WithCoreAiSettings_ShouldNotThrow()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureHttpApi(baseUrl: "http://localhost:1234/v1", key: "", model: "test-model");

            OpenAiChatLlmClient client = new(settings: settings, supportsNativeToolCalling: true);

            Assert.IsNotNull(anObject: client);
            UnityEngine.Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void CompleteAsync_ProviderCancellation_PropagatesOperationCanceledException()
        {
            MeaiLlmClient client = new(innerClient: new CancellingChatClient(),
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);
            CancellationTokenSource cancellation = new();
            cancellation.Cancel();

            Assert.CatchAsync<OperationCanceledException>(async () =>
                await client.CompleteAsync(request: new LlmCompletionRequest
                {
                    AgentRoleId = "Role",
                    SystemPrompt = "sys",
                    UserPayload = "hi"
                }, cancellationToken: cancellation.Token));

            cancellation.Dispose();
        }

        [Test]
        public void BuildAIFunctions_ShouldCreateMemoryTool()
        {
            OpenAiHttpLlmSettings settings = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            settings.SetRuntimeConfiguration(useOpenAiCompatibleHttp: true, apiBaseUrl: "http://localhost:1234/v1",
                apiKey: "", model: "test-model");

            IGameLogger logger = GameLoggerUnscopedFallback.Instance;
            TestMemoryStore memoryStore = new();

            MeaiLlmClient client = MeaiLlmClient.CreateHttp(openAiSettings: settings,
                settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                logger: logger,
                supportsNativeToolCalling: true,
                memoryStore: memoryStore);

            List<ILlmTool> tools = new() { new MemoryLlmTool() };
            client.SetTools(tools: tools);

            UnityEngine.Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public async Task CompleteAsync_BindsExplicitAIFunctionToolContract()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = new List<ILlmTool> { new ExplicitFunctionTool(name: "explicit_tool") }
            }, cancellationToken: CancellationToken.None);

            Assert.IsNotNull(anObject: inner.LastOptions);
            Assert.IsNotNull(anObject: inner.LastOptions.Tools);
            Assert.That(actual: inner.LastOptions.Tools.Select(t => t.Name),
                expression: Does.Contain(expected: "explicit_tool"));
        }

        [Test]
        public async Task CompleteAsync_RequireSpecific_MapsToRequiredModeAndNarrowsTools()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = new List<ILlmTool>
                {
                    new ExplicitFunctionTool(name: "memory"),
                    new ExplicitFunctionTool(name: "execute_lua")
                },
                ForcedToolMode = LlmToolChoiceMode.RequireSpecific,
                RequiredToolName = "memory"
            }, cancellationToken: CancellationToken.None);

            // Local llama.cpp / LM Studio servers 400 on a specific-function tool_choice, so
            // RequireSpecific must map to "required" (RequireAny) with the tools narrowed to the single
            // forced tool - never a RequiredChatToolMode carrying a specific RequiredFunctionName.
            Assert.IsInstanceOf<MEAI.RequiredChatToolMode>(actual: inner.LastOptions?.ToolMode,
                message: "RequireSpecific must serialize as tool_choice=required, not a specific function.");
            Assert.IsNull(anObject: ((MEAI.RequiredChatToolMode)inner.LastOptions.ToolMode).RequiredFunctionName,
                message: "A specific-function tool_choice is rejected (HTTP 400) by local OpenAI-compatible servers.");
            Assert.IsNotNull(anObject: inner.LastOptions.Tools);
            Assert.AreEqual(expected: 1, actual: inner.LastOptions.Tools.Count,
                message: "The tools list must be narrowed to just the forced tool so 'required' forces exactly it.");
            Assert.AreEqual(expected: "memory", actual: inner.LastOptions.Tools[index: 0].Name);
        }

        [Test]
        public async Task CompleteAsync_NativeTools_AreCanonicalOrdinalByName()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = new List<ILlmTool>
                {
                    new ExplicitFunctionTool(name: "z_tool"),
                    new ExplicitFunctionTool(name: "a_tool")
                }
            }, cancellationToken: CancellationToken.None);

            Assert.IsNotNull(anObject: inner.LastOptions?.Tools);
            CollectionAssert.AreEqual(
                expected: new[] { "a_tool", "z_tool" },
                actual: inner.LastOptions.Tools.Select(t => t.Name).ToArray());
        }

        [Test]
        public async Task CompleteAsync_DoesNotBindLegacyDuckTypedCreateAIFunctionTool()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = new List<ILlmTool> { new LegacyDuckTypedFunctionTool(name: "legacy_tool") }
            }, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: inner.LastOptions == null ||
                                     inner.LastOptions.Tools == null ||
                                     inner.LastOptions.Tools.All(t => t.Name != "legacy_tool"),
                message:
                "Tools must opt into IAIFunctionLlmTool/IAIFunctionsLlmTool; CreateAIFunction duck typing should not bind.");
        }

        [Test]
        public async Task CompleteAsync_ReusesIdempotencyKey_OnSameRequestInstance()
        {
            HelloOnceChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "hi"
            };

            await client.CompleteAsync(request: request, cancellationToken: CancellationToken.None);
            string firstKey = request.IdempotencyKey;
            Assert.IsNotEmpty(aString: firstKey);

            await client.CompleteAsync(request: request, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: firstKey, actual: request.IdempotencyKey);
        }

        [Test]
        public async Task CompleteAsync_KeepsCallerProvidedIdempotencyKey()
        {
            HelloOnceChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);
            const string preset = "deadbeefcafebabe1122334455667788";
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "hi",
                IdempotencyKey = preset
            };

            await client.CompleteAsync(request: request, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: preset, actual: request.IdempotencyKey);
        }

        [Test]
        public async Task CompleteAsync_NormalizesTailSystemMessages_ForProviderCompatibility()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);

            await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Role",
                SystemPrompt = "root system",
                UserPayload = "current user",
                ChatHistory = new List<MEAI.ChatMessage>
                {
                    new(role: MEAI.ChatRole.User, content: "previous user"),
                    new(role: MEAI.ChatRole.System, content: "## Memory\nstable facts"),
                    new(role: MEAI.ChatRole.Assistant, content: "previous assistant")
                }
            }, cancellationToken: CancellationToken.None);

            Assert.IsNotNull(anObject: inner.LastMessages);
            Assert.AreEqual(expected: MEAI.ChatRole.System, actual: inner.LastMessages[index: 0].Role);
            Assert.AreEqual(expected: "root system", actual: inner.LastMessages[index: 0].Text);
            Assert.IsFalse(condition: inner.LastMessages.Skip(count: 1).Any(m => m.Role == MEAI.ChatRole.System),
                message: "OpenAI-compatible chat templates may reject system messages outside the first position.");
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: inner.LastMessages[index: 2].Role);
            StringAssert.Contains(expected: "System context update:", actual: inner.LastMessages[index: 2].Text);
            StringAssert.Contains(expected: "## Memory", actual: inner.LastMessages[index: 2].Text);
            Assert.AreEqual(expected: "current user", actual: inner.LastMessages[^1].Text);
        }

        [Test]
        public async Task CompleteStreamingAsync_NormalizesTailSystemMessages_ForProviderCompatibility()
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);

            await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "root system",
                               UserPayload = "current user",
                               ChatHistory = new List<MEAI.ChatMessage>
                               {
                                   new(role: MEAI.ChatRole.System, content: "## World State\nnear shop")
                               }
                           }, cancellationToken: CancellationToken.None))
            {
            }

            Assert.IsNotNull(anObject: inner.LastMessages);
            Assert.AreEqual(expected: MEAI.ChatRole.System, actual: inner.LastMessages[index: 0].Role);
            Assert.IsFalse(condition: inner.LastMessages.Skip(count: 1).Any(m => m.Role == MEAI.ChatRole.System),
                message: "Streaming must keep the same provider-safe message contract as CompleteAsync.");
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: inner.LastMessages[index: 1].Role);
            StringAssert.Contains(expected: "## World State", actual: inner.LastMessages[index: 1].Text);
            Assert.AreEqual(expected: "current user", actual: inner.LastMessages[^1].Text);
        }

        [Test]
        public async Task CompleteAndStreaming_MapSharedPrefixAndPersonalTailIdenticallyOffline()
        {
            LlmCompletionRequest studentA = BuildCacheLayeredTransportRequest(
                student: "Student A",
                availableTool: "tool_alpha",
                worldState: "world-a");
            LlmCompletionRequest studentB = BuildCacheLayeredTransportRequest(
                student: "Student B",
                availableTool: "tool_beta",
                worldState: "world-b");

            (List<MEAI.ChatMessage> aSync, string aSyncOutput) = await MapNonStreamingAsync(request: studentA);
            (List<MEAI.ChatMessage> aStream, string aStreamOutput) = await MapStreamingAsync(request: studentA);
            (List<MEAI.ChatMessage> bSync, string bSyncOutput) = await MapNonStreamingAsync(request: studentB);
            (List<MEAI.ChatMessage> bStream, string bStreamOutput) = await MapStreamingAsync(request: studentB);

            CollectionAssert.AreEqual(expected: MessageSignatures(messages: aSync),
                actual: MessageSignatures(messages: aStream));
            CollectionAssert.AreEqual(expected: MessageSignatures(messages: bSync),
                actual: MessageSignatures(messages: bStream));
            Assert.AreEqual(expected: "ok", actual: aSyncOutput);
            Assert.AreEqual(expected: "ok", actual: aStreamOutput);
            Assert.AreEqual(expected: "ok", actual: bSyncOutput);
            Assert.AreEqual(expected: "ok", actual: bStreamOutput);

            Assert.AreEqual(expected: MEAI.ChatRole.System, actual: aSync[index: 0].Role);
            Assert.AreEqual(expected: MEAI.ChatRole.System, actual: bSync[index: 0].Role);
            Assert.AreEqual(expected: aSync[index: 0].Text, actual: bSync[index: 0].Text,
                message: "The first provider system message is shared by stable role/prompt version, not by student.");
            Assert.AreEqual(expected: "shared role prefix", actual: aSync[index: 0].Text);
            StringAssert.DoesNotContain(expected: "Student A", actual: aSync[index: 0].Text);
            StringAssert.DoesNotContain(expected: "Student B", actual: bSync[index: 0].Text);
            Assert.IsFalse(condition: aSync.Skip(count: 1).Any(message => message.Role == MEAI.ChatRole.System));
            Assert.IsFalse(condition: bSync.Skip(count: 1).Any(message => message.Role == MEAI.ChatRole.System));

            string aTail = string.Join(separator: "\n", values: aSync.Skip(count: 1).Select(message => message.Text));
            string bTail = string.Join(separator: "\n", values: bSync.Skip(count: 1).Select(message => message.Text));
            StringAssert.Contains(expected: "Student A", actual: aTail);
            StringAssert.Contains(expected: "tool_alpha", actual: aTail);
            StringAssert.Contains(expected: "world-a", actual: aTail);
            StringAssert.Contains(expected: "Student B", actual: bTail);
            StringAssert.Contains(expected: "tool_beta", actual: bTail);
            StringAssert.Contains(expected: "world-b", actual: bTail);
            Assert.AreNotEqual(expected: aTail, actual: bTail);
            StringAssert.StartsWith(expected: "System context update:", actual: aSync[index: 1].Text);
            StringAssert.StartsWith(expected: "System context update:", actual: bSync[index: 1].Text);
            Assert.AreEqual(expected: "current user for Student A", actual: aSync[^1].Text);
            Assert.AreEqual(expected: "current user for Student B", actual: bSync[^1].Text);
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: aSync[^1].Role);
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: bSync[^1].Role);
        }

        [Test]
        public void ExtractCacheTokenCounts_MatchesProviderKeyVariants()
        {
            (int nullRead, int nullWrite) = MeaiLlmClient.ExtractCacheTokenCounts(additionalCounts: null);
            Assert.AreEqual(expected: 0, actual: nullRead);
            Assert.AreEqual(expected: 0, actual: nullWrite);

            MEAI.AdditionalPropertiesDictionary<long> counts = new()
            {
                [key: "cache_read_input_tokens"] = 11,
                [key: "CachedTokens"] = 7,
                [key: "cache_creation_input_tokens"] = 13,
                [key: "cache_create_tokens"] = 3,
                [key: "cache_write_tokens"] = 5,
                [key: "input_tokens"] = 999,
                [key: "prompt_cache_miss_tokens"] = 17
            };

            (int cacheRead, int cacheWrite) = MeaiLlmClient.ExtractCacheTokenCounts(additionalCounts: counts);

            Assert.AreEqual(expected: 18, actual: cacheRead);
            Assert.AreEqual(expected: 21, actual: cacheWrite);
        }

        [Test]
        public async Task CompleteAsync_MapsAdditionalCountsCacheTokens()
        {
            UsageChatClient inner = new(
                promptTokens: 100,
                completionTokens: 12,
                totalTokens: 112,
                cacheReadTokens: 80,
                cacheWriteTokens: 20);
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "hi"
            }, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: 100, actual: result.PromptTokens);
            Assert.AreEqual(expected: 12, actual: result.CompletionTokens);
            Assert.AreEqual(expected: 112, actual: result.TotalTokens);
            Assert.AreEqual(expected: 80, actual: result.CacheReadTokens);
            Assert.AreEqual(expected: 20, actual: result.CacheWriteTokens);
        }

        /// <summary>
        /// Cache counters have ONE carrier: <c>AdditionalCounts</c>. The OpenAI wire alias
        /// <c>prompt_tokens_details.cached_tokens</c> is therefore counted exactly once as a read, and
        /// a vendor <c>cache_creation_*</c> key exactly once as a write. There is no second typed
        /// carrier to double-count against or take precedence over (the typed
        /// <c>UsageDetails.CachedInputTokenCount</c> arrives only in Microsoft.Extensions.AI 10.x,
        /// above the consumer's 9.10.2 floor, and has no counterpart for cache WRITES in any version).
        /// </summary>
        [Test]
        public async Task CompleteAsync_CacheCountersComeFromAdditionalCountsExactlyOnce()
        {
            MEAI.ChatResponse response = ScriptedUsageChatClient.TextResponse(text: "answer", inputTokens: 100);
            response.Usage.AdditionalCounts = new MEAI.AdditionalPropertiesDictionary<long>
            {
                [key: "prompt_tokens_details.cached_tokens"] = 17,
                [key: "cache_creation_input_tokens"] = 9
            };
            MeaiLlmClient client = new(innerClient: new ScriptedUsageChatClient(response),
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);
            LlmCompletionResult result =
                await client.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "hi" });
            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: 17, actual: result.CacheReadTokens);
            Assert.AreEqual(expected: 9, actual: result.CacheWriteTokens);
        }

        [Test]
        public async Task CompleteAsync_MultipleMessages_OnlyFinalAssistantTextIsVisible()
        {
            MEAI.ChatResponse response = new(messages: new List<MEAI.ChatMessage>
            {
                new(role: MEAI.ChatRole.Assistant, content: "intermediate plan"),
                new(role: MEAI.ChatRole.Tool, content: "internal tool result"),
                new(role: MEAI.ChatRole.Assistant, content: "final answer")
            });
            MeaiLlmClient client = new(innerClient: new ScriptedUsageChatClient(response),
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);
            LlmCompletionResult result =
                await client.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "hi" });
            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "final answer", actual: result.Content);
        }

        /// <summary>
        /// The visible reply of one message is the native <c>ChatMessage.Text</c>: every
        /// <c>TextContent</c> of that message concatenated, with tool calls and reasoning left out.
        /// Guards the hand-rolled concatenation that used to sit here from coming back.
        /// <para>
        /// WHY the model answers TWICE here. The request carries no tools, so <c>lookup</c> in the first
        /// answer is an invented name bound to nothing. Since 7.39.0 that is not inert: CoreAI answers
        /// the invented call itself - with the list of tools that DO exist - writes its own
        /// assistant/tool pair into the history and asks the model again, because an answer nobody reads
        /// corrects nothing. The first answer therefore leaves the turn whole, text and reasoning
        /// included, and the SECOND response is the final assistant message this test measures. Scripting
        /// only one response made that legitimate roundtrip look like a defect ("ran out of responses").
        /// The two answers carry deliberately different text and reasoning, so the assertions also show
        /// that nothing from the discarded turn leaks into the visible reply.
        /// </para>
        /// </summary>
        [Test]
        public async Task CompleteAsync_FinalAssistantMessage_ConcatenatesTextPartsAndDropsNonText()
        {
            MEAI.ChatResponse discardedWithInventedCall = new(messages: new List<MEAI.ChatMessage>
            {
                new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextContent(text: "first attempt, discarded with the invented call."),
                    new MEAI.TextReasoningContent(text: "first thoughts"),
                    new MEAI.FunctionCallContent(callId: "call-1", name: "lookup",
                        arguments: new Dictionary<string, object>())
                })
            });
            MEAI.ChatResponse afterCorrection = new(messages: new List<MEAI.ChatMessage>
            {
                new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextContent(text: "visible one. "),
                    new MEAI.TextReasoningContent(text: "private chain of thought"),
                    new MEAI.TextContent(text: "visible two.")
                })
            });
            MeaiLlmClient client = new(
                innerClient: new ScriptedUsageChatClient(discardedWithInventedCall, afterCorrection),
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);
            LlmCompletionResult result =
                await client.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "hi" });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: "visible one. visible two.", actual: result.Content);
            Assert.AreEqual(expected: "private chain of thought", actual: result.ReasoningContent);
        }

        /// <summary>
        /// Streaming counterpart: a single update carrying several <c>TextContent</c> parts yields all
        /// of them, not just the first, because the text comes from the native
        /// <c>ChatResponseUpdate.Text</c>. Reasoning content is not <c>TextContent</c> and stays out of
        /// the visible stream.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_UpdateWithSeveralTextParts_EmitsAllOfThem()
        {
            MultiPartStreamingChatClient provider = new();
            MeaiLlmClient client = new(innerClient: provider, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);
            System.Text.StringBuilder visible = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { UserPayload = "hi" }))
            {
                Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error), message: chunk.Error);
                visible.Append(value: chunk.Text ?? "");
            }

            Assert.AreEqual(expected: "alpha beta", actual: visible.ToString());
        }

        [Test]
        public async Task CompleteStreamingAsync_GenerationProgress_YieldsAdditiveMarkerWithoutVisibleText()
        {
            GenerationProgressStreamingChatClient provider = new();
            MeaiLlmClient client = new(innerClient: provider, logger: new SilentProgressLogger(),
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);
            List<LlmStreamChunk> chunks = new();

            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { UserPayload = "hi" }))
                chunks.Add(item: chunk);

            List<LlmStreamChunk> progress = chunks.Where(c => c.GenerationInProgress).ToList();
            Assert.AreEqual(expected: 1, actual: progress.Count,
                message: "One backend liveness signal must surface as exactly one marker chunk.");
            Assert.AreEqual(expected: "", actual: progress[index: 0].Text ?? "");
            Assert.AreEqual(expected: "", actual: progress[index: 0].ReasoningText ?? "");
            Assert.IsFalse(condition: progress[index: 0].IsDone);
            Assert.IsFalse(condition: progress[index: 0].StartsNewMessage,
                message: "Liveness is not a message boundary.");
            Assert.AreEqual(expected: "hi", actual: string.Concat(values: chunks.Select(c => c.Text ?? "")));
            LlmStreamChunk firstVisible = chunks.First(c => !string.IsNullOrEmpty(value: c.Text));
            Assert.IsFalse(condition: firstVisible.StartsNewMessage,
                message: "Progress before the first word must not open a new message.");
            Assert.IsTrue(condition: chunks.Last().IsDone);
        }

        [Test]
        public void LlmStreamChunk_WithError_PreservesGenerationProgress()
        {
            LlmStreamChunk chunk = new() { GenerationInProgress = true, Text = "" };
            LlmStreamChunk rewritten = chunk.WithError(error: "cancelled", errorCode: LlmErrorCode.Cancelled);

            Assert.IsTrue(condition: rewritten.GenerationInProgress);
            Assert.AreEqual(expected: "cancelled", actual: rewritten.Error);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: rewritten.ErrorCode);
        }

        private sealed class SilentProgressLogger : IGameLogger
        {
            public void LogDebug(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogError(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }
        }

        private sealed class GenerationProgressStreamingChatClient : MEAI.IChatClient
        {
            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                MEAI.ChatResponseUpdate progress = new(role: MEAI.ChatRole.Assistant, content: "");
                if (progress.AdditionalProperties == null)
                    progress.AdditionalProperties = new MEAI.AdditionalPropertiesDictionary();

                progress.AdditionalProperties[key: MeaiOpenAiChatClient.GenerationProgressMetadataKey] =
                    MeaiOpenAiChatClient.GenerationProgressPhaseProcessing;
                yield return progress;
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "hi");
                await Task.Yield();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class MultiPartStreamingChatClient : MEAI.IChatClient
        {
            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "")
                {
                    Contents = new List<MEAI.AIContent>
                    {
                        new MEAI.TextContent(text: "alpha "),
                        new MEAI.TextReasoningContent(text: "private chain of thought"),
                        new MEAI.TextContent(text: "beta")
                    }
                };
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Tool, content: "tool chatter never shown");
                await Task.CompletedTask;
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        [TestCase("")]
        [TestCase("DONE: This was said before the tool ran.")]
        public async Task CompleteAsync_SuccessfulTurnEndingTool_DoesNotRequireVisibleText(string narration)
        {
            MEAI.ChatResponse response = new(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextContent(text: narration),
                    new MEAI.FunctionCallContent(callId: "finish-1", name: "finish",
                        arguments: new Dictionary<string, object>())
                }));
            MeaiLlmClient client = new(innerClient: new ScriptedUsageChatClient(response),
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);
            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                UserPayload = "finish",
                Tools = new List<ILlmTool> { new ExplicitFunctionTool(name: "finish", endsTurn: true) }
            });
            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.IsEmpty(aString: result.Content);
            Assert.IsEmpty(aString: result.FinalAssistantContent);
            Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count);
            Assert.IsTrue(condition: result.ExecutedToolCalls[index: 0].Success);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task OverlappingRequests_KeepToolNotificationsInTheirOwnRole(bool streaming)
        {
            TaskCompletionSource<bool> firstBindingEntered =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using ManualResetEventSlim releaseFirstBinding = new(initialState: false);
            System.Collections.Concurrent.ConcurrentDictionary<string, string> notifiedRoles = new();
            CoreAi.ToolExecutedHandler handler = (role, tool, arguments, result) => notifiedRoles[key: tool] = role;
            CoreAi.OnToolExecuted += handler;
            MeaiLlmClient client = new(innerClient: new RoleToolChatClient(),
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);
            LlmCompletionRequest firstRequest = new()
            {
                AgentRoleId = "first-role", UserPayload = "finish",
                Tools = new List<ILlmTool>
                    { new BindingBarrierTool(entered: firstBindingEntered, release: releaseFirstBinding) }
            };
            LlmCompletionRequest secondRequest = new()
            {
                AgentRoleId = "second-role", UserPayload = "finish",
                Tools = new List<ILlmTool> { new ExplicitFunctionTool(name: "second_tool", endsTurn: true) }
            };

            async Task CompleteRequestAsync(LlmCompletionRequest request)
            {
                if (streaming)
                {
                    await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                        Assert.IsTrue(condition: string.IsNullOrEmpty(value: chunk.Error), message: chunk.Error);
                }
                else
                {
                    LlmCompletionResult result = await client.CompleteAsync(request: request);
                    Assert.IsTrue(condition: result.Ok, message: result.Error);
                }
            }

            Task first = Task.Run(() => CompleteRequestAsync(request: firstRequest));
            try
            {
                Assert.AreSame(expected: firstBindingEntered.Task,
                    actual: await Task.WhenAny(firstBindingEntered.Task, Task.Delay(millisecondsDelay: 10000)),
                    message: "The first request must pause at its binding boundary before starting the second.");
                await CompleteRequestAsync(request: secondRequest);
                releaseFirstBinding.Set();
                await first;
                Assert.AreEqual(expected: "first-role", actual: notifiedRoles[key: "first_tool"]);
                Assert.AreEqual(expected: "second-role", actual: notifiedRoles[key: "second_tool"]);
            }
            finally
            {
                releaseFirstBinding.Set();
                try
                {
                    await first;
                }
                finally
                {
                    CoreAi.OnToolExecuted -= handler;
                }
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task CompleteStreamingAsync_TeachingJsonIsPreservedWhenUnknownOrQuoted(bool quoted)
        {
            string example = "{\"name\":\"" + (quoted ? "available_tool" : "unknown_tool") + "\",\"arguments\":{}}";
            string prefix = quoted ? "Example: `" : "Example: ";
            string suffix = quoted ? "` end" : " end";
            StreamingScriptedChatClient inner = new(new[] { prefix, example, suffix });
            MeaiLlmClient client = new(innerClient: inner,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: false,
                memoryStore: null);
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               UserPayload = "explain",
                               Tools = new List<ILlmTool> { new ExplicitFunctionTool(name: "available_tool") }
                           })) chunks.Add(item: chunk);

            Assert.AreEqual(expected: prefix + example + suffix,
                actual: string.Concat(values: chunks.Select(chunk => chunk.Text)));
            Assert.IsFalse(condition: chunks
                .SelectMany(chunk => chunk.ExecutedToolCalls ?? Array.Empty<LlmToolCallTrace>())
                .Any());
            Assert.AreEqual(expected: 1, actual: inner.StreamCalls);
        }

        [Test]
        public async Task CompleteStreamingAsync_MessageIdsSeparateVisibleMessagesAndHideInternalRoles()
        {
            IdentityStreamingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                               { UserPayload = "hi" }))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    chunks.Add(item: chunk);

            Assert.AreEqual(expected: "first second",
                actual: string.Concat(values: chunks.Select(chunk => chunk.Text)));
            Assert.AreEqual(expected: 1, actual: chunks.Count(chunk => chunk.StartsNewMessage));
            Assert.AreEqual(expected: "second", actual: chunks.Single(chunk => chunk.StartsNewMessage).Text);
        }

        [Test]
        public async Task CompleteAsync_EmptyTerminalResponseAfterToolUse_PreservesLastRoundtripPromptTokens()
        {
            ScriptedUsageChatClient inner = new(
                ScriptedUsageChatClient.TextResponse(
                    text: "{\"name\":\"explicit_tool\",\"arguments\":{}}", inputTokens: 50),
                ScriptedUsageChatClient.TextResponse(text: "", inputTokens: null),
                ScriptedUsageChatClient.TextResponse(text: "", inputTokens: null),
                ScriptedUsageChatClient.TextResponse(text: "", inputTokens: null),
                ScriptedUsageChatClient.TextResponse(text: "", inputTokens: null));
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: false, memoryStore: null);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = new List<ILlmTool> { new ExplicitFunctionTool(name: "explicit_tool") }
            }, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: result.ErrorCode);
            Assert.AreEqual(expected: 50, actual: result.LastRoundtripPromptTokens,
                message: "Terminal paths without usage must still carry the last roundtrip's prompt size.");
        }

        [Test]
        public async Task CompleteStreamingAsync_NoTools_YieldsOneChunkPerInnerUpdateBeforeTerminal()
        {
            StreamingScriptedChatClient inner = new(new[] { "a", "bb", "ccc" });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "PlainChat",
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = null
            };

            List<string> texts = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    texts.Add(item: chunk.Text);

            CollectionAssert.AreEqual(expected: new[] { "a", "bb", "ccc" }, actual: texts);
        }

        [Test]
        public async Task CompleteAsync_ReasoningContent_RemainsSeparateFromAnswer()
        {
            ReasoningChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "sys",
                UserPayload = "briefing"
            }, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "final note", actual: result.Content);
            Assert.AreEqual(expected: "draft reasoning", actual: result.ReasoningContent);
        }

        [Test]
        public async Task CompleteStreamingAsync_ReasoningDelta_NeverJoinsConsumerText()
        {
            // WHY: in a host the streaming consumer stored the reasoning as a note; the public Text
            // must be assembled from content only, and reasoning stays a separate diagnostic channel.
            ReasoningChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: true, memoryStore: null);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "sys",
                UserPayload = "briefing"
            };
            List<LlmStreamChunk> chunks = new();

            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: "final note",
                actual: string.Concat(values: chunks.Select(chunk => chunk.Text ?? "")));
            Assert.AreEqual(expected: "draft reasoning",
                actual: string.Concat(values: chunks.Select(chunk => chunk.ReasoningText ?? "")));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task CompleteStreamingAsync_SingleLargeInnerDelta_PreservesText(bool native)
        {
            const int len = 150;
            string blob = new(c: 'z', count: len);
            StreamingScriptedChatClient inner = new(new[] { blob });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: native,
                memoryStore: null);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "PlainChat",
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = null
            };

            List<string> texts = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    texts.Add(item: chunk.Text);

            Assert.AreEqual(expected: blob, actual: string.Concat(values: texts));
        }

        [Test]
        public async Task CompleteStreamingAsync_ToolJsonInStream_ExecutesToolAndReturnsFinalText()
        {
            StreamingScriptedChatClient inner = new(
                new[]
                {
                    "{\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"Saved from stream\"}}"
                },
                new[] { "Quiz created successfully." });

            StatefulMemoryStore memoryStore = new();
            StubCoreSettings settings = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: settings, supportsNativeToolCalling: false, memoryStore: memoryStore);

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "You are test agent.",
                UserPayload = "Create quiz",
                Tools = new List<ILlmTool> { new MemoryLlmTool() }
            };

            List<string> textChunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    textChunks.Add(item: chunk.Text);

            string full = string.Concat(values: textChunks);
            Assert.IsTrue(condition: memoryStore.TryLoad(roleId: "Teacher", state: out AgentMemoryState state));
            Assert.That(actual: state.Memory, expression: Does.Contain(expected: "Saved from stream"));
            Assert.That(actual: full, expression: Does.Contain(expected: "Quiz created successfully."));
            // Live streaming may surface the raw tool JSON in intermediate chunks before extraction finishes.
            Assert.GreaterOrEqual(arg1: inner.StreamCalls, arg2: 2,
                message: "Tool cycle should trigger second stream call.");
        }

        [Test]
        public async Task CompleteAsync_ToolExecutedThenFinalTextEmpty_StillReturnsExecutedToolCalls()
        {
            // Regression: MeaiLlmClient.CompleteAsync used to return early on an empty final assistant
            // response BEFORE copying functionClient.LastExecutedToolCalls into the result - so a turn
            // that successfully ran a tool but then trailed off into an empty response silently lost all
            // evidence that the tool ran (Ok=false, ExecutedToolCalls empty). Every terminal streaming
            // chunk and the success non-streaming path already carry these traces; the empty-response
            // non-streaming path must too.
            ScriptedNonStreamChatClient inner = new(
                responses: new[]
                {
                    "{\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"Saved before going blank\"}}",
                    ""
                });

            StatefulMemoryStore memoryStore = new();
            StubCoreSettings settings = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: settings, supportsNativeToolCalling: false, memoryStore: memoryStore);

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "You are test agent.",
                UserPayload = "Create quiz",
                Tools = new List<ILlmTool> { new MemoryLlmTool() }
            };

            LlmCompletionResult result =
                await client.CompleteAsync(request: request, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Ok,
                message: "Final empty assistant text should still surface as a failed turn.");
            Assert.IsTrue(condition: memoryStore.TryLoad(roleId: "Teacher", state: out AgentMemoryState state));
            Assert.That(actual: state.Memory, expression: Does.Contain(expected: "Saved before going blank"),
                message: "The tool call must have actually executed despite the empty final response.");
            Assert.IsNotNull(anObject: result.ExecutedToolCalls);
            Assert.IsTrue(condition: result.ExecutedToolCalls.Any(t => t.Name == "memory" && t.Success),
                message: "ExecutedToolCalls must carry the successful tool trace even when the wrapping turn errors.");
        }

        [Test]
        public async Task CompleteAsync_ToolExecutedThenProviderThrows_ReturnsFailureWithExecutedToolCalls()
        {
            ToolThenThrowChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: false,
                memoryStore: new StatefulMemoryStore());

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "sys",
                UserPayload = "save",
                Tools = new List<ILlmTool> { new MemoryLlmTool() }
            });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: result.ErrorCode);
            Assert.IsTrue(condition: result.ExecutedToolCalls.Any(t => t.Name == "memory" && t.Success));
        }

        [Test]
        public async Task CompleteStreamingAsync_ToolJsonWithVisiblePrefix_KeepsPrefixAndHidesJson()
        {
            StreamingScriptedChatClient inner = new(
                new[]
                {
                    "Working... {\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"Prefix persisted\"}}"
                },
                new[] { "Done." });

            StatefulMemoryStore memoryStore = new();
            StubCoreSettings settings = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: settings, supportsNativeToolCalling: false, memoryStore: memoryStore);

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "You are test agent.",
                UserPayload = "Create quiz",
                Tools = new List<ILlmTool> { new MemoryLlmTool() }
            };

            List<string> textChunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    textChunks.Add(item: chunk.Text);

            string full = string.Concat(values: textChunks);
            Assert.That(actual: full, expression: Does.Contain(expected: "Working..."));
            Assert.That(actual: full, expression: Does.Contain(expected: "Done."));
            // Intermediate chunks may still include the tool JSON shape before the text-only pass completes.
            Assert.IsTrue(condition: memoryStore.TryLoad(roleId: "Teacher", state: out AgentMemoryState state));
            Assert.That(actual: state.Memory, expression: Does.Contain(expected: "Prefix persisted"));
        }

        [Test]
        public async Task CompleteStreamingAsync_UnboundToolsRequested_ChunkedInner_YieldsPrefixThenStripsJson()
        {
            // Two prose deltas before the JSON so hybrid streaming yields two Text chunks; a single "Saved! "
            // delta would already be a full safe prefix and the final strip step dedupes to one chunk.
            StreamingScriptedChatClient inner = new(
                new[]
                {
                    "Saved", "! ", "{\"name\":\"memory\",\"arguments\":{\"action\":\"append\",\"content\":\"foo\"}}"
                });
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(), supportsNativeToolCalling: false, memoryStore: null);
            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "sys",
                UserPayload = "hi",
                Tools = new List<ILlmTool> { new MemoryLlmTool() }
            };

            List<string> texts = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    texts.Add(item: chunk.Text);

            Assert.GreaterOrEqual(arg1: texts.Count, arg2: 2,
                message: "Multiple inner prose deltas should surface as multiple streamed chunks before JSON.");
            string full = string.Concat(values: texts);
            Assert.AreEqual(expected: "Saved! ", actual: full);
            Assert.That(actual: full, expression: Does.Not.Contain(expected: "\"name\":\"memory\""));
        }

        [Test]
        public async Task CompleteStreamingAsync_TooManyToolIterations_ReturnsTerminalError()
        {
            string toolJson = "{\"name\":\"unavailable\",\"arguments\":{}}";
            StreamingScriptedChatClient inner = new(
                new[] { toolJson },
                new[] { toolJson },
                new[] { toolJson },
                new[] { toolJson },
                new[] { toolJson },
                new[] { toolJson });

            StubCoreSettings settings = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: settings, supportsNativeToolCalling: false);

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "You are test agent.",
                UserPayload = "Create quiz",
                Tools = new List<ILlmTool>
                {
                    new DelegateLlmTool(name: "unavailable", description: "Unavailable resource",
                        action: (Func<string>)(() => "{\"Success\":false,\"Error\":\"Resource unavailable\"}"))
                },
                MaxToolCallRoundtrips = 2
            };

            LlmStreamChunk last = null;
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
                last = chunk;

            Assert.IsNotNull(anObject: last);
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: last.Error),
                message: "An exhausted budget with no usable summary must report an error.");
            Assert.AreEqual(expected: request.MaxToolCallRoundtrips.Value + 1, actual: inner.StreamCalls,
                message: "Only the configured tool rounds and one tools-disabled summary may reach the provider.");
            Assert.AreNotEqual(expected: LlmErrorCode.None, actual: last.ErrorCode);
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(call => call.Name == "unavailable" && !call.Success));
        }

        [Test]
        public async Task
            CompleteStreamingAsync_TooManySuccessfulToolIterations_WithVisibleText_CompletesWithoutUserError()
        {
            StreamingScriptedChatClient inner = new(
                new[] { "Saved. ", MemoryToolJson(action: "append", content: "loop-1") },
                new[] { "Still saved. ", MemoryToolJson(action: "append", content: "loop-2") },
                new[] { "Progress saved. ", MemoryToolJson(action: "append", content: "loop-3") },
                new[] { "Summary saved. ", MemoryToolJson(action: "append", content: "loop-4") },
                new[] { "Done saved. ", MemoryToolJson(action: "append", content: "loop-5") },
                new[] { "Final saved. ", MemoryToolJson(action: "append", content: "loop-6") });

            StatefulMemoryStore memoryStore = new();
            StubCoreSettings settings = new();
            MeaiLlmClient client = new(innerClient: inner, logger: GameLoggerUnscopedFallback.Instance,
                settings: settings, supportsNativeToolCalling: false, memoryStore: memoryStore);

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "You are test agent.",
                UserPayload = "Save memory and summarize",
                Tools = new List<ILlmTool> { new MemoryLlmTool() }
            };

            List<string> texts = new();
            LlmStreamChunk last = null;
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
            {
                if (!string.IsNullOrEmpty(value: chunk.Text)) texts.Add(item: chunk.Text);

                last = chunk;
            }

            Assert.IsNotNull(anObject: last);
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: last.Error),
                message: $"Unexpected user-visible error: {last.Error}");
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(t => t.Success));
            Assert.That(actual: string.Concat(values: texts), expression: Does.Contain(expected: "Saved."));
        }

        private static string MemoryToolJson(string action, string content)
        {
            return "{\"name\":\"memory\",\"arguments\":{\"action\":\"" + action +
                   "\",\"content\":\"" + content + "\"}}";
        }

        private sealed class TestMemoryStore : IAgentMemoryStore
        {
            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = new AgentMemoryState { Memory = "" };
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
                return Array.Empty<ChatMessage>();
            }
        }

        private sealed class StatefulMemoryStore : IAgentMemoryStore
        {
            private readonly Dictionary<string, AgentMemoryState> _states = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                return _states.TryGetValue(key: roleId, value: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                _states[key: roleId] = state;
            }

            public void Clear(string roleId)
            {
                _states.Remove(key: roleId);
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

        private sealed class StubCoreSettings : ICoreAISettings
        {
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.1f;
            public int ContextWindowTokens => 4096;
            public int MaxLuaRepairRetries => 3;
            public int MaxToolCallRetries => 3;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxLlmRequestRetries => 2;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming => true;
        }

        private sealed class ExplicitFunctionTool : ILlmTool, IAIFunctionLlmTool
        {
            public ExplicitFunctionTool(string name, bool endsTurn = false)
            {
                Name = name;
                EndsTurn = endsTurn;
            }

            public string Name { get; }
            public bool EndsTurn { get; }
            public string Description => "Explicit MEAI function test tool.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public MEAI.AIFunction CreateAIFunction()
            {
                return MEAI.AIFunctionFactory.Create(
                    method: (Func<string>)(() => "{\"Success\":true}"),
                    options: new MEAI.AIFunctionFactoryOptions
                    {
                        Name = Name,
                        Description = Description
                    });
            }
        }

        private sealed class LegacyDuckTypedFunctionTool : ILlmTool
        {
            public LegacyDuckTypedFunctionTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "Legacy duck-typed MEAI function test tool.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public MEAI.AIFunction CreateAIFunction()
            {
                return MEAI.AIFunctionFactory.Create(
                    method: (Func<string>)(() => "{\"Success\":true}"),
                    options: new MEAI.AIFunctionFactoryOptions
                    {
                        Name = Name,
                        Description = Description
                    });
            }
        }

        private static LlmCompletionRequest BuildCacheLayeredTransportRequest(
            string student,
            string availableTool,
            string worldState)
        {
            return new LlmCompletionRequest
            {
                AgentRoleId = "Teacher",
                SystemPrompt = "shared role prefix",
                UserPayload = "current user for " + student,
                ChatHistory = new List<MEAI.ChatMessage>
                {
                    new(role: MEAI.ChatRole.System, content: "## Request System Instructions\nGuidance for " + student),
                    new(role: MEAI.ChatRole.System, content: "## Memory\nFacts for " + student),
                    new(role: MEAI.ChatRole.System,
                        content: "## Tool Availability (current request)\nAvailable tools:\n- " + availableTool),
                    new(role: MEAI.ChatRole.System, content: "## World State\n" + worldState)
                }
            };
        }

        private static async Task<(List<MEAI.ChatMessage> Messages, string Output)> MapNonStreamingAsync(
            LlmCompletionRequest request)
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);

            LlmCompletionResult result =
                await client.CompleteAsync(request: request, cancellationToken: CancellationToken.None);
            return (inner.LastMessages, result.Content);
        }

        private static async Task<(List<MEAI.ChatMessage> Messages, string Output)> MapStreamingAsync(
            LlmCompletionRequest request)
        {
            CapturingChatClient inner = new();
            MeaiLlmClient client = new(innerClient: inner,
                logger: GameLoggerUnscopedFallback.Instance,
                settings: new StubCoreSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);
            List<string> textChunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                               cancellationToken: CancellationToken.None))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    textChunks.Add(item: chunk.Text);

            return (inner.LastMessages, string.Concat(values: textChunks));
        }

        private static string[] MessageSignatures(IEnumerable<MEAI.ChatMessage> messages)
        {
            return messages.Select(message => message.Role + ":" + message.Text).ToArray();
        }

        private sealed class CapturingChatClient : MEAI.IChatClient
        {
            public string ResponseText { get; set; } = "ok";
            public string FunctionCallName { get; set; }
            public int Calls { get; private set; }
            public MEAI.ChatOptions LastOptions { get; private set; }
            public List<MEAI.ChatMessage> LastMessages { get; private set; }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                Calls++;
                LastOptions = options;
                LastMessages = chatMessages.ToList();
                MEAI.ChatMessage message = new(role: MEAI.ChatRole.Assistant, content: ResponseText);
                if (FunctionCallName != null)
                    message.Contents.Add(item: new MEAI.FunctionCallContent(
                        callId: "unsolicited", name: FunctionCallName, arguments: new Dictionary<string, object>()));
                return Task.FromResult(result: new MEAI.ChatResponse(message: message));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Calls++;
                LastOptions = options;
                LastMessages = chatMessages.ToList();
                MEAI.ChatResponseUpdate update = new(role: MEAI.ChatRole.Assistant, content: ResponseText);
                if (FunctionCallName != null)
                    update.Contents.Add(item: new MEAI.FunctionCallContent(
                        callId: "unsolicited", name: FunctionCallName, arguments: new Dictionary<string, object>()));
                yield return update;
                await Task.Yield();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        /// <summary>
        /// Streams one scripted update list per roundtrip, in order, and records the options and
        /// messages every roundtrip received; running out of scripts is a test failure, not a stop.
        /// </summary>
        private sealed class SequencedStreamingChatClient : MEAI.IChatClient
        {
            private readonly Queue<MEAI.ChatResponseUpdate[]> _scripts;

            public SequencedStreamingChatClient(params MEAI.ChatResponseUpdate[][] scripts)
            {
                _scripts = new Queue<MEAI.ChatResponseUpdate[]>(
                    collection: scripts ?? Array.Empty<MEAI.ChatResponseUpdate[]>());
            }

            public int Calls { get; private set; }
            public int CompletedStreams { get; private set; }
            public int DisposedStreams { get; private set; }

            public Func<CancellationToken, Task<MEAI.ChatResponse>> Summarize { get; set; }
            public Action<List<MEAI.ChatMessage>, MEAI.ChatOptions> CheckRequest { get; set; }
            public List<MEAI.ChatOptions> ObservedOptions { get; } = new();
            public List<List<MEAI.ChatMessage>> ObservedMessages { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Summarize?.Invoke(arg: cancellationToken) ?? throw new NotSupportedException();
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default) =>
                new TrackingStream(owner: this, source: ReadStreamAsync(chatMessages: chatMessages, options: options,
                    cancellationToken: cancellationToken));

            private async IAsyncEnumerable<MEAI.ChatResponseUpdate> ReadStreamAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Calls++;
                ObservedOptions.Add(item: options);
                ObservedMessages.Add(item: chatMessages.ToList());
                CheckRequest?.Invoke(arg1: ObservedMessages[^1], arg2: options);
                if (_scripts.Count == 0)
                    throw new InvalidOperationException(
                        message: "SequencedStreamingChatClient ran out of scripted roundtrips.");

                MEAI.ChatResponseUpdate[] updates = _scripts.Dequeue();
                if (updates == null)
                    throw new LlmClientException(message: "The request exceeds the context window.",
                        errorCode: LlmErrorCode.ContextLengthExceeded, httpStatus: 400);
                foreach (MEAI.ChatResponseUpdate update in updates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return update;
                    await Task.Yield();
                }
                CompletedStreams++;
            }

            private sealed class TrackingStream : IAsyncEnumerable<MEAI.ChatResponseUpdate>
            {
                private readonly SequencedStreamingChatClient _owner;
                private readonly IAsyncEnumerable<MEAI.ChatResponseUpdate> _source;

                internal TrackingStream(SequencedStreamingChatClient owner, IAsyncEnumerable<MEAI.ChatResponseUpdate> source)
                {
                    _owner = owner;
                    _source = source;
                }

                public IAsyncEnumerator<MEAI.ChatResponseUpdate> GetAsyncEnumerator(
                    CancellationToken cancellationToken = default) =>
                    new TrackingEnumerator(owner: _owner, source: _source.GetAsyncEnumerator(cancellationToken: cancellationToken));
            }

            private sealed class TrackingEnumerator : IAsyncEnumerator<MEAI.ChatResponseUpdate>
            {
                private readonly SequencedStreamingChatClient _owner;
                private readonly IAsyncEnumerator<MEAI.ChatResponseUpdate> _source;

                internal TrackingEnumerator(SequencedStreamingChatClient owner, IAsyncEnumerator<MEAI.ChatResponseUpdate> source)
                {
                    _owner = owner;
                    _source = source;
                }

                public MEAI.ChatResponseUpdate Current => _source.Current;
                public ValueTask<bool> MoveNextAsync() => _source.MoveNextAsync();

                public async ValueTask DisposeAsync()
                {
                    await _source.DisposeAsync();
                    _owner.DisposedStreams++;
                }
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class ReasoningChatClient : MEAI.IChatClient
        {
            public Task<MEAI.ChatResponse> GetResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                List<MEAI.AIContent> contents = new()
                {
                    new MEAI.TextReasoningContent(text: "draft reasoning"),
                    new MEAI.TextContent(text: "final note")
                };
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        contents: contents)));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                MEAI.ChatResponseUpdate reasoning = new(role: MEAI.ChatRole.Assistant, content: "")
                {
                    Contents = new List<MEAI.AIContent>
                    {
                        new MEAI.TextReasoningContent(text: "draft reasoning")
                    }
                };
                yield return reasoning;
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "final note");
                await Task.Yield();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        /// <summary>Minimal MEAI client for non-streaming completion tests.</summary>
        private sealed class HelloOnceChatClient : MEAI.IChatClient
        {
            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "ok")));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "x");
                await Task.Yield();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        /// <summary>Scripted non-streaming client with per-response usage for terminal-path tests.</summary>
        private sealed class ScriptedUsageChatClient : MEAI.IChatClient
        {
            private readonly Queue<MEAI.ChatResponse> _responses;

            public ScriptedUsageChatClient(params MEAI.ChatResponse[] responses)
            {
                _responses = new Queue<MEAI.ChatResponse>(collection: responses ?? Array.Empty<MEAI.ChatResponse>());
            }

            public static MEAI.ChatResponse TextResponse(string text, int? inputTokens)
            {
                MEAI.ChatResponse response =
                    new(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: text ?? string.Empty));
                if (inputTokens.HasValue)
                    response.Usage = new MEAI.UsageDetails
                    {
                        InputTokenCount = inputTokens.Value,
                        OutputTokenCount = 5,
                        TotalTokenCount = inputTokens.Value + 5
                    };

                return response;
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                if (_responses.Count == 0)
                    throw new InvalidOperationException(message: "ScriptedUsageChatClient ran out of responses.");

                return Task.FromResult(result: _responses.Dequeue());
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        /// <summary>Minimal MEAI client that returns usage details with provider-specific cache counts.</summary>
        private sealed class UsageChatClient : MEAI.IChatClient
        {
            private readonly int _promptTokens;
            private readonly int _completionTokens;
            private readonly int _totalTokens;
            private readonly int _cacheReadTokens;
            private readonly int _cacheWriteTokens;

            public UsageChatClient(
                int promptTokens,
                int completionTokens,
                int totalTokens,
                int cacheReadTokens,
                int cacheWriteTokens)
            {
                _promptTokens = promptTokens;
                _completionTokens = completionTokens;
                _totalTokens = totalTokens;
                _cacheReadTokens = cacheReadTokens;
                _cacheWriteTokens = cacheWriteTokens;
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                MEAI.ChatResponse response =
                    new(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "ok"))
                    {
                        Usage = new MEAI.UsageDetails
                        {
                            InputTokenCount = _promptTokens,
                            OutputTokenCount = _completionTokens,
                            TotalTokenCount = _totalTokens,
                            AdditionalCounts = new MEAI.AdditionalPropertiesDictionary<long>
                            {
                                [key: "cache_read_input_tokens"] = _cacheReadTokens,
                                [key: "cache_creation_input_tokens"] = _cacheWriteTokens
                            }
                        }
                    };
                return Task.FromResult(result: response);
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "x");
                await Task.Yield();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        /// <summary>Non-streaming scripted client: returns each queued text response in order, one per call.</summary>
        private sealed class ScriptedNonStreamChatClient : MEAI.IChatClient
        {
            private readonly Queue<string> _responses;

            public ScriptedNonStreamChatClient(params string[] responses)
            {
                _responses = new Queue<string>(collection: responses ?? Array.Empty<string>());
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                string text = _responses.Count > 0 ? _responses.Dequeue() : "";
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: text)));
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class CancellingChatClient : MEAI.IChatClient
        {
            public Task<MEAI.ChatResponse> GetResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new OperationCanceledException(token: cancellationToken);
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class ToolThenThrowChatClient : MEAI.IChatClient
        {
            private int _calls;

            public Task<MEAI.ChatResponse> GetResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                _calls++;
                if (_calls == 1)
                {
                    string toolJson = MemoryToolJson(action: "append", content: "saved-once");
                    return Task.FromResult(result: new MEAI.ChatResponse(
                        message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: toolJson)));
                }

                throw new LlmClientException(
                    message: "provider unavailable after tool",
                    errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503);
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class BindingBarrierTool : ILlmTool, IAIFunctionLlmTool
        {
            private readonly TaskCompletionSource<bool> _entered;
            private readonly ManualResetEventSlim _release;

            public BindingBarrierTool(TaskCompletionSource<bool> entered, ManualResetEventSlim release)
            {
                _entered = entered;
                _release = release;
            }

            public string Name => "first_tool";
            public string Description => "Completes the first request.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
            public bool EndsTurn => true;

            public MEAI.AIFunction CreateAIFunction()
            {
                _entered.TrySetResult(result: true);
                if (!_release.Wait(timeout: TimeSpan.FromSeconds(value: 15)))
                    throw new TimeoutException(message: "Binding barrier was not released.");
                return MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => "ok"), name: Name);
            }
        }

        private sealed class RoleToolChatClient : MEAI.IChatClient
        {
            private static MEAI.FunctionCallContent Call(MEAI.ChatOptions options)
            {
                string name = options.Tools.OfType<MEAI.AIFunction>().First().Name;
                return new MEAI.FunctionCallContent(callId: name + "-call", name: name,
                    arguments: new Dictionary<string, object>());
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(
                    role: MEAI.ChatRole.Assistant,
                    contents: new List<MEAI.AIContent> { Call(options: options) })));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "")
                    { Contents = new List<MEAI.AIContent> { Call(options: options) } };
                await Task.CompletedTask;
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class IdentityStreamingChatClient : MEAI.IChatClient
        {
            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.System, content: "hidden system")
                    { MessageId = "system" };
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "first ")
                    { MessageId = "a" };
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Tool, content: "hidden tool")
                    { MessageId = "tool" };
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "second")
                    { MessageId = "b" };
                await Task.CompletedTask;
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class StreamingScriptedChatClient : MEAI.IChatClient
        {
            private readonly Queue<string[]> _streamScripts;
            public int StreamCalls { get; private set; }

            public StreamingScriptedChatClient(params string[][] streamScripts)
            {
                _streamScripts = new Queue<string[]>(collection: streamScripts ?? Array.Empty<string[]>());
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "")));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamCalls++;
                if (_streamScripts.Count == 0) yield break;

                string[] chunks = _streamScripts.Dequeue();
                foreach (string chunk in chunks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: chunk);
                    await Task.Yield();
                }
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// Tests for the hardened TryExtractToolCallsFromText parser.
    /// Covers: multi-tool, code block false-positives, partial JSON, edge cases.
    /// </summary>
    [TestFixture]
    public sealed class TryExtractToolCallsFromTextTests
    {
        [Test]
        public void SingleToolCall_ExtractedCorrectly()
        {
            string text =
                "Here is the result: {\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"hello\"}}";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count);
            Assert.AreEqual(expected: "memory", actual: calls[index: 0].Name);
            Assert.That(actual: cleaned, expression: Does.Contain(expected: "Here is the result:"));
            Assert.That(actual: cleaned, expression: Does.Not.Contain(expected: "\"name\":\"memory\""));
        }

        [Test]
        public void PseudoActionWrite_QwenStyle_ExtractedAsMemory()
        {
            string text =
                "Action=write content=\"Final exam is on June 15th.\" memory_type=\"text\" action=\"write\"";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count);
            Assert.AreEqual(expected: "memory", actual: calls[index: 0].Name);
            Assert.AreEqual(expected: "write", actual: calls[index: 0].Arguments[key: "action"]?.ToString());
            Assert.That(actual: calls[index: 0].Arguments[key: "content"]?.ToString(),
                expression: Does.Contain(expected: "June 15"));
            Assert.That(actual: cleaned, expression: Does.Not.Contain(expected: "Action=write"));
        }

        [Test]
        public void PseudoActionWrite_WithProsePrefix_StripsPseudoTailOnly()
        {
            string text = "Okay. Action=write content=\"hello\"";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count);
            Assert.That(actual: cleaned, expression: Does.Contain(expected: "Okay."));
            Assert.That(actual: cleaned, expression: Does.Not.Contain(expected: "Action=write"));
        }

        [Test]
        public void MultipleToolCalls_AllExtracted()
        {
            string text =
                "{\"name\":\"tool_a\",\"arguments\":{\"x\":1}} some text {\"name\":\"tool_b\",\"arguments\":{\"y\":2}}";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 2, actual: calls.Count);
            Assert.AreEqual(expected: "tool_a", actual: calls[index: 0].Name);
            Assert.AreEqual(expected: "tool_b", actual: calls[index: 1].Name);
            Assert.That(actual: cleaned, expression: Does.Contain(expected: "some text"));
        }

        [Test]
        public void JsonInCodeBlock_NotExtracted()
        {
            string text =
                "Here is an example:\n```json\n{\"name\":\"memory\",\"arguments\":{\"action\":\"read\"}}\n```\nDone.";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsFalse(condition: found, message: "JSON inside code blocks should be ignored");
            Assert.AreEqual(expected: 0, actual: calls.Count);
        }

        [Test]
        public void MalformedJson_GracefullySkipped()
        {
            string text = "Partial: {\"name\":\"tool\",\"arguments\":{\"broken";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsFalse(condition: found, message: "Unclosed JSON should not produce tool calls");
            Assert.AreEqual(expected: 0, actual: calls.Count);
        }

        [Test]
        public void JsonWithoutNameAndArguments_NotExtracted()
        {
            string text = "Config: {\"key\":\"value\",\"count\":42}";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsFalse(condition: found, message: "Regular JSON without name+arguments keys should be ignored");
        }

        [Test]
        public void EmptyText_ReturnsFalse()
        {
            Assert.IsFalse(
                condition: MeaiLlmClient.TryExtractToolCallsFromText(text: "", toolCalls: out _, cleanedText: out _));
            Assert.IsFalse(
                condition: MeaiLlmClient.TryExtractToolCallsFromText(text: null, toolCalls: out _, cleanedText: out _));
            Assert.IsFalse(
                condition: MeaiLlmClient.TryExtractToolCallsFromText(text: "   ", toolCalls: out _,
                    cleanedText: out _));
        }

        [Test]
        public void NestedBracesInArguments_HandledCorrectly()
        {
            string text = "{\"name\":\"config\",\"arguments\":{\"data\":{\"nested\":true}}}";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count);
            Assert.AreEqual(expected: "config", actual: calls[index: 0].Name);
        }

        [Test]
        public void StripCodeBlocks_PreservesPositions()
        {
            string text = "Before ```code``` After";
            string stripped = MeaiLlmClient.StripCodeBlocks(text: text);

            Assert.AreEqual(expected: text.Length, actual: stripped.Length,
                message: "Stripped text should have same length");
            Assert.That(actual: stripped, expression: Does.StartWith(expected: "Before "));
            Assert.That(actual: stripped, expression: Does.EndWith(expected: " After"));
        }

        [Test]
        public void IsValidToolCallJson_RequiresBothKeys()
        {
            Assert.IsTrue(condition: MeaiLlmClient.IsValidToolCallJson(json: "{\"name\":\"x\",\"arguments\":{}}"));
            Assert.IsFalse(condition: MeaiLlmClient.IsValidToolCallJson(json: "{\"name\":\"x\"}"));
            Assert.IsFalse(condition: MeaiLlmClient.IsValidToolCallJson(json: "{\"arguments\":{}}"));
            Assert.IsFalse(condition: MeaiLlmClient.IsValidToolCallJson(json: ""));
        }

        [Test]
        public void FindToolCallJsonSpans_MultipleSpans()
        {
            string text = "A {\"name\":\"a\",\"arguments\":{}} B {\"name\":\"b\",\"arguments\":{\"x\":1}}";
            List<MeaiLlmClient.JsonSpan> spans = MeaiLlmClient.FindToolCallJsonSpans(text: text);

            Assert.AreEqual(expected: 2, actual: spans.Count);
        }

        [Test]
        public void ToolCallWithStringContainingBraces_HandledCorrectly()
        {
            string text = "{\"name\":\"tool\",\"arguments\":{\"code\":\"function() { return {}; }\"}}";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count);
            Assert.AreEqual(expected: "tool", actual: calls[index: 0].Name);
        }

        [Test]
        public void ToolCallInMiddleOfLongText_PrefixAndSuffixPreserved()
        {
            // Real-world pattern: model writes text, then tool call JSON, then nothing
            string prefix = "I will save this to memory now. ";
            string json = "{\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"save me\"}}";
            string suffix = " Done processing.";
            string text = prefix + json + suffix;

            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count);
            Assert.That(actual: cleaned, expression: Does.Contain(expected: "I will save this to memory now."));
            Assert.That(actual: cleaned, expression: Does.Contain(expected: "Done processing."));
            Assert.That(actual: cleaned, expression: Does.Not.Contain(expected: "\"name\":\"memory\""));
        }

        [Test]
        public void CodeBlockFollowedByRealToolCall_OnlyRealCallExtracted()
        {
            // Model shows an example in code block, then makes a real call
            string text =
                "Here is an example:\n```json\n{\"name\":\"memory\",\"arguments\":{\"action\":\"read\"}}\n```\n" +
                "Now I will actually call it:\n" +
                "{\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"real\"}}";

            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found, message: "Should extract the real call outside the code block");
            Assert.AreEqual(expected: 1, actual: calls.Count,
                message: "Only the non-code-block call should be extracted");
            Assert.AreEqual(expected: "write", actual: calls[index: 0].Arguments?["action"]?.ToString());
        }

        [Test]
        public void ToolCallWithArrayArguments_ExtractedCorrectly()
        {
            string text = "{\"name\":\"batch_tool\",\"arguments\":{\"items\":[1,2,3],\"mode\":\"sync\"}}";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count);
            Assert.AreEqual(expected: "batch_tool", actual: calls[index: 0].Name);
        }

        [Test]
        public void BacktickCitedSchemaExample_NotExtracted()
        {
            // Parity with the portable extractor: inline-code JSON is a citation, not a command.
            string text =
                "Use `{\"name\":\"memory\",\"arguments\":{\"action\":\"clear\"}}` to clear your memory.";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string _);

            Assert.IsFalse(condition: found, message: "Backtick-cited JSON must not execute.");
            Assert.AreEqual(expected: 0, actual: calls.Count);
        }

        [Test]
        public void QuoteWrappedSchemaExample_NotExtracted()
        {
            string text =
                "The docs show '{\"name\":\"memory\",\"arguments\":{\"action\":\"clear\"}}' as the format.";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string _);

            Assert.IsFalse(condition: found, message: "JSON wrapped in matching quotes is a citation, not a command.");
            Assert.AreEqual(expected: 0, actual: calls.Count);
        }

        [Test]
        public void PlaceholderToolName_NotExtracted()
        {
            string text = "Reply with {\"name\":\"<tool_name>\",\"arguments\":{}} to call a tool.";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string _);

            Assert.IsFalse(condition: found, message: "Placeholder tool names are schema examples, not commands.");
            Assert.IsFalse(
                condition: MeaiLlmClient.IsValidToolCallJson(json: "{\"name\":\"<tool_name>\",\"arguments\":{}}"),
                message: "IsValidToolCallJson must require the exact tool-call shape (identifier-like name).");
        }

        [Test]
        public void CitedExamplePlusRealCall_OnlyRealCallExtracted()
        {
            string text =
                "Example: `{\"name\":\"memory\",\"arguments\":{\"action\":\"read\"}}` and now " +
                "{\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"real\"}}";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count, message: "Only the non-cited call should be extracted.");
            Assert.AreEqual(expected: "write", actual: calls[index: 0].Arguments?["action"]?.ToString());
            Assert.That(actual: cleaned, expression: Does.Contain(expected: "`"),
                message: "The cited example must stay in the cleaned text.");
        }

        [Test]
        public void CleanedText_IsTrimmable_NoLeadingTrailingJson()
        {
            // Tool call at very start of text — cleaned should not start with JSON
            string text =
                "{\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"x\"}} Here is my answer.";
            bool found = MeaiLlmClient.TryExtractToolCallsFromText(text: text,
                toolCalls: out List<MEAI.FunctionCallContent> calls,
                cleanedText: out string cleaned);

            Assert.IsTrue(condition: found);
            Assert.That(actual: cleaned.TrimStart(), expression: Does.Not.StartWith(expected: "{\"name\""),
                message: "Cleaned text should not start with JSON tool call");
            Assert.That(actual: cleaned, expression: Does.Contain(expected: "Here is my answer."));
        }
    }

    /// <summary>
    /// Unit coverage for the Kilo/Cline-style on-the-fly hybrid hold helpers
    /// (<see cref="MeaiLlmClient.GetHybridSafeSegments"/> / <see cref="MeaiLlmClient.GetHybridUnemittedSuffix"/>),
    /// which keep prose streaming live before AND after a tool call instead of buffering the whole turn.
    /// </summary>
    public sealed class HybridSafeSegmentsTests
    {
        private const string ToolJson = "{\"name\":\"memory\",\"arguments\":{\"action\":\"read\"}}";

        [Test]
        public void GetHybridSafeSegments_ProseToolProse_SplitsIntoThreeSegmentsAndStreamsTrailingProse()
        {
            string text = "P " + ToolJson + " Q";
            List<MeaiLlmClient.HybridProseSegment> segments =
                MeaiLlmClient.GetHybridSafeSegments(text: text, exclusiveSafeEnd: out int safeEnd);

            Assert.AreEqual(expected: 3, actual: segments.Count, message: "Expected prose / tool-json / prose.");
            Assert.IsFalse(condition: segments[index: 0].IsToolJson);
            Assert.AreEqual(expected: "P ",
                actual: text.Substring(startIndex: segments[index: 0].Start, length: segments[index: 0].Length));
            Assert.IsTrue(condition: segments[index: 1].IsToolJson,
                message: "Middle span is the hidden tool-call JSON.");
            Assert.IsFalse(condition: segments[index: 2].IsToolJson,
                message: "Trailing prose must resume live after the tool call.");
            Assert.AreEqual(expected: " Q",
                actual: text.Substring(startIndex: segments[index: 2].Start, length: segments[index: 2].Length));
            Assert.AreEqual(expected: text.Length, actual: safeEnd,
                message: "A fully-closed turn has no pending hold.");
        }

        [Test]
        public void GetHybridSafeSegments_IncompleteBraceAtEnd_HoldsFromOpenBrace()
        {
            string text = "Hi {\"name\":\"x\",\"argu";
            List<MeaiLlmClient.HybridProseSegment> segments =
                MeaiLlmClient.GetHybridSafeSegments(text: text, exclusiveSafeEnd: out int safeEnd);

            Assert.AreEqual(expected: 1, actual: segments.Count);
            Assert.IsFalse(condition: segments[index: 0].IsToolJson);
            Assert.AreEqual(expected: "Hi ",
                actual: text.Substring(startIndex: segments[index: 0].Start, length: segments[index: 0].Length));
            Assert.AreEqual(expected: text.IndexOf(value: '{'), actual: safeEnd,
                message: "Output is held from the first still-open brace.");
        }

        [Test]
        public void GetHybridSafeSegments_NonToolClosedObject_StreamsWholeTextAsProse()
        {
            string text = "Use { \"a\": 1 } now";
            List<MeaiLlmClient.HybridProseSegment> segments =
                MeaiLlmClient.GetHybridSafeSegments(text: text, exclusiveSafeEnd: out int safeEnd);

            Assert.AreEqual(expected: 1, actual: segments.Count, message: "A non-tool {...} must not be hidden.");
            Assert.IsFalse(condition: segments[index: 0].IsToolJson);
            Assert.AreEqual(expected: text,
                actual: text.Substring(startIndex: segments[index: 0].Start, length: segments[index: 0].Length));
            Assert.AreEqual(expected: text.Length, actual: safeEnd);
        }

        [Test]
        public void GetHybridSafeSegments_TwoToolCalls_PreservesProseBetweenThem()
        {
            string text = "A " + ToolJson + " B " + ToolJson + " C";
            List<MeaiLlmClient.HybridProseSegment> segments =
                MeaiLlmClient.GetHybridSafeSegments(text: text, exclusiveSafeEnd: out int safeEnd);

            int toolSpans = segments.Count(s => s.IsToolJson);
            Assert.AreEqual(expected: 2, actual: toolSpans, message: "Both text-shaped tool calls are hidden.");

            string prose = string.Concat(values: segments
                .Where(s => !s.IsToolJson)
                .Select(s => text.Substring(startIndex: s.Start, length: s.Length)));
            Assert.AreEqual(expected: "A  B  C", actual: prose,
                message: "Prose between two tool calls must not be lost.");
            Assert.AreEqual(expected: text.Length, actual: safeEnd);
        }

        [Test]
        public void GetHybridSafeSegments_Empty_ReturnsNoSegments()
        {
            List<MeaiLlmClient.HybridProseSegment> segments =
                MeaiLlmClient.GetHybridSafeSegments(text: "", exclusiveSafeEnd: out int safeEnd);
            Assert.IsEmpty(collection: segments);
            Assert.AreEqual(expected: 0, actual: safeEnd);
        }

        [Test]
        public void GetHybridUnemittedSuffix_StripsHeldToolJson_ReturnsTrailingProse()
        {
            string visible = "ok " + ToolJson + " bye";
            string? suffix =
                MeaiLlmClient.GetHybridUnemittedSuffix(visibleText: visible, hybridRawExclusiveEndEmitted: 3);

            Assert.IsNotNull(anObject: suffix);
            Assert.That(actual: suffix, expression: Does.Contain(expected: "bye"));
            Assert.That(actual: suffix, expression: Does.Not.Contain(expected: "\"name\""),
                message: "Held tool-call JSON must be stripped.");
        }

        [Test]
        public void GetHybridUnemittedSuffix_CursorAtOrPastEnd_ReturnsNull()
        {
            Assert.IsNull(
                anObject: MeaiLlmClient.GetHybridUnemittedSuffix(visibleText: "abc", hybridRawExclusiveEndEmitted: 3));
            Assert.IsNull(
                anObject: MeaiLlmClient.GetHybridUnemittedSuffix(visibleText: "abc", hybridRawExclusiveEndEmitted: 9));
        }

        [Test]
        public void GetHybridUnemittedSuffix_WhitespaceOnlyTail_ReturnsNull()
        {
            Assert.IsNull(anObject: MeaiLlmClient.GetHybridUnemittedSuffix(visibleText: "ok    ",
                hybridRawExclusiveEndEmitted: 2));
        }

        [Test]
        public void FailedToolRetryDetail_LongPlainText_ClippedWithCount_AndLogged()
        {
            using FailedToolLogCapture log = new();

            string detail = MeaiLlmClient.ClipFailedToolDetail(
                toolName: "flaky_tool", detail: new string(c: 'f', count: 300));

            Assert.AreEqual(expected: new string(c: 'f', count: 240) + "…[+60 chars]", actual: detail);
            StringAssert.Contains(
                expected:
                "Failed tool 'flaky_tool' detail clipped in the retry instruction: 300 chars total -> 240 kept, 60 dropped.",
                actual: log.Lines.Single(l => l.Contains(value: "flaky_tool")));
        }

        /// <summary>
        /// A JSON <c>error</c> went to the model whole before 7.46.0; the release about cuts must not add one.
        /// </summary>
        [Test]
        public void FailedToolRetryDetail_LongJsonError_GoesWhole_AndIsNotLogged()
        {
            using FailedToolLogCapture log = new();
            string error = new(c: 'j', count: 600);

            string detail = MeaiLlmClient.ClipFailedToolDetail(
                toolName: "json_tool", detail: "{\"error\":\"" + error + "\"}");

            Assert.AreEqual(expected: error, actual: detail);
            Assert.IsFalse(condition: log.Lines.Any(l => l.Contains(value: "json_tool")));
            Assert.AreEqual(expected: error,
                actual: AiOrchestrator.ExtractToolTraceMessage(detail: "{\"message\":\"" + error + "\"}"));
        }

        /// <summary>Captures CoreAI log lines for one test and restores the previous log.</summary>
        private sealed class FailedToolLogCapture : Logging.ILog, IDisposable
        {
            private readonly Logging.ILog _previous = Logging.Log.Instance;

            public FailedToolLogCapture()
            {
                Logging.Log.Instance = this;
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
                Logging.Log.Instance = _previous;
            }
        }
    }
#endif
}
