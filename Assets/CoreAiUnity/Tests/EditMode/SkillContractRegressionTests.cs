using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class SkillContractRegressionTests
    {
        private SynchronizationContext _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previous);
        }

        [Test]
        public async Task Authoring_CallableAlias_SurvivesRestartWithoutGrantingSibling()
        {
            FunctionPair wrapper = new();
            SavedSkills saved = new();
            InlineAsyncSkillStoreAdapter store = new(store: saved);
            AgentMemoryPolicy policy = new();
            AgentConfig config = new AgentBuilder(roleId: "role") { SuppressBuildWarnings = true }
                .WithTool(tool: wrapper).WithSkillAuthoring(store: store).BuildDetached();
            await config.ApplyToPolicyAsync(policy: policy);
            ManageSkillsLlmTool manage = policy.GetToolsForRole(roleId: "role").OfType<ManageSkillsLlmTool>().Single();
            JObject created = JObject.Parse(json: await manage.ExecuteAsync(action: "create", name: "search",
                description: "find", instructions: "Search the scene.",
                tool_names: "[\"find_objects\"]"));
            Assert.IsTrue(condition: created.Value<bool>(key: "success"), message: created.ToString());
            Assert.IsTrue(condition: saved.TryLoad(id: "search", record: out SkillRecord record));
            CollectionAssert.AreEqual(expected: new[] { "find_objects" }, actual: record.ToolNames);

            AgentMemoryPolicy restarted = new();
            await new AgentBuilder(roleId: "role") { SuppressBuildWarnings = true }
                .WithTool(tool: wrapper).WithSkillAuthoring(store: store).BuildDetached()
                .ApplyToPolicyAsync(policy: restarted);
            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: restarted.GetSkillsForRole(roleId: "role"));
            IResolvedLlmToolCallProvider resolver = (IResolvedLlmToolCallProvider)proxy;
            Assert.IsTrue(
                condition: resolver.TryResolveInvocation(
                    arguments: Call(name: "find_objects", json: "{\"query\":\"lamp\"}"),
                    invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);
            await invocation.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 1, actual: wrapper.FindCalls);
            Assert.IsFalse(condition: resolver.TryResolveInvocation(
                arguments: Call(name: "get_hierarchy", json: "{\"root\":1}"), invocation: out _, error: out _));
            Assert.AreEqual(expected: 0, actual: wrapper.HierarchyCalls);
        }

        [Test]
        public async Task Authoring_HostWrapperInstructionEdit_IsRefusedAndPreservesCallableBindings()
        {
            FunctionPair wrapper = new();
            AgentMemoryPolicy policy = new();
            await new AgentBuilder(roleId: "role") { SuppressBuildWarnings = true }
                .WithSkill(skill: new SkillSet(name: "host", description: "scene", instructions: "Old instructions",
                    wrapper))
                .WithSkillAuthoring().BuildDetached().ApplyToPolicyAsync(policy: policy);
            ManageSkillsLlmTool manage = policy.GetToolsForRole(roleId: "role").OfType<ManageSkillsLlmTool>().Single();
            JObject edited =
                JObject.Parse(json: await manage.ExecuteAsync(action: "update", name: "host",
                    instructions: "New instructions"));
            Assert.IsFalse(condition: edited.Value<bool>(key: "success"), message: edited.ToString());
            StringAssert.Contains(expected: "read-only", actual: edited.Value<string>(key: "message"));
            SkillSet skill = policy.GetSkillsForRole(roleId: "role").Single(s => s.Name == "host");
            CollectionAssert.AreEquivalent(expected: new[] { "find_objects", "get_hierarchy" },
                actual: skill.ToolNames);
            Assert.AreEqual(expected: "Old instructions", actual: skill.Instructions);
        }

        [Test]
        public async Task MemoryProxy_BindingIsInvocationLocal_AndRetainsRestriction()
        {
            MemoryLlmTool memory = new();
            ILlmTool original = CallSkillToolLlmTool.Create(skills: new[]
                { new SkillSet(name: "notes", description: "d", instructions: "Use memory", memory) });
            InMemoryAgentMemoryStore firstStore = new();
            InMemoryAgentMemoryStore secondStore = new();
            ILlmTool first = CallSkillToolLlmTool.BindForRole(proxy: original, store: firstStore, roleId: "first");
            ILlmTool second = CallSkillToolLlmTool.BindForRole(proxy: original, store: secondStore, roleId: "second");
            Assert.IsFalse(condition: ((IResolvedLlmToolCallProvider)original).TryResolveInvocation(
                arguments: Call(name: "memory", json: "{\"action\":\"append\",\"content\":\"fact\"}"),
                invocation: out _, error: out _));
            Assert.IsTrue(
                condition: ((IResolvedLlmToolCallProvider)first).TryResolveInvocation(
                    arguments: Call(name: "memory", json: "{\"action\":\"append\",\"content\":\"first fact\"}"),
                    invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);
            Assert.AreSame(expected: memory, actual: invocation.SourceTool);
            await invocation.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: firstStore.TryLoad(roleId: "first", state: out AgentMemoryState firstState));
            StringAssert.Contains(expected: "first fact", actual: firstState.Memory);
            Assert.IsFalse(condition: secondStore.TryLoad(roleId: "second", state: out _));
            ILlmTool denied = ((ISkillSetMetaLlmTool)second).RestrictTo(allowedToolNames: new[] { "other" });
            Assert.IsFalse(
                condition: ((IResolvedLlmToolCallProvider)denied).TryResolveInvocation(
                    arguments: Call(name: "memory", json: "{\"action\":\"read\"}"),
                    invocation: out _, error: out _));
        }

        [Test]
        public async Task BoundSkillProxies_ShareOneDescriptorFactoryPerRoleBinding()
        {
            CountingBindingTool tool = new(result: "first binding");
            SkillSet[] catalog =
                { new(name: "tracked", description: "Tracked skill", instructions: "Use the tracked tool.", tool) };
            ILlmTool[] original =
                { ReadSkillLlmTool.Create(skills: catalog), CallSkillToolLlmTool.Create(skills: catalog) };
            tool.FactoryCalls = 0;
            IReadOnlyList<ILlmTool> first = CallSkillToolLlmTool.BindToolsForRole(tools: original,
                store: new InMemoryAgentMemoryStore(), roleId: "first");
            Assert.AreEqual(expected: 1, actual: tool.FactoryCalls,
                message: "Paired discovery and invocation must reuse the same invocation-owned descriptors.");
            JObject discovery = await ReadSkill(proxy: first[index: 0], skillName: "tracked");
            Assert.IsTrue(condition: discovery.Value<bool>(key: "success"));
            Assert.IsTrue(condition: discovery[propertyName: "tools"].Single().Value<bool>(key: "invocable"));
            Assert.AreEqual(expected: "first binding",
                actual: discovery[propertyName: "tools"].Single().Value<string>(key: "description"));
            Assert.IsTrue(condition: ((IResolvedLlmToolCallProvider)first[index: 1]).TryResolveInvocation(
                arguments: Call(name: "tracked_tool", json: "{}"),
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);
            Assert.AreEqual(expected: "first binding",
                actual: (await invocation.InvokeAsync(cancellationToken: CancellationToken.None)).ToString());
            await ReadSkill(proxy: first[index: 0], skillName: "tracked");
            Assert.AreEqual(expected: 1, actual: tool.FactoryCalls);
            IAIFunctionLlmTool callProxy = (IAIFunctionLlmTool)first[index: 1];
            Assert.AreSame(expected: callProxy.CreateAIFunction(), actual: callProxy.CreateAIFunction(),
                message: "Repeated exposure of one invocation proxy must reuse its root function.");

            ILlmTool deniedRead =
                ((ISkillSetMetaLlmTool)first[index: 0]).RestrictTo(allowedToolNames: new[] { "other" });
            ILlmTool deniedCall =
                ((ISkillSetMetaLlmTool)first[index: 1]).RestrictTo(allowedToolNames: new[] { "other" });
            Assert.IsFalse(
                condition: (await ReadSkill(proxy: deniedRead, skillName: "tracked")).Value<bool>(key: "success"));
            Assert.IsFalse(condition: ((IResolvedLlmToolCallProvider)deniedCall).TryResolveInvocation(
                arguments: Call(name: "tracked_tool", json: "{}"), invocation: out _, error: out _));
            Assert.AreEqual(expected: 1, actual: tool.FactoryCalls,
                message: "Restricting a bound proxy must retain its descriptor cache.");

            IReadOnlyList<ILlmTool> second = CallSkillToolLlmTool.BindToolsForRole(tools: original,
                store: new InMemoryAgentMemoryStore(), roleId: "second");
            Assert.AreEqual(expected: 2, actual: tool.FactoryCalls,
                message: "Another admitted role owns a separate descriptor binding.");
            Assert.IsTrue(
                condition: (await ReadSkill(proxy: second[index: 0], skillName: "tracked"))
                .Value<bool>(key: "success"));
            Assert.AreEqual(expected: 2, actual: tool.FactoryCalls);
            Assert.AreEqual(expected: 1, actual: tool.BodyCalls);
        }

        [Test]
        public async Task BoundLiveSkillProxies_RefreshReplacementAndRemovalWhileKeepingCapturedInvocations()
        {
            CountingBindingTool originalTool = new(result: "original body");
            MutableSkillCatalog catalog = new(initial: new[]
            {
                new SkillSet(name: "tracked", description: "Tracked skill", instructions: "Original instructions",
                    originalTool)
            });
            ILlmTool[] original =
                { ReadSkillLlmTool.Create(skills: catalog), CallSkillToolLlmTool.Create(skills: catalog) };
            IReadOnlyList<ILlmTool> bound = CallSkillToolLlmTool.BindToolsForRole(tools: original,
                store: new InMemoryAgentMemoryStore(), roleId: "role");
            originalTool.FactoryCalls = 0;
            JObject before = await ReadSkill(proxy: bound[index: 0], skillName: "tracked");
            Assert.AreEqual(expected: "Original instructions", actual: before.Value<string>(key: "instructions"));
            IResolvedLlmToolCallProvider resolver = (IResolvedLlmToolCallProvider)bound[index: 1];
            Assert.IsTrue(condition: resolver.TryResolveInvocation(arguments: Call(name: "tracked_tool", json: "{}"),
                    invocation: out ResolvedLlmToolInvocation capturedOriginal, error: out string originalError),
                message: originalError);
            Assert.AreEqual(expected: 1, actual: originalTool.FactoryCalls);

            CountingBindingTool replacement = new(result: "replacement body");
            catalog.AddOrReplace(skill: new SkillSet(name: "tracked", description: "Tracked skill",
                instructions: "Replacement instructions", replacement));
            replacement.FactoryCalls = 0;
            JObject after = await ReadSkill(proxy: bound[index: 0], skillName: "tracked");
            Assert.AreEqual(expected: "Replacement instructions", actual: after.Value<string>(key: "instructions"));
            Assert.AreEqual(expected: "replacement body",
                actual: after[propertyName: "tools"].Single().Value<string>(key: "description"));
            Assert.IsTrue(condition: resolver.TryResolveInvocation(arguments: Call(name: "tracked_tool", json: "{}"),
                    invocation: out ResolvedLlmToolInvocation capturedReplacement, error: out string replacementError),
                message: replacementError);
            Assert.AreEqual(expected: 1, actual: replacement.FactoryCalls);
            Assert.AreEqual(expected: "original body",
                actual: (await capturedOriginal.InvokeAsync(cancellationToken: CancellationToken.None)).ToString());
            Assert.AreEqual(expected: "replacement body",
                actual: (await capturedReplacement.InvokeAsync(cancellationToken: CancellationToken.None)).ToString());
            Assert.AreEqual(expected: 1, actual: originalTool.BodyCalls);
            Assert.AreEqual(expected: 1, actual: replacement.BodyCalls);

            Assert.IsTrue(condition: catalog.Remove(name: "tracked"));
            Assert.IsFalse(
                condition: (await ReadSkill(proxy: bound[index: 0], skillName: "tracked")).Value<bool>(key: "success"));
            Assert.IsFalse(condition: resolver.TryResolveInvocation(arguments: Call(name: "tracked_tool", json: "{}"),
                invocation: out _, error: out _));
            using CancellationTokenSource cancelled = new();
            cancelled.Cancel();
            // WHY await-and-catch: Assert.CatchAsync blocks the editor's main thread and hangs an EditMode run.
            bool refused = false;
            try
            {
                await capturedReplacement.InvokeAsync(cancellationToken: cancelled.Token);
            }
            catch (OperationCanceledException)
            {
                refused = true;
            }

            Assert.IsTrue(condition: refused, message: "a cancelled captured call is refused");
            Assert.AreEqual(expected: 1, actual: replacement.BodyCalls,
                message: "A cancelled captured call must not enter the removed tool's body.");
            Assert.AreEqual(expected: "replacement body",
                actual: (await capturedReplacement.InvokeAsync(cancellationToken: CancellationToken.None)).ToString());
            Assert.AreEqual(expected: 2, actual: replacement.BodyCalls);
            Assert.AreEqual(expected: 1, actual: replacement.FactoryCalls);
            Assert.AreEqual(expected: 1, actual: originalTool.FactoryCalls);
        }

        [Test]
        public void ContextBudget_ExpandedSchemas_CountsEveryFunctionAndOnlyAllowedBindings()
        {
            FunctionPair wrapper = new();
            CharEstimator estimator = new();
            AIFunction[] functions = wrapper.CreateAIFunctions().ToArray();
            int expected = functions.Sum(function =>
                function.Name.Length + function.Description.Length + function.JsonSchema.ToString().Length + 8);
            DefaultContextBudgetPolicy policy = new();
            ContextBudget full =
                policy.Compute(
                    request: new ContextBudgetRequest { MaxContextTokens = 8000, Tools = new ILlmTool[] { wrapper } },
                    estimator: estimator);
            Assert.AreEqual(expected: expected, actual: full.EstimatedFixedPromptTokens);
            ILlmTool narrowed = SkillSetToolResolver.RestrictToAllowedFunctions(tool: wrapper,
                allowed: new HashSet<string>(comparer: StringComparer.Ordinal) { "find_objects" });
            ContextBudget restricted =
                policy.Compute(
                    request: new ContextBudgetRequest { MaxContextTokens = 8000, Tools = new[] { narrowed } },
                    estimator: estimator);
            AIFunction one = functions.Single(function => function.Name == "find_objects");
            Assert.AreEqual(expected: one.Name.Length + one.Description.Length + one.JsonSchema.ToString().Length + 8,
                actual: restricted.EstimatedFixedPromptTokens);
            Assert.Greater(arg1: restricted.HistoryTokenBudget, arg2: full.HistoryTokenBudget);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task PreparedReplacement_ClearsPromptPrefixOptOutAndCatalog(bool asynchronous)
        {
            AgentMemoryPolicy policy = new();
            AgentConfig first = new AgentBuilder(roleId: "role") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "obsolete instructions").WithOverrideUniversalPrefix(shouldOverride: true)
                .WithSkill(skill: new SkillSet(name: "old", description: "old skill", instructions: "old instructions"))
                .BuildDetached();
            AgentConfig replacement = new AgentBuilder(roleId: "role") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "").WithOverrideUniversalPrefix(shouldOverride: false).BuildDetached();
            if (asynchronous)
            {
                await first.ApplyToPolicyAsync(policy: policy);
                await replacement.ApplyToPolicyAsync(policy: policy);
            }
            else
            {
                first.ApplyToPolicy(policy: policy);
                replacement.ApplyToPolicy(policy: policy);
            }

            Assert.IsFalse(condition: policy.IsUniversalPrefixOverridden(roleId: "role"));
            Assert.IsFalse(condition: policy.TryGetAdditionalSystemPrompt(roleId: "role", prompt: out _));
            Assert.IsEmpty(collection: policy.GetSkillsForRole(roleId: "role"));
            Assert.IsFalse(condition: policy.GetToolsForRole(roleId: "role").Any(tool => tool is ISkillSetMetaLlmTool));
            AiPromptComposer composer = new(systemPrompts: new Prompts(), userTemplates: null, luaScriptVersions: null,
                memoryPolicy: policy);
            StringAssert.DoesNotContain(expected: "obsolete instructions",
                actual: composer.GetSystemPrompt(roleId: "role"));
            StringAssert.DoesNotContain(expected: "old skill", actual: composer.GetSystemPrompt(roleId: "role"));
        }

        private static IDictionary<string, object> Call(string name, string json)
        {
            return new Dictionary<string, object>
                { [key: "tool_name"] = name, [key: "arguments_json"] = json };
        }

        private static async Task<JObject> ReadSkill(ILlmTool proxy, string skillName)
        {
            AIFunctionArguments arguments = new(arguments: new Dictionary<string, object>
                { [key: "skill_name"] = skillName });
            object result = await ((IAIFunctionLlmTool)proxy).CreateAIFunction()
                .InvokeAsync(arguments: arguments, cancellationToken: CancellationToken.None);
            return JObject.Parse(json: result.ToString());
        }

        private sealed class CountingBindingTool : LlmToolBase, IAIFunctionLlmTool
        {
            private readonly string _result;
            internal int FactoryCalls;
            internal int BodyCalls;

            internal CountingBindingTool(string result)
            {
                _result = result;
            }

            public override string Name => "tracked_tool";
            public override string Description => "A counted skill binding.";
            public override string ParametersSchema => "{}";

            public AIFunction CreateAIFunction()
            {
                FactoryCalls++;
                return AIFunctionFactory.Create(method: (Func<string>)Invoke,
                    options: new AIFunctionFactoryOptions { Name = Name, Description = _result });
            }

            private string Invoke()
            {
                BodyCalls++;
                return _result;
            }
        }

        private sealed class CharEstimator : ITokenEstimator
        {
            public int EstimateText(string text)
            {
                return text?.Length ?? 0;
            }
        }

        private sealed class Prompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = "Base prompt";
                return true;
            }
        }

        private sealed class SavedSkills : ISkillStore
        {
            private readonly Dictionary<string, SkillRecord> _records = new(comparer: StringComparer.OrdinalIgnoreCase);

            public void Save(SkillRecord record)
            {
                _records[key: record.Id] = record;
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                return _records.TryGetValue(key: id, value: out record);
            }

            public IReadOnlyList<SkillRecord> List()
            {
                return _records.Values.ToArray();
            }

            public void Delete(string id)
            {
                _records.Remove(key: id);
            }
        }

        private sealed class FunctionPair : LlmToolBase, IAIFunctionsLlmTool
        {
            internal int FindCalls;
            internal int HierarchyCalls;
            public override string Name => "scene_tool";
            public override string Description => "Scene wrapper";
            public override string ParametersSchema => "{}";

            public IEnumerable<AIFunction> CreateAIFunctions()
            {
                yield return AIFunctionFactory.Create(method: (Func<string, string>)Find,
                    options: new AIFunctionFactoryOptions
                        { Name = "find_objects", Description = new string(c: 'f', count: 400) });
                yield return AIFunctionFactory.Create(method: (Func<int, string>)Hierarchy,
                    options: new AIFunctionFactoryOptions
                        { Name = "get_hierarchy", Description = new string(c: 'h', count: 600) });
            }

            private string Find(string query)
            {
                FindCalls++;
                return "found " + query;
            }

            private string Hierarchy(int root)
            {
                HierarchyCalls++;
                return "root " + root;
            }
        }
    }
}
