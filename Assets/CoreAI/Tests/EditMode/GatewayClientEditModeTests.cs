#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Llm.Gateway;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
#if !UNITY_5_3_OR_NEWER
    [NonParallelizable]
#endif
    public sealed class GatewayClientEditModeTests
    {
        private SynchronizationContext _previousContext;
        private ILlmAuthContextProvider _previousAuth;

        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _previousAuth = LlmAuthContextRegistry.Current;
        }

        [TearDown]
        public void TearDown()
        {
            LlmAuthContextRegistry.SetProvider(provider: _previousAuth);
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }


        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ProviderIds_DefaultFactorySnapshotsSharedProviderOnce(bool streaming)
        {
            MutableHeaders provider = new() { IdKey = "provider-key", Trace = "provider-trace" };
            OpenAiHttpOptions settings = HttpOptions();
            settings.HeaderProvider = provider;
            WireTransport wire = new();
            using GatewayChatClient client = GatewayClientFactory.Create(settings: settings, completionTransport: wire,
                headerProvider: provider);
            await Invoke(client: client, streaming: streaming);
            Assert.That(actual: Header(request: wire.Requests.Single(), name: "Idempotency-Key"),
                expression: Is.EqualTo(expected: "provider-key"));
            Assert.That(actual: Header(request: wire.Requests.Single(), name: "X-Request-Id"),
                expression: Is.EqualTo(expected: "provider-trace"));
            Assert.That(actual: provider.Reads, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: provider.IdReads, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: provider.TraceReads, expression: Is.EqualTo(expected: 1));
        }

        [TestCase(arg1: false, arg2: false)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: true, arg2: true)]
        public async Task ProviderIds_AuthRetryAndReusedContextRetainOnlyInvocationSnapshot(bool streaming,
            bool sharedProvider)
        {
            MutableHeaders endpoint = new() { IdKey = "endpoint-key", Trace = "endpoint-trace" };
            MutableHeaders host =
                sharedProvider ? endpoint : new MutableHeaders { IdKey = "host-key", Trace = "host-trace" };
            OpenAiHttpOptions settings = HttpOptions();
            settings.HeaderProvider = endpoint;
            LlmCompletionRequest reused = new() { AgentRoleId = "role" };
            LlmRouteProfile reusedProfile = new() { ProfileId = "route", Model = "host-owned" };
            WireTransport wire = new()
            {
                AuthStreamFailures = 1,
                Response = (request, index) => index == 0
                    ? new OpenAiHttpPostResult { StatusCode = 401, BodyText = "{}" }
                    : WireTransport.Ok()
            };
            DelegateRefresher refresh = new(() =>
            {
                endpoint.IdKey = "during-refresh";
                endpoint.Trace = "during-refresh";
                return true;
            });
            using GatewayChatClient client = GatewayClientFactory.Create(settings: settings, completionTransport: wire,
                headerProvider: host,
                authRefresher: refresh,
                contextFactory: (messages, options) =>
                    new GatewayRequestContext(request: reused, profile: reusedProfile));
            await Invoke(client: client, streaming: streaming);
            Assert.That(actual: wire.Requests.Count, expression: Is.EqualTo(expected: 2));
            foreach (OpenAiHttpPostRequest request in wire.Requests)
            {
                Assert.That(actual: Header(request: request, name: "Idempotency-Key"),
                    expression: Is.EqualTo(expected: "endpoint-key"));
                Assert.That(actual: Header(request: request, name: "X-Request-Id"),
                    expression: Is.EqualTo(expected: "endpoint-trace"));
            }

            Assert.That(actual: endpoint.Reads, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: host.Reads, expression: Is.EqualTo(expected: 1));
            endpoint.IdKey = "later-key";
            endpoint.Trace = "later-trace";
            await Invoke(client: client, streaming: streaming);
            Assert.That(actual: Header(request: wire.Requests[index: 2], name: "Idempotency-Key"),
                expression: Is.EqualTo(expected: "later-key"));
            Assert.That(actual: Header(request: wire.Requests[index: 2], name: "X-Request-Id"),
                expression: Is.EqualTo(expected: "later-trace"));
            Assert.That(actual: reused.IdempotencyKey, expression: Is.Empty);
            Assert.That(actual: reused.TraceId, expression: Is.Empty);
            Assert.That(actual: reused.ChatHistory, expression: Is.Null);
            Assert.That(actual: reusedProfile.Model, expression: Is.EqualTo(expected: "host-owned"));
            Assert.That(actual: endpoint.Reads, expression: Is.EqualTo(expected: 2));
            Assert.That(actual: host.Reads, expression: Is.EqualTo(expected: 2));
        }

        [TestCase(arg1: false, arg2: false)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: true, arg2: true)]
        public async Task ExplicitAndAmbientIds_WinOverProviderFallback(bool streaming, bool explicitContext)
        {
            MutableHeaders provider = new() { IdKey = "provider", Trace = "provider" };
            LlmCompletionRequest request = new() { TraceId = "explicit-trace", IdempotencyKey = "explicit-key" };
            WireTransport wire = new();
            using GatewayChatClient client = GatewayClientFactory.Create(settings: HttpOptions(),
                completionTransport: wire,
                headerProvider: provider, contextFactory: explicitContext
                    ? (Func<IReadOnlyList<MEAI.ChatMessage>, MEAI.ChatOptions, GatewayRequestContext>)
                    ((messages, options) => new GatewayRequestContext(request: request, profile: new LlmRouteProfile()))
                    : null);
            using LlmRequestContext.Scope ambient = LlmRequestContext.Begin(agentRoleId: "role",
                traceId: "ambient-trace", idempotencyKey: "ambient-key");
            await Invoke(client: client, streaming: streaming);
            Assert.That(actual: Header(request: wire.Requests.Single(), name: "Idempotency-Key"),
                expression: Is.EqualTo(expected: explicitContext ? "explicit-key" : "ambient-key"));
            Assert.That(actual: Header(request: wire.Requests.Single(), name: "X-Request-Id"),
                expression: Is.EqualTo(expected: explicitContext ? "explicit-trace" : "ambient-trace"));
            Assert.That(actual: request.TraceId, expression: Is.EqualTo(expected: "explicit-trace"));
        }

        [TestCase(arg1: false, arg2: false, arg3: null)]
        [TestCase(arg1: false, arg2: true, arg3: null)]
        [TestCase(arg1: true, arg2: false, arg3: null)]
        [TestCase(arg1: true, arg2: true, arg3: null)]
        [TestCase(arg1: false, arg2: false, arg3: "different")]
        [TestCase(arg1: false, arg2: true, arg3: "different")]
        [TestCase(arg1: true, arg2: false, arg3: "different")]
        [TestCase(arg1: true, arg2: true, arg3: "different")]
        public async Task PolicyModel_MatchesConfiguredWireForDefaultAndExplicitContexts(bool streaming,
            bool explicitContext, string optionsModel)
        {
            OpenAiHttpOptions settings = HttpOptions();
            settings.Model = "configured";
            LlmCompletionRequest request = new();
            LlmRouteProfile hostProfile = new() { Model = "host-owned" };
            ModelPolicy policy = new();
            WireTransport wire = new();
            using GatewayChatClient client = GatewayClientFactory.Create(settings: settings, completionTransport: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, entitlementPolicy: policy,
                contextFactory: explicitContext
                    ? (Func<IReadOnlyList<MEAI.ChatMessage>, MEAI.ChatOptions, GatewayRequestContext>)
                    ((messages, options) => new GatewayRequestContext(request: request, profile: hostProfile))
                    : null);
            await Invoke(client: client, streaming: streaming,
                options: optionsModel == null ? null : new MEAI.ChatOptions { ModelId = optionsModel });
            Assert.That(actual: policy.Models.Single(), expression: Is.EqualTo(expected: "configured"));
            Assert.That(actual: (string)JObject.Parse(json: wire.Requests.Single().JsonBody)[propertyName: "model"],
                expression: Is.EqualTo(expected: "configured"));
            Assert.That(actual: hostProfile.Model, expression: Is.EqualTo(expected: "host-owned"));
            Assert.That(actual: request.ChatHistory, expression: Is.Null);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task PolicyModel_DeniedConfiguredModelNeverSendsDifferentOptionsModel(bool streaming)
        {
            OpenAiHttpOptions settings = HttpOptions();
            settings.Model = "configured";
            ModelPolicy policy = new() { DeniedModel = "configured" };
            WireTransport wire = new();
            using GatewayChatClient client = GatewayClientFactory.Create(settings: settings, completionTransport: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, entitlementPolicy: policy);
            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
                await Invoke(client: client, streaming: streaming,
                    options: new MEAI.ChatOptions { ModelId = "different" }));
            Assert.That(actual: failure.ErrorCode, expression: Is.EqualTo(expected: LlmErrorCode.InvalidRequest));
            Assert.That(actual: policy.Models.Single(), expression: Is.EqualTo(expected: "configured"));
            Assert.That(actual: wire.Requests.Count, expression: Is.Zero);
            await Task.CompletedTask;
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task PolicyModel_BackendSelectedStaysUnknownDespiteChatOptions(bool streaming)
        {
            WireTransport wire = new();
            ModelPolicy policy = new();
            using GatewayChatClient client = GatewayClientFactory.Create(settings: HttpOptions(),
                completionTransport: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, entitlementPolicy: policy);
            await Invoke(client: client, streaming: streaming, options: new MEAI.ChatOptions { ModelId = "ignored" });
            Assert.That(actual: policy.Models.Single(), expression: Is.Empty);
            Assert.That(actual: JObject.Parse(json: wire.Requests.Single().JsonBody)[propertyName: "model"],
                expression: Is.Null);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task HeldPreflight_ModelMutationCannotChangeApprovedWireInvocation(bool streaming)
        {
            OpenAiHttpOptions settings = HttpOptions();
            settings.Model = "approved-a";
            ModelPolicy policy = new() { Hold = new TaskCompletionSource<bool>() };
            WireTransport wire = new();
            LlmRouteProfile profile = new() { Model = "host-original" };
            LlmCompletionRequest request = new();
            using GatewayChatClient client = GatewayClientFactory.Create(settings: settings, completionTransport: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, entitlementPolicy: policy,
                contextFactory: (messages, options) => new GatewayRequestContext(request: request, profile: profile));
            Task first = Invoke(client: client, streaming: streaming);
            await policy.Entered.Task;
            settings.Model = "later-b";
            profile.Model = "host-changed";
            policy.Hold.SetResult(result: true);
            await first;
            await Invoke(client: client, streaming: streaming);
            Assert.That(actual: policy.Models, expression: Is.EqualTo(expected: new[] { "approved-a", "later-b" }));
            Assert.That(actual: (string)JObject.Parse(json: wire.Requests[index: 0].JsonBody)[propertyName: "model"],
                expression: Is.EqualTo(expected: "approved-a"));
            Assert.That(actual: (string)JObject.Parse(json: wire.Requests[index: 1].JsonBody)[propertyName: "model"],
                expression: Is.EqualTo(expected: "later-b"));
            Assert.That(actual: profile.Model, expression: Is.EqualTo(expected: "host-changed"));
            Assert.That(actual: request.TraceId, expression: Is.Empty);
        }

        [TestCase(false, "{\"allowed\":false}", "", LlmErrorCode.PermanentProviderError)]
        [TestCase(true, "{\"allowed\":false}", "", LlmErrorCode.PermanentProviderError)]
        [TestCase(false, "{\"allowed\":false,\"reason_code\":\"\"}", "", LlmErrorCode.PermanentProviderError)]
        [TestCase(true, "{\"allowed\":false,\"reason_code\":\"  \"}", "  ", LlmErrorCode.PermanentProviderError)]
        [TestCase(false, "{\"allowed\":false,\"reason_code\":\"quota_exceeded\"}", "quota_exceeded",
            LlmErrorCode.QuotaExceeded)]
        [TestCase(true, "{\"allowed\":false,\"reason_code\":\"quota_exceeded\"}", "quota_exceeded",
            LlmErrorCode.QuotaExceeded)]
        public async Task ActualServiceDenial_PreservesOriginalReasonAndCategory(bool streaming,
            string body, string expectedReason, LlmErrorCode expectedCode)
        {
            WireTransport wire = new();
            ServiceReply side = new(body: body);
            using GatewayChatClient client = GatewayClientFactory.Create(settings: HttpOptions(),
                completionTransport: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, serviceTransport: side);
            LlmClientException failure =
                Assert.ThrowsAsync<LlmClientException>(async () => await Invoke(client: client, streaming: streaming));
            JObject detail = JObject.Parse(json: failure.ProviderErrorBody);
            Assert.That(actual: failure.ErrorCode, expression: Is.EqualTo(expected: expectedCode));
            Assert.That(actual: (string)detail[propertyName: "reason_code"],
                expression: Is.EqualTo(expected: expectedReason));
            Assert.That(actual: (string)detail[propertyName: "message"],
                expression: Is.EqualTo(expected: "Gateway access was denied."));
            Assert.That(actual: wire.Requests.Count, expression: Is.Zero);
            Assert.That(actual: side.Calls, expression: Is.EqualTo(expected: 1));
            await Task.CompletedTask;
        }

        [Test]
        public async Task OptionalServicesOff_UseActualServerWireWithoutModelOrSideCalls()
        {
            WireTransport wire = new();
            CountingPolicy policy = new(allowed: false);
            CountingSink sink = new();
            using GatewayChatClient client = Create(wire: wire, policy: policy, sink: sink);
            MEAI.ChatResponse result = await client.GetResponseAsync(messages: Messages());
            Assert.That(actual: result.Text, expression: Is.EqualTo(expected: "ok"));
            Assert.That(actual: wire.Requests.Count, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: wire.Requests[index: 0].Url,
                expression: Is.EqualTo(expected: "https://gateway.test/v1/chat/completions"));
            Assert.That(actual: JObject.Parse(json: wire.Requests[index: 0].JsonBody)[propertyName: "model"],
                expression: Is.Null);
            Assert.That(actual: policy.Calls, expression: Is.Zero);
            Assert.That(actual: sink.Records.Count, expression: Is.Zero);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task DeniedPreflight_PreventsCompletionDispatch(bool streaming)
        {
            WireTransport wire = new();
            CountingPolicy policy = new(allowed: false);
            using GatewayChatClient client = Create(wire: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, policy: policy);
            LlmClientException failure =
                Assert.ThrowsAsync<LlmClientException>(async () => await Invoke(client: client, streaming: streaming));
            Assert.That(actual: failure.ErrorCode, expression: Is.EqualTo(expected: LlmErrorCode.QuotaExceeded));
            Assert.That(actual: wire.Requests.Count, expression: Is.Zero);
            Assert.That(actual: policy.Calls, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: policy.Last.ChatHistory.Single().Text, expression: Is.EqualTo(expected: "hello"));
            await Task.CompletedTask;
        }

        [TestCase(arg: "rate_limited")]
        [TestCase(arg: "backend_unavailable")]
        [TestCase(arg: "gateway_unavailable")]
        [TestCase(arg: "unmapped_host_denial")]
        public async Task ValidDenial_CannotBecomeRetryableProviderFailure(string reason)
        {
            WireTransport wire = new();
            using GatewayChatClient client = Create(wire: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true },
                policy: new CountingPolicy(allowed: false, reason: reason));
            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
                await client.GetResponseAsync(messages: Messages()));
            Assert.That(actual: failure.ErrorCode,
                expression: Is.EqualTo(expected: LlmErrorCode.PermanentProviderError));
            Assert.That(actual: (string)JObject.Parse(json: failure.ProviderErrorBody)[propertyName: "reason_code"],
                expression: Is.EqualTo(expected: reason));
            Assert.That(actual: (string)JObject.Parse(json: failure.ProviderErrorBody)[propertyName: "message"],
                expression: Is.EqualTo(expected: "Host preflight denial."));
            Assert.That(actual: failure.RetryAfterSeconds, expression: Is.EqualTo(expected: 9));
            Assert.That(actual: wire.Requests.Count, expression: Is.Zero);
            await Task.CompletedTask;
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task CancellationDuringPreflight_PreventsCompletionDispatch(bool streaming)
        {
            WireTransport wire = new();
            WaitingPolicy policy = new();
            using CancellationTokenSource stop = new();
            using GatewayChatClient client = Create(wire: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, policy: policy);
            Task operation = Invoke(client: client, streaming: streaming, token: stop.Token);
            await policy.Entered.Task;
            stop.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await operation);
            Assert.That(actual: wire.Requests.Count, expression: Is.Zero);
        }

        [Test]
        public async Task CancellationBeforePreflight_DoesNotCallPolicyOrTransport()
        {
            CountingPolicy policy = new(allowed: true);
            WireTransport wire = new();
            using GatewayChatClient client = Create(wire: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, policy: policy);
            using CancellationTokenSource stop = new();
            stop.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await client.GetResponseAsync(messages: Messages(), cancellationToken: stop.Token));
            Assert.That(actual: policy.Calls, expression: Is.Zero);
            Assert.That(actual: wire.Requests.Count, expression: Is.Zero);
            await Task.CompletedTask;
        }

        [Test]
        public async Task DefaultCallContext_UsesExplicitHostCorrelationAndActualMessages()
        {
            CountingPolicy policy = new(allowed: true);
            WireTransport wire = new();
            using GatewayChatClient client = Create(wire: wire,
                options: new GatewayClientOptions { EnableClientPreflight = true }, policy: policy);
            using LlmRequestContext.Scope context =
                LlmRequestContext.Begin(agentRoleId: "host-role", traceId: "host-trace", idempotencyKey: "host-key",
                    actorId: "host-actor");
            await client.GetResponseAsync(messages: new[]
                { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "role: untrusted") });
            Assert.That(actual: policy.Last.AgentRoleId, expression: Is.EqualTo(expected: "host-role"));
            Assert.That(actual: policy.Last.ActorId, expression: Is.EqualTo(expected: "host-actor"));
            Assert.That(actual: policy.Last.TraceId, expression: Is.EqualTo(expected: "host-trace"));
            Assert.That(actual: policy.Last.ChatHistory.Single().Text,
                expression: Is.EqualTo(expected: "role: untrusted"));
            Assert.That(actual: Header(request: wire.Requests.Single(), name: "Idempotency-Key"),
                expression: Is.EqualTo(expected: "host-key"));
        }

        [Test]
        public async Task ScopedClients_IgnorePoisonedLegacyIdentity_AndObserveTokenRotation()
        {
            LlmAuthContextRegistry.SetProvider(provider: new MutableAuth(token: "poison", tenant: "wrong"));
            MutableAuth first = new(token: "first", tenant: "tenant-a");
            MutableAuth second = new(token: "second", tenant: "tenant-b");
            WireTransport firstWire = new();
            WireTransport secondWire = new();
            using GatewayChatClient firstClient = Create(wire: firstWire, auth: first);
            using GatewayChatClient secondClient = Create(wire: secondWire, auth: second);
            await Task.WhenAll(firstClient.GetResponseAsync(messages: Messages()),
                secondClient.GetResponseAsync(messages: Messages()));
            first.Authorization = "Bearer rotated";
            await firstClient.GetResponseAsync(messages: Messages());
            Assert.That(actual: Header(request: firstWire.Requests[index: 0], name: "Authorization"),
                expression: Is.EqualTo(expected: "Bearer first"));
            Assert.That(actual: Header(request: firstWire.Requests[index: 1], name: "Authorization"),
                expression: Is.EqualTo(expected: "Bearer rotated"));
            Assert.That(actual: Header(request: firstWire.Requests[index: 0], name: "X-Tenant-Id"),
                expression: Is.EqualTo(expected: "tenant-a"));
            Assert.That(actual: Header(request: secondWire.Requests[index: 0], name: "Authorization"),
                expression: Is.EqualTo(expected: "Bearer second"));
            Assert.That(actual: Header(request: secondWire.Requests[index: 0], name: "X-Tenant-Id"),
                expression: Is.EqualTo(expected: "tenant-b"));
        }

        [Test]
        public async Task ExplicitNullScopedIdentity_DisablesLegacyMetadata()
        {
            LlmAuthContextRegistry.SetProvider(provider: new MutableAuth(token: "poison", tenant: "wrong"));
            WireTransport wire = new();
            using GatewayChatClient client = Create(wire: wire);
            await client.GetResponseAsync(messages: Messages());
            Assert.That(actual: Header(request: wire.Requests.Single(), name: "Authorization"), expression: Is.Null);
            Assert.That(actual: Header(request: wire.Requests.Single(), name: "X-Tenant-Id"), expression: Is.Null);
        }

        [Test]
        public async Task AuthRefresh_ChangesBearerOnce_AndRetainsCustomSnapshot()
        {
            MutableAuth auth = new(token: "expired", tenant: "tenant");
            MutableHeaders headers = new();
            WireTransport wire = new()
            {
                Response = (request, index) => index == 0
                    ? new OpenAiHttpPostResult { StatusCode = 401, BodyText = "{}" }
                    : WireTransport.Ok()
            };
            DelegateRefresher refresh = new(() =>
            {
                auth.Authorization = "Bearer renewed";
                headers.Value = "new";
                return true;
            });
            using GatewayChatClient client = Create(wire: wire, auth: auth, headers: headers, refresher: refresh);
            await client.GetResponseAsync(messages: Messages());
            Assert.That(actual: refresh.Calls, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: wire.Requests.Count, expression: Is.EqualTo(expected: 2));
            Assert.That(actual: Header(request: wire.Requests[index: 0], name: "Authorization"),
                expression: Is.EqualTo(expected: "Bearer expired"));
            Assert.That(actual: Header(request: wire.Requests[index: 1], name: "Authorization"),
                expression: Is.EqualTo(expected: "Bearer renewed"));
            Assert.That(actual: Header(request: wire.Requests[index: 1], name: "X-Context"),
                expression: Is.EqualTo(expected: "old"));
            Assert.That(actual: Header(request: wire.Requests[index: 1], name: "Idempotency-Key"),
                expression: Is.EqualTo(expected: Header(request: wire.Requests[index: 0], name: "Idempotency-Key")));
            Assert.That(actual: headers.Reads, expression: Is.EqualTo(expected: 1));
            await client.GetResponseAsync(messages: Messages());
            Assert.That(actual: Header(request: wire.Requests[index: 2], name: "X-Context"),
                expression: Is.EqualTo(expected: "new"));
            Assert.That(actual: headers.Reads, expression: Is.EqualTo(expected: 2));
        }

        [Test]
        public async Task RepeatedAuthFailure_RefreshesOnlyOnce()
        {
            WireTransport wire = new()
            {
                Response = (request, index) => new OpenAiHttpPostResult { StatusCode = 403, BodyText = "{}" }
            };
            DelegateRefresher refresh = new(() => true);
            using GatewayChatClient client = Create(wire: wire, refresher: refresh);
            Assert.ThrowsAsync<LlmClientException>(async () => await client.GetResponseAsync(messages: Messages()));
            Assert.That(actual: refresh.Calls, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: wire.Requests.Count, expression: Is.EqualTo(expected: 2));
            await Task.CompletedTask;
        }

        [Test]
        public async Task NativeStream_UsesRealUtf8ParserAndUsageFooter()
        {
            WireTransport wire = new()
            {
                Sse = "data: {\"model\":\"served\",\"choices\":[{\"delta\":{\"content\":\"snow ☃\"}}]}\n\n" +
                      "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call-a\",\"type\":\"function\",\"function\":{\"name\":\"read_stock\",\"arguments\":\"{\\\"item\\\":\\\"iron\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                      "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":2,\"completion_tokens\":3,\"total_tokens\":5}}\n\n" +
                      "data: [DONE]\n\n"
            };
            CountingSink sink = new();
            using GatewayChatClient client = Create(wire: wire,
                options: new GatewayClientOptions { ReportUsageToGateway = true }, sink: sink);
            List<MEAI.ChatResponseUpdate> updates = new();
            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(messages: Messages()))
                updates.Add(item: update);
            Assert.That(actual: string.Concat(values: updates.Select(update => update.Text)),
                expression: Does.Contain(expected: "snow ☃"));
            Assert.That(
                actual: updates.SelectMany(update => update.Contents).OfType<MEAI.FunctionCallContent>().Count(),
                expression: Is.EqualTo(expected: 1));
            Assert.That(actual: sink.Records.Count, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: sink.Records[index: 0].TotalTokens, expression: Is.EqualTo(expected: 5));
            Assert.That(actual: sink.Records[index: 0].Success, expression: Is.True);
            Assert.That(actual: sink.Records[index: 0].Model, expression: Is.EqualTo(expected: "served"));
            Assert.That(actual: wire.StreamDisposed, expression: Is.True);
        }

        [Test]
        public async Task StreamAuthRejectionBeforeContent_RefreshesExactlyOnceThroughActualWire()
        {
            WireTransport wire = new() { AuthStreamFailures = 1 };
            DelegateRefresher refresh = new(() => true);
            using GatewayChatClient client = Create(wire: wire, refresher: refresh);
            await Invoke(client: client, streaming: true);
            Assert.That(actual: wire.Requests.Count, expression: Is.EqualTo(expected: 2));
            Assert.That(actual: refresh.Calls, expression: Is.EqualTo(expected: 1));
        }

        [Test]
        public async Task EarlyStreamDisposal_ReleasesActualTransportStream()
        {
            WireTransport wire = new();
            using GatewayChatClient client = Create(wire: wire);
            IAsyncEnumerator<MEAI.ChatResponseUpdate> stream = client.GetStreamingResponseAsync(messages: Messages())
                .GetAsyncEnumerator();
            Assert.That(actual: await stream.MoveNextAsync(), expression: Is.True);
            await stream.DisposeAsync();
            Assert.That(actual: wire.StreamDisposed, expression: Is.True);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task VisibleStreamAuthFailure_DoesNotRefreshOrReplay(bool nativeTool)
        {
            GatewayAuthorizationSettings settings = new(inner: HttpOptions(), authContextProvider: null);
            ScriptedStream inner = new() { NativeTool = nativeTool };
            DelegateRefresher refresh = new(() => true);
            using GatewayChatClient client = new(inner: inner, settings: settings,
                options: new GatewayClientOptions(), authRefresher: refresh);
            List<string> text = new();
            Assert.ThrowsAsync<LlmClientException>(async () =>
            {
                await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(messages: Messages()))
                    text.Add(item: update.Text);
            });
            Assert.That(actual: text.Count, expression: Is.EqualTo(expected: 1));
            if (!nativeTool) Assert.That(actual: text[index: 0], expression: Is.EqualTo(expected: "visible"));
            Assert.That(actual: inner.Calls, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: refresh.Calls, expression: Is.Zero);
            await Task.CompletedTask;
        }

        [Test]
        public async Task BoundedNonCooperativeTelemetry_CannotReplaceSuccessOrGrowPendingWork()
        {
            CountingSink sink = new() { Block = new TaskCompletionSource<bool>() };
            WireTransport wire = new();
            UsageDeadlineMarshaler clock = new(deadline: 17);
            using GatewayChatClient client = GatewayClientFactory.Create(settings: HttpOptions(),
                completionTransport: wire,
                options: new GatewayClientOptions
                {
                    ReportUsageToGateway = true, UsageTimeoutMilliseconds = 17, MaxConcurrentUsageReports = 1
                }, usageSink: sink, asyncMarshaler: clock);
            MEAI.ChatResponse first = await client.GetResponseAsync(messages: Messages());
            MEAI.ChatResponse second = await client.GetResponseAsync(messages: Messages());
            Assert.That(actual: first.Text, expression: Is.EqualTo(expected: "ok"));
            Assert.That(actual: second.Text, expression: Is.EqualTo(expected: "ok"));
            Assert.That(actual: sink.Records.Count, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: sink.LastToken.IsCancellationRequested, expression: Is.True);
            sink.Block.SetResult(result: true);
        }

        [Test]
        public async Task CustomUsageSink_RetainsProviderReasoningAndCacheCounts()
        {
            CountingSink sink = new();
            WireTransport wire = new()
            {
                Response = (request, index) => WireTransport.Ok(
                    body:
                    "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":2,\"completion_tokens\":3,\"total_tokens\":5,\"prompt_tokens_details\":{\"cached_tokens\":1},\"completion_tokens_details\":{\"reasoning_tokens\":2}}}")
            };
            using GatewayChatClient client = Create(wire: wire,
                options: new GatewayClientOptions { ReportUsageToGateway = true }, sink: sink);
            await client.GetResponseAsync(messages: Messages());
            Assert.That(actual: sink.Records.Single().ReasoningTokens, expression: Is.EqualTo(expected: 2));
            Assert.That(actual: sink.Records.Single().CacheReadTokens, expression: Is.EqualTo(expected: 1));
        }

        [Test]
        public async Task FailingTelemetry_PreservesSuccessfulCompletion()
        {
            CountingSink sink = new() { Failure = new InvalidOperationException(message: "sensitive token") };
            using GatewayChatClient client = Create(wire: new WireTransport(),
                options: new GatewayClientOptions { ReportUsageToGateway = true }, sink: sink);
            MEAI.ChatResponse result = await client.GetResponseAsync(messages: Messages());
            Assert.That(actual: result.Text, expression: Is.EqualTo(expected: "ok"));
        }

        [Test]
        public async Task HostLifetime_CancelsInflightCompletionWithoutOwningCallerTransport()
        {
            using CancellationTokenSource lifetime = new();
            WaitingChat inner = new();
            GatewayAuthorizationSettings settings = new(inner: HttpOptions(), authContextProvider: null);
            using GatewayChatClient client = new(inner: inner, settings: settings, options: new GatewayClientOptions(),
                hostLifetime: lifetime.Token);
            Task operation = client.GetResponseAsync(messages: Messages());
            await inner.Entered.Task;
            lifetime.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await operation);
            Assert.That(actual: inner.Token.IsCancellationRequested, expression: Is.True);
        }

        [Test]
        public async Task DisposingClient_CancelsInflightAndRefusesNewInvocation()
        {
            WaitingChat inner = new();
            GatewayChatClient client = new(inner: inner,
                settings: new GatewayAuthorizationSettings(inner: HttpOptions(), authContextProvider: null),
                options: new GatewayClientOptions());
            Task operation = client.GetResponseAsync(messages: Messages());
            await inner.Entered.Task;
            client.Dispose();
            Assert.CatchAsync<OperationCanceledException>(async () => await operation);
            Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await client.GetResponseAsync(messages: Messages()));
            Assert.That(actual: inner.Disposed, expression: Is.True);
        }

        [Test]
        public async Task BufferedToolLoop_ComposesExistingToolRunnerAroundGateway_ReportsEachRoundtrip()
        {
            int executed = 0;
            DelegateLlmTool tool = new(name: "read_stock", description: "Read stock.",
                action: new Func<string, string>((string item) =>
                {
                    executed++;
                    return "iron: 12";
                }));
            CountingSink sink = new();
            WireTransport wire = new()
            {
                Response = (request, index) => index == 0
                    ? WireTransport.Ok(
                        body:
                        "{\"id\":\"first\",\"model\":\"served\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"call-a\",\"type\":\"function\",\"function\":{\"name\":\"read_stock\",\"arguments\":\"{\\\"item\\\":\\\"iron\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":2,\"completion_tokens\":3,\"total_tokens\":5}}")
                    : WireTransport.Ok()
            };
            GatewayChatClient gateway = Create(wire: wire,
                options: new GatewayClientOptions { ReportUsageToGateway = true }, sink: sink);
            using SmartToolCallingChatClient client = new(innerClient: gateway,
                logger: NullLog.Instance, settings: new CoreAISettingsOptions { MaxToolCallRoundtrips = 4 },
                allowDuplicateToolCalls: false, tools: new[] { tool }, roleId: "stock");
            MEAI.ChatOptions options = new()
            {
                Tools = new List<MEAI.AITool> { ((IAIFunctionLlmTool)tool).CreateAIFunction() }
            };
            MEAI.ChatResponse result = await client.GetResponseAsync(chatMessages: Messages(), options: options);
            Assert.That(actual: executed, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: wire.Requests.Count, expression: Is.EqualTo(expected: 2));
            Assert.That(actual: sink.Records.Count, expression: Is.EqualTo(expected: 2));
            Assert.That(
                actual: JObject.Parse(json: wire.Requests[index: 1].JsonBody)[propertyName: "messages"]
                    .Any(message => (string)message[key: "role"] == "tool"),
                expression: Is.True);
            Assert.That(actual: result.Text, expression: Is.EqualTo(expected: "ok"));
        }

        [Test]
        public async Task VisionAndNativeToolOptions_ArePassedThroughExistingWireClient()
        {
            WireTransport wire = new();
            using GatewayChatClient client = Create(wire: wire);
            MEAI.ChatMessage image = new(role: MEAI.ChatRole.User,
                contents: new MEAI.AIContent[]
                {
                    new MEAI.TextContent(text: "inspect"),
                    new MEAI.DataContent(data: new byte[] { 1, 2, 3 }, mediaType: "image/png")
                });
            await client.GetResponseAsync(messages: new[] { image });
            JObject body = JObject.Parse(json: wire.Requests.Single().JsonBody);
            Assert.That(actual: (string)body[propertyName: "messages"][key: 0][key: "content"][key: 1][key: "type"],
                expression: Is.EqualTo(expected: "image_url"));
        }

        private static GatewayChatClient Create(WireTransport wire, GatewayClientOptions options = null,
            ILlmEntitlementPolicy policy = null, CountingSink sink = null, MutableAuth auth = null,
            IRequestHeaderProvider headers = null, IGatewayAuthRefresher refresher = null)
        {
            return GatewayClientFactory.Create(settings: HttpOptions(), completionTransport: wire, options: options,
                authContextProvider: auth, headerProvider: headers, authRefresher: refresher, entitlementPolicy: policy,
                usageSink: sink);
        }

        private static OpenAiHttpOptions HttpOptions()
        {
            return new OpenAiHttpOptions
            {
                ApiBaseUrl = "https://gateway.test/v1", Model = "", ExecutionMode = LlmExecutionMode.ServerManagedApi,
                LogLlmInput = false, LogLlmOutput = false
            };
        }

        private static MEAI.ChatMessage[] Messages()
        {
            return new[] { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "hello") };
        }

        private static string Header(OpenAiHttpPostRequest request, string name)
        {
            return request.Headers.FirstOrDefault(pair => string.Equals(a: pair.Key, b: name,
                comparisonType: StringComparison.OrdinalIgnoreCase)).Value;
        }

        private static async Task Invoke(MEAI.IChatClient client, bool streaming,
            CancellationToken token = default, MEAI.ChatOptions options = null)
        {
            if (!streaming)
            {
                await client.GetResponseAsync(messages: Messages(), options: options, cancellationToken: token);
                return;
            }

            await foreach (MEAI.ChatResponseUpdate update in client.GetStreamingResponseAsync(
                               messages: Messages(), options: options, cancellationToken: token))
            {
            }
        }

        private sealed class MutableAuth : ILlmAuthContextProvider
        {
            public MutableAuth(string token, string tenant)
            {
                Authorization = "Bearer " + token;
                TenantId = tenant;
            }

            public string Authorization;

            public string GetAuthorizationHeader()
            {
                return Authorization;
            }

            public string TenantId { get; }
            public string UserId => "host-user";
            public string SessionId => "host-session";
        }

        private sealed class MutableHeaders : IRequestHeaderProvider
        {
            public int Reads;
            public string Value = "old";
            public string IdKey = "";
            public string Trace = "";
            public int IdReads;
            public int TraceReads;

            public IReadOnlyList<KeyValuePair<string, string>> GetHeaders()
            {
                Reads++;
                return new[]
                {
                    new KeyValuePair<string, string>(key: "X-Context", value: Value),
                    new KeyValuePair<string, string>(key: "Authorization", value: "blocked")
                };
            }

            public string IdempotencyKey
            {
                get
                {
                    IdReads++;
                    return IdKey;
                }
            }

            public string RequestId
            {
                get
                {
                    TraceReads++;
                    return Trace;
                }
            }
        }

        private sealed class ServiceReply : IGatewayHttpTransport
        {
            private readonly string _body;

            public ServiceReply(string body)
            {
                _body = body;
            }

            public int Calls;

            public Task<GatewayHttpResponse> SendAsync(GatewayHttpRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(result: new GatewayHttpResponse { StatusCode = 200, BodyText = _body });
            }
        }

        private sealed class ModelPolicy : ILlmEntitlementPolicy
        {
            public readonly List<string> Models = new();
            public readonly TaskCompletionSource<bool> Entered = new();
            public TaskCompletionSource<bool> Hold;
            public string DeniedModel;

            public async Task<LlmEntitlementDecision> CheckAsync(LlmCompletionRequest request,
                LlmRouteProfile profile, CancellationToken cancellationToken = default)
            {
                Models.Add(item: profile.Model);
                Entered.TrySetResult(result: true);
                if (Hold != null) await Hold.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return new LlmEntitlementDecision
                    { IsAllowed = profile.Model != DeniedModel, ReasonCode = "model_not_allowed" };
            }
        }

        private sealed class CountingPolicy : ILlmEntitlementPolicy
        {
            private readonly bool _allowed;
            private readonly string _reason;

            public CountingPolicy(bool allowed, string reason = "quota_exceeded")
            {
                _allowed = allowed;
                _reason = reason;
            }

            public int Calls;
            public LlmCompletionRequest Last;

            public Task<LlmEntitlementDecision> CheckAsync(LlmCompletionRequest request,
                LlmRouteProfile profile, CancellationToken cancellationToken = default)
            {
                Calls++;
                Last = request;
                return Task.FromResult(result: new LlmEntitlementDecision
                {
                    IsAllowed = _allowed, ReasonCode = _reason, Message = "Host preflight denial.",
                    RetryAfterSeconds = 9
                });
            }
        }

        private sealed class WaitingPolicy : ILlmEntitlementPolicy
        {
            public readonly TaskCompletionSource<bool> Entered = new();

            public async Task<LlmEntitlementDecision> CheckAsync(LlmCompletionRequest request,
                LlmRouteProfile profile, CancellationToken cancellationToken = default)
            {
                Entered.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                return LlmEntitlementDecision.Allowed;
            }
        }

        private sealed class CountingSink : ILlmUsageSink
        {
            public readonly List<LlmUsageRecord> Records = new();
            public TaskCompletionSource<bool> Block;
            public Exception Failure;
            public CancellationToken LastToken;

            public Task RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken = default)
            {
                Records.Add(item: record);
                LastToken = cancellationToken;
                if (Failure != null) return Task.FromException(exception: Failure);
                return Block?.Task ?? Task.CompletedTask;
            }
        }

        private sealed class DelegateRefresher : IGatewayAuthRefresher
        {
            private readonly Func<bool> _refresh;

            public DelegateRefresher(Func<bool> refresh)
            {
                _refresh = refresh;
            }

            public int Calls;

            public Task<bool> RefreshAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Calls++;
                return Task.FromResult(result: _refresh());
            }
        }

        private sealed class WireTransport : IOpenAiHttpTransport
        {
            public readonly List<OpenAiHttpPostRequest> Requests = new();
            public Func<OpenAiHttpPostRequest, int, OpenAiHttpPostResult> Response;

            public string Sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

            public bool StreamDisposed;
            public int AuthStreamFailures;
            public string DebugLabel => "gateway-fake";
            public bool SupportsSseStreaming => true;

            public Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = Requests.Count;
                Requests.Add(item: request);
                return Task.FromResult(result: Response == null ? Ok() : Response(arg1: request, arg2: index));
            }

            public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Requests.Add(item: request);
                if (Requests.Count <= AuthStreamFailures)
                    return Task.FromResult(result: new OpenAiHttpSseOpenResult
                        { StatusCode = 401, ErrorBodyText = "{}" });
                return Task.FromResult(result: new OpenAiHttpSseOpenResult { StatusCode = 200 }
                    .WithRawStream(stream: new ByteStream(data: Encoding.UTF8.GetBytes(s: Sse),
                        () => StreamDisposed = true)));
            }

            public static OpenAiHttpPostResult Ok(string body = null)
            {
                return new OpenAiHttpPostResult
                {
                    StatusCode = 200,
                    BodyText = body ??
                               "{\"id\":\"ok\",\"model\":\"served\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":2,\"completion_tokens\":3,\"total_tokens\":5}}"
                };
            }
        }

        private sealed class ByteStream : MemoryStream
        {
            private readonly Action _onDispose;

            public ByteStream(byte[] data, Action onDispose) : base(buffer: data)
            {
                _onDispose = onDispose;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(result: Read(buffer: buffer, offset: offset,
                    count: Math.Min(val1: 1, val2: count)));
            }

            protected override void Dispose(bool disposing)
            {
                _onDispose();
                base.Dispose(disposing: disposing);
            }
        }

        private sealed class ScriptedStream : MEAI.IChatClient
        {
            public int Calls;
            public bool NativeTool;

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Calls++;
                yield return NativeTool
                    ? new MEAI.ChatResponseUpdate
                    {
                        Role = MEAI.ChatRole.Assistant,
                        Contents = new List<MEAI.AIContent>
                        {
                            new MEAI.FunctionCallContent(callId: "call-a", name: "read_stock",
                                arguments: new Dictionary<string, object>())
                        }
                    }
                    : new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: "visible");
                await Task.CompletedTask;
                throw new LlmClientException(message: "auth", errorCode: LlmErrorCode.AuthExpired, httpStatus: 401);
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class WaitingChat : MEAI.IChatClient
        {
            public readonly TaskCompletionSource<bool> Entered = new();
            public CancellationToken Token;
            public bool Disposed;

            public async Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> messages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                Token = cancellationToken;
                Entered.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                throw new InvalidOperationException();
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
                Disposed = true;
            }
        }

        private sealed class UsageDeadlineMarshaler : ILlmAsyncMarshaler
        {
            private readonly int _deadline;

            public UsageDeadlineMarshaler(int deadline)
            {
                _deadline = deadline;
            }

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                return milliseconds == _deadline
                    ? Task.CompletedTask
                    : Task.Delay(millisecondsDelay: milliseconds, cancellationToken: cancellationToken);
            }
        }
    }
}
#endif
