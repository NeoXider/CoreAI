using System.Collections.Generic;
using System.Linq;
using CoreAI.Ai;
using CoreAI.Session;
using NUnit.Framework;
#if !COREAI_PORTABLE_TESTS
using UnityEngine;
#endif

namespace CoreAI.Tests.EditMode
{
    public sealed class AgentRolesAndPromptsTests
    {
        [Test]
        public void BuiltInAgentRoleIds_AllBuiltInRoles_MatchesConstants()
        {
            CollectionAssert.AreEquivalent(
                expected: new[]
                {
                    BuiltInAgentRoleIds.Agent,
                    BuiltInAgentRoleIds.Analyzer,
                    BuiltInAgentRoleIds.AiNpc,
                    BuiltInAgentRoleIds.PlainChat,
                    BuiltInAgentRoleIds.SmartChat
                },
                actual: BuiltInAgentRoleIds.AllBuiltInRoles.ToArray());
            CollectionAssert.AreEquivalent(expected: new[] { ExampleAgentRoleIds.Creator },
                actual: ExampleAgentRoleIds.All.ToArray(), message: "the example pack is one small documented role");
        }

        [Test]
        public void BuiltInDefaultSystemPrompts_AllRoles_NonEmptyAndDistinct()
        {
            BuiltInDefaultAgentSystemPromptProvider provider = new();
            List<string> texts = new();
            foreach (string role in BuiltInAgentRoleIds.AllBuiltInRoles)
            {
                Assert.IsTrue(condition: provider.TryGetSystemPrompt(roleId: role, systemPrompt: out string sys),
                    message: role);
                Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: sys), message: role);
                StringAssert.Contains(expected: "You are", actual: sys, message: role);
                texts.Add(item: sys.Trim());
            }

            Assert.AreEqual(expected: texts.Count, actual: texts.Distinct().Count(),
                message: "Role prompts must all differ from one another.");
        }

        [Test]
        public void AiPromptComposer_AllBuiltInRoles_GetSystemPrompt()
        {
            BuiltInDefaultAgentSystemPromptProvider provider = new();
            NoAgentUserPromptTemplateProvider noUser = new();
            AiPromptComposer composer = new(systemPrompts: provider, userTemplates: noUser,
                luaScriptVersions: new NullLuaScriptVersionStore());
            foreach (string role in BuiltInAgentRoleIds.AllBuiltInRoles)
            {
                string s = composer.GetSystemPrompt(roleId: role);
                Assert.IsFalse(condition: string.IsNullOrWhiteSpace(value: s), message: role);
            }
        }

        [Test]
        public void BuiltInAgentPrompt_PointsAtSkillsAndOmitsWorldBuildPrimitives()
        {
            BuiltInDefaultAgentSystemPromptProvider provider = new();

            Assert.IsTrue(condition: provider.TryGetSystemPrompt(roleId: BuiltInAgentRoleIds.Agent,
                systemPrompt: out string prompt));
            StringAssert.Contains(expected: "read_skill('Rbx API')", actual: prompt);
            StringAssert.Contains(expected: "read_skill('Full Lua')", actual: prompt);
            // WHY: the Agent builds through the Rbx/Lua surface, not the retired coreai_world_* helpers.
            StringAssert.Contains(expected: "Use Roblox Lua", actual: prompt);
            StringAssert.Contains(expected: "workspace", actual: prompt);
            // The Agent builds via the Rbx surface; the low-level WorldEdit build primitives
            // are no longer registered for it and must not be advertised.
            Assert.IsFalse(condition: prompt.Contains(value: "coreai_world_spawn"));
            Assert.IsFalse(condition: prompt.Contains(value: "coreai_world_change"));
            Assert.IsFalse(condition: prompt.Contains(value: "coreai_world_set_color"));
            Assert.IsFalse(condition: prompt.Contains(value: "coreai_world_destroy"));
            Assert.IsFalse(condition: prompt.Contains(value: "unity_list_objects"));
            Assert.IsFalse(condition: prompt.Contains(value: "unity_set_member"));
            // WHY: the Sprint rewrite dropped the literal "Success/Output/Error" from the Agent prompt; script
            // outcome reporting now lives in the Full Lua skill (read_skill('Full Lua') above), while this prompt
            // tells the Agent to repair failures from the tool error and draft path and to verify live results.
            StringAssert.Contains(expected: "Repair failures in place using the tool error and draft path.",
                actual: prompt);
            StringAssert.Contains(expected: "game.enemies", actual: prompt);
            StringAssert.Contains(expected: "GameObject.Find", actual: prompt);
            Assert.IsFalse(condition: prompt.Contains(value: "Light.intensity"));
            Assert.IsFalse(condition: prompt.Contains(value: "unity_create_primitive"));
        }

