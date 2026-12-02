using System;
using System.Collections.Generic;
using System.Text;

namespace CoreAI.Ai.SubAgents
{
    /// <summary>What a lead-instructions provider may build its text from.</summary>
    public sealed class LeadInstructionsContext
    {
        /// <summary>Creates the context of a Plan-style lead turn.</summary>
        public LeadInstructionsContext(
            IReadOnlyList<SubAgentDefinition> subAgents,
            string delegateToolName,
            string declareToolName,
            int maxSubAgentCallsPerPlan,
            int maxParallelSubAgents)
            : this(subAgents: subAgents, delegateToolName: delegateToolName, declareToolName: declareToolName,
                maxSubAgentCallsPerPlan: maxSubAgentCallsPerPlan, maxParallelSubAgents: maxParallelSubAgents,
                hasWorldHistory: false)
        {
        }

        /// <summary>Creates lead instructions with optional world history access.</summary>
        public LeadInstructionsContext(
            IReadOnlyList<SubAgentDefinition> subAgents,
            string delegateToolName,
            string declareToolName,
            int maxSubAgentCallsPerPlan,
            int maxParallelSubAgents,
            bool hasWorldHistory)
            : this(subAgents: subAgents, delegateToolName: delegateToolName, declareToolName: declareToolName,
                maxSubAgentCallsPerPlan: maxSubAgentCallsPerPlan, maxParallelSubAgents: maxParallelSubAgents,
                style: OrchestrationStyle.Plan, startToolName: null, sendToolName: null, readToolName: null,
                stopToolName: null, hasWorldHistory: hasWorldHistory)
        {
        }

        /// <summary>Creates the context of a lead turn of either style.</summary>
        public LeadInstructionsContext(
            IReadOnlyList<SubAgentDefinition> subAgents,
            string delegateToolName,
            string declareToolName,
            int maxSubAgentCallsPerPlan,
            int maxParallelSubAgents,
            OrchestrationStyle style,
            string startToolName,
            string sendToolName,
            string readToolName,
            string stopToolName)
            : this(subAgents: subAgents, delegateToolName: delegateToolName, declareToolName: declareToolName,
                maxSubAgentCallsPerPlan: maxSubAgentCallsPerPlan, maxParallelSubAgents: maxParallelSubAgents, style: style,
                startToolName: startToolName, sendToolName: sendToolName, readToolName: readToolName, stopToolName: stopToolName,
                hasWorldHistory: false)
        {
        }

        /// <summary>Creates lead instructions with optional world history access.</summary>
        public LeadInstructionsContext(
            IReadOnlyList<SubAgentDefinition> subAgents,
            string delegateToolName,
            string declareToolName,
            int maxSubAgentCallsPerPlan,
            int maxParallelSubAgents,
            OrchestrationStyle style,
            string startToolName,
            string sendToolName,
            string readToolName,
            string stopToolName,
            bool hasWorldHistory)
        {
            SubAgents = subAgents ?? Array.Empty<SubAgentDefinition>();
            DelegateToolName = OrDefault(value: delegateToolName, fallback: DelegateTaskTool.DefaultName);
            DeclareToolName = OrDefault(value: declareToolName, fallback: DeclareTasksTool.DefaultName);
            MaxSubAgentCallsPerPlan = maxSubAgentCallsPerPlan;
            MaxParallelSubAgents = maxParallelSubAgents;
            Style = style;
            StartToolName = OrDefault(value: startToolName, fallback: SubAgentTeamToolNames.Start);
            SendToolName = OrDefault(value: sendToolName, fallback: SubAgentTeamToolNames.Send);
            ReadToolName = OrDefault(value: readToolName, fallback: SubAgentTeamToolNames.Read);
            StopToolName = OrDefault(value: stopToolName, fallback: SubAgentTeamToolNames.Stop);
            HasWorldHistory = hasWorldHistory;
        }

        /// <summary>The sub-agents the lead may delegate to.</summary>
        public IReadOnlyList<SubAgentDefinition> SubAgents { get; }

        /// <summary>Name of the delegate tool on the lead request (Plan style).</summary>
        public string DelegateToolName { get; }

