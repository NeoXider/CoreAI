using System;
using System.Linq;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Composition;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The default sub-agent set: one <c>agent</c>, a copy of the Agent over the Lua tools without the world save tools
    /// and with the worker add-on; nothing in a host without the Lua tools; a host's own set (the Block World's) as
    /// given; every change applied at runtime.
    /// </summary>
    public sealed class CoreAiDefaultSubAgentsEditModeTests
    {
        private static ILlmTool Tool(string name)
        {
            return new DelegateLlmTool(name: name, description: "Stand-in for " + name + ".",
                action: (Func<string, string>)(input => name));
        }

        private static void FillLua(AgentMemoryPolicy policy)
        {
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder, tool: Tool(name: "execute_lua"));
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder, tool: Tool(name: "save_world"));
            policy.AddSkillToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                skill: SkillSet.FromTextContent(name: "Rbx API", description: "Roblox API.",
                    instructionsContent: "Use Instance.new."));
        }

        private static string[] Ids(ISubAgentRegistry registry)
        {
            return registry.Definitions.Select(selector: definition => definition.Id).ToArray();
        }

        [Test]
        public void ShippedSet_IsOneAgentCopy_OverTheLuaTools_WithTheWorkerAddOn()
        {
            AgentMemoryPolicy policy = new();
            SubAgentRegistry registry = new();
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder, tool: Tool(name: "world_command"));
            FillLua(policy: policy);

            CoreAiDefaultSubAgents.CreateBuiltIn().RegisterAvailable(registry: registry, policy: policy);

            CollectionAssert.AreEqual(expected: new[] { "agent" }, actual: Ids(registry: registry));
            registry.TryGet(id: CoreAiDefaultSubAgents.AgentId, definition: out SubAgentDefinition agent);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: agent.RoleId);
            Assert.IsTrue(condition: agent.AllowsTool(toolName: "execute_lua"));
            Assert.IsTrue(condition: agent.AllowsTool(toolName: "read_skill"));
            Assert.IsTrue(condition: agent.AllowsTool(toolName: "call_skill_tool"));
            Assert.IsFalse(condition: agent.AllowsTool(toolName: "world_command"));
            Assert.IsFalse(condition: agent.AllowsTool(toolName: "save_world"),
                message: "saving the whole world stays with the chat agent: a copy does not pay for it");
            Assert.AreEqual(expected: CoreAiDefaultSubAgents.WorkerInstructions, actual: agent.Instructions);
        }

        [Test]
        public void HostWithoutLua_GetsNoDefaultSubAgent_UntilTheLuaToolsArrive()
        {
            AgentMemoryPolicy policy = new();
            SubAgentRegistry registry = new();
            CoreAiDefaultSubAgents defaults = CoreAiDefaultSubAgents.CreateBuiltIn();
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder, tool: Tool(name: "world_command"));

            Assert.IsEmpty(collection: defaults.RegisterAvailable(registry: registry, policy: policy));
            Assert.IsEmpty(collection: registry.Definitions);

            FillLua(policy: policy);
            CollectionAssert.AreEqual(expected: new[] { CoreAiDefaultSubAgents.AgentId },
                actual: defaults.RegisterAvailable(registry: registry, policy: policy));
            Assert.IsEmpty(collection: defaults.RegisterAvailable(registry: registry, policy: policy),
                message: "a registered id is never added twice");
        }

        [Test]
        public void RegisteredCopiesRefreshTheirAllowlistWhenHistoryArrives()
        {
            AgentMemoryPolicy policy = new();
            SubAgentRegistry registry = new();
            FillLua(policy: policy);
            CoreAiDefaultSubAgents defaults = CoreAiDefaultSubAgents.CreateBuiltIn();
            defaults.RegisterAvailable(registry: registry, policy: policy);
            registry.TryGet(id: CoreAiDefaultSubAgents.AgentId, definition: out SubAgentDefinition early);
            Assert.IsFalse(condition: early.AllowsTool(toolName: "world_history"));

            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder, tool: Tool(name: "late_unrelated"));
            defaults.RegisterAvailable(registry: registry, policy: policy);
            registry.TryGet(id: CoreAiDefaultSubAgents.AgentId, definition: out SubAgentDefinition unchanged);
            Assert.AreSame(expected: early, actual: unchanged);

            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder, tool: Tool(name: "world_history"));
            defaults.RegisterAvailable(registry: registry, policy: policy);
            registry.TryGet(id: CoreAiDefaultSubAgents.AgentId, definition: out SubAgentDefinition late);
            Assert.IsTrue(condition: late.AllowsTool(toolName: "world_history"));
            Assert.IsFalse(condition: late.AllowsTool(toolName: "late_unrelated"));
        }

        [Test]
        public void AddAndRemove_ChangeTheSetAtRuntime()
        {
            AgentMemoryPolicy policy = new();
            SubAgentRegistry registry = new();
            FillLua(policy: policy);
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder, tool: Tool(name: "world_command"));
            CoreAiDefaultSubAgents defaults = CoreAiDefaultSubAgents.CreateBuiltIn();
            defaults.RegisterAvailable(registry: registry, policy: policy);

            defaults.Add(spec: new DefaultSubAgentSpec(id: "builder", roleId: ExampleAgentRoleIds.Creator,
                description: "Builds with the native world tools.",
                toolProfileIds: new[] { BuiltInToolProfileIds.WorldBuilder }));
            CollectionAssert.AreEqual(expected: new[] { "agent", "builder" }, actual: Ids(registry: registry),
                message: "a game that builds without Lua adds its own sub-agent in one line");

            Assert.IsTrue(condition: defaults.Remove(id: "builder"));
            CollectionAssert.AreEqual(expected: new[] { "agent" }, actual: Ids(registry: registry));
            Assert.IsFalse(condition: defaults.Remove(id: "builder"));
        }

        [Test]
        public void AHostsOwnSet_IsRegisteredAsGiven()
        {
            AgentMemoryPolicy policy = new();
            SubAgentRegistry registry = new();
            FillLua(policy: policy);
            CoreAiDefaultSubAgents blockWorldLike = new(specs: new[]
            {
                new DefaultSubAgentSpec(id: CoreAiDefaultSubAgents.AgentId, roleId: BuiltInAgentRoleIds.Agent,
                    description: "Builds in this world with Lua.", toolProfileIds: new[] { BuiltInToolProfileIds.LuaBuilder },
                    instructions: CoreAiDefaultSubAgents.WorkerInstructions,
                    additionalToolNames: new[] { "manage_skills" })
            });

            blockWorldLike.RegisterAvailable(registry: registry, policy: policy);

            CollectionAssert.AreEqual(expected: new[] { "agent" }, actual: Ids(registry: registry));
            registry.TryGet(id: CoreAiDefaultSubAgents.AgentId, definition: out SubAgentDefinition agent);
            Assert.IsTrue(condition: agent.AllowsTool(toolName: "manage_skills"));
            Assert.IsTrue(condition: agent.AllowsTool(toolName: "save_world"), message: "the host's set keeps its tools");
        }

        [Test]
        public void TheLeadsRoster_NamesOnlyTheAgentCopy()
        {
            AgentMemoryPolicy policy = new();
            SubAgentRegistry registry = new();
            FillLua(policy: policy);
            CoreAiDefaultSubAgents.CreateBuiltIn().RegisterAvailable(registry: registry, policy: policy);
            OrchestratorSession session = new(conversationId: "c", options: new OrchestratorModeOptions(),
                registry: registry, subAgentRunner: new NeverRunner());

            string roster = session.TeamTools[index: 0].Description;
            StringAssert.Contains(expected: "- agent:", actual: roster);
            StringAssert.DoesNotContain(expected: "builder", actual: roster);
            // WHY: agent_send now addresses a task by its id, not by the copy's runtime name; the roster
            // (which is what this test guards) is the start tool's description checked above.
            StringAssert.Contains(expected: "task_id", actual: session.TeamTools[index: 1].ParametersSchema);
        }

        private sealed class NeverRunner : IAiTaskResultService
        {
            public System.Threading.Tasks.Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                System.Threading.CancellationToken cancellationToken = default)
            {
                return System.Threading.Tasks.Task.FromResult(result: new LlmCompletionResult { Ok = true });
            }
        }
    }
}
