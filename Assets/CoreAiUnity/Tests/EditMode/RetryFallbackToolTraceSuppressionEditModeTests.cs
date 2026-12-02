using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Retry/fallback suppression must count only traces whose tool body actually ran.
    /// An error result carrying only rejected/never-invoked traces (unknown tool, duplicate,
    /// parse error, missing binding) executed nothing, so a retryable provider failure in the
    /// same turn must stay retry- and fallback-eligible. Any actually-invoked trace (including
    /// invoked-but-failed, which may have mutated state) must keep suppressing both.
    /// </summary>
    public sealed class RetryFallbackToolTraceSuppressionEditModeTests
    {
        private sealed class StubSettings : ICoreAISettings
        {
            public int MaxLuaRepairRetries => 3;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 30f;
            public int MaxLlmRequestRetries => 3;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public int ContextWindowTokens => 4096;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.7f;
            public int MaxToolCallRetries => 3;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableStreaming => true;
            public int MaxParallelToolCalls => 1;
            public int MaxToolResultChars => 8000;
            public ILlmAsyncMarshaler ToolInvocationMarshaler => PassThroughLlmAsyncMarshaler.Instance;
        }

        private static LlmToolCallTrace RejectedUnknownToolTrace()
        {
            return new LlmToolCallTrace(name: "no_such_tool", success: false, durationMs: 0d, source: "unknown-tool",
                detail: "Error: Unknown tool 'no_such_tool'.");
        }

        private static LlmToolCallTrace RejectedDuplicateTrace()
        {
            // An echo is a successful no-op (ok:true, duplicate:true), but the body did NOT run: for a retry
            // that still counts as "nothing was invoked", and the trace source decides that, not its Success.
            return new LlmToolCallTrace(name: "spawn", success: true, durationMs: 0d, source: "duplicate",
                detail:
                "{\"ok\":true,\"duplicate\":true,\"message\":\"Duplicate tool call 'spawn' with identical arguments: not executed again.\"}");
        }

        private static LlmToolCallTrace InvokedNativeTrace()
        {
            return new LlmToolCallTrace(name: "world_tool", success: false, durationMs: 3d, source: "native",
                detail: "threw: boom");
        }

        private sealed class RetryableFailureThenOkMock : ILlmClient
        {
            private readonly IReadOnlyList<LlmToolCallTrace> _firstFailureTraces;
            public int CompleteCallCount;

            public RetryableFailureThenOkMock(IReadOnlyList<LlmToolCallTrace> firstFailureTraces)
            {
                _firstFailureTraces = firstFailureTraces;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CompleteCallCount++;
                if (CompleteCallCount == 1)
                    return Task.FromResult(result: new LlmCompletionResult
                    {
                        Ok = false,
                        Error = "HTTP 429",
                        ErrorCode = LlmErrorCode.RateLimited,
                        HttpStatus = 429,
                        RetryAfterSeconds = 1,
                        ExecutedToolCalls = _firstFailureTraces
                    });

                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "recovered" });
            }
        }

        private sealed class FixedResultLlm : ILlmClient
        {
            private readonly LlmCompletionResult _result;
            public int CompleteCallCount;

            public FixedResultLlm(LlmCompletionResult result)
            {
                _result = result;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CompleteCallCount++;
                return Task.FromResult(result: _result);
            }
        }

