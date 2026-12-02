using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using CoreAI.Composition;
using CoreAI.Infrastructure;
using CoreAI.Ai;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Prompts;
using CoreAI.Infrastructure.World;
using CoreAI.Presentation.AiDashboard;

namespace CoreAI.Editor
{
    /// <summary>
    /// Unity editor menu commands for creating CoreAI assets, opening demo scenes,
    /// validating scene setup, and managing CoreAI persistent data.
    /// </summary>
    public static class CoreAIBuildMenu
    {
        private const string MainCoreAiScene = "Assets/CoreAiUnity/Scenes/_mainCoreAI.unity";
        private const string RogueliteArenaScene = "Assets/_exampleGame/Scenes/RogueliteArena.unity";
        private const string SettingsRoot = "Assets/CoreAiUnity/Settings";
        private const string LogSettingsPath = SettingsRoot + "/GameLogSettings.asset";
        private const string CoreAiSettingsPath = "Assets/Resources/CoreAISettings.asset";
        private const string PromptsManifestPath = SettingsRoot + "/AgentPromptsManifest.asset";
        private const string PrefabRegistryPath = SettingsRoot + "/CoreAiPrefabRegistry.asset";
        private const string AiPermissionsPath = SettingsRoot + "/AiPermissions.asset";
        private const string LlmRoutingPath = SettingsRoot + "/LlmRoutingManifest.asset";

        /// <summary>Moves the packaged `_mainCoreAI` scene to the first build-settings slot.</summary>
        [MenuItem(itemName: "CoreAI/Development/Set _mainCoreAI as first build scene")]
        public static void SetMainCoreAiFirstInBuild()
        {
            MoveSceneFirstInBuild(path: MainCoreAiScene, labelForLog: "_mainCoreAI");
        }

        /// <summary>Opens the packaged `_mainCoreAI` scene in the editor.</summary>
        [MenuItem(itemName: "CoreAI/Development/Open _mainCoreAI scene")]
        public static void OpenMainCoreAiScene()
        {
            EditorSceneManager.OpenScene(scenePath: MainCoreAiScene);
        }

        /// <summary>Opens the RogueliteArena example scene in the editor.</summary>
        [MenuItem(itemName: "CoreAI/Development/Example Game/Open RogueliteArena scene")]
        public static void OpenRogueliteArenaScene()
        {
            EditorSceneManager.OpenScene(scenePath: RogueliteArenaScene);
        }

        /// <summary>Moves the RogueliteArena example scene to the first build-settings slot.</summary>
        [MenuItem(itemName: "CoreAI/Development/Example Game/Set RogueliteArena as first build scene")]
        public static void SetRogueliteArenaFirstInBuild()
        {
            MoveSceneFirstInBuild(path: RogueliteArenaScene, labelForLog: "RogueliteArena");
        }

        /// <summary>
        /// Deletes all CoreAI files under <see cref="CoreAiStorageRoot.CoreAiDirectory"/> after user confirmation.
        /// </summary>
        [MenuItem(itemName: "CoreAI/Delete All Persistent Saves...", isValidateFunction: false, priority: 60)]
        public static void DeleteAllPersistentSaves()
        {
            if (EditorApplication.isPlaying)
            {
                EditorUtility.DisplayDialog(
                    title: "CoreAI",
                    message: "Stored data cannot be deleted while Play Mode is running. Stop playback and try again.",
                    ok: "OK");
                return;
            }

            string root = CoreAiStorageRoot.CoreAiDirectory;
            if (!EditorUtility.DisplayDialog(
                    title: "CoreAI - Delete Persistent Saves",
                    message: "Delete all CoreAI files in the CoreAI storage root?\n\n" +
                             "The entire CoreAI directory and every file and subdirectory inside it will be deleted, " +
                             "including agent memory, chat history, conversation summaries, Lua and data overlay versions, " +
                             "llm-endpoints.json, mods, skills, and audit logs.\n\n" +
                             root,
                    ok: "Delete",
                    cancel: "Cancel"))
                return;

            try
            {
                if (Directory.Exists(path: root))
                {
                    Directory.Delete(path: root, recursive: true);
                    CoreAIEditorLog.Log(message: $"Persistent saves deleted: {root}");
                    EditorUtility.DisplayDialog(title: "CoreAI", message: "Folder deleted:\n" + root, ok: "OK");
                }
                else
                {
                    CoreAIEditorLog.Log(message: $"CoreAI persistent folder not found (nothing to delete): {root}");
                    EditorUtility.DisplayDialog(title: "CoreAI",
                        message: "Folder not found; nothing to delete:\n" + root, ok: "OK");
                }
            }
            catch (Exception ex)
            {
                CoreAIEditorLog.LogError(message: $"Failed to delete persistent saves: {ex.Message}");
                EditorUtility.DisplayDialog(title: "CoreAI", message: "Failed to delete folder:\n" + ex.Message,
                    ok: "OK");
            }
        }

