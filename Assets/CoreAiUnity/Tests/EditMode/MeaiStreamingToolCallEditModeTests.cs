#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Config;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class MeaiStreamingToolCallEditModeTests
    {
        [Test]
        public async Task EstimatedNoRoomForANotice_StillSendsTheContinuation()
        {
            string original = new(c: 'x', count: 100_000);
            NativeToolCallScripted inner = new(observeToolRan: null)
                { FirstVisibleText = new string(c: 'p', count: 4000) };
            DelegateLlmTool tool = new(name: inner.ToolName, description: "Read the record.",
                action: (Func<string>)(() => original));
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);
            LlmStreamChunk terminal = null;
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                               {
                                   AgentRoleId = "Role", SystemPrompt = "sys", UserPayload = "Read the record.",
                                   ContextWindowTokens = 1024, MaxOutputTokens = 128, Tools = new[] { tool }
                               }, cancellationToken: CancellationToken.None))
                if (chunk.IsDone) terminal = chunk;

            Assert.NotNull(anObject: terminal);
            Assert.AreEqual(expected: LlmErrorCode.None, actual: terminal.ErrorCode);
            Assert.AreEqual(expected: original, actual: terminal.ExecutedToolCalls.Single().Detail);
            Assert.AreEqual(expected: 2, actual: inner.StreamCalls);
        }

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
        public void ResolveStreamingMaxToolRoundtrips_UsesRequestOverrideAndPreservesZero()
        {
            StubSettings settings = new() { MaxToolCallRoundtripsValue = 7 };

            Assert.AreEqual(expected: 7,
                actual: MeaiLlmClient.ResolveStreamingMaxToolRoundtrips(requestMaxToolCallRoundtrips: null,
                    settings: settings));
            Assert.AreEqual(expected: 3,
                actual: MeaiLlmClient.ResolveStreamingMaxToolRoundtrips(requestMaxToolCallRoundtrips: 3,
                    settings: settings));
            Assert.AreEqual(expected: 0,
                actual: MeaiLlmClient.ResolveStreamingMaxToolRoundtrips(requestMaxToolCallRoundtrips: 0,
                    settings: settings));
        }

        [Test]
        public void MalformedTextToolCall_IncompleteJson_BuildsParseErrorAndStripsTail()
        {
            string text = "Before {\"name\":\"memory\",\"arguments\":{\"action\":\"write\"";

            bool found = MeaiLlmClient.TryBuildMalformedTextToolCall(
                text: text,
                requestedTools: new List<ILlmTool> { new TestTool(name: "memory") },
                aiTools: new List<MEAI.AIFunction> { MakeAIFunction(name: "memory") },
                toolCall: out MEAI.FunctionCallContent call,
                cleanedText: out string cleaned,
                reason: out string reason);

            Assert.IsTrue(condition: found);
            Assert.AreEqual(expected: "memory", actual: call.Name);
            Assert.AreEqual(expected: "Before", actual: cleaned);
            Assert.AreEqual(expected: "incomplete-json-object", actual: reason);
            Assert.IsTrue(condition: call.Arguments.ContainsKey(key: ToolCallArgumentMarkers.ParseErrorKey));
            Assert.IsTrue(condition: call.Arguments.ContainsKey(key: ToolCallArgumentMarkers.RawArgumentsKey));
        }

        /// <summary>
        /// F13 probe: a teacher's unfinished JSON EXAMPLE (a scalar-valued key, not a tool-call shape) must
        /// never be misread as a truncated call and swallowed at turn end — it has to survive as visible
        /// assistant text.
        /// </summary>
        [Test]
        public void MalformedTextToolCall_TeacherJsonLiteral_StaysVisibleText()
        {
            string text = "Example JSON: {\"key\": value";

            bool found = MeaiLlmClient.TryBuildMalformedTextToolCall(
                text: text,
                requestedTools: new List<ILlmTool> { new TestTool(name: "memory") },
                aiTools: new List<MEAI.AIFunction> { MakeAIFunction(name: "memory") },
                toolCall: out _,
                cleanedText: out _,
                reason: out _);

            Assert.IsFalse(condition: found,
                message:
                "A scalar-valued key with no name/arguments shape must not be treated as a truncated tool call.");
        }

        /// <summary>
        /// F13 probe: some providers wrap the call one level deeper
        /// (<c>{"function":{"name":...,"arguments":...}}</c>), and truncation can cut the stream off before
        /// the inner "name" key is visible at all — the outer key's value already opening a container
        /// (<c>{"function": {</c>) must still be held instead of leaking that prefix as raw JSON.
        /// </summary>
        [Test]
        public void MalformedTextToolCall_NestedFunctionWrapperPrefix_IsHeldBeforeNameAppears()
        {
            string text = "Before {\"function\": {";

            bool found = MeaiLlmClient.TryBuildMalformedTextToolCall(
                text: text,
                requestedTools: new List<ILlmTool> { new TestTool(name: "memory") },
                aiTools: new List<MEAI.AIFunction> { MakeAIFunction(name: "memory") },
                toolCall: out MEAI.FunctionCallContent call,
                cleanedText: out string cleaned,
                reason: out string reason);

            Assert.IsTrue(condition: found,
                message: "A nested-object-valued key must be held: it can still grow into a wrapped tool call.");
            Assert.IsNotNull(anObject: call);
            Assert.AreEqual(expected: "Before", actual: cleaned);
            Assert.AreEqual(expected: "incomplete-json-object", actual: reason);
        }

        [Test]
        public async Task CompleteStreamingAsync_MalformedTextToolJson_DoesNotLeakRawJson()
        {
            StreamingScripted inner = new(
                new[] { "Before {\"name\":\"memory\",\"arguments\":{\"action\":\"write\"" },
                new[] { "Retry complete." });
            RecordingLogger logger = new();
            MeaiLlmClient client = new(innerClient: inner, logger: logger, settings: new StubSettings(),
                supportsNativeToolCalling: false, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { new TestTool(name: "memory") }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            string visible = string.Concat(values: chunks.Select(c => c.Text));
            Assert.That(actual: visible, expression: Does.Contain(expected: "Before"));
            Assert.That(actual: visible, expression: Does.Contain(expected: "Retry complete."));
            Assert.That(actual: visible, expression: Does.Not.Contain(expected: "\"arguments\""));
            Assert.That(actual: chunks.Last().ExecutedToolCalls.Any(t => t.Source == "parse-error"),
                expression: Is.True);
        }

        /// <summary>
        /// The second iteration of the tool loop is the model's SECOND reply, and the boundary flag has to sit
        /// exactly on its first visible chunk. Without the flag the consumer glued the replies together, and in
        /// production the learner read "Проверь себя:**Ход завершён — ждём ответ ученика на карточке.**".
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_SecondIteration_FlagsFirstVisibleChunkOnly()
        {
            StreamingScripted inner = new(
                new[] { "Before {\"name\":\"memory\",\"arguments\":{\"action\":\"write\"" },
                new[] { "Retry complete." });
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: false, memoryStore: null);

            List<LlmStreamChunk> visible = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { new TestTool(name: "memory") }
                           }, cancellationToken: CancellationToken.None))
                if (!string.IsNullOrEmpty(value: chunk.Text))
                    visible.Add(item: chunk);

            Assert.That(actual: visible.Count, expression: Is.GreaterThanOrEqualTo(expected: 2));
            Assert.IsFalse(condition: visible[index: 0].StartsNewMessage,
                message: "The first reply of a turn is not a \"new\" one, there is nothing to separate.");
            Assert.AreEqual(expected: 1, actual: visible.Count(c => c.StartsNewMessage),
                message:
                "The flag is set on EXACTLY one chunk per iteration, otherwise the consumer multiplies separators.");

            LlmStreamChunk boundary = visible.First(c => c.StartsNewMessage);
            Assert.That(actual: boundary.Text, expression: Does.StartWith(expected: "Retry"),
                message: "The boundary must land on the first visible chunk of the SECOND iteration.");
        }

        /// <summary>
        /// One turn without tools is one reply: the stream has no boundaries, and the consumer behaves exactly
        /// as it did before the flag existed.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_SingleIteration_NeverFlagsNewMessage()
        {
            StreamingScripted inner = new(new[] { "Привет, ", "как дела?" });
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go"
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: "Привет, как дела?", actual: string.Concat(values: chunks.Select(c => c.Text)));
            Assert.IsFalse(condition: chunks.Any(c => c.StartsNewMessage));
        }

        [Test]
        public async Task CompleteStreamingAsync_ToolJsonInsideThink_LogsDiagnosticButKeepsThinkHidden()
        {
            const string hiddenTool =
                "<think>{\"name\":\"memory\",\"arguments\":{\"action\":\"write\",\"content\":\"x\"}}</think>";
            StreamingScripted inner = new(new[] { hiddenTool, "Done." });
            RecordingLogger logger = new();
            MeaiLlmClient client = new(innerClient: inner, logger: logger, settings: new StubSettings(),
                supportsNativeToolCalling: false, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { new TestTool(name: "memory") }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            string visible = string.Concat(values: chunks.Select(c => c.Text));
            Assert.AreEqual(expected: "Done.", actual: visible);
            Assert.That(actual: visible, expression: Does.Not.Contain(expected: "<think>"));
            Assert.That(actual: visible, expression: Does.Not.Contain(expected: "\"name\""));
            Assert.That(actual: logger.Warnings.Any(w => w.Contains(value: "inside a <think> block")),
                expression: Is.True);
        }

        [Test]
        public async Task CompleteStreamingAsync_NativeToolCallMidStream_ExecutesBeforeStreamEnds()
        {
            FlagTool tool = new(name: "world_tool");
            NativeToolCallScripted inner = new(() => tool.Executed);
            RecordingLogger logger = new();
            MeaiLlmClient client = new(innerClient: inner, logger: logger, settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { tool }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            Assert.IsTrue(condition: inner.ObservedToolExecutedBeforeStreamEnd == true,
                message:
                "The tool must run the moment its call arrives, while later stream updates are still pending.");
            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: last.Error),
                message: $"Unexpected error: {last.Error}");
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(t => t.Name == "world_tool" && t.Success));
            Assert.That(actual: string.Concat(values: chunks.Select(c => c.Text)),
                expression: Does.Contain(expected: "Done."));
        }

        private const string ToolCallShapedExample = "{\"name\":\"world_tool\",\"arguments\":{}}";

        /// <summary>
        /// The defect this guards: a teacher explaining JSON writes an object shaped exactly like a tool
        /// call — the everyday job of a programming tutor, not an anomaly — and the engine used to read the
        /// model's PROSE for calls no matter which channel the endpoint offered. The example got executed
        /// instead of explained. Where a native tool channel exists, calls arrive on it, and text is text.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_NativeChannel_JsonExampleInProse_IsShownNotExecuted()
        {
            FlagTool tool = new(name: "world_tool");
            StreamingScripted inner = new(new[]
            {
                "Вызов инструмента выглядит так: ", ToolCallShapedExample, " — просто пример."
            });
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            System.Text.StringBuilder visible = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "объясни",
                               Tools = new List<ILlmTool> { tool }
                           }, cancellationToken: CancellationToken.None))
                visible.Append(value: chunk.Text ?? "");

            Assert.IsFalse(condition: tool.Executed,
                message: "An example of a call written in prose must never run on an endpoint with a native channel.");
            Assert.AreEqual(
                expected: "Вызов инструмента выглядит так: " + ToolCallShapedExample + " — просто пример.",
                actual: visible.ToString(),
                message: "The learner must read the example exactly as the teacher wrote it.");
        }

        /// <summary>
        /// The mirror of the case above, and the regression that nearly shipped beside it: with no native
        /// channel a text-shaped call is the ONLY way the model can call a tool. A local llama.cpp /
        /// LLMUnity server speaks the same OpenAI HTTP dialect as a remote endpoint, so if its client were
        /// created as "native" the gate would disable every one of its tools SILENTLY — no error, the call
        /// simply never happens. That is why the channel is declared where the endpoint is built
        /// (`supportsNativeToolCalling: false` for LLMUnity) and why this case is asserted.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_FallbackChannel_JsonInProse_StillCallsTheTool()
        {
            FlagTool tool = new(name: "world_tool");
            StreamingScripted inner = new(
                new[] { "Вызываю: ", ToolCallShapedExample },
                new[] { "Готово." });
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: false, memoryStore: null);

            await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "сделай",
                               Tools = new List<ILlmTool> { tool }
                           }, cancellationToken: CancellationToken.None))
            {
            }

            Assert.IsTrue(condition: tool.Executed,
                message: "Without a native channel a text-shaped call is a real call and must still execute.");
        }

        /// <summary>
        /// The escape hatch for an endpoint that advertises a native channel and then answers with JSON in
        /// the text. It is opt-in per request precisely because the safe default cannot be the one that
        /// executes examples.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_NativeChannel_WithExplicitOptIn_ReadsProseAgain()
        {
            FlagTool tool = new(name: "world_tool");
            StreamingScripted inner = new(
                new[] { "Вызываю: ", ToolCallShapedExample },
                new[] { "Готово." });
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "сделай",
                               Tools = new List<ILlmTool> { tool },
                               AllowTextShapedToolCallsOnNativeEndpoint = true
                           }, cancellationToken: CancellationToken.None))
            {
            }

            Assert.IsTrue(condition: tool.Executed,
                message: "The opt-in exists for endpoints that lie about their tool channel; it must actually work.");
        }

        /// <summary>
        /// The same defect on the non-streaming path, which runs its own agentic loop
        /// (<c>SmartToolCallingChatClient</c>) with its own copy of the text extraction.
        /// </summary>
        [Test]
        public async Task CompleteAsync_NativeChannel_JsonExampleInProse_IsShownNotExecuted()
        {
            FlagTool tool = new(name: "world_tool");
            SingleAnswerChatClient inner = new(
                text: "Вызов выглядит так: " + ToolCallShapedExample + " — это пример.");
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Role",
                SystemPrompt = "sys",
                UserPayload = "объясни",
                Tools = new List<ILlmTool> { tool }
            }, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: tool.Executed, message: "The non-streaming loop must judge by channel too.");
            StringAssert.Contains(expected: ToolCallShapedExample, actual: result.Content,
                message: "The example must survive into the answer instead of being taken for a call.");
        }

        /// <summary>Answers one fixed assistant text and never emits a tool call of its own.</summary>
        private sealed class SingleAnswerChatClient : MEAI.IChatClient
        {
            private readonly string _text;

            public SingleAnswerChatClient(string text)
            {
                _text = text;
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new MEAI.ChatResponse(
                    message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: _text)));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: _text);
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
        /// On an endpoint with a native tool channel the text must flow as it is generated. The hold that
        /// waits for a possible text-shaped tool call starts at the first still-open <c>{</c> — and a
        /// teacher of Python types <c>{</c> constantly (a dict, a set, an f-string), so on the main path it
        /// froze prose mid-sentence and then delivered it in a lump. Nothing is held here, and the client
        /// does not announce buffering it is not doing.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_NativeToolCalling_StreamsProseWithBracesAsItArrives()
        {
            StreamingScripted inner = new(new[] { "Пиши так: ", "{\"ключ\": ", "значение" });
            MeaiLlmClient client = new(innerClient: inner,
                logger: new RecordingLogger(),
                settings: new StubSettings(),
                supportsNativeToolCalling: true,
                memoryStore: null);

            List<LlmStreamChunk> visible = new();
            bool announcedBuffering = false;
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { new TestTool(name: "memory") }
                           }, cancellationToken: CancellationToken.None))
            {
                announcedBuffering |= chunk.BufferedStreamingNoToolBinding;
                if (!string.IsNullOrEmpty(value: chunk.Text)) visible.Add(item: chunk);
            }

            Assert.IsFalse(condition: announcedBuffering,
                message: "Buffering must not be announced on a path that does not buffer.");
            Assert.GreaterOrEqual(arg1: visible.Count, arg2: 3,
                message: "Each provider delta must reach the reader on its own, including the one opening a brace.");
            Assert.AreEqual(expected: "Пиши так: {\"ключ\": значение",
                actual: string.Concat(values: visible.Select(c => c.Text)));
        }

        /// <summary>
        /// The same script on the fallback path: with no native tool channel a text-shaped call is how the
        /// model calls tools at all, so half a JSON object must not reach the reader. The hold stays here —
        /// and only here.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_WithoutNativeToolCalling_HoldsTheUnfinishedBrace()
        {
            StreamingScripted inner = new(new[] { "Пиши так: ", "{\"ключ\": ", "значение" });
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: false, memoryStore: null);

            List<LlmStreamChunk> visible = new();
            bool announcedBuffering = false;
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { new TestTool(name: "memory") }
                           }, cancellationToken: CancellationToken.None))
            {
                announcedBuffering |= chunk.BufferedStreamingNoToolBinding;
                if (!string.IsNullOrEmpty(value: chunk.Text)) visible.Add(item: chunk);
            }

            Assert.IsTrue(condition: announcedBuffering,
                message: "The fallback path still tells the consumer it holds text.");
            Assert.AreEqual(expected: "Пиши так: ", actual: visible[index: 0].Text,
                message: "Prose before the brace still streams; the hold starts at the brace, not before it.");
            Assert.AreEqual(expected: "Пиши так: {\"ключ\": значение",
                actual: string.Concat(values: visible.Select(c => c.Text)),
                message: "Held text is released, never lost.");
        }

        [Test]
        public async Task CompleteStreamingAsync_StreamThrowsAfterExecutedToolCall_YieldsTerminalErrorChunkWithTraces()
        {
            FlagTool tool = new(name: "world_tool");
            NativeToolCallScripted inner = new(() => tool.Executed)
            {
                ThrowAfterToolCall = new InvalidOperationException(message: "connection reset")
            };
            RecordingLogger logger = new();
            MeaiLlmClient client = new(innerClient: inner, logger: logger, settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            // Draining without a try/catch is part of the assertion: the partially-applied
            // turn must surface as a terminal chunk, never as an escaping transport exception.
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { tool }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            Assert.IsTrue(condition: tool.Executed,
                message: "The tool must have executed before the transport failure.");
            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.That(actual: last.Error, expression: Does.Contain(expected: "connection reset"));
            Assert.That(actual: last.Error, expression: Does.Contain(expected: "1 executed tool call"));
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(t => t.Name == "world_tool" && t.Success),
                message:
                "The executed call's trace must ride the terminal chunk so the failure is graded, not retried blind.");
            Assert.That(actual: logger.Warnings.Any(w => w.Contains(value: "started mid-stream")), expression: Is.True,
                message: "Turn finalization must be logged when the stream dies after executed calls.");
            Assert.AreEqual(expected: LlmErrorCode.None, actual: last.ErrorCode,
                message: "An untyped transport exception names no category, so the chunk names none either.");
        }

        /// <summary>
        /// A browser turn that the request deadline cut after nineteen tool calls reached the player as "the
        /// assistant is unavailable": the terminal chunk had the text of the timeout and no code.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_DeadlineCutsTheStreamAfterAToolCall_TerminalChunkSaysTimeout()
        {
            FlagTool tool = new(name: "world_tool");
            NativeToolCallScripted inner = new(() => tool.Executed)
            {
                ThrowAfterToolCall = new LlmClientException(
                    message: "LLM total request timeout expired after 120s.", errorCode: LlmErrorCode.Timeout,
                    timeoutKind: LlmTimeoutKind.TotalDeadline)
            };
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { tool }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: last.ErrorCode,
                message:
                "The category of the failure rides the terminal chunk, so the player reads that the answer took " +
                "too long instead of that the assistant is unavailable.");
            Assert.That(actual: last.Error, expression: Does.Contain(expected: "timeout expired"));
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(t => t.Name == "world_tool" && t.Success),
                message:
                "The executed call still rides the chunk: that is what keeps a retry or a fallback from replaying it.");
        }

        [Test]
        public async Task CompleteStreamingAsync_NextRoundtripFailsAfterToolOnlyTurn_DoesNotReplayTool()
        {
            FlagTool tool = new(name: "world_tool");
            NativeToolCallScripted inner = new(() => tool.Executed)
            {
                SuppressFirstTail = true,
                ThrowOnSecondStreamBeforeContent = true
            };
            MeaiLlmClient meai = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);
            RetryingStreamingLlmClientDecorator client = new(inner: meai, maxRetryAttempts: 1);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { tool }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: tool.ExecutionCount);
            Assert.AreEqual(expected: 0, actual: client.RetryCount);
            Assert.That(actual: chunks.Last().Error, expression: Does.Contain(expected: "second roundtrip failed"));
            Assert.IsTrue(condition: chunks.Last().ExecutedToolCalls.Any(t => t.Name == "world_tool"));
        }

        [Test]
        public async Task CompleteStreamingAsync_RoundtripCapSummary_SumsUsageOnTerminalChunk()
        {
            FlagTool tool = new(name: "world_tool");
            NativeToolCallScripted inner = new(() => tool.Executed)
            {
                SuppressFirstTail = true,
                EmitUsage = true
            };
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { tool },
                               MaxToolCallRoundtrips = 1
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            LlmStreamChunk terminal = chunks.Last();
            Assert.AreEqual(expected: 9, actual: terminal.PromptTokens);
            Assert.AreEqual(expected: 14, actual: terminal.CompletionTokens);
            Assert.AreEqual(expected: 23, actual: terminal.TotalTokens);
        }

        /// <summary>
        /// The streaming loop's final tools-disabled request carries the budget prompt shared with the core
        /// <see cref="SmartToolCallingChatClient"/>, so the two loops cannot drift apart.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_RoundtripCap_FinalRequestCarriesTheSharedBudgetPrompt()
        {
            FlagTool tool = new(name: "world_tool");
            NativeToolCallScripted inner = new(() => tool.Executed) { SuppressFirstTail = true };
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { tool },
                               MaxToolCallRoundtrips = 1
                           }, cancellationToken: CancellationToken.None))
            {
            }

            Assert.AreEqual(expected: 2, actual: inner.StreamCalls,
                message: "One tool roundtrip, then the final tools-disabled roundtrip");
            MEAI.ChatMessage last = inner.SecondCallMessages.Last();
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: last.Role);
            Assert.AreEqual(expected: ToolLoopFallbackPrompts.ToolBudgetExhaustedFinalTurn, actual: last.Text);
        }

        /// <summary>
        /// An empty streamed response after a successful tool call is answered with the nudge shared with the core
        /// loop; it asks for a brief reply and does not ask the model to narrate tool output.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_EmptyResponseAfterToolSuccess_NextRequestCarriesTheSharedNudge()
        {
            FlagTool tool = new(name: "world_tool");
            RecordingRoundsScripted inner = new(round => round switch
            {
                1 => new MEAI.AIContent[]
                {
                    new MEAI.FunctionCallContent(callId: "call-1", name: "world_tool",
                        arguments: new Dictionary<string, object>())
                },
                2 => Array.Empty<MEAI.AIContent>(),
                _ => new MEAI.AIContent[] { new MEAI.TextContent(text: "Done.") }
            });
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { tool }
                           }, cancellationToken: CancellationToken.None))
            {
            }

            Assert.AreEqual(expected: 1, actual: tool.ExecutionCount);
            Assert.AreEqual(expected: 3, actual: inner.Requests.Count,
                message: "Tool roundtrip, empty roundtrip, then the nudged roundtrip");
            MEAI.ChatMessage last = inner.Requests[index: 2].Last();
            Assert.AreEqual(expected: MEAI.ChatRole.User, actual: last.Role);
            Assert.AreEqual(expected: ToolLoopFallbackPrompts.EmptyResponseNudge, actual: last.Text);
        }

        [Test]
        public async Task CompleteStreamingAsync_StreamThrowsBeforeAnyToolCall_ExceptionPropagates()
        {
            FlagTool tool = new(name: "world_tool");
            NativeToolCallScripted inner = new(() => tool.Executed) { ThrowImmediately = true };
            RecordingLogger logger = new();
            MeaiLlmClient client = new(innerClient: inner, logger: logger, settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            // async Task + try/catch instead of Assert.ThrowsAsync: ThrowsAsync blocks the Unity
            // main thread while the awaited chain (Runtime code without ConfigureAwait(false))
            // posts continuations back to it - the classic EditMode sync-over-async deadlock.
            bool sawDone = false;
            InvalidOperationException caught = null;
            try
            {
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                               {
                                   AgentRoleId = "Role",
                                   SystemPrompt = "sys",
                                   UserPayload = "go",
                                   Tools = new List<ILlmTool> { tool }
                               }, cancellationToken: CancellationToken.None))
                    sawDone |= chunk.IsDone;
            }
            catch (InvalidOperationException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message: "The pre-first-chunk failure must escape as its original exception.");
            Assert.IsFalse(condition: tool.Executed);
            Assert.IsFalse(condition: sawDone,
                message: "No terminal chunk may be emitted when the failure precedes any tool execution - " +
                         "FallbackLlmClientDecorator relies on the exception escaping.");
        }

        [Test]
        public async Task
            CompleteStreamingAsync_CancelledAfterExecutedToolCall_PropagatesCancellationAfterFinalizingTurn()
        {
            FlagTool tool = new(name: "world_tool");
            NativeToolCallScripted inner = new(() => tool.Executed)
            {
                ThrowAfterToolCall = new OperationCanceledException()
            };
            RecordingLogger logger = new();
            MeaiLlmClient client = new(innerClient: inner, logger: logger, settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            // async Task + try/catch instead of Assert.CatchAsync (which would block the Unity main
            // thread - EditMode sync-over-async deadlock); the catch accepts derived cancellation
            // types just like the production catch blocks do.
            OperationCanceledException caught = null;
            try
            {
                await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                               {
                                   AgentRoleId = "Role",
                                   SystemPrompt = "sys",
                                   UserPayload = "go",
                                   Tools = new List<ILlmTool> { tool }
                               }, cancellationToken: CancellationToken.None))
                {
                }
            }
            catch (OperationCanceledException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message: "Cancellation must propagate to the consumer after finalization.");
            Assert.IsTrue(condition: tool.Executed,
                message: "Cancellation arrived after the tool already mutated state.");
            // The per-request ToolExecutionPolicy is method-local inside CompleteStreamingAsync, so
            // its ConsecutiveErrors/echo registry cannot be probed after the request dies; the
            // finalization warning is logged strictly AFTER policy.CompleteStreamedTurnAsync
            // completes and is therefore the observable proof that the turn was recorded before
            // cancellation.
            Assert.That(actual: logger.Warnings.Any(w =>
                    w.Contains(value: "started mid-stream") && w.Contains(value: "1 tool call")), expression: Is.True,
                message:
                "CompleteStreamedTurnAsync must run (and be logged) before OperationCanceledException propagates.");
        }

        [Test]
        public async Task CompleteStreamingAsync_TwoNativeToolCallsWithParallelLimit_OverlapAndResultsInCallOrder()
        {
            OverlappingToolPair pair = new();
            TwoNativeToolCallsScripted inner = new();
            RecordingLogger logger = new();
            MeaiLlmClient client = new(innerClient: inner, logger: logger,
                settings: new StubSettings { MaxParallelToolCalls = 4 }, supportsNativeToolCalling: true,
                memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { pair.ToolAlpha, pair.ToolBeta }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: last.Error),
                message: $"Unexpected error: {last.Error}");
            Assert.AreEqual(expected: 2, actual: pair.MaxObservedConcurrency,
                message: "With MaxParallelToolCalls >= 2 both streamed calls must run concurrently: each tool " +
                         "holds its slot until the other has started, so a sequential regression caps this at 1.");
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(t => t.Name == "tool_alpha" && t.Success));
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(t => t.Name == "tool_beta" && t.Success));

            // Wire protocol: the results ride ONE tool-role message, collated in CALL (arrival)
            // order regardless of completion order, each result echoing its call's id.
            Assert.IsNotNull(anObject: inner.SecondCallMessages,
                message: "The tool-result roundtrip (second stream call) must have happened.");
            MEAI.ChatMessage toolMessage = inner.SecondCallMessages
                .LastOrDefault(m => m.Role == MEAI.ChatRole.Tool);
            Assert.IsNotNull(anObject: toolMessage,
                message: "The second roundtrip must carry the tool-role results message.");
            List<MEAI.FunctionResultContent> results =
                toolMessage.Contents.OfType<MEAI.FunctionResultContent>().ToList();
            Assert.AreEqual(expected: 2, actual: results.Count,
                message: "Both tool results must ride the single tool-role message.");
            Assert.AreEqual(expected: "call-alpha", actual: results[index: 0].CallId,
                message: "Result order must match call order, not completion order.");
            Assert.AreEqual(expected: "call-beta", actual: results[index: 1].CallId,
                message: "Result order must match call order, not completion order.");
        }

        [Test]
        public async Task CompleteStreamingAsync_CameraResultBecomesImageBeforeNextRequest()
        {
            string dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(inArray: new byte[256]);
            NativeToolCallScripted inner = new(() => true) { ToolName = "camera_capture" };
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "inspect",
                               Tools = new List<ILlmTool> { new CameraTestTool(dataUrl: dataUrl) }
                           }, cancellationToken: CancellationToken.None))
            {
            }

            Assert.IsNotNull(anObject: inner.SecondCallMessages);
            Assert.AreEqual(expected: 1, actual: inner.SecondCallMessages.SelectMany(message => message.Contents)
                .OfType<MEAI.DataContent>().Count());
            MEAI.FunctionResultContent result = inner.SecondCallMessages.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionResultContent>().Single();
            StringAssert.DoesNotContain(expected: "dataUrl", actual: result.Result.ToString());
        }

        [Test]
        public void ContainsCompleteThinkBlockToolCall_NormalThinkWithoutTool_ReturnsFalse()
        {
            Assert.IsFalse(
                condition: MeaiLlmClient.ContainsCompleteThinkBlockToolCall(
                    rawText: "<think>private reasoning</think>Visible."));
            Assert.IsTrue(condition: MeaiLlmClient.ContainsCompleteThinkBlockToolCall(
                rawText: "<think>{\"name\":\"memory\",\"arguments\":{\"action\":\"read\"}}</think>"));
        }

        /// <summary>
        /// Native path: a tool declaring <c>EndsTurn</c> that SUCCEEDED closes the streamed turn — the
        /// stream must not be reopened for a roundtrip in which the model writes its reaction to an answer
        /// the student has not given yet. The prose said before the call stays visible, and the terminal
        /// chunk carries the traces and usage fields exactly like every other clean end of the loop.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_TurnEndingToolSucceeded_ClosesTurnWithoutAnotherRoundtrip()
        {
            FlagTool tool = new(name: "world_tool") { EndsTurn = true };
            NativeToolCallScripted inner = new(() => tool.Executed)
            {
                SuppressFirstTail = true,
                EmitUsage = true,
                FirstVisibleText = "Проверь себя:"
            };
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool> { tool }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: inner.StreamCalls,
                message: "The tool result must NOT be sent back: the second roundtrip may never start.");
            string visible = string.Concat(values: chunks.Select(c => c.Text));
            StringAssert.Contains(expected: "Проверь себя", actual: visible,
                message: "Prose said before the turn-ending call must reach the student.");
            StringAssert.DoesNotContain(expected: "Done.", actual: visible,
                message: "Nothing from the roundtrip that must not happen may appear.");

            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: last.Error),
                message: $"Unexpected error: {last.Error}");
            Assert.IsTrue(condition: last.ExecutedToolCalls.Any(t => t.Name == "world_tool" && t.Success),
                message: "The executed call's trace must ride the terminal chunk (the tool-only completion line " +
                         "upstream is synthesized from it).");
            Assert.AreEqual(expected: 2, actual: last.PromptTokens,
                message: "The terminal chunk must carry usage like every other end of the loop, or the turn reads " +
                         "as zero-token to the accounting.");
            Assert.AreEqual(expected: 3, actual: last.CompletionTokens);
            Assert.AreEqual(expected: 5, actual: last.TotalTokens);
        }

        /// <summary>
        /// <c>EndsTurn</c> with prose streamed token by token in the SAME round as the native call: the prose
        /// reaches the reader exactly once (live, not live and then again as a buffered copy), the terminal
        /// chunk adds no text of its own, and the tool result is recorded on the trace that upstream history
        /// and the tool-only completion line are built from.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_TurnEndingNativeTool_SameRoundProseOnce_ResultRecorded()
        {
            ProseThenNativeCallScripted inner = new(toolName: "quiz_tool", "Check ", "yourself: ", "what is 2+2?");
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: true, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool>
                               {
                                   new TurnEndingTextTool(name: "quiz_tool",
                                       resultJson: "{\"success\":true,\"status\":\"card_shown_waiting_for_student\"}")
                               }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: inner.StreamCalls,
                message: "A successful turn-ending call must not reopen the stream.");
            string visible = string.Concat(values: chunks.Select(c => c.Text));
            Assert.AreEqual(expected: 1,
                actual: CountOccurrences(value: visible, needle: "Check yourself: what is 2+2?"),
                message: $"The same-round prose must be shown exactly once. Visible: '{visible}'");
            StringAssert.DoesNotContain(expected: "Correct", actual: visible);

            LlmStreamChunk last = chunks.Last();
            Assert.IsTrue(condition: last.IsDone);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: last.Error),
                message: $"Unexpected error: {last.Error}");
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: last.Text),
                message: "The terminal chunk must not repeat the prose.");
            LlmToolCallTrace trace = last.ExecutedToolCalls.Single(t => t.Name == "quiz_tool");
            Assert.IsTrue(condition: trace.Success);
            StringAssert.Contains(expected: "card_shown_waiting_for_student", actual: trace.Detail,
                message: "The tool result is recorded even though it is not sent back to the model.");
        }

        private static int CountOccurrences(string value, string needle)
        {
            int count = 0;
            int index = 0;
            while ((index = value.IndexOf(value: needle, startIndex: index,
                       comparisonType: StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }

            return count;
        }

        /// <summary>
        /// First stream: prose in several deltas, then one native call. Any later stream would answer
        /// "Correct!" - the roundtrip a turn-ending tool must prevent.
        /// </summary>
        private sealed class ProseThenNativeCallScripted : MEAI.IChatClient
        {
            private readonly string _toolName;
            private readonly string[] _prose;

            public ProseThenNativeCallScripted(string toolName, params string[] prose)
            {
                _toolName = toolName;
                _prose = prose;
            }

            public int StreamCalls { get; private set; }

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
                if (StreamCalls > 1)
                {
                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "Correct!");
                    yield break;
                }

                foreach (string piece in _prose)
                {
                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: piece);
                    await Task.Yield();
                }

                yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant,
                    contents: new List<MEAI.AIContent>
                    {
                        new MEAI.FunctionCallContent(callId: "call-quiz", name: _toolName,
                            arguments: new Dictionary<string, object>())
                    });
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
        /// Text-extraction path (local models emit tool calls as JSON in the assistant text): the same
        /// turn-ending rule holds there, otherwise the defect simply moves to the other branch.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_TurnEndingToolFromText_ClosesTurnAndKeepsProse()
        {
            StreamingScripted inner = new(
                new[] { "Проверь себя: ", "{\"name\":\"quiz_tool\",\"arguments\":{\"question\":\"2+2\"}}" },
                new[] { "Верно!" });
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: false, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool>
                               {
                                   new TurnEndingTextTool(name: "quiz_tool",
                                       resultJson: "{\"success\":true,\"status\":\"card_shown_waiting_for_student\"}")
                               }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            string visible = string.Concat(values: chunks.Select(c => c.Text));
            StringAssert.Contains(expected: "Проверь себя", actual: visible);
            StringAssert.DoesNotContain(expected: "Верно", actual: visible,
                message: "The turn ended on the card; the model gets no roundtrip to grade an unanswered question.");
            Assert.IsTrue(condition: chunks.Last().ExecutedToolCalls.Any(t => t.Name == "quiz_tool" && t.Success));
        }

        /// <summary>
        /// A FAILED turn-ending tool must keep the ordinary loop: the error result is the only thing the
        /// model can recover from, and a student left in front of a card that was never shown is worse
        /// than one extra roundtrip.
        /// </summary>
        [Test]
        public async Task CompleteStreamingAsync_TurnEndingToolFailed_KeepsTheRecoveryRoundtrip()
        {
            StreamingScripted inner = new(
                new[] { "Проверь себя: ", "{\"name\":\"quiz_tool\",\"arguments\":{\"question\":\"2+2\"}}" },
                new[] { "Карточка не открылась, разберём вслух." });
            // The fallback channel is declared on purpose: this script emits the call as PROSE (see the sibling
            // CompleteStreamingAsync_TurnEndingToolFromText_ClosesTurnAndKeepsProse), and on the native channel
            // prose is not parsed at all, so the test would only prove that raw JSON leaks into the text.
            MeaiLlmClient client = new(innerClient: inner, logger: new RecordingLogger(), settings: new StubSettings(),
                supportsNativeToolCalling: false, memoryStore: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Role",
                               SystemPrompt = "sys",
                               UserPayload = "go",
                               Tools = new List<ILlmTool>
                               {
                                   new TurnEndingTextTool(name: "quiz_tool",
                                       resultJson: "{\"Success\":false,\"Error\":\"no card prefab\"}")
                               }
                           }, cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            StringAssert.Contains(expected: "разберём вслух", actual: string.Concat(values: chunks.Select(c => c.Text)),
                message: "A failed turn-ending tool must still get its recovery roundtrip.");
        }

        private static MEAI.AIFunction MakeAIFunction(string name)
        {
            Func<CancellationToken, Task<string>> func =
                _ => Task.FromResult(result: "{\"Success\":true}");
            return MEAI.AIFunctionFactory.Create(method: func,
                options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = "test tool" });
        }

        private sealed class TestTool : ILlmTool, IAIFunctionLlmTool
        {
            public TestTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "test tool";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;

            public MEAI.AIFunction CreateAIFunction()
            {
                return MakeAIFunction(name: Name);
            }
        }

        private sealed class CameraTestTool : ILlmTool, IAIFunctionLlmTool
        {
            private readonly string _dataUrl;

            public CameraTestTool(string dataUrl)
            {
                _dataUrl = dataUrl;
            }

            public string Name => "camera_capture";
            public string Description => "capture a test frame";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;

            public MEAI.AIFunction CreateAIFunction()
            {
                Func<CancellationToken, Task<string>> capture = _ => Task.FromResult(
                    result: "{\"ok\":true,\"camera\":\"Preview\",\"dataUrl\":\"" + _dataUrl + "\"}");
                return MEAI.AIFunctionFactory.Create(method: capture,
                    options: new MEAI.AIFunctionFactoryOptions { Name = Name, Description = Description });
            }
        }

        /// <summary>
        /// Tool that hands control to a human: its AIFunction returns the configured result payload and
        /// the tool declares that a successful call ENDS the model's turn.
        /// </summary>
        private sealed class TurnEndingTextTool : ILlmTool, IAIFunctionLlmTool
        {
            private readonly string _resultJson;

            public TurnEndingTextTool(string name, string resultJson)
            {
                Name = name;
                _resultJson = resultJson;
            }

            public string Name { get; }
            public string Description => "shows a card and waits for the student";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;
            public bool EndsTurn => true;

            public MEAI.AIFunction CreateAIFunction()
            {
                Func<CancellationToken, Task<string>> func = _ => Task.FromResult(result: _resultJson);
                return MEAI.AIFunctionFactory.Create(method: func,
                    options: new MEAI.AIFunctionFactoryOptions { Name = Name, Description = Description });
            }
        }

        /// <summary>Tool whose AIFunction flips a flag when it actually executes.</summary>
        private sealed class FlagTool : ILlmTool, IAIFunctionLlmTool
        {
            public FlagTool(string name)
            {
                Name = name;
            }

            public bool Executed { get; private set; }
            public int ExecutionCount { get; private set; }
            public string Name { get; }
            public string Description => "flag tool";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => true;

            /// <summary>Set per test: most cases keep the default (a tool that does not end the turn).</summary>
            public bool EndsTurn { get; set; }

            public MEAI.AIFunction CreateAIFunction()
            {
                Func<CancellationToken, Task<string>> func = _ =>
                {
                    Executed = true;
                    ExecutionCount++;
                    return Task.FromResult(result: "{\"Success\":true}");
                };
                return MEAI.AIFunctionFactory.Create(method: func,
                    options: new MEAI.AIFunctionFactoryOptions { Name = Name, Description = Description });
            }
        }

        /// <summary>
        /// Inner client for the NATIVE tool-call streaming path: first stream yields one
        /// FunctionCallContent update, then (when the consumer asks for the NEXT update -
        /// i.e., after MeaiLlmClient has already awaited ExecuteStreamedAsync) observes the
        /// tool's side effect and either throws a configured exception mid-stream or yields a
        /// trailing text update. The second stream (tool-result roundtrip) yields plain text.
        /// </summary>
        private sealed class NativeToolCallScripted : MEAI.IChatClient
        {
            private readonly Func<bool> _observeToolRan;

            public NativeToolCallScripted(Func<bool> observeToolRan)
            {
                _observeToolRan = observeToolRan;
            }

            public Exception ThrowAfterToolCall { get; set; }
            public bool ThrowImmediately { get; set; }
            public bool ThrowOnSecondStreamBeforeContent { get; set; }
            public bool SuppressFirstTail { get; set; }
            public bool EmitUsage { get; set; }
            public string FirstVisibleText { get; set; }
            public string ToolName { get; set; } = "world_tool";
            public List<MEAI.ChatMessage> SecondCallMessages { get; private set; }
            public bool? ObservedToolExecutedBeforeStreamEnd { get; private set; }
            public int StreamCalls { get; private set; }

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
                if (StreamCalls == 1)
                {
                    if (ThrowImmediately) throw new InvalidOperationException(message: "boom before any tool call");

                    List<MEAI.AIContent> contents = new()
                    {
                        new MEAI.FunctionCallContent(
                            callId: "call-1", name: ToolName, arguments: new Dictionary<string, object>())
                    };
                    if (!string.IsNullOrEmpty(value: FirstVisibleText))
                        contents.Add(item: new MEAI.TextContent(text: FirstVisibleText));

                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, contents: contents);
                    await Task.Yield();

                    // Runs when the consumer requests the NEXT update - by then MeaiLlmClient
                    // has already executed the call above via ExecuteStreamedAsync.
                    ObservedToolExecutedBeforeStreamEnd = _observeToolRan?.Invoke();
                    if (ThrowAfterToolCall != null) throw ThrowAfterToolCall;

                    if (EmitUsage) yield return UsageUpdate(input: 2, output: 3, total: 5);

                    if (!SuppressFirstTail)
                        yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "tail");
                }
                else
                {
                    SecondCallMessages = chatMessages.ToList();
                    if (ThrowOnSecondStreamBeforeContent)
                        throw new InvalidOperationException(message: "second roundtrip failed");

                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "Done.");
                    if (EmitUsage) yield return UsageUpdate(input: 7, output: 11, total: 18);

                    await Task.Yield();
                }
            }

            private static MEAI.ChatResponseUpdate UsageUpdate(int input, int output, int total)
            {
                return new MEAI.ChatResponseUpdate(
                    role: MEAI.ChatRole.Assistant,
                    contents: new List<MEAI.AIContent>
                    {
                        new MEAI.UsageContent(details: new MEAI.UsageDetails
                        {
                            InputTokenCount = input,
                            OutputTokenCount = output,
                            TotalTokenCount = total
                        })
                    });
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
        /// Two tools that prove observable overlap: each call increments a shared concurrency
        /// counter, then holds its slot (Task.Delay-based) until BOTH calls have started. Under
        /// parallel scheduling the max observed concurrency reaches 2; under a sequential
        /// regression the first call only stops waiting via the bounded timeout and the counter
        /// never exceeds 1.
        /// </summary>
        private sealed class OverlappingToolPair
        {
            private readonly TaskCompletionSource<bool> _bothStarted =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);

            private int _startedCount;
            private int _running;
            private int _maxObservedConcurrency;

            public OverlappingToolPair()
            {
                // Asymmetric tails: the FIRST call (alpha) finishes LAST, so the call-order
                // assertion on the tool-role message genuinely distinguishes call order from
                // completion order.
                ToolAlpha = new OverlappingTool(name: "tool_alpha", pair: this, extraHoldMs: 150);
                ToolBeta = new OverlappingTool(name: "tool_beta", pair: this, extraHoldMs: 1);
            }

            public OverlappingTool ToolAlpha { get; }
            public OverlappingTool ToolBeta { get; }
            public int MaxObservedConcurrency => Volatile.Read(location: ref _maxObservedConcurrency);

            private async Task<string> RunAsync(int extraHoldMs, CancellationToken cancellationToken)
            {
                int running = Interlocked.Increment(location: ref _running);
                InterlockedMax(location: ref _maxObservedConcurrency, value: running);
                if (Interlocked.Increment(location: ref _startedCount) == 2) _bothStarted.TrySetResult(result: true);

                // Deterministic overlap window: hold this slot until the other call starts too.
                // Bounded so a sequential regression fails the concurrency assertion (~2s) instead
                // of deadlocking the test run.
                await Task.WhenAny(_bothStarted.Task,
                    Task.Delay(millisecondsDelay: 2000, cancellationToken: cancellationToken));
                await Task.Delay(millisecondsDelay: extraHoldMs, cancellationToken: cancellationToken);
                Interlocked.Decrement(location: ref _running);
                return "{\"Success\":true}";
            }

            private static void InterlockedMax(ref int location, int value)
            {
                int current = Volatile.Read(location: ref location);
                while (value > current)
                {
                    int previous =
                        Interlocked.CompareExchange(location1: ref location, value: value, comparand: current);
                    if (previous == current) break;

                    current = previous;
                }
            }

            public sealed class OverlappingTool : ILlmTool, IAIFunctionLlmTool
            {
                private readonly OverlappingToolPair _pair;
                private readonly int _extraHoldMs;

                public OverlappingTool(string name, OverlappingToolPair pair, int extraHoldMs)
                {
                    Name = name;
                    _pair = pair;
                    _extraHoldMs = extraHoldMs;
                }

                public string Name { get; }
                public string Description => "overlap probe tool";
                public string ParametersSchema => "{}";
                public bool AllowDuplicates => true;

                public MEAI.AIFunction CreateAIFunction()
                {
                    Func<CancellationToken, Task<string>> func = ct =>
                        _pair.RunAsync(extraHoldMs: _extraHoldMs, cancellationToken: ct);
                    return MEAI.AIFunctionFactory.Create(method: func,
                        options: new MEAI.AIFunctionFactoryOptions { Name = Name, Description = Description });
                }
            }
        }

        /// <summary>
        /// Inner client for the parallel streamed path: the first stream yields TWO native
        /// FunctionCallContent updates (distinct tools, distinct call ids) and ends; the second
        /// stream (tool-result roundtrip) snapshots the request messages - so the test can
        /// inspect the tool-role protocol message - and yields plain text.
        /// </summary>
        private sealed class TwoNativeToolCallsScripted : MEAI.IChatClient
        {
            private int _streamCalls;

            public List<MEAI.ChatMessage> SecondCallMessages { get; private set; }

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
                _streamCalls++;
                if (_streamCalls == 1)
                {
                    yield return new MEAI.ChatResponseUpdate(
                        role: MEAI.ChatRole.Assistant,
                        contents: new List<MEAI.AIContent>
                        {
                            new MEAI.FunctionCallContent(
                                callId: "call-alpha", name: "tool_alpha", arguments: new Dictionary<string, object>())
                        });
                    await Task.Yield();
                    yield return new MEAI.ChatResponseUpdate(
                        role: MEAI.ChatRole.Assistant,
                        contents: new List<MEAI.AIContent>
                        {
                            new MEAI.FunctionCallContent(
                                callId: "call-beta", name: "tool_beta", arguments: new Dictionary<string, object>())
                        });
                    await Task.Yield();
                }
                else
                {
                    // Snapshot: the streaming loop keeps mutating the same message list.
                    SecondCallMessages = chatMessages.ToList();
                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "Done.");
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

        private sealed class StreamingScripted : MEAI.IChatClient
        {
            private readonly Queue<string[]> _scripts;

            public StreamingScripted(params string[][] scripts)
            {
                _scripts = new Queue<string[]>(collection: scripts);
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
                if (_scripts.Count == 0) yield break;

                foreach (string text in _scripts.Dequeue())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: text);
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

        /// <summary>
        /// Streaming inner client that records every request and answers round N with the contents the script
        /// returns for N; an empty array streams nothing at all.
        /// </summary>
        private sealed class RecordingRoundsScripted : MEAI.IChatClient
        {
            private readonly Func<int, MEAI.AIContent[]> _round;

            public RecordingRoundsScripted(Func<int, MEAI.AIContent[]> round)
            {
                _round = round;
            }

            public List<List<MEAI.ChatMessage>> Requests { get; } = new();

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
                Requests.Add(item: chatMessages.ToList());
                MEAI.AIContent[] contents = _round(arg: Requests.Count);
                await Task.Yield();
                if (contents.Length > 0)
                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant,
                        contents: contents.ToList());
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class RecordingLogger : IGameLogger
        {
            public readonly List<string> Warnings = new();

            public void LogDebug(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Warnings.Add(item: message);
            }

            public void LogError(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }
        }

        private sealed class StubSettings : ICoreAISettings
        {
            public int MaxToolCallRoundtripsValue { get; set; } = 20;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.1f;
            public int ContextWindowTokens => 4096;
            public int MaxLuaRepairRetries => 3;
            public int MaxToolCallRetries => 3;
            public int MaxToolCallRoundtrips => MaxToolCallRoundtripsValue;
            public bool AllowDuplicateToolCalls => true;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxLlmRequestRetries => 1;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => true;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming => true;

            /// <summary>
            /// Mirrors the ToolExecutionPolicyEditModeTests stub: explicit override of the
            /// ICoreAISettings default-interface member (also 4) so tests can pin the mode.
            /// </summary>
            public int MaxParallelToolCalls { get; set; } = 4;
        }
    }
}
#endif
