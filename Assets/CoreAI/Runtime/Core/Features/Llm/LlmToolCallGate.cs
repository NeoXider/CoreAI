using Newtonsoft.Json;

namespace CoreAI.Ai
{
    /// <summary>
    /// What one agent may call, decided when it calls: the tool loop asks the request's gate after a call's tool
    /// resolved and before it runs. The tools a role offers are fixed per role (so every agent of the role sends the
    /// same cacheable tool list); a gate only refuses calls. A refusal is the call's result: the model reads it and
    /// the turn goes on, and it is recorded like any failed tool result (trace, failure event, call log, the task's
    /// journal). The first refusal of a tool in a turn is not counted as an error; a repeat is.
    /// </summary>
    public interface ILlmToolCallGate
    {
        /// <summary>Null lets the call to <paramref name="toolName"/> run; otherwise what the model reads instead.</summary>
        LlmToolCallRefusal Check(string toolName);
    }

    /// <summary>A typed refusal of one tool call: a stable code and a sentence that says what to do instead.</summary>
    public sealed class LlmToolCallRefusal
    {
        /// <summary>Creates a refusal.</summary>
        public LlmToolCallRefusal(string code, string message)
        {
            Code = string.IsNullOrWhiteSpace(value: code) ? "refused" : code.Trim();
            Message = message ?? "";
        }

        /// <summary>A stable, model-readable code, such as <c>not_this_agents_tool</c>.</summary>
        public string Code { get; }

        /// <summary>What the model reads: why, and what to do instead.</summary>
        public string Message { get; }

        /// <summary>The tool result the model receives.</summary>
        public string ToResultJson(string toolName)
        {
            return JsonConvert.SerializeObject(value: new
            {
                ok = false,
                refused = true,
                tool = toolName ?? "",
                code = Code,
                message = Message
            });
        }
    }
}
