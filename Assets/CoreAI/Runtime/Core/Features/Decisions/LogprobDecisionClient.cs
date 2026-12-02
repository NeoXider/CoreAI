#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using Newtonsoft.Json;

namespace CoreAI.Decisions
{
    /// <summary>
    /// <see cref="IDecisionClient"/> over any OpenAI-compatible chat model that returns logprobs. Each question is
    /// one chat call whose answer is forced to a single-token label (<see cref="LogprobChatWire.LabelsFor"/>); the
    /// logprobs of the labels at that position go through a softmax, are renormalised over the labels, and the
    /// answer is marked <see cref="DecisionAnswer.Calibrated"/> = false. Questions run one after another so a
    /// consumer's in-flight budget stays one request.
    /// </summary>
    public sealed class LogprobDecisionClient : IDecisionClient
    {
        /// <summary>Backend name recorded on results.</summary>
        public const string BackendName = "logprobs";

        private readonly DecisionHttpEndpoint _endpoint;
        private readonly IOpenAiHttpTransport _transport;
        private readonly LogprobDecisionOptions _options;

        /// <summary>Creates a client for one chat endpoint.</summary>
        public LogprobDecisionClient(
            LlmEndpointDescriptor endpoint,
            IOpenAiHttpTransport transport,
            ILlmEndpointSecretProvider secrets = null,
            LogprobDecisionOptions options = null)
        {
            _endpoint = new DecisionHttpEndpoint(descriptor: endpoint, secrets: secrets);
            _transport = transport ?? throw new ArgumentNullException(paramName: nameof(transport));
            _options = options ?? new LogprobDecisionOptions();
        }

        /// <inheritdoc />
        public async Task<DecisionResult> DecideAsync(DecisionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<DecisionValidationError> errors = DecisionRequestValidator.Validate(request: request);
            if (errors.Count > 0) return DecisionResult.Invalid(errors: errors, backend: BackendName);

            List<IReadOnlyList<string>> labelsPerQuestion = new();
            foreach (DecisionQuestion question in request.Questions)
            {
                IReadOnlyList<string> labels = LogprobChatWire.LabelsFor(question: question);
                int cap = Math.Min(val1: Math.Max(val1: 1, val2: _options.TopLogprobs),
                    val2: LogprobChatWire.ChoiceLetters.Length);
                if (labels == null || labels.Count > cap)
                    return DecisionResult.Failure(errorCode: LlmErrorCode.InvalidRequest,
                        errorReason: DecisionErrorReasons.TooManyOptionsForBackend,
                        error:
                        $"Question '{question.Id}' has {question.Options.Count} options; the logprob fallback scores at most {cap} (top_logprobs). Use a System One endpoint for larger lists.",
                        backend: BackendName);

                labelsPerQuestion.Add(item: labels);
            }

            string url = LogprobChatWire.BuildUrl(baseUrl: _endpoint.BaseUrl);
            string secret = _endpoint.ResolveSecret();
            List<KeyValuePair<string, string>> headers = DecisionHttpExchange.BuildHeaders(url: url, secret: secret);
            LlmUsageRecord usage = new()
            {
                RoleId = request.ConsumerId ?? "",
                TraceId = request.TraceId ?? "",
                RoutingProfileId = _endpoint.EndpointId,
                Model = _endpoint.Model
            };
            List<DecisionAnswer> answers = new();
            string answeringModel = "";
            for (int q = 0; q < request.Questions.Count; q++)
            {
                DecisionQuestion question = request.Questions[index: q];
                IReadOnlyList<string> labels = labelsPerQuestion[index: q];
                string json = LogprobChatWire.BuildRequestBody(request: request, question: question, labels: labels,
                        model: _endpoint.Model, options: _options)
                    .ToString(formatting: Formatting.None);
                DecisionHttpExchange.Outcome outcome = await DecisionHttpExchange.PostAsync(transport: _transport,
                    endpoint: _endpoint,
                    url: url, json: json, headers: headers, backend: BackendName, secret: secret,
                    cancellationToken: cancellationToken);
                if (outcome.Failure != null) return outcome.Failure;

                LogprobLabelScan scan = LogprobChatWire.ScanLabels(json: outcome.Body, labels: labels);
                usage.Add(other: scan.Usage);
                if (!scan.Ok)
                    return DecisionResult.Failure(errorCode: scan.ErrorCode, errorReason: scan.Reason,
                        error: $"Question '{question.Id}': {scan.Message}", backend: BackendName, usage: usage);

                double[] probabilities = DecisionProbabilityMath.SoftmaxFromLogprobs(logprobs: scan.Logprobs);
                if (probabilities == null)
                    return DecisionResult.Failure(errorCode: LlmErrorCode.EmptyResponse,
                        errorReason: DecisionErrorReasons.NoLabelToken,
                        error: $"Question '{question.Id}': no label carries a finite logprob.", backend: BackendName,
                        usage: usage);

                answeringModel = scan.Model.Length > 0 ? scan.Model : answeringModel;
                answers.Add(item: BuildAnswer(question: question, probabilities: probabilities));
            }

            usage.TotalTokens = usage.PromptTokens + usage.CompletionTokens;
            if (answeringModel.Length > 0) usage.Model = answeringModel;

            return DecisionResult.Success(answers: answers, usage: usage, model: answeringModel, backend: BackendName);
        }

        private static DecisionAnswer BuildAnswer(DecisionQuestion question, double[] probabilities)
        {
            string[] ids = new string[question.Options.Count];
            for (int i = 0; i < ids.Length; i++) ids[i] = question.Options[index: i].Id;

            int chosen = DecisionProbabilityMath.ArgMax(values: probabilities);
            double? expected = question.Kind == DecisionQuestionKind.Score
                ? DecisionProbabilityMath.ExpectedIndex(probabilities: probabilities)
                : (double?)null;
            return new DecisionAnswer(questionId: question.Id, kind: question.Kind, optionIds: ids,
                probabilities: probabilities, chosenIndex: chosen, confidence: probabilities[chosen],
                calibrated: false, expectedScore: expected);
        }
    }
}
#endif
