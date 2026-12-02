using System;
using System.Collections.Generic;
using CoreAI.Ai;
using UnityEngine;

namespace CoreAI.Unity
{
    /// <summary>
    /// Inspector-authored <see cref="RoleDefinition"/>: what one agent role is, can do and knows. Assigning an asset
    /// whose role id names a built-in role replaces that role's shipped definition, with no code; an asset with a
    /// new id adds a role. <see cref="CoreAI.Composition.AgentRoleDefinitionsInstaller"/> applies the assets to the
    /// agent policy. Only data lives here; nothing references scene objects.
    /// </summary>
    [CreateAssetMenu(fileName = "NewAgentRoleDefinition", menuName = "CoreAI/Agent Role Definition", order = 201)]
    public sealed class AgentRoleDefinitionAsset : ScriptableObject
    {
        /// <summary>A per-role setting that may inherit the global value or force it on or off.</summary>
        public enum Toggle
        {
            /// <summary>Use the global setting.</summary>
            Inherit = 0,

            /// <summary>Force the setting on for this role.</summary>
            On = 1,

            /// <summary>Force the setting off for this role.</summary>
            Off = 2
        }

        [Header(header: "Identity")]
        [Tooltip(
            tooltip:
            "Role id this definition configures, e.g. Agent (replaces the built-in) or Blacksmith (a new role).")]
        [SerializeField]
        private string roleId = "";

        [Header(header: "Prompt")]
        [Tooltip(tooltip: "Role id whose prompt chain supplies the base prompt. Empty uses the role id above.")]
        [SerializeField]
        private string promptRoleId = "";

        [Tooltip(tooltip: "Inline base prompt. When set it replaces the prompt-chain lookup for this role.")]
        [TextArea(minLines: 3, maxLines: 12)]
        [SerializeField]
        private string systemPrompt = "";

        [Tooltip(tooltip: "Role-specific text appended after the base prompt.")]
        [TextArea(minLines: 2, maxLines: 8)]
        [SerializeField]
        private string additionalSystemPrompt = "";

        [Tooltip(tooltip: "Skip the universal system prompt prefix for this role.")]
        [SerializeField]
        private bool overrideUniversalPrefix;

        [Header(header: "Memory and history")]
        [Tooltip(tooltip: "Offer the built-in memory tool to the role.")]
        [SerializeField]
        private bool useMemoryTool = true;

        [SerializeField]
        private MemoryToolAction memoryDefaultAction = MemoryToolAction.Append;

        [Tooltip(tooltip: "Send role-scoped chat history with each request.")]
        [SerializeField]
        private bool withChatHistory = true;

        [Tooltip(tooltip: "Keep that chat history between sessions.")]
        [SerializeField]
        private bool persistChatHistory;

        [Tooltip(tooltip: "For a role with history off: keep the conversation its chat surfaces have with it " +
                          "between sessions (on for the built-in Agent).")]
        [SerializeField]
        private bool persistChatSession;

        [Tooltip(tooltip: "Per-role context window in tokens; 0 inherits the global setting.")]
        [Min(min: 0)]
        [SerializeField]
        private int contextTokens;

        [Min(min: 1)]
        [SerializeField]
        private int maxChatHistoryMessages = 30;

        [Tooltip(
            tooltip:
            "Allow overflowing history to be folded by an auxiliary LLM request (the global gate still applies).")]
        [SerializeField]
        private bool useLlmContextCompaction = true;

        [SerializeField]
        private bool overrideCompactionTriggerRatio;

        [Range(min: 0.05f, max: 1f)]
        [SerializeField]
        private float compactionTriggerRatio = CoreAISettings.DefaultConversationCompactionTriggerRatio;

        [SerializeField]
        private ToolResultMemoryPolicy toolResultMemory = ToolResultMemoryPolicy.Full;

        [Header(header: "LLM limits")]
        [Tooltip(tooltip: "Set a per-role tool-call roundtrip cap instead of inheriting the global one.")]
        [SerializeField]
        private bool overrideMaxToolCallRoundtrips;

        [Tooltip(tooltip: "0 = unlimited.")]
        [Min(min: 0)]
        [SerializeField]
        private int maxToolCallRoundtrips;

        [SerializeField]
        private bool overrideMaxOutputTokens;

        [Tooltip(tooltip: "0 = unlimited.")]
        [Min(min: 0)]
        [SerializeField]
        private int maxOutputTokens;

        [SerializeField]
        private bool overrideTemperature;

        [Range(min: 0f, max: 2f)]
        [SerializeField]
        private float temperature = 0.1f;

        [SerializeField]
        private Toggle allowDuplicateToolCalls = Toggle.Inherit;

        [SerializeField]
        private Toggle enableStreaming = Toggle.Inherit;

        [Header(header: "Tools and skills")]
        [Tooltip(
            tooltip:
            "Tool profiles the role draws tools and skills from, e.g. lua-builder, world-builder, vision, npc, " +
            "observer, inventory, or a profile your game registers.")]
        [SerializeField]
        private string[] toolProfiles = Array.Empty<string>();

        [Tooltip(
            tooltip:
            "How much of its tools the role is offered: Full, ReadOnly (no tool that changes the game) or NoTools. " +
            "AgentMemoryPolicy.SetToolMode changes it while the game runs.")]
        [SerializeField]
        private AgentToolMode toolMode = AgentToolMode.Full;

        [Tooltip(tooltip: "Skills the role carries in addition to the skills of its tool profiles.")]
        [SerializeField]
        private SkillSetAsset[] skills = Array.Empty<SkillSetAsset>();

