#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Host-side skill preloading: <see cref="AgentSkillInjection.InjectSkillIntoHistory"/> pushes a skill's
    /// read_skill payload into a role's history (as a hidden "tool" row) without running a model turn.
    /// </summary>
    public sealed class AgentSkillInjectionEditModeTests
    {
        private sealed class InMemoryStore : IAgentMemoryStore
        {
            private readonly Dictionary<string, List<ChatMessage>> _history = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
            }

            public void Clear(string roleId)
            {
                _history.Remove(key: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
                _history.Remove(key: roleId);
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
                if (!_history.TryGetValue(key: roleId, value: out List<ChatMessage> list))
                {
                    list = new List<ChatMessage>();
                    _history[key: roleId] = list;
                }

                list.Add(item: new ChatMessage(role: role, content: content));
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return _history.TryGetValue(key: roleId, value: out List<ChatMessage> list)
                    ? list.ToArray()
                    : Array.Empty<ChatMessage>();
            }
        }

        private sealed class FakeTool : ILlmTool
        {
            public string Name => "forge_item";
            public string Description => "Forge an item from materials";
            public string ParametersSchema => "{\"type\":\"object\",\"properties\":{}}";
            public bool AllowDuplicates => false;
        }

        [Test]
        public void InjectSkillIntoHistory_PushesSkillInstructionsAndTools_AsHiddenToolRow()
        {
            InMemoryStore store = new();
            SkillSet skill = new(
                name: "Crafting",
                description: "Forge weapons and armor from raw materials",
                instructions: "Use the forge: heat the metal, then strike. Quality depends on temperature.",
                new FakeTool());

            bool ok = AgentSkillInjection.InjectSkillIntoHistory(store: store, roleId: "Agent", skill: skill);

            Assert.IsTrue(condition: ok, message: "Injection should succeed for a valid store/role/skill.");
            ChatMessage[] history = store.GetChatHistory(roleId: "Agent");
            Assert.AreEqual(expected: 1, actual: history.Length,
                message: "Exactly one history row should be appended.");
            Assert.AreEqual(expected: "tool", actual: history[0].Role,
                message: "Injected skill must be stored with the hidden 'tool' role (model sees it, chat hides it).");
            StringAssert.Contains(expected: "Crafting", actual: history[0].Content,
                message: "Skill name must be present.");
            StringAssert.Contains(expected: "Use the forge", actual: history[0].Content,
                message: "Skill instructions must be present.");
            StringAssert.Contains(expected: "forge_item", actual: history[0].Content,
                message: "Skill tool name must be present.");
        }

        [Test]
        public void InjectSkillIntoHistory_DoesNotRunAModelTurn_OnlyAppendsHistory()
        {
            InMemoryStore store = new();
            SkillSet skill = new(name: "Alchemy", description: "Brew potions",
                instructions: "Combine reagents over heat.", new FakeTool());

            AgentSkillInjection.InjectSkillIntoHistory(store: store, roleId: "Agent", skill: skill);

            // The only side effect is one appended history row; nothing simulates a model response.
            ChatMessage[] history = store.GetChatHistory(roleId: "Agent");
            Assert.AreEqual(expected: 1, actual: history.Length);
            Assert.IsFalse(condition: history.Any(m => m.Role == "assistant"),
                message: "Preloading a skill must not produce an assistant turn.");
        }

        [Test]
        public void InjectSkillIntoHistory_InvalidArgs_ReturnFalse_NoAppend()
        {
            InMemoryStore store = new();
            SkillSet skill = new(name: "S", description: "d", new FakeTool());

            Assert.IsFalse(
                condition: AgentSkillInjection.InjectSkillIntoHistory(store: null, roleId: "R", skill: skill),
                message: "Null store returns false.");
            Assert.IsFalse(
                condition: AgentSkillInjection.InjectSkillIntoHistory(store: store, roleId: "R", skill: null),
                message: "Null skill returns false.");
            Assert.IsFalse(
                condition: AgentSkillInjection.InjectSkillIntoHistory(store: store, roleId: "  ", skill: skill),
                message: "Blank role id returns false.");

            Assert.AreEqual(expected: 0, actual: store.GetChatHistory(roleId: "R").Length,
                message: "No history written on invalid input.");
        }
    }
}
#endif
