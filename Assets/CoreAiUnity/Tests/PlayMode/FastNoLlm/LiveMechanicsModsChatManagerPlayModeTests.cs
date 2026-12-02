#if UNITY_EDITOR && COREAI_LUA
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;
using VContainer;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// DEMO-REVIEW-001 without a model: in the real published Mods-chat scene, a mod loaded or unloaded
    /// through the runtime (the path the chat's <c>manage_mods</c> tool takes) must show up as a real
    /// manager row whose buttons work.
    /// <para>
    /// WHY: the manager recomputed its cached lists on runtime source events but did not rebuild the
    /// panel, so a mod the chat loaded had no row to operate until something else repainted. The only
    /// test of that path was the explicit live Demo05 case, which needs a real provider. The scene's
    /// stores are safe to build here because the test run redirects <c>CoreAiStorageRoot</c>.
    /// </para>
    /// </summary>
    public sealed class LiveMechanicsModsChatManagerPlayModeTests
    {
        private const string ScenePath = "Assets/CoreAI.Demos/LiveMechanicsMods/LiveMechanicsModsChatDemo.unity";
        private const string ControllerTypeName = "LiveMechanicsModsChatPersistenceController";

        private readonly Dictionary<CoreAISettingsAsset, string> _settingsSnapshots = new();

        [UnityTest]
        public IEnumerator ManagerRows_RepaintAfterRuntimeLoadAndUnloadEvents()
        {
            ForceOffline(settings: CoreAISettingsAsset.Instance);
            foreach (string dependency in AssetDatabase.GetDependencies(pathName: ScenePath, recursive: true))
                if (dependency.EndsWith(value: ".asset", comparisonType: StringComparison.OrdinalIgnoreCase))
                    ForceOffline(settings: AssetDatabase.LoadAssetAtPath<CoreAISettingsAsset>(assetPath: dependency));

            // WHY: with the optional Mirror install present, loading an unopened demo scene whose Neo
            // controllers carry an un-baked NetworkIdentity makes Mirror stop Play Mode and abort the run;
            // the smoke test's patch gives those identities a scene id for this one load only.
            CoreAiDemoScenesSmokePlayModeTests.MirrorAutoIdentityPatch.Arm(scenePath: ScenePath);
            Scene scene =
                EditorSceneManager.LoadSceneInPlayMode(path: ScenePath,
                    parameters: new LoadSceneParameters(mode: LoadSceneMode.Single));
            Assert.IsTrue(condition: scene.IsValid(), message: "The published Mods-chat scene must load: " + ScenePath);

            MonoBehaviour controller = null;
            yield return WaitUntil(() => (controller = FindController()) != null, timeoutSeconds: 5f,
                what: "manager controller");
            for (int frame = 0; frame < 5; frame++) yield return null;

            CoreAILifetimeScope coreScope = Object.FindFirstObjectByType<CoreAILifetimeScope>();
            CoreAiModsLifetimeScope modsScope =
                Object.FindFirstObjectByType<CoreAiModsLifetimeScope>(findObjectsInactive: FindObjectsInactive.Include);
            Assert.IsNotNull(anObject: coreScope?.Container,
                message: "The scene must build its production CoreAI scope.");
            Assert.IsNotNull(anObject: modsScope?.Container,
                message: "The scene must build its production Mods scope.");
            ILuaModRuntime runtime = modsScope.Container.Resolve<ILuaModRuntime>();
            ActorContext actor = coreScope.Container.Resolve<IActorIdentityProvider>()
                .GetActorContext(roleId: BuiltInAgentRoleIds.Agent);
            SetPanelVisible(controller: controller, visible: true);

            string id = "repaint_probe_" + Guid.NewGuid().ToString(format: "N").Substring(startIndex: 0, length: 8);
            try
            {
                runtime.LoadMod(caller: actor, id: id, luaCode: "local probe = 1", capabilities: LuaCapabilities.Read);
                yield return WaitUntil(() => FindButton(caption: "Deactivate", rowId: id) != null, timeoutSeconds: 5f,
                    what:
                    "a manager row for a mod loaded through the runtime (no button action may trigger the repaint)");

                Click(caption: "Deactivate", rowId: id);
                Assert.IsFalse(condition: runtime.IsLoaded(caller: actor, id: id),
                    message: "The row's Deactivate button must unload the mod.");
                yield return WaitUntil(() => FindButton(caption: "Activate", rowId: id) != null, timeoutSeconds: 5f,
                    what: "the inactive saved row");

                Click(caption: "Activate", rowId: id);
                Assert.IsTrue(condition: runtime.IsLoaded(caller: actor, id: id),
                    message: "The inactive row's Activate button must load the mod again.");
            }
            finally
            {
                if (runtime.IsLoaded(caller: actor, id: id)) runtime.UnloadMod(caller: actor, id: id);
            }
        }

        [UnityTearDown]
        public IEnumerator UnloadSceneAndRestoreSettings()
        {
            CoreAiDemoScenesSmokePlayModeTests.MirrorAutoIdentityPatch.Disarm();
            yield return PlayModeSceneSandbox.UnloadToEmptyScene();
            foreach (KeyValuePair<CoreAISettingsAsset, string> snapshot in _settingsSnapshots)
            {
                if (snapshot.Key == null) continue;

                EditorJsonUtility.FromJsonOverwrite(json: snapshot.Value, objectToOverwrite: snapshot.Key);
                EditorUtility.ClearDirty(target: snapshot.Key);
                string assetPath = AssetDatabase.GetAssetPath(assetObject: snapshot.Key);
                if (!string.IsNullOrEmpty(value: assetPath))
                    AssetDatabase.ImportAsset(path: assetPath, options: ImportAssetOptions.ForceUpdate);
            }

            _settingsSnapshots.Clear();
        }

        /// <summary>
        /// WHY Offline: the demo scenes share committed settings assets, so the scene would otherwise boot
        /// whatever backend the developer last selected. The snapshot is restored in memory and the asset
        /// reimported, so nothing this test changes reaches the committed file.
        /// </summary>
        private void ForceOffline(CoreAISettingsAsset settings)
        {
            if (settings == null || _settingsSnapshots.ContainsKey(key: settings)) return;

            _settingsSnapshots.Add(key: settings, value: EditorJsonUtility.ToJson(obj: settings));
            settings.ConfigureOffline();
            EditorUtility.ClearDirty(target: settings);
        }

        private static MonoBehaviour FindController()
        {
            foreach (MonoBehaviour component in
                     Object.FindObjectsByType<MonoBehaviour>(findObjectsInactive: FindObjectsInactive.Include,
                         sortMode: FindObjectsSortMode.None))
                if (component != null && component.GetType().Name == ControllerTypeName)
                    return component;

            return null;
        }

        private static void SetPanelVisible(MonoBehaviour controller, bool visible)
        {
            PropertyInfo property = controller.GetType()
                .GetProperty(name: "PanelVisible", bindingAttr: BindingFlags.Instance | BindingFlags.Public);
            Assert.IsNotNull(anObject: property, message: "The manager must expose PanelVisible.");
            property.SetValue(obj: controller, value: visible);
        }

        private static Button FindButton(string caption, string rowId)
        {
            foreach (Button button in Object.FindObjectsByType<Button>(sortMode: FindObjectsSortMode.None))
            {
                if (button == null || ReadText(root: button.transform) != caption) continue;

                if (button.transform.parent != null && ReadText(root: button.transform.parent).Contains(value: rowId))
                    return button;
            }

            return null;
        }

        private static void Click(string caption, string rowId)
        {
            Button button = FindButton(caption: caption, rowId: rowId);
            Assert.IsNotNull(anObject: button, message: "Missing manager row button: " + caption + " for " + rowId);
            Assert.IsTrue(condition: button.interactable, message: "Manager row button is disabled: " + caption);
            button.onClick.Invoke();
        }

        private static string ReadText(Transform root)
        {
            List<string> parts = new();
            foreach (TextMeshProUGUI text in root.GetComponentsInChildren<TextMeshProUGUI>())
                parts.Add(item: text.text);

            return string.Join(separator: "\n", values: parts).Trim();
        }

        private static IEnumerator WaitUntil(Func<bool> condition, float timeoutSeconds, string what)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            while (!condition())
            {
                if (Time.realtimeSinceStartup > deadline)
                    Assert.Fail(message: $"Timed out after {timeoutSeconds}s waiting for {what}.");

                yield return null;
            }
        }
    }
}
#endif
