using System;

namespace CoreAI.Ai
{
    /// <summary>
    /// Structured-response policy for the Agent role.
    /// </summary>
    public sealed class AgentResponsePolicy : IRoleStructuredResponsePolicy
    {
        /// <inheritdoc />
        public bool ShouldValidate(string roleId)
        {
            return roleId == BuiltInAgentRoleIds.Agent;
        }

        /// <inheritdoc />
        public bool TryValidate(string roleId, string rawContent, out string failureReason)
        {
            if (string.IsNullOrWhiteSpace(value: rawContent))
            {
                failureReason = "Response is empty or whitespace.";
                return false;
            }


            failureReason = "";
            return true;
        }
    }
}
