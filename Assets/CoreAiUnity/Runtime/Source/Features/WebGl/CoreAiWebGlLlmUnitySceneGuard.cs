using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Defines the player platforms on which CoreAI may construct an in-process local model.</summary>
    public static class LocalModelPlatformSupport
    {
        /// <summary>Actionable explanation returned when a browser player selects a local model.</summary>
        public const string BrowserUnavailableMessage =
            "Local models are not available in the browser. Use an OpenAI-compatible HTTP endpoint or Offline mode.";

        /// <summary>Actionable explanation returned when the optional LLMUnity integration is absent.</summary>
        public const string IntegrationUnavailableMessage =
            "Local models are not available because the LLMUnity integration is not enabled for this player.";

        private static bool warningLogged;

        /// <summary>True when the platform can host LLMUnity's native in-process model runtime.</summary>
        public static bool IsSupported(RuntimePlatform platform)
        {
            switch (platform)
            {
                case RuntimePlatform.WindowsEditor:
                case RuntimePlatform.WindowsPlayer:
                case RuntimePlatform.WindowsServer:
                case RuntimePlatform.OSXEditor:
                case RuntimePlatform.OSXPlayer:
                case RuntimePlatform.OSXServer:
                case RuntimePlatform.LinuxEditor:
                case RuntimePlatform.LinuxPlayer:
                case RuntimePlatform.LinuxServer:
                case RuntimePlatform.Android:
                case RuntimePlatform.IPhonePlayer:
                case RuntimePlatform.VisionOS:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Returns the player-facing alternative for an unsupported local-model platform.</summary>
        public static string GetUnavailableMessage(RuntimePlatform platform)
        {
            return platform == RuntimePlatform.WebGLPlayer
                ? BrowserUnavailableMessage
                : $"Local models are not available on {platform}. Use an OpenAI-compatible HTTP endpoint or Offline mode.";
        }

        internal static void LogUnavailableOnce(RuntimePlatform platform)
        {
            if (IsSupported(platform: platform) || warningLogged) return;

            warningLogged = true;
            Debug.LogWarning(message: "[CoreAI.LocalModel] " + GetUnavailableMessage(platform: platform));
        }
    }

    /// <summary>Fails a local-model request with a stable, player-facing platform limitation.</summary>
    internal sealed class UnsupportedLocalModelLlmClient : ILlmClient
    {
        private readonly string message;
        private readonly RuntimePlatform? platform;

        internal UnsupportedLocalModelLlmClient(RuntimePlatform platform)
        {
            this.platform = platform;
            message = LocalModelPlatformSupport.GetUnavailableMessage(platform: platform);
        }

        internal UnsupportedLocalModelLlmClient(string message)
        {
            this.message = string.IsNullOrWhiteSpace(value: message)
                ? LocalModelPlatformSupport.IntegrationUnavailableMessage
                : message;
        }

        public Task<LlmCompletionResult> CompleteAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (platform.HasValue) LocalModelPlatformSupport.LogUnavailableOnce(platform: platform.Value);

            return Task.FromResult(result: new LlmCompletionResult
            {
                Ok = false,
                Error = message,
                ErrorCode = LlmErrorCode.RoutingError
            });
        }
    }
}

#if COREAI_HAS_LLMUNITY
namespace CoreAI.WebGl
{
    using System.Collections.Generic;
    using System.Reflection;
    using Infrastructure.Llm;

    /// <summary>Installs the runtime containment pass for local-model components on unsupported players.</summary>
    internal static class CoreAiLocalModelPlayerInit
    {
        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void InstallUnsupportedLocalModelGuard()
        {
            if (LocalModelPlatformSupport.IsSupported(platform: Application.platform)) return;

            LocalModelPlatformSupport.LogUnavailableOnce(platform: Application.platform);
            CoreAiWebGlLlmUnitySceneGuard existing =
                Object.FindAnyObjectByType<CoreAiWebGlLlmUnitySceneGuard>(
                    findObjectsInactive: FindObjectsInactive.Include);
            if (existing != null) return;

            GameObject host = new(name: "CoreAI Unsupported Local Model Guard")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            Object.DontDestroyOnLoad(target: host);
            host.AddComponent<CoreAiWebGlLlmUnitySceneGuard>();
        }
    }