        /// <summary>Opens or creates the project-level CoreAI settings asset.</summary>
        [MenuItem(itemName: "CoreAI/Settings", priority = 1)]
        public static void OpenSettings()
        {
            EnsureFolder(folderPath: "Assets/Resources");
            CoreAISettingsAsset settings = EnsureAsset<CoreAISettingsAsset>(assetPath: CoreAiSettingsPath);
            Selection.activeObject = settings;
            EditorGUIUtility.PingObject(obj: settings);
        }

        /// <summary>
        /// Creates missing default CoreAI settings, prompt, logging, permission, routing, and prefab assets.
        /// Explicit by design: importing the package must never write into the consumer's <c>Assets/</c>,
        /// least of all a <c>Resources/CoreAISettings.asset</c> that then ships inside their player.
        /// </summary>
        [MenuItem(itemName: "CoreAI/Setup/Create Default Assets", priority = 2)]
        public static void CreateDefaultAssets()
        {
            EnsureFolder(folderPath: SettingsRoot);
            EnsureFolder(folderPath: "Assets/Resources");

            GameLogSettingsAsset logSettings = EnsureAsset<GameLogSettingsAsset>(assetPath: LogSettingsPath);

            CoreAISettingsAsset coreAiSettings = Resources.Load<CoreAISettingsAsset>(path: "CoreAISettings");
            if (coreAiSettings == null)
                coreAiSettings = EnsureAsset<CoreAISettingsAsset>(assetPath: CoreAiSettingsPath);

            AgentPromptsManifest prompts = EnsureAsset<AgentPromptsManifest>(assetPath: PromptsManifestPath);
            CoreAiPrefabRegistryAsset prefabs = EnsureAsset<CoreAiPrefabRegistryAsset>(assetPath: PrefabRegistryPath);
            AiPermissionsAsset permissions = EnsureAsset<AiPermissionsAsset>(assetPath: AiPermissionsPath);
            LlmRoutingManifest routing = EnsureAsset<LlmRoutingManifest>(assetPath: LlmRoutingPath);

            TryAssignToScope(logSettings: logSettings, coreAiSettings: coreAiSettings, prompts: prompts,
                prefabs: prefabs);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            CoreAIEditorLog.Log(message: "Default CoreAI assets auto-generated and configured.");
        }

