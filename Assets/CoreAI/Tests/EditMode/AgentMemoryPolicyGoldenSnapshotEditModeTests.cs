using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Golden snapshot of the per-role state a fresh <see cref="AgentMemoryPolicy"/> holds for every built-in role,
    /// and of the tool and skill wiring the shipped installers give those roles. The expected text was recorded
    /// from the policy as it was before role definitions and tool profiles existed (the hard-coded constructor
    /// and the direct <c>AddToolForRole(Agent, ...)</c> installer calls), so any drift in the data-driven
    /// replacement shows up here as a one-line diff. The recorded text describes a fresh policy WITH the example
    /// pack applied (<see cref="ExampleAgentRoles"/>), while a fresh policy alone does not configure the example
    /// role (<see cref="FreshPolicy_WithoutTheExamples_NoLongerConfiguresTheFormerRoles"/>).
    /// </summary>
    public sealed class AgentMemoryPolicyGoldenSnapshotEditModeTests
    {
        internal const string GoldenFreshPolicy =
            "Agent|known=True|memory=True|action=Append|duplicates=-|history=False|persist=False|context=0|maxMessages=30|maxOutput=-|roundtrips=0|toolResults=Full|temperature=-|reasoning=-|sampling=-|llmCompaction=True|ratio=-|tools=memory|skills=|prefixOverride=False|streaming=-|additionalPrompt=-\n" +
            "Analyzer|known=True|memory=True|action=Append|duplicates=-|history=True|persist=False|context=0|maxMessages=30|maxOutput=-|roundtrips=-|toolResults=Full|temperature=-|reasoning=-|sampling=-|llmCompaction=True|ratio=-|tools=memory|skills=|prefixOverride=False|streaming=-|additionalPrompt=-\n" +
            "AINpc|known=True|memory=True|action=Append|duplicates=-|history=True|persist=False|context=0|maxMessages=30|maxOutput=-|roundtrips=-|toolResults=Full|temperature=-|reasoning=-|sampling=-|llmCompaction=True|ratio=-|tools=memory|skills=|prefixOverride=False|streaming=-|additionalPrompt=-\n" +
            "PlainChat|known=True|memory=False|action=Append|duplicates=-|history=True|persist=True|context=0|maxMessages=30|maxOutput=-|roundtrips=-|toolResults=Full|temperature=-|reasoning=-|sampling=-|llmCompaction=True|ratio=-|tools=|skills=|prefixOverride=False|streaming=-|additionalPrompt=-\n" +
            "SmartChat|known=True|memory=True|action=Append|duplicates=-|history=True|persist=True|context=0|maxMessages=30|maxOutput=-|roundtrips=-|toolResults=Full|temperature=-|reasoning=-|sampling=-|llmCompaction=True|ratio=-|tools=memory|skills=|prefixOverride=False|streaming=-|additionalPrompt=-\n" +
            "Creator|known=True|memory=True|action=Append|duplicates=-|history=True|persist=False|context=0|maxMessages=30|maxOutput=-|roundtrips=0|toolResults=Full|temperature=-|reasoning=-|sampling=-|llmCompaction=True|ratio=-|tools=memory|skills=|prefixOverride=False|streaming=-|additionalPrompt=-\n" +
            "HostRole|known=False|memory=True|action=Append|duplicates=-|history=True|persist=False|context=0|maxMessages=30|maxOutput=-|roundtrips=-|toolResults=Full|temperature=-|reasoning=-|sampling=-|llmCompaction=True|ratio=-|tools=memory|skills=|prefixOverride=False|streaming=-|additionalPrompt=-\n" +
            "known roles=AINpc,Agent,Analyzer,Creator,PlainChat,SmartChat\n" +
            "empty role config=memory=True|history=False|roundtrips=0|toolResults=Full|llmCompaction=True";

        internal const string GoldenComposedTools =
            "Agent|tools=memory,camera,execute_lua,manage_mods,get_mod_logs,save_world,load_world,list_autosaves,load_autosave,read_skill|skills=Lua Modding,Rbx API,Full Lua\n" +
            "Analyzer|tools=memory|skills=\n" +
            "AINpc|tools=memory|skills=\n" +
            "PlainChat|tools=|skills=\n" +
            "SmartChat|tools=memory|skills=\n" +
            "Creator|tools=memory,world_command|skills=";

        private const string HostRole = "HostRole";

        /// <summary>The roles the recorded text describes: the built-in roles, then the example role.</summary>
        internal static readonly string[] FormerBuiltInRoles =
        {
            BuiltInAgentRoleIds.Agent, BuiltInAgentRoleIds.Analyzer, BuiltInAgentRoleIds.AiNpc,
            BuiltInAgentRoleIds.PlainChat, BuiltInAgentRoleIds.SmartChat, ExampleAgentRoleIds.Creator
        };

        private static AgentMemoryPolicy FreshPolicyWithExamples()
        {
            AgentMemoryPolicy policy = new();
            ExampleAgentRoles.Apply(policy: policy);
            return policy;
        }

        [Test]
        public void FreshPolicyWithTheExamples_ReproducesTheRecordedBuiltInRoleConfiguration()
        {
            AgentMemoryPolicy policy = FreshPolicyWithExamples();

            Assert.AreEqual(expected: GoldenFreshPolicy, actual: DescribeFreshPolicy(policy: policy));
        }

        [Test]
        public void ComposedPolicy_ReproducesTheRecordedInstallerToolWiring()
        {
            AgentMemoryPolicy policy = FreshPolicyWithExamples();
            ShippedComposition.ComposeTheWayInstallersDidBeforeToolProfiles(policy: policy);

            Assert.AreEqual(expected: GoldenComposedTools, actual: DescribeComposedTools(policy: policy));
        }

        [Test]
        public void ComposedThroughToolProfiles_ReproducesTheSameWiring()
        {
            AgentMemoryPolicy policy = FreshPolicyWithExamples();
            ShippedComposition.Compose(policy: policy);

            Assert.AreEqual(expected: GoldenComposedTools, actual: DescribeComposedTools(policy: policy),
                message: "registering into the shipped tool profiles must give every built-in role exactly the tools " +
                         "and skills the direct AddToolForRole wiring gave it");
        }

        [Test]
        public void PolicyBuiltFromTheShippedDefinitions_MatchesTheFreshPolicy()
        {
            List<RoleDefinition> definitions = new(collection: BuiltInRoleDefinitions.CreateAll());
            definitions.AddRange(collection: ExampleAgentRoles.CreateAll());
            AgentMemoryPolicy policy = AgentMemoryPolicy.Create(definitions: definitions);

            Assert.AreEqual(expected: GoldenFreshPolicy, actual: DescribeFreshPolicy(policy: policy));
        }

        [Test]
        public void FreshPolicy_WithoutTheExamples_NoLongerConfiguresTheFormerRoles()
        {
            AgentMemoryPolicy policy = new();
            ShippedComposition.Compose(policy: policy);

            foreach (string roleId in ExampleAgentRoleIds.All)
            {
                Assert.IsFalse(condition: policy.HasRole(roleId: roleId), message: roleId);
                Assert.IsFalse(condition: policy.TryGetRoleDefinition(roleId: roleId, definition: out _), message: roleId);
                Assert.AreEqual(expected: "memory", actual: ToolNames(policy: policy, roleId: roleId),
                    message: roleId + " reaches no world tool until a project registers it");
            }

            CollectionAssert.DoesNotContain(collection: policy.GetKnownRoleIds(), actual: ExampleAgentRoleIds.Creator);
            CollectionAssert.AreEquivalent(
                expected: new[]
                {
                    BuiltInAgentRoleIds.Agent, BuiltInAgentRoleIds.Analyzer, BuiltInAgentRoleIds.AiNpc,
                    BuiltInAgentRoleIds.PlainChat, BuiltInAgentRoleIds.SmartChat
                }, actual: BuiltInAgentRoleIds.AllBuiltInRoles);
        }

        [Test]
        [Explicit(reason: "Prints the current golden texts.")]
        public void PrintGoldenTexts()
        {
            AgentMemoryPolicy fresh = FreshPolicyWithExamples();
            TestContext.Out.WriteLine(value: "FRESH<<" + DescribeFreshPolicy(policy: fresh) + ">>FRESH");
            AgentMemoryPolicy composed = FreshPolicyWithExamples();
            ShippedComposition.Compose(policy: composed);
            TestContext.Out.WriteLine(value: "TOOLS<<" + DescribeComposedTools(policy: composed) + ">>TOOLS");
        }

        [Test]
        public void GoldenText_IsSensitive_ToAChangedRole()
        {
            AgentMemoryPolicy policy = new();
            policy.SetMaxToolCallRoundtrips(roleId: BuiltInAgentRoleIds.Analyzer, maxRoundtrips: 7);

            Assert.AreNotEqual(expected: GoldenFreshPolicy, actual: DescribeFreshPolicy(policy: policy),
                message: "a snapshot that does not move when a role changes would pin nothing");
        }

        internal static string DescribeFreshPolicy(AgentMemoryPolicy policy)
        {
            StringBuilder text = new();
            foreach (string roleId in FormerBuiltInRoles)
                text.Append(value: DescribeRole(policy: policy, roleId: roleId)).Append(value: '\n');

            text.Append(value: DescribeRole(policy: policy, roleId: HostRole)).Append(value: '\n');
            text.Append(value: "known roles=")
                .Append(value: string.Join(separator: ",", values: policy.GetKnownRoleIds())).Append(value: '\n');
            AgentMemoryPolicy.RoleMemoryConfig empty = policy.GetRoleConfig(roleId: "");
            text.Append(value: "empty role config=memory=").Append(value: empty.UseMemoryTool)
                .Append(value: "|history=").Append(value: empty.WithChatHistory)
                .Append(value: "|roundtrips=").Append(value: Format(value: empty.MaxToolCallRoundtrips))
                .Append(value: "|toolResults=").Append(value: empty.ToolResultMemory)
                .Append(value: "|llmCompaction=").Append(value: empty.UseLlmContextCompaction);
            return text.ToString();
        }

        internal static string DescribeComposedTools(AgentMemoryPolicy policy)
        {
            List<string> lines = new();
            foreach (string roleId in FormerBuiltInRoles)
                lines.Add(item: roleId + "|tools=" + ToolNames(policy: policy, roleId: roleId) + "|skills=" +
                                SkillNames(policy: policy, roleId: roleId));

            return string.Join(separator: "\n", values: lines);
        }

        internal static string DescribeRole(AgentMemoryPolicy policy, string roleId)
        {
            AgentMemoryPolicy.RoleMemoryConfig config = policy.GetRoleConfig(roleId: roleId);
            StringBuilder line = new();
            line.Append(value: roleId)
                .Append(value: "|known=").Append(value: policy.HasRole(roleId: roleId))
                .Append(value: "|memory=").Append(value: config.UseMemoryTool)
                .Append(value: "|action=").Append(value: config.DefaultAction)
                .Append(value: "|duplicates=").Append(value: Format(value: config.AllowDuplicateToolCalls))
                .Append(value: "|history=").Append(value: config.WithChatHistory)
                .Append(value: "|persist=").Append(value: config.PersistChatHistory)
                .Append(value: "|context=")
                .Append(value: config.ContextTokens.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: "|maxMessages=")
                .Append(value: config.MaxChatHistoryMessages.ToString(provider: CultureInfo.InvariantCulture))
                .Append(value: "|maxOutput=").Append(value: Format(value: config.MaxOutputTokens))
                .Append(value: "|roundtrips=").Append(value: Format(value: config.MaxToolCallRoundtrips))
                .Append(value: "|toolResults=").Append(value: config.ToolResultMemory)
                .Append(value: "|temperature=").Append(value: Format(value: config.Temperature))
                .Append(value: "|reasoning=")
                .Append(value: config.Reasoning.HasValue ? config.Reasoning.Value.Effort.ToString() : "-")
                .Append(value: "|sampling=").Append(value: config.Sampling == null ? "-" : "set")
                .Append(value: "|llmCompaction=").Append(value: config.UseLlmContextCompaction)
                .Append(value: "|ratio=").Append(value: Format(value: config.CompactionTriggerRatio))
                .Append(value: "|tools=").Append(value: ToolNames(policy: policy, roleId: roleId))
                .Append(value: "|skills=").Append(value: SkillNames(policy: policy, roleId: roleId))
                .Append(value: "|prefixOverride=").Append(value: policy.IsUniversalPrefixOverridden(roleId: roleId))
                .Append(value: "|streaming=")
                .Append(value: policy.TryGetStreamingOverride(roleId: roleId, enabled: out bool streaming)
                    ? streaming.ToString()
                    : "-")
                .Append(value: "|additionalPrompt=")
                .Append(value: policy.TryGetAdditionalSystemPrompt(roleId: roleId, prompt: out string prompt)
                    ? prompt
                    : "-");
            return line.ToString();
        }

        internal static string ToolNames(AgentMemoryPolicy policy, string roleId)
        {
            List<string> names = new();
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: roleId)) names.Add(item: tool?.Name ?? "<null>");

            return string.Join(separator: ",", values: names);
        }

        internal static string SkillNames(AgentMemoryPolicy policy, string roleId)
        {
            List<string> names = new();
            foreach (SkillSet skill in policy.GetSkillsForRole(roleId: roleId)) names.Add(item: skill.Name);

            return string.Join(separator: ",", values: names);
        }

        private static string Format(bool? value)
        {
            return value.HasValue ? value.Value.ToString() : "-";
        }

        private static string Format(int? value)
        {
            return value.HasValue ? value.Value.ToString(provider: CultureInfo.InvariantCulture) : "-";
        }

        private static string Format(float? value)
        {
            return value.HasValue ? value.Value.ToString(format: "R", provider: CultureInfo.InvariantCulture) : "-";
        }

        /// <summary>
        /// Reproduces the registrations the shipped installers make (<c>WorldCommandsInstaller</c> first, then
        /// the mods child scope's <c>CoreAiModsInstaller</c>) with stand-in tools of the same names.
        /// </summary>
        internal static class ShippedComposition
        {
            internal static readonly string[] LuaBuilderTools =
            {
                "execute_lua", "manage_mods", "get_mod_logs", "save_world", "load_world", "list_autosaves",
                "load_autosave"
            };

            internal static readonly string[] LuaBuilderSkills = { "Lua Modding", "Rbx API", "Full Lua" };

            internal static ILlmTool Stub(string name)
            {
                return new DelegateLlmTool(name: name, description: "Stand-in for " + name + ".",
                    action: (Func<string, string>)(input => name));
            }

            internal static SkillSet StubSkill(string name)
            {
                return SkillSet.FromTextContent(name: name, description: name + " reference.",
                    instructionsContent: "Instructions for " + name + ".");
            }

            /// <summary>The registrations the installers make today: everything into the shipped tool profiles.</summary>
            internal static void Compose(AgentMemoryPolicy policy)
            {
                policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder, toolName: "world_command",
                    roleId => Stub(name: "world_command"));
                policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Vision, toolName: "camera",
                    roleId => Stub(name: "camera"));
                foreach (string name in LuaBuilderTools)
                    policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder, toolName: name,
                        roleId => Stub(name: name));

                foreach (string skill in LuaBuilderSkills)
                    policy.AddSkillToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                        skill: StubSkill(name: skill));
            }

            /// <summary>The registrations the installers made before tool profiles existed.</summary>
            internal static void ComposeTheWayInstallersDidBeforeToolProfiles(AgentMemoryPolicy policy)
            {
                policy.AddToolForRole(roleId: ExampleAgentRoleIds.Creator, tool: Stub(name: "world_command"));

                policy.AddToolForRole(roleId: BuiltInAgentRoleIds.Agent, tool: Stub(name: "camera"));
                foreach (string name in LuaBuilderTools)
                    policy.AddToolForRole(roleId: BuiltInAgentRoleIds.Agent, tool: Stub(name: name));

                foreach (string skill in LuaBuilderSkills)
                    policy.AddSkillForRole(roleId: BuiltInAgentRoleIds.Agent, skill: StubSkill(name: skill));
            }
        }
    }
}
