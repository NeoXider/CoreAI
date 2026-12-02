using System;
using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Infrastructure.Prompts;
using CoreAI.Session;

namespace CoreAI.Diagnostics
{
    /// <summary>
    /// Read-only diagnostics API for inspecting the prompt, tools, memory, history, summary, and budget of an agent role.
    /// </summary>
    public sealed class AgentSessionInspector
    {
        private readonly AiPromptComposer _promptComposer;
        private readonly IAgentSystemPromptProvider _systemPrompts;
        private readonly IAgentMemoryStore _memoryStore;
        private readonly IConversationSummaryStore _summaryStore;
        private readonly AgentMemoryPolicy _memoryPolicy;
        private readonly ICoreAISettings _settings;
        private readonly IContextBudgetPolicy _contextBudgetPolicy;
        private readonly ITokenEstimator _tokenEstimator;

        public AgentSessionInspector(
            AiPromptComposer promptComposer,
            IAgentSystemPromptProvider systemPrompts,
            IAgentMemoryStore memoryStore,
            IConversationSummaryStore summaryStore,
            AgentMemoryPolicy memoryPolicy,
            ICoreAISettings settings,
            IContextBudgetPolicy contextBudgetPolicy = null,
            ITokenEstimator tokenEstimator = null)
        {
            _promptComposer = promptComposer ?? throw new ArgumentNullException(paramName: nameof(promptComposer));
            _systemPrompts = systemPrompts;
            _memoryStore = memoryStore;
            _summaryStore = summaryStore;
            _memoryPolicy = memoryPolicy ?? throw new ArgumentNullException(paramName: nameof(memoryPolicy));
            _settings = settings ?? throw new ArgumentNullException(paramName: nameof(settings));
            _contextBudgetPolicy = contextBudgetPolicy ?? new DefaultContextBudgetPolicy();
            _tokenEstimator = tokenEstimator ?? new HeuristicTokenEstimator();
        }

        /// <summary>
        /// The request journal the orchestrator records into; null leaves the snapshot's requests, totals, the
        /// request as sent and the sub-agents' request data empty. Read at every inspection.
        /// </summary>
        public AgentRequestJournal RequestJournal { get; set; }

        /// <summary>Background tool jobs to list with their owners; null lists none. Read at every inspection.</summary>
        public ToolJobRegistry ToolJobs { get; set; }

        /// <summary>Orchestrator-mode sessions whose team members are listed; null lists only journal members.</summary>
        public OrchestratorSessionRegistry OrchestratorSessions { get; set; }

        /// <summary>Per-part context reports (<see cref="AgentSessionSnapshot.ContextReport"/>); null leaves it empty.</summary>
        public IAgentContextReportSource ContextReports { get; set; }

        /// <summary>
        /// Returns the currently known role ids from the active policy.
        /// </summary>
        public IReadOnlyList<string> GetKnownRoleIds()
        {
            List<string> roleIds = new();
            IReadOnlyList<string> policyRoles = _memoryPolicy.GetKnownRoleIds();
            for (int i = 0; i < policyRoles.Count; i++) AddUnique(values: roleIds, value: policyRoles[index: i]);

            if (_systemPrompts is IAgentRoleIdProvider roleIdProvider)
            {
                IReadOnlyList<string> promptRoles = roleIdProvider.GetKnownRoleIds();
                if (promptRoles != null)
                    for (int i = 0; i < promptRoles.Count; i++)
                        AddUnique(values: roleIds, value: promptRoles[index: i]);
            }

            for (int i = 0; i < BuiltInAgentRoleIds.AllBuiltInRoles.Count; i++)
                AddUnique(values: roleIds, value: BuiltInAgentRoleIds.AllBuiltInRoles[index: i]);

            roleIds.Sort(comparer: StringComparer.Ordinal);
            return roleIds;
        }

        /// <summary>
        /// Inspects a role using a neutral diagnostics request with no live user hint.
        /// </summary>
        public AgentSessionSnapshot Inspect(string roleId)
        {
            return Inspect(roleId: roleId, request: null);
        }

