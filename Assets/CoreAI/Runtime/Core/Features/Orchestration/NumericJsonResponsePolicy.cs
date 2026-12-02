namespace CoreAI.Ai
{
    using System.Text.Json;

    /// <summary>
    /// Structured-response policy that wants a JSON object with at least one numeric field (crafting results, loot
    /// rolls, stats). Not registered for any role by default; a game registers it for its own role:
    /// <c>composite.RegisterPolicy("Crafting", new NumericJsonResponsePolicy("Crafting"))</c>.
    /// </summary>
    public sealed class NumericJsonResponsePolicy : IRoleStructuredResponsePolicy
    {
        private readonly string _roleId;

        /// <summary>Creates the policy for <paramref name="roleId"/> (ordinal).</summary>
        public NumericJsonResponsePolicy(string roleId)
        {
            _roleId = roleId?.Trim() ?? "";
        }

        /// <inheritdoc />
        public bool ShouldValidate(string roleId)
        {
            return string.Equals(a: roleId, b: _roleId, comparisonType: System.StringComparison.Ordinal);
        }

        /// <inheritdoc />
        public bool TryValidate(string roleId, string rawContent, out string failureReason)
        {
            if (!StructuredResponseJson.TryParseObject(rawContent: rawContent, document: out JsonDocument document,
                    failureReason: out failureReason))
                return false;
            using (document)
            {
                if (!StructuredResponseJson.ContainsProperty(value: document.RootElement,
                        property => property.Value.ValueKind == JsonValueKind.Number))
                {
                    failureReason =
                        "JSON must contain at least one numeric field for game mechanics. No numbers found.";
                    return false;
                }
            }

            failureReason = "";
            return true;
        }
    }
}
