#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// MEAI native function loop with CoreAI policy hooks; a host-context fallback supports threadless WebGL.
    /// Duplicate detection, error tracking and notification belong to <see cref="ToolExecutionPolicy"/>.
    /// </summary>
    public sealed class SmartToolCallingChatClient : MEAI.IChatClient
    {
        /// <summary>The largest decoded camera image that is lifted into an image part (4 MB).</summary>
        internal const int MaxCameraImageBytes = LlmToolImageResult.MaxImageBytes;

        /// <summary>
        /// True for the camera tool names whose results are lifted. Case-insensitive on purpose: a call the model
        /// wrote as <c>Camera_Capture</c> is repaired to the real tool and runs, so the history holds the model's
        /// spelling while <see cref="ToolExecutionPolicy"/> sees the canonical one; both must land on one rule.
        /// </summary>
        internal static bool IsCameraToolName(string name)
        {
            return string.Equals(a: name, b: "camera_capture", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(a: name, b: "screenshot", comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True for the tools whose typed images are delivered as a camera frame: the camera prompt, and each new
        /// frame replacing the previous one. The names of <see cref="IsCameraToolName"/>; the removed scene tool
        /// <c>capture_camera</c> is no longer one of them. Every other tool's images keep their own feedback message.
        /// </summary>
        internal static bool IsCameraFrameToolName(string name)
        {
            return IsCameraToolName(name: name);
        }

        internal static bool UsesCameraFeedback(string toolName, LlmToolImageResult result)
        {
            // WHY: the camera summary still identifies the frame if its call was pruned.
            return IsCameraFrameToolName(name: toolName) || result.IsLegacyCameraResult ||
                   (toolName == null && result.Text.Contains(value: "\"camera\""));
        }

        /// <summary>
        /// The one rule for what counts as a liftable legacy camera result: a JSON object with <c>ok</c> exactly
        /// <c>true</c> and a <c>dataUrl</c> of the form <c>data:image/(jpeg|png|webp|gif);base64,...</c> whose
        /// decoded size is 1 byte to <see cref="MaxCameraImageBytes"/>. Everything else is ordinary tool text.
        /// The payload is decoded straight from the parsed string (no substring copy); an oversized one is refused
        /// before it is decoded.
        /// </summary>
        /// <remarks>
        /// WHY shared: <see cref="ToolExecutionPolicy"/> converts exactly the results this accepts into an
        /// <see cref="LlmToolImageResult"/> (decoded once, there), and the lifter applies the same rule to a
        /// history that never went through the policy, so both paths agree on which results carry an image.
        /// <c>ok</c> must be the JSON boolean <c>true</c>: <c>"true"</c>, <c>1</c> or <c>"yes"</c> are ordinary text.
        /// </remarks>
        internal static bool TryReadLiftableCameraImage(string resultText, out JObject payload, out AiAttachment image)
        {
            payload = null;
            image = null;
            if (string.IsNullOrEmpty(value: resultText)) return false;

            try
            {
                JObject parsed = JObject.Parse(json: resultText);
                if (parsed[propertyName: "ok"] is not JValue { Type: JTokenType.Boolean } ok || !(bool)ok ||
                    parsed[propertyName: "dataUrl"] is not JValue { Type: JTokenType.String } dataUrl ||
                    !AiAttachment.TryDecodeDataUrl(dataUrl: (string)dataUrl, maxDecodedBytes: MaxCameraImageBytes,
                        imagesOnly: true,
                        bytes: out ReadOnlyMemory<byte> bytes, mediaType: out string mediaType))
                    return false;

                payload = parsed;
                image = AiAttachment.Image(data: bytes, mediaType: mediaType);
                return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidCastException)
            {
                return false;
            }
        }

        /// <summary>
        /// Moves tool images into user image messages before the next request (tool messages cannot carry images
        /// on OpenAI-compatible APIs). Two sources, lifted once each (idempotent through
        /// <paramref name="liftedCallIds"/>):
        /// <list type="bullet">
        /// <item><description>an <see cref="LlmToolImageResult"/> result (any tool, and every camera result that
        /// went through <see cref="ToolExecutionPolicy"/>): its images are moved as-is — no parse, no decode — and
        /// the tool message keeps only its <see cref="LlmToolImageResult.Text"/>;</description></item>
        /// <item><description>a legacy camera JSON string with a base64 <c>dataUrl</c> in a history that never went
        /// through the policy: parsed and decoded here.</description></item>
        /// </list>
        /// Camera frames (<see cref="IsCameraFrameToolName"/>) go into ONE message with
        /// <see cref="ToolCallHistoryTrimmer.CameraFeedbackPrompt"/>. Other images use the tool-labelled prompt.
        /// Feedback stays in append order until a compaction replaces its exchange.
        /// </summary>
        public static void LiftCameraImages(List<MEAI.ChatMessage> messages, ref HashSet<string> liftedCallIds)
        {
            HashSet<string> cameraCallIds = null;
            for (int m = 0; m < messages.Count; m++)
            {
                MEAI.ChatMessage message = messages[index: m];
                for (int i = 0; i < message.Contents.Count; i++)
                    if (message.Contents[index: i] is MEAI.FunctionCallContent call &&
                        IsCameraToolName(name: call.Name) &&
                        !string.IsNullOrEmpty(value: call.CallId) &&
                        (liftedCallIds == null || !liftedCallIds.Contains(item: call.CallId)))
                    {
                        cameraCallIds ??= new HashSet<string>(comparer: StringComparer.Ordinal);
                        cameraCallIds.Add(item: call.CallId);
                    }
            }

            List<MEAI.AIContent> images = null;
            List<MEAI.ChatMessage> toolImageFeedback = null;
            for (int m = 0; m < messages.Count; m++)
            {
                MEAI.ChatMessage message = messages[index: m];
                for (int i = 0; i < message.Contents.Count; i++)
                {
                    if (message.Contents[index: i] is not MEAI.FunctionResultContent result ||
                        (liftedCallIds != null && liftedCallIds.Contains(item: result.CallId ?? "")))
                        continue;

                    if (result.Result is LlmToolImageResult typed)
                    {
                        typed = typed.KeepDeliverable();
                        string toolName = FindCallName(messages: messages, callId: result.CallId);
                        if (UsesCameraFeedback(toolName: toolName, result: typed))
                        {
                            for (int k = 0; k < typed.Images.Count; k++)
                                (images ??= new List<MEAI.AIContent>()).Add(
                                    item: AiUserMessageBuilder.BuildImageContent(attachment: typed.Images[index: k]));
                        }
                        else if (typed.Images.Count > 0)
                        {
                            List<MEAI.AIContent> contents = new(capacity: typed.Images.Count + 1)
                            {
                                new MEAI.TextContent(
                                    text: ToolCallHistoryTrimmer.ToolImageFeedbackPrompt(toolName: toolName,
                                        imageCount: typed.Images.Count))
                            };
                            for (int k = 0; k < typed.Images.Count; k++)
                                contents.Add(
                                    item: AiUserMessageBuilder.BuildImageContent(attachment: typed.Images[index: k]));

                            MEAI.ChatMessage toolFeedback = new(role: MEAI.ChatRole.User, contents: contents);
                            ToolCallHistoryTrimmer.MarkToolImageFeedback(message: toolFeedback);
                            (toolImageFeedback ??= new List<MEAI.ChatMessage>()).Add(item: toolFeedback);
                        }

                        message.Contents[index: i] =
                            new MEAI.FunctionResultContent(callId: result.CallId, result: typed.Text);
                        (liftedCallIds ??= new HashSet<string>(comparer: StringComparer.Ordinal)).Add(
                            item: result.CallId);
                        continue;
                    }

                    string resultText = result.Result?.ToString() ?? "";
                    // WHY: Some providers retain the tool result after pruning its call message.
                    // WHY: The camera JSON still identifies the frame and must reach the image channel.
                    if ((cameraCallIds == null || !cameraCallIds.Contains(item: result.CallId ?? "")) &&
                        (!resultText.Contains(value: "\"dataUrl\"") || !resultText.Contains(value: "\"camera\"")))
                        continue;

                    // WHY: A malformed camera response remains ordinary tool feedback.
                    if (!TryReadLiftableCameraImage(resultText: resultText, payload: out JObject payload,
                            image: out AiAttachment image)) continue;

                    (images ??= new List<MEAI.AIContent>()).Add(
                        item: AiUserMessageBuilder.BuildImageContent(attachment: image));
                    payload.Remove(propertyName: "dataUrl");
                    payload[propertyName: "imageAttached"] = true;
                    message.Contents[index: i] = new MEAI.FunctionResultContent(callId: result.CallId,
                        result: payload.ToString(formatting: Formatting.None));
                    (liftedCallIds ??= new HashSet<string>(comparer: StringComparer.Ordinal)).Add(item: result.CallId);
                }
            }

            if (images is { Count: > 0 })
            {
                List<MEAI.AIContent> contents = new(capacity: images.Count + 1)
                {
                    new MEAI.TextContent(text: ToolCallHistoryTrimmer.CameraFeedbackPrompt)
                };
                contents.AddRange(collection: images);
                MEAI.ChatMessage feedback = new(role: MEAI.ChatRole.User, contents: contents);
                ToolCallHistoryTrimmer.MarkCameraFeedback(message: feedback);
                messages.Add(item: feedback);
            }

            if (toolImageFeedback != null)
                messages.AddRange(collection: toolImageFeedback);
        }

        /// <summary>The name of the function call with <paramref name="callId"/>, or null when its call message is gone.</summary>
        private static string FindCallName(List<MEAI.ChatMessage> messages, string callId)
        {
            if (string.IsNullOrEmpty(value: callId)) return null;

            for (int m = messages.Count - 1; m >= 0; m--)
            {
                IList<MEAI.AIContent> contents = messages[index: m].Contents;
                for (int i = 0; i < contents.Count; i++)
                    if (contents[index: i] is MEAI.FunctionCallContent call &&
                        string.Equals(a: call.CallId, b: callId, comparisonType: StringComparison.Ordinal))
                        return call.Name;
            }

            return null;
        }

        private readonly MEAI.IChatClient _innerClient;
        private readonly ILog _logger;
        private readonly int _maxConsecutiveErrors;
        private readonly ICoreAISettings _settings;
        private readonly IReadOnlyList<ILlmTool> _originalTools;
        private readonly bool _allowDuplicateToolCalls;
        private readonly string _actorId;
        private readonly string _roleId;
        private readonly string _traceId;
        private readonly IToolCallEventPublisher _eventPublisher;
        private readonly IToolExecutionNotifier _notifier;
        private readonly int? _maxRoundtripsOverride;
        private readonly bool _allowTextShapedToolCalls;

        /// <param name="maxConsecutiveErrors">How many failures in a row are allowed before aborting.</param>
        /// <param name="maxRoundtripsOverride">
        /// Per-request override for the tool-call roundtrip cap. <c>null</c> = inherit
        /// <see cref="ICoreAISettings.MaxToolCallRoundtrips"/>; <c>0</c> = UNLIMITED; positive = that cap.
        /// </param>
        /// <param name="allowTextShapedToolCalls">
        /// Whether the assistant's PROSE may be read as tool calls. Defaults to <c>false</c>, and that
        /// default is the point: interpreting prose means acting on what the model SAID instead of on the
        /// channel it said it through, and a tutor explaining JSON writes objects shaped exactly like a
        /// call — the framework would execute the example instead of showing it. The caller decides by
        /// CHANNEL: <c>MeaiLlmClient</c> passes <c>true</c> only when the endpoint has no native tool
        /// channel or the request explicitly enables compatibility parsing on a native endpoint.
        /// A request with ToolMode=None never interprets prose as executable calls.
        /// </param>
        public SmartToolCallingChatClient(MEAI.IChatClient innerClient, ILog logger, ICoreAISettings settings,
            bool allowDuplicateToolCalls, IReadOnlyList<ILlmTool> tools, string roleId, int maxConsecutiveErrors = 3,
            string traceId = "",
            IToolCallEventPublisher eventPublisher = null, IToolExecutionNotifier notifier = null,
            int? maxRoundtripsOverride = null,
            string actorId = "",
            bool allowTextShapedToolCalls = false)
        {
            _allowTextShapedToolCalls = allowTextShapedToolCalls;
            _innerClient = innerClient ?? throw new ArgumentNullException(paramName: nameof(innerClient));
            _logger = logger ?? NullLog.Instance;
            _settings = settings ?? throw new ArgumentNullException(paramName: nameof(settings));
            _allowDuplicateToolCalls = allowDuplicateToolCalls;
            _originalTools = tools ?? new List<ILlmTool>();
            _actorId = actorId ?? "";
            _roleId = roleId ?? "Unknown";
            _traceId = traceId ?? "";
            _maxConsecutiveErrors = maxConsecutiveErrors;
            _eventPublisher = eventPublisher ?? NullToolCallEventPublisher.Instance;
            _notifier = notifier ?? NullToolExecutionNotifier.Instance;
            _maxRoundtripsOverride = maxRoundtripsOverride;
        }

        /// <summary>
        /// Tool calls observed during the most recent <see cref="GetResponseAsync"/> invocation.
        /// Populated even when the model emitted JSON-as-text (handled identically to native
        /// FunctionCallContent), so the logging decorator can surface them.
        /// </summary>
        public IReadOnlyList<LlmToolCallTrace> LastExecutedToolCalls { get; private set; } =
            Array.Empty<LlmToolCallTrace>();

        /// <summary>
        /// Provider-reported usage of the LAST model roundtrip of the most recent
        /// <see cref="GetResponseAsync"/> invocation. The returned response's
        /// <c>Usage</c> is the whole-turn cumulative sum (usage/cost metrics); this exposes the
        /// final roundtrip so callers can report the ACTUAL context width (prompt tokens) instead
        /// of the roundtrip-inflated cumulative input count. Null when the provider sent no usage.
        /// </summary>
        public MEAI.UsageDetails LastRoundtripUsage { get; private set; }

        /// <summary>Whether a successful tool intentionally completed this request without another model turn.</summary>
        public bool LastTurnEndedByTool { get; private set; }

        /// <summary>
        /// Lines the player sends while this client's request runs (<see cref="LlmCompletionRequest.Inbox"/>); null takes
        /// none. Before every model request the loop appends the waiting lines as user messages, so a line sent during
        /// a tool call reaches the model together with the tool's result; a line waiting when the model answers without
        /// a tool call makes the loop run one more round, and the answers of both rounds form the turn's text.
        /// </summary>
        public LlmTurnInbox Inbox { get; set; }

        internal CoreAI.Ai.SubAgents.LeadModVerification ModVerification { get; set; }
        internal bool ReviewModErrors { get; set; }

        /// <summary>The registry background tool jobs of this request go to (<see cref="LlmCompletionRequest.ToolJobs"/>).</summary>
        public ToolJobRegistry ToolJobs { get; set; }

        /// <summary>The agent those jobs belong to (<see cref="LlmCompletionRequest.ToolJobOwner"/>).</summary>
        public AgentSessionMember ToolJobOwner { get; set; }

        /// <summary>What this agent may call (<see cref="LlmCompletionRequest.ToolCallGate"/>); null lets every tool run.</summary>
        public ILlmToolCallGate ToolCallGate { get; set; }

        /// <summary>The agent whose calls these are (<see cref="LlmCompletionRequest.AgentMember"/>), for per-agent budgets.</summary>
        public AgentSessionMember ToolCaller { get; set; }

        /// <summary>
        /// The loop's compaction rules (<see cref="ToolLoopCompaction"/>): when a roundtrip would reach the threshold the
        /// older tool exchanges of the turn become one frozen summary, and the loop otherwise only appends. Null
        /// compacts only after the provider refuses a roundtrip as too long (it then drops the oldest exchanges).
        /// </summary>
        public ToolLoopCompactionOptions LoopCompaction { get; set; }

        /// <summary>
        /// Compacts the loop part of <paramref name="messages"/> (from <paramref name="loopStart"/>) when it is due, or
        /// trims it when <paramref name="force"/> is set after an overflow; tells the policy when results left the list.
        /// </summary>
        private async Task<int> CompactLoopAsync(List<MEAI.ChatMessage> messages, int loopStart,
            MEAI.ChatOptions options, ToolExecutionPolicy policy, bool force,
            Func<List<MEAI.ChatMessage>, MEAI.ChatOptions, CancellationToken, Task<MEAI.ChatResponse>> summarize,
            CancellationToken cancellationToken)
        {
            // WHY: compression can send an extra prompt before the budgeted player reply reaches the model.
            if (!force && policy?.HasPendingPlayerDelivery == true) return 0;

            ToolLoopCompactionOptions rules = LoopCompaction ?? new ToolLoopCompactionOptions { AutoCompaction = false };
            (ToolLoopCompaction.Outcome _, int removed) = await ToolLoopCompaction.CompactIfDueAsync(
                messages: messages, loopStart: loopStart, options: rules, chatOptions: options, summarize: summarize,
                log: _logger, roleId: _roleId, force: force, cancellationToken: cancellationToken);
            policy?.OnToolHistoryTrimmed(removedMessages: removed);
            return removed;
        }

        /// <summary>
        /// True when <paramref name="error"/> is the provider refusing a roundtrip as too long; the window it names, if
        /// any, becomes the loop's threshold window so the next roundtrips compact before they reach it.
        /// </summary>
        private bool IsOverflowAndLearnWindow(Exception error)
        {
            if (error is not LlmClientException typed || typed.ErrorCode != LlmErrorCode.ContextLengthExceeded)
                return false;

            int reported = AiOrchestrator.TryParseReportedContextTokens(typed.Message, typed.ProviderErrorBody);
            if (reported > 0)
            {
                LoopCompaction ??= new ToolLoopCompactionOptions { AutoCompaction = false };
                LoopCompaction.ContextWindowTokens = LoopCompaction.ContextWindowTokens > 0
                    ? Math.Min(val1: LoopCompaction.ContextWindowTokens, val2: reported)
                    : reported;
            }

            return true;
        }

        /// <summary>
        /// Puts a roundtrip's reasoning at the head of the assistant message a loop rebuilds for the next request of
        /// the same turn, as one <see cref="MEAI.TextReasoningContent"/>: a provider that wants it back inside the turn
        /// (DeepSeek's <c>reasoning_content</c> next to tool calls) finds it there, the transport decides whether it
        /// is sent, and it never outlives the turn (the history stores the final answer only, without reasoning).
        /// Returns <paramref name="contents"/>.
        /// </summary>
        public static List<MEAI.AIContent> WithRoundtripReasoning(List<MEAI.AIContent> contents, string reasoning)
        {
            if (contents != null && !string.IsNullOrWhiteSpace(value: reasoning) &&
                !contents.Exists(match: content => content is MEAI.TextReasoningContent))
                contents.Insert(index: 0, item: new MEAI.TextReasoningContent(text: reasoning));

            return contents;
        }

        /// <summary>The reasoning <paramref name="contents"/> carry, joined; empty when none.</summary>
        public static string ReasoningOf(IEnumerable<MEAI.AIContent> contents)
        {
            if (contents == null) return "";

            System.Text.StringBuilder text = new();
            foreach (MEAI.AIContent content in contents)
                if (content is MEAI.TextReasoningContent reasoning && !string.IsNullOrEmpty(value: reasoning.Text))
                    text.Append(value: reasoning.Text);

            return text.ToString();
        }

        /// <summary>
        /// Appends the lines waiting in <paramref name="inbox"/> to <paramref name="messages"/> as user messages, in
        /// order, and returns how many; 0 for a null inbox. The streaming loop calls it at the same boundary as this
        /// client's own loops, so both paths deliver alike.
        /// </summary>
        public static int DeliverInboxLines(LlmTurnInbox inbox, IList<MEAI.ChatMessage> messages)
        {
            if (inbox == null || messages == null) return 0;

            IReadOnlyList<string> lines = inbox.TakeForDelivery();
            foreach (string line in lines)
                messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: line));

            return lines.Count;
        }

        /// <summary>Delivers queued lines and appends any overdue reminder to the outgoing request.</summary>
        public static List<MEAI.ChatMessage> PrepareInboxRequest(LlmTurnInbox inbox, List<MEAI.ChatMessage> messages,
            bool canDelegate = true)
        {
            if (inbox == null) return messages;

            IReadOnlyList<string> lines = inbox.TakeForLeadRequest(reminder: out string reminder, canDelegate: canDelegate);
            foreach (string line in lines)
                messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: line));

            if (reminder.Length == 0) return messages;

            List<MEAI.ChatMessage> outgoing = new(capacity: messages.Count + 1);
            outgoing.AddRange(collection: messages);
            outgoing.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: reminder));
            return outgoing;
        }

        /// <summary>
        /// True when the model just answered without a tool call while a line of the player waits: the loop records
        /// that answer and asks the model once more, so the line is answered within the same turn.
        /// </summary>
        internal static bool HasWaitingInboxLine(LlmTurnInbox inbox)
        {
            return inbox?.HasDeliveryDue == true;
        }

        /// <summary>
        /// Puts the answers given before an inbox round in front of the final answer's text, so the turn's text holds
        /// everything the model said to the player (<see cref="MEAI.ChatMessage.Text"/> of the last assistant message).
        /// </summary>
        internal static void PrependEarlierAnswers(MEAI.ChatResponse response, List<string> earlierAnswers)
        {
            if (response == null || earlierAnswers == null || earlierAnswers.Count == 0) return;

            string earlier = string.Join(separator: "\n\n",
                values: earlierAnswers.Where(answer => !string.IsNullOrWhiteSpace(value: answer)));
            if (earlier.Length == 0) return;

            response.Messages ??= new List<MEAI.ChatMessage>();
            for (int index = response.Messages.Count - 1; index >= 0; index--)
            {
                MEAI.ChatMessage message = response.Messages[index: index];
                if (message.Role == MEAI.ChatRole.Assistant)
                {
                    bool hasText = !string.IsNullOrWhiteSpace(value: message.Text);
                    message.Contents.Insert(index: 0,
                        item: new MEAI.TextContent(text: hasText ? earlier + "\n\n" : earlier));
                    return;
                }
            }

            response.Messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: earlier));
        }

        private const string KeepToolDefinitionsKey = "coreai.keep_tool_definitions";

        /// <summary>
        /// Marks a tools-off request (<see cref="MEAI.ChatToolMode.None"/>) to send its tool definitions anyway, with the
        /// provider's "no tool calls" choice (<see cref="LlmCompletionRequest.KeepToolDefinitions"/>). Nothing is ever
        /// executed on that path; the definitions only keep the prompt's start the same as the conversation's.
        /// </summary>
        public static void MarkKeepToolDefinitions(MEAI.ChatOptions options)
        {
            if (options == null) return;

            options.AdditionalProperties ??= new MEAI.AdditionalPropertiesDictionary();
            options.AdditionalProperties[key: KeepToolDefinitionsKey] = true;
        }

        private static bool KeepsToolDefinitions(MEAI.ChatOptions options)
        {
            return options?.AdditionalProperties != null &&
                   options.AdditionalProperties.TryGetValue(key: KeepToolDefinitionsKey, value: out object keep) &&
                   keep is bool flag && flag;
        }

        public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (options?.ToolMode is MEAI.NoneChatToolMode)
                return GetToolsDisabledResponseAsync(messages: chatMessages, options: options,
                    cancellationToken: cancellationToken);
