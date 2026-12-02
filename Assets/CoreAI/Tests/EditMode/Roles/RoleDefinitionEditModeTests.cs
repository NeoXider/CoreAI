using System;
using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Role definitions as data: the nine shipped definitions, a host definition replacing a built-in role without
    /// code, a definition adding a role, the prompt reference and inline prompt, and the copy-on-apply contract.
    /// </summary>
    public sealed class RoleDefinitionEditModeTests
    {
        [Test]
        public void ShippedDefinitions_AreTheNineBuiltInRoles_AsFreshCopies()
        {
            IReadOnlyList<RoleDefinition> first = BuiltInRoleDefinitions.CreateAll();
            IReadOnlyList<RoleDefinition> second = BuiltInRoleDefinitions.CreateAll();

            CollectionAssert.AreEqual(expected: BuiltInAgentRoleIds.AllBuiltInRoles,
                actual: first.Select(d => d.Id).ToArray());
            Assert.AreNotSame(expected: first[index: 0], actual: second[index: 0],
                message: "every call hands out copies a host may edit freely");
            Assert.IsFalse(condition: BuiltInRoleDefinitions.TryCreate(roleId: "Blacksmith", definition: out _));
            Assert.Throws<ArgumentException>(() => BuiltInRoleDefinitions.Create(roleId: "Blacksmith"));
        }

        [Test]
        public void HostDefinition_ReplacesABuiltInRole_AndLeavesTheOthersAsShipped()
        {
            AgentMemoryPolicy policy = new();
            // WHY the examples: the recorded text describes the former nine roles, three of which are examples now.
            ExampleAgentRoles.Apply(policy: policy);
            RoleDefinition agent = BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.Agent);
            agent.WithChatHistory = true;
            agent.MaxToolCallRoundtrips = 5;
            agent.Temperature = 0.4f;
            agent.AdditionalSystemPrompt = "Prefer small mods.";

            policy.ApplyRoleDefinition(definition: agent);

            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: BuiltInAgentRoleIds.Agent);
            Assert.IsTrue(condition: config.WithChatHistory);
            Assert.AreEqual(expected: 5, actual: config.MaxToolCallRoundtrips);
            Assert.AreEqual(expected: 0.4f, actual: config.Temperature);
            Assert.IsTrue(condition: policy.TryGetAdditionalSystemPrompt(roleId: BuiltInAgentRoleIds.Agent,
                prompt: out string overlay));
            Assert.AreEqual(expected: "Prefer small mods.", actual: overlay);

            string[] expected = AgentMemoryPolicyGoldenSnapshotEditModeTests.GoldenFreshPolicy.Split(separator: '\n');
            string[] actual = AgentMemoryPolicyGoldenSnapshotEditModeTests.DescribeFreshPolicy(policy: policy)
                .Split(separator: '\n');
            for (int i = 0; i < expected.Length; i++)
            {
                // WHY the empty-config line too: it describes a fresh RoleConfig, whose defaults follow the Agent.
                if (expected[i].StartsWith(value: BuiltInAgentRoleIds.Agent + "|",
                        comparisonType: StringComparison.Ordinal) ||
                    expected[i].StartsWith(value: "empty role config=", comparisonType: StringComparison.Ordinal))
                {
                    Assert.AreNotEqual(expected: expected[i], actual: actual[i],
                        message: "the override must reach the Agent line");
                    continue;
                }

                Assert.AreEqual(expected: expected[i], actual: actual[i],
                    message: "an override of one role must not move another");
            }
        }

        [Test]
        public void ApplyingTheShippedDefinitionAgain_RestoresTheBuiltInRole()
        {
            AgentMemoryPolicy policy = new();
            ExampleAgentRoles.Apply(policy: policy);
            RoleDefinition changed = BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.SmartChat);
            changed.UseMemoryTool = false;
            changed.OverrideUniversalPrefix = true;
            changed.EnableStreaming = false;
            policy.ApplyRoleDefinition(definition: changed);

            policy.ApplyRoleDefinition(
                definition: BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.SmartChat));

            Assert.AreEqual(expected: AgentMemoryPolicyGoldenSnapshotEditModeTests.GoldenFreshPolicy,
                actual: AgentMemoryPolicyGoldenSnapshotEditModeTests.DescribeFreshPolicy(policy: policy),
                message: "a definition is the whole role: prefix opt-out and streaming preference go with it");
        }

        [Test]
        public void DefinitionForANewRole_RegistersIt()
        {
            AgentMemoryPolicy policy = new();
            Assert.IsFalse(condition: policy.HasRole(roleId: "Blacksmith"));

            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "  Blacksmith  ")
            {
                UseMemoryTool = false,
                WithChatHistory = false,
                RoutingProfileId = "small-local"
            });

            Assert.IsTrue(condition: policy.HasRole(roleId: "Blacksmith"), message: "the id is trimmed on apply");
            Assert.IsFalse(condition: policy.IsMemoryEnabled(roleId: "Blacksmith"));
            Assert.IsFalse(condition: policy.GetRoleConfig(roleId: "Blacksmith").WithChatHistory);
            Assert.IsTrue(condition: policy.TryGetRoutingProfile(roleId: "Blacksmith",
                routingProfileId: out string routing));
            Assert.AreEqual(expected: "small-local", actual: routing);
            Assert.IsFalse(
                condition: policy.TryGetRoutingProfile(roleId: "Merchant", routingProfileId: out _),
                message: "built-in roles prefer no routing profile");
        }

        [Test]
        public void AppliedDefinition_IsACopy()
        {
            AgentMemoryPolicy policy = new();
            RoleDefinition definition = new(id: "Guard") { MaxChatHistoryMessages = 12 };
            policy.ApplyRoleDefinition(definition: definition);

            definition.MaxChatHistoryMessages = 99;
            definition.Id = "Other";

            Assert.AreEqual(expected: 12, actual: policy.GetRoleConfig(roleId: "Guard").MaxChatHistoryMessages);
            Assert.IsTrue(
                condition: policy.TryGetRoleDefinition(roleId: "Guard", definition: out RoleDefinition stored));
            Assert.AreEqual(expected: "Guard", actual: stored.Id);
            stored.MaxChatHistoryMessages = 1;
            Assert.AreEqual(expected: 12, actual: policy.GetRoleConfig(roleId: "Guard").MaxChatHistoryMessages,
                message: "the record handed back is a copy too");
        }

        [Test]
        public void DefinitionWithoutId_IsRefused()
        {
            AgentMemoryPolicy policy = new();

            Assert.Throws<ArgumentNullException>(() => policy.ApplyRoleDefinition(definition: null));
            Assert.Throws<ArgumentException>(() =>
                policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "   ")));
        }

        [Test]
        public void NegativeRoundtripAndOutputCaps_MeanInherit()
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Scout")
                { MaxToolCallRoundtrips = -1, MaxOutputTokens = -5 });

            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: "Scout");
            Assert.IsNull(anObject: config.MaxToolCallRoundtrips);
            Assert.IsNull(anObject: config.MaxOutputTokens);
        }

        [Test]
        public void PromptReference_BorrowsAnotherRolesBasePrompt()
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Blacksmith")
                { PromptRoleId = BuiltInAgentRoleIds.AiNpc });
            AiPromptComposer composer = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: null, luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy,
                settings: new CoreAISettingsOptions { UniversalSystemPromptPrefix = "" });

            string prompt = composer.GetSystemPrompt(roleId: "Blacksmith");

            StringAssert.StartsWith(expected: "You are an in-world NPC voice", actual: prompt);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.AiNpc,
                actual: policy.ResolvePromptRoleId(roleId: "Blacksmith"));
        }

        [Test]
        public void WithoutAPromptReference_ARoleKeepsItsOwnPrompt()
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Blacksmith"));
            AiPromptComposer composer = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: null, luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy,
                settings: new CoreAISettingsOptions { UniversalSystemPromptPrefix = "" });

            StringAssert.Contains(expected: "\"Blacksmith\"", actual: composer.GetSystemPrompt(roleId: "Blacksmith"));
            Assert.AreEqual(expected: "Blacksmith", actual: policy.ResolvePromptRoleId(roleId: "Blacksmith"));
        }

        [Test]
        public void InlineSystemPrompt_ReplacesTheChain_ButARequestOverrideStillWins()
        {
            AgentMemoryPolicy policy = new();
            RoleDefinition npc = BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.AiNpc);
            npc.SystemPrompt = "You are a grumpy dwarf trader.";
            npc.AdditionalSystemPrompt = "Prices are in gold.";
            policy.ApplyRoleDefinition(definition: npc);
            AiPromptComposer composer = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: null, luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy,
                settings: new CoreAISettingsOptions { UniversalSystemPromptPrefix = "RULES" });

            Assert.AreEqual(expected: "RULES\nYou are a grumpy dwarf trader.\n\nPrices are in gold.",
                actual: composer.GetSystemPrompt(roleId: BuiltInAgentRoleIds.AiNpc));
            Assert.AreEqual(expected: "RULES\nPer request.\n\nPrices are in gold.",
                actual: composer.GetSystemPrompt(roleId: BuiltInAgentRoleIds.AiNpc,
                    overrideBasePrompt: "Per request."));
        }

        [Test]
        public void OverrideUniversalPrefix_FromADefinition_DropsThePrefix()
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "JsonParser")
            {
                SystemPrompt = "Return JSON.",
                OverrideUniversalPrefix = true
            });
            AiPromptComposer composer = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: null, luaScriptVersions: null, dataOverlayVersions: null, memoryPolicy: policy,
                settings: new CoreAISettingsOptions { UniversalSystemPromptPrefix = "RULES" });

            Assert.AreEqual(expected: "Return JSON.", actual: composer.GetSystemPrompt(roleId: "JsonParser"));
        }

        [Test]
        public void InlineSkills_ReachTheRolesCatalog_AndLeaveWithTheDefinition()
        {
            AgentMemoryPolicy policy = new();
            SkillSet forging = SkillSet.FromTextContent(name: "Forging", description: "Forge items.",
                instructionsContent: "Heat, hammer, quench.");
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Blacksmith") { Skills = new[] { forging } });

            CollectionAssert.AreEqual(expected: new[] { "Forging" },
                actual: policy.GetSkillsForRole(roleId: "Blacksmith").Select(s => s.Name));
            string[] blacksmithTools =
                AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: "Blacksmith"));
            CollectionAssert.Contains(collection: blacksmithTools, actual: "read_skill");
            CollectionAssert.DoesNotContain(collection: blacksmithTools, actual: "call_skill_tool",
                message: "instruction-only skills give call_skill_tool nothing to call");

            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Blacksmith"));

            Assert.IsEmpty(collection: policy.GetSkillsForRole(roleId: "Blacksmith"));
            CollectionAssert.AreEqual(expected: new[] { "memory" },
                actual: AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: "Blacksmith")),
                message: "a catalog emptied by the new definition takes its meta-tools with it");
        }

        [Test]
        public void HostSkill_SurvivesARedefinition()
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Blacksmith")
            {
                Skills = new[]
                {
                    SkillSet.FromTextContent(name: "Forging", description: "Forge items.",
                        instructionsContent: "Hammer.")
                }
            });
            policy.AddSkillForRole(roleId: "Blacksmith",
                skill: SkillSet.FromTextContent(name: "Haggling", description: "Haggle.",
                    instructionsContent: "Smile."));

            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Blacksmith"));

            CollectionAssert.AreEqual(expected: new[] { "Haggling" },
                actual: policy.GetSkillsForRole(roleId: "Blacksmith").Select(s => s.Name));
            string[] blacksmithTools =
                AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: "Blacksmith"));
            CollectionAssert.Contains(collection: blacksmithTools, actual: "read_skill");
            CollectionAssert.DoesNotContain(collection: blacksmithTools, actual: "call_skill_tool",
                message: "instruction-only skills give call_skill_tool nothing to call");
        }
    }
}
