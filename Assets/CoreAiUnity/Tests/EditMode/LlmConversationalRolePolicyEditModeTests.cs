using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Guards <see cref="LlmConversationalRolePolicy"/> heuristics for offline/stub short replies.
    /// </summary>
    public sealed class LlmConversationalRolePolicyEditModeTests
    {
        [Test]
        public void PlainChat_SmartChat_And_AiNpc_AreConversational()
        {
            Assert.IsTrue(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(
                    roleId: BuiltInAgentRoleIds.PlainChat));
            Assert.IsTrue(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(
                    roleId: BuiltInAgentRoleIds.SmartChat));
            Assert.IsTrue(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(
                    roleId: BuiltInAgentRoleIds.AiNpc));
        }

        [Test]
        public void Teacher_Mentor_Tutor_AreConversational()
        {
            Assert.IsTrue(condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(roleId: "Teacher"));
            Assert.IsTrue(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(
                    roleId: "Host.LessonMentor"));
            Assert.IsTrue(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(roleId: "Game.TutorAI"));
        }

        [Test]
        public void Creator_Agent_Merchant_AreNotConversational()
        {
            Assert.IsFalse(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(
                    roleId: ExampleAgentRoleIds.Creator));
            Assert.IsFalse(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(
                    roleId: BuiltInAgentRoleIds.Agent));
            Assert.IsFalse(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(
                    roleId: "Merchant"));
        }

        [Test]
        public void RoleEndingWithChat_IsConversational()
        {
            Assert.IsTrue(
                condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(roleId: "MyGame.PlayerSideChat"));
        }

        [Test]
        public void Merchant_IsNotTreatedAsChatBySubstring()
        {
            Assert.IsFalse(condition: LlmConversationalRolePolicy.IsConversationalUserFacingRole(roleId: "Merchant"));
        }
    }
}
