using CoreAI.Ai;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// The chat's default role: the Agent once the Lua tools are composed, SmartChat without them; a chat selector
    /// built over that default follows it until the player picks a role.
    /// </summary>
    public sealed class DefaultChatRoleEditModeTests
    {
        [Test]
        public void TheDefault_IsTheAgent_OnlyWithTheLuaTools()
        {
            AgentMemoryPolicy policy = new();

            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: DefaultChatRole.For(policy: policy),
                message: "no world tools: a talking assistant");
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: DefaultChatRole.For(policy: null));

            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                tool: AgentRoleTestHarness.Stub(name: "execute_lua"));

            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: DefaultChatRole.For(policy: policy));
        }

        [Test]
        public void ALazySelector_FollowsTheDefault_UntilThePlayerPicks()
        {
            AgentMemoryPolicy policy = new();
            ChatAgentSelector selector = new(defaultRoleId: () => DefaultChatRole.For(policy: policy));

            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: selector.ActiveRoleId);
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                tool: AgentRoleTestHarness.Stub(name: "execute_lua"));
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: selector.ActiveRoleId,
                message: "the Lua tools a later scope registers move the default");

            Assert.IsTrue(condition: selector.TrySelect(roleId: "PlainChat", selectedRoleId: out string picked));
            Assert.AreEqual(expected: "PlainChat", actual: picked);
            Assert.AreEqual(expected: "PlainChat", actual: selector.ActiveRoleId, message: "the player's pick stays");
        }
    }
}
