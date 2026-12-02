using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Localization;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// The commands every in-world chat starts with: <c>/help</c>, <c>/agent</c>, <c>/model</c>, <c>/stop</c> and
    /// <c>/compact</c>.
    /// Each is an ordinary <see cref="IChatCommand"/>: a game replaces one by registering its own under the same
    /// name with <c>replaceExisting: true</c>, or removes it with <see cref="IChatCommandRegistry.Unregister"/>.
    /// </summary>
    public static class ChatOverlayBuiltInCommands
    {
        /// <summary>
        /// Registers the built-ins whose names are still free (a command the game registered first wins).
        /// <paramref name="models"/> may be null, which leaves <c>/model</c> out; <paramref name="compactor"/> may be
        /// null, which leaves <c>/compact</c> out. Dispose the result to remove them.
        /// </summary>
        public static IDisposable RegisterAll(IChatCommandRegistry registry, IChatAgentSelector agents,
            IChatModelSelector models, IChatTurnControl turns, IChatConversationCompactor compactor = null)
        {
            if (registry == null) throw new ArgumentNullException(paramName: nameof(registry));

            List<IDisposable> handles = new();
            TryAdd(registry: registry, command: new HelpChatCommand(), handles: handles);
            if (agents != null)
                TryAdd(registry: registry, command: new AgentChatCommand(agents: agents), handles: handles);

            if (models != null && agents != null)
                TryAdd(registry: registry, command: new ModelChatCommand(models: models, agents: agents),
                    handles: handles);

            if (turns != null) TryAdd(registry: registry, command: new StopChatCommand(turns: turns), handles: handles);

            if (compactor != null && agents != null)
                TryAdd(registry: registry,
                    command: new CompactChatCommand(compactor: compactor, agents: agents, turns: turns),
                    handles: handles);

            return new CompositeHandle(handles: handles);
        }

        private static void TryAdd(IChatCommandRegistry registry, IChatCommand command, List<IDisposable> handles)
        {
            if (registry.TryResolve(nameOrAlias: command.Name, command: out _)) return;

            foreach (string alias in command.Aliases)
                if (registry.TryResolve(nameOrAlias: alias, command: out _))
                    return;

            handles.Add(item: registry.Register(command: command));
        }

        internal static string JoinRoles(IReadOnlyList<string> roles)
        {
            return roles == null || roles.Count == 0
                ? Text(key: CoreAiStringKeys.ChatAnyRole, fallback: "any role id")
                : string.Join(separator: ", ", values: roles);
        }

        internal static string Text(string key, string fallback)
        {
            return CoreAiLocalization.Current.Get(key: key, fallback: fallback);
        }

        internal static string Format(string key, string fallback, params object[] arguments)
        {
            return CoreAiLocalization.Current.Format(key: key, fallback: fallback, arguments: arguments);
        }

        private sealed class CompositeHandle : IDisposable
        {
            private List<IDisposable> _handles;

            public CompositeHandle(List<IDisposable> handles)
            {
                _handles = handles;
            }

            public void Dispose()
            {
                List<IDisposable> handles = _handles;
                _handles = null;
                if (handles == null) return;

                foreach (IDisposable handle in handles) handle.Dispose();
            }
        }
    }

    /// <summary><c>/help [command]</c>: lists the commands, or describes one.</summary>
    public sealed class HelpChatCommand : IChatCommand
    {
        private static readonly string[] HelpAliases = { "?" };

        /// <inheritdoc />
        public string Name => "help";

        /// <inheritdoc />
        public IReadOnlyList<string> Aliases => HelpAliases;

        /// <inheritdoc />
        public string Usage => "[command]";

        /// <inheritdoc />
        public string Description => ChatOverlayBuiltInCommands.Text(
            key: CoreAiStringKeys.ChatHelpDescription, fallback: "List the chat commands, or describe one.");

        /// <inheritdoc />
        public ChatCommandResult Execute(ChatCommandContext context)
        {
            char prefix = context.Prefix;
            if (context.Invocation.HasArguments)
            {
                string wanted = context.Invocation.ArgumentAt(index: 0);
                if (!context.Registry.TryResolve(nameOrAlias: wanted.TrimStart(trimChar: prefix),
                        command: out IChatCommand command))
                    return ChatCommandResult.Failed(
                        reply: ChatOverlayBuiltInCommands.Format(
                            key: CoreAiStringKeys.ChatHelpUnknownCommand,
                            fallback: "Unknown command {0}{1}. Type {0}help for the list.",
                            arguments: new object[] { prefix, wanted.TrimStart(trimChar: prefix) }));

                StringBuilder detail = new();
                detail.Append(value: Describe(command: command, prefix: prefix));
                if (command.Aliases != null && command.Aliases.Count > 0)
                {
                    detail.Append(value: ChatOverlayBuiltInCommands.Text(
                        key: CoreAiStringKeys.ChatHelpAliases, fallback: "\nAliases: "));
                    for (int i = 0; i < command.Aliases.Count; i++)
                        detail.Append(value: i == 0 ? "" : ", ").Append(value: prefix)
                            .Append(value: command.Aliases[index: i]);
                }

                return ChatCommandResult.Handled(reply: detail.ToString());
            }

            IReadOnlyList<IChatCommand> commands = context.Registry.Commands;
            if (commands.Count == 0)
                return ChatCommandResult.Handled(reply: ChatOverlayBuiltInCommands.Text(
                    key: CoreAiStringKeys.ChatHelpEmpty, fallback: "No commands are registered."));

            StringBuilder list = new(value: ChatOverlayBuiltInCommands.Text(
                key: CoreAiStringKeys.ChatHelpCommands, fallback: "Commands:"));
            foreach (IChatCommand command in commands)
                list.Append(value: '\n').Append(value: Describe(command: command, prefix: prefix));

            return ChatCommandResult.Handled(reply: list.ToString());
        }

        private static string Describe(IChatCommand command, char prefix)
        {
            string usage = string.IsNullOrWhiteSpace(value: command.Usage) ? "" : " " + command.Usage.Trim();
            string description = string.IsNullOrWhiteSpace(value: command.Description)
                ? ""
                : " - " + command.Description.Trim();
            return prefix + command.Name + usage + description;
        }
    }

    /// <summary><c>/agent [role]</c>: shows or switches the agent role that answers.</summary>
    public sealed class AgentChatCommand : IChatCommand
    {
        private readonly IChatAgentSelector _agents;

        /// <summary>Creates the command over <paramref name="agents"/>.</summary>
        public AgentChatCommand(IChatAgentSelector agents)
        {
            _agents = agents ?? throw new ArgumentNullException(paramName: nameof(agents));
        }

        /// <inheritdoc />
        public string Name => "agent";

        /// <inheritdoc />
        public IReadOnlyList<string> Aliases => Array.Empty<string>();

        /// <inheritdoc />
        public string Usage => "[role]";

        /// <inheritdoc />
        public string Description => ChatOverlayBuiltInCommands.Text(
            key: CoreAiStringKeys.ChatAgentDescription,
            fallback: "Show the agent that answers, or switch to another role.");

        /// <inheritdoc />
        public ChatCommandResult Execute(ChatCommandContext context)
        {
            if (!context.Invocation.HasArguments)
                return ChatCommandResult.Handled(reply: ChatOverlayBuiltInCommands.Format(
                    key: CoreAiStringKeys.ChatAgentCurrent, fallback: "Agent: {0}. Available: {1}",
                    arguments: new object[]
                    {
                        _agents.ActiveRoleId,
                        ChatOverlayBuiltInCommands.JoinRoles(roles: _agents.AvailableRoles)
                    }));

            string wanted = context.Invocation.ArgumentAt(index: 0);
            if (!_agents.TrySelect(roleId: wanted, selectedRoleId: out string selected))
                return ChatCommandResult.Failed(reply: ChatOverlayBuiltInCommands.Format(
                    key: CoreAiStringKeys.ChatAgentUnknown, fallback: "Unknown agent '{0}'. Available: {1}",
                    arguments: new object[]
                    {
                        wanted, ChatOverlayBuiltInCommands.JoinRoles(roles: _agents.AvailableRoles)
                    }));

            return ChatCommandResult.Handled(reply: ChatOverlayBuiltInCommands.Format(
                key: CoreAiStringKeys.ChatAgentSelected, fallback: "Agent: {0}.", arguments: selected));
        }
    }

    /// <summary><c>/model [profile|auto]</c>: shows or switches the model profile of the active agent.</summary>
    public sealed class ModelChatCommand : IChatCommand
    {
        private readonly IChatModelSelector _models;
        private readonly IChatAgentSelector _agents;

        /// <summary>Creates the command over the routing seam and the active agent.</summary>
        public ModelChatCommand(IChatModelSelector models, IChatAgentSelector agents)
        {
            _models = models ?? throw new ArgumentNullException(paramName: nameof(models));
            _agents = agents ?? throw new ArgumentNullException(paramName: nameof(agents));
        }

        /// <inheritdoc />
        public string Name => "model";

        /// <inheritdoc />
        public IReadOnlyList<string> Aliases => Array.Empty<string>();

        /// <inheritdoc />
        public string Usage => "[profile|auto]";

        /// <inheritdoc />
        public string Description => ChatOverlayBuiltInCommands.Text(
            key: CoreAiStringKeys.ChatModelDescription,
            fallback: "Show the model profile of the active agent, or switch it.");

        /// <inheritdoc />
        public ChatCommandResult Execute(ChatCommandContext context)
        {
            if (!_models.IsAvailable)
                return ChatCommandResult.Failed(reply: ChatOverlayBuiltInCommands.Text(
                    key: CoreAiStringKeys.ChatModelUnavailable,
                    fallback: "Model switching is not available: no model routing is configured."));

            string role = _agents.ActiveRoleId;
            IReadOnlyList<ChatModelProfile> profiles = _models.GetProfiles() ?? Array.Empty<ChatModelProfile>();
            if (!context.Invocation.HasArguments)
            {
                string current = _models.GetProfileForRole(roleId: role) ?? "";
                return ChatCommandResult.Handled(reply: ChatOverlayBuiltInCommands.Format(
                    key: CoreAiStringKeys.ChatModelCurrent, fallback: "Model for {0}: {1}. Profiles: {2}.",
                    arguments: new object[]
                    {
                        role, Label(profileId: current, profiles: profiles), ListProfiles(profiles: profiles)
                    }));
            }

            string wanted = context.Invocation.ArgumentText.Trim();
            string profileId;
            string label;
            if (IsAutomatic(value: wanted))
            {
                profileId = "";
                label = ChatOverlayBuiltInCommands.Text(
                    key: CoreAiStringKeys.ChatModelAutomatic, fallback: "automatic");
            }
            else if (TryFind(wanted: wanted, profiles: profiles, match: out ChatModelProfile match))
            {
                profileId = match.Id;
                label = match.DisplayName;
            }
            else
            {
                return ChatCommandResult.Failed(reply: ChatOverlayBuiltInCommands.Format(
                    key: CoreAiStringKeys.ChatModelUnknown, fallback: "Unknown model profile '{0}'. Profiles: {1}.",
                    arguments: new object[] { wanted, ListProfiles(profiles: profiles) }));
            }

            if (!_models.TryAssign(roleId: role, profileId: profileId, message: out string message))
                return ChatCommandResult.Failed(reply: string.IsNullOrWhiteSpace(value: message)
                    ? ChatOverlayBuiltInCommands.Format(key: CoreAiStringKeys.ChatModelFailed,
                        fallback: "Could not switch the model of {0}.", arguments: role)
                    : ChatOverlayBuiltInCommands.Format(key: CoreAiStringKeys.ChatModelFailedWithDetail,
                        fallback: "Could not switch the model of {0}: {1}",
                        arguments: new object[] { role, message }));

            return ChatCommandResult.Handled(reply: ChatOverlayBuiltInCommands.Format(
                key: CoreAiStringKeys.ChatModelSelected, fallback: "Model for {0}: {1}.",
                arguments: new object[] { role, label }));
        }

        private static bool IsAutomatic(string value)
        {
            return string.Equals(a: value, b: "auto", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: value, b: "automatic", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: value, b: "default", comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryFind(string wanted, IReadOnlyList<ChatModelProfile> profiles,
            out ChatModelProfile match)
        {
            foreach (ChatModelProfile profile in profiles)
                if (string.Equals(a: profile.Id, b: wanted, comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    match = profile;
                    return true;
                }

            foreach (ChatModelProfile profile in profiles)
                if (string.Equals(a: profile.DisplayName, b: wanted,
                        comparisonType: StringComparison.OrdinalIgnoreCase))
                {
                    match = profile;
                    return true;
                }

            match = default;
            return false;
        }

        private static string Label(string profileId, IReadOnlyList<ChatModelProfile> profiles)
        {
            if (string.IsNullOrWhiteSpace(value: profileId))
                return ChatOverlayBuiltInCommands.Text(
                    key: CoreAiStringKeys.ChatModelAutomatic, fallback: "automatic");

            foreach (ChatModelProfile profile in profiles)
                if (string.Equals(a: profile.Id, b: profileId, comparisonType: StringComparison.Ordinal))
                    return profile.DisplayName;

            return profileId;
        }

        private static string ListProfiles(IReadOnlyList<ChatModelProfile> profiles)
        {
            if (profiles.Count == 0) return "none yet (create one in Hub Settings)";

            StringBuilder list = new();
            for (int i = 0; i < profiles.Count; i++)
            {
                ChatModelProfile profile = profiles[index: i];
                list.Append(value: i == 0 ? "" : ", ").Append(value: profile.Id);
                bool named = !string.Equals(a: profile.DisplayName, b: profile.Id,
                    comparisonType: StringComparison.Ordinal);
                if (named || profile.Status.Length > 0)
                {
                    list.Append(value: " (");
                    if (named) list.Append(value: profile.DisplayName);

                    if (profile.Status.Length > 0) list.Append(value: named ? ", " : "").Append(value: profile.Status);

                    list.Append(value: ')');
                }
            }

            return list.ToString();
        }
    }

    /// <summary><c>/stop</c>: stops the agent's running answer.</summary>
    public sealed class StopChatCommand : IChatCommand
    {
        private readonly IChatTurnControl _turns;

        /// <summary>Creates the command over <paramref name="turns"/>.</summary>
        public StopChatCommand(IChatTurnControl turns)
        {
            _turns = turns ?? throw new ArgumentNullException(paramName: nameof(turns));
        }

        /// <inheritdoc />
        public string Name => "stop";

        /// <inheritdoc />
        public IReadOnlyList<string> Aliases => Array.Empty<string>();

        /// <inheritdoc />
        public string Usage => "";

        /// <inheritdoc />
        public string Description => ChatOverlayBuiltInCommands.Text(
            key: CoreAiStringKeys.ChatStopDescription, fallback: "Stop the agent's current answer.");

        /// <inheritdoc />
        public ChatCommandResult Execute(ChatCommandContext context)
        {
            return _turns.StopActiveTurn()
                ? ChatCommandResult.Handled()
                : ChatCommandResult.Handled(reply: ChatOverlayBuiltInCommands.Text(
                    key: CoreAiStringKeys.ChatStopNothing, fallback: "Nothing to stop."));
        }
    }

    /// <summary>
    /// <c>/compact [instruction]</c>: summarizes the conversation with the active agent now, like Claude Code's
    /// command. The history since the last summary becomes one frozen summary (the instruction says what it should
    /// keep, <c>/compact keep the build plan</c>), and the conversation continues from it. The reply comes when the
    /// summarizing request is done.
    /// </summary>
    public sealed class CompactChatCommand : IChatCommand
    {
        private readonly IChatConversationCompactor _compactor;
        private readonly IChatAgentSelector _agents;
        private readonly IChatTurnControl _turns;

        /// <summary>
        /// Creates the command over the compaction port and the active agent; <paramref name="turns"/> (may be null)
        /// refuses a compaction while an answer is being produced.
        /// </summary>
        public CompactChatCommand(IChatConversationCompactor compactor, IChatAgentSelector agents,
            IChatTurnControl turns = null)
        {
            _compactor = compactor ?? throw new ArgumentNullException(paramName: nameof(compactor));
            _agents = agents ?? throw new ArgumentNullException(paramName: nameof(agents));
            _turns = turns;
        }

        /// <inheritdoc />
        public string Name => "compact";

        /// <inheritdoc />
        public IReadOnlyList<string> Aliases => Array.Empty<string>();

        /// <inheritdoc />
        public string Usage => "[what to keep]";

        /// <inheritdoc />
        public string Description => ChatOverlayBuiltInCommands.Text(
            key: CoreAiStringKeys.ChatCompactDescription,
            fallback: "Summarize the conversation so far into one summary and continue from it.");

        /// <inheritdoc />
        public ChatCommandResult Execute(ChatCommandContext context)
        {
            // WHY refused mid-turn: the running turn commits its own messages (and its own checkpoint) when it ends,
            // so a summary written under it would describe a conversation that is still changing.
            if (_turns != null && _turns.IsTurnActive)
                return ChatCommandResult.Failed(reply: ChatOverlayBuiltInCommands.Format(
                    key: CoreAiStringKeys.ChatCompactBusy,
                    fallback: "Wait for the answer to end (or {0}stop it), then {0}compact.",
                    arguments: context.Prefix));

            ChatOverlayController owner = context.Messages as ChatOverlayController;
            CancellationTokenSource pending = owner?.BeginCompaction();
            if (owner != null && pending == null)
                return ChatCommandResult.Failed(reply: ChatOverlayBuiltInCommands.Text(
                    key: CoreAiStringKeys.ChatCompactRunning,
                    fallback: "Nothing was compacted: a compaction is already running."));

            string role = _agents.ActiveRoleId;
            string instruction = context.Invocation.HasArguments ? context.Invocation.ArgumentText.Trim() : "";
            // WHY not awaited: a command returns at once and posts its outcome later (IChatCommand); RunAsync
            // catches every fault and shows it, so nothing escapes the discarded task.
            _ = RunAsync(role: role, instruction: instruction, messages: context.Messages,
                owner: owner, pending: pending);
            return ChatCommandResult.Handled(reply: ChatOverlayBuiltInCommands.Format(
                key: CoreAiStringKeys.ChatCompactStarted,
                fallback: "Compacting the conversation with {0}...", arguments: role));
        }

        private async Task RunAsync(string role, string instruction, IChatOverlayMessages messages,
            ChatOverlayController owner, CancellationTokenSource pending)
        {
            string reply;
            try
            {
                Ai.ConversationCompactionResult result = await _compactor.CompactAsync(roleId: role,
                    instruction: instruction, cancellationToken: pending?.Token ?? CancellationToken.None);
                reply = result?.Describe() ?? ChatOverlayBuiltInCommands.Text(
                    key: CoreAiStringKeys.ChatCompactNoResult,
                    fallback: "Nothing was compacted: the service returned no result.");
            }
            catch (OperationCanceledException) when (pending?.IsCancellationRequested == true)
            {
                reply = ChatOverlayBuiltInCommands.Text(
                    key: CoreAiStringKeys.ChatCompactStopped,
                    fallback: "Nothing was compacted: the operation was stopped.");
            }
            catch (Exception ex)
            {
                reply = ChatOverlayBuiltInCommands.Format(
                    key: CoreAiStringKeys.ChatCompactFailed,
                    fallback: "Nothing was compacted: {0}", arguments: ex.Message);
            }
            finally
            {
                owner?.EndCompaction(source: pending);
            }

            messages?.PostSystemMessage(text: reply);
        }
    }
}
