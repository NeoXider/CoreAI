using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class LlmEndpointContractsEditModeTests
    {
        private sealed class CapturingOrchestrator : IAiOrchestrationService
        {
            public AiTaskRequest LastTask { get; private set; }

            public Task<string> RunTaskAsync(
                AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                LastTask = task;
                return Task.FromResult(result: "ok");
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class LegacyRegistry : ILlmClientRegistry
        {
            private readonly ILlmClient _client = new StubLlmClient();

            public ILlmClient ResolveClientForRole(string roleId)
            {
                return _client;
            }

            public int ResolveContextWindowForRole(string roleId)
            {
                return 4096;
            }

            public LlmExecutionMode ResolveExecutionModeForRole(string roleId)
            {
                return LlmExecutionMode.Offline;
            }

            public string ResolveProfileIdForRole(string roleId)
            {
                return "legacy";
            }
        }

        [TearDown]
        public void TearDown()
        {
            CoreAIAgent.Reset();
        }

        [Test]
        public void LongEndpointName_LeavesRoomForTheRefusalAndRecoveryInChat()
        {
            LlmEndpointDescriptor endpoint = new()
            {
                DisplayName = "Named endpoint " + new string(c: 'x', count: 1800),
                BaseUrl = "https://example.test/v1"
            };
            string subject = "The endpoint " + endpoint.DescribeForChatFailure();
            string error = LlmErrorPresentation.DescribeAuthorizationRefusal(subject: subject, status: 401, keySent: true);
            string visible = LlmErrorPresentation.ForChatTurn(code: LlmErrorCode.RoutingError, detail: error);

            Assert.AreEqual(expected: error, actual: visible);
            StringAssert.Contains(expected: "Named endpoint", actual: visible);
            StringAssert.Contains(expected: endpoint.BaseUrl, actual: visible);
            StringAssert.Contains(expected: "refused the request", actual: visible);
            StringAssert.Contains(expected: "The key was sent.", actual: visible);
            StringAssert.Contains(expected: LlmErrorPresentation.ApiKeyRequiredMessage, actual: visible);
            StringAssert.Contains(expected: endpoint.DisplayName, actual: endpoint.DescribeForPlayer());
        }

        [Test]
        public void HttpDescriptor_ValidatesPortableFields()
        {
            LlmEndpointDescriptor invalid = new()
            {
                EndpointId = "",
                Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = "relative",
                ContextWindowTokens = 128,
                ParallelSlots = 0
            };

            Assert.That(actual: invalid.Validate(), expression: Has.Count.EqualTo(expected: 5));

            LlmEndpointDescriptor valid = new()
            {
                EndpointId = "cloud-main",
                Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = "https://example.test/v1",
                Model = "configured-model",
                ContextWindowTokens = 8192,
                ParallelSlots = 2
            };

            Assert.That(actual: valid.Validate(), expression: Is.Empty);
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: " \t ")]
        public void HttpDescriptor_RejectsMissingModel(string model)
        {
            LlmEndpointDescriptor descriptor = new()
            {
                EndpointId = "http",
                BaseUrl = "https://example.test/v1",
                Model = model
            };
            Assert.That(actual: descriptor.Validate(),
                expression: Is.EqualTo(expected: new[] { "HTTP endpoint model is required." }));
            descriptor.Kind = LlmEndpointKind.LlmUnity;
            Assert.That(actual: descriptor.Validate(), expression: Is.Empty);
        }

        [Test]
        public void HttpDescriptor_RejectsNegativeResponseWait()
        {
            LlmEndpointDescriptor descriptor = new()
            {
                EndpointId = "http",
                BaseUrl = "https://example.test/v1",
                Model = "model",
                ResponseWaitTimeoutSeconds = -1
            };
            Assert.That(actual: descriptor.Validate(),
                expression: Is.EqualTo(expected: new[] { "The response-wait timeout must not be negative." }));
            descriptor.ResponseWaitTimeoutSeconds = 0;
            Assert.That(actual: descriptor.Validate(), expression: Is.Empty);
        }

        [Test]
        public void RuntimeProfile_RejectsSelfAndDuplicateFallbacks()
        {
            LlmRuntimeProfile profile = new()
            {
                ProfileId = "primary",
                EndpointId = "cloud-main",
                FallbackProfileIds = new[] { "primary", "backup", "backup", "" }
            };

            IReadOnlyList<string> errors = profile.Validate();

            Assert.That(actual: errors, expression: Has.Count.EqualTo(expected: 3));
        }

        [Test]
        public void LegacyClientRegistry_DefaultOverloadsRemainCompatible()
        {
            LegacyRegistry registry = new();
            ILlmClientRegistry portable = registry;

            Assert.AreSame(
                expected: registry.ResolveClientForRole(roleId: "npc"),
                actual: portable.ResolveClientForRole(roleId: "npc", explicitProfileId: "explicit"));
            Assert.AreEqual(expected: 4096,
                actual: portable.ResolveContextWindowForRole(roleId: "npc", explicitProfileId: "explicit"));
            Assert.AreEqual(expected: LlmExecutionMode.Offline,
                actual: portable.ResolveExecutionModeForRole(roleId: "npc", explicitProfileId: "explicit"));
            Assert.AreEqual(expected: "legacy",
                actual: portable.ResolveProfileIdForRole(roleId: "npc", explicitProfileId: "explicit"));
        }

        [Test]
        public async Task AgentAskAsync_PropagatesConfiguredProfile()
        {
            CapturingOrchestrator orchestrator = new();
            CoreAIAgent.Initialize(orchestrator: orchestrator, policy: new AgentMemoryPolicy(), memoryStore: null);
            AgentConfig agent = new AgentBuilder(roleId: "Magic")
                .WithMode(mode: AgentMode.ChatOnly)
                .WithSystemPrompt(prompt: "Route this test agent.")
                .WithLlmProfile(profileId: "local-magic")
                .BuildDetached();

            await agent.AskAsync(orchestrator: orchestrator, message: "cast");

            Assert.IsNotNull(anObject: orchestrator.LastTask);
            Assert.AreEqual(expected: "local-magic", actual: orchestrator.LastTask.RoutingProfileId);
        }
    }
}
