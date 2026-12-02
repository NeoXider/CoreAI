using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.AgentMemory;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Pins the contract a skill's tools must honour: they are callable at any time, and only the
    /// skill's INSTRUCTIONS are deferred until <c>read_skill</c>.
    /// <para>
    /// WHY: a tool that silently stops being reachable is invisible — <c>call_skill_tool</c> answers a
    /// missing tool with an ordinary result, so the model reads "not found", apologises in prose and
    /// moves on. Nothing throws and nothing surfaces; the only symptom is that the action never
    /// happens. These tests exist so that failure mode cannot return unnoticed.
    /// </para>
    /// </summary>
    public sealed class SkillToolAvailabilityEditModeTests
    {
        private const string RoleId = "skill_availability_role";

        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY: <see cref="ResolvedInvocation_PreCancelled_DoesNotEnterToolBody"/> below is a synchronous
        /// [Test] that blocks on Assert.CatchAsync; detaching the context sends the awaited delegate's
        /// continuation to the thread pool instead of back onto this same blocked thread, which would
        /// deadlock.
        /// </summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        private static DelegateLlmTool CountingTool(string name, Action onCall)
        {
            return new DelegateLlmTool(name: name, description: "Test tool: " + name, action: onCall);
        }

        private static ILlmTool FindTool(IReadOnlyList<ILlmTool> tools, string name)
        {
            if (tools == null) return null;

            foreach (ILlmTool tool in tools)
                if (tool != null && string.Equals(a: tool.Name, b: name,
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                    return tool;

            return null;
        }

        private static async Task<string> CallSkillToolAsync(ILlmTool proxy, string toolName)
        {
            AIFunction function = ((IAIFunctionLlmTool)proxy).CreateAIFunction();
            object result = await function.InvokeAsync(
                arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                {
                    [key: "tool_name"] = toolName,
                    [key: "arguments_json"] = "{}"
                }),
                cancellationToken: CancellationToken.None);
            return result?.ToString();
        }

        private static AgentMemoryPolicy BuildPolicyWithSkill(SkillSet skill)
        {
            AgentConfig config = new AgentBuilder(roleId: RoleId)
                {
                    SuppressBuildWarnings = true
                }
                .WithSkill(skill: skill)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);
            return policy;
        }

        [Test]
        public async Task CallSkillTool_WithoutEverReadingTheSkill_StillInvokesTheTool()
        {
            int calls = 0;
            SkillSet skill = new(name: "Crafting", description: "Forge weapons",
                instructions: "1. Call forge_item to craft.", CountingTool(name: "forge_item", () => calls++));

            AgentMemoryPolicy policy = BuildPolicyWithSkill(skill: skill);
            ILlmTool proxy = FindTool(tools: policy.GetToolsForRole(roleId: RoleId), name: "call_skill_tool");
            Assert.IsNotNull(anObject: proxy,
                message: "call_skill_tool must be registered for a role that has skills.");

            // No read_skill anywhere in this test: the deferred half is the INSTRUCTIONS, never the
            // ability to invoke.
            string response = await CallSkillToolAsync(proxy: proxy, toolName: "forge_item");

            Assert.AreEqual(expected: 1, actual: calls,
                message: "a skill tool must be invocable without read_skill ever having been called; " +
                         "response was: " + response);
        }

        [Test]
        public async Task ReadingOneSkill_DoesNotGateAnotherSkillsTools()
        {
            int crafted = 0;
            int fought = 0;
            SkillSet crafting = new(name: "Crafting", description: "Forge weapons", instructions: "Use forge_item.",
                CountingTool(name: "forge_item", () => crafted++));
            SkillSet combat = new(name: "Combat", description: "Fight enemies", instructions: "Use strike.",
                CountingTool(name: "strike", () => fought++));

            AgentConfig config = new AgentBuilder(roleId: RoleId)
                {
                    SuppressBuildWarnings = true
                }
                .WithSkills(crafting, combat)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();
            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);

            IReadOnlyList<ILlmTool> tools = policy.GetToolsForRole(roleId: RoleId);
            ILlmTool readSkill = FindTool(tools: tools, name: "read_skill");
            ILlmTool proxy = FindTool(tools: tools, name: "call_skill_tool");
            Assert.IsNotNull(anObject: readSkill);
            Assert.IsNotNull(anObject: proxy);

            AIFunction readFunction = ((IAIFunctionLlmTool)readSkill).CreateAIFunction();
            await readFunction.InvokeAsync(
                arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                    { [key: "skill_name"] = "Crafting" }),
                cancellationToken: CancellationToken.None);

            await CallSkillToolAsync(proxy: proxy, toolName: "strike");

            Assert.AreEqual(expected: 1, actual: fought,
                message: "reading one skill must not make another skill's tools unreachable");
        }

        [Test]
        public void SkillCatalog_CarriesNamesAndDescriptions_ButNotInstructions()
        {
            SkillSet skill = new(name: "Crafting", description: "Forge weapons and armor",
                instructions: "SECRET_PROCEDURE_BODY: call forge_item then temper_blade.",
                CountingTool(name: "forge_item", () => { }));

            string catalog = SkillSet.BuildCatalog(skills: new[] { skill });

            Assert.That(actual: catalog, expression: Does.Contain(expected: "Crafting"));
            Assert.That(actual: catalog, expression: Does.Contain(expected: "Forge weapons and armor"));
            Assert.That(actual: catalog, expression: Does.Not.Contain(expected: "SECRET_PROCEDURE_BODY"),
                message: "the catalog is the cheap half: instructions must arrive only through read_skill");
        }

        [Test]
        public async Task SkillAddedAfterTheProxyWasBuilt_IsCallableWithoutReadingIt()
        {
            // WHY: this is the authoring path — the model writes a skill for itself mid-session. The
            // proxy was constructed before that skill existed, so a map cached at construction would
            // answer "not found" for a tool the catalog already advertises.
            int calls = 0;
            MutableSkillCatalog catalog = new();
            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: catalog);

            catalog.AddOrReplace(skill: new SkillSet(name: "LateSkill", description: "Authored mid-session",
                instructions: "Use late_tool.", CountingTool(name: "late_tool", () => calls++)));

            string response = await CallSkillToolAsync(proxy: proxy, toolName: "late_tool");

            Assert.AreEqual(expected: 1, actual: calls,
                message: "a skill registered after the proxy was built must still be invocable; " +
                         "response was: " + response);
        }

        [Test]
        public async Task ReplacingARolesTools_KeepsTheSkillMetaToolsReachable()
        {
            // WHY: a host that later calls SetToolsForRole — adding a world tool, swapping a debug
            // tool — rebuilds the role's tool list wholesale. If the skill proxies are not restored
            // with it, every skill the agent was built with silently stops being callable.
            int calls = 0;
            SkillSet skill = new(name: "Crafting", description: "Forge weapons", instructions: "Use forge_item.",
                CountingTool(name: "forge_item", () => calls++));

            AgentMemoryPolicy policy = BuildPolicyWithSkill(skill: skill);
            policy.SetToolsForRole(roleId: RoleId, tools: new ILlmTool[]
            {
                CountingTool(name: "unrelated_world_tool", () => { })
            });

            IReadOnlyList<ILlmTool> tools = policy.GetToolsForRole(roleId: RoleId);
            ILlmTool proxy = FindTool(tools: tools, name: "call_skill_tool");
            Assert.IsNotNull(anObject: proxy,
                message: "call_skill_tool must survive a tool-list replacement, or every skill drops off");
            Assert.IsNotNull(anObject: FindTool(tools: tools, name: "read_skill"),
                message: "read_skill must survive a tool-list replacement");

            string response = await CallSkillToolAsync(proxy: proxy, toolName: "forge_item");
            Assert.AreEqual(expected: 1, actual: calls,
                message: "the skill's tools must still run after the role's tool list was replaced; " +
                         "response was: " + response);
        }

        [Test]
        public async Task ResolvedInvocation_KeepsBindingAndArgumentsAcrossCatalogReplacement()
        {
            string observed = null;
            DelegateLlmTool first = new(name: "capture", description: "capture",
                action: new Action<string>(value => observed = value));
            MutableSkillCatalog catalog = new(initial: new[]
                { new SkillSet(name: "capture-skill", description: "", instructions: "first", first) });
            IResolvedLlmToolCallProvider proxy =
                (IResolvedLlmToolCallProvider)CallSkillToolLlmTool.Create(skills: catalog);
            Dictionary<string, object> arguments = new()
            {
                [key: "tool_name"] = "capture", [key: "arguments_json"] = "{\"value\":\"original\"}"
            };
            Assert.IsTrue(
                condition: proxy.TryResolveInvocation(arguments: arguments,
                    invocation: out ResolvedLlmToolInvocation invocation, error: out string error),
                message: error);
            arguments[key: "arguments_json"] = "{\"value\":\"changed\"}";
            catalog.AddOrReplace(skill: new SkillSet(name: "capture-skill", description: "", instructions: "second",
                new DelegateLlmTool(name: "capture", description: "capture",
                    action: new Action<string>(_ => observed = "wrong binding"))));
            Assert.AreSame(expected: first, actual: invocation.SourceTool);
            await invocation.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: "original", actual: observed);
        }

        [Test]
        public async Task RestrictedLiveProxy_DoesNotGainNewPermissionsOrPermitWidening()
        {
            int allowedCalls = 0;
            int deniedCalls = 0;
            MutableSkillCatalog catalog = new();
            catalog.AddOrReplace(skill: new SkillSet(name: "allowed", description: "", instructions: "",
                CountingTool(name: "safe", () => allowedCalls++)));
            ILlmTool proxy =
                ((ISkillSetMetaLlmTool)CallSkillToolLlmTool.Create(skills: catalog)).RestrictTo(
                    allowedToolNames: new[] { "safe" });
            catalog.AddOrReplace(skill: new SkillSet(name: "added", description: "", instructions: "",
                CountingTool(name: "blocked", () => deniedCalls++)));
            ILlmTool attemptedWidening =
                ((ISkillSetMetaLlmTool)proxy).RestrictTo(allowedToolNames: new[] { "safe", "blocked" });
            await CallSkillToolAsync(proxy: attemptedWidening, toolName: "safe");
            await CallSkillToolAsync(proxy: attemptedWidening, toolName: "blocked");
            Assert.AreEqual(expected: 1, actual: allowedCalls);
            Assert.AreEqual(expected: 0, actual: deniedCalls);
            ILlmTool empty = ((ISkillSetMetaLlmTool)proxy).RestrictTo(allowedToolNames: Array.Empty<string>());
            await CallSkillToolAsync(proxy: empty, toolName: "safe");
            Assert.AreEqual(expected: 1, actual: allowedCalls);
        }

        [Test]
        public async Task ExistingReadersAndCallers_ObserveUpdateAndRemoval()
        {
            int calls = 0;
            MutableSkillCatalog catalog = new();
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: catalog);
            AIFunction reader = ((IAIFunctionLlmTool)ReadSkillLlmTool.Create(skills: catalog)).CreateAIFunction();
            DelegateLlmTool target = CountingTool(name: "live", () => calls++);
            catalog.AddOrReplace(skill: new SkillSet(name: "live-skill", description: "", instructions: "old", target));
            catalog.AddOrReplace(skill: new SkillSet(name: "live-skill", description: "", instructions: "new", target));
            object read = await reader.InvokeAsync(arguments: new AIFunctionArguments(
                arguments: new Dictionary<string, object>
                    { [key: "skill_name"] = "live-skill" }), cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: "new",
                actual: JObject.Parse(json: read.ToString())[propertyName: "instructions"].Value<string>());
            await CallSkillToolAsync(proxy: caller, toolName: "live");
            catalog.Remove(name: "live-skill");
            await CallSkillToolAsync(proxy: caller, toolName: "live");
            Assert.AreEqual(expected: 1, actual: calls);
            object missing = await reader.InvokeAsync(arguments: new AIFunctionArguments(
                arguments: new Dictionary<string, object>
                    { [key: "skill_name"] = "live-skill" }), cancellationToken: CancellationToken.None);
            Assert.IsFalse(condition: JObject.Parse(json: missing.ToString())[propertyName: "success"].Value<bool>());
        }

        [Test]
        public void ConflictingSkillTools_AreRejectedBeforeCatalogPublication()
        {
            SkillSet first = new(name: "first", description: "", instructions: "",
                CountingTool(name: "shared", () => { }));
            SkillSet conflict = new(name: "second", description: "", instructions: "",
                CountingTool(name: "shared", () => { }));
            Assert.Throws<ArgumentException>(() => ReadSkillLlmTool.Create(skills: new[] { first, conflict }));
            Assert.Throws<ArgumentException>(() => CallSkillToolLlmTool.Create(skills: new[] { first, conflict }));
            MutableSkillCatalog catalog = new(initial: new[] { first });
            Assert.Throws<ArgumentException>(() => catalog.AddOrReplace(skill: conflict));
            Assert.IsNull(anObject: catalog.Get(name: "second"));
            Assert.AreSame(expected: first, actual: catalog.Get(name: "first"));
        }

        [Test]
        public void ResolvedInvocation_PreCancelled_DoesNotEnterToolBody()
        {
            int calls = 0;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "cancel", description: "", instructions: "",
                    CountingTool(name: "mutate", () => calls++))
            });
            Assert.IsTrue(condition: ((IResolvedLlmToolCallProvider)caller).TryResolveInvocation(
                arguments: new Dictionary<string, object>
                    { [key: "tool_name"] = "mutate", [key: "arguments_json"] = "{}" },
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);
            // WHY CatchAsync and not ThrowsAsync: ThrowsAsync demands the EXACT type, and a cancelled
            // await legitimately surfaces TaskCanceledException, which derives from
            // OperationCanceledException. This test is about the call being cancelled, not which of
            // the two the runtime happened to pick.
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await invocation.InvokeAsync(cancellationToken: new CancellationToken(canceled: true)));
            Assert.AreEqual(expected: 0, actual: calls);
        }

        private static DelegateLlmTool VerdictTool(Action onCall)
        {
            return new DelegateLlmTool(name: "submit_task_verdict", description: "Verdict",
                action: new Func<string, bool, string, string>((task_id, accepted, reason) =>
                {
                    onCall();
                    return "{\"success\":true}";
                }));
        }

        private static bool TryResolve(ILlmTool caller, string toolName, string json,
            out ResolvedLlmToolInvocation invocation, out string error)
        {
            return ((IResolvedLlmToolCallProvider)caller).TryResolveInvocation(
                arguments: new Dictionary<string, object>
                    { [key: "tool_name"] = toolName, [key: "arguments_json"] = json },
                invocation: out invocation, error: out error);
        }

        /// <summary>
        /// A misnamed required parameter used to reach MEAI and come back as a bare binder message
        /// ("The arguments dictionary is missing a value for the required parameter 'reason'") from
        /// inside the invocation. Now it is rejected before binding with everything a retry needs.
        /// </summary>
        [Test]
        public void MissingRequiredArgument_IsRejectedBeforeBinding_WithExpectedParameters()
        {
            int calls = 0;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "briefing", description: "", instructions: "", VerdictTool(() => calls++))
            });

            Assert.IsFalse(condition: TryResolve(caller: caller, toolName: "submit_task_verdict",
                json: "{\"task_id\":\"t1\",\"accepted\":true,\"comment\":\"ok\"}",
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error));

            Assert.IsNull(anObject: invocation);
            Assert.AreEqual(expected: 0, actual: calls);
            StringAssert.Contains(expected: "'submit_task_verdict' is missing required argument(s): reason",
                actual: error);
            StringAssert.Contains(expected: "Unknown argument(s) ignored: comment", actual: error);
            StringAssert.Contains(expected: "task_id (string, required)", actual: error);
            StringAssert.Contains(expected: "accepted (boolean, required)", actual: error);
            StringAssert.Contains(expected: "reason (string, required)", actual: error);
            StringAssert.Contains(expected: "NOT executed", actual: error);
        }

        [Test]
        public async Task MissingRequiredArgument_ThroughProxyFunction_ReturnsActionableFailure()
        {
            int calls = 0;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "briefing", description: "", instructions: "", VerdictTool(() => calls++))
            });
            AIFunction function = ((IAIFunctionLlmTool)caller).CreateAIFunction();

            object result = await function.InvokeAsync(arguments: new AIFunctionArguments(
                arguments: new Dictionary<string, object>
                {
                    [key: "tool_name"] = "submit_task_verdict",
                    [key: "arguments_json"] = "{\"task_id\":\"t1\",\"accepted\":true}"
                }), cancellationToken: CancellationToken.None);

            JObject parsed = JObject.Parse(json: result.ToString());
            Assert.IsFalse(condition: parsed[propertyName: "success"].Value<bool>());
            StringAssert.Contains(expected: "missing required argument(s): reason",
                actual: parsed[propertyName: "error"].Value<string>());
            Assert.AreEqual(expected: 0, actual: calls);
        }

        /// <summary>An empty string is a value: tools give "" a meaning, so it must not count as missing.</summary>
        [Test]
        public async Task EmptyStringRequiredArgument_IsNotMissing()
        {
            int calls = 0;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "briefing", description: "", instructions: "", VerdictTool(() => calls++))
            });

            Assert.IsTrue(condition: TryResolve(caller: caller, toolName: "submit_task_verdict",
                json: "{\"task_id\":\"\",\"accepted\":false,\"reason\":\"\"}",
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);
            await invocation.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: 1, actual: calls);
        }

        [Test]
        public async Task OptionalParameterWithDefault_MayBeOmitted()
        {
            string seen = null;

            string Handler(string task_id, string reason = "")
            {
                seen = task_id + "|" + reason;
                return "{\"success\":true}";
            }

            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "defaults", description: "", instructions: "",
                    new DelegateLlmTool(name: "with_default", description: "Optional",
                        action: new Func<string, string, string>(Handler)))
            });

            Assert.IsTrue(condition: TryResolve(caller: caller, toolName: "with_default", json: "{\"task_id\":\"t1\"}",
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);
            await invocation.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: "t1|", actual: seen);
        }

        [Test]
        public void DescribeMissingRequiredArguments_UnreadableSchema_DoesNotBlock()
        {
            Assert.IsNull(anObject: SkillSetToolResolver.DescribeMissingRequiredArguments(toolName: "t",
                parametersSchema: "not json", arguments: new JObject()));
            Assert.IsNull(anObject: SkillSetToolResolver.DescribeMissingRequiredArguments(toolName: "t",
                parametersSchema: "{}", arguments: new JObject()));
            Assert.IsNull(anObject: SkillSetToolResolver.DescribeMissingRequiredArguments(toolName: "t",
                parametersSchema: null, arguments: null));
        }

        [TestCase(arg: "[]")]
        [TestCase(arg: "null")]
        [TestCase(arg: "broken")]
        public void MalformedProxyArguments_AreRejectedBeforeBinding(string json)
        {
            int calls = 0;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "parse", description: "", instructions: "",
                    CountingTool(name: "mutate", () => calls++))
            });
            Assert.IsFalse(condition: ((IResolvedLlmToolCallProvider)caller).TryResolveInvocation(
                arguments: new Dictionary<string, object>
                    { [key: "tool_name"] = "mutate", [key: "arguments_json"] = json },
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error));
            Assert.IsNull(anObject: invocation);
            Assert.IsNotEmpty(aString: error);
            Assert.AreEqual(expected: 0, actual: calls);
        }

        /// <summary>
        /// A value of the wrong type ("yes" for a bool) used to pass the key-presence check and fail
        /// INSIDE MEAI's binder, exactly like a missing key did before 7.44.2. Now the same structural
        /// preflight as the direct path runs against the target's own binder, before the body.
        /// </summary>
        [Test]
        public void TypeMismatchedArgument_IsRejectedBeforeBinding_WithExpectedParameters()
        {
            int calls = 0;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "briefing", description: "", instructions: "", VerdictTool(() => calls++))
            });

            Assert.IsFalse(condition: TryResolve(caller: caller, toolName: "submit_task_verdict",
                json: "{\"task_id\":\"t1\",\"accepted\":\"yes\",\"reason\":\"fine\"}",
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error));

            Assert.IsNull(anObject: invocation);
            Assert.AreEqual(expected: 0, actual: calls);
            StringAssert.Contains(
                expected: "Argument 'accepted' does not match the expected type for tool 'submit_task_verdict'",
                actual: error);
            StringAssert.Contains(
                expected:
                "Expected parameters: task_id (string, required), accepted (boolean, required), reason (string, required)",
                actual: error);
            StringAssert.Contains(expected: "NOT executed", actual: error);
            StringAssert.Contains(expected: "Retry call_skill_tool with tool_name=\"submit_task_verdict\"",
                actual: error);
        }

        [Test]
        public async Task TypeMismatchedArgument_ThroughProxyFunction_ReturnsActionableFailure()
        {
            int calls = 0;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "briefing", description: "", instructions: "", VerdictTool(() => calls++))
            });
            AIFunction function = ((IAIFunctionLlmTool)caller).CreateAIFunction();

            object result = await function.InvokeAsync(arguments: new AIFunctionArguments(
                arguments: new Dictionary<string, object>
                {
                    [key: "tool_name"] = "submit_task_verdict",
                    [key: "arguments_json"] = "{\"task_id\":\"t1\",\"accepted\":\"yes\",\"reason\":\"fine\"}"
                }), cancellationToken: CancellationToken.None);

            JObject parsed = JObject.Parse(json: result.ToString());
            Assert.IsFalse(condition: parsed[propertyName: "success"].Value<bool>());
            StringAssert.Contains(expected: "Argument 'accepted' does not match the expected type",
                actual: parsed[propertyName: "error"].Value<string>());
            StringAssert.Contains(expected: "NOT executed", actual: parsed[propertyName: "error"].Value<string>());
            Assert.AreEqual(expected: 0, actual: calls);
        }

        /// <summary>The preflight must never be stricter than MEAI: a bare enum name binds through the string-value route.</summary>
        [Test]
        public async Task EnumNameArgument_StillBindsThroughProxy()
        {
            DayOfWeek? seen = null;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "calendar", description: "", instructions: "", new DelegateLlmTool(name: "set_day",
                    description: "Set the day",
                    action: new Func<DayOfWeek, string>(day =>
                    {
                        seen = day;
                        return "{\"success\":true}";
                    })))
            });

            Assert.IsTrue(condition: TryResolve(caller: caller, toolName: "set_day", json: "{\"day\":\"Friday\"}",
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);
            await invocation.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.AreEqual(expected: DayOfWeek.Friday, actual: seen);
        }

        /// <summary>
        /// An object argument reaches the binder as compact JSON text (the normalizer's rule) whether the
        /// model sent it as a nested object or as a JSON string; both bind as JSON content.
        /// </summary>
        [TestCase(arg: "{\"counts\":{\"apples\":3}}")]
        [TestCase(arg: "{\"counts\":\"{\\\"apples\\\":3}\"}")]
        public async Task JsonObjectArgument_StillBindsThroughProxy(string argumentsJson)
        {
            Dictionary<string, int> seen = null;
            ILlmTool caller = CallSkillToolLlmTool.Create(skills: new[]
            {
                new SkillSet(name: "inventory", description: "", instructions: "", new DelegateLlmTool(
                    name: "set_counts", description: "Set counts",
                    action: new Func<Dictionary<string, int>, string>(counts =>
                    {
                        seen = counts;
                        return "{\"success\":true}";
                    })))
            });

            Assert.IsTrue(condition: TryResolve(caller: caller, toolName: "set_counts", json: argumentsJson,
                invocation: out ResolvedLlmToolInvocation invocation, error: out string error), message: error);
            await invocation.InvokeAsync(cancellationToken: CancellationToken.None);
            Assert.IsNotNull(anObject: seen);
            Assert.AreEqual(expected: 3, actual: seen[key: "apples"]);
        }

        /// <summary>
        /// The descriptor carries its schema parsed once; the proxy checks against that, not against the
        /// schema string re-parsed on every call, and both readings say the same thing.
        /// </summary>
        [Test]
        public void Descriptor_CarriesParsedSchema_AndDescribesMissingArgumentsFromIt()
        {
            SkillToolDescriptor descriptor = SkillSetToolResolver.BuildDescriptors(
                skill: new SkillSet(name: "briefing", description: "", instructions: "", VerdictTool(() => { })))[
                index: 0];

            Assert.IsNotNull(anObject: descriptor.Schema);
            Assert.AreSame(expected: descriptor.Schema, actual: descriptor.Schema);
            CollectionAssert.AreEqual(expected: new[] { "task_id", "accepted", "reason" },
                actual: descriptor.Schema.Required);
            CollectionAssert.AreEqual(expected: new[] { "task_id", "accepted", "reason" },
                actual: descriptor.Schema.PropertyNames);
            Assert.IsNotNull(anObject: descriptor.PreflightFunction,
                message: "a delegate tool binds through its own MEAI function");

            JObject arguments = JObject.Parse(json: "{\"task_id\":\"t1\",\"accepted\":true,\"comment\":\"ok\"}");
            Assert.AreEqual(
                expected: SkillSetToolResolver.DescribeMissingRequiredArguments(toolName: "submit_task_verdict",
                    parametersSchema: descriptor.ParametersSchema, arguments: arguments),
                actual: SkillSetToolResolver.DescribeMissingRequiredArguments(descriptor: descriptor,
                    arguments: arguments));
        }
    }
}
