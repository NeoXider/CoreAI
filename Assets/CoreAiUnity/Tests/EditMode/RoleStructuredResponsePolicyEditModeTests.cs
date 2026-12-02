using NUnit.Framework;
using CoreAI.Ai;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Tests structured LLM response validation for all built-in roles.
    /// </summary>
    [TestFixture]
    public class RoleStructuredResponsePolicyEditModeTests
    {
        private CompositeRoleStructuredResponsePolicy _composite;

        /// <summary>A game's own role that registers the numeric JSON policy.</summary>
        private const string Crafting = "Crafting";

        [SetUp]
        public void SetUp()
        {
            _composite = new CompositeRoleStructuredResponsePolicy();
            _composite.RegisterPolicy(roleId: Crafting, policy: new NumericJsonResponsePolicy(roleId: Crafting));
        }

        [TestCase(arg1: "Creator", arg2: "{not json}")]
        [TestCase(arg1: "Creator", arg2: "{'command': 1}")]
        [TestCase(arg1: "Creator", arg2: "{command: 1}")]
        [TestCase(arg1: "Creator", arg2: "{\"command\": 1,}")]
        [TestCase(arg1: Crafting, arg2: "{\"gravity\": NaN}")]
        [TestCase(arg1: "Creator", arg2: "{\"command\": 1 garbage}")]
        [TestCase(arg1: "Creator", arg2: "{\"command\": 1} trailing")]
        [TestCase(arg1: "Creator", arg2: "{\"command\": 1}{\"command\": 2}")]
        [TestCase(arg1: "Creator", arg2: "```json\n{\"command\": 1}\n``` trailing")]
        [TestCase(arg1: Crafting, arg2: "{\"damage\": 1 garbage}")]
        [TestCase(arg1: "Analyzer", arg2: "{\"metric\": broken}")]
        [TestCase(arg1: "Analyzer", arg2: "{\"description\": \"metric\"}")]
        [TestCase(arg1: "Analyzer", arg2: "{\"description\": \"status\"}")]
        public void StructuredPolicy_MalformedOrMisleadingContent_IsRejected(string roleId, string content)
        {
            Assert.IsFalse(
                condition: _composite.TryValidate(roleId: roleId, rawContent: content,
                    failureReason: out string reason), message: reason);
        }

        [TestCase(arg: "-9.81")]
        [TestCase(arg: "0")]
        [TestCase(arg: "-2e-3")]
        public void NumericJson_ValidNumericJson_IsAccepted(string numericLiteral)
        {
            Assert.IsTrue(
                condition: _composite.TryValidate(roleId: Crafting,
                    rawContent: "{\"gravity\": " + numericLiteral + "}", failureReason: out string reason),
                message: reason);
        }

        [TestCase(arg1: "Creator", arg2: "{\"command\": \"a } and \\\"quoted\\\" { value\"}")]
        [TestCase(arg1: "Creator", arg2: "Here is the command:\n{\"command\": \"a } value\"}")]
        [TestCase(arg1: "Analyzer", arg2: "```json\n{\"metrics\": {\"value\": -1}}\n```")]
        public void StructuredPolicy_ValidObjectWithSupportedWrapper_IsAccepted(string roleId, string content)
        {
            Assert.IsTrue(
                condition: _composite.TryValidate(roleId: roleId, rawContent: content,
                    failureReason: out string reason), message: reason);
        }

        #region AgentResponsePolicy Tests

        [Test]
        public void Agent_ValidLuaCodeBlock_ReturnsTrue()
        {
            string content = @"Here's the code:
```lua
function add(a, b)
    return a + b
end
```";
            Assert.IsTrue(condition: _composite.ShouldValidate(roleId: "Agent"));
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "Agent", rawContent: content,
                failureReason: out _));
        }

        [Test]
        public void Agent_PlainText_ReturnsTrue()
        {
            // AgentResponsePolicy now lets any text through,
            // because tool calls are handled separately by the MEAI pipeline.
            string content = "Sure, I can help with that. Here's what you should do...";
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "Agent", rawContent: content,
                failureReason: out _));
        }

        [Test]
        public void Agent_JsonWithExecuteLua_ReturnsTrue()
        {
            string content = @"{""execute_lua"": ""function add(a,b) return a+b end""}";
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "Agent", rawContent: content,
                failureReason: out _));
        }

        [Test]
        public void Agent_EmptyResponse_ReturnsFalse()
        {
            Assert.IsFalse(condition: _composite.TryValidate(roleId: "Agent", rawContent: "",
                failureReason: out string reason));
            StringAssert.Contains(expected: "empty", actual: reason);
        }

        #endregion

        #region NumericJsonResponsePolicy Tests

        [Test]
        public void NumericJson_ValidJsonWithNumbers_ReturnsTrue()
        {
            string content = @"{""damage"": 42.5, ""armor"": 10, ""resist"": 0.25}";
            Assert.IsTrue(condition: _composite.ShouldValidate(roleId: Crafting));
            Assert.IsTrue(condition: _composite.TryValidate(roleId: Crafting, rawContent: content,
                failureReason: out _));
        }

        [Test]
        public void NumericJson_PlainText_ReturnsFalse()
        {
            string content = "I think we should increase damage by 20%.";
            Assert.IsFalse(condition: _composite.TryValidate(roleId: Crafting, rawContent: content,
                failureReason: out string reason));
            StringAssert.Contains(expected: "Expected JSON", actual: reason);
        }

        [Test]
        public void NumericJson_JsonWithoutNumbers_ReturnsFalse()
        {
            string content = @"{""name"": ""sword"", ""type"": ""weapon""}";
            Assert.IsFalse(condition: _composite.TryValidate(roleId: Crafting, rawContent: content,
                failureReason: out string reason));
            StringAssert.Contains(expected: "numeric", actual: reason);
        }

        #endregion

        #region CreatorResponsePolicy Tests

        [Test]
        public void Creator_ValidJsonObject_ReturnsTrue()
        {
            string content = @"{""commandType"": ""ArenaWavePlan"", ""payload"": {""waveIndex"": 3}}";
            Assert.IsTrue(condition: _composite.ShouldValidate(roleId: "Creator"));
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "Creator", rawContent: content,
                failureReason: out _));
        }

        [Test]
        public void Creator_MarkdownJson_ReturnsTrue()
        {
            string content = @"```json
{""commandType"": ""ArenaWavePlan"", ""payload"": {}}
```";
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "Creator", rawContent: content,
                failureReason: out _));
        }

        [Test]
        public void Creator_PlainText_ReturnsFalse()
        {
            string content = "I'll create a new wave with more enemies.";
            Assert.IsFalse(condition: _composite.TryValidate(roleId: "Creator", rawContent: content,
                failureReason: out string reason));
            StringAssert.Contains(expected: "Expected JSON", actual: reason);
        }

        #endregion

        #region AnalyzerResponsePolicy Tests

        [Test]
        public void Analyzer_ValidMetricsJson_ReturnsTrue()
        {
            string content = @"{""metric"": ""player_death_rate"", ""value"": 0.35, ""status"": ""balanced""}";
            Assert.IsTrue(condition: _composite.ShouldValidate(roleId: "Analyzer"));
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "Analyzer", rawContent: content,
                failureReason: out _));
        }

        [Test]
        public void Analyzer_RecommendationsJson_ReturnsTrue()
        {
            string content =
                @"{""recommendation"": ""increase enemy HP by 10%"", ""analysis"": ""players die too fast""}";
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "Analyzer", rawContent: content,
                failureReason: out _));
        }

        [Test]
        public void Analyzer_PlainText_ReturnsFalse()
        {
            string content = "The game seems balanced enough.";
            Assert.IsFalse(condition: _composite.TryValidate(roleId: "Analyzer", rawContent: content,
                failureReason: out string reason));
            StringAssert.Contains(expected: "Expected JSON", actual: reason);
        }

        [Test]
        public void Analyzer_JsonWithoutMetricKeys_ReturnsFalse()
        {
            string content = @"{""name"": ""test"", ""value"": 42}";
            Assert.IsFalse(condition: _composite.TryValidate(roleId: "Analyzer", rawContent: content,
                failureReason: out string reason));
            StringAssert.Contains(expected: "metric", actual: reason);
        }

        #endregion

        #region AINpcResponsePolicy Tests

        [Test]
        public void AINpc_ValidText_ReturnsTrue()
        {
            string content = "Greetings, traveler! What brings you to these lands?";
            Assert.IsTrue(condition: _composite.ShouldValidate(roleId: "AINpc"));
            Assert.IsTrue(
                condition: _composite.TryValidate(roleId: "AINpc", rawContent: content, failureReason: out _));
        }

        [Test]
        public void AINpc_ValidJson_ReturnsTrue()
        {
            string content = @"{""dialogue"": ""Hello!"", ""emotion"": ""happy""}";
            Assert.IsTrue(
                condition: _composite.TryValidate(roleId: "AINpc", rawContent: content, failureReason: out _));
        }

        [Test]
        public void AINpc_EmptyText_ReturnsFalse()
        {
            Assert.IsFalse(condition: _composite.TryValidate(roleId: "AINpc", rawContent: "",
                failureReason: out string reason));
            StringAssert.Contains(expected: "empty", actual: reason);
        }

        #endregion

        #region Freeform chat (PlainChat / SmartChat) policy tests

        [Test]
        public void SmartChat_ShouldNeverValidate_ReturnsFalse()
        {
            Assert.IsFalse(condition: _composite.ShouldValidate(roleId: "SmartChat"));
        }

        [Test]
        public void SmartChat_AnyContent_ReturnsTrue()
        {
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "SmartChat", rawContent: "anything goes",
                failureReason: out _));
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "SmartChat", rawContent: "", failureReason: out _));
            Assert.IsTrue(condition: _composite.TryValidate(roleId: "SmartChat", rawContent: "123",
                failureReason: out _));
        }

        #endregion

        #region CompositePolicy Tests

        [Test]
        public void Composite_UnknownRole_FallbackToNoOp()
        {
            string unknownRoleId = "CustomRole";
            Assert.IsFalse(condition: _composite.ShouldValidate(roleId: unknownRoleId));
            Assert.IsTrue(condition: _composite.TryValidate(roleId: unknownRoleId, rawContent: "anything",
                failureReason: out _));
        }

        [Test]
        public void Composite_RegisterCustomPolicy_UsesCustom()
        {
            string customRoleId = "CustomRole";
            _composite.RegisterPolicy(roleId: customRoleId, policy: new AlwaysFailPolicy());

            Assert.IsTrue(condition: _composite.ShouldValidate(roleId: customRoleId));
            Assert.IsFalse(condition: _composite.TryValidate(roleId: customRoleId, rawContent: "test",
                failureReason: out _));
        }

        [Test]
        public void Composite_GetPolicy_ReturnsCorrectPolicy()
        {
            Assert.IsTrue(condition: _composite.GetPolicy(roleId: "Agent") is AgentResponsePolicy);
            Assert.IsTrue(condition: _composite.GetPolicy(roleId: "Creator") is CreatorResponsePolicy);
            Assert.IsTrue(condition: _composite.GetPolicy(roleId: "SmartChat") is PlayerChatResponsePolicy);
            Assert.IsTrue(condition: _composite.GetPolicy(roleId: "PlainChat") is PlayerChatResponsePolicy);
        }

        #endregion

        #region Helper Policies

        private sealed class AlwaysFailPolicy : IRoleStructuredResponsePolicy
        {
            public bool ShouldValidate(string roleId)
            {
                return true;
            }

            public bool TryValidate(string roleId, string rawContent, out string failureReason)
            {
                failureReason = "Always fails for testing";
                return false;
            }
        }

        #endregion
    }
}
