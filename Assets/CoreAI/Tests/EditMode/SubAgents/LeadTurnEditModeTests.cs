using System.Collections.Generic;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// What a lead turn needs to plan and delegate: the <c>declare_tasks</c> tool over the plan, the lead
    /// instructions (default and replaced), and the lead request the session builds from the host's request.
    /// </summary>
    [TestFixture]
    public sealed class LeadTurnEditModeTests
    {
        [Test]
        public void DeclareTasks_PutsEveryTaskOnThePlan_WithTheNamedSubAgent()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            OrchestrationPlan plan = session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());

            JObject result = JObject.Parse(json: session.DeclareTool.Declare(
                tasks: "1. builder: Build four walls\n- scripter: Open the gate on touch\nRaise a flag: red"));

            Assert.IsTrue(condition: (bool)result[propertyName: "ok"], message: result.ToString());
            Assert.AreEqual(expected: 3, actual: (int)result[propertyName: "total_tasks"]);
            IReadOnlyList<PlanTaskSnapshot> tasks = plan.Snapshot().Tasks;
            Assert.AreEqual(expected: "Build four walls", actual: tasks[index: 0].Title);
            Assert.AreEqual(expected: "builder", actual: tasks[index: 0].SubAgentId);
            Assert.AreEqual(expected: "Open the gate on touch", actual: tasks[index: 1].Title);
            Assert.AreEqual(expected: "scripter", actual: tasks[index: 1].SubAgentId);
            Assert.AreEqual(expected: "Raise a flag: red", actual: tasks[index: 2].Title,
                message: "A prefix that is no sub-agent id stays part of the title.");
            Assert.AreEqual(expected: "", actual: tasks[index: 2].SubAgentId);
            Assert.AreEqual(expected: PlanTaskState.Pending, actual: tasks[index: 0].State);
            Assert.AreEqual(expected: tasks[index: 0].Id,
                actual: (string)result[propertyName: "declared"][key: 0][key: "task_id"]);
        }

        [Test]
        public async Task DeclaredTaskId_IsTheTaskADelegationRuns()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan plan = session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());
            string taskId = (string)JObject.Parse(json: session.DeclareTool.Declare(tasks: "builder: Build four walls"))
                [propertyName: "declared"][key: 0][key: "task_id"];

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session,
                task: "Build four walls",
                taskId: taskId);

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: taskId, actual: result.TaskId);
            Assert.AreEqual(expected: 1, actual: plan.Snapshot().TotalTasks,
                message: "The delegation ran the declared task, not a new one.");
            Assert.AreEqual(expected: PlanTaskState.Succeeded, actual: plan.Snapshot().Tasks[index: 0].State);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "  \n \n")]
        [TestCase(arg: "builder:")]
        public void DeclareTasks_RefusesAnEmptyPlan_AndDeclaresNothing(string tasks)
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            OrchestrationPlan plan = session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());

            JObject result = JObject.Parse(json: session.DeclareTool.Declare(tasks: tasks));

            Assert.IsFalse(condition: (bool)result[propertyName: "ok"]);
            Assert.AreEqual(expected: "invalid_arguments", actual: (string)result[propertyName: "error"]);
            Assert.AreEqual(expected: 0, actual: plan.Snapshot().TotalTasks);
        }

        [Test]
        public void DeclareTasks_RefusesAPlanAboveTheCap_AndAcceptsOneAtIt()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            OrchestrationPlan plan = session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());
            List<string> lines = new();
            for (int i = 0; i < DeclareTasksTool.MaxTasksPerCall; i++) lines.Add(item: "builder: part " + i);

            JObject atCap =
                JObject.Parse(json: session.DeclareTool.Declare(tasks: string.Join(separator: "\n", values: lines)));
            lines.Add(item: "builder: one too many");
            JObject aboveCap =
                JObject.Parse(json: session.DeclareTool.Declare(tasks: string.Join(separator: "\n", values: lines)));

            Assert.IsTrue(condition: (bool)atCap[propertyName: "ok"]);
            Assert.IsFalse(condition: (bool)aboveCap[propertyName: "ok"]);
            Assert.AreEqual(expected: "invalid_arguments", actual: (string)aboveCap[propertyName: "error"]);
            Assert.AreEqual(expected: DeclareTasksTool.MaxTasksPerCall, actual: plan.Snapshot().TotalTasks,
                message: "The refused call declared nothing.");
        }

        [Test]
        public void DeclareTasks_WithoutARunningPlan_IsRefused()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());

            JObject result = JObject.Parse(json: session.DeclareTool.Declare(tasks: "builder: Build four walls"));

            Assert.IsFalse(condition: (bool)result[propertyName: "ok"]);
            Assert.AreEqual(expected: "plan_not_active", actual: (string)result[propertyName: "error"]);
        }

        [Test]
        public async Task DeclareTasks_ThroughTheMeaiBinding_ReturnsTheSameResult()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());
            Microsoft.Extensions.AI.AIFunction function = session.DeclareTool.CreateAIFunction();

            object raw = await function.InvokeAsync(arguments: new Microsoft.Extensions.AI.AIFunctionArguments(
                arguments: new Dictionary<string, object> { [key: "tasks"] = "builder: Build four walls" }));

            JObject result = JObject.Parse(json: SubAgentTestSupport.AsText(raw: raw));
            Assert.IsTrue(condition: (bool)result[propertyName: "ok"], message: result.ToString());
            Assert.AreEqual(expected: DeclareTasksTool.DefaultName, actual: function.Name);
            Assert.IsFalse(condition: session.DeclareTool.IsMutating);
        }

        [Test]
        public void DefaultLeadInstructions_NameTheToolsTheSubAgentsAndTheBudget()
        {
            string text = new DefaultLeadInstructionsProvider().BuildInstructions(context: new LeadInstructionsContext(
                subAgents: new[] { SubAgentTestSupport.Builder(), SubAgentTestSupport.Scripter() },
                delegateToolName: "delegate_task", declareToolName: "declare_tasks", maxSubAgentCallsPerPlan: 8,
                maxParallelSubAgents: 1));

            StringAssert.Contains(expected: "declare_tasks", actual: text);
            StringAssert.Contains(expected: "delegate_task", actual: text);
            StringAssert.Contains(expected: "at most 8 sub-agent runs", actual: text);
            StringAssert.DoesNotContain(expected: "at most", actual: new DefaultLeadInstructionsProvider().BuildInstructions(
                context: new LeadInstructionsContext(subAgents: new[] { SubAgentTestSupport.Builder() },
                    delegateToolName: "delegate_task", declareToolName: "declare_tasks", maxSubAgentCallsPerPlan: 0,
                    maxParallelSubAgents: 0)), message: "0 is no run cap, and the plan names none");
            StringAssert.Contains(expected: "- builder: Builds structures in the world.", actual: text);
            StringAssert.Contains(expected: "- scripter: Writes game logic in Lua.", actual: text);
            StringAssert.DoesNotContain(expected: "same turn", actual: text,
                message: "With parallelism 1 the lead is not invited to batch.");
            Assert.AreEqual(expected: text, actual: new DefaultLeadInstructionsProvider().BuildInstructions(
                    context: new LeadInstructionsContext(
                        subAgents: new[] { SubAgentTestSupport.Builder(), SubAgentTestSupport.Scripter() },
                        delegateToolName: "delegate_task", declareToolName: "declare_tasks", maxSubAgentCallsPerPlan: 8,
                        maxParallelSubAgents: 1)),
                message: "The same context gives the same text, so the lead prompt stays stable.");
        }

        [Test]
        public void DefaultLeadInstructions_InviteBatching_OnlyWhenParallelismAllowsIt()
        {
            string text = new DefaultLeadInstructionsProvider().BuildInstructions(context: new LeadInstructionsContext(
                subAgents: new[] { SubAgentTestSupport.Builder() }, delegateToolName: "delegate_task",
                declareToolName: "declare_tasks", maxSubAgentCallsPerPlan: 8, maxParallelSubAgents: 3));

            StringAssert.Contains(expected: "independent tasks may be delegated in the same turn", actual: text);
        }

        [Test]
        public void LeadRequest_KeepsTheHostRequest_AndAddsTheLeadToolsAndInstructions()
        {
            OrchestratorSession session = new(conversationId: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: new ScriptedSubAgentRunner(),
                leadInstructions: new FixedInstructions(text: "LEAD RULES"));
            OrchestrationPlan plan = session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());
            ILlmTool hostTool = new DelegateLlmTool(name: "host_tool", description: "Host tool.",
                action: (System.Func<string>)(() => "x"));
            ILlmTool staleDelegate = new DelegateLlmTool(name: DelegateTaskTool.DefaultName, description: "Stale.",
                action: (System.Func<string>)(() => "stale"));
            AiTaskRequest host = new()
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "castle",
                TraceId = "host-trace",
                RequestSystemInstructions = "Host tail.",
                RequestTools = new[] { hostTool, staleDelegate },
                AllowedToolNames = new[] { "host_tool" }
            };

            AiTaskRequest lead = session.CreateLeadRequest(hostRequest: host, plan: plan);

            Assert.AreEqual(expected: ExampleAgentRoleIds.Creator, actual: lead.RoleId);
            Assert.AreEqual(expected: "castle", actual: lead.Hint);
            Assert.AreEqual(expected: "host-trace", actual: lead.TraceId, message: "A host trace is kept.");
            Assert.AreEqual(expected: AiTaskHistoryMode.RoleDefault, actual: lead.HistoryMode,
                message: "The lead keeps its conversation.");
            Assert.AreEqual(expected: "Host tail.\n\nLEAD RULES", actual: lead.RequestSystemInstructions);
            CollectionAssert.AreEqual(expected: new[] { hostTool, session.DelegateTool, session.DeclareTool },
                actual: lead.RequestTools,
                message: "Host tools stay, and the session's own lead tools replace a stale one of the same name.");
            CollectionAssert.AreEqual(
                expected: new[] { "host_tool" },
                actual: lead.AllowedToolNames,
                message: "The caller's explicit allowlist holds after composition.");
            Assert.AreEqual(expected: 2, actual: host.RequestTools.Count,
                message: "The host's request is not modified.");
            CollectionAssert.AreEqual(expected: new[] { "host_tool" }, actual: host.AllowedToolNames);
            Assert.AreEqual(expected: "Host tail.", actual: host.RequestSystemInstructions);
        }

        [Test]
        public void SessionRegistry_HandsItsLeadInstructionsToEverySession()
        {
            OrchestratorSessionRegistry registry = new(options: new OrchestratorModeOptions(),
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: new ScriptedSubAgentRunner(),
                leadInstructions: new FixedInstructions(text: "REGISTRY RULES"));
            OrchestratorSession session = registry.GetOrCreate(conversationKey: "conversation-7");
            OrchestrationPlan plan = session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());

            AiTaskRequest lead =
                session.CreateLeadRequest(hostRequest: new AiTaskRequest { Hint = "castle" }, plan: plan);

            Assert.AreEqual(expected: "REGISTRY RULES", actual: lead.RequestSystemInstructions);
            Assert.AreEqual(expected: SubAgentTestSupport.LeadTrace, actual: lead.TraceId,
                message: "A request without a trace takes the plan's.");
        }

        private sealed class FixedInstructions : ILeadInstructionsProvider
        {
            private readonly string _text;

            public FixedInstructions(string text)
            {
                _text = text;
            }

            public string BuildInstructions(LeadInstructionsContext context)
            {
                return _text;
            }
        }
    }
}
