#if COREAI_LLM
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Decisions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// The System One HTTP backend over a recording transport: what it posts, how it treats secrets, and how every
    /// failure becomes a typed result.
    /// </summary>
    [TestFixture]
    public sealed class SystemOneHttpDecisionClientEditModeTests
    {
        [Test]
        public async Task Decide_PostsTheRequestToSystemOne_AndParsesACalibratedResult()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.TypeSafeResponse);
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                transport: transport);
            DecisionRequest request = DecisionFixtures.NpcRequest();
            request.ConsumerId = "npc-brain";

            DecisionResult result = await client.DecideAsync(request: request);

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.IsTrue(condition: result.Calibrated);
            Assert.AreEqual(expected: SystemOneHttpDecisionClient.BackendName, actual: result.Backend);
            Assert.AreEqual(expected: 1, actual: transport.Requests.Count);
            Assert.AreEqual(expected: "http://127.0.0.1:8080/v1/systemone", actual: transport.Requests[index: 0].Url);
            Assert.IsFalse(condition: transport.Requests[index: 0].AcceptEventStream,
                message: "decisions never stream");
            JObject body = JObject.Parse(json: transport.Requests[index: 0].JsonBody);
            Assert.AreEqual(expected: "d1-2B", actual: (string)body[propertyName: "model"]);
            Assert.AreEqual(expected: 3, actual: ((JObject)body[propertyName: "questions"]).Count,
                message: "all questions travel in one request");
            Assert.AreEqual(expected: "local", actual: result.Usage.RoutingProfileId);
            Assert.AreEqual(expected: "npc-brain", actual: result.Usage.RoleId);
        }

        [Test]
        public async Task SecretReference_IsResolvedPerCall_AndSentAsBearer()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.TypeSafeResponse);
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "ts", protocol: LlmDecisionProtocol.SystemOne,
                    baseUrl: "https://api.typesafe.ai/v1", model: "jev",
                    secretReference: "TYPESAFE_KEY"),
                transport: transport,
                secrets: new FixedSecretProvider(reference: "TYPESAFE_KEY", secret: "ts-secret-123"));

            await client.DecideAsync(request: DecisionFixtures.NpcRequest());

            Assert.AreEqual(expected: "Bearer ts-secret-123",
                actual: transport.Header(requestIndex: 0, name: "Authorization"));
            StringAssert.DoesNotContain(expected: "ts-secret-123", actual: transport.Requests[index: 0].JsonBody);
        }

        [Test]
        public async Task NoSecretReference_SendsNoAuthorization()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.TypeSafeResponse);
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                transport: transport,
                secrets: new FixedSecretProvider(reference: "OTHER", secret: "x-secret"));

            await client.DecideAsync(request: DecisionFixtures.NpcRequest());

            Assert.IsNull(anObject: transport.Header(requestIndex: 0, name: "Authorization"));
        }

        [Test]
        public async Task InvalidRequest_IsNeverSent()
        {
            RecordingTransport transport = new();
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                transport: transport);
            DecisionRequest request = new(state: "s", DecisionQuestion.Choice(id: "q", instructions: "pick",
                options: DecisionRequestValidationEditModeTests.Options(count: 256)));

            DecisionResult result = await client.DecideAsync(request: request);

            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.TooManyOptions, actual: result.ErrorReason);
            Assert.AreEqual(expected: 0, actual: transport.Requests.Count);
        }

        [Test]
        public async Task Http501_IsNotADecisionModel_AndTheSecretStaysOut()
        {
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 501, body: DecisionFixtures.LlamaCppNotDecision501);
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne,
                    secretReference: "K"), transport: transport,
                secrets: new FixedSecretProvider(reference: "K", secret: "local-secret-42"));

            DecisionResult result = await client.DecideAsync(request: DecisionFixtures.NpcRequest());

            Assert.AreEqual(expected: LlmErrorCode.PermanentProviderError, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.NotADecisionModel, actual: result.ErrorReason);
            StringAssert.DoesNotContain(expected: "local-secret-42", actual: result.Error);
        }

        [Test]
        public async Task TransportException_IsBackendUnavailable()
        {
            RecordingTransport transport = new() { Throw = new HttpRequestException(message: "connection refused") };
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                transport: transport);

            DecisionResult result = await client.DecideAsync(request: DecisionFixtures.NpcRequest());

            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: result.ErrorCode);
            Assert.AreEqual(expected: DecisionErrorReasons.TransportFailed, actual: result.ErrorReason);
        }

        [Test]
        public async Task TransportTimeout_IsATimeout_NotACancellation()
        {
            RecordingTransport transport = new() { Throw = new TaskCanceledException(message: "transport deadline") };
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                transport: transport);

            DecisionResult result = await client.DecideAsync(request: DecisionFixtures.NpcRequest());

            Assert.AreEqual(expected: LlmErrorCode.Timeout, actual: result.ErrorCode);
        }

        [Test]
        public async Task CallerCancellation_Surfaces_AsOperationCanceled()
        {
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();
            RecordingTransport transport =
                new RecordingTransport().Enqueue(status: 200, body: DecisionFixtures.TypeSafeResponse);
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                transport: transport);

            await DecisionAsserts.AwaitThrows<OperationCanceledException>(() =>
                client.DecideAsync(request: DecisionFixtures.NpcRequest(), cancellationToken: cancellation.Token));
            Assert.AreEqual(expected: 0, actual: transport.Requests.Count);
        }

        [Test]
        public async Task CallerCancellation_DuringTheTransport_IsRethrown_NotMappedToATimeout()
        {
            using CancellationTokenSource cancellation = new();
            RecordingTransport transport = new()
            {
                OnPost = () =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(token: cancellation.Token);
                }
            };
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                transport: transport);

            await DecisionAsserts.AwaitThrows<OperationCanceledException>(() =>
                client.DecideAsync(request: DecisionFixtures.NpcRequest(), cancellationToken: cancellation.Token));
            Assert.AreEqual(expected: 1, actual: transport.Requests.Count);
        }

        [Test]
        public async Task TypeSafeDialect_WithImages_SendsTheOptInHeader()
        {
            RecordingTransport transport = new RecordingTransport().Enqueue(status: 200,
                body: "{\"answers\":{\"q\":{\"type\":\"noul\",\"noul\":0.9}}}");
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "ts", protocol: LlmDecisionProtocol.SystemOne,
                    baseUrl: "https://api.typesafe.ai/v1"),
                transport: transport);

            await client.DecideAsync(request: new DecisionRequest(state: "s",
                questions: new[] { DecisionQuestion.YesNo(id: "q", instructions: "a") },
                images: new[] { AiAttachment.Image(data: new byte[] { 1 }, mediaType: "image/png") }));

            Assert.AreEqual(expected: "true",
                actual: transport.Header(requestIndex: 0, name: SystemOneWire.ImageOptInHeader));
            Assert.IsNotNull(
                anObject: JObject.Parse(json: transport.Requests[index: 0].JsonBody)[propertyName: "assets"]);
        }

        [Test]
        public async Task LlamaCppDialect_WithImages_SendsNoOptInHeader()
        {
            RecordingTransport transport = new RecordingTransport().Enqueue(status: 200,
                body: "{\"answers\":{\"q\":{\"type\":\"noul\",\"noul\":0.9}}}");
            SystemOneHttpDecisionClient client = new(
                endpoint: DecisionFixtures.Endpoint(id: "local", protocol: LlmDecisionProtocol.SystemOne),
                transport: transport);

            await client.DecideAsync(request: new DecisionRequest(state: "s",
                questions: new[] { DecisionQuestion.YesNo(id: "q", instructions: "a") },
                images: new[] { AiAttachment.Image(data: new byte[] { 1 }, mediaType: "image/png") }));

            Assert.IsNull(anObject: transport.Header(requestIndex: 0, name: SystemOneWire.ImageOptInHeader));
            Assert.IsNotNull(
                anObject: JObject.Parse(json: transport.Requests[index: 0].JsonBody)[propertyName: "files"]);
        }
    }
}
#endif
