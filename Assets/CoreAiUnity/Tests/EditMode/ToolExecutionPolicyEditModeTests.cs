#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Messaging;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using System.Text.Json;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    [TestFixture]
    public sealed class ToolExecutionPolicyEditModeTests
    {
        [Test]
        public async Task NoneToolMode_RejectsInvocationAtPolicyBoundary()
        {
            int invocations = 0;
            DelegateLlmTool tool = new(name: "save", description: "save", action: (Func<string>)(() =>
            {
                invocations++;
                return "saved";
            })) { EndsTurn = true };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: new CoreAISettingsOptions(),
                originalTools: new ILlmTool[] { tool }, allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new()
            {
                ToolMode = MEAI.ChatToolMode.None,
                Tools = new List<MEAI.AITool> { tool.CreateAIFunction() }
            };
            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: new MEAI.FunctionCallContent(callId: "blocked", name: tool.Name,
                    arguments: new Dictionary<string, object>()),
                chatOptions: options, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 0, actual: invocations);
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: "blocked", actual: result.Result.CallId);
            Assert.IsFalse(condition: policy.TurnEndingToolSucceeded);
        }

        [Test]
        public async Task StreamingAskUserDefersOpeningUntilTheToolBatchIsComplete()
        {
            AskUserSession session = new();
            AskUserTool tool = new(session: session);
            ToolExecutionPolicy policy = new(logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxParallelToolCalls = 1 },
                originalTools: new ILlmTool[] { tool }, allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };
            using JsonDocument payload = JsonDocument.Parse(json: "[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                                                                "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]");
            MEAI.FunctionCallContent call = new(callId: "question_1", name: tool.Name,
                arguments: new Dictionary<string, object> { ["questions"] = payload.RootElement });
            TaskCompletionSource<AskUserBatch> opened = new();
            session.Opened += batch => opened.TrySetResult(result: batch);

            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: turn, fc: call, chatOptions: options,
                cancellationToken: CancellationToken.None);
            Assert.IsNull(anObject: session.Current);
            Task<ToolExecutionPolicy.BatchToolCallResult> continuation = policy.CompleteStreamedTurnAsync(turn: turn,
                cancellationToken: CancellationToken.None);
            Assert.AreSame(expected: opened.Task, actual: await Task.WhenAny(tasks: new Task[] { opened.Task, continuation }));
            Assert.IsFalse(condition: continuation.IsCompleted);
            Assert.IsTrue(condition: session.TrySubmitText(batch: await opened.Task, text: "Custom mode"));

            ToolExecutionPolicy.BatchToolCallResult batchResult = await continuation;
            MEAI.FunctionResultContent result = batchResult.Results.OfType<MEAI.FunctionResultContent>().Single();
            Assert.AreEqual(expected: "question_1", actual: result.CallId);
            StringAssert.Contains(expected: "\"text\":\"Custom mode\"", actual: (string)result.Result);
            Assert.IsFalse(condition: policy.TurnEndingToolSucceeded);
        }

        [Test]
        public async Task StreamingAskUserDeliversTheWholePrivateAnswerWithoutDiagnosticPreviews()
        {
            AskUserSession session = new();
            AskUserTool tool = new(session: session);
            StubLogger logger = new();
            RecordingPublisher publisher = new();
            RecordingResultJournal journal = new();
            using IDisposable journalScope = ToolCallJournalScope.Enter(journal: journal);
            ToolExecutionPolicy policy = new(logger: logger, settings: new CoreAISettingsOptions
                {
                    LogToolCalls = true,
                    LogToolCallResults = true,
                    MaxToolResultChars = 256,
                    ToolResultWarnChars = 32
                }, originalTools: new ILlmTool[] { tool }, allowDuplicateToolCalls: false, roleId: "test",
                eventPublisher: publisher);
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };
            policy.SetResultContextBudget(compaction: new ToolLoopCompactionOptions { ContextWindowTokens = 4096 },
                messages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: "Help me choose.") },
                options: options);
            using JsonDocument payload = JsonDocument.Parse(json: "[{\"header\":\"Mode\",\"question\":\"Which mode?\"," +
                                                                "\"options\":[{\"label\":\"Solo\"},{\"label\":\"Co-op\"}]}]");
            MEAI.FunctionCallContent call = new(callId: "question_1", name: tool.Name,
                arguments: new Dictionary<string, object> { ["questions"] = payload.RootElement });
            string answer = "private-value-" + new string(c: 'x', count: 500);
            TaskCompletionSource<AskUserBatch> opened = new();
            session.Opened += batch => opened.TrySetResult(result: batch);
            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: turn, fc: call, chatOptions: options,
                cancellationToken: CancellationToken.None);
            Task<ToolExecutionPolicy.BatchToolCallResult> completion = policy.CompleteStreamedTurnAsync(turn: turn,
                cancellationToken: CancellationToken.None);
            Assert.AreSame(expected: opened.Task, actual: await Task.WhenAny(tasks: new Task[] { opened.Task, completion }));
            Assert.IsTrue(condition: session.TrySubmitText(batch: await opened.Task, text: answer));

            ToolExecutionPolicy.BatchToolCallResult result = await completion;
            MEAI.FunctionResultContent delivered = result.Results.OfType<MEAI.FunctionResultContent>().Single();
            using JsonDocument json = JsonDocument.Parse(json: (string)delivered.Result);
            Assert.AreEqual(expected: 1, actual: json.RootElement.EnumerateObject().Count());
            Assert.AreEqual(expected: answer,
                actual: json.RootElement.GetProperty(propertyName: "answers")[0].GetProperty(propertyName: "text").GetString());
            Assert.AreEqual(expected: AskUserTool.PlayerResult.Preview, actual: policy.ExecutedTraces.Single().Detail);
            StringAssert.Contains(expected: AskUserTool.PlayerResult.Preview, actual: string.Join(separator: "\n", values: logger.Logs));
            StringAssert.DoesNotContain(expected: "private-value-", actual: string.Join(separator: "\n", values: logger.Logs));
            StringAssert.DoesNotContain(expected: "private-value-", actual: publisher.LastResultJson);
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: journal.ResultText));
        }

        [Test]
        public void CompactSchema_LongSchema_ClippedWithCount_Deterministic_LoggedOncePerSchema()
        {
            TruncationMarker.ResetLogOnce();
            StubLogger log = new();
            string schema = "{\"type\":\"object\",\"description\":\"" + new string(c: 's', count: 1500) + "\"}";

            string first = ToolExecutionPolicy.CompactSchema(
                schema: schema, maxChars: ToolExecutionPolicy.SchemaHintMaxChars, toolName: "big_schema_tool",
                logger: log);
            string second = ToolExecutionPolicy.CompactSchema(
                schema: schema, maxChars: ToolExecutionPolicy.SchemaHintMaxChars, toolName: "big_schema_tool",
                logger: log);

            Assert.AreEqual(expected: first, actual: second);
            int dropped = schema.Length - ToolExecutionPolicy.SchemaHintMaxChars;
            StringAssert.EndsWith(expected: "…[+" + dropped + " chars]", actual: first);
            Assert.AreEqual(expected: 1,
                actual: log.Logs.Count(l => l.Contains(value: "Tool 'big_schema_tool' schema clipped")));
        }

        // ==================== Helpers ====================

        private sealed class StubLogger : ILog
        {
            public readonly List<string> Logs = new();

            public void Debug(string message, string tag = null)
            {
                Logs.Add(item: $"[DBG] {message}");
            }

            public void Info(string message, string tag = null)
            {
                Logs.Add(item: $"[INFO] {message}");
            }

            public void Warn(string message, string tag = null)
            {
                Logs.Add(item: $"[WARN] {message}");
            }

            public void Error(string message, string tag = null)
            {
                Logs.Add(item: $"[ERR] {message}");
            }
        }

        private sealed class StubSettings : ICoreAISettings
        {
            private ILlmAsyncMarshaler _toolMarshalerOverride;

            public int MaxLuaRepairRetries => 3;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 30;
            public int MaxLlmRequestRetries => 3;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public int ContextWindowTokens => 4096;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.7f;
            public int MaxToolCallRetries => 3;
            public bool LogToolCalls { get; set; }
            public bool LogToolCallArguments { get; set; }
            public bool LogToolCallResults { get; set; }
            public bool LogMeaiToolCallingSteps => true;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableStreaming => true;
            public int MaxParallelToolCalls { get; set; } = 4;
            public int MaxToolResultChars { get; set; }

            public ILlmAsyncMarshaler ToolInvocationMarshaler =>
                _toolMarshalerOverride ?? PassThroughLlmAsyncMarshaler.Instance;

            public StubSettings WithToolMarshaler(ILlmAsyncMarshaler marshaler)
            {
                _toolMarshalerOverride = marshaler;
                return this;
            }
        }

        private sealed class CountingMarshaler : ILlmAsyncMarshaler
        {
            public int InvokeCount;

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                InvokeCount++;
                return factory();
            }
        }

        private sealed class ManualDeadlineMarshaler : ILlmAsyncMarshaler
        {
            public readonly TaskCompletionSource<object> Deadline = new();

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                return Deadline.Task;
            }
        }

        private sealed class StubTool : ILlmTool
        {
            public string Name { get; set; } = "test_tool";
            public string Description => "Test tool";
            public string ParametersSchema { get; set; } = "{}";
            public bool AllowDuplicates { get; set; } = false;
            public bool EndsTurn { get; set; }
            public bool IsMutating { get; set; }
        }

        private sealed class RecordingPublisher : IToolCallEventPublisher
        {
            public readonly List<string> Started = new();
            public readonly List<string> Completed = new();
            public string LastResultJson;
            public readonly List<(string tool, string error)> Failed = new();

            public void PublishStarted(LlmToolCallInfo info)
            {
                Started.Add(item: info.ToolName);
            }

            public void PublishCompleted(LlmToolCallInfo info, string resultJson, double durationMs)
            {
                Completed.Add(item: info.ToolName);
                LastResultJson = resultJson;
            }

            public void PublishFailed(LlmToolCallInfo info, string error, double durationMs)
            {
                Failed.Add(item: (info.ToolName, error));
            }
        }

        private sealed class RecordingResultJournal : IToolCallJournal
        {
            public string ResultText;
            public bool Succeeded;
            public int Finished;

            public bool TryReplay(ToolCallJournalCall call, out string resultText)
            {
                resultText = null;
                return false;
            }

            public void CallStarted(ToolCallJournalCall call) { }
            public void CallInterrupted(ToolCallJournalCall call, string reason) { }
            public void SideEffectStarted(ToolCallJournalCall call, string source) { }
            public void SideEffectFinished(ToolCallJournalCall call, string source, bool completed) { }

            public void CallFinished(ToolCallJournalCall call, string resultText, bool succeeded)
            {
                Finished++;
                ResultText = resultText;
                Succeeded = succeeded;
            }
        }

        [Test]
        public async Task ThrowingHardCapExemption_PreservesTheCompletedOutcomeAndAppliesTheCap()
        {
            string payload = new(c: 'x', count: 1000);
            ThrowingExemptionTool tool = new();
            StubLogger logger = new();
            RecordingResultJournal journal = new();
            using IDisposable scope = ToolCallJournalScope.Enter(journal: journal);
            ToolExecutionPolicy policy = new(logger: logger, settings: new CoreAISettingsOptions { MaxToolResultChars = 80 },
                originalTools: new[] { tool }, allowDuplicateToolCalls: true, roleId: "test");

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: tool.Name), chatOptions: MakeChatOptions((tool.Name, payload)),
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            StringAssert.Contains(expected: "1000 chars total -> 80 shown", actual: result.Result.Result.ToString());
            StringAssert.Contains(expected: "hard cap exemption failed: hook failed", actual: logger.Logs.Single(
                line => line.Contains(value: "hard cap exemption failed")));
            Assert.AreEqual(expected: payload, actual: policy.ExecutedTraces.Single().Detail);
            Assert.IsTrue(condition: policy.ExecutedTraces.Single().Success);
            Assert.AreEqual(expected: 1, actual: journal.Finished);
            Assert.IsTrue(condition: journal.Succeeded);
            Assert.AreEqual(expected: payload, actual: journal.ResultText);
        }

        private sealed class ThrowingExemptionTool : ILlmTool, ILlmToolResultHardCapExemption
        {
            public string Name => "size_hook";
            public string Description => "Test result sizing.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public bool IsResultExemptFromHardCap(string result) => throw new InvalidOperationException(message: "hook failed");
        }

        private static bool IsDuplicateNoOp(MEAI.AIContent content)
        {
            string text = ((MEAI.FunctionResultContent)content).Result?.ToString() ?? "";
            Newtonsoft.Json.Linq.JObject json = Newtonsoft.Json.Linq.JObject.Parse(json: text);
            return json.Value<bool>(key: "ok") && json.Value<bool>(key: "duplicate");
        }

        private static MEAI.FunctionCallContent MakeToolCall(string name, Dictionary<string, object?> args = null)
        {
            return new MEAI.FunctionCallContent(
                callId: $"call_{name}_{Guid.NewGuid():N}",
                name: name,
                arguments: args ?? new Dictionary<string, object?> { { "key", "value" } });
        }

        private static MEAI.ChatOptions MakeChatOptions(params (string name, string result)[] tools)
        {
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            foreach ((string name, string result) in tools)
                opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => result),
                    options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = $"Tool {name}" }));

            return opts;
        }

        // ==================== Duplicate Detection ====================

        private static async Task<ToolExecutionPolicy.BatchToolCallResult> RunSingleCallTurnAsync(
            ToolExecutionPolicy policy, MEAI.ChatOptions opts, string name, Dictionary<string, object?> args)
        {
            return await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: name, args: args) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
        }

        [Test]
        public async Task Echo_FirstCall_Executes()
        {
            CountingMarshaler marshaler = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler),
                originalTools: new List<ILlmTool> { new StubTool { Name = "greet" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("greet", "hi"));

            ToolExecutionPolicy.BatchToolCallResult first =
                await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet",
                    args: new Dictionary<string, object?> { { "who", "world" } });

            Assert.IsFalse(condition: first.AllDuplicates, message: "First call is never an echo");
            Assert.AreEqual(expected: 1, actual: marshaler.InvokeCount);
        }

        [Test]
        public async Task Echo_SameSignatureNextTurn_IsNoOpNotExecuted()
        {
            CountingMarshaler marshaler = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler),
                originalTools: new List<ILlmTool> { new StubTool { Name = "greet" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("greet", "hi"));
            Dictionary<string, object?> args = new() { { "who", "world" } };

            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet", args: args);
            ToolExecutionPolicy.BatchToolCallResult echo =
                await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet", args: args);

            Assert.IsTrue(condition: echo.AllDuplicates, message: "Second identical call is an echo");
            Assert.AreEqual(expected: 1, actual: marshaler.InvokeCount,
                message: "The echo must not run the tool again");
            Assert.IsTrue(condition: IsDuplicateNoOp(content: echo.Results[index: 0]),
                message: "The model gets a structured ok/duplicate no-op");
        }

        [Test]
        public async Task Echo_SameArgsDifferentKeyOrder_IsNoOp()
        {
            // Same argument values, different key insertion order (e.g. streamed vs text-extracted
            // reconstructions). The signature canonicalizes keys, so the second call is an echo.
            CountingMarshaler marshaler = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler),
                originalTools: new List<ILlmTool> { new StubTool { Name = "greet" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("greet", "hi"));

            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet",
                args: new Dictionary<string, object?> { { "a", "1" }, { "b", "2" } });
            ToolExecutionPolicy.BatchToolCallResult echo = await RunSingleCallTurnAsync(policy: policy, opts: opts,
                name: "greet",
                args: new Dictionary<string, object?> { { "b", "2" }, { "a", "1" } });

            Assert.IsTrue(condition: echo.AllDuplicates,
                message: "Reordered-key arguments are semantically identical and must be detected as an echo");
            Assert.AreEqual(expected: 1, actual: marshaler.InvokeCount);
        }

        [Test]
        public async Task Echo_PayloadIdentifiesCanonicalToolAndArguments()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "world_command" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("world_command", "done"));
            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "world_command",
                args: new Dictionary<string, object?> { { "a", 1 }, { "z", "last" } });

            ToolExecutionPolicy.BatchToolCallResult echo = await RunSingleCallTurnAsync(policy: policy, opts: opts,
                name: "WORLD_COMMAND", args: new Dictionary<string, object?> { { "z", "last" }, { "a", 1 } });

            Assert.IsTrue(condition: echo.AllDuplicates);
            Newtonsoft.Json.Linq.JObject payload = Newtonsoft.Json.Linq.JObject.Parse(
                json: ((MEAI.FunctionResultContent)echo.Results[index: 0]).Result.ToString());
            Assert.IsTrue(condition: payload.Value<bool>(key: "ok"));
            Assert.IsTrue(condition: payload.Value<bool>(key: "duplicate"));
            Assert.AreEqual(expected: "world_command", actual: payload.Value<string>(key: "tool"));
            Assert.AreEqual(expected: "{\"a\":1,\"z\":\"last\"}",
                actual: payload[propertyName: "arguments"].ToString(formatting: Newtonsoft.Json.Formatting.None));
        }

        [Test]
        public async Task StreamedEcho_PayloadIdentifiesCanonicalToolAndArguments()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "world_command" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("world_command", "done"));
            Dictionary<string, object?> args = new() { { "command", "spawn" } };
            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "world_command", args: args);
            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();

            ToolExecutionPolicy.ToolCallResult? echo = await policy.ExecuteStreamedAsync(turn: turn,
                fc: MakeToolCall(name: "WORLD_COMMAND", args: args), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: turn);

            Assert.IsTrue(condition: echo.HasValue);
            Newtonsoft.Json.Linq.JObject payload = Newtonsoft.Json.Linq.JObject.Parse(
                json: echo.Value.Result.Result.ToString());
            Assert.IsTrue(condition: payload.Value<bool>(key: "ok"));
            Assert.IsTrue(condition: payload.Value<bool>(key: "duplicate"));
            Assert.AreEqual(expected: "world_command", actual: payload.Value<string>(key: "tool"));
            Assert.AreEqual(expected: "spawn",
                actual: payload[propertyName: "arguments"].Value<string>(key: "command"));
        }

        [Test]
        public void DuplicatePayload_LongCanonicalArguments_AreBoundedWithMarker()
        {
            string canonicalArguments = "{\"text\":\"" + new string(c: 'x', count: 10000) + "\"}";
            Newtonsoft.Json.Linq.JObject payload = Newtonsoft.Json.Linq.JObject.Parse(
                json: ToolExecutionPolicy.BuildDuplicateNoOpPayload(toolName: "world_command",
                    canonicalArguments: canonicalArguments));

            Assert.AreEqual(expected: "world_command", actual: payload.Value<string>(key: "tool"));
            Assert.AreEqual(expected: canonicalArguments.Substring(startIndex: 0, length: 2048) + "[truncated]",
                actual: payload.Value<string>(key: "arguments"));
            Assert.IsTrue(condition: payload.Value<bool>(key: "ok"));
            Assert.IsTrue(condition: payload.Value<bool>(key: "duplicate"));
        }

        [Test]
        public void DuplicatePayload_EmptyCanonicalArguments_UsesEmptyObject()
        {
            Newtonsoft.Json.Linq.JObject payload = Newtonsoft.Json.Linq.JObject.Parse(
                json: ToolExecutionPolicy.BuildDuplicateNoOpPayload(toolName: "world_command"));

            Assert.AreEqual(expected: Newtonsoft.Json.Linq.JTokenType.Object,
                actual: payload[propertyName: "arguments"].Type);
            Assert.AreEqual(expected: "{}",
                actual: payload[propertyName: "arguments"].ToString(formatting: Newtonsoft.Json.Formatting.None));
        }

        [Test]
        public async Task Echo_RecordsSuccessfulDuplicateTrace()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "greet" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("greet", "hi"));
            Dictionary<string, object?> args = new() { { "who", "world" } };

            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet", args: args);
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);

            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet", args: args);
            Assert.AreEqual(expected: 2, actual: policy.ExecutedTraces.Count,
                message: "The echo must leave a synthetic trace");

            LlmToolCallTrace trace = policy.ExecutedTraces[index: 1];
            Assert.AreEqual(expected: "greet", actual: trace.Name);
            Assert.IsTrue(condition: trace.Success,
                message: "A no-op is not a failure: the user line must not read 'Tool call failed'");
            Assert.AreEqual(expected: "duplicate", actual: trace.Source);
        }

        [Test]
        public async Task Echo_DifferentArgs_BothExecute()
        {
            CountingMarshaler marshaler = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler),
                originalTools: new List<ILlmTool> { new StubTool { Name = "greet" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("greet", "hi"));

            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet",
                args: new Dictionary<string, object?> { { "who", "A" } });
            ToolExecutionPolicy.BatchToolCallResult second =
                await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet",
                    args: new Dictionary<string, object?> { { "who", "B" } });

            Assert.IsFalse(condition: second.AllDuplicates, message: "Different args are different calls");
            Assert.AreEqual(expected: 2, actual: marshaler.InvokeCount);
        }

        [Test]
        public async Task Echo_AllowDuplicatesGlobal_NeverSuppresses()
        {
            CountingMarshaler marshaler = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler),
                originalTools: new List<ILlmTool> { new StubTool { Name = "greet" } },
                allowDuplicateToolCalls: true, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("greet", "hi"));
            Dictionary<string, object?> args = new() { { "x", 1 } };

            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet", args: args);
            ToolExecutionPolicy.BatchToolCallResult second =
                await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "greet", args: args);

            Assert.IsFalse(condition: second.AllDuplicates,
                message: "Global AllowDuplicateToolCalls=true should never suppress");
            Assert.AreEqual(expected: 2, actual: marshaler.InvokeCount);
        }

        [Test]
        public async Task Echo_PerToolAllowDuplicates_Respected()
        {
            CountingMarshaler marshaler = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler),
                originalTools: new List<ILlmTool> { new StubTool { Name = "repeat_action", AllowDuplicates = true } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("repeat_action", "jumped"));
            Dictionary<string, object?> args = new() { { "action", "jump" } };

            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "repeat_action", args: args);
            ToolExecutionPolicy.BatchToolCallResult second =
                await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "repeat_action", args: args);

            Assert.IsFalse(condition: second.AllDuplicates, message: "Per-tool AllowDuplicates should be respected");
            Assert.AreEqual(expected: 2, actual: marshaler.InvokeCount);
        }

        // ==================== Error Counter ====================

        [Test]
        public void RecordSuccess_ResetsCounter()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            policy.RecordFailure();
            policy.RecordFailure();
            Assert.AreEqual(expected: 2, actual: policy.ConsecutiveErrors);

            policy.RecordSuccess();
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors);
        }

        [Test]
        public void RecordFailure_IncrementsCounter()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            policy.RecordFailure();
            Assert.AreEqual(expected: 1, actual: policy.ConsecutiveErrors);
            policy.RecordFailure();
            Assert.AreEqual(expected: 2, actual: policy.ConsecutiveErrors);
        }

        [Test]
        public void IsMaxErrorsReached_AtThreshold_ReturnsTrue()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 2);

            Assert.IsFalse(condition: policy.IsMaxErrorsReached);
            policy.RecordFailure();
            Assert.IsFalse(condition: policy.IsMaxErrorsReached);
            policy.RecordFailure();
            Assert.IsTrue(condition: policy.IsMaxErrorsReached);
        }

        [Test]
        public async Task Reset_ClearsEverything()
        {
            CountingMarshaler marshaler = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler),
                originalTools: new List<ILlmTool> { new StubTool { Name = "t" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("t", "ok"));

            Dictionary<string, object?> args = new() { { "a", 1 } };
            await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "t", args: args);
            policy.RecordFailure();
            policy.RecordFailure();

            policy.Reset();

            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors);
            // Same signature should execute again after reset: a new top-level request starts clean.
            ToolExecutionPolicy.BatchToolCallResult again =
                await RunSingleCallTurnAsync(policy: policy, opts: opts, name: "t", args: args);
            Assert.IsFalse(condition: again.AllDuplicates);
            Assert.AreEqual(expected: 2, actual: marshaler.InvokeCount);
        }

        // ==================== ExecuteSingleAsync ====================

        [Test]
        public async Task ExecuteSingle_ToolFound_ReturnsResult()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(("hello", "world"));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "hello");

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: result.Succeeded);
            Assert.IsNotNull(anObject: result.Result);
            Assert.AreEqual(expected: "world", actual: result.Result.Result.ToString());
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "world", actual: policy.ExecutedTraces[index: 0].Detail);
        }

        [Test]
        public async Task ExecuteSingle_NullToolResult_ReturnsExplicitPayloadWithCallId()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => null),
                options: new MEAI.AIFunctionFactoryOptions { Name = "empty_tool", Description = "Empty tool" }));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "empty_tool");

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            Assert.AreEqual(expected: fc.CallId, actual: result.Result.CallId);
            string text = result.Result.Result.ToString();
            Newtonsoft.Json.Linq.JObject json = Newtonsoft.Json.Linq.JObject.Parse(json: text);
            Assert.IsTrue(condition: json.Value<bool>(key: "ok"), message: "An empty result is not a failure signal");
            Assert.IsTrue(condition: json.Value<bool>(key: "empty"),
                message: "The envelope must say the tool returned NOTHING instead of inventing a success payload");
        }

        [Test]
        public async Task ExecuteSingle_AsyncTool_WaitsForCompletion()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);
            bool completed = false;
            Func<CancellationToken, Task<string>> func = async ct =>
            {
                await Task.Delay(millisecondsDelay: 75, cancellationToken: ct);
                completed = true;
                return "async-ok";
            };
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: func,
                options: new MEAI.AIFunctionFactoryOptions { Name = "async_tool", Description = "Async tool" }));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "async_tool");

            Stopwatch sw = Stopwatch.StartNew();
            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: opts, cancellationToken: CancellationToken.None);
            sw.Stop();

            Assert.IsTrue(condition: result.Succeeded);
            Assert.IsTrue(condition: completed);
            Assert.GreaterOrEqual(arg1: sw.ElapsedMilliseconds, arg2: 50);
            Assert.AreEqual(expected: "async-ok", actual: result.Result.Result.ToString());
        }

        [Test]
        public async Task ExecuteSingle_ToolNotFound_ReturnsFailed()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions();
            MEAI.FunctionCallContent fc = MakeToolCall(name: "nonexistent");

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: result.Succeeded);
            Assert.IsTrue(condition: result.Result.Result.ToString().Contains(value: "not found"));
        }

        [Test]
        public async Task ExecuteSingle_UnknownTool_RecordsUnknownToolTrace()
        {
            RecordingPublisher publisher = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3, traceId: "",
                eventPublisher: publisher);

            MEAI.ChatOptions opts = MakeChatOptions(("memory", "ok"));
            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "unknown_tool"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count,
                message: "Unknown tool should create exactly one trace");

            LlmToolCallTrace trace = policy.ExecutedTraces[index: 0];
            Assert.AreEqual(expected: "unknown_tool", actual: trace.Name);
            Assert.IsFalse(condition: trace.Success);
            Assert.AreEqual(expected: "unknown-tool", actual: trace.Source);

            // Documented contract: LlmToolCallFailed fires for a missing tool too. A subscriber waiting
            // for the model's hallucinated tool name must see the event, like the missing-binding branch.
            Assert.AreEqual(expected: 1, actual: publisher.Failed.Count,
                message: "Unknown tool must publish exactly one failure event");
            Assert.AreEqual(expected: "unknown_tool", actual: publisher.Failed[index: 0].tool);
            StringAssert.Contains(expected: "Unknown tool", actual: publisher.Failed[index: 0].error);
        }

        [Test]
        public async Task ExecuteSingle_KnownToolButMissingBinding_RecordsMissingTrace()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions();
            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "memory"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count,
                message: "Missing binding should create exactly one trace");

            LlmToolCallTrace trace = policy.ExecutedTraces[index: 0];
            Assert.AreEqual(expected: "memory", actual: trace.Name);
            Assert.IsFalse(condition: trace.Success);
            Assert.AreEqual(expected: "missing", actual: trace.Source);
        }

        [Test]
        public async Task ExecuteSingle_MissingRequiredArgument_ReturnsSchemaRepairError()
        {
            const string schema =
                "{\"type\":\"object\",\"properties\":{\"action\":{\"type\":\"string\",\"description\":\"One of: list, load\"}},\"required\":[\"action\"]}";

            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>
                {
                    new StubTool
                    {
                        Name = "manage_mods",
                        ParametersSchema = schema
                    }
                },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Func<string, string> func = action => $"action={action}";
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: func,
                options: new MEAI.AIFunctionFactoryOptions { Name = "manage_mods", Description = "Manage mods" }));

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "manage_mods", args: new Dictionary<string, object?>()),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            string text = result.Result.Result.ToString();
            Assert.IsFalse(condition: result.Succeeded);
            StringAssert.Contains(expected: "missing required argument(s): action", actual: text);
            StringAssert.Contains(expected: "send the call again with action (string: One of: list, load) set",
                actual: text,
                message: "the refusal names the argument with its type and description instead of dumping the schema");
            StringAssert.DoesNotContain(expected: "\"properties\"", actual: text);
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "schema-validation", actual: policy.ExecutedTraces[index: 0].Source);
        }

        private static (ToolExecutionPolicy policy, MEAI.ChatOptions options) RequiredActionPolicy()
        {
            const string schema =
                "{\"type\":\"object\",\"properties\":{\"action\":{\"type\":\"string\"}},\"required\":[\"action\"]}";
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "manage_mods", ParametersSchema = schema } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            Func<string, string> func = action => $"action=[{action}]";
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: func,
                options: new MEAI.AIFunctionFactoryOptions { Name = "manage_mods", Description = "Manage mods" }));
            return (policy, opts);
        }

        /// <summary>
        /// One rule on both paths (LlmToolRequiredArguments): an empty or whitespace string is a
        /// present value. The direct path used to reject it while call_skill_tool accepted it.
        /// </summary>
        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        public async Task ExecuteSingle_EmptyStringRequiredArgument_IsPresent(string value)
        {
            (ToolExecutionPolicy policy, MEAI.ChatOptions opts) = RequiredActionPolicy();

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "manage_mods",
                    args: new Dictionary<string, object?> { [key: "action"] = value }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            string text = result.Result.Result.ToString();
            StringAssert.DoesNotContain(expected: "missing required argument", actual: text);
            StringAssert.Contains(expected: "action=[" + value + "]", actual: text);
        }

        [Test]
        public async Task ExecuteSingle_NullRequiredArgument_IsMissing()
        {
            (ToolExecutionPolicy policy, MEAI.ChatOptions opts) = RequiredActionPolicy();

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "manage_mods", args: new Dictionary<string, object?> { [key: "action"] = null }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            StringAssert.Contains(expected: "missing required argument(s): action",
                actual: result.Result.Result.ToString());
        }

        /// <summary>
        /// A call_skill_tool call refused before binding (missing required argument of the skill tool)
        /// is visible in the call log and the warning log, like the direct schema-validation path.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_DelegatedMissingArgument_IsLoggedTracedAndActionable()
        {
            int calls = 0;
            DelegateLlmTool verdict = new(name: "submit_task_verdict", description: "Verdict",
                action: new Func<string, bool, string, string>((task_id, accepted, reason) =>
                {
                    calls++;
                    return "{\"success\":true}";
                }));
            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new[]
                { new SkillSet(name: "briefing", description: "", instructions: "", verdict) });
            StubLogger logger = new();
            ToolExecutionPolicy policy = new(logger: logger,
                settings: new StubSettings { LogToolCalls = true, LogToolCallResults = true },
                originalTools: new List<ILlmTool> { proxy }, allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: ((IAIFunctionLlmTool)proxy).CreateAIFunction());

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "call_skill_tool", args: new Dictionary<string, object?>
                {
                    [key: "tool_name"] = "submit_task_verdict",
                    [key: "arguments_json"] = "{\"task_id\":\"t1\",\"accepted\":true,\"comment\":\"ok\"}"
                }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            string text = result.Result.Result.ToString();
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 0, actual: calls);
            StringAssert.Contains(expected: "missing required argument(s): reason", actual: text);
            StringAssert.Contains(expected: "Expected parameters: task_id (string, required)", actual: text);
            Assert.AreEqual(expected: "schema-validation", actual: policy.ExecutedTraces.Single().Source);
            Assert.IsTrue(
                condition: logger.Logs.Any(l => l.StartsWith(value: "[WARN]") && l.Contains(value: "rejected")),
                message: string.Join(separator: "\n", values: logger.Logs));
            Assert.IsTrue(
                condition: logger.Logs.Any(l => l.Contains(value: "[ToolCall]") && l.Contains(value: "status=FAIL")),
                message: string.Join(separator: "\n", values: logger.Logs));
        }

        [Test]
        public async Task ExecuteSingle_TypeConversionError_AppendsSchemaRetryHint()
        {
            // F7: an argument/JSON conversion failure must carry the same compact schema + retry
            // suffix as the missing-required-argument path, so the model can fix its arguments.
            const string schema =
                "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"}},\"required\":[\"count\"]}";
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "typed_tool", ParametersSchema = schema } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(
                method: (Func<string>)(() =>
                    throw new FormatException(message: "Input string was not in a correct format.")),
                options: new MEAI.AIFunctionFactoryOptions { Name = "typed_tool", Description = "Typed tool" }));

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "typed_tool",
                    args: new Dictionary<string, object?> { { "count", "not-a-number" } }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            string text = result.Result.Result.ToString();
            StringAssert.Contains(expected: "Expected parameters: count (integer, required).", actual: text,
                message: "The parameter list from the schema must be embedded");
        }

        [Test]
        public async Task ExecuteSingle_TypeConversionError_NoSchemaRegistered_NoHintAppended()
        {
            // Conversion failure for a tool with no meaningful schema: nothing useful to append.
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "typed_tool", ParametersSchema = "{}" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(
                method: (Func<string>)(() => throw new InvalidCastException(message: "cannot convert value")),
                options: new MEAI.AIFunctionFactoryOptions { Name = "typed_tool", Description = "Typed tool" }));

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "typed_tool"), chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            StringAssert.DoesNotContain(expected: "matching this schema", actual: result.Result.Result.ToString());
        }

        [Test]
        public async Task ExecuteSingle_NonConversionError_DoesNotAppendSchemaHint()
        {
            // A genuine tool-body failure must keep its plain error - the schema hint is only for
            // argument-shape problems the model can actually fix by re-emitting arguments.
            const string schema =
                "{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"}},\"required\":[\"count\"]}";
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "typed_tool", ParametersSchema = schema } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(
                method: (Func<string>)(() => throw new InvalidOperationException(message: "world is not loaded")),
                options: new MEAI.AIFunctionFactoryOptions { Name = "typed_tool", Description = "Typed tool" }));

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "typed_tool", args: new Dictionary<string, object?> { { "count", 1 } }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            StringAssert.DoesNotContain(expected: "matching this schema", actual: result.Result.Result.ToString());
        }

        [Test]
        public void LooksLikeArgumentConversionError_ClassifiesExceptionChain()
        {
            Assert.IsTrue(condition: ToolExecutionPolicy.LooksLikeArgumentConversionError(
                ex: new FormatException(message: "bad number")));
            Assert.IsTrue(condition: ToolExecutionPolicy.LooksLikeArgumentConversionError(
                ex: new InvalidCastException(message: "cast failed")));
            Assert.IsTrue(condition: ToolExecutionPolicy.LooksLikeArgumentConversionError(
                ex: new ArgumentException(message: "wrong arg")));
            Assert.IsTrue(condition: ToolExecutionPolicy.LooksLikeArgumentConversionError(
                ex: new Newtonsoft.Json.JsonReaderException(message: "unexpected token")));
            Assert.IsTrue(condition: ToolExecutionPolicy.LooksLikeArgumentConversionError(
                    ex: new Exception(message: "Unable to CONVERT value to Int32")),
                message: "Message-based detection must be case-insensitive");
            Assert.IsTrue(condition: ToolExecutionPolicy.LooksLikeArgumentConversionError(
                    ex: new InvalidOperationException(message: "wrapper",
                        innerException: new FormatException(message: "inner"))),
                message: "Inner exceptions must be inspected (MEAI wraps the real conversion failure)");
            Assert.IsFalse(condition: ToolExecutionPolicy.LooksLikeArgumentConversionError(
                ex: new InvalidOperationException(message: "world is not loaded")));
            // An infrastructure null argument (the observed one is ArgumentNullException("format")
            // from a serializer) is NOT a shape mismatch of the model's arguments: the schema hint
            // must not be attached, because "re-send JSON matching the schema" would not have helped.
            Assert.IsFalse(condition: ToolExecutionPolicy.LooksLikeArgumentConversionError(
                ex: new ArgumentNullException(paramName: "format")));
        }

        [Test]
        public async Task ExecuteSingle_UsesToolInvocationMarshaler_WhenProvided()
        {
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings().WithToolMarshaler(marshaler: countingMarshaler);

            ToolExecutionPolicy policy =
                new(logger: new StubLogger(), settings: settings, originalTools: new List<ILlmTool>(),
                    allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(("hello", "world"));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "hello");

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: countingMarshaler.InvokeCount);
        }

        // ==================== Parse-error guard ====================

        [Test]
        public async Task ExecuteSingle_ParseErrorMarker_ShortCircuitsWithoutInvoking()
        {
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings().WithToolMarshaler(marshaler: countingMarshaler);

            ToolExecutionPolicy policy =
                new(logger: new StubLogger(), settings: settings, originalTools: new List<ILlmTool>(),
                    allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            // Tool has no required params, so required-arg validation would otherwise pass.
            MEAI.ChatOptions opts = MakeChatOptions(("noargs", "should-not-run"));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "noargs", args: new Dictionary<string, object?>
            {
                { ToolCallArgumentMarkers.RawArgumentsKey, "{\"x\": 1" },
                { ToolCallArgumentMarkers.ParseErrorKey, true }
            });

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded, message: "Parse-error marker must not execute the tool");
            Assert.AreEqual(expected: 0, actual: countingMarshaler.InvokeCount,
                message: "Real tool must never be invoked");
            string text = result.Result.Result.ToString();
            StringAssert.Contains(expected: "truncated or malformed", actual: text);
            StringAssert.Contains(expected: "Retry the same tool call", actual: text);
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "parse-error", actual: policy.ExecutedTraces[index: 0].Source);
        }

        [Test]
        public async Task ExecuteSingle_ValidArgsWithoutMarker_StillExecutes()
        {
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings().WithToolMarshaler(marshaler: countingMarshaler);

            ToolExecutionPolicy policy =
                new(logger: new StubLogger(), settings: settings, originalTools: new List<ILlmTool>(),
                    allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(("noargs", "ran-ok"));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "noargs", args: new Dictionary<string, object?>
            {
                { "x", 1 }
            });

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded, message: "Normal args should execute the tool");
            Assert.AreEqual(expected: 1, actual: countingMarshaler.InvokeCount);
            Assert.AreEqual(expected: "ran-ok", actual: result.Result.Result.ToString());
        }

        // ==================== ExecuteBatchAsync ====================

        [Test]
        public async Task ExecuteBatch_AllSucceed_ResetsErrorCounter()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);

            policy.RecordFailure(); // Pre-existing failure
            Assert.AreEqual(expected: 1, actual: policy.ConsecutiveErrors);

            MEAI.ChatOptions opts = MakeChatOptions(("tool_a", "ok"));
            List<MEAI.FunctionCallContent> calls = new() { MakeToolCall(name: "tool_a") };

            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: "ok",
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).Result.ToString());
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "Success should reset error counter");
        }

        [Test]
        public async Task ExecuteBatch_Echo_ReturnsStructuredNoOp_NotAFailure()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object> args = new() { { "x", 1 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));
            List<MEAI.FunctionCallContent> calls = new() { MakeToolCall(name: "dup", args: args) };

            // First call succeeds
            ToolExecutionPolicy.BatchToolCallResult batch1 =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: batch1.AnyFailed);

            // Second identical call is an echo: the documented contract is a structured no-op the model
            // can understand, not a FAIL that moves the abort counter.
            MEAI.FunctionCallContent echoCall = MakeToolCall(name: "dup", args: args);
            ToolExecutionPolicy.BatchToolCallResult batch2 = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { echoCall }, chatOptions: opts,
                cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: batch2.AnyFailed, message: "An echo is not a failure");
            Assert.IsFalse(condition: batch2.AllFailed);
            Assert.IsTrue(condition: batch2.AllDuplicates);
            Assert.AreEqual(expected: echoCall.CallId,
                actual: ((MEAI.FunctionResultContent)batch2.Results[index: 0]).CallId);
            Assert.IsTrue(condition: IsDuplicateNoOp(content: batch2.Results[index: 0]));
        }

        [Test]
        public async Task ExecuteBatch_EchoOnlyTurns_NeverMoveTheErrorCounter()
        {
            // Defect: three identical repeats used to be three "failed iterations" and aborted the
            // turn ("show me the card again" → abort). An echo-only turn is neither progress nor an
            // error: the counter is left exactly where it was; the roundtrip cap bounds a model that
            // echoes forever.
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object> args = new() { { "x", 1 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));

            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "dup", args: args) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "First (non-duplicate) call must not count as a failure");

            for (int i = 0; i < 5; i++)
            {
                ToolExecutionPolicy.BatchToolCallResult echo = await policy.ExecuteBatchAsync(
                    toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "dup", args: args) },
                    chatOptions: opts, cancellationToken: CancellationToken.None);
                Assert.IsTrue(condition: echo.AllDuplicates);
                Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                    message: $"Echo {i + 1} must not move the error counter");
                Assert.IsFalse(condition: policy.IsMaxErrorsReached,
                    message: "Echoes alone must never reach the abort threshold");
            }

            // ...and an echo does not RESET a counter either: it is not progress.
            policy.RecordFailure();
            policy.RecordFailure();
            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "dup", args: args) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 2, actual: policy.ConsecutiveErrors,
                message: "An echo-only turn leaves the counter untouched");
        }

        [Test]
        public async Task ExecuteBatch_IntraBatchIdenticalCalls_AllExecute()
        {
            // "Spawn tree x3" in ONE turn is a legitimate request: intra-batch repeats must all
            // execute (Claude/Cursor parity). Only the CROSS-turn whole-batch echo is suppressed.
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings
            {
                MaxParallelToolCalls = 1
            }.WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object?> args = new() { { "x", 1 } };
            MEAI.FunctionCallContent first = MakeToolCall(name: "dup", args: args);
            MEAI.FunctionCallContent second = MakeToolCall(name: "dup", args: args);
            MEAI.FunctionCallContent third = MakeToolCall(name: "dup", args: args);
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));

            ToolExecutionPolicy.BatchToolCallResult batch = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { first, second, third },
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: batch.AnyFailed, message: "Identical calls within ONE batch are all legitimate");
            Assert.AreEqual(expected: 3, actual: countingMarshaler.InvokeCount,
                message: "Every identical intra-batch call must execute");
            Assert.AreEqual(expected: first.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).CallId);
            Assert.AreEqual(expected: second.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).CallId);
            Assert.AreEqual(expected: third.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 2]).CallId);
            foreach (MEAI.AIContent content in batch.Results)
                Assert.AreEqual(expected: "ok", actual: ((MEAI.FunctionResultContent)content).Result.ToString());
        }

        [Test]
        public async Task ExecuteBatch_IntraBatchIdenticalCalls_CrossTurnEchoStillBlocked()
        {
            // The cross-turn whole-batch echo guard must survive the intra-batch relaxation: a model
            // re-sending the exact same (repeated) batch NEXT turn is still suppressed as an echo.
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings
            {
                MaxParallelToolCalls = 1
            }.WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object?> args = new() { { "x", 1 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));

            ToolExecutionPolicy.BatchToolCallResult firstTurn = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent>
                    { MakeToolCall(name: "dup", args: args), MakeToolCall(name: "dup", args: args) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: firstTurn.AnyFailed);
            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount);

            ToolExecutionPolicy.BatchToolCallResult echoTurn = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent>
                    { MakeToolCall(name: "dup", args: args), MakeToolCall(name: "dup", args: args) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: echoTurn.AllDuplicates,
                message: "Identical batch re-sent in a later turn is an echo");
            Assert.IsFalse(condition: echoTurn.AnyFailed,
                message: "Every slot of a cross-turn echo batch is a no-op, not a failure");
            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount,
                message: "The echo turn must not invoke the tool again");
            Assert.IsTrue(condition: IsDuplicateNoOp(content: echoTurn.Results[index: 0]));
            Assert.IsTrue(condition: IsDuplicateNoOp(content: echoTurn.Results[index: 1]));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task JsonElementArguments_DistinctValuesExecuteAndOnlyTrueEchoIsSuppressed(bool streaming)
        {
            int invocations = 0;
            DelegateLlmTool tool = new(name: "spawn", description: "Spawn an object", action: (Func<string>)(() =>
            {
                invocations++;
                return "ok";
            }));
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: new CoreAISettingsOptions(),
                originalTools: new ILlmTool[] { tool }, allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };
            string[] calls =
            {
                "{\"name\":\"A\",\"x\":1,\"shape\":{\"sizes\":[1,2]}}",
                "{\"name\":\"B\",\"x\":1,\"shape\":{\"sizes\":[1,2]}}",
                "{\"name\":\"B\",\"x\":2,\"shape\":{\"sizes\":[1,2]}}",
                "{\"name\":\"B\",\"x\":2,\"shape\":{\"sizes\":[1,3]}}",
                "{\"shape\":{\"sizes\":[1,3]},\"x\":2,\"name\":\"B\"}"
            };
            for (int i = 0; i < calls.Length; i++)
            {
                Dictionary<string, object> arguments =
                    System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(json: calls[i]);
                MEAI.FunctionCallContent call = new(callId: "call_" + i, name: "spawn", arguments: arguments);
                if (streaming)
                {
                    ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
                    await policy.ExecuteStreamedAsync(turn: turn, fc: call, chatOptions: options,
                        cancellationToken: CancellationToken.None);
                    await policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: CancellationToken.None);
                }
                else
                {
                    ToolExecutionPolicy.BatchToolCallResult result = await policy.ExecuteBatchAsync(
                        toolCalls: new List<MEAI.FunctionCallContent> { call }, chatOptions: options,
                        cancellationToken: CancellationToken.None);
                    Assert.IsFalse(condition: result.AnyFailed);
                    Assert.AreEqual(expected: i == calls.Length - 1, actual: result.AllDuplicates);
                }

                Assert.AreEqual(expected: Math.Min(val1: i + 1, val2: 4), actual: invocations,
                    message: "Distinct string, number and nested argument values must reach the tool.");
            }

            LlmToolCallTrace echo = policy.ExecutedTraces.Last();
            Assert.AreEqual(expected: "duplicate", actual: echo.Source);
            Newtonsoft.Json.Linq.JObject payload = Newtonsoft.Json.Linq.JObject.Parse(json: echo.Detail);
            Assert.AreEqual(expected: "B", actual: (string)payload[propertyName: "arguments"][key: "name"]);
            Assert.AreEqual(expected: 2, actual: (int)payload[propertyName: "arguments"][key: "x"]);
            Assert.AreEqual(expected: 3,
                actual: (int)payload[propertyName: "arguments"][key: "shape"][key: "sizes"][key: 1]);
        }

        [Test]
        public async Task ExecuteBatch_EchoKeyIsPerCall_NotPerBatch()
        {
            // Defect: the echo key used to be the COMBINED batch signature. Turn 1 = [A], turn 2 = [A, B]
            // produced a new combined key, so A ran a second time — a double world mutation the tool
            // author was told not to guard against ("no tool-side idempotency key needed").
            CountingMarshaler countingMarshaler = new();
            StubSettings settings =
                new StubSettings { MaxParallelToolCalls = 1 }.WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "spawn" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("spawn", "ok"));
            Dictionary<string, object?> argsA = new() { { "name", "A" } };
            Dictionary<string, object?> argsB = new() { { "name", "B" } };

            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "spawn", args: argsA) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 1, actual: countingMarshaler.InvokeCount);

            MEAI.FunctionCallContent echoedA = MakeToolCall(name: "spawn", args: argsA);
            MEAI.FunctionCallContent freshB = MakeToolCall(name: "spawn", args: argsB);
            ToolExecutionPolicy.BatchToolCallResult mixed = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { echoedA, freshB }, chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount,
                message: "Only B may execute; A already succeeded last turn");
            Assert.IsFalse(condition: mixed.AnyFailed);
            Assert.IsFalse(condition: mixed.AllDuplicates, message: "B was real work");
            Assert.AreEqual(expected: echoedA.CallId,
                actual: ((MEAI.FunctionResultContent)mixed.Results[index: 0]).CallId);
            Assert.IsTrue(condition: IsDuplicateNoOp(content: mixed.Results[index: 0]),
                message: "A is answered with the no-op");
            Assert.AreEqual(expected: "ok",
                actual: ((MEAI.FunctionResultContent)mixed.Results[index: 1]).Result.ToString());

            // The reverse shape: turn 1 = [A, B], turn 2 = [A] alone is an echo of A.
            ToolExecutionPolicy.BatchToolCallResult aloneAgain = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "spawn", args: argsB) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: aloneAgain.AllDuplicates,
                message: "B succeeded in the mixed turn, so B alone is an echo");
            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount);
        }

        [Test]
        public async Task ExecuteBatch_AllowDuplicatesMutatingBuiltIn_IsExemptFromEchoCheck()
        {
            // Defect: the flag was silently ignored for names in the built-in mutating list, so
            // "run this code again" on execute_lua got "duplicate, skipped" plus a FAIL. The author's
            // flag means what the docs say: the tool is excluded from the echo check entirely.
            CountingMarshaler countingMarshaler = new();
            StubSettings settings =
                new StubSettings { MaxParallelToolCalls = 1 }.WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "execute_lua", AllowDuplicates = true } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("execute_lua", "ran"));
            Dictionary<string, object?> args = new() { { "code", "print(1)" } };

            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "execute_lua", args: args) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult again = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "execute_lua", args: args) },
                chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount,
                message: "AllowDuplicates must be honoured for a mutating built-in too");
            Assert.IsFalse(condition: again.AllDuplicates);
            Assert.IsFalse(condition: again.AnyFailed);
            Assert.AreEqual(expected: "ran",
                actual: ((MEAI.FunctionResultContent)again.Results[index: 0]).Result.ToString());
        }

        // ==================== Streamed turn (execute-as-you-stream) ====================

        [Test]
        public async Task StreamedTurn_ExecutesCallsOneByOne_TurnResultMatchesBatchShape()
        {
            // MaxParallelToolCalls pinned to 1: this test exercises the sequential streamed path
            // (the pre-parallel semantics), where every call executes inline as it arrives.
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "tool_a" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            policy.RecordFailure(); // pre-existing failure must be reset by a clean turn

            MEAI.ChatOptions opts = MakeChatOptions(("tool_a", "ok"));
            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();

            MEAI.FunctionCallContent first =
                MakeToolCall(name: "tool_a", args: new Dictionary<string, object?> { { "x", 1 } });
            MEAI.FunctionCallContent second =
                MakeToolCall(name: "tool_a", args: new Dictionary<string, object?> { { "x", 2 } });
            ToolExecutionPolicy.ToolCallResult? r1 =
                await policy.ExecuteStreamedAsync(turn: turn, fc: first, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: r1.HasValue, message: "Sequential mode must return the executed result inline.");
            Assert.IsTrue(condition: r1.Value.Succeeded, message: "First call must execute immediately.");
            Assert.AreEqual(expected: 1, actual: policy.ConsecutiveErrors,
                message: "Per-call streamed execution must NOT touch the consecutive-error counter mid-turn.");

            await policy.ExecuteStreamedAsync(turn: turn, fc: second, chatOptions: opts,
                cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult batch = policy.CompleteStreamedTurn(turn: turn);

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: 2, actual: batch.Results.Count);
            Assert.AreEqual(expected: first.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).CallId);
            Assert.AreEqual(expected: second.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).CallId);
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "A clean streamed turn records ONE success, like a batch.");
        }

        [Test]
        public async Task StreamedTurn_IntraTurnIdenticalCalls_AllExecute()
        {
            // Batch parity with ExecuteBatch_IntraBatchIdenticalCalls_AllExecute: "spawn tree x3"
            // streamed call-by-call must execute every repeat; only cross-turn echoes are suppressed.
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings { MaxParallelToolCalls = 1 }
                .WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object?> args = new() { { "x", 1 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));
            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();

            ToolExecutionPolicy.ToolCallResult? r1 =
                await policy.ExecuteStreamedAsync(turn: turn, fc: MakeToolCall(name: "dup", args: args),
                    chatOptions: opts, cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.ToolCallResult? r2 =
                await policy.ExecuteStreamedAsync(turn: turn, fc: MakeToolCall(name: "dup", args: args),
                    chatOptions: opts, cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult batch = policy.CompleteStreamedTurn(turn: turn);

            Assert.IsTrue(condition: r1.HasValue && r1.Value.Succeeded);
            Assert.IsTrue(condition: r2.HasValue && r2.Value.Succeeded,
                message: "An exact repeat WITHIN the same turn is a legitimate request and must execute.");
            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount,
                message: "Both identical intra-turn calls must run.");
            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.IsFalse(condition: policy.ExecutedTraces.Any(t => t.Source == "duplicate"),
                message: "No duplicate trace may be recorded for intra-turn repeats.");
        }

        [Test]
        public async Task StreamedTurn_AllFailed_RecordsOneConsecutiveError()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("known", "ok"));

            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: turn, fc: MakeToolCall(name: "unknown_a"), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            await policy.ExecuteStreamedAsync(turn: turn, fc: MakeToolCall(name: "unknown_b"), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult batch = policy.CompleteStreamedTurn(turn: turn);

            Assert.IsTrue(condition: batch.AnyFailed);
            Assert.IsTrue(condition: batch.AllFailed);
            Assert.AreEqual(expected: 1, actual: policy.ConsecutiveErrors,
                message: "A fully failed streamed turn records exactly ONE failure, like a failed batch.");
        }

        [Test]
        public async Task StreamedTurn_EchoOfWholeTurn_LaterIdenticalBatchIsBlocked()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            Dictionary<string, object?> args = new() { { "x", 1 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));

            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: turn, fc: MakeToolCall(name: "dup", args: args), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: turn);

            // The exact same call sent again through the CLASSIC path must be caught as an echo —
            // CompleteStreamedTurn registered the call's per-call signature.
            ToolExecutionPolicy.BatchToolCallResult echo = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "dup", args: args) },
                chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: echo.AllDuplicates,
                message: "A later identical batch must be answered as an echo of the streamed turn.");
            Assert.IsFalse(condition: echo.AnyFailed);
        }

        [Test]
        public async Task StreamedTurn_CrossTurnEchoOfSingleCall_SuppressedBeforeExecuting()
        {
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings { MaxParallelToolCalls = 1 }
                .WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            Dictionary<string, object?> args = new() { { "x", 1 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));

            ToolExecutionPolicy.StreamedTurn first = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: first, fc: MakeToolCall(name: "dup", args: args), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: first);

            // The model re-issues the identical single call in the NEXT streamed turn (an echo).
            // Batch parity: a one-call batch registers the call's own signature, so the classic
            // path would suppress this — the streamed path must too, WITHOUT invoking the tool.
            ToolExecutionPolicy.StreamedTurn second = policy.BeginStreamedTurn();
            ToolExecutionPolicy.ToolCallResult? echo = await policy.ExecuteStreamedAsync(
                turn: second, fc: MakeToolCall(name: "dup", args: args), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: second);

            Assert.IsTrue(condition: echo.HasValue,
                message: "Suppressed duplicates return their result inline in every mode.");
            Assert.IsTrue(condition: echo.Value.Succeeded,
                message: "The echo no-op is ok:true for the model, not a failure.");
            Assert.IsTrue(condition: IsDuplicateNoOp(content: echo.Value.Result));
            Assert.AreEqual(expected: 1, actual: countingMarshaler.InvokeCount,
                message: "The echo must not invoke the tool again.");
        }

        [Test]
        public async Task StreamedTurn_MultiCallEchoTurn_SuppressedPerCallBeforeExecuting()
        {
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings { MaxParallelToolCalls = 1 }
                .WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            Dictionary<string, object?> argsA = new() { { "x", 1 } };
            Dictionary<string, object?> argsB = new() { { "x", 2 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));

            ToolExecutionPolicy.StreamedTurn first = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: first, fc: MakeToolCall(name: "dup", args: argsA),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            await policy.ExecuteStreamedAsync(turn: first, fc: MakeToolCall(name: "dup", args: argsB),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: first);
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "A clean first multi-call turn records a success.");

            // The model echoes the exact same TWO-call turn. With a per-call key each call is
            // recognized the moment it arrives — nothing re-executes, and the turn is an echo-only
            // turn: no failure recorded (it is not an error), no success either (it is not progress).
            ToolExecutionPolicy.StreamedTurn second = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: second, fc: MakeToolCall(name: "dup", args: argsA),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            await policy.ExecuteStreamedAsync(turn: second, fc: MakeToolCall(name: "dup", args: argsB),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult echo = policy.CompleteStreamedTurn(turn: second);

            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount,
                message: "A multi-call echo must be caught per call BEFORE executing, in the streamed path too.");
            Assert.IsTrue(condition: echo.AllDuplicates);
            Assert.IsFalse(condition: echo.AnyFailed, message: "The echo turn is answered with no-ops, not failures.");
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "An echo-only turn does not move the error counter.");
            Assert.IsTrue(condition: IsDuplicateNoOp(content: echo.Results[index: 0]));
            Assert.IsTrue(condition: IsDuplicateNoOp(content: echo.Results[index: 1]));
        }

        [Test]
        public async Task StreamedTurn_RepeatedEchoTurns_NeverExecuteAndNeverTripTheErrorGuard()
        {
            const int maxConsecutiveErrors = 3;
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings { MaxParallelToolCalls = 1 }
                .WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: maxConsecutiveErrors);
            Dictionary<string, object?> argsA = new() { { "x", 1 } };
            Dictionary<string, object?> argsB = new() { { "x", 2 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));

            // First (non-echo) cycle executes cleanly.
            ToolExecutionPolicy.StreamedTurn first = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: first, fc: MakeToolCall(name: "dup", args: argsA),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            await policy.ExecuteStreamedAsync(turn: first, fc: MakeToolCall(name: "dup", args: argsB),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: first);
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors);

            // A model stuck echoing the same batch: every cycle is answered with no-ops, executes
            // nothing, and is NOT an error — the consecutive-error guard stays for real failures; the
            // roundtrip cap is what bounds a model that keeps echoing.
            for (int i = 1; i <= maxConsecutiveErrors + 1; i++)
            {
                ToolExecutionPolicy.StreamedTurn echo = policy.BeginStreamedTurn();
                await policy.ExecuteStreamedAsync(turn: echo, fc: MakeToolCall(name: "dup", args: argsA),
                    chatOptions: opts, cancellationToken: CancellationToken.None);
                await policy.ExecuteStreamedAsync(turn: echo, fc: MakeToolCall(name: "dup", args: argsB),
                    chatOptions: opts, cancellationToken: CancellationToken.None);
                ToolExecutionPolicy.BatchToolCallResult result = policy.CompleteStreamedTurn(turn: echo);

                Assert.IsTrue(condition: result.AllDuplicates, message: $"Echo cycle {i} is an echo-only turn.");
                Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount,
                    message: $"Echo cycle {i} must not execute anything.");
                Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                    message: $"Echo cycle {i} must not move the error counter.");
                Assert.IsFalse(condition: policy.IsMaxErrorsReached);
            }
        }

        [Test]
        public async Task StreamedTurn_NonEchoSecondTurn_StillRecordsSuccess()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));

            ToolExecutionPolicy.StreamedTurn first = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(
                turn: first, fc: MakeToolCall(name: "dup", args: new Dictionary<string, object?> { { "x", 1 } }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);
            await policy.ExecuteStreamedAsync(
                turn: first, fc: MakeToolCall(name: "dup", args: new Dictionary<string, object?> { { "x", 2 } }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: first);
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors);

            // One argument differs, so the combined turn signature is new: this is progress, not an
            // echo, and the turn must record a success exactly as before the whole-turn echo guard.
            ToolExecutionPolicy.StreamedTurn second = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(
                turn: second, fc: MakeToolCall(name: "dup", args: new Dictionary<string, object?> { { "x", 1 } }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);
            await policy.ExecuteStreamedAsync(
                turn: second, fc: MakeToolCall(name: "dup", args: new Dictionary<string, object?> { { "x", 3 } }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult batch = policy.CompleteStreamedTurn(turn: second);

            Assert.IsFalse(condition: batch.AnyFailed,
                message: "A non-echo turn with one changed argument must not be flagged.");
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "A successful non-echo turn must keep the consecutive-error counter at zero.");
        }

        [Test]
        public async Task StreamedTurn_AllowDuplicatesTool_RepeatsExecute()
        {
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings { MaxParallelToolCalls = 1 }
                .WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "repeat_action", AllowDuplicates = true } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object?> args = new() { { "x", 1 } };
            MEAI.ChatOptions opts = MakeChatOptions(("repeat_action", "ok"));
            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();

            ToolExecutionPolicy.ToolCallResult? r1 = await policy.ExecuteStreamedAsync(
                turn: turn, fc: MakeToolCall(name: "repeat_action", args: args), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.ToolCallResult? r2 = await policy.ExecuteStreamedAsync(
                turn: turn, fc: MakeToolCall(name: "repeat_action", args: args), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: turn);

            Assert.IsTrue(condition: r1.HasValue && r1.Value.Succeeded);
            Assert.IsTrue(condition: r2.HasValue && r2.Value.Succeeded,
                message: "AllowDuplicates tools may repeat exactly, streamed or batched.");
            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount);
        }

        [Test]
        public async Task ExecuteBatch_CrossTurnEcho_UsesRepairedCanonicalName()
        {
            // Casing variants of the same canonical tool name must collide in the CROSS-turn echo
            // guard: a turn re-sending "memory" after last turn's "MEMORY" (same args) is an echo.
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings
            {
                MaxParallelToolCalls = 1
            }.WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object?> args = new() { { "slot", "same" } };
            MEAI.FunctionCallContent first = MakeToolCall(name: "MEMORY", args: args);
            MEAI.FunctionCallContent second = MakeToolCall(name: "memory", args: args);
            MEAI.ChatOptions opts = MakeChatOptions(("memory", "saved"));

            ToolExecutionPolicy.BatchToolCallResult firstTurn = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { first }, chatOptions: opts,
                cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: firstTurn.AnyFailed);
            Assert.AreEqual(expected: 1, actual: countingMarshaler.InvokeCount);
            Assert.AreEqual(expected: "saved",
                actual: ((MEAI.FunctionResultContent)firstTurn.Results[index: 0]).Result.ToString());

            ToolExecutionPolicy.BatchToolCallResult echoTurn = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { second }, chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 1, actual: countingMarshaler.InvokeCount,
                message: "Casing variants of the same canonical tool name should collide in the echo guard");
            Assert.IsTrue(condition: echoTurn.AllDuplicates);
            Assert.IsFalse(condition: echoTurn.AnyFailed);
            Assert.AreEqual(expected: second.CallId,
                actual: ((MEAI.FunctionResultContent)echoTurn.Results[index: 0]).CallId);
            Assert.IsTrue(condition: IsDuplicateNoOp(content: echoTurn.Results[index: 0]));
        }

        [Test]
        public async Task ExecuteBatch_RepeatedMixedBatch_StillExecutesAllowDuplicatesTool()
        {
            int repeatCount = 0;
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => "fixed-ok"),
                options: new MEAI.AIFunctionFactoryOptions { Name = "fixed", Description = "Fixed tool" }));
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => $"repeat-{++repeatCount}"),
                options: new MEAI.AIFunctionFactoryOptions { Name = "repeat", Description = "Repeat tool" }));

            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool>
                {
                    new StubTool { Name = "fixed" },
                    new StubTool { Name = "repeat", AllowDuplicates = true }
                },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object?> fixedArgs = new() { { "x", 1 } };
            Dictionary<string, object?> repeatArgs = new() { { "x", 1 } };
            ToolExecutionPolicy.BatchToolCallResult firstBatch = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent>
                {
                    MakeToolCall(name: "fixed", args: fixedArgs),
                    MakeToolCall(name: "repeat", args: repeatArgs)
                },
                chatOptions: opts,
                cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: firstBatch.AnyFailed);

            MEAI.FunctionCallContent fixedAgain = MakeToolCall(name: "fixed", args: fixedArgs);
            MEAI.FunctionCallContent repeatAgain = MakeToolCall(name: "repeat", args: repeatArgs);
            ToolExecutionPolicy.BatchToolCallResult secondBatch = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { fixedAgain, repeatAgain },
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: secondBatch.AnyFailed, message: "The echoed slot is a no-op, not a failure");
            Assert.IsFalse(condition: secondBatch.AllDuplicates,
                message: "AllowDuplicates call must still run in a repeated mixed batch");
            Assert.AreEqual(expected: fixedAgain.CallId,
                actual: ((MEAI.FunctionResultContent)secondBatch.Results[index: 0]).CallId);
            Assert.IsTrue(condition: IsDuplicateNoOp(content: secondBatch.Results[index: 0]));
            Assert.AreEqual(expected: repeatAgain.CallId,
                actual: ((MEAI.FunctionResultContent)secondBatch.Results[index: 1]).CallId);
            Assert.AreEqual(expected: "repeat-2",
                actual: ((MEAI.FunctionResultContent)secondBatch.Results[index: 1]).Result.ToString());
        }

        [Test]
        public async Task ExecuteBatch_ToolFailure_DebugLog_RecordsFailStatusAndResultDetail()
        {
            StubLogger logger = new();
            StubSettings settings = new() { LogToolCalls = true, LogToolCallResults = true };
            ToolExecutionPolicy policy = new(logger: logger, settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "manage_mods" } },
                allowDuplicateToolCalls: false, roleId: "Agent", maxConsecutiveErrors: 3);

            // Tool returns a structured failure with a real reason.
            MEAI.ChatOptions opts = MakeChatOptions(("manage_mods",
                "{\"success\":false,\"message\":\"attempt to index a function value\"}"));
            List<MEAI.FunctionCallContent> calls = new() { MakeToolCall(name: "manage_mods") };

            await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(
                condition: logger.Logs.Any(l =>
                    l.Contains(value: "[ToolCall]") && l.Contains(value: "tool=manage_mods") &&
                    l.Contains(value: "status=FAIL") && l.Contains(value: "attempt to index a function value")),
                message: "Tool-call debug log must record the tool name, FAIL status, and the result detail.\n" +
                         string.Join(separator: "\n", values: logger.Logs));
        }

        [Test]
        public async Task ExecuteBatch_ToolSuccess_DebugLog_RecordsOkStatus()
        {
            StubLogger logger = new();
            StubSettings settings = new() { LogToolCalls = true };
            ToolExecutionPolicy policy = new(logger: logger, settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "manage_mods" } },
                allowDuplicateToolCalls: false, roleId: "Agent", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(("manage_mods", "{\"success\":true}"));
            List<MEAI.FunctionCallContent> calls = new() { MakeToolCall(name: "manage_mods") };

            await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(
                condition: logger.Logs.Any(l =>
                    l.Contains(value: "[ToolCall]") && l.Contains(value: "tool=manage_mods") &&
                    l.Contains(value: "status=OK")),
                message: "Tool-call debug log must record an OK status for a successful tool call.\n" +
                         string.Join(separator: "\n", values: logger.Logs));
        }

        // ==================== BuildMaxErrorsResponse ====================

        [Test]
        public async Task BuildMaxErrorsResponse_IsPlainProseNamingTheLastFailure_NeverRawJson()
        {
            // Defect: the terminal response used to be {"error":"Agent aborted ..."} — a service JSON
            // shown to the user as the assistant's reply.
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = MakeChatOptions(("broken", "{\"Success\":false,\"Error\":\"world not loaded\"}"));
            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "broken") },
                chatOptions: opts, cancellationToken: CancellationToken.None);

            MEAI.ChatResponse response = policy.BuildMaxErrorsResponse();
            Assert.IsNotNull(anObject: response);
            string text = response.Text;
            Assert.IsFalse(condition: text.TrimStart().StartsWith(value: "{"),
                message: "The user must never see a raw service JSON: " + text);
            StringAssert.Contains(expected: "3 tool calls in a row failed", actual: text);
            StringAssert.Contains(expected: "broken", actual: text,
                message: "The last failing tool is named so the user knows what broke");
            StringAssert.Contains(expected: "world not loaded", actual: text);
        }

        [Test]
        public async Task BuildMaxErrorsResponse_LongFailureDetail_ClippedWithCount_AndLogged()
        {
            StubLogger logger = new();
            ToolExecutionPolicy policy = new(logger: logger, settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);
            string error = "{\"Success\":false,\"Error\":\"" + new string(c: 'w', count: 400) + "\"}";
            MEAI.ChatOptions opts = MakeChatOptions(("broken", error));
            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "broken") },
                chatOptions: opts, cancellationToken: CancellationToken.None);

            string text = policy.BuildMaxErrorsResponse().Text;

            StringAssert.Contains(expected: "…[+", actual: text);
            StringAssert.DoesNotContain(expected: new string(c: 'w', count: 300), actual: text);
            Assert.IsTrue(condition: logger.Logs.Any(l =>
                    l.Contains(value: "Stop reply: last failure detail of 'broken' clipped") &&
                    l.Contains(value: "-> 200 kept")),
                message: string.Join(separator: "\n", values: logger.Logs));
        }

        // ==================== TryRepairToolName ====================

        [Test]
        public void TryRepairToolName_ExactMatch_ReturnsSameFc()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.FunctionCallContent fc = MakeToolCall(name: "memory");
            MEAI.FunctionCallContent repaired = policy.TryRepairToolName(fc: fc);

            Assert.IsNotNull(anObject: repaired);
            Assert.AreEqual(expected: "memory", actual: repaired.Name, message: "Exact match should be returned as-is");
            Assert.AreSame(expected: fc, actual: repaired, message: "Should return the same instance for exact match");
        }

        [Test]
        public void TryRepairToolName_WrongCase_ReturnsRepaired()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.FunctionCallContent fc = MakeToolCall(name: "MEMORY");
            MEAI.FunctionCallContent repaired = policy.TryRepairToolName(fc: fc);

            Assert.IsNotNull(anObject: repaired, message: "Should repair wrong casing");
            Assert.AreEqual(expected: "memory", actual: repaired.Name,
                message: "Name should be corrected to registered casing");
            Assert.AreNotSame(expected: fc, actual: repaired, message: "Should return new instance with repaired name");
        }

        [Test]
        public void TryRepairToolName_MixedCase_ReturnsRepaired()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "spawn_quiz" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.FunctionCallContent repaired = policy.TryRepairToolName(fc: MakeToolCall(name: "Spawn_Quiz"));
            Assert.IsNotNull(anObject: repaired);
            Assert.AreEqual(expected: "spawn_quiz", actual: repaired.Name);
        }

        [Test]
        public void TryRepairToolName_UnknownTool_ReturnsNull()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.FunctionCallContent result =
                policy.TryRepairToolName(fc: MakeToolCall(name: "completely_unknown_tool_xyz"));
            Assert.IsNull(anObject: result, message: "Unknown tool should return null");
        }

        [Test]
        public void TryRepairToolName_AmbiguousCaseInsensitiveMatch_ReturnsNull()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>
                {
                    new StubTool { Name = "Tool" },
                    new StubTool { Name = "tool" }
                },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.FunctionCallContent result = policy.TryRepairToolName(fc: MakeToolCall(name: "TOOL"));
            Assert.IsNull(anObject: result, message: "Ambiguous case-insensitive matches must fail closed");
        }

        [Test]
        public void TryRepairToolName_NullFc_ReturnsNull()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Assert.IsNull(anObject: policy.TryRepairToolName(fc: null));
        }

        [Test]
        public async Task ExecuteSingle_WrongCaseName_IsRepaired()
        {
            // Model called "MEMORY" but tool is registered as "memory"
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(("memory", "Memory saved"));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "MEMORY"); // wrong casing from model

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: opts, cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: result.Succeeded, message: "Tool should succeed after name repair");
        }

        [Test]
        public async Task ExecuteSingle_TrulyUnknownTool_ReturnsFailed()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(("memory", "ok"));
            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "totally_unknown"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            Assert.IsTrue(condition: result.Result.Result.ToString().Contains(value: "Unknown tool") ||
                                     result.Result.Result.ToString().Contains(value: "not found"),
                message: "Error message should mention the unknown tool");
        }

        // ==================== ComputeBackoff (LoggingLlmClientDecorator) ====================

        [Test]
        public void ComputeBackoff_ZeroAttempt_WithinJitterWindow()
        {
            // ComputeBackoff is full-jitter: uniform [0, base]; base for attempt=0 is 2s.
            int val = LoggingLlmClientDecorator.ComputeBackoffDelay(attempt: 0, random: new Random(Seed: 1234));
            Assert.GreaterOrEqual(arg1: val, arg2: 0, message: "attempt=0: jittered delay must be >= 0");
            Assert.LessOrEqual(arg1: val, arg2: 2, message: "attempt=0: jittered delay must be <= base 2s");
        }

        [Test]
        public void ComputeBackoff_ExponentialCurve_CappedAt30()
        {
            // Deterministic base curve: attempt 0 → 2, 1 → 4, 2 → 8, 3 → 16, then capped at 30.
            int[] expected = { 2, 4, 8, 16, 30, 30, 30 };
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(expected: expected[i], actual: LoggingLlmClientDecorator.ComputeBackoffBase(attempt: i),
                    message: $"attempt={i} base should give {expected[i]}s");

                int jittered =
                    LoggingLlmClientDecorator.ComputeBackoffDelay(attempt: i, random: new Random(Seed: 42 + i));
                Assert.GreaterOrEqual(arg1: jittered, arg2: 0, message: $"attempt={i}: jittered delay must be >= 0");
                Assert.LessOrEqual(arg1: jittered, arg2: expected[i],
                    message: $"attempt={i}: jittered delay must be <= base");
            }
        }
        // ==================== v1.5.4: IsToolResultSuccess (BUG-5) ====================

        [Test]
        public void IsToolResultSuccess_EmptyString_ReturnsTrue()
        {
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: ""));
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: null));
        }

        [Test]
        public void IsToolResultSuccess_JsonSuccessFalse_ReturnsFalse()
        {
            Assert.IsFalse(
                condition: ToolExecutionPolicy.IsToolResultSuccess(
                    resultText: "{\"Success\":false,\"Error\":\"not found\"}"));
        }

        [Test]
        public void IsToolResultSuccess_JsonSuccessTrue_ReturnsTrue()
        {
            Assert.IsTrue(
                condition: ToolExecutionPolicy.IsToolResultSuccess(
                    resultText: "{\"Success\":true,\"Message\":\"done\"}"));
        }

        [Test]
        public void IsToolResultSuccess_LowercaseProperty_ReturnsFalse()
        {
            Assert.IsFalse(condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: "{\"success\":false}"));
        }

        [Test]
        public void IsToolResultSuccess_NestedEscapedJson_NoFalsePositive()
        {
            // The nested JSON contains "success":false in an escaped string, but the TOP-LEVEL
            // Success property is true — should not be a false positive.
            string json = "{\"Success\":true,\"Data\":\"{\\\"success\\\":false}\"}";
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: json),
                message: "Nested escaped JSON should not trigger false positive");
        }

        [Test]
        public void IsToolResultSuccess_NonJsonWithSuccessFalse_FallsBackToStringHeuristic()
        {
            // Non-JSON text that contains the heuristic string
            Assert.IsFalse(condition: ToolExecutionPolicy.IsToolResultSuccess(
                resultText: "Operation result: \"Success\":false, please retry."));
        }

        [Test]
        public void IsToolResultSuccess_PlainText_ReturnsTrue()
        {
            Assert.IsTrue(
                condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: "Memory saved for role: teacher"));
        }

        [Test]
        public void IsToolResultSuccess_NoSuccessProperty_ReturnsTrue()
        {
            Assert.IsTrue(
                condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: "{\"result\":\"ok\",\"count\":42}"));
        }

        [TestCase(arg: "{\"error\":\"not found\"}")]
        [TestCase(arg: "{\"Error\":\"not found\"}")]
        [TestCase(arg: "{\"ok\":false}")]
        [TestCase(arg: "{\"Succeeded\":false}")]
        [TestCase(arg: "{\"SuCcEsS\":false}")]
        [TestCase(arg: "Failed to load scene")]
        [TestCase(arg: "Error: missing target")]
        [TestCase(arg: "Exception: boom")]
        public void IsToolResultSuccess_CommonFailureShapes_ReturnFalse(string resultText)
        {
            Assert.IsFalse(condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: resultText));
        }

        [TestCase(arg: "{\"Success\":true,\"Error\":null,\"Message\":\"Content appended\"}")]
        [TestCase(arg: "{\"Success\":true,\"error\":\"\"}")]
        [TestCase(arg: "{\"Success\":true,\"error\":false}")]
        public void IsToolResultSuccess_NullOrEmptyErrorProperty_ReturnsTrue(string resultText)
        {
            // Regression: many result contracts (e.g. MemoryResult) always serialize an "Error" property,
            // null/empty on success. Presence of the key alone must not be treated as a failure signal.
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: resultText));
        }

        [Test]
        public void IsToolResultSuccess_NormalContentMentioningSuccess_ReturnsTrue()
        {
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(
                resultText:
                "The report discusses success criteria and failure analysis without reporting a tool error."));
        }

        [Test]
        public void IsToolResultSuccess_NestedErrorField_IsNotAFailure()
        {
            // Only the TOP-LEVEL object is inspected: a tool legitimately returning an "error"
            // field inside nested payload data must not feed the consecutive-errors abort counter.
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(
                resultText: "{\"result\":{\"error\":\"entity had an error flag\",\"id\":7},\"count\":1}"));
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(
                resultText: "{\"items\":[{\"isError\":true},{\"isError\":false}],\"total\":2}"));
        }

        [Test]
        public void IsToolResultSuccess_TopLevelIsErrorTrue_ReturnsFalse()
        {
            // MCP-style result contract: an explicit top-level isError:true is a failure signal.
            Assert.IsFalse(condition: ToolExecutionPolicy.IsToolResultSuccess(
                resultText: "{\"isError\":true,\"content\":\"tool blew up\"}"));
            Assert.IsFalse(condition: ToolExecutionPolicy.IsToolResultSuccess(
                resultText: "{\"IsError\":true}"));
        }

        [Test]
        public void IsToolResultSuccess_TopLevelIsErrorNotBooleanTrue_ReturnsTrue()
        {
            Assert.IsTrue(
                condition: ToolExecutionPolicy.IsToolResultSuccess(
                    resultText: "{\"isError\":false,\"content\":\"ok\"}"));
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: "{\"isError\":null}"));
            Assert.IsTrue(
                condition: ToolExecutionPolicy.IsToolResultSuccess(resultText: "{\"isError\":\"unexpected string\"}"),
                message: "Only an explicit boolean true may count as a failure signal (conservative).");
        }

        [Test]
        public void IsToolResultSuccess_ErrorPrefixOnlyAtStart_MidTextIsNotAFailure()
        {
            Assert.IsTrue(condition: ToolExecutionPolicy.IsToolResultSuccess(
                resultText: "Completed 3 steps. Note: the log line 'error: retrying' was recovered automatically."));
        }

        [Test]
        public async Task ExecuteSingle_ClassifiesUntruncatedResultBeforeReturningTruncatedPayload()
        {
            StubSettings settings = new() { MaxToolResultChars = 32 };
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            string longFailure = "{\"message\":\"" + new string(c: 'x', count: 80) + "\",\"success\":false}";
            MEAI.ChatOptions opts = MakeChatOptions(("long_failure", longFailure));

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "long_failure"), chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded,
                message: "Success classification must inspect the full result before truncating the returned payload");
            using JsonDocument delivered = JsonDocument.Parse(json: result.Result.Result.ToString());
            Assert.AreEqual(expected: "partial", actual: delivered.RootElement.GetProperty(propertyName: "delivery_status").GetString());
            Assert.AreEqual(expected: longFailure.Length,
                actual: delivered.RootElement.GetProperty(propertyName: "original_chars").GetInt32());
            Assert.AreEqual(expected: longFailure.Substring(startIndex: 0, length: 32),
                actual: delivered.RootElement.GetProperty(propertyName: "head").GetString());
            Assert.AreEqual(expected: longFailure, actual: policy.ExecutedTraces.Single().Detail);
        }

        [TestCase(20_000)]
        [TestCase(40_000)]
        public async Task ResultSizePolicy_IsSoftByDefault_AndUpdatesOnTheNextResult(int size)
        {
            CoreAISettingsOptions settings = new()
                { LogMeaiToolCallingSteps = true, LogToolCalls = false, LogToolCallResults = false };
            StubLogger log = new();
            ToolExecutionPolicy policy = new(logger: log, settings: settings, originalTools: Array.Empty<ILlmTool>(),
                allowDuplicateToolCalls: true, roleId: "test");
            string payload = new(c: 'x', count: size);
            MEAI.ChatOptions options = MakeChatOptions(("large_read", payload));

            async Task<string> ReadAsync()
            {
                ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                    fc: MakeToolCall(name: "large_read"), chatOptions: options,
                    cancellationToken: CancellationToken.None);
                Assert.IsTrue(condition: result.Succeeded);
                return result.Result.Result.ToString();
            }

            string first = await ReadAsync();
            string warned = payload + $"\n[Result size: {size} characters.]";
            string expected = size > 32_000 ? warned : payload;
            Assert.AreEqual(expected: expected, actual: first);
            Assert.AreEqual(expected: first, actual: await ReadAsync());
            Assert.AreEqual(expected: size > 32_000 ? 1 : 0, actual: log.Logs.Count(
                line => line.Contains(value: "advisory threshold")));

            settings.ToolResultWarnChars = 0;
            Assert.AreEqual(expected: payload, actual: await ReadAsync());
            settings.MaxToolResultChars = 8000;
            string legacy = await ReadAsync();
            StringAssert.StartsWith(expected: $"[Result cut: only the first 8000 of {size} characters", actual: legacy);
            StringAssert.EndsWith(expected: $"[truncated: {size} chars total -> 8000 shown]", actual: legacy);
            settings.MaxToolResultChars = 0;
            Assert.AreEqual(expected: payload, actual: await ReadAsync());
            settings.ToolResultWarnChars = 1;
            settings.LogMeaiToolCallingSteps = false;
            log.Logs.Clear();
            Assert.AreEqual(expected: warned, actual: await ReadAsync());
            settings.ToolResultWarnChars = 0;
            Assert.AreEqual(expected: payload, actual: await ReadAsync());
            CollectionAssert.IsEmpty(collection: log.Logs);
            TestContext.Write(value: $"{size} payload chars: previous default {legacy.Length}, current {first.Length}.\n");
        }

        [Test]
        public async Task ObjectAdvisory_IsStrictJson_AndOnlyTheModelReceivesIt()
        {
            string payload = "{\"data\":\"" + new string(c: 'o', count: 33_000) +
                             "\",\"timestamp\":\"2026-11-19T00:00:00Z\"}";
            RecordingPublisher publisher = new();
            RecordingResultJournal journal = new();
            using IDisposable scope = ToolCallJournalScope.Enter(journal: journal);
            CoreAISettingsOptions settings = new() { LogToolCallResults = true };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                eventPublisher: publisher);

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "read"), chatOptions: MakeChatOptions(("read", payload)),
                cancellationToken: CancellationToken.None);

            using JsonDocument delivered = JsonDocument.Parse(json: result.Result.Result.ToString());
            Assert.AreEqual(expected: 3, actual: delivered.RootElement.EnumerateObject().Count());
            Assert.AreEqual(expected: new string(c: 'o', count: 33_000),
                actual: delivered.RootElement.GetProperty(propertyName: "data").GetString());
            Assert.AreEqual(expected: "\"2026-11-19T00:00:00Z\"",
                actual: delivered.RootElement.GetProperty(propertyName: "timestamp").GetRawText());
            Assert.AreEqual(expected: $"Result size: {payload.Length} characters.",
                actual: delivered.RootElement.GetProperty(propertyName: "result_size_note").GetString());
            Assert.AreEqual(expected: payload, actual: journal.ResultText);
            Assert.AreEqual(expected: payload.Substring(startIndex: 0, length: 2000), actual: publisher.LastResultJson);
            Assert.AreEqual(expected: payload, actual: policy.ExecutedTraces.Single().Detail);
            string history = AiOrchestrator.BuildToolResultsMemoryBlock(executedToolCalls: policy.ExecutedTraces,
                policy: ToolResultMemoryPolicy.Full);
            StringAssert.Contains(expected: payload, actual: history);
            StringAssert.DoesNotContain(expected: "result_size_note", actual: history);
        }

        [TestCase(JsonValueKind.Array)]
        [TestCase(JsonValueKind.String)]
        [TestCase(JsonValueKind.Object)]
        public async Task Advisory_PreservesNonObjectJsonAndExistingAdvisoryField(JsonValueKind kind)
        {
            string scalar = "\"" + new string(c: 'x', count: 33_000) + "\"";
            string payload = kind switch
            {
                JsonValueKind.Array => "[" + scalar + "]",
                JsonValueKind.Object => "{\"result_size_note\":" + scalar + "}",
                _ => scalar
            };
            StubLogger log = new();
            ToolExecutionPolicy policy = new(logger: log, settings: new CoreAISettingsOptions(),
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test");

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "read"), chatOptions: MakeChatOptions(("read", payload)),
                cancellationToken: CancellationToken.None);

            string text = result.Result.Result.ToString();
            using JsonDocument delivered = JsonDocument.Parse(json: text);
            Assert.AreEqual(expected: kind, actual: delivered.RootElement.ValueKind);
            Assert.AreEqual(expected: payload, actual: text);
            Assert.AreEqual(expected: 1, actual: log.Logs.Count(line => line.Contains(value: "advisory threshold")));
        }

        [TestCase("first\r\nsecond line", 10, "first\r\n")]
        [TestCase("first\r\nsecond line", 6, "first")]
        [TestCase("ab\uD83D\uDE00z", 3, "ab")]
        public async Task HardCap_PrefersWholeLinesAndKeepsSurrogatePairsIntact(string payload, int cap, string head)
        {
            ToolExecutionPolicy policy = new(logger: NullLog.Instance,
                settings: new CoreAISettingsOptions { MaxToolResultChars = cap },
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test");

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "read"), chatOptions: MakeChatOptions(("read", payload)),
                cancellationToken: CancellationToken.None);

            StringAssert.Contains(expected: "\n" + head + "\n...[truncated:", actual: result.Result.Result.ToString());
            Assert.AreEqual(expected: payload, actual: policy.ExecutedTraces.Single().Detail);
        }

        [TestCase(1, true)]
        [TestCase(1, false)]
        [TestCase(2, true)]
        public async Task ContextDelivery_SendsMinimumNoticesEvenWithNoEstimatedRoom(int count, bool roomForOne)
        {
            string payload = "{\"data\":\"" + new string(c: 'x', count: 8000) + "\"}";
            CoreAISettingsOptions settings = new() { MaxParallelToolCalls = 1 };
            RecordingResultJournal journal = new();
            using IDisposable scope = ToolCallJournalScope.Enter(journal: journal);
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test");
            MEAI.ChatOptions options = MakeChatOptions(("read", payload));
            List<MEAI.FunctionCallContent> calls = Enumerable.Range(start: 0, count: count)
                .Select(_ => MakeToolCall(name: "read")).ToList();
            HeuristicTokenEstimator estimator = new();
            List<MEAI.ChatMessage> prefix = new()
                { new(role: MEAI.ChatRole.User, content: new string(c: 'p', count: 360)) };
            string minimum = "{\"ok\":false,\"delivery_status\":\"failed\",\"error\":\"the context-window safety net: " +
                             $"'read', {payload.Length} characters. Request a smaller result.\"," +
                             $"\"original_chars\":{payload.Length},\"shown_chars\":0}}";
            int room = roomForOne ? estimator.EstimateText(text: minimum) : 0;
            int framing = ToolLoopCompaction.EstimateRequest(messages: prefix, chatOptions: options, estimator: estimator) +
                          ToolLoopCompaction.EstimateResultBatchOverhead(calls: calls, assistantTokens: null, estimator: estimator);
            policy.SetResultContextBudget(compaction: new ToolLoopCompactionOptions
                {
                    ContextWindowTokens = framing + 100 + room, ReservedOutputTokens = 100, TokenEstimator = estimator
                }, messages: prefix, options: options);

            ToolExecutionPolicy.BatchToolCallResult batch = await policy.ExecuteBatchAsync(
                toolCalls: calls, chatOptions: options, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: count, actual: batch.Results.Count);
            foreach (MEAI.FunctionResultContent result in batch.Results.Cast<MEAI.FunctionResultContent>())
            {
                string text = result.Result.ToString();
                using JsonDocument delivered = JsonDocument.Parse(json: text);
                Assert.IsFalse(condition: delivered.RootElement.GetProperty(propertyName: "ok").GetBoolean());
                Assert.AreEqual(expected: "failed",
                    actual: delivered.RootElement.GetProperty(propertyName: "delivery_status").GetString());
                Assert.AreEqual(expected: 0, actual: delivered.RootElement.GetProperty(propertyName: "shown_chars").GetInt32());
                Assert.AreEqual(expected: minimum, actual: text);
            }

            Assert.IsTrue(condition: journal.Succeeded);
            Assert.AreEqual(expected: payload, actual: journal.ResultText);
            Assert.AreEqual(expected: count, actual: policy.ExecutedTraces.Count);
            Assert.IsTrue(condition: policy.ExecutedTraces.All(trace => trace.Success && trace.Detail == payload));
        }

        [Test]
        public async Task UnknownContext_UsesLiveAssumption_WhileKnownWindowWins()
        {
            string large = new(c: 'x', count: 200_000);
            string small = new(c: 'x', count: 20_000);
            CoreAISettingsOptions settings = new();
            Assert.AreEqual(expected: 32_768, actual: settings.AssumedContextWindowTokens);
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test");
            MEAI.ChatOptions options = MakeChatOptions(("small", small), ("large", large));
            ToolLoopCompactionOptions compaction = new();
            policy.SetResultContextBudget(compaction: compaction, messages: new List<MEAI.ChatMessage>(), options: options);

            Assert.AreEqual(expected: small, actual: await ReadAsync(name: "small"));
            StringAssert.StartsWith(expected: "[Result cut by the context-window safety net:", actual: await ReadAsync(name: "large"));
            settings.AssumedContextWindowTokens = 0;
            StringAssert.StartsWith(expected: large, actual: await ReadAsync(name: "large"));
            settings.AssumedContextWindowTokens = 32_768;
            StringAssert.StartsWith(expected: "[Result cut by the context-window safety net:", actual: await ReadAsync(name: "large"));
            compaction.ContextWindowTokens = 4096;
            StringAssert.StartsWith(expected: "[Result cut by the context-window safety net:", actual: await ReadAsync(name: "small"));

            async Task<string> ReadAsync(string name)
            {
                ToolExecutionPolicy.ToolCallResult outcome = await policy.ExecuteSingleAsync(
                    fc: MakeToolCall(name: name), chatOptions: options, cancellationToken: CancellationToken.None);
                return outcome.Result.Result.ToString();
            }
        }

        [TestCase(0)]
        [TestCase(4000)]
        public async Task StreamedDelivery_UsesTheWindowAndClearsRefusalOnlyForTheSameBody(int hardCap)
        {
            string payload = "{\"data\":\"" + new string(c: 'x', count: 20_000) + "\"}";
            CoreAISettingsOptions settings = new() { MaxToolResultChars = hardCap };
            MEAI.ChatOptions options = MakeChatOptions(("read", payload));
            options.MaxOutputTokens = settings.MaxTokens;
            List<MEAI.ChatMessage> messages = new() { new(role: MEAI.ChatRole.User, content: "Read the record.") };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test");
            policy.SetResultContextBudget(compaction: new ToolLoopCompactionOptions { ContextWindowTokens = 8192 },
                messages: messages, options: options);

            MEAI.FunctionCallContent call = MakeToolCall(name: "read");
            MEAI.ChatMessage assistant = new(role: MEAI.ChatRole.Assistant, contents: new MEAI.AIContent[] { call });
            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: turn, fc: call, chatOptions: options,
                cancellationToken: CancellationToken.None);
            policy.SetResultBatchAssistantMessages(messages: new[] { assistant });
            ToolExecutionPolicy.BatchToolCallResult batch = await policy.CompleteStreamedTurnAsync(turn: turn,
                cancellationToken: CancellationToken.None);
            MEAI.ChatMessage results = new(role: MEAI.ChatRole.Tool, contents: batch.Results);
            string sent = ((MEAI.FunctionResultContent)batch.Results.Single()).Result.ToString();
            using JsonDocument delivery = JsonDocument.Parse(json: sent);
            if (hardCap > 0)
                Assert.AreEqual(expected: "partial",
                    actual: delivery.RootElement.GetProperty(propertyName: "delivery_status").GetString());
            else
                Assert.AreEqual(expected: payload, actual: sent);

            Assert.IsTrue(condition: policy.RecordToolDelivery(messages: new[] { assistant, results }, refused: true));
            MEAI.ChatMessage replacement = new(role: MEAI.ChatRole.Tool, contents: new MEAI.AIContent[]
                { new MEAI.FunctionResultContent(callId: call.CallId, result: "Different body.") });
            Assert.IsFalse(condition: policy.RecordToolDelivery(messages: new[] { assistant, replacement }, refused: false));
            StringAssert.Contains(expected: "provider refused the request for length",
                actual: policy.ExecutedTraces.Single().DeliveredDetail);
            Assert.IsTrue(condition: policy.RecordToolDelivery(messages: new[] { assistant, results }, refused: false));
            Assert.AreEqual(expected: hardCap > 0 ? sent : null, actual: policy.ExecutedTraces.Single().DeliveredDetail);
            Assert.AreEqual(expected: payload, actual: policy.ExecutedTraces.Single().Detail);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ResultsShareOneContextBudgetInCallOrder(bool streamed)
        {
            string first = new(c: 'a', count: 8000);
            string second = new(c: 'b', count: 8000);
            CoreAISettingsOptions settings = new() { MaxParallelToolCalls = 2 };
            TaskCompletionSource<bool> laterCompleted = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test",
                notifier: new ReleaseAfterRead(latch: laterCompleted));
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool>
                {
                    MEAI.AIFunctionFactory.Create(method: (Func<Task<string>>)(async () =>
                    {
                        await laterCompleted.Task;
                        return first;
                    }), options: new MEAI.AIFunctionFactoryOptions { Name = "read_first" }),
                    MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => second),
                        options: new MEAI.AIFunctionFactoryOptions { Name = "read_second" })
                }
            };
            options.MaxOutputTokens = 700;
            List<MEAI.ChatMessage> messages = new()
                { new(role: MEAI.ChatRole.User, content: new string(c: 'p', count: 900)) };
            List<MEAI.FunctionCallContent> calls = new()
                { MakeToolCall(name: "read_first"), MakeToolCall(name: "read_second") };
            ToolLoopCompactionOptions compaction = new() { ContextWindowTokens = 4000 };
            policy.SetResultContextBudget(compaction: compaction, messages: messages, options: options);
            List<MEAI.AIContent> assistant = calls.Cast<MEAI.AIContent>().ToList();
            assistant.Add(item: new MEAI.TextContent(text: new string(c: 'r', count: 600)));
            MEAI.ChatMessage assistantMessage = new(role: MEAI.ChatRole.Assistant, contents: assistant);
            policy.SetResultBatchAssistantMessages(messages: new[] { assistantMessage });
            ToolExecutionPolicy.BatchToolCallResult batch;
            if (streamed)
            {
                ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
                foreach (MEAI.FunctionCallContent call in calls)
                    await policy.ExecuteStreamedAsync(turn: turn, fc: call, chatOptions: options,
                        cancellationToken: CancellationToken.None);
                batch = await policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: CancellationToken.None);
            }
            else
            {
                batch = await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: options,
                    cancellationToken: CancellationToken.None);
            }

            CollectionAssert.AreEqual(expected: new[] { "read_second", "read_first" },
                actual: policy.ExecutedTraces.Select(trace => trace.Name).ToArray());
            Assert.AreEqual(expected: first, actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).Result);
            StringAssert.StartsWith(expected: "[Result cut by the context-window safety net:",
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).Result.ToString());
            messages.Add(item: assistantMessage);
            messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: batch.Results));
            Assert.LessOrEqual(arg1: ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: options,
                estimator: new HeuristicTokenEstimator()) + 700, arg2: 4000);

            compaction.ContextWindowTokens = 0;
            ToolExecutionPolicy.BatchToolCallResult unknown = await policy.ExecuteBatchAsync(
                toolCalls: calls, chatOptions: options, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: first, actual: ((MEAI.FunctionResultContent)unknown.Results[index: 0]).Result);
            Assert.AreEqual(expected: second, actual: ((MEAI.FunctionResultContent)unknown.Results[index: 1]).Result);
        }

        private sealed class ReleaseAfterRead : IToolExecutionNotifier
        {
            private readonly TaskCompletionSource<bool> _latch;

            public ReleaseAfterRead(TaskCompletionSource<bool> latch)
            {
                _latch = latch;
            }

            public void NotifyToolExecuted(string roleId, string toolName, IDictionary<string, object> arguments,
                object result)
            {
                if (toolName == "read_second") _latch.TrySetResult(result: true);
            }
        }

        [Test]
        public async Task ScriptAwareRouteEstimator_CutsCyrillicThatWouldFitAtFourCharsPerToken()
        {
            CoreAISettingsOptions settings = new();
            ITokenEstimator calibrating = new CalibratingTokenEstimator(settings: settings);
            ToolLoopCompactionOptions compaction = ToolLoopCompactionOptions.From(
                request: new LlmCompletionRequest
                    { ContextWindowTokens = 2400, MaxOutputTokens = 300, ToolLoopTokenEstimator = calibrating },
                settings: settings);
            Assert.AreSame(expected: calibrating, actual: compaction.ResultTokenEstimator);
            Assert.IsNull(anObject: compaction.TokenEstimator);
            string latin = new(c: 'x', count: 7500);
            string cyrillic = new(c: '\u0416', count: latin.Length);
            MEAI.ChatOptions options = MakeChatOptions(("latin", latin), ("cyrillic", cyrillic));
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test");
            policy.SetResultContextBudget(compaction: compaction, messages: new List<MEAI.ChatMessage>(), options: options);

            ToolExecutionPolicy.ToolCallResult plain = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "latin"), chatOptions: options, cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.ToolCallResult dense = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "cyrillic"), chatOptions: options, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: latin, actual: plain.Result.Result);
            StringAssert.StartsWith(expected: "[Result cut by the context-window safety net:",
                actual: dense.Result.Result.ToString());
            Assert.AreEqual(expected: cyrillic, actual: policy.ExecutedTraces.Last().Detail);
        }

        [Test]
        public async Task LongSkillRead_LogsItsSizeWithoutAddingAnAdvisoryToThePayload()
        {
            SkillSet skill = new(name: "Long", description: "Long skill", instructions: new string(c: 's', count: 40_000));
            SkillSet[] skills = { skill };
            ILlmTool tool = ReadSkillLlmTool.Create(skills: skills);
            CoreAISettingsOptions settings = new() { MaxToolResultChars = 8000, LogMeaiToolCallingSteps = true };
            StubLogger log = new();
            ToolExecutionPolicy policy = new(logger: log, settings: settings, originalTools: new[] { tool },
                allowDuplicateToolCalls: true, roleId: "test");
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { ((IAIFunctionLlmTool)tool).CreateAIFunction() }
            };
            MEAI.FunctionCallContent call = new(callId: "skill", name: tool.Name,
                arguments: new Dictionary<string, object> { [key: "skill_name"] = skill.Name });
            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(fc: call, chatOptions: options,
                cancellationToken: CancellationToken.None);

            string expected = ReadSkillLlmTool.ReadSkillJson(skills: skills, skillName: skill.Name);
            Assert.AreEqual(expected: expected, actual: result.Result.Result);
            Assert.AreEqual(expected: 1, actual: log.Logs.Count(
                line => line.Contains(value: $"'read_skill' returned {expected.Length} chars")));
        }

        [Test]
        public async Task ContextWindowSafetyNet_UsesTheRemainingRequestBudgetAndIgnoresTheCompactionTrigger()
        {
            CoreAISettingsOptions settings = new() { ToolResultWarnChars = 0 };
            string payload = new(c: 'x', count: 6000);
            MEAI.ChatOptions options = MakeChatOptions(("read", payload));
            List<MEAI.ChatMessage> messages = new()
            {
                new(role: MEAI.ChatRole.User, content: new string(c: 'p', count: 2000))
            };
            HeuristicTokenEstimator estimator = new();
            MEAI.FunctionCallContent call = MakeToolCall(name: "read");
            int overhead = ToolLoopCompaction.EstimateRequest(messages: messages, chatOptions: options,
                               estimator: estimator) +
                           ToolLoopCompaction.EstimateResultBatchOverhead(calls: new[] { call }, assistantTokens: null,
                               estimator: estimator);
            const int reserve = 100;
            ToolLoopCompactionOptions compaction = new()
            {
                ContextWindowTokens = overhead + reserve + estimator.EstimateText(text: payload),
                TriggerRatio = 0.5f,
                ReservedOutputTokens = reserve,
                TokenEstimator = estimator
            };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: settings,
                originalTools: Array.Empty<ILlmTool>(), allowDuplicateToolCalls: true, roleId: "test");
            policy.SetResultContextBudget(compaction: compaction, messages: messages, options: options);

            ToolExecutionPolicy.ToolCallResult whole = await policy.ExecuteSingleAsync(fc: call, chatOptions: options,
                cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: payload, actual: whole.Result.Result);

            compaction.ContextWindowTokens--;
            ToolExecutionPolicy.ToolCallResult cut = await policy.ExecuteSingleAsync(fc: call, chatOptions: options,
                cancellationToken: CancellationToken.None);
            string delivered = cut.Result.Result.ToString();
            StringAssert.StartsWith(expected: "[Result cut by the context-window safety net:", actual: delivered);
            Assert.LessOrEqual(arg1: estimator.EstimateText(text: delivered) + overhead + reserve,
                arg2: compaction.ContextWindowTokens);

            compaction.ContextWindowTokens = CoreAISettings.UnlimitedContextWindowTokens;
            ToolExecutionPolicy.ToolCallResult unknown = await policy.ExecuteSingleAsync(fc: call, chatOptions: options,
                cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: payload, actual: unknown.Result.Result);
            Assert.AreEqual(expected: payload, actual: whole.Result.Result);
        }

        // ==================== Parallel batch execution (R1) ====================

        private static MEAI.ChatOptions MakeAsyncTools(params (string name, int delayMs, string result)[] tools)
        {
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            foreach ((string name, int delayMs, string result) in tools)
            {
                int d = delayMs;
                string r = result;
                Func<CancellationToken, Task<string>> fn = async ct =>
                {
                    await Task.Delay(millisecondsDelay: d, cancellationToken: ct);
                    return r;
                };
                opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: fn,
                    options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = $"Tool {name}" }));
            }

            return opts;
        }

        [Test]
        public async Task ExecuteBatch_PreservesCallOrder_DespiteOutOfOrderCompletion()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            // "slow" finishes after "fast" but must still come first in Results (original call order).
            MEAI.ChatOptions opts = MakeAsyncTools(("slow", 120, "SLOW"), ("fast", 5, "FAST"));
            MEAI.FunctionCallContent callSlow =
                MakeToolCall(name: "slow", args: new Dictionary<string, object> { { "n", 1 } });
            MEAI.FunctionCallContent callFast =
                MakeToolCall(name: "fast", args: new Dictionary<string, object> { { "n", 2 } });

            ToolExecutionPolicy.BatchToolCallResult batch = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { callSlow, callFast }, chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: 2, actual: batch.Results.Count);
            Assert.AreEqual(expected: callSlow.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).CallId);
            Assert.AreEqual(expected: "SLOW",
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).Result.ToString());
            Assert.AreEqual(expected: callFast.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).CallId);
        }

        [Test]
        public async Task ExecuteBatch_IndependentTools_RunConcurrently()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            // Four independent 150ms tools with MaxParallelToolCalls=4: sequentially this is ~600ms, but
            // concurrently it is ~150ms. Using four tools (rather than two) widens the gap between the
            // concurrent and sequential times so editor thread-pool scheduling jitter cannot flip the
            // verdict — the assertion only needs to separate "clearly concurrent" from "sequential".
            MEAI.ChatOptions opts = MakeAsyncTools(
                ("a", 150, "A"), ("b", 150, "B"), ("c", 150, "C"), ("d", 150, "D"));
            List<MEAI.FunctionCallContent> calls = new()
            {
                MakeToolCall(name: "a", args: new Dictionary<string, object> { { "n", 1 } }),
                MakeToolCall(name: "b", args: new Dictionary<string, object> { { "n", 2 } }),
                MakeToolCall(name: "c", args: new Dictionary<string, object> { { "n", 3 } }),
                MakeToolCall(name: "d", args: new Dictionary<string, object> { { "n", 4 } })
            };

            Stopwatch sw = Stopwatch.StartNew();
            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            sw.Stop();

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: 4, actual: batch.Results.Count);
            Assert.Less(arg1: sw.ElapsedMilliseconds, arg2: 450,
                message: "Four 150ms independent tools run in parallel (~150ms) must finish far under the ~600ms " +
                         "sequential sum; the generous 450ms bound tolerates scheduler jitter while still failing " +
                         "if execution were sequential.");
        }

        [Test]
        public async Task ExecuteBatch_MaxParallelOne_RunsSequentially()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeAsyncTools(("a", 120, "A"), ("b", 120, "B"));
            List<MEAI.FunctionCallContent> calls = new()
            {
                MakeToolCall(name: "a", args: new Dictionary<string, object> { { "n", 1 } }),
                MakeToolCall(name: "b", args: new Dictionary<string, object> { { "n", 2 } })
            };

            Stopwatch sw = Stopwatch.StartNew();
            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            sw.Stop();

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: 2, actual: batch.Results.Count);
            Assert.GreaterOrEqual(arg1: sw.ElapsedMilliseconds, arg2: 200,
                message: "MaxParallelToolCalls=1 must run tools sequentially (~240ms for two 120ms tools).");
        }

        [Test]
        public async Task ExecuteBatch_OneFails_OthersSucceed_OrderPreserved()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => "OK1"),
                options: new MEAI.AIFunctionFactoryOptions { Name = "ok1", Description = "ok" }));
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(
                method: (Func<CancellationToken, Task<string>>)(ct =>
                    throw new InvalidOperationException(message: "boom")),
                options: new MEAI.AIFunctionFactoryOptions { Name = "bad", Description = "bad" }));
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() => "OK3"),
                options: new MEAI.AIFunctionFactoryOptions { Name = "ok3", Description = "ok" }));

            List<MEAI.FunctionCallContent> calls = new()
            {
                MakeToolCall(name: "ok1", args: new Dictionary<string, object> { { "n", 1 } }),
                MakeToolCall(name: "bad", args: new Dictionary<string, object> { { "n", 2 } }),
                MakeToolCall(name: "ok3", args: new Dictionary<string, object> { { "n", 3 } })
            };

            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: batch.AnyFailed);
            Assert.IsFalse(condition: batch.AllFailed);
            Assert.AreEqual(expected: 3, actual: batch.Results.Count);
            Assert.AreEqual(expected: calls[index: 0].CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).CallId);
            Assert.AreEqual(expected: calls[index: 2].CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 2]).CallId);
        }

        [Test]
        public async Task ExecuteBatch_PartialFailureRetry_RunsOnlyPreviouslyFailedSlot()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);
            int stableInvocations = 0;
            int flakyInvocations = 0;
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() =>
            {
                stableInvocations++;
                return "stable";
            }), options: new MEAI.AIFunctionFactoryOptions { Name = "stable", Description = "stable" }));
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() =>
            {
                flakyInvocations++;
                return flakyInvocations == 1 ? "Error: transient" : "recovered";
            }), options: new MEAI.AIFunctionFactoryOptions { Name = "flaky", Description = "flaky" }));
            List<MEAI.FunctionCallContent> calls = new()
            {
                MakeToolCall(name: "stable", args: new Dictionary<string, object> { { "n", 1 } }),
                MakeToolCall(name: "flaky", args: new Dictionary<string, object> { { "n", 2 } })
            };

            ToolExecutionPolicy.BatchToolCallResult first =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult retry =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: first.AnyFailed);
            Assert.IsFalse(condition: retry.AnyFailed,
                message: "The successful slot is a no-op in the retry result and the flaky slot recovered.");
            Assert.IsFalse(condition: retry.AllDuplicates, message: "The previously failed slot really executed.");
            Assert.IsTrue(condition: IsDuplicateNoOp(content: retry.Results[index: 0]));
            Assert.AreEqual(expected: 1, actual: stableInvocations,
                message: "A successful side effect must not repeat on retry.");
            Assert.AreEqual(expected: 2, actual: flakyInvocations,
                message: "The failed slot must remain retryable with identical args.");
        }

        [Test]
        public async Task ExecuteBatch_DeclaredMutatingTool_IsSerialized_WithoutBeingABuiltIn()
        {
            // Defect: the mutating list was a private static field, so a host's own mutating tool
            // ran in parallel (up to MaxParallelToolCalls at once). The tool now declares it.
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "save_progress", IsMutating = true } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            int active = 0;
            bool overlapped = false;
            object gate = new();
            Func<CancellationToken, Task<string>> body = async ct =>
            {
                lock (gate)
                {
                    active++;
                    if (active > 1) overlapped = true;
                }

                await Task.Delay(millisecondsDelay: 40, cancellationToken: ct);
                lock (gate)
                {
                    active--;
                }

                return "ok";
            };
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: body,
                options: new MEAI.AIFunctionFactoryOptions { Name = "save_progress", Description = "saves" }));

            List<MEAI.FunctionCallContent> calls = new()
            {
                MakeToolCall(name: "save_progress", args: new Dictionary<string, object> { { "n", 1 } }),
                MakeToolCall(name: "save_progress", args: new Dictionary<string, object> { { "n", 2 } }),
                MakeToolCall(name: "save_progress", args: new Dictionary<string, object> { { "n", 3 } })
            };

            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.IsFalse(condition: overlapped,
                message:
                "A tool that declares IsMutating must be serialized exactly like the built-in mutating names.");
        }

        [Test]
        public async Task ExecuteBatch_UndeclaredTool_StillRunsInParallel()
        {
            // The flag is opt-in: read-only tools keep their parallelism.
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "lookup" } }, allowDuplicateToolCalls: false,
                roleId: "test", maxConsecutiveErrors: 3);

            int active = 0;
            int maxActive = 0;
            object gate = new();
            Func<CancellationToken, Task<string>> body = async ct =>
            {
                lock (gate)
                {
                    active++;
                    maxActive = Math.Max(val1: maxActive, val2: active);
                }

                await Task.Delay(millisecondsDelay: 60, cancellationToken: ct);
                lock (gate)
                {
                    active--;
                }

                return "ok";
            };
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: body,
                options: new MEAI.AIFunctionFactoryOptions { Name = "lookup", Description = "reads" }));

            await policy.ExecuteBatchAsync(toolCalls: new List<MEAI.FunctionCallContent>
            {
                MakeToolCall(name: "lookup", args: new Dictionary<string, object> { { "n", 1 } }),
                MakeToolCall(name: "lookup", args: new Dictionary<string, object> { { "n", 2 } })
            }, chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 2, actual: maxActive,
                message: "Undeclared (read-only) tools must overlap under MaxParallelToolCalls > 1.");
        }

        [Test]
        public async Task ExecuteBatch_MutatingTools_AreSerialized_NeverOverlap()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "memory" } }, allowDuplicateToolCalls: false,
                roleId: "test", maxConsecutiveErrors: 3);

            int active = 0;
            bool overlapped = false;
            object gate = new();
            Func<CancellationToken, Task<string>> mem = async ct =>
            {
                lock (gate)
                {
                    active++;
                    if (active > 1) overlapped = true;
                }

                await Task.Delay(millisecondsDelay: 40, cancellationToken: ct);
                lock (gate)
                {
                    active--;
                }

                return "ok";
            };
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: mem,
                options: new MEAI.AIFunctionFactoryOptions { Name = "memory", Description = "mem" }));

            List<MEAI.FunctionCallContent> calls = new()
            {
                MakeToolCall(name: "memory", args: new Dictionary<string, object> { { "n", 1 } }),
                MakeToolCall(name: "memory", args: new Dictionary<string, object> { { "n", 2 } })
            };

            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.IsFalse(condition: overlapped,
                message: "Two state-mutating 'memory' calls must be serialized, never run concurrently.");
        }

        // ==================== Parallel streamed execution ====================

        [Test]
        public async Task StreamedTurn_ParallelMode_CallsOverlap_ResultsStayInArrivalOrder()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            TaskCompletionSource<bool> secondCompleted =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource guard = new(delay: TimeSpan.FromSeconds(value: 5));

            Func<CancellationToken, Task<string>> firstBody = async ct =>
            {
                using CancellationTokenRegistration registration = ct.Register(
                    callback: () => secondCompleted.TrySetCanceled());
                await secondCompleted.Task;
                return "FIRST";
            };
            Func<CancellationToken, Task<string>> secondBody = _ => Task.FromResult(result: "SECOND");
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: firstBody,
                options: new MEAI.AIFunctionFactoryOptions { Name = "first", Description = "first" }));
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: secondBody,
                options: new MEAI.AIFunctionFactoryOptions { Name = "second", Description = "second" }));

            MEAI.FunctionCallContent firstCall =
                MakeToolCall(name: "first", args: new Dictionary<string, object> { { "n", 1 } });
            MEAI.FunctionCallContent secondCall =
                MakeToolCall(name: "second", args: new Dictionary<string, object> { { "n", 2 } });

            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            ToolExecutionPolicy.ToolCallResult? scheduledFirst =
                await policy.ExecuteStreamedAsync(turn: turn, fc: firstCall, chatOptions: opts,
                    cancellationToken: guard.Token);
            ToolExecutionPolicy.ToolCallResult? scheduledSecond =
                await policy.ExecuteStreamedAsync(turn: turn, fc: secondCall, chatOptions: opts,
                    cancellationToken: guard.Token);

            Assert.IsFalse(condition: scheduledFirst.HasValue,
                message: "Parallel mode schedules the call and defers the result to turn completion.");
            Assert.IsFalse(condition: scheduledSecond.HasValue,
                message: "Parallel mode schedules the call and defers the result to turn completion.");

            Task second = turn.InFlight[index: 1];
            Task cancelled = Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: guard.Token);
            Assert.AreSame(expected: second, actual: await Task.WhenAny(second, cancelled));
            await second;
            Assert.IsFalse(condition: turn.InFlight[index: 0].IsCompleted,
                message: "The second call must complete while the first is still waiting.");
            secondCompleted.SetResult(result: true);

            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: guard.Token);

            Assert.IsFalse(condition: batch.AnyFailed,
                message: "Both calls must succeed - a failed 'first' means they never actually overlapped.");
            Assert.AreEqual(expected: 2, actual: batch.Results.Count);
            Assert.AreEqual(expected: firstCall.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).CallId,
                message: "Results must collate in ARRIVAL order, not completion order.");
            Assert.AreEqual(expected: "FIRST",
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).Result.ToString());
            Assert.AreEqual(expected: secondCall.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).CallId);
            Assert.AreEqual(expected: "SECOND",
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).Result.ToString());
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "A clean parallel turn records one success.");
        }

        [Test]
        public async Task StreamedTurn_ParallelMode_SerializedMutatingTools_NeverOverlap()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool>
                {
                    new StubTool { Name = "memory" },
                    new StubTool { Name = "manage_mods" },
                    new StubTool { Name = "manage_skills", AllowDuplicates = true },
                    new StubTool { Name = "world_command" },
                    new StubTool { Name = "component_command" },
                    new StubTool { Name = "execute_lua" },
                    new StubTool { Name = "call_skill_tool" }
                },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            int active = 0;
            bool overlapped = false;
            object gate = new();
            Func<CancellationToken, Task<string>> body = async ct =>
            {
                lock (gate)
                {
                    active++;
                    if (active > 1) overlapped = true;
                }

                await Task.Delay(millisecondsDelay: 40, cancellationToken: ct);
                lock (gate)
                {
                    active--;
                }

                return "ok";
            };
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            string[] mutatingTools =
            {
                "memory", "manage_mods", "manage_skills", "world_command", "component_command",
                "execute_lua", "call_skill_tool"
            };
            foreach (string name in mutatingTools)
                opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: body,
                    options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = name }));

            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            for (int i = 0; i < mutatingTools.Length; i++)
                await policy.ExecuteStreamedAsync(
                    turn: turn,
                    fc: MakeToolCall(name: mutatingTools[i], args: new Dictionary<string, object> { { "n", i } }),
                    chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: mutatingTools.Length, actual: batch.Results.Count);
            Assert.IsFalse(condition: overlapped,
                message: "State-mutating built-ins in one streamed turn must be serialized, never concurrent.");
        }

        [Test]
        public async Task StreamedTurn_MultiCallMutatingEcho_IsRejectedBeforeSideEffectsRepeat()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "world_command" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            int invoked = 0;
            Func<CancellationToken, Task<string>> body = ct =>
            {
                Interlocked.Increment(location: ref invoked);
                return Task.FromResult(result: "ok");
            };
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: body,
                options: new MEAI.AIFunctionFactoryOptions { Name = "world_command", Description = "mutates world" }));
            Dictionary<string, object?> argsA = new() { { "name", "A" } };
            Dictionary<string, object?> argsB = new() { { "name", "B" } };

            async Task<ToolExecutionPolicy.BatchToolCallResult> RunTurnAsync()
            {
                ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
                await policy.ExecuteStreamedAsync(
                    turn: turn, fc: MakeToolCall(name: "world_command", args: argsA), chatOptions: opts,
                    cancellationToken: CancellationToken.None);
                await policy.ExecuteStreamedAsync(
                    turn: turn, fc: MakeToolCall(name: "world_command", args: argsB), chatOptions: opts,
                    cancellationToken: CancellationToken.None);
                return await policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: CancellationToken.None);
            }

            ToolExecutionPolicy.BatchToolCallResult first = await RunTurnAsync();
            ToolExecutionPolicy.BatchToolCallResult echo = await RunTurnAsync();

            Assert.IsFalse(condition: first.AnyFailed);
            Assert.IsTrue(condition: echo.AllDuplicates);
            Assert.IsFalse(condition: echo.AnyFailed, message: "The echo is answered with no-ops, not failures.");
            Assert.AreEqual(expected: 2, actual: Volatile.Read(location: ref invoked),
                message: "An echoed streamed mutation turn must be rejected before it applies side effects twice.");
        }

        [Test]
        public async Task StreamedTurn_PartialMutationRetry_RunsOnlyPreviouslyFailedSideEffect()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool>
                {
                    new StubTool { Name = "world_command" },
                    new StubTool { Name = "execute_lua" }
                }, allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            int worldInvocations = 0;
            int luaInvocations = 0;
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() =>
            {
                worldInvocations++;
                return "world changed";
            }), options: new MEAI.AIFunctionFactoryOptions { Name = "world_command", Description = "world" }));
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<string>)(() =>
            {
                luaInvocations++;
                return luaInvocations == 1 ? "Error: transient Lua failure" : "lua recovered";
            }), options: new MEAI.AIFunctionFactoryOptions { Name = "execute_lua", Description = "lua" }));
            Dictionary<string, object?> worldArgs = new() { { "name", "A" } };
            Dictionary<string, object?> luaArgs = new() { { "code", "return 1" } };

            async Task<ToolExecutionPolicy.BatchToolCallResult> RunTurnAsync()
            {
                ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
                await policy.ExecuteStreamedAsync(
                    turn: turn, fc: MakeToolCall(name: "world_command", args: worldArgs), chatOptions: opts,
                    cancellationToken: CancellationToken.None);
                await policy.ExecuteStreamedAsync(
                    turn: turn, fc: MakeToolCall(name: "execute_lua", args: luaArgs), chatOptions: opts,
                    cancellationToken: CancellationToken.None);
                return await policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: CancellationToken.None);
            }

            ToolExecutionPolicy.BatchToolCallResult first = await RunTurnAsync();
            ToolExecutionPolicy.BatchToolCallResult retry = await RunTurnAsync();

            Assert.IsTrue(condition: first.AnyFailed);
            Assert.IsFalse(condition: retry.AnyFailed,
                message: "The previously successful mutation is a no-op and the failed one recovered.");
            Assert.IsFalse(condition: retry.AllDuplicates, message: "The failed mutation really executed again.");
            Assert.IsTrue(condition: IsDuplicateNoOp(content: retry.Results[index: 0]));
            Assert.AreEqual(expected: 1, actual: worldInvocations,
                message: "The successful world mutation must not repeat.");
            Assert.AreEqual(expected: 2, actual: luaInvocations,
                message: "The failed Lua mutation must execute again and recover.");
        }

        [Test]
        public async Task StreamedTurn_ParallelMode_IntraTurnIdenticalCalls_AllExecute()
        {
            // Parallel-mode counterpart of StreamedTurn_IntraTurnIdenticalCalls_AllExecute:
            // identical calls in ONE turn are legitimate and both schedule/execute.
            CountingMarshaler countingMarshaler = new();
            StubSettings settings = new StubSettings { MaxParallelToolCalls = 4 }
                .WithToolMarshaler(marshaler: countingMarshaler);
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: settings,
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Dictionary<string, object?> args = new() { { "x", 1 } };
            MEAI.ChatOptions opts = MakeChatOptions(("dup", "ok"));
            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();

            MEAI.FunctionCallContent original = MakeToolCall(name: "dup", args: args);
            MEAI.FunctionCallContent repeat = MakeToolCall(name: "dup", args: args);
            ToolExecutionPolicy.ToolCallResult? scheduledFirst =
                await policy.ExecuteStreamedAsync(turn: turn, fc: original, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.ToolCallResult? scheduledSecond =
                await policy.ExecuteStreamedAsync(turn: turn, fc: repeat, chatOptions: opts,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: scheduledFirst.HasValue,
                message: "The executable call is scheduled (deferred result).");
            Assert.IsFalse(condition: scheduledSecond.HasValue,
                message: "The intra-turn repeat is just as executable and must also be scheduled.");

            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 2, actual: countingMarshaler.InvokeCount,
                message: "Both identical intra-turn calls must run.");
            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: 2, actual: batch.Results.Count);
            Assert.AreEqual(expected: original.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).CallId);
            Assert.AreEqual(expected: "ok",
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).Result.ToString());
            Assert.AreEqual(expected: repeat.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).CallId);
            Assert.AreEqual(expected: "ok",
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).Result.ToString());
        }

        [Test]
        public async Task StreamedTurn_ParallelMode_WholeTurnEcho_SuppressedPerCallWithoutExecuting()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "dup" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            int invoked = 0;
            Func<CancellationToken, Task<string>> body = async ct =>
            {
                Interlocked.Increment(location: ref invoked);
                await Task.Delay(millisecondsDelay: 10, cancellationToken: ct);
                return "ok";
            };
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: body,
                options: new MEAI.AIFunctionFactoryOptions { Name = "dup", Description = "dup" }));

            Dictionary<string, object?> argsA = new() { { "x", 1 } };
            Dictionary<string, object?> argsB = new() { { "x", 2 } };

            ToolExecutionPolicy.StreamedTurn first = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: first, fc: MakeToolCall(name: "dup", args: argsA),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            await policy.ExecuteStreamedAsync(turn: first, fc: MakeToolCall(name: "dup", args: argsB),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            await policy.CompleteStreamedTurnAsync(turn: first, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "A clean first parallel turn records a success.");

            // The model echoes the exact same TWO-call turn: both calls are recognized by their own
            // signature at arrival and never scheduled — identical to the sequential streamed semantics.
            ToolExecutionPolicy.StreamedTurn second = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: second, fc: MakeToolCall(name: "dup", args: argsA),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            await policy.ExecuteStreamedAsync(turn: second, fc: MakeToolCall(name: "dup", args: argsB),
                chatOptions: opts, cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.BatchToolCallResult echo =
                await policy.CompleteStreamedTurnAsync(turn: second, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "An echo-only turn does not move the error counter.");
            Assert.IsTrue(condition: echo.AllDuplicates);
            Assert.IsFalse(condition: echo.AnyFailed, message: "The echo turn is answered with no-ops, not failures.");
            Assert.AreEqual(expected: 2, actual: Volatile.Read(location: ref invoked),
                message: "Multi-call echo calls must not execute again under parallel execution either.");
        }

        [Test]
        public async Task StreamedTurn_MaxParallelOne_ExecutesInlineAndReturnsResults()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool>(), allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeAsyncTools(("slow_a", 60, "A"), ("slow_b", 5, "B"));
            MEAI.FunctionCallContent callA =
                MakeToolCall(name: "slow_a", args: new Dictionary<string, object> { { "n", 1 } });
            MEAI.FunctionCallContent callB =
                MakeToolCall(name: "slow_b", args: new Dictionary<string, object> { { "n", 2 } });

            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            Stopwatch sw = Stopwatch.StartNew();
            ToolExecutionPolicy.ToolCallResult? r1 =
                await policy.ExecuteStreamedAsync(turn: turn, fc: callA, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            sw.Stop();

            Assert.IsTrue(condition: r1.HasValue,
                message: "MaxParallelToolCalls=1 must execute inline and return the result.");
            Assert.IsTrue(condition: r1.Value.Succeeded);
            Assert.AreEqual(expected: "A", actual: r1.Value.Result.Result.ToString());
            Assert.GreaterOrEqual(arg1: sw.ElapsedMilliseconds, arg2: 40,
                message: "Inline execution: awaiting ExecuteStreamedAsync must include the tool's own runtime.");

            ToolExecutionPolicy.ToolCallResult? r2 =
                await policy.ExecuteStreamedAsync(turn: turn, fc: callB, chatOptions: opts,
                    cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: r2.HasValue && r2.Value.Succeeded);

            // Nothing was scheduled, so the SYNCHRONOUS completion stays valid (pre-parallel API).
            ToolExecutionPolicy.BatchToolCallResult batch = policy.CompleteStreamedTurn(turn: turn);

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: 2, actual: batch.Results.Count);
            Assert.AreEqual(expected: callA.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).CallId);
            Assert.AreEqual(expected: callB.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 1]).CallId);
            Assert.AreEqual(expected: 0, actual: policy.ConsecutiveErrors,
                message: "A clean sequential turn records one success.");
        }

        [Test]
        public async Task CompleteStreamedTurnAsync_CancelledWhileCallRuns_UnfinishedSlotBecomesFailure()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 4 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "hang" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            // The tool IGNORES its cancellation token (worst case): finalization must still return
            // promptly once the outer token fires, without throwing, collating the unfinished slot
            // as an explicit failure.
            Func<CancellationToken, Task<string>> hangBody = async _ =>
            {
                await Task.Delay(millisecondsDelay: 2000, cancellationToken: CancellationToken.None);
                return "late";
            };
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: hangBody,
                options: new MEAI.AIFunctionFactoryOptions { Name = "hang", Description = "hang" }));

            CancellationTokenSource cts = new();
            MEAI.FunctionCallContent call = MakeToolCall(name: "hang",
                args: new Dictionary<string, object> { { "n", 1 } });

            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            ToolExecutionPolicy.ToolCallResult? scheduled =
                await policy.ExecuteStreamedAsync(turn: turn, fc: call, chatOptions: opts,
                    cancellationToken: cts.Token);
            Assert.IsFalse(condition: scheduled.HasValue,
                message: "Parallel mode defers the result to turn completion.");

            cts.Cancel();

            // async Task + try/catch instead of Assert.DoesNotThrowAsync (which would block the
            // Unity main thread - the EditMode sync-over-async deadlock).
            ToolExecutionPolicy.BatchToolCallResult batch = default;
            Exception caught = null;
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                batch = await policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: cts.Token);
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            sw.Stop();
            Assert.IsNull(anObject: caught,
                message: "Finalization must NEVER throw - it is also the mid-stream-abort accounting path.");
            Assert.Less(arg1: sw.ElapsedMilliseconds, arg2: 1500,
                message: "A cancelled token must bound the drain; a token-ignoring tool cannot hang finalization.");
            Assert.AreEqual(expected: 1, actual: batch.Results.Count);
            Assert.AreEqual(expected: call.CallId,
                actual: ((MEAI.FunctionResultContent)batch.Results[index: 0]).CallId);
            // WHY either text: whether the call is still running or already parked when the token fires depends on
            // WHY scheduling (Unity vs portable runner); both are the correct failure for a cancelled in-flight call.
            string text = ((MEAI.FunctionResultContent)batch.Results[index: 0]).Result.ToString();
            Assert.IsTrue(condition: text.Contains(value: "did not complete") || text.Contains(value: "stopped while it ran"),
                message: text);
            Assert.IsTrue(condition: batch.AnyFailed);
            Assert.IsTrue(condition: batch.AllFailed);
            Assert.AreEqual(expected: 1, actual: policy.ConsecutiveErrors,
                message: "The aborted turn records exactly ONE failure against the consecutive-error counter.");
        }

        [Test]
        public async Task Deadline_IgnoredByMutatingBody_ReturnsFailureAndBlocksLaterMutations()
        {
            TaskCompletionSource<string> body = new();
            TaskCompletionSource<object> started = new();
            int invocations = 0;
            ManualDeadlineMarshaler marshaler = new();
            DelegateLlmTool tool = new(name: "save_progress", description: "save",
                action: (Func<int, Task<string>>)(index =>
                {
                    invocations++;
                    started.TrySetResult(result: null);
                    return body.Task;
                })) { IsMutating = true, ToolTimeoutMsOverride = 10 };
            ToolExecutionPolicy policy = new(logger: NullLog.Instance,
                settings: new StubSettings { MaxParallelToolCalls = 2 }.WithToolMarshaler(marshaler: marshaler),
                originalTools: new ILlmTool[] { tool }, allowDuplicateToolCalls: true, roleId: "test");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };
            Task<ToolExecutionPolicy.BatchToolCallResult> pending = policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent>
                {
                    MakeToolCall(name: tool.Name, args: new Dictionary<string, object> { [key: "index"] = 1 }),
                    MakeToolCall(name: tool.Name, args: new Dictionary<string, object> { [key: "index"] = 2 })
                }, chatOptions: options, cancellationToken: CancellationToken.None);
            try
            {
                await started.Task;
                marshaler.Deadline.TrySetResult(result: null);
                Task winner = await Task.WhenAny(pending, Task.Delay(millisecondsDelay: 2000));
                Assert.AreSame(expected: pending, actual: winner,
                    message: "A body ignoring cancellation must not hold finalization forever.");
                ToolExecutionPolicy.BatchToolCallResult result = await pending;
                Assert.IsTrue(condition: result.AllFailed);
                Assert.AreEqual(expected: 1, actual: invocations,
                    message: "A later mutation must not overlap the abandoned body.");
                Assert.IsTrue(condition: policy.IsMaxErrorsReached,
                    message: "Unknown side effects require ending the tool loop.");
                Assert.IsTrue(condition: LoggingLlmClientDecorator.HasInvokedToolCalls(traces: policy.ExecutedTraces));
            }
            finally
            {
                body.TrySetResult(result: "ok");
            }
        }

        [Test]
        public async Task SkillProxy_UsesInnerTurnEndingAndDuplicateMetadata()
        {
            int calls = 0;
            DelegateLlmTool inner = new(name: "show_question", description: "show question",
                action: (Func<string>)(() =>
                {
                    calls++;
                    return "ok";
                })) { EndsTurn = true, AllowDuplicates = true };
            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new[]
                { new SkillSet(name: "Quiz", description: "quiz", instructions: "entry", inner) });
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: new StubSettings(),
                originalTools: new[] { proxy }, allowDuplicateToolCalls: false, roleId: "test");
            MEAI.ChatOptions options = new()
                { Tools = new List<MEAI.AITool> { ((IAIFunctionLlmTool)proxy).CreateAIFunction() } };
            Dictionary<string, object> arguments = new()
                { [key: "tool_name"] = inner.Name, [key: "arguments_json"] = "{}" };
            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: proxy.Name, args: arguments) },
                chatOptions: options, cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: policy.TurnEndingToolSucceeded,
                message: "The proxy must preserve its actual target's EndsTurn.");
            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: proxy.Name, args: arguments) },
                chatOptions: options, cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 2, actual: calls,
                message: "The inner AllowDuplicates contract must survive proxy routing.");
        }

        // ==================== Turn-ending tools (ILlmTool.EndsTurn) ====================

        /// <summary>
        /// A SUCCESSFUL call of a tool that declares <see cref="ILlmTool.EndsTurn"/> is what the agentic
        /// loops read to stop the turn; without this signal the loop hands the tool result back and the
        /// model answers a question the human has not answered yet.
        /// </summary>
        [Test]
        public async Task ExecuteBatchAsync_SuccessfulTurnEndingTool_ReportsTurnEnded()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "spawn_quiz", EndsTurn = true } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            Assert.IsFalse(condition: policy.TurnEndingToolSucceeded, message: "Nothing ran yet.");

            MEAI.ChatOptions opts = MakeChatOptions(
                ("spawn_quiz", "{\"success\":true,\"status\":\"card_shown_waiting_for_student\"}"));
            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "spawn_quiz") },
                chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: policy.TurnEndingToolSucceeded,
                message: "A successful turn-ending tool must be reported so the loop can close the turn.");

            policy.Reset();
            Assert.IsFalse(condition: policy.TurnEndingToolSucceeded,
                message: "Reset starts a new top-level request: the previous request's turn-ending call must not " +
                         "silently cut the new one short.");
        }

        /// <summary>
        /// A FAILED turn-ending tool must NOT end the turn: the error result is the only thing the model
        /// can recover from, and cutting the turn would leave the student in front of a card that was
        /// never shown.
        /// </summary>
        [Test]
        public async Task ExecuteBatchAsync_FailedTurnEndingTool_DoesNotReportTurnEnded()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "spawn_quiz", EndsTurn = true } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(
                ("spawn_quiz", "{\"Success\":false,\"Error\":\"no card prefab\"}"));
            ToolExecutionPolicy.BatchToolCallResult batch = await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "spawn_quiz") },
                chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: batch.AllFailed, message: "Sanity: the tool reported a failure.");
            Assert.IsFalse(condition: policy.TurnEndingToolSucceeded,
                message: "A failed turn-ending tool must leave the model its recovery roundtrip.");
        }

        /// <summary>
        /// The flag is opt-in: an ordinary tool (every tool that existed before it) keeps the plain
        /// continue-the-loop behaviour.
        /// </summary>
        [Test]
        public async Task ExecuteBatchAsync_OrdinaryTool_NeverReportsTurnEnded()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "greet" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(("greet", "{\"Success\":true}"));
            await policy.ExecuteBatchAsync(
                toolCalls: new List<MEAI.FunctionCallContent> { MakeToolCall(name: "greet") },
                chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: policy.TurnEndingToolSucceeded,
                message: "EndsTurn defaults to false, so no existing tool may start closing turns.");
        }

        /// <summary>
        /// The streamed path executes calls as they arrive, not through <c>ExecuteBatchAsync</c> — the
        /// signal has to be raised there too, or the streaming loop keeps writing over the card.
        /// </summary>
        [Test]
        public async Task ExecuteStreamedAsync_SuccessfulTurnEndingTool_ReportsTurnEnded()
        {
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings { MaxParallelToolCalls = 1 },
                originalTools: new List<ILlmTool> { new StubTool { Name = "spawn_quiz", EndsTurn = true } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);

            MEAI.ChatOptions opts = MakeChatOptions(
                ("spawn_quiz", "{\"success\":true,\"status\":\"card_shown_waiting_for_student\"}"));
            ToolExecutionPolicy.StreamedTurn turn = policy.BeginStreamedTurn();
            await policy.ExecuteStreamedAsync(turn: turn, fc: MakeToolCall(name: "spawn_quiz"), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            policy.CompleteStreamedTurn(turn: turn);

            Assert.IsTrue(condition: policy.TurnEndingToolSucceeded,
                message: "Execute-as-you-stream must report a successful turn-ending tool exactly like a batch.");
        }

        // ==================== Delegated type preflight / function-schema required names ====================

        /// <summary>
        /// A call_skill_tool call whose arguments_json carries a value of the wrong type is refused before
        /// the delegate binds - traced schema-validation (never executed, the turn may retry), not "native".
        /// </summary>
        [Test]
        public async Task ExecuteSingle_DelegatedTypeMismatch_IsRefusedAsSchemaValidation_NotNative()
        {
            int calls = 0;
            DelegateLlmTool verdict = new(name: "submit_task_verdict", description: "Verdict",
                action: new Func<string, bool, string, string>((task_id, accepted, reason) =>
                {
                    calls++;
                    return "{\"success\":true}";
                }));
            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new[]
                { new SkillSet(name: "briefing", description: "", instructions: "", verdict) });
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { proxy }, allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: ((IAIFunctionLlmTool)proxy).CreateAIFunction());

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "call_skill_tool", args: new Dictionary<string, object?>
                {
                    [key: "tool_name"] = "submit_task_verdict",
                    [key: "arguments_json"] = "{\"task_id\":\"t1\",\"accepted\":\"yes\",\"reason\":\"fine\"}"
                }),
                chatOptions: opts,
                cancellationToken: CancellationToken.None);

            string text = result.Result.Result.ToString();
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 0, actual: calls,
                message: "the delegate body must never run on a value that cannot bind");
            StringAssert.Contains(
                expected: "Argument 'accepted' does not match the expected type for tool 'submit_task_verdict'",
                actual: text);
            StringAssert.Contains(expected: "Expected parameters: task_id (string, required)", actual: text);
            StringAssert.Contains(expected: "NOT executed", actual: text);
            Assert.AreEqual(expected: "schema-validation", actual: policy.ExecutedTraces.Single().Source);
            Assert.AreNotEqual(expected: "native", actual: policy.ExecutedTraces.Single().Source);
        }

        private sealed class CameraWrapperTool : ILlmTool, IAIFunctionsLlmTool
        {
            public int Looks;
            public int Lists;
            public string Name => "camera";
            public string Description => "Camera functions.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
            public int? ToolTimeoutMsOverride { get; set; }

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
                yield return MEAI.AIFunctionFactory.Create(
                    method: (Func<string>)(() =>
                    {
                        Lists++;
                        return "cameras:main";
                    }),
                    options: new MEAI.AIFunctionFactoryOptions { Name = "camera_list", Description = "List cameras." });
            }
        }

        /// <summary>Records the per-call deadline the policy schedules; the deadline itself never fires.</summary>
        private sealed class DeadlineRecordingMarshaler : ILlmAsyncMarshaler
        {
            public readonly List<int> Deadlines = new();

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                Deadlines.Add(item: milliseconds);
                return Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
            }
        }

        private static ToolExecutionPolicy CameraPolicy(CameraWrapperTool wrapper, StubLogger logger = null,
            StubSettings settings = null, params ILlmTool[] others)
        {
            List<ILlmTool> tools = new(collection: others) { wrapper };
            return new ToolExecutionPolicy(logger: logger ?? new StubLogger(), settings: settings ?? new StubSettings(),
                originalTools: tools,
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
        }

        [TestCase(arg1: "camera", arg2: "camera", arg3: true)]
        [TestCase(arg1: "camera_list", arg2: "camera", arg3: true)]
        [TestCase(arg1: "camera_look", arg2: "camera", arg3: false)]
        [TestCase(arg1: "camera", arg2: "camera_look", arg3: false)]
        public async Task ExecuteSingle_SubAgentGateHonorsTheResolvedWrapperAndUpstreamGrant(
            string grant, string parentGrant, bool allowed)
        {
            CameraWrapperTool wrapper = new();
            ToolExecutionPolicy policy = CameraPolicy(wrapper: wrapper);
            policy.ToolCallGate = new CoreAI.Ai.SubAgents.FinishTaskTool.CallGate(upstream:
                new CoreAI.Ai.SubAgents.SubAgentToolCallGate(subAgentId: "worker", callable: new[] { grant },
                    upstream: new CoreAI.Ai.SubAgents.SubAgentToolCallGate(subAgentId: "parent",
                        callable: new[] { parentGrant })));
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool>(collection: wrapper.CreateAIFunctions()) };

            ToolExecutionPolicy.ToolCallResult result = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "camera_list"), chatOptions: options, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: allowed, actual: result.Succeeded, message: result.Result.Result.ToString());
            Assert.AreEqual(expected: allowed ? 1 : 0, actual: wrapper.Lists);
            if (!allowed)
                StringAssert.Contains(expected: "not_this_agents_tool", actual: result.Result.Result.ToString());
        }

        /// <summary>
        /// A wrapper that expands into several MEAI functions publishes <c>{}</c> as its metadata schema,
        /// so the metadata alone knows no required names. The function's own schema is what the binder
        /// enforces; a missing required argument is refused from it, before the body, as schema-validation.
        /// The wrapper is registered, so this also proves a function name is not refused as unknown.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_MultiFunctionWrapper_MissingRequiredArgument_IsSchemaValidation()
        {
            CameraWrapperTool wrapper = new();
            ToolExecutionPolicy policy = CameraPolicy(wrapper: wrapper);
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>(collection: wrapper.CreateAIFunctions()) };

            ToolExecutionPolicy.ToolCallResult refused = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "camera_look", args: new Dictionary<string, object?>()), chatOptions: opts,
                cancellationToken: CancellationToken.None);

            string text = refused.Result.Result.ToString();
            Assert.IsFalse(condition: refused.Succeeded);
            Assert.AreEqual(expected: 0, actual: wrapper.Looks,
                message: "the function body must not run without its required argument");
            StringAssert.Contains(expected: "Tool 'camera_look' is missing required argument(s): target", actual: text);
            StringAssert.Contains(expected: "with target (string) set", actual: text,
                message: "the hint must come from the function's own schema, the metadata one is {}");
            Assert.AreEqual(expected: "schema-validation", actual: policy.ExecutedTraces[index: 0].Source);

            ToolExecutionPolicy.ToolCallResult ran = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "camera_look",
                    args: new Dictionary<string, object?> { [key: "target"] = "tree" }),
                chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: ran.Succeeded, message: ran.Result.Result.ToString());
            Assert.AreEqual(expected: 1, actual: wrapper.Looks);
            Assert.AreEqual(expected: "looked:tree", actual: ran.Result.Result.ToString());
            Assert.AreEqual(expected: "camera_look", actual: policy.ExecutedTraces[index: 1].Name);
            Assert.AreEqual(expected: "native", actual: policy.ExecutedTraces[index: 1].Source);
        }

        /// <summary>
        /// Case repair covers a wrapper's function names: <c>Camera_Look</c> is repaired to the function
        /// the provider was offered and runs, instead of being refused as an unknown tool.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_MultiFunctionWrapper_WrongCaseFunctionName_IsRepairedAndRuns()
        {
            CameraWrapperTool wrapper = new();
            ToolExecutionPolicy policy = CameraPolicy(wrapper: wrapper);
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>(collection: wrapper.CreateAIFunctions()) };

            MEAI.FunctionCallContent repaired = policy.TryRepairToolName(fc: MakeToolCall(name: "Camera_Look"));
            ToolExecutionPolicy.ToolCallResult ran = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "Camera_Look",
                    args: new Dictionary<string, object?> { [key: "target"] = "tree" }),
                chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsNotNull(anObject: repaired);
            Assert.AreEqual(expected: "camera_look", actual: repaired.Name);
            Assert.IsTrue(condition: ran.Succeeded, message: ran.Result.Result.ToString());
            Assert.AreEqual(expected: 1, actual: wrapper.Looks);
            Assert.AreEqual(expected: "camera_look", actual: policy.ExecutedTraces.Single().Name);
        }

        /// <summary>
        /// A genuinely unknown name is still refused, and the refusal lists the names the model can
        /// actually call - the wrapper's functions, in tool order - rather than the wrapper itself.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_MultiFunctionWrapper_UnknownName_ListsCallableFunctionNames()
        {
            CameraWrapperTool wrapper = new();
            StubLogger logger = new();
            ToolExecutionPolicy policy = CameraPolicy(wrapper: wrapper, logger: logger, settings: null,
                new StubTool { Name = "greet" });
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>(collection: wrapper.CreateAIFunctions()) };

            ToolExecutionPolicy.ToolCallResult refused = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "camera_zoom"), chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: refused.Succeeded);
            Assert.AreEqual(
                expected: "Error: Unknown tool 'camera_zoom'. Available tools: [greet, camera_look, camera_list]",
                actual: refused.Result.Result.ToString());
            Assert.AreEqual(expected: "unknown-tool", actual: policy.ExecutedTraces.Single().Source);
            Assert.AreEqual(expected: 0, actual: wrapper.Looks + wrapper.Lists);
            Assert.IsTrue(condition: logger.Logs.Any(line =>
                    line.Contains(
                        value: "'camera_zoom' - no repair found. Available: [greet, camera_look, camera_list]")),
                message: string.Join(separator: "\n", values: logger.Logs));
        }

        /// <summary>
        /// A wrapper's function runs under the wrapper's per-tool settings: its
        /// <see cref="ILlmTool.ToolTimeoutMsOverride"/> is the deadline scheduled for the call.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_MultiFunctionWrapper_FunctionUsesWrapperTimeoutOverride()
        {
            CameraWrapperTool wrapper = new() { ToolTimeoutMsOverride = 4321 };
            DeadlineRecordingMarshaler marshaler = new();
            ToolExecutionPolicy policy = CameraPolicy(wrapper: wrapper, logger: null,
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler));
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>(collection: wrapper.CreateAIFunctions()) };

            ToolExecutionPolicy.ToolCallResult ran = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "camera_list", args: new Dictionary<string, object?>()), chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: ran.Succeeded, message: ran.Result.Result.ToString());
            Assert.AreEqual(expected: 1, actual: wrapper.Lists);
            CollectionAssert.AreEqual(expected: new[] { 4321 }, actual: marshaler.Deadlines);
        }

        /// <summary>
        /// The ambiguity rule is unchanged and spans registered names and function names alike: an exact
        /// name still resolves, a case-only variant matching both is refused rather than guessed.
        /// </summary>
        [Test]
        public void TryRepairToolName_CaseVariantOfToolAndWrapperFunction_IsAmbiguous()
        {
            CameraWrapperTool wrapper = new();
            ToolExecutionPolicy policy = CameraPolicy(wrapper: wrapper, logger: null, settings: null,
                new StubTool { Name = "Camera_List" });

            Assert.AreEqual(expected: "camera_list",
                actual: policy.TryRepairToolName(fc: MakeToolCall(name: "camera_list"))?.Name);
            Assert.AreEqual(expected: "Camera_List",
                actual: policy.TryRepairToolName(fc: MakeToolCall(name: "Camera_List"))?.Name);
            Assert.IsNull(anObject: policy.TryRepairToolName(fc: MakeToolCall(name: "CAMERA_LIST")));
        }

        /// <summary>
        /// A wrapper narrowed by a request allowlist (<c>camera_look</c> allowed, <c>camera_list</c> not) runs
        /// the allowed function under the wrapper's own settings and refuses the other as an unknown tool, listing
        /// only what the request may call.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_WrapperNarrowedByAllowlist_RunsOnlyTheAllowedFunction()
        {
            CameraWrapperTool wrapper = new() { ToolTimeoutMsOverride = 4321 };
            ILlmTool narrowed =
                SkillSetToolResolver.RestrictToAllowedFunctions(tool: wrapper, allowed: new[] { "camera_look" });
            DeadlineRecordingMarshaler marshaler = new();
            ToolExecutionPolicy policy = new(logger: new StubLogger(),
                settings: new StubSettings().WithToolMarshaler(marshaler: marshaler),
                originalTools: new List<ILlmTool> { narrowed }, allowDuplicateToolCalls: false, roleId: "test",
                maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = new()
            {
                Tools = new List<MEAI.AITool>(collection: ((IAIFunctionsLlmTool)narrowed).CreateAIFunctions())
            };

            ToolExecutionPolicy.ToolCallResult refused = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "camera_list", args: new Dictionary<string, object?>()), chatOptions: opts,
                cancellationToken: CancellationToken.None);
            ToolExecutionPolicy.ToolCallResult ran = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "camera_look",
                    args: new Dictionary<string, object?> { [key: "target"] = "tree" }),
                chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: refused.Succeeded);
            Assert.AreEqual(expected: "Error: Unknown tool 'camera_list'. Available tools: [camera_look]",
                actual: refused.Result.Result.ToString());
            Assert.AreEqual(expected: 0, actual: wrapper.Lists,
                message: "the function the allowlist left out never runs");
            Assert.IsTrue(condition: ran.Succeeded, message: ran.Result.Result.ToString());
            Assert.AreEqual(expected: 1, actual: wrapper.Looks);
            CollectionAssert.AreEqual(expected: new[] { 4321 }, actual: marshaler.Deadlines,
                message: "the narrowed function runs under the wrapper's timeout override");
        }

        /// <summary>
        /// Same rule for a tool registered under its own name that never declared a metadata schema
        /// (<c>LlmToolBase</c> defaults to <c>{}</c>): the required names come from the bound function.
        /// </summary>
        [Test]
        public async Task ExecuteSingle_ToolWithEmptyMetadataSchema_MissingRequiredArgument_IsSchemaValidation()
        {
            int calls = 0;
            ToolExecutionPolicy policy = new(logger: new StubLogger(), settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool { Name = "grant_item", ParametersSchema = "{}" } },
                allowDuplicateToolCalls: false, roleId: "test", maxConsecutiveErrors: 3);
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: (Func<int, string>)(count =>
                {
                    calls += count;
                    return "granted";
                }),
                options: new MEAI.AIFunctionFactoryOptions { Name = "grant_item", Description = "Grant items." }));

            ToolExecutionPolicy.ToolCallResult refused = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "grant_item", args: new Dictionary<string, object?>()), chatOptions: opts,
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: refused.Succeeded);
            Assert.AreEqual(expected: 0, actual: calls);
            StringAssert.Contains(expected: "missing required argument(s): count",
                actual: refused.Result.Result.ToString());
            Assert.AreEqual(expected: "schema-validation", actual: policy.ExecutedTraces[index: 0].Source);

            ToolExecutionPolicy.ToolCallResult ran = await policy.ExecuteSingleAsync(
                fc: MakeToolCall(name: "grant_item", args: new Dictionary<string, object?> { [key: "count"] = 2 }),
                chatOptions: opts, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: ran.Succeeded);
            Assert.AreEqual(expected: 2, actual: calls);
        }
    }
}
#endif
