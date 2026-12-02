#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Audit;
using CoreAI.Authority;
using CoreAI.Config;
using CoreAI.Crafting;
using CoreAI.Infrastructure.Llm;
using CoreAI.Messaging;
using CoreAI.Session;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

// WHY: Microsoft.Extensions.AI also exports a ChatMessage type, so the agent-memory contract implemented
// by the stubs below must be pinned to the CoreAI one.
using ChatMessage = CoreAI.Ai.ChatMessage;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Regression tests for audited correctness findings in <c>CoreAI.Core</c>: a library timeout reported
    /// as user cancellation, a silently successful empty stream, role memory destroyed by a transient read
    /// failure, a tool timeout swallowed by <c>call_skill_tool</c>, <c>game_config</c> claiming success
    /// after a failed save, a forged audit-chain restart passing verification, a live trace list handed to
    /// concurrent readers, settings lost through <see cref="CoreAISettingsOptions"/>, and a case-sensitive
    /// JSON schema range gate.
    /// </summary>
    public sealed class CoreAuditFindingsEditModeTests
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

        // --- Finding 2: Timeout(Logging(inner)) must surface a library timeout as Timeout ---

        [Test]
        public async Task TimeoutOverLoggingDecorator_LibraryTimeout_SurfacesTimeoutNotCancelled()
        {
            StallingStreamingClient inner = new();
            LoggingLlmClientDecorator logging = new(inner: inner, logger: null);
            TimeoutLlmClientDecorator sut = new(inner: logging, () => 0.05f);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in sut.CompleteStreamingAsync(request: new LlmCompletionRequest()))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count, message: "Expected exactly one terminal chunk.");
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(
                expected: LlmErrorCode.Timeout, actual: chunks[index: 0].ErrorCode,
                message: "The logging decorator swallowed the OperationCanceledException and emitted ErrorCode.None, " +
                         "so the timeout decorator could not recognise its own linked-token timeout and the user " +
                         "saw 'cancelled' as if they had pressed Stop.");
        }

        [Test]
        public async Task LoggingDecorator_InnerStreamFault_TagsTheTerminalChunkWithATypedCode()
        {
            ThrowingStreamingClient inner = new(
                fault: new LlmClientException(message: "nope", errorCode: LlmErrorCode.BackendUnavailable));
            LoggingLlmClientDecorator sut = new(inner: inner, logger: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in sut.CompleteStreamingAsync(request: new LlmCompletionRequest()))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: chunks[index: 0].ErrorCode);
        }

        [Test]
        public async Task TimeoutOverLoggingDecorator_CallerStop_StaysCancelled()
        {
            StallingStreamingClient inner = new();
            LoggingLlmClientDecorator logging = new(inner: inner, logger: null);
            TimeoutLlmClientDecorator sut = new(inner: logging, () => 30f);

            using CancellationTokenSource caller = new();
            caller.CancelAfter(delay: TimeSpan.FromMilliseconds(value: 50));

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in sut.CompleteStreamingAsync(
                               request: new LlmCompletionRequest(), cancellationToken: caller.Token))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreEqual(
                expected: LlmErrorCode.Cancelled, actual: chunks[index: 0].ErrorCode,
                message: "A genuine caller stop must never be relabelled as a timeout.");
        }

        // --- Finding 3: an empty streamed turn is a failure, not a silent success ---

        [Test]
        public async Task Orchestrator_StreamWithNoContentAndNoError_ReportsEmptyResponse()
        {
            RecordingTraceSink traceSink = new();
            RecordingMetrics metrics = new();
            AiOrchestrator sut =
                BuildOrchestrator(llm: new SilentStreamingClient(), traceSink: traceSink, metrics: metrics);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in sut.RunStreamingAsync(task: new AiTaskRequest { Hint = "hi" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count,
                message: "Expected one terminal chunk describing the empty answer.");
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(
                expected: 1, actual: traceSink.Traces.Count,
                message: "An empty turn used to vanish from the trace sink entirely.");
            Assert.AreEqual(expected: "EmptyResponse", actual: traceSink.Traces[index: 0].Error);
            Assert.AreEqual(
                expected: 1, actual: metrics.Completions.Count);
            Assert.AreEqual(
                expected: AiLlmCompletionOutcome.ProviderFailure,
                actual: metrics.Completions[index: 0],
                message: "An empty answer was counted as a successful completion in the metrics.");
        }

        [Test]
        public async Task Orchestrator_StreamWithContent_StillCountsAsSuccess()
        {
            RecordingTraceSink traceSink = new();
            RecordingMetrics metrics = new();
            AiOrchestrator sut = BuildOrchestrator(llm: new TextStreamingClient(text: "hello"), traceSink: traceSink,
                metrics: metrics);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in sut.RunStreamingAsync(task: new AiTaskRequest { Hint = "hi" }))
                chunks.Add(item: chunk);

            Assert.IsTrue(condition: chunks.Exists(c => c.Text == "hello"));
            Assert.AreEqual(expected: 1, actual: metrics.Completions.Count);
            Assert.AreEqual(expected: AiLlmCompletionOutcome.Succeeded, actual: metrics.Completions[index: 0]);
        }

        [Test]
        public async Task Orchestrator_CompletionMetrics_CarryAdmittedActorIdentity()
        {
            RecordingMetrics metrics = new();
            LocalActorIdentityProvider admittedIdentity = new(
                actorId: "player-42",
                sessionId: "session-42",
                worldId: "",
                grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty);
            AiOrchestrator sut = BuildOrchestrator(
                llm: new TextStreamingClient(text: "hello"),
                traceSink: new RecordingTraceSink(),
                metrics: metrics,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "fallback-actor"));

            await sut.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.SmartChat,
                Hint = "hi",
                ActorContext = admittedIdentity.GetActorContext(roleId: BuiltInAgentRoleIds.SmartChat)
            });

            CollectionAssert.AreEqual(expected: new[] { "player-42" }, actual: metrics.ActorIds);
        }

        // --- Finding 4: a transient read failure must not wipe role memory ---

        [Test]
        public void MutateAsync_LoadFailure_AbortsWithoutSaving()
        {
            UnreadableMemoryStore store = new();

            AgentMemoryLoadException thrown = Assert.ThrowsAsync<AgentMemoryLoadException>(async () =>
                await store.MutateAsync(roleId: "creator", state =>
                {
                    state.Memory = "brand new";
                    return true;
                }));

            Assert.AreEqual(expected: "creator", actual: thrown.RoleId);
            Assert.AreEqual(
                expected: 0, actual: store.SaveCount,
                message: "A failed load used to start from an empty state and save it unconditionally, " +
                         "destroying the memory document and its whole version history.");
        }

        [Test]
        public async Task MutateAsync_MissingDocument_StillStartsFromAnEmptyState()
        {
            UnreadableMemoryStore store = new() { Status = AgentMemoryLoadStatus.NotFound };

            bool ran = await store.MutateAsync(roleId: "creator", state =>
            {
                state.Memory = "first fact";
                return true;
            });

            Assert.IsTrue(condition: ran);
            Assert.AreEqual(expected: 1, actual: store.SaveCount,
                message: "A first write must not be blocked by the load guard.");
            Assert.AreEqual(expected: "first fact", actual: store.Saved?.Memory);
        }

        [Test]
        public void ScopedDecorator_ForwardsLoadDiagnostics()
        {
            UnreadableMemoryStore inner = new();
            ScopedAgentMemoryStoreDecorator sut = new(inner: inner, scopeProvider: null);

            AgentMemoryLoadStatus status = sut.TryLoadDetailed(roleId: "creator", state: out AgentMemoryState state);

            Assert.AreEqual(expected: AgentMemoryLoadStatus.Failed, actual: status);
            Assert.IsNull(anObject: state);
        }

        // --- Finding 5: call_skill_tool must not swallow cancellation ---

        [Test]
        public void CallSkillTool_ToolCancellation_PropagatesInsteadOfBecomingAFailedResult()
        {
            SkillSet skill = new(name: "timing", description: "d", instructions: "i", new CancellingSkillTool());
            ILlmTool tool = CallSkillToolLlmTool.Create(skills: new List<SkillSet> { skill });
            AIFunction function = ((IAIFunctionLlmTool)tool).CreateAIFunction();

            AIFunctionArguments args = new()
            {
                [key: "tool_name"] = "slow_tool",
                [key: "arguments_json"] = "{}"
            };

            Assert.CatchAsync<OperationCanceledException>(
                async () => await function.InvokeAsync(arguments: args),
                message: "A per-tool timeout was collapsed into a plain {\"success\":false}, so ToolExecutionPolicy " +
                         "never ran its timeout path and grew the consecutive-error counter instead.");
        }

        // --- Finding 6: game_config update must not claim success on a failed save ---

        [Test]
        public async Task GameConfigUpdate_StoreRejectsTheWrite_ReportsFailure()
        {
            GameConfigPolicy policy = new();
            policy.SetKnownKeys(keys: new[] { "difficulty" });
            policy.GrantFullAccess(roleId: "creator");

            GameConfigTool sut = new(store: new NullGameConfigStore(), policy: policy, roleId: "creator",
                settings: QuietSettings());

            string json = await sut.ExecuteAsync(action: "update", content: "{\"difficulty\":3}");
            JObject result = JObject.Parse(json: json);

            Assert.IsFalse(
                condition: (bool)result[propertyName: "Success"],
                message: "The result of TrySave was discarded, so the null fallback store reported 'Config updated' " +
                         "while nothing was persisted.");
            Assert.IsNotEmpty(aString: (string)result[propertyName: "Error"]);
        }

        [Test]
        public async Task GameConfigUpdate_PolicyRejectsThePayload_DoesNotReachTheStore()
        {
            RecordingConfigStore store = new();
            RejectingGameConfigPolicy policy = new();
            policy.SetKnownKeys(keys: new[] { "difficulty" });
            policy.GrantFullAccess(roleId: "creator");

            GameConfigTool sut = new(store: store, policy: policy, roleId: "creator", settings: QuietSettings());

            string json = await sut.ExecuteAsync(action: "update", content: "{\"difficulty\":9999}");
            JObject result = JObject.Parse(json: json);

            Assert.IsFalse(condition: (bool)result[propertyName: "Success"]);
            Assert.AreEqual(expected: "difficulty out of range", actual: (string)result[propertyName: "Error"]);
            Assert.AreEqual(
                expected: 0, actual: store.SaveCount,
                message: "Rejected JSON was still written to the store, bypassing policy validation.");
        }

        [Test]
        public async Task GameConfigUpdate_StoreAcceptsTheWrite_ReportsSuccess()
        {
            RecordingConfigStore store = new();
            GameConfigPolicy policy = new();
            policy.SetKnownKeys(keys: new[] { "difficulty" });
            policy.GrantFullAccess(roleId: "creator");

            GameConfigTool sut = new(store: store, policy: policy, roleId: "creator", settings: QuietSettings());

            string json = await sut.ExecuteAsync(action: "update", content: "{\"difficulty\":3}");
            JObject result = JObject.Parse(json: json);

            Assert.IsTrue(condition: (bool)result[propertyName: "Success"],
                message: (string)result[propertyName: "Error"]);
            Assert.AreEqual(expected: 1, actual: store.SaveCount);
        }

        // --- Finding 7: a mid-file ChainReset must break verification ---

        [Test]
        public void AuditVerify_ForgedMidFileChainReset_IsRejected()
        {
            string path = Path.Combine(path1: Path.GetTempPath(), path2: $"coreai_audit_{Guid.NewGuid():N}.jsonl");
            try
            {
                List<string> lines = new();
                string prev = "";
                for (int i = 0; i < 2; i++)
                    prev = AppendChainedLine(lines: lines, prevHash: prev, kind: AuditEntryKind.ToolCall, seq: i + 1,
                        actor: "creator");

                // The forgery: truncate after any entry, then restart the chain from genesis with a
                // hand-made ChainReset line plus an arbitrary tail.
                string resetPrev = AppendChainedLine(lines: lines, prevHash: "", kind: AuditEntryKind.ChainReset,
                    seq: 3, actor: "system");
                AppendChainedLine(lines: lines, prevHash: resetPrev, kind: AuditEntryKind.ToolCall, seq: 4,
                    actor: "attacker");

                File.WriteAllLines(path: path, contents: lines);

                AuditVerifyResult result = AuditLogVerifier.Verify(filePath: path);

                Assert.IsFalse(
                    condition: result.Ok,
                    message:
                    "A ChainReset re-seeded prevHash from the line's own self-declared Kind, so anyone could " +
                    "truncate the journal and append a forged tail behind a fake restart marker.");
                Assert.AreEqual(expected: 1, actual: result.ChainResetCount);
                StringAssert.Contains(expected: "ChainReset", actual: result.Error);
            }
            finally
            {
                if (File.Exists(path: path)) File.Delete(path: path);
            }
        }

        [Test]
        public void AuditVerify_ChainResetOnTheFirstLine_StillVerifies()
        {
            string path = Path.Combine(path1: Path.GetTempPath(), path2: $"coreai_audit_{Guid.NewGuid():N}.jsonl");
            try
            {
                List<string> lines = new();
                string prev = AppendChainedLine(lines: lines, prevHash: "", kind: AuditEntryKind.ChainReset, seq: 1,
                    actor: "system");
                AppendChainedLine(lines: lines, prevHash: prev, kind: AuditEntryKind.ToolCall, seq: 2,
                    actor: "creator");

                File.WriteAllLines(path: path, contents: lines);

                AuditVerifyResult result = AuditLogVerifier.Verify(filePath: path);

                Assert.IsTrue(condition: result.Ok, message: result.Error);
                Assert.AreEqual(expected: 2, actual: result.LineCount);
            }
            finally
            {
                if (File.Exists(path: path)) File.Delete(path: path);
            }
        }

        // --- Finding 8: ExecutedTraces must be a snapshot ---

        [Test]
        public void ExecutedTraces_ConcurrentAppend_DoesNotInvalidateTheSnapshot()
        {
            ToolExecutionPolicy policy = new(logger: null, settings: new CoreAISettingsOptions(), originalTools: null,
                allowDuplicateToolCalls: true, roleId: "creator");
            for (int i = 0; i < 64; i++)
                policy.RecordSyntheticTrace(toolName: $"tool{i}", success: true, durationMs: 1, source: "native");

            // WHY: the append budget is BOUNDED. An unbounded writer loop grows the trace list without
            // limit while the reader copies it every round, which exhausts memory and takes the editor
            // down with a native crash inside Array.Copy — a harness failure that says nothing about the
            // property under test. A few thousand interleaved appends already lose the race reliably if
            // the snapshot is not taken under the append lock.
            const int Appends = 4000;
            using CancellationTokenSource stop = new();
            Task writer = Task.Run(() =>
            {
                for (int n = 0; n < Appends && !stop.IsCancellationRequested; n++)
                    policy.RecordSyntheticTrace(toolName: $"late{n}", success: true, durationMs: 1, source: "native");
            });

            try
            {
                for (int round = 0; round < 400; round++)
                {
                    IReadOnlyList<LlmToolCallTrace> snapshot = policy.ExecutedTraces;
                    int seen = 0;
                    foreach (LlmToolCallTrace _ in snapshot) seen++;

                    Assert.AreEqual(
                        expected: snapshot.Count, actual: seen,
                        message: "ExecutedTraces returned the live list, so a worker appending during enumeration " +
                                 "threw 'Collection was modified' far from the cause.");
                }
            }
            finally
            {
                stop.Cancel();
                writer.Wait(timeout: TimeSpan.FromSeconds(value: 5));
            }
        }

        // --- Finding 9: every setting must survive a CoreAISettingsOptions round-trip ---

        [Test]
        public void CoreAISettingsOptions_From_CopiesEveryInterfaceProperty()
        {
            CoreAISettingsOptions source = new();
            MutateEveryProperty(target: source);

            CoreAISettingsOptions copy = CoreAISettingsOptions.From(source: source);

            List<string> lost = new();
            foreach (PropertyInfo prop in typeof(CoreAISettingsOptions)
                         .GetProperties(bindingAttr: BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || !prop.CanWrite) continue;

                object expected = prop.GetValue(obj: source);
                object actual = prop.GetValue(obj: copy);
                if (!Equals(objA: expected, objB: actual))
                    lost.Add(item: $"{prop.Name}: expected '{expected}' but From() produced '{actual}'");
            }

            Assert.IsEmpty(collection: lost, message: string.Join(separator: Environment.NewLine, values: lost));
        }

        [Test]
        public void CoreAISettingsOptions_DeclaresEveryInterfaceProperty()
        {
            List<string> missing = new();
            foreach (PropertyInfo contract in typeof(ICoreAISettings)
                         .GetProperties(bindingAttr: BindingFlags.Public | BindingFlags.Instance))
            {
                PropertyInfo own = typeof(CoreAISettingsOptions).GetProperty(
                    name: contract.Name,
                    bindingAttr: BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (own == null) missing.Add(item: contract.Name);
            }

            Assert.IsEmpty(
                collection: missing,
                message: "These properties fall through to the DEFAULT INTERFACE implementation, so From() cannot " +
                         "copy them and a host's configured value is silently replaced: " +
                         string.Join(separator: ", ", values: missing));
        }

        [Test]
        public void CoreAISettingsOptions_Defaults_MatchTheInterfaceContract()
        {
            CoreAISettingsOptions sut = new();

            Assert.AreEqual(
                expected: ICoreAISettings.DefaultConversationRolledSummaryMaxTokens,
                actual: sut.ConversationRolledSummaryMaxTokens,
                message: "0 is the EXPLICIT 'unlimited' opt-out, so the rolling summary was never trimmed.");
            StringAssert.Contains(
                expected: "NEVER output JSON in your text response",
                actual: sut.UniversalSystemPromptPrefix,
                message: "The CRITICAL RULES block was replaced by a paraphrase, so agents lost the rule that keeps " +
                         "them on the function-calling channel.");
            Assert.IsTrue(condition: sut.AllowWorldPrimitives);
        }

        // --- Finding 10: schema ranges must apply regardless of type casing ---

        [Test]
        public void JsonSchemaValidator_UppercaseNumericType_StillEnforcesTheRange()
        {
            JsonSchemaValidator sut = new JsonSchemaValidator(schemaName: "stats")
                .AddField(name: "hp", type: "Number", required: true, min: 0, max: 100);

            JsonValidationResult result = sut.Validate(json: "{\"hp\":9999}");

            Assert.IsFalse(
                condition: result.IsValid,
                message: "The range gate compared the raw type string while CheckType lower-cased it, so a field " +
                         "declared as 'Number' skipped Min/Max entirely.");
        }

        [Test]
        public void JsonSchemaValidator_UppercaseNumericType_AcceptsAnInRangeValue()
        {
            JsonSchemaValidator sut = new JsonSchemaValidator(schemaName: "stats")
                .AddField(name: "hp", type: "Integer", required: true, min: 0, max: 100);

            Assert.IsTrue(condition: sut.Validate(json: "{\"hp\":42}").IsValid);
        }

        // --- helpers ---

        private static ICoreAISettings QuietSettings()
        {
            return new CoreAISettingsOptions
            {
                LogToolCalls = false,
                LogToolCallArguments = false,
                LogToolCallResults = false
            };
        }

        /// <summary>
        /// Appends one correctly chained journal line, mirroring how the writer builds it: the canonical
        /// preimage is the entry with <c>hash</c> still empty.
        /// </summary>
        private static string AppendChainedLine(
            List<string> lines, string prevHash, AuditEntryKind kind, long seq, string actor)
        {
            AuditEntry preimageEntry = new(
                seq: seq, kind: kind, traceId: "trace", actor: actor, model: "m", promptHash: "ph", toolName: "t",
                args: "{}", policyDecision: "allowed", result: "ok", resultDetail: "", durationMs: 1,
                worldDiff: "", rollbackHandle: "", prevHash: prevHash, hash: "", sourceTag: "", ts: DateTime.UtcNow);
            string preimage = JsonConvert.SerializeObject(value: preimageEntry);
            string hash = AuditHash.Chain(prevHash: prevHash, jsonLine: preimage);
            lines.Add(item: JsonConvert.SerializeObject(value: preimageEntry.WithHash(hash: hash)));
            return hash;
        }

        private static void MutateEveryProperty(CoreAISettingsOptions target)
        {
            int seed = 3;
            foreach (PropertyInfo prop in typeof(CoreAISettingsOptions)
                         .GetProperties(bindingAttr: BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || !prop.CanWrite) continue;

                if (prop.PropertyType == typeof(bool))
                    prop.SetValue(obj: target, value: !(bool)prop.GetValue(obj: target));
                else if (prop.PropertyType == typeof(int))
                    prop.SetValue(obj: target, value: (int)prop.GetValue(obj: target) + seed++);
                else if (prop.PropertyType == typeof(float))
                    prop.SetValue(obj: target, value: (float)prop.GetValue(obj: target) + seed++);
                else if (prop.PropertyType == typeof(string)) prop.SetValue(obj: target, value: $"probe-{prop.Name}");
            }
        }

        private static AiOrchestrator BuildOrchestrator(
            ILlmClient llm,
            IAgentTurnTraceSink traceSink,
            IAiOrchestrationMetrics metrics,
            IActorIdentityProvider actorIdentityProvider = null)
        {
            AiPromptComposer composer = new(
                systemPrompts: new StubSystemPrompts(),
                userTemplates: new StubUserTemplates(),
                luaScriptVersions: null);

            return new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: llm,
                commandSink: new NoOpCommandSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: composer,
                memoryStore: new NullAgentMemoryStore(),
                memoryPolicy: null,
                structuredPolicy: null,
                metrics: metrics,
                settings: new CoreAISettingsOptions(),
                traceSink: traceSink,
                actorIdentityProvider: actorIdentityProvider ??
                                       new LocalActorIdentityProvider(actorId: "core-audit-test"));
        }

        private sealed class StubSystemPrompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
            {
                systemPrompt = "system";
                return true;
            }
        }

        private sealed class StubUserTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = "{goal}";
                return true;
            }
        }

        private sealed class NoOpCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class RecordingTraceSink : IAgentTurnTraceSink
        {
            public List<AgentTurnTrace> Traces { get; } = new();

            public void Record(AgentTurnTrace trace)
            {
                Traces.Add(item: trace);
            }
        }

        private sealed class RecordingMetrics : IAiOrchestrationMetrics
        {
            public List<string> ActorIds { get; } = new();

            public List<AiLlmCompletionOutcome> Completions { get; } = new();

            public void RecordLlmCompletion(
                string actorId,
                string roleId,
                string traceId,
                AiLlmCompletionOutcome outcome,
                double wallMs)
            {
                ActorIds.Add(item: actorId);
                Completions.Add(item: outcome);
            }

            public void RecordStructuredRetry(string actorId, string roleId, string traceId, string reason)
            {
            }

            public void RecordCommandPublished(string actorId, string roleId, string traceId)
            {
            }
        }

        private sealed class SilentStreamingClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield break;
            }
        }

        private sealed class TextStreamingClient : ILlmClient
        {
            private readonly string _text;

            public TextStreamingClient(string text)
            {
                _text = text;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = _text });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return new LlmStreamChunk { Text = _text };
                yield return new LlmStreamChunk { IsDone = true };
            }
        }

        private sealed class StallingStreamingClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                // WHY not Task.Delay: it answers cancellation on a thread-pool hop (the promise switches to
                // RunContinuationsAsynchronously when cancelled), so the cooperative "Cancelled" chunk the
                // logging decorator derives from it raced the timeout decorator's one-yield bias and the
                // caller-stop assertion depended on scheduling luck under load. A stall that reacts to the
                // stop inline exercises the same contract deterministically.
                TaskCompletionSource<bool> stalled = new();
                using (cancellationToken.Register(() => stalled.TrySetCanceled(cancellationToken: cancellationToken)))
                {
                    await stalled.Task;
                }

                yield return new LlmStreamChunk { IsDone = true, Text = "never reached" };
            }
        }

        private sealed class ThrowingStreamingClient : ILlmClient
        {
            private readonly Exception _fault;

            public ThrowingStreamingClient(Exception fault)
            {
                _fault = fault;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                if (_fault != null) throw _fault;

                yield return new LlmStreamChunk { IsDone = true };
            }
        }

        private sealed class UnreadableMemoryStore : IAgentMemoryStore, IAgentMemoryLoadDiagnostics
        {
            public AgentMemoryLoadStatus Status { get; set; } = AgentMemoryLoadStatus.Failed;
            public int SaveCount { get; private set; }
            public AgentMemoryState Saved { get; private set; }

            public AgentMemoryLoadStatus TryLoadDetailed(string roleId, out AgentMemoryState state)
            {
                state = null;
                return Status;
            }

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                SaveCount++;
                Saved = state;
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

        private sealed class CancellingSkillTool : LlmToolBase, IJsonInvocableLlmTool
        {
            public override string Name => "slow_tool";
            public override string Description => "Never returns before its deadline.";

            public async Task<object> InvokeJsonAsync(
                string argumentsJson, CancellationToken cancellationToken = default)
            {
                using CancellationTokenSource fired = new();
                fired.Cancel();
                await Task.Delay(delay: TimeSpan.FromSeconds(value: 30), cancellationToken: fired.Token);
                return "unreachable";
            }
        }

        private sealed class RejectingGameConfigPolicy : GameConfigPolicy
        {
            public override bool TryApplyChanges(
                string roleId, string json, out string[] appliedKeys, out string error)
            {
                appliedKeys = Array.Empty<string>();
                error = "difficulty out of range";
                return false;
            }
        }

        private sealed class RecordingConfigStore : IGameConfigStore
        {
            public int SaveCount { get; private set; }

            public bool TryLoad(string key, out string json)
            {
                json = "{}";
                return true;
            }

            public bool TrySave(string key, string json)
            {
                SaveCount++;
                return true;
            }

            public string[] GetKnownKeys()
            {
                return new[] { "difficulty" };
            }
        }
    }
}
#endif
