#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// A transport-level timeout (linked CTS fired while the caller's token is still live) must
    /// surface as a typed <see cref="LlmClientException"/> with <see cref="LlmErrorCode.Timeout"/>,
    /// not as a raw <see cref="OperationCanceledException"/> that downstream maps to Cancelled
    /// (non-retryable, not fallback-eligible). Genuine caller cancellation must keep propagating
    /// as <see cref="OperationCanceledException"/>.
    /// </summary>
    public sealed class TransportTimeoutClassificationEditModeTests
    {
        private sealed class CancellationThrowingTransport : IOpenAiHttpTransport
        {
            public string DebugLabel => "TestOceTransport";
            public bool SupportsSseStreaming => true;
            public int PostCalls;
            public int OpenCalls;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(
                OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                PostCalls++;
                throw new TaskCanceledException(message: "response headers never arrived");
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(
                OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                OpenCalls++;
                throw new TaskCanceledException(message: "response headers never arrived");
            }
        }

        private sealed class StubHttpSettings : IOpenAiHttpSettings
        {
            public string ApiBaseUrl => "https://example.invalid/v1";
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => "dummy";
            public float Temperature => 0f;
            public int RequestTimeoutSeconds => 1;
            public int MaxTokens => 64;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public IRequestHeaderProvider HeaderProvider => null;
        }

        [TestCase(arg1: LlmTimeoutKind.ResponseWait, arg2: true)]
        [TestCase(arg1: LlmTimeoutKind.Transport, arg2: true)]
        [TestCase(arg1: LlmTimeoutKind.TotalDeadline, arg2: false)]
        public void TypedTimeout_TransportEvidenceExcludesOnlyTotalDeadline(LlmTimeoutKind kind, bool expected)
        {
            LlmClientException failure = new(message: "Opaque failure", errorCode: LlmErrorCode.Timeout,
                timeoutKind: kind);
            Assert.AreEqual(expected: expected, actual: LlmCancellation.IsTransportFailure(exception: failure));
            Assert.AreEqual(expected: expected, actual: LlmCancellation.IsTransportFailure(
                exception: new OperationCanceledException(message: "Caller stopped", innerException: failure)));
        }

        [Test]
        public void ClientException_RetainsOriginalFiveParameterConstructorForPrecompiledCallers()
        {
            System.Reflection.ConstructorInfo original = typeof(LlmClientException).GetConstructor(types: new[]
            {
                typeof(string), typeof(LlmErrorCode), typeof(int?), typeof(int?), typeof(string)
            });
            Assert.IsNotNull(anObject: original);
            LlmClientException failure = (LlmClientException)original.Invoke(parameters: new object[]
            {
                "Original binary signature", LlmErrorCode.Timeout, 504, 3, "Evidence"
            });
            Assert.AreEqual(expected: LlmTimeoutKind.None, actual: failure.TimeoutKind);
            Assert.AreEqual(expected: 504, actual: failure.HttpStatus);
            Assert.AreEqual(expected: 3, actual: failure.RetryAfterSeconds);
            Assert.AreEqual(expected: "Evidence", actual: failure.ProviderErrorBody);
        }

        private static List<MEAI.ChatMessage> Messages()
        {
            return new List<MEAI.ChatMessage>
            {
                new(role: MEAI.ChatRole.User, content: "hi")
            };
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task NonStreaming_TransportTimeoutWithLiveCallerToken_SurfacesAsTypedTimeout()
        {
            CancellationThrowingTransport transport = new();
            MeaiOpenAiChatClient client = new(settings: new StubHttpSettings(), transport: transport,
                log: NullLog.Instance);

            LlmClientException ex = null;
            try
            {
                await client.GetResponseAsync(chatMessages: Messages());
            }
            catch (LlmClientException caught)
            {
                ex = caught;
            }

            Assert.IsNotNull(anObject: ex,
                message: "An internal transport cancellation must surface as LlmClientException.");
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: ex.ErrorCode,
                message: "An internal transport cancellation with a live caller token is a timeout");
            Assert.AreEqual(expected: 1, actual: transport.PostCalls);
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task Streaming_HeaderTimeoutWithLiveCallerToken_SurfacesAsTypedTimeout()
        {
            CancellationThrowingTransport transport = new();
            MeaiOpenAiChatClient client = new(settings: new StubHttpSettings(), transport: transport,
                log: NullLog.Instance);

            LlmClientException ex = null;
            try
            {
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: Messages()))
                    _ = update;
            }
            catch (LlmClientException caught)
            {
                ex = caught;
            }

            Assert.IsNotNull(anObject: ex, message: "A header timeout must surface as LlmClientException.");
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: ex.ErrorCode,
                message: "A headerless backend must fail as Timeout so the fallback decorator can try the secondary");
            Assert.AreEqual(expected: 1, actual: transport.OpenCalls);
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task NonStreaming_CallerCancellation_StillPropagatesAsOperationCanceled()
        {
            CancellationThrowingTransport transport = new();
            MeaiOpenAiChatClient client = new(settings: new StubHttpSettings(), transport: transport,
                log: NullLog.Instance);
            using CancellationTokenSource cts = new();
            cts.Cancel();

            OperationCanceledException exception = null;
            try
            {
                await client.GetResponseAsync(chatMessages: Messages(), options: null, cancellationToken: cts.Token);
            }
            catch (OperationCanceledException caught)
            {
                exception = caught;
            }

            Assert.IsNotNull(anObject: exception,
                message: "Caller cancellation must remain an OperationCanceledException.");
        }

        [Test]
        [Timeout(timeout: 20_000)]
        public async Task Streaming_CallerCancellation_StillPropagatesAsOperationCanceled()
        {
            CancellationThrowingTransport transport = new();
            MeaiOpenAiChatClient client = new(settings: new StubHttpSettings(), transport: transport,
                log: NullLog.Instance);
            using CancellationTokenSource cts = new();
            cts.Cancel();

            OperationCanceledException exception = null;
            try
            {
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                                   chatMessages: Messages(), options: null, cancellationToken: cts.Token))
                    _ = update;
            }
            catch (OperationCanceledException caught)
            {
                exception = caught;
            }

            Assert.IsNotNull(anObject: exception,
                message: "Caller cancellation must remain an OperationCanceledException.");
        }
    }
}
#endif