        /// <summary>Name of the plan tool on the lead request (Plan style).</summary>
        public string DeclareToolName { get; }

        /// <summary>Sub-agent runs one plan (Team style: one player message) may start.</summary>
        public int MaxSubAgentCallsPerPlan { get; }

        /// <summary>Sub-agent runs that may run at the same time.</summary>
        public int MaxParallelSubAgents { get; }

        /// <summary>The style of the lead turn.</summary>
        public OrchestrationStyle Style { get; }

        /// <summary>Name of the start tool (Team style).</summary>
        public string StartToolName { get; }

        /// <summary>Name of the send tool (Team style).</summary>
        public string SendToolName { get; }

        /// <summary>Name of the read tool (Team style).</summary>
        public string ReadToolName { get; }

        /// <summary>Name of the stop tool (Team style).</summary>
        public string StopToolName { get; }

        /// <summary>Whether sub-agent hand-offs include world change history.</summary>
        public bool HasWorldHistory { get; }

        private static string OrDefault(string value, string fallback)
        {
            return string.IsNullOrWhiteSpace(value: value) ? fallback : value.Trim();
        }
    }

    /// <summary>
    /// Builds the instructions a lead turn receives in its request's cache-safe tail
    /// (<see cref="AiTaskRequest.RequestSystemInstructions"/>): in Plan style how to plan, declare, delegate, verify
    /// and report; in Team style when to hand a job to a background sub-agent and how the controls behave. Replace it
    /// to give a game or app its own lead voice; the default is <see cref="DefaultLeadInstructionsProvider"/>. Return
    /// the same text for the same context, so the lead's prompt stays stable from one turn to the next.
    /// </summary>
    public interface ILeadInstructionsProvider
    {
        /// <summary>The lead instructions for <paramref name="context"/>; empty sends none.</summary>
        string BuildInstructions(LeadInstructionsContext context);
    }

    /// <summary>
    /// The default lead instructions. Plan style: plan, declare, delegate with full context, check, verify, report.
    /// Team style, by cost: one or two quick tool calls the lead makes itself; writing or changing a mod, a sizeable
    /// build, a multi-step investigation or anything it would wait for goes to a sub-agent with every fact it needs, while
    /// the lead keeps talking; never guess its result (you are told); continue, stop and read it with the other controls.
    /// </summary>
    public sealed class DefaultLeadInstructionsProvider : ILeadInstructionsProvider
    {
        private const string WorldHistoryGuidance =
            "Pass the place and names the task builds on, or give the copy a world_history change id. " +
            "After a copy fails, read its changes with world_history and revise the task or do it yourself. " +
            "Do not delegate the same task text again unchanged.";

        /// <inheritdoc />
        public string BuildInstructions(LeadInstructionsContext context)
        {
            if (context == null) throw new ArgumentNullException(paramName: nameof(context));

            return context.Style == OrchestrationStyle.Team ? BuildTeam(context: context) : BuildPlan(context: context);
        }

        private static string BuildTeam(LeadInstructionsContext context)
        {
            if (context.SubAgents.Count == 0) return "";

            StringBuilder text = new();
            text.Append(value: "## Sub-agents\n");
            text.Append(value: "Do it yourself when it is one or two quick tool calls. Delegate writing or changing ")
                .Append(value: "a mod, a sizeable build, or a multi-step investigation. Start with a visible step or name the blocker.\n");
            text.Append(value: "- ").Append(value: context.StartToolName)
                .Append(value: ": give all facts. If a new player line is independent, delegate it now and include its queue ID.\n");
            text.Append(value: "- Reports arrive automatically. Never guess its result and do not check on it in a loop. Verify effects live.\n");
            text.Append(value: "- ").Append(value: context.SendToolName)
                .Append(value: " continues by task_id; ")
                .Append(value: context.ReadToolName).Append(value: " shows progress.\n");
            text.Append(value: "- Tell the player the exact blocker and next action. Continue once unblocked. ")
                .Append(value: context.StopToolName).Append(value: " closes by task_id as done_by_lead or abandoned.\n");
            if (context.MaxSubAgentCallsPerPlan > 0)
                text.Append(value: "- At most ").Append(value: context.MaxSubAgentCallsPerPlan)
                    .Append(value: " sub-agent runs per player message.").Append(value: '\n');
            if (context.HasWorldHistory) text.Append(value: WorldHistoryGuidance);
            return text.ToString().TrimEnd();
        }

