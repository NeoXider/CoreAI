using System;
using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Editor;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// <see cref="CoreAILlmModuleBuildGuard"/> refuses a player build whose shipped settings select a mode that
    /// needs <c>COREAI_LLM</c> while the target has no such define, and lets every other build through: the
    /// define present, Offline, or Auto without a model.
    /// </summary>
    [TestFixture]
    public sealed class CoreAILlmModuleBuildGuardEditModeTests
    {
        private readonly List<Object> _created = new();

        [TearDown]
        public void TearDown()
        {
            foreach (Object created in _created)
                if (created != null)
                    Object.DestroyImmediate(obj: created);

            _created.Clear();
        }

        private CoreAISettingsAsset Settings(Action<CoreAISettingsAsset> configure)
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _created.Add(item: settings);
            configure(obj: settings);
            return settings;
        }

        [Test]
        public void HttpMode_WithoutTheDefine_FailsTheBuild_NamingModeTargetAndFix()
        {
            string failure = CoreAILlmModuleBuildGuard.Evaluate(
                settings: Settings(s =>
                    s.ConfigureClientOwnedApi(baseUrl: "https://openrouter.ai/api/v1", key: "", model: "some/model")),
                targetDefines: "COREAI_LUA;DOTWEEN", targetName: "WebGL");

            Assert.IsNotNull(anObject: failure);
            StringAssert.Contains(expected: "ClientOwnedApi", actual: failure);
            StringAssert.Contains(expected: "'WebGL'", actual: failure);
            StringAssert.Contains(expected: "COREAI_LLM", actual: failure);
            StringAssert.Contains(expected: "Offline", actual: failure);
        }

        [Test]
        public void HttpMode_WithTheDefine_Builds()
        {
            Assert.IsNull(anObject: CoreAILlmModuleBuildGuard.Evaluate(
                settings: Settings(s =>
                    s.ConfigureClientOwnedApi(baseUrl: "https://openrouter.ai/api/v1", key: "", model: "some/model")),
                targetDefines: "COREAI_LUA; COREAI_LLM ;DOTWEEN", targetName: "WebGL"));
        }

        [Test]
        public void OfflineAndAutoWithoutAModel_BuildWithoutTheDefine()
        {
            Assert.IsNull(anObject: CoreAILlmModuleBuildGuard.Evaluate(settings: Settings(s => s.ConfigureOffline()),
                targetDefines: "", targetName: "Standalone"));
            Assert.IsNull(anObject: CoreAILlmModuleBuildGuard.Evaluate(
                settings: Settings(s => s.SetModelResolution(mode: LlmExecutionMode.Auto, backend: LlmBackendType.Auto,
                    model: "", ggufPath: "")),
                targetDefines: null, targetName: "Standalone"));
        }

        [Test]
        public void LocalModel_WithoutTheDefine_FailsTheBuild()
        {
            Assert.IsNotNull(anObject: CoreAILlmModuleBuildGuard.Evaluate(
                settings: Settings(s => s.ConfigureLlmUnity()), targetDefines: "",
                targetName: "Standalone"));
        }

        [Test]
        public void MissingSettings_NeverFailsTheBuild()
        {
            Assert.IsNull(anObject: CoreAILlmModuleBuildGuard.Evaluate(settings: null, targetDefines: "",
                targetName: "Standalone"));
        }

        [TestCase(arg1: "COREAI_LLM", arg2: true)]
        [TestCase(arg1: "A;COREAI_LLM", arg2: true)]
        [TestCase(arg1: " COREAI_LLM ;B", arg2: true)]
        [TestCase(arg1: "COREAI_LLMUNITY", arg2: false)]
        [TestCase(arg1: "NOT_COREAI_LLM", arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        public void HasDefine_MatchesWholeSymbolsOnly(string defines, bool expected)
        {
            Assert.AreEqual(expected: expected,
                actual: CoreAILlmModuleBuildGuard.HasDefine(defines: defines, define: "COREAI_LLM"));
        }
    }
}