        /// <summary>Validates the active scene for the minimum CoreAI runtime setup.</summary>
        [MenuItem(itemName: "CoreAI/Setup/Validate Scene", priority = 3)]
        public static void ValidateScene()
        {
            CoreAILifetimeScope scope = UnityEngine.Object.FindFirstObjectByType<CoreAILifetimeScope>();
            if (scope == null)
            {
                CoreAIEditorLog.LogError(message: "Validate Scene: CoreAILifetimeScope is missing in scene.");
                return;
            }

            SerializedObject so = new(obj: scope);
            int issues = 0;

            SerializedProperty log = so.FindProperty(propertyPath: "gameLogSettings");
            if (log == null || log.objectReferenceValue == null)
            {
                issues++;
                CoreAIEditorLog.LogWarning(message: "Validate Scene: Game Log Settings not assigned.");
            }

            CoreAiLuaWorldModule luaWorldModule = scope.LuaWorldModule;
            SerializedProperty world = so.FindProperty(propertyPath: "worldPrefabRegistry");
            if ((luaWorldModule == null || luaWorldModule.WorldPrefabRegistry == null) &&
                (world == null || world.objectReferenceValue == null))
            {
                issues++;
                CoreAIEditorLog.LogWarning(message: "Validate Scene: World Prefab Registry not assigned.");
            }

            if (!HasLlmSettings(scope: scope))
            {
                issues++;
                CoreAIEditorLog.LogWarning(
                    message:
                    "Validate Scene: CoreAI settings are missing. Assign the scope settings or add Resources/CoreAISettings.");
            }

            if (issues == 0)
                CoreAIEditorLog.Log(message: "Validate Scene: OK. CoreAILifetimeScope configuration looks good.");
            else
                CoreAIEditorLog.LogWarning(
                    message: $"Validate Scene: found {issues} issue(s). Use CoreAI/Setup/Create Default Assets.");
        }

        /// <summary>Checks the same assigned-or-Resources settings source used by the runtime scope.</summary>
        internal static bool HasLlmSettings(CoreAILifetimeScope scope)
        {
            return scope != null && scope.Settings != null;
        }

        /// <summary>Creates a minimal CoreAI lifetime-scope scene setup without the demo chat UI.</summary>
        [MenuItem(itemName: "CoreAI/Setup/Create Bare Scene (advanced)", priority = 8)]
        public static void CreateSceneSetup()
        {
            CoreAILifetimeScope existingScope = UnityEngine.Object.FindFirstObjectByType<CoreAILifetimeScope>();
            if (existingScope != null)
            {
                if (!EditorUtility.DisplayDialog(
                        title: "CoreAI - Bare Scene Setup",
                        message: "CoreAILifetimeScope already exists in this scene.\nSelect it in the Inspector?",
                        ok: "Select", cancel: "Cancel"))
                    return;

                Selection.activeGameObject = existingScope.gameObject;
                EditorGUIUtility.PingObject(obj: existingScope);
                return;
            }

            CreateDefaultAssets();

            GameObject scopeGo = new(name: "CoreAILifetimeScope");
            Undo.RegisterCreatedObjectUndo(objectToUndo: scopeGo, name: "Create CoreAI Bare Scene Setup");
            CoreAILifetimeScope scope = scopeGo.AddComponent<CoreAILifetimeScope>();

            GameLogSettingsAsset logSettings =
                AssetDatabase.LoadAssetAtPath<GameLogSettingsAsset>(assetPath: LogSettingsPath);
            CoreAISettingsAsset coreAiSettings =
                AssetDatabase.LoadAssetAtPath<CoreAISettingsAsset>(assetPath: CoreAiSettingsPath);
            AgentPromptsManifest prompts =
                AssetDatabase.LoadAssetAtPath<AgentPromptsManifest>(assetPath: PromptsManifestPath);
            CoreAiPrefabRegistryAsset prefabs =
                AssetDatabase.LoadAssetAtPath<CoreAiPrefabRegistryAsset>(assetPath: PrefabRegistryPath);
            LlmRoutingManifest routing =
                AssetDatabase.LoadAssetAtPath<LlmRoutingManifest>(assetPath: LlmRoutingPath);

            SerializedObject so = new(obj: scope);
            SetPropertyIfExists(so: so, propertyName: "gameLogSettings", value: logSettings);
            SetPropertyIfExists(so: so, propertyName: "coreAiSettings", value: coreAiSettings);
            SetPropertyIfExists(so: so, propertyName: "agentPromptsManifest", value: prompts);
            SetPropertyIfExists(so: so, propertyName: "llmRoutingManifest", value: routing);
            so.ApplyModifiedPropertiesWithoutUndo();
            EnsureLuaWorldModule(scope: scope, prefabs: prefabs);

            bool needsLlmUnity = NeedsLlmUnity(settings: coreAiSettings);
            if (needsLlmUnity) TryCreateLlmUnityObjects(parentScope: scopeGo);

            EditorUtility.SetDirty(target: scope);
            EditorSceneManager.MarkSceneDirty(scene: scopeGo.scene);
            Selection.activeGameObject = scopeGo;
            EditorGUIUtility.PingObject(obj: scopeGo);

            CoreAIEditorLog.Log(
                message: "Bare scene: CoreAILifetimeScope created" +
                         (needsLlmUnity ? " + LLM + LLMAgent." : "."));
        }

