using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Newcomer audit items A7 (<see cref="AgentMode"/> carried into the prepared role behind
    /// <see cref="AgentBuilder.WithModeEnforcement"/>, warnings meanwhile) and A9 (a build before CoreAI starts is
    /// queued; an unconfigured role warns once).
    /// </summary>
    public sealed class AgentModeAndPendingBuildEditModeTests
    {
        [SetUp]
        public void SetUp()
        {
            CoreAIAgent.Reset();
            AgentBuilder.ClearPendingBuilds();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAIAgent.Reset();
            AgentBuilder.ClearPendingBuilds();
        }

        private static AgentBuilder ChatOnlyWithTools(string roleId)
        {
            return new AgentBuilder(roleId: roleId) { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "You are a storyteller.")
                .WithMode(mode: AgentMode.ChatOnly)
                .WithMemory()
                .WithTool(tool: AgentRoleTestHarness.Stub(name: "roll_dice"));
        }

        [Test]
        public void ChatOnly_WithoutEnforcement_StillOffersItsTools_AndWarns()
        {
            AgentMemoryPolicy policy = new();
            AgentBuilder builder = ChatOnlyWithTools(roleId: "Storyteller");

            builder.BuildDetached().ApplyToPolicy(policy: policy);

            CollectionAssert.AreEquivalent(expected: new[] { "memory", "roll_dice" },
                actual: AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: "Storyteller")),
                message: "this release keeps today's behaviour unless the mode is enforced");
            Assert.IsTrue(condition: builder.ValidateOnBuild().Any(issue =>
                issue.Code == AgentBuilderIssueCode.ChatOnlyModeOffersTools));
            Assert.IsFalse(condition: policy.TryGetEnforcedMode(roleId: "Storyteller", mode: out _));
        }

        [Test]
        public async Task ChatOnly_Enforced_SendsNoTools_EvenAfterALaterAddToolForRole()
        {
            AgentMemoryPolicy policy = new();
            AgentBuilder builder = ChatOnlyWithTools(roleId: "Storyteller").WithModeEnforcement();
            builder.BuildDetached().ApplyToPolicy(policy: policy);
            policy.AddToolForRole(roleId: "Storyteller", tool: AgentRoleTestHarness.Stub(name: "late_tool"));
            AgentRoleTestHarness.CapturingLlmClient llm = new();

            await AgentRoleTestHarness.BuildOrchestrator(llm: llm, policy: policy).RunTaskAsync(
                task: new AiTaskRequest { RoleId = "Storyteller", Hint = "tell me a tale" },
                cancellationToken: CancellationToken.None);

            Assert.IsEmpty(collection: AgentRoleTestHarness.ToolNames(request: llm.LastRequest));
            Assert.IsEmpty(collection: policy.GetToolsForRole(roleId: "Storyteller"));
            Assert.IsTrue(condition: policy.TryGetEnforcedMode(roleId: "Storyteller", mode: out AgentMode mode));
            Assert.AreEqual(expected: AgentMode.ChatOnly, actual: mode);
            Assert.IsFalse(condition: builder.ValidateOnBuild().Any(issue =>
                    issue.Code == AgentBuilderIssueCode.ChatOnlyModeOffersTools),
                message: "an enforced mode has nothing to warn about");
        }

        [Test]
        public void ToolsOnly_WithoutEnforcement_KeepsHistory_AndWarns()
        {
            AgentBuilder builder = new AgentBuilder(roleId: "Auditor") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Audit.")
                .WithMode(mode: AgentMode.ToolsOnly)
                .WithTool(tool: AgentRoleTestHarness.Stub(name: "scan"));

            Assert.IsTrue(condition: builder.BuildDetached().WithChatHistory);
            Assert.IsTrue(condition: builder.ValidateOnBuild().Any(issue =>
                issue.Code == AgentBuilderIssueCode.ToolsOnlyModeKeepsChatHistory));
        }

        [Test]
        public async Task ToolsOnly_Enforced_SendsNoChatHistory()
        {
            AgentMemoryPolicy policy = new();
            new AgentBuilder(roleId: "Auditor") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Audit.")
                .WithMode(mode: AgentMode.ToolsOnly)
                .WithModeEnforcement()
                .WithTool(tool: AgentRoleTestHarness.Stub(name: "scan"))
                .BuildDetached()
                .ApplyToPolicy(policy: policy);
            InMemoryAgentMemoryStore memory = new();
            AgentRoleTestHarness.CapturingLlmClient llm = new();
            AiOrchestrator orchestrator =
                AgentRoleTestHarness.BuildOrchestrator(llm: llm, policy: policy, memory: memory);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Auditor", Hint = "first" });
            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Auditor", Hint = "second" });

            Assert.IsFalse(condition: policy.GetRoleConfig(roleId: "Auditor").WithChatHistory);
            Assert.AreEqual(expected: 0, actual: AgentRoleTestHarness.HistoryTurnCount(request: llm.LastRequest));
            CollectionAssert.Contains(collection: AgentRoleTestHarness.ToolNames(request: llm.LastRequest),
                actual: "scan");
        }

        [Test]
        public async Task ToolsOnly_Enforced_WithExplicitHistory_KeepsIt()
        {
            AgentMemoryPolicy policy = new();
            new AgentBuilder(roleId: "Auditor") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Audit.")
                .WithMode(mode: AgentMode.ToolsOnly)
                .WithModeEnforcement()
                .WithChatHistory()
                .WithTool(tool: AgentRoleTestHarness.Stub(name: "scan"))
                .BuildDetached()
                .ApplyToPolicy(policy: policy);
            InMemoryAgentMemoryStore memory = new();
            AgentRoleTestHarness.CapturingLlmClient llm = new();
            AiOrchestrator orchestrator =
                AgentRoleTestHarness.BuildOrchestrator(llm: llm, policy: policy, memory: memory);

            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Auditor", Hint = "first" });
            await orchestrator.RunTaskAsync(task: new AiTaskRequest { RoleId = "Auditor", Hint = "second" });

            Assert.Greater(arg1: AgentRoleTestHarness.HistoryTurnCount(request: llm.LastRequest), arg2: 0,
                message: "negative twin: an explicit WithChatHistory wins over the ToolsOnly default");
        }

        [Test]
        public void ToolsAndChat_IsUntouchedByEnforcement()
        {
            AgentMemoryPolicy policy = new();
            new AgentBuilder(roleId: "Helper") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Help.")
                .WithModeEnforcement()
                .WithMemory()
                .WithTool(tool: AgentRoleTestHarness.Stub(name: "lookup"))
                .BuildDetached()
                .ApplyToPolicy(policy: policy);

            CollectionAssert.AreEquivalent(expected: new[] { "memory", "lookup" },
                actual: AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: "Helper")));
            Assert.IsTrue(condition: policy.GetRoleConfig(roleId: "Helper").WithChatHistory);
        }

        [Test]
        public void BuildBeforeCoreAiStarts_IsQueued_AndAppliedOnInitialisation()
        {
            AgentConfig blacksmith = new AgentBuilder(roleId: "Blacksmith") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "You are a blacksmith.")
                .WithTool(tool: AgentRoleTestHarness.Stub(name: "forge"))
                .Build();
            Assert.AreEqual(expected: 1, actual: AgentBuilder.PendingBuildCount);
            AgentMemoryPolicy policy = new();
            Assert.IsFalse(condition: policy.HasRole(roleId: "Blacksmith"));

            Assert.AreEqual(expected: 1, actual: AgentBuilder.ApplyPendingBuilds(policy: policy));

            Assert.AreEqual(expected: 0, actual: AgentBuilder.PendingBuildCount);
            Assert.IsTrue(condition: policy.HasRole(roleId: blacksmith.RoleId));
            CollectionAssert.AreEqual(expected: new[] { "forge" },
                actual: AgentRoleTestHarness.ToolNames(tools: policy.GetToolsForRole(roleId: "Blacksmith")));
            Assert.IsTrue(
                condition: policy.TryGetAdditionalSystemPrompt(roleId: "Blacksmith", prompt: out string prompt));
            Assert.AreEqual(expected: "You are a blacksmith.", actual: prompt);
            Assert.AreEqual(expected: 0, actual: AgentBuilder.ApplyPendingBuilds(policy: new AgentMemoryPolicy()),
                message: "the queue drains once");
        }

        [Test]
        public void LaterBuildForTheSameRole_ReplacesTheQueuedOne()
        {
            new AgentBuilder(roleId: "Blacksmith") { SuppressBuildWarnings = true }.WithSystemPrompt(prompt: "old")
                .Build();
            new AgentBuilder(roleId: "Guard") { SuppressBuildWarnings = true }.WithSystemPrompt(prompt: "guard")
                .Build();
            new AgentBuilder(roleId: " Blacksmith ") { SuppressBuildWarnings = true }.WithSystemPrompt(prompt: "new")
                .Build();
            AgentMemoryPolicy policy = new();

            Assert.AreEqual(expected: 2, actual: AgentBuilder.ApplyPendingBuilds(policy: policy));

            Assert.IsTrue(
                condition: policy.TryGetAdditionalSystemPrompt(roleId: "Blacksmith", prompt: out string prompt));
            Assert.AreEqual(expected: "new", actual: prompt);
            Assert.IsTrue(condition: policy.HasRole(roleId: "Guard"));
        }

        [Test]
        public void ClearPendingBuilds_DropsTheQueue()
        {
            new AgentBuilder(roleId: "Blacksmith") { SuppressBuildWarnings = true }.WithSystemPrompt(prompt: "x")
                .Build();

            AgentBuilder.ClearPendingBuilds();

            Assert.AreEqual(expected: 0, actual: AgentBuilder.PendingBuildCount);
            AgentMemoryPolicy policy = new();
            Assert.AreEqual(expected: 0, actual: AgentBuilder.ApplyPendingBuilds(policy: policy));
            Assert.IsFalse(condition: policy.HasRole(roleId: "Blacksmith"));
        }

        [Test]
        public void BuildAfterCoreAiStarts_IsAppliedAtOnce_NotQueued()
        {
            AgentMemoryPolicy policy = new();
            CoreAIAgent.Initialize(orchestrator: null, policy: policy, memoryStore: null);

            new AgentBuilder(roleId: "Blacksmith") { SuppressBuildWarnings = true }.WithSystemPrompt(prompt: "x")
                .Build();

            Assert.AreEqual(expected: 0, actual: AgentBuilder.PendingBuildCount);
            Assert.IsTrue(condition: policy.HasRole(roleId: "Blacksmith"));
        }

        [Test]
        public void UnconfiguredRole_WarnsOnce_AndPointsAtTheQueuedBuild()
        {
            AgentMemoryPolicy policy = new();
            AgentRoleTestHarness.RecordingLog log = new();
            policy.DiagnosticsLog = log;
            new AgentBuilder(roleId: "Blacksmith") { SuppressBuildWarnings = true }.WithSystemPrompt(prompt: "x")
                .Build();

            policy.GetToolsForRole(roleId: "Blacksmith");
            policy.GetToolsForRole(roleId: "Blacksmith");

            Assert.AreEqual(expected: 1, actual: log.Warnings.Count,
                message: string.Join(separator: "\n", values: log.Warnings));
            StringAssert.Contains(expected: "'Blacksmith'", actual: log.Warnings[index: 0]);
            StringAssert.Contains(expected: "queued", actual: log.Warnings[index: 0]);
        }

        [Test]
        public void MiscasedRole_WarnsWithTheKnownSpelling()
        {
            AgentMemoryPolicy policy = new();
            AgentRoleTestHarness.RecordingLog log = new();
            policy.DiagnosticsLog = log;

            policy.GetToolsForRole(roleId: "smartchat");

            Assert.AreEqual(expected: 1, actual: log.Warnings.Count);
            StringAssert.Contains(expected: "did you mean 'SmartChat'", actual: log.Warnings[index: 0]);
        }

        [Test]
        public void ConfiguredRoles_DoNotWarn()
        {
            AgentMemoryPolicy policy = new();
            AgentRoleTestHarness.RecordingLog log = new();
            policy.DiagnosticsLog = log;
            policy.AddToolForRole(roleId: "ToolOnlyHostRole", tool: AgentRoleTestHarness.Stub(name: "game_state"));
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "DefinedRole"));

            foreach (string roleId in BuiltInAgentRoleIds.AllBuiltInRoles
                         .Concat(second: new[]
                             { "ToolOnlyHostRole", "DefinedRole", BuiltInAgentRoleIds.ContextCompactionAux, "" }))
                policy.GetToolsForRole(roleId: roleId);

            Assert.IsEmpty(collection: log.Warnings, message: string.Join(separator: "\n", values: log.Warnings));
        }
    }
}