#if UNITY_WEBGL && !UNITY_EDITOR
            // WHY: MEAI's function processor resumes with ConfigureAwait(false). Keep the proven
            // host-context loop on threadless WebGL until asynchronous browser execution is verified.
            return GetWebGlResponseAsync(chatMessages, options, cancellationToken);
#else
            return GetMeaiResponseAsync(chatMessages: chatMessages, options: options,
                cancellationToken: cancellationToken);
#endif
        }

        private async Task<MEAI.ChatResponse> GetToolsDisabledResponseAsync(
            IEnumerable<MEAI.ChatMessage> messages, MEAI.ChatOptions options, CancellationToken cancellationToken)
        {
            LastRoundtripUsage = null;
            LastTurnEndedByTool = false;
            LastExecutedToolCalls = Array.Empty<LlmToolCallTrace>();
            MEAI.ChatOptions providerOptions = options.Clone();
            // WHY: A replayed schema supplies declaration-only tools. They keep the prompt prefix identical while
            // no invocable function crosses the disabled-tool boundary; main's marked invocable definitions stay
            // untouched when no declaration-only tool is present.
            List<MEAI.AITool> declarations = options.Tools?
                .Where(tool => tool is MEAI.AIFunctionDeclaration && tool is not MEAI.AIFunction)
                .ToList();
            bool hasDeclarations = declarations != null && declarations.Count > 0;
            if (!KeepsToolDefinitions(options: options) && !hasDeclarations) providerOptions.Tools = null;
            else if (hasDeclarations) providerOptions.Tools = declarations;
            // WHY: Even an approval response in history cannot authorize execution in a disabled request.
            MEAI.ChatResponse response =
                await _innerClient.GetResponseAsync(messages: messages, options: providerOptions,
                    cancellationToken: cancellationToken);
            foreach (MEAI.ChatMessage message in response.Messages)
            {
                if (message.Contents.Any(content => content is MEAI.FunctionCallContent))
                {
                    message.Contents = message.Contents
                        .Where(content => content is not MEAI.FunctionCallContent).ToList();
                }
            }
            LastRoundtripUsage = CopyUsage(usage: response.Usage);
            TruncateResponseText(response: response, maxChars: _settings.MaxResponseChars);
            return response;
        }

        private async Task<MEAI.ChatResponse> GetMeaiResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions options, CancellationToken cancellationToken)
        {
            List<MEAI.ChatMessage> original = chatMessages.ToList();
            ToolExecutionPolicy policy = new(logger: _logger, settings: _settings, originalTools: _originalTools,
                allowDuplicateToolCalls: _allowDuplicateToolCalls,
                roleId: _roleId, maxConsecutiveErrors: _maxConsecutiveErrors, traceId: _traceId,
                eventPublisher: _eventPublisher, notifier: _notifier, actorId: _actorId)
            {
                ToolJobs = ToolJobs, ToolJobOwner = ToolJobOwner, ToolCallGate = ToolCallGate,
                ToolCaller = ToolCaller, Inbox = Inbox,
                ModVerification = ModVerification, ReviewModErrors = ReviewModErrors
            };
            policy.SetResultContextBudget(compaction: LoopCompaction, messages: original, options: options);
            LastRoundtripUsage = null;
            LastTurnEndedByTool = false;
            LastExecutedToolCalls = Array.Empty<LlmToolCallTrace>();
            NativePolicyClient boundary = new(owner: this, policy: policy, loopStart: original.Count);
            MEAI.FunctionInvokingChatClient client = new(innerClient: boundary)
            {
                AllowConcurrentInvocation = false,
                MaximumIterationsPerRequest = int.MaxValue,
                MaximumConsecutiveErrorsPerRequest = int.MaxValue,
                FunctionInvoker = boundary.InvokeAsync
            };
            try
            {
                MEAI.ChatResponse response = await client.GetResponseAsync(messages: original, options: options,
                    cancellationToken: cancellationToken);
                if (policy.IsMaxErrorsReached && !policy.TurnEndingToolSucceeded)
                {
                    List<MEAI.ChatMessage> history = new(collection: original);
                    history.AddRange(collection: response.Messages);
                    MEAI.ChatResponse summary =
                        await TryRunFinalNoToolsSummaryAsync(messages: history, options: options, policy: policy,
                            cancellationToken: cancellationToken);
                    if (summary != null)
                    {
                        MEAI.UsageDetails total =
                            LlmUsageAccumulator.Accumulate(total: response.Usage, add: summary.Usage);
                        if (summary.Usage != null) LastRoundtripUsage = CopyUsage(usage: summary.Usage);
                        response = summary;
                        response.Usage = total;
                    }
                    else
                    {
                        MEAI.UsageDetails total = response.Usage;
                        response = policy.BuildMaxErrorsResponse();
                        response.Usage = total;
                    }
                }
                else
                {
                    // WHY: MEAI returns the whole tool transcript; only the terminal assistant turn
                    // belongs in this completion, otherwise earlier prose and tool output repeat in UI.
                    List<MEAI.ChatMessage> visibleMessages = boundary.LastAssistantMessages;
                    HashSet<MEAI.AIContent> visibleContents =
                        new(collection: visibleMessages.SelectMany(message => message.Contents));
                    List<MEAI.AIContent> approvals =
                        CollectPendingApprovalRequests(response: response, visibleContents: visibleContents);
                    if (approvals.Count > 0)
                        // WHY: MEAI manufactures approval requests after the provider boundary returns.
                        // Preserve those typed controls without replaying prior assistant prose or tool results.
                        visibleMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                            contents: approvals));
                    response.Messages = visibleMessages;
                    ApplyTurnReasoning(messages: visibleMessages, reasoning: boundary.TurnReasoning);
                }

                TruncateResponseText(response: response, maxChars: _settings.MaxResponseChars);
                if (policy.TurnEndingToolSucceeded) response.FinishReason = MEAI.ChatFinishReason.Stop;
                return response;
            }
            finally
            {
                await boundary.CompleteApprovalsAsync(cancellationToken: cancellationToken);
                LastExecutedToolCalls = policy.ExecutedTraces.ToArray();
                LastTurnEndedByTool = policy.TurnEndingToolSucceeded;
            }
        }

        /// <summary>
        /// Detached snapshot of one roundtrip's usage. Goes through the shared
        /// <see cref="LlmUsageAccumulator"/> so a copy and a sum are the same native
        /// <c>UsageDetails.Add</c> in both loops, and the provider's own instance stays unmutated.
        /// </summary>
        private static MEAI.UsageDetails CopyUsage(MEAI.UsageDetails usage)
        {
            return LlmUsageAccumulator.Accumulate(total: null, add: usage);
        }

        // MEAI001 is MEAI's own "evaluation purposes only" marker on its user-approval API
        // (ApprovalRequiredAIFunction / FunctionApprovalRequestContent). It is suppressed HERE, around
        // the two members that carry it, and nowhere else: a file- or project-wide suppression would
        // also hide the next experimental API someone reaches for. Approval is a security control -
        // if MEAI changes its shape, this package must fail to compile and be ported deliberately.
        //
        // WHY the Function* spelling: this package is built against Microsoft.Extensions.AI 9.10.2 -
        // the version the Unity consumer can actually load - and 9.10.2 names the type
        // FunctionApprovalRequestContent (10.x merged it with the MCP variant and renamed the pair to
        // ToolApprovalRequestContent). Do NOT "restore" the 10.x names: they compile nowhere in this
        // repository and fail only in the consumer. The pin lives in Assets/packages.config and
        // tools/portable/CoreAI.Core.csproj, and MeaiVersionFloorEditModeTests holds them together.