        /// <summary>
        /// Inspects a role using optional request fields for request-scoped prompt sections and tool filters.
        /// The inspection is read-only and does not call the conversation context manager, because some managers
        /// persist new summaries while building a request.
        /// </summary>
        public AgentSessionSnapshot Inspect(string roleId, AiTaskRequest request)
        {
            string resolvedRoleId = string.IsNullOrWhiteSpace(value: roleId)
                ? BuiltInAgentRoleIds.Agent
                : roleId.Trim();
            AiTaskRequest inspectRequest = CloneRequestForRole(request: request, roleId: resolvedRoleId);

            AgentMemoryPolicy.RoleMemoryConfig roleConfig = AiTaskRequestScopeRules.ApplyHistoryMode(
                roleConfig: _memoryPolicy.GetRoleConfig(roleId: resolvedRoleId), task: inspectRequest);
            string traceId = "agent-session-inspector";
            // WHY: AiOrchestrator builds the base prompt with the request-scoped SystemPrompt override
            // (AiOrchestrator.BuildRequestAsync), so resolving the role prompt alone would report a prompt
            // that no real call ever sends.
            string resolvedSystem = _promptComposer.GetSystemPrompt(roleId: resolvedRoleId,
                overrideBasePrompt: inspectRequest.SystemPrompt);
            string runtimeContext =
                _promptComposer.BuildRuntimeContext(request: inspectRequest, roleId: resolvedRoleId, traceId: traceId);
            string systemWithRuntime = string.IsNullOrWhiteSpace(value: runtimeContext)
                ? resolvedSystem
                : resolvedSystem.TrimEnd() + "\n\n" + runtimeContext.Trim();
            string systemPrefix = resolvedSystem;

            string memoryText = "";
            string systemWithMemory = systemPrefix;
            AgentMemoryPromptParts memoryParts = default;
            if (_memoryPolicy.IsMemoryEnabled(roleId: resolvedRoleId) &&
                AiTaskRequestScopeRules.AllowsDurableMemory(task: inspectRequest) &&
                _memoryStore != null &&
                _memoryStore.TryLoad(roleId: resolvedRoleId, state: out AgentMemoryState state) &&
                !string.IsNullOrWhiteSpace(value: state?.Memory))
            {
                memoryText = state.Memory.Trim();
                memoryParts = AgentMemoryPromptPlacement.Build(state: state);
                systemWithMemory = AppendTailBudgetSection(system: systemPrefix, tailBlock: memoryParts.PrefixBlock);
            }

            IReadOnlyList<ILlmTool> tools = AiTaskRequestScopeRules.MergeRequestTools(
                roleTools: _memoryPolicy.GetToolsForRole(roleId: resolvedRoleId),
                requestTools: _memoryPolicy.ApplyToolMode(roleId: resolvedRoleId, tools: inspectRequest.RequestTools));
            tools = FilterToolsForRequest(tools: tools, task: inspectRequest);
            string systemWithTools = AiToolContractPromptFormatter.AppendToolContract(
                system: systemWithMemory,
                tools: tools,
                task: inspectRequest,
                settings: _settings);

            string storedSummary = _summaryStore?.LoadSummary(roleId: resolvedRoleId) ?? "";
            string conversationSummary = ConversationCheckpoint.StripMarker(stored: storedSummary);
            string summaryTailBlock = "";
            string finalSystemEstimate = systemWithTools;
            if (roleConfig.WithChatHistory && !string.IsNullOrWhiteSpace(value: conversationSummary))
                summaryTailBlock = ConversationSummaryPromptProjection.BuildBlock(summary: conversationSummary);

            string userPayload = BuildUserPayloadEstimate(request: inspectRequest);
            string tailBudgetSections = JoinTailSections(
                summaryTailBlock,
                memoryParts.TailBlock,
                runtimeContext);
            string systemForBudget = AppendTailBudgetSection(system: systemWithTools, tailBlock: tailBudgetSections);
            ContextBudget budget = ComputeBudget(roleConfig: roleConfig, system: systemForBudget,
                userPayload: userPayload, tools: tools, request: inspectRequest);

            ChatMessage[] storedHistory = _memoryStore?.GetChatHistory(roleId: resolvedRoleId, maxMessages: 0) ??
                                          Array.Empty<ChatMessage>();
            ChatMessage[] requestHistoryEstimate = EstimateRequestHistory(roleConfig: roleConfig,
                storedHistory: storedHistory, storedSummary: storedSummary);

            AgentSessionSnapshot snapshot = new()
            {
                SnapshotSource = "live container",
                RoleId = resolvedRoleId,
                RoleIsExplicitlyConfigured = _memoryPolicy.HasRole(roleId: resolvedRoleId),
                UniversalSystemPromptPrefix = _memoryPolicy.IsUniversalPrefixOverridden(roleId: resolvedRoleId)
                    ? ""
                    : _settings.UniversalSystemPromptPrefix ?? "",
                BaseSystemPrompt = ResolveBaseSystemPrompt(roleId: resolvedRoleId),
                AdditionalSystemPrompt = ResolveAdditionalSystemPrompt(roleId: resolvedRoleId),
                ResolvedSystemPrompt = resolvedSystem,
                ResolvedSystemPromptWithRuntimeContext = systemWithRuntime,
                ResolvedSystemPromptWithMemoryAndTools = systemWithTools,
                ResolvedSystemPromptFinalEstimate = finalSystemEstimate,
                MemoryText = memoryText,
                ConversationSummary = conversationSummary,
                UserPayloadEstimate = userPayload,
                RoleConfig = ToSnapshot(config: roleConfig),
                Budget = ToBudgetSnapshot(
                    budget: budget,
                    system: systemForBudget,
                    userPayload: userPayload,
                    tools: tools,
                    storedHistory: storedHistory,
                    requestHistoryEstimate: requestHistoryEstimate)
            };

            AddTools(output: snapshot.Tools, tools: tools);
            AddMessages(output: snapshot.ChatHistory, messages: storedHistory);
            AddEstimatedRequestMessages(
                output: snapshot.EstimatedRequestChatHistory,
                summaryTailBlock: summaryTailBlock,
                recentMessages: requestHistoryEstimate,
                memoryTailBlock: memoryParts.TailBlock,
                runtimeContextTailBlock: runtimeContext);
            AddNotes(snapshot: snapshot, roleConfig: roleConfig, request: inspectRequest);
            AddCheckpointNotes(snapshot: snapshot, storedSummary: storedSummary, storedHistory: storedHistory);
            snapshot.Mode = "live";
            AddSkills(output: snapshot.Skills, skills: _memoryPolicy.GetSkillsForRole(roleId: resolvedRoleId));
            AddSessionActivity(snapshot: snapshot, roleId: resolvedRoleId);
            return snapshot;
        }

