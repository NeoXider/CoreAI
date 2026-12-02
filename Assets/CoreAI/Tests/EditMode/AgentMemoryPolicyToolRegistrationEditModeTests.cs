using System;
using System.Collections.Generic;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="AgentMemoryPolicy.AddToolForRole"/> replaces a tool of the same name instead of appending a
    /// duplicate (strict providers reject a request that declares one function name twice), keeps the tool's
    /// position, and <see cref="AgentMemoryPolicy.AddOrReplaceToolForRole"/> reports what changed.
    /// </summary>
    public sealed class AgentMemoryPolicyToolRegistrationEditModeTests
    {
        private const string Role = "Blacksmith";

        private static ILlmTool Tool(string name)
        {
            return new DelegateLlmTool(name: name, description: "Test tool " + name + ".",
                action: (Func<string, string>)(input => name));
        }

        private static List<ILlmTool> NamedTools(AgentMemoryPolicy policy, string name)
        {
            List<ILlmTool> matches = new();
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: Role))
                if (tool != null && tool.Name == name)
                    matches.Add(item: tool);

            return matches;
        }

        [Test]
        public void RemoveToolFromProfileHasOnePublicMethodGroup()
        {
            AgentMemoryPolicy policy = new();
            ILlmTool tool = Tool(name: "host_tool");
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder, tool: tool);
            Func<string, string, bool> unregister = policy.RemoveToolFromProfile;
            Assert.AreEqual(expected: 1, actual: typeof(AgentMemoryPolicy).GetMember(name: nameof(AgentMemoryPolicy.RemoveToolFromProfile)).Length);
            Assert.IsTrue(condition: unregister(arg1: BuiltInToolProfileIds.LuaBuilder, arg2: tool.Name));
        }

        [Test]
        public void SameName_RegisteredTwice_KeepsOneTool_TheLatest()
        {
            AgentMemoryPolicy policy = new();
            ILlmTool first = Tool(name: "game_state");
            ILlmTool second = Tool(name: "game_state");

            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Added,
                actual: policy.AddOrReplaceToolForRole(roleId: Role, tool: first));
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Replaced,
                actual: policy.AddOrReplaceToolForRole(roleId: Role, tool: second));

            List<ILlmTool> matches = NamedTools(policy: policy, name: "game_state");
            Assert.AreEqual(expected: 1, actual: matches.Count, message: "One function per name reaches the request.");
            Assert.AreSame(expected: second, actual: matches[index: 0]);
        }

        [Test]
        public void DifferentNames_AreBothKept()
        {
            AgentMemoryPolicy policy = new();

            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Added,
                actual: policy.AddOrReplaceToolForRole(roleId: Role, tool: Tool(name: "game_state")));
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Added,
                actual: policy.AddOrReplaceToolForRole(roleId: Role, tool: Tool(name: "inventory")));

            Assert.AreEqual(expected: 1, actual: NamedTools(policy: policy, name: "game_state").Count);
            Assert.AreEqual(expected: 1, actual: NamedTools(policy: policy, name: "inventory").Count);
        }

        [Test]
        public void Replacement_KeepsThePosition()
        {
            AgentMemoryPolicy policy = new();
            policy.AddToolForRole(roleId: Role, tool: Tool(name: "a"));
            policy.AddToolForRole(roleId: Role, tool: Tool(name: "b"));
            policy.AddToolForRole(roleId: Role, tool: Tool(name: "c"));
            ILlmTool replacement = Tool(name: "b");

            policy.AddToolForRole(roleId: Role, tool: replacement);

            List<string> order = new();
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: Role))
                if (tool.Name == "a" || tool.Name == "b" || tool.Name == "c")
                    order.Add(item: tool.Name);

            CollectionAssert.AreEqual(expected: new[] { "a", "b", "c" }, actual: order);
            Assert.AreSame(expected: replacement, actual: NamedTools(policy: policy, name: "b")[index: 0]);
        }

        [Test]
        public void SameInstanceTwice_ReportsNoChange()
        {
            AgentMemoryPolicy policy = new();
            ILlmTool tool = Tool(name: "camera");

            policy.AddToolForRole(roleId: Role, tool: tool);

            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.None,
                actual: policy.AddOrReplaceToolForRole(roleId: Role, tool: tool));
            Assert.AreEqual(expected: 1, actual: NamedTools(policy: policy, name: "camera").Count);
        }

        [Test]
        public void NameMatch_IsOrdinal()
        {
            AgentMemoryPolicy policy = new();

            policy.AddToolForRole(roleId: Role, tool: Tool(name: "Camera"));
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Added,
                actual: policy.AddOrReplaceToolForRole(roleId: Role, tool: Tool(name: "camera")),
                message: "Function names are case-sensitive on the wire; only an exact name is the same tool.");
        }

        [Test]
        public void DuplicatesFromAnEarlierList_AreCollapsedByTheNextRegistration()
        {
            AgentMemoryPolicy policy = new();
            ILlmTool latest = Tool(name: "dup");
            policy.SetToolsForRole(roleId: Role,
                tools: new[] { Tool(name: "dup"), Tool(name: "other"), Tool(name: "dup") });

            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.Replaced,
                actual: policy.AddOrReplaceToolForRole(roleId: Role, tool: latest));

            List<ILlmTool> matches = NamedTools(policy: policy, name: "dup");
            Assert.AreEqual(expected: 1, actual: matches.Count);
            Assert.AreSame(expected: latest, actual: matches[index: 0]);
        }

        [Test]
        public void InvalidArguments_ChangeNothing()
        {
            AgentMemoryPolicy policy = new();

            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.None,
                actual: policy.AddOrReplaceToolForRole(roleId: " ", tool: Tool(name: "x")));
            Assert.AreEqual(expected: AgentMemoryPolicy.ToolRegistrationChange.None,
                actual: policy.AddOrReplaceToolForRole(roleId: Role, tool: null));
        }
    }
}
