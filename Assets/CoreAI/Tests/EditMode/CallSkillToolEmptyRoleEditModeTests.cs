using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// A request without a role id, a memory store and a skill proxy used to throw from
    /// <c>RoleBinding.RequireRole</c> while the request was built, failing the whole turn. The owner's default:
    /// the turn runs, and <c>call_skill_tool</c> answers each call with a reported tool error.
    /// </summary>
    public sealed class CallSkillToolEmptyRoleEditModeTests
    {
        private static ILlmTool[] SkillProxies(out InMemoryAgentMemoryStore store)
        {
            store = new InMemoryAgentMemoryStore();
            SkillSet[] catalog =
            {
                new(name: "forge", description: "Forge items.", instructions: "Call forge_item.",
                    new DelegateLlmTool(name: "forge_item", description: "Forges one item.",
                        action: (Func<string, string>)(item => "forged " + item))),
                new(name: "notes", description: "Notes.", instructions: "Use memory.", new MemoryLlmTool())
            };
            return new[] { ReadSkillLlmTool.Create(skills: catalog), CallSkillToolLlmTool.Create(skills: catalog) };
        }

        private static async Task<JObject> InvokeAsync(ILlmTool tool, IDictionary<string, object> arguments)
        {
            object result = await ((IAIFunctionLlmTool)tool).CreateAIFunction()
                .InvokeAsync(arguments: new AIFunctionArguments(arguments: arguments),
                    cancellationToken: CancellationToken.None);
            return JObject.Parse(json: result.ToString());
        }

        private static IDictionary<string, object> Call(string tool, string json)
        {
            return new Dictionary<string, object> { [key: "tool_name"] = tool, [key: "arguments_json"] = json };
        }

        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        [TestCase(arguments: null)]
        public void BindingWithoutARole_DoesNotThrow(string roleId)
        {
            ILlmTool[] proxies = SkillProxies(store: out InMemoryAgentMemoryStore store);

            Assert.DoesNotThrow(() =>
                CallSkillToolLlmTool.BindToolsForRole(tools: proxies, store: store, roleId: roleId));
            Assert.DoesNotThrow(() =>
                CallSkillToolLlmTool.BindForRole(proxy: proxies[1], store: store, roleId: roleId));
        }

        [Test]
        public async Task CallWithoutARole_IsAReportedToolError_AndRunsNothing()
        {
            ILlmTool[] proxies = SkillProxies(store: out InMemoryAgentMemoryStore store);
            IReadOnlyList<ILlmTool> bound =
                CallSkillToolLlmTool.BindToolsForRole(tools: proxies, store: store, roleId: "");

            Assert.IsFalse(condition: ((IResolvedLlmToolCallProvider)bound[index: 1]).TryResolveInvocation(
                arguments: Call(tool: "forge_item", json: "{\"item\":\"sword\"}"),
                invocation: out ResolvedLlmToolInvocation invocation,
                error: out string error));
            Assert.IsNull(anObject: invocation);
            Assert.AreEqual(expected: CallSkillToolLlmTool.MissingRoleError, actual: error);

            JObject reported = await InvokeAsync(tool: bound[index: 1],
                arguments: Call(tool: "notes", json: "{\"action\":\"append\",\"content\":\"x\"}"));
            Assert.IsFalse(condition: reported.Value<bool>(key: "success"));
            StringAssert.Contains(expected: "role id", actual: reported.Value<string>(key: "error"));
            Assert.IsFalse(condition: store.TryLoad(roleId: "", state: out _),
                message: "a refused memory call writes nothing");
        }

        [Test]
        public async Task ReadSkillWithoutARole_StillReadsTheCatalog()
        {
            ILlmTool[] proxies = SkillProxies(store: out InMemoryAgentMemoryStore store);
            IReadOnlyList<ILlmTool> bound =
                CallSkillToolLlmTool.BindToolsForRole(tools: proxies, store: store, roleId: " ");

            JObject skill = await InvokeAsync(tool: bound[index: 0],
                arguments: new Dictionary<string, object> { [key: "skill_name"] = "notes" });

            Assert.IsTrue(condition: skill.Value<bool>(key: "success"), message: skill.ToString());
        }

        [Test]
        public async Task CallWithARole_StillRuns()
        {
            ILlmTool[] proxies = SkillProxies(store: out InMemoryAgentMemoryStore store);
            IReadOnlyList<ILlmTool> bound =
                CallSkillToolLlmTool.BindToolsForRole(tools: proxies, store: store, roleId: "Smith");

            Assert.IsTrue(condition: ((IResolvedLlmToolCallProvider)bound[index: 1]).TryResolveInvocation(
                    arguments: Call(tool: "forge_item", json: "{\"item\":\"sword\"}"),
                    invocation: out ResolvedLlmToolInvocation invocation,
                    error: out string error),
                message: error);
            Assert.AreEqual(expected: "forged sword",
                actual: (await invocation.InvokeAsync(cancellationToken: CancellationToken.None)).ToString());

            JObject memory =
                await InvokeAsync(tool: bound[index: 1],
                    arguments: Call(tool: "memory", json: "{\"action\":\"append\",\"content\":\"fact\"}"));
            Assert.IsTrue(condition: store.TryLoad(roleId: "Smith", state: out AgentMemoryState state),
                message: memory.ToString());
            StringAssert.Contains(expected: "fact", actual: state.Memory);
        }
    }
}
