#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using System.Text.Json;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="SmartToolCallingChatClient"/> consecutive-error
    /// counting, reset-on-success behavior, duplicate handling, and missing-tool failures.
    /// Uses portable settings; host thread marshaling belongs to the Unity adapter's own tests.
    /// </summary>
    [TestFixture]
    public sealed class SmartToolCallingChatClientEditModeTests
    {
        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task AskUserRejectsAnAnswerThatWouldOverflowTheFirstProviderExchange(bool portableLoop)
        {
            AskUserSession session = new();
            AskUserTool tool = new(session: session);
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { tool.CreateAIFunction() },
                MaxOutputTokens = 100
            };
            using JsonDocument input = JsonDocument.Parse(json:
                "[{\"header\":\"Mode\",\"question\":\"Which mode?\",\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]");
            MEAI.ChatResponse question = MakeToolCallResponse(toolName: tool.Name, callId: "ask_1",
                arguments: new Dictionary<string, object> { ["questions"] = input.RootElement });
            MEAI.ChatMessage user = new(role: MEAI.ChatRole.User, content: "Keep this request verbatim. " +
                new string(c: 'p', count: 1500));
            List<MEAI.ChatMessage> firstExchange = new() { user, question.Messages[0] };
            ITokenEstimator estimator = new HeuristicTokenEstimator();
            int reserve = options.MaxOutputTokens.Value;
            int window = ToolLoopCompaction.EstimateRequest(messages: firstExchange, chatOptions: options,
                estimator: estimator) + reserve + 80;
            ScriptedChatClient inner = new(iteration => iteration == 1 ? question : MakeTextResponse(text: "Accepted."))
            {
                Reject = messages => ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: options,
                    estimator: estimator) + reserve > window
                    ? new LlmClientException(message: "Provider context window exceeded.",
                        errorCode: LlmErrorCode.ContextLengthExceeded, httpStatus: 400)
                    : null
            };
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = 256 }, allowDuplicateToolCalls: false,
                tools: new ILlmTool[] { tool }, roleId: "Agent", maxConsecutiveErrors: 3)
            {
                LoopCompaction = new ToolLoopCompactionOptions
                {
                    ContextWindowTokens = window,
                    TriggerRatio = 1f,
                    TokenEstimator = estimator
                }
            };
            TaskCompletionSource<AskUserBatch> opened = new();
            session.Opened += batch => opened.TrySetResult(result: batch);
            using CancellationTokenSource guard = new(delay: TimeSpan.FromSeconds(value: 5));
            Task<MEAI.ChatResponse> turn = portableLoop
                ? client.GetWebGlResponseAsync(chatMessages: new[] { user }, options: options,
                    cancellationToken: guard.Token)
                : client.GetResponseAsync(chatMessages: new[] { user }, options: options, cancellationToken: guard.Token);
            Assert.AreSame(expected: opened.Task, actual: await Task.WhenAny(tasks: new Task[] { opened.Task, turn }));
            AskUserBatch pending = await opened.Task;
            string tooLong = new(c: 'x', count: 700);
            List<MEAI.ChatMessage> oversized = new(collection: firstExchange)
            {
                new(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionResultContent(callId: "ask_1",
                        result: "{\"answers\":[{\"header\":\"Mode\",\"selected\":[],\"text\":\"" + tooLong + "\"}]}")
                })
            };
            Assert.IsNotNull(anObject: inner.Reject(arg: oversized),
                message: "The fake provider must reject the request this reply would produce.");
            Assert.IsFalse(condition: session.TrySubmitText(batch: pending, text: tooLong));
            Assert.AreSame(expected: pending, actual: session.Current);
            Assert.IsFalse(condition: pending.IsClosed);
            Assert.AreEqual(expected: "Answer is too long for this conversation, please shorten it",
                actual: pending.SubmissionError);
            Assert.AreEqual(expected: 1, actual: inner.ObservedMessages.Count);

            Assert.IsTrue(condition: session.TrySubmitText(batch: pending, text: "Solo please."));
            MEAI.ChatResponse response = await turn;
            Assert.AreEqual(expected: "Accepted.", actual: response.Text);
            Assert.AreEqual(expected: 2, actual: inner.ObservedMessages.Count);
            List<MEAI.ChatMessage> followUp = inner.ObservedMessages[1];
            Assert.AreEqual(expected: user.Text, actual: followUp[0].Text);
            Assert.AreEqual(expected: "{\"answers\":[{\"header\":\"Mode\",\"selected\":[],\"text\":\"Solo please.\"}]}",
                actual: ResultForCall(request: followUp, callId: "ask_1").Result);
        }

        [TestCase(false, "camera_capture", false)]
        [TestCase(true, "camera_capture", false)]
        [TestCase(false, "render_preview", false)]
        [TestCase(true, "render_preview", false)]
        [TestCase(false, "camera_capture", true)]
        [TestCase(true, "camera_capture", true)]
        public async Task AskUserMixedImageBatchBudgetsTheLiftedFeedback(bool portableLoop, string imageToolName,
            bool previousExchange)
        {
            const string answer = "Solo please.";
            const string answerJson = "{\"answers\":[{\"header\":\"Mode\",\"selected\":[],\"text\":\"" + answer + "\"}]}";
            AskUserSession session = new();
            AskUserTool ask = new(session: session);
            byte[] jpeg = new byte[256];
            string imageSummary = "{\"ok\":true,\"summary\":\"" + new string(c: 'p', count: 2200) + "\"}";
            DelegateLlmTool imageTool = new(name: imageToolName, description: "Returns a scene image.",
                action: (Func<LlmToolImageResult>)(() => new LlmToolImageResult(text: imageSummary,
                    image: AiAttachment.Image(data: jpeg, mediaType: "image/jpeg"))));
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { imageTool.CreateAIFunction(), ask.CreateAIFunction() },
                MaxOutputTokens = 100
            };
            List<ILlmTool> tools = new() { imageTool, ask };
            using JsonDocument input = JsonDocument.Parse(json:
                "[{\"header\":\"Mode\",\"question\":\"Which mode?\",\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]");
            MEAI.ChatResponse batch = MakeToolCallResponse(toolName: ask.Name, callId: "ask_1",
                arguments: new Dictionary<string, object> { ["questions"] = input.RootElement });
            batch.Messages[0].Contents.Insert(index: 0,
                item: new MEAI.FunctionCallContent(callId: "image_1", name: imageToolName,
                    arguments: new Dictionary<string, object>()));
            MEAI.ChatMessage user = new(role: MEAI.ChatRole.User, content: "Inspect the scene and ask which mode to use.");
            string prompt = imageToolName == "camera_capture"
                ? ToolCallHistoryTrimmer.CameraFeedbackPrompt
                : ToolCallHistoryTrimmer.ToolImageFeedbackPrompt(toolName: imageToolName, imageCount: 1);
            MEAI.ChatMessage feedback = new(role: MEAI.ChatRole.User, contents: new List<MEAI.AIContent>
            {
                new MEAI.DataContent(data: jpeg, mediaType: "image/jpeg")
            });
            int batchRequest = previousExchange ? 2 : 1;
            List<MEAI.ChatMessage> uncut = new() { user };
            MEAI.ChatResponse prepare = null;
            if (previousExchange)
            {
                const string prepared = "Scene ready.";
                DelegateLlmTool prepareTool = new(name: "prepare_scene", description: "Prepares the scene.",
                    action: (Func<string>)(() => prepared));
                tools.Add(item: prepareTool);
                options.Tools.Add(item: prepareTool.CreateAIFunction());
                prepare = MakeToolCallResponse(toolName: prepareTool.Name, callId: "prepare_1");
                uncut.Add(item: prepare.Messages[0]);
                uncut.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionResultContent(callId: "prepare_1", result: prepared)
                }));
            }
            uncut.Add(item: batch.Messages[0]);
            uncut.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
            {
                new MEAI.FunctionResultContent(callId: "image_1", result: imageSummary),
                new MEAI.FunctionResultContent(callId: "ask_1", result: answerJson)
            }));
            uncut.Add(item: feedback);
            ITokenEstimator estimator = new HeuristicTokenEstimator();
            int reserve = options.MaxOutputTokens.Value;
            int window = ToolLoopCompaction.EstimateRequest(messages: uncut, chatOptions: options,
                estimator: estimator) + reserve + 8;
            ScriptedChatClient inner = new(iteration =>
                iteration < batchRequest ? prepare : iteration == batchRequest ? batch : MakeTextResponse(text: "Accepted."))
            {
                Reject = messages => ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: options,
                    estimator: estimator) + reserve > window
                    ? new LlmClientException(message: "Provider context window exceeded.",
                        errorCode: LlmErrorCode.ContextLengthExceeded, httpStatus: 400)
                    : null
            };
            Assert.IsNull(anObject: inner.Reject(arg: uncut));
            feedback.Contents.Insert(index: 0, item: new MEAI.TextContent(text: prompt));
            Assert.IsNotNull(anObject: inner.Reject(arg: uncut),
                message: "The uncut request fits until the provider receives the lifted feedback text.");

            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = 0, ToolResultWarnChars = 0 },
                allowDuplicateToolCalls: false, tools: tools, roleId: "Agent",
                maxConsecutiveErrors: 3)
            {
                LoopCompaction = new ToolLoopCompactionOptions
                {
                    ContextWindowTokens = window,
                    TriggerRatio = previousExchange ? 0.9f : 1f,
                    ReservedOutputTokens = reserve,
                    TokenEstimator = estimator
                }
            };
            TaskCompletionSource<AskUserBatch> opened = new();
            session.Opened += question => opened.TrySetResult(result: question);
            using CancellationTokenSource guard = new(delay: TimeSpan.FromSeconds(value: 5));
            Task<MEAI.ChatResponse> turn = portableLoop
                ? client.GetWebGlResponseAsync(chatMessages: new[] { user }, options: options,
                    cancellationToken: guard.Token)
                : client.GetResponseAsync(chatMessages: new[] { user }, options: options, cancellationToken: guard.Token);
            Assert.AreSame(expected: opened.Task, actual: await Task.WhenAny(tasks: new Task[] { opened.Task, turn }));
            Assert.IsTrue(condition: session.TrySubmitText(batch: await opened.Task, text: answer));
            Assert.AreEqual(expected: "Accepted.", actual: (await turn).Text);
            Assert.AreEqual(expected: batchRequest + 1, actual: inner.ObservedMessages.Count,
                message: "Deliver the admitted answer before any compaction request.");
            List<MEAI.ChatMessage> continuation = inner.ObservedMessages[index: batchRequest];
            Assert.AreEqual(expected: answerJson, actual: ResultForCall(request: continuation, callId: "ask_1").Result);
            StringAssert.Contains(expected: "\"delivery_status\":\"partial\"",
                actual: ResultForCall(request: continuation, callId: "image_1").Result.ToString());
            Assert.AreEqual(expected: prompt, actual: continuation.Single(message =>
                message.Contents.OfType<MEAI.DataContent>().Any()).Text);
        }

        [Test]
        public async Task CameraCapture_LiftsJpegAndPromptIntoNextProviderRequest()
        {
            string dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(inArray: new byte[256]);
            ScriptedChatClient inner = new(iteration => iteration == 1
                ? MakeToolCallResponse(toolName: "camera_capture", callId: "camera_1")
                : MakeTextResponse(text: "scene inspected"));
            MEAI.AIFunction camera = MakeAIFunction(name: "camera_capture", _ =>
                Task.FromResult<object>(result: "{\"ok\":true,\"summary\":\"captured\",\"dataUrl\":\"" +
                                                dataUrl + "\"}"));
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = 100 }, allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "GameMaster", maxConsecutiveErrors: 3);

            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "Improve this castle") },
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { camera } });

            Assert.AreEqual(expected: 2, actual: inner.ObservedMessages.Count);
            List<MEAI.ChatMessage> followUp = inner.ObservedMessages[index: 1];
            MEAI.ChatMessage imageMessage = followUp.Last(message =>
                message.Contents.OfType<MEAI.DataContent>().Any());
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: imageMessage.Role);
            Assert.AreEqual(expected: 1, actual: imageMessage.Contents.OfType<MEAI.DataContent>().Count());
            StringAssert.Contains(expected: "Inspect the image", actual: imageMessage.Text);
            string toolResult = ResultForCall(request: followUp, callId: "camera_1").Result.ToString();
            StringAssert.Contains(expected: "imageAttached", actual: toolResult);
            StringAssert.DoesNotContain(expected: "dataUrl", actual: toolResult);
        }

        /// <summary>
        /// A camera result the lifter does not accept (here a <c>data:image/bmp</c>) must not be exempt from the
        /// result-size cut: it is never lifted, so exempting it left the whole base64 in every later request.
        /// </summary>
        [Test]
        public async Task CameraCapture_UnliftableImage_IsTruncatedWithMarker_NotExemptFromTheCap()
        {
            string dataUrl = "data:image/bmp;base64," + Convert.ToBase64String(inArray: new byte[1024]);
            ScriptedChatClient inner = new(iteration => iteration == 1
                ? MakeToolCallResponse(toolName: "camera_capture", callId: "camera_1")
                : MakeTextResponse(text: "scene inspected"));
            MEAI.AIFunction camera = MakeAIFunction(name: "camera_capture", _ =>
                Task.FromResult<object>(result: "{\"ok\":true,\"summary\":\"captured\",\"dataUrl\":\"" +
                                                dataUrl + "\"}"));
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = 100 }, allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "GameMaster", maxConsecutiveErrors: 3);

            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "Improve this castle") },
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { camera } });

            Assert.AreEqual(expected: 2, actual: inner.ObservedMessages.Count);
            List<MEAI.ChatMessage> followUp = inner.ObservedMessages[index: 1];
            string toolResult = ResultForCall(request: followUp, callId: "camera_1").Result.ToString();
            using JsonDocument delivered = JsonDocument.Parse(json: toolResult);
            Assert.AreEqual(expected: "partial",
                actual: delivered.RootElement.GetProperty(propertyName: "delivery_status").GetString());
            Assert.AreEqual(expected: 100, actual: delivered.RootElement.GetProperty(propertyName: "shown_chars").GetInt32());
            Assert.Less(arg1: toolResult.Length, arg2: dataUrl.Length,
                message: "The whole base64 must not stay in the history.");
            Assert.IsFalse(condition: followUp.Any(message => message.Contents.OfType<MEAI.DataContent>().Any()),
                message: "A bmp is not a liftable image type, so no image part is sent.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task KnownContext_FitsTheToolBatchInTheNextProviderRequest(bool manualLoop)
        {
            string first = new(c: 'a', count: 8000);
            string second = new(c: 'b', count: 8000);
            MEAI.AIFunction read = MEAI.AIFunctionFactory.Create(
                method: new Func<string, string>(item => item == "first" ? first : second),
                options: new MEAI.AIFunctionFactoryOptions { Name = "read", Description = "Read one item." });
            MEAI.FunctionCallContent Call(string item) =>
                new(callId: item, name: "read", arguments: new Dictionary<string, object> { [key: "item"] = item });
            MEAI.ChatMessage assistant = new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
            {
                new MEAI.TextContent(text: new string(c: 'p', count: 3800)),
                Call(item: "first"), Call(item: "second")
            });
            ScriptedChatClient inner = new(iteration => iteration == 1
                ? new MEAI.ChatResponse(message: assistant)
                : MakeTextResponse(text: "Done."));
            int window = manualLoop ? 4800 : 5500;
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(),
                roleId: "test", maxConsecutiveErrors: 3)
            {
                LoopCompaction = new ToolLoopCompactionOptions { ContextWindowTokens = window }
            };
            MEAI.ChatMessage[] input =
                { new(role: MEAI.ChatRole.User, content: new string(c: 'u', count: 1600)) };
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { read }, MaxOutputTokens = 500 };

            if (manualLoop)
                await client.GetWebGlResponseAsync(chatMessages: input, options: options);
            else
                await client.GetResponseAsync(chatMessages: input, options: options);

            List<MEAI.ChatMessage> next = inner.ObservedMessages[index: 1];
            Assert.AreEqual(expected: first, actual: ResultForCall(request: next, callId: "first").Result);
            StringAssert.StartsWith(expected: "[Result cut by the context-window safety net:",
                actual: ResultForCall(request: next, callId: "second").Result.ToString());
            Assert.LessOrEqual(arg1: ToolLoopCompaction.EstimateRequest(messages: next, chatOptions: options,
                estimator: new Ai.HeuristicTokenEstimator()) + 500, arg2: window);
            Assert.IsTrue(condition: client.LastExecutedToolCalls.Any(trace => trace.Detail == second));
        }

        [Test]
        public async Task CameraCapture_LiftsStructuredToolResultWithoutCallHistory()
        {
            string dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(inArray: new byte[256]);
            string cameraJson = "{\"ok\":true,\"camera\":\"Preview\",\"dataUrl\":\"" + dataUrl + "\"}";
            ScriptedChatClient inner = new(_ => MakeTextResponse(text: "inspected"));
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(),
                roleId: "GameMaster", maxConsecutiveErrors: 3);
            MEAI.ChatMessage toolResult = new(role: MEAI.ChatRole.Tool, contents: new MEAI.AIContent[]
            {
                new MEAI.FunctionResultContent(callId: "camera_orphan", result: cameraJson)
            });

            await client.GetResponseAsync(chatMessages: new[] { toolResult }, options: new MEAI.ChatOptions());

            List<MEAI.ChatMessage> request = inner.ObservedMessages.Single();
            Assert.IsTrue(condition: request.SelectMany(message => message.Contents).OfType<MEAI.DataContent>().Any(),
                message: "A camera image must survive when the host history has already pruned its call message.");
            StringAssert.DoesNotContain(expected: "dataUrl",
                actual: ResultForCall(request: request, callId: "camera_orphan").Result.ToString());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnknownContextWithAssumptionOff_ProviderRejectionKeepsTheOriginalCause(bool manualLoop)
        {
            string original = "{\"data\":\"" + new string(c: 'x', count: 100_000) + "\"}";
            const string providerError = "Request too long for the local proxy.";
            int executions = 0;
            MEAI.AIFunction read = MakeAIFunction(name: "read", _ =>
            {
                executions++;
                return Task.FromResult<object>(result: original);
            });
            ScriptedChatClient inner = new(_ => MakeToolCallResponse(toolName: "read", callId: "read"))
            {
                Reject = messages => messages.SelectMany(message => message.Contents)
                    .OfType<MEAI.FunctionResultContent>().Any()
                    ? new Ai.LlmClientException(message: providerError, errorCode: Ai.LlmErrorCode.ContextLengthExceeded)
                    : null
            };
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { AssumedContextWindowTokens = 0 }, allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "test");
            MEAI.ChatMessage[] input = { new(role: MEAI.ChatRole.User, content: "Read the item.") };
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { read } };

            Ai.LlmClientException error = Assert.ThrowsAsync<Ai.LlmClientException>(async () =>
            {
                if (manualLoop)
                    await client.GetWebGlResponseAsync(chatMessages: input, options: options);
                else
                    await client.GetResponseAsync(chatMessages: input, options: options);
            });

            Assert.AreEqual(expected: Ai.LlmErrorCode.ToolResultDeliveryFailed, actual: error.ErrorCode);
            Assert.AreEqual(expected: providerError, actual: error.Message);
            Assert.AreEqual(expected: Ai.LlmErrorCode.ContextLengthExceeded,
                actual: ((Ai.LlmClientException)error.InnerException).ErrorCode);
            Assert.AreEqual(expected: 1, actual: executions);
            Assert.AreEqual(expected: 2, actual: inner.ObservedMessages.Count);
            string delivered = ResultForCall(request: inner.ObservedMessages[index: 1], callId: "read").Result.ToString();
            using JsonDocument json = JsonDocument.Parse(json: delivered);
            Assert.AreEqual(expected: 100_000, actual: json.RootElement.GetProperty(propertyName: "data").GetString().Length);
            Assert.AreEqual(expected: original, actual: client.LastExecutedToolCalls.Single().Detail);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task EstimatedNoRoomLetsTheProviderContinueOrHonorsEndsTurn(bool endsTurn)
        {
            string body = new(c: 'x', count: 8000);
            int executed = 0;
            Ai.DelegateLlmTool read = new(name: "read", description: "Read an item.", action: (Func<string>)(() =>
            {
                executed++;
                return body;
            })) { EndsTurn = endsTurn };
            ScriptedChatClient inner = new(iteration => iteration == 1 ? new MEAI.ChatResponse(message: new MEAI.ChatMessage(
                role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextContent(text: new string(c: 'p', count: 4000)),
                    new MEAI.FunctionCallContent(callId: "read", name: "read")
                })) : MakeTextResponse(text: "Continued."));
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool> { read },
                roleId: "test")
            {
                LoopCompaction = new ToolLoopCompactionOptions { ContextWindowTokens = 1024 }
            };
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { read.CreateAIFunction() }, MaxOutputTokens = 128 };

            MEAI.ChatResponse response = await client.GetResponseAsync(
                    chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "Read.") },
                    options: options);

            Assert.AreEqual(expected: 1, actual: executed);
            Assert.AreEqual(expected: endsTurn ? 1 : 2, actual: inner.ObservedMessages.Count);
            Assert.AreEqual(expected: endsTurn, actual: client.LastTurnEndedByTool);
            Assert.AreEqual(expected: body, actual: client.LastExecutedToolCalls.Single().Detail);
            if (!endsTurn)
            {
                Assert.AreEqual(expected: "Continued.", actual: response.Text);
                string delivered = ResultForCall(request: inner.ObservedMessages[index: 1], callId: "read").Result.ToString();
                using JsonDocument json = JsonDocument.Parse(json: delivered);
                Assert.AreEqual(expected: 8000, actual: json.RootElement.GetProperty(propertyName: "original_chars").GetInt32());
            }
        }

        [Test]
        public async Task CameraCapture_LoopKeepsEachFrameInAppendOrder()
        {
            string dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(inArray: new byte[256]);
            ScriptedChatClient inner = new(iteration => iteration <= 2
                ? MakeToolCallResponse(toolName: "camera_capture", callId: "camera_" + iteration)
                : MakeTextResponse(text: "done"));
            MEAI.AIFunction camera = MakeAIFunction(name: "camera_capture", _ =>
                Task.FromResult<object>(result: "{\"ok\":true,\"dataUrl\":\"" + dataUrl + "\"}"));
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = 100 },
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "GameMaster",
                maxConsecutiveErrors: 3);

            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "Improve this castle") },
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { camera } });

            Assert.AreEqual(expected: 3, actual: inner.ObservedMessages.Count);
            List<MEAI.ChatMessage> finalRequest = inner.ObservedMessages[index: 2];
            Assert.IsTrue(condition: finalRequest.Any(message => message.Text == "Improve this castle"));
            Assert.IsTrue(condition: finalRequest.SelectMany(message => message.Contents)
                    .OfType<MEAI.FunctionCallContent>().Any(call => call.CallId == "camera_1"),
                message: "Below the compaction threshold the loop only appends: the first call stays.");
            Assert.IsTrue(condition: finalRequest.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionCallContent>().Any(call => call.CallId == "camera_2"));
            Assert.AreEqual(expected: 2, actual: finalRequest.Count(message =>
                    message.Contents.OfType<MEAI.DataContent>().Any()),
                message: "Both camera frames are needed for comparison.");
        }

        [Test]
        public void CameraFeedbackTrim_PreservesIntentionalUserImage()
        {
            MEAI.ChatMessage oldCall = new(role: MEAI.ChatRole.Assistant, contents: new MEAI.AIContent[]
            {
                new MEAI.FunctionCallContent(callId: "old", name: "camera_capture",
                    arguments: new Dictionary<string, object>())
            });
            MEAI.ChatMessage oldResult = new(role: MEAI.ChatRole.Tool, contents: new MEAI.AIContent[]
            {
                new MEAI.FunctionResultContent(callId: "old", result: "{\"ok\":true}")
            });
            MEAI.ChatMessage oldFeedback = new(role: MEAI.ChatRole.User, contents: new MEAI.AIContent[]
            {
                new MEAI.TextContent(text: ToolCallHistoryTrimmer.CameraFeedbackPrompt),
                new MEAI.DataContent(data: new byte[] { 1 }, mediaType: "image/jpeg")
            });
            ToolCallHistoryTrimmer.MarkCameraFeedback(message: oldFeedback);
            MEAI.ChatMessage intentionalImage = new(role: MEAI.ChatRole.User, contents: new MEAI.AIContent[]
            {
                new MEAI.TextContent(text: ToolCallHistoryTrimmer.CameraFeedbackPrompt),
                new MEAI.DataContent(data: new byte[] { 2 }, mediaType: "image/jpeg")
            });
            MEAI.ChatMessage latestCall = new(role: MEAI.ChatRole.Assistant, contents: new MEAI.AIContent[]
            {
                new MEAI.FunctionCallContent(callId: "latest", name: "camera_capture",
                    arguments: new Dictionary<string, object>())
            });
            MEAI.ChatMessage latestResult = new(role: MEAI.ChatRole.Tool, contents: new MEAI.AIContent[]
            {
                new MEAI.FunctionResultContent(callId: "latest", result: "{\"ok\":true}")
            });
            MEAI.ChatMessage latestFeedback = new(role: MEAI.ChatRole.User, contents: new MEAI.AIContent[]
            {
                new MEAI.TextContent(text: ToolCallHistoryTrimmer.CameraFeedbackPrompt),
                new MEAI.DataContent(data: new byte[] { 3 }, mediaType: "image/jpeg")
            });
            ToolCallHistoryTrimmer.MarkCameraFeedback(message: latestFeedback);
            List<MEAI.ChatMessage> messages = new()
            {
                oldCall, oldResult, oldFeedback, intentionalImage,
                latestCall, latestResult, latestFeedback
            };

            Assert.AreEqual(expected: 3, actual: InvokeFallbackTrim(messages: messages, loopStart: 0));
            CollectionAssert.AreEqual(expected: new[] { intentionalImage, latestCall, latestResult, latestFeedback },
                actual: messages);
            Assert.AreEqual(expected: 0, actual: InvokeFallbackTrim(messages: messages, loopStart: 0),
                message: "The newest exchange always stays, with its image.");
        }

        /// <summary>
        /// Three consecutive tool errors abort the agent when the configured limit is three.
        /// </summary>
        [Test]
        public async Task ThreeConsecutiveErrors_StopsAgent()
        {
            // The model calls the "my_tool" tool every time, and the tool always returns a failure
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return MakeToolCallResponse(toolName: "my_tool", callId: "call_" + callCount);
            });

            MEAI.AIFunction failTool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":false,\"Error\":\"boom\"}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { failTool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // 3 failed loop iterations trip the guard, then the loop makes EXACTLY ONE extra
            // tools-disabled roundtrip so the model can summarize (F6). The scripted client answers
            // that extra call with another tool call (no text), so the canned fallback is returned.
            Assert.AreEqual(expected: 4, actual: callCount,
                message: "Agent must stop after 3 consecutive errors + 1 final no-tools summary roundtrip");
        }

        /// <summary>
        /// A per-request roundtrip override caps the tool-call loop at that value even when the model
        /// keeps requesting tools, independent of the global settings value.
        /// </summary>
        [Test]
        public async Task RoundtripOverride_CapsLoopAtOverrideValue()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return MakeToolCallResponse(toolName: "ok_tool", callId: "call_" + callCount);
            });

            MEAI.AIFunction okTool = MakeAIFunction(name: "ok_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true}"));

            // Global settings default is 20; a per-request override of 2 must win.
            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 5, traceId: "",
                eventPublisher: null, notifier: null, maxRoundtripsOverride: 2);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { okTool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // iteration 1 (call 1) → tool; iteration 2 (call 2) → tool; iteration 3 → over cap →
            // one final tools-disabled summary roundtrip (F6, call 3), then stop.
            Assert.AreEqual(expected: 3, actual: callCount,
                message: "Override of 2 must stop the loop after 2 roundtrips + 1 final no-tools summary");
        }

        /// <summary>
        /// A roundtrip override of 0 means UNLIMITED: the loop is not cut off by the safety valve and
        /// runs until the model itself stops requesting tools.
        /// </summary>
        [Test]
        public async Task RoundtripOverrideZero_IsUnlimited()
        {
            // Model requests the tool 25 times (past the default cap of 10), then returns text.
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return callCount <= 25
                    ? MakeToolCallResponse(toolName: "ok_tool", callId: "call_" + callCount)
                    : MakeTextResponse(text: "done");
            });

            MEAI.AIFunction okTool = MakeAIFunction(name: "ok_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 50, traceId: "",
                eventPublisher: null, notifier: null, maxRoundtripsOverride: 0);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { okTool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // 25 tool roundtrips + 1 final text turn = 26 model calls; the default-20 valve never fired.
            Assert.AreEqual(expected: 26, actual: callCount,
                message: "Override of 0 must not cap the loop (unlimited)");
        }

        /// <summary>
        /// With NO per-request override (null), the loop is capped by the GLOBAL settings value — proving the
        /// settings-driven safety valve terminates a runaway tool-calling model even without a per-agent or
        /// per-call override. Complements the override-path tests above.
        /// </summary>
        [Test]
        public async Task GlobalSettingsRoundtripCap_TerminatesLoop()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                // Never stop on its own — force the safety valve to be what ends the loop.
                return MakeToolCallResponse(toolName: "ok_tool", callId: "call_" + callCount);
            });

            MEAI.AIFunction okTool = MakeAIFunction(name: "ok_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true}"));

            CoreAISettingsOptions settings = new() { MaxToolCallRoundtrips = 3 };

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: settings, allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 50, traceId: "",
                eventPublisher: null, notifier: null,
                maxRoundtripsOverride: null); // maxRoundtripsOverride = null → inherit the global cap

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { okTool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // 3 tool roundtrips → over cap → one final tools-disabled summary roundtrip (F6) = 4 model calls.
            Assert.AreEqual(expected: 4, actual: callCount,
                message:
                "The global settings cap (3) must stop the loop after 3 roundtrips + 1 final no-tools summary");
        }

        // ==================== Fallback prompts come from ToolLoopFallbackPrompts ====================

        /// <summary>
        /// The roundtrip cap's final tools-disabled request carries the shared budget prompt, so the core loop and
        /// the streaming <c>MeaiLlmClient</c> cannot drift apart in what they ask of the model.
        /// </summary>
        [Test]
        public async Task RoundtripCap_FinalToolsDisabledRequest_CarriesTheSharedBudgetPrompt()
        {
            ScriptedChatClient fakeInner = new(iteration =>
                MakeToolCallResponse(toolName: "ok_tool", callId: "call_" + iteration));
            MEAI.AIFunction okTool = MakeAIFunction(name: "ok_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true}"));
            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 5, traceId: "",
                eventPublisher: null, notifier: null, maxRoundtripsOverride: 1);

            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(),
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { okTool } });

            Assert.AreEqual(expected: 2, actual: fakeInner.ObservedMessages.Count,
                message: "One tool roundtrip, then the final tools-disabled roundtrip");
            AssertLastUserPrompt(request: fakeInner.ObservedMessages[index: 1],
                expected: ToolLoopFallbackPrompts.ToolBudgetExhaustedFinalTurn);
            Assert.IsNull(anObject: fakeInner.ObservedOptions[index: 1]?.Tools,
                message: "The final roundtrip offers no tools");
        }

        /// <summary>
        /// The consecutive-tool-error guard runs its final tools-disabled request through a separate helper; it
        /// carries the same shared budget prompt.
        /// </summary>
        [Test]
        public async Task ConsecutiveErrorGuard_FinalToolsDisabledRequest_CarriesTheSharedBudgetPrompt()
        {
            ScriptedChatClient fakeInner = new(iteration =>
                MakeToolCallResponse(toolName: "my_tool", callId: "call_" + iteration));
            MEAI.AIFunction failTool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":false,\"Error\":\"boom\"}"));
            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(),
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { failTool } });

            Assert.AreEqual(expected: 4, actual: fakeInner.ObservedMessages.Count,
                message: "Three failed roundtrips, then the final tools-disabled roundtrip");
            AssertLastUserPrompt(request: fakeInner.ObservedMessages[index: 3],
                expected: ToolLoopFallbackPrompts.ToolBudgetExhaustedFinalTurn);
        }

        /// <summary>
        /// An empty response after a successful tool call is answered with the shared nudge. The nudge must not ask
        /// the model to narrate tool output: some hosts keep tool results engine-only.
        /// </summary>
        [Test]
        public async Task EmptyResponseAfterToolSuccess_NextRequest_CarriesTheSharedNudge()
        {
            ScriptedChatClient fakeInner = new(iteration => iteration switch
            {
                1 => MakeToolCallResponse(toolName: "ok_tool", callId: "call_1"),
                2 => MakeTextResponse(text: ""),
                _ => MakeTextResponse(text: "Done.")
            });
            MEAI.AIFunction okTool = MakeAIFunction(name: "ok_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true}"));
            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(),
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { okTool } });

            Assert.AreEqual(expected: 3, actual: fakeInner.ObservedMessages.Count,
                message: "Tool roundtrip, empty roundtrip, then the nudged roundtrip");
            AssertLastUserPrompt(request: fakeInner.ObservedMessages[index: 2],
                expected: ToolLoopFallbackPrompts.EmptyResponseNudge);
            StringAssert.Contains(
                expected:
                "If it is finished, reply briefly to the user; do not claim results the tools did not return.",
                actual: ToolLoopFallbackPrompts.EmptyResponseNudge);
            StringAssert.DoesNotContain(expected: "tool results", actual: ToolLoopFallbackPrompts.EmptyResponseNudge,
                message: "The nudge must not push the model to narrate tool output");
        }

        private static void AssertLastUserPrompt(IReadOnlyList<MEAI.ChatMessage> request, string expected)
        {
            MEAI.ChatMessage last = request[index: request.Count - 1];
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: last.Role);
            Assert.AreEqual(expected: expected, actual: last.Text);
        }

        [Test]
        public void TryExtractToolCallsFromText_UnconvertibleArguments_DropsOnlyThatCallAndLogsIt()
        {
            // The good call must survive; the call whose arguments cannot become a dictionary is
            // dropped, and the drop must leave a log trace instead of being silently discarded.
            const string text =
                "{\"name\":\"good_tool\",\"arguments\":{\"a\":1}} " +
                "{\"name\":\"bad_tool\",\"arguments\":\"not a json object\"}";
            RecordingLog log = new();

            bool found = SmartToolCallingChatClient.TryExtractToolCallsFromText(
                text: text, toolCalls: out List<MEAI.FunctionCallContent> calls, cleanedText: out _, logger: log);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: 1, actual: calls.Count, message: "Only the convertible call may survive");
            Assert.AreEqual(expected: "good_tool", actual: calls[index: 0].Name);
            Assert.IsTrue(condition: log.Warnings.Any(w => w.Contains(value: "bad_tool")),
                message: "The dropped text-extracted call must be logged, not silently discarded.");
        }

        [Test]
        public void ConcatenateAssistantTextContents_JoinsMultipleTextParts()
        {
            MEAI.ChatMessage msg = new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
            {
                new MEAI.TextContent(text: "line1"),
                new MEAI.TextContent(text: "line2")
            });
            MEAI.ChatResponse response = new(message: msg);
            Assert.AreEqual(expected: "line1\nline2",
                actual: SmartToolCallingChatClient.ConcatenateAssistantTextContents(response: response));
        }

        [Test]
        public async Task RequiredToolMode_RetriesWhenModelReturnsText()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                if (iteration == 1) return MakeTextResponse(text: "I handled it without a tool.");

                if (iteration == 2) return MakeToolCallResponse(toolName: "my_tool", callId: "call_required");

                return MakeTextResponse(text: "done");
            });

            MEAI.AIFunction tool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true,\"Message\":\"ok\"}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { tool },
                ToolMode = MEAI.ChatToolMode.RequireSpecific(functionName: "my_tool")
            };

            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 3, actual: callCount,
                message: "Text-only required-tool responses should get one correction turn.");
            Assert.IsTrue(condition: fakeInner.ObservedMessages[index: 1].Any(m =>
                    m.Role == MEAI.ChatRole.User &&
                    (m.Text?.Contains(value: "Tool-call contract violation") ?? false)),
                message: "Second request should include a correction that forces the required tool call.");
            Assert.IsTrue(condition: client.LastExecutedToolCalls.Any(t => t.Name == "my_tool" && t.Success),
                message: "Required tool must execute after correction.");
            Assert.That(actual: response.Messages?.LastOrDefault()?.Text, expression: Does.Contain(expected: "done"));
        }

        [Test]
        public async Task RequiredToolMode_AllowsProseCompletionAfterFirstToolCall()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return iteration == 1
                    ? MakeToolCallResponse(toolName: "my_tool", callId: "call_required")
                    : MakeTextResponse(text: "done");
            });

            MEAI.AIFunction tool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true,\"Message\":\"ok\"}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { tool },
                ToolMode = MEAI.ChatToolMode.RequireSpecific(functionName: "my_tool")
            };

            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 2, actual: callCount);
            Assert.IsInstanceOf<MEAI.RequiredChatToolMode>(actual: fakeInner.ObservedOptions[index: 0].ToolMode);
            MEAI.ChatOptions followup = fakeInner.ObservedOptions[index: 1];
            Assert.IsTrue(condition: followup.ToolMode == null || followup.ToolMode is MEAI.AutoChatToolMode,
                message:
                "After the required call, the model may answer or use another tool; MEAI defines null as Auto.");
            Assert.IsTrue(
                condition: followup.Tools.OfType<MEAI.AIFunction>().Any(function => function.Name == tool.Name),
                message: "The tools remain available for optional follow-up work.");
            Assert.AreEqual(expected: "done", actual: response.Text);
            Assert.IsInstanceOf<MEAI.RequiredChatToolMode>(actual: options.ToolMode,
                message: "The caller's original request options must remain unchanged.");
        }

        /// <summary>
        /// Two errors followed by a success reset the counter; a later run of three errors
        /// then aborts the agent after six total iterations.
        /// </summary>
        [Test]
        public async Task SuccessResetsCounter_ThenThreeErrorsStop()
        {
            int callCount = 0;
            // Sequence: fail, fail, success, fail, fail, fail -> stop
            bool[] sequence = new[] { false, false, true, false, false, false };

            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return MakeToolCallResponse(toolName: "my_tool", callId: "call_" + callCount);
            });

            int toolInvocation = 0;
            MEAI.AIFunction tool = MakeAIFunction(name: "my_tool", _ =>
            {
                bool success = sequence[toolInvocation];
                toolInvocation++;
                string json = success
                    ? "{\"Success\":true,\"Message\":\"ok\"}"
                    : "{\"Success\":false,\"Error\":\"boom\"}";
                return Task.FromResult<object>(result: json);
            });

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // 2 failures (consecutiveErrors 1,2) + 1 success (reset→0) + 3 failures (1,2,3→guard)
            // + 1 final tools-disabled summary roundtrip (F6) = 7 model calls.
            Assert.AreEqual(expected: 7, actual: callCount,
                message: "Expected 7 calls: 2 fail + 1 success (reset) + 3 fail (stop) + 1 final summary");
        }

        /// <summary>
        /// A success on the third attempt resets the counter so two later errors
        /// followed by a text response do not abort the agent.
        /// </summary>
        [Test]
        public async Task SuccessOnThirdAttempt_ResetsAndContinues()
        {
            int callCount = 0;
            // fail, fail, success, fail, fail, text (the model answers with text)
            bool[] sequence = new[] { false, false, true, false, false };

            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                // After 5 tool calls the model answers with text
                if (callCount > sequence.Length) return MakeTextResponse(text: "Done");

                return MakeToolCallResponse(toolName: "my_tool", callId: "call_" + callCount);
            });

            int toolInvocation = 0;
            MEAI.AIFunction tool = MakeAIFunction(name: "my_tool", _ =>
            {
                bool success = sequence[toolInvocation];
                toolInvocation++;
                string json = success
                    ? "{\"Success\":true,\"Message\":\"ok\"}"
                    : "{\"Success\":false,\"Error\":\"boom\"}";
                return Task.FromResult<object>(result: json);
            });

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };
            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // 5 tool iterations + 1 text response = 6 innerClient calls
            Assert.AreEqual(expected: 6, actual: callCount,
                message: "Expected 6 iterations: 5 tool calls + 1 text response");
            // The last response must be the text "Done", not an emergency break
            string lastText = response.Messages?.LastOrDefault()?.Text;
            Assert.IsTrue(condition: lastText?.Contains(value: "Done") == true,
                message: "Agent should have finished normally with text response");
        }

        /// <summary>
        /// Successful tools followed by a text response complete normally.
        /// </summary>
        [Test]
        public async Task AllSuccess_CompletesNormally()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                if (callCount <= 3) return MakeToolCallResponse(toolName: "my_tool", callId: "call_" + callCount);

                return MakeTextResponse(text: "All done");
            });

            MEAI.AIFunction successTool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true,\"Message\":\"ok\"}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { successTool } };
            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 4, actual: callCount, message: "3 tool calls + 1 text response = 4 iterations");
            string lastText = response.Messages?.LastOrDefault()?.Text;
            Assert.IsTrue(condition: lastText?.Contains(value: "All done") == true,
                message: "Should complete normally");
        }

        [Test]
        public async Task ToolResult_IsReturnedToModel_WithOriginalCallId()
        {
            ScriptedChatClient fakeInner = new(iteration =>
            {
                if (iteration == 1) return MakeToolCallResponse(toolName: "my_tool", callId: "call_123");

                return MakeTextResponse(text: "done");
            });

            MEAI.AIFunction tool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true,\"Message\":\"ok\"}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 2, actual: fakeInner.ObservedMessages.Count);
            List<MEAI.ChatMessage> secondIterationMessages = fakeInner.ObservedMessages[index: 1];
            Assert.AreEqual(expected: 2, actual: secondIterationMessages.Count);

            MEAI.FunctionCallContent call =
                secondIterationMessages[index: 0].Contents.OfType<MEAI.FunctionCallContent>().Single();
            MEAI.FunctionResultContent result =
                secondIterationMessages[index: 1].Contents.OfType<MEAI.FunctionResultContent>().Single();

            Assert.AreEqual(expected: "call_123", actual: call.CallId);
            Assert.AreEqual(expected: "call_123", actual: result.CallId);
            StringAssert.Contains(expected: "\"Success\":true", actual: result.Result?.ToString());
        }

        // ===================== Duplicate Detection =====================

        /// <summary>
        /// With duplicate suppression enabled, two identical consecutive tool calls reject
        /// the second call and return a duplicate-call explanation to the model.
        /// </summary>
        [Test]
        public async Task DuplicateToolCallsRejected_WhenAllowDuplicatesFalse()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                if (callCount <= 2)
                    // The same tool call with the same args
                    return MakeToolCallResponse(toolName: "my_tool", callId: "call_" + callCount,
                        arguments: new Dictionary<string, object> { { "x", 42 } });

                return MakeTextResponse(text: "done");
            });

            MEAI.AIFunction tool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool>(), roleId: "TestRole", maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // We expect 3 iterations: 1) a successful tool call, 2) a duplicate (rejected), 3) text
            Assert.AreEqual(expected: 3, actual: callCount,
                message:
                "Once a duplicate is detected the rejection must fire and the model must move on to a text response");
        }

        /// <summary>
        /// Defect: an echo counted as a failed iteration, so three repeats in a row ("show me the card again")
        /// hit the error limit and cut the turn short with an abort message. An echo is a structured no-op: the
        /// model receives <c>ok:true, duplicate:true</c>, the failure counter does not move, the turn continues.
        /// </summary>
        [Test]
        public async Task RepeatedEchoes_AreNoOps_AndNeverAbortTheTurn()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                // Four identical calls in a row, then the model finishes with text.
                return callCount <= 4
                    ? MakeToolCallResponse(toolName: "show_card", callId: "call_" + callCount,
                        arguments: new Dictionary<string, object> { { "id", "card-7" } })
                    : MakeTextResponse(text: "done");
            });

            int executions = 0;
            MEAI.AIFunction tool = MakeAIFunction(name: "show_card", _ =>
            {
                executions++;
                return Task.FromResult<object>(result: "{\"Success\":true}");
            });

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: false, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };
            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 5, actual: callCount,
                message:
                "Three echoes must NOT trip the consecutive-error guard: the model keeps its turn and ends it with text");
            Assert.AreEqual(expected: 1, actual: executions,
                message: "The card is shown once; echoes are not executed again");
            Assert.AreEqual(expected: "done",
                actual: SmartToolCallingChatClient.ConcatenateAssistantTextContents(response: response));
            List<string> toolResultsSeenByModel = fakeInner.ObservedMessages
                .SelectMany(messages => messages)
                .SelectMany(m => m.Contents.OfType<MEAI.FunctionResultContent>())
                .Select(r => r.Result?.ToString() ?? "")
                .ToList();
            Assert.IsTrue(
                condition: toolResultsSeenByModel.Any(r =>
                    r.Contains(value: "\"duplicate\":true") && r.Contains(value: "\"ok\":true")),
                message: "The model must see the structured no-op, not a failure text");
            Assert.IsTrue(
                condition: client.LastExecutedToolCalls.Where(t => t.Source == "duplicate").All(t => t.Success),
                message: "Echo traces are successes: the user line must not read 'Tool call failed'");
        }

        /// <summary>
        /// Defect: once the error limit was reached and the summarising turn produced no text, the raw internal
        /// JSON <c>{"error":"Agent aborted ..."}</c> went out as the assistant's reply.
        /// </summary>
        [Test]
        public async Task MaxErrorsWithoutSummaryText_ReturnsPlainProse_NotRawJson()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                // Even the tools-disabled summary turn comes back as a tool call (no text).
                return MakeToolCallResponse(toolName: "my_tool", callId: "call_" + callCount);
            });

            MEAI.AIFunction failTool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":false,\"Error\":\"world not loaded\"}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { failTool } };
            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            string text = SmartToolCallingChatClient.ConcatenateAssistantTextContents(response: response);
            Assert.IsFalse(condition: text.TrimStart().StartsWith(value: "{"),
                message: "The user must never see a raw service JSON: " + text);
            StringAssert.Contains(expected: "tool calls in a row failed", actual: text);
            StringAssert.Contains(expected: "my_tool", actual: text);
        }

        /// <summary>
        /// Different arguments are not duplicates even when global duplicate suppression is enabled.
        /// </summary>
        [Test]
        public async Task DifferentArgumentsNotTreatedAsDuplicate()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                if (callCount <= 3)
                    return MakeToolCallResponse(toolName: "my_tool", callId: "call_" + callCount,
                        arguments: new Dictionary<string, object> { { "x", callCount } });

                return MakeTextResponse(text: "done");
            });

            MEAI.AIFunction tool = MakeAIFunction(name: "my_tool", _ =>
                Task.FromResult<object>(result: "{\"Success\":true}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool>(), roleId: "TestRole", maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 4, actual: callCount,
                message: "Three different argument sets + a text response = 4 iterations, and nothing may be blocked");
        }

        /// <summary>
        /// Tools with <see cref="ILlmTool.AllowDuplicates"/> are exempt from duplicate suppression.
        /// </summary>
        [Test]
        public async Task PerToolAllowDuplicates_OverridesGlobal()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                if (callCount <= 3)
                    return MakeToolCallResponse(toolName: "always_ok", callId: "call_" + callCount,
                        arguments: new Dictionary<string, object> { { "x", 42 } });

                return MakeTextResponse(text: "done");
            });

            MEAI.AIFunction tool = MakeAIFunction(name: "always_ok", _ =>
                Task.FromResult<object>(result: "{\"Success\":true}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool> { new AllowDupTool(name: "always_ok") }, roleId: "TestRole",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 4, actual: callCount,
                message: "A tool with AllowDuplicates=true does not trigger the rejection");
        }

        // ===================== Edge Cases =====================

        /// <summary>
        /// Missing tool calls return a not-found result and increment the consecutive-error counter.
        /// </summary>
        [Test]
        public async Task ToolNotFound_CountsAsError()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return MakeToolCallResponse(toolName: "missing_tool", callId: "call_" + callCount);
            });

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, // duplicates off, so we see the not-found case itself
                tools: new List<Ai.ILlmTool>(), roleId: "TestRole", maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool>() };
            await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // 3 not-found failures trip the guard, then one final tools-disabled summary roundtrip (F6).
            Assert.AreEqual(expected: 4, actual: callCount,
                message: "3 consecutive not-found tool calls trip the guard, then 1 final summary roundtrip");
        }

        /// <summary>
        /// Tool exceptions are caught, converted to function results, and counted as errors.
        /// </summary>
        [Test]
        public async Task ToolThrowsException_HandledAsError()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return MakeToolCallResponse(toolName: "broken_tool", callId: "call_" + callCount);
            });

            MEAI.AIFunction tool = MakeAIFunction(name: "broken_tool",
                _ => throw new InvalidOperationException(message: "boom from tool"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "TestRole", maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };
            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            // 3 tool-body throws trip the guard, then one final tools-disabled summary roundtrip (F6).
            Assert.AreEqual(expected: 4, actual: callCount,
                message: "3 consecutive tool exceptions trip the guard, then 1 final summary roundtrip");
            Assert.IsNotNull(anObject: response);
        }

        // ===================== Tool loop fallback trim (ToolLoopCompaction.TrimOldest) =====================

        /// <summary>
        /// The fallback trim removes the OLDEST whole units (Assistant tool_calls + its Tool result) and the
        /// surviving list never begins with an orphaned Tool message.
        /// </summary>
        [Test]
        public void LoopFallbackTrim_RemovesOldestWholeUnit_NoOrphanLead()
        {
            // [System, User, A(tool_calls #1), Tool #1, A(tool_calls #2), Tool #2]
            // The fallback drops everything older than the newest exchange: unit #1 goes as a whole.
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.System, content: "you are helpful"),
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "do work"),
                MakeAssistantToolCall(callId: "call_1", toolName: "tool_1"),
                MakeToolResult(callId: "call_1", result: "ok_1"),
                MakeAssistantToolCall(callId: "call_2", toolName: "tool_2"),
                MakeToolResult(callId: "call_2", result: "ok_2")
            };

            InvokeFallbackTrim(messages: messages, loopStart: 1);

            // System + User preserved; only the newest unit (#2) survives.
            Assert.AreEqual(expected: MEAI.ChatRole.System, actual: messages[index: 0].Role,
                message: "System message must be preserved");
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: messages[index: 1].Role,
                message: "Original user message must be preserved");
            Assert.IsFalse(condition: messages.Any(m => CallNameOf(message: m) == "tool_1"),
                message: "Oldest unit (tool_1) must be removed as a whole");
            Assert.IsTrue(condition: messages.Any(m => CallNameOf(message: m) == "tool_2"),
                message: "Newest unit (tool_2) must survive");

            // The first Tool message must never appear before its assistant tool_calls turn.
            int firstTool = messages.FindIndex(m => m.Role == MEAI.ChatRole.Tool);
            int firstAssistantCall = messages.FindIndex(m =>
                m.Role == MEAI.ChatRole.Assistant && HasFunctionCall(message: m));
            Assert.IsTrue(condition: firstTool > firstAssistantCall,
                message: "Surviving list must not start with an orphan Tool message");
            AssertNoOrphanToolMessage(messages: messages);
        }

        /// <summary>
        /// A unit whose Assistant <c>tool_calls</c> turn is answered by MULTIPLE contiguous Tool
        /// result messages is trimmed as one block, never split mid-unit.
        /// </summary>
        [Test]
        public void LoopFallbackTrim_MultiResultUnit_TrimsAsOneBlock()
        {
            // Unit #1 has two contiguous Tool results (e.g. a parallel tool_calls turn the provider
            // answered with separate 'tool' messages): its assistant turn and BOTH results go together.
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "do work"),
                MakeAssistantToolCall(callId: "call_1a", toolName: "tool_1"),
                MakeToolResult(callId: "call_1a", result: "ok_1a"),
                MakeToolResult(callId: "call_1b", result: "ok_1b"),
                MakeAssistantToolCall(callId: "call_2", toolName: "tool_2"),
                MakeToolResult(callId: "call_2", result: "ok_2")
            };

            InvokeFallbackTrim(messages: messages, loopStart: 1);

            Assert.IsFalse(condition: messages.Any(m => CallNameOf(message: m) == "tool_1"),
                message: "Multi-result unit must be removed as one block (assistant turn gone)");
            Assert.IsFalse(condition: messages.Any(m => m.Role == MEAI.ChatRole.Tool &&
                                                        ResultCallIdOf(message: m).StartsWith(value: "call_1")),
                message: "Both contiguous Tool results of the trimmed unit must be removed together");
            Assert.IsTrue(condition: messages.Any(m => CallNameOf(message: m) == "tool_2"),
                message: "Newest unit must survive intact");
            AssertNoOrphanToolMessage(messages: messages);
        }

        /// <summary>
        /// A loop whose only exchange is the newest one is returned unchanged (same instances, same order).
        /// </summary>
        [Test]
        public void LoopFallbackTrim_OnlyTheNewestExchange_ReturnsUnchanged()
        {
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.System, content: "sys"),
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "do work"),
                MakeAssistantToolCall(callId: "call_1", toolName: "tool_1"),
                MakeToolResult(callId: "call_1", result: "ok_1")
            };
            List<MEAI.ChatMessage> snapshot = messages.ToList();

            // One exchange, and it is the newest: nothing to trim.
            InvokeFallbackTrim(messages: messages, loopStart: 1);

            Assert.AreEqual(expected: snapshot.Count, actual: messages.Count,
                message: "Under-cap input must keep its length");
            for (int i = 0; i < snapshot.Count; i++)
                Assert.AreSame(expected: snapshot[index: i], actual: messages[index: i],
                    message: "Under-cap input must be returned unchanged (same instances, same order)");
        }

        /// <summary>
        /// Across several loop starts, no surviving Tool message is left without a preceding
        /// Assistant tool_calls turn (the orphaned-'tool' provider-400 invariant).
        /// </summary>
        [Test]
        public void LoopFallbackTrim_Invariant_NoOrphanToolMessageSurvives()
        {
            // Three units, trimmed from every loop start the request may have.
            for (int start = 0; start <= 2; start++)
            {
                List<MEAI.ChatMessage> messages = new()
                {
                    new MEAI.ChatMessage(role: MEAI.ChatRole.System, content: "sys"),
                    new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "do work"),
                    MakeAssistantToolCall(callId: "call_1", toolName: "tool_1"),
                    MakeToolResult(callId: "call_1", result: "ok_1"),
                    MakeAssistantToolCall(callId: "call_2", toolName: "tool_2"),
                    MakeToolResult(callId: "call_2", result: "ok_2a"),
                    MakeToolResult(callId: "call_2", result: "ok_2b"),
                    MakeAssistantToolCall(callId: "call_3", toolName: "tool_3"),
                    MakeToolResult(callId: "call_3", result: "ok_3")
                };

                InvokeFallbackTrim(messages: messages, loopStart: start);

                AssertNoOrphanToolMessage(messages: messages);
            }
        }

        // ===================== Tool loop compaction (ToolLoopCompaction.CompactIfDueAsync) =====================

        private const string LoopTask = "TASK: build the tower of twelve floors, one place_floor call per floor";

        /// <summary>
        /// A long tool loop under a small window: every roundtrip only appends, and when a request would reach the
        /// threshold ONE summarizing call (tools kept, tool_choice none) replaces the older exchanges with a frozen
        /// summary. The task message (a sub-agent step's task) is sent verbatim in every request, the newest
        /// exchange survives each compaction whole, and the prefix breaks exactly once per compaction.
        /// </summary>
        [Test]
        public async Task LoopCompaction_SummarizesOlderExchanges_KeepsTheTask_AndOtherwiseOnlyAppends()
        {
            int floors = 0;
            int summaries = 0;
            LoopScriptedChatClient inner = new((messages, options) =>
            {
                if (IsLoopSummaryRequest(messages: messages))
                {
                    summaries++;
                    return MakeTextResponse(text: "SUMMARY " + summaries + ": floors placed so far: " + floors);
                }

                floors++;
                return floors <= 12
                    ? MakeToolCallResponse(toolName: "place_floor", callId: "call_" + floors)
                    : MakeTextResponse(text: "done");
            });
            RecordingLog log = new();
            SmartToolCallingChatClient client = MakeLoopClient(inner: inner, log: log,
                compaction: new ToolLoopCompactionOptions
                    { ContextWindowTokens = 2000, TriggerRatio = 0.5f, ReservedOutputTokens = 1 });

            MEAI.ChatResponse response = await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: LoopTask) },
                options: LoopOptions());

            Assert.AreEqual(expected: "done", actual: response.Text);
            List<int> summaryCalls = SummaryRequestIndexes(client: inner);
            Assert.GreaterOrEqual(arg1: summaryCalls.Count, arg2: 2, message: "the loop is long enough to compact twice");
            foreach (int index in summaryCalls)
            {
                Assert.AreEqual(expected: MEAI.ChatToolMode.None, actual: inner.Options[index: index].ToolMode);
                Assert.AreEqual(expected: 1, actual: inner.Options[index: index].Tools?.Count ?? 0,
                    message: "the summarizing call keeps the tool list, so the provider can serve the loop from its cache");
            }

            List<List<MEAI.ChatMessage>> turns = LoopRequests(client: inner);
            foreach (List<MEAI.ChatMessage> request in turns)
                Assert.AreEqual(expected: LoopTask, actual: request[index: 0].Text,
                    message: "the turn's own message (a sub-agent's task) is never summarized or dropped");

            int breaks = CountPrefixBreaks(requests: turns);
            Assert.AreEqual(expected: summaryCalls.Count, actual: breaks,
                message: "between compactions every roundtrip only appends; each compaction breaks the prefix once");
            List<MEAI.ChatMessage> last = turns[index: turns.Count - 1];
            Assert.IsTrue(condition: last.Any(m => (m.Text ?? "").StartsWith(value: ToolLoopCompaction.SummaryHeader,
                    comparisonType: StringComparison.Ordinal) && m.Text.Contains(value: "SUMMARY " + summaries)),
                message: "the newest summary is in the prompt");
            Assert.AreEqual(expected: 1, actual: last.Count(m => (m.Text ?? "").StartsWith(
                    value: ToolLoopCompaction.SummaryHeader, comparisonType: StringComparison.Ordinal)),
                message: "a second compaction folds the first summary in; summaries never pile up");
            AssertNoOrphanToolMessage(messages: last.Skip(count: 1).ToList());
            CollectionAssert.IsEmpty(collection: log.Warnings, message: "a written summary is not a fallback");
        }

        /// <summary>
        /// The summarizing call fails: the loop drops its oldest exchanges in one large step instead, with a warning,
        /// keeps the task and the newest exchange, and finishes the turn.
        /// </summary>
        [Test]
        public async Task LoopCompaction_SummaryFails_DropsTheOldestInOneStep_WithAWarning_AndKeepsTheTask()
        {
            int floors = 0;
            LoopScriptedChatClient inner = new((messages, options) =>
            {
                if (IsLoopSummaryRequest(messages: messages))
                    throw new InvalidOperationException(message: "summary backend down");

                floors++;
                return floors <= 10
                    ? MakeToolCallResponse(toolName: "place_floor", callId: "call_" + floors)
                    : MakeTextResponse(text: "done");
            });
            RecordingLog log = new();
            SmartToolCallingChatClient client = MakeLoopClient(inner: inner, log: log,
                compaction: new ToolLoopCompactionOptions
                    { ContextWindowTokens = 2000, TriggerRatio = 0.5f, ReservedOutputTokens = 1 });

            MEAI.ChatResponse response = await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: LoopTask) },
                options: LoopOptions());

            Assert.AreEqual(expected: "done", actual: response.Text);
            Assert.IsTrue(condition: log.Warnings.Any(w => w.Contains(value: nameof(InvalidOperationException))),
                message: "the fallback says why the summary could not be written");
            List<List<MEAI.ChatMessage>> turns = LoopRequests(client: inner);
            foreach (List<MEAI.ChatMessage> request in turns)
            {
                Assert.AreEqual(expected: LoopTask, actual: request[index: 0].Text);
                AssertNoOrphanToolMessage(messages: request.Skip(count: 1).ToList());
            }

            Assert.IsFalse(condition: turns.Any(r => r.Any(m => (m.Text ?? "").StartsWith(
                    value: ToolLoopCompaction.SummaryHeader, comparisonType: StringComparison.Ordinal))),
                message: "no summary was written");
            Assert.Less(arg1: CountPrefixBreaks(requests: turns), arg2: turns.Count / 2,
                message: "the fallback drops in large steps, not on every roundtrip");
        }

        /// <summary>Automatic compaction off: no summarizing call at all, only the fallback step.</summary>
        [Test]
        public async Task LoopCompaction_AutomaticCompactionOff_NeverSummarizes()
        {
            int floors = 0;
            LoopScriptedChatClient inner = new((messages, options) =>
            {
                floors++;
                return floors <= 10
                    ? MakeToolCallResponse(toolName: "place_floor", callId: "call_" + floors)
                    : MakeTextResponse(text: "done");
            });
            SmartToolCallingChatClient client = MakeLoopClient(inner: inner, log: new RecordingLog(),
                compaction: new ToolLoopCompactionOptions
                {
                    ContextWindowTokens = 2000, TriggerRatio = 0.5f, ReservedOutputTokens = 1, AutoCompaction = false
                });

            await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: LoopTask) },
                options: LoopOptions());

            CollectionAssert.IsEmpty(collection: SummaryRequestIndexes(client: inner));
            Assert.AreEqual(expected: 11, actual: inner.Requests.Count);
            Assert.IsTrue(condition: inner.Requests.All(r => r[index: 0].Text == LoopTask));
        }

        /// <summary>
        /// A non-streaming tool loop: each roundtrip's reasoning stays on its assistant message for the rest of the
        /// turn (the next request sees it next to the call), and the final response carries the reasoning of every
        /// roundtrip once, so the result's reasoning channel shows the whole turn.
        /// </summary>
        [Test]
        public async Task NativeLoop_ReasoningOfEveryRoundtrip_ReachesTheFinalResponse_AndStaysInTurn()
        {
            int roundtrip = 0;
            LoopScriptedChatClient inner = new((messages, options) =>
            {
                roundtrip++;
                MEAI.ChatMessage message = new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextReasoningContent(text: "thought " + roundtrip)
                });
                if (roundtrip == 1)
                    message.Contents.Add(item: new MEAI.FunctionCallContent(callId: "call_1", name: "place_floor",
                        arguments: new Dictionary<string, object>()));
                else
                    message.Contents.Add(item: new MEAI.TextContent(text: "done"));

                return new MEAI.ChatResponse(message: message);
            });
            SmartToolCallingChatClient client = MakeLoopClient(inner: inner, log: new RecordingLog(), compaction: null);

            MEAI.ChatResponse response = await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: LoopTask) },
                options: LoopOptions());

            Assert.AreEqual(expected: "done", actual: response.Text);
            List<MEAI.TextReasoningContent> finalReasoning = response.Messages
                .SelectMany(m => m.Contents.OfType<MEAI.TextReasoningContent>()).ToList();
            Assert.AreEqual(expected: 1, actual: finalReasoning.Count);
            Assert.AreEqual(expected: "thought 1\n\nthought 2", actual: finalReasoning[index: 0].Text);
            MEAI.ChatMessage inTurnCall = inner.Requests[index: 1].Single(m =>
                m.Role == MEAI.ChatRole.Assistant && m.Contents.OfType<MEAI.FunctionCallContent>().Any());
            Assert.AreEqual(expected: "thought 1",
                actual: SmartToolCallingChatClient.ReasoningOf(contents: inTurnCall.Contents));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task BufferedLoop_DiscardsReasoningWithAnInventedOnlyAttempt(bool webGlLoop)
        {
            MEAI.ChatResponse discarded = new(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextContent(text: "Discard this attempt."),
                    new MEAI.TextReasoningContent(text: "discarded private reasoning"),
                    new MEAI.FunctionCallContent(callId: "invented", name: "invented_tool")
                }));
            MEAI.ChatResponse accepted = new(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.TextContent(text: "Done."),
                    new MEAI.TextReasoningContent(text: "accepted reasoning")
                }));
            LoopScriptedChatClient inner = new((messages, options) => messages.Count == 1 ? discarded : accepted);
            SmartToolCallingChatClient client = MakeLoopClient(inner: inner, log: new RecordingLog(), compaction: null);

            MEAI.ChatMessage[] prompt = { new(role: MEAI.ChatRole.User, content: "hi") };
            MEAI.ChatOptions options = new();
            MEAI.ChatResponse response = webGlLoop
                ? await client.GetWebGlResponseAsync(chatMessages: prompt, options: options)
                : await client.GetResponseAsync(chatMessages: prompt, options: options);

            Assert.AreEqual(expected: "Done.", actual: response.Text);
            Assert.AreEqual(expected: "accepted reasoning", actual: SmartToolCallingChatClient.ReasoningOf(
                contents: response.Messages.SelectMany(message => message.Contents)));
            Assert.AreEqual(expected: "", actual: SmartToolCallingChatClient.ReasoningOf(
                contents: inner.Requests[index: 1].SelectMany(message => message.Contents)));
            Assert.IsFalse(condition: inner.Requests[index: 1].Any(message => message.Text == "Discard this attempt."));
            ResultForCall(request: inner.Requests[index: 1], callId: "invented");
        }

        [Test]
        public void WithRoundtripReasoning_AddsItOnceAtTheHead_AndNothingWhenEmpty()
        {
            List<MEAI.AIContent> contents = new() { new MEAI.TextContent(text: "prose") };

            SmartToolCallingChatClient.WithRoundtripReasoning(contents: contents, reasoning: "  ");
            Assert.AreEqual(expected: 1, actual: contents.Count);
            SmartToolCallingChatClient.WithRoundtripReasoning(contents: contents, reasoning: "why");
            SmartToolCallingChatClient.WithRoundtripReasoning(contents: contents, reasoning: "again");
            Assert.AreEqual(expected: 2, actual: contents.Count);
            Assert.IsInstanceOf<MEAI.TextReasoningContent>(actual: contents[index: 0]);
            Assert.AreEqual(expected: "why", actual: ((MEAI.TextReasoningContent)contents[index: 0]).Text);
        }

        /// <summary>From a request and the settings: the role's ratio wins, the switch and the summary budget follow.</summary>
        [Test]
        public void LoopCompactionOptions_From_TakesTheRequestWindowAndTheSettings()
        {
            CoreAISettingsOptions settings = new()
            {
                EnableConversationHistorySummarization = false,
                ConversationCompactionTriggerRatio = 0.7f,
                ConversationRolledSummaryMaxTokens = 333
            };
            Ai.LlmCompletionRequest request = new() { ContextWindowTokens = 4096, MaxOutputTokens = 256 };

            ToolLoopCompactionOptions fromSettings = ToolLoopCompactionOptions.From(request: request, settings: settings);
            Assert.AreEqual(expected: 4096, actual: fromSettings.ContextWindowTokens);
            Assert.AreEqual(expected: 0.7f, actual: fromSettings.TriggerRatio);
            Assert.AreEqual(expected: 256, actual: fromSettings.ReservedOutputTokens);
            Assert.AreEqual(expected: 333, actual: fromSettings.MaxSummaryTokens);
            Assert.IsFalse(condition: fromSettings.AutoCompaction);

            settings.EnableConversationHistorySummarization = true;
            request.CompactionTriggerRatio = 0.6f;
            ToolLoopCompactionOptions fromRole = ToolLoopCompactionOptions.From(request: request, settings: settings);
            Assert.AreEqual(expected: 0.6f, actual: fromRole.TriggerRatio);
            Assert.IsTrue(condition: fromRole.AutoCompaction);

            request.AutoCompaction = false;
            Assert.IsFalse(condition: ToolLoopCompactionOptions.From(request: request, settings: settings).AutoCompaction,
                message: "a role that does not compact automatically falls back in the loop too");
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task LeadInbox_ResurfacesTheUnactedRequestAfterThreeModelRequests(bool webGlLoop)
        {
            LlmTurnInbox inbox = new();
            inbox.ConfigureLead(delegateTool: "agent_start", remindAfter: 3);
            int requests = 0;
            LoopScriptedChatClient inner = new(script: (messages, _) =>
            {
                requests++;
                if (requests == 1) inbox.TryPost(text: "and an airplane");
                if (messages.Last().Text.StartsWith(value: "Queued player requests still awaiting action",
                    comparisonType: StringComparison.Ordinal))
                    return MakeTextResponse(text: "The airplane is still queued.");

                return requests < 4
                    ? MakeToolCallResponse(toolName: "paint", callId: "paint_" + requests)
                    : MakeTextResponse(text: "Painted.");
            });
            SmartToolCallingChatClient client = MakeLoopClient(inner: inner, log: new RecordingLog(), compaction: null);
            client.Inbox = inbox;
            MEAI.AIFunction tool = MakeAIFunction(name: "paint", handler: _ =>
                Task.FromResult<object>(result: "{\"success\":true}"));
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool } };

            MEAI.ChatMessage[] messages =
                { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "build a house") };
            MEAI.ChatResponse response = webGlLoop
                ? await client.GetWebGlResponseAsync(chatMessages: messages, options: options)
                : await client.GetResponseAsync(chatMessages: messages, options: options);

            Assert.AreEqual(expected: 5, actual: inner.Requests.Count);
            StringAssert.Contains(expected: "delegate it now with agent_start", actual: inner.Requests[index: 1].Last().Text);
            StringAssert.Contains(expected: "[queued-player-1] and an airplane", actual: inner.Requests[index: 4].Last().Text);
            CollectionAssert.AreEqual(expected: inner.Requests[index: 3].Select(message => message.Text),
                actual: inner.Requests[index: 4].Take(count: inner.Requests[index: 3].Count).Select(message => message.Text));
            StringAssert.Contains(expected: "The airplane is still queued.", actual: response.Messages.Last().Text);
        }

        [Test]
        public async Task SuccessfulRetry_KeepsPreviouslySentErrorFeedbackInThePrefix()
        {
            int calls = 0;
            int executed = 0;
            LoopScriptedChatClient inner = new((messages, options) => ++calls <= 2
                ? MakeToolCallResponse(toolName: "place_floor", callId: "attempt_" + calls)
                : MakeTextResponse(text: "done"));
            SmartToolCallingChatClient client = MakeLoopClient(inner: inner, log: new RecordingLog(),
                compaction: null);
            MEAI.AIFunction tool = MakeAIFunction(name: "place_floor", _ => Task.FromResult<object>(result:
                ++executed == 1 ? "{\"Success\":false,\"Message\":\"Temporary fixture error\"}"
                    : "{\"Success\":true}"));

            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: LoopTask) },
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { tool } });

            Assert.AreEqual(expected: 0, actual: CountPrefixBreaks(requests: inner.Requests));
            Assert.IsTrue(condition: inner.Requests.Last().SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionResultContent>().Any(result => result.CallId == "attempt_1"));
        }

        [Test]
        public void SecondLoopCompaction_KeepsVerbatimSteeringWithoutModelHelp()
        {
            const string steering = "Only change the preview world.";
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: LoopTask),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "first exchange"),
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: steering),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "second exchange")
            };
            ToolLoopCompaction.ApplySummary(messages: messages, loopStart: 1, keepFrom: 3, summary: "first summary");
            messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "third exchange"));
            ToolLoopCompaction.ApplySummary(messages: messages, loopStart: 1, keepFrom: 3, summary: "second summary");
            StringAssert.Contains(expected: steering, actual: messages[index: 1].Text);
        }

        [Test]
        public async Task LoopCompactionUsage_IncludesSummaryAndKeepsLastRoundtrip()
        {
            int calls = 0;
            int summaries = 0;
            LoopScriptedChatClient inner = new((messages, options) =>
            {
                if (IsLoopSummaryRequest(messages: messages))
                {
                    summaries++;
                    MEAI.ChatResponse summary = MakeTextResponse(text: "Summarized the floors.");
                    summary.Usage = new MEAI.UsageDetails { InputTokenCount = 100, OutputTokenCount = 7 };
                    return summary;
                }

                calls++;
                MEAI.ChatResponse turn = calls <= 8
                    ? MakeToolCallResponse(toolName: "place_floor", callId: "call_" + calls)
                    : MakeTextResponse(text: "done");
                turn.Usage = new MEAI.UsageDetails { InputTokenCount = 10, OutputTokenCount = 2 };
                return turn;
            });
            SmartToolCallingChatClient client = MakeLoopClient(inner: inner, log: new RecordingLog(),
                compaction: new ToolLoopCompactionOptions { ContextWindowTokens = 2000, TriggerRatio = 0.5f });
            MEAI.ChatResponse result = await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: LoopTask) },
                options: LoopOptions());

            Assert.Greater(arg1: summaries, arg2: 0);
            Assert.AreEqual(expected: calls * 10 + summaries * 100, actual: result.Usage.InputTokenCount);
            Assert.AreEqual(expected: 10, actual: client.LastRoundtripUsage.InputTokenCount);
        }

        [Test]
        public async Task LoopCompactionFallback_FollowsRuntimePolicyOnNextTurn()
        {
            CoreAISettingsOptions settings = new();
            foreach (Ai.ConversationCompactionFallback setting in new[]
                     {
                         Ai.ConversationCompactionFallback.DropOldest,
                         Ai.ConversationCompactionFallback.None,
                         Ai.ConversationCompactionFallback.DropOldest
                     })
            {
                settings.ConversationCompactionFallback = setting;
                ToolLoopCompactionOptions options = ToolLoopCompactionOptions.From(
                    request: new Ai.LlmCompletionRequest { ContextWindowTokens = 100, MaxOutputTokens = 1 },
                    settings: settings);
                List<MEAI.ChatMessage> messages = new()
                {
                    new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: LoopTask),
                    new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                        { new MEAI.FunctionCallContent(callId: "first", name: "place_floor") }),
                    new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                        { new MEAI.FunctionResultContent(callId: "first", result: new string(c: 'x', count: 800)) }),
                    new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                        { new MEAI.FunctionCallContent(callId: "second", name: "place_floor") }),
                    new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                        { new MEAI.FunctionResultContent(callId: "second", result: "done 2") })
                };
                (ToolLoopCompaction.Outcome outcome, int removed) = await ToolLoopCompaction.CompactIfDueAsync(
                    messages: messages, loopStart: 1, options: options, chatOptions: null,
                    summarize: (history, chatOptions, token) => Task.FromResult(result: MakeTextResponse(text: "")),
                    log: NullLog.Instance, roleId: "worker", force: false, cancellationToken: default);

                Assert.AreEqual(expected: setting == Ai.ConversationCompactionFallback.None ? 0 : 2, actual: removed,
                    message: outcome.ToString());
            }
        }

        private static SmartToolCallingChatClient MakeLoopClient(LoopScriptedChatClient inner, ILog log,
            ToolLoopCompactionOptions compaction)
        {
            return new SmartToolCallingChatClient(innerClient: inner, logger: log,
                settings: new CoreAISettingsOptions { MaxToolCallRoundtrips = 0 },
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool>(), roleId: "SubAgent",
                maxConsecutiveErrors: 3)
            {
                LoopCompaction = compaction
            };
        }

        private static MEAI.ChatOptions LoopOptions()
        {
            string body = new(c: 'f', count: 800);
            MEAI.AIFunction tool = MakeAIFunction(name: "place_floor", _ =>
                Task.FromResult<object>(result: "{\"Success\":true,\"Message\":\"" + body + "\"}"));
            return new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { tool } };
        }

        private static bool IsLoopSummaryRequest(IReadOnlyList<MEAI.ChatMessage> messages)
        {
            return messages.Count > 0 && (messages[index: messages.Count - 1].Text ?? "").StartsWith(
                value: "TOOL LOOP COMPACTION", comparisonType: StringComparison.Ordinal);
        }

        private static List<int> SummaryRequestIndexes(LoopScriptedChatClient client)
        {
            List<int> indexes = new();
            for (int i = 0; i < client.Requests.Count; i++)
                if (IsLoopSummaryRequest(messages: client.Requests[index: i]))
                    indexes.Add(item: i);

            return indexes;
        }

        private static List<List<MEAI.ChatMessage>> LoopRequests(LoopScriptedChatClient client)
        {
            return client.Requests.Where(r => !IsLoopSummaryRequest(messages: r)).ToList();
        }

        /// <summary>How many requests do not start with the whole previous request (a rewrite the cache cannot serve).</summary>
        private static int CountPrefixBreaks(List<List<MEAI.ChatMessage>> requests)
        {
            int breaks = 0;
            for (int i = 1; i < requests.Count; i++)
            {
                List<MEAI.ChatMessage> previous = requests[index: i - 1];
                List<MEAI.ChatMessage> current = requests[index: i];
                bool extends = current.Count >= previous.Count;
                for (int m = 0; extends && m < previous.Count; m++)
                    extends = DescribeLoopMessage(message: previous[index: m]) ==
                              DescribeLoopMessage(message: current[index: m]);

                if (!extends) breaks++;
            }

            return breaks;
        }

        private static string DescribeLoopMessage(MEAI.ChatMessage message)
        {
            System.Text.StringBuilder text = new();
            text.Append(value: message.Role.Value).Append(value: '|');
            foreach (MEAI.AIContent content in message.Contents)
                switch (content)
                {
                    case MEAI.TextContent part:
                        text.Append(value: "t:").Append(value: part.Text).Append(value: ';');
                        break;
                    case MEAI.FunctionCallContent call:
                        text.Append(value: "c:").Append(value: call.CallId).Append(value: call.Name).Append(value: ';');
                        break;
                    case MEAI.FunctionResultContent result:
                        text.Append(value: "r:").Append(value: result.CallId).Append(value: result.Result)
                            .Append(value: ';');
                        break;
                }

            return text.ToString();
        }

        /// <summary>A client whose answer depends on the request it receives; records every request and its options.</summary>
        private sealed class LoopScriptedChatClient : MEAI.IChatClient
        {
            private readonly Func<List<MEAI.ChatMessage>, MEAI.ChatOptions, MEAI.ChatResponse> _script;

            public LoopScriptedChatClient(Func<List<MEAI.ChatMessage>, MEAI.ChatOptions, MEAI.ChatResponse> script)
            {
                _script = script;
            }

            public List<List<MEAI.ChatMessage>> Requests { get; } = new();

            public List<MEAI.ChatOptions> Options { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                List<MEAI.ChatMessage> request = chatMessages.ToList();
                Requests.Add(item: request);
                Options.Add(item: options?.Clone() ?? new MEAI.ChatOptions());
                try
                {
                    return Task.FromResult(result: _script(arg1: request, arg2: options));
                }
                catch (Exception ex)
                {
                    return Task.FromException<MEAI.ChatResponse>(exception: ex);
                }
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

        /// <summary>
        /// A tool that declares <c>EndsTurn</c> and SUCCEEDS closes the turn: the loop must not send its
        /// result back for another roundtrip, because the model would then react to an answer the student
        /// has not given yet. The prose said BEFORE the call is what the student keeps reading.
        /// </summary>
        [Test]
        public async Task TurnEndingToolSucceeded_StopsLoopAndKeepsProseSaidBeforeTheCall()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return iteration == 1
                    ? MakeToolCallResponseWithText(toolName: "spawn_quiz", callId: "call_1", text: "Проверь себя:")
                    : MakeTextResponse(text: "Верно!");
            });

            MEAI.AIFunction quizTool = MakeAIFunction(name: "spawn_quiz", _ =>
                Task.FromResult<object>(result: "{\"success\":true,\"status\":\"card_shown_waiting_for_student\"}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool> { new TurnEndingTool(name: "spawn_quiz") },
                roleId: "TestRole", maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { quizTool } };
            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 1, actual: callCount,
                message: "The tool result must NOT be handed back to the model: no second roundtrip.");
            string text = SmartToolCallingChatClient.ConcatenateAssistantTextContents(response: response);
            StringAssert.Contains(expected: "Проверь себя", actual: text,
                message: "Prose said before the turn-ending call must survive as the turn's answer.");
            StringAssert.DoesNotContain(expected: "Верно", actual: text,
                message: "The turn ended, so nothing from a would-be next roundtrip may appear.");
            Assert.IsTrue(condition: client.LastExecutedToolCalls.Any(t => t.Name == "spawn_quiz" && t.Success),
                message: "The executed call's trace must still ride the finished turn.");
        }

        /// <summary>
        /// A FAILED turn-ending tool keeps the ordinary loop: the error result is the only thing the
        /// model can recover from, so cutting the turn there would strand the student with nothing.
        /// </summary>
        [Test]
        public async Task TurnEndingToolFailed_KeepsTheRecoveryRoundtrip()
        {
            int callCount = 0;
            ScriptedChatClient fakeInner = new(iteration =>
            {
                callCount++;
                return iteration == 1
                    ? MakeToolCallResponse(toolName: "spawn_quiz", callId: "call_1")
                    : MakeTextResponse(text: "Карточку показать не вышло, разберём вслух.");
            });

            MEAI.AIFunction quizTool = MakeAIFunction(name: "spawn_quiz", _ =>
                Task.FromResult<object>(result: "{\"Success\":false,\"Error\":\"no card prefab\"}"));

            SmartToolCallingChatClient client = new(innerClient: fakeInner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: true, tools: new List<Ai.ILlmTool> { new TurnEndingTool(name: "spawn_quiz") },
                roleId: "TestRole", maxConsecutiveErrors: 3);

            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { quizTool } };
            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 2, actual: callCount,
                message: "A failed turn-ending tool must still get its error feedback roundtrip.");
            StringAssert.Contains(expected: "разберём вслух",
                actual: SmartToolCallingChatClient.ConcatenateAssistantTextContents(response: response));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task NoneToolMode_PreservesProseAndRejectsUnsolicitedCalls(bool textCall)
        {
            int invocations = 0;
            string prose = "Example: {\"name\":\"save\",\"arguments\":{}}";
            Ai.DelegateLlmTool tool = new(name: "save", description: "save", action: (Func<string>)(() =>
            {
                invocations++;
                return "saved";
            }));
            ScriptedChatClient provider = new(iteration => iteration == 1
                ? new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                    contents: textCall
                        ? new List<MEAI.AIContent> { new MEAI.TextContent(text: prose) }
                        : new List<MEAI.AIContent>
                        {
                            new MEAI.TextContent(text: prose),
                            new MEAI.FunctionCallContent(callId: "unsolicited", name: tool.Name,
                                arguments: new Dictionary<string, object>())
                        }))
                : MakeTextResponse(text: "unexpected followup"));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: false, tools: new List<Ai.ILlmTool> { tool }, roleId: "test",
                allowTextShapedToolCalls: true);
            MEAI.ChatOptions options = new()
            {
                ToolMode = MEAI.ChatToolMode.None,
                Tools = new List<MEAI.AITool> { tool.CreateAIFunction() }
            };

            MEAI.ChatResponse result =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 0, actual: invocations,
                message: "None is a local execution prohibition even if the provider ignores it.");
            Assert.AreEqual(expected: 1, actual: provider.ObservedMessages.Count);
            Assert.AreEqual(expected: prose, actual: result.Text);
            Assert.IsEmpty(collection: client.LastExecutedToolCalls);
            Assert.AreSame(expected: MEAI.ChatToolMode.None, actual: options.ToolMode);
            Assert.AreEqual(expected: 1, actual: options.Tools.Count, message: "The caller still owns its options.");
        }

        [Test]
        public async Task NoneToolMode_HonorsSameResponseCapAsAuto()
        {
            string providerText = new(c: 'x', count: 100);
            CoreAISettingsOptions settings = new() { MaxResponseChars = 10 };
            ScriptedChatClient autoProvider = new(_ => MakeTextResponse(text: providerText));
            ScriptedChatClient disabledProvider = new(_ => MakeTextResponse(text: providerText));
            SmartToolCallingChatClient automatic = new(innerClient: autoProvider, logger: NullLog.Instance,
                settings: settings,
                allowDuplicateToolCalls: false, tools: Array.Empty<Ai.ILlmTool>(), roleId: "test");
            SmartToolCallingChatClient disabled = new(innerClient: disabledProvider, logger: NullLog.Instance,
                settings: settings,
                allowDuplicateToolCalls: false, tools: Array.Empty<Ai.ILlmTool>(), roleId: "test");
            MEAI.ChatResponse expected = await automatic.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(),
                options: new MEAI.ChatOptions { ToolMode = MEAI.ChatToolMode.Auto });
            MEAI.ChatResponse actual = await disabled.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(),
                options: new MEAI.ChatOptions { ToolMode = MEAI.ChatToolMode.None });
            Assert.Less(arg1: expected.Text.Length, arg2: providerText.Length,
                message: "The configured host cap is active.");
            Assert.AreEqual(expected: expected.Text, actual: actual.Text,
                message: "Disabling tools must preserve the host response-size policy.");
            Assert.AreEqual(expected: 1, actual: disabledProvider.ObservedMessages.Count);
            Assert.IsEmpty(collection: disabled.LastExecutedToolCalls);
        }

        /// <summary>
        /// A text-shaped call to a function of a multi-function wrapper is extracted and executed: the
        /// provider was offered the wrapper's functions, so the extractor's registry must hold their names,
        /// not only the wrapper's own name.
        /// </summary>
        [Test]
        public async Task TextShapedCall_ToMultiFunctionWrapperFunction_IsExtractedAndExecuted()
        {
            MultiFunctionWrapperTool wrapper = new();
            ScriptedChatClient provider = new(iteration => iteration == 1
                ? MakeTextResponse(text: "{\"name\":\"camera_look\",\"arguments\":{\"target\":\"tree\"}}")
                : MakeTextResponse(text: "I see a tree."));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: false, tools: new List<Ai.ILlmTool> { wrapper }, roleId: "test",
                allowTextShapedToolCalls: true);
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool>(collection: wrapper.CreateAIFunctions()) };

            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 1, actual: wrapper.Looks,
                message: "the wrapper's function must run exactly once");
            Assert.AreEqual(expected: 2, actual: provider.ObservedMessages.Count);
            Assert.AreEqual(expected: "camera_look", actual: client.LastExecutedToolCalls.Single().Name);
            Assert.IsTrue(condition: client.LastExecutedToolCalls.Single().Success);
            StringAssert.Contains(expected: "I see a tree.",
                actual: SmartToolCallingChatClient.ConcatenateAssistantTextContents(response: response));
        }

        // The user-approval API is marked MEAI001 ("evaluation purposes only") by MEAI itself.
        // The suppression covers exactly the three approval fixtures below and is restored right
        // after them, so any other experimental API in this file still fails the build.