        /// <summary>
        /// Fills what the running agents did: the role's lead requests and totals from <see cref="RequestJournal"/>,
        /// the latest request as sent, its sub-agents (journal members whose trace derives from one of the role's lead
        /// turns, and orchestrator-mode team members) with the same data, their background jobs and the context report.
        /// </summary>
        private void AddSessionActivity(AgentSessionSnapshot snapshot, string roleId)
        {
            OrchestratorSessionRegistry sessions = OrchestratorSessions;
            snapshot.OrchestrationMode = sessions?.Options != null && sessions.Options.Enabled
                ? sessions.Options.Style.ToString().ToLowerInvariant()
                : "off";

            if (ContextReports != null &&
                ContextReports.TryGetReport(roleId: roleId, report: out AgentSessionContextReportSnapshot report))
                snapshot.ContextReport = report;

            AgentRequestJournal journal = RequestJournal;
            HashSet<string> owners = new(comparer: StringComparer.Ordinal);
            HashSet<string> leadSessions = new(comparer: StringComparer.Ordinal);
            Dictionary<string, AgentSessionSubAgentSnapshot> members = new(comparer: StringComparer.Ordinal);
            if (journal != null)
            {
                AgentRequestTotals totals = new();
                AgentRequestJournalMember latestLead = null;
                foreach (AgentRequestJournalMember member in journal.Members())
                {
                    if (member.IsLead && string.Equals(a: member.RoleId, b: roleId,
                            comparisonType: StringComparison.Ordinal))
                    {
                        snapshot.Requests.AddRange(collection: journal.Records(memberKey: member.Key));
                        totals.Add(other: member.Totals);
                        owners.Add(item: OwnerKey(session: member.SessionKey, path: member.MemberPath));
                        leadSessions.Add(item: member.SessionKey);
                        if (latestLead == null || member.LastSequence > latestLead.LastSequence) latestLead = member;
                        continue;
                    }

                    if (member.IsLead || !string.Equals(a: member.LeadRoleId, b: roleId,
                            comparisonType: StringComparison.Ordinal))
                        continue;

                    owners.Add(item: OwnerKey(session: member.SessionKey, path: member.MemberPath));
                    members[key: member.Key] = new AgentSessionSubAgentSnapshot
                    {
                        Key = member.Key,
                        Name = member.Name,
                        RoleId = member.RoleId,
                        SessionKey = member.SessionKey,
                        MemberPath = new List<string>(collection: member.MemberPath),
                        Source = "journal",
                        Requests = new List<AgentRequestRecord>(collection: journal.Records(memberKey: member.Key)),
                        Totals = member.Totals,
                        LastRequest = journal.LastRequest(memberKey: member.Key)
                    };
                }

                snapshot.Requests.Sort((a, b) => a.Sequence.CompareTo(value: b.Sequence));
                snapshot.RequestTotals = totals;
                if (latestLead != null) snapshot.LastRequest = journal.LastRequest(memberKey: latestLead.Key);
            }

            AddTeamMembers(members: members, sessions: sessions, journal: journal, roleId: roleId,
                leadSessions: leadSessions);
            List<AgentSessionSubAgentSnapshot> ordered = new(collection: members.Values);
            ordered.Sort((a, b) => string.CompareOrdinal(strA: a.Key, strB: b.Key));
            snapshot.SubAgents.AddRange(collection: ordered);
            AddJobs(snapshot: snapshot, owners: owners, journal: journal);
            if (journal == null)
                snapshot.Notes.Add(
                    item: "No request journal is registered: requests, totals and the request as sent are empty.");
        }

        private static void AddTeamMembers(Dictionary<string, AgentSessionSubAgentSnapshot> members,
            OrchestratorSessionRegistry sessions, AgentRequestJournal journal, string roleId,
            HashSet<string> leadSessions)
        {
            if (sessions == null) return;

            foreach (OrchestratorSession session in sessions.Sessions)
            {
                IReadOnlyList<SubAgentMemberSnapshot> team = session?.Team?.Snapshot();
                if (team == null) continue;

                bool sessionOfRole = leadSessions.Contains(item: session.ConversationId ?? "");
                foreach (SubAgentMemberSnapshot teamMember in team)
                {
                    AgentSessionSubAgentSnapshot match = null;
                    foreach (AgentSessionSubAgentSnapshot candidate in members.Values)
                        if (candidate.MemberPath.Count > 0 &&
                            IsStepOf(pathName: candidate.MemberPath[index: 0], memberName: teamMember.Name))
                        {
                            match = candidate;
                            break;
                        }

                    bool traceOfRole = journal != null && !string.IsNullOrEmpty(value: teamMember.TraceId) &&
                                       string.Equals(a: journal.LeadRoleOf(traceId: teamMember.TraceId), b: roleId,
                                           comparisonType: StringComparison.Ordinal);
                    // WHY every team member without a journal: nothing else ties a team to a role then.
                    if (match == null && journal != null && !sessionOfRole && !traceOfRole) continue;

                    if (match == null)
                    {
                        match = new AgentSessionSubAgentSnapshot
                        {
                            Key = "team:" + session.ConversationId + "/" + teamMember.Name,
                            Name = teamMember.Name ?? "",
                            Source = "team",
                            MemberPath = new List<string> { teamMember.Name ?? "" }
                        };
                        members[key: match.Key] = match;
                    }
                    else
                    {
                        match.Source = "journal+team";
                    }

                    match.ConversationId = session.ConversationId ?? "";
                    match.SubAgentId = teamMember.SubAgentId ?? "";
                    match.Label = teamMember.Label ?? "";
                    match.State = teamMember.State.ToString().ToLowerInvariant();
                    match.Turns = teamMember.Turns;
                    match.Steps = teamMember.Steps;
                    match.ToolCalls = teamMember.ToolCalls;
                    match.PendingMessages = teamMember.PendingMessages;
                    match.TraceId = teamMember.TraceId ?? "";
                    match.LastError = teamMember.LastError ?? "";
                    match.ElapsedSeconds = teamMember.Elapsed.TotalSeconds;
                }
            }
        }

        private static bool IsStepOf(string pathName, string memberName)
        {
            if (string.IsNullOrEmpty(value: pathName) || string.IsNullOrEmpty(value: memberName)) return false;

            return string.Equals(a: pathName, b: memberName, comparisonType: StringComparison.Ordinal) ||
                   pathName.StartsWith(value: memberName + ".step", comparisonType: StringComparison.Ordinal);
        }

        private void AddJobs(AgentSessionSnapshot snapshot, HashSet<string> owners, AgentRequestJournal journal)
        {
            ToolJobRegistry registry = ToolJobs;
            if (registry == null) return;

            foreach (ToolJobSnapshot job in registry.ListAll())
            {
                AgentSessionMember owner = job.Owner;
                string key = OwnerKey(session: owner?.SessionKey, path: owner?.MemberPath);
                // WHY all jobs without a journal: the owners of a role are known only from what its agents sent.
                if (journal != null && !owners.Contains(item: key)) continue;

                snapshot.Jobs.Add(item: new AgentSessionJobSnapshot
                {
                    Id = job.Id ?? "",
                    OwnerKey = owner?.Key ?? "",
                    OwnerSession = owner?.SessionKey ?? "",
                    OwnerPath = owner == null ? new List<string>() : new List<string>(collection: owner.MemberPath),
                    OwnerName = owner?.Name ?? "",
                    Kind = job.Kind ?? "",
                    Label = job.Label ?? "",
                    State = job.StatusWord,
                    Progress = job.Progress ?? "",
                    Fraction = job.Fraction,
                    ElapsedSeconds = job.ElapsedSeconds,
                    Steps = job.Steps,
                    Detachable = job.Detachable,
                    OutputLines = job.OutputLines,
                    Error = job.Error ?? ""
                });
            }
        }

