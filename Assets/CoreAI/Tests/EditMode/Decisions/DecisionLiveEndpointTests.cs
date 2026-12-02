#if COREAI_LLM
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// Talks to a real decision endpoint. Explicit: never part of a suite run; it is skipped unless
    /// <c>COREAI_DECISIONS_BASE_URL</c> is set. Variables: <c>COREAI_DECISIONS_BASE_URL</c> (for example
    /// <c>http://127.0.0.1:8080/v1</c>), <c>COREAI_DECISIONS_MODEL</c> (optional for llama-server),
    /// <c>COREAI_DECISIONS_PROTOCOL</c> (<c>SystemOne</c> default, <c>OpenRouter</c> or <c>ChatLogprobs</c>) and
    /// <c>COREAI_DECISIONS_SECRET_REF</c>, the NAME of the environment variable that holds the key, resolved through
    /// the secret-reference path like every endpoint.
    /// </summary>
    [TestFixture]
    [Explicit(reason: "Needs a live decision endpoint; see the class summary.")]
    [Category(name: "LiveDecisions")]
    public sealed class DecisionLiveEndpointTests
    {
        private const double Tolerance = 1e-6;

        [Test]
        public async Task LiveEndpoint_AnswersTheFixtureSet_WithNormalisedProbabilities()
        {
            LlmEndpointDescriptor endpoint = EndpointFromEnvironment();
            IDecisionClient client = new DecisionClientFactory(transport: new HttpClientOpenAiTransport(),
                secrets: new EnvironmentDecisionSecretProvider()).Create(endpoint: endpoint);
            DecisionRequest request = DecisionFixtures.NpcRequest();
            using CancellationTokenSource cancellation = new();

            Stopwatch watch = Stopwatch.StartNew();
            DecisionResult result = await client.DecideAsync(request: request, cancellationToken: cancellation.Token);
            watch.Stop();

            TestContext.WriteLine(
                value: $"backend={result.Backend} model={result.Model} latency={watch.ElapsedMilliseconds} ms " +
                       $"calibrated={result.Calibrated} usage={result.Usage.PromptTokens}/{result.Usage.CompletionTokens}");
            Assert.IsTrue(condition: result.Ok, message: $"{result.ErrorCode}/{result.ErrorReason}: {result.Error}");
            foreach (DecisionAnswer answer in result.Answers)
            {
                double sum = 0d;
                foreach (double p in answer.Probabilities) sum += p;

                TestContext.WriteLine(
                    value: $"{answer.QuestionId}: {answer.ChosenOptionId} confidence={answer.Confidence:0.000}");
                Assert.AreEqual(expected: 1d, actual: sum, delta: Tolerance, message: answer.QuestionId);
                Assert.That(actual: answer.Confidence, expression: Is.InRange(from: 0d, to: 1d));
                Assert.GreaterOrEqual(arg1: answer.ChosenIndex, arg2: 0, message: answer.QuestionId + " was refused");
            }

            Assert.AreEqual(expected: endpoint.DecisionProtocol != LlmDecisionProtocol.ChatLogprobs,
                actual: result.Calibrated);
        }

        [Test]
        public async Task LiveEndpoint_ModelList_AdvertisesTheProtocol()
        {
            LlmEndpointDescriptor endpoint = EndpointFromEnvironment();
            using HttpClientDecisionHttpGet http = new();
            ModelListDecisionCapabilityProbe probe = new(http: http, secrets: new EnvironmentDecisionSecretProvider());

            DecisionCapabilityReport report =
                await probe.ProbeAsync(endpoint: endpoint, cancellationToken: CancellationToken.None);

            TestContext.WriteLine(
                value: $"reachable={report.Reachable} status={report.StatusCode} listed={report.ModelListed} " +
                       $"decisions={report.AdvertisesDecisions} logprobs={report.AdvertisesLogprobs} {report.Error}");
            Assert.IsTrue(condition: report.Reachable, message: report.Error);
            Assert.IsFalse(condition: report.Refutes(protocol: endpoint.DecisionProtocol), message: report.Error);
        }

        private static LlmEndpointDescriptor EndpointFromEnvironment()
        {
            string baseUrl = Environment.GetEnvironmentVariable(variable: "COREAI_DECISIONS_BASE_URL") ?? "";
            if (baseUrl.Trim().Length == 0) Assert.Ignore(message: "COREAI_DECISIONS_BASE_URL is not set.");

            string protocolText = Environment.GetEnvironmentVariable(variable: "COREAI_DECISIONS_PROTOCOL") ?? "";
            LlmDecisionProtocol protocol =
                Enum.TryParse(value: protocolText.Trim(), ignoreCase: true, result: out LlmDecisionProtocol parsed) &&
                parsed != LlmDecisionProtocol.None
                    ? parsed
                    : LlmDecisionProtocol.SystemOne;
            return new LlmEndpointDescriptor
            {
                EndpointId = "live",
                Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = baseUrl.Trim(),
                Model = (Environment.GetEnvironmentVariable(variable: "COREAI_DECISIONS_MODEL") ?? "").Trim(),
                SecretReference = (Environment.GetEnvironmentVariable(variable: "COREAI_DECISIONS_SECRET_REF") ?? "")
                    .Trim(),
                DecisionProtocol = protocol,
                RequestTimeoutSeconds = 60
            };
        }
    }
}
#endif
