using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Core.Tests.EditMode.SubAgents;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="AgentToolMode"/> on a role: Full offers every tool, ReadOnly only those that do not change the game,
    /// NoTools none; the mode changes at runtime from the next request, covers the tools a request brings, adds one
    /// prompt line, and costs fewer tokens the narrower it is.
    /// </summary>
    public sealed class AgentToolModeEditModeTests
    {
        private const string Role = "Worker";

        private static ILlmTool Tool(string name, bool mutating = false)
        {
            return new DelegateLlmTool(name: name, description: "Stand-in for " + name + ".",
                action: (Func<string, string>)(input => name)) { IsMutating = mutating };
        }

        /// <summary>A role shaped like the universal agent: the Agent's tool names over two profiles.</summary>
        private static AgentMemoryPolicy UniversalAgentLikePolicy()
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: Role)
            {
                ToolProfiles = new[] { BuiltInToolProfileIds.Vision, BuiltInToolProfileIds.LuaBuilder }
            });
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Vision, tool: Tool(name: "camera"));
            foreach (string name in new[]
                     {
                         "execute_lua", "manage_mods", "get_mod_logs", "save_world", "load_world", "list_autosaves",
                         "load_autosave"
                     })
                policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder, tool: Tool(name: name));

            policy.AddSkillToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                skill: SkillSet.FromTextContent(name: "Rbx API", description: "Roblox API.",
                    instructionsContent: "Use Instance.new."));
            return policy;
        }

        private static string[] Names(IReadOnlyList<ILlmTool> tools)
        {
            return AgentRoleTestHarness.ToolNames(tools: tools);
        }

        [Test]
        public void EveryShippedRole_StartsInFullMode()
        {
            AgentMemoryPolicy policy = new();
            foreach (RoleDefinition definition in BuiltInRoleDefinitions.CreateAll())
            {
                Assert.AreEqual(expected: AgentToolMode.Full, actual: definition.ToolMode, message: definition.Id);
                Assert.AreEqual(expected: AgentToolMode.Full, actual: policy.GetToolMode(roleId: definition.Id),
                    message: definition.Id);
                Assert.AreEqual(expected: "", actual: policy.GetToolModePromptNote(roleId: definition.Id));
            }
        }

        [Test]
        public void ReadOnly_KeepsObservationTools_AndDropsEveryToolThatChangesTheGame()
        {
            AgentMemoryPolicy policy = UniversalAgentLikePolicy();
            policy.AddToolForRole(roleId: Role, tool: Tool(name: "save_progress", mutating: true));
            policy.AddToolForRole(roleId: Role, tool: Tool(name: "inspect_quests"));
            string[] full = Names(tools: policy.GetToolsForRole(roleId: Role));

            policy.SetToolMode(roleId: Role, mode: AgentToolMode.ReadOnly);
            string[] readOnly = Names(tools: policy.GetToolsForRole(roleId: Role));

            CollectionAssert.IsSubsetOf(subset: new[] { "memory", "execute_lua", "manage_mods", "save_progress" },
                superset: full);
            CollectionAssert.AreEquivalent(
                expected: new[] { "camera", "get_mod_logs", "list_autosaves", "read_skill", "inspect_quests" },
                actual: readOnly,
                message: "memory, Lua, mods, world saves and loads and a declared mutating host tool are dropped");
        }

        [Test]
        public void ReadOnly_DropsEveryNameTheExecutionPolicySerializesAsMutating()
        {
            FieldInfo field = typeof(ToolExecutionPolicy).GetField(name: "BuiltInMutatingToolNames",
                bindingAttr: BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(anObject: field, message: "the execution policy still lists its mutating names");

            foreach (string name in (IEnumerable<string>)field.GetValue(obj: null))
                Assert.IsFalse(condition: AgentToolModes.KeepsInReadOnly(tool: Tool(name: name)),
                    message: name + " changes state, so read-only mode must not offer it");
        }

        [Test]
        public void ReadOnly_DropsTheControlsThatStartWork_AndKeepsReadAndStop()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());

            List<string> kept = new();
            foreach (ILlmTool tool in session.TeamTools.Concat(second: session.LeadTools))
                if (AgentToolModes.KeepsInReadOnly(tool: tool))
                    kept.Add(item: tool.Name);

            CollectionAssert.AreEquivalent(expected: new[] { SubAgentTeamToolNames.Read, SubAgentTeamToolNames.Stop },
                actual: kept, message: "a read-only agent cannot hand work to one that changes the game");
        }

        [Test]
        public void NoTools_OffersNothing_AndAHostOverrideClassifiesAToolByName()
        {
            AgentMemoryPolicy policy = UniversalAgentLikePolicy();
            policy.SetToolMode(roleId: Role, mode: AgentToolMode.NoTools);
            Assert.IsEmpty(collection: policy.GetToolsForRole(roleId: Role));

            policy.SetToolMode(roleId: Role, mode: AgentToolMode.ReadOnly);
            policy.SetReadOnlyModeTool(toolName: "manage_mods", keep: true);
            policy.SetReadOnlyModeTool(toolName: "camera", keep: false);
            string[] overridden = Names(tools: policy.GetToolsForRole(roleId: Role));
            Assert.Contains(expected: "manage_mods", actual: overridden);
            Assert.IsFalse(condition: overridden.Contains(value: "camera"));

            policy.SetReadOnlyModeTool(toolName: "manage_mods", keep: null);
            policy.SetReadOnlyModeTool(toolName: "camera", keep: null);
            string[] restored = Names(tools: policy.GetToolsForRole(roleId: Role));
            Assert.IsFalse(condition: restored.Contains(value: "manage_mods"));
            Assert.Contains(expected: "camera", actual: restored);
        }

        [Test]
        public void RoleDefinition_SetsTheStartupMode_AndApplyingItAgainResetsARuntimeChange()
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Observer") { ToolMode = AgentToolMode.ReadOnly });
            Assert.AreEqual(expected: AgentToolMode.ReadOnly, actual: policy.GetToolMode(roleId: "Observer"));
            Assert.IsTrue(condition: policy.TryGetRoleDefinition(roleId: "Observer", definition: out RoleDefinition back));
            Assert.AreEqual(expected: AgentToolMode.ReadOnly, actual: back.ToolMode, message: "the copy keeps the mode");

            policy.SetToolMode(roleId: "Observer", mode: AgentToolMode.Full);
            Assert.AreEqual(expected: AgentToolMode.Full, actual: policy.GetToolMode(roleId: "Observer"));

            policy.ApplyRoleDefinition(definition: back);
            Assert.AreEqual(expected: AgentToolMode.ReadOnly, actual: policy.GetToolMode(roleId: "Observer"));
        }

        [Test]
        public async Task ToolMode_ChangesAtRuntime_FromTheNextRequest_OffOnOff()
        {
            AgentMemoryPolicy policy = UniversalAgentLikePolicy();
            AgentRoleTestHarness.CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = AgentRoleTestHarness.BuildOrchestrator(llm: llm, policy: policy);

            async Task<LlmCompletionRequest> Turn()
            {
                await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = Role, Hint = "hello" },
                    cancellationToken: CancellationToken.None);
                return llm.LastRequest;
            }

            LlmCompletionRequest full = await Turn();
            Assert.Contains(expected: "execute_lua", actual: AgentRoleTestHarness.ToolNames(request: full));
            StringAssert.DoesNotContain(expected: "Read-only mode", actual: full.SystemPrompt);

            policy.SetToolMode(roleId: Role, mode: AgentToolMode.ReadOnly);
            LlmCompletionRequest readOnly = await Turn();
            string[] readOnlyNames = AgentRoleTestHarness.ToolNames(request: readOnly);
            Assert.IsFalse(condition: readOnlyNames.Contains(value: "execute_lua"));
            Assert.Contains(expected: "camera", actual: readOnlyNames);
            StringAssert.Contains(expected: AgentToolModes.DefaultReadOnlyPromptNote, actual: readOnly.SystemPrompt);

            policy.SetToolMode(roleId: Role, mode: AgentToolMode.NoTools);
            LlmCompletionRequest none = await Turn();
            Assert.IsEmpty(collection: AgentRoleTestHarness.ToolNames(request: none));
            StringAssert.Contains(expected: AgentToolModes.DefaultNoToolsPromptNote, actual: none.SystemPrompt);

            policy.SetToolMode(roleId: Role, mode: AgentToolMode.Full);
            LlmCompletionRequest back = await Turn();
            CollectionAssert.AreEqual(expected: AgentRoleTestHarness.ToolNames(request: full),
                actual: AgentRoleTestHarness.ToolNames(request: back));
            StringAssert.DoesNotContain(expected: AgentToolModes.DefaultNoToolsPromptNote, actual: back.SystemPrompt);
        }

        [Test]
        public async Task RequestTools_FollowTheRolesMode()
        {
            AgentMemoryPolicy policy = UniversalAgentLikePolicy();
            AgentRoleTestHarness.CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = AgentRoleTestHarness.BuildOrchestrator(llm: llm, policy: policy);
            AiTaskRequest Request()
            {
                return new AiTaskRequest
                {
                    RoleId = Role,
                    Hint = "hello",
                    RequestTools = new[] { Tool(name: "request_writer", mutating: true), Tool(name: "request_reader") }
                };
            }

            policy.SetToolMode(roleId: Role, mode: AgentToolMode.ReadOnly);
            await orchestrator.RunTaskAsync(task: Request(), cancellationToken: CancellationToken.None);
            string[] readOnly = AgentRoleTestHarness.ToolNames(request: llm.LastRequest);
            Assert.Contains(expected: "request_reader", actual: readOnly);
            Assert.IsFalse(condition: readOnly.Contains(value: "request_writer"));

            policy.SetToolMode(roleId: Role, mode: AgentToolMode.NoTools);
            await orchestrator.RunTaskAsync(task: Request(), cancellationToken: CancellationToken.None);
            Assert.IsEmpty(collection: AgentRoleTestHarness.ToolNames(request: llm.LastRequest),
                message: "no tools means none from the request either");
        }

        [Test]
        public void PromptNote_IsReplaceable_EmptySendsNone_AndNullRestoresTheDefault()
        {
            AgentMemoryPolicy policy = new();
            policy.SetToolMode(roleId: Role, mode: AgentToolMode.ReadOnly);
            AiPromptComposer composer = new(systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoTemplates(), luaScriptVersions: null, memoryPolicy: policy,
                settings: new CoreAISettingsOptions { UniversalSystemPromptPrefix = "" });

            policy.SetToolModePromptNote(mode: AgentToolMode.ReadOnly, note: "Look, do not touch.");
            StringAssert.EndsWith(expected: "\n\nLook, do not touch.", actual: composer.GetSystemPrompt(roleId: Role));

            policy.SetToolModePromptNote(mode: AgentToolMode.ReadOnly, note: "");
            StringAssert.DoesNotContain(expected: "Look, do not touch.", actual: composer.GetSystemPrompt(roleId: Role));

            policy.SetToolModePromptNote(mode: AgentToolMode.ReadOnly, note: null);
            StringAssert.EndsWith(expected: AgentToolModes.DefaultReadOnlyPromptNote,
                actual: composer.GetSystemPrompt(roleId: Role));
        }

        /// <summary>
        /// The token cost of each mode on the shared meter, with the real core contracts (memory, read_skill over the
        /// three shipped skills) and stand-ins for the host tools; the host tools' real cost is measured in
        /// <c>UniversalAgentToolModeCostEditModeTests</c> (mods tests). Narrower modes cost less, NoTools nothing.
        /// </summary>
        [Test]
        public void TokenCost_FallsWithEachNarrowerMode_AndNoToolsCostsNothing()
        {
            AgentMemoryPolicy policy = UniversalAgentLikePolicy();
            PromptTokenCostMeter meter = new();
            int Cost(AgentToolMode mode)
            {
                policy.SetToolMode(roleId: Role, mode: mode);
                return policy.GetToolsForRole(roleId: Role).Sum(selector: tool => meter.CountTool(tool: tool));
            }

            int full = Cost(mode: AgentToolMode.Full);
            int readOnly = Cost(mode: AgentToolMode.ReadOnly);
            int none = Cost(mode: AgentToolMode.NoTools);
            TestContext.Out.WriteLine(value: $"tool tokens: full {full}, read-only {readOnly}, none {none}");

            Assert.Greater(arg1: full, arg2: readOnly);
            Assert.Greater(arg1: readOnly, arg2: 0);
            Assert.AreEqual(expected: 0, actual: none);
        }

        private sealed class NoTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = null;
                return false;
            }
        }
    }
}
