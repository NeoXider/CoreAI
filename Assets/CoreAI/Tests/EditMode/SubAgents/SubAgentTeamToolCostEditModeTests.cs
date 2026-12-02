using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// What Team style adds to every request of the chat agent, counted the way <c>PROMPT_TOKEN_COSTS.md</c> counts
    /// (<see cref="PromptTokenCostMeter"/>, provider tool JSON): the four tool definitions with the shipped default
    /// sub-agent (the universal worker) in the roster and the instruction block, pinned under a budget, every description short, and
    /// nothing at all with the mode off. The Plan-style pair and a one-tool <c>action</c> variant are measured on the
    /// same meter for the design note's comparison.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentTeamToolCostEditModeTests
    {
        /// <summary>Most tokens the four definitions may add per request (with the shipped default sub-agent).</summary>
        public const int MaxTeamToolTokens = 600;

        /// <summary>Most tokens the Team-style instruction block may add per request.</summary>
        public const int MaxTeamInstructionTokens = 220;

        /// <summary>
        /// Longest contract text one tool may have (without the host's sub-agent roster); the how-to lives in the
        /// instructions.
        /// </summary>
        public const int MaxDescriptionChars = 250;

        [Test]
        public void TeamControls_StayWithinTheirTokenBudget_AndTheModeOffCostsNothing()
        {
            PromptTokenCostMeter meter = new();
            OrchestratorSession session = new(conversationId: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: ShippedDefaults()),
                subAgentRunner: new ScriptedSubAgentRunner());
            int tools = 0;
            foreach (ILlmTool tool in session.TeamTools)
            {
                int cost = meter.CountTool(tool: tool);
                tools += cost;
                TestContext.Out.WriteLine(
                    value: $"{tool.Name}: {cost} tokens, description {tool.Description.Length} chars");
            }

            OrchestratorSession bare = new(conversationId: "conversation-2", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(),
                subAgentRunner: new ScriptedSubAgentRunner());
            foreach (ILlmTool tool in bare.TeamTools)
                // WHY without the roster: the sub-agent descriptions are the host's data; the pin is on the contract.
                Assert.LessOrEqual(arg1: tool.Description.Length, arg2: MaxDescriptionChars, message: tool.Name);

            AiTaskRequest host = new() { Hint = "hello", RequestSystemInstructions = "" };
            AiTaskRequest team = session.CreateTeamLeadRequest(hostRequest: host);
            int instructions = meter.CountText(text: team.RequestSystemInstructions);
            int planTools = meter.CountTool(tool: session.DelegateTool) + meter.CountTool(tool: session.DeclareTool);
            int planInstructions = meter.CountText(text: new DefaultLeadInstructionsProvider().BuildInstructions(
                context: new LeadInstructionsContext(subAgents: ShippedDefaults(), delegateToolName: "delegate_task",
                    declareToolName: "declare_tasks", maxSubAgentCallsPerPlan: 8, maxParallelSubAgents: 1)));
            int oneTool = meter.CountText(text: OneToolVariantJson());

            TestContext.Out.WriteLine(
                value: $"Team style: tools {tools}, instructions {instructions}, total {tools + instructions}");
            TestContext.Out.WriteLine(value: $"Plan style: tools {planTools}, instructions {planInstructions}");
            TestContext.Out.WriteLine(value: $"One tool with an action field (same texts): {oneTool}");
            Assert.LessOrEqual(arg1: tools, arg2: MaxTeamToolTokens);
            Assert.LessOrEqual(arg1: instructions, arg2: MaxTeamInstructionTokens);

            OrchestratorChatDriver driver = new(sessions: new OrchestratorSessionRegistry(
                options: new OrchestratorModeOptions { Enabled = true },
                subAgents: new SubAgentRegistry(definitions: ShippedDefaults()),
                subAgentRunner: new ScriptedSubAgentRunner())) { IsActive = false };
            AiTaskRequest off = new() { Hint = "hello", SourceTag = OrchestratorChatDriver.ChatSourceTag };
            LeadTurn offTurn = driver
                .BeginTurnAsync(request: off, cancellationToken: System.Threading.CancellationToken.None).Result;
            Assert.AreSame(expected: off, actual: offTurn.Request,
                message: "With the mode off the request is the caller's own: zero tokens.");
            Assert.IsNull(anObject: offTurn.Request.RequestTools);
        }

        /// <summary>The default sub-agent with the text <c>CoreAiDefaultSubAgents</c> ships: the one universal worker.</summary>
        private static SubAgentDefinition[] ShippedDefaults()
        {
            return new[]
            {
                new SubAgentDefinition(id: "worker", roleId: BuiltInAgentRoleIds.Agent,
                    description:
                    "Does one whole job in the background with the Lua tools: builds and scripts the world, writes or " +
                    "fixes a mod. Give it every fact it needs (sizes, places, names), e.g. 'make the door at the spawn " +
                    "open when a player touches it'.",
                    allowedToolNames: new[] { "execute_lua" })
            };
        }

        /// <summary>The same contract as one function with an <c>action</c> field, for the comparison only.</summary>
        private static string OneToolVariantJson()
        {
            List<string> roster = new();
            foreach (SubAgentDefinition definition in ShippedDefaults())
                roster.Add(item: "- " + definition.Id + ": " + definition.Description);

            string description = "Control your background sub-agents. action=start: start one on a big job (needs " +
                                 "subagent, task); returns its name at once; it sees nothing of this chat. " +
                                 "action=send: message one (needs agent, message); a working one gets it at its next " +
                                 "step, a finished one continues. action=read: list them, or with agent its state and " +
                                 "output after cursor. action=stop: stop one (needs agent); returns its last answer. " +
                                 "You are told when one finishes. Types:\\n" +
                                 string.Join(separator: "\\n", values: roster);
            return "[{\"type\":\"function\",\"function\":{\"name\":\"agents\",\"description\":\"" + description +
                   "\",\"parameters\":{\"type\":\"object\",\"properties\":{" +
                   "\"action\":{\"type\":\"string\",\"description\":\"start, send, read or stop.\"}," +
                   "\"subagent\":{\"type\":\"string\",\"description\":\"start: sub-agent type.\"}," +
                   "\"task\":{\"type\":\"string\",\"description\":\"start: the whole job with every fact it needs.\"}," +
                   "\"label\":{\"type\":\"string\",\"description\":\"start: optional short title.\"}," +
                   "\"agent\":{\"type\":\"string\",\"description\":\"send, read, stop: sub-agent name.\"}," +
                   "\"message\":{\"type\":\"string\",\"description\":\"send: what to tell it.\"}," +
                   "\"cursor\":{\"type\":\"integer\",\"description\":\"read: cursor from your last read.\"}}," +
                   "\"required\":[\"action\"]}}}]";
        }
    }
}
