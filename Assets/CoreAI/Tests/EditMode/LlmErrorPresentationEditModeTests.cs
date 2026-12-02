using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Guards the split between the string the PLAYER reads and the string the LOG keeps
    /// (<see cref="LlmErrorPresentation"/>): a phrase OUR backend wrote for the player reaches the chat
    /// bubble; provider text, JSON, stack traces and tracebacks do not; the body of a 401 never leaves the
    /// log, because it may echo the key that was just sent.
    /// </summary>
    public sealed class LlmErrorPresentationEditModeTests
    {
        [Test]
        public void OriginalChatTurnFormatterRemainsAvailableToCompiledCallers()
        {
            Assert.NotNull(anObject: typeof(LlmErrorPresentation).GetMethod(name: nameof(LlmErrorPresentation.ForChatTurn),
                types: new[] { typeof(LlmErrorCode), typeof(string), typeof(int?), typeof(int?), typeof(string) }));
        }

        [Test]
        public void ProviderError_DecodesBeforeMaskingAndPreservesAnExpiryExplanation()
        {
            const string dummy = "opaque-fixture-credential";
            const string body = "{\"error\":{\"message\":\"api-key: expired, received opaque-fixture-\\u0063redential\"}}";
            string safe = LlmErrorPresentation.ScrubProviderError(text: body, authorization: "Bearer " + dummy);
            string message = (string)Newtonsoft.Json.Linq.JObject.Parse(json: safe)["error"]["message"];
            Assert.IsFalse(condition: message.Contains(value: dummy), message: "Credential survived decoding.");
            StringAssert.Contains(expected: "api-key: expired, received [redacted]", actual: message);
        }

        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: null)]
        [TestCase(arg1: LlmErrorCode.ProviderError, arg2: 401)]
        public void AuthDiagnostic_RedactsSecretsFromExceptionMessageAsWellAsBody(LlmErrorCode code, int? status)
        {
            LlmClientException error = new(message: "Authorization: Bearer secret-key", errorCode: code,
                httpStatus: status, retryAfterSeconds: null,
                providerErrorBody: "{\"token\":\"secret-key\"}");
            string diagnostic = LlmErrorPresentation.ToDiagnosticText(exception: error);
            Assert.That(actual: diagnostic, expression: Does.Not.Contain(expected: "secret-key"));
            Assert.That(actual: diagnostic, expression: Does.Contain(expected: code.ToString()));
        }

        [Test]
        public void LlmCancellation_CallerCancelledToken_IsCancellationEvenForALibraryTimeout()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();

            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: new LlmOperationTimeoutException(),
                    callerToken: caller.Token),
                message: "The caller asked to stop; a timer that raced it must not turn the stop into a timeout.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: new OperationCanceledException(),
                    callerToken: caller.Token));
            Assert.IsTrue(condition: LlmCancellation.IsCancellation(exception: new LlmOperationTimeoutException(),
                callerToken: caller.Token));
            Assert.IsFalse(condition: LlmCancellation.IsTimeout(exception: new LlmOperationTimeoutException(),
                callerToken: caller.Token));
        }

        [Test]
        public void LlmCancellation_LiveToken_TimeoutOnlyForTheLibraryTimeoutType()
        {
            CancellationToken live = CancellationToken.None;

            Assert.AreEqual(expected: LlmErrorCode.Timeout,
                actual: LlmCancellation.Classify(exception: new LlmOperationTimeoutException(), callerToken: live));
            Assert.AreEqual(expected: LlmErrorCode.Timeout,
                actual: LlmCancellation.Classify(exception: new AggregateException(new LlmOperationTimeoutException()),
                    callerToken: live),
                message: "A timeout wrapped by a Task continuation is still a timeout.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: new OperationCanceledException(), callerToken: live),
                message: "A cancellation nobody reported as a timeout (StopAgent, a scope) must not be shown as one.");
            Assert.AreEqual(expected: LlmErrorCode.None,
                actual: LlmCancellation.Classify(exception: new InvalidOperationException(message: "boom"),
                    callerToken: live));
        }

        [TestCase(arg: LlmErrorCode.Timeout)]
        [TestCase(arg: LlmErrorCode.ProviderError)]
        [TestCase(arg: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg: LlmErrorCode.AuthExpired)]
        [TestCase(arg: LlmErrorCode.PaymentRequired)]
        [TestCase(arg: LlmErrorCode.RateLimited)]
        [TestCase(arg: LlmErrorCode.Cancelled)]
        public void LlmCancellation_ClassifyCode_AnyFailureAfterCallerStopBecomesCancellation(LlmErrorCode code)
        {
            using CancellationTokenSource caller = new();
            Assert.AreEqual(expected: code, actual: LlmCancellation.ClassifyCode(code: code, callerToken: caller.Token),
                message: "While the caller listens a failure keeps its own category.");

            caller.Cancel();
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.ClassifyCode(code: code, callerToken: caller.Token),
                message: "After the stop a returned failure is the stop, exactly as a thrown one is (Classify).");
        }

        [Test]
        public void LlmCancellation_ClassifyCode_NoFailurePassesThroughEvenAfterTheStop()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();

            Assert.AreEqual(expected: LlmErrorCode.None,
                actual: LlmCancellation.ClassifyCode(code: LlmErrorCode.None, callerToken: caller.Token));
            Assert.AreEqual(expected: LlmErrorCode.None,
                actual: LlmCancellation.ClassifyCode(code: LlmErrorCode.None, callerToken: caller.Token,
                    deadlineToken: CancellationToken.None));
        }

        [Test]
        public void LlmCancellation_IsReportedCallerStop_CoversCodelessFailuresAndSkipsAlreadyCancelled()
        {
            using CancellationTokenSource caller = new();
            Assert.IsFalse(condition: LlmCancellation.IsReportedCallerStop(reported: LlmErrorCode.ProviderError,
                callerToken: caller.Token));
            Assert.IsFalse(condition: LlmCancellation.IsReportedCallerStop(reported: LlmErrorCode.None,
                callerToken: caller.Token));
            Assert.IsFalse(condition: LlmCancellation.IsReportedCallerStop(reported: LlmErrorCode.Cancelled,
                callerToken: caller.Token));

            caller.Cancel();
            Assert.IsTrue(condition: LlmCancellation.IsReportedCallerStop(reported: LlmErrorCode.AuthExpired,
                callerToken: caller.Token));
            Assert.IsTrue(
                condition: LlmCancellation.IsReportedCallerStop(reported: LlmErrorCode.None, callerToken: caller.Token),
                message: "A failure reported without a code is still a failure, and after the stop it is the stop.");
            Assert.IsFalse(
                condition: LlmCancellation.IsReportedCallerStop(reported: LlmErrorCode.Cancelled,
                    callerToken: caller.Token),
                message: "An item that already reports the cancellation keeps its own text.");
        }

        [Test]
        public void LlmCancellation_CallerCancelled_OwnsEveryFault_TypedOrNot()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();

            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: new IOException(message: "socket closed"),
                    callerToken: caller.Token),
                message: "A transport torn down by the stop reports the fallout, not the cause.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: new ObjectDisposedException(objectName: "HttpClient"),
                    callerToken: caller.Token));
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(
                    exception: new LlmClientException(message: "503", errorCode: LlmErrorCode.BackendUnavailable,
                        httpStatus: 503), callerToken: caller.Token),
                message:
                "A typed fault after the stop is still the stop for the caller; endpoint health reads the type itself.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: null, callerToken: caller.Token));
            Assert.IsTrue(condition: LlmCancellation.IsCancellation(
                exception: new IOException(message: "socket closed"), callerToken: caller.Token));
            Assert.IsFalse(condition: LlmCancellation.IsTimeout(exception: new IOException(message: "socket closed"),
                callerToken: caller.Token));
        }

        [Test]
        public void LlmCancellation_LiveCaller_LeavesFaultsUnclassified()
        {
            CancellationToken live = CancellationToken.None;

            Assert.AreEqual(expected: LlmErrorCode.None,
                actual: LlmCancellation.Classify(exception: new IOException(message: "socket closed"),
                    callerToken: live));
            Assert.AreEqual(expected: LlmErrorCode.None,
                actual: LlmCancellation.Classify(exception: new ObjectDisposedException(objectName: "HttpClient"),
                    callerToken: live));
            Assert.AreEqual(expected: LlmErrorCode.None,
                actual: LlmCancellation.Classify(
                    exception: new LlmClientException(message: "503", errorCode: LlmErrorCode.BackendUnavailable,
                        httpStatus: 503), callerToken: live),
                message:
                "With the caller alive a typed fault keeps its own code; the rule has nothing to say about it.");
            Assert.AreEqual(expected: LlmErrorCode.None,
                actual: LlmCancellation.Classify(exception: null, callerToken: live));
            Assert.AreEqual(expected: LlmErrorCode.None,
                actual: LlmCancellation.Classify(
                    exception: new IOException(message: "x", innerException: new TaskCanceledException()),
                    callerToken: live),
                message:
                "A nested TaskCanceledException inside a transport error is a failure, not a stop, while the caller listens.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: new AggregateException(new OperationCanceledException()),
                    callerToken: live),
                message: "A cancellation a Task continuation wrapped is still a cancellation.");
        }

        [Test]
        public void LlmCancellation_DeadlineOverloads_HostDeadlineIsATimeoutUnlessTheCallerStopped()
        {
            using CancellationTokenSource caller = new();
            using CancellationTokenSource deadline = new();
            deadline.Cancel();

            Assert.AreEqual(expected: LlmErrorCode.Timeout,
                actual: LlmCancellation.Classify(exception: new OperationCanceledException(token: deadline.Token),
                    callerToken: caller.Token, deadlineToken: deadline.Token),
                message:
                "A cancellation observed while the host deadline had fired and the caller was alive is that host's timeout.");
            Assert.AreEqual(expected: LlmErrorCode.Timeout,
                actual: LlmCancellation.ClassifyCode(code: LlmErrorCode.Cancelled, callerToken: caller.Token,
                    deadlineToken: deadline.Token));
            Assert.AreEqual(expected: LlmErrorCode.ProviderError,
                actual: LlmCancellation.ClassifyCode(code: LlmErrorCode.ProviderError, callerToken: caller.Token,
                    deadlineToken: deadline.Token),
                message: "The deadline only resolves the cancel/timeout ambiguity; a provider error stays one.");

            caller.Cancel();
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: new OperationCanceledException(token: deadline.Token),
                    callerToken: caller.Token, deadlineToken: deadline.Token),
                message: "Both fired: the caller wins.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.ClassifyCode(code: LlmErrorCode.Cancelled, callerToken: caller.Token,
                    deadlineToken: deadline.Token));
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.ClassifyCode(code: LlmErrorCode.Timeout, callerToken: caller.Token,
                    deadlineToken: deadline.Token));
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.ClassifyCode(code: LlmErrorCode.ProviderError, callerToken: caller.Token,
                    deadlineToken: deadline.Token),
                message: "Both fired: the caller owns the returned failure too.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: new IOException(message: "socket closed"),
                    callerToken: caller.Token, deadlineToken: deadline.Token));
        }

        [Test]
        public void LlmCancellation_FindClientException_LooksThroughWrappersAndAggregates()
        {
            LlmClientException refusal = new(message: "401", errorCode: LlmErrorCode.AuthExpired, httpStatus: 401);

            Assert.AreSame(expected: refusal, actual: LlmCancellation.FindClientException(exception: refusal));
            Assert.AreSame(expected: refusal, actual: LlmCancellation.FindClientException(
                exception: new OperationCanceledException(message: "wrapped by a decorator", innerException: refusal)));
            Assert.AreSame(expected: refusal, actual: LlmCancellation.FindClientException(
                exception: new AggregateException(new IOException(message: "x"),
                    new InvalidOperationException(message: "y", innerException: refusal))));
            Assert.IsNull(anObject: LlmCancellation.FindClientException(exception: new IOException(message: "x")));
            Assert.IsNull(anObject: LlmCancellation.FindClientException(exception: null));
        }

        [Test]
        public void LlmCancellation_WrapAsCancellation_KeepsTheFaultAttached()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            IOException fault = new(message: "socket closed");

            OperationCanceledException wrapped =
                LlmCancellation.WrapAsCancellation(fault: fault, callerToken: caller.Token, source: "the primary");

            Assert.AreSame(expected: fault, actual: wrapped.InnerException);
            Assert.AreEqual(expected: caller.Token, actual: wrapped.CancellationToken);
            StringAssert.Contains(expected: "the primary", actual: wrapped.Message);
            StringAssert.Contains(expected: nameof(IOException), actual: wrapped.Message);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled,
                actual: LlmCancellation.Classify(exception: wrapped, callerToken: caller.Token));
        }

        [Test]
        public void LlmCompletionResult_WithError_IsACopyThatLeavesTheSourceUntouched()
        {
            LlmToolCallTrace[] traces = { new(name: "tool", success: true, durationMs: 1d, source: "native") };
            LlmCompletionResult source = new()
            {
                Ok = false,
                Content = "partial",
                ReasoningContent = "thinking",
                Error = "LLM request timed out.",
                ErrorCode = LlmErrorCode.Timeout,
                HttpStatus = 504,
                RetryAfterSeconds = 3,
                ProviderErrorBody = "{}",
                Model = "m",
                PromptTokens = 10,
                LastRoundtripPromptTokens = 4,
                CompletionTokens = 5,
                TotalTokens = 15,
                CacheReadTokens = 2,
                CacheWriteTokens = 1,
                ExecutedToolCalls = traces
            };

            LlmCompletionResult copy = source.WithError(error: LlmCancellation.CancelledErrorText,
                errorCode: LlmErrorCode.Cancelled);

            Assert.AreNotSame(expected: source, actual: copy);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: source.ErrorCode,
                message: "The inner client's instance is not mutated.");
            Assert.AreEqual(expected: "LLM request timed out.", actual: source.Error);
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: copy.ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: copy.Error);
            Assert.IsFalse(condition: copy.Ok);
            Assert.AreEqual(expected: "partial", actual: copy.Content);
            Assert.AreEqual(expected: "thinking", actual: copy.ReasoningContent);
            Assert.AreEqual(expected: 504, actual: copy.HttpStatus);
            Assert.AreEqual(expected: 3, actual: copy.RetryAfterSeconds);
            Assert.AreEqual(expected: "{}", actual: copy.ProviderErrorBody);
            Assert.AreEqual(expected: "m", actual: copy.Model);
            Assert.AreEqual(expected: 10, actual: copy.PromptTokens);
            Assert.AreEqual(expected: 4, actual: copy.LastRoundtripPromptTokens);
            Assert.AreEqual(expected: 5, actual: copy.CompletionTokens);
            Assert.AreEqual(expected: 15, actual: copy.TotalTokens);
            Assert.AreEqual(expected: 2, actual: copy.CacheReadTokens);
            Assert.AreEqual(expected: 1, actual: copy.CacheWriteTokens);
            Assert.AreSame(expected: traces, actual: copy.ExecutedToolCalls);
        }

        [Test]
        public void LlmStreamChunk_WithError_IsACopyThatLeavesTheSourceUntouched()
        {
            LlmToolCallTrace[] traces = { new(name: "tool", success: true, durationMs: 1d, source: "native") };
            LlmStreamChunk source = new()
            {
                Text = "tail",
                StartsNewMessage = true,
                ReasoningText = "thinking",
                IsDone = true,
                Error = "LLM request timed out.",
                ErrorCode = LlmErrorCode.Timeout,
                HttpStatus = 504,
                RetryAfterSeconds = 3,
                Model = "m",
                PromptTokens = 10,
                LastRoundtripPromptTokens = 4,
                CompletionTokens = 5,
                TotalTokens = 15,
                CacheReadTokens = 2,
                CacheWriteTokens = 1,
                ExecutedToolCalls = traces,
                BufferedStreamingUseToolProgressHint = true,
                BufferedStreamingNoToolBinding = true
            };

            LlmStreamChunk copy = source.WithError(error: LlmCancellation.CancelledErrorText,
                errorCode: LlmErrorCode.Cancelled);

            Assert.AreNotSame(expected: source, actual: copy);
            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: source.ErrorCode,
                message: "The inner client's instance is not mutated.");
            Assert.AreEqual(expected: LlmErrorCode.Cancelled, actual: copy.ErrorCode);
            Assert.AreEqual(expected: LlmCancellation.CancelledErrorText, actual: copy.Error);
            Assert.AreEqual(expected: "tail", actual: copy.Text);
            Assert.IsTrue(condition: copy.StartsNewMessage);
            Assert.AreEqual(expected: "thinking", actual: copy.ReasoningText);
            Assert.IsTrue(condition: copy.IsDone);
            Assert.AreEqual(expected: 504, actual: copy.HttpStatus);
            Assert.AreEqual(expected: 3, actual: copy.RetryAfterSeconds);
            Assert.AreEqual(expected: "m", actual: copy.Model);
            Assert.AreEqual(expected: 10, actual: copy.PromptTokens);
            Assert.AreEqual(expected: 4, actual: copy.LastRoundtripPromptTokens);
            Assert.AreEqual(expected: 5, actual: copy.CompletionTokens);
            Assert.AreEqual(expected: 15, actual: copy.TotalTokens);
            Assert.AreEqual(expected: 2, actual: copy.CacheReadTokens);
            Assert.AreEqual(expected: 1, actual: copy.CacheWriteTokens);
            Assert.AreSame(expected: traces, actual: copy.ExecutedToolCalls);
            Assert.IsTrue(condition: copy.BufferedStreamingUseToolProgressHint);
            Assert.IsTrue(condition: copy.BufferedStreamingNoToolBinding);
        }

        [Test]
        public void LlmCompletionResult_WithError_CopiesEveryOtherSettableProperty()
        {
            AssertWithErrorCopiesEveryProperty<LlmCompletionResult>(source =>
                source.WithError(error: LlmCancellation.CancelledErrorText, errorCode: LlmErrorCode.Cancelled));
        }

        [Test]
        public void LlmStreamChunk_WithError_CopiesEveryOtherSettableProperty()
        {
            AssertWithErrorCopiesEveryProperty<LlmStreamChunk>(source =>
                source.WithError(error: LlmCancellation.CancelledErrorText, errorCode: LlmErrorCode.Cancelled));
        }

        /// <summary>
        /// WHY by reflection: <c>WithError</c> lists the fields it carries over by hand, so a field added to the
        /// type later is silently dropped by every layer that re-classifies a failure. Every public settable
        /// property except the failure itself is set to a non-default value and must survive the copy.
        /// </summary>
        private static void AssertWithErrorCopiesEveryProperty<T>(Func<T, T> withError) where T : new()
        {
            string[] rewritten = { "Error", "ErrorCode", "Ok" };
            T pristine = new();
            T source = new();
            List<PropertyInfo> carried = new();
            foreach (PropertyInfo property in typeof(T).GetProperties(
                         bindingAttr: BindingFlags.Instance | BindingFlags.Public))
            {
                if (!property.CanRead || property.GetSetMethod() == null ||
                    Array.IndexOf(array: rewritten, value: property.Name) >= 0)
                    continue;

                property.SetValue(obj: source,
                    value: NonDefaultValue(type: property.PropertyType, name: property.Name));
                Assert.IsFalse(
                    condition: Equals(objA: property.GetValue(obj: pristine), objB: property.GetValue(obj: source)),
                    message: $"precondition: {typeof(T).Name}.{property.Name} differs from a new instance.");
                carried.Add(item: property);
            }

            Assert.IsNotEmpty(collection: carried, message: "precondition: the type has properties to carry over.");
            T copy = withError(arg: source);

            Assert.AreNotSame(expected: source, actual: copy);
            foreach (PropertyInfo property in carried)
            {
                object expected = property.GetValue(obj: source);
                object actual = property.GetValue(obj: copy);
                if (expected != null && !(expected is string) && !expected.GetType().IsValueType)
                    Assert.AreSame(expected: expected, actual: actual,
                        message: $"{typeof(T).Name}.WithError dropped {property.Name}.");
                else
                    Assert.AreEqual(expected: expected, actual: actual,
                        message: $"{typeof(T).Name}.WithError dropped {property.Name}.");
            }
        }

        private static object NonDefaultValue(Type type, string name)
        {
            Type underlying = Nullable.GetUnderlyingType(nullableType: type) ?? type;
            if (underlying == typeof(string)) return "value-of-" + name;

            if (underlying == typeof(bool)) return true;

            if (underlying == typeof(int)) return 7;

            if (underlying.IsEnum)
            {
                Array values = Enum.GetValues(enumType: underlying);
                return values.GetValue(index: values.Length - 1);
            }

            if (type == typeof(IReadOnlyList<LlmToolCallTrace>))
                return new[] { new LlmToolCallTrace(name: "tool", success: true, durationMs: 1d, source: "native") };

            Assert.Fail(
                message: $"No non-default value for {type.Name} {name}: teach this ratchet the new property type.");
            return null;
        }

        [Test]
        public void LibraryDeadline_IsPresentedAsTimeoutRatherThanUserStop()
        {
            string message = LlmErrorPresentation.ToUserMessage(exception: new LlmOperationTimeoutException());
            Assert.AreEqual(expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.Timeout),
                actual: message);
            Assert.AreNotEqual(expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.Cancelled),
                actual: message);
        }

        // The canonical backend envelope: error_code + message + details + request_id, plus the error.{code,message} mirror.
        private const string BackendEnvelope =
            "{\"error_code\":\"ai_upstream_error\"," +
            "\"message\":\"Алена сейчас недоступна: сервис ИИ ответил ошибкой.\"," +
            "\"details\":{},\"request_id\":\"6f1c2a\"," +
            "\"detail\":\"Алена сейчас недоступна: сервис ИИ ответил ошибкой.\"," +
            "\"error\":{\"code\":\"ai_upstream_error\",\"message\":\"Алена сейчас недоступна: сервис ИИ ответил ошибкой.\"}}";

        [Test]
        public void UserMessage_ShowsSentenceOurBackendWroteForThePlayer()
        {
            LlmClientException exception = new(
                message: "HTTP error 502: Алена сейчас недоступна: сервис ИИ ответил ошибкой.",
                errorCode: LlmErrorCode.BackendUnavailable,
                httpStatus: 502,
                retryAfterSeconds: null,
                providerErrorBody: BackendEnvelope);

            Assert.AreEqual(
                expected: "Алена сейчас недоступна: сервис ИИ ответил ошибкой.",
                actual: LlmErrorPresentation.ToUserMessage(exception: exception));
        }

        [Test]
        public void UserMessage_BackendEnvelope_MessageMirrorInErrorBlockIsAccepted()
        {
            string envelopeWithoutTopLevelMessage =
                "{\"error_code\":\"ai_upstream_error\",\"request_id\":\"abc\"," +
                "\"error\":{\"code\":\"ai_upstream_error\",\"message\":\"Учитель отдыхает, попробуй через минуту.\"}}";
            LlmClientException exception = new(
                message: "HTTP error 503: whatever", errorCode: LlmErrorCode.BackendUnavailable, httpStatus: 503,
                retryAfterSeconds: null, providerErrorBody: envelopeWithoutTopLevelMessage);

            Assert.AreEqual(expected: "Учитель отдыхает, попробуй через минуту.",
                actual: LlmErrorPresentation.ToUserMessage(exception: exception));
        }

        /// <summary>
        /// The player used to see "You exceeded your current quota, please check your plan and billing
        /// details..." - OpenAI's text, in the provider's own language, with a billing link. Nobody wrote
        /// it for the player.
        /// </summary>
        [Test]
        public void InvalidRequest_WithProviderReason_ShowsReasonInBothChatPaths()
        {
            const string reason =
                "Function tools with reasoning_effort are not supported; set reasoning_effort to none.";
            LlmClientException direct = new(message: "HTTP error 400: " + reason,
                errorCode: LlmErrorCode.InvalidRequest, httpStatus: 400,
                providerErrorBody: "{\"error\":{\"message\":\"" + reason + "\"}}");
            StringAssert.Contains(expected: reason, actual: LlmErrorPresentation.ToUserMessage(exception: direct));
            Exception streamed = LlmTurnFailure.CreateException(operation: "chat", error: direct.Message,
                errorCode: LlmErrorCode.InvalidRequest, httpStatus: 400, retryAfterSeconds: null,
                providerErrorBody: null);
            StringAssert.Contains(expected: reason, actual: LlmErrorPresentation.ToUserMessage(exception: streamed));
        }

        [Test]
        public void UserMessage_ProviderErrorMessage_IsNotShownVerbatim()
        {
            const string openAiBody =
                "{\"error\":{\"message\":\"You exceeded your current quota, please check your plan and billing " +
                "details. For more information on this error, read the docs: " +
                "https://platform.openai.com/docs/guides/error-codes/api-errors.\"," +
                "\"type\":\"insufficient_quota\",\"param\":null,\"code\":\"insufficient_quota\"}}";
            LlmClientException exception = new(
                message: "HTTP error 429: You exceeded your current quota, please check your plan and billing details.",
                errorCode: LlmErrorCode.RateLimited,
                httpStatus: 429,
                retryAfterSeconds: null,
                providerErrorBody: openAiBody);

            string message = LlmErrorPresentation.ToUserMessage(exception: exception);

            Assert.AreEqual(expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.RateLimited),
                actual: message);
            StringAssert.DoesNotContain(expected: "billing", actual: message);
            StringAssert.DoesNotContain(expected: "https://", actual: message);
        }

        [Test]
        public void UserMessage_ModelFailureShowsTheStatusAndModelButMasksTheOrganization()
        {
            const string body =
                "{\"error\":{\"message\":\"The model `gpt-4o-2024-11-20` does not exist or you do not have access " +
                "to it (org-Ab12Cd34Ef).\",\"type\":\"invalid_request_error\",\"code\":\"model_not_found\"}}";
            LlmClientException exception = new(
                message: "HTTP error 404: The model `gpt-4o-2024-11-20` does not exist",
                errorCode: LlmErrorCode.PermanentProviderError,
                httpStatus: 404,
                retryAfterSeconds: null,
                providerErrorBody: body);

            string message = LlmErrorPresentation.ToUserMessage(exception: exception);

            StringAssert.Contains(expected: "HTTP 404", actual: message);
            StringAssert.Contains(expected: "gpt-4o-2024-11-20", actual: message);
            StringAssert.DoesNotContain(expected: "org-", actual: message);
        }

        /// <summary>
        /// "Upstream gateway is down." from the exception message used to be shown to the player as-is:
        /// an exception message is the adapter's transport text and has no authorship.
        /// </summary>
        [Test]
        public void UserMessage_ExceptionMessageWithoutBackendEnvelope_FallsBackToTypedPhrase()
        {
            LlmClientException exception = new(
                message: "HTTP error 502: Upstream gateway is down.",
                errorCode: LlmErrorCode.BackendUnavailable,
                httpStatus: 502,
                retryAfterSeconds: null,
                providerErrorBody: "<html>502 Bad Gateway</html>");

            Assert.AreEqual(
                expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.BackendUnavailable),
                actual: LlmErrorPresentation.ToUserMessage(exception: exception));
        }

        [Test]
        public void UserMessage_FallsBackToTypedPhraseWhenBodyIsJsonWithoutMessage()
        {
            LlmClientException exception = new(
                message: "HTTP error 500: {\"error\":{\"metadata\":{\"raw\":\"...\"}}}",
                errorCode: LlmErrorCode.BackendUnavailable,
                httpStatus: 500,
                retryAfterSeconds: null,
                providerErrorBody: "{\"error\":{\"metadata\":{\"raw\":\"...\"}}}");

            string message = LlmErrorPresentation.ToUserMessage(exception: exception);

            Assert.AreEqual(expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.BackendUnavailable),
                actual: message);
            StringAssert.DoesNotContain(expected: "{", actual: message);
        }

        // ---- Diagnostics that leaked into the backend's message never reach the feed ----

        [Test]
        public void UserMessage_DotNetStackTraceInBackendMessage_IsNotShown()
        {
            // A real .NET frame: "\r\n" + THREE spaces + "at ". The old check looked for "\n at " with one.
            string trace =
                "Object reference not set to an instance of an object.\r\n" +
                "   at CoreAI.Ai.MeaiOpenAiChatClient.SendAsync(LlmCompletionRequest request)\r\n" +
                "   at CoreAI.Ai.AiOrchestrator.RunTaskAsync(AiTaskRequest task)";
            LlmClientException exception =
                Envelope(backendMessage: trace, code: LlmErrorCode.BackendUnavailable, status: 500);

            string message = LlmErrorPresentation.ToUserMessage(exception: exception);

            Assert.AreEqual(expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.BackendUnavailable),
                actual: message);
            StringAssert.DoesNotContain(expected: "at CoreAI", actual: message);
        }

        [Test]
        public void UserMessage_PythonTracebackInBackendMessage_IsNotShown()
        {
            string traceback =
                "Traceback (most recent call last):\n" +
                "  File \"/app/app/services/ai_gateway.py\", line 212, in stream\n" +
                "    raise ValueError(frame)\n" +
                "ValueError: unexpected frame 27A";
            LlmClientException exception =
                Envelope(backendMessage: traceback, code: LlmErrorCode.ProviderError, status: 500);

            string message = LlmErrorPresentation.ToUserMessage(exception: exception);

            Assert.AreEqual(expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.ProviderError),
                actual: message);
            StringAssert.DoesNotContain(expected: "Traceback", actual: message);
        }

        [Test]
        public void UserMessage_ExceptionLineInBackendMessage_IsNotShown()
        {
            Assert.AreEqual(
                expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.BackendUnavailable),
                actual: LlmErrorPresentation.ToUserMessage(exception: Envelope(
                    backendMessage: "TypeError: Failed to fetch",
                    code: LlmErrorCode.BackendUnavailable, status: 502)));
            Assert.AreEqual(
                expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.ProviderError),
                actual: LlmErrorPresentation.ToUserMessage(exception: Envelope(backendMessage: "ValueError: bad frame",
                    code: LlmErrorCode.ProviderError, status: 500)));
            Assert.AreEqual(
                expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.BackendUnavailable),
                actual: LlmErrorPresentation.ToUserMessage(exception: Envelope(
                    backendMessage: "System.Net.Http.HttpRequestException: No connection could be made",
                    code: LlmErrorCode.BackendUnavailable, status: 503)));
        }

        [Test]
        public void IsPresentableToPlayer_AcceptsOrdinarySentencesAndRejectsDiagnostics()
        {
            Assert.IsTrue(
                condition: LlmErrorPresentation.IsPresentableToPlayer(message: "Попробуй ещё раз через минуту."));
            Assert.IsTrue(
                condition: LlmErrorPresentation.IsPresentableToPlayer(message: "Error: try again in a minute."),
                message: "The word \"Error\" inside an ordinary sentence is not an exception line.");
            Assert.IsTrue(
                condition: LlmErrorPresentation.IsPresentableToPlayer(message: "We are at capacity right now."),
                message: "An \"at\" inside a sentence is not a stack frame.");
            Assert.IsFalse(
                condition: LlmErrorPresentation.IsPresentableToPlayer(message: "boom\n    at fetch (app.js:12:3)"));
            Assert.IsFalse(condition: LlmErrorPresentation.IsPresentableToPlayer(message: "{\"error\":1}"));
            Assert.IsFalse(
                condition: LlmErrorPresentation.IsPresentableToPlayer(message: new string(c: 'x',
                    count: LlmErrorPresentation.MaxUserMessageLength + 1)));
            Assert.IsFalse(condition: LlmErrorPresentation.IsPresentableToPlayer(message: ""));
            Assert.IsFalse(condition: LlmErrorPresentation.IsPresentableToPlayer(message: null));
        }

        // ---- 401: each marker on its own ----

        [Test]
        public void UserMessage_AuthByStatusAlone_NeverEchoesBody()
        {
            // The adapter passed status 401 but classified it under a different code.
            LlmClientException exception = new(
                message: "HTTP error 401: invalid api key sk-secret-value",
                errorCode: LlmErrorCode.PermanentProviderError,
                httpStatus: 401,
                retryAfterSeconds: null,
                providerErrorBody: WithEnvelope(backendMessage: "Invalid API key sk-secret-value"));

            string message = LlmErrorPresentation.ToUserMessage(exception: exception);

            Assert.AreEqual(expected: LlmErrorPresentation.ApiKeyRequiredMessage,
                actual: message);
            StringAssert.DoesNotContain(expected: "sk-secret-value", actual: message);
        }

        [Test]
        public void UserMessage_AuthByCodeAlone_NeverEchoesBody()
        {
            // The AuthExpired code without an HTTP status (e.g. from a stream or from local classification).
            LlmClientException exception = new(
                message: "token expired sk-secret-value",
                errorCode: LlmErrorCode.AuthExpired,
                httpStatus: null,
                retryAfterSeconds: null,
                providerErrorBody: WithEnvelope(backendMessage: "Token expired: sk-secret-value"));

            string message = LlmErrorPresentation.ToUserMessage(exception: exception);

            Assert.AreEqual(expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.AuthExpired),
                actual: message);
            StringAssert.DoesNotContain(expected: "sk-secret-value", actual: message);
        }

        [Test]
        public void UserMessage_UsesRetryHintWhenProviderSuppliedOne()
        {
            LlmClientException exception = new(
                message: "HTTP error 429: {\"error\":{}}",
                errorCode: LlmErrorCode.RateLimited,
                httpStatus: 429,
                retryAfterSeconds: 14,
                providerErrorBody: "{\"error\":{}}");

            StringAssert.Contains(expected: "14", actual: LlmErrorPresentation.ToUserMessage(exception: exception));
        }

        [Test]
        public void UserMessage_HandlesPlainExceptionsAndCancellation()
        {
            Assert.AreEqual(
                expected: LlmErrorPresentation.DefaultUserMessage,
                actual: LlmErrorPresentation.ToUserMessage(exception: new InvalidOperationException(message: "boom")));
            Assert.AreEqual(
                expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.Cancelled),
                actual: LlmErrorPresentation.ToUserMessage(exception: new OperationCanceledException()));
            Assert.AreEqual(expected: "Custom fallback.",
                actual: LlmErrorPresentation.ToUserMessage(exception: null, fallback: "Custom fallback."));
        }

        [Test]
        public void ForErrorCode_ClientLimit_IsNotPresentedAsAccountQuota()
        {
            string local = LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.ClientLimitExceeded);
            string account = LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.QuotaExceeded);

            Assert.AreNotEqual(expected: account, actual: local);
            StringAssert.DoesNotContain(expected: "account", actual: local);
            StringAssert.Contains(expected: "session", actual: local);
        }

        [Test]
        public void DiagnosticText_ReportsStatusAndRetryWithoutProviderText()
        {
            LlmClientException providerError = new(
                message: "HTTP error 403: blocked",
                errorCode: LlmErrorCode.ProviderError,
                httpStatus: 403,
                retryAfterSeconds: 7,
                providerErrorBody: "{\"error\":{\"message\":\"blocked\"}}");

            string diagnostics = LlmErrorPresentation.ToDiagnosticText(exception: providerError);

            StringAssert.Contains(expected: "code=ProviderError", actual: diagnostics);
            StringAssert.Contains(expected: "http=403", actual: diagnostics);
            StringAssert.Contains(expected: "retryAfter=7s", actual: diagnostics);
            StringAssert.DoesNotContain(expected: "blocked", actual: diagnostics);

            LlmClientException authError = new(
                message: "HTTP error 401: invalid key",
                errorCode: LlmErrorCode.AuthExpired,
                httpStatus: 401,
                retryAfterSeconds: null,
                providerErrorBody: "{\"error\":{\"message\":\"Invalid API key sk-secret-value\"}}");

            string redacted = LlmErrorPresentation.ToDiagnosticText(exception: authError);

            StringAssert.Contains(expected: "code=AuthExpired", actual: redacted);
            StringAssert.DoesNotContain(expected: "Invalid API key", actual: redacted);
            StringAssert.DoesNotContain(expected: "sk-secret-value", actual: redacted);
        }

        [TestCase(arg: 401)]
        [TestCase(arg: 403)]
        public void ChatAuthorizationFailure_KeepsProviderReasonAndAction_WithoutEchoingTheSentKey(int status)
        {
            const string key = "synthetic-exact-key";
            string body = LlmErrorPresentation.ScrubProviderError(
                text: "{\"error\":{\"message\":\"Incorrect API key provided: " + key + "\"}}",
                authorization: "Bearer " + key);
            string text = LlmErrorPresentation.ForChatTurn(code: LlmErrorCode.AuthExpired, detail: "", status: status,
                body: body);
            StringAssert.Contains(expected: "refused the request", actual: text);
            StringAssert.Contains(expected: "AI Settings > Model", actual: text);
            StringAssert.Contains(expected: "Incorrect API key provided: [redacted]", actual: text);
            StringAssert.Contains(expected: status == 401 ? "paste the key and press Save" :
                "Check that this key may use this model, or pick another model or endpoint", actual: text);
            if (status == 403) StringAssert.DoesNotContain(expected: "paste the key", actual: text);
            StringAssert.DoesNotContain(expected: key, actual: text);
        }

        [Test]
        public void EndpointContextKeepsTheAddressOnceForFailureAndProgress()
        {
            const string endpoint = "'Dead' (http://127.0.0.1:9/v1)";
            string failure = LlmErrorPresentation.WithEndpointContext(endpoint: endpoint, keySent: false,
                message: "Nothing answered at http://127.0.0.1:9/v1: the connection was refused.");
            Assert.AreEqual(expected: endpoint + " - Nothing answered at this address: the connection was refused. No key is set for this endpoint.",
                actual: failure);
            Assert.AreEqual(expected: failure, actual: LlmErrorPresentation.WithEndpointContext(endpoint: endpoint, message: failure));
            Assert.AreEqual(expected: endpoint + " - The request was refused. The key was sent.",
                actual: LlmErrorPresentation.WithEndpointContext(endpoint: endpoint, message: "The request was refused.", keySent: true));
            Assert.AreEqual(expected: endpoint + " - Waiting for this address", actual: LlmErrorPresentation.WithEndpointContext(
                endpoint: endpoint, message: "Waiting for http://127.0.0.1:9/v1"));
        }

        [Test]
        public void ChatAuthorizationFailure_KeepsAPlainProviderReason()
        {
            const string key = "dummy-key-with+/encoding";
            string body = LlmErrorPresentation.ScrubProviderError(
                text: "API key expired for " + Uri.EscapeDataString(stringToEscape: key), authorization: key);

            string text = LlmErrorPresentation.ForChatTurn(code: LlmErrorCode.AuthExpired,
                detail: "HTTP 401: authentication rejected", status: 401, body: body);

            StringAssert.Contains(expected: "API key expired for [redacted]", actual: text);
            StringAssert.Contains(expected: "paste the key and press Save", actual: text);
        }

        [Test]
        public void ChatToolLoopLimitNamesTheLimitAndTheAction()
        {
            string text = LlmErrorPresentation.ForChatTurn(code: LlmErrorCode.ToolLoopLimit,
                detail: "The model used 3 tool-call rounds without completing the turn");
            StringAssert.Contains(expected: "3 tool-call rounds", actual: text);
            StringAssert.Contains(expected: "Tool-loop limit reached", actual: text);
            StringAssert.Contains(expected: "Break the task into smaller steps", actual: text);
        }

        [Test]
        public void ExtractBackendAuthoredMessage_RequiresTheWholeEnvelope()
        {
            Assert.AreEqual(expected: "", actual: LlmErrorPresentation.ExtractBackendAuthoredMessage(
                    providerErrorBody: "{\"error\":{\"message\":\"provider text\"}}"),
                message: "A bare error.message is the shape any provider uses.");
            Assert.AreEqual(expected: "", actual: LlmErrorPresentation.ExtractBackendAuthoredMessage(
                providerErrorBody: "{\"error_code\":\"x\",\"message\":\"no request id\"}"));
            Assert.AreEqual(expected: "", actual: LlmErrorPresentation.ExtractBackendAuthoredMessage(
                providerErrorBody: "{\"request_id\":\"1\",\"message\":\"no error code\"}"));
            Assert.AreEqual(expected: "",
                actual: LlmErrorPresentation.ExtractBackendAuthoredMessage(providerErrorBody: "<html>nope</html>"));
            Assert.AreEqual(expected: "",
                actual: LlmErrorPresentation.ExtractBackendAuthoredMessage(providerErrorBody: null));
            Assert.AreEqual(expected: "ok", actual: LlmErrorPresentation.ExtractBackendAuthoredMessage(
                providerErrorBody: "{\"error_code\":\"x\",\"request_id\":\"1\",\"message\":\" ok \"}"));
        }

        [Test]
        public void StripHttpErrorPrefix_LeavesOrdinaryTextAlone()
        {
            Assert.AreEqual(expected: "Model is overloaded.",
                actual: LlmErrorPresentation.StripHttpErrorPrefix(message: "Model is overloaded."));
            Assert.AreEqual(expected: "Model is overloaded.",
                actual: LlmErrorPresentation.StripHttpErrorPrefix(message: "HTTP error 503: Model is overloaded."));
            Assert.AreEqual(expected: "", actual: LlmErrorPresentation.StripHttpErrorPrefix(message: null));
        }

        [Test]
        public void ForErrorCode_NotConfigured_DirectsThePlayerToEndpointSetup()
        {
            string phrase = LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.NotConfigured);

            StringAssert.Contains(expected: "Open F2 AI Settings", actual: phrase);
            Assert.AreNotEqual(expected: LlmErrorPresentation.DefaultUserMessage, actual: phrase,
                message: "a missing module is a configuration fault; 'try again in a moment' would never help");
        }

        [Test]
        public void UserMessage_RequestFailedException_IsPresentedFromItsTypedFailure()
        {
            LlmRequestFailedException wrapped = new(message: "turn failed",
                failure: new LlmClientException(message: "HTTP error 429: slow down",
                    errorCode: LlmErrorCode.RateLimited, httpStatus: 429, retryAfterSeconds: 7));

            Assert.AreEqual(
                expected: LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.RateLimited, retryAfterSeconds: 7),
                actual: LlmErrorPresentation.ToUserMessage(exception: wrapped));
            StringAssert.Contains(expected: "code=RateLimited",
                actual: LlmErrorPresentation.ToDiagnosticText(exception: wrapped));
        }

        [Test]
        public void UserMessage_RequestFailedException_NeverLeaksAnAuthBody()
        {
            LlmRequestFailedException wrapped = new(message: "turn failed",
                failure: new LlmClientException(message: "HTTP error 401", errorCode: LlmErrorCode.ProviderError,
                    httpStatus: 401, retryAfterSeconds: null,
                    providerErrorBody: WithEnvelope(backendMessage: "key sk-secret is wrong")));

            string message = LlmErrorPresentation.ToUserMessage(exception: wrapped);

            Assert.That(actual: message, expression: Does.Not.Contain(expected: "sk-secret"));
            Assert.AreEqual(expected: LlmErrorPresentation.ApiKeyRequiredMessage,
                actual: message);
        }

        // ---- helpers ----

        private static LlmClientException Envelope(string backendMessage, LlmErrorCode code, int status)
        {
            return new LlmClientException(message: $"HTTP error {status}: {backendMessage}", errorCode: code,
                httpStatus: status, retryAfterSeconds: null,
                providerErrorBody: WithEnvelope(backendMessage: backendMessage));
        }

        private static string WithEnvelope(string backendMessage)
        {
            string escaped = backendMessage.Replace(oldValue: "\\", newValue: "\\\\")
                .Replace(oldValue: "\"", newValue: "\\\"")
                .Replace(oldValue: "\r", newValue: "\\r").Replace(oldValue: "\n", newValue: "\\n");
            return "{\"error_code\":\"internal_error\",\"message\":\"" + escaped + "\"," +
                   "\"details\":{},\"request_id\":\"r-1\",\"error\":{\"code\":\"internal_error\",\"message\":\"" +
                   escaped + "\"}}";
        }
    }
}
