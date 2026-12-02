using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Authority;
using CoreAI.Logging;

namespace CoreAI.Ai
{
    public sealed partial class AiOrchestrator
    {
        private readonly HashSet<string> _compactingConversations = new(comparer: StringComparer.Ordinal);

        /// <summary>A compaction asked for outside a turn (<c>/compact</c>, the runtime API) and what it did.</summary>
        private sealed class CompactionDirective
        {
            public string Instruction = "";
            public string RoutingProfileId = "";
            public ConversationContextSnapshot Snapshot;
        }

        /// <summary>
        /// Compacts a role's conversation now: one summarizing request through the session's own route (or the
        /// request's / the settings' routing profile) turns the history since the last checkpoint into a frozen
        /// summary, with <see cref="ConversationCompactionRequest.Instruction"/> as an extra wish. Works whether
        /// automatic compaction is on or off. A second request for the same conversation while one runs returns
        /// <see cref="ConversationCompactionOutcome.Busy"/>.
        /// </summary>
        public async Task<ConversationCompactionResult> CompactConversationAsync(ConversationCompactionRequest request,
            CancellationToken cancellationToken = default)
        {
            AiTaskRequest task = new()
            {
                RoleId = string.IsNullOrWhiteSpace(value: request?.RoleId) ? BuiltInAgentRoleIds.Agent : request.RoleId,
                Hint = "",
                SourceTag = request?.SourceTag ?? "Chat",
                ActorContext = request?.ActorContext,
                RoutingProfileId = "",
                TraceId = string.IsNullOrWhiteSpace(value: request?.TraceId)
                    ? Guid.NewGuid().ToString(format: "N") + ":compact-request"
                    : request.TraceId
            };
            ActorContext actorContext =
                AgentMemoryScopeKey.CaptureKnownActorScope(actor: ResolveActorContext(task: task),
                    provider: _scopeProvider, roleId: ResolveRoleId(task: task));
            task.ActorContext = actorContext;
            using IDisposable memoryScope = AgentMemoryScopeExecutionContext.Push(actorContext: actorContext);
            string key = (actorContext.SessionId ?? "") + "|" + (actorContext.ActorId ?? "") + "|" +
                         ResolveRoleId(task: task);
            lock (_compactingConversations)
            {
                if (!_compactingConversations.Add(item: key))
                    return new ConversationCompactionResult
                    {
                        Outcome = ConversationCompactionOutcome.Busy,
                        Reason = ConversationCompactionReason.Requested
                    };
            }

            try
            {
                CompactionDirective directive = new()
                {
                    Instruction = request?.Instruction ?? "",
                    RoutingProfileId = request?.RoutingProfileId ?? ""
                };
                await BuildRequestAsync(task: task, contextRetryPass: 0, overflowEvidence: default,
                    cancellationToken: cancellationToken, compaction: directive);
                if (directive.Snapshot == null)
                    return new ConversationCompactionResult
                    {
                        Outcome = ConversationCompactionOutcome.NoHistory,
                        Reason = ConversationCompactionReason.Requested
                    };

                ConversationCompactionResult result = directive.Snapshot.ToCompactionResult();
                Log.Instance.Info(
                    message: $"[AiOrchestrator] role='{ResolveRoleId(task: task)}' /compact: {result.Describe()}",
                    tag: LogTag.Llm);
                return result;
            }
            finally
            {
                lock (_compactingConversations)
                {
                    _compactingConversations.Remove(item: key);
                }
            }
        }

        /// <summary>
        /// The summarizer of one request: it sends the conversation's own prefix (the same tools, system prompt,
        /// summary block and messages a turn sends, through the same projection) and ends with the compaction
        /// instruction, with tool calls switched off but the tool definitions kept, so the provider can serve
        /// everything before the instruction from its prompt cache.
        /// </summary>
        private ConversationSummarizer BuildSummarizer(string roleId, string traceId, string actorId, string system,
            IReadOnlyList<ILlmTool> tools, IReadOnlyList<string> requestToolNames, AiTaskRequest task,
            AgentMemoryPolicy.RoleMemoryConfig roleConfig, int contextWindowTokens, string routingProfileId)
        {
            return async (input, cancellationToken) =>
            {
                string routing = !string.IsNullOrWhiteSpace(value: routingProfileId)
                    ? routingProfileId.Trim()
                    : !string.IsNullOrWhiteSpace(value: _settings.ConversationCompactionRoutingProfileId)
                        ? _settings.ConversationCompactionRoutingProfileId.Trim()
                        : ResolveRoutingProfileId(task: task, roleId: roleId);
                LlmCompletionRequest request = new()
                {
                    ActorId = actorId ?? "",
                    AgentRoleId = roleId,
                    RoutingProfileId = routing,
                    SystemPrompt = system,
                    UserPayload = ConversationCompactionPrompts.BuildInstruction(input: input),
                    ChatHistory = ProjectConversation(summary: input.PriorSummary, recent: input.PromptMessages),
                    TraceId = (traceId ?? "t") + ":compact",
                    Tools = tools,
                    RequestToolNames = requestToolNames ?? Array.Empty<string>(),
                    ForcedToolMode = LlmToolChoiceMode.None,
                    KeepToolDefinitions = true,
                    SubAgentTokenBudget = task.SubAgentTokenBudget,
                    MaxOutputTokens = input.MaxSummaryTokens > 0 ? input.MaxSummaryTokens : (int?)null,
                    ContextWindowTokens = contextWindowTokens,
                    RequestJournal = RequestJournal,
                    AgentMember = ToolJobOwnerOf(task: task),
                    Reasoning = ResolveReasoning(perCall: task.Reasoning, perAgent: roleConfig.Reasoning),
                    Sampling = ResolveSampling(perCall: task.Sampling, perAgent: roleConfig.Sampling),
                    TemperatureOverride = task.Temperature ?? roleConfig.Temperature,
                    TemperatureIsFallback = !task.Temperature.HasValue && !roleConfig.Temperature.HasValue,
                    SendTemperature = task.Temperature.HasValue || roleConfig.Temperature.HasValue ||
                                      _settings.OverrideTemperature,
                    Temperature = task.Temperature ?? roleConfig.Temperature ?? _settings.Temperature
                };
                // WHY the turn's own completion path: streaming or not, as the settings say, so the summarizing request
                // goes through the same client chain (routing, timeouts, journal) as the requests it summarizes.
                LlmCompletionResult result = await CompleteForTaskAsync(req: request,
                    cancellationToken: cancellationToken);
                if (result == null || !result.Ok)
                    return ConversationSummaryOutput.Failed(error: result?.Error ?? "the summarizing request failed");

                // WHY split here as everywhere: a summary is history from now on, and reasoning never goes back.
                string summary = LlmReasoningText.Split(content: result.Content, reasoning: out _);
                return new ConversationSummaryOutput
                {
                    Ok = !string.IsNullOrWhiteSpace(value: summary),
                    Summary = summary,
                    Error = string.IsNullOrWhiteSpace(value: summary) ? "the summary was empty" : "",
                    InputTokens = result.LastRoundtripPromptTokens ?? result.PromptTokens ?? 0,
                    CachedInputTokens = result.CacheReadTokens,
                    OutputTokens = result.CompletionTokens ?? 0
                };
            };
        }
    }
}
