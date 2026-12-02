using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    public sealed class LlmExecutionModesEditModeTests
    {
        [TearDown]
        public void TearDownServerManagedHooks()
        {
            ServerManagedAuthorization.ClearProvider();
            ServerManagedAuthorization.ClearRequestHeaderProvider();
        }

        [Test]
        public async Task ClientLimitedDecorator_RejectsAfterRequestLimit()
        {
            CountingClient inner = new();
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 1, maxPromptChars: 0);

            LlmCompletionResult first =
                await limited.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "one" });
            LlmCompletionResult second =
                await limited.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "two" });

            Assert.IsTrue(condition: first.Ok);
            Assert.IsFalse(condition: second.Ok);
            StringAssert.Contains(expected: "request limit", actual: second.Error);
            // ClientLimitExceeded, not QuotaExceeded: this is a LOCAL client-side cap, the backend was
            // never asked, so it must not be presented to the player as an exhausted account quota. See
            // ClientLimitedLlmClientDecorator's class doc and ClientLimitedLlmClientDecoratorEditModeTests.
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: second.ErrorCode);
            Assert.AreEqual(expected: 1, actual: inner.Calls);
        }

        [Test]
        public async Task ClientLimitedDecorator_RejectsPromptOverCharacterLimit()
        {
            CountingClient inner = new();
            ClientLimitedLlmClientDecorator limited = new(inner: inner, maxRequestsPerSession: 0, maxPromptChars: 3);

            LlmCompletionResult result =
                await limited.CompleteAsync(request: new LlmCompletionRequest { UserPayload = "abcd" });

            Assert.IsFalse(condition: result.Ok);
            StringAssert.Contains(expected: "prompt character limit", actual: result.Error);
            // ClientLimitExceeded, not QuotaExceeded: same local-cap distinction as the request-limit case.
            Assert.AreEqual(expected: LlmErrorCode.ClientLimitExceeded, actual: result.ErrorCode);
            Assert.AreEqual(expected: 0, actual: inner.Calls);
        }

        [Test]
        public void RoutingManifest_CanKeepMultipleModesActive()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureOffline();
            LlmRoutingManifest manifest = ScriptableObject.CreateInstance<LlmRoutingManifest>();
            OpenAiHttpLlmSettings http = ScriptableObject.CreateInstance<OpenAiHttpLlmSettings>();
            http.SetRuntimeConfiguration(
                useOpenAiCompatibleHttp: true,
                apiBaseUrl: "https://game.example.com/v1",
                apiKey: "",
                model: "proxy-model",
                executionMode: LlmExecutionMode.ServerManagedApi);

            SetList(manifest: manifest, fieldName: "profiles", value: new List<LlmBackendProfileEntry>
            {
                new()
                {
                    profileId = "offline",
                    kind = LlmBackendKind.Stub,
                    executionMode = LlmExecutionMode.Offline
                },
                new()
                {
                    profileId = "server",
                    kind = LlmBackendKind.ServerManagedApi,
                    executionMode = LlmExecutionMode.ServerManagedApi,
                    httpSettings = http
                }
            });
            SetList(manifest: manifest, fieldName: "routes", value: new List<LlmRoleRouteEntry>
            {
                new() { rolePattern = "Analyzer", profileId = "offline" },
                new() { rolePattern = "SmartChat", profileId = "server" }
            });

            LlmClientRegistry registry = new(logger: GameLoggerUnscopedFallback.Instance, settings: settings);
            registry.SetLegacyFallback(legacy: new StubLlmClient());
            registry.ApplyManifest(manifest: manifest);

            Assert.AreEqual(expected: "offline", actual: registry.ResolveProfileIdForRole(roleId: "Analyzer"));
            Assert.AreEqual(expected: LlmExecutionMode.Offline,
                actual: registry.ResolveExecutionModeForRole(roleId: "Analyzer"));
            Assert.AreEqual(expected: "server", actual: registry.ResolveProfileIdForRole(roleId: "SmartChat"));
            Assert.AreEqual(expected: LlmExecutionMode.ServerManagedApi,
                actual: registry.ResolveExecutionModeForRole(roleId: "SmartChat"));

            Object.DestroyImmediate(obj: http);
            Object.DestroyImmediate(obj: manifest);
            Object.DestroyImmediate(obj: settings);
        }

        [Test]
        public void RouteResolver_ChoosesExactRoleBeforeWildcard()
        {
            LlmRouteTable table = new()
            {
                Profiles = new[]
                {
                    new LlmRouteProfile { ProfileId = "fallback", Mode = LlmExecutionMode.Offline },
                    new LlmRouteProfile { ProfileId = "teacher", Mode = LlmExecutionMode.ServerManagedApi }
                },
                Rules = new[]
                {
                    new LlmRouteRule { RolePattern = "*", ProfileId = "fallback", SortOrder = 0 },
                    new LlmRouteRule { RolePattern = "Teacher", ProfileId = "teacher", SortOrder = 0 }
                }
            };

            LlmRouteResolution teacher = new LlmRouteResolver(table: table).Resolve(roleId: "Teacher");
            LlmRouteResolution other = new LlmRouteResolver(table: table).Resolve(roleId: "Other");

            Assert.AreEqual(expected: "teacher", actual: teacher.Profile.ProfileId);
            Assert.AreEqual(expected: "fallback", actual: other.Profile.ProfileId);
        }

        [Test]
        public void RouteTable_ValidatesDuplicateAndMissingProfiles()
        {
            LlmRouteTable table = new()
            {
                Profiles = new[]
                {
                    new LlmRouteProfile { ProfileId = "same" },
                    new LlmRouteProfile { ProfileId = "same" }
                },
                Rules = new[]
                {
                    new LlmRouteRule { RolePattern = "Teacher", ProfileId = "missing" }
                }
            };

            IReadOnlyList<string> errors = table.Validate();

            Assert.AreEqual(expected: 2, actual: errors.Count);
            StringAssert.Contains(expected: "Duplicate", actual: errors[index: 0]);
            StringAssert.Contains(expected: "missing", actual: errors[index: 1]);
        }

        [Test]
        public void RoutingManifest_ConvertsToPortableRouteTable()
        {
            LlmRoutingManifest manifest = ScriptableObject.CreateInstance<LlmRoutingManifest>();
            SetList(manifest: manifest, fieldName: "profiles", value: new List<LlmBackendProfileEntry>
            {
                new()
                {
                    profileId = "server",
                    kind = LlmBackendKind.ServerManagedApi,
                    executionMode = LlmExecutionMode.ServerManagedApi,
                    contextWindowTokens = 12000
                }
            });
            SetList(manifest: manifest, fieldName: "routes", value: new List<LlmRoleRouteEntry>
            {
                new() { rolePattern = "Teacher", profileId = "server", sortOrder = 5 }
            });

            LlmRouteTable table = manifest.ToRouteTable();

            Assert.AreEqual(expected: 1, actual: table.Profiles.Count);
            Assert.AreEqual(expected: "server", actual: table.Profiles[index: 0].ProfileId);
            Assert.AreEqual(expected: LlmExecutionMode.ServerManagedApi, actual: table.Profiles[index: 0].Mode);
            Assert.AreEqual(expected: 12000, actual: table.Profiles[index: 0].ContextWindowTokens);
            Assert.AreEqual(expected: "Teacher", actual: table.Rules[index: 0].RolePattern);
            Object.DestroyImmediate(obj: manifest);
        }

        [Test]
        public void LlmProviderError_MapsStableCodes()
        {
            Assert.AreEqual(expected: LlmErrorCode.QuotaExceeded,
                actual: LlmProviderError.MapCode(code: "quota_exceeded"));
            Assert.AreEqual(expected: LlmErrorCode.AuthExpired,
                actual: LlmProviderError.MapCode(code: "subscription_required"));
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest,
                actual: LlmProviderError.MapCode(code: "model_not_allowed"));
            Assert.AreEqual(expected: LlmErrorCode.RateLimited, actual: LlmProviderError.MapCode(code: "rate_limited"));
            Assert.AreEqual(expected: LlmErrorCode.ContextLengthExceeded,
                actual: LlmProviderError.MapCode(code: "context_length_exceeded"));
        }

        [Test]
        public void UsageRecord_Add_AggregatesTokenCounts()
        {
            LlmUsageRecord total = new()
            {
                PromptTokens = 10,
                CompletionTokens = 5,
                TotalTokens = 15,
                CacheReadTokens = 8,
                CacheWriteTokens = 4
            };
            total.Add(other: new LlmUsageRecord
            {
                PromptTokens = 3,
                CompletionTokens = 2,
                TotalTokens = 5,
                CacheReadTokens = 7,
                CacheWriteTokens = 6
            });

            Assert.AreEqual(expected: 13, actual: total.PromptTokens);
            Assert.AreEqual(expected: 7, actual: total.CompletionTokens);
            Assert.AreEqual(expected: 20, actual: total.TotalTokens);
            Assert.AreEqual(expected: 15, actual: total.CacheReadTokens);
            Assert.AreEqual(expected: 10, actual: total.CacheWriteTokens);
        }

        [Test]
        public void ToolCallHistory_RecordsLifecycleWithCallId()
        {
            InMemoryLlmToolCallHistory history = new();
            LlmToolCallInfo info = new(traceId: "trace", roleId: "Teacher", callId: "call-1", toolName: "spawn_quiz",
                argumentsJson: "{}");

            history.RecordStarted(evt: new LlmToolCallStarted(info: info));
            history.RecordCompleted(evt: new LlmToolCallCompleted(info: info, resultJson: "{\"ok\":true}",
                durationMs: 12d));

            IReadOnlyList<LlmToolCallRecord> records = history.Snapshot();
            Assert.AreEqual(expected: 2, actual: records.Count);
            Assert.AreEqual(expected: "call-1", actual: records[index: 0].Info.CallId);
            Assert.AreEqual(expected: "completed", actual: records[index: 1].Status);
            Assert.AreEqual(expected: 12d, actual: records[index: 1].DurationMs);
        }

        [Test]
        public async Task ScriptedLlmClient_ReturnsRuleByContextMarker()
        {
            ScriptedLlmClient client = new ScriptedLlmClient()
                .WhenContextContains(marker: "slot=practice", reply: "practice-response")
                .OtherwiseReply(reply: "fallback");

            LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
            {
                SystemPrompt = "## Runtime Context\nslot=practice",
                UserPayload = "hello"
            });

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "practice-response", actual: result.Content);
            Assert.AreEqual(expected: "scripted", actual: result.Model);
        }

        [Test]
        public void ToolResultEnvelope_RoundTripsJson()
        {
            LlmToolResultEnvelope envelope = new()
            {
                ToolName = "spawn_quiz",
                Action = "feedback_only",
                Success = false,
                Score = 0.5f,
                Summary = "Needs retry",
                PayloadJson = "{\"mistakes\":1}"
            };

            Assert.IsTrue(condition: LlmToolResultEnvelope.TryParse(json: envelope.ToJson(),
                envelope: out LlmToolResultEnvelope parsed));
            Assert.AreEqual(expected: "spawn_quiz", actual: parsed.ToolName);
            Assert.AreEqual(expected: "feedback_only", actual: parsed.Action);
            Assert.AreEqual(expected: 0.5f, actual: parsed.Score);
        }

        [Test]
        public void ServerManagedAuthorization_UsesDynamicHeader()
        {
            ServerManagedAuthorization.SetProvider(() => "Bearer runtime-token");

            Assert.AreEqual(expected: "Bearer runtime-token",
                actual: ServerManagedAuthorization.GetAuthorizationHeader());

            ServerManagedAuthorization.ClearProvider();
            Assert.AreEqual(expected: "", actual: ServerManagedAuthorization.GetAuthorizationHeader());
        }

