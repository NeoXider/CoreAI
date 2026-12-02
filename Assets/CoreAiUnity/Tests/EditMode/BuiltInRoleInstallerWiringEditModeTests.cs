using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Logging;
using CoreAI.Messaging;
using CoreAI.Unity;
using NUnit.Framework;
using UnityEngine;
using VContainer;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The real installers (<c>WorldCommandsInstaller</c> and <c>CoreAiModsInstaller</c>) register into tool
    /// profiles, and the shipped role definitions turn that into exactly the per-role tool wiring the installers
    /// produced when they called <c>AddToolForRole(Agent, ...)</c> directly (recorded below). A role
    /// definition asset then changes a role's tools with no code.
    /// </summary>
    public sealed class BuiltInRoleInstallerWiringEditModeTests
    {
        // WHY: the Lua-builder profile now ships the `file` tool alongside manage_mods so source edits can be
        // inspected and patched, the sprint added `world_history` so an Agent can inspect retained world edits, and
        // the five RbxProjectFileLlmTool names were registered after gui_tree. The Vision profile also contributes
        // the `camera-vision` skill; the golden wiring follows what the real installers register.
        private const string RecordedWiring =
            "Agent|tools=memory,camera,execute_lua,jobs,manage_mods,file,get_mod_logs,gui_tree,list_files,read_file,write_file,edit_file,delete_file,save_world,load_world,list_autosaves,load_autosave,world_history,read_skill|skills=camera-vision,Lua Modding,Rbx API,Full Lua\n" +
            "Analyzer|tools=memory|skills=\n" +
            "AINpc|tools=memory|skills=\n" +
            "PlainChat|tools=|skills=\n" +
            "SmartChat|tools=memory|skills=\n" +
            "Creator|tools=memory,world_command|skills=";

        /// <summary>The order of the recorded wiring: the built-in roles, then the example role.</summary>
        private static readonly string[] AgentMemoryPolicyGoldenSnapshotRoles =
        {
            BuiltInAgentRoleIds.Agent, BuiltInAgentRoleIds.Analyzer, BuiltInAgentRoleIds.AiNpc,
            BuiltInAgentRoleIds.PlainChat, BuiltInAgentRoleIds.SmartChat, ExampleAgentRoleIds.Creator
        };

        private CoreAISettingsAsset _settings;
        private SynchronizationContext _savedContext;
        private readonly List<Object> _created = new();

        [SetUp]
        public void SetUp()
        {
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            // WHY: the Lua-CSharp runtime completes its async VM calls on the thread pool; the Unity context would
            // deadlock the blocked main thread (see LuaModsLlmToolEditModeTests).
            _savedContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _savedContext);
            Object.DestroyImmediate(obj: _settings);
            foreach (Object created in _created)
                if (created != null)
                    Object.DestroyImmediate(obj: created);

            _created.Clear();
        }

        private IObjectResolver BuildContainer(Action<IContainerBuilder> extra = null)
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            _created.Add(item: registry);
            ContainerBuilder builder = new();
            builder.RegisterInstance<IGameLogger>(instance: GameLoggerUnscopedFallback.Instance);
            // WHY a silent log: the container has no RbxWorldHost, which the mods factory reports through ILog;
            // the tool wiring under test does not need a host.
            builder.RegisterInstance<ILog>(instance: NullLog.Instance);
            builder.Register<NoopSink>(lifetime: Lifetime.Singleton).As<IAiGameCommandSink>();
            builder.Register<NullLuaScriptVersionStore>(lifetime: Lifetime.Singleton).As<ILuaScriptVersionStore>();
            builder.Register<NullDataOverlayVersionStore>(lifetime: Lifetime.Singleton).As<IDataOverlayVersionStore>();
            builder.Register<AgentMemoryPolicy>(lifetime: Lifetime.Singleton);
            builder.RegisterInstance<ICoreAISettings>(instance: _settings);
            builder.Register(_ => new LuaGenerationRateLimiter(), lifetime: Lifetime.Singleton);
            extra?.Invoke(obj: builder);
            builder.RegisterWorldCommands(worldPrefabRegistry: registry);
            builder.RegisterCoreAiMods();
            return builder.Build();
        }

        private static string Describe(AgentMemoryPolicy policy)
        {
            List<string> lines = new();
            foreach (string roleId in AgentMemoryPolicyGoldenSnapshotRoles)
                lines.Add(item: roleId + "|tools=" +
                                string.Join(separator: ",",
                                    values: policy.GetToolsForRole(roleId: roleId).Select(tool => tool.Name)) +
                                "|skills=" + string.Join(separator: ",",
                                    values: policy.GetSkillsForRole(roleId: roleId).Select(skill => skill.Name)));

            return string.Join(separator: "\n", values: lines);
        }

        [Test]
        public void ShippedInstallers_ReproduceTheRecordedPerRoleWiring()
        {
            using IObjectResolver container = BuildContainer();
            AgentMemoryPolicy policy = container.Resolve<AgentMemoryPolicy>();
            ExampleAgentRoles.Apply(policy: policy);

            Assert.AreEqual(expected: RecordedWiring, actual: Describe(policy: policy));
            // WHY: the same additions are part of the Lua-builder profile, not just the Agent's recorded tools.
            CollectionAssert.AreEqual(
                expected: new[]
                {
                    "execute_lua", "jobs", "manage_mods", "file", "get_mod_logs", "gui_tree", "list_files",
                    "read_file", "write_file", "edit_file", "delete_file", "save_world", "load_world",
                    "list_autosaves", "load_autosave", "world_history"
                },
                actual: policy.GetToolProfile(profileId: BuiltInToolProfileIds.LuaBuilder).ToolNames);
        }

        [Test]
        public void InventoryProvider_WiresGetInventory_ForAGameRoleThatListsTheProfile()
        {
            using IObjectResolver container = BuildContainer(builder =>
                builder.RegisterInstance<InventoryTool.IInventoryProvider>(instance: new EmptyInventory()));
            AgentMemoryPolicy policy = container.Resolve<AgentMemoryPolicy>();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Shopkeeper")
                { ToolProfiles = new[] { BuiltInToolProfileIds.Inventory } });

            CollectionAssert.AreEqual(expected: new[] { "memory", "get_inventory" },
                actual: policy.GetToolsForRole(roleId: "Shopkeeper").Select(tool => tool.Name)
                    .ToArray());
            CollectionAssert.DoesNotContain(
                collection: policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.SmartChat).Select(tool => tool.Name)
                    .ToArray(),
                actual: "get_inventory");
        }

        [Test]
        public void RoleDefinitionAsset_GivesTheAgentTheNpcProfile_WithoutCode()
        {
            AgentRoleDefinitionAsset asset = ScriptableObject.CreateInstance<AgentRoleDefinitionAsset>();
            _created.Add(item: asset);
            RoleDefinition agent = BuiltInRoleDefinitions.Create(roleId: BuiltInAgentRoleIds.Agent);
            agent.ToolProfiles = new[] { BuiltInToolProfileIds.Npc };
            asset.CopyFrom(definition: agent);

            using IObjectResolver container = BuildContainer(builder =>
                builder.RegisterAgentRoleDefinitions(definitions: new[] { asset }));
            AgentMemoryPolicy policy = container.Resolve<AgentMemoryPolicy>();

            string[] tools = policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.Agent).Select(tool => tool.Name)
                .ToArray();
            CollectionAssert.DoesNotContain(collection: tools, actual: "execute_lua");
            CollectionAssert.DoesNotContain(collection: tools, actual: "camera");
            Assert.IsEmpty(collection: policy.GetSkillsForRole(roleId: BuiltInAgentRoleIds.Agent));
        }

        private sealed class NoopSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private sealed class EmptyInventory : InventoryTool.IInventoryProvider
        {
            public Task<List<InventoryTool.InventoryItem>> GetInventoryAsync(CancellationToken cancellationToken)
            {
                return Task.FromResult(result: new List<InventoryTool.InventoryItem>());
            }
        }
    }
}
