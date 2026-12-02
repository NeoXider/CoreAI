#if COREAI_LLM
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>Provider errors expose safe categories and preserve a scrubbed reason for player presentation.</summary>
    public sealed class MeaiOpenAiChatClientErrorRedactionEditModeTests
    {
        [TestCase(arg: 401)]
        [TestCase(arg: 403)]
        public void AuthError_MasksCredentialsAndKeepsProviderMessage(int status)
        {
            string body = "{\"error\":{\"message\":\"Invalid API key sk-secret-123\"}}";
            string log = MeaiOpenAiChatClient.FormatHttpErrorForLog(status: status, body: body);
            StringAssert.DoesNotContain(expected: "sk-secret-123", actual: log);
            StringAssert.DoesNotContain(expected: "Invalid API key", actual: log);
            StringAssert.Contains(expected: "HTTP " + status, actual: log);
            LlmClientException failure = MeaiOpenAiChatClient.BuildHttpExceptionForTests(status: status, body: body);
            string playerMessage = LlmErrorPresentation.ForChatTurn(code: failure.ErrorCode, detail: failure.Message,
                status: failure.HttpStatus, body: failure.ProviderErrorBody);
            StringAssert.Contains(expected: "Invalid API key sk-[redacted]", actual: playerMessage);
            StringAssert.Contains(expected: status == 401 ? "paste the key and press Save" :
                "Check that this key may use this model, or pick another model or endpoint", actual: playerMessage);
        }

        [Test]
        public void AuthErrors_OnlyExposeTheSafeCategory()
        {
            string body = "{\"error\":{\"message\":\"Invalid API key sk-secret-123\"}}";
            string log401 = MeaiOpenAiChatClient.FormatHttpErrorForLog(status: 401, body: body);
            string log403 = MeaiOpenAiChatClient.FormatHttpErrorForLog(status: 403, body: body);

            StringAssert.DoesNotContain(expected: "sk-secret-123", actual: log401);
            StringAssert.Contains(expected: "redacted", actual: log401);
            StringAssert.Contains(expected: "401", actual: log401);
            StringAssert.DoesNotContain(expected: "sk-secret-123", actual: log403);
            StringAssert.Contains(expected: "access forbidden", actual: log403);
            StringAssert.Contains(expected: "403", actual: log403);
        }

        [Test]
        public void LargeBody_OnlyReportsCategory()
        {
            string body = new(c: 'x', count: 4000);
            string log = MeaiOpenAiChatClient.FormatHttpErrorForLog(status: 500, body: body);

            Assert.Less(arg1: log.Length, arg2: 1000, message: "large provider error body must be truncated in logs");
            StringAssert.Contains(expected: "provider unavailable", actual: log);
            StringAssert.Contains(expected: "500", actual: log);
        }

        [Test]
        public void RecognizedMissingField_IsReported()
        {
            string log = MeaiOpenAiChatClient.FormatHttpErrorForLog(status: 400, body: "bad request: missing model");
            StringAssert.Contains(expected: "missing model", actual: log);
            StringAssert.Contains(expected: "400", actual: log);
        }

        [Test]
        public void PromptEcho_IsAbsentFromHttpWarningAndException()
        {
            const string privatePrompt = "private instruction that must stay in the session";
            const string body = "{\"error\":{\"code\":\"context_length_exceeded\",\"message\":\"Context length exceeded: " +
                                privatePrompt + "\"}}";
            string warning = MeaiOpenAiChatClient.FormatHttpErrorForLog(status: 400, body: body);
            LlmClientException exception = MeaiOpenAiChatClient.BuildHttpExceptionForTests(status: 400, body: body);
            StringAssert.DoesNotContain(expected: privatePrompt, actual: warning);
            StringAssert.DoesNotContain(expected: privatePrompt, actual: exception.Message);
            Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded, actual: exception.ErrorCode);
        }

        [Test]
        public void EmptyBody_LogsStatusOnly()
        {
            string log = MeaiOpenAiChatClient.FormatHttpErrorForLog(status: 429, body: "");
            Assert.AreEqual(expected: "HTTP 429", actual: log);
        }

        [Test]
        public void ThrownException_Message_DoesNotCarryRawNonJsonBody()
        {
            string body = "unexpected upstream failure " + new string(c: 'y', count: 3000);
            LlmClientException ex = MeaiOpenAiChatClient.BuildHttpExceptionForTests(status: 500, body: body);

            Assert.Less(arg1: ex.Message.Length, arg2: 1000,
                message: "exception message must not carry the full untruncated body");
            StringAssert.DoesNotContain(expected: new string(c: 'y', count: 3000), actual: ex.Message);
            // WHY: the raw body is still available programmatically for retry-window parsing / diagnostics.
            StringAssert.Contains(expected: body, actual: ex.ProviderErrorBody);
        }

        [Test]
        public void ThrownException_Message_RedactsAuthBody()
        {
            string body = "sk-super-secret-key-leaked-in-401-body";
            LlmClientException ex = MeaiOpenAiChatClient.BuildHttpExceptionForTests(status: 401, body: body);

            StringAssert.DoesNotContain(expected: "sk-super-secret-key-leaked-in-401-body", actual: ex.Message);
        }

        [Test]
        public void ThrownException_ReportsKnownRegionRefusalAndMasksJsonCredentials()
        {
            string body = "{\"error\":{\"message\":\"Incorrect API key provided: sk-secret-JSON-123.\"}}";
            LlmClientException ex401 = MeaiOpenAiChatClient.BuildHttpExceptionForTests(status: 401, body: body);

            StringAssert.DoesNotContain(expected: "sk-secret-JSON-123", actual: ex401.Message);
            StringAssert.DoesNotContain(expected: "sk-secret-JSON-123", actual: ex401.ProviderErrorBody);
            StringAssert.Contains(expected: "Incorrect API key provided", actual: ex401.ProviderErrorBody);

            string body403 = "{\"error\":{\"message\":\"Your region is not supported for this model.\"}}";
            LlmClientException ex403 = MeaiOpenAiChatClient.BuildHttpExceptionForTests(status: 403, body: body403);
            StringAssert.Contains(expected: "region is not supported", actual: ex403.Message);
        }

        [Test]
        public void ThrownException_Message_TruncatesHugeJsonProviderMessage()
        {
            string huge = new(c: 'z', count: 3000);
            string body = "{\"error\":{\"message\":\"" + huge + "\"}}";
            LlmClientException ex = MeaiOpenAiChatClient.BuildHttpExceptionForTests(status: 500, body: body);

            Assert.Less(arg1: ex.Message.Length, arg2: 1000,
                message: "a huge provider error.message must be truncated in the exception message");
            StringAssert.DoesNotContain(expected: huge, actual: ex.Message);
        }
    }
}
#endif