        [Header(header: "Routing")]
        [Tooltip(tooltip: "Preferred LLM routing profile; empty uses role/default routing.")]
        [SerializeField]
        private string routingProfileId = "";

        /// <summary>Role id the asset configures.</summary>
        public string RoleId => roleId ?? "";

        /// <summary>Builds the portable definition this asset describes (a fresh instance on every call).</summary>
        public RoleDefinition ToRoleDefinition()
        {
            List<string> profiles = new();
            if (toolProfiles != null)
                foreach (string profile in toolProfiles)
                    if (!string.IsNullOrWhiteSpace(value: profile))
                        profiles.Add(item: profile.Trim());

            List<SkillSet> skillSets = new();
            if (skills != null)
                foreach (SkillSetAsset skill in skills)
                    if (skill != null)
                        skillSets.Add(item: skill.BuildSkillSet());

            return new RoleDefinition(id: (roleId ?? "").Trim())
            {
                PromptRoleId = promptRoleId ?? "",
                SystemPrompt = systemPrompt ?? "",
                AdditionalSystemPrompt = additionalSystemPrompt ?? "",
                OverrideUniversalPrefix = overrideUniversalPrefix,
                UseMemoryTool = useMemoryTool,
                MemoryDefaultAction = memoryDefaultAction,
                WithChatHistory = withChatHistory,
                PersistChatHistory = persistChatHistory,
                PersistChatSession = persistChatSession,
                ContextTokens = Math.Max(val1: 0, val2: contextTokens),
                MaxChatHistoryMessages = maxChatHistoryMessages,
                UseLlmContextCompaction = useLlmContextCompaction,
                CompactionTriggerRatio = overrideCompactionTriggerRatio ? compactionTriggerRatio : (float?)null,
                ToolResultMemory = toolResultMemory,
                MaxToolCallRoundtrips = overrideMaxToolCallRoundtrips
                    ? Math.Max(val1: 0, val2: maxToolCallRoundtrips)
                    : (int?)null,
                MaxOutputTokens = overrideMaxOutputTokens ? Math.Max(val1: 0, val2: maxOutputTokens) : (int?)null,
                Temperature = overrideTemperature ? temperature : (float?)null,
                AllowDuplicateToolCalls = ToNullable(toggle: allowDuplicateToolCalls),
                EnableStreaming = ToNullable(toggle: enableStreaming),
                ToolProfiles = profiles,
                ToolMode = toolMode,
                Skills = skillSets,
                RoutingProfileId = routingProfileId ?? ""
            };
        }

        /// <summary>
        /// Overwrites this asset with <paramref name="definition"/>'s values (skills excepted: assets keep their
        /// own <see cref="SkillSetAsset"/> references). Editor tooling uses it to start from a built-in role.
        /// </summary>
        public void CopyFrom(RoleDefinition definition)
        {
            if (definition == null) throw new ArgumentNullException(paramName: nameof(definition));

            roleId = definition.Id ?? "";
            promptRoleId = definition.PromptRoleId ?? "";
            systemPrompt = definition.SystemPrompt ?? "";
            additionalSystemPrompt = definition.AdditionalSystemPrompt ?? "";
            overrideUniversalPrefix = definition.OverrideUniversalPrefix;
            useMemoryTool = definition.UseMemoryTool;
            memoryDefaultAction = definition.MemoryDefaultAction;
            withChatHistory = definition.WithChatHistory;
            persistChatHistory = definition.PersistChatHistory;
            persistChatSession = definition.PersistChatSession;
            contextTokens = definition.ContextTokens;
            maxChatHistoryMessages = definition.MaxChatHistoryMessages;
            useLlmContextCompaction = definition.UseLlmContextCompaction;
            overrideCompactionTriggerRatio = definition.CompactionTriggerRatio.HasValue;
            compactionTriggerRatio = definition.CompactionTriggerRatio ??
                                     CoreAISettings.DefaultConversationCompactionTriggerRatio;
            toolResultMemory = definition.ToolResultMemory;
            overrideMaxToolCallRoundtrips = definition.MaxToolCallRoundtrips.HasValue;
            maxToolCallRoundtrips = definition.MaxToolCallRoundtrips ?? 0;
            overrideMaxOutputTokens = definition.MaxOutputTokens.HasValue;
            maxOutputTokens = definition.MaxOutputTokens ?? 0;
            overrideTemperature = definition.Temperature.HasValue;
            temperature = definition.Temperature ?? 0.1f;
            allowDuplicateToolCalls = ToToggle(value: definition.AllowDuplicateToolCalls);
            enableStreaming = ToToggle(value: definition.EnableStreaming);
            toolProfiles = new List<string>(collection: definition.ToolProfiles).ToArray();
            toolMode = definition.ToolMode;
            routingProfileId = definition.RoutingProfileId ?? "";
        }

        /// <summary>Resets every field to the shipped definition of the built-in role named by the role id.</summary>
        [ContextMenu(itemName: "Load the built-in definition of this role id")]
        private void LoadBuiltInDefinition()
        {
            if (BuiltInRoleDefinitions.TryCreate(roleId: (roleId ?? "").Trim(), definition: out RoleDefinition builtIn))
                CopyFrom(definition: builtIn);
        }

        private static bool? ToNullable(Toggle toggle)
        {
            return toggle switch
            {
                Toggle.On => true,
                Toggle.Off => false,
                _ => null
            };
        }

        private static Toggle ToToggle(bool? value)
        {
            return value.HasValue ? value.Value ? Toggle.On : Toggle.Off : Toggle.Inherit;
        }
    }
}
