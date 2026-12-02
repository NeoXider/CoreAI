using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    public sealed class LlmEndpointReadinessEditModeTests
    {
        private SynchronizationContext _previousContext;

        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [TestCase(arg1: 200, arg2: true)]
        [TestCase(arg1: 204, arg2: true)]
        [TestCase(arg1: 302, arg2: false)]
        [TestCase(arg1: 400, arg2: true)]
        [TestCase(arg1: 405, arg2: false)]
        [TestCase(arg1: 422, arg2: true)]
        [TestCase(arg1: 429, arg2: false)]
        [TestCase(arg1: 0, arg2: false)]
        [TestCase(arg1: 401, arg2: false)]
        [TestCase(arg1: 403, arg2: false)]
        [TestCase(arg1: 404, arg2: false)]
        [TestCase(arg1: 500, arg2: false)]
        public void HandlerPolicy_MatchesOpenAiRouteSemantics(int status, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: LlmEndpointReadinessPolicy.IsHandlerReached(status: status));
        }

        [TestCase(arg1: 404, arg2: true)]
        [TestCase(arg1: 405, arg2: true)]
        [TestCase(arg1: 400, arg2: false)]
        [TestCase(arg1: 401, arg2: false)]
        [TestCase(arg1: 500, arg2: false)]
        public void ModelsFallbackPolicy_OnlyAcceptsUnsupportedRoute(int status, bool expected)
        {
            Assert.AreEqual(expected: expected,
                actual: LlmEndpointReadinessPolicy.ShouldTryCompletions(modelsStatus: status));
        }