        private static string OwnerKey(string session, IReadOnlyList<string> path)
        {
            return new AgentSessionMember(sessionKey: session, memberPath: path).Key;
        }

        private static void AddSkills(List<AgentSessionSkillSnapshot> output, IReadOnlyList<SkillSet> skills)
        {
            if (skills == null) return;

            foreach (SkillSet skill in skills)
            {
                if (skill == null) continue;

                output.Add(item: new AgentSessionSkillSnapshot
                {
                    Name = skill.Name ?? "",
                    Description = skill.Description ?? "",
                    ToolNames = new List<string>(collection: skill.ToolNames ?? Array.Empty<string>()),
                    InstructionsCharacters = skill.Instructions?.Length ?? 0
                });
            }
        }

        /// <summary>
        /// Builds a best-effort read-only snapshot from serialized settings/prompts/policy inputs.
        /// This path intentionally does not call runtime context providers or request composition services.
        /// </summary>
        public static AgentSessionSnapshot InspectSerializedInputs(
            string roleId,
            ICoreAISettings settings,
            AgentPromptsDefinition promptsDefinition = null,
            AgentMemoryPolicy memoryPolicy = null,
            IAgentMemoryStore memoryStore = null,
            IConversationSummaryStore summaryStore = null,
            IAgentSystemPromptProvider fallbackSystemPrompts = null,
            IContextBudgetPolicy contextBudgetPolicy = null,
            ITokenEstimator tokenEstimator = null)
        {
            settings ??= new CoreAISettingsOptions();
            memoryPolicy ??= new AgentMemoryPolicy();
            contextBudgetPolicy ??= new DefaultContextBudgetPolicy();
            tokenEstimator ??= new HeuristicTokenEstimator();

            string resolvedRoleId = string.IsNullOrWhiteSpace(value: roleId)
                ? BuiltInAgentRoleIds.Agent
                : roleId.Trim();
            AgentMemoryPolicy.RoleMemoryConfig roleConfig = memoryPolicy.GetRoleConfig(roleId: resolvedRoleId);

            IAgentSystemPromptProvider systemPrompts = BuildSerializedSystemPromptProvider(
                promptsDefinition: promptsDefinition,
                fallbackSystemPrompts: fallbackSystemPrompts);

            string baseSystemPrompt = ResolveBaseSystemPrompt(systemPrompts: systemPrompts, roleId: resolvedRoleId);
            string additionalSystemPrompt =
                ResolveAdditionalSystemPrompt(memoryPolicy: memoryPolicy, roleId: resolvedRoleId);
            bool skipUniversalPrefix = memoryPolicy.IsUniversalPrefixOverridden(roleId: resolvedRoleId) ||
                                       IsUniversalPrefixOverridden(promptsDefinition: promptsDefinition,
                                           roleId: resolvedRoleId);
            string universalPrefix = skipUniversalPrefix ? "" : settings.UniversalSystemPromptPrefix ?? "";
            string resolvedSystem = ComposeSystemPrompt(
                universalPrefix: universalPrefix,
                baseSystemPrompt: baseSystemPrompt,
                additionalSystemPrompt: additionalSystemPrompt);

            string memoryText = "";
            string systemWithMemory = resolvedSystem;
            AgentMemoryPromptParts memoryParts = default;
            if (memoryPolicy.IsMemoryEnabled(roleId: resolvedRoleId) &&
                memoryStore != null &&
                memoryStore.TryLoad(roleId: resolvedRoleId, state: out AgentMemoryState state) &&
                !string.IsNullOrWhiteSpace(value: state?.Memory))
            {
                memoryText = state.Memory.Trim();
                memoryParts = AgentMemoryPromptPlacement.Build(state: state);
                systemWithMemory = AppendTailBudgetSection(system: resolvedSystem, tailBlock: memoryParts.PrefixBlock);
            }

            IReadOnlyList<ILlmTool> tools = memoryPolicy.GetToolsForRole(roleId: resolvedRoleId);
            AiTaskRequest inspectRequest = new() { RoleId = resolvedRoleId };
            string systemWithTools = AiToolContractPromptFormatter.AppendToolContract(
                system: systemWithMemory,
                tools: tools,
                task: inspectRequest,
                settings: settings);

            string storedSummary = summaryStore?.LoadSummary(roleId: resolvedRoleId) ?? "";
            string conversationSummary = ConversationCheckpoint.StripMarker(stored: storedSummary);
            string summaryTailBlock = "";
            string finalSystemEstimate = systemWithTools;
            if (roleConfig.WithChatHistory && !string.IsNullOrWhiteSpace(value: conversationSummary))
                summaryTailBlock = ConversationSummaryPromptProjection.BuildBlock(summary: conversationSummary);

            string tailBudgetSections = JoinTailSections(summaryTailBlock, memoryParts.TailBlock);
            string systemForBudget = AppendTailBudgetSection(system: systemWithTools, tailBlock: tailBudgetSections);
            ContextBudget budget = ComputeBudget(
                roleConfig: roleConfig,
                system: systemForBudget,
                userPayload: "",
                tools: tools,
                request: inspectRequest,
                settings: settings,
                contextBudgetPolicy: contextBudgetPolicy,
                tokenEstimator: tokenEstimator);

            ChatMessage[] storedHistory = memoryStore?.GetChatHistory(roleId: resolvedRoleId, maxMessages: 0) ??
                                          Array.Empty<ChatMessage>();

            AgentSessionSnapshot snapshot = new()
            {
                SnapshotSource = "edit-mode (serialized scene)",
                RoleId = resolvedRoleId,
                RoleIsExplicitlyConfigured = memoryPolicy.HasRole(roleId: resolvedRoleId),
                UniversalSystemPromptPrefix = universalPrefix,
                BaseSystemPrompt = baseSystemPrompt,
                AdditionalSystemPrompt = additionalSystemPrompt,
                ResolvedSystemPrompt = resolvedSystem,
                ResolvedSystemPromptWithRuntimeContext = AgentSessionSnapshot.UnavailableInEditMode,
                ResolvedSystemPromptWithMemoryAndTools = systemWithTools,
                ResolvedSystemPromptFinalEstimate = finalSystemEstimate,
                MemoryText = memoryText,
                ConversationSummary = conversationSummary,
                UserPayloadEstimate = AgentSessionSnapshot.UnavailableInEditMode,
                RoleConfig = ToSnapshot(config: roleConfig),
                Budget = ToBudgetSnapshot(
                    budget: budget,
                    system: systemForBudget,
                    userPayload: "",
                    tools: tools,
                    storedHistory: storedHistory,
                    requestHistoryEstimate: Array.Empty<ChatMessage>(),
                    tokenEstimator: tokenEstimator)
            };

            AddTools(output: snapshot.Tools, tools: tools);
            AddMessages(output: snapshot.ChatHistory, messages: storedHistory);
            AddTailMessage(output: snapshot.EstimatedRequestChatHistory, content: summaryTailBlock);
            AddTailMessage(output: snapshot.EstimatedRequestChatHistory, content: memoryParts.TailBlock);
            snapshot.EstimatedRequestChatHistory.Add(item: new AgentSessionChatMessageSnapshot
            {
                Role = "diagnostics",
                Content = AgentSessionSnapshot.UnavailableInEditMode,
                Timestamp = 0
            });
            AddSerializedNotes(snapshot: snapshot, roleConfig: roleConfig);
            AddCheckpointNotes(snapshot: snapshot, storedSummary: storedSummary, storedHistory: storedHistory);
            snapshot.Mode = "edit";
            AddSkills(output: snapshot.Skills, skills: memoryPolicy.GetSkillsForRole(roleId: resolvedRoleId));
            return snapshot;
        }