        private static string BuildPlan(LeadInstructionsContext context)
        {
            string declare = context.DeclareToolName;
            string delegateTool = context.DelegateToolName;
            StringBuilder text = new();
            text.Append(value: "## Orchestrator mode\n");
            text.Append(
                value: "You lead a team of sub-agents. You plan and check; they do the work. Follow these steps:\n");
            text.Append(
                    value: "1. Plan: split the player's request into small tasks, each one job a single sub-agent can ")
                .Append(value: "finish on its own.\n");
            text.Append(value: "2. Declare: call ").Append(value: declare)
                .Append(value: " once with every task, one per line, written as subagent_id: task.\n");
            text.Append(value: "3. Delegate: call ").Append(value: delegateTool)
                .Append(
                    value: " for each task with its task_id, the sub-agent id and the complete task. A sub-agent sees ")
                .Append(
                    value:
                    "nothing of this conversation, so put every fact it needs (names, positions, sizes, results of ")
                .Append(value: "earlier tasks) in context.\n");
            text.Append(value: "4. Order: delegate a task that depends on another only after that one is done");
            text.Append(value: context.MaxParallelSubAgents != 1
                ? "; independent tasks may be delegated in the same turn.\n"
                : ".\n");
            if (context.SubAgents.Count > 0) AppendActionGuidance(text: text, delegateTool: delegateTool);
            text.Append(
                    value:
                    "5. Check: read every result. If done=false or ok=false, finish the work yourself now or delegate ")
                .Append(value: "what remains with the same task_id to carry its previous report and work forward. Record a takeover with ")
                .Append(value: declare).Append(value: " using task_id and resolution done_by_lead. Use abandoned to close without success. ")
                .Append(value: "For blocked_by, tell the player exactly what is needed and continue only after it is resolved. ")
                .Append(value: "Never repeat the same failing call.\n");
            text.Append(
                    value: "6. Verify: when your own tools can check the outcome (logs, a camera capture, reading the ")
                .Append(value: "state), check it before you report.\n");
            text.Append(value: "7. Report: tell the player what was done or that work is continuing.\n");
            if (context.MaxSubAgentCallsPerPlan > 0)
                text.Append(value: "This plan may start at most ").Append(value: context.MaxSubAgentCallsPerPlan)
                    .Append(value: " sub-agent runs. ");
            text.Append(value: "When a result has ok=false with error call_budget_exhausted or ")
                .Append(value: "token_budget_exhausted, finish the remaining work with your own tools.\n");
            if (context.SubAgents.Count == 0)
            {
                text.Append(value: "No sub-agents are registered: answer the player yourself.");
                return text.ToString();
            }

            if (context.HasWorldHistory) text.Append(value: WorldHistoryGuidance).Append(value: '\n');
            text.Append(value: "Sub-agents:");
            foreach (SubAgentDefinition definition in context.SubAgents)
                text.Append(value: "\n- ").Append(value: definition.Id).Append(value: ": ")
                    .Append(value: definition.Description);

            return text.ToString();
        }

        private static void AppendActionGuidance(StringBuilder text, string delegateTool)
        {
            text.Append(value: "When a new player line arrives during this turn, delegate it now with ")
                .Append(value: delegateTool)
                .Append(value: " if it is independent of the current work. Include its queue ID in the task or ")
                .Append(value: "tool arguments that act on it.\n")
                .Append(value: "For a gameplay request, take the first safe visible step promptly, or delegate that ")
                .Append(value: "step and say it started. If action is blocked, name the blocker. Verify delayed effects ")
                .Append(value: "in the running world before claiming they work. Treat live mod error notices as failed ")
                .Append(value: "verification until checked or repaired.\n");
        }
    }
}
