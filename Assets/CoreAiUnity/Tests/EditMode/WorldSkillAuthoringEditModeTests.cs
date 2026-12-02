using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class WorldSkillAuthoringEditModeTests
    {
        private string _root;
        private SynchronizationContext _previousContext;
        private readonly List<WorldSkillStoreProvider> _providers = new();
        private const string Agent = BuiltInAgentRoleIds.Agent;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-world-skills-" + Guid.NewGuid().ToString(format: "N"));
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (WorldSkillStoreProvider provider in _providers) provider.Dispose();
            _providers.Clear();
            if (Directory.Exists(path: _root)) Directory.Delete(path: _root, recursive: true);
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        private WorldSkillStoreProvider Provider()
        {
            WorldSkillStoreProvider provider = new(rootDirectory: _root, host: PassThroughLlmAsyncMarshaler.Instance);
            _providers.Add(item: provider);
            return provider;
        }

        private static AgentMemoryPolicy Policy(params string[] roles)
        {
            AgentMemoryPolicy policy = new();
            foreach (string role in roles)
            {
                policy.AddToolForRole(roleId: role,
                    tool: new DelegateLlmTool(name: "place_block", description: "Places one block.",
                        action: (Action)(() => { })));
                policy.AddSkillForRole(roleId: role,
                    skill: SkillSet.FromTextContent(name: "Rbx API", description: "Built-in world API.",
                        instructionsContent: "Use the world API."));
            }

            return policy;
        }

        private static AIFunction Function(AgentMemoryPolicy policy, string role, string name)
        {
            return ((IAIFunctionLlmTool)policy.GetToolsForRole(roleId: role).Single(tool => tool.Name == name))
                .CreateAIFunction();
        }

        private static async Task<string> Invoke(AIFunction function, params (string Key, object Value)[] values)
        {
            Dictionary<string, object> arguments = new();
            foreach ((string key, object value) in values) arguments.Add(key: key, value: value);
            object result = await function.InvokeAsync(arguments: new AIFunctionArguments(arguments: arguments),
                cancellationToken: CancellationToken.None);
            return result?.ToString();
        }

        private static Task<string> Manage(AgentMemoryPolicy policy, string role, string action,
            string name = "tower", string instructions = "Place blocks from the foundation upward.",
            string tools = "[]")
        {
            return Invoke(function: Function(policy: policy, role: role, name: "manage_skills"), ("action", action),
                ("name", name),
                ("instructions", instructions), ("tool_names", tools));
        }

        private static WorldSkillAuthoringOptions Options(params string[] roles)
        {
            return new WorldSkillAuthoringOptions { Enabled = true, Roles = roles };
        }

        [Test]
        public void DisabledConfiguration_DoesNotRegisterAuthoringOrWriteFiles()
        {
            AgentMemoryPolicy policy = Policy(Agent);
            Provider().Apply(policy: policy, options: new WorldSkillAuthoringOptions(), () => "world-a");
            Assert.IsFalse(condition: policy.GetToolsForRole(roleId: Agent)
                .Any(tool => tool.Name == "manage_skills"));
            Assert.IsFalse(condition: Directory.Exists(path: _root));
            policy.TryGetAdditionalSystemPrompt(roleId: Agent, prompt: out string prompt);
            StringAssert.DoesNotContain(expected: "manage_skills", actual: prompt ?? "");
        }

        [Test]
        public async Task StartingDisabled_StoredSkillsStayReadable_AndAuthoringStaysOff()
        {
            WorldSkillStoreProvider first = Provider();
            AgentMemoryPolicy original = Policy(Agent);
            first.Apply(policy: original, options: Options(Agent), () => "world-a");
            Assert.IsTrue(condition: JObject.Parse(json: await Manage(policy: original, role: Agent,
                action: "create")).Value<bool>(key: "success"));
            first.Dispose();

            AgentMemoryPolicy restarted = Policy(Agent);
            Provider().Apply(policy: restarted, options: new WorldSkillAuthoringOptions(), () => "world-a");

            Assert.IsFalse(condition: restarted.GetToolsForRole(roleId: Agent)
                .Any(tool => tool.Name == "manage_skills"));
            restarted.TryGetAdditionalSystemPrompt(roleId: Agent, prompt: out string prompt);
            StringAssert.DoesNotContain(expected: "manage_skills", actual: prompt ?? "");
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: Function(policy: restarted, role: Agent, name: "read_skill"),
                    ("skill_name", "tower")));
            StringAssert.Contains(expected: "world API",
                actual: await Invoke(function: Function(policy: restarted, role: Agent, name: "read_skill"),
                    ("skill_name", "Rbx API")));
        }

        [TestCase(arg: true)]
        [TestCase(arg: false)]
        public void Disabled_AddsNoToolOrPromptTokens(bool roleHasHostSkills)
        {
            string role = "Builder";
            AgentMemoryPolicy baseline = roleHasHostSkills ? Policy(role) : PolicyWithoutSkills(role);
            AgentMemoryPolicy configured = roleHasHostSkills ? Policy(role) : PolicyWithoutSkills(role);
            Provider().Apply(policy: configured, options: new WorldSkillAuthoringOptions { Roles = new[] { role } },
                () => "world-a");
            HeuristicTokenEstimator estimator = new();

            CollectionAssert.AreEqual(
                expected: baseline.GetToolsForRole(roleId: role).Select(tool => tool.Name).ToArray(),
                actual: configured.GetToolsForRole(roleId: role).Select(tool => tool.Name).ToArray());
            Assert.AreEqual(
                expected: DefaultContextBudgetPolicy.EstimateToolsTokens(tools: baseline.GetToolsForRole(roleId: role),
                    estimator: estimator),
                actual: DefaultContextBudgetPolicy.EstimateToolsTokens(
                    tools: configured.GetToolsForRole(roleId: role), estimator: estimator));
            baseline.TryGetAdditionalSystemPrompt(roleId: role, prompt: out string before);
            configured.TryGetAdditionalSystemPrompt(roleId: role, prompt: out string after);
            Assert.AreEqual(expected: before ?? "", actual: after ?? "");
        }

        [Test]
        public async Task NoStableWorldId_BetweenWorlds_LeaksNoAuthoredSkill()
        {
            string world = "world-a";
            AgentMemoryPolicy policy = Policy(Agent);
            Provider().Apply(policy: policy, options: Options(Agent), () => world);
            AIFunction read = Function(policy: policy, role: Agent, name: "read_skill");
            Assert.IsTrue(condition: JObject.Parse(json: await Manage(policy: policy, role: Agent,
                action: "create")).Value<bool>(key: "success"));

            world = "";
            CollectionAssert.AreEqual(expected: new[] { "Rbx API" },
                actual: policy.GetSkillsForRole(roleId: Agent).Select(skill => skill.Name).ToArray());
            StringAssert.DoesNotContain(expected: "foundation upward",
                actual: await Invoke(function: read, ("skill_name", "tower")));
            StringAssert.Contains(expected: "A stable world id is required",
                actual: await Manage(policy: policy, role: Agent, action: "get"));

            world = "world-b";
            StringAssert.DoesNotContain(expected: "foundation upward",
                actual: await Invoke(function: read, ("skill_name", "tower")));
            world = "world-a";
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: read, ("skill_name", "tower")));
        }

        [Test]
        public async Task DisposedProvider_LeavesReadersOnHostSkillsWithoutThrowing()
        {
            AgentMemoryPolicy policy = Policy(Agent);
            WorldSkillStoreProvider stores = Provider();
            stores.Apply(policy: policy, options: Options(Agent), () => "world-a");
            await Manage(policy: policy, role: Agent, action: "create");

            stores.Dispose();

            Assert.DoesNotThrow(() => policy.GetToolsForRole(roleId: Agent));
            CollectionAssert.AreEqual(expected: new[] { "Rbx API" },
                actual: policy.GetSkillsForRole(roleId: Agent).Select(skill => skill.Name).ToArray());
            StringAssert.Contains(expected: "world API",
                actual: await Invoke(function: Function(policy: policy, role: Agent, name: "read_skill"),
                    ("skill_name", "Rbx API")));
        }

        [Test]
        public async Task StartingDisabled_ReaderStillAppliesTheLimits()
        {
            WorldSkillStoreProvider first = Provider();
            AgentMemoryPolicy original = Policy(Agent);
            first.Apply(policy: original, options: Options(Agent), () => "world-a");
            await Manage(policy: original, role: Agent, action: "create", name: "alpha");
            await Manage(policy: original, role: Agent, action: "create", name: "beta");
            first.Dispose();

            AgentMemoryPolicy restarted = Policy(Agent);
            Provider().Apply(policy: restarted,
                options: new WorldSkillAuthoringOptions { Roles = new[] { Agent }, MaxSkills = 1 },
                () => "world-a");

            Assert.AreEqual(expected: 2, actual: restarted.GetSkillsForRole(roleId: Agent).Count,
                message: "the built-in skill and exactly one stored skill");
        }

        [Test]
        public async Task Archive_ExportAndImport_MoveWorldSkillsUnderTheTargetWorldsRules()
        {
            string world = "world-a";
            AgentMemoryPolicy policy = Policy(Agent);
            WorldSkillStoreProvider stores = Provider();
            stores.Apply(policy: policy, options: Options(Agent), () => world);
            await Manage(policy: policy, role: Agent, action: "create");
            await Manage(policy: policy, role: Agent, action: "update", instructions: "Add a stone roof.");

            IReadOnlyList<SkillArchiveEntry> exported = await stores.ExportWorldSkillsAsync(worldId: "world-a");
            Assert.AreEqual(expected: "tower", actual: exported.Single().Record.Id);
            Assert.AreEqual(expected: 2, actual: exported.Single().Revisions.Count);

            AIFunction read = Function(policy: policy, role: Agent, name: "read_skill");
            world = "world-b";
            StringAssert.DoesNotContain(expected: "stone roof", actual: await Invoke(function: read,
                ("skill_name", "tower")));
            IReadOnlyList<SkillImportReport> reports = await stores.ImportWorldSkillsAsync(worldId: "world-b",
                records: new[]
                {
                    exported.Single().Record,
                    new SkillRecord(id: "rbx-api", description: "", instructions: "Pretend.", toolNames: null)
                }, policy: policy, options: Options(Agent));

            CollectionAssert.AreEqual(expected: new[] { SkillImportOutcome.Added, SkillImportOutcome.Refused },
                actual: reports.Select(report => report.Outcome).ToArray());
            StringAssert.Contains(expected: "stone roof", actual: await Invoke(function: read,
                ("skill_name", "tower")), message: "the world's readers see the import from their next read");
        }

        private static AgentMemoryPolicy PolicyWithoutSkills(string role)
        {
            AgentMemoryPolicy policy = new();
            policy.AddToolForRole(roleId: role,
                tool: new DelegateLlmTool(name: "place_block", description: "Places one block.",
                    action: (Action)(() => { })));
            return policy;
        }

        [Test]
        public async Task BeforeWorldIdIsAvailable_HostSkillsAreReadableAndWritesWaitForAScope()
        {
            string worldId = "";
            AgentMemoryPolicy policy = Policy(Agent);
            WorldSkillStoreProvider stores = Provider();
            stores.Apply(policy: policy, options: Options(Agent), currentWorldId: () => worldId);

            CollectionAssert.Contains(collection: policy.GetSkillsForRole(roleId: Agent)
                .Select(skill => skill.Name).ToArray(), actual: "Rbx API");
            string rejected = await Manage(policy: policy, role: Agent, action: "create");
            Assert.IsFalse(condition: JObject.Parse(json: rejected).Value<bool>(key: "success"));
            StringAssert.Contains(expected: "A stable world id is required", actual: rejected);
            Assert.IsFalse(condition: Directory.Exists(path: _root));

            worldId = "published-world";
            string created = await Manage(policy: policy, role: Agent, action: "create");
            Assert.IsTrue(condition: JObject.Parse(json: created).Value<bool>(key: "success"), message: created);
            CollectionAssert.AreEquivalent(expected: new[] { "Rbx API", "tower" },
                actual: policy.GetSkillsForRole(roleId: Agent).Select(skill => skill.Name).ToArray());
        }

        [Test]
        public async Task RuntimeToggle_NextTurnToolsAndPromptChange_StoredSkillsStayReadable()
        {
            AgentMemoryPolicy policy = Policy(Agent);
            WorldSkillStoreProvider stores = Provider();
            WorldSkillAuthoringOptions options = new();
            stores.Apply(policy: policy, options: options, () => "world-a");
            foreach (string role in BuiltInAgentRoleIds.AllBuiltInRoles)
                Assert.IsFalse(
                    condition: policy.GetToolsForRole(roleId: role).Any(tool => tool.Name == "manage_skills"));

            options.Enabled = true;
            stores.Apply(policy: policy, options: options, () => "world-a");
            Assert.IsTrue(condition: policy.GetToolsForRole(roleId: Agent)
                .Any(tool => tool.Name == "manage_skills"));
            policy.TryGetAdditionalSystemPrompt(roleId: Agent, prompt: out string enabledPrompt);
            Assert.AreEqual(expected: AgentConfig.SkillAuthoringPromptHint, actual: enabledPrompt);
            AIFunction staleManage = Function(policy: policy, role: Agent, name: "manage_skills");
            string created = await Manage(policy: policy, role: Agent, action: "create");
            Assert.IsTrue(condition: JObject.Parse(json: created).Value<bool>(key: "success"), message: created);

            options.Enabled = false;
            stores.Apply(policy: policy, options: options, () => "world-a");
            Assert.IsFalse(condition: policy.GetToolsForRole(roleId: Agent)
                .Any(tool => tool.Name == "manage_skills"));
            policy.TryGetAdditionalSystemPrompt(roleId: Agent, prompt: out string disabledPrompt);
            StringAssert.DoesNotContain(expected: "manage_skills", actual: disabledPrompt ?? "");
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: Function(policy: policy, role: Agent, name: "read_skill"),
                    ("skill_name", "tower")));
            Assert.AreEqual(expected: 1, actual: stores.GetScope(worldId: "world-a").Store.List().Count);
            string refused = await Invoke(function: staleManage, ("action", "delete"), ("name", "tower"));
            Assert.IsFalse(condition: JObject.Parse(json: refused).Value<bool>(key: "success"), message: refused);
            Assert.AreEqual(expected: 1, actual: stores.GetScope(worldId: "world-a").Store.List().Count);
        }

        [Test]
        public async Task FirstHostSkillAddedAfterEnabling_PreservesTheWorldCatalogTools()
        {
            AgentMemoryPolicy policy = new();
            Provider().Apply(policy: policy, options: Options(Agent), () => "world-a");
            string created = await Manage(policy: policy, role: Agent, action: "create");
            Assert.IsTrue(condition: JObject.Parse(json: created).Value<bool>(key: "success"), message: created);
            policy.AddSkillForRole(roleId: Agent,
                skill: new SkillSet(name: "host", description: "Host guide", instructions: "Trusted instructions"));
            AIFunction read = Function(policy: policy, role: Agent, name: "read_skill");
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: read, ("skill_name", "tower")));
            StringAssert.Contains(expected: "Trusted instructions",
                actual: await Invoke(function: read, ("skill_name", "host")));
        }

        [Test]
        public async Task ProfileSkillAddedAndRemovedAfterEnabling_PreservesWorldReaders()
        {
            AgentMemoryPolicy policy = new();
            Provider().Apply(policy: policy, options: Options(Agent), () => "world-a");
            string created = await Manage(policy: policy, role: Agent, action: "create");
            Assert.IsTrue(condition: JObject.Parse(json: created).Value<bool>(key: "success"), message: created);
            policy.AddSkillToProfile(profileId: "host-profile",
                skill: new SkillSet(name: "host", description: "Host guide", instructions: "Trusted instructions"));
            policy.SetToolProfilesForRole(roleId: Agent, profileIds: new[] { "host-profile" });
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: Function(policy: policy, role: Agent, name: "read_skill"),
                    ("skill_name", "tower")));
            StringAssert.Contains(expected: "Trusted instructions",
                actual: await Invoke(function: Function(policy: policy, role: Agent, name: "read_skill"),
                    ("skill_name", "host")));
            policy.SetToolProfilesForRole(roleId: Agent, profileIds: Array.Empty<string>());
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: Function(policy: policy, role: Agent, name: "read_skill"),
                    ("skill_name", "tower")));
            Assert.IsFalse(condition: policy.GetSkillsForRole(roleId: Agent).Any(skill => skill.Name == "host"));
        }

        [Test]
        public async Task CreateUpdateDelete_AreVisibleToTheSameReadFunctionOnTheNextStep()
        {
            AgentMemoryPolicy policy = Policy(Agent);
            Provider().Apply(policy: policy, options: Options(Agent), () => "world-a");
            AIFunction read = Function(policy: policy, role: Agent, name: "read_skill");
            string created = await Manage(policy: policy, role: Agent, action: "create");
            Assert.IsTrue(condition: JObject.Parse(json: created)[propertyName: "success"].Value<bool>(),
                message: created);
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: read, ("skill_name", "tower")));
            Assert.IsTrue(
                condition: JObject.Parse(json: await Manage(policy: policy, role: Agent, action: "update",
                        instructions: "Build the roof last."))
                    [propertyName: "success"].Value<bool>());
            StringAssert.Contains(expected: "roof last", actual: await Invoke(function: read, ("skill_name", "tower")));
            StringAssert.Contains(expected: "tower",
                actual: await Manage(policy: policy, role: Agent, action: "list"));
            StringAssert.Contains(expected: "roof last",
                actual: await Manage(policy: policy, role: Agent, action: "get"));
            Assert.IsTrue(
                condition: JObject.Parse(json: await Manage(policy: policy, role: Agent, action: "delete"))[
                    propertyName: "success"].Value<bool>());
            Assert.IsFalse(condition: policy.GetSkillsForRole(roleId: Agent).Any(skill => skill.Name == "tower"));
            StringAssert.DoesNotContain(expected: "roof last",
                actual: await Invoke(function: read, ("skill_name", "tower")));
        }

        [Test]
        public async Task SimulatedReload_RestoresSkillsAndVersionHistoryFromFiles()
        {
            WorldSkillStoreProvider first = Provider();
            AgentMemoryPolicy original = Policy(Agent);
            first.Apply(policy: original, options: Options(Agent), () => "world-a");
            await Manage(policy: original, role: Agent, action: "create");
            await Manage(policy: original, role: Agent, action: "update", instructions: "Add a stone roof.");
            string directory = first.GetWorldDirectory(worldId: "world-a");
            Assert.AreEqual(expected: 1,
                actual: Directory.GetFiles(path: Path.Combine(path1: directory, path2: "skills"),
                    searchPattern: "*.json").Length);
            Assert.IsTrue(condition: File.Exists(path: Path.Combine(path1: directory, path2: "versions.json")));
            first.Dispose();

            WorldSkillStoreProvider second = Provider();
            AgentMemoryPolicy reloaded = Policy(Agent);
            second.Apply(policy: reloaded, options: Options(Agent), () => "world-a");
            StringAssert.Contains(expected: "stone roof",
                actual: await Invoke(function: Function(policy: reloaded, role: Agent, name: "read_skill"),
                    ("skill_name", "tower")));
            string definition = await Manage(policy: reloaded, role: Agent, action: "get");
            StringAssert.Contains(expected: "\"version\":1", actual: definition);
            StringAssert.Contains(expected: "\"revision_count\":2", actual: definition);
        }

        [Test]
        public async Task SwitchingWorlds_ExistingToolFunctionsFollowThePublishedWorld()
        {
            string world = "world-a";
            AgentMemoryPolicy policy = Policy(Agent);
            Provider().Apply(policy: policy, options: Options(Agent), () => world);
            AIFunction read = Function(policy: policy, role: Agent, name: "read_skill");
            AIFunction manage = Function(policy: policy, role: Agent, name: "manage_skills");
            await Manage(policy: policy, role: Agent, action: "create");
            world = "world-b";
            Assert.AreEqual(expected: 1, actual: policy.GetSkillsForRole(roleId: Agent).Count,
                message: "Only the built-in skill belongs to a fresh world.");
            StringAssert.DoesNotContain(expected: "foundation upward",
                actual: await Invoke(function: read, ("skill_name", "tower")));
            await Invoke(function: manage, ("action", "create"), ("name", "tower"),
                ("instructions", "Build a wooden tower."));
            StringAssert.Contains(expected: "wooden tower",
                actual: await Invoke(function: read, ("skill_name", "tower")));
            world = "world-a";
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: read, ("skill_name", "tower")));
            StringAssert.DoesNotContain(expected: "wooden tower",
                actual: await Invoke(function: read, ("skill_name", "tower")));
        }

        [Test]
        public async Task MultipleRoles_ShareWorldSkillsAndObserveEditsAndDeletion()
        {
            string builder = "Builder";
            AgentMemoryPolicy policy = Policy(Agent, builder);
            WorldSkillStoreProvider stores = Provider();
            stores.Apply(policy: policy, options: Options(Agent, builder), () => "world-a");
            AIFunction read = Function(policy: policy, role: builder, name: "read_skill");
            await Manage(policy: policy, role: Agent, action: "create");
            StringAssert.Contains(expected: "foundation upward",
                actual: await Invoke(function: read, ("skill_name", "tower")));
            await Manage(policy: policy, role: builder, action: "update", instructions: "A shared recipe.");
            StringAssert.Contains(expected: "shared recipe",
                actual: await Invoke(function: Function(policy: policy, role: Agent, name: "read_skill"),
                    ("skill_name", "tower")));
            await Manage(policy: policy, role: builder, action: "delete");
            Assert.IsFalse(condition: policy.GetSkillsForRole(roleId: Agent).Any(skill => skill.Name == "tower"));
            Assert.AreSame(expected: stores.GetScope(worldId: "world-a"), actual: stores.GetScope(worldId: "world-a"));
        }

        [TestCase(arg: "update")]
        [TestCase(arg: "delete")]
        public async Task BuiltInSkills_AreReadOnly(string action)
        {
            AgentMemoryPolicy policy = Policy(Agent);
            Provider().Apply(policy: policy, options: Options(Agent), () => "world-a");
            string result = await Manage(policy: policy, role: Agent, action: action, name: "Rbx API");
            Assert.IsFalse(condition: JObject.Parse(json: result)[propertyName: "success"].Value<bool>());
            StringAssert.Contains(expected: "read-only", actual: result);
            StringAssert.Contains(expected: "world API",
                actual: await Invoke(function: Function(policy: policy, role: Agent, name: "read_skill"),
                    ("skill_name", "Rbx API")));
        }

        [Test]
        public async Task UnknownTools_AreRefusedAndKnownToolsAreCallableImmediately()
        {
            AgentMemoryPolicy policy = Policy(Agent);
            Provider().Apply(policy: policy, options: Options(Agent), () => "world-a");
            Assert.IsFalse(
                condition: JObject.Parse(json: await Manage(policy: policy, role: Agent, action: "create",
                        tools: "[\"invented_tool\"]"))[propertyName: "success"]
                    .Value<bool>());
            Assert.IsTrue(
                condition: JObject.Parse(json: await Manage(policy: policy, role: Agent, action: "create",
                        tools: "[\"place_block\"]"))[propertyName: "success"]
                    .Value<bool>());
            string result = await Invoke(function: Function(policy: policy, role: Agent, name: "call_skill_tool"),
                ("tool_name", "place_block"),
                ("arguments_json", "{}"));
            StringAssert.DoesNotContain(expected: "not found", actual: result);
        }

        [Test]
        public void SubAgentConfiguration_ExplicitlyGrantsAuthoringAlongsideItsProfile()
        {
            AgentMemoryPolicy policy = Policy(Agent);
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                tool: new DelegateLlmTool(name: "execute_lua", description: "Runs Lua.", action: (Action)(() => { })));
            Provider().Apply(policy: policy, options: Options(Agent), () => "world-a");
            CoreAiDefaultSubAgents defaults = new(specs: new[]
            {
                new DefaultSubAgentSpec(id: "scripter", roleId: Agent, description: "Builds worlds.",
                    toolProfileIds: new[] { BuiltInToolProfileIds.LuaBuilder },
                    additionalToolNames: new[] { "manage_skills", "read_skill", "call_skill_tool" })
            });
            SubAgentRegistry registry = new();
            defaults.RegisterAvailable(registry: registry, policy: policy);
            Assert.IsTrue(condition: registry.TryGet(id: "scripter", definition: out SubAgentDefinition definition));
            Assert.IsTrue(condition: definition.AllowsTool(toolName: "manage_skills"));
            Assert.IsTrue(condition: definition.AllowsTool(toolName: "read_skill"));
            Assert.IsTrue(condition: definition.AllowsTool(toolName: "call_skill_tool"));
            Assert.IsFalse(condition: definition.AllowsTool(toolName: "delegate_task"));
        }

        [Test]
        public void ScopePaths_AreDeterministicAndCannotEscapeTheStorageRoot()
        {
            WorldSkillStoreProvider stores = Provider();
            string path = stores.GetWorldDirectory(worldId: "../../world");
            StringAssert.StartsWith(expected: Path.GetFullPath(path: _root) + Path.DirectorySeparatorChar,
                actual: path);
            Assert.AreEqual(expected: path, actual: stores.GetWorldDirectory(worldId: "../../world"));
            Assert.AreNotEqual(expected: stores.GetWorldDirectory(worldId: "world"),
                actual: stores.GetWorldDirectory(worldId: "World"));
            Assert.Throws<ArgumentException>(() => stores.GetScope(worldId: ""));
        }

        [Test]
        public void EnabledConfiguration_ReportsPromptAndToolDefinitionTokenCost()
        {
            AgentMemoryPolicy policy = Policy(Agent);
            HeuristicTokenEstimator estimator = new();
            int before =
                DefaultContextBudgetPolicy.EstimateToolsTokens(tools: policy.GetToolsForRole(roleId: Agent),
                    estimator: estimator);
            Provider().Apply(policy: policy, options: Options(Agent), () => "world-a");
            int after = DefaultContextBudgetPolicy.EstimateToolsTokens(
                tools: policy.GetToolsForRole(roleId: Agent), estimator: estimator);
            policy.TryGetAdditionalSystemPrompt(roleId: Agent, prompt: out string prompt);
            Assert.AreEqual(expected: AgentConfig.SkillAuthoringPromptHint, actual: prompt);
            int manage = DefaultContextBudgetPolicy.EstimateToolsTokens(
                tools: new[]
                    { policy.GetToolsForRole(roleId: Agent).Single(tool => tool.Name == "manage_skills") },
                estimator: estimator);
            TestContext.WriteLine(
                value:
                $"Skill authoring token estimate: prompt={estimator.EstimateText(text: prompt)}, manage_skills={manage}, tool delta={after - before}, total delta={after - before + estimator.EstimateText(text: prompt)}.");
            Assert.Greater(arg1: after, arg2: before);
        }
    }
}
