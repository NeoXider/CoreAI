#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Guards OpenAI-compatible transport headers: WebGL player omits CORS-sensitive correlation headers
    /// while keeping Authorization and OpenRouter-specific headers (<see cref="MeaiOpenAiChatClient"/>).
    /// </summary>
    public sealed class MeaiOpenAiChatClientTransportHeadersEditModeTests
    {
        private const string OpenRouterChatUrl = "https://openrouter.ai/api/v1/chat/completions";

        [SetUp]
        public void SetUp()
        {
            LlmAuthContextRegistry.ClearProvider();
        }

        [TearDown]
        public void TearDown()
        {
            LlmAuthContextRegistry.ClearProvider();
        }

        private sealed class StubHttpSettings : IOpenAiHttpSettings
        {
            public IRequestHeaderProvider? HeaderProviderImpl { get; set; }

            public string ApiBaseUrl => "https://openrouter.ai/api/v1";
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => "m";
            public float Temperature => 0f;
            public int RequestTimeoutSeconds => 30;
            public int MaxTokens => 256;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public IRequestHeaderProvider? HeaderProvider => HeaderProviderImpl;
        }

        private sealed class StubAuth : ILlmAuthContextProvider
        {
            public string GetAuthorizationHeader()
            {
                return "";
            }

            public string TenantId => "tenant-a";
            public string UserId => "user-b";
            public string SessionId => "sess-c";
        }

        private sealed class StubHeaderProvider : IRequestHeaderProvider
        {
            private readonly IReadOnlyList<KeyValuePair<string, string>> _extra;
            private readonly string _idem;
            private readonly string _reqId;

            public StubHeaderProvider(
                IReadOnlyList<KeyValuePair<string, string>> extra,
                string idempotencyKey = "hp-idem",
                string requestId = "hp-req-id")
            {
                _extra = extra;
                _idem = idempotencyKey;
                _reqId = requestId;
            }

            public IReadOnlyList<KeyValuePair<string, string>> GetHeaders()
            {
                return _extra;
            }

            public string IdempotencyKey => _idem;
            public string RequestId => _reqId;
        }

        private static string? FirstHeaderValue(IReadOnlyList<KeyValuePair<string, string>> list, string name)
        {
            foreach (KeyValuePair<string, string> kv in list)
                if (string.Equals(a: kv.Key, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return kv.Value;

            return null;
        }

        private static bool HasHeader(IReadOnlyList<KeyValuePair<string, string>> list, string name)
        {
            return FirstHeaderValue(list: list, name: name) != null;
        }

        [Test]
        public void BuildTransportHeaders_OmitCorrelationFalse_IncludesContextAuthAndCorrelationHeaders()
        {
            LlmAuthContextRegistry.SetProvider(provider: new StubAuth());
            StubHttpSettings settings = new()
            {
                HeaderProviderImpl = new StubHeaderProvider(
                    extra: new List<KeyValuePair<string, string>> { new(key: "X-Custom-Ok", value: "1") })
            };

            using (LlmRequestContext.Begin(agentRoleId: "Teacher", traceId: "trace-xyz", idempotencyKey: "idem-abc"))
            {
                List<KeyValuePair<string, string>> list = MeaiOpenAiChatClient.BuildTransportHeadersForTests(
                    url: OpenRouterChatUrl,
                    acceptEventStream: false,
                    omitCorsSensitiveCorrelationHeaders: false,
                    authorizationHeader: "Bearer sk-test",
                    settings: settings,
                    log: NullLog.Instance);

                Assert.IsTrue(condition: HasHeader(list: list, name: OpenAiHttpConstants.HttpRefererHeaderName));
                Assert.AreEqual(expected: "Bearer sk-test",
                    actual: FirstHeaderValue(list: list, name: "Authorization"));
                Assert.AreEqual(expected: "idem-abc", actual: FirstHeaderValue(list: list, name: "Idempotency-Key"));
                Assert.AreEqual(expected: "trace-xyz", actual: FirstHeaderValue(list: list, name: "X-Request-Id"));
                Assert.AreEqual(expected: "Teacher", actual: FirstHeaderValue(list: list, name: "X-Coreai-Role"));
                Assert.AreEqual(expected: "tenant-a", actual: FirstHeaderValue(list: list, name: "X-Tenant-Id"));
                Assert.AreEqual(expected: "user-b", actual: FirstHeaderValue(list: list, name: "X-User-Id"));
                Assert.AreEqual(expected: "sess-c", actual: FirstHeaderValue(list: list, name: "X-Session-Id"));
                Assert.AreEqual(expected: "1", actual: FirstHeaderValue(list: list, name: "X-Custom-Ok"));
                Assert.That(
                    actual: list.Count(kv => string.Equals(a: kv.Key, b: "Idempotency-Key",
                        comparisonType: StringComparison.OrdinalIgnoreCase)),
                    expression: Is.EqualTo(expected: 1),
                    message:
                    "Only LlmRequestContext supplies Idempotency-Key; HeaderProvider must not duplicate when already present.");
            }
        }

        [Test]
        public void BuildTransportHeaders_OmitCorrelationTrue_StripsCorrelation_KeepsAuthAndOpenRouterHeaders()
        {
            LlmAuthContextRegistry.SetProvider(provider: new StubAuth());
            StubHttpSettings settings = new() { HeaderProviderImpl = null };

            using (LlmRequestContext.Begin(agentRoleId: "Teacher", traceId: "trace-xyz", idempotencyKey: "idem-abc"))
            {
                List<KeyValuePair<string, string>> list = MeaiOpenAiChatClient.BuildTransportHeadersForTests(
                    url: OpenRouterChatUrl,
                    acceptEventStream: false,
                    omitCorsSensitiveCorrelationHeaders: true,
                    authorizationHeader: "Bearer sk-test",
                    settings: settings,
                    log: NullLog.Instance);

                Assert.IsTrue(condition: HasHeader(list: list, name: OpenAiHttpConstants.HttpRefererHeaderName));
                Assert.IsTrue(condition: HasHeader(list: list, name: "X-Title"));
                Assert.AreEqual(expected: "Bearer sk-test",
                    actual: FirstHeaderValue(list: list, name: "Authorization"));
                Assert.IsFalse(condition: HasHeader(list: list, name: "Idempotency-Key"));
                Assert.IsFalse(condition: HasHeader(list: list, name: "X-Request-Id"));
                Assert.IsFalse(condition: HasHeader(list: list, name: "X-Coreai-Role"));
                Assert.IsFalse(condition: HasHeader(list: list, name: "X-Tenant-Id"));
                Assert.IsFalse(condition: HasHeader(list: list, name: "X-User-Id"));
                Assert.IsFalse(condition: HasHeader(list: list, name: "X-Session-Id"));
            }
        }

        [Test]
        public void BuildTransportHeaders_OmitCorrelationTrue_FiltersSensitiveNamesFromHeaderProviderGetHeaders()
        {
            StubHttpSettings settings = new()
            {
                HeaderProviderImpl = new StubHeaderProvider(
                    extra: new List<KeyValuePair<string, string>>
                    {
                        new(key: "X-Request-Id", value: "should-drop"),
                        new(key: "Idempotency-Key", value: "should-drop-2"),
                        new(key: "X-Tenant-Id", value: "should-drop-3"),
                        new(key: "X-Client-Keep", value: "ok-value")
                    },
                    idempotencyKey: "hp-idem",
                    requestId: "hp-req")
            };

            List<KeyValuePair<string, string>> list = MeaiOpenAiChatClient.BuildTransportHeadersForTests(
                url: "https://api.openai.com/v1/chat/completions",
                acceptEventStream: false,
                omitCorsSensitiveCorrelationHeaders: true,
                authorizationHeader: null,
                settings: settings,
                log: NullLog.Instance);

            Assert.IsFalse(condition: HasHeader(list: list, name: "X-Request-Id"));
            Assert.IsFalse(condition: HasHeader(list: list, name: "Idempotency-Key"));
            Assert.IsFalse(condition: HasHeader(list: list, name: "X-Tenant-Id"));
            Assert.AreEqual(expected: "ok-value", actual: FirstHeaderValue(list: list, name: "X-Client-Keep"));
            Assert.IsFalse(condition: HasHeader(list: list, name: "HTTP-Referer"));
        }

        [Test]
        public void BuildTransportHeaders_OmitCorrelationTrue_DoesNotAppendHeaderProviderIdempotencyOrRequestId()
        {
            StubHttpSettings settings = new()
            {
                HeaderProviderImpl = new StubHeaderProvider(
                    extra: new List<KeyValuePair<string, string>>(),
                    idempotencyKey: "from-hp-only",
                    requestId: "from-hp-req-only")
            };

            List<KeyValuePair<string, string>> list = MeaiOpenAiChatClient.BuildTransportHeadersForTests(
                url: "https://api.example/v1/chat/completions",
                acceptEventStream: false,
                omitCorsSensitiveCorrelationHeaders: true,
                authorizationHeader: "",
                settings: settings,
                log: NullLog.Instance);

            Assert.IsFalse(condition: HasHeader(list: list, name: "Idempotency-Key"));
            Assert.IsFalse(condition: HasHeader(list: list, name: "X-Request-Id"));
        }

        [Test]
        public void BuildTransportHeaders_OmitCorrelationFalse_AppendsHeaderProviderIdempotencyWhenMissing()
        {
            StubHttpSettings settings = new()
            {
                HeaderProviderImpl = new StubHeaderProvider(
                    extra: new List<KeyValuePair<string, string>>(),
                    idempotencyKey: "from-hp-only",
                    requestId: "from-hp-req-only")
            };

            List<KeyValuePair<string, string>> list = MeaiOpenAiChatClient.BuildTransportHeadersForTests(
                url: "https://api.example/v1/chat/completions",
                acceptEventStream: false,
                omitCorsSensitiveCorrelationHeaders: false,
                authorizationHeader: "",
                settings: settings,
                log: NullLog.Instance);

            Assert.IsTrue(condition: HasHeader(list: list, name: "Idempotency-Key"));
            Assert.That(
                actual: list.Count(kv => string.Equals(a: kv.Key, b: "Idempotency-Key",
                    comparisonType: StringComparison.OrdinalIgnoreCase)),
                expression: Is.EqualTo(expected: 1));
            Assert.AreEqual(expected: "from-hp-only", actual: FirstHeaderValue(list: list, name: "Idempotency-Key"));
            Assert.AreEqual(expected: "from-hp-req-only", actual: FirstHeaderValue(list: list, name: "X-Request-Id"));
        }
    }
}
#endif