#if COREAI_LLM
        [Test]
        public async Task DelegateLlmTool_MutateThenThrow_ReturnsErrorAndRecordsNativeTrace()
        {
            int sideEffects = 0;
            Func<string> body = () =>
            {
                sideEffects++;
                throw new JsonReaderException(message: "cannot convert mutated payload");
            };
            DelegateLlmTool tool = new(name: "grant_item", description: "Grant an item.", action: body);
            ToolExecutionPolicy policy = new(
                logger: NullLog.Instance,
                settings: new StubSettings(),
                originalTools: new ILlmTool[] { tool },
                allowDuplicateToolCalls: false,
                roleId: "Tester");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };
            MEAI.FunctionCallContent call = new(
                callId: "call_grant_item",
                name: tool.Name,
                arguments: new Dictionary<string, object>());

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: call, chatOptions: options,
                    cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 1, actual: sideEffects);
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: "Error: cannot convert mutated payload", actual: result.Result.Result.ToString());
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "native", actual: policy.ExecutedTraces[index: 0].Source);
        }

        /// <summary>
        /// An unconvertible argument is rejected BEFORE the body, so nothing was mutated and the trace says
        /// never-invoked: a retryable provider failure in the same turn stays retry- and fallback-eligible.
        /// <para>
        /// WHY this test previously expected the opposite (<c>native</c>, "invoked") and that was wrong: the
        /// verdict used to be guessed by looking for the delegate's method in the exception stack, which
        /// IL2CPP/WebGL strips - so an exception FROM THE BODY was read as a binding failure and the retry
        /// decorators replayed a turn that had already changed the world. Deleting that guess was right; but
        /// the distinction did not stay deleted. <c>TryBindArgumentsStructurally</c> now runs MEAI's own
        /// coercion standalone BEFORE the invocation boundary, so the rejection is proof, not inference, and
        /// the conservative reading has nothing left to protect against here.
        /// </para>
        /// </summary>
        [Test]
        public async Task DelegateLlmTool_ArgumentCoercionFailure_IsRejectedBeforeInvocation()
        {
            int sideEffects = 0;
            Func<int, string> body = count =>
            {
                sideEffects += count;
                return "ok";
            };
            DelegateLlmTool tool = new(name: "grant_items", description: "Grant items.", action: body);
            ToolExecutionPolicy policy = new(
                logger: NullLog.Instance,
                settings: new StubSettings(),
                originalTools: new ILlmTool[] { tool },
                allowDuplicateToolCalls: false,
                roleId: "Tester");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };
            MEAI.FunctionCallContent call = new(
                callId: "call_grant_items",
                name: tool.Name,
                arguments: new Dictionary<string, object> { [key: "count"] = "not-an-integer" });

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: call, chatOptions: options,
                    cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 0, actual: sideEffects,
                message: "The argument must still be rejected before the body runs");
            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "arg-conversion", actual: policy.ExecutedTraces[index: 0].Source);
            Assert.IsFalse(
                condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(trace: policy.ExecutedTraces[index: 0]),
                message: "Only a call that crossed the invocation boundary may suppress retry/fallback replay");
        }

        private enum StubColor
        {
            Red,
            Green,
            Blue
        }

        [Flags]
        private enum StubFlags
        {
            None = 0,
            A = 1,
            B = 2,
            C = 4
        }

        /// <summary>
        /// Shapes the structural arg preflight (<c>TryBindArgumentsStructurally</c>) must accept because
        /// MEAI's own binder accepts them. Each case names the tool, the argument MEAI would bind
        /// successfully, and an assertion on the value the delegate actually received.
        /// </summary>
        private static IEnumerable<TestCaseData> ArgConversionParityCases()
        {
            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                string received = null;
                Action<string> body = s => received = s;
                DelegateLlmTool tool = new(name: "echo_string", description: "Echo a string.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "s", rawValue: "hello");
                Assert.AreEqual(expected: "hello", actual: received);
            })).SetName(name: "ArgConversionParity_ValueAlreadyOfParameterType");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                int received = -1;
                Action<int> body = i => received = i;
                DelegateLlmTool tool = new(name: "echo_int", description: "Echo an int.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "i", rawValue: 42L);
                Assert.AreEqual(expected: 42, actual: received);
            })).SetName(name: "ArgConversionParity_LongToInt");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                float received = -1f;
                Action<float> body = f => received = f;
                DelegateLlmTool tool = new(name: "echo_float", description: "Echo a float.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "f", rawValue: 3.5d);
                Assert.AreEqual(expected: 3.5f, actual: received);
            })).SetName(name: "ArgConversionParity_DoubleToFloat");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                string received = null;
                Action<string> body = s => received = s;
                DelegateLlmTool tool = new(name: "echo_json_string", description: "Echo a string.", action: body);
                System.Text.Json.JsonElement element =
                    System.Text.Json.JsonDocument.Parse(json: "\"hi\"").RootElement;
                await AssertAcceptedAsync(tool: tool, argName: "s", rawValue: element);
                Assert.AreEqual(expected: "hi", actual: received);
            })).SetName(name: "ArgConversionParity_JsonStringElementToString");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                StubColor received = StubColor.Red;
                Action<StubColor> body = c => received = c;
                DelegateLlmTool tool = new(name: "echo_enum", description: "Echo an enum.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "c", rawValue: "Green");
                Assert.AreEqual(expected: StubColor.Green, actual: received);
            })).SetName(name: "ArgConversionParity_EnumFromName");

            // WHY these four sit next to the bare name: they are the other shapes the binder's string-value
            // route (JsonStringEnumConverter) and its content route accept for an enum - a name in the
            // wrong case, a flags list, an integer and an integer written as a string. The preflight must
            // take every one of them, or a model that spells "green" is refused for a call MEAI runs.
            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                StubColor received = StubColor.Red;
                Action<StubColor> body = c => received = c;
                DelegateLlmTool tool = new(name: "echo_enum_lower", description: "Echo an enum.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "c", rawValue: "green");
                Assert.AreEqual(expected: StubColor.Green, actual: received);
            })).SetName(name: "ArgConversionParity_EnumFromWrongCaseName");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                StubFlags received = StubFlags.None;
                Action<StubFlags> body = f => received = f;
                DelegateLlmTool tool = new(name: "echo_flags", description: "Echo flags.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "f", rawValue: "A, C");
                Assert.AreEqual(expected: StubFlags.A | StubFlags.C, actual: received);
            })).SetName(name: "ArgConversionParity_FlagsEnumFromNameCombination");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                StubColor received = StubColor.Red;
                Action<StubColor> body = c => received = c;
                DelegateLlmTool tool = new(name: "echo_enum_number", description: "Echo an enum.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "c", rawValue: 2L);
                Assert.AreEqual(expected: StubColor.Blue, actual: received);
            })).SetName(name: "ArgConversionParity_EnumFromNumericValue");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                StubColor received = StubColor.Red;
                Action<StubColor> body = c => received = c;
                DelegateLlmTool tool = new(name: "echo_enum_numeric_string", description: "Echo an enum.",
                    action: body);
                await AssertAcceptedAsync(tool: tool, argName: "c", rawValue: "2");
                Assert.AreEqual(expected: StubColor.Blue, actual: received);
            })).SetName(name: "ArgConversionParity_EnumFromNumericString");

            // WHY the six below sit with the enum shapes: the content-only reading 7.41.2 shipped refused
            // every string that is not JSON, and the enum was merely the member of that class a model hit
            // first. Guid, DateTime, TimeSpan, Uri, char and a nullable enum are the others the binder's
            // string-value route accepts; without a case each, the fix could regress for five of the six
            // types it was shipped for while every enum test stayed green.
            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                Guid received = Guid.Empty;
                Action<Guid> body = g => received = g;
                DelegateLlmTool tool = new(name: "echo_guid", description: "Echo a guid.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "g", rawValue: "3f2504e0-4f89-11d3-9a0c-0305e82c3301");
                Assert.AreEqual(expected: Guid.Parse(input: "3f2504e0-4f89-11d3-9a0c-0305e82c3301"), actual: received);
            })).SetName(name: "ArgConversionParity_GuidFromString");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                DateTime received = DateTime.MinValue;
                Action<DateTime> body = d => received = d;
                DelegateLlmTool tool = new(name: "echo_datetime", description: "Echo a date.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "d", rawValue: "2026-09-16T10:30:00Z");
                Assert.AreEqual(
                    expected: new DateTime(year: 2026, month: 9, day: 16, hour: 10, minute: 30, second: 0,
                        kind: DateTimeKind.Utc), actual: received.ToUniversalTime());
            })).SetName(name: "ArgConversionParity_DateTimeFromIsoString");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                TimeSpan received = TimeSpan.Zero;
                Action<TimeSpan> body = t => received = t;
                DelegateLlmTool tool = new(name: "echo_timespan", description: "Echo a duration.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "t", rawValue: "01:30:00");
                Assert.AreEqual(expected: TimeSpan.FromMinutes(value: 90), actual: received);
            })).SetName(name: "ArgConversionParity_TimeSpanFromString");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                Uri received = null;
                Action<Uri> body = u => received = u;
                DelegateLlmTool tool = new(name: "echo_uri", description: "Echo a uri.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "u", rawValue: "https://example.com/docs?q=1");
                Assert.AreEqual(expected: new Uri(uriString: "https://example.com/docs?q=1"), actual: received);
            })).SetName(name: "ArgConversionParity_UriFromString");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                char received = '\0';
                Action<char> body = c => received = c;
                DelegateLlmTool tool = new(name: "echo_char", description: "Echo a char.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "c", rawValue: "x");
                Assert.AreEqual(expected: 'x', actual: received);
            })).SetName(name: "ArgConversionParity_CharFromSingleCharacterString");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                StubColor? received = null;
                Action<StubColor?> body = c => received = c;
                DelegateLlmTool tool = new(name: "echo_nullable_enum", description: "Echo an optional enum.",
                    action: body);
                await AssertAcceptedAsync(tool: tool, argName: "c", rawValue: "Green");
                Assert.AreEqual(expected: StubColor.Green, actual: received);
            })).SetName(name: "ArgConversionParity_NullableEnumFromName");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                object received = null;
                Action<object> body = o => received = o;
                DelegateLlmTool tool = new(name: "echo_object", description: "Echo an object.", action: body);
                System.Text.Json.JsonElement element =
                    System.Text.Json.JsonDocument.Parse(json: "{\"x\":1}").RootElement;
                await AssertAcceptedAsync(tool: tool, argName: "o", rawValue: element);
                Assert.IsNotNull(anObject: received);
            })).SetName(name: "ArgConversionParity_JsonElementToObject");

            // The production shape of spawn_quiz: the normalizer hands an object argument as a compact
            // JSON string, and MEAI binds that string's CONTENT into a typed parameter. The preflight
            // must accept exactly what the binder accepts - otherwise the call failed before the tool
            // body ran.
            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                StubPayload received = null;
                Action<StubPayload> body = p => received = p;
                DelegateLlmTool tool = new(name: "echo_payload", description: "Echo a payload.", action: body);
                await AssertAcceptedAsync(tool: tool, argName: "p", rawValue: "{\"name\":\"kit\",\"count\":2}");
                Assert.IsNotNull(anObject: received);
                Assert.AreEqual(expected: "kit", actual: received.Name);
                Assert.AreEqual(expected: 2, actual: received.Count);
            })).SetName(name: "ArgConversionParity_JsonStringToComplexParameter");
        }

        private sealed class StubPayload
        {
            public string Name { get; set; }

            public int Count { get; set; }
        }

        /// <summary>
        /// Fails the calling test if <c>TryBindArgumentsStructurally</c> rejects a shape MEAI itself
        /// would have bound (surfaced as an "arg-conversion" trace instead of an executed "native" one).
        /// </summary>
        private static async Task AssertAcceptedAsync(DelegateLlmTool tool, string argName, object rawValue)
        {
            ToolExecutionPolicy policy = new(
                logger: NullLog.Instance,
                settings: new StubSettings(),
                originalTools: new ILlmTool[] { tool },
                allowDuplicateToolCalls: false,
                roleId: "Tester");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };
            MEAI.FunctionCallContent call = new(
                callId: "call_" + tool.Name,
                name: tool.Name,
                arguments: new Dictionary<string, object> { [key: argName] = rawValue });

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: call, chatOptions: options,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded,
                message: $"MEAI would accept this value for tool '{tool.Name}'; the structural preflight must not " +
                         $"reject it. Got: {result.Result.Result}");
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "native", actual: policy.ExecutedTraces[index: 0].Source);
        }

        [TestCaseSource(sourceName: nameof(ArgConversionParityCases))]
        public async Task ArgConversionParity(Func<Task> scenario)
        {
            await scenario();
        }

        /// <summary>
        /// Shapes the structural arg preflight must REJECT because MEAI's own binder rejects them: its last
        /// resort hands the raw value to reflection, which throws "cannot be converted". The rejection has
        /// to land before the body and be traced as never-invoked - which proves the string-value fallback
        /// that admits an enum name is a second binder route, not a loosened check.
        /// <para>
        /// WHY the lambda parameter is NAMED and matches the argument key: MEAI derives the tool's schema
        /// and its <c>required</c> list from the delegate's parameter names. A discard-style <c>_ =></c>
        /// declares a parameter called "_", the call's "c" is then a MISSING required argument, and the
        /// policy rejects it one stage earlier as "schema-validation" - a real refusal, but of the wrong
        /// thing: the preflight under test never sees the value.
        /// </para>
        /// </summary>
        private static IEnumerable<TestCaseData> ArgConversionRejectionCases()
        {
            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                int bodyRuns = 0;
                Action<StubColor> body = c => bodyRuns++;
                DelegateLlmTool tool = new(name: "echo_enum", description: "Echo an enum.", action: body);
                await AssertRejectedAsync(tool: tool, argName: "c", rawValue: "Purple");
                Assert.AreEqual(expected: 0, actual: bodyRuns);
            })).SetName(name: "ArgConversionRejection_EnumFromUnknownName");

            yield return new TestCaseData(arg: new Func<Task>(async () =>
            {
                int bodyRuns = 0;
                Action<StubFlags> body = f => bodyRuns++;
                DelegateLlmTool tool = new(name: "echo_flags", description: "Echo flags.", action: body);
                await AssertRejectedAsync(tool: tool, argName: "f", rawValue: "A, Q");
                Assert.AreEqual(expected: 0, actual: bodyRuns);
            })).SetName(name: "ArgConversionRejection_FlagsEnumWithUnknownMember");
        }

        /// <summary>
        /// Fails the calling test if <c>TryBindArgumentsStructurally</c> lets through a shape MEAI itself
        /// would have refused, or refuses it anywhere other than before the body ("arg-conversion").
        /// </summary>
        private static async Task AssertRejectedAsync(DelegateLlmTool tool, string argName, object rawValue)
        {
            ToolExecutionPolicy policy = new(
                logger: NullLog.Instance,
                settings: new StubSettings(),
                originalTools: new ILlmTool[] { tool },
                allowDuplicateToolCalls: false,
                roleId: "Tester");
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { tool.CreateAIFunction() } };
            MEAI.FunctionCallContent call = new(
                callId: "call_" + tool.Name,
                name: tool.Name,
                arguments: new Dictionary<string, object> { [key: argName] = rawValue });

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: call, chatOptions: options,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded,
                message: $"MEAI would reject this value for tool '{tool.Name}'; the structural preflight must reject " +
                         $"it too. Got: {result.Result.Result}");
            Assert.AreEqual(expected: 1, actual: policy.ExecutedTraces.Count);
            Assert.AreEqual(expected: "arg-conversion", actual: policy.ExecutedTraces[index: 0].Source);
            Assert.IsFalse(
                condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(trace: policy.ExecutedTraces[index: 0]),
                message: "A structurally rejected call never crossed the invocation boundary");
        }

        [TestCaseSource(sourceName: nameof(ArgConversionRejectionCases))]
        public async Task ArgConversionRejection(Func<Task> scenario)
        {
            await scenario();
        }
