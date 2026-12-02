using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// Deterministic fallback LLM client used when no real backend is configured.
    /// </summary>
    /// <remarks>
    /// The canned responses keep editor demos and tests functional without network access,
    /// but they are not intended to simulate model quality.
    /// </remarks>
    public sealed class StubLlmClient : ILlmClient
    {
        /// <inheritdoc />
        public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            string role = string.IsNullOrWhiteSpace(value: request.AgentRoleId)
                ? BuiltInAgentRoleIds.Agent
                : request.AgentRoleId.Trim();

            if (role == BuiltInAgentRoleIds.Agent)
            {
                string payload = "```lua\nreport('stub: lua executed (Agent)');\n```";
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = payload });
            }

            if (LlmConversationalRolePolicy.IsConversationalUserFacingRole(roleId: role))
                return Task.FromResult(result: new LlmCompletionResult
                {
                    Ok = true,
                    Content = "[stub] Offline - LLM unavailable (stub)."
                });

            int userLen = request.UserPayload?.Length ?? 0;

            var payloadObj = new
            {
                commandType = "ApplyWaveModifier",
                payload = new
                {
                    agentRole = role,
                    modifierId = "stub",
                    wave = userLen
                }
            };

            string modifierJson = Newtonsoft.Json.JsonConvert.SerializeObject(value: payloadObj);
            return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = modifierJson });
        }
    }
}
