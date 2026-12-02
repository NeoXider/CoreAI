using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Tool profiles as data: installers register tools into named profiles, role definitions reference them, and
    /// changing a role's profile list in data changes what reaches its requests.
    /// </summary>
    public sealed class ToolProfileEditModeTests
    {
        private sealed class RoleBoundTool : ILlmTool
        {
            public RoleBoundTool(string name, string roleId)
            {
                Name = name;
                RoleId = roleId;
            }

            public string RoleId { get; }
            public string Name { get; }
            public string Description => "Role-bound test tool.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
        }

        /// <summary>A game's own second role over the world-builder profile.</summary>
        private const string Builder = "Builder";

        /// <summary>
        /// A fresh policy with the example Creator and a game's own Builder: the two roles that list the world-builder
        /// profile, and the profile mechanics are shown on them.
        /// </summary>
        private static AgentMemoryPolicy NewPolicy()
        {
            AgentMemoryPolicy policy = new();
            ExampleAgentRoles.Apply(policy: policy);
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: Builder)
                { ToolProfiles = new[] { BuiltInToolProfileIds.WorldBuilder } });
            return policy;
        }

        [Test]
        public void GetToolsForRole_NullRole_UsesTheFallbackRole()
        {
            AgentMemoryPolicy policy = NewPolicy();

            CollectionAssert.AreEqual(expected: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.Agent)),
                actual: AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: null)));
        }

        [Test]
        public void ProfileTool_ReachesEveryRoleWhoseDefinitionListsTheProfile()
        {
            AgentMemoryPolicy policy = NewPolicy();

            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Added,
                actual: policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder,
                    toolName: "world_command",
                    roleId => AgentRoleTestHarness.Stub(name: "world_command")));

            CollectionAssert.AreEqual(expected: new[] { "memory", "world_command" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator)));
            CollectionAssert.AreEqual(expected: new[] { "memory", "world_command" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: Builder)));
            CollectionAssert.AreEqual(expected: new[] { "memory" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.Analyzer)),
                message: "a role whose definition does not list the profile gets nothing from it");
        }

        [Test]
        public void ProfileFactory_ReceivesTheRoleItServes_AndRunsOncePerRole()
        {
            AgentMemoryPolicy policy = NewPolicy();
            int calls = 0;
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder, toolName: "world_command", roleId =>
            {
                calls++;
                return new RoleBoundTool(name: "world_command", roleId: roleId);
            });

            RoleBoundTool creator =
                (RoleBoundTool)policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator)[index: 1];
            RoleBoundTool builder =
                (RoleBoundTool)policy.GetToolsForRole(roleId: Builder)[index: 1];
            RoleBoundTool creatorAgain =
                (RoleBoundTool)policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator)[index: 1];

            Assert.AreEqual(expected: ExampleAgentRoleIds.Creator, actual: creator.RoleId);
            Assert.AreEqual(expected: Builder, actual: builder.RoleId);
            Assert.AreSame(expected: creator, actual: creatorAgain, message: "a role keeps its instance between reads");
            Assert.AreEqual(expected: 2, actual: calls);
        }

        [Test]
        public void SameName_RegisteredTwiceInAProfile_KeepsOneTool_TheLatest()
        {
            AgentMemoryPolicy policy = NewPolicy();
            ILlmTool first = AgentRoleTestHarness.Stub(name: "game_state");
            ILlmTool second = AgentRoleTestHarness.Stub(name: "game_state");

            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Added,
                actual: policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Npc, tool: first));
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.None,
                actual: policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Npc, tool: first),
                message: "the very same instance changes nothing");
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Replaced,
                actual: policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Npc, tool: second));

            IReadOnlyList<ILlmTool> tools = policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.AiNpc);
            Assert.AreEqual(expected: 1, actual: tools.Count(tool => tool.Name == "game_state"));
            Assert.AreSame(expected: second, actual: tools.Single(tool => tool.Name == "game_state"));
            CollectionAssert.AreEqual(expected: new[] { "game_state" },
                actual: policy.GetToolProfile(profileId: BuiltInToolProfileIds.Npc).ToolNames);
        }

        [Test]
        public void InvalidRegistrations_ChangeNothing()
        {
            AgentMemoryPolicy policy = NewPolicy();

            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.None,
                actual: policy.AddToolToProfile(profileId: " ", tool: AgentRoleTestHarness.Stub(name: "x")));
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.None,
                actual: policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Npc, tool: (ILlmTool)null));
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.None,
                actual: policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Npc, toolName: "",
                    roleId => AgentRoleTestHarness.Stub(name: "x")));
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.None,
                actual: policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Npc, toolName: "x", factory: null));
            Assert.IsNull(anObject: policy.GetToolProfile(profileId: "never-registered"));
        }

        [Test]
        public void DirectTool_WinsOverAProfileToolOfTheSameName()
        {
            AgentMemoryPolicy policy = NewPolicy();
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder,
                tool: AgentRoleTestHarness.Stub(name: "world_command"));
            ILlmTool hostTool = AgentRoleTestHarness.Stub(name: "world_command");

            policy.AddToolForRole(roleId: ExampleAgentRoleIds.Creator, tool: hostTool);

            IReadOnlyList<ILlmTool> tools = policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator);
            Assert.AreEqual(expected: 1, actual: tools.Count(tool => tool.Name == "world_command"),
                message: "strict providers reject a request that declares one function twice");
            Assert.AreSame(expected: hostTool, actual: tools.Single(tool => tool.Name == "world_command"));
        }

        [Test]
        public void RemovedProfileTool_LeavesTheRole()
        {
            AgentMemoryPolicy policy = NewPolicy();
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder,
                tool: AgentRoleTestHarness.Stub(name: "world_command"));
            Assert.Contains(expected: "world_command",
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator)));

            Assert.IsTrue(condition: policy.RemoveToolFromProfile(profileId: BuiltInToolProfileIds.WorldBuilder,
                toolName: "world_command"));

            CollectionAssert.AreEqual(expected: new[] { "memory" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator)));
            Assert.IsFalse(condition: policy.RemoveToolFromProfile(profileId: BuiltInToolProfileIds.WorldBuilder,
                toolName: "world_command"));
        }

        [Test]
        public void ReplacingTheAgentsProfileWithNpc_InData_RemovesExecuteLua()
        {
            AgentMemoryPolicy policy = NewPolicy();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: policy);
            RoleDefinition agent = BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.Agent);
            agent.ToolProfiles = new[] { BuiltInToolProfileIds.Npc };

            policy.ApplyRoleDefinition(definition: agent);

            string[] tools =
                AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.Agent));
            CollectionAssert.DoesNotContain(collection: tools, actual: "execute_lua");
            CollectionAssert.DoesNotContain(collection: tools, actual: "camera");
            CollectionAssert.DoesNotContain(collection: tools, actual: "read_skill",
                message: "the Lua skills came from lua-builder and leave with it, meta-tools included");
            Assert.IsEmpty(collection: policy.GetSkillsForRole(roleId: BuiltInAgentRoleIds.Agent));
            CollectionAssert.AreEqual(expected: new[] { "memory" }, actual: tools);
        }

        [Test]
        public async Task AgentRequest_CarriesExecuteLua_WithTheShippedProfile_AndNotWithNpc()
        {
            AgentMemoryPolicy shipped = new();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: shipped);
            AgentRoleTestHarness.CapturingLlmClient shippedLlm = new();
            await AgentRoleTestHarness.BuildOrchestrator(llm: shippedLlm, policy: shipped).RunTaskAsync(
                task: new AiTaskRequest { RoleId = BuiltInAgentRoleIds.Agent, Hint = "spawn a red part" },
                cancellationToken: CancellationToken.None);

            AgentMemoryPolicy npc = new();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: npc);
            RoleDefinition agent = BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.Agent);
            agent.ToolProfiles = new[] { BuiltInToolProfileIds.Npc };
            npc.ApplyRoleDefinition(definition: agent);
            AgentRoleTestHarness.CapturingLlmClient npcLlm = new();
            await AgentRoleTestHarness.BuildOrchestrator(llm: npcLlm, policy: npc).RunTaskAsync(
                task: new AiTaskRequest { RoleId = BuiltInAgentRoleIds.Agent, Hint = "spawn a red part" },
                cancellationToken: CancellationToken.None);

            Assert.Contains(expected: "execute_lua",
                actual: AgentRoleTestHarness.ToolNames(request: shippedLlm.LastRequest),
                message: "negative twin: the shipped lua-builder profile keeps execute_lua in the request");
            CollectionAssert.DoesNotContain(collection: AgentRoleTestHarness.ToolNames(request: npcLlm.LastRequest),
                actual: "execute_lua");
        }

        [Test]
        public void ProfileSkills_ReachTheRole_WithTheMetaTools()
        {
            AgentMemoryPolicy policy = NewPolicy();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: policy);

            CollectionAssert.AreEqual(expected: new[] { "Lua Modding", "Rbx API", "Full Lua" },
                actual: policy.GetSkillsForRole(roleId: BuiltInAgentRoleIds.Agent).Select(skill => skill.Name));
            Assert.IsEmpty(collection: policy.GetSkillsForRole(roleId: ExampleAgentRoleIds.Creator));
        }

        [Test]
        public void SetToolProfilesForRole_AttachesAndDetaches()
        {
            AgentMemoryPolicy policy = NewPolicy();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: policy);

            policy.SetToolProfilesForRole(roleId: BuiltInAgentRoleIds.SmartChat,
                profileIds: new[] { BuiltInToolProfileIds.Vision, " " });

            CollectionAssert.AreEqual(expected: new[] { BuiltInToolProfileIds.Vision },
                actual: policy.GetToolProfilesForRole(roleId: BuiltInAgentRoleIds.SmartChat));
            CollectionAssert.AreEqual(expected: new[] { "memory", "camera" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.SmartChat)));

            policy.SetToolProfilesForRole(roleId: BuiltInAgentRoleIds.SmartChat, profileIds: Array.Empty<string>());

            CollectionAssert.AreEqual(expected: new[] { "memory" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.SmartChat)));
        }

        [Test]
        public void SetToolsForRole_StillReplacesTheWholeToolList()
        {
            AgentMemoryPolicy policy = NewPolicy();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: policy);

            policy.SetToolsForRole(roleId: ExampleAgentRoleIds.Creator,
                tools: new[] { AgentRoleTestHarness.Stub(name: "dig") });

            CollectionAssert.AreEqual(expected: new[] { "memory", "dig" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator)),
                message: "SetToolsForRole replaced installer tools before profiles existed and still does");
        }

        [Test]
        public void AddToolForRole_KeepsTheProfileTools()
        {
            AgentMemoryPolicy policy = NewPolicy();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: policy);

            policy.AddToolForRole(roleId: ExampleAgentRoleIds.Creator, tool: AgentRoleTestHarness.Stub(name: "dig"));

            CollectionAssert.AreEqual(expected: new[] { "memory", "world_command", "dig" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator)));
        }

        [Test]
        public void AgentBuilderWithoutAToolProfile_StillReplacesTheInstallerTools()
        {
            AgentMemoryPolicy policy = NewPolicy();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: policy);

            new AgentBuilder(roleId: BuiltInAgentRoleIds.Agent) { SuppressBuildWarnings = true }
                .WithTool(tool: AgentRoleTestHarness.Stub(name: "dig"))
                .BuildDetached()
                .ApplyToPolicy(policy: policy);

            CollectionAssert.AreEqual(expected: new[] { "dig" },
                actual: AgentRoleTestHarness.ToolNames(
                    tools: policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.Agent)));
            Assert.IsEmpty(collection: policy.GetSkillsForRole(roleId: BuiltInAgentRoleIds.Agent));
        }

        [Test]
        public void AgentBuilderWithAToolProfile_GetsItsToolsAndSkills()
        {
            AgentMemoryPolicy policy = NewPolicy();
            AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.Compose(policy: policy);

            AgentConfig config = new AgentBuilder(roleId: "Modder") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "You write mods.")
                .WithTool(tool: AgentRoleTestHarness.Stub(name: "dig"))
                .WithToolProfile(BuiltInToolProfileIds.LuaBuilder, BuiltInToolProfileIds.LuaBuilder)
                .BuildDetached();
            config.ApplyToPolicy(policy: policy);

            string[] tools = AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: "Modder"));
            CollectionAssert.IsSubsetOf(
                subset: AgentMemoryPolicyGoldenSnapshotEditModeTests.ShippedComposition.LuaBuilderTools,
                superset: tools);
            CollectionAssert.IsSubsetOf(subset: new[] { "dig", "read_skill" }, superset: tools);
            CollectionAssert.AreEqual(expected: new[] { BuiltInToolProfileIds.LuaBuilder },
                actual: config.ToolProfiles);
            CollectionAssert.AreEqual(expected: new[] { "Lua Modding", "Rbx API", "Full Lua" },
                actual: policy.GetSkillsForRole(roleId: "Modder").Select(skill => skill.Name));
            Assert.IsTrue(condition: policy.TryGetAdditionalSystemPrompt(roleId: "Modder", prompt: out string prompt));
            StringAssert.Contains(expected: "Rbx API", actual: prompt,
                message: "profile skills join the injected skill catalog");
        }

        [Test]
        public void FailingFactory_SkipsOnlyThatTool_AndReportsItOnce()
        {
            AgentMemoryPolicy policy = NewPolicy();
            AgentRoleTestHarness.RecordingLog log = new();
            policy.DiagnosticsLog = log;
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder, toolName: "broken",
                roleId => throw new InvalidOperationException(message: "no executor"));
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder,
                tool: AgentRoleTestHarness.Stub(name: "world_command"));

            string[] first =
                AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator));
            string[] second =
                AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator));

            CollectionAssert.AreEqual(expected: new[] { "memory", "world_command" }, actual: first);
            CollectionAssert.AreEqual(expected: first, actual: second);
            Assert.AreEqual(expected: 1, actual: log.Errors.Count,
                message: string.Join(separator: "\n", values: log.Errors));
            StringAssert.Contains(expected: "no executor", actual: log.Errors[index: 0]);
        }
    }
}
