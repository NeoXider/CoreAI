using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// One universal-prefix default: the static fallback with no settings asset and the portable options agree on
    /// the CRITICAL RULES block. The settings asset's default is pinned by the Unity-side twin
    /// (<c>AgentRoleDefinitionAssetEditModeTests.NewSettingsAsset_StartsWithThePortableUniversalPrefix</c>).
    /// </summary>
    public sealed class UniversalPrefixDefaultEditModeTests
    {
        private ICoreAISettings _savedInstance;

        [SetUp]
        public void SetUp()
        {
            _savedInstance = CoreAISettings.Instance;
            CoreAISettings.Instance = null;
            CoreAISettings.ResetOverrides();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAISettings.ResetOverrides();
            CoreAISettings.Instance = _savedInstance;
        }

        [Test]
        public void StaticFallbackAndPortableOptions_ShareTheCriticalRulesDefault()
        {
            CoreAISettingsOptions options = new();

            Assert.AreEqual(expected: CoreAISettings.DefaultUniversalSystemPromptPrefix,
                actual: CoreAISettings.UniversalSystemPromptPrefix);
            Assert.AreEqual(expected: CoreAISettings.DefaultUniversalSystemPromptPrefix,
                actual: options.UniversalSystemPromptPrefix);
            StringAssert.StartsWith(expected: "CRITICAL RULES FOR ALL AGENTS:",
                actual: CoreAISettings.DefaultUniversalSystemPromptPrefix);
        }

        [Test]
        public void ComposedPrompt_StartsWithTheDefaultPrefix()
        {
            AgentMemoryPolicy policy = new();
            AiPromptComposer composer = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: null, luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy,
                settings: new CoreAISettingsOptions());

            string prompt = composer.GetSystemPrompt(roleId: BuiltInAgentRoleIds.SmartChat);

            StringAssert.StartsWith(expected: CoreAISettings.DefaultUniversalSystemPromptPrefix + "\n", actual: prompt);
        }

        [Test]
        public void ClearedPrefix_SendsNoPrefix()
        {
            AiPromptComposer composer = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: null, luaScriptVersions: null, dataOverlayVersions: null,
                memoryPolicy: new AgentMemoryPolicy(),
                settings: new CoreAISettingsOptions { UniversalSystemPromptPrefix = "" });

            StringAssert.StartsWith(expected: "You are an advanced in-game assistant",
                actual: composer.GetSystemPrompt(roleId: BuiltInAgentRoleIds.SmartChat));
        }
    }
}
