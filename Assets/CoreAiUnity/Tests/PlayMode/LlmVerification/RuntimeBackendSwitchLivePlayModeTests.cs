using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// LIVE runtime backend switch: the scope boots in Offline mode, then
    /// <see cref="CoreAiBackend.ApplyHttpApi"/> retargets it at the configured local/CI
    /// OpenAI-compatible server and the very next request must round-trip through the real model.
    /// Uses the same env/file/asset resolution as the rest of the live suite.
    /// </summary>
    public sealed class RuntimeBackendSwitchLivePlayModeTests
    {
        // WHY: a 180 s health probe + a 180 s orchestrated turn = 360 s after a one-frame scope boot; 420 s
        // leaves the 20 s LiveTestRequestScope reserve plus margin (the former 300 s could not hold both waits).
        private const int TestTimeoutMs = 420_000;

        private CoreAISettingsAsset _previousInstance;
        private CoreAISettingsAsset _settings;
        private GameObject _scopeGo;
        private LiveTestRequestScope _requests;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _requests = new LiveTestRequestScope(frameworkTimeoutMilliseconds: TestTimeoutMs);
            _previousInstance = CoreAISettingsAsset.Instance;
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings.ConfigureOffline();
            CoreAISettingsAsset.SetInstance(settings: _settings);

            _scopeGo = new GameObject(name: "RuntimeBackendSwitchLiveScope");
            _scopeGo.SetActive(value: false);
            CoreAILifetimeScope scope = _scopeGo.AddComponent<CoreAILifetimeScope>();
            typeof(CoreAILifetimeScope)
                .GetField(name: "coreAiSettings", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(obj: scope, value: _settings);
            // WHY: the default Persistent mode appended every SmartChat turn of this fixture to the
            // developer's own Application.persistentDataPath/CoreAI/AgentMemory/SmartChat.history.jsonl,
            // which the demo scene and its live tests then replayed to the model as context. The switch
            // under test needs no storage that outlives the process.
            scope.SetAgentMemoryPersistenceMode(mode: AgentMemoryPersistenceMode.SessionOnly);
            _scopeGo.SetActive(value: true);

            CoreAi.Invalidate();
            yield return null;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            // WHY: a framework timeout skips the test body's cleanup; cancel and let the abandoned turn unwind
            // before the client is disposed.
            if (_requests != null)
            {
                yield return _requests.CancelAllAndDrain();
                _requests = null;
            }

            if (_scopeGo != null) Object.Destroy(obj: _scopeGo);

            CoreAISettingsAsset.SetInstance(settings: _previousInstance);
            CoreAi.Invalidate();
            if (_settings != null) Object.Destroy(obj: _settings);

            yield return null;
        }

        [UnityTest]
        [Timeout(timeout: TestTimeoutMs)]
        public IEnumerator OfflineScope_SwitchedToLiveHttp_AnswersThroughRealModel()
        {
            PlayModeOpenAiTestConfig.ResolvedConfig config = PlayModeOpenAiTestConfig.Resolve(modelOverride: null);
            if (!config.IsComplete) Assert.Ignore(message: PlayModeOpenAiTestConfig.BuildIgnoreReason(config: config));

            // Boot state: offline stub answers.
            Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: CoreAiBackend.Status.Mode);

            // Runtime switch to the live server (no scene reload, no container rebuild).
            bool live = CoreAiBackend.ApplyHttpApi(baseUrl: config.BaseUrl, apiKey: config.ApiKey, model: config.Model,
                timeoutSeconds: 120);
            Assert.IsTrue(condition: live, message: "Switch must hot-swap the active client.");
            Assert.AreEqual(expected: LlmExecutionMode.ClientOwnedApi, actual: CoreAiBackend.Status.Mode);

            // Health probe round-trips through the real model.
            CancellationTokenSource cts = _requests.CreateCancellation();
            Task<CoreAiBackendHealth> verify =
                _requests.Track(task: CoreAiBackend.VerifyAsync(timeoutSeconds: 120, cancellationToken: cts.Token));
            yield return PlayModeTestAwait.WaitTask(task: verify, timeoutSeconds: _requests.Cap(desiredSeconds: 180f),
                operationName: "live health probe", cancellationOnTimeout: cts);
            Assert.IsTrue(condition: verify.Result.Ok,
                message: $"Health probe must pass against the live backend. Error: {verify.Result.Error}");
            Assert.Greater(arg1: verify.Result.LatencyMs, arg2: 0);
            Debug.Log(message: $"[RuntimeBackendSwitch] Live probe OK in {verify.Result.LatencyMs:F0} ms " +
                               $"({verify.Result.Model})");

            // A real orchestrated request through the swapped backend.
            Task<string> ask = _requests.Track(task: CoreAi.OrchestrateAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.SmartChat,
                Hint = "Reply with the single word: pong",
                // WHY the budget matches the health probe above and not a "one word costs little"
                // estimate: thinking counts toward max_tokens on OpenAI-compatible servers, so a
                // reasoning model spends the whole 512 in reasoning_content and the orchestrator
                // correctly returns EmptyResponse. The assertion below then blames the product for
                // what was a budget the test itself set too low. CoreAiBackend.VerifyAsync already
                // settled this with 128000 and the rule it states: an empty visible answer AFTER a
                // generous budget is the real failure signal. This test now applies that same rule.
                MaxOutputTokens = 128000
            }, cancellationToken: cts.Token));
            yield return PlayModeTestAwait.WaitTask(task: ask, timeoutSeconds: _requests.Cap(desiredSeconds: 180f),
                operationName: "live orchestrated turn", cancellationOnTimeout: cts);

            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: ask.Result),
                message: "The live model must produce a non-empty answer after the runtime switch.");
            Debug.Log(message: $"[RuntimeBackendSwitch] Live answer: {ask.Result}");
        }
    }

