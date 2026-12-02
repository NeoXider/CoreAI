using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.Logging;
using CoreAI.Audit;
using CoreAI.Features.Audit;
using NUnit.Framework;
using UnityEngine;
#if COREAI_LLM
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using MEAI = Microsoft.Extensions.AI;
#endif

namespace CoreAI.Tests.EditMode
{
    /// <summary>Protects read-triggered persistence receipts and valid Unicode through real diagnostic sinks.</summary>
    public sealed class PrReviewPersistenceEditModeTests
    {
        private string _root;
        private readonly List<AuditLogWriter> _writers = new();

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(path1: Application.temporaryCachePath,
                path2: "PrReviewPersistence_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _root);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (AuditLogWriter writer in _writers)
            {
                writer.SimulateWriteFailureForTesting = null;
                writer.Dispose();
            }

            _writers.Clear();
            if (Directory.Exists(path: _root)) Directory.Delete(path: _root, recursive: true);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task MEM001_ReadMigrationWaitsForReceiptAndRetainsRefusedGeneration(bool transaction)
        {
            const string role = "teacher";
            const string original = "{\"Summary\":\"legacy fact\"}";
            string legacy = Path.Combine(path1: _root, path2: role + ".json");
            string canonical = Path.Combine(path1: _root, path2: AgentMemoryFileKey.FileStem(roleId: role) + ".json");
            File.WriteAllText(path: legacy, contents: original);
            int pendingBefore = FileConversationSummaryStore.PendingConfirmationCount;
            int confirmations = 0;
            bool recovery = false;
            TaskCompletionSource<bool> entered = new();
            TaskCompletionSource<bool> receipt = new();
            FileConversationSummaryStore store = new(rootDirectory: _root,
                afterWriteAsync: token =>
                {
                    Assert.IsFalse(condition: token.CanBeCanceled,
                        message: "An already committed migration must confirm independently of caller cancellation.");
                    confirmations++;
                    entered.TrySetResult(result: true);
                    return recovery ? Task.FromResult(result: true) : receipt.Task;
                });
            Task<string> operation = ReadSummary(store: store, role: role, transaction: transaction);
            try
            {
                Task first = await Task.WhenAny(entered.Task, operation);
                Assert.AreSame(expected: entered.Task, actual: first,
                    message: "A read that copies and renames storage must enter the supplied receipt hook.");
                Assert.IsFalse(condition: operation.IsCompleted,
                    message: "Migration cannot report success while its receipt remains pending.");
                Assert.IsTrue(condition: File.Exists(path: canonical));
                Assert.IsFalse(condition: File.Exists(path: legacy));
                Assert.AreEqual(expected: original, actual: File.ReadAllText(path: canonical));
                Assert.AreEqual(expected: original, actual: File.ReadAllText(path: legacy + ".legacy"));
                receipt.TrySetResult(result: false);
                Exception refusal = await Capture(task: operation);
                Assert.IsInstanceOf<IOException>(actual: refusal,
                    message: "A refused receipt must remain an observable failed read/open.");
                Assert.AreEqual(expected: 1, actual: confirmations);
                Assert.AreEqual(expected: pendingBefore + 1,
                    actual: FileConversationSummaryStore.PendingConfirmationCount);
                store.Dispose();

                recovery = true;
                using FileConversationSummaryStore peer = new(rootDirectory: _root);
                Assert.AreEqual(expected: "legacy fact",
                    actual: await ReadSummary(store: peer, role: role, transaction: transaction));
                Assert.GreaterOrEqual(arg1: confirmations, arg2: 2,
                    message: "A new peer must confirm the retained mutation rather than forget it.");
                Assert.AreEqual(expected: pendingBefore, actual: FileConversationSummaryStore.PendingConfirmationCount);
                Assert.AreEqual(expected: original, actual: File.ReadAllText(path: legacy + ".legacy"));
                Assert.AreEqual(expected: original, actual: File.ReadAllText(path: canonical));
            }
            finally
            {
                recovery = true;
                receipt.TrySetResult(result: true);
                await Capture(task: operation);
                store.Dispose();
                using FileConversationSummaryStore cleanup = new(rootDirectory: _root);
                await cleanup.LoadSummaryAsync(roleId: role);
            }
        }

        [Test]
        public async Task MEM001_CanonicalReadDoesNotInventAWriteReceipt()
        {
            const string role = "teacher";
            string canonical = Path.Combine(path1: _root, path2: AgentMemoryFileKey.FileStem(roleId: role) + ".json");
            File.WriteAllText(path: canonical, contents: "{\"RoleId\":\"teacher\",\"Summary\":\"already canonical\"}");
            int calls = 0;
            using FileConversationSummaryStore store = new(rootDirectory: _root,
                afterWriteAsync: token =>
                {
                    calls++;
                    return Task.FromResult(result: false);
                });
            Assert.AreEqual(expected: "already canonical", actual: await store.LoadSummaryAsync(roleId: role));
            Assert.AreEqual(expected: 0, actual: calls,
                message: "A read without a mutation needs no persistence acknowledgement.");
            Assert.AreEqual(expected: 1, actual: Directory.EnumerateFiles(path: _root).Count());
        }

        private static async Task<string> ReadSummary(FileConversationSummaryStore store, string role, bool transaction)
        {
            if (!transaction) return await store.LoadSummaryAsync(roleId: role);
            using ConversationSummaryTransaction snapshot = await store.OpenSummaryTransactionAsync(roleId: role);
            return snapshot.Summary;
        }

#if COREAI_LLM
        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task AUD001_ValidPostMarshalToolSnapshotDoesNotPoisonFlushOrDisposal(bool disposeFlush)
        {
            Composition.GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();
            AuditLogWriter writer = NewWriter(folder: _root);
            writer.SimulateWriteFailureForTesting = () => true;
            RecordingForwarder audit = new(target: writer);
            string fullResult = new string(c: 'a', count: 1999) + char.ConvertFromUtf32(utf32: 0x1F600) + "z";
            Assert.IsTrue(condition: IsWellFormedUnicode(text: fullResult));
            CoreAISettingsOptions settings = new()
            {
                LogToolCallResults = true, LogToolCalls = false, LogToolCallArguments = false,
                LogMeaiToolCallingSteps = false, MaxToolResultChars = 8000, DefaultToolTimeoutMs = 0
            };
            int invocations = 0;
            DelegateLlmTool tool = new(name: "boundary_result", description: "Return valid Unicode.",
                action: (Func<string>)(() =>
                {
                    invocations++;
                    return fullResult;
                }));
            MeaiLlmClient client = new(innerClient: new OneToolChatClient(),
                logger: GameLoggerUnscopedFallback.Instance, settings: settings, supportsNativeToolCalling: true);
            writer.Record(entry: Healthy(trace: "before"));
            using (ToolCallAuditInterceptor interceptor = new(auditLog: audit))
            {
                LlmCompletionResult completion = await client.CompleteAsync(request: new LlmCompletionRequest
                {
                    ActorId = "actor-a", AgentRoleId = "builder", TraceId = "unicode-tool",
                    UserPayload = "Produce the boundary result.", Tools = new[] { tool }
                });
                Assert.IsTrue(condition: completion.Ok, message: completion.Error);
            }

            Assert.AreEqual(expected: 1, actual: invocations);
            Assert.AreEqual(expected: 1, actual: audit.Entries.Count);
            Assert.AreEqual(expected: "unicode-tool", actual: audit.Entries.Single().TraceId);
            Assert.AreEqual(expected: "actor-a", actual: audit.Entries.Single().Actor);
            Assert.IsNotEmpty(aString: audit.Entries.Single().ResultDetail,
                message: "The policy's post-marshalling diagnostic must actually enter the interceptor.");
            writer.Record(entry: Healthy(trace: "after"));
            writer.FlushForTesting();
            Assert.IsFalse(condition: File.Exists(path: writer.FilePath),
                message: "The controlled pre-write refusal must leave the batch pending.");
            writer.SimulateWriteFailureForTesting = null;
            if (disposeFlush)
            {
                writer.Dispose();
                AuditLogWriter peer = NewWriter(folder: _root);
                peer.Record(entry: Healthy(trace: "next"));
                peer.FlushForTesting();
            }
            else
            {
                writer.FlushForTesting();
                writer.FlushForTesting();
                writer.Record(entry: Healthy(trace: "next"));
                writer.FlushForTesting();
            }

            List<AuditEntry> persisted = AuditLogVerifier.ReadAll(filePath: writer.FilePath);
            CollectionAssert.AreEqual(expected: new[] { "before", "unicode-tool", "after", "next" },
                actual: persisted.Select(entry => entry.TraceId).ToArray(),
                message: "A normal tool diagnostic cannot repeatedly hold healthy accepted entries behind its batch.");
            Assert.AreEqual(expected: 4, actual: persisted.Select(entry => entry.TraceId).Distinct().Count());
            Assert.AreEqual(expected: 0, actual: writer.DroppedCount);
            Assert.IsTrue(
                condition: IsWellFormedUnicode(text: persisted.Single(entry => entry.TraceId == "unicode-tool")
                    .ResultDetail));
            AuditVerifyResult verified = AuditLogVerifier.Verify(filePath: writer.FilePath);
            Assert.IsTrue(condition: verified.Ok, message: verified.Error);
            Assert.AreEqual(expected: 4, actual: verified.LineCount);
        }

        private sealed class RecordingForwarder : IAuditLog
        {
            private readonly IAuditLog _target;
            internal readonly List<AuditEntry> Entries = new();

            internal RecordingForwarder(IAuditLog target)
            {
                _target = target;
            }

            public void Record(AuditEntry entry)
            {
                Entries.Add(item: entry);
                _target.Record(entry: entry);
            }
        }

        private sealed class OneToolChatClient : MEAI.IChatClient
        {
            private int _calls;

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                _calls++;
                MEAI.ChatMessage response = _calls == 1
                    ? new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                    {
                        new MEAI.FunctionCallContent(callId: "boundary-call", name: "boundary_result",
                            arguments: new Dictionary<string, object>())
                    })
                    : new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "done");
                return Task.FromResult(result: new MEAI.ChatResponse(message: response));
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(
                    message: "This fixture drives the production buffered native tool loop.");
            }