        /// <summary>
        /// Returns role ids visible from serialized policy and prompt manifest data.
        /// </summary>
        public static IReadOnlyList<string> GetKnownRoleIds(
            AgentMemoryPolicy memoryPolicy,
            AgentPromptsDefinition promptsDefinition)
        {
            List<string> roleIds = new();
            IReadOnlyList<string> policyRoles = memoryPolicy?.GetKnownRoleIds() ?? Array.Empty<string>();
            for (int i = 0; i < policyRoles.Count; i++) AddUnique(values: roleIds, value: policyRoles[index: i]);

            for (int i = 0; i < BuiltInAgentRoleIds.AllBuiltInRoles.Count; i++)
                AddUnique(values: roleIds, value: BuiltInAgentRoleIds.AllBuiltInRoles[index: i]);

            if (promptsDefinition != null)
                foreach (AgentPromptEntryDefinition entry in promptsDefinition.EnumerateEntries())
                    AddUnique(values: roleIds, value: entry?.RoleId);

            roleIds.Sort(comparer: StringComparer.Ordinal);
            return roleIds;
        }

        private string ResolveBaseSystemPrompt(string roleId)
        {
            return ResolveBaseSystemPrompt(systemPrompts: _systemPrompts, roleId: roleId);
        }

        private string ResolveAdditionalSystemPrompt(string roleId)
        {
            return ResolveAdditionalSystemPrompt(memoryPolicy: _memoryPolicy, roleId: roleId);
        }

        private string BuildUserPayloadEstimate(AiTaskRequest request)
        {
            try
            {
                return _promptComposer.BuildUserPayload(snap: new GameSessionSnapshot(), task: request);
            }
            catch (Exception ex)
            {
                return $"(Could not build user payload estimate: {ex.Message})";
            }
        }

        private ContextBudget ComputeBudget(
            AgentMemoryPolicy.RoleMemoryConfig roleConfig,
            string system,
            string userPayload,
            IReadOnlyList<ILlmTool> tools,
            AiTaskRequest request)
        {
            int contextWindowTokens = roleConfig.ContextTokens > 0
                ? roleConfig.ContextTokens
                : _settings.ContextWindowTokens;
            int? maxOutputTokens =
                ResolveMaxOutputTokens(perCall: request.MaxOutputTokens, perAgent: roleConfig.MaxOutputTokens);

            return _contextBudgetPolicy.Compute(request: new ContextBudgetRequest
            {
                MaxContextTokens = contextWindowTokens,
                SystemPrompt = system,
                UserPayload = userPayload,
                Tools = tools,
                MaxOutputTokens = maxOutputTokens,
                ContextRetryLevel = 0
            }, estimator: _tokenEstimator);
        }

        private static ContextBudget ComputeBudget(
            AgentMemoryPolicy.RoleMemoryConfig roleConfig,
            string system,
            string userPayload,
            IReadOnlyList<ILlmTool> tools,
            AiTaskRequest request,
            ICoreAISettings settings,
            IContextBudgetPolicy contextBudgetPolicy,
            ITokenEstimator tokenEstimator)
        {
            int contextWindowTokens = roleConfig.ContextTokens > 0
                ? roleConfig.ContextTokens
                : settings.ContextWindowTokens;
            int? maxOutputTokens =
                ResolveMaxOutputTokens(perCall: request.MaxOutputTokens, perAgent: roleConfig.MaxOutputTokens);

            return contextBudgetPolicy.Compute(request: new ContextBudgetRequest
            {
                MaxContextTokens = contextWindowTokens,
                SystemPrompt = system,
                UserPayload = userPayload,
                Tools = tools,
                MaxOutputTokens = maxOutputTokens,
                ContextRetryLevel = 0
            }, estimator: tokenEstimator);
        }

