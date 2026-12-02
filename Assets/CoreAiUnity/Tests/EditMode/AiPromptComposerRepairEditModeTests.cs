using CoreAI.Ai;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class AiPromptComposerRepairEditModeTests
    {
        [Test]
        public void BuildUserPayload_LongLuaRepairError_ClippedWithCount()
        {
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());
            AiTaskRequest task = new()
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "fix",
                LuaRepairGeneration = 1,
                LuaRepairPreviousCode = new string(c: 'c', count: 1500),
                LuaRepairErrorMessage = new string(c: 'e', count: 700)
            };

            string u = composer.BuildUserPayload(snap: new GameSessionSnapshot(), task: task);

            StringAssert.Contains(expected: "lua_error=" + new string(c: 'e', count: 500) + "…[+200 chars];",
                actual: u);
            StringAssert.Contains(expected: "fix_this_lua=" + new string(c: 'c', count: 1200) + "…[+300 chars]",
                actual: u);
        }

        [Test]
        public void BuildUserPayload_AppendsLuaRepairFields()
        {
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());
            GameSessionSnapshot snap = new();
            AiTaskRequest task = new()
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = "fix",
                LuaRepairGeneration = 2,
                LuaRepairPreviousCode = "return x",
                LuaRepairErrorMessage = "boom"
            };
            string u = composer.BuildUserPayload(snap: snap, task: task);
            StringAssert.Contains(expected: "lua_repair_generation=2", actual: u);
            StringAssert.Contains(expected: "lua_error=boom", actual: u);
            StringAssert.Contains(expected: "fix_this_lua=", actual: u);
        }
    }
}
