using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Logging;
using CoreAI.Unity;
using UnityEngine;
using VContainer;

namespace CoreAI.Composition
{
    /// <summary>
    /// Applies <see cref="AgentRoleDefinitionAsset"/>s to the scope's <see cref="AgentMemoryPolicy"/>, so a game
    /// replaces a built-in role or adds its own by assigning assets instead of writing code. The policy already
    /// holds the shipped <see cref="BuiltInRoleDefinitions"/>; an asset for the same role id replaces that one, and
    /// a later asset for one role id wins over an earlier one.
    /// </summary>
    public static class AgentRoleDefinitionsInstaller
    {
        /// <summary>Resources folder that <see cref="RegisterAgentRoleDefinitionsFromResources"/> reads by default.</summary>
        public const string DefaultResourcesPath = "CoreAI/AgentRoles";

        /// <summary>Applies <paramref name="definitions"/> to the policy when the container is built.</summary>
        public static void RegisterAgentRoleDefinitions(this IContainerBuilder builder,
            IReadOnlyList<AgentRoleDefinitionAsset> definitions)
        {
            if (definitions == null || definitions.Count == 0) return;

            AgentRoleDefinitionAsset[] snapshot = new AgentRoleDefinitionAsset[definitions.Count];
            for (int i = 0; i < definitions.Count; i++) snapshot[i] = definitions[index: i];

            builder.RegisterBuildCallback(container =>
            {
                try
                {
                    ApplyDefinitions(policy: container.Resolve<AgentMemoryPolicy>(), definitions: snapshot);
                }
                catch (VContainerException)
                {
                    // WHY: Minimal containers (tests, headless tools) may omit the agent policy.
                }
            });
        }

        /// <summary>
        /// Applies every <see cref="AgentRoleDefinitionAsset"/> found under a Resources folder (sorted by asset
        /// name, so the result does not depend on load order) when the container is built.
        /// </summary>
        public static void RegisterAgentRoleDefinitionsFromResources(this IContainerBuilder builder,
            string resourcesPath = DefaultResourcesPath)
        {
            AgentRoleDefinitionAsset[] found = Resources.LoadAll<AgentRoleDefinitionAsset>(path: resourcesPath ?? "");
            if (found == null || found.Length == 0) return;

            System.Array.Sort(array: found, (left, right) => string.CompareOrdinal(strA: left.name, strB: right.name));
            RegisterAgentRoleDefinitions(builder: builder, definitions: found);
        }

        /// <summary>
        /// Applies the assets to <paramref name="policy"/> in order and returns how many were applied. An asset
        /// without a role id is skipped with a warning.
        /// </summary>
        public static int ApplyDefinitions(AgentMemoryPolicy policy, IEnumerable<AgentRoleDefinitionAsset> definitions)
        {
            if (policy == null || definitions == null) return 0;

            int applied = 0;
            foreach (AgentRoleDefinitionAsset asset in definitions)
            {
                if (asset == null) continue;

                if (string.IsNullOrWhiteSpace(value: asset.RoleId))
                {
                    (Log.Instance ?? NullLog.Instance).Warn(
                        message: $"[AgentRoleDefinitions] '{asset.name}' has no role id and was not applied.",
                        tag: LogTag.Core);
                    continue;
                }

                policy.ApplyRoleDefinition(definition: asset.ToRoleDefinition());
                applied++;
            }

            return applied;
        }
    }
}