#pragma warning disable MEAI001

        [Test]
        public async Task NoneToolMode_DoesNotExecutePreviouslyApprovedCall()
        {
            int invocations = 0;
            MEAI.AIFunction function = MakeAIFunction(name: "save", _ =>
            {
                invocations++;
                return Task.FromResult<object>(result: "saved");
            });
            ScriptedChatClient provider = new(iteration => iteration == 1
                ? MakeToolCallResponse(toolName: "save", callId: "approval")
                : MakeTextResponse(text: "Explain only"));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(),
                allowDuplicateToolCalls: false, tools: Array.Empty<Ai.ILlmTool>(), roleId: "test");
            MEAI.ChatOptions options = new()
                { Tools = new List<MEAI.AITool> { new MEAI.ApprovalRequiredAIFunction(innerFunction: function) } };
            MEAI.ChatResponse pending =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);
            MEAI.FunctionApprovalRequestContent approval = pending.Messages.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionApprovalRequestContent>().Single();
            List<MEAI.ChatMessage> history = pending.Messages.ToList();
            history.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                contents: new List<MEAI.AIContent> { approval.CreateResponse(approved: true) }));
            options.ToolMode = MEAI.ChatToolMode.None;

            MEAI.ChatResponse response = await client.GetResponseAsync(chatMessages: history, options: options);

            Assert.AreEqual(expected: 0, actual: invocations,
                message: "Approval does not override this request's None mode.");
            Assert.AreEqual(expected: 2, actual: provider.ObservedMessages.Count,
                message: "Each request makes exactly one provider call.");
            Assert.AreEqual(expected: "Explain only", actual: response.Text);
            Assert.IsEmpty(collection: client.LastExecutedToolCalls);
        }

        [TestCase(arg1: true, arg2: 0)]
        [TestCase(arg1: false, arg2: 0)]
        [TestCase(arg1: true, arg2: 2)]
        public async Task NativeApprovals_ArePreservedAndOnlyApprovedCallsExecute(bool approved, int hardCap)
        {
            int invocations = 0;
            MEAI.AIFunction function = MakeAIFunction(name: "save", _ =>
            {
                invocations++;
                return Task.FromResult<object>(result: "saved");
            });
            ScriptedChatClient provider = new(iteration => iteration == 1
                ? MakeToolCallResponse(toolName: "save", callId: "approval_call")
                : MakeTextResponse(text: "Resolved"));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = hardCap }, allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool>(), roleId: "test");
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { new MEAI.ApprovalRequiredAIFunction(innerFunction: function) },
                ToolMode = MEAI.ChatToolMode.RequireAny
            };

            MEAI.ChatResponse pending =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);
            MEAI.FunctionApprovalRequestContent request = pending.Messages.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionApprovalRequestContent>().Single();
            Assert.AreEqual(expected: "approval_call", actual: request.FunctionCall.CallId);
            Assert.AreEqual(expected: 0, actual: invocations,
                message: "Describing an approval-required function must not execute it.");
            Assert.AreEqual(expected: 1, actual: provider.ObservedMessages.Count,
                message: "A valid approval request is not a missing-tool retry.");

            List<MEAI.ChatMessage> history = pending.Messages.ToList();
            history.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                contents: new List<MEAI.AIContent> { request.CreateResponse(approved: approved) }));
            MEAI.ChatResponse completed = await client.GetResponseAsync(chatMessages: history,
                options: new MEAI.ChatOptions { Tools = options.Tools });

            Assert.AreEqual(expected: approved ? 1 : 0, actual: invocations);
            Assert.AreEqual(expected: "Resolved", actual: completed.Text);
            Assert.AreEqual(expected: 2, actual: provider.ObservedMessages.Count);
            MEAI.FunctionResultContent result = provider.ObservedMessages[index: 1]
                .SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionResultContent>().Single();
            Assert.AreEqual(expected: request.FunctionCall.CallId, actual: result.CallId,
                message: "MEAI must pair the approval outcome with its original call.");
            if (approved)
            {
                string text = result.Result.ToString();
                if (hardCap == 0)
                    Assert.AreEqual(expected: "saved", actual: text);
                else
                    StringAssert.Contains(expected: "5 chars total -> 2 shown", actual: text);
                Assert.AreEqual(expected: "saved", actual: client.LastExecutedToolCalls.Single().Detail);
            }

            Assert.IsFalse(condition: completed.Messages.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionApprovalRequestContent>().Any());
        }

        [Test]
        public async Task ApprovedIdenticalCalls_InOneBatch_BothExecuteAndPreserveEndsTurn()
        {
            int invocations = 0;
            Ai.DelegateLlmTool tool = new(name: "show", description: "show", action: (Func<string>)(() =>
            {
                invocations++;
                return "ok";
            })) { EndsTurn = true, IsMutating = true };
            ScriptedChatClient provider = new(_ => new MEAI.ChatResponse(message: new MEAI.ChatMessage(
                role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "first", name: tool.Name,
                        arguments: new Dictionary<string, object>()),
                    new MEAI.FunctionCallContent(callId: "second", name: tool.Name,
                        arguments: new Dictionary<string, object>())
                })));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool> { tool }, roleId: "test");
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool>
                    { new MEAI.ApprovalRequiredAIFunction(innerFunction: tool.CreateAIFunction()) }
            };
            MEAI.ChatResponse pending =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);
            List<MEAI.AIContent> approvals = pending.Messages.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionApprovalRequestContent>()
                .Select(request => (MEAI.AIContent)request.CreateResponse(approved: true)).ToList();
            Assert.AreEqual(expected: 2, actual: approvals.Count);
            List<MEAI.ChatMessage> history = pending.Messages.ToList();
            history.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User, contents: approvals));
            MEAI.ChatResponse completed = await client.GetResponseAsync(chatMessages: history, options: options);
            Assert.AreEqual(expected: 2, actual: invocations,
                message: "Identical calls issued in one batch are distinct intentional operations.");
            Assert.AreEqual(expected: 1, actual: provider.ObservedMessages.Count,
                message: "An approved EndsTurn tool prevents the next model request.");
            Assert.IsTrue(condition: client.LastTurnEndedByTool);
            Assert.AreEqual(expected: "", actual: completed.Text);
        }

