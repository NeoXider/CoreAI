#if COREAI_LLM
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using VContainer;
using VContainer.Unity;
#if UNITY_EDITOR
using UnityEditor;
#endif
using Object = UnityEngine.Object;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// The demo scene's chat against the real endpoint the environment names: a turn streams, Stop cancels
    /// it and the chat recovers. Hard failures are the unambiguous outcomes only — a turn that errors,
    /// completes empty, ignores Stop or never settles after cancellation. Whether partial text was on
    /// screen while a turn was open is reported, not asserted: a live endpoint cannot be made to pace on
    /// demand, and <c>CoreAiChatPanelPacedSseStreamingPlayModeTests</c> decides panel pacing
    /// deterministically. Every persisted SmartChat turn of the scene goes to a test-scoped memory key that
    /// the teardown erases, so the developer's own chat history is neither fed to the model nor touched.
    /// </summary>
    public sealed class CoreAiChatDemoRealModelWebGlPlayModeTests
    {
        [UnityTearDown]
        public IEnumerator ScrubTestScopedHistoryAndUnloadLoadedScenes()
        {
            // WHY: a framework timeout skips the test body's cleanup; cancel and let the abandoned turn unwind
            // before the client is disposed. Only the pacing probe's service request runs on a scope source:
            // panel turns take no token, the panel owns their cancellation, and the scrub below stops and
            // settles them before the unload.
            if (_requests != null)
            {
                yield return _requests.CancelAllAndDrain();
                _requests = null;
            }

            // WHY the scrub precedes the unload: the panel and the scope's stores are reachable only while
            // the scene is loaded, and a turn the test left in flight must settle first — the cancellation
            // an unload triggers still appends the turn's user line to history, after any earlier erase.
            yield return ScrubTestScopedChatHistory();
            // WHY: single-mode scene loads otherwise persist past this test and leak their scope into the
            // rest of the PlayMode run.
            yield return PlayModeSceneSandbox.UnloadToEmptyScene();

            // WHY: a framework timeout during the scene load skips the body's release, which would leave the
            // test memory scope queued for every LifetimeScope built later in the run.
            _extraInstallers?.Dispose();
            _extraInstallers = null;
        }

        private const string LogPrefix = "[CoreAI.Tests.ChatSceneRealModel]";
        private const string SceneName = "CoreAiChatDemo";
        private const string RoleId = "SmartChat";

        private const string LongListPrompt =
            "Write a long numbered list from 1 to 80. Keep each line short, but do not stop early.";

        private const string ReasoningHint =
            "Try Reasoning Mode = Disabled for hybrid-thinking models (some ignore it).";

        // WHY 120 s: the budget phase two already grants a stopped turn (WaitTask after StopAgent), so the
        // timeout path holds the cancel path to the contract this test asserts anyway, not a stricter one.
        // Like every other wait it is capped by LiveTestRequestScope, see SettleBudget.
        private const float StopSettleTimeoutSeconds = 120f;

        // WHY 5 s: once the scope budget is spent the capped settle wait would be zero, which would judge a
        // turn as hung without giving its cancellation a single frame; 5 s matches the WaitTask cancellation
        // grace and fits inside the scope reserve.
        private const float MinSettleSeconds = 5f;

        // WHY 120 s and 3 frames: the pacing probe repeats an unsampled prompt through the panel's own
        // service so the skip message can say how this endpoint paced it. Three polled frames with content
        // while the turn is still open are all that report needs, so the probe stops there instead of
        // waiting for the whole answer; the wait matches the settle budget a stopped turn already gets.
        private const float PacingProbeTimeoutSeconds = 120f;
        private const int PacingProbeOpenFrames = 3;

        // WHY 10 s: the teardown only needs a turn the test left in flight to settle after Stop before the
        // test-scoped history is erased; a turn that ignores Stop for longer has already failed the test.
        private const float TearDownSettleTimeoutSeconds = 10f;

        // WHY: the stream test's worst path is scene load (~20 s) + 90 s first visible wait + 120 s first answer
        // + 240 s cancellable-stream wait + 120 s Stop settle + 120 s pacing probe + 120 s probe settle = ~830 s;
        // 900 s leaves the 20 s LiveTestRequestScope reserve plus margin. Every one of those waits is capped by
        // the scope, so a slower load shortens the last wait instead of reaching the framework abort; only the
        // 5 s settle floor may run into the reserve. The former 600 s could abort mid-probe.
        private const int StreamTestTimeoutMs = 900_000;

        // WHY: scene load (~20 s) + 120 s stopped-turn settle + 10 s unlock + 120 s follow-up answer = ~270 s;
        // 600 s leaves the 20 s reserve plus a wide margin for a cold endpoint.
        private const int StopTestTimeoutMs = 600_000;

        private LiveTestRequestScope _requests;
        private IDisposable _extraInstallers;

        /// <summary>
        /// The memory scope every persisted SmartChat turn of the demo scene is keyed under while a test of
        /// this fixture runs. The scene's scope registers a file-backed store under
        /// <c>Application.persistentDataPath/CoreAI/AgentMemory</c>, and with the default empty scope the
        /// demo, the developer's own Play sessions and every fixture that orchestrates SmartChat share one
        /// <c>SmartChat.history.jsonl</c> — the model then received that whole file as context on each run.
        /// A declared scope digests into a separate file of its own, which the teardown erases.
        /// </summary>
        private static readonly IAgentMemoryScopeProvider TestMemoryScope = new FixedAgentMemoryScopeProvider(
            scope: new AgentMemoryScope(
                tenantId: "CoreAI.Tests.PlayMode",
                userId: "",
                sessionId: nameof(CoreAiChatDemoRealModelWebGlPlayModeTests),
                topicId: ""));

        private CoreAISettingsAsset _sharedSettings;
        private string _sharedSettingsSnapshotJson;

        /// <summary>
        /// A first turn streams to completion, a long second turn is stopped and its bubble stays frozen,
        /// and a third turn answers. Skipped when the endpoint hands a turn over before a frame can sample
        /// it; the Stop contract that needs no sampled stream is pinned by
        /// <see cref="CoreAiChatDemo_RealModel_StopCancelsTheTurnAndChatRecovers"/>.
        /// </summary>
        [UnityTest]
        [Category(name: "RealLlm")]
        [Category(name: "WebGL")]
        [Timeout(timeout: StreamTestTimeoutMs)]
        public IEnumerator CoreAiChatDemo_RealModel_StreamsStopAndRecovers()
        {
            _requests = new LiveTestRequestScope(frameworkTimeoutMilliseconds: StreamTestTimeoutMs);
            DemoChat demo = new();
            yield return OpenDemoChat(demo: demo);
            CoreAiChatPanel panel = demo.Panel;
            CoreAiChatService chatService = demo.ChatService;
            CoreAISettingsAsset settings = demo.Settings;

            // WHY the retarget leaves this alone: streaming is the behaviour under test, and the env vars
            // name an endpoint, not a streaming policy, so an asset with streaming off keeps skipping.
            if (!chatService.IsStreamingEnabled(roleId: RoleId, uiFallback: true))
                Assert.Ignore(
                    message: $"{LogPrefix} Streaming is disabled for {RoleId}. " +
                             $"WebGlNativeStreaming={settings.WebGlNativeStreaming}, EnableStreaming={settings.EnableStreaming}.");

            Debug.Log(
                message: $"{LogPrefix} Starting real-model scene test. " +
                         $"ExecutionMode={settings.ExecutionMode}, BackendType={settings.BackendType}, " +
                         $"BaseUrl={settings.ApiBaseUrl}, Model={settings.ModelName}, " +
                         $"WebGlNativeStreaming={settings.WebGlNativeStreaming}");

            CoreAiChatExternalSubmitOptions options = new() { AppendUserMessageToChat = true };

            const string firstPrompt = "Give a short response about streaming chat.";
            Task<string> firstTask = Submit(panel: panel, message: firstPrompt, options: options);
            StreamingTextProbe firstProbe = new();
            yield return WaitForVisibleStreamingText(
                task: firstTask, panel: panel, chatService: chatService, prompt: firstPrompt, probe: firstProbe,
                timeoutSeconds: _requests.Cap(desiredSeconds: 90f), operationName: "first real-model stream",
                priorTurnCompleted: false);
            Debug.Log(message: $"{LogPrefix} First visible stream: '{TrimForLog(text: firstProbe.Text)}'");
            yield return WaitTask(task: firstTask, timeoutSeconds: _requests.Cap(desiredSeconds: 120f),
                operationName: "first real-model response");
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: firstTask.Result),
                message: $"{LogPrefix} First response is empty.");
            Debug.Log(message: $"{LogPrefix} First final response: '{TrimForLog(text: firstTask.Result)}'");

            Task<string> stopTask = Submit(panel: panel, message: LongListPrompt, options: options);
            StreamingTextProbe stopProbe = new();
            yield return WaitForVisibleStreamingText(
                task: stopTask, panel: panel, chatService: chatService, prompt: LongListPrompt, probe: stopProbe,
                timeoutSeconds: _requests.Cap(desiredSeconds: 240f),
                operationName: "cancellable real-model stream",
                priorTurnCompleted: true);
            if (stopTask.IsCompleted)
                // WHY a skip is affordable here: only the frozen-text check below needs a sampled bubble.
                // Stop, the null result, the unlock and the follow-up turn are pinned without one by
                // CoreAiChatDemo_RealModel_StopCancelsTheTurnAndChatRecovers.
                Assert.Ignore(
                    message:
                    $"{LogPrefix} Real model completed before Stop could cancel it; use a slower model or rerun.");

            Label stoppedLabel = stopProbe.Label;
            string textAtStop = stoppedLabel?.text ?? string.Empty;
            Debug.Log(message: $"{LogPrefix} Stop before text: '{TrimForLog(text: textAtStop)}'");
            panel.StopAgent();
            yield return WaitTask(task: stopTask, timeoutSeconds: _requests.Cap(desiredSeconds: 120f),
                operationName: "stopped real-model response");
            Assert.IsNull(anObject: stopTask.Result,
                message: $"{LogPrefix} Stop should cancel the active turn and return null.");
            yield return WaitUntil(() => !panel.IsBusy, timeoutSeconds: 10f,
                operationName: "chat panel unlock after Stop");
            yield return null;
            yield return null;
            Assert.AreEqual(expected: textAtStop, actual: stoppedLabel?.text ?? string.Empty,
                message: $"{LogPrefix} Streaming text changed after Stop.");
            Debug.Log(message: $"{LogPrefix} Stop cancelled streaming and left chat usable.");

            Task<string> thirdTask = Submit(panel: panel,
                message: "Give a short response showing chat still works.",
                options: options);
            yield return WaitTask(task: thirdTask, timeoutSeconds: _requests.Cap(desiredSeconds: 120f),
                operationName: "third real-model response");
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: thirdTask.Result),
                message: $"{LogPrefix} Third response is empty.");
            Assert.IsFalse(condition: panel.IsBusy,
                message: $"{LogPrefix} Chat panel stayed busy after third response.");
            Debug.Log(message: $"{LogPrefix} Third final response after Stop: '{TrimForLog(text: thirdTask.Result)}'");
        }

        /// <summary>
        /// The Stop contract without a sampled stream: a turn is stopped the frame after it is admitted,
        /// then cancellation, the null result, the unlock, a frozen transcript and a working follow-up
        /// turn are asserted — none of which needs partial text on screen.
        /// </summary>
        [UnityTest]
        [Category(name: "RealLlm")]
        [Category(name: "WebGL")]
        [Timeout(timeout: StopTestTimeoutMs)]
        public IEnumerator CoreAiChatDemo_RealModel_StopCancelsTheTurnAndChatRecovers()
        {
            _requests = new LiveTestRequestScope(frameworkTimeoutMilliseconds: StopTestTimeoutMs);
            // WHY a second test rather than a flag in the first: the streaming test skips whenever the
            // endpoint hands over its whole answer before a frame can sample it, and that skip used to take
            // Stop, the null result, the unlock and the follow-up turn down with it. None of those need a
            // partial render, so they run here on every endpoint the demo can reach at all.
            DemoChat demo = new();
            yield return OpenDemoChat(demo: demo);
            CoreAiChatPanel panel = demo.Panel;

            Debug.Log(
                message: $"{LogPrefix} Starting real-model Stop test. " +
                         $"ExecutionMode={demo.Settings.ExecutionMode}, BackendType={demo.Settings.BackendType}, " +
                         $"BaseUrl={demo.Settings.ApiBaseUrl}, Model={demo.Settings.ModelName}, " +
                         $"Streaming={demo.ChatService.IsStreamingEnabled(roleId: RoleId, uiFallback: GetPanelUiStreaming(panel: panel))}");

            CoreAiChatExternalSubmitOptions options = new() { AppendUserMessageToChat = true };

            Task<string> stopTask = Submit(panel: panel, message: LongListPrompt, options: options);
            // WHY one frame: the turn's first suspension is a Task.Yield before its request is even built,
            // so the frame after admission is the first in which the request can be on the wire, and no
            // model answers eighty lines inside one frame. The panel publishes busy before that yield, so a
            // turn that is not busy here was refused — a refused submit resolves to null at once and would
            // make the null check below vacuous.
            yield return null;
            Assert.IsTrue(condition: panel.IsBusy && !stopTask.IsCompleted,
                message: $"{LogPrefix} The cancellable turn is not in flight: IsBusy={panel.IsBusy}, " +
                         $"TaskStatus={stopTask.Status}, FinalResult='{DescribeCompletedTaskResult(task: stopTask)}'.");

            panel.StopAgent();
            string bubblesAtStop = DescribeAssistantBubbles(panel: panel);
            yield return WaitTask(task: stopTask, timeoutSeconds: _requests.Cap(desiredSeconds: 120f),
                operationName: "stopped real-model response");
            Assert.IsNull(anObject: stopTask.Result,
                message: $"{LogPrefix} Stop should cancel the active turn and return null.");
            yield return WaitUntil(() => !panel.IsBusy, timeoutSeconds: 10f,
                operationName: "chat panel unlock after Stop");
            yield return null;
            yield return null;
            Assert.AreEqual(expected: bubblesAtStop, actual: DescribeAssistantBubbles(panel: panel),
                message: $"{LogPrefix} Assistant text changed after Stop.");
            Debug.Log(message: $"{LogPrefix} Stop cancelled the admitted turn and left chat usable.");

            Task<string> nextTask = Submit(panel: panel,
                message: "Give a short response showing chat still works.",
                options: options);
            yield return WaitTask(task: nextTask, timeoutSeconds: _requests.Cap(desiredSeconds: 120f),
                operationName: "real-model response after Stop");
            Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: nextTask.Result),
                message: $"{LogPrefix} Response after Stop is empty.");
            Assert.IsFalse(condition: panel.IsBusy,
                message: $"{LogPrefix} Chat panel stayed busy after the response that followed Stop.");
            Debug.Log(message: $"{LogPrefix} Final response after Stop: '{TrimForLog(text: nextTask.Result)}'");
        }

        /// <summary>
        /// Loads the demo scene against the endpoint the environment names, keys its persisted SmartChat
        /// data under <see cref="TestMemoryScope"/>, starts it from an empty transcript and store, and hands
        /// back its panel, service and settings; skips the configurations the live demo cannot run under.
        /// </summary>
        private IEnumerator OpenDemoChat(DemoChat demo)
        {
            // WHY before the scene load: CoreAILifetimeScope picks the client TYPE from the asset's
            // ExecutionMode while its container builds, so a base URL and model applied after
            // LoadSceneAsync would reach a client that was already built as LLMUnity or Offline.
            RetargetSharedSettingsFromTestEnvironment();

            // WHY Enqueue rather than CoreAILifetimeScope.SetAgentMemoryScopeProvider: the scene's scope
            // builds its container in Awake while the load completes, so no frame exists in which the test
            // holds the scope unbuilt. VContainer runs the installer queued here after Configure, and a later
            // registration of the same interface is the one the container resolves, so the decorators that
            // key memory, history, transcript and summary all take the test scope. Released as soon as the
            // load returns, so no scope built later in the run inherits it; the teardown releases it when a
            // framework timeout abandons the load, since a body using-block would not run then.
            _extraInstallers =
                LifetimeScope.Enqueue(builder =>
                    builder.RegisterInstance<IAgentMemoryScopeProvider>(instance: TestMemoryScope));
            yield return SceneManager.LoadSceneAsync(sceneName: SceneName, mode: LoadSceneMode.Single);
            _extraInstallers.Dispose();
            _extraInstallers = null;

            yield return null;
            yield return null;

            CoreAiChatPanel panel = Object.FindFirstObjectByType<CoreAiChatPanel>();
            Assert.NotNull(anObject: panel, message: $"{LogPrefix} {SceneName} does not contain CoreAiChatPanel.");

            panel.SetCollapsed(collapsed: false, persist: false);
            yield return WaitForChatService(panel: panel, timeoutSeconds: 10f);

            CoreAiChatService chatService = panel.ChatService;
            if (chatService == null)
                Assert.Ignore(message: $"{LogPrefix} CoreAiChatService is not available in {SceneName}.");

            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
            if (settings == null)
                Assert.Ignore(message: $"{LogPrefix} CoreAISettingsAsset is not available in Resources.");

            // WHY this guard only ever sees the untouched asset: with COREAI_TEST_BASE_URL/MODEL set the
            // asset was retargeted to HTTP before the scene loaded, so an Offline asset plus env vars runs
            // live instead of skipping. The env vars are an explicit per-run instruction, while Offline is
            // the committed default that keeps unattended runs from booting a local model; letting it veto
            // the env vars would leave a CI shell with no way to ever run this test.
            if (settings.ExecutionMode == LlmExecutionMode.Offline || settings.BackendType == LlmBackendType.Offline)
                Assert.Ignore(message: $"{LogPrefix} CoreAISettingsAsset is configured for Offline mode.");

            // WHY the clear on a scope that is already the test's own: a run killed before its teardown
            // leaves the test-scoped files behind, and the panel has by now hydrated them into the
            // transcript — and would hand them to the model as context. The service call settles the
            // history through the scoped store even when the CoreAi facade cannot resolve the scene's scope;
            // ClearChat then drops the bubbles, the summary and the long-term memory the same way the demo's
            // own Clear button does.
            chatService.ClearHistory(roleId: RoleId);
            panel.ClearChat(clearChatHistory: true, clearLongTermMemory: true);
            yield return null;

            demo.Panel = panel;
            demo.ChatService = chatService;
            demo.Settings = settings;
        }

        /// <summary>
        /// Points the shared settings asset at the endpoint named by <c>COREAI_TEST_BASE_URL</c> /
        /// <c>COREAI_TEST_MODEL</c> for the duration of this test; a no-op when neither is set, so the
        /// asset-driven behaviour is untouched for every run that does not set them.
        /// </summary>
        private void RetargetSharedSettingsFromTestEnvironment()
        {
            // WHY this override exists: the demo scene composes its LLM client from the shared
            // Resources/CoreAISettings asset, so this was the one live fixture the COREAI_TEST_* env vars
            // honoured by every other live fixture (PlayModeOpenAiTestConfig) could not reach. A shell that
            // points the live suite at a bridge must reach this test too, without editing the committed asset.
            if (!IsTestEnvironmentEndpointSet()) return;

            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
            if (settings == null)
                Assert.Ignore(
                    message:
                    $"{LogPrefix} {PlayModeOpenAiTestConfig.EnvBaseUrl}/{PlayModeOpenAiTestConfig.EnvModel} are set " +
                    "but CoreAISettingsAsset is not available in Resources; there is no asset to retarget.");

            // WHY the shared resolver and not the raw env values: the sibling fixtures resolve each field
            // as env, then the asset when it already drives HTTP, then the gitignored local file; the same
            // precedence here means one env var (say only the model) completes the way it does everywhere else.
            PlayModeOpenAiTestConfig.ResolvedConfig config = PlayModeOpenAiTestConfig.Resolve();
            if (!config.IsComplete)
                Assert.Ignore(message: $"{LogPrefix} {PlayModeOpenAiTestConfig.BuildIgnoreReason(config: config)}");

            // WHY the snapshot is taken before the first write: an exception between the writes must still
            // hand RestoreSharedSettings a complete pre-test state.
            _sharedSettings = settings;
            _sharedSettingsSnapshotJson = JsonUtility.ToJson(obj: settings);

            string originalBackend = $"{settings.BackendType}/{settings.ExecutionMode}";
            // WHY SetModelResolution rather than SetModelName: the backend and execution mode must flip to
            // HTTP in the same step, otherwise an LLMUnity or Offline asset keeps building its old client
            // and the base URL and model are never read.
            settings.SetModelResolution(
                mode: LlmExecutionMode.ClientOwnedApi,
                backend: LlmBackendType.OpenAiHttp,
                model: config.Model,
                ggufPath: settings.GgufModelPath);
            settings.SetApiBaseUrl(baseUrl: config.BaseUrl);
            settings.SetApiKey(key: config.ApiKey);
#if UNITY_EDITOR
            // WHY: the asset is committed to the repo; a dirty flag would let any later Save Project write
            // the test endpoint into the developer's file.
            EditorUtility.ClearDirty(target: settings);
#endif

            Debug.Log(
                message: $"{LogPrefix} Shared CoreAISettings retargeted for this test from {originalBackend} to " +
                         $"OpenAiHttp/ClientOwnedApi at {config.BaseUrl} with model '{config.Model}'; " +
                         "RestoreSharedSettings puts it back in TearDown.");
        }

        private static bool IsTestEnvironmentEndpointSet()
        {
            return !string.IsNullOrWhiteSpace(
                       value: Environment.GetEnvironmentVariable(variable: PlayModeOpenAiTestConfig.EnvBaseUrl))
                   || !string.IsNullOrWhiteSpace(
                       value: Environment.GetEnvironmentVariable(variable: PlayModeOpenAiTestConfig.EnvModel));
        }

        [TearDown]
        public void RestoreSharedSettings()
        {
            // WHY the restore is unconditional: CoreAISettingsAsset.Instance is the committed, project-wide
            // asset that every later test in the run and the developer's own Play sessions read, and this
            // project disables domain reload on entering play mode, so an in-memory edit outlives both this
            // test and this play session. The retarget therefore has to be undone on every exit — pass,
            // assertion failure, timeout, exception and Assert.Ignore — which is exactly what [TearDown]
            // gives: the Test Framework records the test outcome and then runs it regardless, before
            // [UnityTearDown] unloads the scene. Gating it on the outcome or moving it to the end of the
            // test body would leak the bridge endpoint into everything that runs afterwards.
            //
            // WHY JsonUtility and not the EditorJsonUtility the FastNoLlm smoke uses: this fixture also
            // compiles into the WebGL player (its guard has no !UNITY_WEBGL), and the asset serializes only
            // primitives, strings and enums, so the runtime round-trip restores the identical field set.
            if (_sharedSettings != null && !string.IsNullOrEmpty(value: _sharedSettingsSnapshotJson))
            {
                JsonUtility.FromJsonOverwrite(json: _sharedSettingsSnapshotJson, objectToOverwrite: _sharedSettings);
#if UNITY_EDITOR
                EditorUtility.ClearDirty(target: _sharedSettings);

                string assetPath = AssetDatabase.GetAssetPath(assetObject: _sharedSettings);
                if (!string.IsNullOrEmpty(value: assetPath))
                    // WHY: the committed file is the authority; the reimport guarantees nothing this test
                    // touched survives in memory, even if a future edit adds a field the JSON missed.
                    AssetDatabase.ImportAsset(path: assetPath, options: ImportAssetOptions.ForceUpdate);
#endif
            }

            _sharedSettings = null;
            _sharedSettingsSnapshotJson = null;
        }

        private static Task<string> Submit(
            CoreAiChatPanel panel,
            string message,
            CoreAiChatExternalSubmitOptions options)
        {
            return SubmitInner(panel: panel, message: message, options: options);

            static async Task<string> SubmitInner(
                CoreAiChatPanel panel,
                string message,
                CoreAiChatExternalSubmitOptions options)
            {
                return await panel.SubmitMessageFromExternalAsync(messageText: message, options: options);
            }
        }

        /// <summary>
        /// <see cref="StopSettleTimeoutSeconds"/> capped to what the scope has left, but never below
        /// <see cref="MinSettleSeconds"/>.
        /// </summary>
        private float SettleBudget()
        {
            return Mathf.Max(a: MinSettleSeconds, b: _requests.Cap(desiredSeconds: StopSettleTimeoutSeconds));
        }

        private static IEnumerator WaitForChatService(CoreAiChatPanel panel, float timeoutSeconds)
        {
            float started = Time.realtimeSinceStartup;
            while (panel.ChatService == null && Time.realtimeSinceStartup - started <= timeoutSeconds)
                yield return null;
        }

        private IEnumerator WaitForVisibleStreamingText(
            Task<string> task,
            CoreAiChatPanel panel,
            CoreAiChatService chatService,
            string prompt,
            StreamingTextProbe probe,
            float timeoutSeconds,
            string operationName,
            bool priorTurnCompleted)
        {
            float started = Time.realtimeSinceStartup;
            bool timedOut = false;
            float settleSeconds = 0f;
            while (!task.IsCompleted)
            {
                Label label = GetStreamingLabel(panel: panel);
                string text = label?.text ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(value: text))
                {
                    probe.Label = label;
                    probe.Text = text;
                    yield break;
                }

                if (Time.realtimeSinceStartup - started > timeoutSeconds)
                {
                    timedOut = true;
                    break;
                }

                yield return null;
            }

            if (timedOut)
            {
                // WHY the deadline alone decides nothing: a pending turn with nothing rendered looks the same
                // for a slow first token, a reasoning-only prelude and a product that never surfaces deltas.
                // Stop splits off the hang — a turn that ignores it is the product's. The pacing probe below
                // then repeats the prompt through the same service so the skip message says how this endpoint
                // paced it; it can neither clear nor blame the panel, see JudgeUnsampledTurn.
                StopActiveTurn(panel: panel, task: task, operationName: operationName);
                settleSeconds = SettleBudget();
                float stopIssued = Time.realtimeSinceStartup;
                while (!task.IsCompleted && Time.realtimeSinceStartup - stopIssued <= settleSeconds) yield return null;
            }

            string prelude = timedOut
                ? $"{LogPrefix} No visible streaming text within {timeoutSeconds:0.#}s: {operationName}"
                : $"{LogPrefix} {operationName} completed before any streaming text was visible";
            string diagnostics =
                $"TaskStatus={task.Status}; visibleLabels='{DescribeVisibleLabels(panel: panel)}'; " +
                $"FinalResult='{DescribeCompletedTaskResult(task: task)}'.";
            FailTurnThatBroke(task: task, stoppedAfterTimeout: timedOut, settleSeconds: settleSeconds, prelude: prelude,
                diagnostics: diagnostics);

            if (timedOut && !priorTurnCompleted)
                // WHY no probe yet: nothing has completed on this endpoint, so a model still loading when the
                // wait expired would answer the probe warm and the panel would be blamed for a cold start.
                Assert.Ignore(
                    message:
                    $"{prelude}; the endpoint produced no visible content within the wait and Stop cancelled the turn cleanly. " +
                    $"{diagnostics} The backend may be streaming only reasoning_content or taking too long before the first " +
                    $"visible content token. {ReasoningHint}");

            PacingProbe pacing = new();
            yield return ProbeServicePacing(chatService: chatService,
                panelUiStreaming: GetPanelUiStreaming(panel: panel), prompt: prompt, pacing: pacing);
            JudgeUnsampledTurn(prelude: prelude, diagnostics: diagnostics, pacing: pacing);
        }

        /// <summary>
        /// Fails a turn that never showed partial text for the reasons that are the product's whatever the
        /// endpoint did: it did not settle after Stop, it ended in an error, or it completed with nothing.
        /// </summary>
        private static void FailTurnThatBroke(
            Task<string> task, bool stoppedAfterTimeout, float settleSeconds, string prelude, string diagnostics)
        {
            if (!task.IsCompleted)
                Assert.Fail(
                    message:
                    $"{prelude}; the turn did not settle within {settleSeconds:0.#}s after Stop. {diagnostics} " +
                    "A turn that neither renders text nor honours Stop is a product hang, not a slow endpoint.");

            if (task.IsFaulted || task.IsCanceled)
                Assert.Fail(
                    message: $"{prelude}; the turn ended in an error. {diagnostics} " +
                             "The backend likely failed before the first SSE chunk (for example connection refused/CORS).");

            if (!stoppedAfterTimeout && string.IsNullOrWhiteSpace(value: task.Result))
                Assert.Fail(
                    message: $"{prelude}; the turn completed with no visible assistant content at all. {diagnostics} " +
                             $"The backend likely exhausted generation in reasoning_content and produced no visible assistant content. {ReasoningHint}");
        }

        /// <summary>
        /// Repeats an unsampled prompt through the panel's own service, bypassing the panel, and records how
        /// the service paced it: whether visible content reached the test while the turn was still open,
        /// how many polled frames it stayed open after that (the probe stops at
        /// <see cref="PacingProbeOpenFrames"/>), and when each chunk reached the callback, so content that
        /// arrived only in the completion frame is counted and dated. The record feeds the skip message;
        /// only a probe that ignores cancellation afterwards turns into a verdict.
        /// </summary>
        private IEnumerator ProbeServicePacing(
            CoreAiChatService chatService,
            bool panelUiStreaming,
            string prompt,
            PacingProbe pacing)
        {
            // WHY a scope source: the teardown cancels and drains the probe even when a framework timeout
            // abandons this coroutine mid-probe; the scope disposes it, so this method never does.
            CancellationTokenSource cancellation = _requests.CreateCancellation();
            float probeTimeoutSeconds = _requests.Cap(desiredSeconds: PacingProbeTimeoutSeconds);
            // WHY a stopwatch and not Time.realtimeSinceStartup: the chunk callback may run off the main
            // thread, where Unity's clock throws; this one is readable anywhere and every timestamp in the
            // probe shares it.
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            Task<string> task = _requests.Track(task: chatService.SendMessageSmartAsync(
                userText: prompt,
                roleId: RoleId,
                chunk => pacing.RecordChunk(chunk: chunk, seconds: clock.Elapsed.TotalSeconds),
                uiStreamingOverride: panelUiStreaming,
                ct: cancellation.Token));

            while (!task.IsCompleted)
            {
                if (pacing.ContentChunks > 0)
                {
                    if (pacing.FirstContentSeconds < 0f) pacing.FirstContentSeconds = (float)clock.Elapsed.TotalSeconds;

                    if (++pacing.OpenFramesWithContent >= PacingProbeOpenFrames) break;
                }
                else
                {
                    if (pacing.ReasoningChunks > 0) pacing.OpenFramesWithReasoning++;

                    if (clock.Elapsed.TotalSeconds > probeTimeoutSeconds)
                    {
                        pacing.TimedOut = true;
                        break;
                    }
                }

                yield return null;
            }

            pacing.Seconds = (float)clock.Elapsed.TotalSeconds;
            pacing.OpenAtExit = !task.IsCompleted;
            cancellation.Cancel();
            pacing.SettleSeconds = SettleBudget();
            float cancelled = Time.realtimeSinceStartup;
            while (!task.IsCompleted && Time.realtimeSinceStartup - cancelled <= pacing.SettleSeconds)
                yield return null;

            pacing.Settled = task.IsCompleted;
            pacing.Error = task.IsFaulted ? task.Exception?.GetBaseException().Message : null;
        }

        /// <summary>
        /// Ends the test for a settled turn that never showed partial text. The one verdict the probe can
        /// still return is a hang: a probe that ignored cancellation fails. Everything else is skipped with
        /// the probe's frame counts and arrival times in the message — the probe is a second request, and
        /// what it saw does not carry over to the turn that was not sampled.
        /// </summary>
        private static void JudgeUnsampledTurn(string prelude, string diagnostics, PacingProbe pacing)
        {
            string pacingReport = pacing.Describe();
            if (!pacing.Settled)
                Assert.Fail(
                    message:
                    $"{prelude}; the pacing probe then ignored cancellation for {pacing.SettleSeconds:0.#}s ({pacingReport}), " +
                    $"a hang the product owns. {diagnostics}");

            // WHY a skip whatever the probe saw: a replaying endpoint (a local OpenAI-compatible bridge that
            // generates the whole answer and then plays it back as many SSE events) bursts with a timing of
            // its own on every request — one burst lands between two polled frames, the next is spread over
            // three. A probe that saw content while its turn was open therefore does not show that the
            // panel's turn had anything to show while it was open, and a probe that received every delta in
            // its completion frame does not clear the panel either; from inside the client a flushed stream
            // and a replayed one are the same bytes on the same clock. The split is made where the pacing is
            // controlled: CoreAiChatPanelPacedSseStreamingPlayModeTests hands the same client, service and
            // panel a body whose events are stamped on the test's own clock, and fails when the bubble shows
            // nothing before the last content event was handed out. The counts and times stay in this
            // message so a human reading the run still sees how this endpoint paced.
            Assert.Ignore(
                message: $"{prelude}; the same service then ran this prompt a second time ({pacingReport}). " +
                         "A second request's pacing does not decide whether the panel showed the first one's deltas — " +
                         "a replaying endpoint bursts differently on every request — so this endpoint cannot be sampled " +
                         "mid-stream from a live test; CoreAiChatPanelPacedSseStreamingPlayModeTests decides panel pacing " +
                         $"with a paced body. {diagnostics} {ReasoningHint} Use a slower model or a longer answer to observe streaming.");
        }

        /// <summary>
        /// The panel's own streaming switch, read the way the panel reads it, so the pacing probe asks the
        /// service for the stream the panel would have asked for and never for one it never requested.
        /// </summary>
        private static bool GetPanelUiStreaming(CoreAiChatPanel panel)
        {
            PropertyInfo optionsProperty = typeof(CoreAiChatPanel).GetProperty(
                name: "Options",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            object options = optionsProperty?.GetValue(obj: panel);
            PropertyInfo enableStreaming = options?.GetType().GetProperty(name: "EnableStreaming");
            return enableStreaming?.GetValue(obj: options) is bool enabled ? enabled : true;
        }

        /// <summary>
        /// Erases the test-scoped SmartChat history, summary and long-term memory while the scene is still
        /// loaded, after a turn the test left in flight has been stopped and has settled. Never throws: a
        /// scrub that failed is logged, and the scene unload that follows must still run.
        /// </summary>
        private static IEnumerator ScrubTestScopedChatHistory()
        {
            CoreAiChatPanel panel = Object.FindFirstObjectByType<CoreAiChatPanel>();
            if (panel == null) yield break;

            if (panel.IsBusy)
            {
                panel.StopAgent();
                float stopped = Time.realtimeSinceStartup;
                while (panel.IsBusy && Time.realtimeSinceStartup - stopped <= TearDownSettleTimeoutSeconds)
                    yield return null;

                if (panel.IsBusy)
                    Debug.LogWarning(
                        message:
                        $"{LogPrefix} A turn was still busy {TearDownSettleTimeoutSeconds:0.#}s after Stop in TearDown; " +
                        "its late history write may leave a test-scoped file behind.");
            }

            try
            {
                // WHY both calls: the facade clears history, summary and long-term memory through the scope's
                // decorators but silently does nothing when it cannot resolve the scene's scope; the service
                // reaches the same scoped store directly and settles the history either way.
                CoreAi.ClearContext(roleId: RoleId, clearChatHistory: true, clearLongTermMemory: true);
                panel.ChatService?.ClearHistory(roleId: RoleId);
            }
            catch (Exception ex)
            {
                Debug.LogWarning(message: $"{LogPrefix} Scrubbing the test-scoped chat history failed: {ex.Message}");
            }
        }

        private static void StopActiveTurn(CoreAiChatPanel panel, Task<string> task, string operationName)
        {
            if (panel == null || task == null || task.IsCompleted || !panel.IsBusy) return;

            Debug.LogWarning(
                message: $"{LogPrefix} Stopping active turn after streaming wait timeout: {operationName}.");
            panel.StopAgent();
        }

        private static IEnumerator WaitTask(Task task, float timeoutSeconds, string operationName)
        {
            float started = Time.realtimeSinceStartup;
            while (!task.IsCompleted)
            {
                if (Time.realtimeSinceStartup - started > timeoutSeconds)
                    Assert.Fail(
                        message: $"{LogPrefix} Timeout waiting for {operationName} after {timeoutSeconds:0.#}s.");

                yield return null;
            }

            if (task.IsCanceled) Assert.Fail(message: $"{LogPrefix} Task was canceled: {operationName}.");

            if (task.IsFaulted)
                Assert.Fail(
                    message:
                    $"{LogPrefix} Task faulted during {operationName}: {task.Exception?.GetBaseException().Message}");
        }

        private static IEnumerator WaitUntil(Func<bool> predicate, float timeoutSeconds, string operationName)
        {
            float started = Time.realtimeSinceStartup;
            while (!predicate())
            {
                if (Time.realtimeSinceStartup - started > timeoutSeconds)
                    Assert.Fail(
                        message: $"{LogPrefix} Timeout waiting for {operationName} after {timeoutSeconds:0.#}s.");

                yield return null;
            }
        }

        private static Label GetStreamingLabel(CoreAiChatPanel panel)
        {
            FieldInfo field = typeof(CoreAiChatPanel).GetField(
                name: "_streamingLabel",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            return field?.GetValue(obj: panel) as Label;
        }

        private static VisualElement GetRoot(CoreAiChatPanel panel)
        {
            FieldInfo field = typeof(CoreAiChatPanel).GetField(
                name: "Root",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            return field?.GetValue(obj: panel) as VisualElement;
        }

        private static string DescribeVisibleLabels(CoreAiChatPanel panel)
        {
            VisualElement root = GetRoot(panel: panel);
            if (root == null) return "<no root>";

            List<Label> labels = new();
            root.Query<Label>().ToList(results: labels);
            List<string> texts = new();
            foreach (Label label in labels)
            {
                string text = label?.text;
                if (!string.IsNullOrWhiteSpace(value: text)) texts.Add(item: TrimForLog(text: text));
            }

            return texts.Count == 0 ? "<no labels>" : string.Join(separator: " | ", values: texts);
        }

        /// <summary>Every non-empty assistant bubble in order, for the before/after comparison around Stop.</summary>
        private static string DescribeAssistantBubbles(CoreAiChatPanel panel)
        {
            VisualElement root = GetRoot(panel: panel);
            if (root == null) return "<no root>";

            List<Label> bubbles = new();
            root.Query<Label>(className: "coreai-ai-message").ToList(results: bubbles);
            List<string> texts = new();
            foreach (Label bubble in bubbles)
            {
                string text = bubble?.text;
                if (!string.IsNullOrWhiteSpace(value: text)) texts.Add(item: text);
            }

            return texts.Count == 0 ? "<no assistant bubbles>" : string.Join(separator: " | ", values: texts);
        }

        private static string DescribeCompletedTaskResult(Task<string> task)
        {
            if (task == null) return "<null task>";

            if (!task.IsCompleted) return "<not completed>";

            if (task.IsCanceled) return "<canceled>";

            if (task.IsFaulted) return $"<faulted: {task.Exception?.GetBaseException().Message}>";

            string result = task.Result;
            return string.IsNullOrWhiteSpace(value: result) ? "<empty>" : TrimForLog(text: result);
        }

        private static string TrimForLog(string text)
        {
            if (string.IsNullOrEmpty(value: text)) return string.Empty;

            const int max = 160;
            string normalized = text.Replace(oldValue: "\r", newValue: " ").Replace(oldValue: "\n", newValue: " ");
            return normalized.Length <= max ? normalized : normalized.Substring(startIndex: 0, length: max) + "...";
        }

        private sealed class StreamingTextProbe
        {
            public Label Label;
            public string Text = string.Empty;
        }

        private sealed class DemoChat
        {
            public CoreAiChatPanel Panel;
            public CoreAiChatService ChatService;
            public CoreAISettingsAsset Settings;
        }

        /// <summary>One declared scope for every role, the way a host isolates a learner or a session.</summary>
        private sealed class FixedAgentMemoryScopeProvider : IAgentMemoryScopeProvider
        {
            private readonly AgentMemoryScope _scope;

            public FixedAgentMemoryScopeProvider(AgentMemoryScope scope)
            {
                _scope = scope;
            }

            public AgentMemoryScope GetScope(string roleId)
            {
                return _scope;
            }
        }

        /// <summary>
        /// What the service's second run of an unsampled prompt looked like from the test: chunk counts
        /// and arrival times on the probe's clock, the polled frames the turn stayed open with content or
        /// reasoning, and how the probe ended. Reported in the skip message; only <see cref="Settled"/>
        /// decides anything.
        /// </summary>
        private sealed class PacingProbe
        {
            private readonly object _gate = new();
            private int _contentChunks;
            private int _reasoningChunks;
            private double _firstContentArrivalSeconds = -1d;
            private double _lastContentArrivalSeconds = -1d;

            public int OpenFramesWithContent;
            public int OpenFramesWithReasoning;
            public float FirstContentSeconds = -1f;
            public float Seconds;

            /// <summary>The turn was still open when the probe stopped polling — at the frame cap or the wait's end.</summary>
            public bool OpenAtExit;

            public bool TimedOut;
            public bool Settled;

            /// <summary>How long the probe waited for its cancelled request to settle.</summary>
            public float SettleSeconds;

            public string Error;

            /// <summary>Content deltas that reached the callback so far, including any that arrived in the completion frame.</summary>
            public int ContentChunks
            {
                get
                {
                    lock (_gate)
                    {
                        return _contentChunks;
                    }
                }
            }

            public int ReasoningChunks
            {
                get
                {
                    lock (_gate)
                    {
                        return _reasoningChunks;
                    }
                }
            }

            public double FirstContentArrivalSeconds
            {
                get
                {
                    lock (_gate)
                    {
                        return _firstContentArrivalSeconds;
                    }
                }
            }

            public double LastContentArrivalSeconds
            {
                get
                {
                    lock (_gate)
                    {
                        return _lastContentArrivalSeconds;
                    }
                }
            }

            /// <summary>Records one chunk from the service's callback, on whichever thread it arrives.</summary>
            public void RecordChunk(LlmStreamChunk chunk, double seconds)
            {
                lock (_gate)
                {
                    if (!string.IsNullOrEmpty(value: chunk.ReasoningText)) _reasoningChunks++;

                    if (string.IsNullOrEmpty(value: chunk.Text)) return;

                    _contentChunks++;
                    if (_firstContentArrivalSeconds < 0d) _firstContentArrivalSeconds = seconds;

                    _lastContentArrivalSeconds = seconds;
                }
            }

            public string Describe()
            {
                int contentChunks = ContentChunks;
                string content = FirstContentSeconds >= 0f
                    ? $"first visible content after {FirstContentSeconds:0.#}s, {contentChunks} content chunk(s) by {Seconds:0.#}s"
                    : contentChunks == 0
                        ? $"no visible content within {Seconds:0.#}s"
                        : $"no visible content in any open frame within {Seconds:0.#}s, yet {contentChunks} content delta(s) " +
                          $"reached the callback between {FirstContentArrivalSeconds:0.##}s and {LastContentArrivalSeconds:0.##}s";
                string reasoning = ReasoningChunks == 0
                    ? string.Empty
                    : $", {ReasoningChunks} reasoning delta(s) seen across {OpenFramesWithReasoning} open frame(s)";
                string turn = TimedOut
                    ? "wait expired with the turn still open"
                    : OpenAtExit
                        ? $"turn still open across {OpenFramesWithContent} polled frame(s) with content"
                        : $"turn completed within {OpenFramesWithContent} polled frame(s) of its content";
                string error = Error == null ? string.Empty : $", probe error: {Error}";
                return $"service pacing: {content}{reasoning}, {turn}{error}";
            }
        }
    }
}
#endif
