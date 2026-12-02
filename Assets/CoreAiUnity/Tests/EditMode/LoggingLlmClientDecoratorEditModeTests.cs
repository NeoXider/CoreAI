using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Logging;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class LoggingLlmClientDecoratorEditModeTests
    {
        private sealed class SpyLogger : ILog
        {
            public readonly List<string> Lines = new();

            public void Debug(string message, string tag = null)
            {
                Lines.Add(item: $"D:{tag}:{message}");
            }

            public void Info(string message, string tag = null)
            {
                Lines.Add(item: $"I:{tag}:{message}");
            }

            public void Warn(string message, string tag = null)
            {
                Lines.Add(item: $"W:{tag}:{message}");
            }

            public void Error(string message, string tag = null)
            {
                Lines.Add(item: $"E:{tag}:{message}");
            }
        }

        private sealed class MockLlm : ILlmClient
        {
            private readonly int _delayMs;
            private readonly LlmCompletionResult _result;

            public MockLlm(int delayMs, LlmCompletionResult result)
            {
                _delayMs = delayMs;
                _result = result;
            }

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                if (_delayMs > 0)
                    await Task.Delay(millisecondsDelay: _delayMs, cancellationToken: cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);

                cancellationToken.ThrowIfCancellationRequested();
                return _result;
            }
        }

        private sealed class RateLimitThenOkMock : ILlmClient
        {
            public int CompleteCallCount;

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
                        RetryAfterSeconds = 1
                    });

                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "recovered" });
            }
        }

        private sealed class RecordingDelayMarshaler : ILlmAsyncMarshaler
        {
            public int DelayCallCount;
            public int LastDelayMilliseconds;

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DelayCallCount++;
                LastDelayMilliseconds = milliseconds;
                return Task.CompletedTask;
            }
        }

        private sealed class BackendUnavailableThenOkMock : ILlmClient
        {
            public int CompleteCallCount;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CompleteCallCount++;
                if (CompleteCallCount == 1)
                    return Task.FromResult(result: new LlmCompletionResult
                    {
                        Ok = false,
                        Error = "HTTP 503",
                        ErrorCode = LlmErrorCode.BackendUnavailable,
                        HttpStatus = 503,
                        RetryAfterSeconds = 1
                    });

                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "up" });
            }
        }

        private sealed class RetryableFailureWithToolTraceMock : ILlmClient
        {
            public int CompleteCallCount;

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CompleteCallCount++;
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = false,
                    Error = "HTTP 503 after mutation",
                    ErrorCode = LlmErrorCode.BackendUnavailable,
                    ExecutedToolCalls = new[]
                    {
                        new LlmToolCallTrace(name: "world_tool", success: true, durationMs: 1d, source: "native")
                    }
                });
            }
        }

        /// <summary>
        /// A scenario scripted per call: throw a 429, then return a 429 as a result (Ok=false) a given number of
        /// times, then answer with a success. The failure changes SHAPE (exception -> result) without changing cause.
        /// </summary>
        private sealed class ThrowThenReturnRateLimitMock : ILlmClient
        {
            private readonly int _returnedFailures;
            public int CompleteCallCount;

            public ThrowThenReturnRateLimitMock(int returnedFailures)
            {
                _returnedFailures = returnedFailures;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CompleteCallCount++;
                if (CompleteCallCount == 1)
                    throw new LlmClientException(message: "HTTP 429", errorCode: LlmErrorCode.RateLimited,
                        httpStatus: 429, retryAfterSeconds: 1);

                if (CompleteCallCount <= 1 + _returnedFailures)
                    return Task.FromResult(result: new LlmCompletionResult
                    {
                        Ok = false,
                        Error = "HTTP 429",
                        ErrorCode = LlmErrorCode.RateLimited,
                        HttpStatus = 429,
                        RetryAfterSeconds = 1
                    });

                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "recovered" });
            }
        }

        private sealed class ThrowingSequenceMock : ILlmClient
        {
            private readonly Exception[] _failures;
            public int CompleteCallCount;

            public ThrowingSequenceMock(params Exception[] failures)
            {
                _failures = failures;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                int index = CompleteCallCount++;
                throw _failures[Math.Min(val1: index, val2: _failures.Length - 1)];
            }
        }

        private sealed class SnapshotAwareRetryClient : ILlmClient, ILlmRequestHeaderScope
        {
            private readonly bool _throwFirst;
            private string _activeLesson;
            private int _depth;
            private int _calls;

            public SnapshotAwareRetryClient(bool throwFirst)
            {
                _throwFirst = throwFirst;
            }

            public string CurrentLesson { get; set; } = "lesson-a";

            public int ScopeCount { get; private set; }

            public List<string> SeenLessons { get; } = new();

            public IDisposable BeginRequestHeaders(LlmCompletionRequest request)
            {
                string previous = _activeLesson;
                if (_depth == 0)
                {
                    _activeLesson = CurrentLesson;
                    ScopeCount++;
                }

                _depth++;
                return new HeaderScope(owner: this, previous: previous);
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                using (BeginRequestHeaders(request: request))
                {
                    SeenLessons.Add(item: _activeLesson);
                    _calls++;
                    if (_calls == 1)
                    {
                        CurrentLesson = "lesson-b";
                        if (_throwFirst)
                            throw new LlmClientException(
                                message: "retry",
                                errorCode: LlmErrorCode.RateLimited,
                                httpStatus: 429,
                                retryAfterSeconds: 1);

                        return Task.FromResult(result: new LlmCompletionResult
                        {
                            Ok = false,
                            Error = "retry",
                            ErrorCode = LlmErrorCode.RateLimited,
                            HttpStatus = 429,
                            RetryAfterSeconds = 1
                        });
                    }

                    return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
                }
            }

            private sealed class HeaderScope : IDisposable
            {
                private readonly SnapshotAwareRetryClient _owner;
                private readonly string _previous;

                public HeaderScope(SnapshotAwareRetryClient owner, string previous)
                {
                    _owner = owner;
                    _previous = previous;
                }

                public void Dispose()
                {
                    _owner._depth--;
                    _owner._activeLesson = _previous;
                }
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        [Timeout(timeout: 20_000)]
        public async Task RetryLoop_KeepsOneHeaderSnapshotForResultAndExceptionFailures(bool throwFirst)
        {
            SnapshotAwareRetryClient inner = new(throwFirst: throwFirst);
            LoggingLlmClientDecorator sut = new(inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 1);
            LlmCompletionRequest request = new() { AgentRoleId = "Teacher", UserPayload = "hello" };

            LlmCompletionResult result = await sut.CompleteAsync(request: request);

            Assert.IsTrue(condition: result.Ok);
            CollectionAssert.AreEqual(expected: new[] { "lesson-a", "lesson-a" }, actual: inner.SeenLessons);
            Assert.AreEqual(expected: 1, actual: inner.ScopeCount);

            inner.CurrentLesson = "lesson-c";
            LlmCompletionResult later = await sut.CompleteAsync(request: request);

            Assert.IsTrue(condition: later.Ok);
            CollectionAssert.AreEqual(expected: new[] { "lesson-a", "lesson-a", "lesson-c" },
                actual: inner.SeenLessons);
            Assert.AreEqual(expected: 2, actual: inner.ScopeCount);
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task FailedCompletion_RateLimited_RetriesAndSucceeds()
        {
            SpyLogger spy = new();
            RateLimitThenOkMock inner = new();
            LoggingLlmClientDecorator dec = new(inner: inner, logger: spy, requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 1);
            LlmCompletionRequest req = new()
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                TraceId = "retry-result",
                UserPayload = "x"
            };

            LlmCompletionResult r = await dec.CompleteAsync(request: req);
            Assert.IsTrue(condition: r.Ok);
            Assert.AreEqual(expected: "recovered", actual: r.Content);
            Assert.AreEqual(expected: 2, actual: inner.CompleteCallCount);
            string joined = string.Join(separator: "\n", values: spy.Lines);
            StringAssert.Contains(expected: "LLM ~", actual: joined);
            StringAssert.Contains(expected: "failed completion", actual: joined);
        }

        [Test]
        public async Task FailedCompletion_RetryBackoff_UsesInjectedHostDelay()
        {
            RateLimitThenOkMock inner = new();
            RecordingDelayMarshaler marshaler = new();
            LoggingLlmClientDecorator sut = new(
                inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f, maxHttpRetryAttempts: 1,
                logPromptContent: true, logResponseContent: true, asyncMarshaler: marshaler);

            LlmCompletionResult result = await sut.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                UserPayload = "x"
            });

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: 1, actual: marshaler.DelayCallCount);
            Assert.AreEqual(expected: 1000, actual: marshaler.LastDelayMilliseconds);
        }

        [Test]
        public async Task FailedCompletion_CallerCancelled_NeverRetries_EvenWhenTheHostDelayIgnoresTheToken()
        {
            RateLimitThenOkMock inner = new();
            TokenIgnoringDelayMarshaler marshaler = new();
            LoggingLlmClientDecorator sut = new(
                inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f, maxHttpRetryAttempts: 3,
                logPromptContent: true, logResponseContent: true, asyncMarshaler: marshaler);
            using CancellationTokenSource caller = new();
            caller.Cancel();

            try
            {
                await sut.CompleteAsync(request: new LlmCompletionRequest
                {
                    AgentRoleId = ExampleAgentRoleIds.Creator,
                    UserPayload = "x"
                }, cancellationToken: caller.Token);
                Assert.Fail(message: "expected OperationCanceledException");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.AreEqual(expected: 1, actual: inner.CompleteCallCount,
                message: "A cancelled caller must never get a retry.");
            Assert.AreEqual(expected: 0, actual: marshaler.DelayCallCount);
        }

        private sealed class TokenIgnoringDelayMarshaler : ILlmAsyncMarshaler
        {
            public int DelayCallCount;

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                DelayCallCount++;
                return Task.CompletedTask;
            }
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task FailedCompletion_BackendUnavailable_RetriesAndSucceeds()
        {
            SpyLogger spy = new();
            BackendUnavailableThenOkMock inner = new();
            LoggingLlmClientDecorator dec = new(inner: inner, logger: spy, requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 1);
            LlmCompletionRequest req = new()
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                TraceId = "retry-503",
                UserPayload = "x"
            };

            LlmCompletionResult r = await dec.CompleteAsync(request: req);
            Assert.IsTrue(condition: r.Ok);
            Assert.AreEqual(expected: "up", actual: r.Content);
            Assert.AreEqual(expected: 2, actual: inner.CompleteCallCount);
            string joined = string.Join(separator: "\n", values: spy.Lines);
            StringAssert.Contains(expected: "LLM ~", actual: joined);
            StringAssert.Contains(expected: "failed completion", actual: joined);
        }

        /// <summary>
        /// Defect: the retry budget was handed out twice, once to the exception loop and once to the result loop.
        /// An adapter that threw a 429 and then returned a 429 as a result got 2N+1 calls; all that time the learner
        /// stared at the typing indicator. The budget is one per request: 1 + N calls, then an honest refusal.
        /// </summary>
        [TestCase(arg: 1)]
        [TestCase(arg: 2)]
        public async Task RetryBudget_IsSharedBetweenThrownAndReturnedFailures(int maxRetries)
        {
            ThrowThenReturnRateLimitMock inner = new(returnedFailures: maxRetries * 2);
            RecordingDelayMarshaler marshaler = new();
            LoggingLlmClientDecorator dec = new(inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: maxRetries, logPromptContent: true, logResponseContent: true,
                asyncMarshaler: marshaler);

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                UserPayload = "x"
            });

            Assert.AreEqual(expected: 1 + maxRetries, actual: inner.CompleteCallCount,
                message: "One request has one retry budget regardless of whether the failure was thrown or returned.");
            Assert.AreEqual(expected: maxRetries, actual: marshaler.DelayCallCount);
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: result.ErrorCode);
        }

        /// <summary>
        /// Defect: on the exception branch the error code was glued into the string but never into the ErrorCode
        /// field. One and the same 429 reached the consumer as RateLimited or as None depending on whether the
        /// adapter threw or returned a result; with None the child saw the raw English error text in the bubble
        /// instead of the "teacher unavailable" banner.
        /// </summary>
        [Test]
        public async Task ThrownRetryableFailure_ExhaustedRetries_KeepsTypedErrorCode()
        {
            ThrowingSequenceMock inner = new(
                new LlmClientException(message: "HTTP 429", errorCode: LlmErrorCode.RateLimited, httpStatus: 429,
                    retryAfterSeconds: 3, providerErrorBody: "{\"error\":\"slow down\"}"));
            LoggingLlmClientDecorator dec = new(inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 1, logPromptContent: true, logResponseContent: true,
                asyncMarshaler: new RecordingDelayMarshaler());

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                UserPayload = "x"
            });

            Assert.AreEqual(expected: 2, actual: inner.CompleteCallCount);
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: result.ErrorCode);
            Assert.AreEqual(expected: 429, actual: result.HttpStatus);
            Assert.AreEqual(expected: 3, actual: result.RetryAfterSeconds);
            Assert.AreEqual(expected: "{\"error\":\"slow down\"}", actual: result.ProviderErrorBody);
        }

        [Test]
        public async Task ThrownNonRetryableFailureDuringRetry_KeepsTypedErrorCode()
        {
            ThrowingSequenceMock inner = new(
                new LlmClientException(message: "HTTP 429", errorCode: LlmErrorCode.RateLimited, httpStatus: 429,
                    retryAfterSeconds: 1),
                new LlmClientException(message: "HTTP 400: bad request", errorCode: LlmErrorCode.InvalidRequest,
                    httpStatus: 400));
            LoggingLlmClientDecorator dec = new(inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 3, logPromptContent: true, logResponseContent: true,
                asyncMarshaler: new RecordingDelayMarshaler());

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                UserPayload = "x"
            });

            Assert.AreEqual(expected: 2, actual: inner.CompleteCallCount,
                message: "A permanent refusal must stop the retry loop.");
            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: result.ErrorCode);
            Assert.AreEqual(expected: 400, actual: result.HttpStatus);
        }

        [Test]
        public async Task ThrownUntypedFailureDuringRetry_IsNotReportedAsNone()
        {
            ThrowingSequenceMock inner = new(
                new LlmClientException(message: "HTTP 503", errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503),
                new InvalidOperationException(message: "adapter blew up"));
            LoggingLlmClientDecorator dec = new(inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 3, logPromptContent: true, logResponseContent: true,
                asyncMarshaler: new RecordingDelayMarshaler());

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                UserPayload = "x"
            });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.ProviderError, actual: result.ErrorCode);
        }

        [Test]
        public async Task NullResult_IsTypedAsEmptyResponse()
        {
            MockLlm inner = new(delayMs: 0, result: null);
            LoggingLlmClientDecorator dec = new(inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f);

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                UserPayload = "x"
            });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: result.ErrorCode);
        }

        [Test]
        public async Task FailedCompletion_RetryableAfterToolExecution_DoesNotRetry()
        {
            RetryableFailureWithToolTraceMock inner = new();
            LoggingLlmClientDecorator dec = new(inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 2);

            LlmCompletionResult result = await dec.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                UserPayload = "mutate once"
            });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: 1, actual: inner.CompleteCallCount);
            Assert.AreEqual(expected: 1, actual: result.ExecutedToolCalls.Count);
        }

        [Test]
        public async Task Success_LogsTraceIdAndRole()
        {
            SpyLogger spy = new();
            MockLlm inner = new(delayMs: 0, result: new LlmCompletionResult { Ok = true, Content = "ok" });
            LoggingLlmClientDecorator dec = new(inner: inner, logger: spy, requestTimeoutSeconds: 0f);
            LlmCompletionRequest req = new()
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                TraceId = "abc123",
                SystemPrompt = "sys",
                UserPayload = "user"
            };
            LlmCompletionResult r = await dec.CompleteAsync(request: req);
            Assert.IsTrue(condition: r.Ok);
            string joined = string.Join(separator: "\n", values: spy.Lines);
            StringAssert.Contains(expected: "abc123", actual: joined);
            StringAssert.Contains(expected: ExampleAgentRoleIds.Creator, actual: joined);
            StringAssert.Contains(expected: "LLM >", actual: joined);
            StringAssert.Contains(expected: "LLM <", actual: joined);
            StringAssert.Contains(expected: "promptBudget", actual: joined);
            StringAssert.Contains(expected: "estTok~", actual: joined);
            StringAssert.Contains(expected: "words~", actual: joined);
            StringAssert.Contains(expected: "systemSplit", actual: joined);
            StringAssert.Contains(expected: "outWords~", actual: joined);
        }

        [Test]
        public async Task CallerCancellation_RethrowsOperationCancelled()
        {
            // v1.5.1: decorator no longer enforces its own CancelAfter timeout.
            // Instead, it re-throws OperationCanceledException when the caller's
            // token is cancelled (timeout is now enforced by CoreAiChatService
            // via UniTask CancelAfterSlim).
            //
            // We pre-cancel the CTS to avoid depending on System.Threading.Timer
            // (unreliable in Unity EditMode without a SynchronizationContext).
            SpyLogger spy = new();
            MockLlm inner = new(delayMs: 0, result: new LlmCompletionResult { Ok = true, Content = "late" });
            LoggingLlmClientDecorator dec = new(inner: inner, logger: spy, requestTimeoutSeconds: 0f);
            using CancellationTokenSource cts = new();
            cts.Cancel(); // pre-cancel — CompleteAsync should throw immediately
            LlmCompletionRequest req = new()
            {
                AgentRoleId = BuiltInAgentRoleIds.Agent,
                TraceId = "t-out",
                UserPayload = "x"
            };
            try
            {
                await dec.CompleteAsync(request: req, cancellationToken: cts.Token);
                Assert.Fail(message: "expected OperationCanceledException");
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Mock client with its own streaming implementation that emits a configured
        /// number of chunks. Used to verify decorators do not fall back to buffered completion.
        /// </summary>
        private sealed class StreamingMockLlm : ILlmClient
        {
            private readonly string[] _parts;

            public StreamingMockLlm(params string[] parts)
            {
                _parts = parts;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                // If somebody called CompleteAsync instead of streaming, the test
                // will notice through Ok=true and Content = concat(parts), but it
                // will be a single chunk (the fallback path) - the sign of the bug.
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = string.Concat(values: _parts)
                });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                foreach (string part in _parts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new LlmStreamChunk { Text = part };
                    await Task.Yield();
                }

                yield return new LlmStreamChunk { IsDone = true, Text = string.Empty };
            }
        }

        [Test]
        public async Task Streaming_DelegatesRealChunks_NotSingleShotFallback()
        {
            // If LoggingLlmClientDecorator did not override CompleteStreamingAsync,
            // the interface's default implementation would fold everything into one chunk
            // through CompleteAsync, and streaming "would not be visible" (as in issue 2).
            SpyLogger spy = new();
            StreamingMockLlm inner = new("Hel", "lo,", " wo", "rld!");
            LoggingLlmClientDecorator dec = new(inner: inner, logger: spy, requestTimeoutSeconds: 0f);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in dec.CompleteStreamingAsync(
                               request: new LlmCompletionRequest
                                   { AgentRoleId = "Tester", TraceId = "s1", UserPayload = "hi" }))
                chunks.Add(item: chunk);

            // 4 text chunks + 1 final = 5 chunks (not 1, as it was on the fallback path)
            Assert.AreEqual(expected: 5, actual: chunks.Count, message: "Streaming must forward chunks as they arrive");
            Assert.AreEqual(expected: "Hel", actual: chunks[index: 0].Text);
            Assert.AreEqual(expected: "lo,", actual: chunks[index: 1].Text);
            Assert.AreEqual(expected: " wo", actual: chunks[index: 2].Text);
            Assert.AreEqual(expected: "rld!", actual: chunks[index: 3].Text);
            Assert.IsTrue(condition: chunks[index: 4].IsDone, message: "The last chunk must be the terminal one");
        }

        [Test]
        public async Task Streaming_LogsStartAndFinish()
        {
            SpyLogger spy = new();
            StreamingMockLlm inner = new("a", "b");
            LoggingLlmClientDecorator dec = new(inner: inner, logger: spy, requestTimeoutSeconds: 0f);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in dec.CompleteStreamingAsync(
                               request: new LlmCompletionRequest
                                   { AgentRoleId = "Tester", TraceId = "s2", UserPayload = "hi" }))
                chunks.Add(item: chunk);

            string joined = string.Join(separator: "\n", values: spy.Lines);
            StringAssert.Contains(expected: "s2", actual: joined, message: "The traceId must be there");
            StringAssert.Contains(expected: "(stream)", actual: joined, message: "The streaming call marker");
            StringAssert.Contains(expected: "LLM >", actual: joined, message: "The start log line");
            StringAssert.Contains(expected: "LLM <", actual: joined, message: "The successful completion log line");
            StringAssert.Contains(expected: "chunks=2", actual: joined,
                message: "The number of text chunks must be there");
            StringAssert.Contains(expected: "promptBudget", actual: joined);
        }

        [Test]
        public void PromptBudget_CountWordsAndEstimateTokensRough()
        {
            Assert.AreEqual(expected: 0, actual: LoggingLlmClientDecorator.CountWords(text: null));
            Assert.AreEqual(expected: 0, actual: LoggingLlmClientDecorator.CountWords(text: "   "));
            Assert.AreEqual(expected: 1, actual: LoggingLlmClientDecorator.CountWords(text: "a"));
            Assert.AreEqual(expected: 2, actual: LoggingLlmClientDecorator.CountWords(text: "hello world"));
            Assert.AreEqual(expected: 1, actual: LoggingLlmClientDecorator.EstimateTokensRough(text: "abcd"));
            Assert.AreEqual(expected: 2, actual: LoggingLlmClientDecorator.EstimateTokensRough(text: "abcde"));
        }

        [Test]
        public void PromptBudget_FormatLine_SplitsSystemAndChat()
        {
            string line =
                LoggingLlmClientDecorator.FormatPromptBudgetLine(systemPrompt: "sys", userPayload: "user one two");
            StringAssert.Contains(expected: "promptBudget", actual: line);
            StringAssert.Contains(expected: "systemSplit", actual: line);
            StringAssert.Contains(expected: "total=3", actual: line);
            StringAssert.Contains(expected: "core=3", actual: line);
            StringAssert.Contains(expected: "memory=0", actual: line);
            StringAssert.Contains(expected: "toolsDef~0(0 tools)", actual: line);
            StringAssert.Contains(expected: "chat chars=12", actual: line);
            StringAssert.Contains(expected: "estTok~3", actual: line);
            StringAssert.Contains(expected: "words~3", actual: line);
        }

        [Test]
        public void SplitSystemCoreAndMemory_UsesOrchestratorDelimiter()
        {
            string sys = "role prompt" + LoggingLlmClientDecorator.OrchestratorMemorySectionDelimiter + "mem line one";
            LoggingLlmClientDecorator.SplitSystemCoreAndMemory(systemPrompt: sys, corePrompt: out string core,
                memoryBody: out string mem);
            Assert.AreEqual(expected: "role prompt", actual: core);
            Assert.AreEqual(expected: "mem line one", actual: mem);
        }

        private sealed class StubTool : ILlmTool
        {
            public string Name { get; set; }
            public string Description { get; set; }
            public string ParametersSchema { get; set; }
            public bool AllowDuplicates => false;
        }

        [Test]
        public async Task ContentLoggingDisabled_SuppressesPromptAndResponse_KeepsMetadata()
        {
            SpyLogger spy = new();
            MockLlm inner = new(delayMs: 0,
                result: new LlmCompletionResult { Ok = true, Content = "SECRET_RESPONSE_BODY" });
            LoggingLlmClientDecorator dec = new(inner: inner, logger: spy, requestTimeoutSeconds: 0f,
                maxHttpRetryAttempts: 0,
                logPromptContent: false, logResponseContent: false);
            LlmCompletionRequest req = new()
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                TraceId = "priv1",
                SystemPrompt = "SECRET_SYSTEM_PROMPT",
                UserPayload = "SECRET_USER_PII"
            };

            LlmCompletionResult r = await dec.CompleteAsync(request: req);
            Assert.IsTrue(condition: r.Ok);
            string joined = string.Join(separator: "\n", values: spy.Lines);

            StringAssert.DoesNotContain(expected: "SECRET_SYSTEM_PROMPT", actual: joined);
            StringAssert.DoesNotContain(expected: "SECRET_USER_PII", actual: joined);
            StringAssert.DoesNotContain(expected: "SECRET_RESPONSE_BODY", actual: joined);
            StringAssert.Contains(expected: "(content logging disabled)", actual: joined);
            // WHY: non-sensitive metadata (traceId, char counts, budget) must still be logged.
            StringAssert.Contains(expected: "priv1", actual: joined);
            StringAssert.Contains(expected: "promptBudget", actual: joined);
            StringAssert.Contains(expected: $"system ({"SECRET_SYSTEM_PROMPT".Length} chars)", actual: joined);
        }

        [Test]
        public async Task ContentLoggingEnabledByDefault_LogsPromptAndResponse()
        {
            SpyLogger spy = new();
            MockLlm inner = new(delayMs: 0,
                result: new LlmCompletionResult { Ok = true, Content = "VISIBLE_RESPONSE" });
            LoggingLlmClientDecorator dec = new(inner: inner, logger: spy, requestTimeoutSeconds: 0f);
            LlmCompletionRequest req = new()
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                TraceId = "priv2",
                SystemPrompt = "VISIBLE_SYSTEM",
                UserPayload = "VISIBLE_USER"
            };

            LlmCompletionResult r = await dec.CompleteAsync(request: req);
            Assert.IsTrue(condition: r.Ok);
            string joined = string.Join(separator: "\n", values: spy.Lines);
            StringAssert.Contains(expected: "VISIBLE_SYSTEM", actual: joined);
            StringAssert.Contains(expected: "VISIBLE_USER", actual: joined);
            StringAssert.Contains(expected: "VISIBLE_RESPONSE", actual: joined);
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task Streaming_FaultAfterCallerCancel_EndsAsTheCancellation(bool typed)
        {
            // WHY: the decorator mapped a thrown fault to its own code even after the caller had cancelled, so
            // a socket the stop disposed reached the chat as "provider error" (LlmCancellation owns the rule).
            using CancellationTokenSource caller = new();
            Exception fault = typed
                ? new LlmClientException(message: "socket disposed", errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503)
                : new InvalidOperationException(message: "socket disposed");
            SpyLogger spy = new();
            LoggingLlmClientDecorator dec =
                new(inner: new CancelThenThrowStreamingMock(fault: fault, cancelCaller: caller.Cancel), logger: spy,
                    requestTimeoutSeconds: 0f);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in dec.CompleteStreamingAsync(
                               request: new LlmCompletionRequest
                                   { AgentRoleId = "Tester", TraceId = "c1", UserPayload = "hi" },
                               cancellationToken: caller.Token))
                chunks.Add(item: chunk);

            LlmStreamChunk terminal = chunks[index: chunks.Count - 1];
            Assert.IsTrue(condition: terminal.IsDone);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: terminal.ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: terminal.Error,
                message: "The text agrees with the code.");
            StringAssert.Contains(expected: "socket disposed", actual: string.Join(separator: "\n", values: spy.Lines),
                message: "The log still says what actually broke while stopping.");
        }

        [Test]
        public async Task Streaming_FaultWithLiveCaller_KeepsItsOwnCode()
        {
            using CancellationTokenSource caller = new();
            SpyLogger spy = new();
            LoggingLlmClientDecorator dec = new(
                inner: new CancelThenThrowStreamingMock(
                    fault: new LlmClientException(message: "HTTP 503", errorCode: LlmErrorCode.BackendUnavailable,
                        httpStatus: 503), () => { }),
                logger: spy, requestTimeoutSeconds: 0f);

            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in dec.CompleteStreamingAsync(
                               request: new LlmCompletionRequest
                                   { AgentRoleId = "Tester", TraceId = "c2", UserPayload = "hi" },
                               cancellationToken: caller.Token))
                chunks.Add(item: chunk);

            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                actual: chunks[index: chunks.Count - 1].ErrorCode);
            Assert.AreEqual(expected: "HTTP 503", actual: chunks[index: chunks.Count - 1].Error);
        }

        [Test]
        public async Task FailedCompletion_FaultDuringRetryAfterCallerCancel_ReturnsTheCancellation()
        {
            // WHY: the retry attempt's fault-to-result conversion classified by exception type alone; with the
            // caller gone the structured failure said "provider error" about a request nobody was waiting for.
            using CancellationTokenSource caller = new();
            RateLimitThenCancelAndThrowMock inner = new(cancelCaller: caller.Cancel);
            LoggingLlmClientDecorator sut = new(
                inner: inner, logger: new SpyLogger(), requestTimeoutSeconds: 0f, maxHttpRetryAttempts: 3,
                logPromptContent: true, logResponseContent: true, asyncMarshaler: new TokenIgnoringDelayMarshaler());

            LlmCompletionResult result = await sut.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = ExampleAgentRoleIds.Creator,
                UserPayload = "x"
            }, cancellationToken: caller.Token);

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: result.ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: result.Error);
            Assert.AreEqual(expected: 2, actual: inner.CompleteCallCount,
                message: "The 429 was retried once; the fault ended it.");
        }

        /// <summary>Streams one text chunk, then cancels the caller and throws the configured fault.</summary>
        private sealed class CancelThenThrowStreamingMock : ILlmClient
        {
            private readonly Exception _fault;
            private readonly Action _cancelCaller;

            public CancelThenThrowStreamingMock(Exception fault, Action cancelCaller)
            {
                _fault = fault;
                _cancelCaller = cancelCaller;
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(message: "streaming only");
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new LlmStreamChunk { Text = "partial" };
                await Task.Yield();
                _cancelCaller();
                throw _fault;
            }
        }

        /// <summary>Answers 429 once, then cancels the caller and throws an untyped fault on the retry.</summary>
        private sealed class RateLimitThenCancelAndThrowMock : ILlmClient
        {
            private readonly Action _cancelCaller;
            public int CompleteCallCount;

            public RateLimitThenCancelAndThrowMock(Action cancelCaller)
            {
                _cancelCaller = cancelCaller;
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
                        RetryAfterSeconds = 1
                    });

                _cancelCaller();
                throw new InvalidOperationException(message: "socket disposed");
            }
        }

        [Test]
        public void PromptBudget_ToolsDefNonZeroWhenToolsPresent()
        {
            IReadOnlyList<ILlmTool> tools = new[]
            {
                new StubTool { Name = "ping", Description = "pong", ParametersSchema = "{}" }
            };
            int d = LoggingLlmClientDecorator.EstimateToolsCatalogChars(tools: tools);
            Assert.Greater(arg1: d, arg2: 50);
            string line =
                LoggingLlmClientDecorator.FormatPromptBudgetLine(systemPrompt: "x", userPayload: "y", tools: tools);
            StringAssert.Contains(expected: "toolsDef~", actual: line);
            StringAssert.Contains(expected: "(1 tools)", actual: line);
        }
    }
}