        /// <summary>
        /// Explicitly creates the <c>LLM</c> + <c>LLMAgent</c> objects in the current scene, regardless
        /// of what <see cref="CoreAISettingsAsset.ExecutionMode"/>/<see cref="CoreAISettingsAsset.AutoPriority"/>
        /// currently say. Use this when you want a local LLMUnity host without recreating the whole scene
        /// (e.g. after switching an existing scene's backend to LLMUnity by hand).
        /// </summary>
        [MenuItem(itemName: "CoreAI/Setup/Create LLMUnity Objects (LLM + LLMAgent)", priority = 9)]
        public static void CreateLlmUnityObjectsMenuItem()
        {
            if (TryFindMonoBehaviourByTypeName(typeName: "LLM") != null)
            {
                EditorUtility.DisplayDialog(
                    title: "CoreAI - LLMUnity Setup",
                    message: "LLM already exists in this scene.",
                    ok: "OK");
                return;
            }

            CoreAILifetimeScope existingScope = UnityEngine.Object.FindFirstObjectByType<CoreAILifetimeScope>();
            TryCreateLlmUnityObjects(parentScope: existingScope != null ? existingScope.gameObject : null);

            MonoBehaviour created = TryFindMonoBehaviourByTypeName(typeName: "LLM");
            if (created != null)
            {
                Selection.activeGameObject = created.gameObject;
                EditorGUIUtility.PingObject(obj: created.gameObject);
            }
        }

        /// <summary>
        /// True when <paramref name="settings"/> selects an execution mode that needs a local
        /// LLMUnity host in the scene (<see cref="LlmExecutionMode.LocalModel"/>, or
        /// <see cref="LlmExecutionMode.Auto"/> with <see cref="LlmAutoPriority.LlmUnityFirst"/>).
        /// Shared by every scene creator so "does this scene need LLM + LLMAgent" has one answer.
        /// </summary>
        internal static bool NeedsLlmUnity(CoreAISettingsAsset settings)
        {
            if (settings == null) return false;

            LlmExecutionMode mode = settings.ExecutionMode;
            return mode == LlmExecutionMode.LocalModel
                   || (mode == LlmExecutionMode.Auto && settings.AutoPriority == LlmAutoPriority.LlmUnityFirst);
        }

        private static void SetPropertyIfExists(SerializedObject so, string propertyName, UnityEngine.Object value)
        {
            SerializedProperty prop = so.FindProperty(propertyPath: propertyName);
            if (prop != null) prop.objectReferenceValue = value;
        }

