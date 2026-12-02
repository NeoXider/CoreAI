using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using CoreAI.Vision;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The chat panel's camera attach (<see cref="CoreAiChatService.TryEnsureCameraToolForRole"/>) consults the same
    /// vision verdict as <c>AskWithCameraAsync</c> and <c>RegisterCameraVisionTool</c>
    /// (<see cref="CoreAISettingsAsset.IsVisionEnabled"/>), so a text-only model is never offered a tool whose
    /// images it cannot read. The Auto default itself is unchanged.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatCameraVisionGateEditModeTests
    {
        private const string Role = BuiltInAgentRoleIds.SmartChat;

        private static bool HasCamera(AgentMemoryPolicy policy)
        {
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: Role))
                if (tool != null && tool.Name == CoreAiChatCameraTools.CameraToolName)
                    return true;

            return false;
        }

        [Test]
        public void TextOnlyVerdict_AttachesNothing()
        {
            AgentMemoryPolicy policy = new();

            Assert.IsFalse(condition: CoreAiChatCameraTools.TryAttachCameraTool(policy: policy,
                cameraService: new AgentCameraService(), roleId: Role, enabled: true,
                visionEnabled: false));
            Assert.IsFalse(condition: HasCamera(policy: policy));
        }

        [Test]
        public void VisionVerdict_AttachesTheCamera()
        {
            AgentMemoryPolicy policy = new();

            Assert.IsTrue(condition: CoreAiChatCameraTools.TryAttachCameraTool(policy: policy,
                cameraService: new AgentCameraService(), roleId: Role, enabled: true,
                visionEnabled: true));
            Assert.IsTrue(condition: HasCamera(policy: policy));
        }

        [TestCase(arg1: VisionSupportMode.Off, arg2: false)]
        [TestCase(arg1: VisionSupportMode.On, arg2: true)]
        public void ChatService_FollowsTheSettingsVerdict(VisionSupportMode mode, bool expectAttached)
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.SetVisionSupport(mode: mode);
                AgentMemoryPolicy policy = new();
                CoreAiChatService service = new(orchestrator: new NoopOrchestrator(), memoryPolicy: policy,
                    settings: settings,
                    cameraService: new AgentCameraService());

                Assert.AreEqual(expected: expectAttached,
                    actual: service.TryEnsureCameraToolForRole(roleId: Role, enabled: true));
                Assert.AreEqual(expected: expectAttached, actual: HasCamera(policy: policy));
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void AutoVerdict_UsesKnownProviderFamiliesAndRejectsUnknownAliases()
        {
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                settings.ConfigureClientOwnedApi(baseUrl: "http://localhost:1234/v1", key: "", model: "qwen3.5-4b");
                Assert.AreEqual(expected: VisionSupportMode.Auto, actual: settings.VisionSupport);
                AgentMemoryPolicy policy = new();
                CoreAiChatService service = new(orchestrator: new NoopOrchestrator(), memoryPolicy: policy,
                    settings: settings,
                    cameraService: new AgentCameraService());

                Assert.IsFalse(condition: service.TryEnsureCameraToolForRole(roleId: Role, enabled: true));
                settings.ConfigureClientOwnedApi(baseUrl: "https://api.openai.com/v1", key: "", model: "gpt-4.1-mini");
                Assert.IsTrue(condition: service.TryEnsureCameraToolForRole(roleId: Role, enabled: true));
            }
            finally
            {
                Object.DestroyImmediate(obj: settings);
            }
        }

        private sealed class NoopOrchestrator : IAiOrchestrationService
        {
            public System.Threading.Tasks.Task<string> RunTaskAsync(AiTaskRequest task,
                System.Threading.CancellationToken cancellationToken = default)
            {
                return System.Threading.Tasks.Task.FromResult(result: "");
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }
    }
}