    /// <summary>
    /// Provides post-Awake containment for loaded LLMUnity behaviours and rescans later frames.
    /// </summary>
    [DefaultExecutionOrder(order: -5000)]
    public sealed class CoreAiWebGlLlmUnitySceneGuard : MonoBehaviour
    {
        /// <summary>Frames after a scene change during which every frame still rescans.</summary>
        internal const int SettlingFrames = 10;

        /// <summary>Seconds between rescans once the settling window has elapsed.</summary>
        internal const float RescanIntervalSeconds = 5f;

        private static int _framesSinceSceneChange;

        private float _lastScanTime;

        /// <summary>
        /// Rescan policy. A full <c>FindObjectsByType&lt;MonoBehaviour&gt;</c> sweep costs O(all
        /// components) and allocates an array, so the browser player must not run it on every frame;
        /// it runs densely only while a freshly loaded scene is still spawning, then on an interval
        /// so a late additive load is still contained.
        /// </summary>
        internal static bool ShouldRescan(int framesSinceSceneChange, float secondsSinceLastScan)
        {
            return framesSinceSceneChange < SettlingFrames
                   || secondsSinceLastScan >= RescanIntervalSeconds;
        }

        private void Awake()
        {
            if (LocalModelPlatformSupport.IsSupported(platform: Application.platform))
            {
                enabled = false;
                return;
            }

            DontDestroyOnLoad(target: gameObject);
            SceneManager.sceneLoaded -= HandleSceneLoaded;
            SceneManager.sceneLoaded += HandleSceneLoaded;
            LocalModelPlatformSupport.LogUnavailableOnce(platform: Application.platform);
            _framesSinceSceneChange = 0;
            _lastScanTime = Time.realtimeSinceStartup;
            DisableLoadedLlmUnityBehaviours();
        }

        private void Update()
        {
            if (_framesSinceSceneChange < int.MaxValue) _framesSinceSceneChange++;

            float now = Time.realtimeSinceStartup;
            if (!ShouldRescan(framesSinceSceneChange: _framesSinceSceneChange,
                    secondsSinceLastScan: now - _lastScanTime)) return;

            _lastScanTime = now;
            DisableLoadedLlmUnityBehaviours();
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= HandleSceneLoaded;
        }

        private static void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            _framesSinceSceneChange = 0;
            DisableLoadedLlmUnityBehaviours();
        }

        internal static int DisableLoadedLlmUnityBehaviours()
        {
            MonoBehaviour[] behaviours =
                FindObjectsByType<MonoBehaviour>(findObjectsInactive: FindObjectsInactive.Include,
                    sortMode: FindObjectsSortMode.None);
            return DisableLlmUnityBehaviours(behaviours: behaviours);
        }

        internal static int DisableLlmUnityBehaviours(MonoBehaviour[] behaviours)
        {
            if (behaviours == null || behaviours.Length == 0) return 0;

            int disabled = 0;
            foreach (MonoBehaviour behaviour in behaviours)
            {
                if (behaviour == null || behaviour is CoreAiWebGlLlmUnitySceneGuard || !behaviour.enabled) continue;

                if (!IsLlmUnityAssembly(assembly: behaviour.GetType().Assembly)) continue;

                behaviour.enabled = false;
                disabled++;
            }

            return disabled;
        }

        private const string LlmUnityRuntimeAssemblyName = "undream.llmunity.Runtime";

        /// <summary>
        /// Verdict per assembly, main-thread only (every caller is a Unity callback).
        /// <para>
        /// WHY: the sweep asked <c>Assembly.GetName().Name</c> for EVERY enabled behaviour it visited -
        /// a fresh <see cref="System.Reflection.AssemblyName"/> plus its name string per component, ten
        /// consecutive frames after each scene load and every rescan after that, in the browser player.
        /// A scene has a handful of assemblies, so the answer is asked once per assembly and then read
        /// by reference.
        /// </para>
        /// </summary>
        private static readonly Dictionary<Assembly, bool> LlmUnityAssemblyVerdicts = new();

        private static bool IsLlmUnityAssembly(Assembly assembly)
        {
            if (LlmUnityAssemblyVerdicts.TryGetValue(key: assembly, value: out bool isLlmUnity)) return isLlmUnity;

            isLlmUnity = string.Equals(
                a: assembly.GetName().Name, b: LlmUnityRuntimeAssemblyName,
                comparisonType: System.StringComparison.Ordinal);
            LlmUnityAssemblyVerdicts[key: assembly] = isLlmUnity;
            return isLlmUnity;
        }
    }
}
#endif
