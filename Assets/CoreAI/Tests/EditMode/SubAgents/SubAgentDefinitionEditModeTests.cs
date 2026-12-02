using System;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>Sub-agent definitions as validated data, the registry, the mode options and the request factory.</summary>
    [TestFixture]
    public sealed class SubAgentDefinitionEditModeTests
    {
        [Test]
        public void Definition_KeepsItsDataAndDefaults()
        {
            SubAgentDefinition definition = new(id: " builder ", roleId: " Builder ", description: " Builds things. ",
                allowedToolNames: new[] { " world_command ", "world_command", "memory" });

            Assert.AreEqual(expected: "builder", actual: definition.Id);
            Assert.AreEqual(expected: "Builder", actual: definition.RoleId);
            Assert.AreEqual(expected: "Builds things.", actual: definition.Description);
            CollectionAssert.AreEqual(expected: new[] { "world_command", "memory" },
                actual: definition.AllowedToolNames);
            Assert.AreEqual(expected: "", actual: definition.RoutingProfileId);
            Assert.IsNull(anObject: definition.MaxOutputTokens);
            Assert.AreEqual(expected: SubAgentDefinition.DefaultMaxToolCallRoundtrips,
                actual: definition.MaxToolCallRoundtrips);
            Assert.AreEqual(expected: SubAgentDefinition.DefaultMaxResultChars, actual: definition.MaxResultChars);
            Assert.AreEqual(expected: SubAgentDefinition.DefaultDeadline, actual: definition.Deadline);
            Assert.IsTrue(condition: definition.AllowsTool(toolName: "memory"));
            Assert.IsFalse(condition: definition.AllowsTool(toolName: "execute_lua"));
        }

        [Test]
        public void Definition_NullAllowlist_MeansNoTools_NotEveryTool()
        {
            SubAgentDefinition definition = new(id: "talker", roleId: "SmartChat", description: "Talks.",
                allowedToolNames: null);

            Assert.AreEqual(expected: 0, actual: definition.AllowedToolNames.Count);
            AiTaskRequest request = SubAgentRequestFactory.Create(definition: definition, task: "say hi", context: "",
                parent: SubAgentTestSupport.Parent(), planId: "plan", taskId: "t1", attempt: 1);
            SubAgentToolCallGate gate = (SubAgentToolCallGate)request.ToolCallGate;
            Assert.IsEmpty(collection: gate.CallableToolNames,
                message: "the role's tools are offered (the shared start); every call is refused");
            Assert.IsNotNull(anObject: gate.Check(toolName: "memory"));
            AiTaskRequest reduced = SubAgentRequestFactory.Create(definition: definition, task: "say hi", context: "",
                parent: SubAgentTestSupport.Parent(), planId: "plan", taskId: "t1", attempt: 1,
                toolSet: SubAgentToolSet.Reduced);
            Assert.IsNotNull(anObject: reduced.AllowedToolNames,
                message: "A null allowlist would offer every tool of the role.");
            Assert.AreEqual(expected: 0, actual: reduced.AllowedToolNames.Length);
        }

        [TestCase(arg: "delegate_task")]
        [TestCase(arg: "Delegate_Task")]
        [TestCase(arg: " delegate_task ")]
        public void Definition_RefusesTheDelegateToolInItsAllowlist(string toolName)
        {
            ArgumentException error = Assert.Throws<ArgumentException>(() =>
                new SubAgentDefinition(id: "builder", roleId: "Builder", description: "Builds.",
                    allowedToolNames: new[] { "world_command", toolName }));

            StringAssert.Contains(expected: "delegate", actual: error.Message);
        }

        [Test]
        public void Registry_RefusesARenamedDelegateToolInAnAllowlist()
        {
            SubAgentRegistry registry = new(definitions: null, delegateToolName: "hand_off");
            SubAgentDefinition sneaky = new(id: "builder", roleId: "Builder", description: "Builds.",
                allowedToolNames: new[] { "hand_off" });

            Assert.Throws<ArgumentException>(() => registry.Register(definition: sneaky));
            Assert.AreEqual(expected: 0, actual: registry.Definitions.Count);
        }

        [Test]
        public void Factory_DropsARenamedDelegateToolFromTheRequest()
        {
            SubAgentDefinition definition = new(id: "builder", roleId: "Builder", description: "Builds.",
                allowedToolNames: new[] { "hand_off", "world_command" });

            AiTaskRequest request = SubAgentRequestFactory.Create(definition: definition, task: "build", context: "",
                parent: SubAgentTestSupport.Parent(), planId: "plan", taskId: "t1", attempt: 1,
                delegateToolName: "hand_off");

            CollectionAssert.AreEquivalent(expected: new[] { "world_command" },
                actual: ((SubAgentToolCallGate)request.ToolCallGate).CallableToolNames);
            Assert.IsNotNull(anObject: request.ToolCallGate.Check(toolName: "hand_off"));
            CollectionAssert.AreEqual(expected: new[] { "world_command" }, actual: SubAgentRequestFactory.Create(
                definition: definition, task: "build", context: "", parent: SubAgentTestSupport.Parent(),
                planId: "plan", taskId: "t1", attempt: 1, delegateToolName: "hand_off",
                toolSet: SubAgentToolSet.Reduced).AllowedToolNames);
        }

        [TestCase(arg: "")]
        [TestCase(arg: "has space")]
        [TestCase(arg: "slash/id")]
        public void Definition_RefusesAnInvalidId(string id)
        {
            Assert.Throws<ArgumentException>(() =>
                new SubAgentDefinition(id: id, roleId: "Builder", description: "Builds.", allowedToolNames: null));
        }

        [Test]
        public void Definition_RefusesMissingRoleDescriptionAndBadCaps()
        {
            Assert.Throws<ArgumentException>(() =>
                new SubAgentDefinition(id: "a", roleId: " ", description: "d", allowedToolNames: null));
            Assert.Throws<ArgumentException>(() =>
                new SubAgentDefinition(id: "a", roleId: "r", description: " ", allowedToolNames: null));
            Assert.Throws<ArgumentException>(() =>
                new SubAgentDefinition(id: "a", roleId: "r", description: "d", allowedToolNames: new[] { " " }));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new SubAgentDefinition(id: "a", roleId: "r", description: "d", allowedToolNames: null,
                    maxOutputTokens: -1));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new SubAgentDefinition(id: "a", roleId: "r", description: "d", allowedToolNames: null,
                    maxToolCallRoundtrips: -1));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new SubAgentDefinition(id: "a", roleId: "r", description: "d", allowedToolNames: null,
                    maxResultChars: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new SubAgentDefinition(id: "a", roleId: "r", description: "d", allowedToolNames: null,
                    deadline: TimeSpan.Zero));
        }

        [Test]
        public void Registry_LooksUpCaseInsensitively_AndRefusesDuplicates()
        {
            SubAgentRegistry registry = new(definitions: new[] { SubAgentTestSupport.Builder() });

            Assert.IsTrue(condition: registry.TryGet(id: "BUILDER", definition: out SubAgentDefinition found));
            Assert.AreEqual(expected: "builder", actual: found.Id);
            Assert.Throws<ArgumentException>(() =>
                registry.Register(definition: new SubAgentDefinition(id: "Builder", roleId: "Builder",
                    description: "Again.", allowedToolNames: null)));
            Assert.IsTrue(condition: registry.Remove(id: "builder"));
            Assert.IsFalse(condition: registry.TryGet(id: "builder", definition: out _));
            Assert.IsFalse(condition: registry.Remove(id: "builder"));
        }

        [Test]
        public void Options_AreOffByDefault_WithNoParallelCap_SixteenAtOnce_DepthOne_SameAsLead()
        {
            OrchestratorModeOptions options = new();

            Assert.IsFalse(condition: options.Enabled, message: "Orchestrator mode is opt-in.");
            Assert.AreEqual(expected: 0, actual: options.MaxParallelSubAgents, message: "no cap on parallel requests");
            Assert.AreEqual(expected: 16, actual: options.MaxTeamMembers, message: "16 sub-agents at once, every depth");
            Assert.AreEqual(expected: 1, actual: options.MaxSubAgentDepth);
            Assert.AreEqual(expected: 0, actual: options.MaxSubAgentsPerSubAgent,
                message: "no per-parent limit by default: the one limit by count is the 16 of the tree");
            Assert.AreEqual(expected: 64, actual: options.MaxSubAgentCallsPerPlan,
                message: "a runaway guard out of the way: one message reaches all sixteen with their continuations");
            Assert.AreEqual(expected: SubAgentToolSet.SameAsLead, actual: options.SubAgentToolSet);
            Assert.AreEqual(expected: DelegateTaskTool.DefaultName, actual: options.DelegateToolName);
            OrchestrationBudget budget = options.CreateBudget();
            Assert.AreEqual(expected: options.MaxSubAgentCallsPerPlan, actual: budget.MaxSubAgentCalls);
            Assert.AreEqual(expected: 0, actual: budget.MaxTotalTokens);
            Assert.AreEqual(expected: 0, actual: budget.MaxParallelSubAgents);
        }

        [Test]
        public void Options_ClampOutOfRangeBudgetValues()
        {
            OrchestratorModeOptions options = new()
            {
                MaxSubAgentCallsPerPlan = -2,
                MaxTokensPerPlan = -5,
                MaxParallelSubAgents = -3
            };

            OrchestrationBudget budget = options.CreateBudget();

            Assert.AreEqual(expected: 0, actual: budget.MaxSubAgentCalls, message: "below zero reads as no cap");
            Assert.AreEqual(expected: 0, actual: budget.MaxTotalTokens);
            Assert.AreEqual(expected: 0, actual: budget.MaxParallelSubAgents, message: "below zero reads as no cap");
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new OrchestrationBudget(maxSubAgentCalls: -1, maxTotalTokens: 0, maxParallelSubAgents: 1));
        }

        [Test]
        public void Factory_WithoutALeadTraceOrScope_StillIsolatesTheRun()
        {
            ActorContext actor = SubAgentTestSupport.Actor();
            SubAgentParentContext parent = new(leadRoleId: ExampleAgentRoleIds.Creator, leadTraceId: "",
                leadCancellationScope: "", actorContext: actor);

            AiTaskRequest request = SubAgentRequestFactory.Create(definition: SubAgentTestSupport.Builder(),
                task: "build", context: "",
                parent: parent, planId: "plan-9", taskId: "t2", attempt: 3);

            Assert.AreEqual(expected: "sub.plan-9.t2.3", actual: request.TraceId);
            Assert.AreEqual(expected: "orchestrator/plan-9/sub/t2.3", actual: request.CancellationScope);
            Assert.AreEqual(expected: "build", actual: request.Hint);
        }

        [Test]
        public void SourceTag_RecognisesSubAgentTurnsAndTheirDerivedTags()
        {
            Assert.IsTrue(condition: SubAgentRequestFactory.IsSubAgentSourceTag(sourceTag: "SubAgent"));
            Assert.IsTrue(condition: SubAgentRequestFactory.IsSubAgentSourceTag(sourceTag: "SubAgent:lua_repair"));
            Assert.IsFalse(condition: SubAgentRequestFactory.IsSubAgentSourceTag(sourceTag: "Chat"));
            Assert.IsFalse(condition: SubAgentRequestFactory.IsSubAgentSourceTag(sourceTag: "SubAgentish"));
            Assert.IsFalse(condition: SubAgentRequestFactory.IsSubAgentSourceTag(sourceTag: null));
        }

        [Test]
        public void ErrorCodes_HaveStableWireNames()
        {
            Assert.AreEqual(expected: "call_budget_exhausted",
                actual: SubAgentErrorCodes.ToWireName(code: SubAgentErrorCode.CallBudgetExhausted));
            Assert.AreEqual(expected: "token_budget_exhausted",
                actual: SubAgentErrorCodes.ToWireName(code: SubAgentErrorCode.TokenBudgetExhausted));
            Assert.AreEqual(expected: "nested_delegation_refused",
                actual: SubAgentErrorCodes.ToWireName(code: SubAgentErrorCode.NestedDelegation));
            Assert.AreEqual(expected: "plan_cancelled",
                actual: SubAgentErrorCodes.ToWireName(code: SubAgentErrorCode.PlanCancelled));
            Assert.AreEqual(expected: "deadline_exceeded",
                actual: SubAgentErrorCodes.ToWireName(code: SubAgentErrorCode.DeadlineExceeded));
            foreach (SubAgentErrorCode code in Enum.GetValues(enumType: typeof(SubAgentErrorCode)))
                StringAssert.IsMatch(pattern: "^[a-z_]+$", actual: SubAgentErrorCodes.ToWireName(code: code));
        }
    }
}