        /// <summary>
        /// The stored messages the next request carries: those since the checkpoint's anchor, as
        /// <see cref="CheckpointConversationContextManager"/> sends them (without compacting: the inspector never
        /// writes a checkpoint).
        /// </summary>
        private static ChatMessage[] EstimateRequestHistory(
            AgentMemoryPolicy.RoleMemoryConfig roleConfig,
            ChatMessage[] storedHistory,
            string storedSummary)
        {
            if (!roleConfig.WithChatHistory || storedHistory == null || storedHistory.Length == 0)
                return Array.Empty<ChatMessage>();

            if (!ConversationCheckpoint.TryDecode(stored: storedSummary, checkpoint: out ConversationCheckpoint checkpoint))
                return storedHistory;

            int start = ConversationCheckpointAnchor.Resolve(checkpoint: checkpoint, history: storedHistory).WindowStart;
            ChatMessage[] since = new ChatMessage[storedHistory.Length - start];
            Array.Copy(sourceArray: storedHistory, sourceIndex: start, destinationArray: since, destinationIndex: 0,
                length: since.Length);
            return since;
        }

        /// <summary>What the stored checkpoint says about the conversation: its anchor and an active fallback window.</summary>
        private static void AddCheckpointNotes(AgentSessionSnapshot snapshot, string storedSummary,
            ChatMessage[] storedHistory)
        {
            if (!ConversationCheckpoint.TryDecode(stored: storedSummary, checkpoint: out ConversationCheckpoint checkpoint))
            {
                if (ConversationCheckpoint.IsLegacySummary(stored: storedSummary))
                    snapshot.Notes.Add(item: "The stored summary was written by an earlier version; the next request " +
                                             "migrates it to a checkpoint.");
                return;
            }

            ConversationCheckpointPosition position =
                ConversationCheckpointAnchor.Resolve(checkpoint: checkpoint, history: storedHistory);
            snapshot.Notes.Add(item: $"Conversation checkpoint: summary of ~{checkpoint.Summary.Length} chars, the " +
                                     $"prompt carries {Math.Max(val1: 0, val2: (storedHistory?.Length ?? 0) - position.WindowStart)} " +
                                     $"stored message(s) after it (anchor found by {position.Match}).");
            if (checkpoint.HasFallbackWindow)
                snapshot.Notes.Add(item: $"History fallback window active: {checkpoint.UnsummarizedMessages} message(s) are " +
                                         "out of the prompt until the next compaction summarizes them" +
                                         (checkpoint.LastCompactionError.Length > 0
                                             ? $" (the last attempt failed: {checkpoint.LastCompactionError})."
                                             : "."));
        }

        private AgentSessionBudgetSnapshot ToBudgetSnapshot(
            ContextBudget budget,
            string system,
            string userPayload,
            IReadOnlyList<ILlmTool> tools,
            ChatMessage[] storedHistory,
            ChatMessage[] requestHistoryEstimate)
        {
            return new AgentSessionBudgetSnapshot
            {
                ContextWindowTokens = budget.MaxContextTokens,
                ReservedForCompletionTokens = budget.ReservedForCompletion,
                EstimatedFixedPromptTokens = budget.EstimatedFixedPromptTokens,
                HistoryTokenBudget = budget.HistoryTokenBudget,
                ReservedSlackTokens = budget.ReservedSlackTokens,
                EstimatedSystemTokens = _tokenEstimator.EstimateText(text: system ?? ""),
                EstimatedUserTokens = _tokenEstimator.EstimateText(text: userPayload ?? ""),
                EstimatedToolsTokens = EstimateToolsTokens(tools: tools),
                EstimatedStoredChatHistoryTokens = EstimateMessages(messages: storedHistory),
                EstimatedRequestChatHistoryTokens = EstimateMessages(messages: requestHistoryEstimate),
                TokenEstimateScale = ResolveTokenEstimateScale(tokenEstimator: _tokenEstimator)
            };
        }

        private static AgentSessionBudgetSnapshot ToBudgetSnapshot(
            ContextBudget budget,
            string system,
            string userPayload,
            IReadOnlyList<ILlmTool> tools,
            ChatMessage[] storedHistory,
            ChatMessage[] requestHistoryEstimate,
            ITokenEstimator tokenEstimator)
        {
            return new AgentSessionBudgetSnapshot
            {
                ContextWindowTokens = budget.MaxContextTokens,
                ReservedForCompletionTokens = budget.ReservedForCompletion,
                EstimatedFixedPromptTokens = budget.EstimatedFixedPromptTokens,
                HistoryTokenBudget = budget.HistoryTokenBudget,
                ReservedSlackTokens = budget.ReservedSlackTokens,
                EstimatedSystemTokens = tokenEstimator.EstimateText(text: system ?? ""),
                EstimatedUserTokens = tokenEstimator.EstimateText(text: userPayload ?? ""),
                EstimatedToolsTokens = EstimateToolsTokens(tools: tools, tokenEstimator: tokenEstimator),
                EstimatedStoredChatHistoryTokens =
                    EstimateMessages(messages: storedHistory, tokenEstimator: tokenEstimator),
                EstimatedRequestChatHistoryTokens =
                    EstimateMessages(messages: requestHistoryEstimate, tokenEstimator: tokenEstimator),
                TokenEstimateScale = ResolveTokenEstimateScale(tokenEstimator: tokenEstimator)
            };
        }

        private static double ResolveTokenEstimateScale(ITokenEstimator tokenEstimator)
        {
            return tokenEstimator is ICalibratingTokenEstimator calibrating
                ? calibrating.CurrentScale
                : 1.0d;
        }

        private int EstimateToolsTokens(IReadOnlyList<ILlmTool> tools)
        {
            return EstimateToolsTokens(tools: tools, tokenEstimator: _tokenEstimator);
        }

        private static int EstimateToolsTokens(IReadOnlyList<ILlmTool> tools, ITokenEstimator tokenEstimator)
        {
            if (tools == null || tools.Count == 0) return 0;

            int sum = 0;
            for (int i = 0; i < tools.Count; i++)
            {
                ILlmTool tool = tools[index: i];
                if (tool == null) continue;

                sum += tokenEstimator.EstimateText(text: tool.Name ?? "");
                sum += tokenEstimator.EstimateText(text: tool.Description ?? "");
                sum += tokenEstimator.EstimateText(text: tool.ParametersSchema ?? "");
                sum += 8;
            }

            return sum;
        }

        private int EstimateMessages(ChatMessage[] messages)
        {
            return EstimateMessages(messages: messages, tokenEstimator: _tokenEstimator);
        }

