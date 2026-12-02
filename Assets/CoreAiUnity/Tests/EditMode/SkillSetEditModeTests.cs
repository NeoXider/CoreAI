using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.AgentMemory;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode tests for <see cref="SkillSet"/> — self-service skill pattern.
    /// Validates construction, catalog generation, read_skill meta-tool, and AgentBuilder integration.
    /// </summary>
    public sealed class SkillSetEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches: a test here waits on a Task from the calling thread
        /// (Assert.ThrowsAsync/CatchAsync does exactly that). Under Unity's SynchronizationContext the
        /// awaited continuation is posted back to the very thread the wait is holding, and the whole
        /// EditMode run hangs at this fixture with no results file - not a failure, silence.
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

        // ── Helpers ───────────────────────────────────────────────────────────

        private static DelegateLlmTool MakeTool(string name)
        {
            return new DelegateLlmTool(name: name, description: $"Test tool: {name}", action: new Action(() => { }));
        }

        private static async Task<string> InvokeReadSkillAsync(ILlmTool tool, string skillName)
        {
            AIFunction function = ((IAIFunctionLlmTool)tool).CreateAIFunction();
            object result = await function.InvokeAsync(
                arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                {
                    [key: "skill_name"] = skillName
                }),
                cancellationToken: CancellationToken.None);
            return result?.ToString();
        }

        private static async Task<string> InvokeCallSkillToolAsync(ILlmTool tool, string toolName, string argumentsJson)
        {
            AIFunction function = ((IAIFunctionLlmTool)tool).CreateAIFunction();
            object result = await function.InvokeAsync(
                arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                {
                    [key: "tool_name"] = toolName,
                    [key: "arguments_json"] = argumentsJson
                }),
                cancellationToken: CancellationToken.None);
            return result?.ToString();
        }

        private static SkillSet MakeCraftingSkill()
        {
            return new SkillSet(name: "Crafting",
                description: "Forge weapons and armor from raw materials",
                instructions: "1. Call get_recipes to list recipes.\n2. Call craft_item to craft.",
                MakeTool(name: "get_recipes"), MakeTool(name: "craft_item"));
        }

        private static SkillSet MakeCombatSkill()
        {
            return new SkillSet(name: "Combat",
                description: "Fight enemies and manage encounters",
                instructions: "Call get_enemy_stats before attacking. Use calculate_damage for hits.",
                MakeTool(name: "get_enemy_stats"), MakeTool(name: "calculate_damage"));
        }

        private static SkillSet MakeLoreSkill()
        {
            return new SkillSet(name: "Lore",
                description: "World knowledge and history",
                instructions: "Call search_codex to find lore entries.",
                MakeTool(name: "search_codex"));
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Construction
        // ══════════════════════════════════════════════════════════════════════

        [Test]
        public void Constructor_WithAllParams_SetsProperties()
        {
            SkillSet skill = MakeCraftingSkill();
            Assert.AreEqual(expected: "Crafting", actual: skill.Name);
            Assert.AreEqual(expected: "Forge weapons and armor from raw materials", actual: skill.Description);
            Assert.That(actual: skill.Instructions, expression: Does.Contain(expected: "get_recipes"));
            Assert.AreEqual(expected: 2, actual: skill.Tools.Count);
            Assert.AreEqual(expected: 2, actual: skill.ToolNames.Length);
            Assert.AreEqual(expected: "get_recipes", actual: skill.ToolNames[0]);
            Assert.AreEqual(expected: "craft_item", actual: skill.ToolNames[1]);
        }

        [Test]
        public void Constructor_WithoutInstructions_SetsEmptyInstructions()
        {
            SkillSet skill = new(name: "Simple", description: "A simple skill", MakeTool(name: "tool1"));
            Assert.AreEqual(expected: "Simple", actual: skill.Name);
            Assert.AreEqual(expected: "A simple skill", actual: skill.Description);
            Assert.AreEqual(expected: "", actual: skill.Instructions);
        }

        [Test]
        public void Constructor_AIFunctionsToolNames_UsesCallableFunctionNames()
        {
            SkillSet skill = new(name: "Scene", description: "Scene access", instructions: "instructions",
                new MultiFunctionSkillTool());

            CollectionAssert.AreEqual(expected: new[] { "find_objects", "get_hierarchy" }, actual: skill.ToolNames);
        }

        [Test]
        public void Constructor_NullDescription_UsesNameAsDescription()
        {
            SkillSet skill = new(name: "MySkill", description: null, instructions: "instructions", MakeTool(name: "t"));
            Assert.AreEqual(expected: "MySkill", actual: skill.Description);
        }

        [Test]
        public void Constructor_NullName_Throws()
        {
            Assert.Throws<ArgumentNullException>(() =>
                new SkillSet(name: null, description: "desc", instructions: "inst", MakeTool(name: "t")));
        }

        [Test]
        public void Constructor_NoTools_CreatesInstructionOnlySkill()
        {
            SkillSet skill = new(name: "Empty", description: "desc", instructions: "inst");
            Assert.AreEqual(expected: "Empty", actual: skill.Name);
            Assert.AreEqual(expected: "desc", actual: skill.Description);
            Assert.AreEqual(expected: "inst", actual: skill.Instructions);
            Assert.AreEqual(expected: 0, actual: skill.Tools.Count);
            Assert.AreEqual(expected: 0, actual: skill.ToolNames.Length);
        }

        [Test]
        public void Constructor_NullToolsFiltered()
        {
            SkillSet skill = new(name: "Test", description: "desc", instructions: "inst", MakeTool(name: "a"), null,
                MakeTool(name: "b"));
            Assert.AreEqual(expected: 2, actual: skill.Tools.Count);
            Assert.AreEqual(expected: 2, actual: skill.ToolNames.Length);
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Catalog
        // ══════════════════════════════════════════════════════════════════════

        [Test]
        public void BuildCatalog_MultipleSkills_ContainsNamesAndDescriptions()
        {
            SkillSet crafting = MakeCraftingSkill();
            SkillSet combat = MakeCombatSkill();

            string catalog = SkillSet.BuildCatalog(skills: new List<SkillSet> { crafting, combat });

            Assert.That(actual: catalog, expression: Does.Contain(expected: "Available Skills"));
            Assert.That(actual: catalog, expression: Does.Contain(expected: "read_skill"));
            Assert.That(actual: catalog, expression: Does.Contain(expected: "call_skill_tool"));
            Assert.That(actual: catalog, expression: Does.Contain(expected: "**Crafting**"));
            Assert.That(actual: catalog, expression: Does.Contain(expected: "Forge weapons and armor"));
            Assert.That(actual: catalog, expression: Does.Contain(expected: "**Combat**"));
            Assert.That(actual: catalog, expression: Does.Contain(expected: "Fight enemies"));

            // Individual tool names should NOT be in catalog (discovered via read_skill)
            Assert.That(actual: catalog, expression: Does.Not.Contain(expected: "get_recipes"));
            Assert.That(actual: catalog, expression: Does.Not.Contain(expected: "get_enemy_stats"));
        }

        [Test]
        public void BuildCatalog_Empty_ReturnsEmpty()
        {
            Assert.AreEqual(expected: "", actual: SkillSet.BuildCatalog(skills: new List<SkillSet>()));
            Assert.AreEqual(expected: "", actual: SkillSet.BuildCatalog(skills: null));
        }

        [Test]
        public void BuildCatalog_DoesNotContainFullInstructions()
        {
            SkillSet crafting = MakeCraftingSkill();
            string catalog = SkillSet.BuildCatalog(skills: new List<SkillSet> { crafting });

            // Catalog should have name + description but NOT full instructions
            Assert.That(actual: catalog, expression: Does.Contain(expected: "Crafting"));
            Assert.That(actual: catalog, expression: Does.Not.Contain(expected: "Call get_recipes to list recipes"));
        }

        // ══════════════════════════════════════════════════════════════════════
        //  MergeToolNames
        // ══════════════════════════════════════════════════════════════════════

        [Test]
        public void MergeToolNames_MultipleSkills_MergesWithoutDuplicates()
        {
            SkillSet a = MakeCraftingSkill();
            SkillSet b = MakeCombatSkill();

            string[] merged = SkillSet.MergeToolNames(a, b);
            Assert.AreEqual(expected: 4, actual: merged.Length);
            Assert.Contains(expected: "get_recipes", actual: merged);
            Assert.Contains(expected: "craft_item", actual: merged);
            Assert.Contains(expected: "get_enemy_stats", actual: merged);
            Assert.Contains(expected: "calculate_damage", actual: merged);
        }

        [Test]
        public void MergeToolNames_Empty_ReturnsEmpty()
        {
            Assert.AreEqual(expected: 0, actual: SkillSet.MergeToolNames().Length);
            Assert.AreEqual(expected: 0, actual: SkillSet.MergeToolNames(skills: null).Length);
        }

        // ══════════════════════════════════════════════════════════════════════
        //  ReadSkillLlmTool
        // ══════════════════════════════════════════════════════════════════════

        [Test]
        public void ReadSkillTool_Create_ReturnsInvocableMetaTool()
        {
            List<SkillSet> skills = new() { MakeCraftingSkill(), MakeCombatSkill() };
            ILlmTool tool = ReadSkillLlmTool.Create(skills: skills);

            Assert.AreEqual(expected: "read_skill", actual: tool.Name);
            Assert.IsTrue(condition: tool.AllowDuplicates);
            Assert.IsInstanceOf<IAIFunctionLlmTool>(actual: tool);
        }

        [Test]
        public async Task ReadSkillTool_Execute_KnownSkill_ReturnsInstructions()
        {
            SkillSet crafting = MakeCraftingSkill();
            ILlmTool tool = ReadSkillLlmTool.Create(skills: new List<SkillSet> { crafting });

            string json = await InvokeReadSkillAsync(tool: tool, skillName: "Crafting");

            Assert.That(actual: json, expression: Does.Contain(expected: "Crafting"));
            Assert.That(actual: json, expression: Does.Contain(expected: "get_recipes"));
            Assert.That(actual: json, expression: Does.Contain(expected: "instructions"));
            Assert.That(actual: json, expression: Does.Contain(expected: "call_skill_tool"),
                message: "Should contain usage hint for call_skill_tool proxy.");
            Assert.That(actual: json, expression: Does.Contain(expected: "tool_name"),
                message: "Should contain tool_name field in schema.");
        }

        [Test]
        public async Task ReadSkillTool_Execute_AIFunctionsTool_ListsCallableFunctionNames()
        {
            SkillSet skill = new(name: "Scene", description: "Scene access", instructions: "Use scene tools.",
                new MultiFunctionSkillTool());
            ILlmTool tool = ReadSkillLlmTool.Create(skills: new List<SkillSet> { skill });

            string json = await InvokeReadSkillAsync(tool: tool, skillName: "Scene");

            Assert.That(actual: json, expression: Does.Contain(expected: "find_objects"));
            Assert.That(actual: json, expression: Does.Contain(expected: "get_hierarchy"));
            Assert.That(actual: json, expression: Does.Not.Contain(expected: "\"tool_name\":\"scene_tool\""),
                message: "read_skill must expose callable function names, not only the multi-tool container name.");
            Assert.That(actual: json, expression: Does.Contain(expected: "parameters_schema"));
        }

        [Test]
        public async Task ReadSkillTool_Execute_UnknownSkill_ReturnsError()
        {
            ILlmTool tool = ReadSkillLlmTool.Create(skills: new List<SkillSet> { MakeCraftingSkill() });
            string json = await InvokeReadSkillAsync(tool: tool, skillName: "NonExistent");

            Assert.That(actual: json, expression: Does.Contain(expected: "error"));
            Assert.That(actual: json, expression: Does.Contain(expected: "not found"));
            Assert.IsFalse(condition: JObject.Parse(json: json).Value<bool>(key: "success"));
        }

        [Test]
        public async Task ReadSkillTool_Execute_CaseInsensitive()
        {
            ILlmTool tool = ReadSkillLlmTool.Create(skills: new List<SkillSet> { MakeCraftingSkill() });
            string json = await InvokeReadSkillAsync(tool: tool, skillName: "crafting"); // lowercase

            Assert.That(actual: json, expression: Does.Contain(expected: "Crafting"));
            Assert.That(actual: json, expression: Does.Contain(expected: "instructions"));
        }

        [Test]
        public async Task ReadSkillTool_Execute_EmptyName_ReturnsError()
        {
            ILlmTool tool = ReadSkillLlmTool.Create(skills: new List<SkillSet> { MakeCraftingSkill() });
            string json = await InvokeReadSkillAsync(tool: tool, skillName: "");

            Assert.That(actual: json, expression: Does.Contain(expected: "error"));
            Assert.IsFalse(condition: JObject.Parse(json: json).Value<bool>(key: "success"));
        }

        // ══════════════════════════════════════════════════════════════════════
        //  CallSkillToolLlmTool (proxy)
        // ══════════════════════════════════════════════════════════════════════

        [Test]
        public void CallSkillTool_Create_ReturnsInvocableMetaTool()
        {
            List<SkillSet> skills = new() { MakeCraftingSkill() };
            ILlmTool tool = CallSkillToolLlmTool.Create(skills: skills);

            Assert.AreEqual(expected: "call_skill_tool", actual: tool.Name);
            // call_skill_tool dispatches to arbitrary skill tools whose effects the policy cannot
            // classify, so it participates in duplicate tracking (cross-turn echo suppression).
            Assert.IsFalse(condition: tool.AllowDuplicates);
            Assert.IsInstanceOf<IAIFunctionLlmTool>(actual: tool);
        }

        [Test]
        public async Task CallSkillTool_Execute_UnknownTool_ReturnsError()
        {
            ILlmTool tool = CallSkillToolLlmTool.Create(skills: new List<SkillSet> { MakeCraftingSkill() });
            string json = await InvokeCallSkillToolAsync(tool: tool, toolName: "nonexistent", argumentsJson: "{}");

            Assert.That(actual: JObject.Parse(json: json).Value<string>(key: "error"),
                expression: Is.Not.Null.And.Not.Empty);
            Assert.IsFalse(condition: JObject.Parse(json: json).Value<bool>(key: "success"));
        }

        [Test]
        public async Task CallSkillTool_Execute_KnownTool_Invokes()
        {
            bool called = false;
            DelegateLlmTool inner = new(name: "test_tool", description: "A test",
                action: new Func<string, object>(x =>
                {
                    called = true;
                    return new { echo = x };
                }));
            SkillSet skill = new(name: "TestSkill", description: "Test", instructions: "instructions", inner);

            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new List<SkillSet> { skill });
            string json = await InvokeCallSkillToolAsync(tool: proxy, toolName: "test_tool",
                argumentsJson: "{\"x\": \"hello\"}");

            Assert.IsTrue(condition: called, message: "Inner tool should have been called.");
            Assert.That(actual: json, expression: Does.Contain(expected: "hello"));
        }

        [Test]
        public async Task CallSkillTool_Execute_DelegateAction_ReturnsExplicitSuccess()
        {
            bool called = false;
            DelegateLlmTool inner = new(name: "mark_done", description: "Marks the action done",
                action: new Action(() => called = true));
            SkillSet skill = new(name: "Actions", description: "Action tools",
                instructions: "Use mark_done when ready.", inner);

            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new List<SkillSet> { skill });
            string json = await InvokeCallSkillToolAsync(tool: proxy, toolName: "mark_done", argumentsJson: "{}");

            Assert.IsTrue(condition: called, message: "Action tool should have been called.");
            Assert.IsTrue(condition: JObject.Parse(json: json).Value<bool>(key: "success"),
                message: "Void/empty action results must still produce an explicit model-visible success result.");
        }

        [Test]
        public async Task CallSkillTool_Execute_JsonInvocableTool_InvokesWithoutFunctionBinding()
        {
            JsonInvocableSkillTool inner = new();
            SkillSet skill = new(name: "JsonActions", description: "JSON action tools",
                instructions: "Use json_action with payload.", inner);

            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new List<SkillSet> { skill });
            string json = await InvokeCallSkillToolAsync(tool: proxy, toolName: "json_action",
                argumentsJson: "{\"value\":\"payload\"}");

            Assert.IsTrue(condition: inner.Called,
                message: "IJsonInvocableLlmTool should be invoked directly by the skill proxy.");
            Assert.That(actual: json, expression: Does.Contain(expected: "payload"));
        }

        [Test]
        public async Task CallSkillTool_Execute_AIFunctionTool_Invokes()
        {
            ExplicitFunctionSkillTool inner = new(name: "explicit_tool");
            SkillSet skill = new(name: "TestSkill", description: "Test", instructions: "instructions", inner);

            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new List<SkillSet> { skill });
            string json = await InvokeCallSkillToolAsync(tool: proxy, toolName: "explicit_tool",
                argumentsJson: "{\"value\":\"hello\"}");

            Assert.IsTrue(condition: inner.Called, message: "Explicit IAIFunctionLlmTool should have been called.");
            Assert.That(actual: json, expression: Does.Contain(expected: "hello"));
        }

        [Test]
        public async Task CallSkillTool_Execute_AIFunctionsTool_InvokesFunctionName()
        {
            MultiFunctionSkillTool inner = new();
            SkillSet skill = new(name: "Scene", description: "Scene access", instructions: "instructions", inner);

            ILlmTool proxy = CallSkillToolLlmTool.Create(skills: new List<SkillSet> { skill });
            string json = await InvokeCallSkillToolAsync(tool: proxy, toolName: "find_objects",
                argumentsJson: "{\"query\":\"Player\"}");

            Assert.IsTrue(condition: inner.FindObjectsCalled,
                message: "IAIFunctionsLlmTool function should have been called by function name.");
            Assert.That(actual: json, expression: Does.Contain(expected: "Player"));
        }

        [Test]
        public async Task CallSkillTool_Execute_TopLevelToolName_InvokesItInstead()
        {
            // A skill teaches the model to reach ITS tools through call_skill_tool, and the model
            // generalises to the agent's top-level tools. Refusing that call costs a real action: the
            // refusal is an ordinary tool result, so the model apologises in prose and the user sees
            // nothing happen. Downstream this read as "the model rarely spawns a quiz".
            bool called = false;
            DelegateLlmTool topLevel = new(name: "spawn_quiz", description: "Shows a quiz card",
                action: new Func<string, object>(question =>
                {
                    called = true;
                    return new { shown = question };
                }));

            ILlmTool proxy = CallSkillToolLlmTool.Create(
                skills: new List<SkillSet> { MakeCraftingSkill() },
                () => new List<ILlmTool> { topLevel });

            string json = await InvokeCallSkillToolAsync(tool: proxy, toolName: "spawn_quiz",
                argumentsJson: "{\"question\":\"2+2?\"}");

            Assert.IsTrue(condition: called,
                message: "A wrapped top-level tool must run, not come back as 'not found'.");
            Assert.That(actual: json, expression: Does.Contain(expected: "2+2?"));
        }

        [Test]
        public async Task CallSkillTool_Execute_UnknownTool_StillFailsWhenNoTopLevelMatch()
        {
            DelegateLlmTool topLevel = new(name: "spawn_quiz", description: "Shows a quiz card",
                action: new Action(() => { }));

            ILlmTool proxy = CallSkillToolLlmTool.Create(
                skills: new List<SkillSet> { MakeCraftingSkill() },
                () => new List<ILlmTool> { topLevel });

            string json = await InvokeCallSkillToolAsync(tool: proxy, toolName: "no_such_tool", argumentsJson: "{}");

            Assert.IsFalse(condition: JObject.Parse(json: json).Value<bool>(key: "success"),
                message: "The fallback must widen the lookup, not accept any name.");
            Assert.That(actual: JObject.Parse(json: json).Value<string>(key: "error"),
                expression: Is.Not.Null.And.Not.Empty);
        }

        [Test]
        public async Task CallSkillTool_Execute_TopLevelTool_SurvivesRestrictToWhenAllowed()
        {
            // Pairs with the test below, and neither is enough alone: a RestrictTo that silently
            // dropped the provider would leave the "blocked" test green for the WRONG reason — the
            // tool would be unreachable rather than forbidden. Only the allowed direction can tell
            // "the allowlist said no" apart from "the fallback was lost in the copy".
            bool called = false;
            DelegateLlmTool topLevel = new(name: "spawn_quiz", description: "Shows a quiz card",
                action: new Action(() => called = true));

            ILlmTool proxy = CallSkillToolLlmTool.Create(
                skills: new List<SkillSet> { MakeCraftingSkill() },
                () => new List<ILlmTool> { topLevel });
            ILlmTool restricted =
                ((ISkillSetMetaLlmTool)proxy).RestrictTo(allowedToolNames: new[] { "craft_item", "spawn_quiz" });

            string json = await InvokeCallSkillToolAsync(tool: restricted, toolName: "spawn_quiz", argumentsJson: "{}");

            Assert.IsTrue(condition: called,
                message: "RestrictTo must carry the top-level fallback into the restricted copy.");
            Assert.IsTrue(condition: JObject.Parse(json: json).Value<bool>(key: "success"));
        }

        [Test]
        public async Task CallSkillTool_Execute_TopLevelTool_StaysBlockedByTheSessionAllowlist()
        {
            // Wrapping a name must not become a way around the per-turn allowlist: what the turn may
            // not call directly it may not call through the wrapper either.
            bool called = false;
            DelegateLlmTool topLevel = new(name: "spawn_quiz", description: "Shows a quiz card",
                action: new Action(() => called = true));

            ILlmTool proxy = CallSkillToolLlmTool.Create(
                skills: new List<SkillSet> { MakeCraftingSkill() },
                () => new List<ILlmTool> { topLevel });
            ILlmTool restricted = ((ISkillSetMetaLlmTool)proxy).RestrictTo(allowedToolNames: new[] { "craft_item" });

            string json = await InvokeCallSkillToolAsync(tool: restricted, toolName: "spawn_quiz", argumentsJson: "{}");

            Assert.IsFalse(condition: called,
                message: "A tool outside the allowlist must not run through the wrapper.");
            Assert.That(actual: JObject.Parse(json: json).Value<bool?>(key: "success"), expression: Is.False);
        }

        [Test]
        public async Task CallSkillTool_Execute_OwnName_DoesNotRecurse()
        {
            // The provider reports the role's whole tool list, and that list contains this proxy.
            ILlmTool proxy = null;
            proxy = CallSkillToolLlmTool.Create(
                skills: new List<SkillSet> { MakeCraftingSkill() },
                () => new List<ILlmTool> { proxy });

            string json = await InvokeCallSkillToolAsync(tool: proxy, toolName: "call_skill_tool", argumentsJson: "{}");

            Assert.IsFalse(condition: JObject.Parse(json: json).Value<bool>(key: "success"),
                message: "Dispatching the wrapper into itself would recurse until the stack gives out.");
        }

        // ══════════════════════════════════════════════════════════════════════
        //  AgentBuilder integration
        // ══════════════════════════════════════════════════════════════════════

        [Test]
        public void AgentBuilder_WithSkill_SkillToolsNotInConfigTools()
        {
            SkillSet crafting = MakeCraftingSkill();
            SkillSet combat = MakeCombatSkill();

            AgentConfig config = new AgentBuilder(roleId: "test_agent")
                {
                    SuppressBuildWarnings = true
                }
                .WithSkill(skill: crafting)
                .WithSkill(skill: combat)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            // Skill tools are NOT in the main tool list — they go through call_skill_tool proxy
            Assert.AreEqual(expected: 0, actual: config.Tools.Count);
            Assert.IsNotNull(anObject: config.Skills);
            Assert.AreEqual(expected: 2, actual: config.Skills.Count);
        }

        [Test]
        public void AgentBuilder_WithOnlySkills_DoesNotWarnNoToolsForToolMode()
        {
            SkillSet crafting = MakeCraftingSkill();
            AgentBuilder builder = new AgentBuilder(roleId: "skill_only_agent")
                {
                    SuppressBuildWarnings = true
                }
                .WithSkill(skill: crafting)
                .WithMode(mode: AgentMode.ToolsAndChat);

            IReadOnlyList<AgentBuilderIssue> issues = builder.ValidateOnBuild();

            Assert.IsFalse(condition: issues.Any(i => i.Code == AgentBuilderIssueCode.NoToolsForToolMode),
                message:
                "Skill-only agents receive read_skill/call_skill_tool during ApplyToPolicy and must not warn as tool-less.");
        }

        [Test]
        public void AgentBuilder_WithSkills_Convenience()
        {
            SkillSet a = MakeCraftingSkill();
            SkillSet b = MakeCombatSkill();

            AgentConfig config = new AgentBuilder(roleId: "test_multi")
                {
                    SuppressBuildWarnings = true
                }
                .WithSkills(a, b)
                .Build();

            Assert.AreEqual(expected: 0, actual: config.Tools.Count); // skill tools routed via proxy
            Assert.AreEqual(expected: 2, actual: config.Skills.Count);
        }

        [Test]
        public void ApplyToPolicy_WithSkills_RegistersBothMetaTools()
        {
            SkillSet crafting = MakeCraftingSkill();
            AgentConfig config = new AgentBuilder(roleId: "test_policy")
                {
                    SuppressBuildWarnings = true
                }
                .WithSkill(skill: crafting)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .Build();

            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);

            // Policy should have ONLY read_skill + call_skill_tool (not individual skill tools)
            IReadOnlyList<ILlmTool> tools = policy.GetToolsForRole(roleId: "test_policy");
            Assert.IsNotNull(anObject: tools);

            bool hasReadSkill = false;
            bool hasCallSkillTool = false;
            foreach (ILlmTool tool in tools)
            {
                if (tool.Name == "read_skill") hasReadSkill = true;

                if (tool.Name == "call_skill_tool") hasCallSkillTool = true;
            }

            Assert.IsTrue(condition: hasReadSkill, message: "read_skill meta-tool should be registered.");
            Assert.IsTrue(condition: hasCallSkillTool, message: "call_skill_tool proxy should be registered.");

            // Individual skill tools (get_recipes, craft_item) should NOT be in the policy tool list
            foreach (ILlmTool tool in tools)
            {
                Assert.AreNotEqual(expected: "get_recipes", actual: tool.Name,
                    message: "Skill tools should NOT be registered directly.");
                Assert.AreNotEqual(expected: "craft_item", actual: tool.Name,
                    message: "Skill tools should NOT be registered directly.");
            }
        }

        [Test]
        public void ApplyToPolicy_WithSkills_AddsCatalogToStableSystemPrompt()
        {
            SkillSet crafting = MakeCraftingSkill();
            SkillSet combat = MakeCombatSkill();
            AgentConfig config = new AgentBuilder(roleId: "test_catalog")
                {
                    SuppressBuildWarnings = true
                }
                .WithSkill(skill: crafting)
                .WithSkill(skill: combat)
                .Build();

            AgentMemoryPolicy policy = new();
            config.ApplyToPolicy(policy: policy);

            // Skill catalog is static per agent build, so it belongs in the stable prompt prefix.
            Assert.IsTrue(
                condition: policy.TryGetAdditionalSystemPrompt(roleId: "test_catalog", prompt: out string context),
                message: "Additional system prompt should include the skill catalog.");

            Assert.That(actual: context, expression: Does.Contain(expected: "Available Skills"));
            Assert.That(actual: context, expression: Does.Contain(expected: "Crafting"));
            Assert.That(actual: context, expression: Does.Contain(expected: "Combat"));
            Assert.That(actual: context, expression: Does.Contain(expected: "read_skill"));
            Assert.That(actual: context, expression: Does.Contain(expected: "call_skill_tool"));
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Factory methods
        // ══════════════════════════════════════════════════════════════════════

        [Test]
        public void FromTextContent_CreatesSkillWithInstructions()
        {
            string instructions = "Step 1: Do this. Step 2: Do that.";
            SkillSet skill = SkillSet.FromTextContent(name: "Test", description: "A test skill",
                instructionsContent: instructions, MakeTool(name: "t1"));

            Assert.AreEqual(expected: "Test", actual: skill.Name);
            Assert.AreEqual(expected: "A test skill", actual: skill.Description);
            Assert.AreEqual(expected: instructions, actual: skill.Instructions);
        }

        [Test]
        public void FromFile_NullPath_Throws()
        {
            Assert.Throws<ArgumentException>(() =>
                SkillSet.FromFile(name: "Test", description: "desc", instructionsFilePath: null, MakeTool(name: "t")));
        }

        [Test]
        public void FromTextParts_ThreeParts_JoinInOrderWithHeadings()
        {
            List<KeyValuePair<string, string>> parts = new()
            {
                new KeyValuePair<string, string>(key: "a.md", value: "Alpha"),
                new KeyValuePair<string, string>(key: "b.md", value: "Beta"),
                new KeyValuePair<string, string>(key: "c.md", value: "Gamma")
            };

            SkillSet skill = SkillSet.FromTextParts(name: "Multi", description: "desc", namedParts: parts);

            Assert.AreEqual(expected: "## a.md\nAlpha\n\n## b.md\nBeta\n\n## c.md\nGamma", actual: skill.Instructions);
        }

        [Test]
        public void FromTextParts_EmptyContent_SkippedEntirely()
        {
            List<KeyValuePair<string, string>> parts = new()
            {
                new KeyValuePair<string, string>(key: "a.md", value: "Alpha"),
                new KeyValuePair<string, string>(key: "empty.md", value: ""),
                new KeyValuePair<string, string>(key: "blank.md", value: "   "),
                new KeyValuePair<string, string>(key: "b.md", value: "Beta")
            };

            SkillSet skill = SkillSet.FromTextParts(name: "Multi", description: "desc", namedParts: parts);

            Assert.AreEqual(expected: "## a.md\nAlpha\n\n## b.md\nBeta", actual: skill.Instructions);
        }

        [Test]
        public void FromTextContent_SingleSource_AddsNoHeading()
        {
            string instructions = "## not-a-heading\nJust content.";
            SkillSet skill =
                SkillSet.FromTextContent(name: "Test", description: "desc", instructionsContent: instructions);

            Assert.AreEqual(expected: instructions, actual: skill.Instructions);
        }

        [Test]
        public void FromTextParts_NullCollection_Throws()
        {
            Assert.Throws<ArgumentNullException>(() =>
                SkillSet.FromTextParts(name: "Test", description: "desc",
                    namedParts: (IEnumerable<KeyValuePair<string, string>>)null));
        }

        [Test]
        public void FromTextParts_EmptyCollection_Throws()
        {
            Assert.Throws<ArgumentException>(() =>
                SkillSet.FromTextParts(name: "Test", description: "desc",
                    namedParts: new List<KeyValuePair<string, string>>()));
        }

        [Test]
        public void FromTextParts_NullPartName_Throws()
        {
            List<KeyValuePair<string, string>> parts = new()
            {
                new KeyValuePair<string, string>(key: "a.md", value: "Alpha"),
                new KeyValuePair<string, string>(key: null, value: "Beta")
            };

            Assert.Throws<ArgumentException>(() =>
                SkillSet.FromTextParts(name: "Test", description: "desc", namedParts: parts));
        }

        [Test]
        public void FromFiles_ReadsTempFiles_MatchesFromTextParts()
        {
            string dir = Path.Combine(path1: Path.GetTempPath(), path2: Path.GetRandomFileName());
            Directory.CreateDirectory(path: dir);
            try
            {
                string fileA = Path.Combine(path1: dir, path2: "overview.md");
                string fileB = Path.Combine(path1: dir, path2: "details.md");
                File.WriteAllText(path: fileA, contents: "Alpha");
                File.WriteAllText(path: fileB, contents: "Beta");

                SkillSet fromFiles = SkillSet.FromFiles(name: "Multi", description: "desc",
                    instructionFilePaths: new[] { fileA, fileB });
                SkillSet fromParts = SkillSet.FromTextParts(name: "Multi", description: "desc", namedParts: new[]
                {
                    new KeyValuePair<string, string>(key: "overview.md", value: "Alpha"),
                    new KeyValuePair<string, string>(key: "details.md", value: "Beta")
                });

                Assert.AreEqual(expected: fromParts.Instructions, actual: fromFiles.Instructions);
                Assert.AreEqual(expected: "## overview.md\nAlpha\n\n## details.md\nBeta",
                    actual: fromFiles.Instructions);
            }
            finally
            {
                Directory.Delete(path: dir, recursive: true);
            }
        }

        [Test]
        public void FromFiles_NullCollection_Throws()
        {
            Assert.Throws<ArgumentNullException>(() =>
                SkillSet.FromFiles(name: "Test", description: "desc", instructionFilePaths: (IEnumerable<string>)null));
        }

        [Test]
        public void FromFiles_EmptyCollection_Throws()
        {
            Assert.Throws<ArgumentException>(() =>
                SkillSet.FromFiles(name: "Test", description: "desc", instructionFilePaths: new string[0]));
        }

        [Test]
        public void FromFiles_NullEntry_Throws()
        {
            Assert.Throws<ArgumentException>(() =>
                SkillSet.FromFiles(name: "Test", description: "desc", instructionFilePaths: new string[] { null }));
        }

        private sealed class ExplicitFunctionSkillTool : LlmToolBase, IAIFunctionLlmTool
        {
            public ExplicitFunctionSkillTool(string name)
            {
                NameValue = name;
            }

            private string NameValue { get; }
            public bool Called { get; private set; }
            public override string Name => NameValue;
            public override string Description => "Explicit function skill tool.";

            public AIFunction CreateAIFunction()
            {
                return AIFunctionFactory.Create(
                    method: (Func<string, string>)Execute,
                    options: new AIFunctionFactoryOptions
                    {
                        Name = Name,
                        Description = Description
                    });
            }

            private string Execute(string value)
            {
                Called = true;
                return JsonConvert.SerializeObject(value: new { success = true, echo = value });
            }
        }

        private sealed class MultiFunctionSkillTool : ILlmTool, IAIFunctionsLlmTool
        {
            public string Name => "scene_tool";
            public string Description => "Scene functions.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
            public bool FindObjectsCalled { get; private set; }

            public IEnumerable<AIFunction> CreateAIFunctions()
            {
                yield return AIFunctionFactory.Create(
                    method: (Func<string, string>)FindObjects,
                    options: new AIFunctionFactoryOptions
                    {
                        Name = "find_objects",
                        Description = "Find objects."
                    });

                yield return AIFunctionFactory.Create(
                    method: (Func<int, string>)GetHierarchy,
                    options: new AIFunctionFactoryOptions
                    {
                        Name = "get_hierarchy",
                        Description = "Get hierarchy."
                    });
            }

            private string FindObjects(string query)
            {
                FindObjectsCalled = true;
                return JsonConvert.SerializeObject(value: new { success = true, query });
            }

            private string GetHierarchy(int rootId)
            {
                return JsonConvert.SerializeObject(value: new { success = true, rootId });
            }
        }

        private sealed class JsonInvocableSkillTool : LlmToolBase, IJsonInvocableLlmTool
        {
            public bool Called { get; private set; }
            public override string Name => "json_action";
            public override string Description => "Direct JSON skill action.";

            public override string ParametersSchema =>
                "{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\"}}}";

            public Task<object> InvokeJsonAsync(string argumentsJson, CancellationToken cancellationToken = default)
            {
                Called = true;
                JObject args = JObject.Parse(json: argumentsJson);
                return Task.FromResult<object>(result: new
                {
                    success = true,
                    echo = args.Value<string>(key: "value")
                });
            }
        }
    }

    /// <summary>
    /// Covers agent-authored skills (R4): a model can create / update / delete its own skills via the
    /// <see cref="SkillAuthoringCoordinator"/>, they persist, version, and become reusable through the same
    /// role's live <c>read_skill</c> catalog.
    /// </summary>
    public sealed class AsyncSkillAuthoringEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches too, when the first class in this file already does: the deadlock
        /// guard checks for a detach PER FILE, and this file holds four fixtures. One of them having
        /// the SetUp satisfied the guard while the other three ran with Unity's context still
        /// attached - and this one hung the whole EditMode batch for 420 s with no results file.
        /// A per-file check on a per-class problem is a hole, and it is named in TODO.md.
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

        private sealed class RawStore : ISkillStore
        {
            internal readonly Dictionary<string, SkillRecord> Records = new(comparer: StringComparer.OrdinalIgnoreCase);
            internal int Writes;

            public void Save(SkillRecord record)
            {
                Records[key: record.Id] = record;
                Writes++;
            }

            public void Delete(string id)
            {
                Records.Remove(key: id);
                Writes++;
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                return Records.TryGetValue(key: id, value: out record);
            }

            public IReadOnlyList<SkillRecord> List()
            {
                return new List<SkillRecord>(collection: Records.Values);
            }
        }

        private sealed class ControlledStore : ISkillStore, IAsyncSkillStore
        {
            internal readonly RawStore Raw = new();
            private readonly InlineAsyncSkillStoreAdapter _adapter;
            internal Task BeforeRead = Task.CompletedTask;
            internal Task BeforeWrite = Task.CompletedTask;
            internal Task AfterWrite = Task.CompletedTask;
            internal Action Committed;
            internal bool RejectDurability;
            internal int Reads;
            internal int Mutations;
            internal int SyncCalls;
            internal readonly TaskCompletionSource<bool> WriteEntered = new(creationOptions: TaskCreationOptions.None);

            internal ControlledStore()
            {
                _adapter = new InlineAsyncSkillStoreAdapter(store: Raw);
            }

            public void Save(SkillRecord record)
            {
                SyncCalls++;
                Raw.Save(record: record);
            }

            public void Delete(string id)
            {
                SyncCalls++;
                Raw.Delete(id: id);
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                SyncCalls++;
                return Raw.TryLoad(id: id, record: out record);
            }

            public IReadOnlyList<SkillRecord> List()
            {
                SyncCalls++;
                return Raw.List();
            }

            public async Task<SkillRecord> LoadAsync(string id, CancellationToken cancellationToken = default)
            {
                Reads++;
                await AwaitCancelable(pending: BeforeRead, token: cancellationToken);
                return await _adapter.LoadAsync(id: id, cancellationToken: cancellationToken);
            }

            public async Task<IReadOnlyList<SkillRecord>> ListAsync(CancellationToken cancellationToken = default)
            {
                Reads++;
                await AwaitCancelable(pending: BeforeRead, token: cancellationToken);
                return await _adapter.ListAsync(cancellationToken: cancellationToken);
            }

            public async Task<TResult> MutateAndPublishAsync<TResult>(string id,
                Func<SkillRecord, SkillStoreMutation<TResult>> prepare, Func<TResult, CancellationToken, Task> publish,
                ILlmAsyncMarshaler context, CancellationToken cancellationToken = default)
            {
                Mutations++;
                WriteEntered.TrySetResult(result: true);
                await AwaitCancelable(pending: BeforeWrite, token: cancellationToken);
                if (RejectDurability)
                {
                    SkillStoreMutation<TResult> mutation =
                        await context.InvokeAsync(() => Task.FromResult(result: prepare(arg: null)),
                            cancellationToken: cancellationToken);
                    Raw.Save(record: mutation.Record);
                    throw new SkillStoreDurabilityException(id: id);
                }

                return await _adapter.MutateAndPublishAsync(id: id, prepare: prepare, async (result, token) =>
                {
                    Committed?.Invoke();
                    await AfterWrite;
                    if (publish != null) await publish(arg1: result, arg2: token);
                }, callbackContext: context, cancellationToken: cancellationToken);
            }
        }

        private sealed class HostMarshaler : SynchronizationContext, ILlmAsyncMarshaler, IDisposable
        {
            private SynchronizationContext _previousSynchronizationContext;

            /// <summary>
            /// WHY: a test here waits on a Task from the calling thread (Assert.ThrowsAsync/CatchAsync, or
            /// a blocking read of a Task local). Under Unity's SynchronizationContext the awaited
            /// continuation is posted back to the very thread the wait is holding, and the EditMode batch
            /// stops with no results file - silence, not a failure.
            /// </summary>
            [SetUp]
            public void DetachSynchronizationContext()
            {
                _previousSynchronizationContext = Current;
                SetSynchronizationContext(syncContext: null);
            }

            [TearDown]
            public void RestoreSynchronizationContext()
            {
                SetSynchronizationContext(syncContext: _previousSynchronizationContext);
            }

            private readonly BlockingCollection<Action> _queue = new();
            private readonly Thread _thread;
            internal bool Active => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

            internal HostMarshaler()
            {
                _thread = new Thread(() =>
                {
                    SetSynchronizationContext(syncContext: this);
                    try
                    {
                        foreach (Action action in _queue.GetConsumingEnumerable()) action();
                    }
                    finally
                    {
                        _queue.Dispose();
                    }
                }) { IsBackground = true };
                _thread.Start();
            }

            public override void Post(SendOrPostCallback callback, object state)
            {
                _queue.Add(() => callback(state: state));
            }

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken token)
            {
                if (Active) return factory();
                TaskCompletionSource<T> completion = new(creationOptions: TaskCreationOptions.None);
                _queue.Add(async () =>
                {
                    try
                    {
                        completion.TrySetResult(result: await factory());
                    }
                    catch (OperationCanceledException error)
                    {
                        completion.TrySetCanceled(cancellationToken: error.CancellationToken);
                    }
                    catch (Exception error)
                    {
                        completion.TrySetException(exception: error);
                    }
                });
                return completion.Task;
            }

            public void Dispose()
            {
                _queue.CompleteAdding();
                if (!Active) _thread.Join();
            }
        }

        private static async Task AwaitCancelable(Task pending, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            TaskCompletionSource<bool> canceled = new(creationOptions: TaskCreationOptions.None);
            using CancellationTokenRegistration registration =
                token.Register(() => canceled.TrySetCanceled(cancellationToken: token));
            Task winner = await Task.WhenAny(pending, canceled.Task);
            await winner;
            token.ThrowIfCancellationRequested();
        }

        [Test]
        public async Task MeaiInvocation_AwaitsStorageAndResolvesToolsOnHostContext()
        {
            ControlledStore store = new();
            TaskCompletionSource<bool> release = new(creationOptions: TaskCreationOptions.None);
            store.BeforeWrite = release.Task;
            MutableSkillCatalog catalog = new();
            using HostMarshaler host = new();
            int resolutions = 0;
            DelegateLlmTool tool = new(name: "inspect", description: "Inspect", action: new Action(() => { }));
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(), name =>
                {
                    Assert.IsTrue(condition: host.Active, message: "Tool resolution must remain on the host context.");
                    resolutions++;
                    return name == tool.Name ? tool : null;
                }, callbackContext: host);
            AIFunction function = new ManageSkillsLlmTool(coordinator: coordinator).CreateAIFunction();
            Task<object> call = function.InvokeAsync(arguments: new AIFunctionArguments(
                arguments: new Dictionary<string, object>
                {
                    [key: "action"] = "create", [key: "name"] = "guide", [key: "instructions"] = "Inspect first.",
                    [key: "tool_names"] = "inspect"
                })).AsTask();
            await store.WriteEntered.Task;
            Assert.IsFalse(condition: call.IsCompleted,
                message: "The tool must return control while storage is pending.");
            Assert.IsNull(anObject: catalog.Get(name: "guide"));
            Assert.AreEqual(expected: 0, actual: store.Raw.Writes);
            release.SetResult(result: true);
            JObject result = JObject.Parse(json: (await call).ToString());
            Assert.IsTrue(condition: (bool)result[propertyName: "success"]);
            Assert.Greater(arg1: resolutions, arg2: 0);
            Assert.AreSame(expected: tool, actual: catalog.Get(name: "guide").Tools[index: 0]);
        }

        [TestCase(arg: "list")]
        [TestCase(arg: "get")]
        public void PendingReads_PropagateCancellation(string action)
        {
            ControlledStore store = new() { BeforeRead = new TaskCompletionSource<bool>().Task };
            ManageSkillsLlmTool tool =
                new(coordinator: new SkillAuthoringCoordinator(catalog: new MutableSkillCatalog(), store: store,
                    versionStore: null, _ => null));
            using CancellationTokenSource cancellation = new();
            Task<string> call = tool.ExecuteAsync(action: action, name: "guide", cancellationToken: cancellation.Token);
            Assert.IsFalse(condition: call.IsCompleted);
            cancellation.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await call);
            Assert.AreEqual(expected: 0, actual: store.Raw.Writes);
        }

        [Test]
        public async Task EveryManagementAction_UsesAsyncBoundaryAndPreservesVersions()
        {
            ControlledStore store = new();
            MutableSkillCatalog catalog = new();
            ManageSkillsLlmTool tool =
                new(coordinator: new SkillAuthoringCoordinator(catalog: catalog, store: store,
                    versionStore: new MemoryLuaScriptVersionStore(), _ => null));
            foreach (string action in new[] { "create", "update", "get", "list", "delete" })
            {
                JObject result =
                    JObject.Parse(json: await tool.ExecuteAsync(action: action, name: "guide", instructions: "body"));
                Assert.IsTrue(condition: (bool)result[propertyName: "success"], message: action);
                if (action == "get")
                    Assert.AreEqual(expected: 1, actual: (int)result[propertyName: "data"][key: "version"]);
            }

            Assert.AreEqual(expected: 0, actual: store.SyncCalls);
            Assert.AreEqual(expected: 3, actual: store.Mutations);
            Assert.AreEqual(expected: 3, actual: store.Reads,
                message: "Create also reads the world skill count before committing.");
            Assert.IsNull(anObject: catalog.Get(name: "guide"));
        }

        [Test]
        public void UnsupportedLegacyStore_IsRejectedBeforeMutation()
        {
            RawStore raw = new();
            SkillAuthoringCoordinator coordinator =
                new(catalog: new MutableSkillCatalog(), store: raw, versionStore: null, _ => null);
            Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await coordinator.CreateAsync(id: "guide", description: "", instructions: "body", toolNames: null));
            Assert.AreEqual(expected: 0, actual: raw.Writes);
        }

        [Test]
        public async Task CancelBeforeCommit_PreservesStateAndReleasesCatalogGate()
        {
            ControlledStore store = new() { BeforeWrite = new TaskCompletionSource<bool>().Task };
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store, versionStore: null, _ => null);
            using CancellationTokenSource cancellation = new();
            Task<SkillAuthoringResult> call = coordinator.CreateAsync(id: "guide", description: "",
                instructions: "body", toolNames: null, cancellationToken: cancellation.Token);
            cancellation.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await call);
            Assert.AreEqual(expected: 0, actual: store.Raw.Writes);
            Assert.IsNull(anObject: catalog.Get(name: "guide"));
            store.BeforeWrite = Task.CompletedTask;
            Assert.IsTrue(condition: (await coordinator.CreateAsync(id: "guide", description: "", instructions: "retry",
                toolNames: null)).Success);
        }

        [Test]
        public async Task CancelAfterCommit_SettlesPublicationWithoutReplayingWrite()
        {
            ControlledStore store = new();
            TaskCompletionSource<bool> release = new(creationOptions: TaskCreationOptions.None);
            store.AfterWrite = release.Task;
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(), _ => null);
            using CancellationTokenSource cancellation = new();
            store.Committed = cancellation.Cancel;
            Task<SkillAuthoringResult> call = coordinator.CreateAsync(id: "guide", description: "",
                instructions: "body", toolNames: null, cancellationToken: cancellation.Token);
            Assert.IsTrue(condition: cancellation.IsCancellationRequested);
            Assert.IsFalse(condition: call.IsCompleted);
            Assert.IsNull(anObject: catalog.Get(name: "guide"));
            Assert.AreEqual(expected: 1, actual: store.Raw.Writes);
            release.SetResult(result: true);
            SkillAuthoringResult result = await call;
            Assert.IsTrue(condition: result.Success);
            Assert.IsTrue(condition: result.RevisionRecorded);
            Assert.AreEqual(expected: 1, actual: store.Raw.Writes);
            Assert.IsNotNull(anObject: catalog.Get(name: "guide"));
        }

        [Test]
        public async Task PendingAsyncMutation_SyncCallFailsPromptlyAndCanceledWaiterDoesNotPoisonGate()
        {
            ControlledStore store = new();
            TaskCompletionSource<bool> release = new(creationOptions: TaskCreationOptions.None);
            store.AfterWrite = release.Task;
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store, versionStore: null, _ => null);
            Task<SkillAuthoringResult> first =
                coordinator.CreateAsync(id: "guide", description: "", instructions: "body", toolNames: null);
            Assert.Throws<InvalidOperationException>(() => coordinator.GetSkill(id: "guide"));
            using CancellationTokenSource cancellation = new();
            Task<SkillRecord> canceled = coordinator.GetSkillAsync(id: "guide", cancellationToken: cancellation.Token);
            cancellation.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await canceled);
            Task<SkillRecord> surviving = coordinator.GetSkillAsync(id: "guide");
            Assert.IsFalse(condition: surviving.IsCompleted);
            release.SetResult(result: true);
            Assert.IsTrue(condition: (await first).Success);
            Assert.AreEqual(expected: "body", actual: (await surviving).Instructions);
        }

        [Test]
        public async Task DelayedPublication_PreventsAnotherCatalogFromOvertakingRevision()
        {
            ControlledStore store = new();
            TaskCompletionSource<bool> release = new(creationOptions: TaskCreationOptions.None);
            store.AfterWrite = release.Task;
            MemoryLuaScriptVersionStore versions = new();
            SkillAuthoringCoordinator first = new(catalog: new MutableSkillCatalog(), store: store,
                versionStore: versions, _ => null);
            SkillAuthoringCoordinator second = new(catalog: new MutableSkillCatalog(), store: store,
                versionStore: versions, _ => null);
            Task<SkillAuthoringResult> create =
                first.CreateAsync(id: "guide", description: "", instructions: "first", toolNames: null);
            Task<SkillAuthoringResult> update =
                second.UpdateAsync(id: "guide", description: null, instructions: "second", toolNames: null);
            Assert.IsFalse(condition: update.IsCompleted);
            Assert.AreEqual(expected: 1, actual: store.Raw.Writes);
            release.SetResult(result: true);
            Assert.IsTrue(condition: (await create).Success);
            Assert.IsTrue(condition: (await update).Success);
            LuaScriptVersionRecord snapshot = await versions.GetSnapshotAsync(key: "skill:guide");
            Assert.AreEqual(expected: 2, actual: snapshot.History.Count);
            StringAssert.Contains(expected: "first", actual: snapshot.OriginalLua);
            StringAssert.Contains(expected: "second", actual: snapshot.CurrentLua);
        }

        [Test]
        public async Task AsyncReentryAfterAwait_IsRejectedAndCommittedStoreGateIsReleased()
        {
            RawStore raw = new();
            InlineAsyncSkillStoreAdapter store = new(store: raw);
            SkillAuthoringCoordinator coordinator =
                new(catalog: new MutableSkillCatalog(), store: new NullSkillStore(), versionStore: null, _ => null);
            TaskCompletionSource<bool> release = new(creationOptions: TaskCreationOptions.None);
            Task<bool> call = store.MutateAndPublishAsync(id: "guide", _ =>
                    SkillStoreMutation<bool>.SaveRecord(
                        record: new SkillRecord(id: "guide", description: "", instructions: "body", toolNames: null),
                        result: true),
                async (_, token) =>
                {
                    await release.Task;
                    await coordinator.GetSkillAsync(id: "guide", cancellationToken: token);
                }, callbackContext: PassThroughLlmAsyncMarshaler.Instance);
            release.SetResult(result: true);
            SkillStorePublicationException error =
                Assert.ThrowsAsync<SkillStorePublicationException>(async () => await call);
            Assert.IsInstanceOf<InvalidOperationException>(actual: error.InnerException);
            Assert.AreEqual(expected: 1, actual: raw.Writes);
            Assert.AreEqual(expected: "body", actual: (await store.LoadAsync(id: "guide")).Instructions);
        }

        [Test]
        public async Task DurabilityFailure_ReportsLocalCommitWithoutPublicationOrReplay()
        {
            ControlledStore store = new() { RejectDurability = true };
            MutableSkillCatalog catalog = new();
            ManageSkillsLlmTool tool =
                new(coordinator: new SkillAuthoringCoordinator(catalog: catalog, store: store, versionStore: null,
                    _ => null));
            JObject result =
                JObject.Parse(json: await tool.ExecuteAsync(action: "create", name: "guide", instructions: "body"));
            Assert.IsFalse(condition: (bool)result[propertyName: "success"]);
            Assert.IsTrue(condition: (bool)result[propertyName: "committed"]);
            Assert.IsFalse(condition: (bool)result[propertyName: "durable"]);
            Assert.IsFalse(condition: (bool)result[propertyName: "published"]);
            Assert.IsFalse(condition: (bool)result[propertyName: "retryable"]);
            Assert.AreEqual(expected: 1, actual: store.Raw.Writes);
            Assert.IsNull(anObject: catalog.Get(name: "guide"));
        }

        [Test]
        public async Task SessionOnlyAsyncStore_KeepsVersionsAcrossCoordinatorReplacement()
        {
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator first = new(catalog: catalog, store: new NullSkillStore(), versionStore: null,
                _ => null);
            Assert.IsTrue(condition: (await first.CreateAsync(id: "guide", description: "", instructions: "first",
                toolNames: null)).Success);
            Assert.IsTrue(condition: (await first.UpdateAsync(id: "guide", description: null, instructions: "second",
                toolNames: null)).Success);
            SkillAuthoringCoordinator replacement =
                new(catalog: catalog, store: new NullSkillStore(), versionStore: null, _ => null);
            Assert.AreEqual(expected: 1, actual: (await replacement.GetSkillAsync(id: "guide")).Version);
            Assert.IsTrue(condition: (await replacement.UpdateAsync(id: "guide", description: null,
                instructions: "third", toolNames: null)).Success);
            IReadOnlyList<SkillRecord> records = await replacement.ListSkillsAsync();
            Assert.AreEqual(expected: 2, actual: records[index: 0].Version);
            Assert.AreEqual(expected: "third", actual: records[index: 0].Instructions);
        }

        [Test]
        public async Task AsyncRehydrateAndMainUpdate_PreserveReferenceDocuments()
        {
            ControlledStore store = new();
            SkillSection reference = new(name: "reference.md", content: "reference body");
            store.Raw.Save(record: new SkillRecord(id: "guide", description: "", instructions: "main body",
                toolNames: null, sections: new[]
                    { new SkillSection(name: "SKILL.md", content: "main body"), reference }));
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(), _ => null);
            Assert.AreEqual(expected: 1, actual: await coordinator.RehydrateFromStoreAsync());
            Assert.AreEqual(expected: reference.Content, actual: catalog.Get(name: "guide").Sections[index: 1].Content);
            Assert.IsTrue(condition: (await coordinator.UpdateAsync(id: "guide", description: null,
                instructions: "revised", toolNames: null)).Success);
            SkillRecord record = await coordinator.GetSkillAsync(id: "guide");
            Assert.AreEqual(expected: "revised", actual: record.Sections[index: 0].Content);
            Assert.AreEqual(expected: reference.Name, actual: record.Sections[index: 1].Name);
            Assert.AreEqual(expected: reference.Content, actual: record.Sections[index: 1].Content);
            Assert.AreEqual(expected: 2, actual: (await coordinator.ListRevisionsAsync(id: "guide")).Count);
        }
    }

    public sealed class SkillAuthoringEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY this fixture detaches too, when the first class in this file already does: the deadlock
        /// guard checks for a detach PER FILE, and this file holds four fixtures. One of them having
        /// the SetUp satisfied the guard while the other three ran with Unity's context still
        /// attached - and this one hung the whole EditMode batch for 420 s with no results file.
        /// A per-file check on a per-class problem is a hole, and it is named in TODO.md.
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

        [Test]
        public void ManageSkills_CanceledCallDoesNotPublishOrPersist()
        {
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator =
                new(catalog: catalog, store: new NullSkillStore(), versionStore: null, _ => null);
            ManageSkillsLlmTool tool = new(coordinator: coordinator);
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();
            // WHY CatchAsync and not ThrowsAsync: ThrowsAsync demands the EXACT type, and what a
            // cancelled await actually delivers is TaskCanceledException - a subclass. The caller's
            // guarantee is "cancellation, not a fault", which is the base type; pinning the exact
            // subclass pins a runtime detail instead, and it differs between Unity and desktop .NET.
            Assert.CatchAsync<OperationCanceledException>(async () =>
                await tool.ExecuteAsync(action: "create", name: "canceled", instructions: "body",
                    cancellationToken: cancellation.Token));
            Assert.That(actual: catalog.Get(name: "canceled"), expression: Is.Null);
        }

        [TestCase(arg1: false, arg2: null)]
        [TestCase(arg1: true, arg2: null)]
        [TestCase(arg1: false, arg2: "Revised entry document")]
        [TestCase(arg1: true, arg2: "Revised entry document")]
        public async Task MultiFileUpdate_SurvivesSerializationAndRestart(bool systemTextJson, string instructions)
        {
            SkillAuthoringCoordinator coordinator =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);
            SkillSet original = SkillSet.FromTextParts(name: "guide", description: "initial",
                namedParts: new KeyValuePair<string, string>[]
                {
                    new(key: "SKILL.md", value: "Read references/api.md before acting."),
                    new(key: "references/api.md", value: "Reference body with complete API instructions.")
                });
            store.Save(record: new SkillRecord(id: original.Name, description: original.Description,
                instructions: original.Instructions,
                toolNames: original.ToolNames, sections: original.Sections));
            Assert.AreEqual(expected: 1, actual: coordinator.RehydrateFromStore());
            Assert.AreEqual(expected: original.Sections.Count,
                actual: coordinator.GetSkill(id: "Guide").Sections.Count);
            Assert.AreEqual(expected: original.Sections.Count,
                actual: coordinator.ListSkills()[index: 0].Sections.Count);
            SkillAuthoringResult result = coordinator.Update(id: "Guide", description: "updated description",
                instructions: instructions, toolNames: null);
            Assert.IsTrue(condition: result.Success, message: result.Message);
            string json = systemTextJson
                ? System.Text.Json.JsonSerializer.Serialize(value: result.Record)
                : JsonConvert.SerializeObject(value: result.Record);
            SkillRecord persisted = systemTextJson
                ? System.Text.Json.JsonSerializer.Deserialize<SkillRecord>(json: json)
                : JsonConvert.DeserializeObject<SkillRecord>(value: json);
            MemorySkillStore restartedStore = new();
            restartedStore.Save(record: persisted);
            MutableSkillCatalog restartedCatalog = new();
            SkillAuthoringCoordinator restarted = new(catalog: restartedCatalog, store: restartedStore,
                versionStore: null, _ => null);
            Assert.AreEqual(expected: 1, actual: restarted.RehydrateFromStore());
            JObject main =
                JObject.Parse(json: ReadSkillLlmTool.ReadSkillJson(skills: restartedCatalog, skillName: "Guide"));
            Assert.AreEqual(expected: instructions ?? original.Sections[index: 0].Content,
                actual: (string)main[propertyName: "instructions"]);
            JObject reference =
                JObject.Parse(json: ReadSkillLlmTool.ReadSkillJson(skills: restartedCatalog, skillName: "Guide",
                    section: "references/api.md"));
            Assert.AreEqual(expected: original.Sections[index: 1].Content,
                actual: (string)reference[propertyName: "instructions"]);
            JObject all =
                JObject.Parse(json: ReadSkillLlmTool.ReadSkillJson(skills: restartedCatalog, skillName: "Guide",
                    all: true));
            StringAssert.Contains(expected: original.Sections[index: 1].Content,
                actual: (string)all[propertyName: "instructions"]);
            Assert.AreEqual(expected: original.Sections.Count, actual: ((JArray)all[propertyName: "sections"]).Count);
            ManageSkillsLlmTool management = new(coordinator: restarted);
            JObject definition = JObject.Parse(json: await management.ExecuteAsync(action: "get", name: "Guide"));
            Assert.AreEqual(expected: original.Sections[index: 1].Content,
                actual: (string)definition[propertyName: "data"][key: "sections"][key: 1][key: "Content"]);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void LegacyRecordWithoutSections_RehydratesAndUpdates(bool systemTextJson)
        {
            const string json =
                "{\"Id\":\"legacy\",\"Description\":\"old\",\"Instructions\":\"Complete legacy entry\",\"ToolNames\":[],\"Version\":3}";
            SkillRecord record = systemTextJson
                ? System.Text.Json.JsonSerializer.Deserialize<SkillRecord>(json: json)
                : JsonConvert.DeserializeObject<SkillRecord>(value: json);
            MemorySkillStore store = new();
            store.Save(record: record);
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store, versionStore: null, _ => null);
            Assert.AreEqual(expected: 1, actual: coordinator.RehydrateFromStore());
            Assert.AreEqual(expected: record.Instructions, actual: catalog.Get(name: record.Id).Instructions);
            SkillAuthoringResult updated = coordinator.Update(id: record.Id, description: "new description",
                instructions: null, toolNames: null);
            Assert.IsTrue(condition: updated.Success);
            Assert.AreEqual(expected: record.Instructions, actual: catalog.Get(name: record.Id).Instructions);
            Assert.AreEqual(expected: record.Version + 1, actual: updated.Record.Version);
        }

        [Test]
        public void FailedMutation_CannotChangeStoredSectionsThroughSnapshot()
        {
            MemorySkillStore store = new();
            SkillSection[] sections =
                { new(name: "SKILL.md", content: "original"), new(name: "references/api.md", content: "reference") };
            store.Save(record: new SkillRecord(id: "guide", description: "", instructions: "", toolNames: null,
                sections: sections));
            Assert.Throws<IOException>(() => store.Mutate<bool>(id: "guide", current =>
            {
                current.Sections[index: 1] = new SkillSection(name: "references/api.md", content: "uncommitted");
                throw new IOException(message: "Rejected before commit");
            }));
            Assert.IsTrue(condition: store.TryLoad(id: "guide", record: out SkillRecord preserved));
            Assert.AreEqual(expected: sections[1].Content, actual: preserved.Sections[index: 1].Content);
        }

        private sealed class StubTool : ILlmTool
        {
            public StubTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "stub";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
        }

        private sealed class MemorySkillStore : ISkillStore, IAsyncSkillStore
        {
            private InlineAsyncSkillStoreAdapter _async;
            private InlineAsyncSkillStoreAdapter Async => _async ??= new InlineAsyncSkillStoreAdapter(store: this);

            public Task<SkillRecord> LoadAsync(string id, CancellationToken token = default)
            {
                return Async.LoadAsync(id: id, cancellationToken: token);
            }

            public Task<IReadOnlyList<SkillRecord>> ListAsync(CancellationToken token = default)
            {
                return Async.ListAsync(cancellationToken: token);
            }

            public Task<TResult> MutateAndPublishAsync<TResult>(string id,
                Func<SkillRecord, SkillStoreMutation<TResult>> prepare,
                Func<TResult, CancellationToken, Task> publish, ILlmAsyncMarshaler context,
                CancellationToken token = default)
            {
                return Async.MutateAndPublishAsync(id: id, prepare: prepare, publish: publish, callbackContext: context,
                    cancellationToken: token);
            }

            private readonly Dictionary<string, SkillRecord> _m = new(comparer: StringComparer.Ordinal);
            public bool FailSave;
            public bool FailDelete;
            public Action<SkillRecord> BeforeSave;
            public Action BeforeList;
            public int ListCalls;
            public int TryLoadCalls;

            public void Save(SkillRecord record)
            {
                BeforeSave?.Invoke(obj: record);
                if (FailSave) throw new IOException(message: "Injected save failure");
                _m[key: record.Id] = record;
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                TryLoadCalls++;
                return _m.TryGetValue(key: id, value: out record);
            }

            public IReadOnlyList<SkillRecord> List()
            {
                ListCalls++;
                BeforeList?.Invoke();
                return new List<SkillRecord>(collection: _m.Values);
            }

            public void Delete(string id)
            {
                if (FailDelete) throw new IOException(message: "Injected delete failure");
                _m.Remove(key: id);
            }
        }

        private sealed class ReturnBoundaryStore : ISkillStore, ICommittedSkillStore
        {
            private readonly MemorySkillStore _inner = new();
            public Action AfterCommitBeforeReturning;

            public void Save(SkillRecord record)
            {
                _inner.Save(record: record);
            }

            public void Delete(string id)
            {
                _inner.Delete(id: id);
            }

            public bool TryLoad(string id, out SkillRecord record)
            {
                return _inner.TryLoad(id: id, record: out record);
            }

            public IReadOnlyList<SkillRecord> List()
            {
                return _inner.List();
            }

            public TResult Mutate<TResult>(string id, Func<SkillRecord, SkillStoreMutation<TResult>> prepare)
            {
                return MutateAndPublish(id: id, prepare: prepare, publish: null);
            }

            public TResult MutateAndPublish<TResult>(string id, Func<SkillRecord, SkillStoreMutation<TResult>> prepare,
                Action<TResult> publish)
            {
                TResult result = _inner.MutateAndPublish(id: id, mutator: prepare, publish: publish);
                Action boundary = AfterCommitBeforeReturning;
                AfterCommitBeforeReturning = null;
                boundary?.Invoke();
                return result;
            }
        }

        private sealed class FailingRevisionStore : ILuaScriptVersionStore
        {
            private readonly MemoryLuaScriptVersionStore _inner = new();
            public bool FailWrites;

            public bool TryGetSnapshot(string key, out LuaScriptVersionRecord snapshot)
            {
                return _inner.TryGetSnapshot(scriptKey: key, snapshot: out snapshot);
            }

            public void RecordSuccessfulExecution(string key, string source)
            {
                if (FailWrites) throw new IOException(message: "Revision storage unavailable");
                _inner.RecordSuccessfulExecution(scriptKey: key, executedLuaSource: source);
            }

            public void SeedOriginal(string key, string source, bool overwriteExistingOriginal = false)
            {
                if (FailWrites) throw new IOException(message: "Revision storage unavailable");
                _inner.SeedOriginal(scriptKey: key, originalLuaSource: source,
                    overwriteExistingOriginal: overwriteExistingOriginal);
            }

            public void ResetToOriginal(string key)
            {
                _inner.ResetToOriginal(scriptKey: key);
            }

            public void ResetToRevision(string key, int index)
            {
                _inner.ResetToRevision(scriptKey: key, revisionIndex: index);
            }

            public void ResetAllToOriginal()
            {
                _inner.ResetAllToOriginal();
            }

            public IReadOnlyList<string> GetKnownKeys()
            {
                return _inner.GetKnownKeys();
            }

            public string BuildAgentPromptSection(string key)
            {
                return _inner.BuildAgentPromptSection(scriptKey: key);
            }
        }

        [Test]
        public void ListSkills_ReadBoundaryNeverCombinesOldContentWithNewVersion()
        {
            SkillAuthoringCoordinator coordinator = MakeCoordinator(catalog: out _, store: out MemorySkillStore store);
            coordinator.Create(id: "guide", description: "old description", instructions: "old body",
                toolNames: Array.Empty<string>());
            SkillAuthoringResult changed = null;
            store.BeforeList = () =>
            {
                store.BeforeList = null;
                changed = coordinator.Update(id: "guide", description: "new description", instructions: "new body",
                    toolNames: null);
            };
            SkillRecord listed = coordinator.ListSkills().Single();
            Assert.AreEqual(expected: changed.Record.Version, actual: listed.Version);
            Assert.AreEqual(expected: changed.Record.Instructions, actual: listed.Instructions);
            Assert.AreEqual(expected: changed.Record.Description, actual: listed.Description);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RevisionIdentity_AmbiguousAliasesReportFailureWithoutChangingEitherHistory(bool update)
        {
            MemorySkillStore store = new();
            MemoryLuaScriptVersionStore versions = new();
            SkillAuthoringCoordinator coordinator = new(catalog: new MutableSkillCatalog(), store: store,
                versionStore: versions, _ => null);
            if (update)
                Assert.IsTrue(condition: coordinator.Create(id: "guide", description: "", instructions: "initial body",
                    toolNames: Array.Empty<string>()).Success);
            versions.SeedOriginal(scriptKey: "skill:Guide", originalLuaSource: "original uppercase history");
            versions.SeedOriginal(scriptKey: "skill:guide", originalLuaSource: "original lowercase history");
            Assert.IsTrue(condition: versions.TryGetSnapshot(scriptKey: "skill:Guide",
                snapshot: out LuaScriptVersionRecord upper));
            Assert.IsTrue(condition: versions.TryGetSnapshot(scriptKey: "skill:guide",
                snapshot: out LuaScriptVersionRecord lower));
            ManageSkillsLlmTool tool = new(coordinator: coordinator);
            JObject outcome = JObject.Parse(json: await tool.ExecuteAsync(action: update ? "update" : "create",
                name: "guide",
                instructions: "committed body"));
            Assert.IsTrue(condition: (bool)outcome[propertyName: "success"]);
            Assert.IsTrue(condition: (bool)outcome[propertyName: "data"][key: "committed"]);
            Assert.IsFalse(condition: (bool)outcome[propertyName: "data"][key: "revision_recorded"]);
            Assert.IsNotEmpty(aString: (string)outcome[propertyName: "data"][key: "warning"]);
            Assert.AreEqual(expected: "committed body", actual: coordinator.GetSkill(id: "guide").Instructions);
            Assert.Throws<InvalidOperationException>(() => coordinator.ListRevisions(id: "guide"));
            JObject read = JObject.Parse(json: await tool.ExecuteAsync(action: "get", name: "guide"));
            Assert.IsFalse(condition: (bool)read[propertyName: "success"],
                message: "The tool must expose ambiguity instead of inventing an empty history.");
            Assert.IsTrue(condition: versions.TryGetSnapshot(scriptKey: "skill:Guide",
                snapshot: out LuaScriptVersionRecord preservedUpper));
            Assert.IsTrue(condition: versions.TryGetSnapshot(scriptKey: "skill:guide",
                snapshot: out LuaScriptVersionRecord preservedLower));
            Assert.AreEqual(expected: upper.OriginalLua, actual: preservedUpper.OriginalLua);
            Assert.AreEqual(expected: upper.CurrentLua, actual: preservedUpper.CurrentLua);
            CollectionAssert.AreEqual(expected: upper.History, actual: preservedUpper.History);
            Assert.AreEqual(expected: lower.OriginalLua, actual: preservedLower.OriginalLua);
            Assert.AreEqual(expected: lower.CurrentLua, actual: preservedLower.CurrentLua);
            CollectionAssert.AreEqual(expected: lower.History, actual: preservedLower.History);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void RevisionIdentity_RehydrateResolvesExistingKeyOrRejectsAmbiguity(bool ambiguous)
        {
            MemorySkillStore store = new();
            store.Save(record: new SkillRecord(id: "guide", description: "", instructions: "persisted body",
                toolNames: Array.Empty<string>()));
            MemoryLuaScriptVersionStore versions = new();
            versions.SeedOriginal(scriptKey: "skill:Guide", originalLuaSource: "preserved original");
            if (ambiguous) versions.SeedOriginal(scriptKey: "skill:guide", originalLuaSource: "conflicting original");
            string[] keys = versions.GetKnownKeys().ToArray();
            SkillAuthoringCoordinator coordinator = new(catalog: new MutableSkillCatalog(), store: store,
                versionStore: versions, _ => null);
            if (ambiguous)
            {
                Assert.Throws<InvalidOperationException>(() => coordinator.RehydrateFromStore());
            }
            else
            {
                Assert.AreEqual(expected: 1, actual: coordinator.RehydrateFromStore());
                StringAssert.Contains(expected: "preserved original",
                    actual: coordinator.ListRevisions(id: "guide")[index: 0].Source);
            }

            CollectionAssert.AreEquivalent(expected: keys, actual: versions.GetKnownKeys());
        }

        [Test]
        public void RecreateAfterDelete_PreservesOriginalAndRecordsNewBodyAsNextRevision()
        {
            SkillAuthoringCoordinator coordinator =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);
            SkillAuthoringResult created =
                coordinator.Create(id: "guide", description: "field guide", instructions: "old body",
                    toolNames: Array.Empty<string>());
            Assert.IsTrue(condition: created.Success, message: created.Message);
            Assert.IsTrue(condition: coordinator.Delete(id: "guide").Success);
            SkillAuthoringResult recreated =
                coordinator.Create(id: "guide", description: "field guide", instructions: "new body",
                    toolNames: Array.Empty<string>());
            Assert.IsTrue(condition: recreated.Success, message: recreated.Message);
            Assert.AreEqual(expected: 0, actual: recreated.Record.Version);
            Assert.IsTrue(condition: recreated.RevisionRecorded == true,
                message: "A recreated skill with surviving history must truthfully report its revision outcome.");
            IReadOnlyList<LuaScriptRevision> history = coordinator.ListRevisions(id: "guide");
            Assert.GreaterOrEqual(arg1: history.Count, arg2: 2,
                message: "Original plus recreated body must both remain recorded.");
            StringAssert.Contains(expected: "old body", actual: history[index: 0].Source,
                message: "Recreate must preserve the original history.");
            StringAssert.Contains(expected: "new body", actual: history[index: history.Count - 1].Source,
                message: "Recreated body must be recorded as the next revision.");
            Assert.IsTrue(condition: store.TryLoad(id: "guide", record: out SkillRecord current));
            Assert.AreEqual(expected: "new body", actual: current.Instructions);
            Assert.AreEqual(expected: "new body", actual: catalog.Get(name: "guide").Instructions);
        }

        [Test]
        public void ListSkills_UsesOneBatchReadAndNoPointReads()
        {
            SkillAuthoringCoordinator coordinator = MakeCoordinator(catalog: out _, store: out MemorySkillStore store);
            coordinator.Create(id: "alpha", description: "first", instructions: "alpha body",
                toolNames: Array.Empty<string>());
            coordinator.Create(id: "beta", description: "second", instructions: "beta body",
                toolNames: Array.Empty<string>());
            store.ListCalls = 0;
            store.TryLoadCalls = 0;
            IReadOnlyList<SkillRecord> listed = coordinator.ListSkills();
            Assert.AreEqual(expected: 2, actual: listed.Count);
            Assert.AreEqual(expected: 1, actual: store.ListCalls,
                message: "ListSkills must take one coherent batch snapshot.");
            Assert.AreEqual(expected: 0, actual: store.TryLoadCalls,
                message: "ListSkills must not issue per-skill point reads.");
        }

        [Test]
        public void ListSkills_IgnoresPersistedRecordsAbsentFromLiveCatalog()
        {
            SkillAuthoringCoordinator coordinator = MakeCoordinator(catalog: out _, store: out MemorySkillStore store);
            store.Save(record: new SkillRecord(id: "ghost", description: "stale", instructions: "stale body",
                toolNames: null));
            coordinator.Create(id: "live", description: "current", instructions: "live body",
                toolNames: Array.Empty<string>());
            IReadOnlyList<SkillRecord> listed = coordinator.ListSkills();
            Assert.AreEqual(expected: 1, actual: listed.Count);
            Assert.AreEqual(expected: "live", actual: listed[index: 0].Id);
            Assert.AreEqual(expected: "live body", actual: listed[index: 0].Instructions);
        }

        [Test]
        public void ListSkills_RetainsSessionOnlyMetadataWithoutPersistedStore()
        {
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: null, versionStore: null, _ => null);
            SkillAuthoringResult created =
                coordinator.Create(id: "solo", description: "solo description", instructions: "solo body",
                    toolNames: Array.Empty<string>());
            Assert.IsTrue(condition: created.Success, message: created.Message);
            IReadOnlyList<SkillRecord> listed = coordinator.ListSkills();
            Assert.AreEqual(expected: 1, actual: listed.Count);
            Assert.AreEqual(expected: "solo body", actual: listed[index: 0].Instructions);
            Assert.AreEqual(expected: "solo description", actual: listed[index: 0].Description);
            Assert.AreEqual(expected: 0, actual: listed[index: 0].Version);
        }

        [Test]
        public void NullStore_VersionsSurviveCoordinatorReplacementWithinOneCatalog()
        {
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator first = new(catalog: catalog, store: null, versionStore: null, _ => null);
            first.Create(id: "guide", description: "", instructions: "initial", toolNames: Array.Empty<string>());
            SkillAuthoringResult prior =
                first.Update(id: "guide", description: null, instructions: "first", toolNames: null);
            SkillAuthoringCoordinator second = new(catalog: catalog, store: new NullSkillStore(), versionStore: null,
                _ => null);
            SkillAuthoringResult next = second.Update(id: "GUIDE", description: null, instructions: "second",
                toolNames: null);
            Assert.Greater(arg1: next.Record.Version, arg2: prior.Record.Version);
            Assert.AreEqual(expected: next.Record.Version, actual: first.GetSkill(id: "guide").Version);
            Assert.AreEqual(expected: next.Record.Instructions, actual: first.ListSkills().Single().Instructions);
            Assert.AreEqual(expected: next.Record.Version, actual: second.ListSkills().Single().Version);
            Assert.IsNull(anObject: next.RevisionRecorded, message: "No revision store was configured.");
            SkillAuthoringCoordinator isolated = new(catalog: new MutableSkillCatalog(), store: null,
                versionStore: null, _ => null);
            Assert.IsNull(anObject: isolated.GetSkill(id: "Guide"));
            Assert.IsTrue(condition: second.Delete(id: "guide").Success);
            Assert.IsNull(anObject: first.GetSkill(id: "GUIDE"));
        }

        [Test]
        public void RevisionHistory_ResolvesLiveCaseAliasesAndRetainsDeletedOriginalKey()
        {
            SkillAuthoringCoordinator coordinator = new(catalog: new MutableSkillCatalog(), store: null,
                versionStore: new MemoryLuaScriptVersionStore(), _ => null);
            coordinator.Create(id: "guide", description: "", instructions: "original body",
                toolNames: Array.Empty<string>());
            coordinator.Update(id: "GUIDE", description: null, instructions: "updated body", toolNames: null);
            IReadOnlyList<LuaScriptRevision> original = coordinator.ListRevisions(id: "Guide");
            IReadOnlyList<LuaScriptRevision> alias = coordinator.ListRevisions(id: "guide");
            Assert.Greater(arg1: original.Count, arg2: 1);
            CollectionAssert.AreEqual(expected: original, actual: alias);
            coordinator.Delete(id: "GUIDE");
            CollectionAssert.AreEqual(expected: original, actual: coordinator.ListRevisions(id: "Guide"),
                message: "Deleting the skill preserves existing history under its original key.");
        }

        [Test]
        public void SharedStore_RevisionOrderCannotBeOvertakenBeforeFirstCallReturns()
        {
            ReturnBoundaryStore store = new();
            MemoryLuaScriptVersionStore revisions = new();
            SkillAuthoringCoordinator first = new(catalog: new MutableSkillCatalog(), store: store,
                versionStore: revisions, _ => null);
            SkillAuthoringCoordinator second = new(catalog: new MutableSkillCatalog(), store: store,
                versionStore: revisions, _ => null);
            first.Create(id: "guide", description: "", instructions: "initial", toolNames: Array.Empty<string>());
            second.RehydrateFromStore();
            SkillAuthoringResult later = null;
            // WHY: another catalog commits after the first primary transaction, before its caller resumes.
            store.AfterCommitBeforeReturning = () => later = second.Update(id: "guide", description: null,
                instructions: "later committed body", toolNames: null);
            first.Update(id: "guide", description: null, instructions: "earlier committed body", toolNames: null);
            Assert.IsTrue(condition: store.TryLoad(id: "guide", record: out SkillRecord final));
            Assert.AreEqual(expected: later.Record.Version, actual: final.Version);
            Assert.IsTrue(condition: revisions.TryGetSnapshot(scriptKey: "skill:guide",
                snapshot: out LuaScriptVersionRecord history));
            StringAssert.Contains(expected: final.Instructions, actual: history.CurrentLua);
            StringAssert.DoesNotContain(expected: "earlier committed body", actual: history.CurrentLua);
            Assert.AreEqual(expected: 3, actual: history.History.Count,
                message: "Create and both different revisions must remain recorded.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RevisionFailure_ReportsCommittedChangeWithoutRequestingReplay(bool failCreate)
        {
            MemorySkillStore store = new();
            MutableSkillCatalog catalog = new();
            FailingRevisionStore revisions = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store,
                versionStore: new InlineAsyncLuaScriptVersionStoreAdapter(store: revisions), _ => null);
            if (!failCreate)
                coordinator.Create(id: "guide", description: "", instructions: "initial",
                    toolNames: Array.Empty<string>());
            revisions.FailWrites = true;
            ManageSkillsLlmTool tool = new(coordinator: coordinator);
            JObject result = JObject.Parse(json: await tool.ExecuteAsync(action: failCreate ? "create" : "update",
                name: "guide",
                instructions: "committed body"));
            Assert.IsTrue(condition: (bool)result[propertyName: "success"]);
            Assert.IsTrue(condition: (bool)result[propertyName: "data"][key: "committed"]);
            Assert.IsFalse(condition: (bool)result[propertyName: "data"][key: "revision_recorded"]);
            Assert.IsNotEmpty(aString: (string)result[propertyName: "data"][key: "warning"]);
            Assert.IsTrue(condition: store.TryLoad(id: "guide", record: out SkillRecord committed));
            Assert.AreEqual(expected: committed.Instructions, actual: catalog.Get(name: "guide").Instructions);
            Assert.AreEqual(expected: "committed body", actual: committed.Instructions);
            if (!failCreate)
            {
                Assert.IsTrue(condition: revisions.TryGetSnapshot(key: "skill:guide",
                    snapshot: out LuaScriptVersionRecord prior));
                StringAssert.Contains(expected: "initial", actual: prior.CurrentLua);
                StringAssert.DoesNotContain(expected: committed.Instructions, actual: prior.CurrentLua);
            }
        }

        private static SkillAuthoringCoordinator MakeCoordinator(
            out MutableSkillCatalog catalog, out MemorySkillStore store)
        {
            catalog = new MutableSkillCatalog();
            store = new MemorySkillStore();
            SkillToolResolver resolver = name =>
                string.Equals(a: name, b: "memory", comparisonType: StringComparison.OrdinalIgnoreCase)
                    ? (ILlmTool)new StubTool(name: "memory")
                    : null;
            return new SkillAuthoringCoordinator(
                catalog: catalog, store: store, versionStore: new MemoryLuaScriptVersionStore(), toolResolver: resolver,
                requireKnownTools: true);
        }

        [Test]
        public void Create_PersistsAndAppearsInCatalog()
        {
            SkillAuthoringCoordinator coord =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);

            SkillAuthoringResult r = coord.Create(id: "greet", description: "greets the player",
                instructions: "Say hi warmly.", toolNames: new[] { "memory" });

            Assert.IsTrue(condition: r.Success, message: r.Message);
            Assert.IsNotNull(anObject: catalog.Get(name: "greet"),
                message: "Authored skill must be in the live read_skill catalog.");
            Assert.AreEqual(expected: "Say hi warmly.", actual: catalog.Get(name: "greet").Instructions);
            Assert.IsTrue(condition: store.TryLoad(id: "greet", record: out SkillRecord rec));
            Assert.AreEqual(expected: 0, actual: rec.Version);
        }

        [Test]
        public void Create_UnknownTool_Fails()
        {
            SkillAuthoringCoordinator coord = MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out _);

            SkillAuthoringResult r = coord.Create(id: "bad", description: "d", instructions: "i",
                toolNames: new[] { "ghost_tool" });

            Assert.IsFalse(condition: r.Success);
            Assert.IsNull(anObject: catalog.Get(name: "bad"),
                message: "A skill referencing an unregistered tool must not be created.");
        }

        [Test]
        public void Create_InstructionsOnly_Succeeds()
        {
            SkillAuthoringCoordinator coord = MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out _);

            SkillAuthoringResult r = coord.Create(id: "note", description: "a note",
                instructions: "Remember this procedure.", toolNames: new string[0]);

            Assert.IsTrue(condition: r.Success, message: r.Message);
            Assert.IsNotNull(anObject: catalog.Get(name: "note"));
        }

        [Test]
        public void Update_RevisesInstructionsAndRecordsRevision()
        {
            SkillAuthoringCoordinator coord =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);
            coord.Create(id: "greet", description: "d", instructions: "v0 instructions", toolNames: new[] { "memory" });

            SkillAuthoringResult u = coord.Update(id: "greet", description: null, instructions: "v1 instructions",
                toolNames: null);

            Assert.IsTrue(condition: u.Success, message: u.Message);
            Assert.AreEqual(expected: "v1 instructions", actual: catalog.Get(name: "greet").Instructions);
            Assert.IsTrue(condition: store.TryLoad(id: "greet", record: out SkillRecord rec));
            Assert.GreaterOrEqual(arg1: rec.Version, arg2: 1, message: "Update must auto-increment the version.");
            Assert.GreaterOrEqual(arg1: coord.ListRevisions(id: "greet").Count, arg2: 2,
                message: "Create + update = two recorded revisions.");
        }

        [Test]
        public void Delete_RemovesFromCatalogAndStore()
        {
            SkillAuthoringCoordinator coord =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);
            coord.Create(id: "greet", description: "d", instructions: "i", toolNames: new[] { "memory" });

            SkillAuthoringResult d = coord.Delete(id: "greet");

            Assert.IsTrue(condition: d.Success, message: d.Message);
            Assert.IsNull(anObject: catalog.Get(name: "greet"));
            Assert.IsFalse(condition: store.TryLoad(id: "greet", record: out _));
        }

        [Test]
        public void Rehydrate_LoadsPersistedSkillsIntoCatalog()
        {
            MemorySkillStore store = new();
            store.Save(record: new SkillRecord(id: "greet", description: "greets", instructions: "Say hi.",
                toolNames: new List<string> { "memory" }, version: 2));
            MutableSkillCatalog catalog = new();
            SkillToolResolver resolver = name => new StubTool(name: name);
            SkillAuthoringCoordinator coord = new(catalog: catalog, store: store,
                versionStore: new MemoryLuaScriptVersionStore(), toolResolver: resolver);

            int loaded = coord.RehydrateFromStore();

            Assert.AreEqual(expected: 1, actual: loaded);
            Assert.IsNotNull(anObject: catalog.Get(name: "greet"),
                message: "Persisted skill must reappear in read_skill after rehydrate.");
        }

        [Test]
        public void FailedCreate_DoesNotPublishOrPersist()
        {
            SkillAuthoringCoordinator coordinator =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);
            store.FailSave = true;
            Assert.Throws<IOException>(() =>
                coordinator.Create(id: "new", description: "", instructions: "body", toolNames: Array.Empty<string>()));
            Assert.IsNull(anObject: catalog.Get(name: "new"));
            Assert.IsFalse(condition: store.TryLoad(id: "new", record: out _));
        }

        [Test]
        public void FailedUpdate_PreservesPublishedAndStoredVersion()
        {
            SkillAuthoringCoordinator coordinator =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);
            coordinator.Create(id: "existing", description: "", instructions: "original",
                toolNames: Array.Empty<string>());
            SkillSet original = catalog.Get(name: "existing");
            store.FailSave = true;
            Assert.Throws<IOException>(() =>
                coordinator.Update(id: "existing", description: null, instructions: "replacement", toolNames: null));
            Assert.AreSame(expected: original, actual: catalog.Get(name: "existing"));
            Assert.IsTrue(condition: store.TryLoad(id: "existing", record: out SkillRecord persisted));
            Assert.AreEqual(expected: "original", actual: persisted.Instructions);
            Assert.AreEqual(expected: 0, actual: persisted.Version);
        }

        [Test]
        public void FailedDelete_PreservesPublishedAndStoredSkill()
        {
            SkillAuthoringCoordinator coordinator =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);
            coordinator.Create(id: "existing", description: "", instructions: "original",
                toolNames: Array.Empty<string>());
            SkillSet original = catalog.Get(name: "existing");
            store.FailDelete = true;
            Assert.Throws<IOException>(() => coordinator.Delete(id: "existing"));
            Assert.AreSame(expected: original, actual: catalog.Get(name: "existing"));
            Assert.IsTrue(condition: store.TryLoad(id: "existing", record: out _));
        }

        [Test]
        public void StorageSeesOldCatalog_UntilCommitCompletes()
        {
            SkillAuthoringCoordinator coordinator =
                MakeCoordinator(catalog: out MutableSkillCatalog catalog, store: out MemorySkillStore store);
            coordinator.Create(id: "existing", description: "", instructions: "original",
                toolNames: Array.Empty<string>());
            string visibleWhileWriting = null;
            store.BeforeSave = _ => visibleWhileWriting = catalog.Get(name: "existing").Instructions;
            coordinator.Update(id: "existing", description: null, instructions: "replacement", toolNames: null);
            Assert.AreEqual(expected: "original", actual: visibleWhileWriting);
            Assert.AreEqual(expected: "replacement", actual: catalog.Get(name: "existing").Instructions);
        }

        [Test]
        public void PublicationFailure_IsReportedAsCommittedAndGateIsReleased()
        {
            MemorySkillStore store = new();
            Assert.Throws<SkillStorePublicationException>(() => store.MutateAndPublish(id: "saved",
                _ => SkillStoreMutation<bool>.SaveRecord(
                    record: new SkillRecord(id: "saved", description: "", instructions: "body", toolNames: null),
                    result: true),
                _ => throw new InvalidOperationException(message: "Injected publication failure")));
            Assert.IsTrue(condition: store.TryLoad(id: "saved", record: out SkillRecord saved));
            Assert.AreEqual(expected: "body", actual: saved.Instructions);
            Assert.IsTrue(condition: store.Mutate(id: "saved",
                current => SkillStoreMutation<bool>.NoChange(result: current != null)));
        }

        [Test]
        public void ReentrantMutation_IsRejectedBeforeTakingAnotherCatalogLock()
        {
            MemorySkillStore store = new();
            SkillAuthoringCoordinator nested = new(catalog: new MutableSkillCatalog(), store: store, versionStore: null,
                _ => null);
            Assert.Throws<InvalidOperationException>(() => store.Mutate(id: "outer", _ =>
            {
                nested.Create(id: "inner", description: "", instructions: "body", toolNames: Array.Empty<string>());
                return SkillStoreMutation<bool>.NoChange(result: true);
            }));
            Assert.IsFalse(condition: store.TryLoad(id: "inner", record: out _));
            Assert.IsTrue(condition: nested.Create(id: "inner", description: "", instructions: "body",
                toolNames: Array.Empty<string>()).Success);
        }

        [Test]
        public void FailedMutator_CannotChangeStoredRecordByReference()
        {
            MemorySkillStore store = new();
            store.Save(record: new SkillRecord(id: "original", description: "", instructions: "preserved",
                toolNames: null));
            Assert.Throws<InvalidOperationException>(() => store.Mutate<bool>(id: "original", current =>
            {
                current.Instructions = "not committed";
                throw new InvalidOperationException(message: "Injected mutator failure");
            }));
            Assert.IsTrue(condition: store.TryLoad(id: "original", record: out SkillRecord stored));
            Assert.AreEqual(expected: "preserved", actual: stored.Instructions);
        }

        [Test]
        public void Mutation_CannotWriteAKeyItDidNotLock()
        {
            MemorySkillStore store = new();
            Assert.Throws<InvalidOperationException>(() => store.Mutate(id: "one", _ =>
                SkillStoreMutation<bool>.SaveRecord(
                    record: new SkillRecord(id: "two", description: "", instructions: "body", toolNames: null),
                    result: true)));
            Assert.IsFalse(condition: store.TryLoad(id: "two", record: out _));
        }

        [Test]
        public async Task CompetingCoordinators_PublishLatestCommittedRevision()
        {
            MutableSkillCatalog catalog = new();
            MemorySkillStore store = new();
            SkillAuthoringCoordinator first = new(catalog: catalog, store: store, versionStore: null, _ => null);
            SkillAuthoringCoordinator second = new(catalog: catalog, store: store, versionStore: null, _ => null);
            first.Create(id: "shared", description: "", instructions: "initial", toolNames: Array.Empty<string>());
            Task[] operations = Enumerable.Range(start: 0, count: 24).Select(index => Task.Run(() =>
            {
                SkillAuthoringCoordinator coordinator = index % 2 == 0 ? first : second;
                Assert.IsTrue(condition: coordinator.Update(id: "shared", description: null,
                    instructions: "revision-" + index, toolNames: null).Success);
            })).ToArray();
            await Task.WhenAll(tasks: operations);
            Assert.IsTrue(condition: store.TryLoad(id: "shared", record: out SkillRecord persisted));
            Assert.AreEqual(expected: operations.Length, actual: persisted.Version);
            Assert.AreEqual(expected: persisted.Instructions, actual: catalog.Get(name: "shared").Instructions);
        }
    }
}

