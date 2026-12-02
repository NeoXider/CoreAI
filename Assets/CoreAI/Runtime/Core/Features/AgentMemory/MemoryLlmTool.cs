using System.Collections.Generic;
using CoreAI.Ai;

namespace CoreAI.AgentMemory
{
    /// <summary>
    /// LLM tool wrapper for agent memory operations.
    /// </summary>
    public sealed class MemoryLlmTool : LlmToolBase, ILlmToolCallEffects, ILlmToolResultCutAdvice
    {
        public override string Name => "memory";

        /// <inheritdoc />
        /// <remarks>Only <c>read</c> reads; so a <c>read</c> repeated after a write in the same request runs again.</remarks>
        public bool ChangesState(string functionName, IDictionary<string, object> arguments)
        {
            return LlmToolCallArguments.GetAction(arguments: arguments) != "read";
        }

        /// <inheritdoc />
        public string AdviseOnCut(string functionName, IDictionary<string, object> arguments)
        {
            return LlmToolCallArguments.GetAction(arguments: arguments) == "read"
                ? "Use str_replace, append, insert or delete. A write based on a partial read would lose memory."
                : null;
        }

        public override string Description =>
            "Persistent memory document for agent recall. " +
            "Actions: read returns the current document; write replaces it; append adds a line; clear empties it; " +
            "str_replace replaces exact old_text with new_text/content; " +
            "insert adds content before a 1-based line, after an anchor line, or at the end; " +
            "delete removes exact old_text/content; " +
            "rename changes the first leading 'key:' or '# key:' label named old_text to new_text/content. " +
            "str_replace and delete edit the first match unless replace_all=true.";

        public override string ParametersSchema => JsonParams(
            ("action", "string", true, "Action: read, write, append, clear, str_replace, insert, delete, or rename"),
            ("content", "string", false,
                "Memory content for write/append/insert, replacement fallback for str_replace/rename, or delete target fallback"),
            ("old_text", "string", false, "Exact text to replace/delete, or section/key label to rename"),
            ("new_text", "string", false, "Replacement text for str_replace, or new section/key label for rename"),
            ("anchor", "string", false, "For insert: exact anchor text; content is inserted after the anchor's line"),
            ("line", "integer", false, "For insert: 1-based line number to insert before; beyond end appends"),
            ("replace_all", "boolean", false,
                "For str_replace/delete: true edits all exact matches; false edits the first match")
        );
    }
}