        /// <summary>
        /// Creates LLMAgent scene objects needed for LLMUnity integration when they are missing.
        /// Internal (not private) so other scene creators in this namespace (e.g. the Chat Demo
        /// scene) can reuse the same "does this scene need LLMUnity objects" + creation logic
        /// instead of duplicating it.
        /// </summary>
        internal static void TryCreateLlmUnityObjects(GameObject parentScope)
        {
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL
            try
            {
                if (TryFindMonoBehaviourByTypeName("LLM") != null)
                {
                    CoreAIEditorLog.Log("Scene Setup: LLM already exists in the scene; skipping creation.");
                    return;
                }

                GameObject llmGo = new("CoreAI_LLM");
                Undo.RegisterCreatedObjectUndo(llmGo, "Create LLM + LLMAgent");

                LLMUnity.LLM llm = llmGo.AddComponent<LLMUnity.LLM>();
                LLMUnity.LLMAgent agent = llmGo.AddComponent<LLMUnity.LLMAgent>();

                llm.dontDestroyOnLoad = false;
                llm.flashAttention = true;
                llm.numGPULayers = 99;

                agent.remote = false;
                agent.llm = llm;

                // CoreAI builds the whole prompt and calls Chat(addToHistory: false), so LLMUnity's own
                // context-overflow handling never has history to act on. Force it to None (mirrors the
                // runtime LlmUnityHostConfigurator) so the Inspector doesn't imply LLMUnity manages the
                // context and it can never truncate/summarize behind CoreAI's back.
                agent.overflowStrategy = UndreamAI.LlamaLib.ContextOverflowStrategy.None;

                CoreAISettingsAsset settings = AssetDatabase.LoadAssetAtPath<CoreAISettingsAsset>(CoreAiSettingsPath);
                if (settings != null)
                {
                    string gguf = settings.GgufModelPath;
                    if (!string.IsNullOrWhiteSpace(gguf))
                    {
                        IGameLogger log = GameLoggerUnscopedFallback.Instance;
                        LlmUnityModelBootstrap.TryAssignModelMatchingFilename(llm, log, gguf);
                    }
                }

                EditorUtility.SetDirty(llmGo);
                CoreAIEditorLog.Log($"Scene Setup: LLM + LLMAgent created (model: {llm.model ?? "not assigned"}).");
            }
            catch (Exception ex)
            {
                CoreAIEditorLog.LogWarning($"Scene Setup: failed to create LLM objects: {ex.Message}");
            }
#else
            CoreAIEditorLog.LogWarning(
                message:
                "Scene Setup: LLMUnity is unavailable (package not installed or UNITY_WEBGL). LLM and LLMAgent were not created.");
#endif
        }

        private static void MoveSceneFirstInBuild(string path, string labelForLog)
        {
            EditorBuildSettingsScene[] scenes = EditorBuildSettings.scenes;
            bool found = false;
            for (int i = 0; i < scenes.Length; i++)
            {
                if (scenes[i].path != path) continue;

                found = true;
                if (i == 0)
                {
                    CoreAIEditorLog.Log(message: $"{labelForLog} is already first in Build Settings.");
                    return;
                }

                EditorBuildSettingsScene first = scenes[0];
                scenes[0] = scenes[i];
                scenes[i] = first;
                break;
            }

            if (!found)
            {
                EditorBuildSettingsScene[] list = new EditorBuildSettingsScene[scenes.Length + 1];
                list[0] = new EditorBuildSettingsScene(path: path, enabled: true);
                for (int i = 0; i < scenes.Length; i++) list[i + 1] = scenes[i];

                scenes = list;
            }

            EditorBuildSettings.scenes = scenes;
            CoreAIEditorLog.Log(message: $"Build Settings: first scene is {labelForLog}.");
        }

        private static void EnsureFolder(string folderPath)
        {
            if (AssetDatabase.IsValidFolder(path: folderPath)) return;

            string[] parts = folderPath.Split(separator: '/');
            string current = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(path: next))
                    AssetDatabase.CreateFolder(parentFolder: current, newFolderName: parts[i]);

