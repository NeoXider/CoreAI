#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Audit;
using CoreAI.Infrastructure.Llm;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using ChatMessage = CoreAI.Ai.ChatMessage;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Guards for the core hot-path audit. Each test is written from the defect it pins:
    /// per-chunk heap traffic in the streaming timeout decorator and the orchestration queue, a
    /// terminal chunk dropped by the queue reader, skill bindings rebuilt on every call of a live
    /// catalog, an audit prompt hash that never covered the conversation, unbounded audit-context
    /// growth in hosts without the audit interceptor, a thrown exception per plain-text tool result,
    /// and digests recomputed for the same input on every memory-store call.
    /// </summary>
    public sealed class CoreHotPathAuditEditModeTests
    {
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

        // ------------------------------------------------------------------------------------
        // Streaming timeout decorator
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Budget for what a stage may add on top of the inner stream for one chunk that arrives
        /// asynchronously: two posted continuations (the inner source hands the stage its callback, the
        /// stage hands the resumed loop to the host context; each post is one small tuple).
        /// Measured on this harness (4000 chunks, .NET 8): the inner stream alone costs 184 B/chunk; the
        /// former timeout wait (AsTask + async helper + WhenAny) added 512 B/chunk and the former queue
        /// park (TaskCompletionSource + async take) added 289 B/chunk; the current code adds 128 and 96.
        /// </summary>
        private const int AllowedBytesPerChunkOverInner = 192;

        [Test]
        public void TimeoutDecorator_AsynchronousChunks_AddNoHeapTrafficPerChunk()
        {
#if UNITY_5_3_OR_NEWER
            Assert.Ignore(message: "Allocation accounting is asserted on the portable .NET leg of the suite.");
#else
            const int chunks = 4000;
            SingleThreadPump pump = new();

            long innerPerChunk = MeasureBytesPerChunk(
                pump, () => DrainAsync(new YieldingChunkClient { ChunkCount = chunks }), chunks);
            long decoratedPerChunk = MeasureBytesPerChunk(
                pump,
                () => DrainAsync(new TimeoutLlmClientDecorator(
                    new YieldingChunkClient { ChunkCount = chunks }, () => 30f, new NeverElapsingDelay())),
                chunks);

            TestContext.WriteLine(
                $"inner stream: {innerPerChunk} B/chunk; through TimeoutLlmClientDecorator: {decoratedPerChunk} B/chunk");
            Assert.LessOrEqual(
                decoratedPerChunk - innerPerChunk, AllowedBytesPerChunkOverInner,
                "The timeout decorator must not allocate per streamed chunk: every token a learner reads " +
                "goes through this wait, and on WebGL each object here is one more stop-the-world collection.");
#endif
        }

        /// <summary>
        /// The one-hop bias: when the deadline and a cooperative inner answer land in the same instant,
        /// the answer that already exists is delivered instead of a timeout. The pump makes the order
        /// deterministic: the signal wins the race, the move completes before the loop resumes.
        /// </summary>
        [Test]
        public void TimeoutDecorator_MoveFinishingRightAfterTheDeadline_IsDeliveredBeforeTheTimeout()
        {
            ManualMoveClient inner = new();
            PendingDelayMarshaler clock = new();
            TimeoutLlmClientDecorator sut = new(inner: inner, () => 60f, asyncMarshaler: clock);
            SingleThreadPump pump = new();
            SynchronizationContext previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: pump);
            try
            {
                IAsyncEnumerator<LlmStreamChunk> stream =
                    sut.CompleteStreamingAsync(request: Req()).GetAsyncEnumerator();
                Task<bool> first = stream.MoveNextAsync().AsTask();
                pump.DrainUntil(() => inner.PendingMoves == 1);
                Assert.IsFalse(condition: first.IsCompleted,
                    message: "the first move is pending, so the loop is parked on the race");

                clock.ReleaseAll();
                pump.DrainUntil(() => inner.Token.IsCancellationRequested);
                Assert.IsFalse(condition: first.IsCompleted,
                    message: "the deadline fired but the parked loop has not resumed yet");

                // The inner answers in the same instant the deadline fires: its move completes BEFORE the
                // loop gets to observe the lost race.
                inner.CompletePendingMove(hasNext: true, chunk: new LlmStreamChunk { Text = "late" });
                pump.DrainUntil(() => first.IsCompleted);

                Assert.IsTrue(condition: first.Result);
                Assert.AreEqual(expected: "late", actual: stream.Current.Text,
                    message: "an answer that already exists must win over reporting a timeout");

                Task<bool> second = stream.MoveNextAsync().AsTask();
                pump.DrainUntil(() => second.IsCompleted);
                Assert.IsTrue(condition: second.Result);
                Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: stream.Current.ErrorCode,
                    message: "with the deadline already passed, the next stall is the library timeout");

                Task<bool> third = stream.MoveNextAsync().AsTask();
                pump.DrainUntil(() => third.IsCompleted);
                Assert.IsFalse(condition: third.Result);

                Task disposal = stream.DisposeAsync().AsTask();
                pump.DrainUntil(() => disposal.IsCompleted);
                Assert.AreEqual(expected: 0, actual: inner.DisposeCount,
                    message: "an abandoned move keeps the inner enumerator undisposed");
                inner.CompletePendingMove(hasNext: false, chunk: null);
                pump.DrainUntil(() => inner.DisposeCount == 1);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(syncContext: previous);
            }
        }

        // ------------------------------------------------------------------------------------
        // Orchestration queue
        // ------------------------------------------------------------------------------------

        [Test]
        public void QueuedOrchestrator_ParkedReader_AddsNoHeapTrafficPerChunk()
        {
#if UNITY_5_3_OR_NEWER
            Assert.Ignore(message: "Allocation accounting is asserted on the portable .NET leg of the suite.");
#else
            const int chunks = 4000;
            SingleThreadPump pump = new();
            YieldingOrchestrator inner = new() { ChunkCount = chunks };
            using QueuedAiOrchestrator queue = new(inner, new AiOrchestrationQueueOptions { MaxConcurrent = 1 });

            long innerPerChunk = MeasureBytesPerChunk(pump, () => DrainAsync(inner), chunks);
            long queuedPerChunk = MeasureBytesPerChunk(pump, () => DrainAsync(queue), chunks);

            TestContext.WriteLine(
                $"inner orchestrator: {innerPerChunk} B/chunk; through QueuedAiOrchestrator: {queuedPerChunk} B/chunk");
            Assert.LessOrEqual(
                queuedPerChunk - innerPerChunk, AllowedBytesPerChunkOverInner,
                "Parking the reader between chunks must not allocate: the reader drains faster than the " +
                "model speaks, so nearly every chunk parks it.");
#endif
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void QueueWriter_AvailableCapacity_AllocatesNothingPerChunk(bool cancellable)
        {
#if UNITY_5_3_OR_NEWER
            Assert.Ignore(message: "Allocation accounting is asserted on the portable .NET leg of the suite.");
#else
            const int chunks = 4000;
            QueuedAiOrchestrator.AsyncChunkQueue queue = new(1, 1024);
            LlmStreamChunk chunk = new() { Text = "t" };
            using CancellationTokenSource cancellation = new();
            CancellationToken token = cancellable ? cancellation.Token : CancellationToken.None;
            WriteAndTakeAvailableChunks(queue, chunk, token, chunks);
            WriteAndTakeAvailableChunks(queue, chunk, token, chunks);
            long before = GC.GetAllocatedBytesForCurrentThread();
            WriteAndTakeAvailableChunks(queue, chunk, token, chunks);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            TestContext.WriteLine($"Available-capacity writes: {allocated} B for {chunks} chunks; cancellable={cancellable}.");
            Assert.AreEqual(0L, allocated,
                "A producer with available capacity must not allocate cancellation closures before its synchronous return.");
#endif
        }

        private static void WriteAndTakeAvailableChunks(QueuedAiOrchestrator.AsyncChunkQueue queue,
            LlmStreamChunk chunk, CancellationToken token, int chunks)
        {
            for (int index = 0; index < chunks; index++)
            {
                ValueTask write = queue.WriteAsync(chunk: chunk, cancellationToken: token);
                if (!write.IsCompletedSuccessfully)
                    throw new InvalidOperationException(
                        message: "A write to an empty queue with capacity must complete synchronously.");
                write.GetAwaiter().GetResult();
                if (!queue.TryTake(chunk: out LlmStreamChunk taken) || !ReferenceEquals(objA: chunk, objB: taken))
                    throw new InvalidOperationException(
                        message: "Each available-capacity write must deliver its original chunk.");
            }
        }

        /// <summary>
        /// The reader used to check "queue empty" and then "completed" as two separate reads: a producer
        /// writing its terminal chunk and completing between them made the reader stop with the chunk
        /// still queued. The scripted source reproduces exactly that interleaving - the write and the
        /// completion land while the reader is between its two looks - so the outcome does not depend on
        /// thread scheduling: the terminal chunk must still be delivered, and without a park.
        /// </summary>
        [Test]
        public async Task QueueReader_CompletionObservedRightAfterAnEmptyLook_StillDeliversTheLastChunk()
        {
            ScriptedChunkSource source = new();

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in QueuedAiOrchestrator.ReadStreamingQueue(queue: source))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count,
                message: "the terminal chunk written just before completion was dropped by the queue reader");
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: 0, actual: source.Parks,
                message: "once completion is observed the reader must not park");
        }

        // ------------------------------------------------------------------------------------
        // Skills on a live catalog
        // ------------------------------------------------------------------------------------

        [Test]
        public void CallSkillTool_LiveCatalog_BuildsToolBindingsOncePerCatalogVersion()
        {
            CountingTool tool = new(name: "count_me");
            MutableSkillCatalog catalog = new();
            catalog.AddOrReplace(skill: new SkillSet(name: "Counting", description: "counts", tool));
            ILlmTool callSkillTool = CallSkillToolLlmTool.Create(skills: catalog);
            int afterConstruction = tool.FunctionsCreated;

            ISkillSetMetaLlmTool meta = (ISkillSetMetaLlmTool)callSkillTool;
            IResolvedLlmToolCallProvider provider = (IResolvedLlmToolCallProvider)callSkillTool;
            for (int i = 0; i < 25; i++)
            {
                Assert.IsTrue(condition: meta.ContainsSkillTool(toolName: "count_me"));
                Assert.IsTrue(
                    condition: provider.TryResolveInvocation(
                        arguments: Args(toolName: "count_me", argumentsJson: "{\"input\":\"x\"}"), invocation: out _,
                        error: out string error),
                    message: error);
            }

            Assert.AreEqual(expected: afterConstruction + 1, actual: tool.FunctionsCreated,
                message: "the live tool map is built once and reused while the catalog version stands still; it used " +
                         "to be rebuilt - every skill tool's MEAI function re-created by reflection - on every call");

            catalog.AddOrReplace(skill: new SkillSet(name: "Other", description: "other",
                new CountingTool(name: "other_tool")));
            Assert.IsTrue(condition: meta.ContainsSkillTool(toolName: "other_tool"),
                message: "a catalog change is visible on the next call");
            int afterChange = tool.FunctionsCreated;
            for (int i = 0; i < 25; i++) Assert.IsTrue(condition: meta.ContainsSkillTool(toolName: "count_me"));

            Assert.AreEqual(expected: afterChange, actual: tool.FunctionsCreated,
                message: "no rebuild without a catalog change");
        }

        [Test]
        public void ReadSkill_LiveCatalog_IndexesOncePerCatalogVersion_AndCachesItsSchema()
        {
            CountingTool tool = new(name: "count_me");
            MutableSkillCatalog catalog = new();
            catalog.AddOrReplace(skill: new SkillSet(name: "Counting", description: "counts", tool));
            ILlmTool readSkill = ReadSkillLlmTool.Create(skills: catalog);
            int afterConstruction = tool.FunctionsCreated;

            ISkillSetMetaLlmTool meta = (ISkillSetMetaLlmTool)readSkill;
            for (int i = 0; i < 25; i++) Assert.IsTrue(condition: meta.ContainsSkillTool(toolName: "count_me"));

            Assert.AreEqual(expected: afterConstruction + 1, actual: tool.FunctionsCreated,
                message: "the live skill index is built once per catalog version");

            string schema = readSkill.ParametersSchema;
            Assert.AreSame(expected: schema, actual: readSkill.ParametersSchema,
                message:
                "read_skill's schema is derived by reflection from a fixed delegate; it is read several times " +
                "per request and must be computed once");
            StringAssert.Contains(expected: "skill_name", actual: schema);
        }

        [Test]
        public async Task ResolvedSkillCall_KeepsItsParsedArguments_ForSignatureAndInvocation()
        {
            RecordingJsonTool tool = new(name: "echo_json");
            MutableSkillCatalog catalog = new();
            catalog.AddOrReplace(skill: new SkillSet(name: "Echo", description: "echoes", tool));
            IResolvedLlmToolCallProvider provider =
                (IResolvedLlmToolCallProvider)CallSkillToolLlmTool.Create(skills: catalog);
            const string json = "{ \"b\" : [1, 2], \"a\": {\"k\": \"v\"}, \"n\": 3, \"s\": \"text\" }";

            Assert.IsTrue(condition: provider.TryResolveInvocation(
                arguments: Args(toolName: "echo_json", argumentsJson: json),
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);

            IDictionary<string, object> arguments = invocation.Arguments;
            Assert.AreEqual(expected: "[1,2]", actual: arguments[key: "b"],
                message: "nested tokens normalize to compact JSON strings");
            Assert.AreEqual(expected: "{\"k\":\"v\"}", actual: arguments[key: "a"]);
            Assert.AreEqual(expected: 3L, actual: arguments[key: "n"]);
            Assert.AreEqual(expected: "text", actual: arguments[key: "s"]);
            CollectionAssert.AreEquivalent(expected: arguments.Keys, actual: invocation.Arguments.Keys,
                message: "the argument view can be taken more than once");

            await invocation.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: JObject.Parse(json: json).ToString(formatting: Formatting.None),
                actual: tool.LastArgumentsJson,
                message: "a JSON-invocable tool still receives the compact form of exactly what the model sent");
        }

        [Test]
        public void MutableSkillCatalog_VersionMovesOnlyWhenTheCatalogChanges()
        {
            MutableSkillCatalog catalog = new();
            Assert.AreEqual(expected: 0, actual: catalog.Version);

            catalog.AddOrReplace(skill: null);
            Assert.AreEqual(expected: 0, actual: catalog.Version, message: "a rejected add is not a change");

            catalog.AddOrReplace(skill: new SkillSet(name: "A", description: "a"));
            Assert.AreEqual(expected: 1, actual: catalog.Version);

            catalog.AddOrReplace(skill: new SkillSet(name: "a", description: "replaced"));
            Assert.AreEqual(expected: 2, actual: catalog.Version,
                message: "replacing under the same (case-insensitive) name is a change");

            Assert.IsFalse(condition: catalog.Remove(name: "missing"));
            Assert.AreEqual(expected: 2, actual: catalog.Version, message: "removing nothing is not a change");

            Assert.IsTrue(condition: catalog.Remove(name: "A"));
            Assert.AreEqual(expected: 3, actual: catalog.Version);
        }

        // ------------------------------------------------------------------------------------
        // Audit prompt hash and audit context
        // ------------------------------------------------------------------------------------

        private static IEnumerable<TestCaseData> PartsCases()
        {
            yield return
                new TestCaseData(args: new object[] { new[] { "hello", "\n", "world" } }).SetName(
                    name: "Parts_PlainAscii");
            yield return new TestCaseData(args: new object[] { new[] { "система: учитель", "\n", "ученик: привет" } })
                .SetName(name: "Parts_Cyrillic");
            yield return new TestCaseData(args: new object[] { new[] { "a\uD83D", "\uDE00b" } })
                .SetName(name: "Parts_SurrogatePairSplitAcrossParts");
            yield return new TestCaseData(args: new object[] { new[] { new string(c: 'x', count: 1023) + "😀y" } })
                .SetName(name: "Parts_SurrogatePairStraddlingTheEncodingChunk");
            yield return new TestCaseData(args: new object[] { new[] { "tail\uD83D" } }).SetName(
                name: "Parts_LoneHighSurrogateAtEnd");
            yield return new TestCaseData(args: new object[] { new[] { "\uDE00head", "x" } }).SetName(
                name: "Parts_LoneLowSurrogateAtStart");
            yield return new TestCaseData(args: new object[] { new[] { null, "", "only", null } }).SetName(
                name: "Parts_NullAndEmptyParts");
            yield return new TestCaseData(args: new object[]
                    { new[] { new string(c: 'я', count: 5000), "\n", new string(c: 'z', count: 3000) } })
                .SetName(name: "Parts_MultiChunkParts");
        }

        [TestCaseSource(sourceName: nameof(PartsCases))]
        public void AuditHash_ComputeParts_MatchesTheDigestOfTheJoinedString(string[] parts)
        {
            string joined = string.Concat(values: parts);
            Assert.AreEqual(expected: AuditHash.Compute(input: joined), actual: AuditHash.ComputeParts(parts: parts),
                message: "hashing part by part must give the digest of the joined string, including surrogate pairs " +
                         "split across parts or encoding chunks");
        }

        [Test]
        public void AuditHash_ComputeParts_EmptyInput_MatchesTheSingleStringForm()
        {
            Assert.AreEqual(expected: "", actual: AuditHash.ComputeParts(parts: null));
            Assert.AreEqual(expected: "", actual: AuditHash.ComputeParts(parts: new[] { "", null }));
        }

        [Test]
        public void PromptHash_CoversTheConversationHistory()
        {
            List<Microsoft.Extensions.AI.ChatMessage> history = new()
            {
                new Microsoft.Extensions.AI.ChatMessage(role: ChatRole.User, content: "first question"),
                new Microsoft.Extensions.AI.ChatMessage(role: ChatRole.Assistant, content: "first answer")
            };
            string hash = AiOrchestrator.ComputePromptHash(system: "system", user: "user", chatHistory: history);

            Assert.AreEqual(
                expected: AuditHash.Compute(input: "system\nuser\nfirst question\nfirst answer"), actual: hash,
                message: "the fingerprint is system, user and every history message, newline-separated");

            history[index: 1] =
                new Microsoft.Extensions.AI.ChatMessage(role: ChatRole.Assistant, content: "a different answer");
            Assert.AreNotEqual(expected: hash,
                actual: AiOrchestrator.ComputePromptHash(system: "system", user: "user", chatHistory: history),
                message: "a different conversation must produce a different prompt hash - it used to hash the " +
                         "history list's type name, so every turn with the same system and user text collided");

            Assert.AreEqual(expected: AuditHash.Compute(input: "system\nuser\n"),
                actual: AiOrchestrator.ComputePromptHash(system: "system", user: "user", chatHistory: null),
                message: "no history contributes nothing");
        }

        [Test]
        public void AuditContext_WithoutCleanup_StaysBounded()
        {
            string prefix = "hot-path-audit-" + Guid.NewGuid().ToString(format: "N") + "-";
            int total = AuditContext.MaxTrackedTraces * 3;
            for (int i = 0; i < total; i++) AuditContext.SetPromptHash(traceId: prefix + i, promptHash: "hash-" + i);

            Assert.LessOrEqual(arg1: AuditContext.TrackedTraceCount, arg2: AuditContext.MaxTrackedTraces,
                message: "hosts without the audit interceptor never call Cleanup; retention must not grow with the " +
                         "number of requests");
            Assert.AreEqual(expected: "hash-" + (total - 1),
                actual: AuditContext.GetPromptHash(traceId: prefix + (total - 1)),
                message: "the newest trace is the one still in flight and must survive");
            Assert.AreEqual(expected: "", actual: AuditContext.GetPromptHash(traceId: prefix + 0),
                message: "the oldest trace is the one dropped");
        }

        // ------------------------------------------------------------------------------------
        // Tool trace message extraction
        // ------------------------------------------------------------------------------------

        [Test]
        public void ExtractToolTraceMessage_PlainTextResult_DoesNotThrowInternally()
        {
            int thrown = 0;
            EventHandler<FirstChanceExceptionEventArgs> counter = (_, _) => Interlocked.Increment(location: ref thrown);
            AppDomain.CurrentDomain.FirstChanceException += counter;
            string plain;
            string bracketed;
            try
            {
                plain = AiOrchestrator.ExtractToolTraceMessage(detail: "card shown, waiting for the student");
                bracketed = AiOrchestrator.ExtractToolTraceMessage(detail: "[1, 2, 3]");
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= counter;
            }

            Assert.AreEqual(expected: "card shown, waiting for the student", actual: plain);
            Assert.AreEqual(expected: "[1, 2, 3]", actual: bracketed);
            Assert.AreEqual(expected: 0, actual: thrown,
                message: "a plain-text tool result is the common case and must not cost a thrown-and-caught exception");

            Assert.AreEqual(expected: "boom",
                actual: AiOrchestrator.ExtractToolTraceMessage(detail: "  {\"success\":false,\"message\":\"boom\"}  "));
            Assert.AreEqual(expected: "bad",
                actual: AiOrchestrator.ExtractToolTraceMessage(detail: "{\"Error\":\"bad\"}"));
            Assert.AreEqual(expected: "{\"other\":1}",
                actual: AiOrchestrator.ExtractToolTraceMessage(detail: "{\"other\":1}"),
                message: "an object without a message field falls through to the raw text exactly as before");
        }

        // ------------------------------------------------------------------------------------
        // Logging decorator prompt budget
        // ------------------------------------------------------------------------------------

        [Test]
        public void LoggingDecorator_ToolsWordCount_MatchesTheJoinedCatalogItReplaced()
        {
            List<ILlmTool> tools = new()
            {
                new FakeTool(name: "spawn_quiz", description: "Show a quiz\tcard to the\nstudent",
                    schema: "{\"type\":\"object\", \"properties\": {}}"),
                new FakeTool(name: "nameonly", description: null, schema: null),
                new FakeTool(name: "  spaced  ", description: "   ", schema: " {} "),
                null,
                new FakeTool(name: "wait", description: "Pause for N seconds", schema: "{\"type\":\"object\"}")
            };

            StringBuilder blob = new();
            foreach (ILlmTool t in tools)
            {
                if (t == null) continue;

                blob.Append(value: t.Name).Append(value: ' ').Append(value: t.Description).Append(value: ' ')
                    .Append(value: t.ParametersSchema)
                    .Append(value: ' ');
            }

            Assert.AreEqual(expected: LoggingLlmClientDecorator.CountWords(text: blob.ToString()),
                actual: LoggingLlmClientDecorator.CountToolsCatalogWords(tools: tools),
                message: "counting per field must equal counting the space-joined catalog it replaced");
            Assert.AreEqual(expected: 0, actual: LoggingLlmClientDecorator.CountToolsCatalogWords(tools: null));
        }

        // ------------------------------------------------------------------------------------
        // Memoized digests
        // ------------------------------------------------------------------------------------

        [Test]
        public void ScopedMemoryKey_IsMemoized_AndStillTheExactDigest()
        {
            AgentMemoryScope scope = new(tenantId: "tenant", userId: "user", sessionId: "session", topicId: "topic");
            string first = AgentMemoryScopeKey.Resolve(scope: scope, roleId: "Teacher");
            string second = AgentMemoryScopeKey.Resolve(scope: scope, roleId: "Teacher");

            Assert.AreSame(expected: first, actual: second,
                message: "the same tuple must not be hashed again on every store call");
            Assert.AreEqual(
                expected: AgentMemoryScopeKey.ScopedKeyPrefix +
                          Sha256Hex(value: "6:tenant;4:user;7:session;5:topic;7:Teacher;"),
                actual: first, message: "memoization must not change the persisted key encoding");
        }

        [Test]
        public void FoldMarker_SharedHasherOverload_MatchesThePublicDigest()
        {
            ChatMessage message = new(role: "assistant", content: "  the answer is 42\n");
            string expected = Sha256Hex(value: "assistant\nthe answer is 42").Substring(startIndex: 0, length: 12);
            using SHA256 sha = SHA256.Create();

            Assert.AreEqual(expected: expected, actual: ConversationFoldMarker.HashMessage(message: message));
            Assert.AreEqual(expected: expected, actual: ConversationFoldMarker.HashMessage(sha: sha, message: message));
            Assert.AreEqual(expected: expected, actual: ConversationFoldMarker.HashMessage(sha: sha, message: message),
                message: "the hasher is reusable");
        }

        [Test]
        public void CanonicalSchema_IsMemoized_AndStillKeySorted()
        {
            const string schema = "{\"b\":1,\"a\":{\"d\":2,\"c\":3}}";
            string first = AiToolContractPromptFormatter.CanonicalizeSchemaOrRaw(schema: schema);
            string second = AiToolContractPromptFormatter.CanonicalizeSchemaOrRaw(schema: schema);

            Assert.AreEqual(expected: "{\"a\":{\"c\":3,\"d\":2},\"b\":1}", actual: first);
            Assert.AreSame(expected: first, actual: second,
                message: "the same schema text must not be parsed again on every request");
            Assert.AreEqual(expected: "not json",
                actual: AiToolContractPromptFormatter.CanonicalizeSchemaOrRaw(schema: "not json"));
        }

        [Test]
        public void JsonParams_EscapesNamesAndDescriptions()
        {
            string schema = new SchemaTool().ParametersSchema;
            JObject parsed = JObject.Parse(json: schema);
            JToken property = parsed["properties"]?["a\"b\\c"];

            Assert.IsNotNull(anObject: property);
            Assert.AreEqual(expected: "line\nquote \" and slash \\",
                actual: (string)property?["description"]);
        }

        // ------------------------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------------------------

        private static LlmCompletionRequest Req()
        {
            return new LlmCompletionRequest { AgentRoleId = "Test", UserPayload = "hi" };
        }

        private static Dictionary<string, object> Args(string toolName, string argumentsJson)
        {
            return new Dictionary<string, object>
            {
                [key: "tool_name"] = toolName,
                [key: "arguments_json"] = argumentsJson
            };
        }

        private static string Sha256Hex(string value)
        {
            using SHA256 sha = SHA256.Create();
            byte[] digest = sha.ComputeHash(buffer: Encoding.UTF8.GetBytes(s: value));
            StringBuilder sb = new(capacity: digest.Length * 2);
            foreach (byte b in digest) sb.Append(value: b.ToString(format: "x2"));

            return sb.ToString();
        }

        private static async Task<int> DrainAsync(ILlmClient client)
        {
            int count = 0;
            await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: Req())) count++;

            return count;
        }

        private static async Task<int> DrainAsync(IAiOrchestrationService orchestrator)
        {
            int count = 0;
            await foreach (LlmStreamChunk _ in orchestrator.RunStreamingAsync(task: new AiTaskRequest())) count++;

            return count;
        }

        private static long MeasureBytesPerChunk(SingleThreadPump pump, Func<Task<int>> drain, int chunks)
        {
            // Two warm-up passes settle JIT tiering and buffer growth; the third pass is the measurement.
            pump.Run(body: drain);
            pump.Run(body: drain);
            long before = GC.GetAllocatedBytesForCurrentThread();
            int delivered = pump.Run(body: drain);
            long after = GC.GetAllocatedBytesForCurrentThread();
            Assert.GreaterOrEqual(arg1: delivered, arg2: chunks, message: "every chunk must be delivered");
            return (after - before) / chunks;
        }

        /// <summary>
        /// Runs asynchronous work entirely on the calling thread by acting as its SynchronizationContext:
        /// every posted continuation is executed here, in order, so a per-thread allocation counter sees the
        /// whole pipeline and interleavings are deterministic - the same single-threaded shape a WebGL
        /// player has.
        /// </summary>
        private sealed class SingleThreadPump : SynchronizationContext
        {
            private readonly Queue<(SendOrPostCallback Callback, object State)> _queue = new(capacity: 1024);
            private readonly object _gate = new();

            public override void Post(SendOrPostCallback d, object state)
            {
                lock (_gate)
                {
                    _queue.Enqueue(item: (d, state));
                }
            }

            public override void Send(SendOrPostCallback d, object state)
            {
                d(state: state);
            }

            public T Run<T>(Func<Task<T>> body)
            {
                SynchronizationContext previous = Current;
                SetSynchronizationContext(syncContext: this);
                try
                {
                    Task<T> task = body();
                    DrainUntil(() => task.IsCompleted);
                    return task.GetAwaiter().GetResult();
                }
                finally
                {
                    SetSynchronizationContext(syncContext: previous);
                }
            }

            public void DrainUntil(Func<bool> condition)
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(value: 20);
                while (!condition())
                    if (!TryRunOne())
                    {
                        if (DateTime.UtcNow > deadline)
                            Assert.Fail(message: "The pumped work did not reach the expected state within 20 s.");

                        Thread.Yield();
                    }
            }

            private bool TryRunOne()
            {
                (SendOrPostCallback Callback, object State) item;
                lock (_gate)
                {
                    if (_queue.Count == 0) return false;

                    item = _queue.Dequeue();
                }

                item.Callback(state: item.State);
                return true;
            }
        }

        /// <summary>Delay that never elapses on its own: the deadline is armed but never reached.</summary>
        private sealed class NeverElapsingDelay : ILlmAsyncMarshaler
        {
            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                TaskCompletionSource<bool> tcs =
                    new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken: cancellationToken));
                return tcs.Task;
            }
        }

        /// <summary>Delay that elapses only when the test says so.</summary>
        private sealed class PendingDelayMarshaler : ILlmAsyncMarshaler
        {
            private readonly List<TaskCompletionSource<bool>> _pending = new();

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                TaskCompletionSource<bool> tcs = new();
                cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken: cancellationToken));
                lock (_pending)
                {
                    _pending.Add(item: tcs);
                }

                return tcs.Task;
            }

            public void ReleaseAll()
            {
                lock (_pending)
                {
                    foreach (TaskCompletionSource<bool> tcs in _pending) tcs.TrySetResult(result: true);
                }
            }
        }

        /// <summary>Every chunk arrives asynchronously (one yield), as chunks do on a real network stream.</summary>
        private sealed class YieldingChunkClient : ILlmClient
        {
            public int ChunkCount;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                for (int i = 0; i < ChunkCount; i++)
                {
                    await Task.Yield();
                    yield return new LlmStreamChunk { Text = "t" };
                }

                yield return new LlmStreamChunk { IsDone = true };
            }
        }

        /// <summary>Stream whose moves complete only when the test completes them; ignores its token.</summary>
        private sealed class ManualMoveClient : ILlmClient, IAsyncEnumerable<LlmStreamChunk>,
            IAsyncEnumerator<LlmStreamChunk>
        {
            private TaskCompletionSource<bool> _move;
            public CancellationToken Token;
            public int PendingMoves;
            public int DisposeCount;

            public LlmStreamChunk Current { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(message: "streaming-only stub");
            }

            public IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                Token = cancellationToken;
                return this;
            }

            public IAsyncEnumerator<LlmStreamChunk> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            {
                return this;
            }

            public ValueTask<bool> MoveNextAsync()
            {
                _move = new TaskCompletionSource<bool>();
                PendingMoves++;
                return new ValueTask<bool>(task: _move.Task);
            }

            public void CompletePendingMove(bool hasNext, LlmStreamChunk chunk)
            {
                Current = chunk;
                _move.TrySetResult(result: hasNext);
            }

            public ValueTask DisposeAsync()
            {
                DisposeCount++;
                return default;
            }
        }

        private sealed class YieldingOrchestrator : IAiOrchestrationService
        {
            public int ChunkCount;

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: "done");
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                for (int i = 0; i < ChunkCount; i++)
                {
                    await Task.Yield();
                    yield return new LlmStreamChunk { Text = "t" };
                }

                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        /// <summary>
        /// Queue source scripted for the lost-terminal-chunk interleaving: the first look finds nothing;
        /// the producer's write and completion happen while the reader consults the completion flag.
        /// </summary>
        private sealed class ScriptedChunkSource : QueuedAiOrchestrator.IStreamingChunkSource
        {
            private readonly Queue<LlmStreamChunk> _items = new();
            private bool _completed;
            private bool _producerRan;
            public int Parks;

            public bool IsCompleted
            {
                get
                {
                    if (!_producerRan)
                    {
                        _producerRan = true;
                        _items.Enqueue(item: new LlmStreamChunk { IsDone = true, Text = "done" });
                        _completed = true;
                    }

                    return _completed;
                }
            }

            public bool TryTake(out LlmStreamChunk chunk)
            {
                if (_items.Count > 0)
                {
                    chunk = _items.Dequeue();
                    return true;
                }

                chunk = null;
                return false;
            }

            public ValueTask<bool> WaitForSignalAsync()
            {
                Parks++;
                return new ValueTask<bool>(result: true);
            }
        }

        private sealed class CountingTool : LlmToolBase, IAIFunctionLlmTool
        {
            private readonly string _name;
            public int FunctionsCreated;

            public CountingTool(string name)
            {
                _name = name;
            }

            public override string Name => _name;
            public override string Description => "Counts how many MEAI functions were created for it.";

            public AIFunction CreateAIFunction()
            {
                FunctionsCreated++;
                // WHY the named delegate instead of an inline lambda: Unity 6000.3 compiles this assembly
                // with an older C# language version, where a lambda has no natural type and cannot convert
                // to `Delegate`. The portable net8.0 harness accepts it, so this file compiled there and
                // failed only inside the editor — taking the WHOLE CoreAI.Core.Tests assembly with it,
                // including the MEAI version-floor guard this release is built around, and leaving an
                // EditMode run that looked green because those tests were never discovered. Every other
                // AIFunctionFactory.Create call site in the repository already states its delegate type.
                Func<string, string> body = input => "ok:" + input;
                return AIFunctionFactory.Create(
                    method: body,
                    options: new AIFunctionFactoryOptions { Name = _name, Description = Description });
            }
        }

        private sealed class RecordingJsonTool : LlmToolBase, IJsonInvocableLlmTool
        {
            private readonly string _name;
            public string LastArgumentsJson;

            public RecordingJsonTool(string name)
            {
                _name = name;
            }

            public override string Name => _name;
            public override string Description => "Records the JSON it is invoked with.";

            public Task<object> InvokeJsonAsync(string argumentsJson, CancellationToken cancellationToken = default)
            {
                LastArgumentsJson = argumentsJson;
                return Task.FromResult<object>(result: "ok");
            }
        }

        private sealed class SchemaTool : LlmToolBase
        {
            public override string Name => "schema";
            public override string Description => "Builds an escaped parameter schema.";

            public override string ParametersSchema => JsonParams(
                ("a\"b\\c", "string", true, "line\nquote \" and slash \\"));
        }

        private sealed class FakeTool : LlmToolBase
        {
            private readonly string _name;
            private readonly string _description;
            private readonly string _schema;

            public FakeTool(string name, string description, string schema)
            {
                _name = name;
                _description = description;
                _schema = schema;
            }

            public override string Name => _name;
            public override string Description => _description;
            public override string ParametersSchema => _schema;
        }
    }
}
#endif