#if !COREAI_PORTABLE_TESTS
        /// <summary>
        /// The Resources layer is the CONSUMER's override slot and is chained ahead of the built-in
        /// prompts, so a default prompt shipped there permanently shadows its C# const: edits to the
        /// const would then never reach a Unity host. Shipping such a copy once let the Agent
        /// prompt drift silently (the shipped text lost the "answer plain questions directly, do NOT
        /// call read_skill" rule), which is what this test exists to prevent recurring.
        /// </summary>
        [Test]
        public void NoBuiltInRolePromptIsShadowedByAShippedResourceCopy()
        {
            foreach (string roleId in BuiltInAgentRoleIds.AllBuiltInRoles)
            {
                TextAsset shipped = Resources.Load<TextAsset>(path: "AgentPrompts/System/" + roleId);
                Assert.IsNull(anObject: shipped,
                    message: $"Resources/AgentPrompts/System/{roleId}.txt ships a copy of a built-in prompt and " +
                             "shadows BuiltInAgentSystemPromptTexts. Edit the C# const instead and delete the asset.");
            }
        }

#endif

        [Test]
        public void AiPromptComposer_AllBuiltInRoles_BuildUserPayload()
        {
            BuiltInDefaultAgentSystemPromptProvider provider = new();
            NoAgentUserPromptTemplateProvider noUser = new();
            AiPromptComposer composer = new(systemPrompts: provider, userTemplates: noUser,
                luaScriptVersions: new NullLuaScriptVersionStore());
            GameSessionSnapshot snap = new();
            snap.Telemetry[key: "wave"] = "3";
            snap.Telemetry[key: "mode"] = "arena";
            snap.Telemetry[key: "party"] = "2";
            foreach (string role in BuiltInAgentRoleIds.AllBuiltInRoles)
            {
                string u = composer.BuildUserPayload(snap: snap,
                    task: new AiTaskRequest { RoleId = role, Hint = "test" });
                StringAssert.Contains(expected: "\"telemetry\":{", actual: u);
                StringAssert.Contains(expected: "\"wave\":\"3\"", actual: u);
                StringAssert.Contains(expected: "\"mode\":\"arena\"", actual: u);
                StringAssert.Contains(expected: "\"party\":\"2\"", actual: u);
                StringAssert.Contains(expected: "\"hint\":\"test\"", actual: u);
            }
        }

        [Test]
        public void AiPromptComposer_UserTemplate_ReplacesTelemetryPlaceholders()
        {
            BuiltInDefaultAgentSystemPromptProvider sys = new();
            FixedUserTemplateProvider user = new(template: "w={wave} m={mode} hint={hint}");
            AiPromptComposer composer = new(systemPrompts: sys, userTemplates: user,
                luaScriptVersions: new NullLuaScriptVersionStore());
            GameSessionSnapshot snap = new();
            snap.Telemetry[key: "wave"] = "7";
            snap.Telemetry[key: "mode"] = "solo";
            string u = composer.BuildUserPayload(snap: snap,
                task: new AiTaskRequest { RoleId = ExampleAgentRoleIds.Creator, Hint = "go" });
            Assert.AreEqual(expected: "w=7 m=solo hint=go", actual: u);
        }

        private sealed class FixedUserTemplateProvider : IAgentUserPromptTemplateProvider
        {
            private readonly string _template;

            public FixedUserTemplateProvider(string template)
            {
                _template = template;
            }

            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = _template;
                return true;
            }
        }

        private static readonly string[] AllRoleIdCases = BuiltInAgentRoleIds.AllBuiltInRoles.ToArray();

        [TestCaseSource(sourceName: nameof(AllRoleIdCases))]
        public void StubLlmClient_EachBuiltInRole_ReturnsOk(string roleId)
        {
            StubLlmClient client = new();
            LlmCompletionResult r = client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = roleId,
                SystemPrompt = "sys",
                UserPayload = "payload"
            }).GetAwaiter().GetResult();
            Assert.IsTrue(condition: r.Ok, message: roleId);
            Assert.IsFalse(condition: string.IsNullOrEmpty(value: r.Content), message: roleId);
            if (roleId == BuiltInAgentRoleIds.PlainChat ||
                roleId == BuiltInAgentRoleIds.SmartChat ||
                roleId == BuiltInAgentRoleIds.AiNpc)
            {
                StringAssert.StartsWith(expected: "[stub]", actual: r.Content);
                StringAssert.Contains(expected: "offline", actual: r.Content.ToLowerInvariant());
            }
            else if (roleId == BuiltInAgentRoleIds.Agent)
            {
                StringAssert.Contains(expected: "```lua", actual: r.Content, message: roleId);
                StringAssert.Contains(expected: "report('stub:", actual: r.Content, message: roleId);
            }
            else
            {
                StringAssert.Contains(expected: "ApplyWaveModifier", actual: r.Content);
                StringAssert.Contains(expected: "\"agentRole\":\"" + roleId + "\"", actual: r.Content);
            }
        }
    }
}