#endif

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task LoggingDecorator_RetryableFailure_OnlyRejectedTraces_RetryProceeds()
        {
            RetryableFailureThenOkMock inner = new(firstFailureTraces: new[]
            {
                RejectedUnknownToolTrace(),
                RejectedDuplicateTrace()
            });
            LoggingLlmClientDecorator dec = new(inner: inner, logger: NullLog.Instance, requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 1);

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Tester",
                TraceId = "rejected-traces-retry",
                UserPayload = "x"
            });

            Assert.IsTrue(condition: result.Ok, message: "A 429 after only rejected tool calls must be retried");
            Assert.AreEqual(expected: "recovered", actual: result.Content);
            Assert.AreEqual(expected: 2, actual: inner.CompleteCallCount);
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task LoggingDecorator_RetryableFailure_ExecutedTrace_RetrySuppressed()
        {
            RetryableFailureThenOkMock inner = new(firstFailureTraces: new[] { InvokedNativeTrace() });
            LoggingLlmClientDecorator dec = new(inner: inner, logger: NullLog.Instance, requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 1);

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Tester",
                TraceId = "executed-trace-no-retry",
                UserPayload = "x"
            });

            Assert.IsFalse(condition: result.Ok, message: "A turn whose tool body ran must never be blindly retried");
            Assert.AreEqual(expected: 1, actual: inner.CompleteCallCount);
            Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count);
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task FallbackDecorator_RetryableFailure_OnlyRejectedTraces_FallsBack()
        {
            FixedResultLlm primary = new(result: new LlmCompletionResult
            {
                Ok = false,
                Error = "HTTP 429",
                ErrorCode = LlmErrorCode.RateLimited,
                ExecutedToolCalls = new[] { RejectedUnknownToolTrace() }
            });
            FixedResultLlm secondary = new(result: new LlmCompletionResult { Ok = true, Content = "secondary" });
            FallbackLlmClientDecorator dec = new(primary: primary, secondary: secondary, logger: NullLog.Instance);

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Tester",
                UserPayload = "x"
            });

            Assert.IsTrue(condition: result.Ok, message: "Nothing executed, so the secondary provider must be tried");
            Assert.AreEqual(expected: "secondary", actual: result.Content);
            Assert.AreEqual(expected: 1, actual: primary.CompleteCallCount);
            Assert.AreEqual(expected: 1, actual: secondary.CompleteCallCount);
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task FallbackDecorator_RetryableFailure_ExecutedTrace_DoesNotFallBack()
        {
            FixedResultLlm primary = new(result: new LlmCompletionResult
            {
                Ok = false,
                Error = "HTTP 503 after mutation",
                ErrorCode = LlmErrorCode.BackendUnavailable,
                ExecutedToolCalls = new[] { InvokedNativeTrace() }
            });
            FixedResultLlm secondary = new(result: new LlmCompletionResult { Ok = true, Content = "secondary" });
            FallbackLlmClientDecorator dec = new(primary: primary, secondary: secondary, logger: NullLog.Instance);

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Tester",
                UserPayload = "x"
            });

            Assert.IsFalse(condition: result.Ok,
                message: "A turn that invoked a tool must not be replayed on the secondary");
            Assert.AreEqual(expected: 0, actual: secondary.CompleteCallCount);
        }

        /// <summary>
        /// Defect: the streaming fallback checked whether the code was retryable before it checked for
        /// ExecutedToolCalls on the failing chunk. A "tool ran, then 503" chunk moved the turn to the
        /// secondary, and the tool was executed a second time.
        /// </summary>
        [Test]
        [Timeout(timeout: 20_000)]
        public async Task FallbackDecorator_Streaming_RetryableErrorChunkAfterToolExecution_DoesNotFallBack()
        {
            LlmStreamChunk failedAfterTool = new()
            {
                IsDone = true,
                Error = "HTTP 503 after the tool already ran",
                ErrorCode = LlmErrorCode.BackendUnavailable,
                ExecutedToolCalls = new[] { InvokedNativeTrace() }
            };
            ScriptedStreamingLlm primary = new(failedAfterTool);
            ScriptedStreamingLlm secondary = new(
                new LlmStreamChunk { Text = "secondary" },
                new LlmStreamChunk { IsDone = true });
            FallbackLlmClientDecorator dec = new(primary: primary, secondary: secondary, logger: NullLog.Instance);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in dec.CompleteStreamingAsync(request: new LlmCompletionRequest
                           {
                               AgentRoleId = "Tester",
                               UserPayload = "x"
                           }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 0, actual: secondary.StreamCallCount,
                message: "A turn whose tool body ran must not be replayed on the secondary backend");
            Assert.AreEqual(expected: 0, actual: dec.FallbackCount);
            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreSame(expected: failedAfterTool, actual: chunks[index: 0],
                message: "The post-tool failure must reach the caller unchanged");
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task FallbackDecorator_TimeoutFailureResult_IsFallbackEligible()
        {
            FixedResultLlm primary = new(result: new LlmCompletionResult
            {
                Ok = false,
                Error = "LLM request timed out after 30s without a response.",
                ErrorCode = LlmErrorCode.Timeout
            });
            FixedResultLlm secondary = new(result: new LlmCompletionResult { Ok = true, Content = "secondary" });
            FallbackLlmClientDecorator dec = new(primary: primary, secondary: secondary, logger: NullLog.Instance);

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Tester",
                UserPayload = "x"
            });

            Assert.IsTrue(condition: result.Ok, message: "A transport timeout on the primary must reach the secondary");
            Assert.AreEqual(expected: 1, actual: secondary.CompleteCallCount);
        }


        /// <summary>
        /// Every trace source production actually emits must be classified ON PURPOSE by
        /// <see cref="LoggingLlmClientDecorator.TraceIndicatesInvocation"/>, i.e. named in the
        /// classifier test below.
        /// <para>
        /// WHY this exists rather than trust review: the same defect has now landed three times, each
        /// time through the same door. The classifier's <c>default</c> branch fails safe ("assume the
        /// tool ran"), which is right for an unknown source but silent for a KNOWN one - a source that
        /// simply nobody added to the list behaves as if a tool executed, and the only visible symptom
        /// is a lesson turn lost to a 429 that could have been retried. "arg-conversion" was removed as
        /// dead and had to come back; "tools-disabled" was never added at all. This test makes the
        /// omission loud at the moment it happens instead of at the moment a learner loses a turn.
        /// </para>
        /// </summary>
        [Test]
        public void EveryEmittedTraceSource_IsClassifiedOnPurpose()
        {
            string policy = Path.Combine(
                path1: Application.dataPath,
                path2: "CoreAI/Runtime/Core/Features/Llm/ToolExecutionPolicy.cs");
            Assert.IsTrue(condition: File.Exists(path: policy),
                message: "ToolExecutionPolicy.cs moved: this guard needs its new path.");

            // Sources are recorded as a string argument to RecordSyntheticTrace(name, ok, ms, "<source>", ...).
            HashSet<string> emitted = Regex
                .Matches(input: File.ReadAllText(path: policy),
                    pattern: @"RecordSyntheticTrace\([^;]*?""(?<source>[a-z][a-z-]*)""")
                .Select(match => match.Groups[groupname: "source"].Value)
                .ToHashSet(comparer: StringComparer.Ordinal);
            Assert.IsNotEmpty(collection: emitted,
                message: "No trace sources found - the recording call was renamed and this guard went blind.");

            string classifierTest = File.ReadAllText(path: Path.Combine(
                path1: Application.dataPath,
                path2: "CoreAiUnity/Tests/EditMode/RetryFallbackToolTraceSuppressionEditModeTests.cs"));
            // WHY the newline and the indent are part of the needle: the method name also appears in
            // this guard's summary, in its failure message, AND in this very constant - all of which
            // sit ABOVE the real declaration in the file. The first version searched for the bare
            // declaration text and matched the constant holding it, sliced an empty body, and
            // reported every source as unclassified. A guard that cannot find what it guards is
            // worse than none: it fails loudly for the wrong reason. Only a real declaration starts
            // a line at method indentation.
            const string declaration = "\n        public void TraceIndicatesInvocation_ClassifiesSourcesCorrectly()";
            int pinned = classifierTest.IndexOf(value: declaration, comparisonType: StringComparison.Ordinal);
            Assert.Greater(arg1: pinned, arg2: -1,
                message: "The classifier test was renamed: this guard cannot find what it checks.");
            int nextTest = classifierTest.IndexOf(value: "[Test]", startIndex: pinned,
                comparisonType: StringComparison.Ordinal);
            string pinnedBody = nextTest < 0
                ? classifierTest.Substring(startIndex: pinned)
                : classifierTest.Substring(startIndex: pinned, length: nextTest - pinned);

            List<string> unclassified = emitted
                .Where(source =>
                    !pinnedBody.Contains(value: "\"" + source + "\"", comparisonType: StringComparison.Ordinal))
                .OrderBy(source => source, comparer: StringComparer.Ordinal)
                .ToList();

            Assert.IsEmpty(
                collection: unclassified,
                message: "These trace sources are emitted by ToolExecutionPolicy but never pinned in " +
                         "TraceIndicatesInvocation_ClassifiesSourcesCorrectly, so they silently fall to the " +
                         "fail-safe default of \"a tool ran\" - which suppresses retry and failover for a turn " +
                         "that may have executed nothing. Decide for each, and pin it with the reason: " +
                         string.Join(separator: ", ", values: unclassified));
        }

        [Test]
        public void TraceIndicatesInvocation_ClassifiesSourcesCorrectly()
        {
            Assert.IsFalse(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "duplicate")));
            Assert.IsFalse(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "parse-error")));
            Assert.IsFalse(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "unknown-tool")));
            Assert.IsFalse(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "missing")));
            Assert.IsFalse(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "unbound-native")));
            Assert.IsFalse(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "schema-validation")));
            // WHY this one is pinned explicitly: it was once removed from the classifier as a dead branch,
            // because the source had stopped being emitted. The structural argument preflight emits it
            // again, and without this assertion the branch reads as dead a second time - while deleting it
            // now silently costs a retry/failover for a turn that provably executed nothing.
            Assert.IsFalse(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "arg-conversion")));
            // WHY: ToolMode = None means the policy refused the call before reaching the function,
            // so nothing ran and the surrounding request stays retry/failover eligible.
            Assert.IsFalse(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "tools-disabled")));

            Assert.IsTrue(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: true, durationMs: 5d, source: "native")));
            // WHY "blocked" is TRUE while every other refusal is false: it is recorded when an
            // EARLIER invocation in the same turn did not observe its deadline, so that body may
            // still be running. Replaying the turn could execute it twice. A lost turn is cheaper
            // than a mutation applied twice - this is a decision, not a gap in the list.
            Assert.IsTrue(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 0d, source: "blocked")));
            Assert.IsTrue(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 5d, source: "native")));
            Assert.IsTrue(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 5d, source: "timeout")));
            // WHY: unknown/new sources must fail safe as "invoked" so double-execution
            // protection holds even if a new trace source is added later.
            Assert.IsTrue(condition: LoggingLlmClientDecorator.TraceIndicatesInvocation(
                trace: new LlmToolCallTrace(name: "t", success: false, durationMs: 5d, source: "some-future-source")));
        }

        [Test]
        public void HasInvokedToolCalls_EmptyOrRejectedOnly_ReturnsFalse()
        {
            Assert.IsFalse(condition: LoggingLlmClientDecorator.HasInvokedToolCalls(traces: null));
            Assert.IsFalse(
                condition: LoggingLlmClientDecorator.HasInvokedToolCalls(traces: Array.Empty<LlmToolCallTrace>()));
            Assert.IsFalse(condition: LoggingLlmClientDecorator.HasInvokedToolCalls(traces: new[]
            {
                RejectedUnknownToolTrace(),
                RejectedDuplicateTrace()
            }));
            Assert.IsTrue(condition: LoggingLlmClientDecorator.HasInvokedToolCalls(traces: new[]
            {
                RejectedDuplicateTrace(),
                InvokedNativeTrace()
            }));
        }

        private sealed class ScriptedStreamingLlm : ILlmClient
        {
            private readonly LlmStreamChunk[] _chunks;
            public int StreamCallCount;

            public ScriptedStreamingLlm(params LlmStreamChunk[] chunks)
            {
                _chunks = chunks;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = false, Error = "streaming only" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamCallCount++;
                foreach (LlmStreamChunk chunk in _chunks)
                {
                    await Task.Yield();
                    yield return chunk;
                }
            }
        }

        private sealed class FixedResultClient : ILlmClient
        {
            public LlmCompletionResult Result;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: Result);
            }
        }

        [Test]
        public async Task DefaultStreamAdapter_TerminalChunk_KeepsCumulativePromptTokensAndCarriesLastRoundtrip()
        {
            ILlmClient client = new FixedResultClient
            {
                Result = new LlmCompletionResult
                {
                    Ok = true,
                    Content = "hi",
                    PromptTokens = 100,
                    LastRoundtripPromptTokens = 25,
                    CompletionTokens = 40,
                    TotalTokens = 140
                }
            };

            LlmStreamChunk terminal = null;
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest()))
                if (chunk.IsDone)
                    terminal = chunk;

            Assert.IsNotNull(anObject: terminal);
            Assert.AreEqual(expected: 100, actual: terminal.PromptTokens,
                message: "PromptTokens must stay the cumulative turn sum");
            Assert.AreEqual(expected: 25, actual: terminal.LastRoundtripPromptTokens,
                message: "calibration field must carry the last roundtrip's prompt size");
            Assert.AreEqual(expected: terminal.PromptTokens + terminal.CompletionTokens, actual: terminal.TotalTokens);
        }
    }
}
