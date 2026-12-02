#if COREAI_LLM
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// The logprob fallback over an OpenAI-compatible chat model: the forced single-token label, the softmax over
    /// label tokens, renormalisation, the uncalibrated flag, and the failures a chat server can produce.
    /// </summary>
    [TestFixture]
    public sealed class LogprobDecisionClientEditModeTests
    {
        private const double Tolerance = 1e-6;

        private static DecisionRequest ActionRequest()
        {
            return new DecisionRequest(state: "A goblin faces the player.",
                DecisionQuestion.Choice(id: "action", instructions: "What should the goblin do?", options: new[]
                {
                    new DecisionOption(id: "attack", description: "Hit the player."), new DecisionOption(id: "flee"),
                    new DecisionOption(id: "trade")
                }));
        }

        private static LogprobDecisionClient Client(RecordingTransport transport, LogprobDecisionOptions options = null)
        {
            return new LogprobDecisionClient(
                endpoint: DecisionFixtures.Endpoint(id: "chat", protocol: LlmDecisionProtocol.ChatLogprobs,
                    baseUrl: "https://api.openai.com/v1",
                    model: "gpt-4o-mini"), transport: transport, secrets: null, options: options);
        }

        [Test]
        public async Task Request_AsksForLogprobs_AndForcesTheLabelWithAJsonSchemaEnum()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsResponse);

            await Client(transport: transport).DecideAsync(request: ActionRequest());

            Assert.AreEqual(expected: "https://api.openai.com/v1/chat/completions",
                actual: transport.Requests[index: 0].Url);
            JObject body = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            Assert.AreEqual(expected: true, actual: (bool)body[propertyName: "logprobs"]);
            Assert.AreEqual(expected: 20, actual: (int)body[propertyName: "top_logprobs"]);
            Assert.AreEqual(expected: 0, actual: (int)body[propertyName: "temperature"]);
            Assert.AreEqual(expected: false, actual: (bool)body[propertyName: "stream"]);
            Assert.AreEqual(expected: "json_schema",
                actual: (string)body[propertyName: "response_format"][key: "type"]);
            JToken schemaEnum =
                body[propertyName: "response_format"][key: "json_schema"][key: "schema"][key: "properties"][
                    key: "answer"][key: "enum"];
            Assert.AreEqual(expected: new[] { "A", "B", "C" }, actual: schemaEnum.ToObject<string[]>());
            string prompt = (string)body[propertyName: "messages"][key: 1][key: "content"];
            StringAssert.Contains(expected: "A = attack: Hit the player.", actual: prompt);
            StringAssert.Contains(expected: "B = flee", actual: prompt);
            Assert.IsNull(anObject: body[propertyName: "grammar"]);
        }

        [Test]
        public async Task GrammarForcing_SendsGbnf_AndNoResponseFormat()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsResponse);

            await Client(transport: transport,
                    options: new LogprobDecisionOptions { Forcing = LogprobLabelForcing.Grammar })
                .DecideAsync(request: ActionRequest());

            JObject body = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            Assert.AreEqual(expected: "root ::= \"A\" | \"B\" | \"C\"", actual: (string)body[propertyName: "grammar"]);
            Assert.IsNull(anObject: body[propertyName: "response_format"]);
        }

        [Test]
        public async Task PromptOnlyForcing_SendsNeitherSchemaNorGrammar()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsResponse);

            await Client(transport: transport,
                    options: new LogprobDecisionOptions { Forcing = LogprobLabelForcing.PromptOnly })
                .DecideAsync(request: ActionRequest());

            JObject body = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            Assert.IsNull(anObject: body[propertyName: "grammar"]);
            Assert.IsNull(anObject: body[propertyName: "response_format"]);
        }

        [Test]
        public async Task Answer_IsASoftmaxOverLabelTokens_RenormalisedAndUncalibrated()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsResponse);

            DecisionResult result = await Client(transport: transport).DecideAsync(request: ActionRequest());

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            DecisionAnswer answer = result.Find(questionId: "action");
            Assert.AreEqual(expected: "flee", actual: answer.ChosenOptionId);
            Assert.AreEqual(expected: 0.25 / 0.92, actual: answer.ProbabilityOf(optionId: "attack"), delta: Tolerance);
            Assert.AreEqual(expected: 0.62 / 0.92, actual: answer.ProbabilityOf(optionId: "flee"), delta: Tolerance,
                message: "B and b are one label");
            Assert.AreEqual(expected: 0.05 / 0.92, actual: answer.ProbabilityOf(optionId: "trade"), delta: Tolerance);
            Assert.AreEqual(expected: 1d,
                actual: answer.Probabilities[index: 0] + answer.Probabilities[index: 1] +
                        answer.Probabilities[index: 2], delta: Tolerance);
            Assert.AreEqual(expected: 0.62 / 0.92, actual: answer.Confidence, delta: Tolerance);
            Assert.IsFalse(condition: answer.Calibrated);
            Assert.IsFalse(condition: result.Calibrated);
            Assert.AreEqual(expected: LogprobDecisionClient.BackendName, actual: result.Backend);
            Assert.AreEqual(expected: 96, actual: result.Usage.PromptTokens);
        }

        [Test]
        public async Task YesNo_MergesCaseAndSpacingVariants()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsYesNoResponse);

            DecisionResult result = await Client(transport: transport).DecideAsync(
                request: new DecisionRequest(state: "s",
                    DecisionQuestion.YesNo(id: "hostile", instructions: "Is the player hostile?")));

            DecisionAnswer answer = result.Find(questionId: "hostile");
            Assert.IsTrue(condition: answer.IsYes);
            Assert.AreEqual(expected: 0.7 / 0.9, actual: answer.ProbabilityOf(optionId: "yes"), delta: Tolerance);
            Assert.AreEqual(expected: 0.2 / 0.9, actual: answer.ProbabilityOf(optionId: "no"), delta: Tolerance);
        }

        [Test]
        public async Task Score_HasDigitLabels_AndAnExpectedLevel()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsScoreResponse);

            DecisionResult result = await Client(transport: transport).DecideAsync(request: new DecisionRequest(
                state: "s",
                DecisionQuestion.Score(id: "danger", instructions: "How dangerous?",
                    levels: new[] { "safe", "risky", "deadly" })));

            DecisionAnswer answer = result.Find(questionId: "danger");
            Assert.AreEqual(expected: 2, actual: answer.ChosenIndex);
            Assert.AreEqual(expected: 0.3 + 2 * 0.5, actual: answer.ExpectedScore.Value, delta: Tolerance);
            JObject body = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            StringAssert.Contains(expected: "0 = safe",
                actual: (string)body[propertyName: "messages"][key: 1][key: "content"]);
        }

        [Test]
        public async Task EveryQuestion_IsOneCall_AndUsageIsSummed()
        {
            RecordingTransport transport = new RecordingTransport()
                .Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsYesNoResponse)
                .Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsResponse);
            DecisionRequest request = new(state: "s", DecisionQuestion.YesNo(id: "hostile", instructions: "a"),
                DecisionQuestion.Choice(id: "action", instructions: "b", "attack", "flee", "trade"));

            DecisionResult result = await Client(transport: transport).DecideAsync(request: request);

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: 2, actual: transport.Requests.Count);
            Assert.AreEqual(expected: 146, actual: result.Usage.PromptTokens);
            Assert.AreEqual(expected: 6, actual: result.Usage.CompletionTokens);
            Assert.AreEqual(expected: 152, actual: result.Usage.TotalTokens);
        }

        [Test]
        public async Task ServerWithoutLogprobs_IsANamedPermanentFailure()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatWithoutLogprobsResponse);

            DecisionResult result = await Client(transport: transport).DecideAsync(request: ActionRequest());

            Assert.AreEqual(expected: LlmErrorCode.PermanentProviderError, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.LogprobsMissing, actual: result.ErrorReason);
        }

        [Test]
        public async Task AnswerWithoutALabelToken_IsEmptyResponse()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatWithoutLabelResponse);

            DecisionResult result = await Client(transport: transport).DecideAsync(request: ActionRequest());

            Assert.AreEqual(expected: LlmErrorCode.EmptyResponse, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.NoLabelToken, actual: result.ErrorReason);
        }

        [Test]
        public async Task MoreOptionsThanTopLogprobs_IsRefusedBeforeSending()
        {
            RecordingTransport transport = new();

            DecisionResult result = await Client(transport: transport).DecideAsync(request: new DecisionRequest(
                state: "s",
                DecisionQuestion.Choice(id: "q", instructions: "pick",
                    options: DecisionRequestValidationEditModeTests.Options(count: 21))));

            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.TooManyOptionsForBackend, actual: result.ErrorReason);
            Assert.AreEqual(expected: 0, actual: transport.Requests.Count);
        }

        [Test]
        public async Task TwentyOptions_FitTheDefaultTopLogprobs()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.ChatLogprobsResponse);

            DecisionResult result = await Client(transport: transport).DecideAsync(request: new DecisionRequest(
                state: "s",
                DecisionQuestion.Choice(id: "q", instructions: "pick",
                    options: DecisionRequestValidationEditModeTests.Options(count: 20))));

            Assert.AreEqual(expected: 1, actual: transport.Requests.Count);
            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: 20, actual: result.Find(questionId: "q").Probabilities.Count);
        }

        [Test]
        public void ScanLabels_ReadsTopLogprobsAsAMap()
        {
            string json = "{\"choices\":[{\"logprobs\":{\"content\":[{\"token\":\"A\",\"logprob\":-0.1," +
                          "\"top_logprobs\":{\"A\":-0.1,\"B\":-2.5}}]}}]}";

            LogprobLabelScan scan = LogprobChatWire.ScanLabels(json: json, labels: new[] { "A", "B" });

            Assert.IsTrue(condition: scan.Ok);
            Assert.AreEqual(expected: -0.1, actual: scan.Logprobs[0], delta: Tolerance);
            Assert.AreEqual(expected: -2.5, actual: scan.Logprobs[1], delta: Tolerance);
        }
    }
}
#endif