        private static int EstimateMessages(ChatMessage[] messages, ITokenEstimator tokenEstimator)
        {
            if (messages == null || messages.Length == 0) return 0;

            int sum = 0;
            for (int i = 0; i < messages.Length; i++)
                sum += tokenEstimator.EstimateText(text: messages[i].Content ?? "");

            return sum;
        }

        private static AgentSessionRoleConfigSnapshot ToSnapshot(AgentMemoryPolicy.RoleMemoryConfig config)
        {
            return new AgentSessionRoleConfigSnapshot
            {
                UseMemoryTool = config.UseMemoryTool,
                DefaultAction = config.DefaultAction,
                AllowDuplicateToolCalls = config.AllowDuplicateToolCalls,
                WithChatHistory = config.WithChatHistory,
                PersistChatHistory = config.PersistChatHistory,
                ContextTokens = config.ContextTokens,
                MaxChatHistoryMessages = config.MaxChatHistoryMessages,
                MaxOutputTokens = config.MaxOutputTokens,
                ToolResultMemory = config.ToolResultMemory,
                Temperature = config.Temperature,
                UseLlmContextCompaction = config.UseLlmContextCompaction
            };
        }

        private static void AddTools(List<AgentSessionToolSnapshot> output, IReadOnlyList<ILlmTool> tools)
        {
            if (tools == null) return;

            for (int i = 0; i < tools.Count; i++)
            {
                ILlmTool tool = tools[index: i];
                if (tool == null) continue;

                output.Add(item: new AgentSessionToolSnapshot
                {
                    Name = tool.Name ?? "",
                    Description = tool.Description ?? "",
                    ParametersSchema = tool.ParametersSchema ?? "",
                    AllowDuplicates = tool.AllowDuplicates
                });
            }
        }

        private static void AddMessages(List<AgentSessionChatMessageSnapshot> output, ChatMessage[] messages)
        {
            if (messages == null) return;

            for (int i = 0; i < messages.Length; i++)
                output.Add(item: new AgentSessionChatMessageSnapshot
                {
                    Role = messages[i].Role ?? "",
                    Content = messages[i].Content ?? "",
                    Timestamp = messages[i].Timestamp
                });
        }

        private static void AddEstimatedRequestMessages(
            List<AgentSessionChatMessageSnapshot> output,
            string summaryTailBlock,
            ChatMessage[] recentMessages,
            string memoryTailBlock,
            string runtimeContextTailBlock)
        {
            AddTailMessage(output: output, content: summaryTailBlock);
            AddMessages(output: output, messages: recentMessages);
            AddTailMessage(output: output, content: memoryTailBlock);
            AddTailMessage(output: output, content: runtimeContextTailBlock);
        }

        private static void AddTailMessage(List<AgentSessionChatMessageSnapshot> output, string content)
        {
            if (output == null || string.IsNullOrWhiteSpace(value: content)) return;

            output.Add(item: new AgentSessionChatMessageSnapshot
            {
                Role = "system",
                Content = content.Trim(),
                Timestamp = 0
            });
        }

        private static string JoinTailSections(params string[] sections)
        {
            if (sections == null || sections.Length == 0) return "";

            List<string> nonEmpty = new(capacity: sections.Length);
            for (int i = 0; i < sections.Length; i++)
                if (!string.IsNullOrWhiteSpace(value: sections[i]))
                    nonEmpty.Add(item: sections[i].Trim());

            return nonEmpty.Count == 0 ? "" : string.Join(separator: "\n\n", values: nonEmpty);
        }

        private static string AppendTailBudgetSection(string system, string tailBlock)
        {
            if (string.IsNullOrWhiteSpace(value: tailBlock)) return system ?? "";

            return string.IsNullOrWhiteSpace(value: system)
                ? tailBlock.Trim()
                : system.TrimEnd() + "\n\n" + tailBlock.Trim();
        }

        private static void AddNotes(
            AgentSessionSnapshot snapshot,
            AgentMemoryPolicy.RoleMemoryConfig roleConfig,
            AiTaskRequest request)
        {
            snapshot.Notes.Add(
                item:
                "Token counts are estimates from the active ITokenEstimator and are intended for debugging, not provider billing.");
            snapshot.Notes.Add(
                item:
                "Estimated request chat history is computed read-only from stored history, role max message count, and the active context budget policy.");
            snapshot.Notes.Add(
                item:
                "The inspector does not call IConversationContextManager because some implementations persist newly compacted summaries during request composition.");

            if (!roleConfig.WithChatHistory)
                snapshot.Notes.Add(
                    item:
                    "Chat history is disabled for this role policy; stored history is still displayed if present.");

            if (request.ForcedToolMode == LlmToolChoiceMode.None)
                snapshot.Notes.Add(item: "The supplied diagnostics request disables tools via ForcedToolMode=None.");
        }

        private static void AddSerializedNotes(
            AgentSessionSnapshot snapshot,
            AgentMemoryPolicy.RoleMemoryConfig roleConfig)
        {
            snapshot.Notes.Add(
                item:
                "Token counts are estimates from DefaultContextBudgetPolicy and the supplied ITokenEstimator; Edit Mode has no live request payload.");
            snapshot.Notes.Add(
                item: "Runtime context overlay, user payload estimate, and estimated request chat history are " +
                      AgentSessionSnapshot.UnavailableInEditMode + ".");
            snapshot.Notes.Add(
                item:
                "Stored memory and chat history are read from the supplied store without saving or clearing anything.");

            if (!roleConfig.WithChatHistory)
                snapshot.Notes.Add(
                    item:
                    "Chat history is disabled for this role policy; stored history is still displayed if present.");
        }

        private static IAgentSystemPromptProvider BuildSerializedSystemPromptProvider(
            AgentPromptsDefinition promptsDefinition,
            IAgentSystemPromptProvider fallbackSystemPrompts)
        {
            List<IAgentSystemPromptProvider> chain = new();
            if (promptsDefinition != null)
                chain.Add(item: new DefinitionAgentSystemPromptProvider(definition: promptsDefinition));

            if (fallbackSystemPrompts != null) chain.Add(item: fallbackSystemPrompts);

            chain.Add(item: new BuiltInDefaultAgentSystemPromptProvider());
            return new ChainedAgentSystemPromptProvider(chain: chain);
        }

