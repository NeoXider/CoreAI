using System;
using CoreAI.Logging;

namespace CoreAI.ChatOverlay
{
    /// <summary>What the chat does with one submitted line.</summary>
    public enum ChatDispatchKind
    {
        /// <summary>Nothing to do (an empty line).</summary>
        Ignored = 0,

        /// <summary>A command ran; its reply (may be empty) is shown locally.</summary>
        Handled = 1,

        /// <summary>A command refused or failed; the reply is shown locally as an error.</summary>
        Failed = 2,

        /// <summary>No command has that name; the reply is shown locally and nothing reaches the model.</summary>
        UnknownCommand = 3,

        /// <summary>The text goes to the model.</summary>
        SendToModel = 4
    }

    /// <summary>Decision of <see cref="ChatCommandDispatcher.Dispatch"/>.</summary>
    public readonly struct ChatDispatchResult
    {
        private readonly string _reply;
        private readonly string _modelText;
        private readonly string _roleId;
        private readonly string _commandName;

        /// <summary>Creates a result.</summary>
        public ChatDispatchResult(ChatDispatchKind kind, string reply = "", string modelText = "", string roleId = "",
            string commandName = "")
        {
            Kind = kind;
            _reply = reply ?? "";
            _modelText = modelText ?? "";
            _roleId = roleId ?? "";
            _commandName = commandName ?? "";
        }

        /// <summary>What to do.</summary>
        public ChatDispatchKind Kind { get; }

        /// <summary>Local reply; never null.</summary>
        public string Reply => _reply ?? "";

        /// <summary>Text for the model when <see cref="Kind"/> is <see cref="ChatDispatchKind.SendToModel"/>.</summary>
        public string ModelText => _modelText ?? "";

        /// <summary>Role that answers; empty means the active role.</summary>
        public string RoleId => _roleId ?? "";

        /// <summary>The command name as typed, for a command line; empty otherwise.</summary>
        public string CommandName => _commandName ?? "";
    }

    /// <summary>
    /// Routes one submitted line: commands are parsed and run locally before anything reaches the model, an
    /// unknown command answers locally, and only plain text (or a command that asks for it) is sent on.
    /// </summary>
    public sealed class ChatCommandDispatcher
    {
        private readonly IChatCommandRegistry _registry;
        private readonly ChatOverlayOptions _options;
        private readonly IChatOverlayMessages _messages;
        private readonly ILog _log;

        /// <summary>Creates a dispatcher over <paramref name="registry"/>.</summary>
        public ChatCommandDispatcher(IChatCommandRegistry registry, ChatOverlayOptions options = null,
            IChatOverlayMessages messages = null, ILog log = null)
        {
            _registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
            _options = options ?? new ChatOverlayOptions();
            _messages = messages;
            _log = log ?? NullLog.Instance;
        }

        /// <summary>Decides what <paramref name="text"/> is and runs it when it is a command.</summary>
        public ChatDispatchResult Dispatch(string text)
        {
            char prefix = _options.CommandPrefix;
            ChatInputKind kind = ChatCommandParser.Classify(text: text, prefix: prefix,
                invocation: out ChatCommandInvocation invocation,
                modelText: out string modelText);
            if (kind == ChatInputKind.Empty) return new ChatDispatchResult(kind: ChatDispatchKind.Ignored);

            if (kind == ChatInputKind.Text)
                return new ChatDispatchResult(kind: ChatDispatchKind.SendToModel, modelText: modelText);

            string name = invocation.Name;
            if (name.Length == 0)
                return new ChatDispatchResult(kind: ChatDispatchKind.UnknownCommand,
                    reply: _options.WithPrefix(template: _options.EmptyCommandText));

            if (!_registry.TryResolve(nameOrAlias: name, command: out IChatCommand command))
                return new ChatDispatchResult(kind: ChatDispatchKind.UnknownCommand,
                    reply: _options.WithPrefix(template: _options.UnknownCommandFormat)
                        .Replace(oldValue: "{command}", newValue: name),
                    commandName: name);

            ChatCommandResult result;
            try
            {
                result = command.Execute(context: new ChatCommandContext(invocation: invocation, registry: _registry,
                    messages: _messages, prefix: prefix));
            }
            catch (Exception ex)
            {
                _log.Error(message: $"[ChatOverlay] Command {prefix}{name} threw: {ex}", tag: LogTag.Core);
                return new ChatDispatchResult(kind: ChatDispatchKind.Failed,
                    reply: _options.WithPrefix(template: _options.CommandFailedFormat)
                        .Replace(oldValue: "{command}", newValue: name)
                        .Replace(oldValue: "{error}", newValue: ex.Message),
                    commandName: name);
            }

            switch (result.Outcome)
            {
                case ChatCommandOutcome.Failed:
                    return new ChatDispatchResult(kind: ChatDispatchKind.Failed, reply: result.Reply,
                        commandName: name);
                case ChatCommandOutcome.SendToModel:
                    if (string.IsNullOrWhiteSpace(value: result.ModelText))
                        return new ChatDispatchResult(kind: ChatDispatchKind.Failed,
                            reply: _options.WithPrefix(template: _options.CommandFailedFormat)
                                .Replace(oldValue: "{command}", newValue: name)
                                .Replace(oldValue: "{error}", newValue: "it produced no text for the AI"),
                            commandName: name);

                    return new ChatDispatchResult(kind: ChatDispatchKind.SendToModel, reply: result.Reply,
                        modelText: result.ModelText.Trim(), roleId: result.RoleId, commandName: name);
                default:
                    return new ChatDispatchResult(kind: ChatDispatchKind.Handled, reply: result.Reply,
                        commandName: name);
            }
        }
    }
}
