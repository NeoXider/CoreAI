using System.Collections;
using System.Reflection;
using System.Threading.Tasks;
using CoreAI;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// End-to-end runtime backend switching against a REAL CoreAILifetimeScope (no live LLM needed):
    /// the switch must hot-swap the routed client so the very next orchestrated request uses the new
    /// backend — verified by flipping to the Offline backend with a distinctive custom response.
    /// </summary>
    public sealed class CoreAiBackendSwitchPlayModeTests
    {
        private const string OfflineMarker = "offline-switch-marker-42";

        private CoreAISettingsAsset _previousInstance;
        private CoreAISettingsAsset _settings;
        private GameObject _scopeGo;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _previousInstance = CoreAISettingsAsset.Instance;

            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            // Start OFFLINE with a default (non-custom) response so the switch below is observable.
            _settings.ConfigureOffline();
            CoreAISettingsAsset.SetInstance(settings: _settings);

            _scopeGo = new GameObject(name: "CoreAiBackendSwitchTestScope");
            _scopeGo.SetActive(value: false);
            CoreAILifetimeScope scope = _scopeGo.AddComponent<CoreAILifetimeScope>();
            typeof(CoreAILifetimeScope)
                .GetField(name: "coreAiSettings", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(obj: scope, value: _settings);
            // WHY: the default Persistent mode appended this fixture's SmartChat turns to the developer's
            // own Application.persistentDataPath/CoreAI/AgentMemory/SmartChat.history.jsonl, which the demo
            // scene and its live tests then replayed to the model as context.
            scope.SetAgentMemoryPersistenceMode(mode: AgentMemoryPersistenceMode.SessionOnly);
            _scopeGo.SetActive(value: true);

            CoreAi.Invalidate();
            yield return null; // let Awake build the container
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_scopeGo != null) Object.Destroy(obj: _scopeGo);

            CoreAISettingsAsset.SetInstance(settings: _previousInstance);
            CoreAi.Invalidate();
            if (_settings != null) Object.Destroy(obj: _settings);

            yield return null;
        }

        [UnityTest]
        public IEnumerator Status_WithLiveScope_IsLive()
        {
            CoreAiBackendStatus status = CoreAiBackend.Status;
            Assert.IsTrue(condition: status.IsLive,
                message: "A built CoreAILifetimeScope must make the backend status live.");
            Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: status.Mode);
            yield break;
        }

        [UnityTest]
        public IEnumerator SwitchToOfflineCustomResponse_NextRequestUsesIt()
        {
            bool live = CoreAiBackend.ApplyOffline(useCustomResponse: true, customResponse: OfflineMarker, roles: "*");
            Assert.IsTrue(condition: live, message: "With a live scope the switch must hot-swap the active client.");

            Task<string> ask = CoreAi.OrchestrateAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.SmartChat,
                Hint = "ping"
            });
            yield return WaitTask(task: ask, timeoutSeconds: 30f);

            Assert.IsNotNull(anObject: ask.Result);
            StringAssert.Contains(expected: OfflineMarker, actual: ask.Result,
                message: "The request AFTER the switch must be served by the swapped offline client.");
        }

        [UnityTest]
        public IEnumerator SwitchToUnreachableHttp_VerifyFails_ThenOfflineRecovers()
        {
            // 1) Switch to an unreachable HTTP endpoint: probe must fail with an error, not hang.
            bool live = CoreAiBackend.ApplyHttpApi(
                baseUrl: "http://127.0.0.1:59999/v1", apiKey: "test-key", model: "test-model", timeoutSeconds: 3);
            Assert.IsTrue(condition: live);

            Task<CoreAiBackendHealth> verify = CoreAiBackend.VerifyAsync(timeoutSeconds: 8);
            yield return WaitTask(task: verify, timeoutSeconds: 30f);

            Assert.IsFalse(condition: verify.Result.Ok, message: "Unreachable endpoint must fail the health probe.");
            Assert.IsNotEmpty(aString: verify.Result.Error);

            // 2) Switch back to offline: the same session recovers without any rebuild.
            Assert.IsTrue(condition: CoreAiBackend.ApplyOffline(useCustomResponse: true, customResponse: OfflineMarker,
                roles: "*"));

            Task<string> ask = CoreAi.OrchestrateAsync(task: new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.SmartChat,
                Hint = "ping"
            });
            yield return WaitTask(task: ask, timeoutSeconds: 30f);

            StringAssert.Contains(expected: OfflineMarker, actual: ask.Result,
                message: "After switching back to offline the request must succeed again.");
        }

        [UnityTest]
        public IEnumerator OnBackendChanged_FiresWithLiveStatus()
        {
            CoreAiBackendStatus? observed = null;

            void Handler(CoreAiBackendStatus s)
            {
                observed = s;
            }

            CoreAiBackend.OnBackendChanged += Handler;
            try
            {
                CoreAiBackend.ApplyOffline();
            }
            finally
            {
                CoreAiBackend.OnBackendChanged -= Handler;
            }

            Assert.IsTrue(condition: observed.HasValue, message: "OnBackendChanged must fire on a live switch.");
            Assert.IsTrue(condition: observed.Value.IsLive);
            Assert.AreEqual(expected: LlmExecutionMode.Offline, actual: observed.Value.Mode);
            yield break;
        }

        private static IEnumerator WaitTask(Task task, float timeoutSeconds)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            while (!task.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;

            if (!task.IsCompleted) Assert.Fail(message: $"Task did not complete within {timeoutSeconds}s.");

            if (task.IsFaulted) Assert.Fail(message: $"Task faulted: {task.Exception?.GetBaseException().Message}");
        }
    }
}