#if COREAI_LLM && (!UNITY_WEBGL || UNITY_EDITOR)
    /// <summary>
    /// Explicit, paid live proof that three synthetic students reuse one real CoreAI agent prefix while their
    /// request-specific instructions remain in the volatile tail.
    /// </summary>
    public sealed class PromptCacheLivePlayModeTests
    {
        private const string RoleId = "PromptCacheTeacherLiveProbe";
        private const int AttemptCount = 3;

        // WHY: three sequential 95 s turns + two 1.25 s cache-publish delays = ~288 s over an HTTP-only
        // backend (no GGUF load); 360 s leaves the 20 s LiveTestRequestScope reserve plus margin.
        private const int TestTimeoutMs = 360_000;

        private LiveTestRequestScope _requests;
        private PlayModeProductionLikeLlmHandle _handle;
        private CoreAISettingsAsset _settings;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _requests = new LiveTestRequestScope(frameworkTimeoutMilliseconds: TestTimeoutMs);
            yield break;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            // WHY: a framework timeout skips the test body's cleanup; cancel and let the abandoned turn unwind
            // before the client is disposed.
            if (_requests != null)
            {
                yield return _requests.CancelAllAndDrain();
                _requests = null;
            }

            _handle?.Dispose();
            _handle = null;
            if (_settings != null)
            {
                Object.Destroy(obj: _settings);
                _settings = null;
            }
        }

        [UnityTest]
        [Timeout(timeout: TestTimeoutMs)]
        public IEnumerator ThreeDifferentStudentTails_ReuseStableRolePrefix_ByThirdRequest()
        {
            if (!PlayModeOpenAiTestConfig.IsPromptCacheProbeEnabled())
                Assert.Ignore(
                    message: $"Paid prompt-cache probe is disabled. Set " +
                             $"{PlayModeOpenAiTestConfig.EnvPromptCacheProbe}=true after configuring the live endpoint.");

            if (!PlayModeProductionLikeLlmFactory.TryCreate(
                    explicitPreference: PlayModeProductionLikeLlmBackend.OpenAiCompatibleHttp,
                    openAiTemperature: 0f,
                    openAiTimeoutSeconds: 90,
                    handle: out PlayModeProductionLikeLlmHandle handle,
                    ignoreReason: out string ignoreReason))
                Assert.Ignore(message: ignoreReason);

            // WHY: handle and settings are released in [UnityTearDown] after the request drain, never under a
            // still-running turn.
            _handle = handle;

            CapturingLlmClient capturing = new(inner: handle.Client);
            InMemoryAgentTurnTraceSink traceSink = new(capacity: AttemptCount + 2);
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings = settings;
            settings.SetOrchestratorTimeoutSeconds(seconds: 90);

            AgentMemoryPolicy policy = new();
            string stableRolePrompt = BuildLongStableRolePrompt();
            new AgentBuilder(roleId: RoleId, settings: settings)
                .WithMode(mode: AgentMode.ToolsOnly)
                .WithoutChatHistory()
                .WithSystemPrompt(prompt: stableRolePrompt)
                .WithTool(tool: new DelegateLlmTool(
                    name: "lookup_curriculum_standard",
                    description: "Look up a curriculum standard by its stable catalog code.",
                    action: (System.Func<string>)(() => "not used by this probe")))
                // WHY: Reasoning models can spend a 32-token allowance before emitting visible text.
                .WithMaxOutputTokens(tokens: 256)
                .WithMaxToolCallRoundtrips(roundtrips: 1)
                .Build()
                .ApplyToPolicy(policy: policy);

            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore(),
                memoryPolicy: policy,
                settings: settings);
            AiOrchestrator orchestrator = new(
                authority: new SoloAuthorityHost(),
                llm: capturing,
                commandSink: new NullCommandSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: composer,
                memoryStore: new NullAgentMemoryStore(),
                memoryPolicy: policy,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: settings,
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "backend-switch-live-test"),
                traceSink: traceSink);

            string[] tailMarkers = { "synthetic-learner-a", "synthetic-learner-b", "synthetic-learner-c" };
            for (int i = 0; i < AttemptCount; i++)
            {
                CancellationTokenSource cts = _requests.CreateCancellation();
                cts.CancelAfter(delay: System.TimeSpan.FromSeconds(value: 90));
                Task<string> turn = _requests.Track(task: orchestrator.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = RoleId,
                    TraceId = $"prompt-cache-live-{i + 1}",
                    RequestSystemInstructions =
                        $"Runtime student context {tailMarkers[i]}; progress checkpoint {i + 1}. " +
                        "This synthetic value must remain after the shared prefix.",
                    Hint = $"Synthetic student turn {i + 1}: reply with the single word OK.",
                    ForcedToolMode = LlmToolChoiceMode.None,
                    MaxOutputTokens = 256,
                    MaxToolCallRoundtrips = 1
                }, cancellationToken: cts.Token));

                yield return PlayModeTestAwait.WaitTask(task: turn, timeoutSeconds: _requests.Cap(desiredSeconds: 95f),
                    operationName: $"prompt-cache live request {i + 1}", cancellationOnTimeout: cts);
                Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: turn.Result),
                    message: $"Live cache attempt {i + 1} returned no assistant text.");

                if (i + 1 < AttemptCount)
                {
                    // WHY: Some providers publish a new cache entry asynchronously. Keep the delay short and bounded.
                    float delayUntil = Time.realtimeSinceStartup + 1.25f;
                    while (Time.realtimeSinceStartup < delayUntil) yield return null;
                }
            }

            Assert.AreEqual(expected: AttemptCount, actual: capturing.Requests.Count,
                message: "Each synthetic student should produce exactly one top-level CoreAI completion request.");
            string stableSystemPrompt = capturing.Requests[index: 0].SystemPrompt;
            Assert.Greater(arg1: stableSystemPrompt.Length, arg2: 16000,
                message: "The live probe needs a realistically long cache-eligible role/tool prefix.");
            for (int i = 0; i < AttemptCount; i++)
            {
                Assert.IsTrue(condition: string.Equals(
                        a: stableSystemPrompt,
                        b: capturing.Requests[index: i].SystemPrompt,
                        comparisonType: System.StringComparison.Ordinal),
                    message: $"SystemPrompt changed for synthetic student {i + 1}; shared cache reuse is impossible.");
                Assert.IsTrue(condition: capturing.Requests[index: i].ChatHistory != null &&
                                         capturing.Requests[index: i].ChatHistory.Any(message =>
                                             (message.Text ?? "").Contains(value: tailMarkers[i])),
                    message: $"Synthetic student {i + 1} instructions did not reach the volatile history tail.");
            }

            AgentTurnTrace[] traces = traceSink.Snapshot();
            Assert.AreEqual(expected: AttemptCount, actual: traces.Length);
            string diagnostics =
                BuildCacheDiagnostics(handle: handle, traces: traces, prefixChars: stableSystemPrompt.Length);
            Debug.Log(message: "[PromptCacheLive] " + diagnostics);
            Assert.IsTrue(
                condition: traces.Skip(count: 1).Take(count: AttemptCount - 1).Any(trace => trace.CacheReadTokens > 0),
                message: "No provider-reported cache hit by the third request. " + diagnostics +
                         " Check model cache support, exact endpoint/provider pinning, and the configured cohort session_id.");
        }

        private static string BuildLongStableRolePrompt()
        {
            StringBuilder prompt = new();
            prompt.AppendLine(
                value:
                "You are the shared CoreAI curriculum teacher. Apply the stable policy below identically for every learner.");
            for (int i = 0; i < 220; i++)
                prompt.Append(value: "Stable curriculum policy ").Append(value: i.ToString(format: "D3"))
                    .Append(
                        value:
                        ": verify the concept, give one concise answer, preserve safety boundaries, and never infer private learner data.\n");

            prompt.Append(value: "Answer the current user request after all volatile context messages.");
            return prompt.ToString();
        }

        private static string BuildCacheDiagnostics(
            PlayModeProductionLikeLlmHandle handle,
            IReadOnlyList<AgentTurnTrace> traces,
            int prefixChars)
        {
            string baseUrl = handle.ResolvedConfig?.BaseUrl ?? "unknown-endpoint";
            string provider;
            try
            {
                provider = new System.Uri(uriString: baseUrl).Host;
            }
            catch
            {
                provider = "invalid-endpoint";
            }

            string configuredModel = handle.ResolvedConfig?.Model ?? "unknown-model";
            string attempts = string.Join(separator: ", ", values: traces.Select((trace, index) =>
                $"#{index + 1}[servedModel=" +
                $"{(string.IsNullOrWhiteSpace(value: trace.Model) ? "provider-unreported" : trace.Model)}," +
                $"prompt={trace.PromptTokens},completion={trace.CompletionTokens}," +
                $"cacheRead={trace.CacheReadTokens},cacheWrite={trace.CacheWriteTokens}]"));
            return
                $"provider={provider}; configuredModel={configuredModel}; stablePrefixChars={prefixChars}; {attempts}";
        }

        private sealed class CapturingLlmClient : ILlmClient
        {
            private readonly ILlmClient _inner;

            public CapturingLlmClient(ILlmClient inner)
            {
                _inner = inner;
            }

            public List<LlmCompletionRequest> Requests { get; } = new();
            public bool SupportsNativeToolCalling => _inner.SupportsNativeToolCalling;

            public bool SupportsNativeToolCallingForRole(string agentRoleId)
            {
                return _inner.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId);
            }

            public bool SupportsNativeToolCallingForRole(string agentRoleId, string routingProfileId)
            {
                return _inner.SupportsNativeToolCallingForRole(agentRoleId: agentRoleId,
                    routingProfileId: routingProfileId);
            }

            public int? ResolveContextWindowTokensForRole(string agentRoleId, string routingProfileId)
            {
                return _inner.ResolveContextWindowTokensForRole(agentRoleId: agentRoleId,
                    routingProfileId: routingProfileId);
            }

            public void SetTools(IReadOnlyList<ILlmTool> tools)
            {
                _inner.SetTools(tools: tools);
            }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                return _inner.CompleteAsync(request: request, cancellationToken: cancellationToken);
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                await foreach (LlmStreamChunk chunk in _inner.CompleteStreamingAsync(request: request,
                                   cancellationToken: cancellationToken))
                    yield return chunk;
            }
        }

        private sealed class NullCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
#endif
}
