using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Vision;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for wiring the runtime agent-vision <c>camera</c> tool into chat agents
    /// (<see cref="CoreAiChatCameraTools"/>): the <c>EnableCameraTool</c> toggle attaches the tool when on
    /// and leaves the role untouched when off, mirroring the benchmark's opt-in camera construction.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiChatCameraToolsEditModeTests
    {
        private static bool RoleHasCameraTool(AgentMemoryPolicy policy, string roleId)
        {
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: roleId))
                if (tool != null &&
                    string.Equals(a: tool.Name, b: CoreAiChatCameraTools.CameraToolName,
                        comparisonType: System.StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        [Test]
        public void TryAttach_Enabled_AttachesCameraTool()
        {
            AgentMemoryPolicy policy = new();
            AgentCameraService camera = new();

            bool attached =
                CoreAiChatCameraTools.TryAttachCameraTool(policy: policy, cameraService: camera,
                    roleId: BuiltInAgentRoleIds.SmartChat, enabled: true);

            Assert.IsTrue(condition: attached, message: "the camera must be attached when the toggle is on");
            Assert.IsTrue(condition: RoleHasCameraTool(policy: policy, roleId: BuiltInAgentRoleIds.SmartChat));
        }

        [Test]
        public void TryAttach_Disabled_DoesNotAttachCameraTool()
        {
            AgentMemoryPolicy policy = new();
            AgentCameraService camera = new();

            bool attached =
                CoreAiChatCameraTools.TryAttachCameraTool(policy: policy, cameraService: camera,
                    roleId: BuiltInAgentRoleIds.SmartChat, enabled: false);

            Assert.IsFalse(condition: attached, message: "the camera is not attached when the toggle is off");
            Assert.IsFalse(condition: RoleHasCameraTool(policy: policy, roleId: BuiltInAgentRoleIds.SmartChat));
        }

        [Test]
        public void TryAttach_NoVisionService_SilentlyDegrades()
        {
            AgentMemoryPolicy policy = new();

            bool attached =
                CoreAiChatCameraTools.TryAttachCameraTool(policy: policy, cameraService: null,
                    roleId: BuiltInAgentRoleIds.SmartChat, enabled: true);

            Assert.IsFalse(condition: attached, message: "without a vision service the tool is skipped silently");
            Assert.IsFalse(condition: RoleHasCameraTool(policy: policy, roleId: BuiltInAgentRoleIds.SmartChat));
        }

        [Test]
        public void TryAttach_CalledTwice_DoesNotDuplicate()
        {
            AgentMemoryPolicy policy = new();
            AgentCameraService camera = new();

            Assert.IsTrue(
                condition: CoreAiChatCameraTools.TryAttachCameraTool(policy: policy, cameraService: camera,
                    roleId: BuiltInAgentRoleIds.SmartChat, enabled: true));
            Assert.IsFalse(
                condition: CoreAiChatCameraTools.TryAttachCameraTool(policy: policy, cameraService: camera,
                    roleId: BuiltInAgentRoleIds.SmartChat, enabled: true),
                message: "a repeated call must not duplicate the tool");

            int cameraCount = 0;
            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.SmartChat))
                if (tool != null &&
                    string.Equals(a: tool.Name, b: CoreAiChatCameraTools.CameraToolName,
                        comparisonType: System.StringComparison.OrdinalIgnoreCase))
                    cameraCount++;

            Assert.AreEqual(expected: 1, actual: cameraCount);
        }
    }
}