#if UNITY_5_3_OR_NEWER
namespace CoreAI.Tests.EditMode
{
    using Infrastructure.Llm;

    /// <summary>File commit failures and cross-instance ordering must not lose authored skills.</summary>
    public sealed class FileSkillStoreEditModeTests
    {
        private string _directory;

        [TestCase(arg1: "guide", arg2: "guide", arg3: false)]
        [TestCase(arg1: "guide", arg2: "guide", arg3: true)]
        public void RevisionIdentity_RecreationRetainsOriginalAcrossCaseAndRestart(
            string originalId, string recreatedId, bool restartBeforeRecreate)
        {
            using FileSkillStore store = new(rootDirectory: _directory);
            using FileSkillStore reopenedStore = new(rootDirectory: _directory);
            MemoryLuaScriptVersionStore versions = new();
            SkillAuthoringCoordinator coordinator = new(catalog: new MutableSkillCatalog(), store: store,
                versionStore: versions, _ => null);
            Assert.IsTrue(condition: coordinator.Create(id: originalId, description: "", instructions: "original body",
                toolNames: Array.Empty<string>()).Success);
            Assert.IsTrue(condition: versions.TryGetSnapshot(scriptKey: "skill:" + originalId,
                snapshot: out LuaScriptVersionRecord original));
            Assert.IsTrue(condition: coordinator.Delete(id: recreatedId).Success);
            CollectionAssert.AreEqual(expected: original.History, actual: coordinator.ListRevisions(id: recreatedId),
                message: "Deletion must not hide history when callers use another casing.");
            if (restartBeforeRecreate)
            {
                coordinator =
                    new SkillAuthoringCoordinator(catalog: new MutableSkillCatalog(), store: reopenedStore,
                        versionStore: versions, _ => null);
                Assert.AreEqual(expected: 0, actual: coordinator.RehydrateFromStore());
            }

            SkillAuthoringResult recreated =
                coordinator.Create(id: recreatedId, description: "", instructions: "recreated body",
                    toolNames: Array.Empty<string>());
            Assert.IsTrue(condition: recreated.Success, message: recreated.Message);
            Assert.IsTrue(condition: recreated.RevisionRecorded == true);
            using FileSkillStore finalStore = new(rootDirectory: _directory);
            SkillAuthoringCoordinator restarted = new(catalog: new MutableSkillCatalog(), store: finalStore,
                versionStore: versions, _ => null);
            Assert.AreEqual(expected: 1, actual: restarted.RehydrateFromStore());
            SkillAuthoringResult updated = restarted.Update(id: originalId, description: null,
                instructions: "updated body", toolNames: null);
            Assert.IsTrue(condition: updated.Success, message: updated.Message);
            Assert.IsTrue(condition: updated.RevisionRecorded == true);
            CollectionAssert.AreEquivalent(expected: new[] { "skill:" + originalId }, actual: versions.GetKnownKeys());
            Assert.IsTrue(condition: versions.TryGetSnapshot(scriptKey: "skill:" + originalId,
                snapshot: out LuaScriptVersionRecord final));
            Assert.AreEqual(expected: original.OriginalLua, actual: final.OriginalLua);
            StringAssert.Contains(expected: "updated body", actual: final.CurrentLua);
            Assert.IsTrue(condition: final.History.Any(revision => revision.Source.Contains(value: "recreated body")));
            Assert.IsTrue(condition: final.History.Any(revision => revision.Source.Contains(value: "original body")));
            CollectionAssert.AreEqual(expected: final.History, actual: restarted.ListRevisions(id: recreatedId));
        }


