using System;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for the strongly-typed <see cref="RoleId"/> wrapper around agent role strings.
    /// </summary>
    public sealed class RoleIdEditModeTests
    {
        [Test]
        public void BuiltInStatics_MatchBuiltInAgentRoleIds()
        {
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Analyzer, actual: RoleId.Analyzer.Value);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: RoleId.Agent.Value);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.AiNpc, actual: RoleId.AiNpc.Value);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.PlainChat, actual: RoleId.PlainChat.Value);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.SmartChat, actual: RoleId.SmartChat.Value);
        }

        [Test]
        public void ImplicitConversions_RoundTripThroughString()
        {
            RoleId fromString = "Blacksmith";
            string backToString = fromString;

            Assert.AreEqual(expected: "Blacksmith", actual: backToString);
            Assert.IsFalse(condition: fromString.IsEmpty);
            Assert.IsFalse(condition: fromString.IsBuiltIn);
            Assert.IsTrue(condition: RoleId.SmartChat.IsBuiltIn);
        }

        [Test]
        public void Equality_IsOrdinalOnValue()
        {
            Assert.AreEqual(expected: new RoleId(value: "SmartChat"), actual: RoleId.SmartChat);
            Assert.IsTrue(condition: new RoleId(value: "A") != new RoleId(value: "a"));
            Assert.AreEqual(expected: RoleId.AiNpc.GetHashCode(),
                actual: new RoleId(value: "AINpc").GetHashCode());
        }

        [Test]
        public void DefaultAndNullString_AreEmptyAndDoNotThrow()
        {
            RoleId fromNull = (string)null;
            RoleId fromBlank = "   ";

            Assert.IsTrue(condition: default(RoleId).IsEmpty);
            Assert.IsTrue(condition: fromNull.IsEmpty);
            Assert.IsTrue(condition: fromBlank.IsEmpty);
            Assert.AreEqual(expected: string.Empty, actual: default(RoleId).Value);
            Assert.AreEqual(expected: string.Empty, actual: default(RoleId).ToString());
        }

        [Test]
        public void Constructor_RejectsEmpty()
        {
            Assert.Throws<ArgumentException>(() => _ = new RoleId(value: null));
            Assert.Throws<ArgumentException>(() => _ = new RoleId(value: "  "));
        }

        [Test]
        public void RoleId_FlowsIntoStringBasedApis()
        {
            // The whole point: existing string-based APIs accept RoleId without overloads.
            AgentBuilder builder = new(roleId: RoleId.AiNpc);
            Assert.IsNotNull(anObject: builder);

            AiTaskRequest request = new() { RoleId = RoleId.SmartChat };
            Assert.AreEqual(expected: "SmartChat", actual: request.RoleId);
        }
    }
}
