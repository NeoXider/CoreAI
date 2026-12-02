using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using CoreAI.Composition;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
#if COREAI_LUA
using System.Reflection;
using CoreAI.Ai;
#endif

namespace CoreAI.Tests.EditMode
{
    public sealed class LiveMechanicsModsChatDemoSceneEditModeTests
    {
        private const string WaveScenePath = "Assets/CoreAI.Demos/LiveMechanicsMods/WaveAutoBattlerModsDemo.unity";
        private const string ChatScenePath = "Assets/CoreAI.Demos/LiveMechanicsMods/LiveMechanicsModsChatDemo.unity";

        [Test]
        public void WaveAutoBattlerModsDemo_HasFullLuaEnabled()
        {
            AssertSceneGrantsFullLua(
                scenePath: WaveScenePath,
                message: "Wave auto-battler demo must grant Full Lua for scene-object mod tasks.");
        }

        [TestCase(arg: "Assets/CoreAI.Demos/MiniRpg/MiniRpgModsDemo.unity")]
        [TestCase(arg: "Assets/CoreAI.Demos/LiveMechanicsMods/LiveMechanicsModsChatDemo.unity")]
        public void DemoScene_DoesNotReferenceTheImGuiTokenBudgetOverlay(string scenePath)
        {
            string text = File.ReadAllText(path: ResolveAssetPath(relativePath: scenePath));
            StringAssert.DoesNotContain(expected: "f684e3ef8cb34affb7e1aa9006e81e6c", actual: text,
                message: "The UITK token-budget page replaces the IMGUI overlay in shipped demos.");
        }

        [Test]
        public void ModdableUnitsDemo_PromptEntriesAreNotEmpty()
        {
            string text = File.ReadAllText(path: ResolveAssetPath(
                relativePath: "Assets/CoreAI.Demos/ModdableUnits/ModdableUnitsDemo.unity"));
            Assert.IsFalse(condition: Regex.IsMatch(input: text, pattern: @"(?m)^\s*Prompt:\s*$"),
                message: "Every serialized chat prompt must carry text.");
        }

        [Test]
        public void DemoPromptControllers_EnableTheChatExampleMenu()
        {
            string controller = File.ReadAllText(path: ResolveAssetPath(
                relativePath: "Assets/CoreAI.Demos/LiveMechanicsMods/Scripts/ChatPromptButtonsController.cs"));
            string binder = File.ReadAllText(path: ResolveAssetPath(
                relativePath: "Assets/CoreAI.Demos/Shared/Scripts/DemoHubPagesBinder.cs"));
            StringAssert.Contains(expected: "EnableExamplePrompts()", actual: controller);
            StringAssert.Contains(expected: "EnableExamplePrompts()", actual: binder);
        }

        private static string ResolveAssetPath(string relativePath)
        {
            return Path.Combine(path1: Application.dataPath,
                path2: relativePath.Substring(startIndex: "Assets/".Length));
        }

        [Test]
        public void LiveMechanicsModsChatDemo_HasFullLuaEnabled()
        {
            AssertSceneGrantsFullLua(
                scenePath: ChatScenePath,
                message: "Mods-chat demo must grant Full Lua so its persistence controller restores Full-tier mods.");
        }

#if COREAI_LUA
        private const string PersistenceControllerTypeName =
            "CoreAI.Demos.LiveMechanicsModsChatPersistenceController, CoreAI.Demos";

