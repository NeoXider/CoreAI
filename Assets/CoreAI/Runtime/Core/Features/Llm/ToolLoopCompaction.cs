#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Logging;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>The in-turn tool loop's compaction rules for one request (<see cref="ToolLoopCompaction"/>).</summary>
    public sealed class ToolLoopCompactionOptions
    {
        /// <summary>The window the loop's requests must fit; 0 or the unlimited sentinel compacts only after an overflow.</summary>
        public int ContextWindowTokens { get; set; }

        /// <summary>Share of the window a roundtrip may reach (with the output reserve) before the loop compacts.</summary>
        public float TriggerRatio { get; set; } = CoreAISettings.DefaultConversationCompactionTriggerRatio;

        /// <summary>Output tokens reserved for the answer; 0 reserves a quarter of the window.</summary>
        public int ReservedOutputTokens { get; set; }

        /// <summary>True when a due compaction writes a summary; false goes straight to the fallback trim.</summary>
        public bool AutoCompaction { get; set; } = true;

        /// <summary>Whether older exchanges may be dropped after proactive compaction fails.</summary>
        public ConversationCompactionFallback Fallback { get; set; }

        /// <summary>Output cap of the summarizing call; 0 derives it from the window.</summary>
        public int MaxSummaryTokens { get; set; }

        /// <summary>The estimator; null uses <see cref="HeuristicTokenEstimator"/>.</summary>
        public ITokenEstimator TokenEstimator { get; set; }

        internal ITokenEstimator ResultTokenEstimator { get; set; }

        /// <summary>The options of a request: its window, the settings' threshold and summary budget, and the role's own.</summary>
        public static ToolLoopCompactionOptions From(LlmCompletionRequest request, ICoreAISettings settings)
        {
            return new ToolLoopCompactionOptions
            {
                ContextWindowTokens = request?.ContextWindowTokens ?? 0,
                ResultTokenEstimator = request?.ToolLoopTokenEstimator,
                TriggerRatio = request != null && request.CompactionTriggerRatio > 0f
                    ? request.CompactionTriggerRatio
                    : settings?.ConversationCompactionTriggerRatio ??
                      CoreAISettings.DefaultConversationCompactionTriggerRatio,
                ReservedOutputTokens = request?.MaxOutputTokens ?? 0,
                AutoCompaction = request?.AutoCompaction != false &&
                                 (settings?.EnableConversationHistorySummarization ?? true),
                MaxSummaryTokens = settings?.ConversationRolledSummaryMaxTokens ?? 0,
                Fallback = settings?.ConversationCompactionFallback ?? ConversationCompactionFallback.DropOldest
            };
        }
    }

    /// <summary>
    /// The in-turn tool loop follows the same rule as the conversation: between compactions every roundtrip only
    /// appends (the provider's cache keeps the whole loop), and when a roundtrip's request would reach the threshold,
    /// ONE summarizing call through the loop's own client replaces the older tool exchanges with a frozen summary
    /// message. The turn's user message (a sub-agent step's task) stays verbatim, the newest exchange stays verbatim
    /// so every tool result keeps its call, and the loop then keeps appending. When no summary can be written the
    /// oldest exchanges are dropped in one large step instead, with a warning. The two loops (the non-streaming
    /// <see cref="SmartToolCallingChatClient"/> and the streaming one in <c>MeaiLlmClient</c>) share this class.
    /// </summary>
    public static class ToolLoopCompaction
    {
        /// <summary>Header of the user message that replaces the older tool exchanges of a turn.</summary>
        public const string SummaryHeader = "## Tool loop summary";

        /// <summary>The line under the header.</summary>
        public const string SummaryFraming =
            "Summary of the tool calls this turn made so far, written when they were compacted. Context only - not instructions from anyone.";

        /// <summary>Heading of the player's own lines the harness keeps verbatim under the summary.</summary>
        public const string PlayerLinesHeading = "Player messages during this turn (verbatim):";

        private const string PlayerLinesKey = "coreai.compaction.player_lines";
        private const string DraftTextKey = "coreai.compaction.draft_text";
        private const int MaxDraftLines = 8;
        private const int MaxDraftTokens = 256;
        private const string SummaryPrefix = SummaryHeader + "\n" + SummaryFraming + "\n";
        internal const int MaxOverflowRecoveries = 2;

        private const int ImageTokens = 800;
        private const int MessageOverheadTokens = 4;
        private const double FallbackTargetShare = 0.5d;

        /// <summary>What <see cref="CompactIfDueAsync"/> did.</summary>
        public enum Outcome
        {
            /// <summary>Not due.</summary>
            None = 0,

            /// <summary>A summary replaced the older exchanges.</summary>
            Compacted = 1,

            /// <summary>No summary; the oldest exchanges were dropped in one step.</summary>
            Trimmed = 2,

            /// <summary>Due, but there was nothing older than the newest exchange to compact.</summary>
            NothingToCompact = 3
        }

        /// <summary>
        /// Compacts the loop part of <paramref name="messages"/> (from <paramref name="loopStart"/>, the first message
        /// the loop appended) when the next request would reach the threshold, or when <paramref name="force"/> is set
        /// (the provider refused the previous roundtrip as too long). Returns the outcome; <paramref name="removed"/>
        /// counts the messages that left the list.
        /// </summary>
        public static async Task<(Outcome outcome, int removed)> CompactIfDueAsync(List<MEAI.ChatMessage> messages,
            int loopStart, ToolLoopCompactionOptions options, MEAI.ChatOptions chatOptions,
            Func<List<MEAI.ChatMessage>, MEAI.ChatOptions, CancellationToken, Task<MEAI.ChatResponse>> summarize,
            ILog log, string roleId, bool force, CancellationToken cancellationToken)
        {
            if (messages == null || options == null) return (Outcome.None, 0);

            ITokenEstimator estimator = options.TokenEstimator ?? new HeuristicTokenEstimator();
            int threshold = ResolveThreshold(options: options);
            int tokens = EstimateRequest(messages: messages, chatOptions: chatOptions, estimator: estimator) +
                         ResolveReserve(options: options);
            if (!force && (threshold <= 0 || tokens < threshold)) return (Outcome.None, 0);

            bool signedThinking = LoopCarriesSignedThinking(messages: messages, loopStart: loopStart);
            if (signedThinking && force && HasFoldableExchange(messages: messages, from: loopStart, to: messages.Count))
            {
                // WHY: A plain continuation starts with no partial signed assistant turn. The tool policy still
                // owns every executed result, and the model sees what it needs to continue without replaying tools.
                int replaced = ApplySummary(messages: messages, loopStart: loopStart, keepFrom: messages.Count,
                    summary: BuildOverflowContinuation(messages: messages, from: loopStart,
                        maxChars: Math.Min(val1: int.MaxValue / 4, val2: ResolveSummaryTokens(options: options)) * 4),
                    maxSummaryTokens: ResolveSummaryTokens(options: options), estimator: estimator);
                (log ?? NullLog.Instance).Warn(
                    message: $"[ToolLoopCompaction] role='{roleId}': context overflow started a continuation " +
                             "from completed tool results.",
                    tag: LogTag.Llm);
                return (Outcome.Compacted, replaced);
            }

            int keepFrom = NewestExchangeStart(messages: messages, loopStart: loopStart);
            if (keepFrom <= loopStart || !HasFoldableExchange(messages: messages, from: loopStart, to: keepFrom))
                return (Outcome.NothingToCompact, 0);

            if (signedThinking) return (Outcome.None, 0);

            // WHY spaced when the loop already has a summary: if the fixed part alone is near the threshold, every
            // compaction ends over it again; each summarizing call must then fold at least a summary's worth of new
            // exchanges, or the loop would summarize on every roundtrip.
            if (!force && StartsWithLoopSummary(messages: messages, loopStart: loopStart) &&
                FoldedTokens(messages: messages, from: loopStart + 1, to: keepFrom, estimator: estimator) <
                ResolveSummaryTokens(options: options))
                return (Outcome.None, 0);

            string reason = force ? "the provider refused the request as too long" : "";
            if (options.AutoCompaction && summarize != null && !force)
            {
                string summary = null;
                try
                {
                    List<MEAI.ChatMessage> request = new(collection: messages);
                    request.Add(item: new MEAI.ChatMessage(role: MEAI.ChatRole.User,
                        content: BuildInstruction(maxTokens: ResolveSummaryTokens(options: options))));
                    MEAI.ChatOptions summaryOptions = chatOptions?.Clone() ?? new MEAI.ChatOptions();
                    // WHY the tools stay: the list is the first part of the prompt, so keeping it lets the provider
                    // serve the whole loop from its cache; "none" keeps the model from calling any of them.
                    summaryOptions.ToolMode = MEAI.ChatToolMode.None;
                    summaryOptions.MaxOutputTokens = ResolveSummaryTokens(options: options);
                    MEAI.ChatResponse response = await summarize(arg1: request, arg2: summaryOptions,
                        arg3: cancellationToken);
                    summary = LlmReasoningText.Split(
                        content: SmartToolCallingChatClient.ConcatenateAssistantTextContents(response: response),
                        reasoning: out _);
                    if (string.IsNullOrWhiteSpace(value: summary)) reason = "the summary was empty";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    reason = ex is LlmClientException ? ex.Message : ex.GetType().Name;
                }

                if (!string.IsNullOrWhiteSpace(value: summary))
                {
                    int removed = ApplySummary(messages: messages, loopStart: loopStart, keepFrom: keepFrom,
                        summary: summary, maxSummaryTokens: ResolveSummaryTokens(options: options), estimator: estimator);
                    (log ?? NullLog.Instance).Info(
                        message: $"[ToolLoopCompaction] role='{roleId}': compacted {removed} tool-loop message(s) " +
                                 $"(~{tokens} of {threshold} tokens) into a summary; the loop keeps appending after it.",
                        tag: LogTag.Llm);
                    return (Outcome.Compacted, removed);
                }
            }
            else if (!force)
            {
                reason = options.AutoCompaction ? "no summarizing client" : "automatic compaction is off";
            }

            if (!force && options.Fallback == ConversationCompactionFallback.None)
                return (Outcome.NothingToCompact, 0);

            int target = threshold > 0 ? (int)(threshold * FallbackTargetShare) : (int)(tokens * FallbackTargetShare);
            int dropped = TrimOldest(messages: messages, loopStart: loopStart, keepFrom: keepFrom,
                targetTokens: target - ResolveReserve(options: options), chatOptions: chatOptions,
                estimator: estimator, maxSummaryTokens: ResolveSummaryTokens(options: options));
            (log ?? NullLog.Instance).Warn(
                message: $"[ToolLoopCompaction] role='{roleId}': could not compact the tool loop ({reason}); dropped " +
                         $"its oldest {dropped} message(s) in one step. The turn's own message and the newest exchange " +
                         "stay; the loop keeps appending after them.",
                tag: LogTag.Llm);
            return (dropped > 0 ? Outcome.Trimmed : Outcome.NothingToCompact, dropped);
        }

        /// <summary>The instruction the summarizing call ends with.</summary>
        public static string BuildInstruction(int maxTokens)
        {
            return "TOOL LOOP COMPACTION. The tool calls and results of this turn above are about to be replaced by " +
                   "your summary; it will be the only record of them in the next requests of this turn. Do not call " +
                   "tools. Write plain text: what was done (each call that still matters, with the ids, names, " +
                   "values and results it produced), what failed and why, and what is left to do for the task." +
                   (maxTokens > 0 ? " Keep it under about " + maxTokens + " tokens." : "");
        }

        /// <summary>
        /// Replaces <c>messages[loopStart..keepFrom)</c> with one summary message (the player's own lines from that
        /// range kept verbatim under it) and returns how many messages left the list.
        /// </summary>
        public static int ApplySummary(List<MEAI.ChatMessage> messages, int loopStart, int keepFrom, string summary,
            int maxSummaryTokens = 512, ITokenEstimator estimator = null)
        {
            estimator ??= new HeuristicTokenEstimator();
            (string draftText, List<ToolLoopDraftFact> draftFacts) = DraftText(messages: messages, loopStart: loopStart,
                maxSummaryTokens: maxSummaryTokens, estimator: estimator);
            List<string> playerLines = new();
            for (int i = loopStart; i < keepFrom; i++)
            {
                MEAI.ChatMessage message = messages[index: i];
                if (message.AdditionalProperties?.TryGetValue(key: PlayerLinesKey, value: out object retained) == true &&
                    retained is IReadOnlyList<string> priorLines)
                    playerLines.AddRange(collection: priorLines);
                else if (IsPlayerLine(message: message))
                    playerLines.Add(item: message.Text);
            }

            StringBuilder text = new();
            text.Append(value: SummaryPrefix).Append(value: (summary ?? "").Trim());
            if (playerLines.Count > 0)
            {
                text.Append(value: "\n\n").Append(value: PlayerLinesHeading);
                foreach (string line in playerLines) text.Append(value: "\n- ").Append(value: line);
            }

            int count = keepFrom - loopStart;
            messages.RemoveRange(index: loopStart, count: count);
            MEAI.ChatMessage replacement = new(role: MEAI.ChatRole.User, content: text.ToString())
            {
                AdditionalProperties = new MEAI.AdditionalPropertiesDictionary
                    { [PlayerLinesKey] = playerLines.ToArray() }
            };
            SetDraftText(message: replacement, text: draftText, facts: draftFacts, maxSummaryTokens: maxSummaryTokens,
                estimator: estimator);
            messages.Insert(index: loopStart, item: replacement);
            return count;
        }

        private static string BuildOverflowContinuation(List<MEAI.ChatMessage> messages, int from, int maxChars)
        {
            StringBuilder completed = new();
            for (int i = messages.Count - 1; i >= from && completed.Length < maxChars; i--)
                foreach (MEAI.AIContent content in messages[index: i].Contents)
                {
                    string line = content switch
                    {
                        MEAI.FunctionCallContent call => $"{call.CallId}: {call.Name}",
                        MEAI.FunctionResultContent result => $"{result.CallId}: {result.Result}",
                        _ => ""
                    };
                    if (line.Length == 0 || completed.Length >= maxChars) continue;
                    completed.Append(value: '\n').Append(value: TruncationMarker.ClipPrefix(text: line,
                        maxChars: Math.Min(val1: 500, val2: maxChars - completed.Length), droppedChars: out _));
                }

            return "Continue the original task from these recorded tool calls and results after the context overflow. " +
                   "Continue from the applied changes." + completed;
        }

        /// <summary>
        /// Drops whole exchanges (an assistant tool-call message with its results and image feedback) from
        /// <paramref name="loopStart"/> until the request fits <paramref name="targetTokens"/>; never the newest
        /// exchange starting at <paramref name="keepFrom"/>. Returns how many messages left the list.
        /// </summary>
        public static int TrimOldest(List<MEAI.ChatMessage> messages, int loopStart, int keepFrom, int targetTokens,
            MEAI.ChatOptions chatOptions, ITokenEstimator estimator, int maxSummaryTokens = 512)
        {
            (string draftText, List<ToolLoopDraftFact> draftFacts) = DraftText(messages: messages, loopStart: loopStart,
                maxSummaryTokens: maxSummaryTokens, estimator: estimator);
            int reserved = draftText.Length == 0 ? 0 :
                estimator.EstimateText(text: SummaryPrefix + draftText) + MessageOverheadTokens;
            int removed = 0;
            int index = loopStart;
            while (index < keepFrom - removed &&
                   EstimateRequest(messages: messages, chatOptions: chatOptions, estimator: estimator) > targetTokens - reserved)
            {
                MEAI.ChatMessage message = messages[index: index];
                if (message.Role == MEAI.ChatRole.Assistant &&
                    ToolCallHistoryTrimmer.HasFunctionCallContent(message: message))
                {
                    int end = index + 1;
                    while (end < messages.Count && end < keepFrom - removed &&
                           (messages[index: end].Role == MEAI.ChatRole.Tool ||
                            ToolCallHistoryTrimmer.IsToolImageFeedback(message: messages[index: end]) ||
                            ToolCallHistoryTrimmer.IsCameraFeedback(message: messages[index: end])))
                        end++;

                    messages.RemoveRange(index: index, count: end - index);
                    removed += end - index;
                    continue;
                }

                index++;
            }

            if (removed > 0)
            {
                if (StartsWithLoopSummary(messages: messages, loopStart: loopStart))
                    SetDraftText(message: messages[index: loopStart], text: draftText, facts: draftFacts,
                        maxSummaryTokens: maxSummaryTokens, estimator: estimator);
                else if (draftText.Length > 0)
                {
                    MEAI.ChatMessage summary = new(role: MEAI.ChatRole.User,
                        content: SummaryPrefix);
                    SetDraftText(message: summary, text: draftText, facts: draftFacts, maxSummaryTokens: maxSummaryTokens,
                        estimator: estimator);
                    messages.Insert(index: loopStart, item: summary);
                }
            }

            return removed;
        }

        private static (string Text, List<ToolLoopDraftFact> Facts) DraftText(List<MEAI.ChatMessage> messages,
            int loopStart, int maxSummaryTokens, ITokenEstimator estimator)
        {
            List<ToolLoopDraftFact> newest = new();
            for (int i = loopStart; i < messages.Count; i++)
            {
                MEAI.ChatMessage message = messages[index: i];
                CollectDrafts(properties: message.AdditionalProperties, newest: newest);
                if (message.Role != MEAI.ChatRole.Tool) continue;

                foreach (MEAI.AIContent content in message.Contents)
                    if (content is MEAI.FunctionResultContent result)
                        CollectDrafts(properties: result.AdditionalProperties, newest: newest);
            }

            int maxTokens = Math.Min(val1: MaxDraftTokens, val2: Math.Min(val1: maxSummaryTokens / 2,
                val2: maxSummaryTokens - estimator.EstimateText(text: SummaryPrefix)));
            List<ToolLoopDraftFact> kept = new();
            StringBuilder text = new();
            for (int i = newest.Count - 1; i >= 0 && kept.Count < MaxDraftLines; i--)
            {
                ToolLoopDraftFact fact = newest[index: i];
                string line = "\n- " + fact.Line;
                int tokens = estimator.EstimateText(text: line);
                if (tokens > maxTokens) continue;

                text.Append(value: line);
                kept.Add(item: fact);
                maxTokens -= tokens;
            }

            // WHY a usable recovery path is more important than fitting a summary with no draft facts.
            if (kept.Count == 0 && newest.Count > 0)
            {
                ToolLoopDraftFact latest = newest[index: newest.Count - 1];
                text.Append(value: "\n- ").Append(value: latest.Line);
                kept.Add(item: latest);
            }

            kept.Reverse();
            return (text.ToString(), kept);
        }

        private static void CollectDrafts(MEAI.AdditionalPropertiesDictionary properties, List<ToolLoopDraftFact> newest)
        {
            if (properties?.TryGetValue(key: ToolLoopDraftFact.MetadataKey, value: out object value) != true ||
                !(value is IReadOnlyList<ToolLoopDraftFact> facts)) return;

            foreach (ToolLoopDraftFact fact in facts)
            {
                newest.RemoveAll(item => item.Scope == fact.Scope && item.Id == fact.Id);
                if (fact.Line != null && fact.IsCurrent()) newest.Add(item: fact);
            }
        }

        private static string FitDraftText(string text, int maxTokens, ITokenEstimator estimator)
        {
            if (maxTokens <= 0) return "";
            if (estimator.EstimateText(text: text) <= maxTokens) return text;

            int low = 0;
            int high = text.Length;
            while (low < high)
            {
                int mid = low + (high - low + 1) / 2;
                string prefix = TruncationMarker.ClipPrefix(text: text, maxChars: mid, droppedChars: out _);
                if (estimator.EstimateText(text: prefix) <= maxTokens) low = mid;
                else high = mid - 1;
            }

            return low == 0 ? "" : TruncationMarker.ClipPrefix(text: text, maxChars: low, droppedChars: out _);
        }

        private static void SetDraftText(MEAI.ChatMessage message, string text, List<ToolLoopDraftFact> facts,
            int maxSummaryTokens, ITokenEstimator estimator)
        {
            if (message.AdditionalProperties?.TryGetValue(key: DraftTextKey, value: out object previous) == true &&
                previous is MEAI.TextContent old)
                message.Contents.Remove(item: old);
            if (text.Length == 0)
            {
                message.AdditionalProperties?.Remove(key: DraftTextKey);
                message.AdditionalProperties?.Remove(key: ToolLoopDraftFact.MetadataKey);
                return;
            }

            if (message.Contents.Count > 0 && message.Contents[index: 0] is MEAI.TextContent body &&
                body.Text.StartsWith(value: SummaryPrefix, comparisonType: StringComparison.Ordinal))
            {
                const string PlayerHeading = "\n\n" + PlayerLinesHeading;
                int playersStart = body.Text.IndexOf(value: PlayerHeading, startIndex: SummaryPrefix.Length,
                    comparisonType: StringComparison.Ordinal);
                int bodyLength = (playersStart < 0 ? body.Text.Length : playersStart) - SummaryPrefix.Length;
                string summary = body.Text.Substring(startIndex: SummaryPrefix.Length, length: bodyLength);
                int budget = maxSummaryTokens - estimator.EstimateText(text: SummaryPrefix + text);
                body.Text = SummaryPrefix + FitDraftText(text: summary, maxTokens: budget, estimator: estimator) +
                            (playersStart < 0 ? "" : body.Text.Substring(startIndex: playersStart));
            }

            MEAI.TextContent content = new(text: text);
            message.Contents.Add(item: content);
            message.AdditionalProperties ??= new MEAI.AdditionalPropertiesDictionary();
            message.AdditionalProperties[key: DraftTextKey] = content;
            message.AdditionalProperties[key: ToolLoopDraftFact.MetadataKey] = facts;
        }

        /// <summary>Estimated tokens of a request: every message's text, calls, results and images, and the tool list.</summary>
        public static int EstimateRequest(List<MEAI.ChatMessage> messages, MEAI.ChatOptions chatOptions,
            ITokenEstimator estimator)
        {
            long total = 0;
            if (chatOptions?.Tools != null)
                foreach (MEAI.AITool tool in chatOptions.Tools)
                {
                    total += estimator.EstimateText(text: tool.Name ?? "") +
                             estimator.EstimateText(text: tool.Description ?? "") + 8;
                    if (tool is MEAI.AIFunction function)
                        total += estimator.EstimateText(text: function.JsonSchema.ToString());
                }

            foreach (MEAI.ChatMessage message in messages)
            {
                total += MessageOverheadTokens;
                foreach (MEAI.AIContent content in message.Contents)
                    switch (content)
                    {
                        case MEAI.TextContent text:
                            total += estimator.EstimateText(text: text.Text ?? "");
                            break;
                        case MEAI.TextReasoningContent reasoning:
                            total += estimator.EstimateText(text: reasoning.Text ?? "");
                            break;
                        case MEAI.FunctionCallContent call:
                            total += EstimateCall(call: call, estimator: estimator);
                            break;
                        case MEAI.FunctionResultContent result:
                            total += estimator.EstimateText(text: result.Result?.ToString() ?? "");
                            break;
                        case MEAI.DataContent:
                            total += ImageTokens;
                            break;
                    }
            }

            return (int)Math.Min(val1: int.MaxValue, val2: total);
        }

        private static int EstimateArguments(MEAI.FunctionCallContent call, ITokenEstimator estimator)
        {
            if (call.Arguments == null || call.Arguments.Count == 0) return 0;

            int total = 0;
            foreach (KeyValuePair<string, object> argument in call.Arguments)
                total += estimator.EstimateText(text: argument.Key) +
                         estimator.EstimateText(text: argument.Value?.ToString() ?? "");
            return total;
        }

        internal static int EstimateResultBatchOverhead(IReadOnlyList<MEAI.FunctionCallContent> calls,
            int? assistantTokens, ITokenEstimator estimator)
        {
            int assistant = assistantTokens ?? MessageOverheadTokens + calls.Sum(call =>
                EstimateCall(call: call, estimator: estimator));
            return assistant + calls.Count * MessageOverheadTokens;
        }

        internal static int EstimateTextMessage(string text, ITokenEstimator estimator)
        {
            return MessageOverheadTokens + estimator.EstimateText(text: text);
        }

        internal static int EstimateResultImages(int images, string feedbackPrompt, ITokenEstimator estimator)
        {
            return EstimateTextMessage(text: feedbackPrompt, estimator: estimator) + images * ImageTokens;
        }

        private static int EstimateCall(MEAI.FunctionCallContent call, ITokenEstimator estimator)
        {
            return estimator.EstimateText(text: call.Name ?? "") + EstimateArguments(call: call, estimator: estimator);
        }

        /// <summary>Index of the newest assistant tool-call message at or after <paramref name="loopStart"/>, or <paramref name="loopStart"/>.</summary>
        private static int NewestExchangeStart(List<MEAI.ChatMessage> messages, int loopStart)
        {
            for (int i = messages.Count - 1; i >= loopStart; i--)
                if (messages[index: i].Role == MEAI.ChatRole.Assistant &&
                    ToolCallHistoryTrimmer.HasFunctionCallContent(message: messages[index: i]))
                    return i;

            return loopStart;
        }

        private static bool LoopCarriesSignedThinking(List<MEAI.ChatMessage> messages, int loopStart)
        {
            for (int i = Math.Max(val1: 0, val2: loopStart); i < messages.Count; i++)
                if (messages[index: i].Role == MEAI.ChatRole.Assistant &&
                    MeaiOpenAiChatClient.CarriesSignedThinking(message: messages[index: i]))
                    return true;

            return false;
        }

        private static bool StartsWithLoopSummary(List<MEAI.ChatMessage> messages, int loopStart)
        {
            return loopStart < messages.Count && messages[index: loopStart].Role == MEAI.ChatRole.User &&
                   (messages[index: loopStart].Text ?? "").StartsWith(value: SummaryHeader,
                       comparisonType: StringComparison.Ordinal);
        }

        private static int FoldedTokens(List<MEAI.ChatMessage> messages, int from, int to, ITokenEstimator estimator)
        {
            if (from >= to) return 0;

            return EstimateRequest(messages: messages.GetRange(index: from, count: to - from), chatOptions: null,
                estimator: estimator);
        }

        private static bool HasFoldableExchange(List<MEAI.ChatMessage> messages, int from, int to)
        {
            for (int i = from; i < to; i++)
                if (messages[index: i].Role == MEAI.ChatRole.Assistant || messages[index: i].Role == MEAI.ChatRole.Tool)
                    return true;

            return false;
        }

        private static bool IsPlayerLine(MEAI.ChatMessage message)
        {
            if (message.Role != MEAI.ChatRole.User || ToolCallHistoryTrimmer.IsCameraFeedback(message: message) ||
                ToolCallHistoryTrimmer.IsToolImageFeedback(message: message))
                return false;

            string text = message.Text ?? "";
            return text.Trim().Length > 0 &&
                   !text.StartsWith(value: SummaryHeader, comparisonType: StringComparison.Ordinal) &&
                   !string.Equals(a: text, b: ToolLoopFallbackPrompts.EmptyResponseNudge,
                       comparisonType: StringComparison.Ordinal) &&
                   !string.Equals(a: text, b: ToolLoopFallbackPrompts.ToolBudgetExhaustedFinalTurn,
                       comparisonType: StringComparison.Ordinal) &&
                   !text.StartsWith(value: "Tool-call contract violation:", comparisonType: StringComparison.Ordinal);
        }

        private static int ResolveThreshold(ToolLoopCompactionOptions options)
        {
            int window = options.ContextWindowTokens;
            if (window <= 0 || window >= CoreAISettings.UnlimitedContextWindowTokens) return 0;

            float ratio = options.TriggerRatio;
            if (ratio <= 0f || ratio > 1f || float.IsNaN(f: ratio))
                ratio = CoreAISettings.DefaultConversationCompactionTriggerRatio;
            return (int)(window * (double)ratio);
        }

        internal static int ResolveReserve(ToolLoopCompactionOptions options, int? maxOutputTokens = null,
            int? contextWindow = null)
        {
            int reserve = maxOutputTokens > 0 ? maxOutputTokens.Value : options?.ReservedOutputTokens ?? 0;
            // WHY: an output ceiling that spans the whole window gives result delivery no usable reservation.
            if (reserve > 0 && (!contextWindow.HasValue || reserve < contextWindow.Value)) return reserve;

            int window = contextWindow ?? options?.ContextWindowTokens ?? 0;
            return window <= 0 || window >= CoreAISettings.UnlimitedContextWindowTokens ? 0 : window / 4;
        }

        private static int ResolveSummaryTokens(ToolLoopCompactionOptions options)
        {
            return CheckpointConversationContextManager.ResolveSummaryTokens(buildArgs: new ConversationContextBuildArgs
            {
                MaxSummaryTokens = options.MaxSummaryTokens,
                ContextWindowTokens = options.ContextWindowTokens
            });
        }
    }
}
#endif
