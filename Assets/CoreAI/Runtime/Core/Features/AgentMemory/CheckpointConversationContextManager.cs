using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Logging;

namespace CoreAI.Ai
{
    /// <summary>
    /// The conversation of a role as an append-only log with checkpoints, the way Claude Code keeps a session: every
    /// request sends <c>[summary block] + [messages since the checkpoint]</c>, which only grows at its end, so each
    /// request repeats the bytes of the one before it. When the next request would reach the threshold (a share of the
    /// context window, or the role's message limit), ONE summarizing request turns the conversation so far into a
    /// summary; the summary is written once, never edited, and the next compaction replaces it together with what
    /// followed. The provider's prompt cache therefore breaks exactly once per compaction.
    /// <para>
    /// The window is only the fallback: when the summary cannot be written (the request failed, returned nothing, or
    /// compaction is off), the oldest messages since the checkpoint are dropped in one large step, anchored so the
    /// prompt stays put until the next attempt, with a warning and a note. Those messages stay in the store and the
    /// next successful compaction summarizes them.
    /// </para>
    /// <para>
    /// The checkpoint (summary plus anchor, <see cref="ConversationCheckpoint"/>) lives in the
    /// <see cref="IConversationSummaryStore"/>, so it survives a restart. A rolling summary written by an earlier
    /// version is migrated once, at the fold point it records.
    /// </para>
    /// </summary>
    public sealed class CheckpointConversationContextManager : IAsyncConversationContextManager
    {
        /// <summary>Summary budget when none is configured and the window is unknown.</summary>
        public const int DefaultSummaryTokens = 2048;

        private const int MinSummaryTokens = 256;
        private const int MaxDerivedSummaryTokens = 8192;
        private const double FallbackTargetShare = 0.5d;
        private const double OverflowStepFactor = 0.75d;

        private readonly IConversationSummaryStore _summaryStore;
        private readonly ITokenEstimator _estimator;
        private readonly Func<long> _clock;