        [TestCase(arg1: "greet", arg2: "GREET")]
        [TestCase(arg1: "a:b", arg2: "A:B")]
        public void MixedCaseIdentity_UpdatesAndDeletesOneDurableRecord(string id, string alias)
        {
            using FileSkillStore first = new(rootDirectory: _directory);
            using FileSkillStore second = new(rootDirectory: _directory + Path.DirectorySeparatorChar);
            first.Save(record: new SkillRecord(id: id, description: "initial", instructions: "original",
                toolNames: null));
            string originalPath = Directory.GetFiles(path: _directory, searchPattern: "*.json").Single();
            second.Mutate(id: alias, current => SkillStoreMutation<bool>.SaveRecord(
                record: new SkillRecord(id: current.Id, description: "updated", instructions: "replacement",
                    toolNames: null, version: current.Version + 1), result: true));
            Assert.AreEqual(expected: originalPath,
                actual: Directory.GetFiles(path: _directory, searchPattern: "*.json").Single(),
                message: "An alias must resolve the same durable path, not rename it on each operation.");
            Assert.IsTrue(condition: first.TryLoad(id: id, record: out SkillRecord updated));
            Assert.AreEqual(expected: "replacement", actual: updated.Instructions);
            Assert.AreEqual(expected: 1, actual: updated.Version);
            Assert.AreEqual(expected: id, actual: updated.Id,
                message: "Public display identity must survive normalization of the file key.");
            Assert.AreEqual(expected: 1, actual: Directory.GetFiles(path: _directory, searchPattern: "*.json").Length);
            second.Delete(id: alias);
            using FileSkillStore restarted = new(rootDirectory: _directory);
            Assert.IsFalse(condition: restarted.TryLoad(id: id, record: out _));
            Assert.IsEmpty(collection: restarted.List());
            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.json"));
        }