#pragma warning restore MEAI001

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LastRoundtripUsage_EmptyFollowupsPreserveLastMeasuredValue_IncludingZero(bool reportsZero)
        {
            ScriptedChatClient provider = new(iteration =>
            {
                MEAI.ChatResponse response = iteration == 1
                    ? MakeToolCallResponse(toolName: "lookup", callId: "measured")
                    : MakeTextResponse(text: "");
                response.Usage = iteration == 1
                    ? new MEAI.UsageDetails { InputTokenCount = 50, OutputTokenCount = 2 }
                    : reportsZero
                        ? new MEAI.UsageDetails { InputTokenCount = 0, OutputTokenCount = 0 }
                        : null;
                return response;
            });
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool>(), roleId: "test");
            MEAI.ChatResponse response = await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(),
                options: new MEAI.ChatOptions
                {
                    Tools = new List<MEAI.AITool>
                        { MakeAIFunction(name: "lookup", _ => Task.FromResult<object>(result: "ok")) }
                });
            Assert.Greater(arg1: provider.ObservedMessages.Count, arg2: 2,
                message: "The empty-success recovery path must be exercised.");
            Assert.IsNotNull(anObject: client.LastRoundtripUsage);
            Assert.AreEqual(expected: reportsZero ? 0 : 50, actual: client.LastRoundtripUsage.InputTokenCount);
            Assert.AreEqual(expected: 50, actual: response.Usage.InputTokenCount,
                message: "Whole-turn usage is separate from context width.");
        }

        [Test]
        public async Task NativeLoop_ReturnsFinalProseOnly_AndAccumulatesUsageWithoutChangingLastRoundtrip()
        {
            ScriptedChatClient inner = new(iteration =>
            {
                MEAI.ChatResponse response = iteration == 1
                    ? MakeToolCallResponseWithText(toolName: "lookup", callId: "one", text: "Working")
                    : MakeTextResponse(text: "Finished");
                response.Usage = new MEAI.UsageDetails
                    { InputTokenCount = iteration * 10, OutputTokenCount = iteration };
                return response;
            });
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "test");
            MEAI.ChatResponse result = await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(),
                options: new MEAI.ChatOptions
                {
                    Tools = new List<MEAI.AITool>
                        { MakeAIFunction(name: "lookup", _ => Task.FromResult<object>(result: "secret tool payload")) }
                });
            Assert.AreEqual(expected: "Finished", actual: result.Text);
            Assert.AreEqual(expected: 30, actual: result.Usage.InputTokenCount);
            Assert.AreEqual(expected: 3, actual: result.Usage.OutputTokenCount);
            Assert.AreEqual(expected: 20, actual: client.LastRoundtripUsage.InputTokenCount);
            Assert.IsFalse(condition: client.LastTurnEndedByTool);
        }

        /// <summary>
        /// Whole-turn accumulation and the last-roundtrip snapshot both go through the shared
        /// <c>LlmUsageAccumulator</c> (native <c>UsageDetails.Add</c>), so vendor counters in
        /// <c>AdditionalCounts</c> — where prompt-cache reads and writes travel — are summed key by key
        /// across roundtrips, and the provider's own usage objects are never mutated in place.
        /// </summary>
        [Test]
        public async Task NativeLoop_SumsAdditionalCountsAcrossRoundtrips_WithoutMutatingProviderUsage()
        {
            List<MEAI.UsageDetails> reported = new();
            ScriptedChatClient inner = new(iteration =>
            {
                MEAI.ChatResponse response = iteration == 1
                    ? MakeToolCallResponseWithText(toolName: "lookup", callId: "one", text: "Working")
                    : MakeTextResponse(text: "Finished");
                response.Usage = new MEAI.UsageDetails
                {
                    InputTokenCount = 10,
                    OutputTokenCount = 1,
                    AdditionalCounts = new MEAI.AdditionalPropertiesDictionary<long>
                    {
                        [key: "prompt_tokens_details.cached_tokens"] = iteration * 4,
                        [key: "cache_creation_input_tokens"] = 3
                    }
                };
                reported.Add(item: response.Usage);
                return response;
            });
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "test");
            MEAI.ChatResponse result = await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(),
                options: new MEAI.ChatOptions
                {
                    Tools = new List<MEAI.AITool>
                        { MakeAIFunction(name: "lookup", _ => Task.FromResult<object>(result: "payload")) }
                });

            Assert.AreEqual(expected: 2, actual: reported.Count);
            Assert.AreEqual(expected: 12L,
                actual: result.Usage.AdditionalCounts[key: "prompt_tokens_details.cached_tokens"],
                message: "4 + 8 across two roundtrips.");
            Assert.AreEqual(expected: 6L, actual: result.Usage.AdditionalCounts[key: "cache_creation_input_tokens"],
                message: "3 + 3 across two roundtrips.");
            Assert.AreEqual(expected: 4L,
                actual: reported[index: 0].AdditionalCounts[key: "prompt_tokens_details.cached_tokens"],
                message: "The first roundtrip's own usage object must stay as the provider reported it.");
            Assert.AreEqual(expected: 8L,
                actual: client.LastRoundtripUsage.AdditionalCounts[key: "prompt_tokens_details.cached_tokens"],
                message: "The last-roundtrip snapshot is a detached copy of the final roundtrip only.");
            Assert.AreNotSame(expected: reported[index: 1], actual: client.LastRoundtripUsage);
        }

        [Test]
        public async Task EndsTurn_CompletesIssuedBatchOnce_WithoutAnotherModelRoundtrip()
        {
            int modelCalls = 0;
            int firstCalls = 0;
            int siblingCalls = 0;
            ScriptedChatClient inner = new(_ =>
            {
                modelCalls++;
                return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                    contents: new List<MEAI.AIContent>
                    {
                        new MEAI.FunctionCallContent(callId: "first", name: "show",
                            arguments: new Dictionary<string, object>()),
                        new MEAI.FunctionCallContent(callId: "second", name: "save",
                            arguments: new Dictionary<string, object>())
                    }));
            });
            Ai.DelegateLlmTool ending = new(name: "show", description: "show", action: (Func<string>)(() =>
                {
                    firstCalls++;
                    return "ok";
                }))
                { EndsTurn = true, IsMutating = true };
            Ai.DelegateLlmTool sibling = new(name: "save", description: "save", action: (Func<string>)(() =>
                {
                    siblingCalls++;
                    return "ok";
                }))
                { IsMutating = true };
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool> { ending, sibling }, roleId: "test");
            await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: new MEAI.ChatOptions
                { Tools = new List<MEAI.AITool> { ending.CreateAIFunction(), sibling.CreateAIFunction() } });
            Assert.AreEqual(expected: 1, actual: modelCalls, message: "EndsTurn forbids the next model request.");
            Assert.AreEqual(expected: 1, actual: firstCalls);
            Assert.AreEqual(expected: 1, actual: siblingCalls,
                message: "The already-issued batch still completes, once per call.");
            Assert.AreEqual(expected: 2, actual: client.LastExecutedToolCalls.Count);
            Assert.IsTrue(condition: client.LastTurnEndedByTool);
        }

        [Test]
        public async Task NativeLoop_ServerHandledCallBesideLocalCall_IsNotInvokedAgain()
        {
            int serverInvocations = 0;
            int localInvocations = 0;
            ScriptedChatClient inner = new(iteration => iteration == 1
                ? new MEAI.ChatResponse(messages: new List<MEAI.ChatMessage>
                {
                    new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                    {
                        new MEAI.FunctionCallContent(callId: "server", name: "already_done",
                            arguments: new Dictionary<string, object>()),
                        new MEAI.FunctionCallContent(callId: "local", name: "local_work",
                            arguments: new Dictionary<string, object>())
                    }),
                    new(role: MEAI.ChatRole.Tool,
                        contents: new List<MEAI.AIContent>
                            { new MEAI.FunctionResultContent(callId: "server", result: "ok") })
                })
                : MakeTextResponse(text: "Finished"));
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "test");
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool>
                {
                    MakeAIFunction(name: "already_done", _ =>
                    {
                        serverInvocations++;
                        return Task.FromResult<object>(result: "SERVER_RAN");
                    }),
                    MakeAIFunction(name: "local_work", _ =>
                    {
                        localInvocations++;
                        return Task.FromResult<object>(result: "LOCAL_RESULT");
                    })
                }
            };
            MEAI.ChatResponse result =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);
            Assert.AreEqual(expected: 0, actual: serverInvocations,
                message: "A server-delivered result proves that call is already handled.");
            Assert.AreEqual(expected: 1, actual: localInvocations);
            Assert.AreEqual(expected: "Finished", actual: result.Text);
            // The service's own answer and the local tool's answer must reach the model paired with the
            // call each of them belongs to. A positional hand-off swapped them here: MEAI numbers its
            // invocations over BOTH calls while policy executed only the local one.
            MEAI.FunctionResultContent
                local = ResultForCall(request: inner.ObservedMessages[index: 1], callId: "local");
            MEAI.FunctionResultContent server =
                ResultForCall(request: inner.ObservedMessages[index: 1], callId: "server");
            StringAssert.Contains(expected: "LOCAL_RESULT", actual: local.Result?.ToString() ?? "",
                message: "The local tool's own answer belongs to the local call.");
            StringAssert.Contains(expected: "ok", actual: server.Result?.ToString() ?? "",
                message: "The service's own answer belongs to the call the service resolved.");
        }

        [Test]
        public async Task ToolOnlyEndsTurn_IsSuccessfulEmptyCompletion_AndSignalResetsOnNextRequest()
        {
            ScriptedChatClient inner = new(iteration => iteration == 1
                ? MakeToolCallResponse(toolName: "show", callId: "one")
                : MakeTextResponse(text: "Next request"));
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool> { new TurnEndingTool(name: "show") }, roleId: "test");
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool>
                    { MakeAIFunction(name: "show", _ => Task.FromResult<object>(result: "ok")) }
            };
            MEAI.ChatResponse result =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);
            Assert.AreEqual(expected: "", actual: result.Text);
            Assert.IsTrue(condition: client.LastTurnEndedByTool);
            MEAI.ChatResponse next =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);
            Assert.AreEqual(expected: "Next request", actual: next.Text);
            Assert.IsFalse(condition: client.LastTurnEndedByTool);
        }

        // ============ Mixed batches: a call policy does NOT execute next to one it does ============
        // Every test below issues ONE model turn containing two calls, where exactly one of them is
        // handed to CoreAI policy. The other is answered elsewhere - by policy itself (an invented
        // name) or by MEAI's approval flow - and therefore never reaches the function invoker. MEAI
        // still numbers its invocations over the WHOLE message, so anything that maps a policy result
        // by position drifts as soon as such a neighbour exists.

        /// <summary>
        /// An invented name in front of a real call must not corrupt the real call's answer: the real
        /// tool runs once and the model reads THAT tool's output, not an invocation failure.
        /// </summary>
        [Test]
        public async Task MixedBatch_InventedNameBeforeRealCall_ModelReadsTheRealToolResult()
        {
            int invocations = 0;
            Ai.DelegateLlmTool real = new(name: "real_tool", description: "real tool", action: (Func<string>)(() =>
            {
                invocations++;
                return "REAL_RESULT";
            }));
            ScriptedChatClient provider = new(iteration => iteration == 1
                ? MakeMultiToolCallResponse(("invented_tool", "call_invented"), ("real_tool", "call_real"))
                : MakeTextResponse(text: "Finished"));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool> { real }, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { real.CreateAIFunction() } };

            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 1, actual: invocations, message: "The bound tool runs exactly once.");
            Assert.AreEqual(expected: 2, actual: provider.ObservedMessages.Count,
                message: "One tool roundtrip, then the model's answer.");
            string results = ToolResultTextOf(request: provider.ObservedMessages[index: 1]);
            StringAssert.Contains(expected: "REAL_RESULT", actual: results,
                message: "The model must be told what the tool actually returned.");
            Assert.IsFalse(condition: results.Contains(value: "Function failed"),
                message: "A tool that ran successfully must never be reported to the model as an invocation failure.");
            // Exactly one answer per call id: the invented call gets CoreAI's own answer - the one that
            // names the tools that DO exist - and not, on top of it, MEAI's terse "function not found".
            MEAI.FunctionResultContent invented =
                ResultForCall(request: provider.ObservedMessages[index: 1], callId: "call_invented");
            StringAssert.Contains(expected: "real_tool", actual: invented.Result?.ToString() ?? "",
                message: "CoreAI's unknown-tool answer names the tools that do exist.");
            ResultForCall(request: provider.ObservedMessages[index: 1], callId: "call_real");
            Assert.AreEqual(expected: "Finished", actual: response.Text);
        }

        /// <summary>
        /// The same mixed batch with the invented name LAST: a successful turn-ending tool still has to
        /// close the turn without one more model request.
        /// </summary>
        [Test]
        public async Task MixedBatch_InventedNameAfterTurnEndingCall_StillClosesTheTurn()
        {
            int invocations = 0;
            Ai.DelegateLlmTool show = new(name: "show", description: "shows a card", action: (Func<string>)(() =>
            {
                invocations++;
                return "ok";
            })) { EndsTurn = true };
            ScriptedChatClient provider = new(_ =>
                MakeMultiToolCallResponse(("show", "call_show"), ("invented_tool", "call_invented")));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool> { show }, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { show.CreateAIFunction() } };

            await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 1, actual: invocations, message: "The turn-ending tool runs exactly once.");
            Assert.IsTrue(condition: client.LastTurnEndedByTool, message: "A successful EndsTurn tool ends the turn.");
            Assert.AreEqual(expected: 1, actual: provider.ObservedMessages.Count,
                message: "An invented name standing after the turn-ending call must not buy the model another turn.");
        }

        /// <summary>
        /// A model that keeps repeating the same mixed batch is stopped by the consecutive-error guard.
        /// The roundtrip budget (20 by default) is the wrong stopper here: it costs a full twenty
        /// provider requests, and the repeated real call is echo-suppressed rather than re-executed.
        /// </summary>
        [Test]
        public async Task MixedBatch_RepeatedInventedName_StopsOnErrorGuardNotRoundtripBudget()
        {
            int invocations = 0;
            Ai.DelegateLlmTool real = new(name: "real_tool", description: "real tool", action: (Func<string>)(() =>
            {
                invocations++;
                return "REAL_RESULT";
            }));
            ScriptedChatClient provider = new(iteration =>
                MakeMultiToolCallResponse(("invented_tool", "call_invented_" + iteration),
                    ("real_tool", "call_real_" + iteration)));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool> { real }, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { real.CreateAIFunction() } };

            MEAI.ChatResponse response =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 1, actual: invocations,
                message: "The identical real call is echo-suppressed after the first turn, not executed again.");
            // Turn 1 pairs a failure with a real success (progress, counter reset); turns 2-4 pair the
            // failure with an echo no-op, so the counter climbs 1-2-3 and trips on turn 4. One final
            // tools-disabled summary roundtrip follows, which this scripted model answers with tool
            // calls again - so the canned max-errors prose is what the caller gets.
            Assert.AreEqual(expected: 5, actual: provider.ObservedMessages.Count,
                message: "The error guard must end the run long before the 20-roundtrip budget.");
            StringAssert.Contains(expected: "tool calls in a row failed", actual: response.Text,
                message: "The run must end through the consecutive-error guard, not the roundtrip cap.");
        }

        // The user-approval API is marked MEAI001 ("evaluation purposes only") by MEAI itself.
