using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="LlmConnectionCheck"/>: what a player reads after Test connection, for each way a server can answer
    /// or not answer, each with its twin; and <see cref="LlmRememberedBackend"/>, the remembered server that never
    /// holds a key. Engine-free: the HTTP is a scripted port.
    /// </summary>
    public sealed class LlmConnectionCheckEditModeTests
    {
        private const string Base = "http://127.0.0.1:1234/v1";

        private SynchronizationContext _savedContext;

        // WHY detached: these tests wait on tasks synchronously; a captured context would post their continuations
        // to the thread that is waiting (the F12 deadlock shape the sync-wait guard checks for).
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _savedContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _savedContext);
        }

        [TestCase("gpt-6.2-astra", "gpt-6.2-astra")]
        [TestCase("absent-model", "")]
        public async Task ModelListingOnlyAcceptsAnAdvertisedDefaultPresentInTheCatalogue(string advertised, string expected)
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200,
                body: "{\"default_model\":\"" + advertised + "\",\"data\":[{\"id\":\"gpt-6.2-astra\"},{\"id\":\"other\"}]}");
            LlmModelListing listing = await LlmConnectionCheck.ListModelsAsync(http: http, baseUrl: Base, apiKey: "",
                timeoutSeconds: 5, inBrowser: false, pageUrl: "");
            Assert.IsTrue(condition: listing.Ok);
            Assert.AreEqual(expected: expected, actual: listing.PreferredModel);
        }

        private sealed class ScriptedHttp : ILlmConnectionHttp
        {
            private readonly Dictionary<string, Queue<Func<LlmConnectionHttpRequest, LlmConnectionHttpResponse>>>
                _routes =
                    new(comparer: StringComparer.Ordinal);

            public readonly List<LlmConnectionHttpRequest> Sent = new();

            public ScriptedHttp On(string route, Func<LlmConnectionHttpRequest, LlmConnectionHttpResponse> answer)
            {
                if (!_routes.TryGetValue(key: route,
                        value: out Queue<Func<LlmConnectionHttpRequest, LlmConnectionHttpResponse>> queue))
                {
                    queue = new Queue<Func<LlmConnectionHttpRequest, LlmConnectionHttpResponse>>();
                    _routes[key: route] = queue;
                }

                queue.Enqueue(item: answer);
                return this;
            }

            public ScriptedHttp On(string route, int status, string body)
            {
                return On(route: route, _ => new LlmConnectionHttpResponse { StatusCode = status, Body = body });
            }

            public Task<LlmConnectionHttpResponse> SendAsync(LlmConnectionHttpRequest request,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Sent.Add(item: request);
                string path = new Uri(uriString: request.Url).AbsolutePath;
                string route = path.EndsWith(value: "/chat/completions", comparisonType: StringComparison.Ordinal)
                    ? "chat" : path.Substring(startIndex: path.LastIndexOf(value: '/') + 1);
                if (!_routes.TryGetValue(key: route,
                        value: out Queue<Func<LlmConnectionHttpRequest, LlmConnectionHttpResponse>> queue) ||
                    queue.Count == 0)
                    return Task.FromResult(result: new LlmConnectionHttpResponse { StatusCode = 404, Body = "" });

                Func<LlmConnectionHttpRequest, LlmConnectionHttpResponse> answer =
                    queue.Count > 1 ? queue.Dequeue() : queue.Peek();
                return Task.FromResult(result: answer(arg: request));
            }

            public int Count(string route)
            {
                int count = 0;
                foreach (LlmConnectionHttpRequest request in Sent)
                {
                    bool models = request.Url.EndsWith(value: "/models", comparisonType: StringComparison.Ordinal);
                    count += route == "models" == models ? 1 : 0;
                }

                return count;
            }
        }

        private static string Models(params string[] ids)
        {
            List<string> items = new();
            foreach (string id in ids) items.Add(item: "{\"id\":\"" + id + "\"}");

            return "{\"object\":\"list\",\"data\":[" + string.Join(separator: ",", values: items) + "]}";
        }

        private static string Completion(string model)
        {
            return "{\"id\":\"x\",\"object\":\"chat.completion\",\"model\":\"" + model + "\",\"choices\":[{\"index\":0,"
                   + "\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}";
        }

        private static LlmConnectionCheckResult Run(ScriptedHttp http, string baseUrl = Base, string model = "m",
            string key = "", bool browser = false, string page = "")
        {
            return LlmConnectionCheck.RunAsync(request: new LlmConnectionCheckRequest
            {
                BaseUrl = baseUrl,
                Model = model,
                ApiKey = key,
                InBrowser = browser,
                PageUrl = page
            }, http: http).GetAwaiter().GetResult();
        }

        [Test]
        public void EndpointVision_UsesExactMetadataThenScopedProbeThenUnknown()
        {
            const string router = @"{""data"":[{""id"":""openai/gpt-4o"",""architecture"":{""input_modalities"":[""text"",""image""]}}]}";
            const string proxy = @"{""data"":[{""model_name"":""alias"",""model_info"":{""supports_vision"":false}}]}";
            Assert.AreEqual(expected: true, actual: LlmConnectionCheck.ReadModelVision(json: router, model: "openai/gpt-4o"));
            Assert.AreEqual(expected: false, actual: LlmConnectionCheck.ReadModelVision(json: proxy, model: "alias"));
            Assert.IsNull(anObject: LlmConnectionCheck.ReadModelVision(json: proxy, model: "other"));
            Assert.AreEqual(expected: true, actual: LlmConnectionCheck.KnownModelVision(
                baseUrl: "https://api.anthropic.com/v1", model: "claude-sonnet-4-5"));
            Assert.AreEqual(expected: true, actual: LlmConnectionCheck.KnownModelVision(
                baseUrl: "https://generativelanguage.googleapis.com/v1beta/openai", model: "gemini-2.5-flash"));
            Assert.IsNull(anObject: LlmConnectionCheck.KnownModelVision(
                baseUrl: "https://example.invalid/v1", model: "gpt-4o"));

            LlmEndpointDescriptor route = new() { EndpointId = "route", BaseUrl = "https://example.invalid/v1", Model = "alias" };
            route.VisionEvidenceIdentity = route.GetVisionIdentity();
            route.VisionProbeResult = true;
            Assert.AreEqual(expected: true, actual: route.ResolveVision());
            route.VisionMetadata = false;
            Assert.AreEqual(expected: false, actual: route.ResolveVision());
            route.VisionOverride = true;
            Assert.AreEqual(expected: true, actual: route.ResolveVision());
            route.Model = "other";
            Assert.IsNull(anObject: route.ResolveVision());
        }

        [Test]
        public void LocalEndpointVision_ResetsWhenPathOrFileFingerprintChanges()
        {
            LlmEndpointDescriptor route = new()
            {
                EndpointId = "local", Kind = LlmEndpointKind.LlmUnity, Model = "same-alias", LocalModelPath = "vision.gguf"
            };
            route.UpdateVisionLocalModelFingerprint(fingerprint: "first-file");
            route.VisionEvidenceIdentity = route.GetVisionIdentity();
            route.VisionProbeResult = true;
            route.VisionOverride = true;
            Assert.AreEqual(expected: true, actual: route.ResolveVision());
            route.UpdateVisionLocalModelFingerprint(fingerprint: "replacement");
            Assert.IsNull(anObject: route.ResolveVision());
            route.VisionOverride = true;
            route.LocalModelPath = "text.gguf";
            Assert.IsNull(anObject: route.ResolveVision());
        }

        [Test]
        public void EndpointImageCapabilityPersistsAndClearsOnRouteChanges()
        {
            LlmEndpointDescriptor endpoint = new()
            {
                BaseUrl = "https://example.invalid/v1", Model = "vision-route", SupportsVision = true
            };
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(value: endpoint);
            LlmEndpointDescriptor restored = Newtonsoft.Json.JsonConvert.DeserializeObject<LlmEndpointDescriptor>(value: json);
            Assert.IsTrue(condition: restored.SupportsVision);
            restored.Model = "text-route";
            Assert.IsFalse(condition: restored.SupportsVision);
            restored.SupportsVision = true;
            restored.BaseUrl = "https://other.invalid/v1";
            Assert.IsFalse(condition: restored.SupportsVision);
            Assert.IsFalse(condition: new LlmEndpointDescriptor().SupportsVision);
            Assert.IsTrue(condition: OpenAiHttpOptions.From(source: new OpenAiHttpOptions { SupportsVision = true })
                .SupportsVision);
        }

        [Test]
        public void SuccessfulTestEvidenceMatchesOnlyItsWireConfigurationAndDoesNotSerializeCredentials()
        {
            const string dummy = "dummy-connection-test-key";
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 200, body: Completion(model: "m"));
            DateTimeOffset started = DateTimeOffset.UtcNow;
            LlmConnectionCheckResult answer = Run(http: http, key: dummy);

            Assert.IsTrue(condition: answer.ModelAnswered);
            LlmConnectionVerification proof = answer.Verification;
            Assert.IsNotNull(anObject: proof);
            Assert.That(actual: proof.VerifiedAtUtc, expression: Is.GreaterThanOrEqualTo(expected: started));
            Assert.IsTrue(condition: proof.Matches(baseUrl: Base, model: "m", key: dummy, surface: LlmApiSurface.ChatCompletions));
            Assert.IsFalse(condition: proof.Matches(baseUrl: Base + "/other", model: "m", key: dummy, surface: LlmApiSurface.ChatCompletions));
            Assert.IsFalse(condition: proof.Matches(baseUrl: Base, model: "other", key: dummy, surface: LlmApiSurface.ChatCompletions));
            Assert.IsFalse(condition: proof.Matches(baseUrl: Base, model: "m", key: "", surface: LlmApiSurface.ChatCompletions));
            Assert.IsFalse(condition: proof.Matches(baseUrl: Base, model: "m", key: dummy, surface: LlmApiSurface.Responses));
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(value: new LlmEndpointDescriptor { PassedConnectionTest = proof });
            StringAssert.DoesNotContain(expected: "PassedConnectionTest", actual: json);
            StringAssert.DoesNotContain(expected: dummy, actual: Newtonsoft.Json.JsonConvert.SerializeObject(value: proof));
        }

        [Test]
        public void ModelVerificationKeepsTheTestSourceAndTimeAcrossReloadAndLaterReplies()
        {
            DateTimeOffset testedAt = new(year: 2026, month: 1, day: 2, hour: 3, minute: 4, second: 0, offset: TimeSpan.Zero);
            OpenAiRequestCompatibility compatibility = new();
            compatibility.VerifyModel(surface: LlmApiSurface.ChatCompletions, source: "Test connection", atUtc: testedAt,
                replace: true);
            string saved = Newtonsoft.Json.JsonConvert.SerializeObject(value: compatibility);
            OpenAiRequestCompatibility restored = Newtonsoft.Json.JsonConvert.DeserializeObject<OpenAiRequestCompatibility>(value: saved);
            restored.VerifyModel(surface: LlmApiSurface.ChatCompletions, source: "chat", atUtc: testedAt.AddHours(hours: 1));

            Assert.AreEqual(expected: "Model verified by Test connection at 2026-01-02 03:04 UTC",
                actual: restored.DescribeModelVerification(surface: LlmApiSurface.ChatCompletions));
            Assert.IsEmpty(aString: restored.DescribeModelVerification(surface: LlmApiSurface.Responses));
            restored.ForgetModelVerification();
            Assert.IsEmpty(aString: restored.DescribeModelVerification(surface: LlmApiSurface.ChatCompletions));
        }

        [Test]
        public void QuotedCredentialInProviderError_IsMaskedBeforeThePlayerSeesIt()
        {
            const string dummy = "opaque-fixture-credential";
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 500,
                    body: "{\"error\":{\"message\":\"Incorrect credential opaque-fixture-\\u0063redential\"}}");
            LlmConnectionCheckResult result = Run(http: http, key: dummy);
            Assert.IsFalse(condition: result.Message.Contains(value: dummy), message: "Credential reached the player.");
            StringAssert.Contains(expected: "Incorrect credential [redacted]", actual: result.Message);
        }

        [Test]
        public void EmptyCompletionChoices_DoNotVerifyTheModel()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 200, body: "{\"choices\":[]}");
            Assert.IsFalse(condition: Run(http: http).ModelAnswered);
        }

        [Test]
        public async Task DeclaredMessagesWithKnownModel_ChecksNativeCompletionWithoutAModelList()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 401, body: "")
                .On(route: "messages", status: 200,
                    body: "{\"model\":\"fixture-model\",\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}");
            LlmConnectionCheckResult result = await LlmConnectionCheck.RunAsync(http: http,
                request: new LlmConnectionCheckRequest
                {
                    BaseUrl = "https://native.example.test", Model = "fixture-model", ApiKey = "native-fixture-key",
                    DeclaredApiSurface = LlmApiSurface.AnthropicMessages, InBrowser = true, PageUrl = "https://game.example.test"
                });

            Assert.IsTrue(condition: result.ModelAnswered, message: result.Message);
            Assert.AreEqual(expected: 1, actual: http.Sent.Count);
            Assert.AreEqual(expected: "https://native.example.test/v1/messages", actual: http.Sent[0].Url);
            Assert.AreEqual(expected: "native-fixture-key", actual: http.Sent[0].Headers["x-api-key"]);
            Assert.IsEmpty(aString: http.Sent[0].ApiKey);
            Assert.AreEqual(expected: OpenAiHttpConstants.AnthropicApiVersion, actual: http.Sent[0].Headers["anthropic-version"]);
            Assert.AreEqual(expected: "true", actual: http.Sent[0].Headers["anthropic-dangerous-direct-browser-access"]);
        }

        [Test]
        public void BrowserWithAnExplicitConnectFailure_DoesNotBlameAHiddenKeyReply()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", _ => new LlmConnectionHttpResponse
                { TransportError = "Cannot connect to destination host" });
            LlmConnectionCheckResult result = Run(http: http, browser: true, page: "http://localhost:8000");
            Assert.AreEqual(expected: LlmConnectionProblem.Unreachable, actual: result.Problem);
            StringAssert.Contains(expected: "Nothing answered at " + Base, actual: result.Message);
            StringAssert.DoesNotContain(expected: "CORS", actual: result.Message);
        }

        [Test]
        public void ThreeFacts_AnsweredModel_ReachableKeyAcceptedAnswered_WithItsLatency()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 200, body: Completion(model: "m-1"));

            LlmConnectionCheckResult result = Run(http: http, key: "k");

            Assert.IsTrue(condition: result.ServerReachable);
            Assert.IsTrue(condition: result.KeyAccepted);
            Assert.IsTrue(condition: result.ModelAnswered);
            Assert.GreaterOrEqual(arg1: result.LatencyMs, arg2: 0d);
            StringAssert.StartsWith(expected: "Answered in ", actual: LlmConnectionCheck.ShortVerdict(result: result));
            StringAssert.EndsWith(expected: " s by m-1", actual: LlmConnectionCheck.ShortVerdict(result: result));
        }

        [Test]
        public void ThreeFacts_ModelsListedButTheCompletionFails_ReachableAndKeyAcceptedButNoAnswer()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 500, body: "{\"error\":\"boom\"}");

            LlmConnectionCheckResult result = Run(http: http, key: "k");

            Assert.IsTrue(condition: result.ServerReachable);
            Assert.IsTrue(condition: result.KeyAccepted);
            Assert.IsFalse(condition: result.ModelAnswered);
            Assert.AreEqual(expected: "No reply: 500 server error", actual: LlmConnectionCheck.ShortVerdict(result: result));
        }

        [Test]
        public void ThreeFacts_KeyRejected_ReachableButKeyNotAccepted()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 401, body: "{}");

            LlmConnectionCheckResult result = Run(http: http, baseUrl: "https://provider.example/v1", key: "wrong");

            Assert.IsTrue(condition: result.ServerReachable);
            Assert.IsFalse(condition: result.KeyAccepted);
            Assert.IsFalse(condition: result.ModelAnswered);
            Assert.AreEqual(expected: "No reply: 401 wrong key", actual: LlmConnectionCheck.ShortVerdict(result: result));
        }

        [Test]
        public void ThreeFacts_Unreachable_NothingIsKnownToWork()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models",
                _ => new LlmConnectionHttpResponse { TransportError = "Cannot connect to destination host" });

            LlmConnectionCheckResult result = Run(http: http, key: "k");

            Assert.IsFalse(condition: result.ServerReachable);
            Assert.IsFalse(condition: result.KeyAccepted);
            Assert.IsFalse(condition: result.ModelAnswered);
            Assert.AreEqual(expected: "No reply: cannot reach the server",
                actual: LlmConnectionCheck.ShortVerdict(result: result));
        }

        [Test]
        public void ShortVerdict_NamesATimeoutWithItsSeconds_AndAMissingModel()
        {
            ScriptedHttp late = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", _ => new LlmConnectionHttpResponse { TimedOut = true });
            LlmConnectionCheckResult timedOut = LlmConnectionCheck.RunAsync(request: new LlmConnectionCheckRequest
                { BaseUrl = Base, Model = "m", CompletionTimeoutSeconds = 45 }, http: late).GetAwaiter().GetResult();
            Assert.IsTrue(condition: timedOut.ServerReachable, message: "the model list answered");
            Assert.AreEqual(expected: "Timed out after 45 s", actual: LlmConnectionCheck.ShortVerdict(result: timedOut));

            ScriptedHttp missing = new ScriptedHttp().On(route: "models", status: 200, body: Models("a", "b"))
                .On(route: "chat", status: 404, body: "{\"error\":{\"message\":\"model 'm' not found\"}}");
            Assert.AreEqual(expected: "No reply: model not found",
                actual: LlmConnectionCheck.ShortVerdict(result: Run(http: missing)));
            Assert.AreEqual(expected: "", actual: LlmConnectionCheck.ShortVerdict(result: null));
        }

        [Test]
        public void AServerThatAnswers_IsConnected_AndNamesTheModel()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 200, body: Completion(model: "m"));

            LlmConnectionCheckResult result = Run(http: http);

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: LlmConnectionProblem.None, actual: result.Problem);
            StringAssert.StartsWith(expected: "Connected: 'm' answered in", actual: result.Message);
            Assert.AreEqual(expected: "m", actual: result.Model);
            Assert.AreEqual(expected: Base, actual: result.BaseUrl);
            Assert.AreEqual(expected: 1, actual: http.Count(route: "chat"), message: "one test completion");
            StringAssert.Contains(expected: "\"model\":\"m\"", actual: http.Sent[index: 1].JsonBody);
        }

        [Test]
        public void AServerThatFailsTheCompletion_IsNotConnected()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 500, body: "{\"error\":{\"message\":\"out of memory\"}}");

            LlmConnectionCheckResult result = Run(http: http);

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmConnectionProblem.ServerError, actual: result.Problem);
            StringAssert.Contains(expected: "HTTP 500", actual: result.Message);
            StringAssert.Contains(expected: "out of memory", actual: result.Message);
        }

        [TestCase(arg1: "", arg2: LlmConnectionProblem.MissingAddress)]
        [TestCase(arg1: "   ", arg2: LlmConnectionProblem.MissingAddress)]
        [TestCase(arg1: "localhost:1234/v1", arg2: LlmConnectionProblem.InvalidAddress)]
        [TestCase(arg1: "ftp://host/v1", arg2: LlmConnectionProblem.InvalidAddress)]
        [TestCase(arg1: "http://user:pw@host/v1", arg2: LlmConnectionProblem.InvalidAddress)]
        [TestCase(arg1: "http://host/v1?key=1", arg2: LlmConnectionProblem.InvalidAddress)]
        public void ABadAddress_IsRefusedBeforeAnyRequest(string address, LlmConnectionProblem expected)
        {
            ScriptedHttp http = new();

            LlmConnectionCheckResult result = Run(http: http, baseUrl: address);

            Assert.AreEqual(expected: expected, actual: result.Problem);
            Assert.IsNotEmpty(aString: result.Message);
            Assert.AreEqual(expected: 0, actual: http.Sent.Count,
                message: "nothing is sent to an address that is not one");
        }

        [Test]
        public void APastedRoute_IsStrippedFromTheAddress()
        {
            Assert.AreEqual(expected: Base,
                actual: LlmConnectionCheck.NormalizeBaseUrl(baseUrl: " " + Base + "/chat/completions/ "));
            Assert.AreEqual(expected: Base, actual: LlmConnectionCheck.NormalizeBaseUrl(baseUrl: Base + "/models"));
            Assert.AreEqual(expected: Base, actual: LlmConnectionCheck.NormalizeBaseUrl(baseUrl: Base + "/"));
            Assert.AreEqual(expected: Base + "/models",
                actual: LlmConnectionCheck.RouteUrl(baseUrl: Base + "/", route: "/models"));
        }

        [Test]
        public void NothingAnswering_OnADesktop_SaysNoServerRunsThere()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models",
                _ => new LlmConnectionHttpResponse { TransportError = "Cannot connect to destination host" });

            LlmConnectionCheckResult result = Run(http: http);

            Assert.AreEqual(expected: LlmConnectionProblem.Unreachable, actual: result.Problem);
            StringAssert.Contains(expected: "Nothing answered at " + Base, actual: result.Message);
            StringAssert.Contains(expected: "refused", actual: result.Message);
            StringAssert.DoesNotContain(expected: "CORS", actual: result.Message,
                message: "no browser rule on a desktop");
            Assert.AreEqual(expected: 0, actual: http.Count(route: "chat"));
        }

        [Test]
        public void NothingAnswering_InABrowser_NamesCorsAndTheProxy()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models",
                _ => new LlmConnectionHttpResponse { TransportError = "Unknown Error" });

            LlmConnectionCheckResult result = Run(http: http, browser: true, page: "http://localhost:8000/index.html");

            Assert.AreEqual(expected: LlmConnectionProblem.BrowserBlockedOrUnreachable, actual: result.Problem);
            StringAssert.Contains(expected: "CORS", actual: result.Message);
            StringAssert.Contains(expected: "tools/G11Proxy", actual: result.Message);
            StringAssert.Contains(expected: "--upstream " + Base, actual: result.Message);
        }

        [Test]
        public void AnUnknownHost_IsNamed()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models",
                _ => new LlmConnectionHttpResponse { TransportError = "Cannot resolve destination host" });

            LlmConnectionCheckResult result = Run(http: http, baseUrl: "http://no-such-box:8080/v1");

            Assert.AreEqual(expected: LlmConnectionProblem.HostNotFound, actual: result.Problem);
            StringAssert.Contains(expected: "no-such-box", actual: result.Message);
        }

        [Test]
        public void ACompletionThatTimesOut_SaysToTryAgain_AndTheModelListThatTimesOut_SaysNothingAnswered()
        {
            ScriptedHttp slowAnswer = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat",
                    _ => new LlmConnectionHttpResponse { TimedOut = true, TransportError = "Request timeout" });
            ScriptedHttp slowList = new ScriptedHttp().On(route: "models",
                _ => new LlmConnectionHttpResponse { TimedOut = true });

            LlmConnectionCheckResult answer = Run(http: slowAnswer);
            LlmConnectionCheckResult list = Run(http: slowList);

            Assert.AreEqual(expected: LlmConnectionProblem.Timeout, actual: answer.Problem);
            StringAssert.Contains(expected: "45 seconds", actual: answer.Message);
            StringAssert.Contains(expected: "try again", actual: answer.Message);
            Assert.AreEqual(expected: LlmConnectionProblem.Timeout, actual: list.Problem);
            StringAssert.Contains(expected: "Nothing answered at " + Base + " within 10 seconds", actual: list.Message);
        }

        [Test]
        public void A401_WithoutAKey_AsksForOne_AndWithAKey_SaysItWasRefused()
        {
            ScriptedHttp noKey =
                new ScriptedHttp().On(route: "models", status: 401, body: "{\"error\":\"unauthorized\"}");
            ScriptedHttp wrongKey =
                new ScriptedHttp().On(route: "models", status: 401, body: "{\"error\":\"unauthorized\"}");

            LlmConnectionCheckResult asked = Run(http: noKey, baseUrl: "https://provider.example/v1");
            LlmConnectionCheckResult refused = Run(http: wrongKey, baseUrl: "https://provider.example/v1", key: "sk-wrong");

            Assert.AreEqual(expected: LlmConnectionProblem.KeyRequired, actual: asked.Problem);
            StringAssert.Contains(expected: "wants an API key", actual: asked.Message);
            Assert.AreEqual(expected: LlmConnectionProblem.KeyRefused, actual: refused.Problem);
            StringAssert.Contains(expected: "refused the API key", actual: refused.Message);
            StringAssert.Contains(expected: "HTTP 401", actual: refused.Message);
        }

        [TestCase(401)]
        [TestCase(403)]
        public void LocalAuthorizationRefusalReportsTheServerMessage(int status)
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: status,
                body: "{\"error\":{\"message\":\"Local inference is disabled.\"}}");
            LlmConnectionCheckResult result = Run(http: http, baseUrl: "http://192.168.1.5:1234/v1");
            StringAssert.Contains(expected: "HTTP " + status, actual: result.Message);
            StringAssert.Contains(expected: "Local inference is disabled.", actual: result.Message);
            StringAssert.DoesNotContain(expected: "API key", actual: result.Message);
        }

        [Test]
        public void AKey_IsSentOnBothRequests_AndNoneWhenNoneWasEntered()
        {
            ScriptedHttp withKey = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 200, body: Completion(model: "m"));
            ScriptedHttp withoutKey =
                new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                    .On(route: "chat", status: 200, body: Completion(model: "m"));

            Assert.IsTrue(condition: Run(http: withKey, key: " sk-1 ").Ok);
            Assert.IsTrue(condition: Run(http: withoutKey).Ok);

            Assert.AreEqual(expected: "sk-1", actual: withKey.Sent[index: 0].ApiKey);
            Assert.AreEqual(expected: "sk-1", actual: withKey.Sent[index: 1].ApiKey);
            Assert.AreEqual(expected: "", actual: withoutKey.Sent[index: 0].ApiKey);
            Assert.AreEqual(expected: "", actual: withoutKey.Sent[index: 1].ApiKey);
        }

        [Test]
        public void AModelTheServerDoesNotHave_IsNamedWithWhatItOffers()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("a", "b"))
                .On(route: "chat", status: 404, body: "{\"error\":{\"message\":\"model 'c' not found\"}}");

            LlmConnectionCheckResult result = Run(http: http, model: "c");

            Assert.AreEqual(expected: LlmConnectionProblem.ModelNotFound, actual: result.Problem);
            StringAssert.Contains(expected: "'c'", actual: result.Message);
            StringAssert.Contains(expected: "'a', 'b'", actual: result.Message);
            CollectionAssert.AreEqual(expected: new[] { "a", "b" }, actual: result.Models);
        }

        [Test]
        public void AModelMissingFromTheList_StillConnects_WhenTheServerAnswersForIt()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("qwen.gguf"))
                .On(route: "chat", status: 200, body: Completion(model: "qwen.gguf"));

            LlmConnectionCheckResult result = Run(http: http, model: "anything");

            Assert.IsTrue(condition: result.Ok, message: "a llama.cpp server answers for any name: " + result.Message);
            Assert.AreEqual(expected: "anything", actual: result.Model);
            Assert.AreEqual(expected: "qwen.gguf", actual: result.AnsweredModel);
        }

        [Test]
        public void NoModelEntered_UsesTheOnlyModel_AndAsksToChooseAmongSeveral()
        {
            ScriptedHttp one = new ScriptedHttp().On(route: "models", status: 200, body: Models("only"))
                .On(route: "chat", status: 200, body: Completion(model: "only"));
            ScriptedHttp several = new ScriptedHttp().On(route: "models", status: 200, body: Models("a", "b", "c"));

            LlmConnectionCheckResult picked = Run(http: one, model: "");
            LlmConnectionCheckResult choose = Run(http: several, model: " ");

            Assert.IsTrue(condition: picked.Ok, message: picked.Message);
            Assert.AreEqual(expected: "only", actual: picked.Model);
            Assert.AreEqual(expected: LlmConnectionProblem.ModelMissing, actual: choose.Problem);
            StringAssert.Contains(expected: "'a', 'b', 'c'", actual: choose.Message);
            Assert.AreEqual(expected: 3, actual: choose.Models.Count);
            Assert.AreEqual(expected: 0, actual: several.Count(route: "chat"),
                message: "no completion without a model");
        }

        [Test]
        public void AnHttpsPage_MayNotCallAnHttpServerOnAnotherHost_ButMayCallThisComputer()
        {
            ScriptedHttp blocked = new();
            ScriptedHttp local = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 200, body: Completion(model: "m"));
            ScriptedHttp plainPage = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 200, body: Completion(model: "m"));

            LlmConnectionCheckResult mixed = Run(http: blocked, baseUrl: "http://192.168.1.154:8080/v1", browser: true,
                page: "https://games.example.com/blockworld/");
            LlmConnectionCheckResult loopback = Run(http: local, baseUrl: "http://127.0.0.1:1234/v1", browser: true,
                page: "https://games.example.com/blockworld/");
            LlmConnectionCheckResult http = Run(http: plainPage, baseUrl: "http://192.168.1.154:8080/v1", browser: true,
                page: "http://localhost:8000/");

            Assert.AreEqual(expected: LlmConnectionProblem.MixedContent, actual: mixed.Problem);
            StringAssert.Contains(expected: "mixed content", actual: mixed.Message);
            Assert.AreEqual(expected: 0, actual: blocked.Sent.Count);
            Assert.IsTrue(condition: loopback.Ok, message: loopback.Message);
            Assert.IsTrue(condition: http.Ok, message: http.Message);
            Assert.IsFalse(condition: LlmConnectionCheck.IsMixedContent(pageUrl: "https://a.example/",
                target: new Uri(uriString: "https://b.example/v1")));
        }

        [Test]
        public void AServerWithoutAModelList_StillConnects_ThroughTheCompletion()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 404, body: "")
                .On(route: "chat", status: 200, body: Completion(model: "m"));

            Assert.IsTrue(condition: Run(http: http).Ok);
        }

        [Test]
        public void AnAddressWithoutV1_IsNotAnOpenAiApi_AndTheHintSaysV1()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 404, body: "Not Found")
                .On(route: "chat", status: 404, body: "Not Found");

            LlmConnectionCheckResult result = Run(http: http, baseUrl: "http://127.0.0.1:1234");

            Assert.AreEqual(expected: LlmConnectionProblem.NotOpenAiCompatible, actual: result.Problem);
            StringAssert.Contains(expected: "end in /v1", actual: result.Message);
            StringAssert.Contains(expected: "http://127.0.0.1:1234/v1", actual: result.Message);
        }

        [Test]
        public void AnAnswerThatIsNotAChatCompletion_IsNotAnOpenAiApi()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: "<html>hello</html>")
                .On(route: "chat", status: 200, body: "<html>hello</html>");

            LlmConnectionCheckResult result = Run(http: http);

            Assert.AreEqual(expected: LlmConnectionProblem.NotOpenAiCompatible, actual: result.Problem);
        }

        [Test]
        public void AServerThatRefusesMaxTokens_IsAskedAgainWithoutIt()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("m"))
                .On(route: "chat", status: 400,
                    body: "{\"error\":{\"message\":\"Unsupported parameter: 'max_tokens'\"}}")
                .On(route: "chat", status: 200, body: Completion(model: "m"));

            LlmConnectionCheckResult result = Run(http: http);

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: 2, actual: http.Count(route: "chat"));
            StringAssert.Contains(expected: "max_tokens", actual: http.Sent[index: 1].JsonBody);
            StringAssert.DoesNotContain(expected: "max_tokens", actual: http.Sent[index: 2].JsonBody);
        }

        [Test]
        public void A429_SaysBusy_AndATransportThatThrows_IsNothingAnswering()
        {
            ScriptedHttp busy = new ScriptedHttp().On(route: "models", status: 429, body: "");
            ScriptedHttp throwing = new ScriptedHttp().On(route: "models",
                _ => throw new InvalidOperationException(message: "boom"));

            Assert.AreEqual(expected: LlmConnectionProblem.ServerBusy, actual: Run(http: busy).Problem);
            LlmConnectionCheckResult thrown = Run(http: throwing);
            Assert.AreEqual(expected: LlmConnectionProblem.Unreachable, actual: thrown.Problem);
            StringAssert.Contains(expected: "boom", actual: thrown.Message);
        }

        [Test]
        public void ACancelledCheck_Throws()
        {
            using CancellationTokenSource cancelled = new();
            cancelled.Cancel();

            Assert.CatchAsync<OperationCanceledException>(() => LlmConnectionCheck.RunAsync(
                request: new LlmConnectionCheckRequest { BaseUrl = Base, Model = "m" }, http: new ScriptedHttp(),
                cancellationToken: cancelled.Token));
        }

        [Test]
        public void ListingModels_ReturnsThem_OrSaysWhyNot()
        {
            ScriptedHttp ok = new ScriptedHttp().On(route: "models", status: 200, body: Models("a", "b", "a"));
            ScriptedHttp html =
                new ScriptedHttp().On(route: "models", status: 200, body: "<html>502 Bad Gateway</html>");
            ScriptedHttp locked = new ScriptedHttp().On(route: "models", status: 401, body: "");

            LlmModelListing listed = LlmConnectionCheck
                .ListModelsAsync(http: ok, baseUrl: Base, apiKey: "", timeoutSeconds: 5, inBrowser: false, pageUrl: "")
                .GetAwaiter()
                .GetResult();
            LlmModelListing odd = LlmConnectionCheck
                .ListModelsAsync(http: html, baseUrl: Base, apiKey: "", timeoutSeconds: 5, inBrowser: false,
                    pageUrl: "").GetAwaiter()
                .GetResult();
            LlmModelListing denied = LlmConnectionCheck
                .ListModelsAsync(http: locked, baseUrl: "https://provider.example/v1", apiKey: "", timeoutSeconds: 5, inBrowser: false,
                    pageUrl: "").GetAwaiter()
                .GetResult();

            Assert.IsTrue(condition: listed.Ok);
            CollectionAssert.AreEqual(expected: new[] { "a", "b" }, actual: listed.Models);
            Assert.IsFalse(condition: odd.Ok);
            Assert.AreEqual(expected: LlmConnectionProblem.NotOpenAiCompatible, actual: odd.Problem);
            Assert.AreEqual(expected: LlmConnectionProblem.KeyRequired, actual: denied.Problem);
        }

        [Test]
        public void NamingManyModels_StopsAtEight()
        {
            List<string> many = new();
            for (int index = 0; index < 11; index++) many.Add(item: "m" + index);

            string named = LlmConnectionCheck.NameModels(models: many);

            StringAssert.Contains(expected: "'m7'", actual: named);
            StringAssert.DoesNotContain(expected: "'m8'", actual: named);
            StringAssert.EndsWith(expected: "and 3 more", actual: named);
        }

        [TestCase(arg1: "https://api.anthropic.com", arg2: "https://api.anthropic.com/v1/models", arg3: true)]
        [TestCase(arg1: "https://api.anthropic.com/v1/", arg2: "https://api.anthropic.com/v1/models", arg3: true)]
        [TestCase(arg1: "https://API.ANTHROPIC.COM/models", arg2: "https://API.ANTHROPIC.COM/v1/models", arg3: true)]
        [TestCase(arg1: "https://api.openai.com", arg2: "https://api.openai.com/v1/models", arg3: false)]
        [TestCase(arg1: "https://api.openai.com/v1/models/", arg2: "https://api.openai.com/v1/models", arg3: false)]
        [TestCase(arg1: "https://openrouter.ai/api/v1", arg2: "https://openrouter.ai/api/v1/models", arg3: false)]
        [TestCase(arg1: Base, arg2: Base + "/models", arg3: false)]
        [TestCase(arg1: "https://api.anthropic.com.example/v1", arg2: "https://api.anthropic.com.example/v1/models",
            arg3: false)]
        [TestCase(arg1: "https://proxy.example/anthropic", arg2: "https://proxy.example/anthropic/models", arg3: false)]
        public void ProviderModelDiscovery_SendsTheActualGetWithProviderAuthentication(
            string address, string expectedUrl, bool anthropic)
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200,
                body: "{\"data\":[{\"id\":\"provider-model\",\"type\":\"model\"}],\"has_more\":false}");

            LlmModelListing result = LlmConnectionCheck.ListModelsAsync(http: http, baseUrl: address,
                    apiKey: " provider-key ", timeoutSeconds: 7, inBrowser: false, pageUrl: "")
                .GetAwaiter().GetResult();

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            CollectionAssert.AreEqual(expected: new[] { "provider-model" }, actual: result.Models);
            Assert.AreEqual(expected: 1, actual: http.Sent.Count);
            LlmConnectionHttpRequest sent = http.Sent[index: 0];
            Assert.AreEqual(expected: "GET", actual: sent.Method);
            Assert.AreEqual(expected: expectedUrl, actual: sent.Url);
            Assert.IsNull(anObject: sent.JsonBody);
            Assert.AreEqual(expected: 7, actual: sent.TimeoutSeconds);
            Assert.AreEqual(expected: anthropic ? "" : "provider-key", actual: sent.ApiKey);
            Assert.IsFalse(condition: sent.Headers.ContainsKey(key: "Authorization"));
            if (anthropic)
            {
                Assert.AreEqual(expected: "provider-key", actual: sent.Headers[key: "x-api-key"]);
                Assert.AreEqual(expected: "2026-10-21", actual: sent.Headers[key: "anthropic-version"]);
                Assert.AreEqual(expected: 2, actual: sent.Headers.Count);
            }
            else
            {
                Assert.IsEmpty(collection: sent.Headers,
                    message: "Compatible servers use the transport's Bearer contract.");
            }
        }

        [TestCase(arg: "https://api.anthropic.com")]
        [TestCase(arg: "https://api.openai.com")]
        [TestCase(arg: Base)]
        public void ProviderModelDiscovery_WithoutAKey_SendsNoCredentialAndReportsTheRefusal(string address)
        {
            ScriptedHttp http =
                new ScriptedHttp().On(route: "models", status: 401, body: "{\"error\":\"unauthorized\"}");

            LlmModelListing result = LlmConnectionCheck.ListModelsAsync(http: http, baseUrl: address, apiKey: " ",
                    timeoutSeconds: 0, inBrowser: false, pageUrl: "")
                .GetAwaiter().GetResult();

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: address == Base ? LlmConnectionProblem.ServerError : LlmConnectionProblem.KeyRequired,
                actual: result.Problem);
            Assert.IsEmpty(collection: result.Models);
            Assert.AreEqual(expected: "", actual: http.Sent[index: 0].ApiKey);
            Assert.IsFalse(condition: http.Sent[index: 0].Headers.ContainsKey(key: "x-api-key"));
            Assert.AreEqual(expected: 1, actual: http.Sent[index: 0].TimeoutSeconds);
            Assert.AreEqual(expected: 1, actual: http.Sent.Count);
        }

        [TestCase(arg1: 200, arg2: "<html>not a list</html>", arg3: LlmConnectionProblem.NotOpenAiCompatible)]
        [TestCase(arg1: 200, arg2: "{\"data\":[]}", arg3: LlmConnectionProblem.ModelMissing)]
        [TestCase(arg1: 401, arg2: "{\"data\":[{\"id\":\"must-not-leak\"}]}", arg3: LlmConnectionProblem.KeyRefused)]
        [TestCase(arg1: 403, arg2: "", arg3: LlmConnectionProblem.KeyRefused)]
        [TestCase(arg1: 404, arg2: "", arg3: LlmConnectionProblem.NotOpenAiCompatible)]
        [TestCase(arg1: 429, arg2: "", arg3: LlmConnectionProblem.ServerBusy)]
        [TestCase(arg1: 500, arg2: "", arg3: LlmConnectionProblem.ServerError)]
        [TestCase(arg1: 0, arg2: "", arg3: LlmConnectionProblem.Unreachable)]
        public void ProviderModelDiscovery_ResponsesStayIsolated_AndFailuresNeverReturnPreviousModels(
            int status, string body, LlmConnectionProblem expected)
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("openai-only"))
                .On(route: "models", status: 200, body: Models("anthropic-only"))
                .On(route: "models", status: status, body: body).On(route: "models", status: status, body: body);

            LlmModelListing openai = LlmConnectionCheck.ListModelsAsync(http: http, baseUrl: "https://api.openai.com",
                apiKey: "openai-key",
                timeoutSeconds: 5, inBrowser: false, pageUrl: "").GetAwaiter().GetResult();
            LlmModelListing anthropic = LlmConnectionCheck.ListModelsAsync(http: http,
                baseUrl: "https://api.anthropic.com",
                apiKey: "anthropic-key",
                timeoutSeconds: 5, inBrowser: false, pageUrl: "").GetAwaiter().GetResult();
            foreach (string address in new[] { "https://api.openai.com", "https://api.anthropic.com" })
            {
                LlmModelListing failed = LlmConnectionCheck.ListModelsAsync(http: http, baseUrl: address,
                        apiKey: "refused-key", timeoutSeconds: 5, inBrowser: false, pageUrl: "")
                    .GetAwaiter().GetResult();

                Assert.IsFalse(condition: failed.Ok, message: address);
                Assert.AreEqual(expected: expected, actual: failed.Problem, message: address);
                Assert.IsEmpty(collection: failed.Models, message: address);
                Assert.IsNotEmpty(aString: failed.Message, message: address);
            }

            CollectionAssert.AreEqual(expected: new[] { "openai-only" }, actual: openai.Models);
            CollectionAssert.AreEqual(expected: new[] { "anthropic-only" }, actual: anthropic.Models);
            Assert.AreEqual(expected: "openai-key", actual: http.Sent[index: 0].ApiKey);
            Assert.IsEmpty(collection: http.Sent[index: 0].Headers);
            Assert.AreEqual(expected: "anthropic-key", actual: http.Sent[index: 1].Headers[key: "x-api-key"]);
            Assert.AreNotSame(expected: http.Sent[index: 1].Headers, actual: http.Sent[index: 3].Headers);
            Assert.AreEqual(expected: 4, actual: http.Sent.Count,
                message: "Each listing uses only its own provider response.");
        }

        [Test]
        public void AnthropicConnectionCheck_UsesNativeDiscovery_AndKeepsTheCompatibleCompletionProbe()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("claude-model"))
                .On(route: "chat", status: 200, body: Completion(model: "claude-model"));

            LlmConnectionCheckResult result = Run(http: http, baseUrl: "https://api.anthropic.com", model: "",
                key: " anthropic-key ");

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: "https://api.anthropic.com/v1", actual: result.BaseUrl);
            Assert.AreEqual(expected: "claude-model", actual: result.Model);
            Assert.AreEqual(expected: 2, actual: http.Sent.Count);
            Assert.AreEqual(expected: "GET", actual: http.Sent[index: 0].Method);
            Assert.AreEqual(expected: "https://api.anthropic.com/v1/models", actual: http.Sent[index: 0].Url);
            Assert.AreEqual(expected: "", actual: http.Sent[index: 0].ApiKey);
            Assert.AreEqual(expected: "anthropic-key", actual: http.Sent[index: 0].Headers[key: "x-api-key"]);
            Assert.AreEqual(expected: "2026-10-21", actual: http.Sent[index: 0].Headers[key: "anthropic-version"]);
            Assert.AreEqual(expected: "POST", actual: http.Sent[index: 1].Method);
            Assert.AreEqual(expected: "https://api.anthropic.com/v1/chat/completions", actual: http.Sent[index: 1].Url);
            Assert.AreEqual(expected: "anthropic-key", actual: http.Sent[index: 1].ApiKey);
            Assert.IsEmpty(collection: http.Sent[index: 1].Headers);
            StringAssert.Contains(expected: "\"messages\":", actual: http.Sent[index: 1].JsonBody);
        }

        [Test]
        public async Task DeclaredAnthropicConnectionCheck_UsesNativeMessagesInBrowser()
        {
            ScriptedHttp http = new ScriptedHttp().On(route: "models", status: 200, body: Models("claude-haiku-5-5"))
                .On(route: "messages", status: 200, body: "{\"model\":\"claude-haiku-5-5\",\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}");
            LlmConnectionCheckResult result = await LlmConnectionCheck.RunAsync(http: http,
                request: new LlmConnectionCheckRequest
                {
                    BaseUrl = "https://anthropic-proxy.test",
                    ApiKey = "fixture-auth-value",
                    DeclaredApiSurface = LlmApiSurface.AnthropicMessages,
                    InBrowser = true,
                    PageUrl = "https://game.test"
                });
            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: "https://anthropic-proxy.test/v1/messages", actual: http.Sent[index: 1].Url);
            Assert.AreEqual(expected: "", actual: http.Sent[index: 1].ApiKey);
            foreach (LlmConnectionHttpRequest request in http.Sent)
            {
                Assert.AreEqual(expected: "true", actual: request.Headers[key: "anthropic-dangerous-direct-browser-access"]);
                Assert.AreEqual(expected: "fixture-auth-value", actual: request.Headers[key: "x-api-key"]);
            }
        }

        [TestCase(arg1: "https://api.openai.com/custom", arg2: "https://api.openai.com/custom")]
        [TestCase(arg1: "https://api.anthropic.com/custom", arg2: "https://api.anthropic.com/custom")]
        [TestCase(arg1: "https://proxy.example", arg2: "https://proxy.example")]
        [TestCase(arg1: "https://api.anthropic.com.example", arg2: "https://api.anthropic.com.example")]
        public void ProviderRootNormalization_PreservesCustomPathsAndOtherHosts(string address, string expected)
        {
            Assert.AreEqual(expected: expected, actual: LlmConnectionCheck.NormalizeBaseUrl(baseUrl: address));
        }

        [Test]
        public void TheRememberedServer_RoundTrips_AndHasNoPlaceForAKey()
        {
            LlmRememberedBackend backend = new()
            {
                Mode = LlmExecutionMode.ClientOwnedApi,
                BaseUrl = Base,
                Model = "m",
                NeedsKey = true,
                Temperature = 0.375f, OverrideTemperature = false, MaxTokens = 0, RequestTimeoutSeconds = 21
            };

            string json = backend.ToJson();
            Assert.IsTrue(condition: LlmRememberedBackend.TryParse(json: json, backend: out LlmRememberedBackend back));

            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: back.Mode);
            Assert.AreEqual(expected: Base, actual: back.BaseUrl);
            Assert.AreEqual(expected: "m", actual: back.Model);
            Assert.IsTrue(condition: back.NeedsKey);
            Assert.AreEqual(expected: backend.Temperature, actual: back.Temperature);
            Assert.AreEqual(expected: backend.OverrideTemperature, actual: back.OverrideTemperature);
            Assert.AreEqual(expected: backend.MaxTokens, actual: back.MaxTokens);
            Assert.AreEqual(expected: backend.RequestTimeoutSeconds, actual: back.RequestTimeoutSeconds);
            StringAssert.DoesNotContain(expected: "key\"", actual: json.Replace(oldValue: "needsKey\"", newValue: ""),
                message: "no key field is written");
        }

        [Test]
        public void ARememberedFileWithAKeyAddedByHand_DropsTheKey()
        {
            string json = "{\"schemaVersion\":1,\"mode\":\"ClientOwnedApi\",\"baseUrl\":\"" + Base
                + "\",\"model\":\"m\",\"apiKey\":\"sk-secret\"}";

            Assert.IsTrue(
                condition: LlmRememberedBackend.TryParse(json: json, backend: out LlmRememberedBackend backend));

            StringAssert.DoesNotContain(expected: "sk-secret", actual: backend.ToJson());
            Assert.IsFalse(condition: backend.NeedsKey);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "not json")]
        [TestCase(arg: "{\"schemaVersion\":2,\"mode\":\"ClientOwnedApi\",\"baseUrl\":\"http://h/v1\",\"model\":\"m\"}")]
        [TestCase(arg: "{\"schemaVersion\":1,\"mode\":\"Offline\",\"baseUrl\":\"http://h/v1\",\"model\":\"m\"}")]
        [TestCase(arg: "{\"schemaVersion\":1,\"mode\":\"ClientOwnedApi\",\"baseUrl\":\"http://h/v1\",\"model\":\"\"}")]
        [TestCase(
            arg: "{\"schemaVersion\":1,\"mode\":\"ClientOwnedApi\",\"baseUrl\":\"not an address\",\"model\":\"m\"}")]
        [TestCase(arg: "{\"schemaVersion\":1,\"mode\":\"Bogus\",\"baseUrl\":\"http://h/v1\",\"model\":\"m\"}")]
        public void ABrokenOrUnusableRememberedFile_IsNotUsed(string json)
        {
            Assert.IsFalse(
                condition: LlmRememberedBackend.TryParse(json: json, backend: out LlmRememberedBackend backend));
            Assert.IsNull(anObject: backend);
        }

        [Test]
        public void TheInMemoryStore_SavesLoadsAndForgets()
        {
            InMemoryLlmRememberedBackendStore store = new();
            Assert.IsFalse(condition: store.TryLoad(backend: out _));

            Assert.IsTrue(condition: store.Save(backend: new LlmRememberedBackend { BaseUrl = Base, Model = "m" }));
            Assert.IsTrue(condition: store.TryLoad(backend: out LlmRememberedBackend loaded));
            Assert.AreEqual(expected: "m", actual: loaded.Model);

            store.Clear();
            Assert.IsFalse(condition: store.TryLoad(backend: out _));
        }
    }
}