        [Test]
        public void DistinctUnicodeIdentities_RemainIndependentAcrossSaveRestartAndDelete()
        {
            const string firstId = "\u017f";
            const string secondId = "S";
            Assert.IsFalse(condition: StringComparer.OrdinalIgnoreCase.Equals(x: firstId, y: secondId));
            using (FileSkillStore store = new(rootDirectory: _directory))
            {
                store.Save(record: new SkillRecord(id: firstId, description: "", instructions: "first body",
                    toolNames: null));
                store.Save(record: new SkillRecord(id: secondId, description: "", instructions: "second body",
                    toolNames: null));
                Assert.AreEqual(expected: 2, actual: store.List().Count);
            }

            using FileSkillStore restarted = new(rootDirectory: _directory);
            Assert.IsTrue(condition: restarted.TryLoad(id: firstId, record: out SkillRecord first));
            Assert.IsTrue(condition: restarted.TryLoad(id: secondId, record: out SkillRecord second));
            Assert.AreEqual(expected: "first body", actual: first.Instructions);
            Assert.AreEqual(expected: "second body", actual: second.Instructions);
            restarted.Delete(id: "s");
            Assert.IsTrue(condition: restarted.TryLoad(id: firstId, record: out SkillRecord preserved));
            Assert.AreEqual(expected: first.Instructions, actual: preserved.Instructions);
            Assert.IsFalse(condition: restarted.TryLoad(id: secondId, record: out _));
        }