#pragma warning disable MEAI001

        /// <summary>
        /// An approval-required call is withheld from CoreAI policy the same way an invented name is,
        /// so the mixed shape needs its own coverage. MEAI 9.10.2 settles it atomically: one guarded
        /// call turns the WHOLE batch into approval requests, so nothing runs behind the user's back -
        /// and once the user says yes, each call must reach the model with its OWN result.
        /// </summary>
        [Test]
        public async Task MixedBatch_ApprovalRequiredBesideOrdinaryCall_AsksForBothThenDeliversBothResults()
        {
            int ordinaryInvocations = 0;
            int guardedInvocations = 0;
            Ai.DelegateLlmTool guarded = new(name: "guarded_tool", description: "needs approval",
                action: (Func<string>)(() =>
                {
                    guardedInvocations++;
                    return "GUARDED_RESULT";
                }));
            Ai.DelegateLlmTool ordinary = new(name: "ordinary_tool", description: "ordinary tool",
                action: (Func<string>)(() =>
                {
                    ordinaryInvocations++;
                    return "ORDINARY_RESULT";
                }));
            ScriptedChatClient provider = new(iteration => iteration == 1
                ? MakeMultiToolCallResponse(("guarded_tool", "call_guarded"), ("ordinary_tool", "call_ordinary"))
                : MakeTextResponse(text: "Finished"));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool> { guarded, ordinary }, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool>
                {
                    new MEAI.ApprovalRequiredAIFunction(innerFunction: guarded.CreateAIFunction()),
                    ordinary.CreateAIFunction()
                }
            };

            MEAI.ChatResponse pending =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: 0, actual: guardedInvocations,
                message: "An approval-required call must not execute unapproved.");
            Assert.AreEqual(expected: 0, actual: ordinaryInvocations,
                message: "Its neighbour must not run either: the user is answering about the whole batch.");
            List<MEAI.FunctionApprovalRequestContent> requests = pending.Messages
                .SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionApprovalRequestContent>().ToList();
            CollectionAssert.AreEquivalent(expected: new[] { "call_guarded", "call_ordinary" },
                actual: requests.Select(request => request.FunctionCall.CallId).ToList(),
                message: "Every call of the batch must reach the caller as its own approval request.");
            Assert.AreEqual(expected: 1, actual: provider.ObservedMessages.Count,
                message: "A pending approval is not a retry.");

            List<MEAI.ChatMessage> history = pending.Messages.ToList();
            history.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                contents: requests.Select(request => (MEAI.AIContent)request.CreateResponse(approved: true)).ToList()));
            MEAI.ChatResponse completed = await client.GetResponseAsync(chatMessages: history, options: options);

            Assert.AreEqual(expected: 1, actual: guardedInvocations,
                message: "The approved guarded tool runs exactly once.");
            Assert.AreEqual(expected: 1, actual: ordinaryInvocations,
                message: "The approved ordinary tool runs exactly once.");
            Assert.AreEqual(expected: "Finished", actual: completed.Text);
            string results = ToolResultTextOf(request: provider.ObservedMessages[index: 1]);
            StringAssert.Contains(expected: "GUARDED_RESULT", actual: results,
                message: "Each approved call must carry its own answer.");
            StringAssert.Contains(expected: "ORDINARY_RESULT", actual: results,
                message: "Each approved call must carry its own answer.");
            Assert.IsFalse(condition: results.Contains(value: "Function failed"),
                message: "A tool that ran successfully must never be reported to the model as an invocation failure.");
        }

        /// <summary>
        /// Approval-required call standing AFTER a turn-ending one: once approved, the successful
        /// turn-ending tool still closes the turn instead of buying the model another request.
        /// </summary>
        [Test]
        public async Task MixedBatch_ApprovalRequiredAfterTurnEndingCall_ClosesTheTurnOnceApproved()
        {
            int invocations = 0;
            Ai.DelegateLlmTool guarded = new(name: "guarded_tool", description: "needs approval",
                action: (Func<string>)(() => "guarded"));
            Ai.DelegateLlmTool show = new(name: "show", description: "shows a card", action: (Func<string>)(() =>
            {
                invocations++;
                return "ok";
            })) { EndsTurn = true };
            ScriptedChatClient provider = new(_ =>
                MakeMultiToolCallResponse(("show", "call_show"), ("guarded_tool", "call_guarded")));
            SmartToolCallingChatClient client = new(innerClient: provider, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: false,
                tools: new List<Ai.ILlmTool> { show, guarded }, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool>
                {
                    show.CreateAIFunction(),
                    new MEAI.ApprovalRequiredAIFunction(innerFunction: guarded.CreateAIFunction())
                }
            };

            MEAI.ChatResponse pending =
                await client.GetResponseAsync(chatMessages: Array.Empty<MEAI.ChatMessage>(), options: options);
            Assert.AreEqual(expected: 0, actual: invocations,
                message: "Nothing runs while the batch waits for a decision.");
            List<MEAI.AIContent> approvals = pending.Messages.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionApprovalRequestContent>()
                .Select(request => (MEAI.AIContent)request.CreateResponse(approved: true)).ToList();
            Assert.AreEqual(expected: 2, actual: approvals.Count);

            List<MEAI.ChatMessage> history = pending.Messages.ToList();
            history.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User, contents: approvals));
            await client.GetResponseAsync(chatMessages: history, options: options);

            Assert.AreEqual(expected: 1, actual: invocations, message: "The turn-ending tool runs exactly once.");
            Assert.IsTrue(condition: client.LastTurnEndedByTool, message: "A successful EndsTurn tool ends the turn.");
            Assert.AreEqual(expected: 1, actual: provider.ObservedMessages.Count,
                message: "An approved batch whose turn-ending tool succeeded must not ask the model again.");
        }

