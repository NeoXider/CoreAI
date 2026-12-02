#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using MEAI = Microsoft.Extensions.AI;
using NUnit.Framework;
using Newtonsoft.Json.Linq;

namespace CoreAI.Tests.EditMode
{
    public sealed class MeaiOpenAiChatClientSseEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: it asserts through Assert.ThrowsAsync/CatchAsync, which BLOCK
        /// the calling thread until the awaited delegate finishes — being inside an async test does
        /// not change that. Under Unity's SynchronizationContext the delegate's continuation is
        /// posted back to that same blocked thread, and the editor deadlocks with no results file.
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
        public async Task ToolOptions_ModeIsSentToProvider(
            [Values(arg1: false, arg2: true)]
            bool streaming,
            [Values(null, "auto", "none", "required", "specific")]
            string mode)
        {
            MEAI.ChatOptions options = new()
            {
                ToolMode = mode switch
                {
                    "auto" => MEAI.ChatToolMode.Auto,
                    "none" => MEAI.ChatToolMode.None,
                    "required" => MEAI.ChatToolMode.RequireAny,
                    "specific" => MEAI.ChatToolMode.RequireSpecific(functionName: "lookup"),
                    _ => null
                },
                Tools = new List<MEAI.AITool>
                {
                    MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => "unused"),
                        options: new MEAI.AIFunctionFactoryOptions { Name = "lookup" })
                }
            };
            JObject request = await CaptureToolOptionsRequestAsync(streaming: streaming, options: options);
            Assert.AreEqual(expected: "lookup",
                actual: request[propertyName: "tools"]?[0]?["function"]?["name"]?.Value<string>());
            if (mode == "specific")
            {
                Assert.AreEqual(expected: "function",
                    actual: request[propertyName: "tool_choice"]?["type"]?.Value<string>());
                Assert.AreEqual(expected: "lookup",
                    actual: request[propertyName: "tool_choice"]?["function"]?["name"]?.Value<string>());
            }
            else
            {
                Assert.AreEqual(expected: mode, actual: request[propertyName: "tool_choice"]?.Value<string>(),
                    message:
                    "The provider must receive the caller's native tool-choice contract; null uses its default.");
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DeclarationOnlyTools_KeepSerializedProviderPrefix(bool streaming)
        {
            ToolOptionsCaptureTransport transport = new();
            using MeaiOpenAiChatClient provider = new(new DoneSentinelSettings
            {
                ExecutionMode = LlmExecutionMode.ServerManagedApi
            }, transport, supportsNativeToolCalling: true);
            MEAI.AIFunction[] functions =
            {
                MEAI.AIFunctionFactory.Create((Func<string, string>)(query => query),
                    new MEAI.AIFunctionFactoryOptions { Name = "second", Description = "Lookup" }),
                MEAI.AIFunctionFactory.Create((Func<int, int>)(limit => limit),
                    new MEAI.AIFunctionFactoryOptions { Name = "first", Description = "Count" })
            };
            MEAI.ChatMessage[] prefix =
            {
                new(MEAI.ChatRole.System, "Stable role instructions"),
                new(MEAI.ChatRole.User, "Earlier question"),
                new(MEAI.ChatRole.Assistant, "Earlier answer")
            };
            MEAI.ChatOptions ordinary = new() { Tools = functions.Cast<MEAI.AITool>().ToList() };
            MEAI.ChatOptions service = new()
            {
                Tools = functions.Select(function => (MEAI.AITool)function.AsDeclarationOnly()).ToList(),
                ToolMode = MEAI.ChatToolMode.None
            };
            using SmartToolCallingChatClient smart = new(provider, CoreAI.Logging.NullLog.Instance,
                new AiOrchestratorHistoryEditModeTests.TestSettings(), false, Array.Empty<ILlmTool>(), "Teacher");

            async Task<string> Send(MEAI.ChatOptions options, string tail, bool viaSmartClient)
            {
                MEAI.ChatMessage[] messages = prefix.Append(new MEAI.ChatMessage(MEAI.ChatRole.User, tail)).ToArray();
                if (streaming)
                {
                    await foreach (MEAI.ChatResponseUpdate update in provider.GetStreamingResponseAsync(messages, options)) { }
                }
                else if (viaSmartClient)
                {
                    MEAI.ChatResponse result = await smart.GetResponseAsync(messages, options);
                    Assert.That(result.Messages.SelectMany(message => message.Contents)
                        .OfType<MEAI.FunctionCallContent>(), Is.Empty);
                    Assert.That(smart.LastExecutedToolCalls, Is.Empty);
                }
                else
                {
                    await provider.GetResponseAsync(messages, options);
                }
                return transport.Request.JsonBody;
            }

            using JsonDocument ordinaryWire = JsonDocument.Parse(await Send(ordinary, "visible turn", false));
            transport.NonStreamingPayload = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"," +
                "\"tool_calls\":[{\"id\":\"fixture_call\",\"type\":\"function\",\"function\":{\"name\":\"second\"," +
                "\"arguments\":\"{\\\"query\\\":\\\"fixture\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}";
            using JsonDocument serviceWire = JsonDocument.Parse(await Send(service, "service instruction", true));

            JsonElement serviceBody = serviceWire.RootElement;
            Assert.That(serviceBody.GetProperty("tools").GetRawText(),
                Is.EqualTo(ordinaryWire.RootElement.GetProperty("tools").GetRawText()));
            JsonElement ordinaryMessages = ordinaryWire.RootElement.GetProperty("messages");
            JsonElement serviceMessages = serviceBody.GetProperty("messages");
            for (int i = 0; i < prefix.Length; i++)
                Assert.That(serviceMessages[i].GetRawText(), Is.EqualTo(ordinaryMessages[i].GetRawText()));
            Assert.That(serviceMessages[prefix.Length].GetRawText(),
                Is.Not.EqualTo(ordinaryMessages[prefix.Length].GetRawText()));
            Assert.That(serviceBody.GetProperty("tool_choice").GetString(), Is.EqualTo("none"));
        }

        [Test]
        public async Task ToolOptions_MultipleCallsPolicyIsSentToProvider(
            [Values(arg1: false, arg2: true)]
            bool streaming, [Values(arg1: null, arg2: false, arg3: true)] bool? allowMultiple)
        {
            JObject request = await CaptureToolOptionsRequestAsync(streaming: streaming,
                options: new MEAI.ChatOptions { AllowMultipleToolCalls = allowMultiple });
            Assert.AreEqual(expected: allowMultiple,
                actual: request[propertyName: "parallel_tool_calls"]?.Value<bool?>(),
                message: "False constrains one provider response; null preserves the provider's own default.");
        }

        [Test]
        public async Task ToolOptions_ExplicitRestrictionsWinOverProviderDefaults_EvenWithoutTools(
            [Values(arg1: false, arg2: true)]
            bool streaming, [Values(arg1: false, arg2: true)] bool hasTools)
        {
            MEAI.ChatOptions options = new()
            {
                ToolMode = MEAI.ChatToolMode.None,
                AllowMultipleToolCalls = false,
                Tools = hasTools
                    ? new List<MEAI.AITool>
                    {
                        MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => "unused"),
                            options: new MEAI.AIFunctionFactoryOptions { Name = "lookup" })
                    }
                    : null
            };
            JObject request = await CaptureToolOptionsRequestAsync(streaming: streaming, options: options,
                extraBodyJson: "{\"tool_choice\":\"required\",\"parallel_tool_calls\":true}");
            Assert.AreEqual(expected: "none", actual: request[propertyName: "tool_choice"]?.Value<string>());
            Assert.AreEqual(expected: false, actual: request[propertyName: "parallel_tool_calls"]?.Value<bool?>());
        }

        [Test]
        public async Task TextEndpoint_RemovesNativeFieldsAfterProviderOverrides(
            [Values(arg1: false, arg2: true)]
            bool streaming, [Values(arg1: false, arg2: true)] bool injected)
        {
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool>
                {
                    MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => "unused"),
                        options: new MEAI.AIFunctionFactoryOptions { Name = "lookup" })
                },
                ToolMode = MEAI.ChatToolMode.RequireAny,
                AllowMultipleToolCalls = true
            };
            string extra = injected
                ? "{\"tools\":[{\"type\":\"function\"}],\"tool_choice\":\"required\",\"parallel_tool_calls\":true,\"top_k\":7}"
                : "";
            JObject request = await CaptureToolOptionsRequestAsync(streaming: streaming, options: options,
                extraBodyJson: extra,
                supportsNativeToolCalling: false);
            Assert.IsNull(anObject: request[propertyName: "tools"],
                message: "A text endpoint rejecting tools must not receive them again.");
            Assert.IsNull(anObject: request[propertyName: "tool_choice"]);
            Assert.IsNull(anObject: request[propertyName: "parallel_tool_calls"]);
            if (injected) Assert.AreEqual(expected: 7, actual: request[propertyName: "top_k"].Value<int>());
            Assert.AreEqual(expected: 1, actual: options.Tools.Count,
                message: "Local invocation bindings must remain available.");
            Assert.IsInstanceOf<MEAI.RequiredChatToolMode>(actual: options.ToolMode);
        }

        private static async Task<JObject> CaptureToolOptionsRequestAsync(bool streaming,
            MEAI.ChatOptions options, string extraBodyJson = "", bool supportsNativeToolCalling = true)
        {
            ToolOptionsCaptureTransport transport = new();
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings { ExtraBodyJson = extraBodyJson },
                transport: transport,
                supportsNativeToolCalling: supportsNativeToolCalling);
            MEAI.ChatMessage[] messages = { new(role: MEAI.ChatRole.User, content: "hello") };
            if (streaming)
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: messages, options: options))
                    Assert.IsNotNull(anObject: update);
            else
                await client.GetResponseAsync(chatMessages: messages, options: options);

            Assert.IsNotNull(anObject: transport.Request);
            Assert.AreEqual(expected: streaming, actual: transport.Request.AcceptEventStream);
            return JObject.Parse(json: transport.Request.JsonBody);
        }

        [Test]
        public async Task RequestHistory_ReasoningOnlyAssistantNeverBecomesPromptContent(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            ToolOptionsCaptureTransport transport = new();
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            MEAI.ChatMessage[] messages =
            {
                new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextReasoningContent(text: "private diagnostic plan")
                }),
                new(role: MEAI.ChatRole.User, content: "Continue")
            };
            if (streaming)
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: messages))
                {
                }
            else
                await client.GetResponseAsync(chatMessages: messages);

            JObject body = JObject.Parse(json: transport.Request.JsonBody);
            Assert.AreEqual(expected: "",
                actual: body[propertyName: "messages"]?[0]?["content"]?.Value<string>());
            StringAssert.DoesNotContain(expected: "private diagnostic plan", actual: transport.Request.JsonBody,
                message: "Private reasoning must not inflate or change the next model prompt.");
            Assert.AreEqual(expected: "private diagnostic plan",
                actual: messages[0].Contents.OfType<MEAI.TextReasoningContent>().Single().Text);
        }

        [Test]
        public async Task GetStreamingResponseAsync_ResponseStateIsAvailableBeforeFirstDelta()
        {
            LlmProviderResponseState state = new();
            MEAI.ChatOptions options = new()
            {
                AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                {
                    [key: LlmProviderResponseState.MetadataKey] = state
                }
            };
            TaskCompletionSource<bool> readGate = new();
            AsyncChunkedSseTransport transport = new(chunks: new[]
            {
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\ndata: [DONE]\n\n"
            }, readGate: readGate.Task);
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            await using IAsyncEnumerator<MEAI.ChatResponseUpdate> enumerator = client.GetStreamingResponseAsync(
                    chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") },
                    options: options)
                .GetAsyncEnumerator();
            Task<bool> first = enumerator.MoveNextAsync().AsTask();

            try
            {
                Assert.IsTrue(condition: state.ResponseObserved,
                    message: "HTTP success must be observable while generation is still awaited.");
                Assert.IsFalse(condition: first.IsCompleted,
                    message: "HTTP success must not yield a chunk that commits fallback routing.");
            }
            finally
            {
                readGate.TrySetResult(result: true);
            }

            Assert.IsTrue(condition: await first);
            Assert.AreEqual(expected: "answer", actual: enumerator.Current.Text);
            while (await enumerator.MoveNextAsync())
            {
            }
        }

        [Test]
        public async Task RequestResponseState_IsResetBeforeTransportAttempt(
            [Values(arg1: false, arg2: true)]
            bool streaming)
        {
            LlmProviderResponseState state = new();
            state.RecordResponse();
            ToolOptionsCaptureTransport transport = new()
            {
                BeforeRequest = () => Assert.IsFalse(condition: state.ResponseObserved,
                    message: "A new provider attempt must not inherit success evidence from an earlier attempt.")
            };
            MEAI.ChatOptions options = new()
            {
                AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                {
                    [key: LlmProviderResponseState.MetadataKey] = state
                }
            };
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            MEAI.ChatMessage[] messages = { new(role: MEAI.ChatRole.User, content: "hi") };
            if (streaming)
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: messages, options: options))
                {
                }
            else
                await client.GetResponseAsync(chatMessages: messages, options: options);

            Assert.IsTrue(condition: state.ResponseObserved);
        }

        [Test]
        public async Task GetStreamingResponseAsync_FailedRetryDoesNotKeepPreviousHttpSuccess()
        {
            LlmProviderResponseState state = new();
            int attempts = 0;
            ToolOptionsCaptureTransport transport = new()
            {
                SsePayload = "data: [DONE]\n\n",
                BeforeRequest = () =>
                {
                    Assert.IsFalse(condition: state.ResponseObserved);
                    attempts++;
                    if (attempts == 2)
                        throw new LlmClientException(message: "The retry failed before opening a provider response.",
                            errorCode: LlmErrorCode.BackendUnavailable);
                }
            };
            MEAI.ChatOptions options = new()
            {
                AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                {
                    [key: LlmProviderResponseState.MetadataKey] = state
                }
            };
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            // WHY: the empty-stream retry waits a real backoff on the editor-ticked host delay; a blocking
            // Assert.ThrowsAsync would starve that tick and hang the EditMode run.
            LlmClientException failure = null;
            try
            {
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") },
                                   options: options))
                    Assert.Fail(
                        message: "An empty HTTP-success attempt must not commit the stream by yielding telemetry.");
            }
            catch (LlmClientException exception)
            {
                failure = exception;
            }

            Assert.IsNotNull(anObject: failure, message: "The failed retry must surface as an LlmClientException.");
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: failure.ErrorCode);
            Assert.AreEqual(expected: 2, actual: attempts);
            Assert.IsFalse(condition: state.ResponseObserved,
                message: "A failed retry must remain a transport failure.");
        }

        [Test]
        public async Task ResponseWait_FiveMinutesOfReasoning_RemainsOneRequest()
        {
            ScriptedTimeTransport transport = new();
            for (int index = 0; index < 10; index++)
                transport.Steps.Add(item: (30,
                    "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"thinking\"}}]}\n\n"));
            transport.Steps.Add(item: (1,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\ndata: [DONE]\n\n"));
            MeaiOpenAiChatClient client = TimedClient(transport: transport);
            Assert.AreEqual(expected: "answer", actual: await CollectTimedResponseAsync(client: client));
            Assert.AreEqual(expected: 301, actual: transport.Seconds);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
            Assert.AreEqual(expected: 0, actual: transport.NonStreamingCalls);
            Assert.AreEqual(expected: 0, actual: transport.Request.TransportTimeoutSeconds);
            Assert.AreEqual(expected: 180, actual: transport.Request.ResponseWaitTimeoutSeconds);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void ResponseWait_SilenceTimesOutWithoutRestart(bool afterReasoning)
        {
            ScriptedTimeTransport transport = new();
            if (afterReasoning)
                transport.Steps.Add(item: (1,
                    "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"plan\"}}]}\n\n"));
            transport.Steps.Add(item: (181, ": keep-alive\n\n"));
            MeaiOpenAiChatClient client = TimedClient(transport: transport);
            LlmClientException failure =
                Assert.ThrowsAsync<LlmClientException>(() => CollectTimedResponseAsync(client: client));
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: failure.ErrorCode);
            Assert.AreEqual(expected: LlmTimeoutKind.ResponseWait, actual: failure.TimeoutKind);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
            Assert.AreEqual(expected: 0, actual: transport.NonStreamingCalls,
                message: "A response-wait deadline must not silently restart a model turn.");
            Assert.IsTrue(condition: transport.Stream.Disposed);
        }

        [TestCase(arg: ": keep-alive\n\n")]
        [TestCase(arg: "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\n\n")]
        [TestCase(arg: "data: {\"generation_progress\":{\"phase\":\"processing\"},\"choices\":[]}\n\n")]
        [TestCase(arg: "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"\"}}]}\n\n")]
        public void ResponseWait_NonTokenFramesDoNotRefreshDeadline(string frame)
        {
            ScriptedTimeTransport transport = new();
            transport.Steps.Add(item: (60, frame));
            transport.Steps.Add(item: (60, frame));
            transport.Steps.Add(item: (61, frame));
            LlmClientException failure =
                Assert.ThrowsAsync<LlmClientException>(() =>
                    CollectTimedResponseAsync(client: TimedClient(transport: transport)));
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: failure.ErrorCode);
            Assert.AreEqual(expected: 181, actual: transport.Seconds);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
        }

        [Test]
        public async Task ResponseWait_ZeroDisablesSemanticDeadline()
        {
            ScriptedTimeTransport transport = new();
            transport.Steps.Add(item: (181, ": keep-alive\n\n"));
            transport.Steps.Add(item: (600,
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\ndata: [DONE]\n\n"));
            Assert.AreEqual(expected: "answer",
                actual: await CollectTimedResponseAsync(client: TimedClient(transport: transport, responseWait: 0)));
            Assert.AreEqual(expected: 0, actual: transport.Request.ResponseWaitTimeoutSeconds);
        }

        [Test]
        public async Task TotalTimeout_PositiveCeilingStopsActiveReasoning()
        {
            ScriptedTimeTransport transport = new();
            for (int index = 0; index < 10; index++)
                transport.Steps.Add(item: (30,
                    "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"thinking\"}}]}\n\n"));
            LlmProviderResponseState state = new();
            try
            {
                await CollectTimedResponseAsync(client: TimedClient(transport: transport, totalTimeout: 120),
                    state: state);
                Assert.Fail(message: "The configured total deadline must stop the active stream.");
            }
            catch (LlmClientException failure)
            {
                Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: failure.ErrorCode);
                Assert.AreEqual(expected: LlmTimeoutKind.TotalDeadline, actual: failure.TimeoutKind);
                Assert.AreEqual(expected: LlmTimeoutKind.TotalDeadline, actual: state.TimeoutKind);
                Assert.IsTrue(condition: state.ResponseObserved);
                Assert.IsTrue(condition: state.RetrySuppressed);
            }

            Assert.AreEqual(expected: 120, actual: transport.Seconds);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
        }

        [TestCase(arg1: 120, arg2: 180, arg3: LlmTimeoutKind.TotalDeadline)]
        [TestCase(arg1: 0, arg2: 180, arg3: LlmTimeoutKind.ResponseWait)]
        public async Task OwnedBudgetTimer_FiveMillisecondsEarlyRetainsBindingTimeoutKind(
            int totalSeconds, int responseSeconds, LlmTimeoutKind expected)
        {
            ScriptedTimeTransport transport = new() { BlockReads = true };
            ExpiringMarshaler marshaler = new(clock: transport) { EarlySeconds = 0.005 };
            MeaiOpenAiChatClient client = new(settings: new OpenAiHttpOptions
                {
                    Model = "model", RequestTimeoutSeconds = totalSeconds, ResponseWaitTimeoutSeconds = responseSeconds
                }, transport: transport, log: null, asyncMarshaler: marshaler)
                { MonotonicSeconds = () => transport.Seconds };
            LlmProviderResponseState state = new();
            try
            {
                await CollectTimedResponseAsync(client: client, state: state);
                Assert.Fail(message: "The owned budget timer must terminate the blocked read.");
            }
            catch (LlmClientException failure)
            {
                Assert.AreEqual(expected: expected, actual: failure.TimeoutKind);
                Assert.AreEqual(expected: expected, actual: state.TimeoutKind);
                Assert.IsTrue(condition: state.RetrySuppressed);
            }

            Assert.AreEqual(expected: (totalSeconds > 0 ? totalSeconds : responseSeconds) - 0.005,
                actual: transport.Seconds, delta: 0.0001);
        }

        [TestCase(arg1: 120, arg2: 180, arg3: LlmTimeoutKind.TotalDeadline)]
        [TestCase(arg1: 0, arg2: 180, arg3: LlmTimeoutKind.ResponseWait)]
        public async Task TransportTimer_FiveMillisecondsBeforeBudgetRetainsTimeoutKind(
            int totalSeconds, int responseSeconds, LlmTimeoutKind expected)
        {
            double seconds = 0;
            ToolOptionsCaptureTransport transport = new()
            {
                BeforeRequest = () =>
                {
                    seconds = (totalSeconds > 0 ? totalSeconds : responseSeconds) - 0.005;
                    throw new OperationCanceledException(
                        message: "The configured transport timer fired slightly early.");
                }
            };
            MeaiOpenAiChatClient client = new(settings: new OpenAiHttpOptions
            {
                Model = "model", RequestTimeoutSeconds = totalSeconds, ResponseWaitTimeoutSeconds = responseSeconds
            }, transport: transport) { MonotonicSeconds = () => seconds };
            LlmProviderResponseState state = new();
            try
            {
                await CollectTimedResponseAsync(client: client, state: state);
                Assert.Fail(message: "The transport timer must surface its binding budget.");
            }
            catch (LlmClientException failure)
            {
                Assert.AreEqual(expected: expected, actual: failure.TimeoutKind);
                Assert.AreEqual(expected: expected, actual: state.TimeoutKind);
            }
        }

        [Test]
        public void ResponseWait_HeaderTimeConsumesFirstTokenBudget()
        {
            ScriptedTimeTransport transport = new() { HeaderSeconds = 120 };
            transport.Steps.Add(item: (61, "data: {\"choices\":[{\"delta\":{\"content\":\"late\"}}]}\n\n"));
            LlmClientException failure =
                Assert.ThrowsAsync<LlmClientException>(() =>
                    CollectTimedResponseAsync(client: TimedClient(transport: transport)));
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: failure.ErrorCode);
            Assert.AreEqual(expected: 181, actual: transport.Seconds);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
        }

        [TestCase(arg1: 0, arg2: 180)]
        [TestCase(arg1: 120, arg2: 0)]
        public void NonStreaming_WaitsForWholeResponseWithIndependentLimits(int totalTimeout, int responseWait)
        {
            ScriptedTimeTransport transport = new() { NonStreamingSeconds = 181 };
            MeaiOpenAiChatClient client = TimedClient(transport: transport, totalTimeout: totalTimeout,
                responseWait: responseWait);
            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
                await client.GetResponseAsync(chatMessages: new[]
                    { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") }));
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: failure.ErrorCode);
            Assert.AreEqual(expected: 1, actual: transport.NonStreamingCalls);
            Assert.AreEqual(expected: 0, actual: transport.StreamOpens);
        }

        [Test]
        public async Task NonStreaming_ZeroLimitsPermitLongResponse()
        {
            ScriptedTimeTransport transport = new() { NonStreamingSeconds = 600 };
            MEAI.ChatResponse response = await TimedClient(transport: transport, responseWait: 0).GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") });
            Assert.AreEqual(expected: "answer", actual: response.Text);
            Assert.AreEqual(expected: 0, actual: transport.Request.TransportTimeoutSeconds);
            Assert.AreEqual(expected: 0, actual: transport.Request.ResponseWaitTimeoutSeconds);
        }

        [Test]
        public async Task ResponseWait_PartialToolArgumentsRefreshDeadline()
        {
            ScriptedTimeTransport transport = new();
            string[] fragments = { "{", "\"value\":", "1}" };
            for (int index = 0; index < fragments.Length; index++)
            {
                JObject function = new() { [propertyName: "arguments"] = fragments[index] };
                if (index == 0) function[propertyName: "name"] = "lookup";
                JObject root = new()
                {
                    [propertyName: "choices"] = new JArray(content: new JObject
                    {
                        [propertyName: "delta"] = new JObject
                        {
                            [propertyName: "tool_calls"] = new JArray(content: new JObject
                            {
                                [propertyName: "index"] = 0, [propertyName: "id"] = "call_1",
                                [propertyName: "function"] = function
                            })
                        }
                    })
                };
                transport.Steps.Add(item: (100,
                    "data: " + root.ToString(formatting: Newtonsoft.Json.Formatting.None) + "\n\n"));
            }

            transport.Steps.Add(item: (0, "data: [DONE]\n\n"));
            List<MEAI.FunctionCallContent> calls = new();
            await foreach (MEAI.ChatResponseUpdate update in TimedClient(transport: transport)
                               .GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") }))
                calls.AddRange(collection: update.Contents.OfType<MEAI.FunctionCallContent>());

            Assert.AreEqual(expected: 1, actual: calls.Count);
            Assert.AreEqual(expected: 1L, actual: Convert.ToInt64(value: calls[index: 0].Arguments[key: "value"]));
            Assert.AreEqual(expected: 300, actual: transport.Seconds);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
        }

        [Test]
        public async Task Streaming_LongToolCall_ReportsWhatIsBeingComposedInSteps()
        {
            string arguments = "{\"code\":\"" + new string(c: 'x', count: 700) + "\"}";
            (List<(string Tool, int Characters)> composing, List<MEAI.FunctionCallContent> calls) =
                await StreamToolCallAsync(toolName: "execute_lua", arguments: arguments, fragmentLength: 100);

            Assert.AreEqual(expected: 1, actual: calls.Count, message: "the call itself still arrives once, whole");
            Assert.AreEqual(expected: "execute_lua", actual: calls[index: 0].Name);
            CollectionAssert.AreEqual(expected: new[] { ("execute_lua", 300), ("execute_lua", 600) }, actual: composing,
                message: "711 characters in fragments of 100: one signal per 256 characters or more");
        }

        [Test]
        public async Task Streaming_ShortToolCall_ReportsNoComposing()
        {
            (List<(string Tool, int Characters)> composing, List<MEAI.FunctionCallContent> calls) =
                await StreamToolCallAsync(toolName: "lookup", arguments: "{\"value\":1}", fragmentLength: 4);

            Assert.AreEqual(expected: 1, actual: calls.Count);
            CollectionAssert.IsEmpty(collection: composing);
        }

        private static async Task<(List<(string Tool, int Characters)>, List<MEAI.FunctionCallContent>)>
            StreamToolCallAsync(string toolName, string arguments, int fragmentLength)
        {
            ScriptedTimeTransport transport = new();
            for (int offset = 0; offset < arguments.Length; offset += fragmentLength)
            {
                JObject function = new()
                {
                    [propertyName: "arguments"] = arguments.Substring(startIndex: offset,
                        length: Math.Min(val1: fragmentLength, val2: arguments.Length - offset))
                };
                if (offset == 0) function[propertyName: "name"] = toolName;
                JObject root = new()
                {
                    [propertyName: "choices"] = new JArray(content: new JObject
                    {
                        [propertyName: "delta"] = new JObject
                        {
                            [propertyName: "tool_calls"] = new JArray(content: new JObject
                            {
                                [propertyName: "index"] = 0, [propertyName: "id"] = "call_1",
                                [propertyName: "function"] = function
                            })
                        }
                    })
                };
                transport.Steps.Add(item: (1,
                    "data: " + root.ToString(formatting: Newtonsoft.Json.Formatting.None) + "\n\n"));
            }

            transport.Steps.Add(item: (0, "data: [DONE]\n\n"));
            List<(string Tool, int Characters)> composing = new();
            List<MEAI.FunctionCallContent> calls = new();
            await foreach (MEAI.ChatResponseUpdate update in TimedClient(transport: transport)
                               .GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") }))
            {
                if (MeaiOpenAiChatClient.TryReadToolCallComposing(update: update, toolName: out string tool,
                        characters: out int characters))
                {
                    Assert.AreEqual(expected: "", actual: update.Text, message: "a composing signal carries no text");
                    composing.Add(item: (tool, characters));
                }

                calls.AddRange(collection: update.Contents.OfType<MEAI.FunctionCallContent>());
            }

            return (composing, calls);
        }

        [Test]
        public void ResponseWait_AbandonedReadIsCancelledAndDisposedThroughHostDelay()
        {
            ScriptedTimeTransport transport = new() { BlockReads = true };
            OpenAiHttpOptions settings = new() { Model = "model", ResponseWaitTimeoutSeconds = 180 };
            ExpiringMarshaler marshaler = new(clock: transport);
            MeaiOpenAiChatClient client =
                new(settings: settings, transport: transport, log: null, asyncMarshaler: marshaler)
                {
                    MonotonicSeconds = () => transport.Seconds
                };
            LlmClientException failure =
                Assert.ThrowsAsync<LlmClientException>(() => CollectTimedResponseAsync(client: client));
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: failure.ErrorCode);
            Assert.AreEqual(expected: 1, actual: marshaler.Delays);
            Assert.AreEqual(expected: 1, actual: transport.ReadCalls,
                message: "A timed-out read must not overlap a new read or request.");
            Assert.IsTrue(condition: transport.ReadCancelled);
            Assert.IsTrue(condition: transport.Stream.Disposed);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
        }

        [Test]
        public async Task HttpOptions_DefaultsAndSnapshotPreserveIndependentLimits()
        {
            OpenAiHttpOptions settings = new() { Model = "model" };
            Assert.AreEqual(expected: 0, actual: settings.RequestTimeoutSeconds);
            Assert.AreEqual(expected: 262144, actual: settings.MaxTokens);
            Assert.IsNull(anObject: settings.ResponseWaitTimeoutSeconds);
            float savedWait = CoreAISettings.LlmResponseWaitTimeoutSeconds;
            try
            {
                CoreAISettings.LlmResponseWaitTimeoutSeconds = 42f;
                ToolOptionsCaptureTransport transport = new();
                await new MeaiOpenAiChatClient(settings: settings, transport: transport).GetResponseAsync(
                    chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") });
                Assert.AreEqual(expected: 0, actual: transport.Request.TransportTimeoutSeconds);
                Assert.AreEqual(expected: 42, actual: transport.Request.ResponseWaitTimeoutSeconds);
                settings.RequestTimeoutSeconds = 75;
                settings.ResponseWaitTimeoutSeconds = 0;
                OpenAiHttpOptions snapshot = OpenAiHttpOptions.From(source: settings);
                Assert.AreEqual(expected: 75, actual: snapshot.RequestTimeoutSeconds);
                Assert.AreEqual(expected: 0, actual: snapshot.ResponseWaitTimeoutSeconds);
            }
            finally
            {
                CoreAISettings.LlmResponseWaitTimeoutSeconds = savedWait;
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ResponseWait_OuterRetryDoesNotReplayDeadlineExpiry(bool mapFailureToChunk)
        {
            ScriptedTimeTransport transport = new() { HeaderSeconds = 181 };
            LlmCompletionRequest request = new() { UserPayload = "hello" };
            CoreStreamingAdapter adapter = new(core: TimedClient(transport: transport),
                mapFailureToChunk: mapFailureToChunk);
            RetryingStreamingLlmClientDecorator client = new(inner: adapter, maxRetryAttempts: 3);
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                chunks.Add(item: chunk);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: chunks.Last().ErrorCode);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens,
                message: "The semantic response-wait budget must not restart in an outer retry layer.");
            Assert.AreEqual(expected: 0, actual: client.RetryCount);
            Assert.IsTrue(condition: request.ProviderResponseState.RetrySuppressed);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ResponseWait_TransportCancellationRaceSuppressesReplayButTypedTransportTimeoutCanRetry(
            bool typedTimeout)
        {
            int attempts = 0;
            ToolOptionsCaptureTransport transport = new()
            {
                BeforeRequest = () =>
                {
                    attempts++;
                    if (typedTimeout)
                        throw new LlmClientException(
                            message: "A transport timeout was reported independently of the request budget.",
                            errorCode: LlmErrorCode.Timeout);
                    throw new OperationCanceledException(message: "The transport's configured timer fired first.");
                }
            };
            MeaiOpenAiChatClient core = new(
                settings: new OpenAiHttpOptions { Model = "model", ResponseWaitTimeoutSeconds = 180 },
                transport: transport);
            RetryingStreamingLlmClientDecorator client =
                new(inner: new CoreStreamingAdapter(core: core, mapFailureToChunk: true), maxRetryAttempts: 1);
            LlmCompletionRequest request = new() { UserPayload = "hello" };
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                chunks.Add(item: chunk);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: chunks.Last().ErrorCode);
            Assert.AreEqual(expected: typedTimeout ? 2 : 1, actual: attempts);
            Assert.AreEqual(expected: !typedTimeout, actual: request.ProviderResponseState.RetrySuppressed);
            Assert.AreEqual(expected: typedTimeout ? LlmTimeoutKind.None : LlmTimeoutKind.Transport,
                actual: request.ProviderResponseState.TimeoutKind);
        }

#if UNITY_EDITOR
        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ResponseWait_MeaiPipelineSurfacesFirstTokenTimeoutWithoutRetryOrFallback(bool streaming)
        {
            ScriptedTimeTransport transport = new() { HeaderSeconds = 181, NonStreamingSeconds = 181 };
            MeaiLlmClient adapter = new(innerClient: TimedClient(transport: transport),
                logger: Infrastructure.Logging.GameLoggerUnscopedFallback.Instance,
                settings: new CoreAISettingsOptions(), supportsNativeToolCalling: true);
            RetryingStreamingLlmClientDecorator retry = new(inner: adapter, maxRetryAttempts: 3);
            CoreStreamingAdapter unusedSecondary = new(core: TimedClient(transport: new ScriptedTimeTransport()),
                mapFailureToChunk: true);
            FallbackLlmClientDecorator client = new(primary: retry, secondary: unusedSecondary);
            LlmCompletionRequest request = new() { UserPayload = "hello" };
            if (streaming)
            {
                List<LlmStreamChunk> chunks = new();
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request))
                    chunks.Add(item: chunk);
                Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: chunks.Last().ErrorCode);
                Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
            }
            else
            {
                LlmCompletionResult result = await client.CompleteAsync(request: request);
                Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: result.ErrorCode);
                Assert.AreEqual(expected: 1, actual: transport.NonStreamingCalls);
            }

            Assert.AreEqual(expected: 0, actual: retry.RetryCount);
            Assert.AreEqual(expected: 0, actual: client.FallbackCount);
            Assert.AreEqual(expected: 0, actual: unusedSecondary.Calls);
        }