        [Test]
        public void OccupiedCanonicalDestination_WithForeignIdentityRejectsWriteWithoutDataLoss()
        {
            using FileSkillStore store = new(rootDirectory: _directory);
            store.Save(record: new SkillRecord(id: "guide", description: "", instructions: "original",
                toolNames: null));
            string path = Directory.GetFiles(path: _directory, searchPattern: "*.json").Single();
            string foreignJson = JsonConvert.SerializeObject(value: new SkillRecord(id: "foreign", description: "",
                instructions: "preserve me", toolNames: null));
            File.WriteAllText(path: path, contents: foreignJson);
            Assert.Throws<InvalidDataException>(() =>
                store.Save(record: new SkillRecord(id: "guide", description: "", instructions: "replacement",
                    toolNames: null)));
            Assert.AreEqual(expected: foreignJson, actual: File.ReadAllText(path: path));
            Assert.AreEqual(expected: 1, actual: Directory.GetFiles(path: _directory, searchPattern: "*.json").Length);
        }

        [Test]
        public void InvalidUnicodeIdentity_CannotOverwriteReplacementCharacterIdentity()
        {
            const string validId = "guide\uFFFD";
            using FileSkillStore store = new(rootDirectory: _directory);
            store.Save(record: new SkillRecord(id: validId, description: "", instructions: "original",
                toolNames: null));
            string path = Directory.GetFiles(path: _directory, searchPattern: "*.json").Single();
            string before = File.ReadAllText(path: path);
            Assert.Throws<System.Text.EncoderFallbackException>(() =>
                store.Save(record: new SkillRecord(id: "guide\uD800", description: "", instructions: "replacement",
                    toolNames: null)));
            Assert.AreEqual(expected: before, actual: File.ReadAllText(path: path));
            Assert.IsTrue(condition: store.TryLoad(id: validId, record: out SkillRecord preserved));
            Assert.AreEqual(expected: "original", actual: preserved.Instructions);
        }

