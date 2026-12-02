using System.Collections;
using System.Reflection;
using CoreAI;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>Fast runtime composition coverage for the optional Lua/world-command child module.</summary>
    public sealed class CoreAiLuaWorldModulePlayModeTests
    {
        private CoreAISettingsAsset _previousSettings;
        private CoreAISettingsAsset _settings;
        private GameObject _root;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _previousSettings = CoreAISettingsAsset.Instance;
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _settings.ConfigureOffline();
            CoreAISettingsAsset.SetInstance(settings: _settings);

            _root = new GameObject(name: "CoreAI Lua Module Runtime Test");
            _root.SetActive(value: false);
            CoreAILifetimeScope scope = _root.AddComponent<CoreAILifetimeScope>();
            typeof(CoreAILifetimeScope)
                .GetField(name: "coreAiSettings", bindingAttr: BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(obj: scope, value: _settings);

            GameObject child = new(name: "Lua and World Commands");
            child.transform.SetParent(parent: _root.transform, worldPositionStays: false);
            child.AddComponent<CoreAiLuaWorldModule>();

            _root.SetActive(value: true);
            CoreAi.Invalidate();
            yield return null;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_root != null) Object.Destroy(obj: _root);

            CoreAISettingsAsset.SetInstance(settings: _previousSettings);
            CoreAi.Invalidate();
            if (_settings != null) Object.Destroy(obj: _settings);

            yield return null;
        }

        [UnityTest]
        public IEnumerator ChildModule_ComposesWithRealRootScope()
        {
            CoreAILifetimeScope scope = _root.GetComponent<CoreAILifetimeScope>();
            CoreAiLuaWorldModule module = _root.GetComponentInChildren<CoreAiLuaWorldModule>(includeInactive: true);

            Assert.AreSame(expected: module, actual: scope.LuaWorldModule);
            Assert.IsTrue(condition: CoreAi.IsReady);
            yield break;
        }
    }
}
