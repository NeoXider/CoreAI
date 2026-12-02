using System;

namespace CoreAI.Ai
{
    /// <summary>
    /// Classifies agent role ids that produce user-facing natural language (chat), as opposed to
    /// JSON/Lua machine outputs. Used by <see cref="StubLlmClient"/> and <see cref="OfflineLlmClient"/>
    /// to avoid echoing large composed user payloads when no live model is available.
    /// </summary>
    public static class LlmConversationalRolePolicy
    {
        /// <summary>Returns true when replies for <paramref name="roleId"/> should be short user text, not structured stubs.</summary>
        public static bool IsConversationalUserFacingRole(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return false;

            string trimmed = roleId.Trim();

            if (trimmed.Equals(value: BuiltInAgentRoleIds.PlainChat,
                    comparisonType: StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals(value: BuiltInAgentRoleIds.SmartChat,
                    comparisonType: StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals(value: BuiltInAgentRoleIds.AiNpc, comparisonType: StringComparison.OrdinalIgnoreCase))
                return true;

            string r = trimmed.ToLowerInvariant();
            return r.Contains(value: "teacher") ||
                   r.Contains(value: "mentor") ||
                   r.Contains(value: "tutor") ||
                   r.EndsWith(value: "chat", comparisonType: StringComparison.Ordinal) ||
                   (r.Contains(value: "chat") && !r.Contains(value: "merchant"));
        }
    }
}