        [TestCase(arg1: "greet", arg2: "GREET", arg3: "greet.json")]
        [TestCase(arg1: "a:b", arg2: "A:B", arg3: "a_b_08bd8540.json")]
        [TestCase(arg1: "A:B", arg2: "a:b", arg3: "A_B_4c851f00.json")]
        [TestCase(arg1: "greet", arg2: "GREET",
            arg3: "skill-4c3511f697eed33f27592d5b20acba9fd451018c31ff3d6e7f108042e29da988.json")]
        public void LegacyFile_MigratesWithoutChangingBytesAndDoesNotResurrect(string id, string alias,
            string oldFilename)
        {
            // WHY: these filenames are captured pre-migration wire examples, including the old Windows FNV suffix.
            string legacyPath = Path.Combine(path1: _directory, path2: oldFilename);
            string oldJson = JsonConvert.SerializeObject(value: new SkillRecord(id: id, description: "legacy",
                instructions: "old entry", toolNames: null, version: 7));
            File.WriteAllText(path: legacyPath, contents: oldJson);
            using FileSkillStore store = new(rootDirectory: _directory);
            Assert.IsTrue(condition: store.TryLoad(id: alias, record: out SkillRecord migrated));
            Assert.AreEqual(expected: id, actual: migrated.Id);
            Assert.IsFalse(condition: File.Exists(path: legacyPath));
            string canonicalPath = Directory.GetFiles(path: _directory, searchPattern: "*.json").Single();
            Assert.AreEqual(expected: oldJson, actual: File.ReadAllText(path: canonicalPath));
            store.Save(record: new SkillRecord(id: id, description: "updated", instructions: "updated entry",
                toolNames: null, version: migrated.Version + 1));
            store.Delete(id: alias);
            using FileSkillStore restarted = new(rootDirectory: _directory);
            Assert.IsEmpty(collection: restarted.List());
            Assert.IsFalse(condition: restarted.TryLoad(id: id, record: out _));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public void AmbiguousLegacyRecords_RejectMutationsAndPreserveEveryCopy(bool includeCanonical)
        {
            using FileSkillStore store = new(rootDirectory: _directory);
            if (includeCanonical)
                store.Save(record: new SkillRecord(id: "a:b", description: "", instructions: "canonical",
                    toolNames: null));
            else
                File.WriteAllText(path: Path.Combine(path1: _directory, path2: "a_b_08bd8540.json"),
                    contents: JsonConvert.SerializeObject(value: new SkillRecord(id: "a:b", description: "",
                        instructions: "first legacy", toolNames: null)));
            File.WriteAllText(path: Path.Combine(path1: _directory, path2: "A_B_4c851f00.json"),
                contents: JsonConvert.SerializeObject(value: new SkillRecord(id: "A:B", description: "",
                    instructions: "second legacy", toolNames: null)));
            Dictionary<string, string> before = Directory.GetFiles(path: _directory, searchPattern: "*.json")
                .ToDictionary(path => path, elementSelector: File.ReadAllText);
            Assert.IsFalse(condition: store.TryLoad(id: "a:b", record: out SkillRecord unread));
            Assert.IsNull(anObject: unread);
            Assert.IsEmpty(collection: store.List(),
                message: "Conflicting copies must not publish an arbitrary winner.");
            Assert.Throws<InvalidDataException>(() =>
                store.Save(record: new SkillRecord(id: "a:b", description: "", instructions: "replacement",
                    toolNames: null)));
            Assert.Throws<InvalidDataException>(() => store.Delete(id: "A:B"));
            CollectionAssert.AreEquivalent(expected: before.Keys,
                actual: Directory.GetFiles(path: _directory, searchPattern: "*.json"));
            foreach (KeyValuePair<string, string> entry in before)
                Assert.AreEqual(expected: entry.Value, actual: File.ReadAllText(path: entry.Key));
        }

        [Test]
        public void FailedLegacyRename_PreservesBytesAndReportsNoLoadedRecord()
        {
            if (Path.DirectorySeparatorChar != '\\')
                Assert.Ignore(message: "Windows sharing rules inject the rename failure.");
            string legacyPath = Path.Combine(path1: _directory, path2: "greet.json");
            string original = JsonConvert.SerializeObject(value: new SkillRecord(id: "greet", description: "",
                instructions: "original", toolNames: null));
            File.WriteAllText(path: legacyPath, contents: original);
            using FileSkillStore store = new(rootDirectory: _directory);
            using (FileStream held = new(path: legacyPath, mode: FileMode.Open, access: FileAccess.Read,
                       share: FileShare.Read))
            {
                Assert.IsFalse(condition: store.TryLoad(id: "GREET", record: out SkillRecord unread));
                Assert.IsNull(anObject: unread);
                Assert.Catch<IOException>(() =>
                    store.Save(record: new SkillRecord(id: "greet", description: "", instructions: "replacement",
                        toolNames: null)));
                Assert.AreEqual(expected: original, actual: File.ReadAllText(path: legacyPath));
                Assert.AreEqual(expected: 1,
                    actual: Directory.GetFiles(path: _directory, searchPattern: "*.json").Length);
            }

            Assert.IsTrue(condition: store.TryLoad(id: "GREET", record: out SkillRecord restored));
            Assert.AreEqual(expected: "original", actual: restored.Instructions);
        }

        [Test]
        public void MultiFileSkill_FileRestartPreservesReferenceAndMainOnlyUpdate()
        {
            MutableSkillCatalog catalog = new();
            SkillSet original = SkillSet.FromTextParts(name: "guide", description: "initial",
                namedParts: new KeyValuePair<string, string>[]
                {
                    new(key: "SKILL.md", value: "Main instructions"),
                    new(key: "references/api.md", value: "Reference instructions")
                });
            using (FileSkillStore store = new(rootDirectory: _directory))
            {
                store.Save(record: new SkillRecord(id: original.Name, description: original.Description,
                    instructions: original.Instructions,
                    toolNames: original.ToolNames, sections: original.Sections));
                SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store, versionStore: null,
                    _ => null);
                Assert.AreEqual(expected: 1, actual: coordinator.RehydrateFromStore());
                Assert.IsTrue(condition: coordinator
                    .Update(id: "GUIDE", description: "description", instructions: null, toolNames: null).Success);
                Assert.IsTrue(condition: coordinator
                    .Update(id: "guide", description: null, instructions: "New entry", toolNames: null).Success);
            }

            using FileSkillStore restartedStore = new(rootDirectory: _directory);
            MutableSkillCatalog restartedCatalog = new();
            SkillAuthoringCoordinator restarted = new(catalog: restartedCatalog, store: restartedStore,
                versionStore: null, _ => null);
            Assert.AreEqual(expected: 1, actual: restarted.RehydrateFromStore());
            Assert.IsTrue(condition: restartedCatalog.Get(name: "guide")
                .TryGetSection(sectionName: "SKILL.md", section: out SkillSection entry));
            Assert.AreEqual(expected: "New entry", actual: entry.Content);
            JObject reference =
                JObject.Parse(json: ReadSkillLlmTool.ReadSkillJson(skills: restartedCatalog, skillName: "guide",
                    section: "references/api.md"));
            Assert.AreEqual(expected: original.Sections[index: 1].Content,
                actual: (string)reference[propertyName: "instructions"]);
            JObject all =
                JObject.Parse(json: ReadSkillLlmTool.ReadSkillJson(skills: restartedCatalog, skillName: "guide",
                    all: true));
            StringAssert.Contains(expected: original.Sections[index: 1].Content,
                actual: (string)all[propertyName: "instructions"]);
        }

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(path1: Path.GetTempPath(),
                path2: "coreai-skills-" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _directory)) Directory.Delete(path: _directory, recursive: true);
        }

        [TestCase(arg: "broken JSON")]
        [TestCase(arg: "null")]
        [TestCase(arg: "{}")]
        [TestCase(arg: "{\"Id\":\"another\",\"Instructions\":\"existing\"}")]
        public void CorruptExistingRecord_RejectsEveryWriteWithoutChangingBytes(string corrupt)
        {
            string path = Path.Combine(path1: _directory, path2: "skill.json");
            File.WriteAllText(path: path, contents: corrupt);
            using FileSkillStore store = new(rootDirectory: _directory);
            bool invoked = false;
            Assert.Throws<InvalidDataException>(() => store.Mutate(id: "skill", current =>
            {
                invoked = true;
                return SkillStoreMutation<bool>.SaveRecord(
                    record: new SkillRecord(id: "skill", description: "", instructions: "replacement", toolNames: null),
                    result: true);
            }));
            Assert.IsFalse(condition: invoked);
            Assert.Throws<InvalidDataException>(() =>
                store.Save(record: new SkillRecord(id: "skill", description: "", instructions: "replacement",
                    toolNames: null)));
            Assert.Throws<InvalidDataException>(() => store.Delete(id: "skill"));
            Assert.AreEqual(expected: corrupt, actual: File.ReadAllText(path: path));
        }

        [Test]
        public void UnreadableRecord_RejectsMutationBeforeInvokingCallback()
        {
            using FileSkillStore store = new(rootDirectory: _directory);
            store.Save(record: new SkillRecord(id: "skill", description: "", instructions: "original",
                toolNames: null));
            string path = Directory.GetFiles(path: _directory, searchPattern: "*.json").Single();
            bool invoked = false;
            using (FileStream held = new(path: path, mode: FileMode.Open, access: FileAccess.ReadWrite,
                       share: FileShare.None))
            {
                Assert.Catch<IOException>(() => store.Mutate(id: "skill", current =>
                {
                    invoked = true;
                    return SkillStoreMutation<bool>.DeleteRecord(result: true);
                }));
            }

            Assert.IsFalse(condition: invoked);
            Assert.IsTrue(condition: store.TryLoad(id: "skill", record: out SkillRecord preserved));
            Assert.AreEqual(expected: "original", actual: preserved.Instructions);
        }

        [Test]
        public void FailedFileReplacement_PreservesDiskAndLiveCatalog()
        {
            if (Path.DirectorySeparatorChar != '\\')
                Assert.Ignore(message: "Windows sharing rules provide the injected replacement failure.");
            using FileSkillStore store = new(rootDirectory: _directory);
            MutableSkillCatalog catalog = new();
            SkillAuthoringCoordinator coordinator = new(catalog: catalog, store: store, versionStore: null, _ => null);
            coordinator.Create(id: "skill", description: "", instructions: "original",
                toolNames: Array.Empty<string>());
            string path = Directory.GetFiles(path: _directory, searchPattern: "*.json").Single();
            string before = File.ReadAllText(path: path);
            using (FileStream held = new(path: path, mode: FileMode.Open, access: FileAccess.Read,
                       share: FileShare.Read))
            {
                Assert.Catch<IOException>(() =>
                    coordinator.Update(id: "skill", description: null, instructions: "replacement", toolNames: null));
            }

            Assert.AreEqual(expected: before, actual: File.ReadAllText(path: path));
            Assert.AreEqual(expected: "original", actual: catalog.Get(name: "skill").Instructions);
            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.tmp"));
        }

        [Test]
        public async Task TwoInstances_CommitAndPublishInTheSameOrder()
        {
            using FileSkillStore first = new(rootDirectory: _directory);
            string alias = Path.DirectorySeparatorChar == '\\' ? _directory.ToUpperInvariant() : _directory;
            using FileSkillStore second = new(rootDirectory: alias);
            first.Save(record: new SkillRecord(id: "skill", description: "", instructions: "initial", toolNames: null));
            ConcurrentQueue<int> published = new();
            Task[] operations = Enumerable.Range(start: 0, count: 24).Select(index => Task.Run(() =>
            {
                FileSkillStore store = index % 2 == 0 ? first : second;
                string id = index % 2 == 0 ? "skill" : "SKILL";
                store.MutateAndPublish(id: id, current =>
                {
                    SkillRecord next = new(id: id, description: "", instructions: "revision-" + index, toolNames: null,
                        version: current.Version + 1);
                    return SkillStoreMutation<int>.SaveRecord(record: next, result: next.Version);
                }, version => published.Enqueue(item: version));
            })).ToArray();
            await Task.WhenAll(tasks: operations);
            CollectionAssert.AreEqual(expected: Enumerable.Range(start: 1, count: operations.Length),
                actual: published.ToArray());
            Assert.IsTrue(condition: first.TryLoad(id: "skill", record: out SkillRecord record));
            Assert.AreEqual(expected: operations.Length, actual: record.Version);
            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.tmp"));
        }

        [Test]
        public async Task TwoCatalogsSharingFiles_KeepOrderedRevisionsWithoutDeadlock()
        {
            using FileSkillStore firstStore = new(rootDirectory: _directory);
            using FileSkillStore secondStore = new(rootDirectory: _directory);
            MutableSkillCatalog firstCatalog = new();
            MutableSkillCatalog secondCatalog = new();
            SkillAuthoringCoordinator first = new(catalog: firstCatalog, store: firstStore, versionStore: null,
                _ => null);
            SkillAuthoringCoordinator second = new(catalog: secondCatalog, store: secondStore, versionStore: null,
                _ => null);
            first.Create(id: "skill", description: "", instructions: "initial", toolNames: Array.Empty<string>());
            second.RehydrateFromStore();
            Task<SkillAuthoringResult>[] operations = Enumerable.Range(start: 0, count: 24).Select(index =>
                Task.Run(() =>
                    (index % 2 == 0 ? first : second).Update(id: "skill", description: null,
                        instructions: "revision-" + index, toolNames: null))).ToArray();
            SkillAuthoringResult[] results = await Task.WhenAll(tasks: operations);
            Assert.IsTrue(condition: results.All(result => result.Success));
            CollectionAssert.AreEqual(expected: Enumerable.Range(start: 1, count: operations.Length),
                actual: results.Select(result => result.Record.Version).OrderBy(version => version));
            for (int parity = 0; parity < 2; parity++)
            {
                SkillAuthoringResult last = results.Where((result, index) => index % 2 == parity)
                    .OrderByDescending(result => result.Record.Version).First();
                MutableSkillCatalog catalog = parity == 0 ? firstCatalog : secondCatalog;
                Assert.AreEqual(expected: last.Record.Instructions, actual: catalog.Get(name: "skill").Instructions);
            }

            Assert.IsTrue(condition: firstStore.TryLoad(id: "skill", record: out SkillRecord stored));
            Assert.AreEqual(expected: results.Max(result => result.Record.Version), actual: stored.Version);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task SaveAndDelete_WaitForOtherInstancesCommittedPublication(bool delete)
        {
            using FileSkillStore first = new(rootDirectory: _directory);
            using FileSkillStore second = new(rootDirectory: _directory);
            using ManualResetEventSlim entered = new();
            using ManualResetEventSlim release = new();
            using ManualResetEventSlim secondStarted = new();
            first.Save(record: new SkillRecord(id: "skill", description: "", instructions: "original",
                toolNames: null));
            Task firstTask = Task.Run(() => first.MutateAndPublish(id: "skill", current =>
                SkillStoreMutation<bool>.SaveRecord(
                    record: new SkillRecord(id: "skill", description: "", instructions: "committed", toolNames: null),
                    result: true), _ =>
            {
                // WHY: deliberately pause publication to expose a write that bypasses the shared key gate.
                entered.Set();
                if (!release.Wait(timeout: TimeSpan.FromSeconds(value: 5)))
                    throw new TimeoutException(message: "Test release was not signalled.");
            }));
            Task secondTask = null;
            try
            {
                Assert.IsTrue(condition: entered.Wait(timeout: TimeSpan.FromSeconds(value: 5)));
                secondTask = Task.Run(() =>
                {
                    secondStarted.Set();
                    if (delete) second.Delete(id: "skill");
                    else
                        second.Save(record: new SkillRecord(id: "skill", description: "", instructions: "second",
                            toolNames: null));
                });
                Assert.IsTrue(condition: secondStarted.Wait(timeout: TimeSpan.FromSeconds(value: 5)));
                Assert.IsFalse(condition: secondTask.Wait(timeout: TimeSpan.FromMilliseconds(value: 200)),
                    message: "A later write overtook committed publication.");
            }
            finally
            {
                release.Set();
                await firstTask;
                if (secondTask != null) await secondTask;
            }

            Assert.AreEqual(expected: !delete, actual: first.TryLoad(id: "skill", record: out SkillRecord final));
            if (!delete) Assert.AreEqual(expected: "second", actual: final.Instructions);
        }

        [Test]
        public void ReentrantPublication_FailsLoudlyAfterCommitAndReleasesGate()
        {
            using FileSkillStore store = new(rootDirectory: _directory);
            Assert.Throws<SkillStorePublicationException>(() => store.MutateAndPublish(id: "skill", _ =>
                    SkillStoreMutation<bool>.SaveRecord(
                        record: new SkillRecord(id: "skill", description: "", instructions: "committed",
                            toolNames: null), result: true),
                committed => store.TryLoad(id: "skill", record: out _)));
            Assert.IsTrue(condition: store.TryLoad(id: "skill", record: out SkillRecord record));
            Assert.AreEqual(expected: "committed", actual: record.Instructions);
            store.Delete(id: "skill");
            Assert.IsFalse(condition: store.TryLoad(id: "skill", record: out _));
        }
    }
}
#endif