#pragma warning disable MEAI001

        /// <summary>
        /// Whether the tool bound to <paramref name="call"/> was registered as approval-required, so
        /// CoreAI policy must NOT execute it. Such a call belongs to MEAI's approval flow: MEAI turns
        /// it into a <see cref="MEAI.FunctionApprovalRequestContent"/> for the caller and only invokes
        /// it after the matching <c>FunctionApprovalResponseContent</c> comes back.
        /// </summary>
        private static bool RequiresUserApproval(MEAI.ChatOptions options, MEAI.FunctionCallContent call)
        {
            return options?.Tools?.FirstOrDefault(tool => tool.Name == call.Name)
                ?.GetService(serviceType: typeof(MEAI.ApprovalRequiredAIFunction)) != null;
        }

        /// <summary>
        /// Approval requests MEAI manufactured for this turn that the visible assistant messages do
        /// not already carry. Without them the caller would never see that a tool is waiting for a
        /// decision, and the turn would look like the model simply said nothing.
        /// </summary>
        private static List<MEAI.AIContent> CollectPendingApprovalRequests(MEAI.ChatResponse response,
            HashSet<MEAI.AIContent> visibleContents)
        {
            return response.Messages.SelectMany(message => message.Contents)
                .OfType<MEAI.FunctionApprovalRequestContent>()
                .Where(approval => !visibleContents.Contains(item: approval)).Cast<MEAI.AIContent>().ToList();
        }

