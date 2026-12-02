using CoreAI.Diagnostics;
using System;
using System.Collections;
using System.IO;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoreAI.Look
{
    /// <summary>Warms a shader collection in a bootstrap scene before opening the game scene.</summary>
    [DisallowMultipleComponent]
    public sealed class CoreAiShaderWarmupLoader : MonoBehaviour
    {
        private static readonly ProfilerMarker WarmVariantsMarker = new(name: "CoreAI.Look.WarmShaderVariants");

        [SerializeField]
        private ShaderVariantCollection collection;

        [SerializeField]
        [Min(min: 1)]
        private int variantsPerFrame = 1;

        [SerializeField]
        [Tooltip(tooltip: "Scene name or Build Profile path. Leave empty if the host opens the game scene.")]
        private string nextScene;

        private bool _pageLoading;
        private string _startupResource;

        /// <summary>The collection used when this loader starts.</summary>
        public ShaderVariantCollection Collection { get => collection; set => collection = value; }

        /// <summary>Maximum shader variants requested per frame. Values below one are treated as one.</summary>
        public int VariantsPerFrame { get => variantsPerFrame; set => variantsPerFrame = value; }

        /// <summary>Scene the loader opens after warming the collection.</summary>
        public string NextScene { get => nextScene; set => nextScene = value; }

        /// <summary>Warm-up progress as the number of warmed and assigned variants.</summary>
        public event Action<int, int> ProgressChanged;

        internal static string BootstrapScenePath(string gameScenePath) =>
            Path.ChangeExtension(path: gameScenePath, extension: ".Warmup.unity");

        // WHY: Enter Play Mode without a domain reload keeps statics; a new session starts with no hold.
        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetDefaultLoadingScreen() => CoreAiDefaultLoadingScreen.ResetState();

#if UNITY_WEBGL && !UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(loadType: RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void StartFromBootstrapScene()
        {
            Scene startup = SceneManager.GetActiveScene();
            if (startup.buildIndex != 0 || SceneManager.sceneCountInBuildSettings < 2) return;

            string gameScene = SceneUtility.GetScenePathByBuildIndex(buildIndex: 1);
            if (!string.Equals(a: startup.path, b: BootstrapScenePath(gameScenePath: gameScene),
                    comparisonType: StringComparison.Ordinal)) return;

            GameObject host = new(name: "CoreAI Shader Warmup");
            host.SetActive(value: false);
            CoreAiShaderWarmupLoader loader = host.AddComponent<CoreAiShaderWarmupLoader>();
            loader._startupResource = "CoreAIShaderWarmup/" + Path.GetFileNameWithoutExtension(path: gameScene);
            loader.NextScene = gameScene;
            host.SetActive(value: true);
        }
#endif

        private void Awake()
        {
            if (_startupResource != null)
                PublishPage(stage: 1, progress: 0f);
            else if (collection != null && collection.variantCount > 0 && !collection.isWarmedUp)
                PublishPage(stage: 1, progress: (float)collection.warmedUpVariantCount / collection.variantCount);
            else if (!string.IsNullOrWhiteSpace(value: nextScene))
                PublishPage(stage: 2, progress: 0f);
        }

        private IEnumerator Start()
        {
            try
            {
                if (_startupResource != null)
                {
                    DontDestroyOnLoad(target: gameObject);
                    SceneManager.sceneLoaded += ReturnToGame;
                    ResourceRequest loading = Resources.LoadAsync<ShaderVariantCollection>(path: _startupResource);
                    yield return loading;
                    collection = loading.asset as ShaderVariantCollection;
                    if (collection == null || collection.variantCount == 0)
                        Debug.LogWarning(message: $"[CoreAI] No shader variants found at Resources/{_startupResource}.");
                }

                ShaderVariantCollection asset = collection;
                int total = asset != null ? asset.variantCount : 0;
                if (total > 0 && _startupResource == null)
                {
                    // WHY: keep the asset referenced across the game scene load so Unity retains the warmed variants.
                    if (transform.parent == null) DontDestroyOnLoad(target: gameObject);
                    else Debug.LogWarning(message: "[CoreAI] Put the shader warm-up loader on a dedicated root object.");
                }

                if (total > 0 && !asset.isWarmedUp)
                {
                    RuntimeLongFrame.Phase = "shader warm-up";
                    IEnumerator slices = ShaderWarmupSteps.Run(total: total,
                        variantsPerFrame: Math.Max(val1: 1, val2: variantsPerFrame),
                        warm: count => WarmVariants(asset: asset, count: count), readWarmed: () => asset.warmedUpVariantCount,
                        report: ReportProgress);
                    while (TryAdvance(slices: slices))
                        yield return slices.Current;
                    yield return null;
                }

                string scene = nextScene?.Trim();
                if (!string.IsNullOrEmpty(value: scene))
                {
                    if (!Application.CanStreamedLevelBeLoaded(levelName: scene))
                        Debug.LogError(message: $"[CoreAI] The shader warm-up loader cannot open scene '{scene}'.");
                    else
                    {
                        PublishPage(stage: 2, progress: 0f);
                        RuntimeLongFrame.Phase = "scene load";
                        yield return null;
                        AsyncOperation opening = SceneManager.LoadSceneAsync(sceneName: scene, mode: LoadSceneMode.Single);
                        while (opening != null && !opening.isDone)
                        {
                            PublishPage(stage: 2, progress: opening.progress);
                            yield return null;
                        }
                    }
                }
            }
            finally
            {
                RuntimeLongFrame.Phase = null;
                EndPageLoading();
            }
        }

        private void ReturnToGame(Scene scene, LoadSceneMode mode)
        {
            // WHY: a full scene reload by build index can enter the startup scene again.
            if (scene.buildIndex == 0 && mode == LoadSceneMode.Single)
                SceneManager.LoadSceneAsync(sceneName: nextScene, mode: LoadSceneMode.Single);
        }

        private static bool WarmVariants(ShaderVariantCollection asset, int count)
        {
            using (WarmVariantsMarker.Auto())
            using (RuntimeLongFrame.Measure(work: RuntimeFrameWork.ShaderWarmup))
                return asset.WarmUpProgressively(variantCount: count);
        }

        private static bool TryAdvance(IEnumerator slices)
        {
            try
            {
                return slices.MoveNext();
            }
            catch (Exception ex)
            {
                Debug.LogWarning(message: $"[CoreAI] Shader warm-up ended early. {ex.Message}");
                return false;
            }
        }

        private void ReportProgress(int warmed, int total)
        {
            PublishPage(stage: 1, progress: (float)warmed / total);
            ProgressChanged?.Invoke(arg1: warmed, arg2: total);
        }

        private void OnDestroy()
        {
            if (_startupResource != null) SceneManager.sceneLoaded -= ReturnToGame;
            EndPageLoading();
        }

        private void EndPageLoading()
        {
            if (_pageLoading) PublishPage(stage: 0, progress: 1f);
        }

        private void PublishPage(int stage, float progress)
        {
            _pageLoading = stage != 0;
            // WHY: once the game scene holds the default loading screen, the scene's end must not lift it, and the
            // held stage text stays on the bar instead of "Opening game".
            if (stage != 1 && CoreAiDefaultLoadingScreen.IsHeld) return;
            CoreAiDefaultLoadingScreen.PublishStage(stage: stage,
                progress: CoreAiDefaultLoadingScreen.BarProgress(stage: stage, progress: progress),
                text: stage == 1 ? "Warming shaders" : stage == 2 ? "Opening game" : null);
        }
    }
}