        // WHY: the first case is the defect. The hidden legacy module flag is on and the mods scope flag is
        // off; the controller used to read the legacy flag and asked for a tier the host never granted.
        [TestCase(arg1: false, arg2: true, arg3: false)]
        [TestCase(arg1: true, arg2: false, arg3: true)]
        [TestCase(arg1: true, arg2: true, arg3: true)]
        [TestCase(arg1: false, arg2: false, arg3: false)]
        public void PersistenceController_RequestsFullOnlyWhenModsScopeGrantsIt(
            bool modsScopeFull,
            bool legacyModuleFull,
            bool expectFull)
        {
            System.Type controllerType = System.Type.GetType(typeName: PersistenceControllerTypeName);
            Assert.IsNotNull(anObject: controllerType,
                message: "Demo assembly must provide the mods-chat persistence controller.");
            MethodInfo resolve = controllerType.GetMethod(
                name: "ResolveModLoadCapabilities",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: resolve,
                message: "Controller must pick its load tier in ResolveModLoadCapabilities.");

            SceneSetup[] originalSetup = EditorSceneManager.GetSceneManagerSetup();
            try
            {
                // WHY: an empty scene so the controller's scene-wide scope lookup sees only these objects.
                EditorSceneManager.NewScene(setup: NewSceneSetup.EmptyScene, mode: NewSceneMode.Single);

                GameObject coreRoot = new(name: "CoreAI Scope");
                coreRoot.SetActive(value: false);
                CoreAILifetimeScope coreScope = coreRoot.AddComponent<CoreAILifetimeScope>();
                GameObject moduleObject = new(name: "Lua Module");
                moduleObject.transform.SetParent(parent: coreRoot.transform, worldPositionStays: false);
                CoreAiLuaWorldModule module = moduleObject.AddComponent<CoreAiLuaWorldModule>();
                module.ConfigureForMigration(prefabRegistry: null, scenes: null, fullAccess: legacyModuleFull,
                    fullPrivateAccess: legacyModuleFull);
                coreScope.SetLuaWorldModuleForMigration(module: module);

                GameObject modsRoot = new(name: "CoreAI Mods Scope");
                modsRoot.SetActive(value: false);
                CoreAiModsLifetimeScope modsScope = modsRoot.AddComponent<CoreAiModsLifetimeScope>();
                SerializedObject modsSerialized = new(obj: modsScope);
                modsSerialized.FindProperty(propertyPath: "enableFullLuaAccess").boolValue = modsScopeFull;
                modsSerialized.ApplyModifiedPropertiesWithoutUndo();

                GameObject controllerObject = new(name: "Mods Chat Persistence");
                controllerObject.SetActive(value: false);
                Component controller = controllerObject.AddComponent(componentType: controllerType);
                SerializedObject controllerSerialized = new(obj: controller);
                controllerSerialized.FindProperty(propertyPath: "coreAiScope").objectReferenceValue = coreScope;
                controllerSerialized.ApplyModifiedPropertiesWithoutUndo();

                LuaCapabilities requested = (LuaCapabilities)resolve.Invoke(obj: controller, parameters: null);

                Assert.AreEqual(expected: LuaCapabilities.All, actual: requested & LuaCapabilities.All,
                    message: "Saved mods always get the standard tiers.");
                Assert.AreEqual(expected: expectFull, actual: (requested & LuaCapabilities.Full) != 0,
                    message: $"Full must follow the mods scope flag ({modsScopeFull}), " +
                             $"not the legacy module flag ({legacyModuleFull}).");
            }
            finally
            {
                RestoreSceneSetupOrCreateEmptyScene(originalSetup: originalSetup);
            }
        }
#endif

        private static void AssertSceneGrantsFullLua(string scenePath, string message)
        {
            SceneSetup[] originalSetup = EditorSceneManager.GetSceneManagerSetup();
            try
            {
                EditorSceneManager.OpenScene(scenePath: scenePath, mode: OpenSceneMode.Single);

                MonoBehaviour scope = FindBehaviour(fullName: "CoreAI.Composition.CoreAILifetimeScope");
                Assert.IsNotNull(anObject: scope, message: "Scene must include CoreAILifetimeScope.");

                CoreAiLuaWorldModule module = scope.GetComponentInChildren<CoreAiLuaWorldModule>(includeInactive: true);
                Assert.IsNotNull(anObject: module,
                    message: "Scene must own world-command configuration in a child module.");

                // WHY: only the mods scope grants the Full tier to execute_lua, manage_mods and the demo's own
                // mod loads; the module's legacy flag is ignored.
                CoreAiModsLifetimeScope modsScope =
                    Object.FindFirstObjectByType<CoreAiModsLifetimeScope>(
                        findObjectsInactive: FindObjectsInactive.Include);
                Assert.IsNotNull(anObject: modsScope, message: "Scene must include CoreAiModsLifetimeScope.");
                Assert.IsTrue(condition: modsScope.FullLuaAccessEnabled, message: message);
            }
            finally
            {
                RestoreSceneSetupOrCreateEmptyScene(originalSetup: originalSetup);
            }
        }

        private static void RestoreSceneSetupOrCreateEmptyScene(SceneSetup[] originalSetup)
        {
            foreach (SceneSetup scene in originalSetup)
                if (scene.isLoaded)
                {
                    EditorSceneManager.RestoreSceneManagerSetup(value: originalSetup);
                    return;
                }

            EditorSceneManager.NewScene(setup: NewSceneSetup.EmptyScene, mode: NewSceneMode.Single);
        }

        private static MonoBehaviour FindBehaviour(string fullName)
        {
            MonoBehaviour[] behaviours = Object.FindObjectsByType<MonoBehaviour>(
                findObjectsInactive: FindObjectsInactive.Include,
                sortMode: FindObjectsSortMode.None);
            foreach (MonoBehaviour behaviour in behaviours)
                if (behaviour != null && behaviour.GetType().FullName == fullName)
                    return behaviour;

            return null;
        }
    }
}