            public object GetService(Type type, object key = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }
#endif

        [TestCase(arg: "split")]
        [TestCase(arg: "pair")]
        [TestCase(arg: "ascii")]
        public async Task AUD002_LogClippingPreservesUnicodeInMessageScriptAndToolSurface(string boundary)
        {
            string prefix = boundary == "split" ? "a" + char.ConvertFromUtf32(utf32: 0x1F600)
                : boundary == "pair" ? char.ConvertFromUtf32(utf32: 0x1F600) : "ab";
            string original = prefix + new string(c: 'x', count: 20);
            LuaLogService logs = new(maximumMessageCharacters: 16,
                maximumRetainedCharacters: 1024, mirrorErrorsToUnityConsole: false);
            logs.Append(entry: new LuaLogEntry
            {
                ModId = "m", Message = original, ScriptName = original,
                Level = LuaLogLevel.Print
            });
            IReadOnlyList<LuaLogEntry> returned = logs.Query(query: new LuaLogQuery { ModId = "m", MaxCount = 10 });
            Assert.AreEqual(expected: 1, actual: returned.Count);
            LuaLogEntry entry = returned[index: 0];
            Assert.AreEqual(expected: "m", actual: entry.ModId);
            Assert.IsTrue(condition: IsWellFormedUnicode(text: entry.Message),
                message: "Clipping a valid message must not create a lone surrogate.");
            Assert.IsTrue(condition: IsWellFormedUnicode(text: entry.ScriptName),
                message: "Script-name clipping has the same Unicode contract.");
            Assert.LessOrEqual(arg1: entry.Message.Length, arg2: 16);
            Assert.LessOrEqual(arg1: entry.ScriptName.Length, arg2: 16);
            StringAssert.EndsWith(expected: "...[truncated]", actual: entry.Message);
            StringAssert.EndsWith(expected: "...[truncated]", actual: entry.ScriptName);
            if (boundary == "split") Assert.AreEqual(expected: "a...[truncated]", actual: entry.Message);
            else Assert.AreEqual(expected: prefix + "...[truncated]", actual: entry.Message);
            string snapshot = entry.Message;
            entry.Message = "caller mutation";
            Assert.AreEqual(expected: snapshot,
                actual: logs.Query(query: new LuaLogQuery { ModId = "m", MaxCount = 10 })[index: 0].Message);
            UTF8Encoding strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            string formatted =
                LuaLogFormatter.ToPromptText(entries: logs.Query(query: new LuaLogQuery { ModId = "m", MaxCount = 10 }),
                    maxChars: 6000);
            Assert.DoesNotThrow(() => strict.GetBytes(s: formatted));
            string json = await new GetModLogsLlmTool(logService: logs).ExecuteAsync(mod_id: "m");
            Assert.DoesNotThrow(() => strict.GetBytes(s: json));
            Assert.LessOrEqual(arg1: logs.RetainedCharacters, arg2: 1024);
        }

        private AuditLogWriter NewWriter(string folder)
        {
            AuditLogWriter writer = new(folder: folder,
                options: new AuditLogWriterOptions { DiagnosticSink = (level, message) => { } });
            _writers.Add(item: writer);
            return writer;
        }

        private static AuditEntry Healthy(string trace)
        {
            return AuditEntry.ForToolCall(seq: 0, traceId: trace, actor: "healthy-actor",
                model: "model", promptHash: "prompt", toolName: "healthy", args: "{}", policyDecision: "allowed",
                result: "ok", resultDetail: "healthy detail", durationMs: 0);
        }

        private static async Task<Exception> Capture(Task task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        private static bool IsWellFormedUnicode(string text)
        {
            for (int index = 0; index < text.Length; index++)
            {
                if (char.IsLowSurrogate(c: text[index: index])) return false;
                if (!char.IsHighSurrogate(c: text[index: index])) continue;
                if (index + 1 >= text.Length || !char.IsLowSurrogate(c: text[index: ++index])) return false;
            }

            return true;
        }
    }
}
