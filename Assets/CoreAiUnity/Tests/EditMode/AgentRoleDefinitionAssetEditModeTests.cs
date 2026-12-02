using System.Linq;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Unity;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The Inspector-authored role definition maps onto the portable <see cref="RoleDefinition"/> field for
    /// field, overrides a built-in role through the installer, and the settings asset starts with the same
    /// universal prefix as the portable settings.
    /// </summary>
    public sealed class AgentRoleDefinitionAssetEditModeTests
    {
        private AgentRoleDefinitionAsset _asset;

        [SetUp]
        public void SetUp()
        {
            _asset = ScriptableObject.CreateInstance<AgentRoleDefinitionAsset>();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(obj: _asset);
        }

        [Test]
        public void EveryShippedDefinition_SurvivesTheAssetRoundTrip()
        {
            foreach (RoleDefinition shipped in BuiltInRoleDefinitions.CreateAll())
            {
                _asset.CopyFrom(definition: shipped);
                RoleDefinition back = _asset.ToRoleDefinition();

                AgentMemoryPolicy fromShipped = new();
                AgentMemoryPolicy fromAsset = new();
                fromShipped.ApplyRoleDefinition(definition: shipped);
                fromAsset.ApplyRoleDefinition(definition: back);
                Assert.AreEqual(expected: Describe(policy: fromShipped, roleId: shipped.Id),
                    actual: Describe(policy: fromAsset, roleId: shipped.Id), message: shipped.Id);
                CollectionAssert.AreEqual(expected: shipped.ToolProfiles, actual: back.ToolProfiles,
                    message: shipped.Id);
            }
        }

        [Test]
        public void OptionalFields_MapToInheritWhenOff_AndToTheValueWhenOn()
        {
            _asset.CopyFrom(definition: new RoleDefinition(id: "Scout"));
            RoleDefinition inherit = _asset.ToRoleDefinition();
            Assert.IsNull(anObject: inherit.MaxToolCallRoundtrips);
            Assert.IsNull(anObject: inherit.MaxOutputTokens);
            Assert.IsNull(anObject: inherit.Temperature);
            Assert.IsNull(anObject: inherit.AllowDuplicateToolCalls);
            Assert.IsNull(anObject: inherit.EnableStreaming);
            Assert.IsNull(anObject: inherit.CompactionTriggerRatio);

            _asset.CopyFrom(definition: new RoleDefinition(id: "Scout")
            {
                MaxToolCallRoundtrips = 0,
                MaxOutputTokens = 256,
                Temperature = 0.7f,
                AllowDuplicateToolCalls = true,
                EnableStreaming = false,
                CompactionTriggerRatio = 0.5f,
                RoutingProfileId = "fast",
                PromptRoleId = BuiltInAgentRoleIds.AiNpc
            });
            RoleDefinition set = _asset.ToRoleDefinition();
            Assert.AreEqual(expected: 0, actual: set.MaxToolCallRoundtrips, message: "0 stays unlimited, not inherit");
            Assert.AreEqual(expected: 256, actual: set.MaxOutputTokens);
            Assert.AreEqual(expected: 0.7f, actual: set.Temperature);
            Assert.AreEqual(expected: true, actual: set.AllowDuplicateToolCalls);
            Assert.AreEqual(expected: false, actual: set.EnableStreaming);
            Assert.AreEqual(expected: 0.5f, actual: set.CompactionTriggerRatio);
            Assert.AreEqual(expected: "fast", actual: set.RoutingProfileId);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.AiNpc, actual: set.PromptRoleId);
        }

        [Test]
        public void Installer_AppliesAnAssetOverABuiltInRole_AndSkipsOneWithoutId()
        {
            AgentRoleDefinitionAsset unnamed = ScriptableObject.CreateInstance<AgentRoleDefinitionAsset>();
            try
            {
                RoleDefinition npc = BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.AiNpc);
                npc.UseMemoryTool = false;
                _asset.CopyFrom(definition: npc);
                AgentMemoryPolicy policy = new();
                Logging.ILog saved = Logging.Log.Instance;
                Logging.Log.Instance = Logging.NullLog.Instance;
                int applied;
                try
                {
                    applied = AgentRoleDefinitionsInstaller.ApplyDefinitions(policy: policy,
                        definitions: new[] { _asset, null, unnamed });
                }
                finally
                {
                    Logging.Log.Instance = saved;
                }

                Assert.AreEqual(expected: 1, actual: applied);
                Assert.IsFalse(condition: policy.IsMemoryEnabled(roleId: BuiltInAgentRoleIds.AiNpc));
                Assert.IsTrue(condition: policy.IsMemoryEnabled(roleId: BuiltInAgentRoleIds.SmartChat),
                    message: "other roles keep the shipped data");
            }
            finally
            {
                Object.DestroyImmediate(obj: unnamed);
            }
        }

        [Test]
        public void NewSettingsAsset_StartsWithThePortableUniversalPrefix()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                Assert.AreEqual(expected: CoreAISettings.DefaultUniversalSystemPromptPrefix,
                    actual: settings.UniversalSystemPromptPrefix);
                Assert.AreEqual(expected: new CoreAISettingsOptions().UniversalSystemPromptPrefix,
                    actual: settings.UniversalSystemPromptPrefix);
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        private static string Describe(AgentMemoryPolicy policy, string roleId)
        {
            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: roleId);
            return string.Join(separator: "|",
                config.UseMemoryTool, config.DefaultAction, config.AllowDuplicateToolCalls, config.WithChatHistory,
                config.PersistChatHistory, config.ContextTokens, config.MaxChatHistoryMessages, config.MaxOutputTokens,
                config.MaxToolCallRoundtrips, config.ToolResultMemory, config.Temperature,
                config.UseLlmContextCompaction, config.CompactionTriggerRatio,
                policy.IsUniversalPrefixOverridden(roleId: roleId),
                string.Join(separator: ",", value: policy.GetToolProfilesForRole(roleId: roleId).ToArray()));
        }
    }
}
