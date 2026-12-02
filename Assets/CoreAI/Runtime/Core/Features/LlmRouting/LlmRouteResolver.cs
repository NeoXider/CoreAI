using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreAI.Ai
{
    /// <summary>
    /// Default portable route resolver. Exact role matches beat wildcard matches at the same sort order.
    /// </summary>
    public sealed class LlmRouteResolver : ILlmRouteResolver
    {
        private readonly IReadOnlyDictionary<string, LlmRouteProfile> _profiles;
        private readonly List<LlmRouteRule> _rules;

        /// <summary>Creates a resolver over a portable route table.</summary>
        public LlmRouteResolver(LlmRouteTable table)
        {
            table ??= new LlmRouteTable();
            _profiles = table.ProfilesById();
            _rules = (table.Rules ?? Array.Empty<LlmRouteRule>())
                .Where(r => r != null && !string.IsNullOrWhiteSpace(value: r.RolePattern) &&
                            !string.IsNullOrWhiteSpace(value: r.ProfileId))
                .OrderBy(r => r.SortOrder)
                .ThenBy(r => Specificity(pattern: r.RolePattern))
                .ToList();
        }

        /// <inheritdoc />
        public LlmRouteResolution Resolve(string roleId)
        {
            string role = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            foreach (LlmRouteRule rule in _rules)
            {
                if (!RoleMatches(pattern: rule.RolePattern, roleId: role)) continue;

                string profileId = rule.ProfileId.Trim();
                if (_profiles.TryGetValue(key: profileId, value: out LlmRouteProfile profile))
                    return new LlmRouteResolution(roleId: role, profile: profile, rule: rule);
            }

            return new LlmRouteResolution(roleId: role, profile: null, rule: null);
        }

        /// <summary>Returns whether a role pattern matches a role id.</summary>
        public static bool RoleMatches(string pattern, string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: pattern)) return false;

            pattern = pattern.Trim();
            roleId = string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
            if (pattern == "*") return true;

            if (pattern.EndsWith(value: "*", comparisonType: StringComparison.Ordinal) && pattern.Length > 1)
                return roleId.StartsWith(value: pattern.Substring(startIndex: 0, length: pattern.Length - 1),
                    comparisonType: StringComparison.Ordinal);

            return string.Equals(a: pattern, b: roleId, comparisonType: StringComparison.Ordinal);
        }

        private static int Specificity(string pattern)
        {
            pattern = pattern?.Trim();
            if (pattern == "*") return 2;

            return pattern != null && pattern.EndsWith(value: "*", comparisonType: StringComparison.Ordinal) ? 1 : 0;
        }
    }
}
