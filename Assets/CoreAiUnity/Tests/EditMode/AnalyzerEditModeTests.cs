using NUnit.Framework;
using System.Threading.Tasks;
using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Infrastructure.Ai;
using CoreAI.Session;
using CoreAI.Authority;
using CoreAI.Messaging;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for Analyzer role prompts, telemetry, and response format.
    /// </summary>
    [TestFixture]
    public class AnalyzerEditModeTests
    {
        private AiPromptComposer _promptComposer;
        private StubLlmClient _stubLlm;
        private SessionTelemetryCollector _telemetry;

        [SetUp]
        public void SetUp()
        {
            _promptComposer = new AiPromptComposer(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new StubUserTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore(),
                dataOverlayVersions: null);
            _stubLlm = new StubLlmClient();
            _telemetry = new SessionTelemetryCollector();
        }

        #region System Prompt Tests

        [Test]
        public void Analyzer_SystemPrompt_IsNotEmpty()
        {
            string prompt = _promptComposer.GetSystemPrompt(roleId: "Analyzer");
            Assert.IsNotNull(anObject: prompt);
            Assert.Greater(arg1: prompt.Length, arg2: 50, message: "Analyzer system prompt should be substantial");
        }

        [Test]
        public void Analyzer_SystemPrompt_ContainsAnalysisKeywords()
        {
            string prompt = _promptComposer.GetSystemPrompt(roleId: "Analyzer").ToLowerInvariant();
            StringAssert.Contains(expected: "analy", actual: prompt); // analyze/analysis
            StringAssert.Contains(expected: "telemetry", actual: prompt); // reads telemetry
        }

        [Test]
        public void Analyzer_SystemPrompt_DifferentFromCreator()
        {
            string analyzerPrompt = _promptComposer.GetSystemPrompt(roleId: "Analyzer");
            string creatorPrompt = _promptComposer.GetSystemPrompt(roleId: "Creator");
            Assert.AreNotEqual(expected: analyzerPrompt, actual: creatorPrompt);
        }

        #endregion

        #region Telemetry Tests

        [Test]
        public void Analyzer_ReceivesTelemetry_InUserPayload()
        {
            _telemetry.SetTelemetry(key: "wave", value: 3);
            GameSessionSnapshot snapshot = _telemetry.BuildSnapshot();

            string userPayload = _promptComposer.BuildUserPayload(snap: snapshot, task: new AiTaskRequest
            {
                RoleId = "Analyzer",
                Hint = "Analyze player death rate"
            });

            Assert.IsNotNull(anObject: userPayload);
            Assert.Greater(arg1: userPayload.Length, arg2: 10);
        }

        [Test]
        public void Analyzer_EmptyTelemetry_HandlesGracefully()
        {
            GameSessionSnapshot snapshot = _telemetry.BuildSnapshot();
            string userPayload = _promptComposer.BuildUserPayload(snap: snapshot, task: new AiTaskRequest
            {
                RoleId = "Analyzer",
                Hint = ""
            });

            Assert.IsNotNull(anObject: userPayload);
        }

        #endregion

        #region Response Validation Tests

        [Test]
        public void Analyzer_ResponsePolicy_ValidJson_ReturnsTrue()
        {
            AnalyzerResponsePolicy policy = new();
            string content = @"{""metric"": ""player_death_rate"", ""value"": 0.35, ""status"": ""balanced""}";

            Assert.IsTrue(condition: policy.ShouldValidate(roleId: "Analyzer"));
            Assert.IsTrue(condition: policy.TryValidate(roleId: "Analyzer", rawContent: content, failureReason: out _));
        }

        [Test]
        public void Analyzer_ResponsePolicy_InvalidText_ReturnsFalse()
        {
            AnalyzerResponsePolicy policy = new();
            string content = "The game seems balanced enough.";

            Assert.IsFalse(condition: policy.TryValidate(roleId: "Analyzer", rawContent: content,
                failureReason: out string reason));
            StringAssert.Contains(expected: "Expected JSON", actual: reason);
        }

        [Test]
        public void Analyzer_ResponsePolicy_RecommendationsJson_ReturnsTrue()
        {
            AnalyzerResponsePolicy policy = new();
            string content =
                @"{""recommendation"": ""increase enemy HP by 10%"", ""analysis"": ""players die too fast""}";

            Assert.IsTrue(condition: policy.TryValidate(roleId: "Analyzer", rawContent: content, failureReason: out _));
        }

        #endregion

        #region Stub LLM Tests

        [Test]
        public async Task Analyzer_StubLlm_ReturnsJsonResponse()
        {
            LlmCompletionResult result = await _stubLlm.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Analyzer",
                SystemPrompt = _promptComposer.GetSystemPrompt(roleId: "Analyzer"),
                UserPayload = "Analyze wave 3",
                TraceId = "test123"
            });

            Assert.IsNotNull(anObject: result);
            Assert.IsTrue(condition: result.Ok);
            Assert.IsNotNull(anObject: result.Content);
        }

        #endregion

        #region Orchestrator Integration Tests

        [Test]
        public async Task Analyzer_Orchestrator_PublishesEnvelope()
        {
            // Arrange
            TestCommandSink commandSink = new();
            TestAuthorityHost authority = new() { CanRunAiTasks = true };
            NullAgentMemoryStore memoryStore = new();
            AgentMemoryPolicy memoryPolicy = new();
            NoOpRoleStructuredResponsePolicy structuredPolicy = new();
            NullAiOrchestrationMetrics metrics = new();

            AiOrchestrator orchestrator = new(
                authority: authority,
                llm: _stubLlm,
                commandSink: commandSink,
                telemetry: _telemetry,
                promptComposer: _promptComposer,
                memoryStore: memoryStore,
                memoryPolicy: memoryPolicy,
                structuredPolicy: structuredPolicy,
                metrics: metrics,
                settings: UnityEngine.ScriptableObject.CreateInstance<Infrastructure.Llm.CoreAISettingsAsset>(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "analyzer-test"));

            // Act
            await orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = "Analyzer",
                Hint = "Analyze current session balance",
                TraceId = "test_analyzer"
            });

            // Assert
            Assert.IsTrue(condition: commandSink.PublishedCommands.Count > 0,
                message: "Should publish at least one command");
            ApplyAiGameCommand envelope = commandSink.PublishedCommands[index: 0];
            Assert.AreEqual(expected: "Analyzer", actual: envelope.SourceRoleId);
            Assert.IsNotNull(anObject: envelope.JsonPayload);
        }

        #endregion

        #region Helper Classes

        private sealed class TestCommandSink : IAiGameCommandSink
        {
            public List<ApplyAiGameCommand> PublishedCommands { get; } = new();

            public void Publish(ApplyAiGameCommand command)
            {
                PublishedCommands.Add(item: command);
            }
        }

        private sealed class TestAuthorityHost : IAuthorityHost
        {
            public bool CanRunAiTasks { get; set; } = true;
        }

        private sealed class StubUserTemplateProvider : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = "{hint}\n\nTelemetry:\n{telemetry}";
                return true;
            }
        }

        private sealed class StubSessionTelemetryProvider : ISessionTelemetryProvider
        {
            public GameSessionSnapshot BuildSnapshot()
            {
                return new GameSessionSnapshot();
            }
        }

        #endregion
    }
}
