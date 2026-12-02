using System.Reflection;
using CoreAI.Composition;
using CoreAI.Infrastructure.World;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Serialization;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace CoreAI.Tests.EditMode
{
    /// <summary>EditMode coverage for Lua/world-command child-module ownership and legacy migration.</summary>
    public sealed class CoreAiLuaWorldModuleEditModeTests
    {
        [Test]
        public void Scope_AutoDiscoversInactiveChildModule()
        {
            GameObject root = new(name: "CoreAI Scope");
            GameObject child = new(name: "Lua Module");
            try
            {
                root.SetActive(value: false);
                child.transform.SetParent(parent: root.transform, worldPositionStays: false);
                CoreAiLuaWorldModule module = child.AddComponent<CoreAiLuaWorldModule>();
                CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();

                Assert.AreSame(expected: module, actual: scope.LuaWorldModule);
            }
            finally
            {
                Object.DestroyImmediate(obj: root);
            }
        }

        [Test]
        public void LegacySerializedNames_AreLoadedAndCopiedToModule()
        {
            GameObject root = new(name: "CoreAI Scope");
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            try
            {
                root.SetActive(value: false);
                CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
                SetLegacy(scope: scope, fieldName: "worldPrefabRegistry", value: registry);
                SetLegacy(scope: scope, fieldName: "legacyLuaAllowedScenes", value: new[] { "Arena", "Hub" });
                SetLegacy(scope: scope, fieldName: "legacyEnableFullLuaAccess", value: true);
                SetLegacy(scope: scope, fieldName: "legacyEnableFullLuaPrivateAccess", value: true);

                GameObject child = new(name: "Lua Module");
                child.transform.SetParent(parent: root.transform, worldPositionStays: false);
                CoreAiLuaWorldModule module = child.AddComponent<CoreAiLuaWorldModule>();
                scope.CopyLegacyLuaWorldConfigurationTo(module: module);

                Assert.AreSame(expected: registry, actual: module.WorldPrefabRegistry);
                CollectionAssert.AreEqual(expected: new[] { "Arena", "Hub" }, actual: module.AllowedScenes);
                // WHY: migration must still carry the deprecated values over so old scenes lose no data;
                // reading them is what this test checks, not a use of a grant.
#pragma warning disable CS0618
                Assert.IsTrue(condition: module.FullAccessEnabled);
                Assert.IsTrue(condition: module.FullPrivateAccessEnabled);
#pragma warning restore CS0618

                AssertFormerName(fieldName: "worldPrefabRegistry", oldName: "legacyWorldPrefabRegistry");
                AssertFormerName(fieldName: "legacyLuaAllowedScenes", oldName: "luaAllowedScenes");
                AssertFormerName(fieldName: "legacyEnableFullLuaAccess", oldName: "enableFullLuaAccess");
                AssertFormerName(fieldName: "legacyEnableFullLuaPrivateAccess", oldName: "enableFullLuaPrivateAccess");
            }
            finally
            {
                Object.DestroyImmediate(obj: root);
                Object.DestroyImmediate(obj: registry);
            }
        }

        [Test]
        public void Scope_ModuleTakesPrecedenceOverLegacyFullAccess()
        {
            GameObject root = new(name: "CoreAI Scope");
            try
            {
                root.SetActive(value: false);
                CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
                SetLegacy(scope: scope, fieldName: "legacyEnableFullLuaAccess", value: true);
                GameObject child = new(name: "Lua Module");
                child.transform.SetParent(parent: root.transform, worldPositionStays: false);
                CoreAiLuaWorldModule module = child.AddComponent<CoreAiLuaWorldModule>();
                scope.SetLuaWorldModuleForMigration(module: module);

                // WHY: pins the value the deprecated accessor still returns to callers that have not migrated.
#pragma warning disable CS0618
                Assert.IsFalse(condition: scope.FullLuaAccessEnabled);
#pragma warning restore CS0618
            }
            finally
            {
                Object.DestroyImmediate(obj: root);
            }
        }

        [Test]
        public void RootScope_NoLongerExposesFlatLuaFieldsInInspector()
        {
            FieldInfo[] fields =
                typeof(CoreAILifetimeScope).GetFields(bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            foreach (FieldInfo field in fields)
            {
                if (!field.Name.StartsWith(value: "legacy", comparisonType: System.StringComparison.Ordinal)) continue;

                Assert.IsNotNull(anObject: field.GetCustomAttribute<HideInInspector>(), message: field.Name);
            }

            Assert.IsNotNull(anObject: typeof(CoreAILifetimeScope).GetField(
                name: "luaWorldModule",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic));
        }

        [TestCase(arg1: "Assets/CoreAI.Demos/WorldCommands/WorldCommandsDemo.unity", arg2: false)]
        [TestCase(arg1: "Assets/CoreAI.Demos/LuaMods/LuaModsDemo.unity", arg2: false)]
        [TestCase(arg1: "Assets/CoreAI.Demos/LiveMechanicsMods/WaveAutoBattlerModsDemo.unity", arg2: true)]
        [TestCase(arg1: "Assets/CoreAI.Demos/LiveMechanicsMods/LiveMechanicsModsChatDemo.unity", arg2: true)]
        [TestCase(arg1: "Assets/CoreAI.Demos/LiveMechanics/LiveMechanicsDemo.unity", arg2: false)]
        [TestCase(arg1: "Assets/CoreAI.Demos/ModdableUnits/ModdableUnitsDemo.unity", arg2: false)]
        [TestCase(arg1: "Assets/CoreAI.Demos/MiniRpg/MiniRpgModsDemo.unity", arg2: true)]
        [TestCase(arg1: "Assets/CoreAI.Demos/FullAccess/FullAccessDemo.unity", arg2: true)]
        [TestCase(arg1: "Assets/CoreAI.Demos/Hub/CoreAiHubDemo.unity", arg2: true)]
        [TestCase(arg1: "Assets/CoreAI.Demos/Skills/SkillsDemo.unity", arg2: false)]
        public void MigratedDemo_OwnsLuaConfigurationInChildModule(string scenePath, bool fullAccess)
        {
            Scene scene = EditorSceneManager.OpenScene(scenePath: scenePath, mode: OpenSceneMode.Additive);
            try
            {
                CoreAILifetimeScope scope = null;
                foreach (GameObject root in scene.GetRootGameObjects())
                {
                    scope = root.GetComponentInChildren<CoreAILifetimeScope>(includeInactive: true);
                    if (scope != null) break;
                }

                Assert.IsNotNull(anObject: scope, message: scenePath);
                CoreAiLuaWorldModule module = scope.LuaWorldModule;
                Assert.IsNotNull(anObject: module, message: scenePath);
                Assert.AreEqual(expected: scope.transform, actual: module.transform.parent, message: scenePath);
                Assert.IsNotNull(anObject: module.WorldPrefabRegistry, message: scenePath);

                // WHY: only the mods scope grants the Full tier, so that is the flag a demo must set.
                CoreAiModsLifetimeScope modsScope = FindModsScope(scene: scene);
                if (fullAccess)
                {
                    Assert.IsNotNull(anObject: modsScope,
                        message: scenePath + " must contain a CoreAiModsLifetimeScope to grant Full.");
                    Assert.IsTrue(condition: modsScope.FullLuaAccessEnabled, message: scenePath);
                }
                else
                {
                    Assert.IsFalse(condition: modsScope != null && modsScope.FullLuaAccessEnabled, message: scenePath);
                }
            }
            finally
            {
                EditorSceneManager.CloseScene(scene: scene, removeScene: true);
            }
        }

        [TestCase(arg: "enableFullAccess")]
        [TestCase(arg: "enableFullPrivateAccess")]
        public void Module_LegacyFullFlags_StaySerializedButHidden(string fieldName)
        {
            FieldInfo field = typeof(CoreAiLuaWorldModule).GetField(
                name: fieldName,
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);

            Assert.IsNotNull(anObject: field, message: fieldName);
            Assert.IsNotNull(anObject: field.GetCustomAttribute<SerializeField>(),
                message: fieldName + " must stay serialized so existing scenes keep their data.");
            Assert.IsNotNull(anObject: field.GetCustomAttribute<HideInInspector>(),
                message: fieldName + " grants nothing and must not be offered in the inspector.");
        }

        [TestCase(arg1: typeof(CoreAiLuaWorldModule), arg2: "FullAccessEnabled")]
        [TestCase(arg1: typeof(CoreAiLuaWorldModule), arg2: "FullPrivateAccessEnabled")]
        [TestCase(arg1: typeof(CoreAILifetimeScope), arg2: "FullLuaAccessEnabled")]
        public void LegacyFullAccessors_AreObsoleteWarningsPointingAtModsScope(System.Type type, string propertyName)
        {
            PropertyInfo property = type.GetProperty(name: propertyName,
                bindingAttr: BindingFlags.Instance | BindingFlags.Public);
            Assert.IsNotNull(anObject: property, message: propertyName);

            System.ObsoleteAttribute obsolete = property.GetCustomAttribute<System.ObsoleteAttribute>();
            Assert.IsNotNull(anObject: obsolete,
                message: propertyName + " never grants Full and must be marked obsolete.");
            Assert.IsFalse(condition: obsolete.IsError,
                message: propertyName + " must stay a warning so existing callers compile.");
            StringAssert.Contains(expected: "CoreAiModsLifetimeScope", actual: obsolete.Message, message: propertyName);
        }

        [Test]
        public void ModsScope_FullLuaAccessors_ReadTheSerializedGrant()
        {
            GameObject root = new(name: "CoreAI Mods Scope");
            try
            {
                root.SetActive(value: false);
                CoreAiModsLifetimeScope modsScope = root.AddComponent<CoreAiModsLifetimeScope>();
                Assert.IsFalse(condition: modsScope.FullLuaAccessEnabled);
                Assert.IsFalse(condition: modsScope.FullLuaPrivateAccessEnabled);

                UnityEditor.SerializedObject serialized = new(obj: modsScope);
                serialized.FindProperty(propertyPath: "enableFullLuaAccess").boolValue = true;
                serialized.FindProperty(propertyPath: "enableFullLuaPrivateAccess").boolValue = true;
                serialized.ApplyModifiedPropertiesWithoutUndo();

                Assert.IsTrue(condition: modsScope.FullLuaAccessEnabled);
                Assert.IsTrue(condition: modsScope.FullLuaPrivateAccessEnabled);
            }
            finally
            {
                Object.DestroyImmediate(obj: root);
            }
        }

        private static CoreAiModsLifetimeScope FindModsScope(Scene scene)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                CoreAiModsLifetimeScope modsScope =
                    root.GetComponentInChildren<CoreAiModsLifetimeScope>(includeInactive: true);
                if (modsScope != null) return modsScope;
            }

            return null;
        }

        private static void SetLegacy(CoreAILifetimeScope scope, string fieldName, object value)
        {
            FieldInfo field = typeof(CoreAILifetimeScope).GetField(
                name: fieldName,
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: fieldName);
            field.SetValue(obj: scope, value: value);
        }

        private static void AssertFormerName(string fieldName, string oldName)
        {
            FieldInfo field = typeof(CoreAILifetimeScope).GetField(
                name: fieldName,
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: fieldName);
            FormerlySerializedAsAttribute attribute = field.GetCustomAttribute<FormerlySerializedAsAttribute>();
            Assert.IsNotNull(anObject: attribute, message: fieldName);
            Assert.AreEqual(expected: oldName, actual: attribute.oldName);
        }
    }
}