        private static string ResolveBaseSystemPrompt(IAgentSystemPromptProvider systemPrompts, string roleId)
        {
            if (systemPrompts != null &&
                systemPrompts.TryGetSystemPrompt(roleId: roleId, systemPrompt: out string prompt) &&
                !string.IsNullOrWhiteSpace(value: prompt))
                return prompt.Trim();

            return $"You are agent \"{roleId}\".";
        }

        private static string ResolveAdditionalSystemPrompt(AgentMemoryPolicy memoryPolicy, string roleId)
        {
            return memoryPolicy != null &&
                   memoryPolicy.TryGetAdditionalSystemPrompt(roleId: roleId, prompt: out string prompt) &&
                   !string.IsNullOrWhiteSpace(value: prompt)
                ? prompt.Trim()
                : "";
        }

        private static string ComposeSystemPrompt(
            string universalPrefix,
            string baseSystemPrompt,
            string additionalSystemPrompt)
        {
            System.Text.StringBuilder sb = new();
            if (!string.IsNullOrWhiteSpace(value: universalPrefix))
            {
                sb.Append(value: universalPrefix.TrimEnd());
                sb.Append(value: '\n');
            }

            sb.Append(value: baseSystemPrompt ?? "");
            if (!string.IsNullOrWhiteSpace(value: additionalSystemPrompt))
            {
                sb.Append(value: "\n\n");
                sb.Append(value: additionalSystemPrompt.Trim());
            }

            return sb.ToString();
        }

        private static bool IsUniversalPrefixOverridden(
            AgentPromptsDefinition promptsDefinition,
            string roleId)
        {
            if (promptsDefinition == null || string.IsNullOrWhiteSpace(value: roleId)) return false;

            string trimmedRoleId = roleId.Trim();
            foreach (AgentPromptEntryDefinition entry in promptsDefinition.EnumerateEntries())
                if (entry != null &&
                    entry.OverrideUniversalPrefix &&
                    string.Equals(a: entry.RoleId?.Trim(), b: trimmedRoleId, comparisonType: StringComparison.Ordinal))
                    return true;

            return false;
        }

        private sealed class DefinitionAgentSystemPromptProvider : IAgentSystemPromptProvider
        {
            private readonly AgentPromptsDefinition _definition;

            public DefinitionAgentSystemPromptProvider(AgentPromptsDefinition definition)
            {
                _definition = definition;
            }

            public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
            {
                systemPrompt = null;
                if (_definition == null || string.IsNullOrWhiteSpace(value: roleId)) return false;

                string trimmedRoleId = roleId.Trim();
                foreach (AgentPromptEntryDefinition entry in _definition.EnumerateEntries())
                {
                    if (entry == null ||
                        string.IsNullOrWhiteSpace(value: entry.RoleId) ||
                        string.IsNullOrWhiteSpace(value: entry.SystemPrompt))
                        continue;

                    if (!string.Equals(a: entry.RoleId.Trim(), b: trimmedRoleId,
                            comparisonType: StringComparison.Ordinal)) continue;

                    systemPrompt = entry.SystemPrompt;
                    return true;
                }

                return false;
            }
        }

        private static AiTaskRequest CloneRequestForRole(AiTaskRequest request, string roleId)
        {
            // WHY: runtime-context providers validate request-scoped instructions (a captured session
            // snapshot, for one), so the inspected request must carry every field the orchestrator reads.
            // A hand-written partial copy made inspection throw on requests that orchestrate fine.
            return request == null
                ? new AiTaskRequest { RoleId = roleId }
                : request.CloneForRole(roleId: roleId);
        }

        private static IReadOnlyList<ILlmTool> FilterToolsForRequest(IReadOnlyList<ILlmTool> tools, AiTaskRequest task)
        {
            if (tools == null || tools.Count == 0 || task == null) return tools;

            if (task.ForcedToolMode == LlmToolChoiceMode.None) return Array.Empty<ILlmTool>();

            if (task.AllowedToolNames == null) return tools;

            if (task.AllowedToolNames.Length == 0) return Array.Empty<ILlmTool>();

            HashSet<string> allowed = new(comparer: StringComparer.Ordinal);
            foreach (string name in task.AllowedToolNames)
                if (!string.IsNullOrWhiteSpace(value: name))
                    allowed.Add(item: name.Trim());

            if (allowed.Count == 0) return Array.Empty<ILlmTool>();

            List<ILlmTool> filtered = new();
            foreach (ILlmTool tool in tools)
                if (tool != null && allowed.Contains(item: tool.Name))
                    filtered.Add(item: tool);

            return filtered;
        }

        // 0 is meaningful at both levels: "explicitly unlimited" — it wins over the level below and
        // reaches the LLM client as 0, which suppresses the settings MaxTokens fallback entirely
        // (no max_tokens sent). Negative values are treated as unset.
        private static int? ResolveMaxOutputTokens(int? perCall, int? perAgent)
        {
            if (perCall.HasValue && perCall.Value >= 0) return perCall.Value;

            if (perAgent.HasValue && perAgent.Value >= 0) return perAgent.Value;

            return null;
        }

        private static ChatMessage[] TakeTail(ChatMessage[] messages, int maxMessages)
        {
            if (messages == null || messages.Length == 0 || maxMessages <= 0 || messages.Length <= maxMessages)
                return messages ?? Array.Empty<ChatMessage>();

            ChatMessage[] result = new ChatMessage[maxMessages];
            Array.Copy(sourceArray: messages, sourceIndex: messages.Length - maxMessages, destinationArray: result,
                destinationIndex: 0, length: maxMessages);
            return result;
        }

        private static void AddUnique(List<string> values, string value)
        {
            if (string.IsNullOrWhiteSpace(value: value)) return;

            string trimmed = value.Trim();
            for (int i = 0; i < values.Count; i++)
                if (string.Equals(a: values[index: i], b: trimmed, comparisonType: StringComparison.Ordinal))
                    return;

            values.Add(item: trimmed);
        }
    }
}
