using System;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// The one rule every string-returning API uses for a failed turn (<see cref="LlmTurnFailure"/>): a failure
    /// throws a typed <see cref="LlmRequestFailedException"/> (still an <see cref="InvalidOperationException"/>, as
    /// <c>CoreAi.StreamAsync</c> always threw), a stop throws <see cref="OperationCanceledException"/>, and a clean
    /// chunk or a successful result passes through. Also pins <see cref="LlmErrorCode.NotConfigured"/>.
    /// </summary>
    public sealed class LlmTurnFailureEditModeTests
    {
        [Test]
        public void OriginalExceptionFactoryRemainsAvailableToCompiledCallers()
        {
            Assert.NotNull(anObject: typeof(LlmTurnFailure).GetMethod(name: nameof(LlmTurnFailure.CreateException),
                types: new[] { typeof(string), typeof(string), typeof(LlmErrorCode), typeof(int?), typeof(int?), typeof(string) }));
        }

        [Test]
        public void ErrorChunk_Throws_TypedFailure_ThatOldInvalidOperationHandlersStillCatch()
        {
            LlmStreamChunk chunk = new()
            {
                IsDone = true, Error = "HTTP 500: upstream exploded", ErrorCode = LlmErrorCode.BackendUnavailable,
                HttpStatus = 500, RetryAfterSeconds = 7
            };

            InvalidOperationException caught =
                Assert.Throws<LlmRequestFailedException>(() =>
                    LlmTurnFailure.ThrowIfFailed(chunk: chunk, operation: "CoreAi.StreamAsync"));

            LlmRequestFailedException failure = (LlmRequestFailedException)caught;
            Assert.AreEqual(expected: "CoreAi.StreamAsync failed: HTTP 500: upstream exploded",
                actual: failure.Message);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: failure.ErrorCode);
            Assert.AreEqual(expected: 500, actual: failure.HttpStatus);
            Assert.AreEqual(expected: 7, actual: failure.RetryAfterSeconds);
            Assert.AreSame(expected: failure.Failure, actual: failure.InnerException,
                message: "The typed failure rides along for LlmErrorPresentation.");
        }

        [Test]
        public void CleanChunks_DoNotThrow()
        {
            Assert.DoesNotThrow(() =>
                LlmTurnFailure.ThrowIfFailed(chunk: new LlmStreamChunk { Text = "hel" }, operation: "op"));
            Assert.DoesNotThrow(() =>
                LlmTurnFailure.ThrowIfFailed(chunk: new LlmStreamChunk { IsDone = true }, operation: "op"));
            Assert.DoesNotThrow(() => LlmTurnFailure.ThrowIfFailed(chunk: null, operation: "op"));
            Assert.IsFalse(condition: LlmTurnFailure.IsFailure(chunk: new LlmStreamChunk { IsDone = true, Text = "" }));
        }

        [Test]
        public void StreamingFailure_LeavesTheProviderReasonAvailableForPlayerPresentation()
        {
            LlmStreamChunk chunk = new()
            {
                IsDone = true, Error = "HTTP 401: authentication rejected", ErrorCode = LlmErrorCode.AuthExpired,
                HttpStatus = 401, ProviderErrorBody = "{\"error\":{\"message\":\"API key expired\"}}"
            };
            LlmRequestFailedException failure = Assert.Throws<LlmRequestFailedException>(() =>
                LlmTurnFailure.ThrowIfFailed(chunk: chunk, operation: "CoreAi.StreamAsync"));
            LlmCompletionResult result = LlmTurnFailure.ToFailedResult(chunk: chunk, partialContent: "");

            Assert.AreEqual(expected: chunk.ProviderErrorBody, actual: failure.Failure.ProviderErrorBody);
            Assert.AreEqual(expected: chunk.ProviderErrorBody, actual: result.ProviderErrorBody);
            StringAssert.DoesNotContain(expected: "API key expired", actual: failure.Message);
            string player = LlmErrorPresentation.ForChatTurn(code: result.ErrorCode, detail: result.Error,
                status: result.HttpStatus, body: result.ProviderErrorBody);
            StringAssert.Contains(expected: "API key expired", actual: player);
            StringAssert.Contains(expected: "paste the key and press Save", actual: player);
        }

        [Test]
        public void ErrorCodeAlone_IsAFailure_AndAMissingCodeBecomesProviderError()
        {
            Assert.IsTrue(condition: LlmTurnFailure.IsFailure(
                chunk: new LlmStreamChunk { IsDone = true, ErrorCode = LlmErrorCode.EmptyResponse }));

            LlmRequestFailedException untyped = Assert.Throws<LlmRequestFailedException>(() =>
                LlmTurnFailure.ThrowIfFailed(chunk: new LlmStreamChunk { IsDone = true, Error = "boom" },
                    operation: "op"));
            Assert.AreEqual(expected: LlmErrorCode.ProviderError, actual: untyped.ErrorCode);
        }

        [Test]
        public void CancelledChunk_IsAStop_NotAFailure()
        {
            Assert.Throws<OperationCanceledException>(() => LlmTurnFailure.ThrowIfFailed(
                chunk: new LlmStreamChunk { IsDone = true, ErrorCode = LlmErrorCode.Cancelled }, operation: "op"));
        }

        [Test]
        public void FailedResult_Throws_AndNeverReturnsTheErrorTextAsTheReply()
        {
            LlmCompletionResult failed = new()
            {
                Ok = false, Content = "", Error = "HTTP 503: try later", ErrorCode = LlmErrorCode.BackendUnavailable,
                HttpStatus = 503, ProviderErrorBody = "{\"error\":\"busy\"}"
            };

            LlmRequestFailedException failure =
                Assert.Throws<LlmRequestFailedException>(() =>
                    LlmTurnFailure.ContentOrThrow(result: failed, operation: "CoreAi.AskAsync"));

            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: failure.ErrorCode);
            Assert.AreEqual(expected: 503, actual: failure.HttpStatus);
            Assert.AreEqual(expected: "{\"error\":\"busy\"}", actual: failure.Failure.ProviderErrorBody);
        }

        [Test]
        public void SuccessfulResult_ReturnsItsContent_AndAnEmptyReplyAsEmpty()
        {
            Assert.AreEqual(expected: "hello", actual: LlmTurnFailure.ContentOrThrow(
                result: new LlmCompletionResult { Ok = true, Content = "hello" }, operation: "op"));
            Assert.AreEqual(expected: "", actual: LlmTurnFailure.ContentOrThrow(
                result: new LlmCompletionResult { Ok = true, Content = null }, operation: "op"));
        }

        [Test]
        public void MissingResult_IsAnEmptyResponseFailure()
        {
            LlmRequestFailedException failure =
                Assert.Throws<LlmRequestFailedException>(() =>
                    LlmTurnFailure.ContentOrThrow(result: null, operation: "op"));
            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: failure.ErrorCode);
        }

        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: null)]
        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: 401)]
        public void AuthFailure_MessageCarriesTheProviderReasonWithoutTheKey(LlmErrorCode code, int? status)
        {
            LlmCompletionResult failed = new()
            {
                Ok = false, Error = "HTTP 401: invalid key sk-secret-123", ErrorCode = code, HttpStatus = status
            };

            LlmRequestFailedException failure =
                Assert.Throws<LlmRequestFailedException>(() =>
                    LlmTurnFailure.ContentOrThrow(result: failed, operation: "CoreAi.AskAsync"));

            Assert.That(actual: failure.ToString(), expression: Does.Not.Contain(expected: "sk-secret-123"),
                message: "A 401 text can echo the key; neither the message nor the inner exception may carry it.");
            Assert.That(actual: failure.Message, expression: Does.Contain(expected: "invalid key sk-[redacted]"));
        }

        [Test]
        public void ToFailedResult_KeepsThePartialText_AndTheTypedFields()
        {
            LlmCompletionResult result = LlmTurnFailure.ToFailedResult(chunk: new LlmStreamChunk
            {
                IsDone = true, Error = "stream dropped", ErrorCode = LlmErrorCode.BackendUnavailable, HttpStatus = 502
            }, partialContent: "half an ans");

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: "half an ans", actual: result.Content);
            Assert.AreEqual(expected: "stream dropped", actual: result.Error);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: result.ErrorCode);
            Assert.AreEqual(expected: 502, actual: result.HttpStatus);
        }

        [Test]
        public void NotConfigured_HasAStableValue()
        {
            Assert.AreEqual(expected: 15, actual: (int)LlmErrorCode.NotConfigured,
                message: "Error codes are serialized and compared by value; a new code is appended, never inserted.");
            Assert.AreEqual(expected: 14, actual: (int)LlmErrorCode.ClientLimitExceeded);
        }
    }
}