#pragma warning restore MEAI001

        /// <summary>CoreAI policy hooks around MEAI's native history, invocation and usage loop.</summary>
        private sealed class NativePolicyClient : MEAI.DelegatingChatClient
        {
            private readonly SmartToolCallingChatClient _owner;
            private readonly ToolExecutionPolicy _policy;
            private List<MEAI.FunctionCallContent> _calls = new();
            private MEAI.ChatOptions _callOptions;
            private ToolExecutionPolicy.BatchToolCallResult _batch;
            private bool _batchReady;
            private bool _anySuccess;
            private int _requests;
            private int _missingRequired;
            private int _emptyAfterSuccess;
            private ToolExecutionPolicy.StreamedTurn _approvalTurn;
            private List<MEAI.AIContent> _approvedResults;

            /// <summary>
            /// Answers this boundary owes MEAI for calls CoreAI policy deliberately did NOT execute,
            /// keyed by call id. Today that is the set the SERVICE already resolved: the provider sent
            /// the result together with the call, so re-running the tool would repeat its side effect.
            /// MEAI still invokes such a call (it only looks at the tool name), so the boundary has to
            /// hand back the service's own answer instead of a policy slot that does not exist.
            /// </summary>
            private readonly Dictionary<string, object> _serviceAnswers = new(comparer: StringComparer.Ordinal);

            private HashSet<string> _liftedCameraCallIds;
            private readonly List<string> _earlierAnswers = new();

            public List<MEAI.ChatMessage> LastAssistantMessages { get; private set; } = new();

            /// <summary>The reasoning of every accepted roundtrip so far, in order (the final response carries it).</summary>
            public string TurnReasoning { get; private set; } = "";

            private Task<MEAI.ChatResponse> SummarizeThroughInnerAsync(List<MEAI.ChatMessage> request,
                MEAI.ChatOptions options, CancellationToken cancellationToken)
            {
                return base.GetResponseAsync(messages: request, options: options, cancellationToken: cancellationToken);
            }

            private readonly int _loopStart;
            private int _overflowTrims;

            public NativePolicyClient(SmartToolCallingChatClient owner, ToolExecutionPolicy policy, int loopStart)
                : base(innerClient: owner._innerClient)
            {
                _owner = owner;
                _policy = policy;
                _loopStart = loopStart;
            }

            public async ValueTask<object> InvokeAsync(MEAI.FunctionInvocationContext context,
                CancellationToken cancellationToken)
            {
                if (_requests == 0)
                {
                    // WHY: MEAI invokes previously approved calls before its first provider request.
                    // Only callbacks validated by MEAI enter this path; raw approval history is never executed here.
                    _approvalTurn ??= _policy.BeginStreamedTurn();
                    ToolExecutionPolicy.ToolCallResult? immediate = await _policy.ExecuteStreamedAsync(
                        turn: _approvalTurn, fc: context.CallContent, chatOptions: context.Options,
                        cancellationToken: cancellationToken);
                    if (!immediate.HasValue)
                    {
                        await Task.WhenAll(tasks: _approvalTurn.InFlight);
                        if (!_approvalTurn.Slots[index: _approvalTurn.Slots.Count - 1].TryGet(
                                result: out ToolExecutionPolicy.ToolCallResult completed))
                            throw new InvalidOperationException(
                                message: "The approved tool did not publish its result.");
                        immediate = completed;
                    }

                    if (context.FunctionCallIndex == context.FunctionCount - 1)
                    {
                        await CompleteApprovalsAsync(cancellationToken: cancellationToken);
                        context.Terminate = _policy.TurnEndingToolSucceeded || _policy.IsMaxErrorsReached;
                    }

                    return ToolPayloadOf(result: immediate.Value.Result);
                }

                if (!_batchReady)
                {
                    _batch = await _policy.ExecuteBatchAsync(toolCalls: _calls, chatOptions: _callOptions,
                        cancellationToken: cancellationToken);
                    _batchReady = true;
                    _anySuccess |= !_batch.AllFailed && !_batch.AllDuplicates;
                }

                // WHY: Finish the MEAI result pairing for this batch before terminating its loop.
                context.Terminate = context.FunctionCallIndex == context.FunctionCount - 1 &&
                                    (_policy.TurnEndingToolSucceeded || _policy.IsMaxErrorsReached);
                return PayloadForCall(call: context.CallContent);
            }

            /// <summary>
            /// The answer for the call MEAI is invoking, found by CALL ID.
            /// <para>
            /// NOT by <see cref="MEAI.FunctionInvocationContext.FunctionCallIndex"/>: that index counts
            /// EVERY call in the model's message, while the policy batch holds only the calls policy was
            /// asked to execute. The two lists differ the moment one call is answered elsewhere - a
            /// result the service already delivered with the call - so a positional lookup returns a
            /// NEIGHBOUR's result, or runs off the end and reaches the model as "Function failed" for a
            /// tool that had in fact run successfully. Every result carries the id of the call it
            /// answers, and that is the only mapping filtering cannot break.
            /// </para>
            /// </summary>
            private object PayloadForCall(MEAI.FunctionCallContent call)
            {
                string callId = call?.CallId ?? "";
                if (_batch.Results != null)
                    foreach (MEAI.AIContent content in _batch.Results)
                        if (content is MEAI.FunctionResultContent result &&
                            string.Equals(a: result.CallId ?? "", b: callId, comparisonType: StringComparison.Ordinal))
                            return ToolPayloadOf(result: result);

                if (_serviceAnswers.TryGetValue(key: callId, value: out object served)) return served;

                // Reaching here means MEAI invoked a call this boundary never planned an answer for.
                // Say so instead of handing over a neighbour's result: a wrong answer attributed to the
                // right tool is indistinguishable from a real one and corrupts the whole conversation.
                _owner._logger.Warn(
                    message: $"[SmartToolCall] No CoreAI result for tool call '{call?.Name}' (id '{callId}').",
                    tag: LogTag.Llm);
                return $"Error: CoreAI produced no result for tool call '{call?.Name}'.";
            }

            /// <summary>
            /// The value MEAI must put inside the <see cref="MEAI.FunctionResultContent"/> it pairs with
            /// the call. CoreAI policy already produces a whole result content, but MEAI wraps whatever
            /// the invoker hands back into a result content of its own, so returning the container makes
            /// the model read the type name instead of the tool's answer. Return the payload and let
            /// MEAI own the pairing - the call id it uses is the one from the original call anyway.
            /// </summary>
            private static object ToolPayloadOf(MEAI.AIContent result)
            {
                return result is MEAI.FunctionResultContent content ? content.Result : result;
            }

            /// <summary>Whether MEAI can bind <paramref name="call"/> to a function it is able to invoke.</summary>
            private static bool IsBound(MEAI.ChatOptions options, MEAI.FunctionCallContent call)
            {
                return options?.Tools?.OfType<MEAI.AIFunction>()
                    .Any(function => function.Name == call.Name) == true;
            }

            /// <summary>
            /// Drops the given content instances from <paramref name="response"/>, and any message left
            /// with nothing in it. Identity, not value: the caller holds the very objects the response is
            /// built from, and two calls of one tool with identical arguments are legitimately equal by
            /// value while being separate operations.
            /// </summary>
            private static void RemoveContents(MEAI.ChatResponse response,
                IReadOnlyList<MEAI.AIContent> removed)
            {
                if (removed.Count == 0) return;

                List<MEAI.ChatMessage> kept = new(capacity: response.Messages.Count);
                foreach (MEAI.ChatMessage message in response.Messages)
                {
                    for (int i = message.Contents.Count - 1; i >= 0; i--)
                    {
                        MEAI.AIContent content = message.Contents[index: i];
                        for (int j = 0; j < removed.Count; j++)
                            if (ReferenceEquals(objA: removed[index: j], objB: content))
                            {
                                message.Contents.RemoveAt(index: i);
                                break;
                            }
                    }

                    if (message.Contents.Count > 0) kept.Add(item: message);
                }

                response.Messages = kept;
            }

            public async Task CompleteApprovalsAsync(CancellationToken cancellationToken)
            {
                if (_approvalTurn == null) return;
                ToolExecutionPolicy.StreamedTurn turn = _approvalTurn;
                _approvalTurn = null;
                ToolExecutionPolicy.BatchToolCallResult approved =
                    await _policy.CompleteStreamedTurnAsync(turn: turn, cancellationToken: cancellationToken);
                _approvedResults = approved.Results;
                _anySuccess |= !approved.AllFailed && !approved.AllDuplicates;
            }

            public override async Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                await CompleteApprovalsAsync(cancellationToken: cancellationToken);
                List<MEAI.ChatMessage> messages = chatMessages as List<MEAI.ChatMessage> ?? chatMessages.ToList();
                if (_approvedResults != null)
                {
                    // WHY: MEAI pairs approved calls before asking for its first provider request. Their completed
                    // batch is the first point where the result budget can be shared in call order.
                    Dictionary<string, MEAI.FunctionResultContent> byCall = new(comparer: StringComparer.Ordinal);
                    foreach (MEAI.FunctionResultContent result in _approvedResults.OfType<MEAI.FunctionResultContent>())
                        byCall[key: result.CallId ?? ""] = result;
                    for (int m = messages.Count - 1; m >= 0 && byCall.Count > 0; m--)
                    {
                        MEAI.ChatMessage message = messages[index: m];
                        for (int i = 0; i < message.Contents.Count; i++)
                            if (message.Contents[index: i] is MEAI.FunctionResultContent raw &&
                                byCall.Remove(key: raw.CallId ?? "", value: out MEAI.FunctionResultContent delivered))
                                message.Contents[index: i] = delivered;
                    }

                    _approvedResults = null;
                }
                LiftCameraImages(messages: messages, liftedCallIds: ref _liftedCameraCallIds);

                MEAI.UsageDetails retryUsage = null;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // WHY: lifting right before every request to the inner client is what lets typed tool images reach the image channel from every append site (a corrected tool name `continue`s here without the lift above), since an unlifted typed result would send its text only; lifting is idempotent.
                    LiftCameraImages(messages: messages, liftedCallIds: ref _liftedCameraCallIds);
                    // WHY here: MEAI has appended the last batch's tool results by now, so a line the player sent
                    // meanwhile reaches the model right after what the tool returned, before it speaks again.
                    _requests++;
                    int limit = _owner._maxRoundtripsOverride ?? _owner._settings.MaxToolCallRoundtrips;
                    bool finalSummary = limit > 0 && _requests > limit;
                    MEAI.ChatOptions requestOptions = options;
                    if (finalSummary)
                    {
                        requestOptions = options?.Clone() ?? new MEAI.ChatOptions();
                        requestOptions.Tools = null;
                        requestOptions.ToolMode = MEAI.ChatToolMode.None;
                        await _policy.TryReadModErrorsAsync(cancellationToken: cancellationToken);
                    }

                    // WHY here, before every request of the loop: the loop only appends between compactions, and the
                    // threshold is checked on the request that is about to go out (nudges and inbox rounds included).
                    if (!finalSummary)
                        await _owner.CompactLoopAsync(messages: messages, loopStart: _loopStart, options: requestOptions,
                            policy: _policy, force: false, summarize: async (request, summaryOptions, token) =>
                            {
                                MEAI.ChatResponse summary = await _policy.TrackCompactionDeliveryAsync(messages: request,
                                    send: () => SummarizeThroughInnerAsync(request: request,
                                        options: summaryOptions, cancellationToken: token));
                                retryUsage = LlmUsageAccumulator.Accumulate(total: retryUsage, add: summary?.Usage);
                                return summary;
                            },
                            cancellationToken: cancellationToken);

                    MEAI.ChatResponse response;
                    try
                    {
                        List<MEAI.ChatMessage> outgoing = PrepareInboxRequest(inbox: _policy.InboxForNextRequest, messages: messages,
                            canDelegate: !finalSummary);
                        if (finalSummary)
                        {
                            outgoing = new List<MEAI.ChatMessage>(collection: outgoing);
                            outgoing.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                                content: ToolLoopFallbackPrompts.ToolBudgetExhaustedFinalTurn));
                        }

                        outgoing = _policy.WithModErrorNote(messages: outgoing);
                        _policy.CaptureInteractiveResultContext(messages: outgoing, options: requestOptions,
                            continuationOptions: options);
                        response = await base.GetResponseAsync(messages: outgoing,
                            options: requestOptions, cancellationToken: cancellationToken);
                        _policy.RecordToolDelivery(messages: messages, refused: false);
                    }
                    catch (LlmClientException ex) when (!finalSummary && ex.ErrorCode == LlmErrorCode.ContextLengthExceeded)
                    {
                        bool refused = _policy.RecordToolDelivery(messages: messages, refused: true);
                        if (_overflowTrims < ToolLoopCompaction.MaxOverflowRecoveries && _owner.IsOverflowAndLearnWindow(error: ex))
                        {
                            _overflowTrims++;
                            int removed = await _owner.CompactLoopAsync(messages: messages, loopStart: _loopStart,
                                options: requestOptions, policy: _policy, force: true, summarize: null,
                                cancellationToken: cancellationToken);
                            if (removed > 0)
                            {
                                _requests--;
                                continue;
                            }
                        }

                        if (refused) throw _policy.ClassifyToolResultRefusal(cause: ex);
                        throw;
                    }
                    catch (Exception ex) when (finalSummary && ex is not OperationCanceledException)
                    {
                        if (ex is LlmClientException { ErrorCode: LlmErrorCode.ContextLengthExceeded } overflow &&
                            _policy.RecordToolDelivery(messages: messages, refused: true))
                            throw _policy.ClassifyToolResultRefusal(cause: overflow);

                        _owner._logger.Warn(message: $"[SmartToolCall] Final summary failed: {ex.Message}",
                            tag: LogTag.Llm);
                        response = new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                            content: $"Agent stopped: exceeded maximum of {limit} tool-call roundtrips."));
                    }

                    if (response.Usage != null) _owner.LastRoundtripUsage = CopyUsage(usage: response.Usage);
                    _policy.ObserveInteractiveInputUsage(usage: response.Usage);
                    string roundtripReasoning = ReasoningOf(contents: FlattenAssistantContents(response: response));
                    retryUsage = LlmUsageAccumulator.Accumulate(total: retryUsage, add: response.Usage);
                    string text = ConcatenateAssistantTextContents(response: response);
                    List<MEAI.FunctionCallContent> assistantCalls = FlattenAssistantContents(response: response)
                        .OfType<MEAI.FunctionCallContent>().ToList();
                    _serviceAnswers.Clear();
                    List<MEAI.AIContent> reEmitted = new();
                    foreach (MEAI.FunctionResultContent handled in response.Messages
                                 .SelectMany(message => message.Contents).OfType<MEAI.FunctionResultContent>())
                    {
                        _serviceAnswers[key: handled.CallId ?? ""] = handled.Result;
                        // WHY the result leaves the response: MEAI invokes every call whose NAME it can
                        // bind, including one the service already answered, and pairs its own result with
                        // it. Left in place, that call id ends up with TWO tool results in the history -
                        // a shape providers reject. The payload is not lost: this boundary hands the very
                        // same value back from _serviceAnswers, so MEAI owns exactly one pairing.
                        if (assistantCalls.Any(call => IsBound(options: requestOptions, call: call) &&
                                                       string.Equals(a: call.CallId ?? "", b: handled.CallId ?? "",
                                                           comparisonType: StringComparison.Ordinal)))
                            reEmitted.Add(item: handled);
                    }

                    RemoveContents(response: response, removed: reEmitted);
                    HashSet<string> serverHandled =
                        new(collection: _serviceAnswers.Keys, comparer: StringComparer.Ordinal);
                    bool hasNativeCalls = FlattenAssistantContents(response: response)
                        .OfType<MEAI.FunctionCallContent>().Any();
                    // WHY no "informational only" filter: that flag does not exist in the MEAI version
                    // this package targets, so nothing can ever set it and a check on it would exclude
                    // no call - a dead condition, not a guard. Calls the service already resolved are
                    // still skipped, by their paired FunctionResultContent (serverHandled) above.
                    _calls = FlattenAssistantContents(response: response).OfType<MEAI.FunctionCallContent>()
                        .Where(call => !serverHandled.Contains(item: call.CallId) &&
                                       !RequiresUserApproval(options: requestOptions, call: call)).ToList();
                    if (_owner._allowTextShapedToolCalls && _calls.Count == 0 && !finalSummary &&
                        (requestOptions?.Tools?.Count ?? 0) > 0 &&
                        TryExtractToolCallsFromText(text: text, toolCalls: out List<MEAI.FunctionCallContent> extracted,
                            cleanedText: out string cleaned, logger: _owner._logger,
                            knownToolNames: _policy.KnownToolNames))
                    {
                        _calls = extracted;
                        List<MEAI.AIContent> contents = extracted.Cast<MEAI.AIContent>().ToList();
                        if (!string.IsNullOrWhiteSpace(value: cleaned))
                            contents.Add(item: new MEAI.TextContent(text: cleaned));
                        response.Messages = new List<MEAI.ChatMessage>
                            { new(role: MEAI.ChatRole.Assistant, contents: contents) };
                        text = cleaned;
                    }

                    if ((finalSummary || _calls.Count == 0 && !hasNativeCalls) &&
                        await _policy.TryReadModErrorsAsync(cancellationToken: cancellationToken))
                    {
                        if (_policy.RetryModVerification()) continue;

                        text = _policy.UnstableModVerificationReply;
                        response.Messages = new List<MEAI.ChatMessage>
                            { new(role: MEAI.ChatRole.Assistant, content: text) };
                    }

                    if (finalSummary)
                    {
                        if (string.IsNullOrWhiteSpace(value: text))
                            text = $"Agent stopped: exceeded maximum of {limit} tool-call roundtrips.";
                        response.Messages = new List<MEAI.ChatMessage>
                            { new(role: MEAI.ChatRole.Assistant, content: text) };
                        _calls.Clear();
                    }
                    else if (_calls.Count == 0 && !hasNativeCalls &&
                             TryGetRequiredToolName(toolMode: requestOptions?.ToolMode,
                                 requiredToolName: out string required) &&
                             (requestOptions?.Tools?.Count ?? 0) > 0)
                    {
                        if (++_missingRequired <= _owner._maxConsecutiveErrors)
                        {
                            messages.AddRange(collection: response.Messages);
                            messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                                content: BuildMissingRequiredToolInstruction(requiredToolName: required)));
                            continue;
                        }

                        response = BuildMissingRequiredToolResponse(requiredToolName: required);
                        roundtripReasoning = "";
                    }
                    else if (_calls.Count == 0 && !hasNativeCalls && string.IsNullOrWhiteSpace(value: text) &&
                             _anySuccess &&
                             _emptyAfterSuccess++ < Math.Max(val1: 1, val2: _owner._maxConsecutiveErrors))
                    {
                        messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                            content: ToolLoopFallbackPrompts.EmptyResponseNudge));
                        continue;
                    }
                    else if (_calls.Count == 0 && !hasNativeCalls && HasWaitingInboxLine(inbox: _owner.Inbox))
                    {
                        // WHY one more round: the player wrote while the model was giving this answer; the answer
                        // stays in the history and the next request carries the line, so it is answered now.
                        if (!string.IsNullOrWhiteSpace(value: text))
                        {
                            messages.AddRange(collection: response.Messages);
                            _earlierAnswers.Add(item: text);
                            TurnReasoning = LlmReasoningText.Append(existing: TurnReasoning, addition: roundtripReasoning);
                        }

                        continue;
                    }

                    List<MEAI.FunctionCallContent> unbound =
                        _calls.Where(call => !IsBound(options: requestOptions, call: call)).ToList();
                    int correctionStart = messages.Count;
                    if (unbound.Count > 0)
                    {
                        // WHY here and not through MEAI: MEAI decides ONCE per request - before the first
                        // provider call - which functions it is able to invoke, so a binding registered
                        // after the model named an unknown tool is never consulted. MEAI then answers
                        // "function not found" itself, CoreAI policy never sees the failure, and a model
                        // that keeps inventing a tool name loops until the roundtrip budget runs out
                        // instead of stopping at maxConsecutiveErrors. The name is only knowable here,
                        // so the failure is counted, traced and answered here - without ever binding the
                        // invented name to any tool authority.
                        //
                        // The invented call then LEAVES this turn: whether it stood alone or beside real
                        // calls, the model reads CoreAI's own answer for it (the one that lists the tools
                        // that DO exist) and nothing else, and the failure is on the policy counter. That
                        // uniformity is the point - the two shapes used to diverge, and the mixed one was
                        // the broken half.
                        ToolExecutionPolicy.BatchToolCallResult unboundBatch =
                            await _policy.ExecuteBatchAsync(toolCalls: unbound, chatOptions: requestOptions,
                                cancellationToken: cancellationToken);
                        _calls = _calls.Where(call => !unbound.Contains(item: call)).ToList();
                        // CoreAI's answer goes straight into the history as its own assistant/tool pair.
                        // It has to be a pair: a tool result whose call is not in the history is rejected
                        // by providers, so the invented call travels together with the answer to it.
                        messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                            contents: unbound.Cast<MEAI.AIContent>().ToList()));
                        messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool,
                            contents: unboundBatch.Results));
                        if (_calls.Count == 0)
                        {
                            roundtripReasoning = "";
                            if (!_policy.IsMaxErrorsReached && !_policy.TurnEndingToolSucceeded)
                                // Nothing executable was left in the turn, so the correction IS the turn:
                                // ask the model again right here, with the answer already in history.
                                continue;

                            // Guard tripped: hand MEAI a call-free response so its loop ends here and the
                            // outer client reaches its single tools-disabled summary turn.
                            response.Messages = new List<MEAI.ChatMessage>
                                { new(role: MEAI.ChatRole.Assistant, content: text ?? string.Empty) };
                        }
                        else
                        {
                            // MIXED batch: real calls stay with MEAI for this same turn, so the invented
                            // one must leave the RESPONSE too. Left in it, MEAI would answer it a second
                            // time with its own terse "function not found", the call id would carry two
                            // tool results (a shape providers reject), and the answer naming the tools
                            // that exist would be drowned out. Its own assistant/tool pair was appended
                            // above, ahead of the pair MEAI is about to append for the real calls.
                            RemoveContents(response: response, removed: unbound.Cast<MEAI.AIContent>().ToList());
                        }
                    }

                    TurnReasoning = LlmReasoningText.Append(existing: TurnReasoning, addition: roundtripReasoning);
                    _callOptions = requestOptions;
                    _batchReady = false;
                    if (_calls.Count > 0)
                        _policy.SetResultBatchAssistantMessages(
                            messages: response.Messages.Concat(second: messages.Skip(count: correctionStart)).ToArray());
                    if (_calls.Count == 0 && _earlierAnswers.Count > 0)
                    {
                        PrependEarlierAnswers(response: response, earlierAnswers: _earlierAnswers);
                        _earlierAnswers.Clear();
                    }

                    LastAssistantMessages = response.Messages.Where(message => message.Role == MEAI.ChatRole.Assistant)
                        .Select(message => new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                                contents: message.Contents.Where(content => content is not MEAI.FunctionCallContent)
                                    .ToList())
                            { MessageId = message.MessageId }).ToList();
                    response.Usage = retryUsage;
                    return response;
                }
            }
        }

        internal async Task<MEAI.ChatResponse> GetWebGlResponseAsync(
            IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            List<MEAI.ChatMessage> messages = chatMessages.ToList();
            int loopStart = messages.Count;
            int overflowTrims = 0;
            HashSet<string> liftedCameraCallIds = null;
            int iteration = 0;
            int missingRequiredToolResponses = 0;
            int emptyResponsesAfterToolCall = 0;
            bool executedToolCallInRequest = false;
            // Distinct from executedToolCallInRequest (which means "attempted", used to leave
            // required-tool-mode below): the empty-response nudge must only fire after a GENUINE success,
            // not after a batch that entirely failed - that case belongs to the tool-error retry path.
            bool anyToolCallSucceeded = false;

            // WHY kept: an answer given before a round that answers a line the player sent meanwhile would vanish
            // from the turn's text, which carries only the last response; it leads the final text instead.
            List<string> earlierAnswers = new();
            string turnReasoning = "";

            // Whole-turn usage: providers report usage once per roundtrip; sum across the loop so
            // the returned response carries the total tokens the turn burned, not just the last
            // roundtrip's (parity with the streaming loop's AccumulateTurnUsage behavior).
            MEAI.UsageDetails cumulativeUsage = null;

            // Fresh policy per top-level request so duplicates reset between independent calls
            ToolExecutionPolicy policy = new(logger: _logger, settings: _settings, originalTools: _originalTools,
                allowDuplicateToolCalls: _allowDuplicateToolCalls, roleId: _roleId,
                maxConsecutiveErrors: _maxConsecutiveErrors, traceId: _traceId,
                eventPublisher: _eventPublisher, notifier: _notifier, actorId: _actorId)
            {
                ToolJobs = ToolJobs, ToolJobOwner = ToolJobOwner, ToolCallGate = ToolCallGate,
                ToolCaller = ToolCaller, Inbox = Inbox,
                ModVerification = ModVerification, ReviewModErrors = ReviewModErrors
            };
            policy.SetResultContextBudget(compaction: LoopCompaction, messages: messages, options: options);
            LastRoundtripUsage = null;
            LastTurnEndedByTool = false;

            try
            {
                while (true)
                {
                    iteration++;
                    // Per-request override wins when supplied (null = inherit global; 0 = unlimited).
                    int maxRoundtrips = _maxRoundtripsOverride ?? _settings.MaxToolCallRoundtrips;
                    if (maxRoundtrips > 0 && iteration > maxRoundtrips)
                    {
                        // Explain WHY it stopped and exactly how to raise/remove the cap, so a developer
                        // hitting this on a legitimately long task (e.g. a big build) knows the lever.
                        string source = _maxRoundtripsOverride.HasValue
                            ? "per-agent/per-call override"
                            : "global ICoreAISettings.MaxToolCallRoundtrips";
                        _logger.Warn(
                            message:
                            $"[SmartToolCall] Role '{_roleId}' hit the tool-call roundtrip cap ({maxRoundtrips}, " +
                            $"from {source}) and was stopped to prevent an infinite tool-calling loop. " +
                            "If this task legitimately needs more tool calls, raise the limit or set it to 0 " +
                            "(unlimited) via AgentBuilder.WithMaxToolCallRoundtrips(0), " +
                            "AiTaskRequest.MaxToolCallRoundtrips, or the global CoreAI settings.",
                            tag: LogTag.Llm);

                        // Give the model ONE tools-disabled turn to summarize what it accomplished
                        // (Claude/Cursor parity: a capped run ends in prose, not a canned string).
                        MEAI.ChatResponse capSummary = await TryRunFinalNoToolsSummaryAsync(
                            messages: messages, options: options, policy: policy, cancellationToken: cancellationToken);
                        if (capSummary != null)
                        {
                            cumulativeUsage =
                                LlmUsageAccumulator.Accumulate(total: cumulativeUsage, add: capSummary.Usage);
                            if (capSummary.Usage != null) LastRoundtripUsage = capSummary.Usage;

                            AttachCumulativeUsage(response: capSummary, cumulativeUsage: cumulativeUsage);
                            return capSummary;
                        }

                        MEAI.ChatResponse capResponse = new(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                            content: $"Agent stopped: exceeded maximum of {maxRoundtrips} tool-call roundtrips " +
                                     "(raise or disable via WithMaxToolCallRoundtrips / settings)."))
                        {
                            FinishReason = MEAI.ChatFinishReason.Stop
                        };
                        AttachCumulativeUsage(response: capResponse, cumulativeUsage: cumulativeUsage);
                        return capResponse;
                    }

                    // can stall continuation chains on the single-threaded player loop. Inner awaits use
                    // ConfigureAwait(false) so continuations do not depend on capturing the sync context.

                    if (_settings.LogMeaiToolCallingSteps)
                        _logger.Info(
                            message:
                            $"[SmartToolCall] Iteration {iteration}: consecutiveErrors={policy.ConsecutiveErrors}/{_maxConsecutiveErrors}, msgs={messages.Count}",
                            tag: LogTag.Llm);

                    // WHY here: the last batch's tool results are in the history, so a line the player sent
                    // meanwhile reaches the model right after what the tool returned.
                    MEAI.ChatOptions iterationOptions = options;
                    if (executedToolCallInRequest &&
                        options?.ToolMode != null &&
                        options.ToolMode is not MEAI.AutoChatToolMode)
                        iterationOptions = CloneOptionsWithAutoToolMode(source: options);

                    await CompactLoopAsync(messages: messages, loopStart: loopStart, options: iterationOptions,
                        policy: policy, force: false, summarize: async (request, summaryOptions, token) =>
                        {
                            MEAI.ChatResponse summary = await policy.TrackCompactionDeliveryAsync(messages: request,
                                send: () => SummarizeThroughInnerAsync(request: request,
                                    options: summaryOptions, cancellationToken: token));
                            cumulativeUsage = LlmUsageAccumulator.Accumulate(total: cumulativeUsage, add: summary?.Usage);
                            return summary;
                        },
                        cancellationToken: cancellationToken);

                    // WebGL player builds: keep the continuation on the captured Unity SynchronizationContext.
                    // resumption to TaskScheduler.Default, where it never got pumped, so the chat panel's
                    // typing dots stayed up forever even though the HTTP response had already arrived.
                    MEAI.ChatResponse response;
                    try
                    {
                        List<MEAI.ChatMessage> outgoing = PrepareInboxRequest(inbox: policy.InboxForNextRequest, messages: messages);
                        outgoing = policy.WithModErrorNote(messages: outgoing);
                        policy.CaptureInteractiveResultContext(messages: outgoing, options: iterationOptions,
                            continuationOptions: options);
#if UNITY_WEBGL && !UNITY_EDITOR
                        response = await _innerClient.GetResponseAsync(messages: outgoing, options: iterationOptions,
                            cancellationToken: cancellationToken);
#else
                        response = await _innerClient
                            .GetResponseAsync(messages: outgoing, options: iterationOptions,
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);
#endif
                        policy.ObserveInteractiveInputUsage(usage: response.Usage);
                        policy.RecordToolDelivery(messages: messages, refused: false);
                    }
                    catch (LlmClientException ex) when (ex.ErrorCode == LlmErrorCode.ContextLengthExceeded)
                    {
                        bool refused = policy.RecordToolDelivery(messages: messages, refused: true);
                        if (overflowTrims < ToolLoopCompaction.MaxOverflowRecoveries && IsOverflowAndLearnWindow(error: ex))
                        {
                            overflowTrims++;
                            int removed = await CompactLoopAsync(messages: messages, loopStart: loopStart,
                                options: iterationOptions, policy: policy, force: true, summarize: null,
                                cancellationToken: cancellationToken);
                            if (removed > 0)
                            {
                                iteration--;
                                continue;
                            }
                        }

                        if (refused) throw policy.ClassifyToolResultRefusal(cause: ex);
                        throw;
                    }

                    cumulativeUsage = LlmUsageAccumulator.Accumulate(total: cumulativeUsage, add: response.Usage);
                    if (response.Usage != null) LastRoundtripUsage = response.Usage;

                    List<MEAI.AIContent> allContents = FlattenAssistantContents(response: response);
                    string roundtripReasoning = ReasoningOf(contents: allContents);

                    List<MEAI.FunctionCallContent>
                        nativeCalls = allContents.OfType<MEAI.FunctionCallContent>().ToList();

                    // Text-mode fallback: providers that emit tool calls as JSON inside an assistant
                    // as the streaming loop, so behaviour is identical regardless of mode.
                    List<MEAI.FunctionCallContent> textCalls = new();
                    string cleanedAssistantText = null;
                    bool hasTextExtraction = false;
                    if (_allowTextShapedToolCalls &&
                        nativeCalls.Count == 0 &&
                        (iterationOptions?.Tools?.Count ?? 0) > 0)
                    {
                        string assistantText = ConcatenateAssistantTextContents(response: response);
                        if (!string.IsNullOrEmpty(value: assistantText) &&
                            TryExtractToolCallsFromText(text: assistantText, toolCalls: out textCalls,
                                cleanedText: out cleanedAssistantText,
                                logger: _logger, knownToolNames: policy.KnownToolNames))
                        {
                            hasTextExtraction = true;
                            if (_settings.LogMeaiToolCallingSteps)
                                _logger.Info(
                                    message:
                                    $"[SmartToolCall] Iteration {iteration}: extracted {textCalls.Count} text-shaped tool call(s) from assistant text.",
                                    tag: LogTag.Llm);
                        }
                    }

                    List<MEAI.FunctionCallContent> toolCalls = nativeCalls.Count > 0 ? nativeCalls : textCalls;

                    if (toolCalls.Count == 0)
                    {
                        if (TryGetRequiredToolName(toolMode: iterationOptions?.ToolMode,
                                requiredToolName: out string requiredToolName) &&
                            (iterationOptions?.Tools?.Count ?? 0) > 0)
                        {
                            missingRequiredToolResponses++;
                            string assistantText = ConcatenateAssistantTextContents(response: response);
                            if (_settings.LogMeaiToolCallingSteps)
                                _logger.Warn(
                                    message:
                                    $"[SmartToolCall] Iteration {iteration}: required tool call was not emitted; retrying ({missingRequiredToolResponses}/{_maxConsecutiveErrors}).",
                                    tag: LogTag.Llm);

                            if (missingRequiredToolResponses > _maxConsecutiveErrors)
                            {
                                MEAI.ChatResponse missingToolResponse =
                                    BuildMissingRequiredToolResponse(requiredToolName: requiredToolName);
                                AttachCumulativeUsage(response: missingToolResponse, cumulativeUsage: cumulativeUsage);
                                return missingToolResponse;
                            }

                            if (!string.IsNullOrWhiteSpace(value: assistantText))
                                messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                                    content: assistantText));

                            messages.Add(item: new MEAI.ChatMessage(
                                role: MEAI.ChatRole.User,
                                content: BuildMissingRequiredToolInstruction(requiredToolName: requiredToolName)));
                            continue;
                        }

                        // A COMPLETELY empty response (no text, no tool call) after this same request has
                        // already executed at least one SUCCESSFUL tool call is the model trailing off
                        // mid-task, not a deliberate "I'm done" - unlike a text-only response, which is
                        // always a legitimate stop. Left alone, this used to end the whole task immediately
                        // even when a generous roundtrip budget (e.g. the G6 free-build's 1000-call cap,
                        // meant for a long iterative session) had barely been touched. Nudge the model to
                        // continue or say it is finished, bounded the same way tool-error retries are,
                        // instead of surfacing a hard failure on the very first empty turn. Gated on
                        // anyToolCallSucceeded (not executedToolCallInRequest) so a batch that failed
                        // entirely and then trailed into an empty response still falls through to the
                        // ordinary failure/stop path below rather than being nudged as if it were progress.
                        string thisTurnText = ConcatenateAssistantTextContents(response: response);
                        if (string.IsNullOrWhiteSpace(value: thisTurnText) && anyToolCallSucceeded &&
                            emptyResponsesAfterToolCall < Math.Max(val1: 1, val2: _maxConsecutiveErrors))
                        {
                            emptyResponsesAfterToolCall++;
                            if (_settings.LogMeaiToolCallingSteps)
                                _logger.Warn(
                                    message:
                                    $"[SmartToolCall] Iteration {iteration}: empty response after a tool call; " +
                                    $"nudging to continue ({emptyResponsesAfterToolCall}/{_maxConsecutiveErrors}).",
                                    tag: LogTag.Llm);

                            messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                                content: ToolLoopFallbackPrompts.EmptyResponseNudge));
                            continue;
                        }

                        if (await policy.TryReadModErrorsAsync(cancellationToken: cancellationToken))
                        {
                            if (policy.RetryModVerification()) continue;

                            thisTurnText = policy.UnstableModVerificationReply;
                            response.Messages = new List<MEAI.ChatMessage>
                                { new(role: MEAI.ChatRole.Assistant, content: thisTurnText) };
                        }

                        if (HasWaitingInboxLine(inbox: Inbox))
                        {
                            // WHY one more round: the player wrote while the model was giving this answer; the
                            // answer stays in the history and the next request carries the line.
                            if (!string.IsNullOrWhiteSpace(value: thisTurnText))
                            {
                                messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                                    content: thisTurnText));
                                earlierAnswers.Add(item: thisTurnText);
                                turnReasoning = LlmReasoningText.Append(existing: turnReasoning, addition: roundtripReasoning);
                            }

                            continue;
                        }

                        if (_settings.LogMeaiToolCallingSteps)
                            _logger.Info(
                                message: $"[SmartToolCall] Iteration {iteration}: Text response, stopping.",
                                tag: LogTag.Llm);

                        turnReasoning = LlmReasoningText.Append(existing: turnReasoning, addition: roundtripReasoning);
                        PrependEarlierAnswers(response: response, earlierAnswers: earlierAnswers);
                        ApplyTurnReasoning(messages: response.Messages, reasoning: turnReasoning);
                        int maxResponseChars = _settings.MaxResponseChars;
                        if (maxResponseChars > 0) TruncateResponseText(response: response, maxChars: maxResponseChars);

                        AttachCumulativeUsage(response: response, cumulativeUsage: cumulativeUsage);
                        return response;
                    }

                    if (!toolCalls.Exists(call => policy.HasCallableBinding(name: call.Name, chatOptions: iterationOptions)))
                        roundtripReasoning = "";
                    turnReasoning = LlmReasoningText.Append(existing: turnReasoning, addition: roundtripReasoning);

                    if (_settings.LogMeaiToolCallingSteps)
                        _logger.Info(
                            message:
                            $"[SmartToolCall] Iteration {iteration}: {toolCalls.Count} tool call(s) ({(nativeCalls.Count > 0 ? "native" : "text")})",
                            tag: LogTag.Llm);

                    List<MEAI.AIContent> assistantContents = toolCalls.Cast<MEAI.AIContent>().ToList();
                    if (hasTextExtraction && !string.IsNullOrWhiteSpace(value: cleanedAssistantText))
                        assistantContents.Add(item: new MEAI.TextContent(text: cleanedAssistantText));
                    MEAI.ChatMessage assistantTurn = new(role: MEAI.ChatRole.Assistant,
                        contents: WithRoundtripReasoning(contents: assistantContents, reasoning: roundtripReasoning));
                    policy.SetResultBatchAssistantMessages(messages: new[] { assistantTurn });
