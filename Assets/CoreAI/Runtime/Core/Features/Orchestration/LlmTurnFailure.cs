using System;

namespace CoreAI.Ai
{
    /// <summary>
    /// The one rule every string-returning convenience API uses for a failed turn: it never returns the failure text
    /// as the reply, it throws. A turn the caller (or <c>StopAgent</c>) stopped surfaces as
    /// <see cref="OperationCanceledException"/>; every other failure as <see cref="LlmRequestFailedException"/>
    /// carrying the typed code. The result-typed APIs (<c>AskResultAsync</c>, <c>SmartAskResultAsync</c>, ...)
    /// return the same failure as <see cref="LlmCompletionResult"/> with <c>Ok = false</c> instead.
    /// </summary>
    public static class LlmTurnFailure
    {
        /// <summary>
        /// True when <paramref name="chunk"/> reports a failure: an error text or a failure category. A terminal
        /// chunk that merely ends the stream carries neither.
        /// </summary>
        public static bool IsFailure(LlmStreamChunk chunk)
        {
            return chunk != null && (!string.IsNullOrEmpty(value: chunk.Error) || chunk.ErrorCode != LlmErrorCode.None);
        }

        /// <summary>
        /// Throws the exception <c>CoreAi.StreamAsync</c> throws when <paramref name="chunk"/> reports a failure;
        /// returns normally for a content or a clean terminal chunk. <paramref name="operation"/> names the caller
        /// in the message (<c>"CoreAi.StreamAsync failed: ..."</c>).
        /// </summary>
        public static void ThrowIfFailed(LlmStreamChunk chunk, string operation)
        {
            if (!IsFailure(chunk: chunk)) return;

            throw CreateException(operation: operation, error: chunk.Error, errorCode: chunk.ErrorCode,
                httpStatus: chunk.HttpStatus,
                retryAfterSeconds: chunk.RetryAfterSeconds, providerErrorBody: chunk.ProviderErrorBody,
                localEndpoint: chunk.IsLocalEndpoint);
        }

        /// <summary>
        /// The reply text of a successful <paramref name="result"/>; throws for a failed or missing one (see the
        /// class summary). An empty successful reply is returned as <c>""</c>.
        /// </summary>
        public static string ContentOrThrow(LlmCompletionResult result, string operation)
        {
            if (result == null)
                throw CreateException(operation: operation, error: "No completion was returned.",
                    errorCode: LlmErrorCode.EmptyResponse, httpStatus: null,
                    retryAfterSeconds: null, providerErrorBody: null);

            if (result.Ok) return result.Content ?? "";

            throw CreateException(operation: operation, error: result.Error, errorCode: result.ErrorCode,
                httpStatus: result.HttpStatus,
                retryAfterSeconds: result.RetryAfterSeconds, providerErrorBody: result.ProviderErrorBody,
                localEndpoint: result.IsLocalEndpoint);
        }

        /// <summary>
        /// A failed <see cref="LlmCompletionResult"/> describing <paramref name="chunk"/>, for the result-typed APIs
        /// that collect a stream. A missing category becomes <see cref="LlmErrorCode.ProviderError"/>.
        /// </summary>
        public static LlmCompletionResult ToFailedResult(LlmStreamChunk chunk, string partialContent)
        {
            LlmErrorCode code = chunk == null || chunk.ErrorCode == LlmErrorCode.None
                ? LlmErrorCode.ProviderError
                : chunk.ErrorCode;
            return new LlmCompletionResult
            {
                Ok = false,
                Content = partialContent ?? "",
                Error = string.IsNullOrEmpty(value: chunk?.Error) ? code.ToString() : chunk.Error,
                ErrorCode = code,
                HttpStatus = chunk?.HttpStatus,
                RetryAfterSeconds = chunk?.RetryAfterSeconds,
                ProviderErrorBody = chunk?.ProviderErrorBody ?? "",
                IsLocalEndpoint = chunk?.IsLocalEndpoint == true,
                Model = chunk?.Model ?? ""
            };
        }

        /// <summary>
        /// The exception for one failed turn: <see cref="OperationCanceledException"/> for
        /// <see cref="LlmErrorCode.Cancelled"/>, <see cref="LlmRequestFailedException"/> otherwise. A missing
        /// category becomes <see cref="LlmErrorCode.ProviderError"/>. Provider text is retained with
        /// recognised credentials masked before it can reach diagnostics or the chat transcript.
        /// </summary>
        public static Exception CreateException(
            string operation, string error, LlmErrorCode errorCode, int? httpStatus,
            int? retryAfterSeconds, string providerErrorBody) =>
            CreateException(operation: operation, error: error, errorCode: errorCode, httpStatus: httpStatus,
                retryAfterSeconds: retryAfterSeconds, providerErrorBody: providerErrorBody, localEndpoint: false);

        /// <summary>Creates a typed failure with the locality of the endpoint that served the request.</summary>
        public static Exception CreateException(
            string operation,
            string error,
            LlmErrorCode errorCode,
            int? httpStatus,
            int? retryAfterSeconds,
            string providerErrorBody,
            bool localEndpoint)
        {
            if (errorCode == LlmErrorCode.Cancelled)
                return new OperationCanceledException(message: string.IsNullOrEmpty(value: error)
                    ? LlmCancellation.CancelledErrorText
                    : error);

            LlmErrorCode code = errorCode == LlmErrorCode.None ? LlmErrorCode.ProviderError : errorCode;
            string detail = string.IsNullOrWhiteSpace(value: error)
                ? code.ToString()
                : LlmErrorPresentation.ScrubProviderError(text: error).Trim();
            string caller = string.IsNullOrWhiteSpace(value: operation) ? "LLM request" : operation.Trim();
            return new LlmRequestFailedException(
                message: $"{caller} failed: {detail}",
                failure: new LlmClientException(message: detail, errorCode: code, httpStatus: httpStatus,
                    retryAfterSeconds: retryAfterSeconds,
                    providerErrorBody: LlmErrorPresentation.ScrubProviderError(text: providerErrorBody))
                    { IsLocalEndpoint = localEndpoint });
        }
    }
}
