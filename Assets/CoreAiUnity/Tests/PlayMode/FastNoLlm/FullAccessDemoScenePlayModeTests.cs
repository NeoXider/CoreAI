#if UNITY_EDITOR
using System;
using System.Collections;
using System.Reflection;
using CoreAI.Composition;
using NUnit.Framework;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.PlayMode
{
    public sealed class FullAccessDemoScenePlayModeTests
    {
        [UnityTearDown]
        public IEnumerator UnloadLoadedScenes()
        {
            // WHY: Single-mode scene loads otherwise persist past this test and leak their scope into the
            // rest of the PlayMode run.
            yield return PlayModeSceneSandbox.UnloadToEmptyScene();
        }

        private const string ScenePath = "Assets/CoreAI.Demos/FullAccess/FullAccessDemo.unity";

        [UnityTest]
        public IEnumerator CommandInputField_ConstructsAndInitializesWithInstalledTmp()
        {
            Type inputType = FindLoadedType(fullName: "IngameDebugConsole.CommandInputField");
            Type managerType = FindLoadedType(fullName: "IngameDebugConsole.DebugLogManager");
            Assert.IsNotNull(anObject: inputType, message: "The FullAccess console input component must be available.");
            Assert.IsNotNull(anObject: managerType,
                message: "The FullAccess console manager component must be available.");

            GameObject root = new(name: "CommandInputFieldCompatibilityRegression");
            try
            {
                GameObject managerObject = new(name: "InactiveConsoleManager", typeof(RectTransform));
                managerObject.transform.SetParent(parent: root.transform, worldPositionStays: false);
                managerObject.SetActive(value: false);
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(
                    assetPath: "Assets/Plugins/IngameDebugConsole/IngameDebugConsole.prefab");
                Assert.IsNotNull(anObject: prefab,
                    message: "The console manager requires its serialized prefab references.");
                GameObject managerClone = Object.Instantiate(original: prefab, parent: managerObject.transform,
                    worldPositionStays: false);
                Component manager = managerClone.GetComponentInChildren(type: managerType, includeInactive: true);
                Assert.IsNotNull(anObject: manager);

                FieldInfo showSuggestions = managerType.GetField(name: "showCommandSuggestions",
                    bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.IsNotNull(anObject: showSuggestions);
                showSuggestions.SetValue(obj: manager, value: false);

                GameObject inputObject = new(name: "CommandInput", typeof(RectTransform));
                inputObject.transform.SetParent(parent: root.transform, worldPositionStays: false);
                inputObject.SetActive(value: false);
                TMP_InputField input = null;
                Assert.DoesNotThrow(() => input = inputObject.AddComponent(componentType: inputType) as TMP_InputField,
                    message:
                    "The component constructor must tolerate an installed TMP without the legacy composition field.");
                Assert.IsNotNull(anObject: input);

                GameObject suggestions = new(name: "Suggestions", typeof(RectTransform));
                suggestions.transform.SetParent(parent: inputObject.transform, worldPositionStays: false);
                FieldInfo suggestionsContainer = inputType.GetField(name: "commandSuggestionsContainer",
                    bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.IsNotNull(anObject: suggestionsContainer);
                suggestionsContainer.SetValue(obj: input, value: suggestions.GetComponent<RectTransform>());

                MethodInfo initialize = inputType.GetMethod(name: "Initialize",
                    bindingAttr: BindingFlags.Public | BindingFlags.Instance,
                    binder: null, types: new Type[] { managerType }, modifiers: null);
                Assert.IsNotNull(anObject: initialize);
                Assert.DoesNotThrow(() => initialize.Invoke(obj: input, parameters: new object[] { manager }));
                Assert.IsFalse(condition: suggestions.activeSelf,
                    message: "Console initialization must hide its suggestions container.");
                Assert.IsNotNull(anObject: input.onValidateInput,
                    message: "Console initialization must install its real character-validation callback.");

                // WHY: the manager stays inactive so its unrelated full-console Awake wiring and singleton do not run.
                inputObject.SetActive(value: true);
                input.text = "help";
                Assert.AreEqual(expected: "help", actual: input.text);
                Assert.AreEqual(expected: 'x',
                    actual: input.onValidateInput(text: input.text, charIndex: input.text.Length, addedChar: 'x'));

                yield return null;

                Assert.IsTrue(condition: input.isActiveAndEnabled);
                Assert.AreEqual(expected: "help", actual: input.text,
                    message: "The initialized input must survive its first update with the installed TMP.");
            }
            finally
            {
                Object.Destroy(obj: root);
            }

            yield return null;
        }

        [UnityTest]
        public IEnumerator FullAccessDemo_LoadsWithFullLuaAndAnEmptyWorld()
        {
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(assetPath: ScenePath) == null)
            {
                Assert.Ignore(message: $"Demo scene '{ScenePath}' is not present in this project; skipping.");
                yield break;
            }

            Scene scene = EditorSceneManager.LoadSceneInPlayMode(
                path: ScenePath,
                parameters: new LoadSceneParameters(mode: LoadSceneMode.Single));
            Assert.IsTrue(condition: scene.IsValid(), message: "FullAccessDemo scene must load in PlayMode.");

            yield return null;

            CoreAILifetimeScope scope = Object.FindFirstObjectByType<CoreAILifetimeScope>();
            Assert.IsNotNull(anObject: scope, message: "FullAccessDemo must contain a CoreAILifetimeScope.");

            CoreAiLuaWorldModule luaModule = scope.GetComponentInChildren<CoreAiLuaWorldModule>(includeInactive: true);
            Assert.IsNotNull(anObject: luaModule,
                message: "FullAccessDemo must own world-command configuration in a child module.");

            // WHY: only the mods scope grants the Full tier to execute_lua and manage_mods; the module's
            // legacy Full flags are ignored, so asserting them would not prove the demo works.
            CoreAiModsLifetimeScope modsScope =
                Object.FindFirstObjectByType<CoreAiModsLifetimeScope>(findObjectsInactive: FindObjectsInactive.Include);
            Assert.IsNotNull(anObject: modsScope, message: "FullAccessDemo must contain a CoreAiModsLifetimeScope.");
            Assert.IsTrue(condition: modsScope.FullLuaAccessEnabled,
                message: "FullAccessDemo must grant Full Lua so Agent can inspect and modify scene objects.");
            Assert.IsFalse(condition: modsScope.FullLuaPrivateAccessEnabled,
                message: "FullAccessDemo should keep private reflection access off by default.");

            Assert.IsNotNull(anObject: FindBehaviour(typeFullName: "CoreAI.Demos.FullAccessHubDemoController"),
                message: "FullAccessHubDemoController must be present.");

            // WHY: since 6.3.1 the demo opens on an empty world. Nothing is auto-spawned in the centre;
            // a target exists only when one is assigned in the inspector, and the controller then renames
            // it to "TargetCube" so prompts and mods keep finding it by name. The scene ships unassigned,
            // so an object under that name here means the auto-spawn regressed back in.
            Assert.IsNull(anObject: GameObject.Find(name: "TargetCube"),
                message: "FullAccessDemo must start with an empty world; TargetCube is inspector-assigned only.");

            // WHY: prompt templates are surfaced by the chat panel's own "≡" example menu (enabled by the host),
            // so the demo must contain a chat panel rather than the legacy prompt-buttons controller.
            MonoBehaviour chat = FindBehaviour(typeFullName: "CoreAI.Chat.CoreAiChatPanel");
            Assert.IsNotNull(anObject: chat,
                message: "FullAccessDemo must contain a CoreAiChatPanel that hosts the example prompts.");
        }

        private static Type FindLoadedType(string fullName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(name: fullName, throwOnError: false);
                if (type != null) return type;
            }

            return null;
        }

        private static MonoBehaviour FindBehaviour(string typeFullName)
        {
            foreach (MonoBehaviour behaviour in Object.FindObjectsByType<MonoBehaviour>(
                         sortMode: FindObjectsSortMode.None))
                if (behaviour != null && behaviour.GetType().FullName == typeFullName)
                    return behaviour;

            return null;
        }
    }
}
#endif