                current = next;
            }
        }

        /// <summary>
        /// <see cref="ScriptableObject.CreateInstance{T}"/> does not always run <c>Reset()</c>; ensure new
        /// <see cref="CoreAISettingsAsset"/> files get global streaming + WebGL fetch SSE on by default.
        /// </summary>
        private static void ApplyCoreAiSettingsStreamingDefaultsIfApplicable(ScriptableObject created)
        {
            if (created is not CoreAISettingsAsset) return;

            SerializedObject so = new(obj: created);
            SerializedProperty enable = so.FindProperty(propertyPath: "enableStreaming");
            if (enable != null && enable.propertyType == SerializedPropertyType.Boolean) enable.boolValue = true;

            SerializedProperty webGl = so.FindProperty(propertyPath: "webGlNativeStreaming");
            if (webGl != null && webGl.propertyType == SerializedPropertyType.Boolean) webGl.boolValue = true;

            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static T EnsureAsset<T>(string assetPath) where T : ScriptableObject
        {
            T existing = AssetDatabase.LoadAssetAtPath<T>(assetPath: assetPath);
            if (existing != null) return existing;

            T created = ScriptableObject.CreateInstance<T>();
            ApplyCoreAiSettingsStreamingDefaultsIfApplicable(created: created);
            AssetDatabase.CreateAsset(asset: created, path: assetPath);
            return created;
        }

        /// <summary>Optional LLMUnity integration: no compile-time reference to the package.</summary>
        private static MonoBehaviour TryFindMonoBehaviourByTypeName(string typeName)
        {
            foreach (MonoBehaviour mb in UnityEngine.Object.FindObjectsByType<MonoBehaviour>(
                         findObjectsInactive: FindObjectsInactive.Include,
                         sortMode: FindObjectsSortMode.None))
                if (mb != null && mb.GetType().Name == typeName)
                    return mb;

            return null;
        }

        private static void TryAssignToScope(
            GameLogSettingsAsset logSettings,
            CoreAISettingsAsset coreAiSettings,
            AgentPromptsManifest prompts,
            CoreAiPrefabRegistryAsset prefabs)
        {
            CoreAILifetimeScope scope = UnityEngine.Object.FindFirstObjectByType<CoreAILifetimeScope>();
            if (scope == null) return;

            SerializedObject so = new(obj: scope);
            so.FindProperty(propertyPath: "gameLogSettings").objectReferenceValue = logSettings;

            // WHY: Older settings assets may still expose the retired HTTP settings reference.
            SerializedProperty legacyOpenAiProp = so.FindProperty(propertyPath: "openAiHttpLlmSettings");
            if (legacyOpenAiProp != null) legacyOpenAiProp.objectReferenceValue = null;

            so.FindProperty(propertyPath: "agentPromptsManifest").objectReferenceValue = prompts;
            so.ApplyModifiedPropertiesWithoutUndo();
            EnsureLuaWorldModule(scope: scope, prefabs: prefabs);
            EditorUtility.SetDirty(target: scope);
            if (scope.gameObject.scene.IsValid()) EditorSceneManager.MarkSceneDirty(scene: scope.gameObject.scene);
        }

        private static CoreAiLuaWorldModule EnsureLuaWorldModule(
            CoreAILifetimeScope scope,
            CoreAiPrefabRegistryAsset prefabs)
        {
            CoreAiLuaWorldModule module = scope.LuaWorldModule;
            if (module == null)
            {
                GameObject child = new(name: "Lua and World Commands");
                Undo.RegisterCreatedObjectUndo(objectToUndo: child, name: "Add CoreAI Lua module");
                child.transform.SetParent(parent: scope.transform, worldPositionStays: false);
                module = Undo.AddComponent<CoreAiLuaWorldModule>(gameObject: child);
                scope.CopyLegacyLuaWorldConfigurationTo(module: module);
            }

            SerializedObject moduleSo = new(obj: module);
            moduleSo.FindProperty(propertyPath: "worldPrefabRegistry").objectReferenceValue = prefabs;
            moduleSo.ApplyModifiedPropertiesWithoutUndo();
            scope.SetLuaWorldModuleForMigration(module: module);
            EditorUtility.SetDirty(target: module);
            return module;
        }
    }

    /// <summary>
    /// Repeatable batch-mode entry point for the all-first-party-demo G11 WebGL browser gate.
    /// </summary>
    public static class CoreAIG11WebGlBuild
    {
        internal const string RelativeOutputPath = "artifacts/G11-WebGL";

        /// <summary>
        /// Optional environment variable naming frozen scenes (file name without extension or full asset path,
        /// separated by <c>;</c> or <c>,</c>) to leave out of a local diagnostic build. Unset keeps the full set.
        /// </summary>
        internal const string ExcludeScenesVariable = "COREAI_G11_EXCLUDE_SCENES";

        private static readonly string[] FrozenScenePaths =
        {
            "Assets/CoreAI.Demos/BlockWorld/BlockWorld.unity",
            "Assets/CoreAI.Demos/FullAccess/FullAccessDemo.unity",
            "Assets/CoreAI.Demos/GameplayServices/GameplayServicesDemo.unity",
            "Assets/CoreAI.Demos/Hub/CoreAiHubDemo.unity",
            "Assets/CoreAI.Demos/LiveMechanics/LiveMechanicsDemo.unity",
            "Assets/CoreAI.Demos/LiveMechanicsMods/LiveMechanicsModsChatDemo.unity",
            "Assets/CoreAI.Demos/LiveMechanicsMods/WaveAutoBattlerModsDemo.unity",
            "Assets/CoreAI.Demos/LuaMods/LuaModsDemo.unity",
            "Assets/CoreAI.Demos/MiniRpg/MiniRpgModsDemo.unity",
            "Assets/CoreAI.Demos/ModdableUnits/ModdableUnitsDemo.unity",
            "Assets/CoreAI.Demos/MultiplayerFoundation/MultiplayerFoundationDemo.unity",
            "Assets/CoreAI.Demos/OnlineAuthority/OnlineAuthorityDemo.unity",
            "Assets/CoreAI.Demos/ProceduralMaterials/ProceduralMaterialsShowcase.unity",
            "Assets/CoreAI.Demos/QwenDemo/QwenGenieDemo.unity",
            "Assets/CoreAI.Demos/QwenDemo/QwenSpellcraftDemo.unity",
            "Assets/CoreAI.Demos/Skills/SkillsDemo.unity",
            "Assets/CoreAI.Demos/WorldCommands/WorldCommandsDemo.unity",
            "Assets/CoreAiUnity/Scenes/CoreAiChatDemo.unity"
        };

        /// <summary>
        /// Builds the frozen 18-scene G11 demo set into <c>artifacts/G11-WebGL</c> without prompts.
        /// Launch Unity with <c>-buildTarget WebGL</c> because batch mode cannot switch targets while
        /// an execute method is running.
        /// </summary>
        public static void Build()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.WebGL)
                throw new BuildFailedException(
                    message:
                    "G11 WebGL build requires an active WebGL target. Relaunch Unity with '-buildTarget WebGL'.");

            string projectRoot = Path.GetFullPath(path: Path.Combine(path1: Application.dataPath, path2: ".."));
            string outputPath = GetOutputPath(projectRoot: projectRoot);
            ValidateScenes(projectRoot: projectRoot);
            PrepareOutputDirectory(projectRoot: projectRoot, outputPath: outputPath);

            BuildPlayerOptions options = CreateBuildPlayerOptions(outputPath: outputPath);
            // WHY: a project with an optional package that breaks one demo scene at build time (e.g. Mirror's
            // scene-id check) can still build the rest for a targeted browser check; the full gate stays the default.
            options.scenes = ExcludeScenes(scenes: options.scenes,
                exclusionSpec: Environment.GetEnvironmentVariable(variable: ExcludeScenesVariable));
            if (options.scenes.Length != FrozenScenePaths.Length)
                CoreAIEditorLog.Log(
                    message:
                    $"G11 WebGL build: {ExcludeScenesVariable} left out {FrozenScenePaths.Length - options.scenes.Length} " +
                    "scene(s); this player is NOT a full G11 gate build.");

            options.scenes = CoreAIWebGlBuildProfiles.WithStartupShaderWarmup(scenes: options.scenes);
            CoreAIEditorLog.Log(
                message: $"G11 WebGL build started: {options.scenes.Length} scenes -> {outputPath}");
            BuildReport report;
            try
            {
                report = BuildPipeline.BuildPlayer(buildPlayerOptions: options);
            }
            finally
            {
                // WHY: a batch run quits right after this method, before the guard's delayed restore would run.
                CoreAIPlayerBuildFolderExclusionGuard.RestoreExcludedFolders();
            }

            if (report.summary.result != BuildResult.Succeeded)
                throw new BuildFailedException(
                    message: $"G11 WebGL build failed with result '{report.summary.result}', " +
                             $"{report.summary.totalErrors} error(s), and {report.summary.totalWarnings} warning(s).");

            CoreAIPlayerBuildFolderExclusionGuard.ThrowIfExcludedAssetsShipped(report: report);
            CoreAIEditorLog.Log(message: "G11 WebGL build succeeded: " +
                                         CoreAIWebGlBuildProfiles.DescribeOutputSize(outputPath: outputPath,
                                             report: report) + $" in {report.summary.totalTime}.");
        }

        /// <summary>Returns an isolated copy of the frozen G11 scene list.</summary>
        internal static string[] GetFrozenScenePaths()
        {
            return (string[])FrozenScenePaths.Clone();
        }

        /// <summary>Creates the fully explicit player-build request used by the entry point.</summary>
        internal static BuildPlayerOptions CreateBuildPlayerOptions(string outputPath)
        {
            return new BuildPlayerOptions
            {
                scenes = GetFrozenScenePaths(),
                locationPathName = outputPath,
                target = BuildTarget.WebGL,
                targetGroup = BuildTargetGroup.WebGL,
                options = BuildOptions.CleanBuildCache | BuildOptions.StrictMode
            };
        }

        /// <summary>
        /// Returns <paramref name="scenes"/> without the entries named in <paramref name="exclusionSpec"/>
        /// (see <see cref="ExcludeScenesVariable"/>). A blank spec returns the input unchanged; a name that matches
        /// no scene throws, so a typo can never be mistaken for a full build.
        /// </summary>
        internal static string[] ExcludeScenes(string[] scenes, string exclusionSpec)
        {
            if (string.IsNullOrWhiteSpace(value: exclusionSpec)) return scenes;

            System.Collections.Generic.List<string> kept = new(collection: scenes);
            foreach (string rawName in exclusionSpec.Split(separator: new[] { ';', ',' },
                         options: StringSplitOptions.RemoveEmptyEntries))
            {
                string name = rawName.Trim();
                if (name.Length == 0) continue;

                int removed = kept.RemoveAll(scene =>
                    string.Equals(a: scene, b: name, comparisonType: StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a: Path.GetFileNameWithoutExtension(path: scene), b: name,
                        comparisonType: StringComparison.OrdinalIgnoreCase));
                if (removed == 0)
                    throw new BuildFailedException(
                        message: $"{ExcludeScenesVariable} names '{name}', which is not a frozen G11 scene.");
            }

            return kept.ToArray();
        }

        /// <summary>Returns the fixed G11 output directory for a project root.</summary>
        internal static string GetOutputPath(string projectRoot)
        {
            return Path.GetFullPath(path: Path.Combine(path1: projectRoot, path2: RelativeOutputPath));
        }

        /// <summary>Removes stale G11 output and recreates the exact fixed directory.</summary>
        internal static void PrepareOutputDirectory(string projectRoot, string outputPath)
        {
            string expectedOutputPath = GetOutputPath(projectRoot: projectRoot);
            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!string.Equals(a: Path.GetFullPath(path: outputPath), b: expectedOutputPath,
                    comparisonType: comparison))
                throw new BuildFailedException(
                    message:
                    $"Refusing to clean unexpected G11 output path '{outputPath}'. Expected '{expectedOutputPath}'.");

            if (Directory.Exists(path: expectedOutputPath)) Directory.Delete(path: expectedOutputPath, recursive: true);

            Directory.CreateDirectory(path: expectedOutputPath);
        }

        private static void ValidateScenes(string projectRoot)
        {
            foreach (string scenePath in FrozenScenePaths)
            {
                string absoluteScenePath = Path.GetFullPath(path: Path.Combine(path1: projectRoot, path2: scenePath));
                if (!File.Exists(path: absoluteScenePath))
                    throw new BuildFailedException(message: $"G11 WebGL scene is missing: '{scenePath}'.");
            }
        }
    }
}
