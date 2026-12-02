using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// The capability check: parsing <c>output_modalities</c> and <c>supported_parameters</c> from a model list,
    /// the probe over the GET seam, and the router refusing what the list refutes.
    /// </summary>
    [TestFixture]
    public sealed class DecisionCapabilityEditModeTests
    {
        [Test]
        public void LlamaCppModelList_AdvertisesDecisions()
        {
            IReadOnlyList<DecisionModelInfo>
                models = DecisionModelListWire.Parse(json: DecisionFixtures.LlamaCppModels);

            Assert.AreEqual(expected: 1, actual: models.Count);
            Assert.AreEqual(expected: "d1-2B-Q4_K_M.gguf", actual: models[index: 0].Id);
            Assert.IsTrue(condition: models[index: 0].AdvertisesDecisions);
            Assert.IsFalse(condition: models[index: 0].SupportedParametersListed);
        }

        [Test]
        public void TextModel_DoesNotAdvertiseDecisions()
        {
            Assert.IsFalse(condition: DecisionModelListWire.Parse(json: DecisionFixtures.LlamaCppTextModels)[index: 0]
                .AdvertisesDecisions);
        }

        [Test]
        public void OpenRouterModelList_ListsDecisionsAndLogprobs()
        {
            IReadOnlyList<DecisionModelInfo> models =
                DecisionModelListWire.Parse(json: DecisionFixtures.OpenRouterModels);

            Assert.IsTrue(condition: DecisionModelListWire.Find(models: models, modelId: "typesafe/jev-1.14")
                .AdvertisesDecisions);
            Assert.IsTrue(condition: DecisionModelListWire.Find(models: models, modelId: "openai/gpt-4o-mini")
                .AdvertisesLogprobs);
            Assert.IsFalse(condition: DecisionModelListWire.Find(models: models, modelId: "some/chat")
                .AdvertisesLogprobs);
            Assert.IsTrue(condition: DecisionModelListWire.Find(models: models, modelId: "some/chat")
                .SupportedParametersListed);
        }

        [Test]
        public void TopLevelOutputModalities_AndBareArrays_AreRead()
        {
            IReadOnlyList<DecisionModelInfo> models = DecisionModelListWire.Parse(
                json: "[{\"id\":\"m\",\"output_modalities\":[\"Decisions\"]}]");

            Assert.IsTrue(condition: models[index: 0].AdvertisesDecisions);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "<html>proxy error</html>")]
        [TestCase(arg: "{\"data\":{}}")]
        public void MalformedModelList_IsEmpty(string body)
        {
            Assert.AreEqual(expected: 0, actual: DecisionModelListWire.Parse(json: body).Count);
        }

        [Test]
        public void Find_SingleModelServer_AnswersForAnyId_ButNotAmongMany()
        {
            IReadOnlyList<DecisionModelInfo>
                single = DecisionModelListWire.Parse(json: DecisionFixtures.LlamaCppModels);
            IReadOnlyList<DecisionModelInfo>
                many = DecisionModelListWire.Parse(json: DecisionFixtures.OpenRouterModels);

            Assert.IsNotNull(anObject: DecisionModelListWire.Find(models: single, modelId: "d1-2B"));
            Assert.IsNull(anObject: DecisionModelListWire.Find(models: many, modelId: "unknown/model"));
        }

        [Test]
        public async Task Probe_ReadsTheModelList_WithTheResolvedKey()
        {
            FakeHttpGet http = new(status: 200, body: DecisionFixtures.OpenRouterModels);
            ModelListDecisionCapabilityProbe probe = new(http: http,
                secrets: new FixedSecretProvider(reference: "OR", secret: "or-key"));

            DecisionCapabilityReport report = await probe.ProbeAsync(
                endpoint: DecisionFixtures.Endpoint(id: "or", protocol: LlmDecisionProtocol.OpenRouter,
                    baseUrl: "https://openrouter.ai/api/v1",
                    model: "typesafe/jev-1.14", secretReference: "OR"), cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: "https://openrouter.ai/api/v1/models", actual: http.Urls[index: 0]);
            Assert.AreEqual(expected: "Bearer or-key", actual: http.Authorization[index: 0]);
            Assert.IsTrue(condition: report.Reachable);
            Assert.IsTrue(condition: report.ModelListed);
            Assert.IsTrue(condition: report.AdvertisesDecisions);
            Assert.IsFalse(condition: report.Refutes(protocol: LlmDecisionProtocol.OpenRouter));
            Assert.IsTrue(condition: report.Refutes(protocol: LlmDecisionProtocol.ChatLogprobs),
                message: "OpenRouter lists supported parameters and jev's do not include logprobs");
        }

        [Test]
        public void Report_ChatModelWithoutParameterList_IsNotRefutedForLogprobs()
        {
            DecisionCapabilityReport report = new()
            {
                Reachable = true, ModelListed = true, SupportedParametersListed = false
            };

            Assert.IsFalse(condition: report.Refutes(protocol: LlmDecisionProtocol.ChatLogprobs),
                message: "llama.cpp does not list parameters");
            Assert.IsTrue(condition: report.Refutes(protocol: LlmDecisionProtocol.SystemOne));
        }

        [Test]
        public async Task Probe_HttpError_IsUnreachable_AndRefutesNothing()
        {
            ModelListDecisionCapabilityProbe probe = new(http: new FakeHttpGet(status: 404, body: "not found"));

            DecisionCapabilityReport report = await probe.ProbeAsync(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: report.Reachable);
            Assert.AreEqual(expected: 404, actual: report.StatusCode);
            Assert.IsFalse(condition: report.Refutes(protocol: LlmDecisionProtocol.SystemOne));
        }

        [Test]
        public async Task Probe_SocketFailure_IsReported_NotThrown()
        {
            ModelListDecisionCapabilityProbe probe = new(http: new FakeHttpGet(status: 0, body: "")
                { Throw = new InvalidOperationException(message: "refused") });

            DecisionCapabilityReport report = await probe.ProbeAsync(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: report.Reachable);
            StringAssert.Contains(expected: "InvalidOperationException", actual: report.Error);
        }

        [Test]
        public async Task Probe_SilentServer_TimesOutOnTheClock()
        {
            ManualDecisionClock clock = new();
            FakeHttpGet http = new(status: 200, body: "") { Hold = true };
            ModelListDecisionCapabilityProbe probe = new(http: http, secrets: null, clock: clock);

            Task<DecisionCapabilityReport> pending = probe.ProbeAsync(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                cancellationToken: CancellationToken.None);
            clock.Advance(seconds: ModelListDecisionCapabilityProbe.DefaultTimeoutSeconds);
            DecisionCapabilityReport report = await pending;

            Assert.IsFalse(condition: report.Reachable);
            StringAssert.Contains(expected: "did not answer", actual: report.Error);
            Assert.IsTrue(condition: http.Tokens[index: 0].IsCancellationRequested);
        }

        [Test]
        public async Task Router_ProbeOfATextModel_RefusesTheSystemOneRoute()
        {
            DecisionRouter router = new(table: DecisionRouteTable.AllTo(endpointId: "local"),
                endpoints: new StaticDecisionEndpointSource(endpoints: new[]
                {
                    DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne)
                }));

            DecisionCapabilityReport report = await router.ProbeAsync(
                probe: new ModelListDecisionCapabilityProbe(http: new FakeHttpGet(status: 200,
                    body: DecisionFixtures.LlamaCppTextModels)),
                endpointId: "local");

            Assert.IsFalse(condition: report.AdvertisesDecisions);
            Assert.AreEqual(expected: DecisionErrorReasons.CapabilityNotAdvertised,
                actual: router.Resolve(consumerId: "x").Reason);
        }

        [Test]
        public async Task Router_ProbeOfADecisionModel_KeepsTheRoute()
        {
            DecisionRouter router = new(table: DecisionRouteTable.AllTo(endpointId: "local"),
                endpoints: new StaticDecisionEndpointSource(endpoints: new[]
                {
                    DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne)
                }));

            await router.ProbeAsync(probe: new ModelListDecisionCapabilityProbe(
                http: new FakeHttpGet(status: 200, body: DecisionFixtures.LlamaCppModels)), endpointId: "local");

            Assert.IsTrue(condition: router.Resolve(consumerId: "x").Ok);
        }

        private sealed class FakeHttpGet : IDecisionHttpGet
        {
            private readonly int _status;
            private readonly string _body;

            public FakeHttpGet(int status, string body)
            {
                _status = status;
                _body = body;
            }

            public bool Hold { get; set; }

            public Exception Throw { get; set; }

            public List<string> Urls { get; } = new();

            public List<string> Authorization { get; } = new();

            public List<CancellationToken> Tokens { get; } = new();

            public Task<DecisionHttpResponse> GetAsync(string url, IReadOnlyList<KeyValuePair<string, string>> headers,
                int timeoutSeconds, CancellationToken cancellationToken)
            {
                Urls.Add(item: url);
                Tokens.Add(item: cancellationToken);
                string auth = null;
                foreach (KeyValuePair<string, string> header in headers)
                    if (header.Key == "Authorization")
                        auth = header.Value;

                Authorization.Add(item: auth);
                if (Throw != null) throw Throw;

                if (Hold)
                {
                    TaskCompletionSource<DecisionHttpResponse> never = new();
                    cancellationToken.Register(() => never.TrySetCanceled(cancellationToken: cancellationToken));
                    return never.Task;
                }

                return Task.FromResult(result: new DecisionHttpResponse { StatusCode = _status, BodyText = _body });
            }
        }
    }
}