#if COREAI_LLM
        [Test]
        public void ServerManagedLlmClient_ForwardsDynamicAuthorizationHeaderToHttpClient()
        {
            ServerManagedAuthorization.SetProvider(() => "Bearer runtime-token");
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                ServerManagedLlmClient client = new(
                    settings: new TestOpenAiHttpSettings(),
                    coreSettings: settings,
                    logger: GameLoggerUnscopedFallback.Instance);

                FieldInfo clientField = typeof(ServerManagedLlmClient).GetField(
                    name: "_client",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(anObject: clientField);
                object meaiClient = clientField.GetValue(obj: client);
                Assert.IsNotNull(anObject: meaiClient);

                FieldInfo innerClientField = typeof(MeaiLlmClient).GetField(
                    name: "_innerClient",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(anObject: innerClientField);
                object innerClient = innerClientField.GetValue(obj: meaiClient);
                Assert.IsInstanceOf<MeaiOpenAiChatClient>(actual: innerClient);

                FieldInfo settingsField = typeof(MeaiOpenAiChatClient).GetField(
                    name: "_settings",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(anObject: settingsField);
                IOpenAiHttpSettings effectiveSettings =
                    (IOpenAiHttpSettings)settingsField.GetValue(obj: innerClient);

                Assert.AreEqual(expected: "Bearer runtime-token", actual: effectiveSettings.AuthorizationHeader);
                ServerManagedAuthorization.SetProvider(() => "Bearer rotated-token");
                Assert.AreEqual(expected: "Bearer rotated-token", actual: effectiveSettings.AuthorizationHeader);
            }
            finally
            {
                ServerManagedAuthorization.ClearProvider();
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void ServerManagedLlmClient_ComposesDynamicHeadersAsOneSnapshotPerLogicalRequest()
        {
            TestOpenAiHttpSettings sourceSettings = new()
            {
                HeaderProviderImpl = new FixedRequestHeaderProvider(
                    headers: new[]
                    {
                        new KeyValuePair<string, string>(key: "X-Client-Version", value: "7.0.0"),
                        new KeyValuePair<string, string>(key: "X-Shared", value: "settings")
                    },
                    idempotencyKey: "inner-idempotency",
                    requestId: "inner-request")
            };
            CoreAISettingsAsset coreSettings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                ServerManagedLlmClient client = new(
                    settings: sourceSettings,
                    coreSettings: coreSettings,
                    logger: GameLoggerUnscopedFallback.Instance);
                IOpenAiHttpSettings effectiveSettings = GetEffectiveHttpSettings(client: client);

                MutableLessonHeaderProvider dynamicHeaders = new(lessonId: "lesson-a");
                ServerManagedAuthorization.SetProvider(() => "Bearer current-session");
                ServerManagedAuthorization.SetRequestHeaderProvider(provider: dynamicHeaders);

                LlmCompletionRequest logicalRequest = new();
                IReadOnlyList<KeyValuePair<string, string>> first;
                IReadOnlyList<KeyValuePair<string, string>> retry;
                using (BeginHeaderSnapshot(effectiveSettings: effectiveSettings, request: logicalRequest))
                {
                    using (BeginHeaderSnapshot(effectiveSettings: effectiveSettings, request: logicalRequest))
                    using (LlmRequestContext.Begin(agentRoleId: "Teacher", traceId: "trace-a",
                               idempotencyKey: "idem-a"))
                    {
                        first = BuildHeaders(settings: effectiveSettings);
                    }

                    dynamicHeaders.LessonId = "lesson-b";
                    using (BeginHeaderSnapshot(effectiveSettings: effectiveSettings, request: logicalRequest))
                    using (LlmRequestContext.Begin(agentRoleId: "Teacher", traceId: "trace-a",
                               idempotencyKey: "idem-a"))
                    {
                        retry = BuildHeaders(settings: effectiveSettings);
                    }
                }

                Assert.AreEqual(expected: "lesson-a",
                    actual: HeaderValue(headers: first, name: "X-Host-Lesson-Id"));
                Assert.AreEqual(expected: "lesson-a",
                    actual: HeaderValue(headers: retry, name: "X-Host-Lesson-Id"));
                Assert.AreEqual(expected: 1, actual: dynamicHeaders.CallCount,
                    message: "Decorator and transport retries must reuse the first logical-request header snapshot.");
                Assert.AreEqual(expected: "7.0.0", actual: HeaderValue(headers: first, name: "X-Client-Version"));
                Assert.AreEqual(expected: "settings", actual: HeaderValue(headers: first, name: "X-Shared"));
                Assert.AreEqual(expected: "Bearer current-session",
                    actual: HeaderValue(headers: first, name: "Authorization"));
                Assert.IsNull(anObject: HeaderValue(headers: first, name: "Content-Type"));
                Assert.AreEqual(expected: "idem-a", actual: HeaderValue(headers: first, name: "Idempotency-Key"));
                Assert.AreEqual(expected: "trace-a", actual: HeaderValue(headers: first, name: "X-Request-Id"));
                Assert.AreEqual(expected: 1, actual: HeaderCount(headers: first, name: "Authorization"));
                Assert.AreEqual(expected: 1, actual: HeaderCount(headers: first, name: "Idempotency-Key"));
                Assert.AreEqual(expected: 1, actual: HeaderCount(headers: first, name: "X-Request-Id"));

                using (BeginHeaderSnapshot(effectiveSettings: effectiveSettings, request: logicalRequest))
                using (LlmRequestContext.Begin(agentRoleId: "Teacher", traceId: "trace-b", idempotencyKey: "idem-b"))
                {
                    IReadOnlyList<KeyValuePair<string, string>> next = BuildHeaders(settings: effectiveSettings);
                    Assert.AreEqual(expected: "lesson-b",
                        actual: HeaderValue(headers: next, name: "X-Host-Lesson-Id"));
                    Assert.AreEqual(expected: "idem-b", actual: HeaderValue(headers: next, name: "Idempotency-Key"));
                    Assert.AreEqual(expected: "trace-b", actual: HeaderValue(headers: next, name: "X-Request-Id"));
                    Assert.AreEqual(expected: 2, actual: dynamicHeaders.CallCount,
                        message:
                        "A later invocation must sample the current lesson even when the request object is reused.");
                }

                ServerManagedAuthorization.ClearRequestHeaderProvider();
                using (BeginHeaderSnapshot(effectiveSettings: effectiveSettings, request: new LlmCompletionRequest()))
                using (LlmRequestContext.Begin(agentRoleId: "Teacher", traceId: "trace-c", idempotencyKey: "idem-c"))
                {
                    IReadOnlyList<KeyValuePair<string, string>> afterClear = BuildHeaders(settings: effectiveSettings);

                    Assert.IsNull(anObject: HeaderValue(headers: afterClear, name: "X-Host-Lesson-Id"));
                    Assert.AreEqual(expected: "7.0.0",
                        actual: HeaderValue(headers: afterClear, name: "X-Client-Version"));
                    Assert.AreEqual(expected: 2, actual: dynamicHeaders.CallCount);
                }
            }
            finally
            {
                Object.DestroyImmediate(obj: coreSettings);
            }
        }

        private static IDisposable BeginHeaderSnapshot(
            IOpenAiHttpSettings effectiveSettings,
            LlmCompletionRequest request)
        {
            MethodInfo method = effectiveSettings.GetType().GetMethod(
                name: "BeginRequestHeaders",
                bindingAttr: BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: method);
            return (IDisposable)method.Invoke(obj: effectiveSettings, parameters: new object[] { request });
        }

        private static IOpenAiHttpSettings GetEffectiveHttpSettings(ServerManagedLlmClient client)
        {
            FieldInfo clientField = typeof(ServerManagedLlmClient).GetField(
                name: "_client",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: clientField);
            object meaiClient = clientField.GetValue(obj: client);
            Assert.IsNotNull(anObject: meaiClient);

            FieldInfo innerClientField = typeof(MeaiLlmClient).GetField(
                name: "_innerClient",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: innerClientField);
            object innerClient = innerClientField.GetValue(obj: meaiClient);
            Assert.IsInstanceOf<MeaiOpenAiChatClient>(actual: innerClient);

            FieldInfo settingsField = typeof(MeaiOpenAiChatClient).GetField(
                name: "_settings",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: settingsField);
            return (IOpenAiHttpSettings)settingsField.GetValue(obj: innerClient);
        }

        private static IReadOnlyList<KeyValuePair<string, string>> BuildHeaders(IOpenAiHttpSettings settings)
        {
            return MeaiOpenAiChatClient.BuildTransportHeadersForTests(
                url: "https://backend.example.test/v1/chat/completions",
                acceptEventStream: false,
                omitCorsSensitiveCorrelationHeaders: false,
                authorizationHeader: settings.AuthorizationHeader,
                settings: settings,
                log: NullLog.Instance);
        }

        private static string HeaderValue(IReadOnlyList<KeyValuePair<string, string>> headers, string name)
        {
            foreach (KeyValuePair<string, string> header in headers)
                if (string.Equals(a: header.Key, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return header.Value;

            return null;
        }

        private static int HeaderCount(IReadOnlyList<KeyValuePair<string, string>> headers, string name)
        {
            int count = 0;
            foreach (KeyValuePair<string, string> header in headers)
                if (string.Equals(a: header.Key, b: name, comparisonType: StringComparison.OrdinalIgnoreCase))
                    count++;

            return count;
        }
#endif

        [Test]
        public void ScopedMemoryStore_IsolatesByScope()
        {
            InMemoryAgentMemoryStore inner = new();
            ScopedAgentMemoryStoreDecorator scopedA = new(inner: inner,
                scopeProvider: new FixedScopeProvider(userId: "user-a"));
            ScopedAgentMemoryStoreDecorator scopedB = new(inner: inner,
                scopeProvider: new FixedScopeProvider(userId: "user-b"));

            scopedA.AppendChatMessage(roleId: "Teacher", role: "user", content: "hello-a");
            scopedB.AppendChatMessage(roleId: "Teacher", role: "user", content: "hello-b");

            ChatMessage[] aHistory = scopedA.GetChatHistory(roleId: "Teacher");
            ChatMessage[] bHistory = scopedB.GetChatHistory(roleId: "Teacher");

            Assert.AreEqual(expected: "hello-a", actual: aHistory[0].Content);
            Assert.AreEqual(expected: "hello-b", actual: bHistory[0].Content);
        }

        private static void SetList<T>(LlmRoutingManifest manifest, string fieldName, List<T> value)
        {
            typeof(LlmRoutingManifest)
                .GetField(name: fieldName, bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(obj: manifest, value: value);
        }

        private sealed class CountingClient : ILlmClient
        {
            public int Calls { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                System.Threading.CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }
        }

        private sealed class TestOpenAiHttpSettings : IOpenAiHttpSettings
        {
            public IRequestHeaderProvider HeaderProviderImpl { get; set; }

            public string ApiBaseUrl => "https://gateway.example.test/v1";
            public string ApiKey => "";
            public string AuthorizationHeader => "";
            public string Model => "server-managed-model";
            public float Temperature => 0.2f;
            public int RequestTimeoutSeconds => 30;
            public int MaxTokens => 512;
            public bool LogLlmInput => false;
            public bool LogLlmOutput => false;
            public bool EnableHttpDebugLogging => false;
            public IRequestHeaderProvider HeaderProvider => HeaderProviderImpl;
        }

#if COREAI_LLM
        private sealed class FixedRequestHeaderProvider : IRequestHeaderProvider
        {
            private readonly IReadOnlyList<KeyValuePair<string, string>> _headers;

            public FixedRequestHeaderProvider(
                IReadOnlyList<KeyValuePair<string, string>> headers,
                string idempotencyKey,
                string requestId)
            {
                _headers = headers;
                IdempotencyKey = idempotencyKey;
                RequestId = requestId;
            }

            public IReadOnlyList<KeyValuePair<string, string>> GetHeaders()
            {
                return _headers;
            }

            public string IdempotencyKey { get; }

            public string RequestId { get; }
        }

        private sealed class MutableLessonHeaderProvider : IRequestHeaderProvider
        {
            public MutableLessonHeaderProvider(string lessonId)
            {
                LessonId = lessonId;
            }

            public string LessonId { get; set; }

            public int CallCount { get; private set; }

            public IReadOnlyList<KeyValuePair<string, string>> GetHeaders()
            {
                CallCount++;
                return new[]
                {
                    new KeyValuePair<string, string>(key: "X-Host-Lesson-Id", value: LessonId),
                    new KeyValuePair<string, string>(key: "X-Shared", value: "dynamic-must-not-override-settings"),
                    new KeyValuePair<string, string>(key: "Authorization", value: "Bearer forbidden"),
                    new KeyValuePair<string, string>(key: "content-type", value: "text/plain"),
                    new KeyValuePair<string, string>(key: "Idempotency-Key", value: "forbidden-idempotency"),
                    new KeyValuePair<string, string>(key: "X-Request-Id", value: "forbidden-request")
                };
            }

            public string IdempotencyKey => "forbidden-provider-idempotency";

            public string RequestId => "forbidden-provider-request";
        }
#endif

        private sealed class FixedScopeProvider : IAgentMemoryScopeProvider
        {
            private readonly string _userId;

            public FixedScopeProvider(string userId)
            {
                _userId = userId;
            }

            public AgentMemoryScope GetScope(string roleId)
            {
                return new AgentMemoryScope(tenantId: "", userId: _userId, sessionId: "session-1", topicId: "topic-1");
            }
        }

        private sealed class InMemoryAgentMemoryStore : IAgentMemoryStore
        {
            private readonly Dictionary<string, List<ChatMessage>> _history = new();
            private readonly Dictionary<string, AgentMemoryState> _memory = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                return _memory.TryGetValue(key: roleId, value: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                _memory[key: roleId] = state;
            }

            public void Clear(string roleId)
            {
                _memory.Remove(key: roleId);
                _history.Remove(key: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
                _history.Remove(key: roleId);
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                if (!_history.TryGetValue(key: roleId, value: out List<ChatMessage> list))
                {
                    list = new List<ChatMessage>();
                    _history[key: roleId] = list;
                }

                list.Add(item: new ChatMessage(role: role, content: content));
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                if (!_history.TryGetValue(key: roleId, value: out List<ChatMessage> list)) return null;

                return list.ToArray();
            }
        }
    }
}
