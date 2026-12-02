using System;
using CoreAI.Ai;
using CoreAI.Vision;

namespace CoreAI.Chat
{
    /// <summary>
    /// Attaches the runtime agent-vision <c>camera</c> tool (<c>camera_capture</c> / <c>camera_look</c> /
    /// <c>camera_list</c>) to a chat agent role. Mirrors the benchmark's <c>env.CameraTool(roleId)</c>
    /// construction using runtime types only. Idempotent (never double-attaches, e.g. when the Agent
    /// already has it from <c>WorldCommandsInstaller</c>) and silently degrades when the vision service is
    /// unavailable, so text-only models and headless scenes without a world executor are unaffected.
    /// </summary>
    internal static class CoreAiChatCameraTools
    {
        /// <summary>Tool name exposed by <see cref="CameraLlmTool"/>.</summary>
        internal const string CameraToolName = "camera";

        /// <summary>
        /// Adds the camera tool to <paramref name="roleId"/> when <paramref name="enabled"/> is true and the
        /// vision service is available. Returns whether a tool was newly attached.
        /// </summary>
        internal static bool TryAttachCameraTool(
            AgentMemoryPolicy policy, IAgentCameraService cameraService, string roleId, bool enabled)
        {
            return TryAttachCameraTool(policy: policy, cameraService: cameraService, roleId: roleId, enabled: enabled,
                visionEnabled: true);
        }

        /// <summary>
        /// <see cref="TryAttachCameraTool(AgentMemoryPolicy, IAgentCameraService, string, bool)"/> that also respects
        /// the model's vision verdict: with <paramref name="visionEnabled"/> false (a text-only model) nothing is
        /// attached, so the model is never offered a tool whose images it cannot read.
        /// </summary>
        internal static bool TryAttachCameraTool(
            AgentMemoryPolicy policy, IAgentCameraService cameraService, string roleId, bool enabled,
            bool visionEnabled)
        {
            if (!enabled || !visionEnabled || policy == null || cameraService == null ||
                string.IsNullOrWhiteSpace(value: roleId))
                return false;

            string trimmed = roleId.Trim();
            // WHY: a role whose tool mode sends no tools lists none, so the check below would add a second camera.
            if (policy.GetToolMode(roleId: trimmed) == AgentToolMode.NoTools) return false;

            foreach (ILlmTool tool in policy.GetToolsForRole(roleId: trimmed))
                if (tool != null &&
                    string.Equals(a: tool.Name, b: CameraToolName, comparisonType: StringComparison.OrdinalIgnoreCase))
                    // WHY: already present (e.g. Agent wired by WorldCommandsInstaller) — do not duplicate.
                    return false;

            policy.AddToolForRole(roleId: trimmed,
                tool: new CameraLlmTool(service: cameraService, agentRoleId: trimmed));
            return true;
        }
    }
}
