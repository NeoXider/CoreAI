#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Permanent vs transient provider failures. A provider refusal that no replay can change
    /// (HTTP 402 payment required above all) used to be classified as the catch-all
    /// <see cref="LlmErrorCode.ProviderError"/>, which both the streaming retry decorator and the
    /// fallback decorator treat as transient - so an answer that was impossible from the first
    /// millisecond was requested three more times, and the player waited for every one of them.
    /// </summary>
    [TestFixture]
    public sealed class PermanentLlmFailureEditModeTests
    {
        // ==================== HTTP status classification ====================

        [Test]
        public void MapHttpStatus_PaymentRequired_IsNotTheTransientCatchAll()
        {
            Assert.AreEqual(
                expected: LlmErrorCode.PaymentRequired,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(
                    status: 402, body: "{\"error\":{\"message\":\"Insufficient credits\"}}", fallback: ""),
                message: "HTTP 402 must not land in ProviderError, which the retry/fallback decorators replay.");
        }

        [Test]
        public void MapHttpStatus_UnclassifiedClientError_IsPermanent()
        {
            Assert.AreEqual(
                expected: LlmErrorCode.PermanentProviderError,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 404,
                    body: "{\"error\":{\"message\":\"no such model\"}}", fallback: ""));
            Assert.AreEqual(
                expected: LlmErrorCode.PermanentProviderError,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 405, body: "", fallback: ""));
        }

        [Test]
        public void MapHttpStatus_RequestTimeout_StaysRetryable()
        {
            Assert.AreEqual(
                expected: LlmErrorCode.Timeout,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 408, body: "", fallback: ""),
                message: "408 is the one 4xx a replay can clear; the permanent-4xx sweep must not swallow it.");
        }

        [Test]
        public void MapHttpStatus_TransientStatuses_KeepTheirClassification()
        {
            Assert.AreEqual(expected: LlmErrorCode.RateLimited,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 429, body: "", fallback: ""));
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 500, body: "", fallback: ""));
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 503, body: "", fallback: ""));
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                actual: MeaiOpenAiChatClient.MapHttpStatusForTests(status: 0, body: "", fallback: ""));
        }

        [Test]
        public void BuildHttpException_PaymentRequired_CarriesCodeAndStatus()
        {
            LlmClientException ex = MeaiOpenAiChatClient.BuildHttpExceptionForTests(
                status: 402, body: "{\"error\":{\"message\":\"Insufficient credits\"}}");

            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: ex.ErrorCode);
            Assert.AreEqual(expected: 402, actual: ex.HttpStatus);
        }

        // ==================== FallbackLlmClientDecorator ====================

        [Test]
        public async Task Fallback_Streaming_PaymentRequired_DoesNotSwitchBackends()
        {
            CountingFailingClient primary = new(
                failure: new LlmClientException(message: "HTTP error 402: out of credit",
                    errorCode: LlmErrorCode.PaymentRequired, httpStatus: 402));
            CountingOkClient secondary = new();
            FallbackLlmClientDecorator sut = new(primary: primary, secondary: secondary, logger: NullLog.Instance);

            LlmClientException thrown = null;
            try
            {
                await DrainAsync(client: sut);
            }
            catch (LlmClientException ex)
            {
                thrown = ex;
            }

            Assert.IsNotNull(anObject: thrown,
                message: "The permanent refusal must reach the caller, not be swallowed.");
            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: thrown.ErrorCode);
            Assert.AreEqual(expected: 1, actual: primary.Calls);
            Assert.AreEqual(
                expected: 0, actual: secondary.Calls,
                message: "The secondary backend cannot pay the primary's bill, so it must never be called.");
            Assert.AreEqual(expected: 0, actual: sut.FallbackCount);
        }

        [Test]
        public async Task Fallback_Streaming_TransientFailure_StillSwitchesBackends()
        {
            CountingFailingClient primary = new(
                failure: new LlmClientException(message: "primary down", errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503));
            CountingOkClient secondary = new();
            FallbackLlmClientDecorator sut = new(primary: primary, secondary: secondary, logger: NullLog.Instance);

            List<LlmStreamChunk> chunks = await DrainAsync(client: sut);

            Assert.AreEqual(expected: 1, actual: secondary.Calls,
                message: "A transient primary failure must still fall back.");
            Assert.AreEqual(expected: 1, actual: sut.FallbackCount);
            Assert.IsTrue(condition: chunks.Exists(c => c.Text == "secondary answer"));
        }

        [Test]
        public async Task Fallback_NonStreaming_PaymentRequired_DoesNotSwitchBackends()
        {
            CountingFailingClient primary = new(
                failure: new LlmClientException(message: "HTTP error 402: out of credit",
                    errorCode: LlmErrorCode.PaymentRequired, httpStatus: 402));
            CountingOkClient secondary = new();
            FallbackLlmClientDecorator sut = new(primary: primary, secondary: secondary, logger: NullLog.Instance);

            LlmClientException thrown = null;
            try
            {
                await sut.CompleteAsync(request: new LlmCompletionRequest());
            }
            catch (LlmClientException ex)
            {
                thrown = ex;
            }

            Assert.IsNotNull(anObject: thrown);
            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: thrown.ErrorCode);
            Assert.AreEqual(expected: 0, actual: secondary.Calls);
            Assert.AreEqual(expected: 0, actual: sut.FallbackCount);
        }

        [Test]
        public async Task Fallback_NonStreaming_TransientFailure_StillSwitchesBackends()
        {
            CountingFailingClient primary = new(
                failure: new LlmClientException(message: "primary down", errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503));
            CountingOkClient secondary = new();
            FallbackLlmClientDecorator sut = new(primary: primary, secondary: secondary, logger: NullLog.Instance);

            LlmCompletionResult result = await sut.CompleteAsync(request: new LlmCompletionRequest());

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: 1, actual: secondary.Calls);
            Assert.AreEqual(expected: 1, actual: sut.FallbackCount);
        }

        // ==================== Whole pipeline (retry over fallback) ====================

        [Test]
        public async Task Pipeline_PaymentRequired_CostsExactlyOneUpstreamCall()
        {
            CountingFailingClient primary = new(
                failure: new LlmClientException(message: "HTTP error 402: out of credit",
                    errorCode: LlmErrorCode.PaymentRequired, httpStatus: 402));
            CountingOkClient secondary = new();
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary, logger: NullLog.Instance);
            List<int> scheduledBackoffs = new();
            RetryingStreamingLlmClientDecorator sut = new(
                inner: fallback,
                maxRetryAttempts: 3,
                attempt =>
                {
                    scheduledBackoffs.Add(item: attempt);
                    return TimeSpan.FromSeconds(value: 5);
                });

            List<LlmStreamChunk> chunks = await DrainAsync(client: sut);

            Assert.AreEqual(
                expected: 1, actual: primary.Calls,
                message: "One 402 request, one upstream call - retries and fallbacks must not multiply on it.");
            Assert.AreEqual(expected: 0, actual: secondary.Calls);
            Assert.AreEqual(expected: 0, actual: sut.RetryCount);
            CollectionAssert.IsEmpty(
                collection: scheduledBackoffs,
                message: "No backoff wait may be scheduled: that wait is what the player sits through.");
            Assert.AreEqual(expected: 1, actual: chunks.Count);
            Assert.IsTrue(condition: chunks[index: 0].IsDone);
            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: chunks[index: 0].ErrorCode);
            Assert.AreEqual(expected: 402, actual: chunks[index: 0].HttpStatus);
        }

        [Test]
        public async Task Pipeline_TransientFailure_StillRetriesAndFallsBack()
        {
            CountingFailingClient primary = new(
                failure: new LlmClientException(message: "primary down", errorCode: LlmErrorCode.BackendUnavailable,
                    httpStatus: 503));
            CountingOkClient secondary = new();
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary, logger: NullLog.Instance);
            RetryingStreamingLlmClientDecorator sut = new(inner: fallback, maxRetryAttempts: 3, _ => TimeSpan.Zero);

            List<LlmStreamChunk> chunks = await DrainAsync(client: sut);

            Assert.AreEqual(expected: 1, actual: primary.Calls);
            Assert.AreEqual(expected: 1, actual: secondary.Calls,
                message: "A transient outage must still reach the secondary backend.");
            Assert.IsTrue(condition: chunks.Exists(c => c.Text == "secondary answer"));
        }

        // ==================== Player-facing text ====================

        [Test]
        public void UserMessage_PaymentRequired_StaysHumanAndKeepsAGatewayAuthoredSentence()
        {
            LlmClientException bare = new(message: "HTTP error 402: Insufficient credits",
                errorCode: LlmErrorCode.PaymentRequired, httpStatus: 402);
            string builtIn = LlmErrorPresentation.ToUserMessage(exception: bare);
            Assert.IsNotEmpty(aString: builtIn);
            Assert.IsFalse(condition: builtIn.StartsWith(value: "{", comparisonType: StringComparison.Ordinal));

            // WHY error_code/request_id: ExtractBackendAuthoredMessage only trusts a message as
            // gateway-authored inside the canonical envelope (error_code + request_id + message).
            // A bare {"error":{"message":...}} is what any raw provider can emit too, so it proves no
            // authorship and is rejected by design.
            LlmClientException authored = new(
                message: "HTTP error 402: nope",
                errorCode: LlmErrorCode.PaymentRequired,
                httpStatus: 402,
                retryAfterSeconds: null,
                providerErrorBody: "{\"error_code\":\"payment_required\",\"request_id\":\"req_123\"," +
                                   "\"message\":\"The teacher is unavailable right now - tell your instructor.\"}");

            Assert.AreEqual(
                expected: "The teacher is unavailable right now - tell your instructor.",
                actual: LlmErrorPresentation.ToUserMessage(exception: authored),
                message: "A gateway-authored sentence must still win over the built-in phrase for the new code.");
        }

        // ==================== Helpers ====================

        private static async Task<List<LlmStreamChunk>> DrainAsync(ILlmClient client)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: new LlmCompletionRequest()))
                chunks.Add(item: chunk);

            return chunks;
        }

        private sealed class CountingFailingClient : ILlmClient
        {
            private readonly Exception _failure;

            public CountingFailingClient(Exception failure)
            {
                _failure = failure;
            }

            public int Calls { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                Calls++;
                throw _failure;
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Calls++;
                await Task.Yield();
                throw _failure;
#pragma warning disable CS0162
                yield break;
#pragma warning restore CS0162
            }
        }

        private sealed class CountingOkClient : ILlmClient
        {
            public int Calls { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request, CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "secondary answer" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Calls++;
                await Task.Yield();
                yield return new LlmStreamChunk { Text = "secondary answer" };
                yield return new LlmStreamChunk { IsDone = true, Text = "" };
            }
        }
    }
}
#endif