#endif

        private sealed class CoreStreamingAdapter : ILlmClient
        {
            private readonly MeaiOpenAiChatClient _core;
            private readonly bool _mapFailureToChunk;
            public int Calls { get; private set; }

            public CoreStreamingAdapter(MeaiOpenAiChatClient core, bool mapFailureToChunk)
            {
                _core = core;
                _mapFailureToChunk = mapFailureToChunk;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Calls++;
                request.ProviderResponseState ??= new LlmProviderResponseState();
                MEAI.ChatOptions options = new()
                {
                    AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                    {
                        [key: LlmProviderResponseState.MetadataKey] = request.ProviderResponseState
                    }
                };
                await using IAsyncEnumerator<MEAI.ChatResponseUpdate> enumerator = _core.GetStreamingResponseAsync(
                        chatMessages: new[]
                            { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: request.UserPayload) },
                        options: options,
                        cancellationToken: cancellationToken)
                    .GetAsyncEnumerator(cancellationToken: cancellationToken);
                LlmClientException failure = null;
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync();
                    }
                    catch (LlmClientException exception)
                    {
                        failure = exception;
                        break;
                    }

                    if (!hasNext) break;
                    yield return new LlmStreamChunk { Text = enumerator.Current.Text };
                }

                if (failure != null)
                {
                    if (!_mapFailureToChunk) throw failure;
                    yield return new LlmStreamChunk
                        { IsDone = true, Error = failure.Message, ErrorCode = failure.ErrorCode };
                }
            }
        }

        private sealed class ExpiringMarshaler : ILlmAsyncMarshaler
        {
            private readonly ScriptedTimeTransport _clock;
            public int Delays { get; private set; }
            public double EarlySeconds { get; set; }

            public ExpiringMarshaler(ScriptedTimeTransport clock)
            {
                _clock = clock;
            }

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                Delays++;
                _clock.Seconds += milliseconds / 1000.0 - EarlySeconds;
                return Task.CompletedTask;
            }
        }

        private static MeaiOpenAiChatClient TimedClient(ScriptedTimeTransport transport, int totalTimeout = 0,
            int? responseWait = null)
        {
            OpenAiHttpOptions settings = OpenAiHttpOptions.From(source: new DoneSentinelSettings());
            settings.RequestTimeoutSeconds = totalTimeout;
            settings.ResponseWaitTimeoutSeconds = responseWait;
            return new MeaiOpenAiChatClient(settings: settings, transport: transport)
                { MonotonicSeconds = () => transport.Seconds };
        }

        private static async Task<string> CollectTimedResponseAsync(MeaiOpenAiChatClient client,
            LlmProviderResponseState state = null)
        {
            MEAI.ChatOptions options = state == null
                ? null
                : new MEAI.ChatOptions
                {
                    AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                    {
                        [key: LlmProviderResponseState.MetadataKey] = state
                    }
                };
            StringBuilder text = new();
            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") },
                               options: options))
                text.Append(value: update.Text);
            return text.ToString();
        }

        private sealed class ScriptedTimeTransport : IOpenAiHttpTransport
        {
            public List<(double Seconds, string Payload)> Steps { get; } = new();
            public double Seconds { get; set; }
            public double HeaderSeconds { get; set; }
            public double NonStreamingSeconds { get; set; }
            public bool BlockReads { get; set; }
            public int ReadCalls { get; set; }
            public bool ReadCancelled { get; set; }
            public int StreamOpens { get; private set; }
            public int NonStreamingCalls { get; private set; }
            public OpenAiHttpPostRequest Request { get; private set; }
            public ScriptedTimeStream Stream { get; private set; }
            public string DebugLabel => "ScriptedTime";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Request = request;
                NonStreamingCalls++;
                Seconds += NonStreamingSeconds;
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = 200,
                    BodyText = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"answer\"}}]}"
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                Request = request;
                StreamOpens++;
                Seconds += HeaderSeconds;
                Stream = new ScriptedTimeStream(owner: this);
                return Task.FromResult(
                    result: new OpenAiHttpSseOpenResult { StatusCode = 200 }.WithRawStream(stream: Stream));
            }
        }

        private sealed class ScriptedTimeStream : Stream
        {
            private readonly ScriptedTimeTransport _owner;
            private readonly Queue<(double Seconds, string Payload)> _steps;
            public bool Disposed { get; private set; }

            public ScriptedTimeStream(ScriptedTimeTransport owner)
            {
                _owner = owner;
                _steps = new Queue<(double Seconds, string Payload)>(collection: owner.Steps);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_steps.Count == 0) return 0;
                (double Seconds, string Payload) step = _steps.Dequeue();
                _owner.Seconds += step.Seconds;
                byte[] bytes = Encoding.UTF8.GetBytes(s: step.Payload);
                Array.Copy(sourceArray: bytes, sourceIndex: 0, destinationArray: buffer, destinationIndex: offset,
                    length: bytes.Length);
                return bytes.Length;
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                _owner.ReadCalls++;
                if (!_owner.BlockReads) return Read(buffer: buffer, offset: offset, count: count);
                TaskCompletionSource<int> pending = new();
                using CancellationTokenRegistration registration = cancellationToken.Register(() =>
                {
                    _owner.ReadCancelled = true;
                    pending.TrySetCanceled(cancellationToken: cancellationToken);
                });
                return await pending.Task;
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing: disposing);
            }

            public override void Flush()
            {
                throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        internal sealed class ToolOptionsCaptureTransport : IOpenAiHttpTransport
        {
            public Action BeforeRequest { get; set; }

            public string SsePayload { get; set; } =
                "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

            public string NonStreamingPayload { get; set; } =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}";

            public OpenAiHttpPostRequest Request { get; private set; }
            public int Requests { get; private set; }
            public string DebugLabel => "ToolOptionsCapture";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                BeforeRequest?.Invoke();
                Request = request;
                Requests++;
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = 200,
                    BodyText = NonStreamingPayload
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                BeforeRequest?.Invoke();
                Request = request;
                Requests++;
                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                        { [key: "Content-Type"] = new[] { "text/event-stream" } }
                };
                return Task.FromResult(
                    result: result.WithRawStream(
                        stream: new MemoryStream(buffer: Encoding.UTF8.GetBytes(s: SsePayload))));
            }
        }

        [Test]
        public void ParseSseUpdates_MessageOnlyChunk_ParsesText()
        {
            const string sse =
                "data:{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"chunk\"}}]}\n";
            List<MEAI.ChatResponseUpdate> list = MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: sse).ToList();
            Assert.AreEqual(expected: 1, actual: list.Count);
            Assert.AreEqual(expected: "chunk", actual: list[index: 0].Text);
        }

        [Test]
        public void ParseSseUpdates_DataPrefixWithSpace_ParsesDelta()
        {
            const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n";
            List<MEAI.ChatResponseUpdate> list = MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: sse).ToList();
            Assert.AreEqual(expected: 1, actual: list.Count);
            Assert.AreEqual(expected: "hi", actual: list[index: 0].Text);
        }

        [Test]
        public void ParseSseUpdates_DataPrefixWithoutSpace_ParsesDelta()
        {
            const string sse = "data:{\"choices\":[{\"delta\":{\"content\":\"local\"}}]}\n";
            List<MEAI.ChatResponseUpdate> list = MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: sse).ToList();
            Assert.AreEqual(expected: 1, actual: list.Count);
            Assert.AreEqual(expected: "local", actual: list[index: 0].Text);
        }

        [Test]
        public void ParseSseDataLine_MessageOnly_InStreamChunk_EmitsText()
        {
            const string json =
                "{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"from message\"}}]}";
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: json);
            Assert.IsNotNull(anObject: u);
            Assert.AreEqual(expected: "from message", actual: u.Text);
        }

        [Test]
        public void ParseSseDataLine_LegacyChoicesText_EmitsText()
        {
            const string json = "{\"choices\":[{\"index\":0,\"text\":\"legacy stream\"}]}";
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: json);
            Assert.IsNotNull(anObject: u);
            Assert.AreEqual(expected: "legacy stream", actual: u.Text);
        }

        [Test]
        public void ParseSseDataLine_ReasoningOnly_EmitsTextReasoningContentNotAssistantText()
        {
            // A reasoning-only delta (DeepSeek/Qwen delta.reasoning_content with content=null) is a
            // REAL delta: it must surface as TextReasoningContent (so the empty-stream retry never
            // fires) while the visible assistant text stays empty.
            const string json = "{\"choices\":[{\"delta\":{\"reasoning_content\":\"think\"}}]}";
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: json);
            Assert.IsNotNull(anObject: u, message: "Reasoning-only deltas must parse, not be dropped.");
            Assert.AreEqual(expected: "", actual: u.Text ?? "",
                message: "Reasoning must never leak into the visible text.");
            MEAI.TextReasoningContent reasoning =
                u.Contents.OfType<MEAI.TextReasoningContent>().Single();
            Assert.AreEqual(expected: "think", actual: reasoning.Text);
        }

        [Test]
        public void ParseSseDataLine_ReasoningAlternateSpellings_EmitTextReasoningContent()
        {
            const string bareJson = "{\"choices\":[{\"delta\":{\"reasoning\":\"bare\"}}]}";
            MEAI.ChatResponseUpdate bare = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: bareJson);
            Assert.IsNotNull(anObject: bare);
            Assert.AreEqual(expected: "bare",
                actual: bare.Contents.OfType<MEAI.TextReasoningContent>().Single().Text);

            const string camelJson = "{\"choices\":[{\"delta\":{\"reasoningContent\":\"camel\"}}]}";
            MEAI.ChatResponseUpdate camel = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: camelJson);
            Assert.IsNotNull(anObject: camel);
            Assert.AreEqual(expected: "camel",
                actual: camel.Contents.OfType<MEAI.TextReasoningContent>().Single().Text);
        }

        [Test]
        public void ReasoningAlias_EmptyPrimaryFieldDoesNotHideReasoningText(
            [Values(arg1: false, arg2: true)]
            bool streaming, [Values(arg1: false, arg2: true)] bool nullPrimary)
        {
            JObject fields = new()
            {
                [propertyName: "reasoning_content"] = nullPrimary ? JValue.CreateNull() : new JValue(value: ""),
                [propertyName: "reasoning_text"] = "alternate thinking"
            };
            JObject response = new()
            {
                [propertyName: "choices"] = new JArray(content: new JObject
                    { [propertyName: streaming ? "delta" : "message"] = fields })
            };
            IList<MEAI.AIContent> contents = streaming
                ? MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: response.ToString()).Contents
                : MeaiOpenAiChatClient.ParseResponse(json: response.ToString()).Messages.Single().Contents;
            Assert.AreEqual(expected: "alternate thinking",
                actual: contents.OfType<MEAI.TextReasoningContent>().Single().Text);
            Assert.IsFalse(
                condition: contents.OfType<MEAI.TextContent>().Any(t => !string.IsNullOrEmpty(value: t.Text)));
        }

        [Test]
        public void ParseSseDataLine_ContentOnly_EmitsText()
        {
            const string json = "{\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}";
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: json);
            Assert.IsNotNull(anObject: u);
            Assert.AreEqual(expected: "hi", actual: u.Text);
        }

        [Test]
        public void ParseSseDataLine_ReasoningAndContent_EmitsContentAsTextAndReasoningAsReasoning()
        {
            const string json = "{\"choices\":[{\"delta\":{\"reasoning_content\":\"x\",\"content\":\"out\"}}]}";
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: json);
            Assert.IsNotNull(anObject: u);
            Assert.AreEqual(expected: "out", actual: u.Text, message: "Only content may be visible text.");
            Assert.AreEqual(expected: "x", actual: u.Contents.OfType<MEAI.TextReasoningContent>().Single().Text,
                message: "The reasoning delta must ride along as TextReasoningContent, not be dropped.");
        }

        [Test]
        public void ParseSseDataLine_GenerationProgressProcessing_EmitsMetadataOnlyUpdate()
        {
            const string json = "{\"generation_progress\":{\"phase\":\"processing\"},\"choices\":[]}";

            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: json);

            Assert.IsNotNull(anObject: u, message: "Whitelisted progress must parse, not be dropped.");
            Assert.AreEqual(expected: "", actual: u.Text ?? "", message: "Progress must never fake visible text.");
            Assert.IsEmpty(collection: u.Contents.OfType<MEAI.TextReasoningContent>(),
                message: "Progress must never carry reasoning.");
            Assert.AreEqual(expected: MeaiOpenAiChatClient.GenerationProgressPhaseProcessing,
                actual: u.AdditionalProperties[key: MeaiOpenAiChatClient.GenerationProgressMetadataKey]);
        }

        [Test]
        public void ParseSseDataLine_GenerationProgressUnknownPhase_IsIgnored()
        {
            const string json = "{\"generation_progress\":{\"phase\":\"dreaming\"},\"choices\":[]}";
            Assert.IsNull(anObject: MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: json),
                message: "Only the whitelisted processing phase is safe progress.");
        }

        [Test]
        public void ParseSseDataLine_GenerationProgressStripsEmbeddedReasoning()
        {
            const string json =
                "{\"generation_progress\":{\"phase\":\"processing\",\"reasoning_content\":\"secret plan\",\"reasoning\":\"x\"},\"choices\":[]}";
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(dataJson: json);

            Assert.IsNotNull(anObject: u);
            Assert.AreEqual(expected: "", actual: u.Text ?? "",
                message: "Leaked reasoning must never become visible text.");
            Assert.IsEmpty(collection: u.Contents.OfType<MEAI.TextReasoningContent>(),
                message: "Leaked reasoning must never become reasoning content either.");
        }

        [Test]
        public void ParseSseDataLine_RoleOnlyDelta_IsNotSemanticContent()
        {
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(
                dataJson: "{\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}");
            Assert.IsNull(anObject: u);
        }

        [Test]
        public void ParseCompletion_EmptyContent_KeepsReasoningOutOfVisibleText()
        {
            // WHY: in a host reasoning_content was stored as a finished note for the learner; empty
            // content must stay empty, and the reasoning stays available for diagnostics only.
            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"reasoning_content\":\"Hello from reasoning\"}}]}";
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: json);
            Assert.AreEqual(expected: "", actual: r.Text);
            Assert.AreEqual(expected: "Hello from reasoning",
                actual: r.Messages[index: 0].Contents.OfType<MEAI.TextReasoningContent>().Single().Text);
        }

        [Test]
        public void ParseCompletion_ContentPresent_ReasoningExposedButNotPromoted()
        {
            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"real answer\",\"reasoning_content\":\"hidden plan\"}}]}";
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: json);
            Assert.AreEqual(expected: "real answer", actual: r.Text,
                message: "Visible text must stay the provider content.");
            Assert.AreEqual(expected: "hidden plan",
                actual: r.Messages[index: 0].Contents.OfType<MEAI.TextReasoningContent>().Single().Text);
        }

        [Test]
        public void ParseCompletion_EmptyContentWithToolCalls_DoesNotPromoteReasoning()
        {
            // A tool-call turn with empty content is NOT an empty answer: its reasoning must never
            // masquerade as visible assistant text next to the executing tool calls.
            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"reasoning_content\":\"call plan\",\"tool_calls\":[" +
                "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"go\",\"arguments\":\"{}\"}}]}}]}";
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: json);
            Assert.AreEqual(expected: "", actual: r.Text);
            Assert.AreEqual(expected: "call plan",
                actual: r.Messages[index: 0].Contents.OfType<MEAI.TextReasoningContent>().Single().Text);
            Assert.AreEqual(expected: 1,
                actual: r.Messages[index: 0].Contents.OfType<MEAI.FunctionCallContent>().Count());
        }

        [Test]
        public void ParseCompletion_InlineThinkOnlyContent_KeepsThinkTextOutOfVisibleText()
        {
            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"<think>inline plan</think>\"}}]}";
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: json);
            Assert.AreEqual(expected: "", actual: r.Text,
                message: "Think-only content must remain hidden reasoning, not an assistant answer.");
            Assert.AreEqual(expected: "inline plan",
                actual: r.Messages[index: 0].Contents.OfType<MEAI.TextReasoningContent>().Single().Text);
        }

        [Test]
        public void ParseCompletion_ContentAsTextPartsArray_JoinsText()
        {
            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"a\"},{\"type\":\"text\",\"text\":\"b\"}]}}]}";
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: json);
            Assert.AreEqual(expected: "a\nb", actual: r.Text);
        }

        [Test]
        public void ParseCompletion_ContentWithoutReasoning_ReturnsContentUnchanged()
        {
            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"plain answer\"}}]}";
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: json);
            Assert.AreEqual(expected: "plain answer", actual: r.Text);
            Assert.IsEmpty(collection: r.Messages[index: 0].Contents.OfType<MEAI.TextReasoningContent>());
        }

        [Test]
        public void ParseCompletion_EmptyContent_KeepsCamelCaseReasoningOutOfVisibleText()
        {
            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"reasoningContent\":\"Hello camel\"}}]}";
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: json);
            Assert.AreEqual(expected: "", actual: r.Text);
            Assert.AreEqual(expected: "Hello camel",
                actual: r.Messages[index: 0].Contents.OfType<MEAI.TextReasoningContent>().Single().Text);
        }

        [Test]
        public void ParseCompletion_MalformedToolCallArguments_DegradesOnlyThatCall()
        {
            // One bad tool call must NOT wipe the assistant text and the other calls: the good call
            // parses normally, the bad one surfaces via the shared parse-error markers (same
            // contract as the streaming accumulator; ToolExecutionPolicy fails just that call).
            const string json =
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"doing it\",\"tool_calls\":[" +
                "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"good\",\"arguments\":\"{\\\"a\\\":1}\"}}," +
                "{\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"bad\",\"arguments\":\"{\\\"broken\\\":\"}}" +
                "]}}]}";

            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: json);

            Assert.AreEqual(expected: "doing it", actual: r.Text,
                message: "Assistant text must survive a bad tool call.");
            List<MEAI.FunctionCallContent> calls =
                r.Messages[index: 0].Contents.OfType<MEAI.FunctionCallContent>().ToList();
            Assert.AreEqual(expected: 2, actual: calls.Count,
                message: "Both tool calls must survive; only the bad one degrades.");

            MEAI.FunctionCallContent good = calls.Single(c => c.Name == "good");
            Assert.AreEqual(expected: 1L, actual: Convert.ToInt64(value: good.Arguments[key: "a"]));
            Assert.IsFalse(
                condition: good.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests));

            MEAI.FunctionCallContent bad = calls.Single(c => c.Name == "bad");
            Assert.IsTrue(condition: bad.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests),
                message: "The malformed call must carry the parse-error marker, not silently vanish.");
            Assert.AreEqual(expected: "{\"broken\":",
                actual: bad.Arguments[key: MeaiOpenAiChatClient.ToolCallRawArgumentsKeyForTests]);
        }

        [Test]
        public void ParseCompletion_WholeResponseMalformed_ReturnsEmptyMessage()
        {
            MEAI.ChatResponse r = MeaiOpenAiChatClient.ParseResponse(json: "this is not json");
            Assert.AreEqual(expected: "", actual: r.Text);
        }

        [Test]
        public void IsSseDoneLine_DataDone_ReturnsTrue()
        {
            Assert.IsTrue(condition: MeaiOpenAiChatClient.IsSseDoneLineForTests(line: "data: [DONE]"));
            Assert.IsTrue(condition: MeaiOpenAiChatClient.IsSseDoneLineForTests(line: "data:[DONE]"));
            Assert.IsFalse(condition: MeaiOpenAiChatClient.IsSseDoneLineForTests(line: "data: {\"done\":true}"));
        }

        [Test]
        public async Task GetStreamingResponseAsync_DoneSentinelStopsWithoutWaitingForStreamEof()
        {
            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\n" +
                "data: [DONE]\n\n";
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(),
                transport: new DoneSentinelTransport(sse: sse));
            List<string> parts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                    parts.Add(item: update.Text);

            Assert.AreEqual(expected: "hello", actual: string.Concat(values: parts));
        }

        [Test]
        public async Task GetStreamingResponseAsync_AsyncChunkedReads_ContinuesAfterFirstChunk()
        {
            string[] chunks =
            {
                "data: {\"choices\":[{\"delta\":{\"content\":\"A\"}}]}\n\n",
                "data: {\"choices\":[{\"delta\":{\"content\":\"B\"}}]}\n\n",
                "data: [DONE]\n\n"
            };
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(),
                transport: new AsyncChunkedSseTransport(chunks: chunks));
            List<string> parts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                    parts.Add(item: update.Text);

            Assert.AreEqual(expected: "AB", actual: string.Concat(values: parts));
        }

        [TestCase("<thi|nk>plan the |reply</th|ink>Hello there.", "Hello there.", "plan the reply")]
        [TestCase("plan the reply|</think>Hello there.", "Hello there.", "plan the reply")]
        [TestCase("```text\n<thi|nk>\n```|", "```text\n<think>\n```", "")]
        [TestCase("Hello there.|<think>an unfinished plan", "Hello there.", "an unfinished plan")]
        [TestCase("2 <| 3 and 4 <", "2 < 3 and 4 <", "")]
        public async Task GetStreamingResponseAsync_InlineThinkText_IsSplitAtTheTransport(string chunks, string visible,
            string reasoning)
        {
            // WHY: a tag split across SSE chunks, an orphan close tag and an unterminated block follow the stream
            // filter's rules here, so no consumer of the transport ever sees think text or tags as the answer.
            StringBuilder sse = new();
            foreach (string chunk in chunks.Split('|'))
                sse.Append(value: "data: ").Append(value: new JObject
                {
                    [propertyName: "choices"] = new JArray
                        { new JObject { [propertyName: "delta"] = new JObject { [propertyName: "content"] = chunk } } }
                }.ToString(formatting: Newtonsoft.Json.Formatting.None)).Append(value: "\n\n");
            sse.Append(value: "data: [DONE]\n\n");
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings { AllowOrphanThinkClose = true },
                transport: new DoneSentinelTransport(sse: sse.ToString()));
            StringBuilder text = new();
            StringBuilder hidden = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
            {
                text.Append(value: update.Text);
                foreach (MEAI.TextReasoningContent part in update.Contents.OfType<MEAI.TextReasoningContent>())
                    hidden.Append(value: part.Text);
            }

            Assert.AreEqual(expected: visible, actual: text.ToString());
            Assert.AreEqual(expected: reasoning, actual: hidden.ToString());
        }

        [Test]
        public async Task InlineOrphanDialect_SwitchesBetweenRequests()
        {
            const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"private plan\"}}]}\n\n" +
                               "data: {\"choices\":[{\"delta\":{\"content\":\"</think>Answer\"}}]}\n\n" +
                               "data: [DONE]\n\n";
            DoneSentinelSettings settings = new();
            MeaiOpenAiChatClient client = new(settings: settings, transport: new DoneSentinelTransport(sse: sse));
            foreach (bool enabled in new[] { false, true, false })
            {
                settings.AllowOrphanThinkClose = enabled;
                StringBuilder visible = new();
                StringBuilder reasoning = new();
                await foreach (MEAI.ChatResponseUpdate part in client.GetStreamingResponseAsync(
                                   chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                {
                    visible.Append(value: part.Text);
                    foreach (MEAI.TextReasoningContent hidden in part.Contents.OfType<MEAI.TextReasoningContent>())
                        reasoning.Append(value: hidden.Text);
                }

                Assert.AreEqual(expected: enabled ? "Answer" : "private planAnswer", actual: visible.ToString());
                Assert.AreEqual(expected: enabled ? "private plan" : "", actual: reasoning.ToString());
            }
        }

        [TestCase("<think>plan</think>Answer.", "Answer.", "plan")]
        [TestCase("plan</think>Answer.", "Answer.", "plan")]
        [TestCase("<think>an unfinished plan", "", "an unfinished plan")]
        [TestCase("Plain answer.", "Plain answer.", "")]
        public void ParseResponse_InlineThinkText_IsSplitWithTheStreamRules(string content, string visible,
            string reasoning)
        {
            string json = new JObject
            {
                [propertyName: "choices"] = new JArray
                {
                    new JObject
                    {
                        [propertyName: "message"] = new JObject
                            { [propertyName: "role"] = "assistant", [propertyName: "content"] = content }
                    }
                }
            }.ToString();

            MEAI.ChatResponse response = MeaiOpenAiChatClient.ParseResponse(json: json);

            Assert.AreEqual(expected: visible, actual: response.Text);
            Assert.AreEqual(expected: reasoning, actual: string.Concat(values: response.Messages
                .SelectMany(message => message.Contents).OfType<MEAI.TextReasoningContent>().Select(part => part.Text)));
        }

        [Test]
        public async Task GetStreamingResponseAsync_ReasoningOnlyStream_KeepsVisibleTextEmpty()
        {
            // WHY: in a host the reasoning stream reached the consumer as a note. reasoning_content
            // deltas count as real deltas, but are never promoted to visible text.
            const string sse =
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"I am \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"thinking\"}}]}\n\n" +
                "data: [DONE]\n\n";
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(),
                transport: new DoneSentinelTransport(sse: sse));
            List<string> visibleParts = new();
            StringBuilder reasoningParts = new();

            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
            {
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                {
                    if (!string.IsNullOrEmpty(value: update.Text)) visibleParts.Add(item: update.Text);

                    if (update.Contents != null)
                        foreach (MEAI.TextReasoningContent trc in
                                 update.Contents.OfType<MEAI.TextReasoningContent>())
                            reasoningParts.Append(value: trc.Text);
                }
            });
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: failure.ErrorCode);

            Assert.AreEqual(expected: "I am thinking", actual: reasoningParts.ToString(),
                message: "Every reasoning delta must surface as TextReasoningContent.");
            Assert.AreEqual(expected: "", actual: string.Concat(values: visibleParts),
                message: "A reasoning-only turn must not emit visible assistant text.");
        }

        [Test]
        public async Task GetStreamingResponseAsync_NativeToolOnly_IsUsableCompletion()
        {
            const string sse =
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call-1\",\"type\":\"function\",\"function\":{\"name\":\"test_tool\",\"arguments\":\"{}\"}}]}}]}\n\ndata: [DONE]\n\n";
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(),
                transport: new DoneSentinelTransport(sse: sse));
            List<MEAI.ChatResponseUpdate> updates = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                updates.Add(item: update);

            Assert.AreEqual(expected: 1,
                actual: updates.SelectMany(u => u.Contents).OfType<MEAI.FunctionCallContent>().Count());
            Assert.IsTrue(condition: updates.All(u => string.IsNullOrEmpty(value: u.Text)));
        }

        [Test]
        public async Task GetStreamingResponseAsync_ReasoningPlusContent_DoesNotPromoteReasoning()
        {
            const string sse =
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"plan\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\n" +
                "data: [DONE]\n\n";
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(),
                transport: new DoneSentinelTransport(sse: sse));
            List<string> visibleParts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                    visibleParts.Add(item: update.Text);

            Assert.AreEqual(expected: "answer", actual: string.Concat(values: visibleParts),
                message: "When real content arrived, reasoning must stay hidden (no promotion).");
        }

        [Test]
        public void FullResponseToSimulatedStreamingUpdates_ReEmitsUsageAsTrailingUpdate()
        {
            // WebGL non-native-streaming and the stream->non-stream fallback replay a full response
            // as simulated updates; without a trailing UsageContent every such turn reported 0 tokens.
            MEAI.ChatResponse full = new(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "hi"))
            {
                Usage = new MEAI.UsageDetails
                {
                    InputTokenCount = 3,
                    OutputTokenCount = 5,
                    TotalTokenCount = 8
                }
            };

            List<MEAI.ChatResponseUpdate> updates =
                MeaiOpenAiChatClient.FullResponseToSimulatedStreamingUpdatesForTests(response: full);

            Assert.AreEqual(expected: "hi", actual: string.Concat(values: updates.Select(u => u.Text ?? "")),
                message: "The visible text must still be replayed.");
            MEAI.UsageContent usage = updates
                .SelectMany(u => u.Contents ?? new List<MEAI.AIContent>())
                .OfType<MEAI.UsageContent>()
                .Single();
            Assert.AreEqual(expected: 3, actual: (int)(usage.Details.InputTokenCount ?? 0));
            Assert.AreEqual(expected: 5, actual: (int)(usage.Details.OutputTokenCount ?? 0));
            Assert.AreEqual(expected: 8, actual: (int)(usage.Details.TotalTokenCount ?? 0));
            Assert.AreSame(expected: updates.Last(),
                actual: updates.Single(u =>
                    (u.Contents ?? new List<MEAI.AIContent>()).OfType<MEAI.UsageContent>().Any()),
                message: "Usage must ride the trailing update, mirroring OpenAI's final include_usage chunk.");
        }

        [Test]
        public void FullResponseToSimulatedStreamingUpdates_ReEmitsReasoningContent()
        {
            MEAI.ChatResponse full = new(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextReasoningContent(text: "hidden plan"),
                    new MEAI.TextContent(text: "visible answer")
                }));

            List<MEAI.ChatResponseUpdate> updates =
                MeaiOpenAiChatClient.FullResponseToSimulatedStreamingUpdatesForTests(response: full);

            Assert.AreEqual(expected: "visible answer",
                actual: string.Concat(values: updates.Select(u => u.Text ?? "")));
            Assert.AreEqual(expected: "hidden plan", actual: updates
                .SelectMany(u => u.Contents ?? new List<MEAI.AIContent>())
                .OfType<MEAI.TextReasoningContent>()
                .Single().Text);
        }

        [Test]
        public void FullResponseToSimulatedStreamingUpdates_PropagatesNativeContracts()
        {
            MEAI.ChatMessage msg = new(role: MEAI.ChatRole.Assistant, content: "hi")
            {
                MessageId = "msg-1"
            };
            MEAI.ChatResponse full = new(message: msg)
            {
                ResponseId = "resp-1",
                ModelId = "served-model",
                FinishReason = MEAI.ChatFinishReason.Length,
                Usage = new MEAI.UsageDetails
                {
                    InputTokenCount = 3,
                    OutputTokenCount = 5,
                    TotalTokenCount = 8,
                    AdditionalCounts = new MEAI.AdditionalPropertiesDictionary<long>
                    {
                        [key: "prompt_tokens_details.cached_tokens"] = 1,
                        [key: "completion_tokens_details.reasoning_tokens"] = 2
                    }
                }
            };

            List<MEAI.ChatResponseUpdate> updates =
                MeaiOpenAiChatClient.FullResponseToSimulatedStreamingUpdatesForTests(response: full);

            Assert.Greater(arg1: updates.Count, arg2: 1);
            foreach (MEAI.ChatResponseUpdate u in updates)
            {
                Assert.AreEqual(expected: "resp-1", actual: u.ResponseId);
                Assert.AreEqual(expected: "msg-1", actual: u.MessageId);
                Assert.AreEqual(expected: "served-model", actual: u.ModelId);
            }

            Assert.AreEqual(expected: MEAI.ChatFinishReason.Length, actual: updates.Last().FinishReason);
            Assert.IsTrue(
                condition: updates.Take(count: updates.Count - 1).All(update => !update.FinishReason.HasValue));

            MEAI.UsageContent usage = updates
                .SelectMany(u => u.Contents ?? new List<MEAI.AIContent>())
                .OfType<MEAI.UsageContent>()
                .Single();
            Assert.AreEqual(expected: 1L,
                actual: usage.Details.AdditionalCounts[key: "prompt_tokens_details.cached_tokens"]);
            Assert.AreEqual(expected: 2L,
                actual: usage.Details.AdditionalCounts[key: "completion_tokens_details.reasoning_tokens"]);
        }

        [Test]
        public void ParseSseUpdates_WireIdSharedAcrossChunks_BackfillsIdLessChunk()
        {
            const string sse =
                "data: {\"id\":\"chatcmpl-1\",\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"b\"}}]}\n";
            List<MEAI.ChatResponseUpdate> list = MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: sse).ToList();
            Assert.AreEqual(expected: 2, actual: list.Count);
            Assert.AreEqual(expected: "chatcmpl-1", actual: list[index: 0].ResponseId);
            Assert.AreEqual(expected: "chatcmpl-1", actual: list[index: 0].MessageId);
            Assert.AreEqual(expected: "chatcmpl-1", actual: list[index: 1].ResponseId);
            Assert.AreEqual(expected: "chatcmpl-1", actual: list[index: 1].MessageId);
        }

        [Test]
        public void ParseSseUpdates_ChangedWireIdWithinAttempt_KeepsOriginalMessageIdentity()
        {
            const string sse =
                "data: {\"id\":\"chatcmpl-1\",\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n" +
                "data: {\"id\":\"chatcmpl-2\",\"choices\":[{\"delta\":{\"content\":\"b\"}}]}\n";
            List<MEAI.ChatResponseUpdate> list = MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: sse).ToList();
            Assert.AreEqual(expected: 2, actual: list.Count);
            Assert.AreEqual(expected: "chatcmpl-1", actual: list[index: 0].MessageId);
            Assert.AreEqual(expected: "chatcmpl-1", actual: list[index: 1].MessageId);
        }

        [Test]
        public void ParseSseUpdates_LateWireId_DoesNotInventAnotherAssistantMessage()
        {
            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n" +
                "data: {\"id\":\"wire-id\",\"choices\":[{\"delta\":{\"content\":\"b\"}}]}\n";
            List<MEAI.ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: sse).ToList();
            Assert.AreEqual(expected: updates[index: 0].MessageId, actual: updates[index: 1].MessageId);
            Assert.AreEqual(expected: "wire-id", actual: updates[index: 1].ResponseId);
            Assert.AreEqual(expected: "ab", actual: string.Concat(values: updates.Select(update => update.Text)));
        }

        [Test]
        public void ParseSseUpdates_FinishOnlyFrame_PreservesTerminalSignal()
        {
            MEAI.ChatResponseUpdate update = MeaiOpenAiChatClient.ParseSseDataLineForTests(
                dataJson: "{\"id\":\"terminal\",\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}");
            Assert.IsNotNull(anObject: update);
            Assert.AreEqual(expected: MEAI.ChatFinishReason.Stop, actual: update.FinishReason);
            Assert.IsEmpty(aString: update.Text);
        }

        [Test]
        public void ParseSseDataLine_IdLessChunk_GetsSyntheticMessageId()
        {
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(
                dataJson: "{\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}");
            Assert.IsNotNull(anObject: u);
            Assert.IsNotEmpty(aString: u.ResponseId);
            StringAssert.StartsWith(expected: "synth_", actual: u.ResponseId);
            Assert.AreEqual(expected: u.ResponseId, actual: u.MessageId);
        }

        [Test]
        public void ParseSseDataLine_FinishReasonChunk_MapsToNativeContract()
        {
            MEAI.ChatResponseUpdate u = MeaiOpenAiChatClient.ParseSseDataLineForTests(
                dataJson:
                "{\"id\":\"chatcmpl-f\",\"choices\":[{\"finish_reason\":\"tool_calls\",\"delta\":{\"content\":\"done\"}}]}");
            Assert.IsNotNull(anObject: u);
            Assert.AreEqual(expected: "done", actual: u.Text);
            Assert.AreEqual(expected: MEAI.ChatFinishReason.ToolCalls, actual: u.FinishReason);
            Assert.AreEqual(expected: "chatcmpl-f", actual: u.MessageId);
        }

        [Test]
        public void DrainPerChunk_WireId_PropagatesToDrainedToolCallUpdate()
        {
            string[] chunks =
            {
                "{\"id\":\"chatcmpl-t\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"go\",\"arguments\":\"{\\\"a\\\":1}\"}}]}}]}"
            };
            List<MEAI.ChatResponseUpdate> perChunk = MeaiOpenAiChatClient.DrainPerChunkForTests(dataJsonChunks: chunks);
            Assert.IsNotNull(anObject: perChunk[index: 0]);
            Assert.AreEqual(expected: "chatcmpl-t", actual: perChunk[index: 0].ResponseId);
            Assert.AreEqual(expected: "chatcmpl-t", actual: perChunk[index: 0].MessageId);
            Assert.IsNull(anObject: perChunk[index: 1]);
        }

        [Test]
        public void ParseSseDataLine_TextAndUsageTogether_PreservesBoth()
        {
            MEAI.ChatResponseUpdate update = MeaiOpenAiChatClient.ParseSseDataLineForTests(
                dataJson:
                "{\"choices\":[{\"delta\":{\"content\":\"answer\"}}],\"usage\":{\"prompt_tokens_details\":{\"cached_tokens\":7}}}");
            Assert.AreEqual(expected: "answer", actual: update.Text);
            MEAI.UsageContent usage = update.Contents.OfType<MEAI.UsageContent>().Single();
            Assert.AreEqual(expected: 7L,
                actual: usage.Details.AdditionalCounts[key: "prompt_tokens_details.cached_tokens"]);
        }

        [Test]
        public void ParseSseUpdates_UsageChunkWithDetails_PopulatesAdditionalCounts()
        {
            const string sse =
                "data: {\"id\":\"chatcmpl-u\",\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":7,\"total_tokens\":17," +
                "\"prompt_tokens_details\":{\"cached_tokens\":4},\"completion_tokens_details\":{\"reasoning_tokens\":6}}}\n\n";
            List<MEAI.ChatResponseUpdate> updates = MeaiOpenAiChatClient.ParseSseUpdatesForTests(raw: sse).ToList();
            Assert.AreEqual(expected: 1, actual: updates.Count);
            Assert.AreEqual(expected: "chatcmpl-u", actual: updates[index: 0].ResponseId);
            Assert.AreEqual(expected: "chatcmpl-u", actual: updates[index: 0].MessageId);
            MEAI.UsageContent usage = updates[index: 0].Contents?.OfType<MEAI.UsageContent>().FirstOrDefault();
            Assert.NotNull(anObject: usage);
            Assert.AreEqual(expected: 4L,
                actual: usage.Details.AdditionalCounts[key: "prompt_tokens_details.cached_tokens"]);
            Assert.AreEqual(expected: 6L,
                actual: usage.Details.AdditionalCounts[key: "completion_tokens_details.reasoning_tokens"]);
            Assert.AreEqual(expected: 17L, actual: usage.Details.TotalTokenCount);
        }

        /// <summary>
        /// A provider delta reaches the consumer WHOLE — one SSE event in, one update out.
        /// <para>
        /// This replaces a test that asserted the opposite. A text delta over 24 characters used to be
        /// re-cut into word-sized pieces spaced 15 ms apart, so that a provider batching many tokens
        /// into one event would "look" like per-token streaming. That is an illusion built on the
        /// transport: it puts an artificial delay on the critical path, allocates per manufactured
        /// piece, and hands the consumer a stream whose shape never existed. Streaming means the
        /// consumer sees what arrived, when it arrived — a provider that batches is a provider that
        /// batches, and hiding it here hides it from whoever would otherwise fix it. This test exists
        /// so the smoothing cannot come back unnoticed.
        /// </para>
        /// </summary>
        [Test]
        public async Task GetStreamingResponseAsync_LargeTextDelta_ReachesTheConsumerWhole()
        {
            const string text = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJ";
            const string sse =
                "data: {\"id\":\"chatcmpl-s\",\"model\":\"router/smooth\",\"choices\":[{\"delta\":{\"content\":\"" +
                text + "\"}}]}\n\n" +
                "data: [DONE]\n\n";
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(),
                transport: new DoneSentinelTransport(sse: sse));
            List<MEAI.ChatResponseUpdate> textUpdates = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                    textUpdates.Add(item: update);

            Assert.AreEqual(expected: 1, actual: textUpdates.Count,
                message:
                "One provider delta must produce exactly one update: re-cutting it is manufactured streaming.");
            Assert.AreEqual(expected: text, actual: textUpdates[index: 0].Text);
            Assert.AreEqual(expected: "router/smooth", actual: textUpdates[index: 0].ModelId);
            Assert.AreEqual(expected: "chatcmpl-s", actual: textUpdates[index: 0].ResponseId);
            Assert.AreEqual(expected: "chatcmpl-s", actual: textUpdates[index: 0].MessageId);
        }

        [Test]
        public async Task GetStreamingResponseAsync_EmptyStreamRepeated_FallsBackToNonStreamingCompletion()
        {
            // An SSE 200 that carries only keep-alive comments (upstream rate limit hidden behind a
            // proxy) must NOT burn the full 10-attempt backoff budget: after a few empty streams the
            // turn falls back to ONE plain completion and the user still gets the answer.
            EmptyStreamThenNonStreamingTransport transport = new();
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            List<string> parts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                    parts.Add(item: update.Text);

            Assert.AreEqual(expected: "fallback answer", actual: string.Concat(values: parts),
                message: "The non-streaming fallback answer must surface through the streaming iterator.");
            Assert.AreEqual(expected: 3, actual: transport.StreamOpens,
                message: "An empty stream must retry only emptyStreamMaxAttempts (3) times.");
            Assert.AreEqual(expected: 1, actual: transport.NonStreamingCalls,
                message: "After the empty-stream retries exactly one non-streaming completion runs.");
        }

        [Test]
        public async Task GetStreamingResponseAsync_PartialEof_PreservesPartialAndFailsWithoutFallback()
        {
            AsyncChunkedSseTransport transport = new(chunks: new[]
                { "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n" });
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            List<string> parts = new();

            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
            {
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                    parts.Add(item: update.Text);
            });

            Assert.AreEqual(expected: "partial", actual: string.Concat(values: parts));
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: failure.ErrorCode);
        }

        [Test]
        public async Task GetStreamingResponseAsync_FinishReasonWithoutDone_IsTerminalCompletion()
        {
            AsyncChunkedSseTransport transport = new(chunks: new[]
                { "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n" });
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            List<string> parts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                parts.Add(item: update.Text);

            Assert.AreEqual(expected: "answer", actual: string.Concat(values: parts));
        }

        [TestCase(arg: "{\"secret-provider-token\":")]
        [TestCase(arg: "[\"secret-provider-token\"]")]
        [TestCase(arg: "{\"choices\":[{\"delta\":{\"content\":{\"secret-provider-token\":1}}}]}")]
        [TestCase(
            arg:
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":{\"secret-provider-token\":1}}}]}}]}")]
        [TestCase(
            arg:
            "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":-1,\"function\":{\"name\":\"secret-provider-token\"}}]}}]}")]
        [TestCase(arg: "{\"choices\":[],\"usage\":{\"completion_tokens\":\"secret-provider-token\"}}")]
        public void GetStreamingResponseAsync_MalformedDataAfterPartialOutput_FailsAndRedacts(string malformed)
        {
            AsyncChunkedSseTransport transport = new(chunks: new[]
            {
                "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n",
                "data: " + malformed + "\n\n",
                "data: [DONE]\n\n"
            });
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            List<string> parts = new();
            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
            {
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                    parts.Add(item: update.Text);
            });

            Assert.AreEqual(expected: "partial", actual: string.Concat(values: parts));
            Assert.AreEqual(expected: LlmErrorCode.ProviderError, actual: failure.ErrorCode);
            Assert.IsEmpty(aString: failure.ProviderErrorBody);
            StringAssert.DoesNotContain(expected: "secret-provider-token", actual: failure.ToString());
        }

        [TestCase(arg: "answer")]
        [TestCase(arg: "2026-09-08T10:00:00.000Z")]
        [TestCase(arg: "2026-09-08T15:00:00.1234567+05:00")]
        public async Task GetStreamingResponseAsync_CommentsUsageAndUnknownExtensions_RemainValid(string expectedText)
        {
            AsyncChunkedSseTransport transport = new(chunks: new[]
            {
                ": keep-alive\n\n",
                "data: {\"vendor_extension\":{\"phase\":\"custom\"}}\n\n",
                "data: {\"choices\":[{\"delta\":{\"content\":null}}]}\n\n",
                "data: {\"choices\":[{\"delta\":{\"content\":" +
                Newtonsoft.Json.JsonConvert.SerializeObject(value: expectedText) + "}}]}\n\n",
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":6}}\n\n",
                "data: [DONE]\n\n"
            });
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            List<string> parts = new();
            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                parts.Add(item: update.Text);

            Assert.AreEqual(expected: expectedText, actual: string.Concat(values: parts));
        }

        [Test]
        public void GetStreamingResponseAsync_ErrorFrame_IsTypedAndRedacted()
        {
            ProgressOnlyTransport transport =
                new(sse: "data: {\"error\":{\"code\":502,\"message\":\"secret-provider-token\"}}\n\n");
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);

            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
            {
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                {
                }
            });

            StringAssert.DoesNotContain(expected: "secret-provider-token", actual: failure.ToString());
            Assert.IsEmpty(aString: failure.ProviderErrorBody);
            Assert.AreEqual(expected: 502, actual: failure.HttpStatus);
            Assert.AreEqual(expected: 1, actual: transport.StreamOpens);
        }

        [Test]
        public async Task GetStreamingResponseAsync_ServerManagedKeepAlive_UsesConfiguredDeadline()
        {
            {
                AsyncChunkedSseTransport transport = new(chunks: new[]
                {
                    ": keep-alive\n\n", "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"}}]}\n\ndata: [DONE]\n\n"
                });
                DoneSentinelSettings settings = new() { ExecutionMode = LlmExecutionMode.ServerManagedApi };
                MeaiOpenAiChatClient client = new(settings: settings, transport: transport);
                List<string> parts = new();

                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                    parts.Add(item: update.Text);

                Assert.AreEqual(expected: "answer", actual: string.Concat(values: parts),
                    message: "A managed endpoint may legitimately omit reasoning progress frames.");
            }
        }

        [Test]
        public async Task GetStreamingResponseAsync_ProgressOnlyTerminal_FailsWithoutFallback()
        {
            // WHY: Progress proves generation, not a completed answer; it must not trigger a fresh fallback attempt.
            {
                const string sse =
                    "data: {\"generation_progress\":{\"phase\":\"processing\"},\"choices\":[]}\n\n" +
                    "data: {\"generation_progress\":{\"phase\":\"processing\"},\"choices\":[]}\n\n" +
                    "data: [DONE]\n\n";
                ProgressOnlyTransport transport = new(sse: sse);
                MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
                List<MEAI.ChatResponseUpdate> updates = new();

                LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
                {
                    await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                       chatMessages: new[]
                                           { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                        updates.Add(item: update);
                });
                Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: failure.ErrorCode);

                Assert.GreaterOrEqual(arg1: updates.Count, arg2: 1,
                    message: "Progress frames must surface as parsed deltas, not vanish.");
                Assert.IsTrue(condition: updates.All(u => string.IsNullOrEmpty(value: u.Text)),
                    message: "Progress carries no visible text.");
                Assert.IsTrue(condition: updates.All(u =>
                        !(u.Contents ?? new List<MEAI.AIContent>()).OfType<MEAI.TextReasoningContent>().Any()),
                    message: "Progress carries no reasoning.");
                Assert.AreEqual(expected: 1, actual: transport.StreamOpens,
                    message: "Progress cannot silently complete an empty answer or trigger a mixed fallback.");
            }
        }

        [Test]
        public async Task GetStreamingResponseAsync_RateLimited429Once_RetriesAndCompletes()
        {
            // Free-tier providers (OpenRouter :free and similar) reject bursts with 429 routinely;
            // the next window usually accepts. The single bounded retry must absorb that instead of
            // surfacing "Error: HTTP error 429" to the player on the first hit.
            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\n" +
                "data: [DONE]\n\n";
            RateLimit429ThenSseTransport transport = new(failures: 1, sse: sse);
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            List<string> parts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                    parts.Add(item: update.Text);

            Assert.AreEqual(expected: "ok", actual: string.Concat(values: parts),
                message: "The stream must complete after a 429 absorbed by the rate-limit retry.");
            Assert.AreEqual(expected: 2, actual: transport.StreamOpens,
                message: "One 429 must consume exactly the single retry (2 opens total).");
        }

        [Test]
        public async Task GetStreamingResponseAsync_RateLimitedPersists_FallsBackToNonStreaming()
        {
            // Request → retry → FALLBACK: when the stream keeps 429-ing after the retry budget,
            // the turn must try ONE plain completion before surfacing any error.
            RateLimit429ThenSseTransport transport = new(failures: 99, sse: "data: [DONE]\n\n")
            {
                NonStreamingBody =
                    "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"fallback answer\"}}]}"
            };
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            List<string> parts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                    parts.Add(item: update.Text);

            Assert.AreEqual(expected: "fallback answer", actual: string.Concat(values: parts),
                message: "Persistent 429 on the stream must be rescued by the non-streaming fallback.");
            Assert.AreEqual(expected: 2, actual: transport.StreamOpens,
                message: "1 initial attempt + 1 retry before the fallback.");
            Assert.AreEqual(expected: 1, actual: transport.NonStreamingCalls,
                message: "Exactly one non-streaming fallback request.");
        }

        [Test]
        public async Task GetStreamingResponseAsync_RateLimited429Exhausted_ThrowsRateLimited()
        {
            // Stream 429s twice (initial + retry) AND the fallback completion 429s too:
            // only now the typed RateLimited error surfaces, with no hidden extra rounds.
            // (Deliberately NOT Assert.ThrowsAsync: its sync-over-async wait can deadlock EditMode.)
            RateLimit429ThenSseTransport transport = new(failures: 99, sse: "data: [DONE]\n\n")
            {
                NonStreamingBody = null // non-streaming endpoint also answers 429
            };
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);

            LlmClientException caught = null;
            try
            {
                await foreach (MEAI.ChatResponseUpdate _ in client.GetStreamingResponseAsync(
                                   chatMessages: new[]
                                       { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                {
                }
            }
            catch (LlmClientException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message: "Exhausted retries + failed fallback must surface a typed LlmClientException.");
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: caught.ErrorCode);
            Assert.AreEqual(expected: 2, actual: transport.StreamOpens,
                message: "1 initial attempt + 1 retry on the stream.");
            Assert.AreEqual(expected: 1, actual: transport.NonStreamingCalls,
                message: "The fallback completion runs exactly once (zero extra retries), then the error surfaces.");
        }

        [Test]
        public async Task GetStreamingResponseAsync_TransportSendFailsOnce_RetriesAndCompletes()
        {
            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\n" +
                "data: [DONE]\n\n";
            FailSendOnceSseTransport transport = new(sse: sse);
            MeaiOpenAiChatClient client = new(settings: new DoneSentinelSettings(), transport: transport);
            List<string> parts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                    parts.Add(item: update.Text);

            Assert.AreEqual(expected: "hello", actual: string.Concat(values: parts),
                message: "The stream must complete after retrying a transient transport send failure on open.");
            Assert.AreEqual(expected: 2, actual: transport.Calls,
                message: "A transport send failure on stream-open must trigger exactly one retry (2 opens total).");
        }

        [Test]
        public async Task GetStreamingResponseAsync_SlowConsumerBetweenUpdates_DoesNotTripStallTimeout()
        {
            // The streaming iterator is pull-based: the consumer (MeaiLlmClient) executes tool
            // calls (up to tens of seconds) between MoveNexts. Here the wall time between SSE
            // lines exceeds the 1s transport timeout ONLY because of consumer-side delay, which
            // must not count against the stall budget - the stream is healthy.
            string[] chunks =
            {
                "data: {\"choices\":[{\"delta\":{\"content\":\"A\"}}]}\n\n",
                "data: {\"choices\":[{\"delta\":{\"content\":\"B\"}}]}\n\n",
                "data: [DONE]\n\n"
            };
            OpenAiHttpOptions settings = OpenAiHttpOptions.From(source: new ShortTimeoutSettings());
            settings.RequestTimeoutSeconds = 0;
            settings.ResponseWaitTimeoutSeconds = 1;
            MeaiOpenAiChatClient client = new(settings: settings,
                transport: new AsyncChunkedSseTransport(chunks: chunks));
            List<string> parts = new();

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hi") }))
                if (!string.IsNullOrEmpty(value: update.Text))
                {
                    parts.Add(item: update.Text);
                    await Task.Delay(millisecondsDelay: 1200); // simulated slow tool execution between MoveNexts
                }

            Assert.AreEqual(expected: "AB", actual: string.Concat(values: parts),
                message: "A healthy stream with a slow consumer must complete without 'LLM SSE stalled'.");
        }

        [Test]
        public void AccumulateToolCallDeltas_ArgumentsSplitAcrossChunks_Reassemble()
        {
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"search\",\"arguments\":\"{\\\"qu\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"ery\\\":\\\"cat\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"s\\\"}\"}}]}}]}"
            };

            MEAI.ChatResponseUpdate update =
                MeaiOpenAiChatClient.AccumulateToolCallDeltasForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: update);
            MEAI.FunctionCallContent call = update.Contents.OfType<MEAI.FunctionCallContent>().Single();
            Assert.AreEqual(expected: "search", actual: call.Name);
            Assert.AreEqual(expected: "call_1", actual: call.CallId);
            Assert.AreEqual(expected: "cats", actual: call.Arguments[key: "query"]);
            Assert.IsFalse(
                condition: call.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests));
        }

        [Test]
        public void AccumulateToolCallDeltas_NameInFirstChunk_ArgsInLaterChunks_Reassemble()
        {
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_2\",\"function\":{\"name\":\"add\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"a\\\":1,\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"b\\\":2}\"}}]}}]}"
            };

            MEAI.ChatResponseUpdate update =
                MeaiOpenAiChatClient.AccumulateToolCallDeltasForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: update);
            MEAI.FunctionCallContent call = update.Contents.OfType<MEAI.FunctionCallContent>().Single();
            Assert.AreEqual(expected: "add", actual: call.Name);
            Assert.AreEqual(expected: "call_2", actual: call.CallId);
            Assert.AreEqual(expected: 1L, actual: Convert.ToInt64(value: call.Arguments[key: "a"]));
            Assert.AreEqual(expected: 2L, actual: Convert.ToInt64(value: call.Arguments[key: "b"]));
        }

        [Test]
        public void AccumulateToolCallDeltas_TwoParallelCalls_BothMaterialize()
        {
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"function\":{\"name\":\"alpha\",\"arguments\":\"{\\\"x\\\":\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_b\",\"function\":{\"name\":\"beta\",\"arguments\":\"{\\\"y\\\":\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"1}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"function\":{\"arguments\":\"2}\"}}]}}]}"
            };

            MEAI.ChatResponseUpdate update =
                MeaiOpenAiChatClient.AccumulateToolCallDeltasForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: update);
            List<MEAI.FunctionCallContent> calls =
                update.Contents.OfType<MEAI.FunctionCallContent>().ToList();
            Assert.AreEqual(expected: 2, actual: calls.Count);

            MEAI.FunctionCallContent alpha = calls.Single(c => c.Name == "alpha");
            Assert.AreEqual(expected: "call_a", actual: alpha.CallId);
            Assert.AreEqual(expected: 1L, actual: Convert.ToInt64(value: alpha.Arguments[key: "x"]));

            MEAI.FunctionCallContent beta = calls.Single(c => c.Name == "beta");
            Assert.AreEqual(expected: "call_b", actual: beta.CallId);
            Assert.AreEqual(expected: 2L, actual: Convert.ToInt64(value: beta.Arguments[key: "y"]));
        }

        [Test]
        public void AccumulateToolCallDeltas_ReusedIndexWithDifferentId_DoesNotMergeCalls()
        {
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"function\":{\"name\":\"alpha\",\"arguments\":\"{\\\"x\\\":1}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_b\",\"function\":{\"name\":\"beta\",\"arguments\":\"{\\\"y\\\":2}\"}}]}}]}"
            };

            MEAI.ChatResponseUpdate update =
                MeaiOpenAiChatClient.AccumulateToolCallDeltasForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: update);
            List<MEAI.FunctionCallContent> calls = update.Contents.OfType<MEAI.FunctionCallContent>().ToList();
            Assert.AreEqual(expected: 2, actual: calls.Count);

            MEAI.FunctionCallContent alpha = calls.Single(c => c.CallId == "call_a");
            Assert.AreEqual(expected: "alpha", actual: alpha.Name);
            Assert.AreEqual(expected: 1L, actual: Convert.ToInt64(value: alpha.Arguments[key: "x"]));

            MEAI.FunctionCallContent beta = calls.Single(c => c.CallId == "call_b");
            Assert.AreEqual(expected: "beta", actual: beta.Name);
            Assert.AreEqual(expected: 2L, actual: Convert.ToInt64(value: beta.Arguments[key: "y"]));
        }

        [Test]
        public void AccumulateToolCallDeltas_MissingIndexWhileAllPendingComplete_DropsFragmentKeepsCalls()
        {
            // Both pending calls already hold COMPLETE argument JSON, so neither can own the
            // id/index-less fragment: it is dropped, and both calls must survive UNPOISONED
            // (previously ALL pending calls were force-failed, breaking parallel tool calling).
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"function\":{\"name\":\"alpha\",\"arguments\":\"{\\\"x\\\":1}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_b\",\"function\":{\"name\":\"beta\",\"arguments\":\"{\\\"y\\\":2}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"function\":{\"arguments\":\"unowned\"}}]}}]}"
            };

            MEAI.ChatResponseUpdate update =
                MeaiOpenAiChatClient.AccumulateToolCallDeltasForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: update);
            List<MEAI.FunctionCallContent> calls = update.Contents.OfType<MEAI.FunctionCallContent>().ToList();
            Assert.AreEqual(expected: 2, actual: calls.Count);
            Assert.IsFalse(
                condition: calls.Any(c =>
                    c.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests)),
                message: "Calls with complete arguments cannot own the lost fragment and must not be poisoned.");
            Assert.AreEqual(expected: 1L,
                actual: Convert.ToInt64(value: calls.Single(c => c.Name == "alpha").Arguments[key: "x"]));
            Assert.AreEqual(expected: 2L,
                actual: Convert.ToInt64(value: calls.Single(c => c.Name == "beta").Arguments[key: "y"]));
        }

        [Test]
        public void AccumulateToolCallDeltas_MissingIndexWithSoleOpenCall_AttributesFragmentToIt()
        {
            // Exactly one pending call still has OPEN argument JSON: the id/index-less fragment can
            // only belong to it, so it must be attributed there and both calls must materialize clean.
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"function\":{\"name\":\"alpha\",\"arguments\":\"{\\\"x\\\":1}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_b\",\"function\":{\"name\":\"beta\",\"arguments\":\"{\\\"y\\\":\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"function\":{\"arguments\":\"2}\"}}]}}]}"
            };

            MEAI.ChatResponseUpdate update =
                MeaiOpenAiChatClient.AccumulateToolCallDeltasForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: update);
            List<MEAI.FunctionCallContent> calls = update.Contents.OfType<MEAI.FunctionCallContent>().ToList();
            Assert.AreEqual(expected: 2, actual: calls.Count);
            Assert.IsFalse(
                condition: calls.Any(c =>
                    c.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests)),
                message: "An unambiguous index-less fragment must be attributed, not poison the pending calls.");
            Assert.AreEqual(expected: 1L,
                actual: Convert.ToInt64(value: calls.Single(c => c.Name == "alpha").Arguments[key: "x"]));
            Assert.AreEqual(expected: 2L,
                actual: Convert.ToInt64(value: calls.Single(c => c.Name == "beta").Arguments[key: "y"]),
                message: "The fragment must complete the sole open call's arguments.");
        }

        [Test]
        public void AccumulateToolCallDeltas_MissingIndexWithMultipleOpenCalls_PoisonsOnlyOpenOnes()
        {
            // Two calls open, one complete: attribution is genuinely ambiguous between the OPEN
            // calls only - they get parse-error markers, the completed call must survive clean.
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"function\":{\"name\":\"alpha\",\"arguments\":\"{\\\"x\\\":1}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_b\",\"function\":{\"name\":\"beta\",\"arguments\":\"{\\\"y\\\":\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":2,\"id\":\"call_c\",\"function\":{\"name\":\"gamma\",\"arguments\":\"{\\\"z\\\":\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"function\":{\"arguments\":\"unowned\"}}]}}]}"
            };

            MEAI.ChatResponseUpdate update =
                MeaiOpenAiChatClient.AccumulateToolCallDeltasForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: update);
            List<MEAI.FunctionCallContent> calls = update.Contents.OfType<MEAI.FunctionCallContent>().ToList();
            Assert.AreEqual(expected: 3, actual: calls.Count);
            MEAI.FunctionCallContent alpha = calls.Single(c => c.Name == "alpha");
            Assert.IsFalse(
                condition: alpha.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests),
                message: "The completed call cannot own the fragment and must not be poisoned.");
            Assert.AreEqual(expected: 1L, actual: Convert.ToInt64(value: alpha.Arguments[key: "x"]));
            Assert.IsTrue(condition: calls.Where(c => c.Name != "alpha").All(c =>
                    c.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests)),
                message: "Both still-open calls are genuinely ambiguous owners and must surface parse errors.");
        }

        [Test]
        public void AccumulateToolCallDeltas_MalformedJson_SurfacesRawArgsNotSilentlyEmpty()
        {
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_3\",\"function\":{\"name\":\"broken\",\"arguments\":\"{\\\"q\\\":\\\"unclo\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"sed\"}}]}}]}"
            };

            MEAI.ChatResponseUpdate update =
                MeaiOpenAiChatClient.AccumulateToolCallDeltasForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: update);
            MEAI.FunctionCallContent call = update.Contents.OfType<MEAI.FunctionCallContent>().Single();
            Assert.AreEqual(expected: "broken", actual: call.Name);
            Assert.IsTrue(
                condition: call.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests),
                message: "Malformed arguments must surface a parse-error marker rather than silently empty args.");
            Assert.AreEqual(
                expected: "{\"q\":\"unclosed",
                actual: call.Arguments[key: MeaiOpenAiChatClient.ToolCallRawArgumentsKeyForTests]);
        }

        // --- Execute-as-you-stream: DrainCompleted must surface each call the moment its JSON closes ---

        [Test]
        public void DrainCompleted_WholeCallPerChunk_SurfacesImmediately()
        {
            // A bridge/provider that sends one COMPLETE call per SSE chunk: each call must drain on
            // its own chunk, not wait for the final flush.
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"spawn\",\"arguments\":\"{\\\"n\\\":\\\"t1\\\"}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"c2\",\"function\":{\"name\":\"spawn\",\"arguments\":\"{\\\"n\\\":\\\"t2\\\"}\"}}]}}]}"
            };

            List<MEAI.ChatResponseUpdate> perChunk = MeaiOpenAiChatClient.DrainPerChunkForTests(dataJsonChunks: chunks);

            Assert.AreEqual(expected: 3, actual: perChunk.Count); // one per chunk + final flush
            Assert.IsNotNull(anObject: perChunk[index: 0], message: "First complete call must drain on its own chunk.");
            Assert.AreEqual(expected: "t1",
                actual: perChunk[index: 0].Contents.OfType<MEAI.FunctionCallContent>().Single().Arguments[key: "n"]);
            Assert.IsNotNull(anObject: perChunk[index: 1],
                message: "Second complete call must drain on its own chunk.");
            Assert.AreEqual(expected: "t2",
                actual: perChunk[index: 1].Contents.OfType<MEAI.FunctionCallContent>().Single().Arguments[key: "n"]);
            Assert.IsNull(anObject: perChunk[index: 2], message: "Nothing must be left for the final flush.");
        }

        [Test]
        public void DrainCompleted_FragmentedArgs_DrainsOnlyWhenJsonCloses()
        {
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"search\",\"arguments\":\"{\\\"qu\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"ery\\\":\\\"cat\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"s\\\"}\"}}]}}]}"
            };

            List<MEAI.ChatResponseUpdate> perChunk = MeaiOpenAiChatClient.DrainPerChunkForTests(dataJsonChunks: chunks);

            Assert.IsNull(anObject: perChunk[index: 0], message: "Args still open - must not drain.");
            Assert.IsNull(anObject: perChunk[index: 1], message: "Args still open - must not drain.");
            Assert.IsNotNull(anObject: perChunk[index: 2], message: "Args JSON closed - must drain NOW, not at flush.");
            Assert.AreEqual(expected: "cats",
                actual: perChunk[index: 2].Contents.OfType<MEAI.FunctionCallContent>().Single()
                    .Arguments[key: "query"]);
            Assert.IsNull(anObject: perChunk[index: 3], message: "Nothing must be left for the final flush.");
        }

        [Test]
        public void DrainCompleted_InterleavedCalls_EarlierOpenCallBlocksLaterClosedCall()
        {
            // Contiguous-prefix contract: a later-indexed call whose JSON closes first must NOT
            // drain (and execute) before an earlier-indexed call that is still open - dependent
            // pairs (create -> configure) rely on provider index order across chunks.
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"ca\",\"function\":{\"name\":\"alpha\",\"arguments\":\"{\\\"x\\\":\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"cb\",\"function\":{\"name\":\"beta\",\"arguments\":\"{\\\"y\\\":2}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"1}\"}}]}}]}"
            };

            List<MEAI.ChatResponseUpdate> perChunk = MeaiOpenAiChatClient.DrainPerChunkForTests(dataJsonChunks: chunks);

            Assert.IsNull(anObject: perChunk[index: 0], message: "alpha still open.");
            Assert.IsNull(anObject: perChunk[index: 1],
                message: "beta is ready but index 0 (alpha) is still open - beta must stay blocked.");
            Assert.IsNotNull(anObject: perChunk[index: 2],
                message: "alpha closed - the whole ready prefix drains now.");
            List<MEAI.FunctionCallContent> calls =
                perChunk[index: 2].Contents.OfType<MEAI.FunctionCallContent>().ToList();
            Assert.AreEqual(expected: 2, actual: calls.Count,
                message: "alpha and beta must drain together once alpha closes.");
            Assert.AreEqual(expected: "alpha", actual: calls[index: 0].Name,
                message: "Drained calls must surface in index order.");
            Assert.AreEqual(expected: "beta", actual: calls[index: 1].Name,
                message: "Drained calls must surface in index order.");
            Assert.IsNull(anObject: perChunk[index: 3], message: "Nothing must be left for the final flush.");
        }

        [Test]
        public void DrainCompleted_LaterIndexClosesFirst_NothingDrainsUntilPrefixReady()
        {
            // Both calls fragmented; index 1 closes before index 0. Nothing may drain until the
            // earlier index closes, then both drain in ONE update, in index order.
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"ca\",\"function\":{\"name\":\"alpha\",\"arguments\":\"{\\\"x\\\":\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"cb\",\"function\":{\"name\":\"beta\",\"arguments\":\"{\\\"y\\\":\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"function\":{\"arguments\":\"2}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"1}\"}}]}}]}"
            };

            List<MEAI.ChatResponseUpdate> perChunk = MeaiOpenAiChatClient.DrainPerChunkForTests(dataJsonChunks: chunks);

            Assert.IsNull(anObject: perChunk[index: 0], message: "alpha still open.");
            Assert.IsNull(anObject: perChunk[index: 1], message: "both still open.");
            Assert.IsNull(anObject: perChunk[index: 2],
                message: "beta closed but alpha (earlier index) is still open - nothing drains.");
            Assert.IsNotNull(anObject: perChunk[index: 3], message: "alpha closed - both drain in one update.");
            List<MEAI.FunctionCallContent> calls =
                perChunk[index: 3].Contents.OfType<MEAI.FunctionCallContent>().ToList();
            Assert.AreEqual(expected: 2, actual: calls.Count);
            Assert.AreEqual(expected: "alpha", actual: calls[index: 0].Name, message: "Index order must be preserved.");
            Assert.AreEqual(expected: "beta", actual: calls[index: 1].Name, message: "Index order must be preserved.");
            Assert.IsNull(anObject: perChunk[index: 4], message: "Nothing must be left for the final flush.");
        }

        [Test]
        public void DrainCompleted_CumulativeResendAfterDrain_IsIgnored()
        {
            // Known OpenAI-compat server misbehavior: after a call's arguments closed (and the
            // call drained and EXECUTED), the provider re-sends the full cumulative argument
            // string. That must not create a fresh pending entry and run the call a second time.
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"spawn\",\"arguments\":\"{\\\"n\\\":\\\"t1\\\"}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"spawn\",\"arguments\":\"{\\\"n\\\":\\\"t1\\\"}\"}}]}}]}"
            };

            List<MEAI.ChatResponseUpdate> perChunk = MeaiOpenAiChatClient.DrainPerChunkForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: perChunk[index: 0], message: "The call drains once, at its close.");
            Assert.AreEqual(expected: "t1",
                actual: perChunk[index: 0].Contents.OfType<MEAI.FunctionCallContent>().Single().Arguments[key: "n"]);
            Assert.IsNull(anObject: perChunk[index: 1],
                message: "Cumulative re-send of a drained call must be ignored, not re-drained.");
            Assert.IsNull(anObject: perChunk[index: 2],
                message: "Flush must emit nothing extra for the ignored re-send.");
        }

        [Test]
        public void DrainCompleted_TrailingEmptyDeltaForDrainedIndex_NoGhostPending()
        {
            // Trailing empty-arguments delta for an already-drained index must not create a ghost
            // pending entry that lingers into Flush.
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"spawn\",\"arguments\":\"{\\\"n\\\":\\\"t1\\\"}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\"}}]}}]}"
            };

            List<MEAI.ChatResponseUpdate> perChunk = MeaiOpenAiChatClient.DrainPerChunkForTests(dataJsonChunks: chunks);

            Assert.IsNotNull(anObject: perChunk[index: 0], message: "The call drains at its close.");
            Assert.IsNull(anObject: perChunk[index: 1],
                message: "Trailing empty delta for a drained index must be ignored.");
            Assert.IsNull(anObject: perChunk[index: 2], message: "Flush must emit nothing - no ghost entry may exist.");
        }

        [Test]
        public void DrainCompleted_MalformedNeverDrains_FlushSurfacesParseError()
        {
            string[] chunks =
            {
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"broken\",\"arguments\":\"{\\\"q\\\":\\\"unclo\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"sed\"}}]}}]}"
            };

            List<MEAI.ChatResponseUpdate> perChunk = MeaiOpenAiChatClient.DrainPerChunkForTests(dataJsonChunks: chunks);

            Assert.IsNull(anObject: perChunk[index: 0]);
            Assert.IsNull(anObject: perChunk[index: 1], message: "Unclosed JSON must never drain early.");
            Assert.IsNotNull(anObject: perChunk[index: 2],
                message: "Flush must still surface the malformed call with markers.");
            MEAI.FunctionCallContent call =
                perChunk[index: 2].Contents.OfType<MEAI.FunctionCallContent>().Single();
            Assert.IsTrue(
                condition: call.Arguments.ContainsKey(key: MeaiOpenAiChatClient.ToolCallParseErrorKeyForTests));
        }

        [Test]
        public void IsCompleteJsonObject_Detector_CoversStringsEscapesAndTrailingJunk()
        {
            Assert.IsTrue(condition: MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: "{}"));
            Assert.IsTrue(
                condition: MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: "  {\"a\": {\"b\": \"}\"}} \n"));
            Assert.IsTrue(condition: MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: "{\"a\": \"x\\\"}\"}"));
            Assert.IsFalse(condition: MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: ""));
            Assert.IsFalse(condition: MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: "{\"a\": 1"));
            Assert.IsFalse(condition: MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: "{\"a\": \"un"));
            Assert.IsFalse(condition: MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: "{} extra"));
            Assert.IsFalse(condition: MeaiOpenAiChatClient.IsCompleteJsonObjectForTests(s: "[1,2]"));
        }

        private sealed class DoneSentinelTransport : IOpenAiHttpTransport
        {
            private readonly string _sse;

            public DoneSentinelTransport(string sse)
            {
                _sse = sse;
            }

            public string DebugLabel => "DoneSentinel";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                    {
                        { "Content-Type", new[] { "text/event-stream" } }
                    }
                };

                return Task.FromResult(
                    result: result.WithRawStream(stream: new ThrowsAfterPayloadStream(payload: _sse)));
            }
        }

        /// <summary>
        /// Streams always contain ONLY keep-alive comments (a starved upstream behind a proxy: SSE 200,
        /// zero data lines), while the plain completion endpoint answers normally — models the
        /// empty-stream → non-streaming fallback.
        /// </summary>
        private sealed class EmptyStreamThenNonStreamingTransport : IOpenAiHttpTransport
        {
            public int StreamOpens;
            public int NonStreamingCalls;

            public string DebugLabel => "EmptyStreamFallback";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                NonStreamingCalls++;
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = 200,
                    BodyText =
                        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"fallback answer\"}}]}",
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>()
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                StreamOpens++;
                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                    {
                        { "Content-Type", new[] { "text/event-stream" } }
                    }
                };

                // Only comment keep-alives and the DONE sentinel — zero parsed deltas.
                return Task.FromResult(result: result.WithRawStream(
                    stream: new ThrowsAfterPayloadStream(payload: ": keep-alive\n\n: keep-alive\n\ndata: [DONE]\n\n")));
            }
        }

        /// <summary>
        /// Streams a fixed SSE payload once, then closes. The plain completion endpoint throws:
        /// any empty-stream retry or non-streaming fallback surfaces immediately as a failure.
        /// </summary>
        private sealed class ProgressOnlyTransport : IOpenAiHttpTransport
        {
            private readonly string _sse;

            public ProgressOnlyTransport(string sse)
            {
                _sse = sse;
            }

            public int StreamOpens { get; private set; }
            public string DebugLabel => "ProgressOnly";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(message: "ProgressOnlyTransport: fallback must never run.");
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                StreamOpens++;
                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                    {
                        { "Content-Type", new[] { "text/event-stream" } }
                    }
                };
                return Task.FromResult(
                    result: result.WithRawStream(stream: new ThrowsAfterPayloadStream(payload: _sse)));
            }
        }

        /// <summary>
        /// Streams NEVER close and never send a data line — an endless drip of ": keep-alive" SSE
        /// comments (a proxy holding a starved upstream connection open). Only the starved-stream
        /// watchdog can end an attempt. The plain completion endpoint answers normally.
        /// </summary>
        private sealed class EndlessKeepAliveTransport : IOpenAiHttpTransport
        {
            public int StreamOpens;
            public int NonStreamingCalls;

            private readonly string _prefix;

            public EndlessKeepAliveTransport(string prefix = "")
            {
                _prefix = prefix;
            }

            public string DebugLabel => "EndlessKeepAlive";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                NonStreamingCalls++;
                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = 200,
                    BodyText =
                        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"fallback answer\"}}]}",
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>()
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                StreamOpens++;
                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                    {
                        { "Content-Type", new[] { "text/event-stream" } }
                    }
                };

                return Task.FromResult(
                    result: result.WithRawStream(stream: new EndlessKeepAliveStream(prefix: _prefix)));
            }
        }

        private sealed class EndlessKeepAliveStream : Stream
        {
            private static readonly byte[] KeepAlive = Encoding.UTF8.GetBytes(s: ": keep-alive\n\n");
            private readonly byte[] _prefix;
            private int _prefixOffset;

            public EndlessKeepAliveStream(string prefix)
            {
                _prefix = Encoding.UTF8.GetBytes(s: prefix);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                return Read(buffer: buffer, offset: offset, count: count);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_prefixOffset < _prefix.Length)
                {
                    int prefixCount = Math.Min(val1: count, val2: _prefix.Length - _prefixOffset);
                    Array.Copy(sourceArray: _prefix, sourceIndex: _prefixOffset, destinationArray: buffer,
                        destinationIndex: offset, length: prefixCount);
                    _prefixOffset += prefixCount;
                    return prefixCount;
                }

                int toCopy = Math.Min(val1: count, val2: KeepAlive.Length);
                Array.Copy(sourceArray: KeepAlive, sourceIndex: 0, destinationArray: buffer, destinationIndex: offset,
                    length: toCopy);
                return toCopy;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        /// <summary>
        /// Rejects the first N stream-opens with HTTP 429 (Retry-After: 0.001 so tests stay fast),
        /// then serves a normal SSE stream — models free-tier burst rate limiting.
        /// </summary>
        private sealed class RateLimit429ThenSseTransport : IOpenAiHttpTransport
        {
            private readonly int _failures;
            private readonly string _sse;

            public RateLimit429ThenSseTransport(int failures, string sse)
            {
                _failures = failures;
                _sse = sse;
            }

            public int StreamOpens { get; private set; }
            public int NonStreamingCalls { get; private set; }

            /// <summary>Non-streaming response body; null = the endpoint answers HTTP 429 as well.</summary>
            public string NonStreamingBody { get; set; }

            public string DebugLabel => "RateLimit429";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                NonStreamingCalls++;
                if (NonStreamingBody == null)
                    return Task.FromResult(result: new OpenAiHttpPostResult
                    {
                        StatusCode = 429,
                        BodyText = "{\"error\":{\"message\":\"rate-limited upstream\",\"code\":429}}",
                        ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                        {
                            { "Retry-After", new[] { "0.001" } }
                        }
                    });

                return Task.FromResult(result: new OpenAiHttpPostResult
                {
                    StatusCode = 200,
                    BodyText = NonStreamingBody,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>()
                });
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                StreamOpens++;
                if (StreamOpens <= _failures)
                {
                    OpenAiHttpSseOpenResult limited = new()
                    {
                        StatusCode = 429,
                        ErrorBodyText = "{\"error\":{\"message\":\"rate-limited upstream\",\"code\":429}}",
                        ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                        {
                            { "Retry-After", new[] { "0.001" } },
                            { "Content-Type", new[] { "application/json" } }
                        }
                    };
                    return Task.FromResult(result: limited);
                }

                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                    {
                        { "Content-Type", new[] { "text/event-stream" } }
                    }
                };
                return Task.FromResult(
                    result: result.WithRawStream(stream: new ThrowsAfterPayloadStream(payload: _sse)));
            }
        }

        /// <summary>
        /// Fails the FIRST stream-open with a transport send error (as a stale pooled keep-alive
        /// connection does), then serves a normal SSE stream — models the bounded transport-send retry.
        /// </summary>
        private sealed class FailSendOnceSseTransport : IOpenAiHttpTransport
        {
            private readonly string _sse;
            private int _calls;

            public FailSendOnceSseTransport(string sse)
            {
                _sse = sse;
            }

            public int Calls => _calls;
            public string DebugLabel => "FailSendOnce";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                _calls++;
                if (_calls == 1)
                    throw new System.Net.Http.HttpRequestException(
                        message: "An error occurred while sending the request");

                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                    {
                        { "Content-Type", new[] { "text/event-stream" } }
                    }
                };

                return Task.FromResult(
                    result: result.WithRawStream(stream: new ThrowsAfterPayloadStream(payload: _sse)));
            }
        }

        private sealed class AsyncChunkedSseTransport : IOpenAiHttpTransport
        {
            private readonly IReadOnlyList<string> _chunks;
            private readonly int _readDelayMilliseconds;
            private readonly Task _readGate;

            public AsyncChunkedSseTransport(IReadOnlyList<string> chunks, int readDelayMilliseconds = 0,
                Task readGate = null)
            {
                _chunks = chunks;
                _readDelayMilliseconds = readDelayMilliseconds;
                _readGate = readGate;
            }

            public string DebugLabel => "AsyncChunked";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                OpenAiHttpSseOpenResult result = new()
                {
                    StatusCode = 200,
                    ResponseHeaders = new Dictionary<string, IEnumerable<string>>
                    {
                        { "Content-Type", new[] { "text/event-stream" } }
                    }
                };

                return Task.FromResult(
                    result: result.WithRawStream(stream: new AsyncChunkedReadStream(chunks: _chunks,
                        readDelayMilliseconds: _readDelayMilliseconds, readGate: _readGate)));
            }
        }

        private sealed class AsyncChunkedReadStream : Stream
        {
            private readonly Queue<byte[]> _chunks;
            private readonly int _readDelayMilliseconds;
            private readonly Task _readGate;

            public AsyncChunkedReadStream(IEnumerable<string> chunks, int readDelayMilliseconds = 0,
                Task readGate = null)
            {
                _chunks = new Queue<byte[]>(collection: chunks.Select(selector: Encoding.UTF8.GetBytes));
                _readDelayMilliseconds = readDelayMilliseconds;
                _readGate = readGate;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                await Task.Yield();
                if (_readGate != null)
                    await _readGate;
                if (_readDelayMilliseconds > 0)
                    await Task.Delay(millisecondsDelay: _readDelayMilliseconds, cancellationToken: cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return Read(buffer: buffer, offset: offset, count: count);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_chunks.Count == 0) return 0;

                byte[] chunk = _chunks.Dequeue();
                int toCopy = Math.Min(val1: count, val2: chunk.Length);
                Array.Copy(sourceArray: chunk, sourceIndex: 0, destinationArray: buffer, destinationIndex: offset,
                    length: toCopy);
                return toCopy;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        private sealed class ThrowsAfterPayloadStream : Stream
        {
            private readonly byte[] _payload;
            private int _position;

            public ThrowsAfterPayloadStream(string payload)
            {
                _payload = Encoding.UTF8.GetBytes(s: payload);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _payload.Length;

            public override long Position
            {
                get => _position;
                set => throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(result: Read(buffer: buffer, offset: offset, count: count));
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position >= _payload.Length)
                    throw new AssertionException(
                        message: "Client should stop on data: [DONE] without waiting for stream EOF.");

                int toCopy = Math.Min(val1: count, val2: _payload.Length - _position);
                Array.Copy(sourceArray: _payload, sourceIndex: _position, destinationArray: buffer,
                    destinationIndex: offset, length: toCopy);
                _position += toCopy;
                return toCopy;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        [Test]
        public void BuildMessagesPayload_ImageOnlyUserMessage_SendsOnlyTheImagePart()
        {
            // An image-only message has no TextContent; the wire must not carry the stringified
            // "Microsoft.Extensions.AI.DataContent" type name as a text part next to the image
            // (observed in the WebGL player on 2026-09-30).
            byte[] png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            List<MEAI.ChatMessage> msgs = new()
            {
                AiUserMessageBuilder.BuildUserMessage(
                    prompt: "",
                    attachments: new List<AiAttachment>
                        { AiAttachment.Image(data: png, mediaType: "image/png", fileName: "a.png") }),
                AiUserMessageBuilder.BuildUserMessage(
                    prompt: "describe",
                    attachments: new List<AiAttachment>
                        { AiAttachment.Image(data: png, mediaType: "image/png", fileName: "b.png") })
            };

            List<Dictionary<string, object>> payload =
                MeaiOpenAiChatClient.BuildMessagesPayloadForTests(msgs: msgs);

            string imageOnly = JToken.FromObject(o: payload[index: 0][key: "content"]).ToString();
            StringAssert.DoesNotContain(expected: "DataContent", actual: imageOnly);
            JArray imageOnlyParts = JArray.Parse(json: imageOnly);
            Assert.AreEqual(expected: 1, actual: imageOnlyParts.Count, message: imageOnly);
            Assert.AreEqual(expected: "image_url", actual: (string)imageOnlyParts[index: 0][key: "type"]);

            JArray withText = JArray.FromObject(o: payload[index: 1][key: "content"]);
            Assert.AreEqual(expected: 2, actual: withText.Count, message: withText.ToString());
            Assert.AreEqual(expected: "describe", actual: (string)withText[index: 0][key: "text"]);
            Assert.AreEqual(expected: "image_url", actual: (string)withText[index: 1][key: "type"]);
        }

        [Test]
        public void BuildMessagesPayload_ToolMessageWithMultipleResults_EmitsOneWireMessagePerResult()
        {
            // A Tool-role MEAI message carrying the whole turn's results must expand to one
            // OpenAI tool message per tool_call_id — serializing only the first result made
            // models re-issue the "unanswered" calls every round-trip (5 spawns became 15).
            List<MEAI.ChatMessage> msgs = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "call_1", name: "world_command",
                        arguments: new Dictionary<string, object?> { [key: "action"] = "spawn" }),
                    new MEAI.FunctionCallContent(callId: "call_2", name: "world_command",
                        arguments: new Dictionary<string, object?> { [key: "action"] = "spawn" }),
                    new MEAI.FunctionCallContent(callId: "call_3", name: "world_command",
                        arguments: new Dictionary<string, object?> { [key: "action"] = "spawn" })
                }),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionResultContent(callId: "call_1", result: "ok-1"),
                    new MEAI.FunctionResultContent(callId: "call_2", result: "ok-2"),
                    new MEAI.FunctionResultContent(callId: "call_3", result: "ok-3")
                })
            };

            List<Dictionary<string, object>> payload =
                MeaiOpenAiChatClient.BuildMessagesPayloadForTests(msgs: msgs);

            List<Dictionary<string, object>> toolMessages =
                payload.Where(m => (string)m[key: "role"] == "tool").ToList();
            Assert.AreEqual(expected: 3, actual: toolMessages.Count,
                message: "Every FunctionResultContent must become its own tool-role wire message.");
            CollectionAssert.AreEqual(
                expected: new[] { "call_1", "call_2", "call_3" },
                actual: toolMessages.Select(m => (string)m[key: "tool_call_id"]).ToArray());
            CollectionAssert.AreEqual(
                expected: new[] { "ok-1", "ok-2", "ok-3" },
                actual: toolMessages.Select(m => (string)m[key: "content"]).ToArray());

            Dictionary<string, object> assistant =
                payload.First(m => (string)m[key: "role"] == "assistant");
            Assert.AreEqual(expected: 3,
                actual: ((List<Dictionary<string, object>>)assistant[key: "tool_calls"]).Count,
                message: "All three calls must survive in the assistant message.");
        }

        [Test]
        public void BuildMessagesPayload_MissingCallId_UsesSameDeterministicIdOnEchoAndReply()
        {
            // F8: a call without a provider id must NOT get a random Guid in the assistant echo
            // while its tool reply omits tool_call_id - both sides must share one deterministic
            // synthetic id, or the model sees an unanswered call and re-issues it.
            List<MEAI.ChatMessage> msgs = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "call_real", name: "world_command",
                        arguments: new Dictionary<string, object?> { [key: "action"] = "spawn" }),
                    new MEAI.FunctionCallContent(callId: "", name: "world_command",
                        arguments: new Dictionary<string, object?> { [key: "action"] = "move" })
                }),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionResultContent(callId: "call_real", result: "ok-real"),
                    new MEAI.FunctionResultContent(callId: "", result: "ok-synth")
                })
            };

            List<Dictionary<string, object>> payload =
                MeaiOpenAiChatClient.BuildMessagesPayloadForTests(msgs: msgs);

            Dictionary<string, object> assistant = payload.First(m => (string)m[key: "role"] == "assistant");
            List<Dictionary<string, object>> toolCalls =
                (List<Dictionary<string, object>>)assistant[key: "tool_calls"];
            Assert.AreEqual(expected: "call_real", actual: (string)toolCalls[index: 0][key: "id"]);
            string syntheticId = (string)toolCalls[index: 1][key: "id"];
            Assert.IsNotEmpty(aString: syntheticId, message: "The id-less call must still get an id in the echo");
            StringAssert.StartsWith(expected: "synth_", actual: syntheticId,
                message: "Synthetic ids are deterministic, never random");

            List<Dictionary<string, object>> toolMessages =
                payload.Where(m => (string)m[key: "role"] == "tool").ToList();
            Assert.AreEqual(expected: 2, actual: toolMessages.Count);
            Assert.AreEqual(expected: "call_real", actual: (string)toolMessages[index: 0][key: "tool_call_id"]);
            Assert.IsTrue(condition: toolMessages[index: 1].ContainsKey(key: "tool_call_id"),
                message: "The reply to the id-less call must carry the synthetic id, not omit it");
            Assert.AreEqual(expected: syntheticId, actual: (string)toolMessages[index: 1][key: "tool_call_id"],
                message: "Echo and reply must use the SAME synthetic id");

            // Determinism: serializing the same history again yields the same synthetic id.
            List<Dictionary<string, object>> payloadAgain =
                MeaiOpenAiChatClient.BuildMessagesPayloadForTests(msgs: msgs);
            Dictionary<string, object> assistantAgain =
                payloadAgain.First(m => (string)m[key: "role"] == "assistant");
            Assert.AreEqual(expected: syntheticId,
                actual: (string)((List<Dictionary<string, object>>)assistantAgain[key: "tool_calls"])[index: 1][
                    key: "id"],
                message: "Synthetic ids must be stable across serializations of the same history");
        }

        [Test]
        public void BuildMessagesPayload_ParseErrorCall_EchoesRawArgumentsString()
        {
            // F9: a parse-error call's arguments carry internal marker keys; the assistant echo must
            // emit the model's ORIGINAL raw argument string, never the marker dictionary.
            const string rawArgs = "{\"action\":\"spawn\",\"prefab\":\"tre"; // truncated mid-stream
            List<MEAI.ChatMessage> msgs = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "call_1", name: "world_command",
                        arguments: new Dictionary<string, object?>
                        {
                            [key: ToolCallArgumentMarkers.RawArgumentsKey] = rawArgs,
                            [key: ToolCallArgumentMarkers.ParseErrorKey] = true
                        })
                }),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionResultContent(callId: "call_1", result: "Error: arguments JSON was truncated")
                })
            };

            List<Dictionary<string, object>> payload =
                MeaiOpenAiChatClient.BuildMessagesPayloadForTests(msgs: msgs);

            Dictionary<string, object> assistant = payload.First(m => (string)m[key: "role"] == "assistant");
            Dictionary<string, object> call =
                ((List<Dictionary<string, object>>)assistant[key: "tool_calls"])[index: 0];
            string arguments = (string)((Dictionary<string, object>)call[key: "function"])[key: "arguments"];
            Assert.AreEqual(expected: rawArgs, actual: arguments,
                message: "The raw argument string must be echoed verbatim");
            StringAssert.DoesNotContain(expected: ToolCallArgumentMarkers.RawArgumentsKey, actual: arguments,
                message: "Internal marker keys must never leak onto the wire");
            StringAssert.DoesNotContain(expected: ToolCallArgumentMarkers.ParseErrorKey, actual: arguments);
        }

        private sealed class DoneSentinelSettings : IOpenAiHttpSettings
        {
            public LlmExecutionMode ExecutionMode { get; set; }
            public string ExtraBodyJson { get; set; } = "";
            public string ApiBaseUrl => "https://example.invalid/v1";
            public bool? AllowOrphanThinkClose { get; set; }
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => "dummy";
            public float Temperature => 0f;
            public int RequestTimeoutSeconds => 30;
            public int MaxTokens => 256;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public IRequestHeaderProvider? HeaderProvider => null;
        }

        /// <summary>1-second transport timeout so consumer delays longer than the timeout are cheap to simulate.</summary>
        private sealed class ShortTimeoutSettings : IOpenAiHttpSettings
        {
            public string ApiBaseUrl => "https://example.invalid/v1";
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => "dummy";
            public float Temperature => 0f;
            public int RequestTimeoutSeconds => 1;
            public int MaxTokens => 256;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public IRequestHeaderProvider? HeaderProvider => null;
        }
    }
}
#endif
