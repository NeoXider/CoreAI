using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for MEAI tool calls, including MemoryTool, LuaTool,
    /// and shared JSON tool-call parsing.
    /// </summary>
    [TestFixture]
    public sealed class MeaiToolCallsEditModeTests
    {
        #region MemoryTool Tests

        [Test]
        public void MemoryTool_CreateAIFunction_ReturnsNonNull()
        {
            TestMemoryStore store = new();
            MemoryTool tool = new(store: store, roleId: "TestRole");

            AIFunction function = tool.CreateAIFunction();

            Assert.IsNotNull(anObject: function);
            Assert.AreEqual(expected: "memory", actual: function.Name);
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Write_SavesMemory()
        {
            TestMemoryState store = new();
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "write", content: "Test memory content");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "Test memory content", actual: store.LastSaved?.Memory);
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Append_AppendsToExisting()
        {
            TestMemoryStore store = new();
            store.Save(roleId: "TestRole", state: new AgentMemoryState { Memory = "Line 1" });
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "append", content: "Line 2");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.IsTrue(condition: store.States[key: "TestRole"].Memory.Contains(value: "Line 1"));
            Assert.IsTrue(condition: store.States[key: "TestRole"].Memory.Contains(value: "Line 2"));
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Append_UsesNewTextFallback()
        {
            TestMemoryStore store = new();
            store.Save(roleId: "TestRole", state: new AgentMemoryState { Memory = "Line 1" });
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "append", new_text: "Line 2");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "Line 1\nLine 2", actual: store.States[key: "TestRole"].Memory);
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Read_ReturnsCurrentMemoryWithoutSaving()
        {
            TestMemoryStore store = new();
            store.Save(roleId: "TestRole", state: new AgentMemoryState { Memory = "Known learner fact" });
            store.LastSaved = null;
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "read");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "Known learner fact", actual: result.Memory);
            Assert.AreEqual(expected: "Known learner fact".Length, actual: result.MemoryLength);
            Assert.IsNull(anObject: store.LastSaved, message: "Read must not mutate or resave memory state.");
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Clear_RemovesMemory()
        {
            TestMemoryStore store = new();
            store.Save(roleId: "TestRole", state: new AgentMemoryState { Memory = "Old memory" });
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "clear");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            // WHY: memory(action=clear) blanks the memory document (versioned/revertible) rather
            // than deleting the row - store-level Clear(roleId) is the destructive variant.
            Assert.IsTrue(condition: store.TryLoad(roleId: "TestRole", state: out AgentMemoryState cleared),
                message: "Clear keeps the role row (blank document), it does not delete it.");
            Assert.IsTrue(condition: string.IsNullOrEmpty(value: cleared?.Memory),
                message: "Cleared memory document is empty.");
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_StrReplace_ReplacesFirstExactMatch()
        {
            TestMemoryStore store = new();
            store.Save(roleId: "TestRole", state: new AgentMemoryState { Memory = "Quest: old\nQuest: old" });
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "str_replace", old_text: "old", new_text: "new");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "Quest: new\nQuest: old", actual: store.States[key: "TestRole"].Memory);
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Insert_AddsContentAfterAnchorLine()
        {
            TestMemoryStore store = new();
            store.Save(roleId: "TestRole", state: new AgentMemoryState { Memory = "Profile:\nFacts:" });
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "insert", content: "Mood: wary", anchor: "Profile:");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "Profile:\nMood: wary\nFacts:", actual: store.States[key: "TestRole"].Memory);
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Delete_RemovesFirstExactBlock()
        {
            TestMemoryStore store = new();
            store.Save(roleId: "TestRole", state: new AgentMemoryState { Memory = "Keep\nDelete me\nKeep\nDelete me" });
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "delete", old_text: "Delete me\n");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "Keep\nKeep\nDelete me", actual: store.States[key: "TestRole"].Memory);
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Rename_RenamesFirstLeadingKeyLabel()
        {
            TestMemoryStore store = new();
            store.Save(roleId: "TestRole",
                state: new AgentMemoryState { Memory = "Profile: calm\nProfile: duplicate" });
            MemoryTool tool = new(store: store, roleId: "TestRole");

            string resultJson = await tool.ExecuteAsync(action: "rename", old_text: "Profile", new_text: "Identity");
            MemoryTool.MemoryResult result = JsonConvert.DeserializeObject<MemoryTool.MemoryResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: "Identity: calm\nProfile: duplicate",
                actual: store.States[key: "TestRole"].Memory);
        }

        [Test]
        public async Task MemoryTool_ExecuteAsync_Versioning_RevertRestoresPriorSnapshot()
        {
            TestMemoryStore store = new();
            MemoryTool tool = new(store: store, roleId: "TestRole");

            await tool.ExecuteAsync(action: "write", content: "Version one");
            await tool.ExecuteAsync(action: "append", content: "Version two");

            IReadOnlyList<AgentMemoryVersionSnapshot> versions = store.ListVersions(roleId: "TestRole");
            Assert.AreEqual(expected: 2, actual: versions.Count);
            Assert.AreEqual(expected: 1, actual: versions[index: 0].Version);
            Assert.AreEqual(expected: "Version one", actual: versions[index: 0].ContentAfter);

            Assert.IsTrue(condition: store.Revert(roleId: "TestRole", version: 1, error: out string error),
                message: error);
            Assert.AreEqual(expected: "Version one", actual: store.States[key: "TestRole"].Memory);

            IReadOnlyList<AgentMemoryVersionSnapshot> afterRevert = store.ListVersions(roleId: "TestRole");
            Assert.AreEqual(expected: 3, actual: afterRevert.Count);
            Assert.AreEqual(expected: "revert", actual: afterRevert[index: 2].Action);
        }

        #endregion

        #region WaitTool Tests

        [Test]
        public void WaitLlmTool_CreateAIFunction_ReturnsNonNull()
        {
            WaitLlmTool tool = new(maxSeconds: 0.01d);

            AIFunction function = tool.CreateAIFunction();

            Assert.IsNotNull(anObject: function);
            Assert.AreEqual(expected: "wait", actual: function.Name);
            Assert.IsTrue(condition: tool.AllowDuplicates);
        }

        [Test]
        public async Task WaitLlmTool_ExecuteAsync_ClampsAndReturnsResult()
        {
            WaitLlmTool tool = new(maxSeconds: 0.001d);

            string resultJson = await tool.ExecuteAsync(seconds: 10d, reason: "polling test");
            WaitLlmTool.WaitResult result = JsonConvert.DeserializeObject<WaitLlmTool.WaitResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.AreEqual(expected: 10d, actual: result.RequestedSeconds, delta: 0.0001d);
            Assert.AreEqual(expected: 0.001d, actual: result.WaitedSeconds, delta: 0.0001d);
            Assert.AreEqual(expected: "polling test", actual: result.Reason);
        }

        #endregion

        #region LuaTool Tests

        [Test]
        public void LuaTool_CreateAIFunction_ReturnsNonNull()
        {
            TestLuaExecutor executor = new();
            LuaTool tool = new(executor: executor,
                settings: UnityEngine.ScriptableObject.CreateInstance<Infrastructure.Llm.CoreAISettingsAsset>(),
                logger: Logging.NullLog.Instance);

            AIFunction function = tool.CreateAIFunction();

            Assert.IsNotNull(anObject: function);
            Assert.AreEqual(expected: "execute_lua", actual: function.Name);
        }

        [Test]
        public async Task LuaTool_ExecuteAsync_EmptyCode_ReturnsError()
        {
            TestLuaExecutor executor = new();
            LuaTool tool = new(executor: executor,
                settings: UnityEngine.ScriptableObject.CreateInstance<Infrastructure.Llm.CoreAISettingsAsset>(),
                logger: Logging.NullLog.Instance);

            string resultJson = await tool.ExecuteAsync(code: "");
            LuaTool.LuaResult result = JsonConvert.DeserializeObject<LuaTool.LuaResult>(value: resultJson);

            Assert.IsFalse(condition: result.Success);
            Assert.AreEqual(expected: "Lua code is required", actual: result.Error);
        }

        [Test]
        public async Task LuaTool_ExecuteAsync_ValidCode_CallsExecutor()
        {
            TestLuaExecutor executor = new();
            LuaTool tool = new(executor: executor,
                settings: UnityEngine.ScriptableObject.CreateInstance<Infrastructure.Llm.CoreAISettingsAsset>(),
                logger: Logging.NullLog.Instance);

            string resultJson = await tool.ExecuteAsync(code: "report('test')");
            LuaTool.LuaResult result = JsonConvert.DeserializeObject<LuaTool.LuaResult>(value: resultJson);

            Assert.IsTrue(condition: result.Success);
            Assert.IsTrue(condition: executor.WasCalled);
            Assert.AreEqual(expected: "report('test')", actual: executor.LastCode);
        }

        #endregion

        #region Test Helpers

        private sealed class TestMemoryStore : IAgentMemoryStore
        {
            public readonly Dictionary<string, AgentMemoryState> States = new();
            public AgentMemoryState LastSaved;

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                return States.TryGetValue(key: roleId, value: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                LastSaved = state;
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

            public Ai.ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<Ai.ChatMessage>();
            }
        }

        private sealed class TestMemoryState : IAgentMemoryStore
        {
            public AgentMemoryState LastSaved;

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = LastSaved;
                return LastSaved != null;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                LastSaved = state;
            }

            public void Clear(string roleId)
            {
                LastSaved = null;
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public Ai.ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<Ai.ChatMessage>();
            }
        }

        private sealed class TestLuaExecutor : LuaTool.ILuaExecutor
        {
            public bool WasCalled;
            public string LastCode;

            public Task<LuaTool.LuaResult> ExecuteAsync(string code, CancellationToken cancellationToken)
            {
                WasCalled = true;
                LastCode = code;
                return Task.FromResult(result: new LuaTool.LuaResult { Success = true, Output = "executed" });
            }
        }

        #endregion
    }
}