#if COREAI_LLM
        [TestCase(arg1: 401, arg2: LlmEndpointReadinessMode.ModelsThenCompletions)]
        [TestCase(arg1: 403, arg2: LlmEndpointReadinessMode.CompletionsOnly)]
        public async Task KeylessLanReadinessPreservesTheServerRefusal(int status, LlmEndpointReadinessMode mode)
        {
            const string reason = "Local inference is paused.";
            int calls = 0;
            using HttpClient client = new(handler: new DelegateHandler(request =>
            {
                calls++;
                Assert.IsFalse(condition: request.Headers.Contains(name: "Authorization"));
                return new HttpResponseMessage(statusCode: (HttpStatusCode)status)
                {
                    Content = new StringContent(content: "{\"error\":{\"message\":\"" + reason + "\"}}")
                };
            }));
            HttpClientOpenAiReadinessProbe probe = new(client: client);
            LlmEndpointReadinessResult result = await probe.ProbeAsync(request: new LlmEndpointReadinessRequest
            {
                BaseUrl = "http://192.168.1.44:1234/v1", ApiKey = "", Mode = mode
            });

            Assert.IsFalse(condition: result.IsReady);
            Assert.AreEqual(expected: status, actual: result.StatusCode);
            Assert.AreEqual(expected: 1, actual: calls);
            StringAssert.Contains(expected: reason, actual: result.Error);
            StringAssert.DoesNotContain(expected: "API key", actual: result.Error);
        }

        [Test]
        public async Task NativeReadiness_UsesTheMessagesContractEvenForASaveProbe()
        {
            int calls = 0;
            using HttpClient client = new(handler: new DelegateHandler(request =>
            {
                calls++;
                Assert.AreEqual(expected: HttpMethod.Post, actual: request.Method);
                Assert.AreEqual(expected: "/v1/messages", actual: request.RequestUri.AbsolutePath);
                Assert.IsNull(anObject: request.Headers.Authorization);
                Assert.IsTrue(condition: request.Headers.Contains(name: "x-api-key"));
                Assert.IsTrue(condition: request.Headers.Contains(name: "anthropic-version"));
                return new HttpResponseMessage(statusCode: HttpStatusCode.OK)
                {
                    Content = new StringContent(content: "{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}")
                };
            }));
            HttpClientOpenAiReadinessProbe probe = new(client: client);
            LlmEndpointReadinessResult result = await probe.ProbeAsync(request: new LlmEndpointReadinessRequest
            {
                BaseUrl = "https://messages.example.test", Model = "fixture-model", ApiKey = "synthetic-native-key",
                ApiSurface = LlmApiSurface.AnthropicMessages, Mode = LlmEndpointReadinessMode.ModelsOnly
            });
            Assert.IsTrue(condition: result.ModelVerified, message: result.Error);
            Assert.AreEqual(expected: 1, actual: calls);
        }

        [Test]
        public void ReadinessConnectFailure_SaysNoServerAnsweredAtTheAddress()
        {
            const string address = "http://127.0.0.1:9/v1";
            string refused = LlmEndpointReadinessPolicy.DescribeNoReply(timeoutSeconds: 5,
                transportError: "Cannot connect to destination host", baseUrl: address, inBrowser: true);
            StringAssert.Contains(expected: "Nothing answered at " + address, actual: refused);
            StringAssert.DoesNotContain(expected: "key", actual: refused);
        }

        [Test]
        public async Task HttpClientProbe_Models404_UsesDeclaredResponsesWithTheSavedModel()
        {
            List<string> routes = new();
            string responseProbe = "";
            using HttpClient client = new(handler: new DelegateHandler(request =>
            {
                routes.Add(item: request.RequestUri.AbsolutePath);
                Assert.IsNotNull(anObject: request.Headers.Authorization);
                if (request.Method == HttpMethod.Get) return new HttpResponseMessage(statusCode: HttpStatusCode.NotFound);
                responseProbe = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(statusCode: request.RequestUri.AbsolutePath == "/v1/responses"
                    ? HttpStatusCode.OK
                    : HttpStatusCode.NotFound) { Content = new StringContent(content: "{\"output\":[{\"type\":\"message\"}]}") };
            }));
            HttpClientOpenAiReadinessProbe probe = new(client: client);
            LlmEndpointReadinessResult result = await probe.ProbeAsync(request: new LlmEndpointReadinessRequest
            {
                BaseUrl = "https://responses.example.test/v1", Model = "test-model", ApiKey = "synthetic-test-key",
                ApiSurface = LlmApiSurface.Responses
            });

            Assert.IsTrue(condition: result.IsReady, message: result.Error);
            CollectionAssert.AreEqual(expected: new[] { "/v1/models", "/v1/responses" }, actual: routes);
            StringAssert.Contains(expected: "\"model\":\"test-model\"", actual: responseProbe);
            StringAssert.Contains(expected: "\"input\":\"ok\"", actual: responseProbe);
        }

        [Test]
        public async Task HttpClientProbe_Models404_FallsBackAndForwardsAuthorization()
        {
            List<HttpRequestMessage> requests = new();
            using HttpClient client = new(handler: new DelegateHandler(request =>
            {
                requests.Add(item: request);
                return new HttpResponseMessage(
                    statusCode: request.RequestUri.AbsolutePath.EndsWith(value: "/models",
                        comparisonType: StringComparison.Ordinal)
                        ? HttpStatusCode.NotFound
                        : HttpStatusCode.BadRequest);
            }));
            HttpClientOpenAiReadinessProbe probe = new(client: client);

            LlmEndpointReadinessResult result = await probe.ProbeAsync(request: new LlmEndpointReadinessRequest
            {
                BaseUrl = "http://localhost:1234/v1/",
                ApiKey = "secret-value",
                Mode = LlmEndpointReadinessMode.ModelsThenCompletions
            });

            Assert.IsTrue(condition: result.IsReady);
            Assert.AreEqual(expected: 400, actual: result.StatusCode);
            Assert.AreEqual(expected: 2, actual: requests.Count);
            Assert.AreEqual(expected: "/v1/models", actual: requests[index: 0].RequestUri.AbsolutePath);
            Assert.AreEqual(expected: "/v1/chat/completions", actual: requests[index: 1].RequestUri.AbsolutePath);
            Assert.AreEqual(expected: "Bearer", actual: requests[index: 0].Headers.Authorization.Scheme);
            Assert.AreEqual(expected: "secret-value", actual: requests[index: 0].Headers.Authorization.Parameter);
            Assert.AreEqual(expected: "secret-value", actual: requests[index: 1].Headers.Authorization.Parameter);
        }

        /// <summary>
        /// Server styles behind the empty-body probe: llama.cpp answers a body without messages with 500 but a valid
        /// one with 200; a broken server answers both with 500; LM Studio, OpenAI, Anthropic and OpenRouter answer the
        /// empty body with 400 (reached at once) or 401 without a key.
        /// </summary>
        [TestCase(500, 200, true, 3, TestName = "LlamaCpp_500ToAnEmptyBody_IsReadyAfterOneValidRequest")]
        [TestCase(500, 500, false, 3, TestName = "BrokenServer_500ToBoth_IsNotReady_AndSaysSo")]
        [TestCase(500, 400, false, 3, TestName = "RejectedValidCompletion_IsNotReady")]
        [TestCase(500, 429, false, 3, TestName = "RateLimitedValidCompletion_IsNotReady")]
        [TestCase(400, 0, true, 2, TestName = "LmStudioOrOpenAi_400ToAnEmptyBody_IsReachedWithoutARetry")]
        [TestCase(401, 0, false, 2, TestName = "LocalWithoutKey_401_ReportsRefusalWithoutRetry")]
        public async Task HttpClientProbe_EmptyBodyServerError_IsCheckedOnceWithAValidRequest(int emptyStatus,
            int validStatus, bool ready, int expectedCalls)
        {
            List<string> bodies = new();
            using HttpClient client = new(handler: new DelegateHandler(request =>
            {
                if (request.RequestUri.AbsolutePath.EndsWith(value: "/models", comparisonType: StringComparison.Ordinal))
                    return new HttpResponseMessage(statusCode: HttpStatusCode.NotFound);

                string body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                bodies.Add(item: body);
                return new HttpResponseMessage(statusCode: (HttpStatusCode)(body == "{}" ? emptyStatus : validStatus))
                    { Content = new StringContent(content: "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}") };
            }));
            HttpClientOpenAiReadinessProbe probe = new(client: client);

            LlmEndpointReadinessResult result = await probe.ProbeAsync(request: new LlmEndpointReadinessRequest
            {
                BaseUrl = "http://localhost:8080/v1",
                Model = "local-model",
                Mode = LlmEndpointReadinessMode.ModelsThenCompletions
            });

            Assert.AreEqual(expected: ready, actual: result.IsReady, message: result.Error);
            Assert.AreEqual(expected: expectedCalls - 1, actual: bodies.Count);
            if (bodies.Count == 2)
            {
                StringAssert.Contains(expected: "\"messages\"", actual: bodies[index: 1]);
                StringAssert.Contains(expected: "\"max_tokens\":1", actual: bodies[index: 1]);
                StringAssert.Contains(expected: "local-model", actual: bodies[index: 1]);
            }

            if (!ready && emptyStatus == 500)
                Assert.AreEqual(expected: "Endpoint readiness probe failed: GET /models -> 404, POST /chat/completions -> " +
                                          "500, POST /chat/completions (one-token request) -> " + validStatus + ".", actual: result.Error);
            if (!ready && emptyStatus == 401)
            {
                Assert.AreEqual(expected: 401, actual: result.StatusCode);
                StringAssert.Contains(expected: "HTTP 401 from the local server.", actual: result.Error);
                StringAssert.DoesNotContain(expected: "API key", actual: result.Error);
            }
        }

        [Test]
        public void ProbeVerdict_ANoReplyIsNeverAnHttpStatus()
        {
            StringAssert.StartsWith(expected: "No reply within 20 s",
                actual: LlmEndpointReadinessPolicy.DescribeNoReply(timeoutSeconds: 20, transportError: "Request timeout"));
            string hidden = LlmEndpointReadinessPolicy.DescribeNoReply(timeoutSeconds: 20, transportError: "");
            StringAssert.Contains(expected: "The browser may have hidden the reply", actual: hidden);
            StringAssert.DoesNotContain(expected: "500", actual: hidden);
            Assert.AreEqual(expected: "Endpoint readiness probe failed: GET /models -> no answer.",
                actual: LlmEndpointReadinessPolicy.DescribeSteps(modelsStatus: 0, emptyBodyStatus: null,
                    validRequestStatus: null));
            Assert.IsFalse(condition: LlmEndpointReadinessPolicy.ShouldTryValidCompletion(emptyBodyStatus: 500, model: ""),
                message: "Without a model there is no valid request to send.");
        }

        [Test]
        public async Task HttpClientProbe_Models400_IsTerminalAndDoesNotFallback()
        {
            int calls = 0;
            using HttpClient client = new(handler: new DelegateHandler(_ =>
            {
                calls++;
                return new HttpResponseMessage(statusCode: HttpStatusCode.BadRequest);
            }));
            HttpClientOpenAiReadinessProbe probe = new(client: client);

            LlmEndpointReadinessResult result = await probe.ProbeAsync(request: new LlmEndpointReadinessRequest
            {
                BaseUrl = "https://example.test/v1",
                Mode = LlmEndpointReadinessMode.ModelsThenCompletions
            });

            Assert.IsFalse(condition: result.IsReady);
            Assert.AreEqual(expected: 400, actual: result.StatusCode);
            Assert.AreEqual(expected: 1, actual: calls);
        }

        [Test]
        public async Task HttpClientProbe_CallerCancellationRemainsCancellation()
        {
            using HttpClient client = new(handler: new AsyncDelegateHandler((_, token) => Task
                .Delay(delay: TimeSpan.FromMinutes(value: 1), cancellationToken: token)
                .ContinueWith(_ => new HttpResponseMessage(statusCode: HttpStatusCode.OK), cancellationToken: token)));
            HttpClientOpenAiReadinessProbe probe = new(client: client);
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();

            OperationCanceledException caught = null;
            try
            {
                await probe.ProbeAsync(request: new LlmEndpointReadinessRequest
                    {
                        BaseUrl = "https://example.test/v1",
                        Mode = LlmEndpointReadinessMode.CompletionsOnly
                    },
                    cancellationToken: cancellation.Token);
            }
            catch (OperationCanceledException ex)
            {
                caught = ex;
            }

            Assert.IsNotNull(anObject: caught,
                message: "Caller cancellation must remain an OperationCanceledException.");
            Assert.AreEqual(expected: cancellation.Token, actual: caught.CancellationToken,
                message: "The deadline's linked token must stay inside the adapter.");
        }

        [Test]
        public async Task HttpClientProbe_RejectsUnsafeBaseUriWithoutSending()
        {
            int calls = 0;
            using HttpClient client = new(handler: new DelegateHandler(_ =>
            {
                calls++;
                return new HttpResponseMessage(statusCode: HttpStatusCode.OK);
            }));
            HttpClientOpenAiReadinessProbe probe = new(client: client);

            foreach (string value in new[]
                     {
                         "file:///tmp/model",
                         "https://user:password@example.test/v1",
                         "https://example.test/v1?token=secret",
                         "https://example.test/v1#fragment"
                     })
            {
                LlmEndpointReadinessResult result = await probe.ProbeAsync(
                    request: new LlmEndpointReadinessRequest { BaseUrl = value });
                Assert.IsFalse(condition: result.IsReady, message: value);
                Assert.AreEqual(expected: 0, actual: result.StatusCode, message: value);
            }

            Assert.AreEqual(expected: 0, actual: calls);
        }

        [Test]
        public async Task HttpClientProbe_TransportTimeoutReturnsPortableFailure()
        {
            using HttpClient client = new(handler: new AsyncDelegateHandler(async (_, token) =>
            {
                await Task.Delay(delay: TimeSpan.FromMinutes(value: 1), cancellationToken: token);
                return new HttpResponseMessage(statusCode: HttpStatusCode.OK);
            })) { Timeout = TimeSpan.FromMilliseconds(value: 25) };
            HttpClientOpenAiReadinessProbe probe = new(client: client);

            LlmEndpointReadinessResult result = await probe.ProbeAsync(request: new LlmEndpointReadinessRequest
            {
                BaseUrl = "https://example.test/v1",
                Mode = LlmEndpointReadinessMode.CompletionsOnly,
                TimeoutSeconds = 10
            });

            Assert.IsFalse(condition: result.IsReady);
            Assert.AreEqual(expected: 0, actual: result.StatusCode);
            StringAssert.DoesNotContain(expected: "example.test", actual: result.Error);
        }
#endif

        private sealed class DelegateHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _response;

            public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            {
                _response = response;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(result: _response(arg: request));
            }
        }

        private sealed class AsyncDelegateHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;

            public AsyncDelegateHandler(
                Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
            {
                _response = response;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                return _response(arg1: request, arg2: cancellationToken);
            }
        }
    }
}
