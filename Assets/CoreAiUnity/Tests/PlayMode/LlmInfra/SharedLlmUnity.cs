#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
using System.Collections;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using LLMUnity;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Shares one LLM + LLMAgent across PlayMode tests. <see cref="EnsureInitialized"/> creates it once,
    /// DontDestroyOnLoad keeps it across scene loads, and <see cref="Cleanup"/> releases it (also called by
    /// <see cref="LlmUnityGlobalSetup.OneTimeTearDown"/>).
    /// </summary>
    public static class SharedLlmUnity
    {
        private static GameObject _rootGo;
        private static LLM _llm;
        private static LLMAgent _agent;
        private static bool _initialized;
        private static bool _initializing;
        private static string _error;

        /// <summary>Upper bound for waiting on an initialization already running on another test.</summary>
        private const float ConcurrentInitializationTimeoutSeconds = 300f;

        public static bool IsReady => _initialized && _agent != null && _llm != null && _llm.started;
        public static string Error => _error;
        public static LLMAgent Agent => _agent;
        public static LLM Llm => _llm;

#if COREAI_LLM
        /// <summary>
        /// Creates an <see cref="ILlmClient"/> backed by <paramref name="store"/> from the shared LLMAgent.
        /// Returns null until <see cref="EnsureInitialized"/> has finished.
        /// </summary>
        public static ILlmClient CreateClientWithMemoryStore(IAgentMemoryStore store)
        {
            if (!IsReady)
            {
                return null;
            }

            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
            string model = _llm != null && !string.IsNullOrWhiteSpace(_llm.model) ? _llm.model : "local";
            return new OpenAiChatLlmClient(new LlmUnityServerHttpSettings(settings, settings.LlmUnityServerPort, model, ""),
                settings,
                GameLoggerUnscopedFallback.Instance,
                supportsNativeToolCalling: LlmToolChannelResolution.ResolveWithoutProbe(settings.LlmUnityToolChannel, LlmToolChannelResolution.BundledLlamaLibReason).Native,
                memoryStore: store);
        }
#endif

        /// <summary>
        /// Initializes the shared LLM once; later calls are no-ops (yield break).
        /// </summary>
        public static IEnumerator EnsureInitialized()
        {
            // WHY: DontDestroyOnLoad objects survive PlayMode scene loads, so a stale LLM must be recreated.
            // WHY: Domain Reload can clear a live LLM while the static flag still says it is ready.
            // WHY: only one test at a time may create the shared LLM.
            if (_initialized && (_llm == null || !_llm.started))
            {
                _initialized = false;
            }

            if (_initialized)
            {
                yield break;
            }

            if (_initializing)
            {
                // WHY: another test is already initializing; wait for it instead of creating a second LLM.
                float waitStarted = Time.realtimeSinceStartup;
                while (_initializing)
                {
                    if (Time.realtimeSinceStartup - waitStarted > ConcurrentInitializationTimeoutSeconds)
                    {
                        // WHY: a cancelled or crashed initializer leaves _initializing set, and an unbounded
                        // wait then hangs every later LLM test until the whole run is killed.
                        _initializing = false;
                        _error = $"[SharedLlmUnity] A concurrent initialization did not finish within " +
                                 $"{ConcurrentInitializationTimeoutSeconds:0}s.";
                        Assert.Fail(_error);
                        yield break;
                    }

                    yield return null;
                }

                yield break;
            }

            _initializing = true;
            Debug.Log("[SharedLlmUnity] Initializing shared LLM instance...");

            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
            string agentName = settings?.LlmUnityAgentName;
            string ggufPath = settings?.GgufModelPath;
            int numGpuLayers = settings != null ? settings.NumGPULayers : 99;

            _rootGo = PlayModeLlmUnityTestHarness.CreateRuntimeLlmAndAgent(
                agentName, ggufPath, numGpuLayers, out _llm, out _agent);

            if (_rootGo == null || _agent == null || _llm == null)
            {
                _error = "Could not create the shared LLM+LLMAgent from the configured GGUF model.";
                Debug.LogError("[SharedLlmUnity] " + _error);
                _initializing = false;
                yield break;
            }

            // WHY: keep the shared root alive across the scene loads between PlayMode tests.
            Object.DontDestroyOnLoad(_rootGo);

            // WHY: tool-calling tests need the operator's temperature override on the shared agent.
            if (settings != null && settings.OverrideTemperature)
            {
                _agent.temperature = settings.Temperature;
            }

            Debug.Log($"[SharedLlmUnity] Waiting for model: {_llm.model}");

            float timeout = 600f;
            float startTime = Time.realtimeSinceStartup;
            float lastLog = startTime;

            while (!_llm.started && !_llm.failed)
            {
                float elapsed = Time.realtimeSinceStartup - startTime;
                if (elapsed > timeout)
                {
                    _error = $"Model did not load within {timeout}s";
                    Debug.LogError("[SharedLlmUnity] " + _error);
                    _initializing = false;
                    yield break;
                }

                if (Time.realtimeSinceStartup - lastLog > 5f)
                {
                    Debug.Log($"[SharedLlmUnity] Waiting... {elapsed:F1}s, started={_llm.started}");
                    lastLog = Time.realtimeSinceStartup;
                }

                yield return new WaitForSecondsRealtime(1f);
            }

            if (_llm.failed)
            {
                _error = "Model failed to load";
                Debug.LogError("[SharedLlmUnity] " + _error);
                _initializing = false;
                yield break;
            }

            // Enable llama.cpp reasoning only when the operator explicitly asks for it.
            if (settings != null && settings.ReasoningMode == LlmReasoningMode.Enabled)
            {
                _llm.reasoning = true;
                Debug.Log("[SharedLlmUnity] Reasoning (think mode) enabled.");
            }

            _initialized = true;
            _initializing = false;
            Debug.Log($"[SharedLlmUnity] Ready! Model: {_llm.model}");
        }

        /// <summary>
        /// Releases the shared llama.cpp agent, LLM and their GameObject.
        /// <see cref="LlmUnityGlobalSetup.OneTimeTearDown"/> also calls this.
        /// </summary>
        public static void Cleanup()
        {
            Debug.Log("[SharedLlmUnity] Cleaning up...");

            if (_agent != null)
            {
                _agent.CancelRequests();
            }

            if (_llm != null)
            {
                _llm.Destroy();
            }

            if (_rootGo != null)
            {
                Object.DestroyImmediate(_rootGo);
                _rootGo = null;
            }

            _llm = null;
            _agent = null;
            _initialized = false;
            _initializing = false;
            _error = null;
        }
    }
}
#endif
