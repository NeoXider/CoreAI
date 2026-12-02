#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm.Gateway;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class GatewayServiceClientEditModeTests
    {
        private SynchronizationContext _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previous);
        }

        [Test]
        public async Task EntitlementV1_UsesEscapedRoleDynamicBearer_AndPreservesDenial()
        {
            SideTransport transport = new()
            {
                Result = new GatewayHttpResponse
                {
                    StatusCode = 200,
                    BodyText =
                        "{\"allowed\":false,\"reason_code\":\"quota_exceeded\",\"message\":\"denied\",\"retry_after_seconds\":8}"
                }
            };
            string token = "first";
            GatewayServiceClient client = new(options: Options(), transport: transport, () => "Bearer " + token);
            GatewayEntitlementSnapshot first = await client.CheckEntitlementAsync(roleId: "role /?");
            token = "second";
            await client.CheckEntitlementAsync(roleId: "next");
            Assert.That(actual: first.IsAvailable, expression: Is.True);
            Assert.That(actual: first.Allowed, expression: Is.False);
            Assert.That(actual: first.ReasonCode, expression: Is.EqualTo(expected: "quota_exceeded"));
            Assert.That(actual: first.RetryAfterSeconds, expression: Is.EqualTo(expected: 8));
            Assert.That(actual: transport.Requests[index: 0].Method, expression: Is.EqualTo(expected: "GET"));
            Assert.That(actual: transport.Requests[index: 0].Url,
                expression: Is.EqualTo(expected: "https://gateway.test/v1/entitlement?role_id=role%20%2F%3F"));
            Assert.That(actual: transport.Requests[index: 1].Headers.Single(pair => pair.Key == "Authorization").Value,
                expression: Is.EqualTo(expected: "Bearer second"));
        }

        [TestCase(arg: "{}")]
        [TestCase(arg: "{")]
        [TestCase(arg: "null")]
        [TestCase(arg: "{\"allowed\":0}")]
        [TestCase(arg: "{\"allowed\":\"true\"}")]
        public async Task InvalidOrMissingAllowed_IsUnavailable(string body)
        {
            SideTransport transport = new()
            {
                Result = new GatewayHttpResponse { StatusCode = 200, BodyText = body }
            };
            GatewayEntitlementSnapshot result = await new GatewayServiceClient(options: Options(), transport: transport)
                .CheckEntitlementAsync(roleId: "role");
            Assert.That(actual: result.IsAvailable, expression: Is.False);
        }

        [TestCase(arg1: GatewayPreflightUnavailablePolicy.Allow, arg2: true)]
        [TestCase(arg1: GatewayPreflightUnavailablePolicy.Deny, arg2: false)]
        public async Task UnavailablePreflight_UsesExplicitConfiguredPolicy(
            GatewayPreflightUnavailablePolicy behavior, bool allowed)
        {
            SideTransport transport = new() { Failure = new IOException(message: "sensitive") };
            GatewayEntitlementPolicy policy = new(
                service: new GatewayServiceClient(options: Options(), transport: transport), unavailable: behavior);
            if (!allowed)
            {
                LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
                    await policy.CheckAsync(request: new LlmCompletionRequest(), profile: new LlmRouteProfile()));
                Assert.That(actual: failure.ErrorCode,
                    expression: Is.EqualTo(expected: LlmErrorCode.BackendUnavailable));
                return;
            }

            LlmEntitlementDecision decision =
                await policy.CheckAsync(request: new LlmCompletionRequest(), profile: new LlmRouteProfile());
            Assert.That(actual: decision.IsAllowed, expression: Is.True);
        }

        [TestCase(arg: GatewayPreflightUnavailablePolicy.Allow)]
        [TestCase(arg: GatewayPreflightUnavailablePolicy.Deny)]
        public async Task ValidDenial_NeverBecomesAllow(GatewayPreflightUnavailablePolicy behavior)
        {
            SideTransport transport = new()
            {
                Result = new GatewayHttpResponse { StatusCode = 200, BodyText = "{\"allowed\":false}" }
            };
            LlmEntitlementDecision decision = await new GatewayEntitlementPolicy(
                    service: new GatewayServiceClient(options: Options(), transport: transport), unavailable: behavior)
                .CheckAsync(request: new LlmCompletionRequest(), profile: new LlmRouteProfile());
            Assert.That(actual: decision.IsAllowed, expression: Is.False);
        }

        [TestCase(arg: 401)]
        [TestCase(arg: 403)]
        [TestCase(arg: 402)]
        [TestCase(arg: 429)]
        [TestCase(arg: 503)]
        public async Task FailedPreflight_StatusAndRetryRemainUnavailable(int status)
        {
            SideTransport transport = new()
            {
                Result = new GatewayHttpResponse
                {
                    StatusCode = status, BodyText = "{}",
                    Headers = new Dictionary<string, IEnumerable<string>> { [key: "Retry-After"] = new[] { "7" } }
                }
            };
            GatewayEntitlementSnapshot result = await new GatewayServiceClient(options: Options(), transport: transport)
                .CheckEntitlementAsync(roleId: "role");
            Assert.That(actual: result.IsAvailable, expression: Is.False);
            Assert.That(actual: result.HttpStatus, expression: Is.EqualTo(expected: status));
            Assert.That(actual: result.RetryAfterSeconds, expression: Is.EqualTo(expected: 7));
        }

        [Test]
        public async Task ServiceCallerCancellation_Propagates()
        {
            using CancellationTokenSource stop = new();
            SideTransport transport = new()
            {
                OnSend = request => stop.Cancel(),
                Failure = new OperationCanceledException()
            };
            GatewayServiceClient client = new(options: Options(), transport: transport);
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await client.CheckEntitlementAsync(roleId: "role", cancellationToken: stop.Token));
            await Task.CompletedTask;
        }

        [Test]
        public async Task ServiceResponseLimit_IsMeasuredInUtf8Bytes()
        {
            SideTransport transport = new()
            {
                Result = new GatewayHttpResponse { StatusCode = 200, BodyText = "{\"allowed\":true,\"x\":\"☃\"}" }
            };
            GatewayClientOptions options = Options();
            options.MaxResponseBytes = Encoding.UTF8.GetByteCount(s: transport.Result.BodyText) - 1;
            GatewayEntitlementSnapshot result = await new GatewayServiceClient(options: options, transport: transport)
                .CheckEntitlementAsync(roleId: "role");
            Assert.That(actual: result.IsAvailable, expression: Is.False);
        }

        [Test]
        public async Task UsageV1_PreservesObservedSchemaAndMeasuredZero()
        {
            SideTransport transport = new()
            {
                Result = new GatewayHttpResponse { StatusCode = 204 }
            };
            GatewayUsageSink sink = new(service: new GatewayServiceClient(options: Options(), transport: transport));
            await sink.RecordAsync(record: new LlmUsageRecord
            {
                TraceId = "trace", RoleId = "role", RoutingProfileId = "route", Model = "served",
                PromptTokens = 0, CompletionTokens = 0, TotalTokens = 0, Success = true,
                ReasoningTokens = 4, CacheReadTokens = 5
            });
            JObject payload = JObject.Parse(json: transport.Requests.Single().JsonBody);
            Assert.That(actual: payload.Properties().Select(property => property.Name), expression: Is.EquivalentTo(
                expected: new[]
                {
                    "trace_id", "role_id", "routing_profile_id", "model", "prompt_tokens",
                    "completion_tokens", "total_tokens", "streaming", "success", "estimated"
                }));
            Assert.That(actual: (bool)payload[propertyName: "estimated"], expression: Is.False);
            Assert.That(actual: (int)payload[propertyName: "total_tokens"], expression: Is.Zero);
            Assert.That(actual: transport.Requests.Single().Method, expression: Is.EqualTo(expected: "POST"));
        }

        [Test]
        public async Task UsageRejectedStatus_IsNotReportedAsSuccess()
        {
            SideTransport transport = new()
            {
                Result = new GatewayHttpResponse { StatusCode = 429 }
            };
            GatewayServiceClient client = new(options: Options(), transport: transport);
            LlmClientException error = Assert.ThrowsAsync<LlmClientException>(async () =>
                await client.ReportUsageAsync(payload: new GatewayUsagePayload()));
            Assert.That(actual: error.HttpStatus, expression: Is.EqualTo(expected: 429));
            await Task.CompletedTask;
        }

        [Test]
        public async Task HttpTransport_CapsBody_DisposesResponse_AndLeavesInjectedClientOwnedByCaller()
        {
            TrackedContent body = new(body: new string(c: 'x', count: 32));
            int responses = 0;
            FakeHandler handler = new(() => new HttpResponseMessage(statusCode: HttpStatusCode.OK)
                { Content = responses++ == 0 ? body : new StringContent(content: "ok") });
            using HttpClient http = new(handler: handler);
            using (HttpClientGatewayTransport transport = new(client: http))
            {
                Assert.ThrowsAsync<InvalidDataException>(async () => await transport.SendAsync(
                    request: new GatewayHttpRequest { Url = "https://gateway.test/usage", MaxResponseBytes = 4 }));
            }

            Assert.That(actual: body.Disposed, expression: Is.True);
            using HttpResponseMessage after = await http.GetAsync(requestUri: "https://gateway.test/owned");
            Assert.That(actual: handler.Calls, expression: Is.EqualTo(expected: 2));
        }

        [Test]
        public async Task HttpTransport_CallerCancellationInterruptsStalledBody()
        {
            BlockingBody body = new();
            FakeHandler handler = new(() => new HttpResponseMessage(statusCode: HttpStatusCode.OK)
                { Content = new StreamContent(content: body) });
            using HttpClient http = new(handler: handler);
            using HttpClientGatewayTransport transport = new(client: http);
            using CancellationTokenSource stop = new();
            Task request =
                transport.SendAsync(request: new GatewayHttpRequest { Url = "https://gateway.test/check" },
                    cancellationToken: stop.Token);
            await body.Entered.Task;
            stop.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await request);
            Assert.That(actual: body.Disposed, expression: Is.True);
        }


        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public async Task ThrowingCancellation_StillCleansOwnedClientAndPreservesBorrowedClient(bool ownsClient)
        {
            ThrowingCancellationHandler handler = new();
            using HttpClient http = new(handler: handler);
            HttpClientGatewayTransport transport = new(client: http, ownsClient: ownsClient);
            Task pending = transport.SendAsync(request: new GatewayHttpRequest { Url = "https://gateway.test/check" });
            await handler.Entered.Task;
            Exception disposalFailure = null;
            try
            {
                transport.Dispose();
            }
            catch (Exception failure)
            {
                disposalFailure = failure;
            }

            transport.Dispose();
            handler.FailPending();
            Assert.CatchAsync<Exception>(async () => await pending);
            if (disposalFailure != null)
                Assert.That(actual: disposalFailure, expression: Is.InstanceOf<AggregateException>());
            Assert.That(actual: handler.ThrowingCallbacks, expression: Is.EqualTo(expected: 1));
            Assert.That(actual: handler.Disposals, expression: Is.EqualTo(expected: ownsClient ? 1 : 0));
            Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.SendAsync(
                request: new GatewayHttpRequest { Url = "https://gateway.test/after" }));
            if (!ownsClient)
            {
                using HttpResponseMessage after = await http.GetAsync(requestUri: "https://gateway.test/borrowed");
                Assert.That(actual: after.StatusCode, expression: Is.EqualTo(expected: HttpStatusCode.OK));
                Assert.That(actual: handler.Disposals, expression: Is.Zero);
            }
        }

        [TestCase(arg1: "http://remote.test/v1", arg2: false)]
        [TestCase(arg1: "http://192.168.1.20:8080/v1", arg2: false)]
        [TestCase(arg1: "http://127.0.0.1/v1", arg2: false)]
        [TestCase(arg1: "https://user:secret@gateway.test/v1", arg2: false)]
        public void UnsafeDestination_IsRejectedWithoutEchoingCredential(string endpoint, bool allowLoopback)
        {
            ArgumentException failure = Assert.Throws<ArgumentException>(() =>
                GatewayClientOptions.ValidateEndpoint(endpoint: endpoint, allowInsecureHttp: allowLoopback));
            Assert.That(actual: failure.Message, expression: Does.Not.Contain(expected: endpoint));
        }

        [TestCase(arg: "http://127.0.0.1:8080/v1")]
        [TestCase(arg: "http://192.168.1.20:8080/v1")]
        public void ExplicitInsecureHttpOptIn_AcceptsSelectedHost(string endpoint)
        {
            Assert.That(
                actual: GatewayClientOptions.ValidateEndpoint(endpoint: endpoint, allowInsecureHttp: true).Scheme,
                expression: Is.EqualTo(expected: Uri.UriSchemeHttp));
        }

        private static GatewayClientOptions Options()
        {
            return new GatewayClientOptions
                { GatewayBaseUrl = "https://gateway.test/v1" };
        }

        private sealed class SideTransport : IGatewayHttpTransport
        {
            public readonly List<GatewayHttpRequest> Requests = new();
            public GatewayHttpResponse Result;
            public Exception Failure;
            public Action<GatewayHttpRequest> OnSend;

            public Task<GatewayHttpResponse> SendAsync(GatewayHttpRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Requests.Add(item: request);
                OnSend?.Invoke(obj: request);
                return Failure == null
                    ? Task.FromResult(result: Result)
                    : Task.FromException<GatewayHttpResponse>(exception: Failure);
            }
        }


        private sealed class ThrowingCancellationHandler : HttpMessageHandler
        {
            public readonly TaskCompletionSource<bool> Entered = new();
            private readonly TaskCompletionSource<HttpResponseMessage> _pending = new();
            private CancellationTokenRegistration _registration;
            private int _calls;
            public int ThrowingCallbacks;
            public int Disposals;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                if (++_calls != 1)
                    return Task.FromResult(result: new HttpResponseMessage(statusCode: HttpStatusCode.OK)
                        { Content = new StringContent(content: "ok") });
                _registration = token.Register(() =>
                {
                    ThrowingCallbacks++;
                    throw new InvalidOperationException(message: "Cancellation callback failed.");
                });
                Entered.TrySetResult(result: true);
                return _pending.Task;
            }

            public void FailPending()
            {
                _pending.TrySetException(exception: new IOException(message: "Late cancelled request completion."));
            }

            protected override void Dispose(bool disposing)
            {
                Disposals++;
                _registration.Dispose();
                base.Dispose(disposing: disposing);
            }
        }

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpResponseMessage> _response;

            public FakeHandler(Func<HttpResponseMessage> response)
            {
                _response = response;
            }

            public int Calls;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(result: _response());
            }
        }

        private sealed class TrackedContent : StringContent
        {
            public TrackedContent(string body) : base(content: body)
            {
            }

            public bool Disposed;

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing: disposing);
            }
        }

        private sealed class BlockingBody : Stream
        {
            public readonly TaskCompletionSource<bool> Entered = new();
            public bool Disposed;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            {
                Entered.TrySetResult(result: true);
                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                return 0;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long length)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing: disposing);
            }
        }
    }
}
#endif
