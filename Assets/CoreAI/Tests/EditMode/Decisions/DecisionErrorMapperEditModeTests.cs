using CoreAI.Ai;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>Protocol errors onto <see cref="LlmErrorCode"/>, named reasons, and credential-free messages.</summary>
    [TestFixture]
    public sealed class DecisionErrorMapperEditModeTests
    {
        [TestCase(arg1: 400, arg2: LlmErrorCode.InvalidRequest)]
        [TestCase(arg1: 401, arg2: LlmErrorCode.AuthExpired)]
        [TestCase(arg1: 402, arg2: LlmErrorCode.PaymentRequired)]
        [TestCase(arg1: 403, arg2: LlmErrorCode.AuthExpired)]
        [TestCase(arg1: 404, arg2: LlmErrorCode.PermanentProviderError)]
        [TestCase(arg1: 408, arg2: LlmErrorCode.Timeout)]
        [TestCase(arg1: 413, arg2: LlmErrorCode.ContextLengthExceeded)]
        [TestCase(arg1: 422, arg2: LlmErrorCode.InvalidRequest)]
        [TestCase(arg1: 429, arg2: LlmErrorCode.RateLimited)]
        [TestCase(arg1: 500, arg2: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg1: 501, arg2: LlmErrorCode.PermanentProviderError)]
        [TestCase(arg1: 502, arg2: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg1: 503, arg2: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg1: 524, arg2: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg1: 529, arg2: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg1: 0, arg2: LlmErrorCode.BackendUnavailable)]
        public void Status_MapsOntoTheTaxonomy(int status, LlmErrorCode expected)
        {
            Assert.AreEqual(expected: expected, actual: DecisionErrorMapper.MapStatus(status: status, body: ""));
        }

        [Test]
        public void ContextOverflowText_On400_IsContextLengthExceeded()
        {
            Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded, actual: DecisionErrorMapper.MapStatus(
                status: 400,
                body:
                "{\"error\":{\"type\":\"exceed_context_size_error\",\"message\":\"request exceeds the available context size\"}}"));
        }

        [Test]
        public void LlamaCpp501_IsNotADecisionModel()
        {
            DecisionResult result = DecisionErrorMapper.FromHttpFailure(status: 501,
                body: DecisionFixtures.LlamaCppNotDecision501,
                backend: "systemone");

            Assert.AreEqual(expected: LlmErrorCode.PermanentProviderError, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.NotADecisionModel, actual: result.ErrorReason);
            Assert.AreEqual(expected: 501, actual: result.HttpStatus);
            StringAssert.Contains(expected: "not a decision model", actual: result.Error);
        }

        [Test]
        public void TooManyOptionsText_On400_IsNamed()
        {
            Assert.AreEqual(expected: DecisionErrorReasons.TooManyOptions,
                actual: DecisionErrorMapper.ReasonFor(status: 400, body: DecisionFixtures.TypeSafeTooManyOptions400));
        }

        [Test]
        public void UnsupportedTypeText_On422_IsNamed()
        {
            Assert.AreEqual(expected: DecisionErrorReasons.UnsupportedQuestionType,
                actual: DecisionErrorMapper.ReasonFor(status: 422,
                    body: "{\"detail\":[{\"msg\":\"Input tag 'box' is not supported\",\"type\":\"union_tag_invalid\"}]}"));
        }

        [Test]
        public void Plain400_IsAGenericHttpError()
        {
            Assert.AreEqual(expected: DecisionErrorReasons.HttpError,
                actual: DecisionErrorMapper.ReasonFor(status: 400, body: "{\"detail\":\"bad state\"}"));
        }

        [Test]
        public void TypeSafeValidationDetail_BecomesAReadableMessage()
        {
            Assert.AreEqual(expected: "body.questions.action.criteria: Field required (missing)",
                actual: DecisionErrorMapper.ExtractMessage(body: DecisionFixtures.TypeSafeValidation422));
        }

        [Test]
        public void OpenRouterError_MessageIsExtracted_And402IsPaymentRequired()
        {
            DecisionResult result = DecisionErrorMapper.FromHttpFailure(status: 402,
                body: DecisionFixtures.OpenRouterCredits402,
                backend: "openrouter");

            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: result.ErrorCode);
            StringAssert.Contains(expected: "Insufficient credits", actual: result.Error);
        }

        [Test]
        public void AuthErrorBody_IsNeverCopied()
        {
            DecisionResult result = DecisionErrorMapper.FromHttpFailure(status: 401,
                body: "{\"error\":{\"message\":\"Invalid key sk-live-ABCDEF123456\"}}", backend: "openrouter",
                secret: "sk-live-ABCDEF123456");

            StringAssert.DoesNotContain(expected: "sk-live", actual: result.Error);
            StringAssert.Contains(expected: "redacted", actual: result.Error);
        }

        [Test]
        public void EchoedSecret_InAnyBody_IsRedacted()
        {
            DecisionResult result = DecisionErrorMapper.FromHttpFailure(status: 400,
                body: "{\"detail\":\"header Bearer sk-test-9876543210 is malformed\"}", backend: "systemone",
                secret: "sk-test-9876543210");

            StringAssert.DoesNotContain(expected: "sk-test-9876543210", actual: result.Error);
            StringAssert.Contains(expected: "[redacted]", actual: result.Error);
        }

        [Test]
        public void LongBody_IsTruncated()
        {
            string message = DecisionErrorMapper.ExtractMessage(body: new string(c: 'x', count: 2000));

            Assert.LessOrEqual(arg1: message.Length, arg2: 303);
        }
    }
}