#if UNITY_WEBGL && !UNITY_EDITOR
                    ToolExecutionPolicy.BatchToolCallResult batch =
                        await policy.ExecuteBatchAsync(toolCalls, iterationOptions, cancellationToken);
#else
                    ToolExecutionPolicy.BatchToolCallResult batch =
                        await policy.ExecuteBatchAsync(toolCalls: toolCalls, chatOptions: iterationOptions,
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false);
#endif
                    executedToolCallInRequest = true;
                    // A turn made up of nothing but echo no-ops is not a success: nothing ran, so it is no
                    // grounds for nudging the model after an empty answer.
                    if (!batch.AllFailed && !batch.AllDuplicates) anyToolCallSucceeded = true;

                    if (policy.IsMaxErrorsReached)
                    {
                        // Same graceful ending as the roundtrip cap: one tools-disabled turn so the
                        // model can explain what happened. If that turn yields no text, the fallback
                        // below is still plain prose for the user (BuildMaxErrorsResponse), never a
                        // raw service JSON shown as the assistant's reply.
                        // Append the final failed exchange first so the summary turn can see it
                        // (this branch returns before the regular assistant/tool append below).
                        messages.Add(item: assistantTurn);
                        messages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.Tool, contents: batch.Results));
                        MEAI.ChatResponse errorSummary = await TryRunFinalNoToolsSummaryAsync(
                            messages: messages, options: options, policy: policy, cancellationToken: cancellationToken);
                        if (errorSummary != null)
                        {
                            cumulativeUsage =
                                LlmUsageAccumulator.Accumulate(total: cumulativeUsage, add: errorSummary.Usage);
                            if (errorSummary.Usage != null) LastRoundtripUsage = errorSummary.Usage;

                            AttachCumulativeUsage(response: errorSummary, cumulativeUsage: cumulativeUsage);
                            return errorSummary;
                        }

                        MEAI.ChatResponse maxErrorsResponse = policy.BuildMaxErrorsResponse();
                        AttachCumulativeUsage(response: maxErrorsResponse, cumulativeUsage: cumulativeUsage);
                        return maxErrorsResponse;
                    }

                    // A tool that declares ILlmTool.EndsTurn and SUCCEEDED closes the turn here: its
                    // result ("card shown, waiting for the student") is not material the model can
                    // continue from, and one more roundtrip makes it react to an answer nobody gave yet.
                    // Whatever prose the model said BEFORE the call is carried out as the turn's text; a
                    // turn with no prose at all stays empty on purpose, because the caller already
                    // synthesizes a tool-only completion line from the traces.
                    if (policy.TurnEndingToolSucceeded)
                    {
                        string endedText = hasTextExtraction
                            ? cleanedAssistantText
                            : ConcatenateAssistantTextContents(response: response);
                        MEAI.ChatResponse endedResponse = new(message: new MEAI.ChatMessage(
                            role: MEAI.ChatRole.Assistant, content: endedText ?? string.Empty))
                        {
                            FinishReason = MEAI.ChatFinishReason.Stop
                        };
                        int endedMaxResponseChars = _settings.MaxResponseChars;
                        if (endedMaxResponseChars > 0)
                            TruncateResponseText(response: endedResponse, maxChars: endedMaxResponseChars);

                        if (_settings.LogMeaiToolCallingSteps)
                            _logger.Info(
                                message: $"[SmartToolCall] Iteration {iteration}: a turn-ending tool succeeded; " +
                                         "closing the turn without sending the tool result back to the model.",
                                tag: LogTag.Llm);

                        AttachCumulativeUsage(response: endedResponse, cumulativeUsage: cumulativeUsage);
                        return endedResponse;
                    }

                    MEAI.ChatMessage toolTurn = new(role: MEAI.ChatRole.Tool, contents: batch.Results);
                    messages.Add(item: assistantTurn);
                    messages.Add(item: toolTurn);
                    LiftCameraImages(messages: messages, liftedCallIds: ref liftedCameraCallIds);
                }
            }
            finally
            {
                LastExecutedToolCalls = policy.ExecutedTraces.ToList();
                LastTurnEndedByTool = policy.TurnEndingToolSucceeded;
            }
        }

        /// <summary>
        /// Collects every <see cref="MEAI.AIContent"/> from assistant messages in <paramref name="response"/>.
        /// In Microsoft.Extensions.AI 10.x, <see cref="MEAI.ChatMessage.Contents"/> is a non-generic
        /// <see cref="System.Collections.IList"/>; LINQ <c>SelectMany</c> combined with
        /// a generic cast can skip provider-specific content wrappers. Explicit iteration keeps
        /// <see cref="MEAI.FunctionCallContent"/> visible so the loop does not mis-classify turns
        /// as text-only or text-shaped tools.
        /// </summary>
        /// <summary>
        /// Gives the final response the reasoning of accepted roundtrips, once, at the head of its first assistant
        /// message (a loop otherwise returns only the last roundtrip's), so the result's reasoning channel shows the
        /// whole turn. <paramref name="messages"/> are the response's own copies; the loop's history is not touched.
        /// </summary>
        private static void ApplyTurnReasoning(IList<MEAI.ChatMessage> messages, string reasoning)
        {
            if (messages == null || string.IsNullOrWhiteSpace(value: reasoning)) return;

            MEAI.ChatMessage first = null;
            foreach (MEAI.ChatMessage message in messages)
            {
                if (message.Role != MEAI.ChatRole.Assistant) continue;

                first ??= message;
                if (message.Contents.Any(content => content is MEAI.TextReasoningContent))
                    message.Contents = message.Contents.Where(content => content is not MEAI.TextReasoningContent)
                        .ToList();
            }

            if (first == null)
            {
                first = new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>());
                messages.Insert(index: 0, item: first);
            }

            List<MEAI.AIContent> contents = first.Contents as List<MEAI.AIContent> ?? first.Contents.ToList();
            contents.Insert(index: 0, item: new MEAI.TextReasoningContent(text: reasoning));
            first.Contents = contents;
        }

        private static List<MEAI.AIContent> FlattenAssistantContents(MEAI.ChatResponse response)
        {
            List<MEAI.AIContent> result = new();
            if (response?.Messages == null) return result;

            foreach (MEAI.ChatMessage m in response.Messages)
            {
                if (m?.Contents == null || m.Role != MEAI.ChatRole.Assistant) continue;

                foreach (object obj in m.Contents)
                    if (obj is MEAI.AIContent ai)
                        result.Add(item: ai);
            }

            return result;
        }

        /// <summary>
        /// Extracts tool calls from assistant text using the portable <see cref="LlmToolCallTextExtractor"/>.
        /// Converts the generic matches into MEAI <see cref="MEAI.FunctionCallContent"/> objects.
        /// </summary>
        internal static bool TryExtractToolCallsFromText(
            string text,
            out List<MEAI.FunctionCallContent> toolCalls,
            out string cleanedText,
            ILog logger = null,
            IReadOnlyCollection<string> knownToolNames = null)
        {
            toolCalls = new List<MEAI.FunctionCallContent>();
            cleanedText = text ?? string.Empty;

            if (!LlmToolCallTextExtractor.TryExtract(text: text, knownToolNames: knownToolNames,
                    matches: out List<LlmToolCallTextExtractor.Match> matches,
                    cleanedText: out cleanedText))
                return false;

            foreach (LlmToolCallTextExtractor.Match m in matches)
                try
                {
                    JsonSerializerSettings rawSettings = ToolExecutionPolicy.RawArgumentJsonSettings(name: m.Name);
                    Dictionary<string, object> arguments =
                        JsonConvert.DeserializeObject<Dictionary<string, object>>(value: m.ArgumentsJson, settings: rawSettings)
                        ?? new Dictionary<string, object>();

                    // WHY: shared chokepoint (LlmToolArgumentNormalizer) — the native policy
                    // and the skill resolver apply the same rule; a local copy would drift.
                    if (rawSettings == null)
                        LlmToolArgumentNormalizer.NormalizeDictionaryValues(arguments: arguments);

                    string callId = $"stream_call_{m.Name}_{Guid.NewGuid():N}";
                    toolCalls.Add(
                        item: new MEAI.FunctionCallContent(callId: callId, name: m.Name, arguments: arguments));
                }
                catch (Exception ex)
                {
                    // WHY: A silently dropped extraction leaves the model believing it called the tool
                    // while nothing executed - leave a trace of exactly what was discarded and why.
                    (logger ?? NullLog.Instance).Warn(
                        message:
                        $"[SmartToolCall] Dropped text-extracted tool call '{m.Name}': arguments JSON could not be " +
                        $"converted ({ex.Message}). Raw arguments: {m.ArgumentsJson}",
                        tag: LogTag.Llm);
                }

            return toolCalls.Count > 0;
        }

        /// <summary>
        /// Concatenates every <see cref="MEAI.TextContent"/> in <paramref name="response"/> messages.
        /// Use when <see cref="MEAI.ChatResponse.Text"/> is empty but <see cref="MEAI.ChatMessage"/> items
        /// still carry text (some providers / MEAI versions).
        /// </summary>
        public static string ConcatenateAssistantTextContents(MEAI.ChatResponse response)
        {
            if (response?.Messages == null) return string.Empty;

            System.Text.StringBuilder sb = new();
            foreach (MEAI.ChatMessage m in response.Messages)
            {
                if (m?.Contents == null || m.Role != MEAI.ChatRole.Assistant) continue;

                foreach (object obj in m.Contents)
                    if (obj is MEAI.TextContent tc && !string.IsNullOrEmpty(value: tc.Text))
                    {
                        if (sb.Length > 0) sb.Append(value: '\n');

                        sb.Append(value: tc.Text);
                    }
            }

            return sb.ToString();
        }

        private static bool TryGetRequiredToolName(MEAI.ChatToolMode toolMode, out string requiredToolName)
        {
            requiredToolName = "";
            if (toolMode is not MEAI.RequiredChatToolMode required) return false;

            requiredToolName = required.RequiredFunctionName ?? "";
            return true;
        }

        private static string BuildMissingRequiredToolInstruction(string requiredToolName)
        {
            string target = string.IsNullOrWhiteSpace(value: requiredToolName)
                ? "one of the available tools"
                : $"the '{requiredToolName}' tool";
            return "Tool-call contract violation: call " + target +
                   " now with valid arguments. Do not answer with plain text.";
        }

        private static MEAI.ChatResponse BuildMissingRequiredToolResponse(string requiredToolName)
        {
            string target = string.IsNullOrWhiteSpace(value: requiredToolName)
                ? "a required tool"
                : $"required tool '{requiredToolName}'";
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(
                role: MEAI.ChatRole.Assistant,
                content: "Required tool call missing: " + target + "."))
            {
                FinishReason = MEAI.ChatFinishReason.Stop
            };
        }

        private static MEAI.ChatOptions CloneOptionsWithAutoToolMode(MEAI.ChatOptions source)
        {
            if (source == null) return null;

            MEAI.ChatOptions clone = source.Clone();
            clone.ToolMode = MEAI.ChatToolMode.Auto;
            return clone;
        }

        /// <summary>
        /// Truncates all <see cref="MEAI.TextContent"/> in assistant messages to stay within
        /// <paramref name="maxChars"/> total characters. Mutates in-place.
        /// </summary>
        private void TruncateResponseText(MEAI.ChatResponse response, int maxChars)
        {
            if (response?.Messages == null || maxChars <= 0) return;

            int remaining = maxChars;
            foreach (MEAI.ChatMessage m in response.Messages)
            {
                if (m?.Contents == null || m.Role != MEAI.ChatRole.Assistant) continue;

                for (int i = 0; i < m.Contents.Count; i++)
                    if (m.Contents[index: i] is MEAI.TextContent tc && !string.IsNullOrEmpty(value: tc.Text))
                    {
                        if (tc.Text.Length <= remaining)
                        {
                            remaining -= tc.Text.Length;
                        }
                        else
                        {
                            int kept = remaining;
                            if (kept > 0 && char.IsHighSurrogate(c: tc.Text[index: kept - 1])) kept--;

                            int dropped = tc.Text.Length - kept;
                            string marker = "…[response truncated at " + maxChars + " chars: +" + dropped + " chars]";
                            string truncated = kept > 0
                                ? tc.Text.Substring(startIndex: 0, length: kept) + "\n" + marker
                                : marker;
                            m.Contents[index: i] = new MEAI.TextContent(text: truncated);
                            remaining = 0;
                            _logger.Info(
                                message:
                                $"[SmartToolCall] Response text truncated at {maxChars} chars: a {tc.Text.Length}-char " +
                                $"part -> {kept} kept, {dropped} dropped.", tag: LogTag.Llm);
                        }
                    }
            }
        }

        /// <summary>
        /// Streams the inner chat client response. Tool-calling loops are not executed in this path;
        /// native FunctionCallContent in stream updates will pass through unexecuted.
        /// When tools are present, callers should prefer non-streaming
        /// (<see cref="GetResponseAsync"/>) or enforce non-streaming at the orchestrator level.
        /// </summary>
        public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<MEAI.ChatMessage> chatMessages,
            MEAI.ChatOptions? options = null,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            // Streaming bypasses the non-streaming tool loop, duplicate detection, and error guard.
            if (options?.Tools != null && options.Tools.Count > 0)
                _logger.Warn(
                    message:
                    $"[SmartToolCall] Warning: Streaming requested with {options.Tools.Count} tool(s) active. " +
                    "Tool calling loop is NOT supported in streaming mode - tool calls will pass through unexecuted. " +
                    "Consider using non-streaming mode when tools are registered.", tag: LogTag.Llm);

            await foreach (MEAI.ChatResponseUpdate u in _innerClient.GetStreamingResponseAsync(messages: chatMessages,
                               options: options,
                               cancellationToken: cancellationToken))
                yield return u;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            if (serviceType == typeof(SmartToolCallingChatClient)) return this;

            if (serviceType == typeof(MEAI.IChatClient)) return _innerClient;

            return _innerClient.GetService(serviceType: serviceType, serviceKey: serviceKey);
        }

        public void Dispose()
        {
            _innerClient.Dispose();
        }

        private Task<MEAI.ChatResponse> SummarizeThroughInnerAsync(List<MEAI.ChatMessage> request,
            MEAI.ChatOptions options, CancellationToken cancellationToken)
        {
            return _innerClient.GetResponseAsync(messages: request, options: options,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Attaches the accumulated whole-turn usage to a terminal response so callers report the
        /// total tokens the turn burned across every roundtrip, not just the final one.
        /// A <c>null</c> total leaves whatever the provider set untouched.
        /// </summary>
        private static void AttachCumulativeUsage(MEAI.ChatResponse response, MEAI.UsageDetails cumulativeUsage)
        {
            if (response != null && cumulativeUsage != null) response.Usage = cumulativeUsage;
        }

        /// <summary>
        /// Final no-tools summarization turn: when the roundtrip cap or the max-consecutive-errors
        /// guard ends the loop, ask the model for EXACTLY ONE more completion with tools disabled so
        /// the user gets real prose about what was accomplished instead of a canned string.
        /// Calls <see cref="_innerClient"/> directly (never this client), so it cannot re-enter the
        /// tool loop or execute further tools. Returns <c>null</c> when the extra completion fails
        /// or produces no text - callers then fall back to the canned terminal response.
        /// </summary>
        private async Task<MEAI.ChatResponse> TryRunFinalNoToolsSummaryAsync(
            List<MEAI.ChatMessage> messages,
            MEAI.ChatOptions options,
            ToolExecutionPolicy policy,
            CancellationToken cancellationToken,
            bool allowModErrorCorrection = true)
        {
            try
            {
                List<MEAI.ChatMessage> summaryMessages = new(collection: messages);
                // WHY: this summary request is built by branches that return before the regular lift, and an unlifted typed tool image would reach the model as its text only, so it is lifted here too; lifting is idempotent.
                HashSet<string> liftedForSummary = null;
                LiftCameraImages(messages: summaryMessages, liftedCallIds: ref liftedForSummary);
                summaryMessages = PrepareInboxRequest(inbox: policy == null ? Inbox : policy.InboxForNextRequest,
                    messages: summaryMessages, canDelegate: false);
                summaryMessages.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                    content: ToolLoopFallbackPrompts.ToolBudgetExhaustedFinalTurn));

                // Tools deliberately omitted (not just ToolMode=None): the model physically cannot
                // emit another native tool call, so this extra turn can never loop.
                MEAI.ChatOptions summaryOptions = options?.Clone() ?? new MEAI.ChatOptions();
                summaryOptions.Tools = null;
                summaryOptions.ToolMode = MEAI.ChatToolMode.None;
                await policy.TryReadModErrorsAsync(cancellationToken: cancellationToken);
                List<MEAI.ChatMessage> outgoing = policy.WithModErrorNote(messages: summaryMessages);

#if UNITY_WEBGL && !UNITY_EDITOR
                MEAI.ChatResponse summary = await _innerClient
                    .GetResponseAsync(messages: outgoing, options: summaryOptions, cancellationToken: cancellationToken);
#else
                MEAI.ChatResponse summary = await _innerClient
                    .GetResponseAsync(messages: outgoing, options: summaryOptions,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(continueOnCapturedContext: false);
#endif
                policy.RecordToolDelivery(messages: summaryMessages, refused: false);

                if (await policy.TryReadModErrorsAsync(cancellationToken: cancellationToken))
                {
                    if (allowModErrorCorrection)
                    {
                        MEAI.ChatResponse corrected = await TryRunFinalNoToolsSummaryAsync(messages: messages,
                            options: options, policy: policy, cancellationToken: cancellationToken,
                            allowModErrorCorrection: false);
                        if (corrected != null)
                            corrected.Usage = LlmUsageAccumulator.Accumulate(total: summary?.Usage, add: corrected.Usage);
                        return corrected;
                    }

                    summary = new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: policy.UnstableModVerificationReply)) { Usage = summary?.Usage };
                }

                if (summary?.Usage != null) LastRoundtripUsage = CopyUsage(usage: summary.Usage);
                string text = summary?.Text;
                if (string.IsNullOrEmpty(value: text)) text = ConcatenateAssistantTextContents(response: summary);

                return string.IsNullOrWhiteSpace(value: text) ? null : summary;
            }
            catch (LlmClientException ex) when (ex.ErrorCode == LlmErrorCode.ContextLengthExceeded &&
                                                policy.RecordToolDelivery(messages: messages, refused: true))
            {
                throw policy.ClassifyToolResultRefusal(cause: ex);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn(
                    message:
                    $"[SmartToolCall] Final no-tools summary turn failed ({ex.GetType().Name}: {ex.Message}); " +
                    "falling back to the canned terminal response.", tag: LogTag.Llm);
                return null;
            }
        }
    }
}
#endif

namespace CoreAI.Ai
{
    /// <summary>One endpoint policy for interpreting or removing tool calls written in assistant prose.</summary>
    public static class LlmToolChannelPolicy
    {
        public static bool InterpretsProse(bool supportsNativeToolCalling, bool? explicitNativeFallback,
            LlmToolChoiceMode toolMode = LlmToolChoiceMode.Auto)
        {
            return toolMode != LlmToolChoiceMode.None && (!supportsNativeToolCalling || explicitNativeFallback == true);
        }
    }
}
