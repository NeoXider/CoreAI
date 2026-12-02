using System;
using System.Collections.Generic;
using CoreAI.Ai;

namespace CoreAI.ChatOverlay
{
    /// <summary>Optional history status used when the overlay opens a shared chat session.</summary>
    public interface IChatOverlaySessionSource
    {
        string ResolveChatRole(string roleId, out string notice);
        string DescribeChatSession(string roleId);
    }

    /// <summary>
    /// Optional presentation boundary for a sender's existing usage tracker and request progress.
    /// Read on the chat thread; implementations must not include credentials or conversation content.
    /// A sender without this interface keeps working with no diagnostics line.
    /// </summary>
    public interface IChatOverlayDiagnosticsSource
    {
        /// <summary>Measured usage and optional estimated cost, formatted by the host; empty when hidden or unavailable.</summary>
        string UsageText { get; }

        /// <summary>Ephemeral provider retry status; empty outside the active request's backoff.</summary>
        string RequestStatus { get; }
    }

    /// <summary>One message the in-world chat sends to the model.</summary>
    public sealed class ChatOverlayTurnRequest
    {
        /// <summary>The player's text.</summary>
        public string Text { get; set; } = "";

        /// <summary>Agent role that answers.</summary>
        public string RoleId { get; set; } = "";

        /// <summary>True for an explicit role selected by the host for this turn.</summary>
        public bool IsHostTurn { get; set; }

        /// <summary>Correlation id the tool-call events of this turn carry; the chat uses it to follow its own turn.</summary>
        public string TraceId { get; set; } = "";

        internal bool IsSubAgentWake { get; set; }

        /// <summary>False forces a buffered answer; null follows the role and global streaming settings.</summary>
        public bool? StreamingOverride { get; set; }

        /// <summary>Routing profile for this turn only; empty uses the role's assignment.</summary>
        public string RoutingProfileId { get; set; } = "";

        /// <summary>Whether the turn reads and extends the role's chat history (<see cref="AiTaskRequest.HistoryMode"/>).</summary>
        public AiTaskHistoryMode HistoryMode { get; set; }

        /// <summary>
        /// Lines the player sends while this turn runs; null takes none. A sender passes it on as
        /// <see cref="AiTaskRequest.Inbox"/>, so the running turn reads them at its next step.
        /// </summary>
        public LlmTurnInbox Inbox { get; set; }

        /// <summary>Request-local provider progress shared with the host's retry decorator and idle deadline.</summary>
        public LlmRequestProgress Progress { get; set; } = new();

        /// <summary>The requesting surface's interactive question channel, when available.</summary>
        public IAskUserSession Questions { get; set; }
    }

    /// <summary>
    /// Receives one turn's progress. The sender calls it on the thread that owns the chat (the Unity main thread)
    /// and calls exactly one of <see cref="OnCompleted"/> or <see cref="OnFailed"/> at the end.
    /// </summary>
    public interface IChatOverlayTurnObserver
    {
        /// <summary>A streamed piece of the answer, a progress hint, or a terminal chunk that may carry a failure.</summary>
        void OnChunk(LlmStreamChunk chunk);

        /// <summary>The answer is complete.</summary>
        void OnCompleted();

        /// <summary>The turn ended without a complete answer.</summary>
        void OnFailed(ChatOverlayTurnFailure failure);
    }

    internal interface IChatOverlayUnfinishedWorkObserver
    {
        void OnUnfinishedWork(IReadOnlyList<string> rows);
    }

    /// <summary>A running turn the chat can stop.</summary>
    public interface IChatOverlayTurn
    {
        /// <summary>Cancels the request; the observer then gets a cancelled failure (or nothing, if it already ended).</summary>
        void Cancel();
    }

    /// <summary>
    /// Sends the chat's messages to an agent. The default sends through <c>CoreAiChatService</c>, the same
    /// service the chat panel uses; a game can replace it to route the chat anywhere.
    /// </summary>
    public interface IChatOverlayTurnSender
    {
        /// <summary>False when no AI service is connected; the chat then answers locally.</summary>
        bool IsAvailable { get; }

        /// <summary>Starts a turn and reports it to <paramref name="observer"/>; never throws for a model failure.</summary>
        IChatOverlayTurn Send(ChatOverlayTurnRequest request, IChatOverlayTurnObserver observer);

        /// <summary>Asks the agent pipeline to stop the role's work beyond this chat's own request.</summary>
        void StopAgent(string roleId);
    }

    /// <summary>Optional player-scoped indication that the selected role still has conversation context.</summary>
    public interface IChatOverlayRetainedConversation
    {
        /// <summary>Reports whether the player's conversation with the role can be carried into the next turn.</summary>
        bool HasRetainedConversation(string roleId);
    }

    /// <summary>How a turn ended without an answer.</summary>
    public enum ChatOverlayTurnFailureKind
    {
        /// <summary>A provider, transport or pipeline failure.</summary>
        Error = 0,

        /// <summary>The turn made no progress within its deadline.</summary>
        Timeout = 1,

        /// <summary>Somebody stopped the turn.</summary>
        Cancelled = 2
    }

    /// <summary>Why a turn ended without an answer, with a sentence for the player.</summary>
    public readonly struct ChatOverlayTurnFailure
    {
        private readonly string _message;

        /// <summary>Creates a failure.</summary>
        public ChatOverlayTurnFailure(ChatOverlayTurnFailureKind kind, string message,
            LlmErrorCode errorCode = LlmErrorCode.None, Exception exception = null)
        {
            Kind = kind;
            _message = message ?? "";
            ErrorCode = errorCode;
            Exception = exception;
        }

        /// <summary>How the turn ended.</summary>
        public ChatOverlayTurnFailureKind Kind { get; }

        /// <summary>One readable sentence for the feed; never null.</summary>
        public string Message => _message ?? "";

        /// <summary>The typed failure category when known.</summary>
        public LlmErrorCode ErrorCode { get; }

        /// <summary>The exception behind the failure, for logs; may be null.</summary>
        public Exception Exception { get; }

        /// <summary>
        /// Maps a failure reported as data (a failed result, a terminal chunk) to a failure with the player-facing
        /// sentence of <see cref="LlmErrorPresentation"/>.
        /// </summary>
        public static ChatOverlayTurnFailure FromErrorCode(LlmErrorCode errorCode, int? retryAfterSeconds = null,
            string message = null)
        {
            switch (errorCode)
            {
                case LlmErrorCode.Cancelled:
                    return new ChatOverlayTurnFailure(kind: ChatOverlayTurnFailureKind.Cancelled,
                        message: message ?? LlmErrorPresentation.ForErrorCode(errorCode: errorCode), errorCode: errorCode);
                case LlmErrorCode.Timeout:
                    return new ChatOverlayTurnFailure(kind: ChatOverlayTurnFailureKind.Timeout,
                        message: message ?? LlmErrorPresentation.ForErrorCode(errorCode: errorCode), errorCode: errorCode);
                default:
                    LlmErrorCode code = errorCode == LlmErrorCode.None ? LlmErrorCode.ProviderError : errorCode;
                    return new ChatOverlayTurnFailure(kind: ChatOverlayTurnFailureKind.Error,
                        message: message ?? LlmErrorPresentation.ForErrorCode(errorCode: code,
                            retryAfterSeconds: retryAfterSeconds), errorCode: code);
            }
        }
    }
}
