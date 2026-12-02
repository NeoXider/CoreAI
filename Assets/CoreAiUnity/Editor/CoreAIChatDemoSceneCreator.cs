using System.IO;
using CoreAI.Chat;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Prompts;
using CoreAI.Infrastructure.World;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace CoreAI.Editor
{
    /// <summary>
    /// Editor utility that creates a ready-to-run CoreAI chat demo scene.
    /// The generated scene includes the lifetime scope, chat panel, panel settings,
    /// event system, camera, light, and default CoreAI configuration assets.
    /// </summary>
    public static class CoreAIChatDemoSceneCreator
    {
        private const string ScenePath = "Assets/CoreAiUnity/Scenes/CoreAiChatDemo.unity";
        private const string DemoConfigPath = "Assets/CoreAiUnity/Scenes/CoreAiChatConfig_Demo.asset";
        private const string DemoPanelSettingsPath = "Assets/CoreAiUnity/Scenes/CoreAiChatPanelSettings_Demo.asset";

        internal const string ChatUxmlGuid = "c56ffd49a798940449e9f69ecf685e16";
        internal const string ChatUssGuid = "54e4e52b0db8c294fb66ec9495faa77f";

        private const string SettingsRoot = "Assets/CoreAiUnity/Settings";
        private const string LogSettingsPath = SettingsRoot + "/GameLogSettings.asset";
        private const string CoreAiSettingsPath = "Assets/Resources/CoreAISettings.asset";
        private const string PromptsManifestPath = SettingsRoot + "/AgentPromptsManifest.asset";
        private const string PrefabRegistryPath = SettingsRoot + "/CoreAiPrefabRegistry.asset";
        private const string LlmRoutingPath = SettingsRoot + "/LlmRoutingManifest.asset";

        [MenuItem(itemName: "CoreAI/Setup/Create Chat Demo Scene", priority = 10)]
        public static void CreateChatDemoScene()
        {
            if (File.Exists(path: ScenePath))
            {
                if (!EditorUtility.DisplayDialog(
                        title: "CoreAI - Chat Demo Scene",
                        message: $"Scene already exists: {ScenePath}\nRecreate it?",
                        ok: "Recreate", cancel: "Cancel"))
                {
                    EditorSceneManager.OpenScene(scenePath: ScenePath);
                    return;
                }

                AssetDatabase.DeleteAsset(path: ScenePath);
            }

            CoreAIBuildMenu.CreateDefaultAssets();

            EnsureFolder(folderPath: "Assets/CoreAiUnity/Scenes");
            CoreAiChatConfig config = EnsureDemoChatConfig();
            PanelSettings panelSettings = EnsureDemoPanelSettings();

            Scene scene = EditorSceneManager.NewScene(
                setup: NewSceneSetup.EmptyScene,
                mode: NewSceneMode.Single);

            CreateCamera();
            CreateLight();
            CreateEventSystem();
            GameObject scopeGo = CreateCoreAILifetimeScope();
            CreateChatCanvas(config: config, panelSettings: panelSettings);

            CoreAISettingsAsset coreAiSettings =
                AssetDatabase.LoadAssetAtPath<CoreAISettingsAsset>(assetPath: CoreAiSettingsPath);
            if (CoreAIBuildMenu.NeedsLlmUnity(settings: coreAiSettings))
                CoreAIBuildMenu.TryCreateLlmUnityObjects(parentScope: scopeGo);

            bool saved = EditorSceneManager.SaveScene(scene: scene, dstScenePath: ScenePath);
            if (!saved)
            {
                CoreAIEditorLog.LogError(message: "Failed to save the Chat Demo scene.");
                return;
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            CoreAIEditorLog.Log(message: $"Chat Demo scene created: {ScenePath}");
            EditorUtility.FocusProjectWindow();
            Selection.activeObject = AssetDatabase.LoadAssetAtPath<SceneAsset>(assetPath: ScenePath);
            EditorGUIUtility.PingObject(obj: Selection.activeObject);
        }

        [MenuItem(itemName: "CoreAI/Setup/Open Chat Demo Scene", priority = 11)]
        public static void OpenChatDemoScene()
        {
            if (!File.Exists(path: ScenePath))
            {
                CreateChatDemoScene();
                return;
            }

            EditorSceneManager.OpenScene(scenePath: ScenePath);
        }

        private static void CreateCamera()
        {
            GameObject cameraGo = new(name: "Main Camera");
            cameraGo.tag = "MainCamera";
            Camera cam = cameraGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(r: 0.12f, g: 0.13f, b: 0.16f, a: 1f);
            cam.orthographic = false;
            cam.nearClipPlane = 0.3f;
            cam.farClipPlane = 1000f;
            cameraGo.AddComponent<AudioListener>();
            cameraGo.transform.position = new Vector3(x: 0, y: 1, z: -10);
        }

        private static void CreateLight()
        {
            GameObject lightGo = new(name: "Directional Light");
            Light light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1f;
            lightGo.transform.rotation = Quaternion.Euler(x: 50, y: -30, z: 0);
        }

        private static void CreateEventSystem()
        {
            GameObject esGo = new(name: "EventSystem");
            esGo.AddComponent<EventSystem>();
            esGo.AddComponent<StandaloneInputModule>();
        }

        private static GameObject CreateCoreAILifetimeScope()
        {
            GameObject scopeGo = new(name: "CoreAILifetimeScope");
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
            SetProp(so: so, name: "gameLogSettings", value: logSettings);
            SetProp(so: so, name: "coreAiSettings", value: coreAiSettings);
            SetProp(so: so, name: "agentPromptsManifest", value: prompts);
            SetProp(so: so, name: "llmRoutingManifest", value: routing);
            so.ApplyModifiedPropertiesWithoutUndo();

            GameObject luaModuleGo = new(name: "Lua and World Commands");
            luaModuleGo.transform.SetParent(parent: scopeGo.transform, worldPositionStays: false);
            CoreAiLuaWorldModule luaModule = luaModuleGo.AddComponent<CoreAiLuaWorldModule>();
            SerializedObject moduleSo = new(obj: luaModule);
            SetProp(so: moduleSo, name: "worldPrefabRegistry", value: prefabs);
            moduleSo.ApplyModifiedPropertiesWithoutUndo();
            scope.SetLuaWorldModuleForMigration(module: luaModule);

            EditorUtility.SetDirty(target: scope);
            EditorUtility.SetDirty(target: luaModule);
            return scopeGo;
        }

        private static void CreateChatCanvas(CoreAiChatConfig config, PanelSettings panelSettings)
        {
            GameObject uiGo = new(name: "CoreAiChatUI");
            PanelRenderer doc = uiGo.AddComponent<PanelRenderer>();

            string uxmlPath = AssetDatabase.GUIDToAssetPath(guid: ChatUxmlGuid);
            string ussPath = AssetDatabase.GUIDToAssetPath(guid: ChatUssGuid);
            VisualTreeAsset uxml = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(assetPath: uxmlPath);
            StyleSheet uss = AssetDatabase.LoadAssetAtPath<StyleSheet>(assetPath: ussPath);

            if (uxml == null)
                CoreAIEditorLog.LogWarning(message: $"Chat UXML not found for GUID: {ChatUxmlGuid}");
            else
                doc.visualTreeAsset = uxml;

            doc.panelSettings = panelSettings;

            if (uss != null)
            {
                SerializedObject docSo = new(obj: doc);
                docSo.ApplyModifiedPropertiesWithoutUndo();
            }

            CoreAiChatPanel panel = uiGo.AddComponent<CoreAiChatPanel>();
            SerializedObject panelSo = new(obj: panel);
            SetProp(so: panelSo, name: "config", value: config);
            SetProp(so: panelSo, name: "customStyleSheet", value: uss);
            panelSo.ApplyModifiedPropertiesWithoutUndo();

            EditorUtility.SetDirty(target: panel);
        }

        private static CoreAiChatConfig EnsureDemoChatConfig()
        {
            CoreAiChatConfig existing = AssetDatabase.LoadAssetAtPath<CoreAiChatConfig>(assetPath: DemoConfigPath);
            if (existing != null) return existing;

            CoreAiChatConfig asset = ScriptableObject.CreateInstance<CoreAiChatConfig>();
            AssetDatabase.CreateAsset(asset: asset, path: DemoConfigPath);
            AssetDatabase.SaveAssets();
            return asset;
        }

        private static PanelSettings EnsureDemoPanelSettings()
        {
            PanelSettings existing = AssetDatabase.LoadAssetAtPath<PanelSettings>(assetPath: DemoPanelSettingsPath);
            if (existing != null) return existing;

            PanelSettings asset = ScriptableObject.CreateInstance<PanelSettings>();
            asset.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            asset.referenceResolution = new Vector2Int(x: 1920, y: 1080);
            asset.match = 0.5f;
            asset.sortingOrder = 100;
            AssetDatabase.CreateAsset(asset: asset, path: DemoPanelSettingsPath);
            AssetDatabase.SaveAssets();
            return asset;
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

        private static void SetProp(SerializedObject so, string name, Object value)
        {
            SerializedProperty p = so.FindProperty(propertyPath: name);
            if (p != null) p.objectReferenceValue = value;
        }
    }
}
