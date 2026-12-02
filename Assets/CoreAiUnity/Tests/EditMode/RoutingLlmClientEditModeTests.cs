using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Messaging;
using MessagePipe;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class RoutingLlmClientEditModeTests
    {
        /// <summary>
        /// Client stub with full streaming support: configured chunks followed by a final done chunk.
        /// </summary>
        private sealed class StreamingMockLlm : ILlmClient
        {
            private readonly string[] _parts;
            public int CompleteAsyncCalls { get; private set; }
            public int StreamingCalls { get; private set; }

            public StreamingMockLlm(params string[] parts)
            {
                _parts = parts;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CompleteAsyncCalls++;
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = string.Concat(values: _parts),
                    Model = "test-model",
                    PromptTokens = 10,
                    CompletionTokens = 5,
                    TotalTokens = 15,
                    CacheReadTokens = 8,
                    CacheWriteTokens = 4
                });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                StreamingCalls++;
                foreach (string part in _parts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new LlmStreamChunk { Text = part };
                    await Task.Yield();
                }

                yield return new LlmStreamChunk
                {
                    IsDone = true,
                    Text = string.Empty,
                    Model = "test-model",
                    PromptTokens = 10,
                    CompletionTokens = 5,
                    TotalTokens = 15,
                    CacheReadTokens = 8,
                    CacheWriteTokens = 4
                };
            }
        }

        internal sealed class FakeRegistry : ILlmClientRegistry
        {
            private readonly Dictionary<string, ILlmClient> _byRole = new();
            private readonly Dictionary<string, string> _profileByRole = new();
            private readonly Dictionary<string, LlmExecutionMode> _modeByRole = new();
            private readonly ILlmClient _fallback;

            public FakeRegistry(ILlmClient fallback)
            {
                _fallback = fallback;
            }

            public void Register(string roleId, ILlmClient client)
            {
                _byRole[key: roleId] = client;
                _profileByRole[key: roleId] = roleId + "Profile";
                _modeByRole[key: roleId] = LlmExecutionMode.ClientOwnedApi;
            }

            public ILlmClient ResolveClientForRole(string roleId)
            {
                return _byRole.TryGetValue(key: roleId, value: out ILlmClient c) ? c : _fallback;
            }

            public int ResolveContextWindowForRole(string roleId)
            {
                return 4096;
            }

            public LlmExecutionMode ResolveExecutionModeForRole(string roleId)
            {
                return _modeByRole.TryGetValue(key: roleId, value: out LlmExecutionMode mode)
                    ? mode
                    : LlmExecutionMode.Auto;
            }

            public string ResolveProfileIdForRole(string roleId)
            {
                return _profileByRole.TryGetValue(key: roleId, value: out string profileId) ? profileId : "fallback";
            }

            /// <summary>Every route-health report, in order: (profile, code, error). Successes report None.</summary>
            public List<(string ProfileId, LlmErrorCode Code, string Error)> HealthReports { get; } = new();

            public void ReportRouteFailure(string profileId, long generation, LlmErrorCode errorCode, string error)
            {
                HealthReports.Add(item: (profileId, errorCode, error));
            }
        }

        private sealed class CapturingPublisher<T> : IPublisher<T>
        {
            public readonly List<T> Messages = new();

            public void Publish(T message)
            {
                Messages.Add(item: message);
            }
        }

        private sealed class ThrowingLlm : ILlmClient
        {
            private readonly Exception _ex;

            public ThrowingLlm(Exception ex)
            {
                _ex = ex;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromException<LlmCompletionResult>(exception: _ex);
            }
        }

        /// <summary>
        /// Client stub emulating an OpenAI-compatible server that returns NO usage object
        /// (LM Studio commonly omits it, including on the streaming final chunk).
        /// </summary>
        private sealed class NoUsageMockLlm : ILlmClient
        {
            private readonly string[] _parts;

            public NoUsageMockLlm(params string[] parts)
            {
                _parts = parts;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = string.Concat(values: _parts),
                    Model = "local-model"
                });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                foreach (string part in _parts)
                {
                    yield return new LlmStreamChunk { Text = part };
                    await Task.Yield();
                }

                yield return new LlmStreamChunk { IsDone = true, Text = string.Empty, Model = "local-model" };
            }
        }

        [Test]
        public async Task CompleteAsync_NoServerUsage_PublishesEstimatedNonZeroUsage()
        {
            NoUsageMockLlm inner = new("Hello from the local model, a fairly long answer.");
            FakeRegistry registry = new(fallback: inner);
            CapturingPublisher<LlmUsageReported> usage = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: null, usageReportedPublisher: usage);

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "X",
                TraceId = "trace-est",
                SystemPrompt = new string(c: 's', count: 400),
                UserPayload = new string(c: 'u', count: 200)
            };

            LlmCompletionResult result = await routing.CompleteAsync(request: request);

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: 1, actual: usage.Messages.Count,
                message: "A completion without server usage must still publish an estimated LlmUsageReported");
            LlmUsageReported reported = usage.Messages[index: 0];
            Assert.Greater(arg1: reported.PromptTokens ?? 0, arg2: 0,
                message: "Estimated prompt tokens must be non-zero");
            Assert.Greater(arg1: reported.CompletionTokens ?? 0, arg2: 0,
                message: "Estimated completion tokens must be non-zero");
            Assert.AreEqual(
                expected: (reported.PromptTokens ?? 0) + (reported.CompletionTokens ?? 0),
                actual: reported.TotalTokens ?? 0);
            // ~4 chars/token: 600 prompt chars => 150 tokens.
            Assert.AreEqual(expected: 150, actual: reported.PromptTokens);
        }

        [Test]
        public async Task Streaming_NoServerUsageOnFinalChunk_PublishesEstimatedNonZeroUsage()
        {
            NoUsageMockLlm inner = new("Hello ", "streamed ", "world, quite a few tokens here.");
            FakeRegistry registry = new(fallback: inner);
            CapturingPublisher<LlmUsageReported> usage = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: null, usageReportedPublisher: usage);

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "X",
                TraceId = "trace-est-stream",
                UserPayload = new string(c: 'u', count: 120)
            };

            await foreach (LlmStreamChunk _ in routing.CompleteStreamingAsync(request: request))
            {
            }

            Assert.AreEqual(expected: 1, actual: usage.Messages.Count,
                message: "A stream without server usage must still publish an estimated LlmUsageReported");
            LlmUsageReported reported = usage.Messages[index: 0];
            Assert.IsTrue(condition: reported.Streaming);
            Assert.IsTrue(condition: reported.Success);
            Assert.Greater(arg1: reported.PromptTokens ?? 0, arg2: 0,
                message: "Estimated prompt tokens must be non-zero");
            Assert.Greater(arg1: reported.CompletionTokens ?? 0, arg2: 0,
                message: "Estimated completion tokens must be non-zero");
            Assert.AreEqual(expected: "local-model", actual: reported.Model);
        }

        [Test]
        public async Task CompleteAsync_ServerUsagePresent_IsNotOverriddenByEstimate()
        {
            StreamingMockLlm inner = new("ok");
            FakeRegistry registry = new(fallback: inner);
            CapturingPublisher<LlmUsageReported> usage = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: null, usageReportedPublisher: usage);

            await routing.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "X",
                UserPayload = new string(c: 'u', count: 4000)
            });

            Assert.AreEqual(expected: 1, actual: usage.Messages.Count);
            Assert.AreEqual(expected: 10, actual: usage.Messages[index: 0].PromptTokens,
                message: "Server-reported usage must win over the estimate");
            Assert.AreEqual(expected: 15, actual: usage.Messages[index: 0].TotalTokens);
        }

        [Test]
        public async Task CompleteAsync_LlmOperationTimeoutException_PublishesTimeout()
        {
            ThrowingLlm inner = new(ex: new LlmOperationTimeoutException());
            FakeRegistry registry = new(fallback: inner);
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            try
            {
                await routing.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" });
                Assert.Fail(message: "expected throw");
            }
            catch (LlmOperationTimeoutException)
            {
            }

            Assert.AreEqual(expected: 1, actual: completed.Messages.Count);
            Assert.IsFalse(condition: completed.Messages[index: 0].Success);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: completed.Messages[index: 0].ErrorCode);
        }

        [Test]
        public async Task CompleteAsync_OperationCanceledException_PublishesCancelled()
        {
            using CancellationTokenSource cts = new();
            cts.Cancel();
            ThrowingLlm inner = new(ex: new OperationCanceledException(token: cts.Token));
            FakeRegistry registry = new(fallback: inner);
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            try
            {
                await routing.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" });
                Assert.Fail(message: "expected throw");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: 1, actual: completed.Messages.Count);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode);
        }

        [Test]
        public async Task CompleteAsync_TimeoutExceptionAfterCallerCancelled_PublishesCancelled()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            ThrowingLlm inner = new(ex: new LlmOperationTimeoutException());
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: new FakeRegistry(fallback: inner), backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            try
            {
                await routing.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" },
                    cancellationToken: caller.Token);
                Assert.Fail(message: "expected throw");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: 1, actual: completed.Messages.Count);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode,
                message: "The caller stopped the request; a timer that raced the stop does not make it a timeout.");
        }

        [Test]
        public async Task CompleteAsync_TimeoutResultAfterCallerCancelled_ReportsCancelled()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            FixedResultLlm inner = new(result: new LlmCompletionResult
            {
                Ok = false,
                Error = "timed out",
                ErrorCode = LlmErrorCode.Timeout
            });
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: new FakeRegistry(fallback: inner), backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            LlmCompletionResult result = await routing.CompleteAsync(
                request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" },
                cancellationToken: caller.Token);

            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: result.ErrorCode);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode);
        }

        [Test]
        public async Task CompleteAsync_TimeoutResultWithLiveCaller_StaysTimeout()
        {
            FixedResultLlm inner = new(result: new LlmCompletionResult
            {
                Ok = false,
                Error = "timed out",
                ErrorCode = LlmErrorCode.Timeout
            });
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: new FakeRegistry(fallback: inner), backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            LlmCompletionResult result = await routing.CompleteAsync(
                request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" });

            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: result.ErrorCode);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: completed.Messages[index: 0].ErrorCode);
        }

        [Test]
        public async Task Streaming_TimeoutChunkAfterCallerCancelled_IsReportedAsCancelled()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            FixedResultLlm inner = new(result: null, chunk: new LlmStreamChunk
            {
                IsDone = true,
                Error = "LLM request timed out.",
                ErrorCode = LlmErrorCode.Timeout
            });
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: new FakeRegistry(fallback: inner), backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in routing.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" },
                               cancellationToken: caller.Token))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task ThrownFaultAfterCallerCancelled_PublishesCancelled_AndDoesNotDegradeRouteHealth(
            bool streaming)
        {
            // WHY: a typed transient fault (a 503 the teardown provoked) after the caller cancelled used to be
            // published under its own code and marked the endpoint degraded on a request nobody was waiting for.
            using CancellationTokenSource caller = new();
            caller.Cancel();
            LlmClientException fault = new(message: "HTTP 503", errorCode: LlmErrorCode.BackendUnavailable,
                httpStatus: 503);
            FakeRegistry registry = new(fallback: new ThrowingLlm(ex: fault));
            registry.Register(roleId: "X", client: new ThrowingLlm(ex: fault));
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            Exception thrown =
                await CaptureAsync(() => Run(routing: routing, streaming: streaming, token: caller.Token));

            Assert.AreSame(expected: fault, actual: thrown,
                message: "The routing client publishes and rethrows unchanged.");
            Assert.AreEqual(expected: 1, actual: completed.Messages.Count);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: completed.Messages[index: 0].Error);
            Assert.IsEmpty(collection: registry.HealthReports,
                message: "A transient fault after the stop says nothing about the endpoint.");
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task UntypedFaultAfterCallerCancelled_PublishesCancelled(bool streaming)
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            FakeRegistry registry =
                new(fallback: new ThrowingLlm(ex: new InvalidOperationException(message: "socket disposed")));
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            await CaptureAsync(() => Run(routing: routing, streaming: streaming, token: caller.Token));

            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode);
            Assert.IsEmpty(collection: registry.HealthReports);
        }

        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: 401, arg3: true)]
        [TestCase(arg1: LlmErrorCode.PaymentRequired, arg2: 402, arg3: true)]
        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: 401, arg3: false)]
        [TestCase(arg1: LlmErrorCode.PaymentRequired, arg2: 402, arg3: false)]
        public async Task PermanentRefusalWrappedInCancellation_StillDegradesRouteHealth(
            LlmErrorCode refusalCode, int status, bool streaming)
        {
            // WHY: FallbackLlmClientDecorator turns any post-cancel fault into OperationCanceledException with the
            // fault attached. The caller gets the cancellation; the endpoint still has an expired key or an
            // exhausted balance, and the next request would be refused the same way - health must learn it.
            using CancellationTokenSource caller = new();
            caller.Cancel();
            LlmClientException refusal = new(message: $"HTTP {status}", errorCode: refusalCode, httpStatus: status);
            OperationCanceledException wrapped =
                LlmCancellation.WrapAsCancellation(fault: refusal, callerToken: caller.Token, source: "the primary");
            FakeRegistry registry = new(fallback: new ThrowingLlm(ex: wrapped));
            registry.Register(roleId: "X", client: new ThrowingLlm(ex: wrapped));
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            Exception thrown =
                await CaptureAsync(() => Run(routing: routing, streaming: streaming, token: caller.Token));

            Assert.AreSame(expected: wrapped, actual: thrown);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode,
                message: "The caller sees the stop.");
            Assert.AreEqual(expected: 1, actual: registry.HealthReports.Count);
            Assert.AreEqual(expected: "XProfile", actual: registry.HealthReports[index: 0].ProfileId);
            Assert.AreEqual(expected: refusalCode, actual: registry.HealthReports[index: 0].Code,
                message: "Endpoint health sees the refusal.");
        }

        [Test]
        public async Task TransientFaultWrappedInCancellation_DoesNotDegradeRouteHealth()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            OperationCanceledException wrapped = LlmCancellation.WrapAsCancellation(
                fault: new LlmClientException(message: "HTTP 503", errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503), callerToken: caller.Token, source: "the primary");
            FakeRegistry registry = new(fallback: new ThrowingLlm(ex: wrapped));
            registry.Register(roleId: "X", client: new ThrowingLlm(ex: wrapped));
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: null, usageReportedPublisher: null);

            await CaptureAsync(() => Run(routing: routing, streaming: false, token: caller.Token));

            Assert.IsEmpty(collection: registry.HealthReports);
        }

        [TestCase(arg1: LlmErrorCode.PaymentRequired, arg2: 402)]
        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: 401)]
        [TestCase(arg1: LlmErrorCode.BackendUnavailable, arg2: 503)]
        public async Task EndpointLevelFailureWithLiveCaller_DegradesRouteHealth(LlmErrorCode code, int status)
        {
            LlmClientException fault = new(message: $"HTTP {status}", errorCode: code, httpStatus: status);
            FakeRegistry registry = new(fallback: new ThrowingLlm(ex: fault));
            registry.Register(roleId: "X", client: new ThrowingLlm(ex: fault));
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            await CaptureAsync(() => Run(routing: routing, streaming: false, token: CancellationToken.None));

            Assert.AreEqual(expected: code, actual: completed.Messages[index: 0].ErrorCode);
            Assert.AreEqual(expected: 1, actual: registry.HealthReports.Count);
            Assert.AreEqual(expected: code, actual: registry.HealthReports[index: 0].Code);
        }

        [Test]
        public async Task TimeoutResultAfterCallerCancelled_IsReissuedAsACopy_TheInnerInstanceIsUntouched()
        {
            // WHY: inner clients may reuse result instances; the rewrite must not mutate what they handed out,
            // and the Error text must agree with the rewritten code.
            using CancellationTokenSource caller = new();
            caller.Cancel();
            LlmCompletionResult inner = new()
                { Ok = false, Error = "timed out", ErrorCode = LlmErrorCode.Timeout, HttpStatus = 504 };
            RoutingLlmClient routing = new(registry: new FakeRegistry(fallback: new FixedResultLlm(result: inner)),
                backendSelectedPublisher: null, requestStartedPublisher: null, requestCompletedPublisher: null,
                usageReportedPublisher: null);

            LlmCompletionResult result = await routing.CompleteAsync(
                request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" },
                cancellationToken: caller.Token);

            Assert.AreNotSame(expected: inner, actual: result);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: inner.ErrorCode);
            Assert.AreEqual(expected: "timed out", actual: inner.Error);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: result.ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: result.Error);
            Assert.AreEqual(expected: 504, actual: result.HttpStatus, message: "Everything else is carried over.");
        }

        [Test]
        public async Task TimeoutChunkAfterCallerCancelled_IsReissuedAsACopy_TheInnerInstanceIsUntouched()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            LlmStreamChunk inner = new()
                { IsDone = true, Error = "LLM request timed out.", ErrorCode = LlmErrorCode.Timeout, Model = "m" };
            RoutingLlmClient routing =
                new(registry: new FakeRegistry(fallback: new FixedResultLlm(result: null, chunk: inner)),
                    backendSelectedPublisher: null, requestStartedPublisher: null, requestCompletedPublisher: null,
                    usageReportedPublisher: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in routing.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" },
                               cancellationToken: caller.Token))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreNotSame(expected: inner, actual: chunks[index: 0]);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: inner.ErrorCode);
            Assert.AreEqual(expected: "LLM request timed out.", actual: inner.Error);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: chunks[index: 0].Error);
            Assert.AreEqual(expected: "m", actual: chunks[index: 0].Model, message: "Everything else is carried over.");
        }

        [Test]
        public async Task FailureChunkWithLiveCaller_IsPassedThroughUnchanged()
        {
            LlmStreamChunk inner = new()
                { IsDone = true, Error = "HTTP 503", ErrorCode = LlmErrorCode.BackendUnavailable };
            FakeRegistry registry = new(fallback: new FixedResultLlm(result: null, chunk: inner));
            registry.Register(roleId: "X", client: new FixedResultLlm(result: null, chunk: inner));
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: null, usageReportedPublisher: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in routing.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" }))
                chunks.Add(item: chunk);

            Assert.AreSame(expected: inner, actual: chunks[index: 0], message: "No rewrite, no copy.");
            Assert.AreEqual(expected: 1, actual: registry.HealthReports.Count);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: registry.HealthReports[index: 0].Code);
        }

        [Test]
        public async Task TransientFailureChunkAfterCallerCancelled_DoesNotDegradeRouteHealth()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            LlmStreamChunk inner = new()
                { IsDone = true, Error = "HTTP 503", ErrorCode = LlmErrorCode.BackendUnavailable };
            FakeRegistry registry = new(fallback: new FixedResultLlm(result: null, chunk: inner));
            registry.Register(roleId: "X", client: new FixedResultLlm(result: null, chunk: inner));
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: null, usageReportedPublisher: null);

            await foreach (LlmStreamChunk _ in routing.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" },
                               cancellationToken: caller.Token))
            {
            }

            Assert.IsEmpty(collection: registry.HealthReports);
        }

        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: false)]
        [TestCase(arg1: LlmErrorCode.BackendUnavailable, arg2: false)]
        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: false)]
        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: true)]
        [TestCase(arg1: LlmErrorCode.BackendUnavailable, arg2: true)]
        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: true)]
        public async Task FailureReturnedAfterCallerCancelled_IsPublishedAsCancelled_RouteHealthJudgesTheRawCode(
            LlmErrorCode code,
            bool streaming)
        {
            // WHY: a THROWN fault after the stop was already published as the cancellation, a RETURNED one kept
            // its own code - the same Stop reached subscribers two ways. Route health still reads the code the
            // endpoint reported: a permanent refusal is a fact about the endpoint, a transient one is not.
            using CancellationTokenSource caller = new();
            caller.Cancel();
            LlmCompletionResult innerResult = new()
                { Ok = false, Error = "HTTP refusal", ErrorCode = code, HttpStatus = 499 };
            LlmStreamChunk innerChunk = new()
                { IsDone = true, Error = "HTTP refusal", ErrorCode = code, HttpStatus = 499 };
            FixedResultLlm inner = new(result: innerResult, chunk: innerChunk);
            FakeRegistry registry = new(fallback: inner);
            registry.Register(roleId: "X", client: inner);
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);
            LlmCompletionRequest request = new() { AgentRoleId = "X", UserPayload = "y" };

            LlmErrorCode seenCode;
            string seenError;
            int? seenStatus;
            if (streaming)
            {
                List<LlmStreamChunk> chunks = new();
                await foreach (LlmStreamChunk chunk in routing.CompleteStreamingAsync(request: request,
                                   cancellationToken: caller.Token))
                    chunks.Add(item: chunk);

                Assert.AreEqual(expected: 1, actual: chunks.Count);
                seenCode = chunks[index: 0].ErrorCode;
                seenError = chunks[index: 0].Error;
                seenStatus = chunks[index: 0].HttpStatus;
            }
            else
            {
                LlmCompletionResult result =
                    await routing.CompleteAsync(request: request, cancellationToken: caller.Token);
                seenCode = result.ErrorCode;
                seenError = result.Error;
                seenStatus = result.HttpStatus;
            }

            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: seenCode, message: "The caller sees the stop.");
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: seenError,
                message: "The text follows the code.");
            Assert.AreEqual(expected: 499, actual: seenStatus, message: "Everything else is carried over.");
            Assert.AreEqual(expected: code, actual: innerResult.ErrorCode,
                message: "The inner instances are not mutated.");
            Assert.AreEqual(expected: code, actual: innerChunk.ErrorCode);
            Assert.AreEqual(expected: 1, actual: completed.Messages.Count);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: completed.Messages[index: 0].Error);
            if (code == LlmErrorCode.AuthExpired)
            {
                Assert.AreEqual(expected: 1, actual: registry.HealthReports.Count,
                    message: "A permanent refusal still reaches route health.");
                Assert.AreEqual(expected: "XProfile", actual: registry.HealthReports[index: 0].ProfileId);
                Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: registry.HealthReports[index: 0].Code);
            }
            else
            {
                Assert.IsEmpty(collection: registry.HealthReports,
                    message: "A transient failure after the stop says nothing about the endpoint.");
            }
        }

        [Test]
        public async Task CodelessErrorChunkAfterCallerCancelled_IsPublishedAsCancelled()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            LlmStreamChunk inner = new() { IsDone = true, Error = "socket closed" };
            FakeRegistry registry = new(fallback: new FixedResultLlm(result: null, chunk: inner));
            CapturingPublisher<LlmRequestCompleted> completed = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: null,
                requestStartedPublisher: null, requestCompletedPublisher: completed, usageReportedPublisher: null);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in routing.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "X", UserPayload = "y" },
                               cancellationToken: caller.Token))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: chunks[index: 0].Error);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: completed.Messages[index: 0].ErrorCode);
            Assert.IsEmpty(collection: registry.HealthReports);
        }

        private static async Task Run(RoutingLlmClient routing, bool streaming, CancellationToken token)
        {
            LlmCompletionRequest request = new() { AgentRoleId = "X", UserPayload = "y" };
            if (streaming)
            {
                await foreach (LlmStreamChunk _ in routing.CompleteStreamingAsync(request: request,
                                   cancellationToken: token))
                {
                }

                return;
            }

            await routing.CompleteAsync(request: request, cancellationToken: token);
        }

        private static async Task<Exception> CaptureAsync(Func<Task> action)
        {
            // WHY not Assert.ThrowsAsync: it blocks the calling thread, which deadlocks under Unity's
            // SynchronizationContext while the awaited delegate's continuation waits for that same thread.
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail(message: "Expected an exception.");
            return null;
        }

        /// <summary>Returns one fixed result, and streams one fixed chunk, ignoring the token on purpose.</summary>
        private sealed class FixedResultLlm : ILlmClient
        {
            private readonly LlmCompletionResult _result;
            private readonly LlmStreamChunk _chunk;

            public FixedResultLlm(LlmCompletionResult result, LlmStreamChunk chunk = null)
            {
                _result = result;
                _chunk = chunk;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: _result);
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return _chunk;
            }
        }

        [Test]
        public async Task Streaming_RoutesToInnerClient_ForRole()
        {
            // Invariant for issue 2: with no streaming override, the interface's
            // default implementation falls back to CompleteAsync and glues the whole
            // answer into one chunk, so streaming is never visible in the UI. This test
            // pins that RoutingLlmClient really takes the streaming path.
            StreamingMockLlm fastClient = new("Hel", "lo");
            StreamingMockLlm defaultClient = new("De", "fault");

            FakeRegistry registry = new(fallback: defaultClient);
            registry.Register(roleId: "FastRole", client: fastClient);

            RoutingLlmClient routing = new(registry: registry);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in routing.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "FastRole", UserPayload = "hi" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: fastClient.StreamingCalls,
                message: "The router must call streaming on the inner client");
            Assert.AreEqual(expected: 0, actual: fastClient.CompleteAsyncCalls,
                message: "CompleteAsync must not be called");
            Assert.AreEqual(expected: 0, actual: defaultClient.StreamingCalls,
                message: "The fallback client must not be involved");

            // 2 text chunks + 1 terminal
            Assert.AreEqual(expected: 3, actual: chunks.Count);
            Assert.AreEqual(expected: "Hel", actual: chunks[index: 0].Text);
            Assert.AreEqual(expected: "lo", actual: chunks[index: 1].Text);
            Assert.IsTrue(condition: chunks[index: 2].IsDone);
        }

        [Test]
        public async Task Streaming_UsesFallbackClient_ForUnknownRole()
        {
            StreamingMockLlm fallback = new("A", "B", "C");
            FakeRegistry registry = new(fallback: fallback);

            RoutingLlmClient routing = new(registry: registry);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in routing.CompleteStreamingAsync(
                               request: new LlmCompletionRequest { AgentRoleId = "UnknownRole", UserPayload = "hi" }))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: fallback.StreamingCalls);
            Assert.AreEqual(expected: 4, actual: chunks.Count, message: "3 text chunks + 1 terminal");
        }

        [Test]
        public async Task Streaming_NullRequest_YieldsErrorChunk()
        {
            StreamingMockLlm fallback = new("ignored");
            FakeRegistry registry = new(fallback: fallback);
            RoutingLlmClient routing = new(registry: registry);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in routing.CompleteStreamingAsync(request: null))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            StringAssert.Contains(expected: "null", actual: chunks[index: 0].Error);
            Assert.AreEqual(expected: 0, actual: fallback.StreamingCalls,
                message: "A null request must not reach the inner client");
        }

        [Test]
        public async Task CompleteAsync_PublishesRoutingEvents()
        {
            StreamingMockLlm roleClient = new("ok");
            FakeRegistry registry = new(fallback: new StreamingMockLlm("fallback"));
            registry.Register(roleId: "Merchant", client: roleClient);
            CapturingPublisher<LlmBackendSelected> selected = new();
            CapturingPublisher<LlmRequestStarted> started = new();
            CapturingPublisher<LlmRequestCompleted> completed = new();
            CapturingPublisher<LlmUsageReported> usage = new();
            RoutingLlmClient routing = new(registry: registry, backendSelectedPublisher: selected,
                requestStartedPublisher: started, requestCompletedPublisher: completed, usageReportedPublisher: usage);

            LlmCompletionRequest request = new()
            {
                AgentRoleId = "Merchant",
                TraceId = "trace-1",
                UserPayload = "hello"
            };

            LlmCompletionResult result = await routing.CompleteAsync(request: request);

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "MerchantProfile", actual: request.RoutingProfileId);
            Assert.AreEqual(expected: 4096, actual: request.ContextWindowTokens);
            Assert.AreEqual(expected: 1, actual: selected.Messages.Count);
            Assert.AreEqual(expected: 1, actual: started.Messages.Count);
            Assert.AreEqual(expected: 1, actual: completed.Messages.Count);
            Assert.AreEqual(expected: 1, actual: usage.Messages.Count);
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi,
                actual: selected.Messages[index: 0].ExecutionMode);
            Assert.IsTrue(condition: completed.Messages[index: 0].Success);
            Assert.AreEqual(expected: 15, actual: usage.Messages[index: 0].TotalTokens);
            Assert.AreEqual(expected: 8, actual: usage.Messages[index: 0].CacheReadTokens);
            Assert.AreEqual(expected: 4, actual: usage.Messages[index: 0].CacheWriteTokens);
            Assert.AreEqual(expected: "test-model", actual: usage.Messages[index: 0].Model);
        }
    }
}
