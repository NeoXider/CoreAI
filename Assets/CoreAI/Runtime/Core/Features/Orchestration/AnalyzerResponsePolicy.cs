namespace CoreAI.Ai
{
    using System;
    using System.Text.Json;

    /// <summary>
    /// Structured-response policy for analyzer roles.
    /// </summary>
    public sealed class AnalyzerResponsePolicy : IRoleStructuredResponsePolicy
    {
        /// <inheritdoc />
        public bool ShouldValidate(string roleId)
        {
            return roleId == BuiltInAgentRoleIds.Analyzer;
        }

        /// <inheritdoc />
        public bool TryValidate(string roleId, string rawContent, out string failureReason)
        {
            if (!StructuredResponseJson.TryParseObject(rawContent: rawContent, document: out JsonDocument document,
                    failureReason: out failureReason))
                return false;
            using (document)
            {
                if (!StructuredResponseJson.ContainsProperty(value: document.RootElement, predicate: IsMetricProperty))
                {
                    failureReason =
                        "JSON should contain fields like 'metric', 'recommendation', 'analysis', or 'status'. None found.";
                    return false;
                }
            }

            failureReason = "";
            return true;
        }

        private static bool IsMetricProperty(JsonProperty property)
        {
            string name = property.Name;
            return name.StartsWith(value: "metric", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(value: "recommendation", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(value: "suggestion", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(value: "analysis", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(value: "status", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(value: "finding", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith(value: "issue", comparisonType: StringComparison.OrdinalIgnoreCase);
        }
    }
}
