using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// A request naming a role nothing defines fails loudly, naming the id and how to register it, and never reaches
    /// the model; a request without a role is the Agent's; a registered role, a provider prompt or a per-request
    /// prompt defines a role.
    /// </summary>
    public sealed class UnknownRoleRefusalEditModeTests
    {
        private static (AiOrchestrator Orchestrator, AgentRoleTestHarness.CapturingLlmClient Llm) Compose(
            AgentMemoryPolicy policy = null)
        {
            AgentRoleTestHarness.CapturingLlmClient llm = new();
            AiOrchestrator orchestrator = AgentRoleTestHarness.BuildOrchestrator(llm: llm,
                policy: policy ?? new AgentMemoryPolicy(), systemPrompts: new BuiltInDefaultAgentSystemPromptProvider());
            return (orchestrator, llm);
        }

        [Test]
        public async Task ARemovedRoleId_FailsLoudly_AndNamesHowToRegisterIt()
        {
            (AiOrchestrator orchestrator, AgentRoleTestHarness.CapturingLlmClient llm) = Compose();
            using LogCapture log = new();

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { RoleId = "Wizard", Hint = "build a house" },
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: log.HasError(text: "Unknown agent role 'Wizard'"), message: "the refusal is logged");

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.InvalidRequest, actual: result.ErrorCode);
            StringAssert.Contains(expected: "Unknown agent role 'Wizard'", actual: result.Error);
            StringAssert.Contains(expected: "new AgentBuilder(\"Wizard\")", actual: result.Error);
            StringAssert.Contains(expected: "ApplyRoleDefinition", actual: result.Error);
            StringAssert.Contains(expected: "Built-in roles: Agent", actual: result.Error);
            Assert.IsEmpty(collection: llm.Requests, message: "no silent fallback: the model is never asked");
        }

        [Test]
        public async Task AMiscasedRoleId_FailsWithTheKnownSpelling()
        {
            (AiOrchestrator orchestrator, _) = Compose();
            using LogCapture log = new();

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { RoleId = "agent", Hint = "hi" }, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: log.HasError(text: "did you mean 'Agent'"), message: "the refusal is logged");

            Assert.IsFalse(condition: result.Ok);
            StringAssert.Contains(expected: "did you mean 'Agent'", actual: result.Error);
        }

        [Test]
        public async Task TheStreamingPath_EndsWithTheSameRefusal()
        {
            (AiOrchestrator orchestrator, AgentRoleTestHarness.CapturingLlmClient llm) = Compose();
            using LogCapture log = new();
            List<LlmStreamChunk> chunks = new();

            await foreach (LlmStreamChunk chunk in orchestrator.RunStreamingAsync(
                               task: new AiTaskRequest { RoleId = "Gardener", Hint = "hi" },
                               cancellationToken: CancellationToken.None))
                chunks.Add(item: chunk);

            LlmStreamChunk last = chunks[index: chunks.Count - 1];
            Assert.IsTrue(condition: last.IsDone);
            StringAssert.Contains(expected: "Unknown agent role 'Gardener'", actual: last.Error);
            Assert.IsTrue(condition: log.HasError(text: "Unknown agent role 'Gardener'"), message: "the refusal is logged");
            Assert.IsEmpty(collection: llm.Requests);
        }

        [Test]
        public async Task ARequestWithoutARole_IsTheAgents()
        {
            (AiOrchestrator orchestrator, AgentRoleTestHarness.CapturingLlmClient llm) = Compose();

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { Hint = "hi" }, cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: BuiltInAgentRoleIds.Agent, actual: llm.LastRequest.AgentRoleId);
        }

        [Test]
        public async Task ARegisteredRole_APromptOrAPerRequestPrompt_DefinesTheRole()
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(definition: new RoleDefinition(id: "Blacksmith"));
            (AiOrchestrator orchestrator, AgentRoleTestHarness.CapturingLlmClient llm) = Compose(policy: policy);

            Assert.IsTrue(condition: (await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { RoleId = "Blacksmith", Hint = "forge" },
                cancellationToken: CancellationToken.None)).Ok, message: "an empty definition registers a role");
            Assert.IsTrue(condition: (await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { RoleId = ExampleAgentRoleIds.Creator, Hint = "build" },
                cancellationToken: CancellationToken.None)).Ok, message: "a provider prompt defines the role");
            Assert.IsTrue(condition: (await orchestrator.RunTaskResultAsync(
                    task: new AiTaskRequest { RoleId = "OneOff", SystemPrompt = "You sort loot.", Hint = "sort" },
                    cancellationToken: CancellationToken.None)).Ok,
                message: "a request that brings its own prompt defines its one-off role");
            Assert.AreEqual(expected: 3, actual: llm.Requests.Count);
        }

        [Test]
        public void IsRoleConfigured_FollowsWhatTheGameRegisters()
        {
            AgentMemoryPolicy policy = new();

            Assert.IsTrue(condition: policy.IsRoleConfigured(roleId: BuiltInAgentRoleIds.Agent));
            Assert.IsFalse(condition: policy.IsRoleConfigured(roleId: "Shopkeeper"));
            policy.AddToolForRole(roleId: "Shopkeeper", tool: AgentRoleTestHarness.Stub(name: "get_inventory"));
            Assert.IsTrue(condition: policy.IsRoleConfigured(roleId: "Shopkeeper"));
        }

        [Test]
        public async Task TheMigrationLine_KeepsAnAgentUnderAnOldName()
        {
            AgentMemoryPolicy policy = new();
            policy.AddToolToProfile(profileId: BuiltInToolProfileIds.LuaBuilder,
                tool: AgentRoleTestHarness.Stub(name: "execute_lua"));
            policy.ApplyRoleDefinition(
                definition: BuiltInRoleDefinitions.CreateAs(roleId: BuiltInAgentRoleIds.Agent, newId: "OldName"));
            (AiOrchestrator orchestrator, AgentRoleTestHarness.CapturingLlmClient llm) = Compose(policy: policy);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(
                task: new AiTaskRequest { RoleId = "OldName", Hint = "build" },
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Ok);
            StringAssert.Contains(expected: "You are the Agent", actual: llm.LastRequest.SystemPrompt);
            CollectionAssert.Contains(collection: AgentRoleTestHarness.ToolNames(request: llm.LastRequest),
                actual: "execute_lua");
        }
    }
}
