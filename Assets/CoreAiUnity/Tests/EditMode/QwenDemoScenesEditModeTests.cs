#if UNITY_EDITOR && COREAI_HAS_LLMUNITY
using System;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using LLMUnity;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoreAI.Tests.EditMode
{
    public sealed class QwenDemoScenesEditModeTests
    {
        private const string GenieScenePath = "Assets/CoreAI.Demos/QwenDemo/QwenGenieDemo.unity";
        private const string SpellcraftScenePath = "Assets/CoreAI.Demos/QwenDemo/QwenSpellcraftDemo.unity";

        [Test]
        public void QwenDemos_RequireNativeToolCalls()
        {
            Type meter = Type.GetType(typeName: "CoreAI.Demos.QwenDemo.LlmMeter, CoreAI.Demos", throwOnError: true);
            object mode = meter.GetProperty(name: "ToolChoiceMode")?.GetValue(obj: null);
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireAny, actual: mode);

            MethodInfo build = meter.GetMethod(name: "BuildTaskRequest");
            AiTaskRequest request = (AiTaskRequest)build.Invoke(obj: null,
                parameters: new object[] { "DemoMage", "мега молния", 160, new[] { "cast_spell" } });
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireSpecific, actual: request.ForcedToolMode);
            Assert.AreEqual(expected: "cast_spell", actual: request.RequiredToolName);

            AiTaskRequest multiToolRequest = (AiTaskRequest)build.Invoke(obj: null,
                parameters: new object[] { "Demo", "choose", 160, new[] { "first", "second" } });
            Assert.AreEqual(expected: LlmToolChoiceMode.RequireAny, actual: multiToolRequest.ForcedToolMode);
            Assert.AreEqual(expected: string.Empty, actual: multiToolRequest.RequiredToolName);
        }

        [Test]
        public void SpellcraftPrompt_MapsRussianLightningToStorm()
        {
            Type spellcraft = Type.GetType(
                typeName: "CoreAI.Demos.QwenDemo.SpellcraftDemo, CoreAI.Demos", throwOnError: true);
            FieldInfo promptField = spellcraft.GetField(name: "SystemPrompt",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            string prompt = (string)promptField.GetRawConstantValue();

            StringAssert.Contains(expected: "молния, гром, гроза", actual: prompt);
            StringAssert.Contains(expected: "'мега молния' => cast_spell(element='storm', power=3)", actual: prompt);
            StringAssert.Contains(expected: "Never answer with element/power as text", actual: prompt);
        }

        [TestCase(arg1: null, arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        [TestCase(arg1: "   ", arg2: false)]
        [TestCase(arg1: "native startup failed", arg2: true)]
        public void HotReload_EmptyRestoredError_DoesNotDisableDemo(string error, bool expected)
        {
            Type state = Type.GetType(typeName: "CoreAI.Demos.QwenDemo.QwenDemoState, CoreAI.Demos",
                throwOnError: true);
            MethodInfo predicate = state.GetMethod(name: "HasBlockingError");

            Assert.AreEqual(expected: expected,
                actual: predicate.Invoke(obj: null, parameters: new object[] { error }));
        }

        [Test]
        public void CompactGameView_UsesNonOverlappingHudPanels()
        {
            Type layout = Type.GetType(typeName: "CoreAI.Demos.QwenDemo.QwenDemoLayout, CoreAI.Demos",
                throwOnError: true);
            object[] args = { 745f, 524f, null, null };
            layout.GetMethod(name: "Calculate")?.Invoke(obj: null, parameters: args);
            Rect top = (Rect)args[2];
            Rect log = (Rect)args[3];

            Assert.LessOrEqual(arg1: top.xMax, arg2: 745f);
            Assert.LessOrEqual(arg1: top.yMax, arg2: log.yMin);
            Assert.LessOrEqual(arg1: log.yMax, arg2: 524f);
            Assert.GreaterOrEqual(arg1: top.height, arg2: 250f);
        }

        [TestCase(arg1: 320f, arg2: 360f)]
        [TestCase(arg1: 480f, arg2: 270f)]
        [TestCase(arg1: 745f, arg2: 524f)]
        [TestCase(arg1: 1920f, arg2: 1080f)]
        public void EverySupportedGameView_UsesBoundedNonOverlappingHudPanels(float width, float height)
        {
            Type layout = Type.GetType(typeName: "CoreAI.Demos.QwenDemo.QwenDemoLayout, CoreAI.Demos",
                throwOnError: true);
            object[] args = { width, height, null, null };
            layout.GetMethod(name: "Calculate")?.Invoke(obj: null, parameters: args);
            Rect top = (Rect)args[2];
            Rect log = (Rect)args[3];

            Assert.Greater(arg1: top.width, arg2: 0f);
            Assert.Greater(arg1: top.height, arg2: 0f);
            Assert.Greater(arg1: log.height, arg2: 0f);
            Assert.LessOrEqual(arg1: top.xMax, arg2: width + 0.01f);
            Assert.LessOrEqual(arg1: top.yMax, arg2: log.yMin + 0.01f);
            Assert.LessOrEqual(arg1: log.yMax, arg2: height + 0.01f);
        }

        [Test]
        public void NarrowPanel_StacksActionButtons()
        {
            Type layout = Type.GetType(typeName: "CoreAI.Demos.QwenDemo.QwenDemoLayout, CoreAI.Demos",
                throwOnError: true);
            MethodInfo method = layout.GetMethod(name: "StackActionButtons");

            Assert.IsTrue(condition: (bool)method.Invoke(obj: null, parameters: new object[] { 320f }));
            Assert.IsFalse(condition: (bool)method.Invoke(obj: null, parameters: new object[] { 560f }));
        }

        [Test]
        public void SpellcraftTarget_RemainsInTheWorldLaneBeyondTheCompactHud()
        {
            Type spellcraft = Type.GetType(
                typeName: "CoreAI.Demos.QwenDemo.SpellcraftDemo, CoreAI.Demos", throwOnError: true);
            FieldInfo targetX = spellcraft.GetField(name: "TargetWorldX",
                bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);

            Assert.IsNotNull(anObject: targetX);
            Assert.GreaterOrEqual(arg1: (float)targetX.GetRawConstantValue(), arg2: 5f);
        }

        [Test]
        public void ToolsOnlyContract_RejectsMissingFailedUnexpectedAndMultipleCalls()
        {
            Type contract = Type.GetType(typeName: "CoreAI.Demos.QwenDemo.QwenToolContract, CoreAI.Demos",
                throwOnError: true);
            MethodInfo validate = contract.GetMethod(name: "ValidateExactlyOne");
            string[] allowed = { "cast_spell" };

            Assert.IsNotNull(anObject: validate.Invoke(obj: null,
                parameters: new object[] { Array.Empty<LlmToolCallTrace>(), allowed }));
            Assert.IsNotNull(anObject: validate.Invoke(obj: null, parameters: new object[]
            {
                new[]
                {
                    new LlmToolCallTrace(name: "cast_spell", success: false, durationMs: 1, source: "native",
                        detail: "bad args")
                },
                allowed
            }));
            Assert.IsNotNull(anObject: validate.Invoke(obj: null, parameters: new object[]
            {
                new[] { new LlmToolCallTrace(name: "other", success: true, durationMs: 1, source: "native") }, allowed
            }));
            Assert.IsNotNull(anObject: validate.Invoke(obj: null, parameters: new object[]
            {
                new[]
                {
                    new LlmToolCallTrace(name: "cast_spell", success: true, durationMs: 1, source: "native"),
                    new LlmToolCallTrace(name: "cast_spell", success: true, durationMs: 1, source: "native")
                },
                allowed
            }));
            Assert.IsNull(anObject: validate.Invoke(obj: null, parameters: new object[]
            {
                new[] { new LlmToolCallTrace(name: "cast_spell", success: true, durationMs: 1, source: "native") },
                allowed
            }));
        }

        [Test]
        public void DeterminismVerdict_RejectsConsistentToolFailure()
        {
            Type verdict = Type.GetType(typeName: "CoreAI.Demos.QwenDemo.QwenDeterminismVerdict, CoreAI.Demos",
                throwOnError: true);
            MethodInfo passed = verdict.GetMethod(name: "Passed");

            Assert.IsFalse(condition: (bool)passed.Invoke(obj: null, parameters: new object[] { 5, 0, 5, 0 }));
            Assert.IsFalse(condition: (bool)passed.Invoke(obj: null, parameters: new object[] { 5, 4, 1, 1 }));
            Assert.IsFalse(condition: (bool)passed.Invoke(obj: null, parameters: new object[] { 5, 5, 0, 2 }));
            Assert.IsTrue(condition: (bool)passed.Invoke(obj: null, parameters: new object[] { 5, 5, 0, 1 }));
        }

        [TestCase(arg1: GenieScenePath, arg2: "CoreAI.Demos.QwenDemo.GenieDemo")]
        [TestCase(arg1: SpellcraftScenePath, arg2: "CoreAI.Demos.QwenDemo.SpellcraftDemo")]
        public void Scene_HasStandaloneLocalModelComposition(string scenePath, string controllerType)
        {
            Scene scene = EditorSceneManager.OpenScene(scenePath: scenePath, mode: OpenSceneMode.Additive);
            try
            {
                GameObject[] roots = scene.GetRootGameObjects();
                CoreAILifetimeScope scope = FindInRoots<CoreAILifetimeScope>(roots: roots);
                Assert.IsNotNull(anObject: scope, message: "Standalone Qwen demo must contain CoreAILifetimeScope.");
                Assert.IsNotNull(anObject: FindInRoots<Camera>(roots: roots),
                    message: "Standalone Qwen demo must contain a camera.");
                Assert.IsNotNull(anObject: FindBehaviour(roots: roots, fullTypeName: controllerType),
                    message: "Standalone Qwen demo controller is missing.");
                MonoBehaviour controller = FindBehaviour(roots: roots, fullTypeName: controllerType);
                Assert.IsNotNull(anObject: controller.GetType().GetField(name: "_toolTurnGuard",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic));
                Assert.IsNotNull(anObject: controller.GetType().GetField(name: "_ready",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic));
                Assert.IsNull(anObject: FindInRoots<LLM>(roots: roots),
                    message: "CoreAI must create and configure the LLMUnity host at runtime.");
                Assert.IsNull(anObject: FindInRoots<LLMAgent>(roots: roots),
                    message: "CoreAI must create and configure the LLMAgent at runtime.");

                CoreAISettingsAsset settings = scope.Settings;
                Assert.IsNotNull(anObject: settings, message: "Standalone Qwen demo must assign dedicated settings.");
                Assert.AreEqual(expected: LlmExecutionMode.LocalModel, actual: settings.ExecutionMode);
                StringAssert.Contains(expected: "Qwen3.5-0.8B", actual: settings.GgufModelPath);
                Assert.IsTrue(condition: settings.LlmUnityAutoCreateRuntimeHost);
                Assert.IsTrue(condition: settings.LlmUnityAutostartLocalServer);

                foreach (GameObject root in roots)
                    Assert.Zero(actual: GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go: root),
                        message: $"Scene object '{root.name}' has a missing script.");
            }
            finally
            {
                EditorSceneManager.CloseScene(scene: scene, removeScene: true);
            }
        }

        private static T FindInRoots<T>(GameObject[] roots) where T : Component
        {
            foreach (GameObject root in roots)
            {
                T component = root.GetComponentInChildren<T>(includeInactive: true);
                if (component != null) return component;
            }

            return null;
        }

        private static MonoBehaviour FindBehaviour(GameObject[] roots, string fullTypeName)
        {
            foreach (GameObject root in roots)
            foreach (MonoBehaviour behaviour in root.GetComponentsInChildren<MonoBehaviour>(includeInactive: true))
                if (behaviour != null && string.Equals(a: behaviour.GetType().FullName, b: fullTypeName,
                        comparisonType: StringComparison.Ordinal))
                    return behaviour;

            return null;
        }
    }
}
#endif