        /// <summary>Creates the manager over the store that keeps each role's checkpoint.</summary>
        public CheckpointConversationContextManager(IConversationSummaryStore summaryStore,
            ITokenEstimator tokenEstimator = null, Func<long> clock = null)
        {
            _summaryStore = summaryStore ?? throw new ArgumentNullException(paramName: nameof(summaryStore));
            _estimator = tokenEstimator ?? new HeuristicTokenEstimator();
            _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        /// <inheritdoc />
        /// <remarks>
        /// The synchronous path cannot run the summarizing request: a due compaction takes the fallback. The
        /// orchestrator always uses <see cref="BuildSnapshotAsync"/>.
        /// </remarks>
        public ConversationContextSnapshot BuildSnapshot(string roleId, ChatMessage[] history,
            AgentMemoryPolicy.RoleMemoryConfig roleConfig, ConversationContextBuildArgs buildArgs = null)
        {
            ConversationSummaryTransaction transaction =
                ConversationSummaryTransactions.Open(store: _summaryStore, roleId: roleId);
            ConversationContextSnapshot snapshot = null;
            bool transferred = false;
            try
            {
                Plan plan = PlanRequest(roleId: roleId, history: history, roleConfig: roleConfig,
                    buildArgs: buildArgs, stored: transaction.Summary);
                ConversationSummaryOutput output = plan.WantsSummary
                    ? ConversationSummaryOutput.Failed(error: "the synchronous path cannot write a summary")
                    : null;
                snapshot = Finish(roleId: roleId, plan: plan, output: output, persisted: out string persisted);
                if (persisted != null)
                {
                    snapshot.OwnSummaryLease(lease: transaction);
                    snapshot.CommitSummary = () => transaction.TryCommit(summary: persisted);
                    transferred = true;
                    if (buildArgs?.DeferSummaryPersistence != true) snapshot.Commit();
                }

                return snapshot;
            }
            catch
            {
                snapshot?.Dispose();
                throw;
            }
            finally
            {
                if (!transferred) transaction.Dispose();
            }
        }

        /// <inheritdoc />
        public async Task<ConversationContextSnapshot> BuildSnapshotAsync(string roleId, ChatMessage[] history,
            AgentMemoryPolicy.RoleMemoryConfig roleConfig, ConversationContextBuildArgs buildArgs,
            string orchestrationTraceId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConversationSummaryTransaction transaction =
                await ConversationSummaryTransactions.OpenAsync(store: _summaryStore, roleId: roleId,
                    cancellationToken: cancellationToken);
            ConversationContextSnapshot snapshot = null;
            bool transferred = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                Plan plan = PlanRequest(roleId: roleId, history: history, roleConfig: roleConfig,
                    buildArgs: buildArgs, stored: transaction.Summary);
                ConversationSummaryOutput output = null;
                if (plan.WantsSummary)
                    output = await SummarizeAsync(roleId: roleId, plan: plan, buildArgs: buildArgs,
                        cancellationToken: cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                snapshot = Finish(roleId: roleId, plan: plan, output: output, persisted: out string persisted);
                if (persisted != null)
                {
                    snapshot.OwnSummaryLease(lease: transaction);
                    snapshot.CommitSummaryAsync = token =>
                        transaction.TryCommitAsync(summary: persisted, cancellationToken: token);
                    transferred = true;
                    if (buildArgs?.DeferSummaryPersistence != true)
                        await snapshot.CommitAsync(cancellationToken: cancellationToken);
                }

                return snapshot;
            }
            catch
            {
                snapshot?.Dispose();
                throw;
            }
            finally
            {
                if (!transferred) transaction.Dispose();
            }
        }

        /// <summary>The summary budget in tokens for <paramref name="buildArgs"/>.</summary>
        public static int ResolveSummaryTokens(ConversationContextBuildArgs buildArgs)
        {
            if (buildArgs != null && buildArgs.MaxSummaryTokens > 0) return buildArgs.MaxSummaryTokens;

            int window = buildArgs?.ContextWindowTokens ?? 0;
            if (window <= 0 || window >= CoreAISettings.UnlimitedContextWindowTokens) return DefaultSummaryTokens;

            return Math.Max(val1: MinSummaryTokens, val2: Math.Min(val1: MaxDerivedSummaryTokens, val2: window / 8));
        }

        /// <summary>The threshold ratio of <paramref name="buildArgs"/>, or the default when it is not valid.</summary>
        public static float ResolveTriggerRatio(ConversationContextBuildArgs buildArgs)
        {
            float ratio = buildArgs?.CompactionTriggerRatio ?? 0f;
            if (ratio <= 0f || ratio > 1f || float.IsNaN(f: ratio) || float.IsInfinity(f: ratio))
                return CoreAISettings.DefaultConversationCompactionTriggerRatio;

            return ratio;
        }

        /// <summary>
        /// Room the summarizing request has for messages a fallback window left out of the prompt: what the window
        /// leaves after the prompt, the summary budget and a margin; a few thousand tokens when the window is unknown.
        /// </summary>
        private int ResolveUnsummarizedBudget(Plan plan, ConversationContextBuildArgs buildArgs, bool includeWindow = true)
        {
            int window = buildArgs?.ContextWindowTokens ?? 0;
            if (window <= 0 || window >= CoreAISettings.UnlimitedContextWindowTokens) return UnknownWindowUnsummarizedTokens;

            // WHY: The summarizer has its own output reserve and does not carry the live turn's safety slack.
            ContextBudget source = buildArgs.SourceBudget.GetValueOrDefault();
            long fixedTokens = (long)plan.FixedTokens - source.ReservedForCompletion - source.ReservedSlackTokens;
            int historyTokens = includeWindow ? plan.ConversationTokens :
                _estimator.EstimateText(text: ConversationCompactionPrompts.BuildBlock(summary: plan.Checkpoint?.Summary));
            long used = fixedTokens + historyTokens + ResolveSummaryTokens(buildArgs: buildArgs) +
                        UnsummarizedMarginTokens;
            return (int)Math.Max(val1: 0L, val2: window - used);
        }

        private const int UnknownWindowUnsummarizedTokens = 4000;
        private const int UnsummarizedMarginTokens = 256;

        private sealed class Plan
        {
            public ChatMessage[] History;

            /// <summary>
            /// Where the conversation to compact ends: the history's length, or one less when its last message is the
            /// turn's own payload (a resend of an unanswered message), which the turn sends after the summary.
            /// </summary>
            public int End;

            public ConversationCheckpoint Checkpoint;
            public bool Migrated;
            public ConversationCheckpointPosition Position;
            public ChatMessage[] Prompt;
            public int Pruned;
            public int ConversationTokens;
            public int FixedTokens;
            public int ThresholdTokens;
            public ConversationCompactionReason Reason;
            public bool Compactable;
            public int SubmittedGapRows;
            public bool SummaryIncludesWindow;
            public bool AutoCompaction;
            public bool HasSummarizer;
            public ConversationContextBuildArgs Args;

            /// <summary>
            /// A summary is attempted for a due threshold or message limit when automatic compaction is on, and always
            /// for an explicit request. WHY not on a context overflow: the summarizing request repeats the prefix that
            /// was just refused as too long, so it would be refused too; the overflow drops in steps instead, and the
            /// next compaction (now against the reported window) summarizes what was dropped.
            /// </summary>
            public bool WantsSummary => Compactable && HasSummarizer &&
                                        (Reason == ConversationCompactionReason.Requested ||
                                         (AutoCompaction && (Reason == ConversationCompactionReason.Threshold ||
                                                             Reason == ConversationCompactionReason.MessageCount)));
        }

        private Plan PlanRequest(string roleId, ChatMessage[] history, AgentMemoryPolicy.RoleMemoryConfig roleConfig,
            ConversationContextBuildArgs buildArgs, string stored)
        {
            ChatMessage[] messages = history ?? Array.Empty<ChatMessage>();
            Plan plan = new() { History = messages, Args = buildArgs ?? new ConversationContextBuildArgs() };
            if (ConversationCheckpoint.TryDecode(stored: stored, checkpoint: out ConversationCheckpoint checkpoint))
            {
                plan.Checkpoint = checkpoint;
            }
            else if (!string.IsNullOrWhiteSpace(value: stored))
            {
                // WHY once: an earlier version's rolling summary marks its fold point by content hashes, which resolve
                // at the OLDEST copy of a repeated message and could re-fold; read it once and anchor it properly.
                int foldStart = ConversationBulletSummary.FindFoldStart(existingSummary: stored, history: messages,
                    splitExclusive: messages.Length, probe: out ConversationFoldProbeResult probe);
                if (probe == ConversationFoldProbeResult.NoMatch)
                    Log.Instance.Warn(
                        message: $"[CheckpointConversationContextManager] role '{roleId}': the fold point of the " +
                                 "summary written by an earlier version was not found; it now starts the conversation " +
                                 "and every stored message follows it.",
                        tag: LogTag.Llm);
                // WHY cut once here: an earlier version could store an unbounded rolling summary and bound only each
                // request's copy; a checkpoint's summary is sent as stored, so it gets the summary budget now. The end is
                // kept because a rolling summary appended its newest facts there.
                plan.Checkpoint = ConversationCheckpoint.Capture(
                    summary: KeepEndWithinTokens(text: ConversationFoldMarker.Strip(summary: stored),
                        maxTokens: ResolveSummaryTokens(buildArgs: plan.Args)),
                    history: messages, anchorMessages: foldStart, unsummarizedMessages: 0,
                    createdAtUnixSeconds: _clock());
                plan.Migrated = true;
            }

            plan.Position = ConversationCheckpointAnchor.Resolve(checkpoint: plan.Checkpoint, history: messages);
            if (plan.Position.Match == ConversationAnchorMatch.NotFound &&
                TruncationMarker.IsFirstTime(key: "checkpoint-anchor|" + roleId + "|" + plan.Checkpoint?.AnchorMessages))
                Log.Instance.Warn(
                    message: $"[CheckpointConversationContextManager] role '{roleId}': the checkpoint's anchor is not in " +
                             "the stored history (it was replaced under the summary); every stored message is sent " +
                             "after the summary.",
                    tag: LogTag.Llm);

            plan.End = plan.Args.HistoryEndsWithLivePayload && messages.Length > 0 &&
                       string.Equals(a: messages[messages.Length - 1].Role, b: "user",
                           comparisonType: StringComparison.Ordinal)
                ? messages.Length - 1
                : messages.Length;
            ProjectPrompt(plan: plan, windowStart: plan.Position.WindowStart);
            plan.FixedTokens = Math.Max(val1: 0, val2: plan.Args.FixedPromptTokens);
            int window = plan.Args.ContextWindowTokens;
            bool knownWindow = window > 0 && window < CoreAISettings.UnlimitedContextWindowTokens;
            plan.ThresholdTokens = knownWindow ? (int)(window * (double)ResolveTriggerRatio(buildArgs: plan.Args)) : 0;
            plan.Compactable = plan.End > plan.Position.CoveredEnd;
            plan.AutoCompaction = plan.Args.AutoCompaction;
            plan.HasSummarizer = plan.Args.Summarizer != null;

            int sinceCount = plan.End - plan.Position.WindowStart;
            if (plan.Args.ForceCompaction)
                plan.Reason = ConversationCompactionReason.Requested;
            else if (plan.Args.ContextRetryLevel > 0)
                plan.Reason = ConversationCompactionReason.ContextOverflow;
            else if (plan.ThresholdTokens > 0 && plan.FixedTokens + plan.ConversationTokens >= plan.ThresholdTokens &&
                     sinceCount > 0 && PaysForItself(roleId: roleId, plan: plan))
                plan.Reason = ConversationCompactionReason.Threshold;
            else if (plan.Args.MaxMessagesBeforeCompaction > 0 && sinceCount > plan.Args.MaxMessagesBeforeCompaction)
                plan.Reason = ConversationCompactionReason.MessageCount;
            else
                plan.Reason = ConversationCompactionReason.None;

            return plan;
        }

        /// <summary>
        /// Whether a threshold compaction would bring the request back under the threshold. When the window leaves the
        /// conversation less room than its current summary takes (the fixed part alone is near the threshold), every
        /// compaction would end over it again and the next turn would compact once more; compactions are then spaced
        /// by the summary budget instead, so each summarizing request covers at least that much new conversation.
        /// </summary>
        private bool PaysForItself(string roleId, Plan plan)
        {
            // WHY the first one always: turning the whole history into a summary shrinks it whatever the room is.
            if (plan.Checkpoint == null || string.IsNullOrEmpty(value: plan.Checkpoint.Summary)) return true;

            int summaryTokens = _estimator.EstimateText(
                text: ConversationCompactionPrompts.BuildBlock(summary: plan.Checkpoint?.Summary));
            int room = plan.ThresholdTokens - plan.FixedTokens;
            if (room > summaryTokens) return true;

            int sinceTokens = plan.ConversationTokens - summaryTokens;
            bool due = sinceTokens >= ResolveSummaryTokens(buildArgs: plan.Args);
            if (!due && TruncationMarker.IsFirstTime(key: "compaction-room|" + roleId))
                Log.Instance.Warn(
                    message: $"[CheckpointConversationContextManager] role '{roleId}': the context window leaves the " +
                             $"conversation ~{Math.Max(val1: 0, val2: room)} tokens (threshold {plan.ThresholdTokens}, " +
                             $"fixed part {plan.FixedTokens}), less than its summary takes; compactions now wait for " +
                             $"{ResolveSummaryTokens(buildArgs: plan.Args)} tokens of new conversation instead of running " +
                             "every turn. A larger window (or a smaller system prompt, tool set or output reserve) fixes it.",
                    tag: LogTag.Llm);
            return due;
        }

        private void ProjectPrompt(Plan plan, int windowStart)
        {
            List<ChatMessage> prompt = new(capacity: Math.Max(val1: 0, val2: plan.History.Length - windowStart));
            int pruned = 0;
            bool hasPrevious = false;
            ChatMessage previous = default;
            for (int i = windowStart; i < plan.End; i++)
            {
                ChatMessage message = plan.History[i];
                if (plan.Args.EnableContextPruning && hasPrevious &&
                    ConversationHistoryPruner.IsExactConsecutiveDuplicate(left: previous, right: message))
                {
                    pruned++;
                    continue;
                }

                prompt.Add(item: message);
                previous = message;
                hasPrevious = true;
            }

            // WHY: The raw resend stays last in the snapshot so the caller can replace it with the live payload.
            if (plan.End < plan.History.Length && windowStart <= plan.End)
                prompt.Add(item: plan.History[plan.End]);
            plan.Prompt = prompt.ToArray();
            plan.Pruned = pruned;
            plan.ConversationTokens = EstimateConversation(summary: plan.Checkpoint?.Summary, prompt: plan.Prompt);
        }

        private int EstimateConversation(string summary, IReadOnlyList<ChatMessage> prompt)
        {
            long total = _estimator.EstimateText(text: ConversationCompactionPrompts.BuildBlock(summary: summary));
            for (int i = 0; i < prompt.Count; i++)
                total += _estimator.EstimateText(text: ToolResultPromptProjection.ForPrompt(role: prompt[index: i].Role,
                    content: prompt[index: i].Content ?? ""));

            return (int)Math.Min(val1: int.MaxValue, val2: total);
        }

        private async Task<ConversationSummaryOutput> SummarizeAsync(string roleId, Plan plan,
            ConversationContextBuildArgs buildArgs, CancellationToken cancellationToken)
        {
            List<ChatMessage> unsummarized = new();
            int gapEnd = Math.Min(val1: plan.Position.WindowStart, val2: plan.End);
            int budget = ResolveUnsummarizedBudget(plan: plan, buildArgs: buildArgs);
            long gapChars = 0;
            for (int i = plan.Position.CoveredEnd; i < gapEnd; i++)
                gapChars += ConversationCompactionPrompts.FormatFallbackLine(message: plan.History[i]).Length + 1;
            bool gapOnly = gapChars > (long)budget * 4;
            long remainingChars = (long)(gapOnly
                ? ResolveUnsummarizedBudget(plan: plan, buildArgs: buildArgs, includeWindow: false)
                : budget) * 4;
            for (int i = plan.Position.CoveredEnd; i < gapEnd; i++)
            {
                ChatMessage message = plan.History[i];
                int chars = ConversationCompactionPrompts.FormatFallbackLine(message: message).Length + 1;
                if (remainingChars < chars && unsummarized.Count > 0) break;
                unsummarized.Add(item: message);
                remainingChars -= chars;
            }

            plan.SubmittedGapRows = unsummarized.Count;
            plan.SummaryIncludesWindow = !gapOnly;
            ChatMessage[] prompt = Array.Empty<ChatMessage>();
            if (!gapOnly)
            {
                int first = Math.Min(val1: plan.Position.WindowStart, val2: plan.End);
                prompt = new ChatMessage[plan.End - first];
                Array.Copy(sourceArray: plan.History, sourceIndex: first, destinationArray: prompt,
                    destinationIndex: 0, length: prompt.Length);
            }

            ConversationSummaryInput input = new()
            {
                PriorSummary = plan.Checkpoint?.Summary ?? "",
                PromptMessages = prompt,
                UnsummarizedMessages = unsummarized,
                Instruction = buildArgs?.CompactionInstruction ?? "",
                Reason = plan.Reason,
                MaxSummaryTokens = ResolveSummaryTokens(buildArgs: buildArgs),
                UnsummarizedBudgetTokens = budget
            };
            try
            {
                ConversationSummaryOutput output = await buildArgs.Summarizer(input: input,
                    cancellationToken: cancellationToken);
                if (output == null) return ConversationSummaryOutput.Failed(error: "the summarizer returned nothing");

                if (output.Ok && string.IsNullOrWhiteSpace(value: output.Summary))
                {
                    output.Ok = false;
                    output.Error = "the summary was empty";
                }

                return output;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Instance.Warn(
                    message: $"[CheckpointConversationContextManager] role '{roleId}': the summarizing request threw " +
                             $"{ex.GetType().Name}: {ex.Message}",
                    tag: LogTag.Llm);
                return ConversationSummaryOutput.Failed(error: ex.Message);
            }
        }

        private ConversationContextSnapshot Finish(string roleId, Plan plan, ConversationSummaryOutput output,
            out string persisted)
        {
            persisted = null;
            ConversationCheckpoint checkpoint = plan.Checkpoint;
            ConversationContextSnapshot snapshot = new()
            {
                AnchorMatch = plan.Position.Match,
                CompactionReason = plan.Reason,
                TokensBeforeCompaction = plan.ConversationTokens
            };
            if (plan.Migrated)
                snapshot.Notes.Add(item: "The rolling summary of an earlier version became the conversation's checkpoint.");
            if (plan.Position.Match == ConversationAnchorMatch.NotFound)
                snapshot.Notes.Add(item: "The checkpoint's anchor was not found in the stored history; every stored " +
                                         "message is sent after the summary.");

            if (plan.Reason != ConversationCompactionReason.None && !plan.Compactable)
            {
                snapshot.CompactionOutcome = plan.Reason == ConversationCompactionReason.Requested
                    ? ConversationCompactionOutcome.NothingToCompact
                    : ConversationCompactionOutcome.None;
            }
            else if (plan.Reason != ConversationCompactionReason.None && output != null && output.Ok)
            {
                int gapEnd = Math.Min(val1: plan.Position.WindowStart, val2: plan.End);
                int gapRemaining = Math.Max(val1: 0,
                    val2: gapEnd - plan.Position.CoveredEnd - plan.SubmittedGapRows);
                int anchor = plan.SummaryIncludesWindow ? plan.End : plan.Position.WindowStart;
                int covered = plan.SummaryIncludesWindow ? plan.End - plan.Position.CoveredEnd : plan.SubmittedGapRows;
                string summary = BuildSummaryText(plan: plan, written: output.Summary,
                    droppedTokens: out int droppedTokens,
                    coveredEnd: plan.Position.CoveredEnd + covered);
                checkpoint = ConversationCheckpoint.Capture(summary: summary, history: plan.History,
                    anchorMessages: anchor, unsummarizedMessages: gapRemaining, createdAtUnixSeconds: _clock());
                ProjectPromptFrom(plan: plan, checkpoint: checkpoint, windowStart: anchor);
                snapshot.CompactionOutcome = ConversationCompactionOutcome.Compacted;
                snapshot.CompactedMessageCount = covered;
                snapshot.SummaryTokensDropped = droppedTokens;
                snapshot.SummaryInputTokens = output.InputTokens;
                snapshot.SummaryCachedInputTokens = output.CachedInputTokens;
                snapshot.SummaryOutputTokens = output.OutputTokens;
                persisted = checkpoint.Encode();
            }
            else if (plan.Reason != ConversationCompactionReason.None)
            {
                string error = output?.Error ?? (plan.Reason == ConversationCompactionReason.ContextOverflow
                    ? "the provider refused the request as too long"
                    : !plan.AutoCompaction
                        ? "automatic compaction is off"
                        : "no summarizer is available");
                snapshot.CompactionError = error;
                bool drop = plan.Reason != ConversationCompactionReason.Requested &&
                            (plan.Args.Fallback == ConversationCompactionFallback.DropOldest ||
                             plan.Reason == ConversationCompactionReason.ContextOverflow);
                int dropped = drop ? CountFallbackDrop(plan: plan) : 0;
                if (dropped > 0)
                {
                    int windowStart = plan.Position.WindowStart + dropped;
                    int unsummarized = windowStart - plan.Position.CoveredEnd;
                    checkpoint = ConversationCheckpoint.Capture(summary: plan.Checkpoint?.Summary ?? "",
                        history: plan.History, anchorMessages: windowStart, unsummarizedMessages: unsummarized,
                        createdAtUnixSeconds: _clock(), lastCompactionError: error);
                    ProjectPromptFrom(plan: plan, checkpoint: checkpoint, windowStart: windowStart);
                    snapshot.CompactionOutcome = ConversationCompactionOutcome.FallbackWindow;
                    snapshot.FallbackDroppedMessageCount = dropped;
                    persisted = checkpoint.Encode();
                    string line = $"History fallback window: could not compact ({error}); dropped the oldest {dropped} " +
                                  $"message(s) from the prompt in one step ({unsummarized} wait for the next compaction).";
                    snapshot.Notes.Add(item: line);
                    Log.Instance.Warn(
                        message: $"[CheckpointConversationContextManager] role '{roleId}' reason={plan.Reason}: {line}",
                        tag: LogTag.Llm);
                }
                else
                {
                    snapshot.CompactionOutcome = ConversationCompactionOutcome.NotCompacted;
                    string line = $"Could not compact ({error}); the history since the checkpoint is sent whole.";
                    snapshot.Notes.Add(item: line);
                    if (TruncationMarker.IsFirstTime(key: "compaction-not-done|" + roleId + "|" + error))
                        Log.Instance.Warn(
                            message: $"[CheckpointConversationContextManager] role '{roleId}' reason={plan.Reason}: {line}",
                            tag: LogTag.Llm);
                    else
                        Log.Instance.Info(
                            message: $"[CheckpointConversationContextManager] role '{roleId}' reason={plan.Reason}: {line}",
                            tag: LogTag.Llm);
                }
            }

            if (persisted == null && plan.Migrated) persisted = checkpoint.Encode();

            ConversationCheckpointPosition committedPosition = ConversationCheckpointAnchor.Resolve(
                checkpoint: checkpoint, history: plan.History);
            int unsummarizedNow = committedPosition.WindowStart - committedPosition.CoveredEnd;
            if (committedPosition.CoveredEnd > 0)
            {
                long sequence = plan.History[committedPosition.CoveredEnd - 1].Sequence;
                if (sequence != 0) snapshot.HistoryCoveredThrough = sequence;
            }

            if (unsummarizedNow > 0 && snapshot.CompactionOutcome != ConversationCompactionOutcome.FallbackWindow)
                snapshot.Notes.Add(item: $"History fallback window active: {unsummarizedNow} message(s) are out of the " +
                                         "prompt until the next compaction summarizes them" +
                                         (string.IsNullOrWhiteSpace(value: checkpoint?.LastCompactionError)
                                             ? "."
                                             : $" (the last attempt failed: {checkpoint.LastCompactionError})."));

            snapshot.Summary = checkpoint?.Summary ?? "";
            snapshot.RecentMessages = plan.Prompt;
            snapshot.WasCompacted = !string.IsNullOrWhiteSpace(value: snapshot.Summary);
            snapshot.PrunedMessageCount = plan.Pruned;
            snapshot.UnsummarizedMessageCount = unsummarizedNow;
            snapshot.ConversationTokens = plan.ConversationTokens;
            return snapshot;
        }

        private void ProjectPromptFrom(Plan plan, ConversationCheckpoint checkpoint, int windowStart)
        {
            ConversationCheckpoint previous = plan.Checkpoint;
            plan.Checkpoint = checkpoint;
            ProjectPrompt(plan: plan, windowStart: windowStart);
            plan.Checkpoint = previous;
        }

        /// <summary>
        /// Messages to drop from the start of the window, in one step, the newest message always staying. At the
        /// threshold the conversation falls to half of the room the threshold leaves it after the fixed part (or half
        /// the message limit), so the window then stays put for a while; when the fixed part leaves no room only the
        /// newest message stays. After a context overflow the request is fitted under the threshold of the window the
        /// refusal taught (the orchestrator bounds it), or, when the fixed part alone exceeds that, the conversation
        /// loses a quarter per pass.
        /// </summary>
        private int CountFallbackDrop(Plan plan)
        {
            int start = plan.Position.WindowStart;
            int available = plan.End - start;
            if (available <= 1) return 0;

            int summaryTokens = _estimator.EstimateText(
                text: ConversationCompactionPrompts.BuildBlock(summary: plan.Checkpoint?.Summary));
            long conversation = summaryTokens;
            List<int> tokens = new(capacity: available);
            for (int i = start; i < plan.End; i++)
            {
                int estimate = _estimator.EstimateText(text: ToolResultPromptProjection.ForPrompt(
                    role: plan.History[i].Role, content: plan.History[i].Content ?? ""));
                tokens.Add(item: estimate);
                conversation += estimate;
            }

            long targetConversation;
            int targetCount = available;
            if (plan.Reason == ConversationCompactionReason.ContextOverflow)
            {
                long fit = plan.ThresholdTokens > 0 ? plan.ThresholdTokens - (long)plan.FixedTokens : 0L;
                targetConversation = fit > 0
                    ? fit
                    : (long)(conversation * Math.Pow(x: OverflowStepFactor, y: Math.Max(val1: 1,
                        val2: plan.Args.ContextRetryLevel)));
            }
            else
            {
                // WHY half of the ROOM, not of the whole threshold: the fixed part (system prompt, tools, reserve)
                // often takes more than half of it, and "half the threshold" then dropped the whole conversation.
                long room = plan.ThresholdTokens > 0 ? plan.ThresholdTokens - (long)plan.FixedTokens : 0L;
                targetConversation = plan.ThresholdTokens <= 0
                    ? long.MaxValue
                    : (long)(Math.Max(val1: 0L, val2: room) * FallbackTargetShare);
                if (plan.Args.MaxMessagesBeforeCompaction > 0)
                    targetCount = Math.Max(val1: 1,
                        val2: (int)(plan.Args.MaxMessagesBeforeCompaction * FallbackTargetShare));
            }

            int dropped = 0;
            while (dropped < available - 1 && (conversation > targetConversation || available - dropped > targetCount))
            {
                conversation -= tokens[index: dropped];
                dropped++;
            }

            return dropped;
        }

        /// <summary>
        /// The text the checkpoint keeps: the model's summary cut once to the budget, then the last user request
        /// verbatim (the harness adds it, so a paraphrase can never replace it).
        /// </summary>
        private string BuildSummaryText(Plan plan, string written, out int droppedTokens, int coveredEnd)
        {
            droppedTokens = 0;
            string summary = (written ?? "").Trim();
            int budget = ResolveSummaryTokens(buildArgs: plan.Args);
            int estimate = _estimator.EstimateText(text: summary);
            if (budget > 0 && estimate > budget)
            {
                summary = ClipToTokens(text: summary, maxTokens: budget);
                droppedTokens = Math.Max(val1: 1, val2: estimate - _estimator.EstimateText(text: summary));
            }

            string lastRequest = FindLastUserRequest(plan: plan, coveredEnd: coveredEnd);
            if (lastRequest.Length == 0) return summary;

            return summary + "\n\n" + ConversationCompactionPrompts.LastRequestHeading + "\n" +
                   TruncationMarker.ClipPrefix(text: lastRequest,
                       maxChars: ConversationCompactionPrompts.LastRequestMaxChars, droppedChars: out _);
        }

        private static string FindLastUserRequest(Plan plan, int coveredEnd)
        {
            for (int i = coveredEnd - 1; i >= plan.Position.CoveredEnd && i >= 0; i--)
                if (string.Equals(a: plan.History[i].Role, b: "user", comparisonType: StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(value: plan.History[i].Content))
                    return plan.History[i].Content.Trim();

            return "";
        }

        private string KeepEndWithinTokens(string text, int maxTokens)
        {
            string trimmed = (text ?? "").Trim();
            if (maxTokens <= 0 || _estimator.EstimateText(text: trimmed) <= maxTokens) return trimmed;

            // WHY: the whole result is measured - the cut line itself is about eleven tokens, more than a fixed
            // reserve, so a summary cut to its budget used to be stored a few tokens over it (TODO 5153).
            int low = 0;
            int high = trimmed.Length;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (_estimator.EstimateText(text: KeptEnd(text: trimmed, keep: middle)) <= maxTokens)
                    low = middle;
                else
                    high = middle - 1;
            }

            string kept = KeptEnd(text: trimmed, keep: low);
            if (low > 0 || _estimator.EstimateText(text: kept) <= maxTokens) return kept;

            // WHY: a budget smaller than the cut line itself (one token is valid) keeps only the end that fits, without
            // the line, rather than a line that alone overruns it.
            low = 0;
            high = trimmed.Length;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (_estimator.EstimateText(text: trimmed.Substring(startIndex: trimmed.Length - middle)) <= maxTokens)
                    low = middle;
                else
                    high = middle - 1;
            }

            if (low > 0 && low < trimmed.Length && char.IsLowSurrogate(c: trimmed[index: trimmed.Length - low])) low--;
            return trimmed.Substring(startIndex: trimmed.Length - low).TrimStart();
        }

        private static string KeptEnd(string text, int keep)
        {
            if (keep > 0 && keep < text.Length && char.IsLowSurrogate(c: text[index: text.Length - keep])) keep--;

            int dropped = text.Length - keep;
            return "…[+" + dropped + " chars of the earlier summary cut]\n" +
                   text.Substring(startIndex: text.Length - keep).TrimStart();
        }

        private string ClipToTokens(string text, int maxTokens)
        {
            int low = 0;
            int high = text.Length;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (_estimator.EstimateText(text: text.Substring(startIndex: 0, length: middle)) <= maxTokens - 8)
                    low = middle;
                else
                    high = middle - 1;
            }

            return TruncationMarker.ClipPrefix(text: text, maxChars: Math.Max(val1: 1, val2: low), droppedChars: out _);
        }
    }
}
