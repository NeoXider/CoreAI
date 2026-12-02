using System.Collections.Generic;

namespace CoreAI.Localization
{
    /// <summary>CoreAI's English strings. A host translates them by key with
    /// <see cref="CoreAiLocalization.RegisterLocale"/>.</summary>
    internal static class EnglishDefaults
    {
        internal static IDictionary<string, string> Build()
        {
            return new Dictionary<string, string>(comparer: System.StringComparer.Ordinal)
            {
                [CoreAiStringKeys.ChatSessionNew] = "New session: no previous conversation was restored.",
                [CoreAiStringKeys.ChatSessionRestored] = "Earlier conversation restored: {0} messages.",
                [CoreAiStringKeys.ChatSessionLabelFallback] = "AI chat",
                [CoreAiStringKeys.ChatSessionSurfaceInWorld] = "In-world chat",
                [CoreAiStringKeys.ChatSessionSurfaceHub] = "Hub chat",
                [CoreAiStringKeys.ChatRoleSelectedMissing] =
                    "The selected chat role '{0}' is no longer available. Using Agent.",
                [CoreAiStringKeys.ChatRoleConfiguredMissing] =
                    "The configured chat role '{0}' is no longer available. Using Agent.",

                [CoreAiStringKeys.ChatHelpDescription] = "List the chat commands, or describe one.",
                [CoreAiStringKeys.ChatHelpUnknownCommand] =
                    "Unknown command {0}{1}. Type {0}help for the list.",
                [CoreAiStringKeys.ChatHelpAliases] = "\nAliases: ",
                [CoreAiStringKeys.ChatHelpEmpty] = "No commands are registered.",
                [CoreAiStringKeys.ChatHelpCommands] = "Commands:",
                [CoreAiStringKeys.ChatAgentDescription] = "Show the agent that answers, or switch to another role.",
                [CoreAiStringKeys.ChatAgentCurrent] = "Agent: {0}. Available: {1}",
                [CoreAiStringKeys.ChatAgentUnknown] = "Unknown agent '{0}'. Available: {1}",
                [CoreAiStringKeys.ChatAgentSelected] = "Agent: {0}.",
                [CoreAiStringKeys.ChatAnyRole] = "any role id",
                [CoreAiStringKeys.ChatModelDescription] = "Show the model profile of the active agent, or switch it.",
                [CoreAiStringKeys.ChatModelUnavailable] =
                    "Model switching is not available: no model routing is configured.",
                [CoreAiStringKeys.ChatModelCurrent] = "Model for {0}: {1}. Profiles: {2}.",
                [CoreAiStringKeys.ChatModelUnknown] = "Unknown model profile '{0}'. Profiles: {1}.",
                [CoreAiStringKeys.ChatModelFailed] = "Could not switch the model of {0}.",
                [CoreAiStringKeys.ChatModelFailedWithDetail] = "Could not switch the model of {0}: {1}",
                [CoreAiStringKeys.ChatModelSelected] = "Model for {0}: {1}.",
                [CoreAiStringKeys.ChatModelAutomatic] = "automatic",
                [CoreAiStringKeys.ChatStopDescription] = "Stop the agent's current answer.",
                [CoreAiStringKeys.ChatStopNothing] = "Nothing to stop.",
                [CoreAiStringKeys.ChatCompactDescription] =
                    "Summarize the conversation so far into one summary and continue from it.",
                [CoreAiStringKeys.ChatCompactBusy] = "Wait for the answer to end (or {0}stop it), then {0}compact.",
                [CoreAiStringKeys.ChatCompactRunning] = "Nothing was compacted: a compaction is already running.",
                [CoreAiStringKeys.ChatCompactStarted] = "Compacting the conversation with {0}...",
                [CoreAiStringKeys.ChatCompactStopped] = "Nothing was compacted: the operation was stopped.",
                [CoreAiStringKeys.ChatCompactNoResult] = "Nothing was compacted: the service returned no result.",
                [CoreAiStringKeys.ChatCompactFailed] = "Nothing was compacted: {0}",

                [CoreAiStringKeys.HubPageWorld] = "World",
                [CoreAiStringKeys.HubPageAbout] = "About",
                [CoreAiStringKeys.HubPageChat] = "Chat",
                [CoreAiStringKeys.HubPageSettings] = "AI Settings",
                [CoreAiStringKeys.HubPageGraphics] = "Graphics",
                [CoreAiStringKeys.HubPageStatistics] = "Statistics",
                [CoreAiStringKeys.HubPageControls] = "Controls",
                [CoreAiStringKeys.HubWidgetApiUsage] = "API usage",
                [CoreAiStringKeys.HubWidgetLatestCost] = "Latest request cost",
                [CoreAiStringKeys.HubWidgetLastTurn] = "Last turn",
                [CoreAiStringKeys.HubWidgetThisSession] = "This session",
                [CoreAiStringKeys.HubWidgetSavedTotal] = "Saved total",
                [CoreAiStringKeys.HubWidgetLastRequest] = "Last request",
                [CoreAiStringKeys.HubWidgetResetUsage] = "Reset usage for this endpoint",
                [CoreAiStringKeys.HubWidgetSaved] = "Saved",
                [CoreAiStringKeys.HubWidgetWorking] = "Working...",
                [CoreAiStringKeys.HubWidgetUnsaved] = "Unsaved changes",
                [CoreAiStringKeys.HubWidgetSaving] = "Saving...",
                [CoreAiStringKeys.HubWidgetApply] = "Apply",
                [CoreAiStringKeys.HubWidgetSave] = "Save",
                [CoreAiStringKeys.HubWidgetSaveAndUse] = "Save and use",
                [CoreAiStringKeys.HubWidgetMissing] = "Missing: {0}",
                [CoreAiStringKeys.HubWidgetForgetKey] = "Forget key",
                [CoreAiStringKeys.HubWidgetFetchModels] = "Fetch models",
                [CoreAiStringKeys.HubWidgetResetDefaults] = "Reset to defaults",

                [CoreAiStringKeys.ChatOverlayTouch] = "Chat",
                [CoreAiStringKeys.ChatPanelApi] = "API",
                [CoreAiStringKeys.ChatPanelLoadOlder] = "Load older messages"
            };
        }
    }
}
