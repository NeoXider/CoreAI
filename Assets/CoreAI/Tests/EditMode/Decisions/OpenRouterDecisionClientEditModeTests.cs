#if COREAI_LLM
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using CoreAI.Infrastructure.Llm;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>The OpenRouter backend: both routes behind one option, its extras, refusals and errors.</summary>
    [TestFixture]
    public sealed class OpenRouterDecisionClientEditModeTests
    {
        private static DecisionRequest TeamRequest()
        {
            return new DecisionRequest(state: "My card was charged twice.",
                DecisionQuestion.Choice(id: "team", instructions: "Which team should own this ticket?", "account",
                    "frontend",
                    "payments"),
                DecisionQuestion.YesNo(id: "unsafe", instructions: "Is the message unsafe?"));
        }

        private static LlmEndpointDescriptor Endpoint()
        {
            return DecisionFixtures.Endpoint(id: "or", protocol: LlmDecisionProtocol.OpenRouter,
                baseUrl: "https://openrouter.ai/api/v1",
                model: "typesafe/jev-1.14", secretReference: "OPENROUTER_API_KEY");
        }

        [Test]
        public async Task DefaultRoute_IsSystemOne_WithOpenRouterHeaders()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.OpenRouterRefusalResponse);
            OpenRouterDecisionClient client = new(endpoint: Endpoint(), transport: transport,
                secrets: new FixedSecretProvider(reference: "OPENROUTER_API_KEY", secret: "or-key-1"));

            DecisionResult result = await client.DecideAsync(request: TeamRequest());

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: "https://openrouter.ai/api/v1/systemone",
                actual: transport.Requests[index: 0].Url);
            Assert.AreEqual(expected: "Bearer or-key-1",
                actual: transport.Header(requestIndex: 0, name: "Authorization"));
            Assert.AreEqual(expected: OpenAiHttpConstants.HttpRefererUnityUrl,
                actual: transport.Header(requestIndex: 0, name: OpenAiHttpConstants.HttpRefererHeaderName));
            Assert.AreEqual(expected: "CoreAI", actual: transport.Header(requestIndex: 0, name: "X-Title"));
            Assert.AreEqual(expected: "typesafe/jev-1.14",
                actual: (string)JObject.Parse(json: transport.Requests[index: 0].JsonBody)[propertyName: "model"]);
        }

        [Test]
        public async Task AlphaRoute_PostsToTheAlphaDecisionsEndpoint()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.OpenRouterRefusalResponse);
            OpenRouterDecisionClient client = new(endpoint: Endpoint(), transport: transport, secrets: null,
                options: new OpenRouterDecisionOptions { Route = OpenRouterDecisionRoute.AlphaDecisions });

            await client.DecideAsync(request: TeamRequest());

            Assert.AreEqual(expected: "https://openrouter.ai/api/alpha/decisions",
                actual: transport.Requests[index: 0].Url);
        }

        [Test]
        public async Task Options_AddSessionUserAndProvider()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.OpenRouterRefusalResponse);
            OpenRouterDecisionClient client = new(endpoint: Endpoint(), transport: transport, secrets: null,
                options: new OpenRouterDecisionOptions
                {
                    SessionId = "match-7", User = "player-1", ProviderJson = "{\"order\":[\"TypeSafe\"]}"
                });

            await client.DecideAsync(request: TeamRequest());

            JObject body = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            Assert.AreEqual(expected: "match-7", actual: (string)body[propertyName: "session_id"]);
            Assert.AreEqual(expected: "player-1", actual: (string)body[propertyName: "user"]);
            Assert.AreEqual(expected: "TypeSafe", actual: (string)body[propertyName: "provider"][key: "order"][key: 0]);
        }

        [Test]
        public async Task NoOptions_SendNoExtras()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.OpenRouterRefusalResponse);
            OpenRouterDecisionClient client = new(endpoint: Endpoint(), transport: transport);

            await client.DecideAsync(request: TeamRequest());

            JObject body = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            Assert.IsNull(anObject: body[propertyName: "session_id"]);
            Assert.IsNull(anObject: body[propertyName: "user"]);
            Assert.IsNull(anObject: body[propertyName: "provider"]);
        }

        [Test]
        public async Task InvalidProviderJson_IsRefusedBeforeSending()
        {
            RecordingTransport transport = new();
            OpenRouterDecisionClient client = new(endpoint: Endpoint(), transport: transport, secrets: null,
                options: new OpenRouterDecisionOptions { ProviderJson = "[1]" });

            DecisionResult result = await client.DecideAsync(request: TeamRequest());

            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: result.ErrorCode);
            Assert.AreEqual(expected: 0, actual: transport.Requests.Count);
        }

        [Test]
        public async Task Refusal_IsReported_PerQuestion()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.OpenRouterRefusalResponse);
            OpenRouterDecisionClient client = new(endpoint: Endpoint(), transport: transport);

            DecisionResult result = await client.DecideAsync(request: TeamRequest());

            Assert.AreEqual(expected: "payments", actual: result.Find(questionId: "team").ChosenOptionId);
            Assert.IsTrue(condition: result.Find(questionId: "unsafe").Refused);
            Assert.AreEqual(expected: "typesafe/jev-1.13-20260917", actual: result.Model);
        }

        [Test]
        public async Task InsufficientCredits_IsPaymentRequired()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 402, body: DecisionFixtures.OpenRouterCredits402);
            OpenRouterDecisionClient client = new(endpoint: Endpoint(), transport: transport);

            DecisionResult result = await client.DecideAsync(request: TeamRequest());

            Assert.AreEqual(expected: LlmErrorCode.PaymentRequired, actual: result.ErrorCode);
            Assert.AreEqual(expected: OpenRouterDecisionClient.BackendName, actual: result.Backend);
        }
    }
}
#endif
