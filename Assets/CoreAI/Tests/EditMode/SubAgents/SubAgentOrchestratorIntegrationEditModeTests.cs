using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// A delegation run by the real <see cref="AiOrchestrator"/> over a scripted provider: the provider request a
    /// sub-agent produces carries no lead history and never offers the delegate tool, even when a host
    /// registered it on the sub-agent's role by mistake.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentOrchestratorIntegrationEditModeTests
    {
        private const string LeadHistoryMarker = "LEAD-HISTORY-MARKER";

        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>WHY: the orchestrator resumes on the captured context; the fixture runs it inline.</summary>
        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        [Test]
        public async Task ProviderRequest_OfASubAgent_HasNoLeadHistory_AndNoDelegateTool()
        {
            InMemoryAgentMemoryStore memory = new();
            memory.AppendChatMessage(roleId: ExampleAgentRoleIds.Creator, role: "user",
                content: LeadHistoryMarker + " build me a castle");
            memory.AppendChatMessage(roleId: ExampleAgentRoleIds.Creator, role: "assistant",
                content: LeadHistoryMarker + " planning");
            AgentMemoryPolicy policy = new();
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: memory, policy: policy);
            OrchestratorSession session = new(conversationId: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[]
                {
                    new SubAgentDefinition(id: "builder", roleId: "Builder",
                        description: "Builds structures.",
                        allowedToolNames: new[] { "inspect" })
                }), subAgentRunner: orchestrator);
            policy.AddToolForRole(roleId: "Builder",
                tool: new DelegateLlmTool(name: "inspect", description: "Reads the scene.",
                    action: (Func<string>)(() => "scene ok")));
            policy.AddToolForRole(roleId: "Builder", tool: session.DelegateTool);
            session.BeginPlan(goal: LeadHistoryMarker + " goal", parent: new SubAgentParentContext(
                leadRoleId: ExampleAgentRoleIds.Creator,
                leadTraceId: "lead-trace", leadCancellationScope: "lead-scope",
                actorContext: new LocalActorIdentityProvider(actorId: "player-1").GetActorContext(
                    roleId: ExampleAgentRoleIds.Creator)));

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session,
                task: "Build four walls",
                context: "Origin is 0,0,0");

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: "walls built", actual: result.Content);
            Assert.AreEqual(expected: 1, actual: provider.Requests.Count);
            LlmCompletionRequest sent = provider.Requests[index: 0];
            Assert.AreEqual(expected: "Builder", actual: sent.AgentRoleId);
            foreach (Microsoft.Extensions.AI.ChatMessage message in
                     sent.ChatHistory ?? new List<Microsoft.Extensions.AI.ChatMessage>())
            {
                Assert.AreEqual(expected: Microsoft.Extensions.AI.ChatRole.System, actual: message.Role,
                    message:
                    "A sub-agent starts a fresh conversation: only the request's own system tail may precede it.");
                StringAssert.DoesNotContain(expected: LeadHistoryMarker, actual: message.Text ?? "");
            }

            StringAssert.Contains(expected: "Build four walls", actual: sent.UserPayload);
            StringAssert.Contains(expected: "Origin is 0,0,0", actual: sent.UserPayload);
            StringAssert.DoesNotContain(expected: LeadHistoryMarker, actual: sent.UserPayload + sent.SystemPrompt);
            List<string> toolNames = new();
            foreach (ILlmTool tool in sent.Tools ?? Array.Empty<ILlmTool>()) toolNames.Add(item: tool.Name);

            CollectionAssert.Contains(collection: toolNames, actual: "inspect");
            Assert.IsNull(anObject: sent.ToolCallGate.Check(toolName: "inspect"));
            Assert.AreEqual(expected: SubAgentToolCallGate.NotThisAgentsToolCode,
                actual: sent.ToolCallGate.Check(toolName: DelegateTaskTool.DefaultName)?.Code,
                message: "the role's delegate tool is offered with the role's tools, but a sub-agent's call is refused");
            Assert.AreEqual(expected: "lead-trace.sub.t1.1", actual: sent.TraceId);
            Assert.AreEqual(expected: 2, actual: memory.GetChatHistory(roleId: ExampleAgentRoleIds.Creator).Length,
                message: "The sub-agent turn writes nothing into the lead's history.");
        }

        /// <summary>
        /// Integration change I1: a sub-agent turn is history-free even on a role that keeps chat history (every
        /// built-in role but the Agent does), so it neither reads the role's stored conversation nor adds to it.
        /// </summary>
        [Test]
        public async Task RoleWithChatHistoryOn_SubAgentNeitherReadsNorExtendsIt()
        {
            const string roleHistoryMarker = "BUILDER-HISTORY-MARKER";
            InMemoryAgentMemoryStore memory = new();
            memory.AppendChatMessage(roleId: "Builder", role: "user",
                content: roleHistoryMarker + " earlier chat");
            memory.AppendChatMessage(roleId: "Builder", role: "assistant", content: "noted");
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "Builder", enabled: true, tokens: 0, persist: false);
            CapturingClient provider = new();
            OrchestratorSession session = new(conversationId: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[]
                {
                    new SubAgentDefinition(id: "builder", roleId: "Builder",
                        description: "Builds structures.", allowedToolNames: null)
                }), subAgentRunner: CreateOrchestrator(provider: provider, memory: memory, policy: policy));
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result =
                await SubAgentTestSupport.Delegate(session: session, task: "Build four walls");

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            StringAssert.DoesNotContain(expected: roleHistoryMarker,
                actual: AllText(request: provider.Requests[index: 0]),
                message: "A sub-agent must not read the role's stored conversation.");
            Assert.AreEqual(expected: 2, actual: memory.GetChatHistory(roleId: "Builder").Length,
                message: "A sub-agent must not append its turn to the role's conversation.");
        }

        /// <summary>
        /// The owner's decision: a sub-agent never sees the role's durable memory by default, also when it shares
        /// the lead's role; a definition opts in explicitly. Both cases run on the same role and store.
        /// </summary>
        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RoleMemory_StaysOutOfASubAgentTurn_UnlessTheDefinitionOptsIn(bool useRoleMemory)
        {
            const string memoryMarker = "BUILDER-MEMORY-MARKER";
            InMemoryAgentMemoryStore memory = new();
            memory.Save(roleId: "Builder",
                state: new AgentMemoryState { Memory = memoryMarker + " walls are stone" });
            AgentMemoryPolicy policy = new();
            policy.EnableMemoryTool(roleId: "Builder");
            CapturingClient provider = new();
            OrchestratorSession session = new(conversationId: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[]
                {
                    new SubAgentDefinition(id: "builder", roleId: "Builder",
                        description: "Builds structures.", allowedToolNames: null,
                        useRoleMemory: useRoleMemory)
                }), subAgentRunner: CreateOrchestrator(provider: provider, memory: memory, policy: policy));
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result =
                await SubAgentTestSupport.Delegate(session: session, task: "Build four walls");

            Assert.IsTrue(condition: result.Ok, message: result.Message);
            Assert.AreEqual(expected: useRoleMemory,
                actual: AllText(request: provider.Requests[index: 0]).Contains(value: memoryMarker),
                message: useRoleMemory
                    ? "A definition that opts in sees the role's memory."
                    : "Durable memory stays out of a sub-agent turn by default.");
        }

        /// <summary>
        /// The history mode wins over the chat source rule, which otherwise turns history on for a Chat turn; the
        /// twin shows that same request reading the history with the default mode.
        /// </summary>
        [TestCase(arg1: AiTaskHistoryMode.RoleDefault, arg2: true)]
        [TestCase(arg1: AiTaskHistoryMode.None, arg2: false)]
        public async Task HistoryMode_DecidesWhetherAChatTurnReadsAndExtendsHistory(
            AiTaskHistoryMode mode,
            bool expectHistory)
        {
            const string historyMarker = "CREATOR-HISTORY-MARKER";
            InMemoryAgentMemoryStore memory = new();
            memory.AppendChatMessage(roleId: ExampleAgentRoleIds.Creator, role: "user",
                content: historyMarker + " earlier");
            memory.AppendChatMessage(roleId: ExampleAgentRoleIds.Creator, role: "assistant", content: "ok");
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: ExampleAgentRoleIds.Creator, enabled: false, tokens: 0, persist: false);
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: memory, policy: policy);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "next step",
                SourceTag = "Chat",
                HistoryMode = mode,
                ActorContext = SubAgentTestSupport.Actor()
            });

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: expectHistory,
                actual: AllText(request: provider.Requests[index: 0]).Contains(value: historyMarker));
            Assert.AreEqual(expected: expectHistory ? 4 : 2,
                actual: memory.GetChatHistory(roleId: ExampleAgentRoleIds.Creator).Length,
                message: expectHistory
                    ? "A chat turn appends its user and assistant messages."
                    : "A history-free turn appends nothing.");
        }

        /// <summary>
        /// Integration change I2: request tools reach the provider next to the role's tools, and a request tool
        /// replaces a role tool of the same name, so a stale role registration cannot shadow it.
        /// </summary>
        [Test]
        public async Task RequestTools_ReachTheProvider_AndReplaceARoleToolOfTheSameName()
        {
            AgentMemoryPolicy policy = new();
            policy.AddToolForRole(roleId: ExampleAgentRoleIds.Creator,
                tool: new DelegateLlmTool(name: "inspect", description: "Role version.",
                    action: (Func<string>)(() => "role")));
            ILlmTool requestInspect =
                new DelegateLlmTool(name: "inspect", description: "Request version.",
                    action: (Func<string>)(() => "request"));
            ILlmTool extra = new DelegateLlmTool(name: "extra", description: "Request-only tool.",
                action: (Func<string>)(() => "extra"));
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: policy);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "look around",
                RequestTools = new[] { requestInspect, extra },
                ActorContext = SubAgentTestSupport.Actor()
            });

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            LlmCompletionRequest sent = provider.Requests[index: 0];
            List<string> names = ToolNames(request: sent);
            Assert.AreEqual(expected: 1, actual: names.FindAll(name => name == "inspect").Count,
                message: "One tool per name reaches the provider.");
            CollectionAssert.Contains(collection: names, actual: "extra");
            foreach (ILlmTool tool in sent.Tools)
                if (tool.Name == "inspect")
                    Assert.AreSame(expected: requestInspect, actual: tool,
                        message: "The request tool replaces the role tool of the same name.");
        }

        [Test]
        public async Task RequestTools_AreFilteredByTheAllowlistLikeRoleTools()
        {
            AgentMemoryPolicy policy = new();
            policy.AddToolForRole(roleId: ExampleAgentRoleIds.Creator,
                tool: new DelegateLlmTool(name: "inspect", description: "Role tool.",
                    action: (Func<string>)(() => "role")));
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: policy);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "look around",
                RequestTools = new ILlmTool[]
                {
                    new DelegateLlmTool(name: "extra", description: "Request-only tool.",
                        action: (Func<string>)(() => "extra"))
                },
                AllowedToolNames = new[] { "inspect" },
                ActorContext = SubAgentTestSupport.Actor()
            });

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            CollectionAssert.AreEqual(expected: new[] { "inspect" },
                actual: ToolNames(request: provider.Requests[index: 0]));
        }

        [Test]
        public void Clone_CarriesTheContextModesAndTheRequestTools()
        {
            ILlmTool[] tools =
            {
                new DelegateLlmTool(name: "extra", description: "Request-only tool.",
                    action: (Func<string>)(() => "extra"))
            };
            AiTaskRequest source = new()
            {
                HistoryMode = AiTaskHistoryMode.None,
                MemoryMode = AiTaskMemoryMode.None,
                RequestTools = tools
            };

            AiTaskRequest clone = source.CloneForRole(roleId: "Builder");

            Assert.AreEqual(expected: AiTaskHistoryMode.None, actual: clone.HistoryMode);
            Assert.AreEqual(expected: AiTaskMemoryMode.None, actual: clone.MemoryMode);
            Assert.AreSame(expected: tools, actual: clone.RequestTools);
            Assert.AreEqual(expected: AiTaskHistoryMode.RoleDefault, actual: new AiTaskRequest().HistoryMode,
                message: "The default keeps every existing request exactly as it was.");
            Assert.AreEqual(expected: AiTaskMemoryMode.RoleDefault, actual: new AiTaskRequest().MemoryMode);
            Assert.IsNull(anObject: new AiTaskRequest().RequestTools);
        }

        /// <summary>
        /// A lead turn built by the session, run by the real orchestrator: the provider is offered the delegate
        /// and declare tools and receives the lead instructions, while the host's request keeps its own role,
        /// hint and tools. This is what lets a lead plan and delegate once a host enables the mode.
        /// </summary>
        [Test]
        public async Task LeadRequest_OffersTheLeadTools_AndCarriesTheLeadInstructions()
        {
            AgentMemoryPolicy policy = new();
            policy.AddToolForRole(roleId: ExampleAgentRoleIds.Creator,
                tool: new DelegateLlmTool(name: "get_mod_logs", description: "Reads mod logs.",
                    action: (Func<string>)(() => "no errors")));
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: policy);
            OrchestratorSession session = new(conversationId: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[]
                {
                    new SubAgentDefinition(id: "builder", roleId: "Builder",
                        description: "Builds structures.", allowedToolNames: null)
                }), subAgentRunner: orchestrator);
            OrchestrationPlan plan = session.BeginPlan(goal: "build a castle", parent: SubAgentTestSupport.Parent());
            AiTaskRequest hostRequest = new()
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = "build a castle",
                SourceTag = "Chat",
                RequestSystemInstructions = "Host tail.",
                ActorContext = SubAgentTestSupport.Actor()
            };

            AiTaskRequest leadRequest = session.CreateLeadRequest(hostRequest: hostRequest, plan: plan);
            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: leadRequest);

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.IsNull(anObject: hostRequest.RequestTools, message: "The host's own request is not modified.");
            Assert.AreEqual(expected: SubAgentTestSupport.LeadTrace, actual: leadRequest.TraceId);
            LlmCompletionRequest sent = provider.Requests[index: 0];
            List<string> names = ToolNames(request: sent);
            CollectionAssert.IsSubsetOf(
                subset: new[] { "get_mod_logs", DelegateTaskTool.DefaultName, DeclareTasksTool.DefaultName },
                superset: names);
            string text = AllText(request: sent);
            StringAssert.Contains(expected: "Host tail.", actual: text);
            StringAssert.Contains(expected: "## Orchestrator mode", actual: text);
            StringAssert.Contains(expected: "- builder: Builds structures.", actual: text);
            StringAssert.Contains(expected: "build a castle", actual: sent.UserPayload);
        }

        /// <summary>
        /// The session inspector applies the same request rules as the orchestrator (one shared helper), so a
        /// diagnostic of a sub-agent request shows what the provider really gets: the request tools, no chat
        /// history and no durable memory.
        /// </summary>
        [Test]
        public void Inspector_ShowsRequestTools_AndHonoursTheContextModes()
        {
            const string historyMarker = "INSPECT-HISTORY-MARKER";
            const string memoryMarker = "INSPECT-MEMORY-MARKER";
            InMemoryAgentMemoryStore memory = new();
            memory.AppendChatMessage(roleId: "Builder", role: "user",
                content: historyMarker + " earlier");
            memory.Save(roleId: "Builder",
                state: new AgentMemoryState { Memory = memoryMarker + " stone" });
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: "Builder", enabled: true, tokens: 0, persist: false);
            policy.EnableMemoryTool(roleId: "Builder");
            AiPromptComposer composer = new(systemPrompts: new StubSystemPrompts(),
                userTemplates: new StubUserTemplates(), luaScriptVersions: null);
            Diagnostics.AgentSessionInspector inspector = new(promptComposer: composer,
                systemPrompts: new StubSystemPrompts(), memoryStore: memory, summaryStore: null,
                memoryPolicy: policy, settings: new CoreAISettingsOptions());
            ILlmTool requestTool = new DelegateLlmTool(name: "extra", description: "Request-only tool.",
                action: (Func<string>)(() => "extra"));

            Diagnostics.AgentSessionSnapshot plain = inspector.Inspect(roleId: "Builder",
                request: new AiTaskRequest { Hint = "walls" });
            Diagnostics.AgentSessionSnapshot isolated = inspector.Inspect(roleId: "Builder",
                request: new AiTaskRequest
                {
                    Hint = "walls",
                    HistoryMode = AiTaskHistoryMode.None,
                    MemoryMode = AiTaskMemoryMode.None,
                    RequestTools = new[] { requestTool }
                });

            StringAssert.Contains(expected: memoryMarker, actual: plain.MemoryText);
            Assert.IsTrue(
                condition: plain.EstimatedRequestChatHistory.Exists(m =>
                    (m.Content ?? "").Contains(value: historyMarker)));
            Assert.AreEqual(expected: "", actual: isolated.MemoryText);
            Assert.IsFalse(
                condition: isolated.EstimatedRequestChatHistory.Exists(m =>
                    (m.Content ?? "").Contains(value: historyMarker)));
            Assert.IsTrue(condition: isolated.Tools.Exists(t => t.Name == "extra"));
            Assert.IsFalse(condition: plain.Tools.Exists(t => t.Name == "extra"));
        }

        /// <summary>
        /// A role enforced as ToolsOnly keeps running without a conversation when a chat surface asks it; the twin
        /// is the same role without enforcement, which the chat source rule still gives its history, as before.
        /// </summary>
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: true)]
        public async Task ChatTurn_OnAToolsOnlyRole_ReadsHistoryOnlyWithoutEnforcement(bool enforce, bool expectHistory)
        {
            const string historyMarker = "AUDITOR-HISTORY-MARKER";
            AgentMemoryPolicy policy = new();
            AgentBuilder builder = new AgentBuilder(roleId: "Auditor") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Audit.")
                .WithMode(mode: AgentMode.ToolsOnly);
            if (enforce) builder = builder.WithModeEnforcement();

            builder.BuildDetached().ApplyToPolicy(policy: policy);
            InMemoryAgentMemoryStore memory = new();
            memory.AppendChatMessage(roleId: "Auditor", role: "user", content: historyMarker + " earlier");
            memory.AppendChatMessage(roleId: "Auditor", role: "assistant", content: "ok");
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: memory, policy: policy);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = "Auditor",
                Hint = "scan",
                SourceTag = "Chat",
                ActorContext = SubAgentTestSupport.Actor()
            });

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: expectHistory,
                actual: AllText(request: provider.Requests[index: 0]).Contains(value: historyMarker));
        }

        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: false, arg2: true)]
        public async Task ChatOnlyRole_Enforced_RefusesRequestTools(bool enforce, bool expectTools)
        {
            AgentMemoryPolicy policy = new();
            AgentBuilder builder = new AgentBuilder(roleId: "Storyteller") { SuppressBuildWarnings = true }
                .WithSystemPrompt(prompt: "Tell stories.")
                .WithMode(mode: AgentMode.ChatOnly);
            if (enforce) builder = builder.WithModeEnforcement();
            builder.BuildDetached().ApplyToPolicy(policy: policy);
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: policy);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = "Storyteller",
                Hint = "tell a story",
                ActorContext = SubAgentTestSupport.Actor(),
                RequestTools = new ILlmTool[]
                {
                    new DelegateLlmTool(name: "mutate", description: "Changes the world.",
                        action: (Func<string>)(() => "changed"))
                }
            });

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            List<string> offered = new();
            foreach (ILlmTool tool in provider.Requests[index: 0].Tools ?? Array.Empty<ILlmTool>())
                offered.Add(item: tool.Name);
            Assert.AreEqual(expected: expectTools, actual: offered.Contains(item: "mutate"));
        }

        /// <summary>
        /// A role definition's routing profile reaches an orchestrated turn that names none; an explicit profile on
        /// the request still wins, and a role without a preference keeps the empty profile.
        /// </summary>
        [TestCase(arg1: "Scout", arg2: "", arg3: "fast-profile")]
        [TestCase(arg1: "Scout", arg2: "explicit-profile", arg3: "explicit-profile")]
        [TestCase(arg1: "Plain", arg2: "", arg3: "")]
        public async Task RoutingProfile_FallsBackToTheRoleDefinition_UnlessTheRequestNamesOne(
            string roleId,
            string requested,
            string expected)
        {
            AgentMemoryPolicy policy = new();
            policy.ApplyRoleDefinition(
                definition: new RoleDefinition(id: "Scout") { RoutingProfileId = "fast-profile" });
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: policy);

            LlmCompletionResult result = await orchestrator.RunTaskResultAsync(task: new AiTaskRequest
            {
                RoleId = roleId,
                Hint = "look",
                RoutingProfileId = requested,
                ActorContext = SubAgentTestSupport.Actor()
            });

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: expected, actual: provider.Requests[index: 0].RoutingProfileId);
        }

        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(false, true)]
        public async Task StreamedOutcome_UsesOnlyTextAfterTheToolRound(bool finalDone, bool traceOnTerminal)
        {
            LlmToolCallTrace[] calls = { new(name: "inspect", success: true, durationMs: 1, source: "native") };
            CapturingClient provider = new()
            {
                Chunks = new[]
                {
                    new LlmStreamChunk { Text = finalDone ? "I will inspect the walls." : "DONE: an early claim" },
                    new LlmStreamChunk { ExecutedToolCalls = traceOnTerminal ? Array.Empty<LlmToolCallTrace>() : calls },
                    new LlmStreamChunk { Text = finalDone ? "DO" : "NOT DO", StartsNewMessage = true },
                    new LlmStreamChunk { Text = "NE: " + (finalDone ? "Walls built" : "Build the walls") },
                    new LlmStreamChunk { ExecutedToolCalls = calls, IsDone = true }
                }
            };
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: new AgentMemoryPolicy(), streaming: true);
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: orchestrator);
            session.BeginPlan(goal: "Build walls", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.AreEqual(expected: finalDone, actual: result.Done);
            Assert.AreEqual(expected: finalDone ? "Walls built" : "Build the walls",
                actual: finalDone ? result.Content : result.Remaining);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TerminalToolTraceWithoutAFinalMessage_CannotCertifyEarlierText(bool textOnTerminal)
        {
            LlmToolCallTrace[] calls = { new(name: "inspect", success: true, durationMs: 1, source: "native") };
            CapturingClient provider = new()
            {
                Chunks = new[]
                {
                    new LlmStreamChunk { Text = "DONE: an early claim" },
                    new LlmStreamChunk
                    {
                        Text = textOnTerminal ? "DONE: an early claim" : "",
                        ExecutedToolCalls = calls, IsDone = true
                    }
                }
            };
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: new AgentMemoryPolicy(), streaming: true);
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: orchestrator);
            session.BeginPlan(goal: "Build walls", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.IsFalse(condition: result.Done);
            Assert.AreEqual(expected: "(the worker gave no description)", actual: result.Remaining);
            Assert.AreEqual(expected: 2, actual: provider.Requests.Count);
            StringAssert.Contains(expected: "or answer DONE:", actual: AllText(request: provider.Requests[index: 1]));
        }

        [Test]
        public async Task CompletionCapability_PreservesTheProtocolForANativeWorkerWithNoGameplayTools()
        {
            CapturingClient provider = new() { SupportsNativeToolCalling = true };
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: new AgentMemoryPolicy(), streaming: false);
            AiTaskRequest worker = SubAgentRequestFactory.Create(definition: SubAgentTestSupport.Builder(),
                task: "Review the plan", context: "", parent: SubAgentTestSupport.Parent(),
                planId: "plan", taskId: "t1", attempt: 1);
            worker.ToolAccessMode = AgentToolMode.NoTools;
            worker.ForcedToolMode = LlmToolChoiceMode.None;

            await orchestrator.RunTaskResultAsync(task: worker);

            LlmCompletionRequest sent = provider.Requests[index: 0];
            Assert.AreEqual(expected: FinishTaskTool.ToolName, actual: sent.Tools.Single().Name);
            Assert.AreEqual(expected: LlmToolChoiceMode.Auto, actual: sent.ForcedToolMode);
            Assert.IsNull(anObject: sent.ToolCallGate.Check(toolName: FinishTaskTool.ToolName));
            StringAssert.DoesNotContain(expected: "DONE:", actual: AllText(request: sent));
            Assert.IsTrue(condition: worker.FinishTask.ReadOutcome(content: "").Done);
            Assert.IsFalse(condition: FinishTaskTool.LeadSchema.HasSubmission);
            StringAssert.Contains(expected: "Only the worker", actual: FinishTaskTool.LeadSchema.Submit(done: true, report: "No."));
        }

        [Test]
        public void LeadInbox_NoToolsSummaryLeavesANewLineForAnActionableTurn()
        {
            LlmTurnInbox inbox = new();
            inbox.ConfigureLead(delegateTool: "agent_start", remindAfter: 3);
            inbox.TryPost(text: "and an airplane");

            Assert.IsEmpty(collection: inbox.TakeForLeadRequest(reminder: out _, canDelegate: false));
            Assert.IsEmpty(collection: inbox.Delivered);
            CollectionAssert.AreEqual(expected: new[] { "and an airplane" }, actual: inbox.TakeUndelivered());
        }

        [Test]
        public async Task LeadOptions_AreReadOnEachNewTurn_AndWorkersShareItsModEvidence()
        {
            OrchestratorModeOptions options = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, _) =>
                {
                    request.ModVerification.RecordToolCall(name: "manage_mods",
                        arguments: new Dictionary<string, object> { ["action"] = "reload", ["mod_id"] = "airplane" });
                    return Task.FromResult(result: SubAgentTestSupport.Answer(content: "done"));
                }
            };
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: runner, options: options);
            Assert.AreEqual(expected: 3, actual: options.QueuedPlayerReminderRequests);
            foreach (bool enabled in new[] { false, true, false })
            {
                options.VerifyLeadModLogs = enabled;
                options.QueuedPlayerReminderRequests = enabled ? 1 : 0;
                session.Team.BeginInstructionWindow();
                session.Team.SetLeadContext(parent: SubAgentTestSupport.Parent());
                LlmTurnInbox inbox = new();
                AiTaskRequest lead = session.CreateTeamLeadRequest(hostRequest: new AiTaskRequest { Inbox = inbox });
                Assert.AreEqual(expected: enabled, actual: lead.ReviewModErrors);
                Assert.IsFalse(condition: lead.ModVerification.HasTouchedMods);

                inbox.TryPost(text: "and an airplane");
                IReadOnlyList<string> delivery = inbox.TakeForLeadRequest(reminder: out string initialReminder);
                Assert.IsEmpty(collection: initialReminder);
                StringAssert.Contains(expected: "delegate it now", actual: delivery[index: 0]);
                Assert.AreEqual(expected: enabled, actual: inbox.HasDeliveryDue);

                if (enabled)
                {
                    inbox.RecordToolCall(name: "execute_lua", arguments: "{\"code\":\"Build the airplane\"}");
                    Assert.IsFalse(condition: inbox.HasDeliveryDue);
                }

                session.Team.Start(subAgentId: session.Registry.Definitions[index: 0].Id, task: "airplane");
                Assert.IsTrue(condition: lead.ModVerification.HasTouchedMods);
                string note = await lead.ModVerification.ReadErrorNoteAsync(read: (mod, _) =>
                {
                    Assert.AreEqual(expected: "airplane", actual: mod);
                    return Task.FromResult<object>(result:
                        "{\"success\":true,\"count\":1,\"logs\":\"[8] RUNTIME_ERROR airplane - Failed to board\"}");
                }, cancellationToken: CancellationToken.None);
                StringAssert.Contains(expected: "Failed to board", actual: note);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TerminalParallelTraces_UseTheLastExplicitBatchBoundary(bool toolsFollowTheClaim)
        {
            List<LlmToolCallTrace> calls = new()
            {
                new(name: "inspect", success: true, durationMs: 1, source: "native"),
                new(name: "build", success: true, durationMs: 1, source: "native")
            };
            List<LlmStreamChunk> chunks = new()
            {
                new() { Text = "I am inspecting the walls." },
                new() { EndsToolBatch = true },
                new() { Text = "DONE: Walls built", StartsNewMessage = true }
            };
            if (toolsFollowTheClaim)
            {
                calls.Add(item: new LlmToolCallTrace(name: "inspect_again", success: true, durationMs: 1, source: "native"));
                chunks.Add(item: new LlmStreamChunk { EndsToolBatch = true });
            }

            chunks.Add(item: new LlmStreamChunk { ExecutedToolCalls = calls, IsDone = true });
            CapturingClient provider = new() { Chunks = chunks };
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: new AgentMemoryPolicy(), streaming: true);
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: orchestrator);
            session.BeginPlan(goal: "Build walls", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.AreEqual(expected: !toolsFollowTheClaim, actual: result.Done);
            Assert.AreEqual(expected: toolsFollowTheClaim ? "(the worker gave no description)" : "Walls built",
                actual: toolsFollowTheClaim ? result.Remaining : result.Content);
        }

        [TestCase(null, false)]
        [TestCase("", false)]
        [TestCase("DONE: Walls built", true)]
        public async Task AggregateToolTrace_UsesTheReportedFinalMessageRatherThanAnEarlierRound(
            string finalAssistant, bool done)
        {
            LlmToolCallTrace[] calls =
            {
                new(name: "inspect", success: true, durationMs: 1, source: "native"),
                new(name: "build", success: true, durationMs: 1, source: "native")
            };
            CapturingClient provider = new()
            {
                Chunks = new[]
                {
                    new LlmStreamChunk { Text = "I am inspecting the walls." },
                    new LlmStreamChunk { Text = "DONE: an early claim", StartsNewMessage = true },
                    new LlmStreamChunk { ExecutedToolCalls = calls, IsDone = true,
                        FinalAssistantContent = finalAssistant }
                }
            };
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: new InMemoryAgentMemoryStore(),
                policy: new AgentMemoryPolicy(), streaming: true);
            using OrchestratorSession session = SubAgentTestSupport.Session(runner: orchestrator);
            session.BeginPlan(goal: "Build walls", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");

            Assert.AreEqual(expected: done, actual: result.Done);
            Assert.AreEqual(expected: done ? "Walls built" : "(the worker gave no description)",
                actual: done ? result.Content : result.Remaining);
        }

        [Test]
        public async Task LeadWake_HistoryStoresProvenance_AndTheSamePlayerTextStaysUser()
        {
            const string role = ExampleAgentRoleIds.Creator;
            InMemoryAgentMemoryStore memory = new();
            AgentMemoryPolicy policy = new();
            policy.ConfigureChatHistory(roleId: role, enabled: true, tokens: 2000, persist: false);
            CapturingClient provider = new();
            AiOrchestrator orchestrator = CreateOrchestrator(provider: provider, memory: memory, policy: policy);
            using OrchestratorSessionRegistry sessions = new(
                options: new OrchestratorModeOptions { Enabled = true },
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: new ScriptedSubAgentRunner());
            OrchestratorChatDriver driver = new(sessions: sessions);
            AiTaskRequest chat = new() { RoleId = role, Hint = "Build walls", SourceTag = "Chat", ConversationId = "wake" };
            LeadTurn turn = await driver.BeginTurnAsync(request: chat, cancellationToken: CancellationToken.None);
            turn.Session.Team.Start(subAgentId: "builder", task: "Build walls");
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
            Assert.IsTrue(condition: driver.TryTakeWake(conversationKey: "wake", wake: out LeadWake wake));

            chat.TraceId = wake.TraceId;
            chat.Hint = wake.Text;
            await driver.RunAsync(request: chat, runLead: orchestrator.RunTaskResultAsync,
                cancellationToken: CancellationToken.None);
            chat.TraceId = "ordinary-player-turn";
            await driver.RunAsync(request: chat, runLead: orchestrator.RunTaskResultAsync,
                cancellationToken: CancellationToken.None);

            ChatMessage[] history = memory.GetChatHistory(roleId: role);
            Assert.AreEqual(expected: LeadWake.HistoryRole, actual: history[0].Role);
            Assert.AreEqual(expected: "user", actual: history[2].Role);
            Assert.AreEqual(expected: history[0].Content, actual: history[2].Content);
            Assert.IsTrue(condition: provider.Requests[index: 1].ChatHistory.Any(message =>
                message.Role == Microsoft.Extensions.AI.ChatRole.User && message.Text == wake.Text));
        }

        private static AiOrchestrator CreateOrchestrator(
            ILlmClient provider,
            IAgentMemoryStore memory,
            AgentMemoryPolicy policy,
            bool? streaming = null)
        {
            AiPromptComposer composer = new(systemPrompts: new StubSystemPrompts(),
                userTemplates: new StubUserTemplates(), luaScriptVersions: null);
            return new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: provider,
                commandSink: new NoOpCommandSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: composer,
                memoryStore: memory,
                memoryPolicy: policy,
                structuredPolicy: null,
                metrics: null,
                settings: streaming.HasValue
                    ? new CoreAISettingsOptions { EnableStreaming = streaming.Value }
                    : new CoreAISettingsOptions(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "player-1"));
        }

        private static string AllText(LlmCompletionRequest request)
        {
            StringBuilder text = new();
            text.Append(value: request.SystemPrompt).Append(value: '\n').Append(value: request.UserPayload);
            foreach (Microsoft.Extensions.AI.ChatMessage message in
                     request.ChatHistory ?? new List<Microsoft.Extensions.AI.ChatMessage>())
                text.Append(value: '\n').Append(value: message.Text);

            return text.ToString();
        }

        private static List<string> ToolNames(LlmCompletionRequest request)
        {
            List<string> names = new();
            foreach (ILlmTool tool in request.Tools ?? Array.Empty<ILlmTool>()) names.Add(item: tool.Name);

            return names;
        }

        private sealed class CapturingClient : ILlmClient
        {
            public List<LlmCompletionRequest> Requests { get; } = new();
            public bool SupportsNativeToolCalling { get; set; }
            public IReadOnlyList<LlmStreamChunk> Chunks { get; set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                if (SupportsNativeToolCalling)
                    return Task.FromResult(result: SubAgentTestSupport.ProviderFinish(request: request, report: "reviewed"));

                return Task.FromResult(result: new LlmCompletionResult
                    { Ok = true, Content = "DONE: walls built", TotalTokens = 12 });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Requests.Add(item: request);
                await Task.Yield();
                if (Chunks == null)
                    yield return new LlmStreamChunk { Text = "DONE: walls built", IsDone = true };
                else
                    foreach (LlmStreamChunk chunk in Chunks) yield return chunk;
            }
        }

        private sealed class StubSystemPrompts : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string systemPrompt)
            {
                systemPrompt = "You are " + roleId + ".";
                return true;
            }
        }

        private sealed class StubUserTemplates : IAgentUserPromptTemplateProvider
        {
            public bool TryGetUserTemplate(string roleId, out string template)
            {
                template = "{hint}";
                return true;
            }
        }

        private sealed class NoOpCommandSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }
    }
}