#pragma warning restore MEAI001

        /// <summary>
        /// Simple <see cref="ILlmTool"/> implementation with duplicate calls explicitly allowed.
        /// </summary>
        private sealed class AllowDupTool : Ai.ILlmTool
        {
            public AllowDupTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;
        }

        /// <summary>
        /// Tool that hands control to a human and therefore ends the model's turn on success.
        /// </summary>
        private sealed class TurnEndingTool : Ai.ILlmTool
        {
            public TurnEndingTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "shows a card and waits for the student";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;
            public bool EndsTurn => true;
        }

        /// <summary>
        /// Wrapper registered as <c>camera</c> that offers the provider only its function <c>camera_look</c>.
        /// </summary>
        private sealed class MultiFunctionWrapperTool : Ai.ILlmTool, Ai.IAIFunctionsLlmTool
        {
            public int Looks;
            public string Name => "camera";
            public string Description => "Camera functions.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public IEnumerable<MEAI.AIFunction> CreateAIFunctions()
            {
                yield return MEAI.AIFunctionFactory.Create(
                    method: (Func<string, string>)(target =>
                    {
                        Looks++;
                        return "looked:" + target;
                    }),
                    options: new MEAI.AIFunctionFactoryOptions
                        { Name = "camera_look", Description = "Look at a target." });
            }
        }

        #region Helpers

        /// <summary>
        /// Creates a chat response containing a tool call.
        /// </summary>
        /// <summary>
        /// Any tool can show the model a picture by returning <see cref="Ai.LlmToolImageResult"/>: the bytes reach
        /// the image part untouched (same array, no base64 in between) and the tool message is only the summary.
        /// </summary>
        [Test]
        public async Task TypedImageResult_AnyTool_ReachesTheModelAsAnImageWithoutACopy()
        {
            byte[] png = { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
            const string summary = "{\"ok\":true,\"imageAttached\":true}";
            ScriptedChatClient inner = new(iteration => iteration == 1
                ? MakeToolCallResponse(toolName: "render_preview", callId: "render_1")
                : MakeTextResponse(text: "looks good"));
            MEAI.AIFunction render = MEAI.AIFunctionFactory.Create(
                method: (Func<object>)(() => new Ai.LlmToolImageResult(text: summary,
                    image: Ai.AiAttachment.Image(data: png, mediaType: "image/png"))),
                options: new MEAI.AIFunctionFactoryOptions
                {
                    Name = "render_preview",
                    MarshalResult = Ai.LlmToolImageResult.PreserveResult
                });
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "GameMaster", maxConsecutiveErrors: 3);

            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "Render it") },
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { render } });

            List<MEAI.ChatMessage> followUp = inner.ObservedMessages[index: 1];
            MEAI.DataContent image = followUp.SelectMany(message => message.Contents)
                .OfType<MEAI.DataContent>().Single();
            Assert.IsTrue(condition: MemoryMarshal.TryGetArray(memory: image.Data,
                segment: out ArraySegment<byte> segment));
            Assert.AreSame(expected: png, actual: segment.Array,
                message: "The encoder's bytes must reach the image part without a copy.");
            Assert.AreEqual(expected: "image/png", actual: image.MediaType);
            Assert.AreEqual(expected: summary, actual: ResultForCall(request: followUp, callId: "render_1").Result);
        }

        [Test]
        public async Task CameraCapture_WithOptionalUi_LiftsBothImagesInOrder()
        {
            byte[] world = { 0xFF, 0xD8, 1, 0xFF, 0xD9 };
            byte[] display = { 0xFF, 0xD8, 2, 0xFF, 0xD9 };
            const string summary = "{\"ok\":true,\"camera\":\"agent\",\"include_ui\":true}";
            ScriptedChatClient inner = new(iteration => iteration == 1
                ? MakeToolCallResponse(toolName: "camera_capture", callId: "camera_pair")
                : MakeTextResponse(text: "I see the world and UI"));
            MEAI.AIFunction capture = MEAI.AIFunctionFactory.Create(
                method: (Func<object>)(() => new Ai.LlmToolImageResult(text: summary, images: new[]
                {
                    Ai.AiAttachment.Image(data: world, mediaType: "image/jpeg"),
                    Ai.AiAttachment.Image(data: display, mediaType: "image/jpeg")
                })),
                options: new MEAI.AIFunctionFactoryOptions
                {
                    Name = "camera_capture",
                    MarshalResult = Ai.LlmToolImageResult.PreserveResult
                });
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions(), allowDuplicateToolCalls: true,
                tools: new List<Ai.ILlmTool>(), roleId: "Agent", maxConsecutiveErrors: 3);

            await client.GetResponseAsync(
                chatMessages: new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "See the world and UI") },
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { capture } });

            List<MEAI.ChatMessage> followUp = inner.ObservedMessages[index: 1];
            MEAI.DataContent[] images = followUp.SelectMany(message => message.Contents).OfType<MEAI.DataContent>().ToArray();
            Assert.AreEqual(expected: 2, actual: images.Length);
            CollectionAssert.AreEqual(expected: world, actual: images[0].Data.ToArray());
            CollectionAssert.AreEqual(expected: display, actual: images[1].Data.ToArray());
            Assert.AreEqual(expected: summary, actual: ResultForCall(request: followUp, callId: "camera_pair").Result);
        }

        /// <summary>
        /// A legacy camera result (base64 dataUrl inside JSON) is parsed and decoded ONCE, by the policy, and handed
        /// on typed; the lifter then moves the decoded image without parsing the JSON again. The raw result string
        /// stays what it was for code that read it before the lift.
        /// </summary>
        [Test]
        public async Task LegacyCameraResult_IsDecodedOnceByThePolicy_AndLiftedWithoutReparsing()
        {
            string payload = "{\"ok\":true,\"camera\":\"Main\",\"dataUrl\":\"data:image/jpeg;base64," +
                             Convert.ToBase64String(inArray: new byte[300]) + "\"}";
            MEAI.AIFunction camera =
                MakeAIFunction(name: "camera_capture", _ => Task.FromResult<object>(result: payload));
            ToolExecutionPolicy policy = new(logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = 100 },
                originalTools: new List<Ai.ILlmTool>(), allowDuplicateToolCalls: true, roleId: "Tester");

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "c1", name: "camera_capture",
                    arguments: new Dictionary<string, object>()),
                chatOptions: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { camera } },
                cancellationToken: CancellationToken.None);

            Ai.LlmToolImageResult typed = result.Result.Result as Ai.LlmToolImageResult;
            Assert.IsNotNull(anObject: typed,
                message: "A liftable legacy camera result travels typed after the policy.");
            Assert.AreEqual(expected: payload, actual: typed.ToString());
            StringAssert.DoesNotContain(expected: "dataUrl", actual: typed.Text);
            StringAssert.Contains(expected: "imageAttached", actual: typed.Text);
            Assert.AreEqual(expected: 300, actual: typed.Images.Single().Memory.Length);

            List<MEAI.ChatMessage> messages = new()
            {
                MakeAssistantToolCall(callId: "c1", toolName: "camera_capture"),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent> { result.Result })
            };
            HashSet<string> lifted = null;
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);

            MEAI.DataContent image = messages.SelectMany(message => message.Contents).OfType<MEAI.DataContent>()
                .Single();
            Assert.IsTrue(condition: MemoryMarshal.TryGetArray(memory: image.Data,
                segment: out ArraySegment<byte> segment));
            Assert.AreSame(expected: typed.Images[index: 0].Data, actual: segment.Array,
                message: "The lifter must reuse the policy's decoded bytes.");
            Assert.AreEqual(expected: typed.Text, actual: ResultForCall(request: messages, callId: "c1").Result);
        }

        /// <summary>
        /// Fail-closed: an image a vision model cannot receive is not attached, the tool text names why, and no
        /// serializer can turn the bytes into tool-message text.
        /// </summary>
        [Test]
        public void TypedImageResult_UndeliverableImages_AreDroppedAndNamed_AndNeverSerialized()
        {
            Ai.LlmToolImageResult typed = new(text: "{\"ok\":true}", images: new[]
            {
                Ai.AiAttachment.FromFile(fileName: "frame.bmp", data: new byte[] { 1, 2 }, mediaType: "image/bmp"),
                Ai.AiAttachment.Image(data: new byte[Ai.LlmToolImageResult.MaxImageBytes + 1], mediaType: "image/png")
            });
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.Tool,
                    contents: new List<MEAI.AIContent> { new MEAI.FunctionResultContent(callId: "r1", result: typed) })
            };

            HashSet<string> lifted = null;
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);

            Assert.AreEqual(expected: 1, actual: messages.Count,
                message: "Nothing deliverable, so no image message is added.");
            string text = ResultForCall(request: messages, callId: "r1").Result.ToString();
            StringAssert.Contains(expected: "[image not attached:", actual: text);
            StringAssert.Contains(expected: "image/bmp", actual: text);
            StringAssert.DoesNotContain(expected: "Images",
                actual: Newtonsoft.Json.JsonConvert.SerializeObject(value: typed));
            StringAssert.DoesNotContain(expected: "Images",
                actual: System.Text.Json.JsonSerializer.Serialize(value: typed));
        }

        [Test]
        public async Task DelegateTool_CanReturnAnImageResult_WhileOtherReturnsStayJson()
        {
            Ai.LlmToolImageResult shot = new(text: "{\"ok\":true}",
                image: Ai.AiAttachment.Image(data: new byte[] { 1 }, mediaType: "image/png"));
            Ai.DelegateLlmTool images = new(name: "shot", description: "Returns a picture.",
                action: (Func<Ai.LlmToolImageResult>)(() => shot));
            Ai.DelegateLlmTool text = new(name: "text", description: "Returns text.",
                action: (Func<string>)(() => "hello"));

            object imageResult = await images.CreateAIFunction().InvokeAsync(arguments: new MEAI.AIFunctionArguments());
            object textResult = await text.CreateAIFunction().InvokeAsync(arguments: new MEAI.AIFunctionArguments());

            Assert.AreSame(expected: shot, actual: imageResult);
            Assert.IsInstanceOf<System.Text.Json.JsonElement>(actual: textResult,
                message: "Non-image returns keep MEAI's JSON marshalling.");
            Assert.AreEqual(expected: "hello", actual: textResult.ToString());
        }

        [Test]
        public void Allocation_LiftingATypedImage_NeverCopiesOrEncodesIt()
        {
            long probe = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(obj: new byte[1024]);
            if (GC.GetAllocatedBytesForCurrentThread() - probe < 1024)
                Assert.Ignore(message: "This runtime does not report per-thread allocations.");

            Ai.LlmToolImageResult typed = new(text: "{\"ok\":true}",
                image: Ai.AiAttachment.Image(data: new byte[1024 * 1024], mediaType: "image/jpeg"));
            Func<List<MEAI.ChatMessage>> lift = () =>
            {
                List<MEAI.ChatMessage> messages = new()
                {
                    new MEAI.ChatMessage(role: MEAI.ChatRole.Tool,
                        contents: new List<MEAI.AIContent>
                            { new MEAI.FunctionResultContent(callId: "r1", result: typed) })
                };
                HashSet<string> lifted = null;
                SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);
                return messages;
            };
            for (int i = 0; i < 3; i++) GC.KeepAlive(obj: lift());

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 16; i++) GC.KeepAlive(obj: lift());

            long perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / 16;
            TestContext.WriteLine(value: $"lift of a typed 1 MB image: {perCall} B per call");
            Assert.Less(arg1: perCall, arg2: 8192,
                message: "Lifting moves the image; it never copies, encodes or parses it.");
        }

        /// <summary>
        /// The benchmark camera contract: a camera frame keeps the exact camera wording, and each new frame replaces
        /// the previous camera message.
        /// </summary>
        [TestCase(arg: "camera_capture")]
        [TestCase(arg: "screenshot")]
        public void CameraToolImage_KeepsTheCameraWording_AndAppendsEachFrame(string toolName)
        {
            Assert.AreEqual(
                expected:
                "Camera frame from your latest capture. Inspect the image and continue the requested scene work " +
                "using what you see.", actual: ToolCallHistoryTrimmer.CameraFeedbackPrompt,
                message: "The camera prompt is part of the benchmark suite version; it must not change.");
            List<MEAI.ChatMessage> messages = new();
            HashSet<string> lifted = null;

            AppendTypedImageCall(messages: messages, callId: "c1", toolName: toolName, marker: 1);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);
            AppendTypedImageCall(messages: messages, callId: "c2", toolName: toolName, marker: 2);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);

            List<MEAI.ChatMessage> imageMessages = messages
                .Where(message => message.Contents.OfType<MEAI.DataContent>().Any()).ToList();
            Assert.AreEqual(expected: 2, actual: imageMessages.Count, message: "Both frames stay in request order.");
            Assert.AreEqual(expected: ToolCallHistoryTrimmer.CameraFeedbackPrompt,
                actual: imageMessages[index: 0].Contents.OfType<MEAI.TextContent>().Single().Text);
            Assert.AreEqual(expected: (byte)1,
                actual: imageMessages[index: 0].Contents.OfType<MEAI.DataContent>().Single().Data.Span[index: 0]);
            Assert.AreEqual(expected: (byte)2,
                actual: imageMessages[index: 1].Contents.OfType<MEAI.DataContent>().Single().Data.Span[index: 0]);
            Assert.IsTrue(condition: imageMessages.All(predicate: ToolCallHistoryTrimmer.IsCameraFeedback));
        }

        /// <summary>
        /// A non-camera tool's image is shown with a prompt naming the tool, and an earlier render is NOT evicted:
        /// comparing a before and an after render must work.
        /// </summary>
        [Test]
        public void NonCameraToolImages_NameTheTool_AndTwoRendersStayComparable()
        {
            List<MEAI.ChatMessage> messages = new();
            HashSet<string> lifted = null;

            AppendTypedImageCall(messages: messages, callId: "r1", toolName: "render_before", marker: 1);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);
            AppendTypedImageCall(messages: messages, callId: "r2", toolName: "render_after", marker: 2);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);

            List<MEAI.ChatMessage> imageMessages = messages
                .Where(message => message.Contents.OfType<MEAI.DataContent>().Any()).ToList();
            Assert.AreEqual(expected: 2, actual: imageMessages.Count, message: "Both renders stay in the turn.");
            Assert.AreEqual(expected: "Image returned by tool 'render_before'. Inspect it and continue with the task.",
                actual: imageMessages[index: 0].Contents.OfType<MEAI.TextContent>().Single().Text);
            Assert.AreEqual(expected: "Image returned by tool 'render_after'. Inspect it and continue with the task.",
                actual: imageMessages[index: 1].Contents.OfType<MEAI.TextContent>().Single().Text);
            Assert.IsTrue(condition: imageMessages.All(predicate: ToolCallHistoryTrimmer.IsToolImageFeedback));
            Assert.IsFalse(condition: imageMessages.Any(predicate: ToolCallHistoryTrimmer.IsCameraFeedback));
            StringAssert.DoesNotContain(expected: "Camera frame",
                actual: string.Join(separator: "|", values: messages.Select(message => message.Text)));
        }

        [Test]
        public void CameraAndNonCameraImages_DoNotEvictEachOther()
        {
            List<MEAI.ChatMessage> messages = new();
            HashSet<string> lifted = null;

            AppendTypedImageCall(messages: messages, callId: "r1", toolName: "render_preview", marker: 1);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);
            AppendTypedImageCall(messages: messages, callId: "c1", toolName: "camera_capture", marker: 2);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);
            AppendTypedImageCall(messages: messages, callId: "c2", toolName: "camera_capture", marker: 3);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);

            Assert.AreEqual(expected: 1, actual: messages.Count(predicate: ToolCallHistoryTrimmer.IsToolImageFeedback));
            Assert.AreEqual(expected: 2, actual: messages.Count(predicate: ToolCallHistoryTrimmer.IsCameraFeedback));
        }

        [Test]
        public void NonCameraToolImages_KeepAppendingUntilCompaction()
        {
            List<MEAI.ChatMessage> messages = new();
            HashSet<string> lifted = null;
            for (int i = 0; i < 10; i++)
            {
                AppendTypedImageCall(messages: messages, callId: "r" + i, toolName: "render_" + i, marker: (byte)i);
                SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);
            }

            List<MEAI.ChatMessage> kept = messages.Where(predicate: ToolCallHistoryTrimmer.IsToolImageFeedback)
                .ToList();
            Assert.AreEqual(expected: 10, actual: kept.Count);
            StringAssert.Contains(expected: "'render_0'",
                actual: kept[index: 0].Contents.OfType<MEAI.TextContent>().Single().Text);
            StringAssert.Contains(expected: "'render_9'",
                actual: kept[index: 9].Contents.OfType<MEAI.TextContent>().Single().Text);
        }

        [Test]
        public void NonCameraToolImages_OneCallWithSeveralImages_AndAPrunedCall()
        {
            List<MEAI.ChatMessage> messages = new()
            {
                MakeAssistantToolCall(callId: "r1", toolName: "render_pair"),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionResultContent(callId: "r1", result: new Ai.LlmToolImageResult(
                        text: "{\"ok\":true}", images: new[]
                        {
                            Ai.AiAttachment.Image(data: new byte[] { 1 }, mediaType: "image/png"),
                            Ai.AiAttachment.Image(data: new byte[] { 2 }, mediaType: "image/png")
                        }))
                }),
                new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionResultContent(callId: "orphan", result: new Ai.LlmToolImageResult(
                        text: "{\"ok\":true}",
                        image: Ai.AiAttachment.Image(data: new byte[] { 3 }, mediaType: "image/png")))
                })
            };
            HashSet<string> lifted = null;

            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);

            List<string> prompts = messages.Where(predicate: ToolCallHistoryTrimmer.IsToolImageFeedback)
                .Select(message => message.Contents.OfType<MEAI.TextContent>().Single().Text).ToList();
            CollectionAssert.AreEqual(expected: new[]
            {
                "2 images returned by tool 'render_pair'. Inspect them and continue with the task.",
                "Image returned by a tool. Inspect it and continue with the task."
            }, actual: prompts);
        }

        [Test]
        public void HistoryTrim_RetiresANonCameraImageWithItsExchange()
        {
            List<MEAI.ChatMessage> messages = new();
            HashSet<string> lifted = null;
            AppendTypedImageCall(messages: messages, callId: "r1", toolName: "render_before", marker: 1);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);
            AppendTypedImageCall(messages: messages, callId: "r2", toolName: "render_after", marker: 2);
            SmartToolCallingChatClient.LiftCameraImages(messages: messages, liftedCallIds: ref lifted);

            InvokeFallbackTrim(messages: messages, loopStart: 0);

            List<MEAI.ChatMessage> kept = messages.Where(predicate: ToolCallHistoryTrimmer.IsToolImageFeedback)
                .ToList();
            Assert.AreEqual(expected: 1, actual: kept.Count,
                message: "The old render leaves together with its tool exchange.");
            StringAssert.Contains(expected: "'render_after'",
                actual: kept[index: 0].Contents.OfType<MEAI.TextContent>().Single().Text);
        }

        [TestCase(arg: "\"yes\"")]
        [TestCase(arg: "\"true\"")]
        [TestCase(arg: "1")]
        [TestCase(arg: "null")]
        [TestCase(arg: "{\"v\":true}")]
        public void LegacyCameraResult_NonBooleanOk_IsOrdinaryText_AndNeverThrows(string okValue)
        {
            string payload = "{\"ok\":" + okValue + ",\"camera\":\"Main\",\"dataUrl\":\"data:image/jpeg;base64," +
                             Convert.ToBase64String(inArray: new byte[8]) + "\"}";

            bool liftable = true;
            Assert.DoesNotThrow(() => liftable = SmartToolCallingChatClient.TryReadLiftableCameraImage(
                resultText: payload, payload: out _, image: out _));
            Assert.IsFalse(condition: liftable);
            Assert.IsTrue(condition: SmartToolCallingChatClient.TryReadLiftableCameraImage(
                resultText: payload.Replace(oldValue: "\"ok\":" + okValue, newValue: "\"ok\":true"), payload: out _,
                image: out Ai.AiAttachment image));
            Assert.AreEqual(expected: 8, actual: image.Memory.Length);
            Assert.IsFalse(condition: SmartToolCallingChatClient.TryReadLiftableCameraImage(
                resultText: "{\"ok\":true,\"dataUrl\":{\"nested\":1}}", payload: out _, image: out _));
        }

        private static void AppendTypedImageCall(List<MEAI.ChatMessage> messages, string callId, string toolName,
            byte marker)
        {
            messages.Add(item: MakeAssistantToolCall(callId: callId, toolName: toolName));
            messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: new List<MEAI.AIContent>
            {
                new MEAI.FunctionResultContent(callId: callId, result: new Ai.LlmToolImageResult(text: "{\"ok\":true}",
                    image: Ai.AiAttachment.Image(data: new[] { marker }, mediaType: "image/jpeg")))
            }));
        }

        private static MEAI.ChatResponse MakeToolCallResponse(string toolName, string callId)
        {
            MEAI.FunctionCallContent fc = new(callId: callId, name: toolName,
                arguments: new Dictionary<string, object>());
            MEAI.ChatMessage msg = new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent> { fc });
            return new MEAI.ChatResponse(message: msg);
        }

        private static MEAI.ChatResponse MakeToolCallResponse(string toolName, string callId,
            IDictionary<string, object> arguments)
        {
            MEAI.FunctionCallContent fc = new(callId: callId, name: toolName, arguments: arguments);
            MEAI.ChatMessage msg = new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent> { fc });
            return new MEAI.ChatResponse(message: msg);
        }

        /// <summary>
        /// Creates a chat response where the model said something visible AND called a tool in the same
        /// turn — the shape a teacher agent produces right before a card is shown.
        /// </summary>
        private static MEAI.ChatResponse MakeToolCallResponseWithText(string toolName, string callId,
            string text)
        {
            MEAI.ChatMessage msg = new(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
            {
                new MEAI.FunctionCallContent(callId: callId, name: toolName,
                    arguments: new Dictionary<string, object>()),
                new MEAI.TextContent(text: text)
            });
            return new MEAI.ChatResponse(message: msg);
        }

        /// <summary>
        /// Creates one assistant turn carrying several tool calls in the given order.
        /// </summary>
        private static MEAI.ChatResponse MakeMultiToolCallResponse(params (string ToolName, string CallId)[] calls)
        {
            List<MEAI.AIContent> contents = calls
                .Select(call => (MEAI.AIContent)new MEAI.FunctionCallContent(callId: call.CallId, name: call.ToolName,
                    arguments: new Dictionary<string, object>()))
                .ToList();
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: contents));
        }

        /// <summary>
        /// The single tool result answering <paramref name="callId"/> in one provider request.
        /// Fails the test when the call is unanswered or answered twice - both break provider pairing.
        /// </summary>
        private static MEAI.FunctionResultContent ResultForCall(IEnumerable<MEAI.ChatMessage> request,
            string callId)
        {
            List<MEAI.FunctionResultContent> matches = request.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionResultContent>()
                .Where(result => result.CallId == callId).ToList();
            Assert.AreEqual(expected: 1, actual: matches.Count,
                message: $"Call '{callId}' must be answered exactly once.");
            return matches[index: 0];
        }

        /// <summary>
        /// Every tool result the model would read in one provider request, joined for assertion.
        /// </summary>
        private static string ToolResultTextOf(IEnumerable<MEAI.ChatMessage> request)
        {
            return string.Join(separator: "\n", values: request.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionResultContent>()
                .Select(result => result.Result?.ToString() ?? ""));
        }

        /// <summary>
        /// Creates a text-only chat response.
        /// </summary>
        private static MEAI.ChatResponse MakeTextResponse(string text)
        {
            MEAI.ChatMessage msg = new(role: MEAI.ChatRole.Assistant, content: text);
            return new MEAI.ChatResponse(message: msg);
        }

        /// <summary>
        /// Creates a simple <c>AIFunction</c> using the supplied implementation.
        /// </summary>
        private static MEAI.AIFunction MakeAIFunction(string name,
            Func<IEnumerable<KeyValuePair<string, object>>, Task<object>> handler)
        {
            Func<CancellationToken, Task<string>> func = async (CancellationToken ct) =>
            {
                object result = await handler(arg: null);
                return result?.ToString() ?? "";
            };
            return MEAI.AIFunctionFactory.Create(method: func,
                options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = "test tool" });
        }

        /// <summary>
        /// Builds an Assistant turn carrying a single <c>tool_calls</c> entry.
        /// </summary>
        private static MEAI.ChatMessage MakeAssistantToolCall(string callId, string toolName)
        {
            return new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent> { new MEAI.FunctionCallContent(callId: callId, name: toolName) });
        }

        /// <summary>
        /// Builds a Tool result turn answering the call with <paramref name="callId"/>.
        /// </summary>
        private static MEAI.ChatMessage MakeToolResult(string callId, string result)
        {
            return new MEAI.ChatMessage(role: MEAI.ChatRole.Tool,
                contents: new List<MEAI.AIContent> { new MEAI.FunctionResultContent(callId: callId, result: result) });
        }

        /// <summary>
        /// Returns the tool name of an Assistant tool_calls turn, or <c>null</c> for other messages.
        /// </summary>
        private static string CallNameOf(MEAI.ChatMessage message)
        {
            return message.Contents
                .OfType<MEAI.FunctionCallContent>()
                .Select(c => c.Name)
                .FirstOrDefault();
        }

        /// <summary>
        /// Returns the call id of a Tool result turn, or empty for other messages.
        /// </summary>
        private static string ResultCallIdOf(MEAI.ChatMessage message)
        {
            return message.Contents
                .OfType<MEAI.FunctionResultContent>()
                .Select(c => c.CallId)
                .FirstOrDefault() ?? "";
        }

        /// <summary>
        /// True when the message carries at least one <c>tool_calls</c> entry.
        /// </summary>
        private static bool HasFunctionCall(MEAI.ChatMessage message)
        {
            return message.Contents.OfType<MEAI.FunctionCallContent>().Any();
        }

        /// <summary>
        /// Asserts every surviving Tool message is preceded (somewhere earlier) by an Assistant
        /// tool_calls turn, and that no Tool message immediately follows a non-tool message without
        /// such a preceding tool_calls turn. Mirrors the provider rule the trim protects.
        /// </summary>
        private static void AssertNoOrphanToolMessage(List<MEAI.ChatMessage> messages)
        {
            bool sawAssistantToolCall = false;
            for (int i = 0; i < messages.Count; i++)
            {
                MEAI.ChatMessage m = messages[index: i];
                if (m.Role == MEAI.ChatRole.Assistant && HasFunctionCall(message: m))
                    sawAssistantToolCall = true;
                else if (m.Role == MEAI.ChatRole.Tool)
                    Assert.IsTrue(condition: sawAssistantToolCall,
                        message: $"Tool message at index {i} has no preceding assistant tool_calls turn (orphan)");
                else
                    // A plain (non-tool) message ends the current tool-call block.
                    sawAssistantToolCall = false;
            }
        }

        /// <summary>
        /// The loop's fallback when no summary can be written: everything older than the newest exchange, from
        /// <paramref name="loopStart"/>, mutated in place exactly as the production loop would.
        /// </summary>
        private static int InvokeFallbackTrim(List<MEAI.ChatMessage> messages, int loopStart)
        {
            int newest = messages.FindLastIndex(m => m.Role == MEAI.ChatRole.Assistant && HasFunctionCall(message: m));
            return ToolLoopCompaction.TrimOldest(messages: messages, loopStart: loopStart,
                keepFrom: Math.Max(val1: loopStart, val2: newest), targetTokens: 0, chatOptions: null,
                estimator: new Ai.HeuristicTokenEstimator());
        }

        /// <summary>
        /// Scripted <c>IChatClient</c> that invokes a callback for each response iteration.
        /// </summary>
        private sealed class ScriptedChatClient : MEAI.IChatClient
        {
            private readonly Func<int, MEAI.ChatResponse> _scriptFn;
            private int _iteration;

            public ScriptedChatClient(Func<int, MEAI.ChatResponse> scriptFn)
            {
                _scriptFn = scriptFn;
            }

            public List<List<MEAI.ChatMessage>> ObservedMessages { get; } = new();
            public List<MEAI.ChatOptions> ObservedOptions { get; } = new();
            public Func<List<MEAI.ChatMessage>, Ai.LlmClientException> Reject { get; set; }

            public Task<MEAI.ChatResponse> GetResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                _iteration++;
                List<MEAI.ChatMessage> observed = Reject == null
                    ? chatMessages.ToList()
                    : chatMessages.Select(message => new MEAI.ChatMessage(role: message.Role,
                        contents: message.Contents.ToList())).ToList();
                ObservedMessages.Add(item: observed);
                ObservedOptions.Add(item: options);
                Ai.LlmClientException rejected = Reject?.Invoke(arg: observed);
                if (rejected != null) throw rejected;
                return Task.FromResult(result: _scriptFn(arg: _iteration));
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

        /// <summary>
        /// Logger that records warning lines so tests can assert on dropped-call diagnostics.
        /// </summary>
        private sealed class RecordingLog : ILog
        {
            public List<string> Warnings { get; } = new();

            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
            }

            public void Warn(string message, string tag = null)
            {
                Warnings.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
            }
        }

        /// <summary>
        /// Logger stub used when test output is irrelevant.
        /// </summary>
        private sealed class NullLogger : ILog
        {
            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
            }

            public void Warn(string message, string tag = null)
            {
            }

            public void Error(string message, string tag = null)
            {
            }
        }

        #endregion
    }
}
#endif
