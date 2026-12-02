using System;
using System.Collections.Generic;
using CoreAI.Authority;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>
    /// What a plan inherits from the lead turn that started it: who the player is (actor and session), the
    /// lead's trace and cancellation scope, and its queue priority. Nothing of the lead's conversation is here,
    /// so nothing of it can reach a sub-agent.
    /// </summary>
    public sealed class SubAgentParentContext
    {
        /// <summary>Creates the parent context of a plan.</summary>
        /// <param name="leadRoleId">Role the lead turn runs under.</param>
        /// <param name="leadTraceId">Trace id of the lead turn; sub-agent trace ids are derived from it.</param>
        /// <param name="leadCancellationScope">Cancellation scope of the lead turn; never reused by a sub-agent.</param>
        /// <param name="actorContext">Trusted actor of the lead turn; sub-agents run as the same actor.</param>
        /// <param name="priority">Queue priority of the lead turn.</param>
        public SubAgentParentContext(
            string leadRoleId,
            string leadTraceId,
            string leadCancellationScope = "",
            ActorContext? actorContext = null,
            int priority = 0)
        {
            LeadRoleId = leadRoleId?.Trim() ?? "";
            LeadTraceId = leadTraceId?.Trim() ?? "";
            LeadCancellationScope = leadCancellationScope?.Trim() ?? "";
            ActorContext = actorContext;
            Priority = priority;
        }

        /// <summary>Role the lead turn runs under.</summary>
        public string LeadRoleId { get; }

        /// <summary>Trace id of the lead turn.</summary>
        public string LeadTraceId { get; }

        /// <summary>Cancellation scope of the lead turn.</summary>
        public string LeadCancellationScope { get; }

        /// <summary>Trusted actor of the lead turn, or <c>null</c> for an actorless host.</summary>
        public ActorContext? ActorContext { get; }

        /// <summary>Queue priority of the lead turn.</summary>
        public int Priority { get; }

        internal SubAgentWorldHistoryRoutes.Binding WorldHistory { get; set; }
        internal string ProjectInstancePath { get; set; }
        internal ulong? ProjectInstanceId { get; set; }
        internal string[] AllowedToolNames { get; set; }
        internal ILlmToolCallGate ToolCallGate { get; set; }
        internal LeadModVerification ModVerification { get; set; }
        internal AgentToolMode ToolAccessMode { get; set; }
    }

    /// <summary>
    /// Builds the request of one sub-agent turn. The request is a fresh conversation: its user message is the
    /// lead's task plus the context the lead chose to pass, and nothing else of the lead's turn (no history,
    /// no attachments, no system prompt override, not the plan goal, not a sibling's result).
    /// </summary>
    public static class SubAgentRequestFactory
    {
        /// <summary><see cref="AiTaskRequest.SourceTag"/> of every sub-agent turn.</summary>
        public const string SourceTag = "SubAgent";

        /// <summary>Heading that separates the lead's context from the task in the sub-agent's user message.</summary>
        public const string ContextHeading = "Context from the lead:";

        /// <summary>True when <paramref name="sourceTag"/> marks a sub-agent turn (also a derived tag such as <c>SubAgent:lua_repair</c>).</summary>
        public static bool IsSubAgentSourceTag(string sourceTag)
        {
            if (string.IsNullOrWhiteSpace(value: sourceTag)) return false;

            string trimmed = sourceTag.Trim();
            return string.Equals(a: trimmed, b: SourceTag, comparisonType: StringComparison.Ordinal) ||
                   trimmed.StartsWith(value: SourceTag + ":", comparisonType: StringComparison.Ordinal);
        }

        /// <summary>The user message a sub-agent receives: the task, then the lead's context when there is one.</summary>
        public static string ComposeHint(string task, string context)
        {
            string trimmedTask = task?.Trim() ?? "";
            string trimmedContext = context?.Trim() ?? "";
            if (trimmedContext.Length == 0) return trimmedTask;

            return trimmedTask + "\n\n" + ContextHeading + "\n" + trimmedContext;
        }

        internal static string AppendStartContext(string hint, string startContext)
        {
            if (string.IsNullOrEmpty(value: startContext)) return hint;

            return hint.Length == 0 ? startContext : hint + "\n\n" + startContext;
        }

        internal static string NormalizeTaskText(string text) => string.IsNullOrWhiteSpace(value: text)
            ? ""
            : string.Join(separator: " ", value: text.Split(separator: (char[])null,
                options: StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

        /// <summary>Builds the isolated request for one run of <paramref name="definition"/>.</summary>
        /// <param name="definition">The sub-agent to run.</param>
        /// <param name="task">The lead's task text.</param>
        /// <param name="context">The context the lead passed (already clipped by the caller).</param>
        /// <param name="parent">What the plan inherits from the lead turn.</param>
        /// <param name="planId">Id of the plan the run belongs to.</param>
        /// <param name="taskId">Plan task id.</param>
        /// <param name="attempt">1-based attempt of that task, so a retried task gets a new trace and scope.</param>
        /// <param name="delegateToolName">Delegate tool name; removed from the allowlist again as a second guard.</param>
        /// <param name="guardedToolNames">
        /// Further tool names the sub-agent may never call (the configured Team-style tool names); removed from
        /// the allowlist like the delegate tool.
        /// </param>
        /// <param name="memberName">
        /// The member this run belongs to when its task id changes per step (a Team member's <c>X.step2</c>); null uses
        /// the task id. Its background jobs belong to that member, so every step of it reaches them.
        /// </param>
        /// <param name="toolSet">
        /// <see cref="SubAgentToolSet.SameAsLead"/> (the default) offers the role's whole tool list and puts the
        /// allowlist into a call-time gate (<see cref="AiTaskRequest.ToolCallGate"/>); <see cref="SubAgentToolSet.Reduced"/>
        /// offers the allowlist only (<see cref="AiTaskRequest.AllowedToolNames"/>).
        /// </param>
        public static AiTaskRequest Create(
            SubAgentDefinition definition,
            string task,
            string context,
            SubAgentParentContext parent,
            string planId,
            string taskId,
            int attempt,
            string delegateToolName = DelegateTaskTool.DefaultName,
            IEnumerable<string> guardedToolNames = null,
            string memberName = null,
            SubAgentToolSet toolSet = SubAgentToolSet.SameAsLead)
        {
            if (definition == null) throw new ArgumentNullException(paramName: nameof(definition));

            if (parent == null) throw new ArgumentNullException(paramName: nameof(parent));

            string runKey = (taskId ?? "") + "." + (attempt < 1 ? 1 : attempt);
            string traceId = parent.LeadTraceId.Length > 0
                ? parent.LeadTraceId + ".sub." + runKey
                : "sub." + (planId ?? "") + "." + runKey;
            string scopeRoot = parent.LeadCancellationScope.Length > 0 ? parent.LeadCancellationScope : "orchestrator";

            string[] callable = BuildAllowlist(definition: definition, delegateToolName: delegateToolName,
                guardedToolNames: guardedToolNames);
            bool sameAsLead = toolSet == SubAgentToolSet.SameAsLead;
            if (!sameAsLead && parent.AllowedToolNames != null)
                callable = Array.FindAll(array: callable, match: name => Array.IndexOf(array: parent.AllowedToolNames,
                    value: name) >= 0);

            FinishTaskTool finishTask = new();
            return new AiTaskRequest
            {
                RoleId = definition.RoleId,
                RoutingProfileId = definition.RoutingProfileId,
                Hint = ComposeHint(task: task, context: context),
                RequestSystemInstructions = definition.Instructions?.TrimEnd() ?? "",
                RequestTools = new ILlmTool[] { finishTask },
                FinishTask = finishTask,
                TraceId = traceId,
                Priority = parent.Priority,
                SourceTag = SourceTag,
                // WHY both modes: a clean context means the role's stored conversation is neither read nor
                // extended (the role may be the lead's own), and its durable memory stays out unless the
                // definition opts in.
                HistoryMode = AiTaskHistoryMode.None,
                MemoryMode = definition.UseRoleMemory ? AiTaskMemoryMode.RoleDefault : AiTaskMemoryMode.None,
                ActorContext = parent.ActorContext,
                WorldHistory = parent.WorldHistory,
                ProjectInstancePath = parent.ProjectInstancePath,
                ProjectInstanceId = parent.ProjectInstanceId,
                ModVerification = parent.ModVerification,
                // WHY a scope per run: the queue treats a scope as latest-wins, so a sub-agent sharing the lead's
                // scope (or a sibling's) would cancel it on admission.
                CancellationScope = scopeRoot + "/" + (planId ?? "") + "/sub/" + runKey,
                // WHY two shapes: what a role offers is fixed per role, so with SameAsLead every agent of the role sends
                // the same tools and the allowlist decides at call time; Reduced narrows the offer instead.
                AllowedToolNames = sameAsLead ? parent.AllowedToolNames : callable,
                ToolCallGate = sameAsLead || Array.IndexOf(array: callable, value: "call_skill_tool") >= 0
                    ? new SubAgentToolCallGate(subAgentId: definition.Id, callable: callable, upstream: parent.ToolCallGate)
                    : parent.ToolCallGate,
                ToolAccessMode = parent.ToolAccessMode,
                MaxOutputTokens = definition.MaxOutputTokens,
                MaxToolCallRoundtrips = definition.MaxToolCallRoundtrips,
                // WHY the member (or the task id) and not the run key: a continued task (a later attempt or step) is the
                // same member, so the background jobs it started before reach it again.
                AgentMemberPath = new[]
                {
                    !string.IsNullOrWhiteSpace(value: memberName) ? memberName.Trim() :
                    string.IsNullOrWhiteSpace(value: taskId) ? runKey : taskId.Trim()
                }
            };
        }

        internal static void CarryTools(AiTaskRequest request, IReadOnlyList<ILlmTool> tools)
        {
            List<ILlmTool> carried = new(collection: tools);
            carried.Add(item: request.FinishTask);
            request.RequestTools = carried;
        }

        private static string[] BuildAllowlist(
            SubAgentDefinition definition,
            string delegateToolName,
            IEnumerable<string> guardedToolNames)
        {
            HashSet<string> guarded = new(comparer: StringComparer.OrdinalIgnoreCase)
            {
                DelegateTaskTool.DefaultName,
                string.IsNullOrWhiteSpace(value: delegateToolName)
                    ? DelegateTaskTool.DefaultName
                    : delegateToolName.Trim()
            };
            if (guardedToolNames != null)
                foreach (string name in guardedToolNames)
                    if (!string.IsNullOrWhiteSpace(value: name))
                        guarded.Add(item: name.Trim());

            List<string> names = new(capacity: definition.AllowedToolNames.Count);
            foreach (string name in definition.AllowedToolNames)
                if (!guarded.Contains(item: name) && !SubAgentTeamToolNames.IsDefaultName(toolName: name))
                    names.Add(item: name);

            // WHY never null: a null allowlist means "every tool of the role", which would include a delegate
            // tool a host registered on that role by mistake.
            return names.ToArray();
        }
    }
}
