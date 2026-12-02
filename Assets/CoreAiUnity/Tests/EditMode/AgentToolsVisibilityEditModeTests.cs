using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Config;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage that verifies an agent exposes every registered tool.
    /// </summary>
    public sealed class AgentToolsVisibilityEditModeTests
    {
        [Test]
        public void AgentBuilder_WithMultipleTools_AllToolsVisible()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test")
                .WithTool(tool: new MemoryLlmTool())
                .WithTool(tool: new LuaLlmTool(executor: new TestLuaExecutor(),
                    settings: ScriptableObject.CreateInstance<CoreAISettingsAsset>(),
                    logger: Logging.NullLog.Instance))
                .Build();

            Assert.AreEqual(expected: 2, actual: config.Tools.Count);
            Assert.AreEqual(expected: "memory", actual: config.Tools[index: 0].Name);
            Assert.AreEqual(expected: "execute_lua", actual: config.Tools[index: 1].Name);
        }

        [Test]
        public void AgentMemoryPolicy_SetToolsForRole_ToolsAreRetrievable()
        {
            AgentMemoryPolicy policy = new();
            List<ILlmTool> tools = new()
                { new MemoryLlmTool(), new InventoryLlmTool(provider: new TestInventoryProvider()) };
            policy.SetToolsForRole(roleId: "TestRole", tools: tools);

            IReadOnlyList<ILlmTool> retrieved = policy.GetToolsForRole(roleId: "TestRole");
            // The custom list already contains memory, so the singleton coming from the policy is not duplicated.
            Assert.AreEqual(expected: 2, actual: retrieved.Count);
            Assert.AreEqual(expected: "memory", actual: retrieved[index: 0].Name);
        }

        [Test]
        public void AgentMemoryPolicy_SetToolsForRole_PreservesSkillMetaTools()
        {
            AgentMemoryPolicy policy = new();
            policy.AddSkillForRole(roleId: "TestRole",
                skill: new SkillSet(name: "MemorySkill", description: "Uses memory", instructions: "Remember facts.",
                    new MemoryLlmTool()));

            policy.SetToolsForRole(roleId: "TestRole", tools: new ILlmTool[]
            {
                new InventoryLlmTool(provider: new TestInventoryProvider())
            });

            IReadOnlyList<ILlmTool> tools = policy.GetToolsForRole(roleId: "TestRole");
            Assert.IsTrue(condition: tools.Any(tool => tool.Name == "read_skill"));
            Assert.IsTrue(condition: tools.Any(tool => tool.Name == "call_skill_tool"));
            Assert.IsTrue(condition: tools.Any(tool => tool.Name == "get_inventory"));
        }

        [Test]
        public void AgentMemoryPolicy_GetToolsForRole_DedupesMemory_AfterAgentBuilderApplyToPolicy()
        {
            AgentMemoryPolicy policy = new();
            new AgentBuilder(roleId: ExampleAgentRoleIds.Creator)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .WithMemory(defaultAction: MemoryToolAction.Append)
                .Build()
                .ApplyToPolicy(policy: policy);

            IReadOnlyList<ILlmTool> tools = policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator);
            int memoryCount = 0;
            foreach (ILlmTool t in tools)
                if (string.Equals(a: t.Name, b: "memory", comparisonType: StringComparison.OrdinalIgnoreCase))
                    memoryCount++;

            Assert.AreEqual(expected: 1, actual: memoryCount);
        }

        [Test]
        public void MeaiLlmClient_BuildAIFunctions_MapsEveryRequestedToolOffline()
        {
#if !COREAI_LLM
            Assert.Ignore("COREAI_LLM is not set: MeaiLlmClient (HTTP/MEAI pipeline) is excluded from the build.");
#else
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            CoreAISettingsAsset luaSettings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.ConfigureHttpApi(baseUrl: "http://offline.invalid/v1", key: "", model: "test");
                MeaiLlmClient client = MeaiLlmClient.CreateHttp(settings: settings,
                    logger: GameLoggerUnscopedFallback.Instance,
                    supportsNativeToolCalling: true,
                    memoryStore: new TestMemoryStore());
                List<ILlmTool> tools = new()
                {
                    new MemoryLlmTool(),
                    new LuaLlmTool(executor: new TestLuaExecutor(), settings: luaSettings,
                        logger: Logging.NullLog.Instance)
                };

                IReadOnlyList<Microsoft.Extensions.AI.AIFunction> functions =
                    client.BuildAIFunctions(tools: tools, roleId: "TestRole");

                Assert.AreEqual(expected: 2, actual: functions.Count);
                CollectionAssert.AreEqual(
                    expected: new[] { "execute_lua", "memory" },
                    actual: functions.Select(function => function.Name).ToArray());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: luaSettings);
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
#endif
        }

        [Test]
        public void AgentBuilder_WithMemory_AddsMemoryTool()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test")
                .WithMemory()
                .Build();

            Assert.AreEqual(expected: 1, actual: config.Tools.Count);
            Assert.AreEqual(expected: "memory", actual: config.Tools[index: 0].Name);
        }

        [Test]
        public void AgentBuilder_WithToolsAndMemory_AllToolsVisible()
        {
            AgentConfig config = new AgentBuilder(roleId: "TestAgent")
                .WithSystemPrompt(prompt: "Test")
                .WithTool(tool: new InventoryLlmTool(provider: new TestInventoryProvider()))
                .WithMemory()
                .Build();

            Assert.AreEqual(expected: 2, actual: config.Tools.Count);
            Assert.AreEqual(expected: "get_inventory", actual: config.Tools[index: 0].Name);
            Assert.AreEqual(expected: "memory", actual: config.Tools[index: 1].Name);
        }

        #region Test Helpers

        private sealed class TestLuaExecutor : LuaTool.ILuaExecutor
        {
            public Task<LuaTool.LuaResult> ExecuteAsync(string code,
                System.Threading.CancellationToken ct)
            {
                return Task.FromResult(result: new LuaTool.LuaResult { Success = true, Output = "" });
            }
        }

        private sealed class TestInventoryProvider : InventoryTool.IInventoryProvider
        {
            public Task<List<InventoryTool.InventoryItem>> GetInventoryAsync(
                System.Threading.CancellationToken ct)
            {
                return Task.FromResult(result: new List<InventoryTool.InventoryItem>());
            }
        }

        private sealed class TestMemoryStore : IAgentMemoryStore
        {
            public readonly Dictionary<string, AgentMemoryState> States = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                return States.TryGetValue(key: roleId, value: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                States[key: roleId] = state;
            }

            public void Clear(string roleId)
            {
                States.Remove(key: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<ChatMessage>();
            }
        }

        #endregion
    }
}
