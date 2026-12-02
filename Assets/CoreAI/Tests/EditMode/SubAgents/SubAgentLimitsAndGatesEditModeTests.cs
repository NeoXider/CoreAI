#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.Npc;
using CoreAI.Ai.SubAgents;
using CoreAI.Core.Tests.EditMode.Npc;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// The limits of the sub-agent tree and the call-time gates of a copy, end to end: one cap of 16 working
    /// sub-agents over the whole tree of a session (the 17th is refused with the count and the lead's turn goes on; a
    /// nested one counts against the same 16; mod and NPC agents are counted apart), no default limit on parallel model
    /// requests (an optional limit of one makes them take turns), the copy's tool list the lead's with what it may call
    /// decided at call time (no gated tool acts, the refusal is journaled and traced like any result), and every switch
    /// changes at runtime. Scripted transports and runners; no wall clock.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentLimitsAndGatesEditModeTests
    {
        private const string Delegate = "[delegate]";
        private SynchronizationContext _previousSynchronizationContext;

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
        public async Task TheSeventeenthSubAgent_IsRefusedWithTheCount_AndTheLeadsTurnGoesOn()
        {
            PromptPrefixHarness harness = new(cacheStable: true, agentPrompt: true);
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = Session(runner: runner, options: new OrchestratorModeOptions { Enabled = true });

            session.Team.BeginInstructionWindow();
            for (int i = 0; i < 16; i++)
                Assert.IsTrue(condition: session.Team.Start(subAgentId: "agent", task: "part " + i).Ok,
                    message: "one player message reaches all sixteen");

            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => runner.Active == 16),
                message: "no default limit on parallel requests: all sixteen are in flight together");

            harness.Transport.Reply = body => LastRole(body: body) == "tool"
                ? CapturingTransport.Text(content: "I build the tower myself.")
                : harness.Transport.ToolCall(name: SubAgentTeamToolNames.Start,
                    argumentsJson: "{\"subagent\":\"agent\",\"task\":\"Build the tower.\"}");
            await harness.Orchestrator.RunTaskAsync(task: session.CreateTeamLeadRequest(hostRequest: new AiTaskRequest
                { RoleId = BuiltInAgentRoleIds.Agent, Hint = "Build a tower.", SourceTag = "Chat" }));

            Assert.AreEqual(expected: 2, actual: harness.Transport.Bodies.Count,
                message: "the refusal is a tool result: the lead's turn goes on to its answer");
            StringAssert.Contains(expected: "Sub-agents working now: 16 of 16.", actual: harness.Transport.Bodies[index: 0],
                message: "the lead's tail tells it the count before it spends a start");
            JObject refusal = JObject.Parse(json: ToolResults(body: harness.Transport.Bodies[index: 1]).Single());
            Assert.AreEqual(expected: "agent_limit_reached", actual: refusal.Value<string>(key: "error"));
            StringAssert.Contains(
                expected: "16 of 16 sub-agents are working in this session: wait for one with agent_read or do it " +
                          "yourself.",
                actual: refusal.Value<string>(key: "message"));
            Assert.AreEqual(expected: 16, actual: session.Team.CountWorking());
            session.Team.StopAll();
        }

        [Test]
        public async Task TheRunGuard_Is64PerPlayerMessage_NamesItsCount_AndChangesAtRuntime_ZeroIsNoCap()
        {
            OrchestratorModeOptions options = new() { Enabled = true };
            ScriptedSubAgentRunner runner = new();
            SubAgentTeam team = Team(runner: runner, options: options);

            for (int i = 0; i < 64; i++)
                Assert.IsTrue(condition: await StartAndFinishAsync(team: team, task: "job " + i), message: "run " + i);
            SubAgentControlResult over = team.Start(subAgentId: "agent", task: "the 65th");
            Assert.IsFalse(condition: over.Ok);
            StringAssert.Contains(expected: "64 of 64 sub-agent runs of this player message are used", actual: over.Message);

            options.MaxSubAgentCallsPerPlan = 2;
            StringAssert.Contains(expected: "64 of 2", actual: team.Start(subAgentId: "agent", task: "over lowered cap").Message);
            team.BeginInstructionWindow();
            Assert.IsTrue(condition: await StartAndFinishAsync(team: team, task: "a"));
            Assert.IsTrue(condition: await StartAndFinishAsync(team: team, task: "b"));
            StringAssert.Contains(expected: "2 of 2 sub-agent runs of this player message are used",
                actual: team.Start(subAgentId: "agent", task: "c").Message, message: "lowered for the next message");

            options.MaxSubAgentCallsPerPlan = 0;
            for (int i = 0; i < 70; i++)
                Assert.IsTrue(condition: await StartAndFinishAsync(team: team, task: "free " + i), message: "0 is no cap");
        }

        [Test]
        public async Task QueuedMessageSharesTheReservedTurn()
        {
            OrchestratorModeOptions options = new()
                { Enabled = true, MaxParallelSubAgents = 1, MaxSubAgentCallsPerPlan = 2 };
            TaskCompletionSource<bool> release = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    if (request.Hint.Contains(value: "hold first")) await release.Task;
                    return SubAgentTestSupport.Answer(content: "done");
                }
            };
            SubAgentTeam team = Team(runner: runner, options: options);
            team.Start(subAgentId: "agent", task: "hold first");
            SubAgentControlResult queued = team.Start(subAgentId: "agent", task: "second");
            Assert.IsTrue(condition: team.Send(agent: queued.Agent, message: "include this message").Ok);
            release.SetResult(result: true);
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => team.CountWorking() == 0));
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            StringAssert.Contains(expected: "include this message", actual: runner.Requests[index: 1].Hint);
            Assert.IsFalse(condition: team.Start(subAgentId: "agent", task: "over budget").Ok);
        }

        [Test]
        public async Task RaisingParallelLimitAdmitsExistingWaitersImmediately()
        {
            OrchestratorModeOptions options = new() { Enabled = true, MaxParallelSubAgents = 1 };
            TaskCompletionSource<bool> release = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    await release.Task;
                    return SubAgentTestSupport.Answer(content: "done");
                }
            };
            SubAgentTeam team = Team(runner: runner, options: options);
            try
            {
                team.Start(subAgentId: "agent", task: "first");
                team.Start(subAgentId: "agent", task: "second");
                Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
                options.MaxParallelSubAgents = 0;
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                    runner.Requests.Count == 2));
            }
            finally
            {
                release.TrySetResult(result: true);
                team.StopAll();
            }
        }

        [Test]
        public async Task LoweredTeamCapCountsWorkingMembersEvenWithFinishedHistory()
        {
            OrchestratorModeOptions options = new() { Enabled = true };
            TaskCompletionSource<bool> release = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, token) =>
                {
                    if (request.Hint.Contains(value: "held")) await release.Task;
                    return SubAgentTestSupport.Answer(content: "done");
                }
            };
            SubAgentTeam team = Team(runner: runner, options: options);
            try
            {
                Assert.IsTrue(condition: await StartAndFinishAsync(team: team, task: "finished"));
                team.Start(subAgentId: "agent", task: "held 1");
                team.Start(subAgentId: "agent", task: "held 2");
                options.MaxTeamMembers = 2;
                SubAgentControlResult over = team.Start(subAgentId: "agent", task: "held 3");
                Assert.IsFalse(condition: over.Ok);
                StringAssert.Contains(expected: "2 of 2", actual: over.Message);
                options.MaxTeamMembers = 16;
                Assert.IsTrue(condition: team.Start(subAgentId: "agent", task: "held 4").Ok);
            }
            finally
            {
                release.TrySetResult(result: true);
                team.StopAll();
            }
        }

        private static async Task<bool> StartAndFinishAsync(SubAgentTeam team, string task)
        {
            if (!team.Start(subAgentId: "agent", task: task).Ok) return false;

            return await SubAgentTestSupport.EventuallyAsync(condition: () =>
                team.Snapshot().All(predicate: member => member.IsIdle));
        }

        [Test]
        public async Task ThePerParentCap_IsNoneByDefault_AndAnOptionalSettingAtRuntime_OffOnOff()
        {
            OrchestratorModeOptions options = new() { Enabled = true, MaxSubAgentDepth = 2 };
            List<string> results = new();
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                if (request.Hint.Contains(value: Delegate))
                {
                    AgentStartTool start = Tool<AgentStartTool>(request: request);
                    for (int i = 0; i < 4; i++)
                        results.Add(item: await start.ExecuteAsync(subagent: "agent", task: "part " + i));
                    options.MaxSubAgentsPerSubAgent = 4;
                    results.Add(item: await start.ExecuteAsync(subagent: "agent", task: "over the optional cap"));
                    options.MaxSubAgentsPerSubAgent = 0;
                    results.Add(item: await start.ExecuteAsync(subagent: "agent", task: "cap off again"));
                }

                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                return SubAgentTestSupport.Answer(content: "never");
            };
            SubAgentTeam team = Team(runner: runner, options: options);

            team.Start(subAgentId: "agent", task: Delegate + " the parent's job");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => results.Count == 6));

            for (int i = 0; i < 4; i++)
                Assert.IsTrue(condition: JObject.Parse(json: results[index: i]).Value<bool>(key: "ok"),
                    message: "no per-parent limit by default: " + results[index: i]);
            StringAssert.Contains(expected: "4 of 4 of your sub-agents are working",
                actual: JObject.Parse(json: results[index: 4]).Value<string>(key: "message"));
            Assert.IsTrue(condition: JObject.Parse(json: results[index: 5]).Value<bool>(key: "ok"));
            Assert.AreEqual(expected: 6, actual: team.CountWorking(), message: "the parent and its five children");
            team.StopAll();
        }

        [Test]
        public async Task ANestedSubAgent_CountsAgainstTheSameSixteen()
        {
            OrchestratorModeOptions options = new() { Enabled = true, MaxSubAgentDepth = 2 };
            string childStart = null;
            ScriptedSubAgentRunner runner = new();
            runner.OnRun = async (request, token) =>
            {
                if (request.Hint.Contains(value: Delegate))
                    childStart = await Tool<AgentStartTool>(request: request)
                        .ExecuteAsync(subagent: "agent", task: "the child's part");

                await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: token);
                return SubAgentTestSupport.Answer(content: "never");
            };
            SubAgentTeam team = Team(runner: runner, options: options);

            team.Start(subAgentId: "agent", task: Delegate + " the parent's job");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => childStart != null));
            Assert.IsTrue(condition: JObject.Parse(json: childStart).Value<bool>(key: "ok"), message: childStart);
            for (int i = 0; i < 14; i++)
                Assert.IsTrue(condition: team.Start(subAgentId: "agent", task: "part " + i).Ok);

            SubAgentControlResult seventeenth = team.Start(subAgentId: "agent", task: "one more");

            Assert.AreEqual(expected: 16, actual: team.CountWorking());
            Assert.AreEqual(expected: 1, actual: team.Snapshot().Count(predicate: member => member.Depth == 2),
                message: "the child is one of the sixteen");
            Assert.IsFalse(condition: seventeenth.Ok);
            StringAssert.Contains(expected: "16 of 16 sub-agents are working in this session",
                actual: seventeenth.Message);
            team.StopAll();
        }

        [Test]
        public void TheTreeCap_ChangesAtRuntime_ForTheNextStart_OffOnOff()
        {
            OrchestratorModeOptions options = new() { Enabled = true };
            SubAgentTeam team = Team(runner: new ScriptedSubAgentRunner { HoldRuns = true }, options: options);
            for (int i = 0; i < 16; i++)
                Assert.IsTrue(condition: team.Start(subAgentId: "agent", task: "part " + i).Ok);
            Assert.IsFalse(condition: team.Start(subAgentId: "agent", task: "at the cap").Ok);

            options.MaxTeamMembers = 17;
            Assert.IsTrue(condition: team.Start(subAgentId: "agent", task: "raised").Ok,
                message: "raised at runtime, the next start sees it");

            options.MaxTeamMembers = 16;
            SubAgentControlResult lowered = team.Start(subAgentId: "agent", task: "lowered");
            Assert.IsFalse(condition: lowered.Ok);
            StringAssert.Contains(expected: "17 of 16 sub-agents are working", actual: lowered.Message);
            team.StopAll();
        }

        [Test]
        public void ModAndNpcAgents_AreCountedApart_AndTakeNoneOfTheSixteen()
        {
            ScriptedNpcOrchestrator npcModel = new() { Script = _ => ScriptedNpcTurn.Held() };
            NpcDirectorOptions npcOptions = new() { UseStreaming = false };
            using NpcDirector director = new(orchestrator: npcModel, options: npcOptions);
            for (int i = 0; i < 20; i++) director.Add(definition: NpcTestWorld.Npc(id: "npc-" + i));
            NpcHearResult talking = director.Ask(npcId: "npc-0", line: NpcHeardLine.Chat(speakerId: "p1",
                speakerName: "Steve", text: "hello", speakerPosition: new NpcPosition(x: 0d, y: 0d, z: 0d)));

            OrchestratorModeOptions options = new() { Enabled = true };
            SubAgentTeam team = Team(runner: new ScriptedSubAgentRunner { HoldRuns = true }, options: options);
            for (int i = 0; i < 16; i++)
                Assert.IsTrue(condition: team.Start(subAgentId: "agent", task: "part " + i).Ok);

            Assert.IsTrue(condition: talking.IsTaken);
            Assert.AreEqual(expected: 20, actual: director.Agents.Count);
            Assert.AreEqual(expected: 16, actual: team.CountWorking(),
                message: "twenty NPC agents, one of them talking, take none of the sixteen");

            npcOptions.MaxAgents = 21;
            director.Add(definition: NpcTestWorld.Npc(id: "npc-20"));
            InvalidOperationException full = Assert.Throws<InvalidOperationException>(code: () =>
                director.Add(definition: NpcTestWorld.Npc(id: "npc-21")));
            StringAssert.Contains(expected: "The NPC capacity of 21 is reached", actual: full.Message);
            npcOptions.MaxAgents = 64;
            director.Add(definition: NpcTestWorld.Npc(id: "npc-21"));
            Assert.AreEqual(expected: 16, actual: team.CountWorking());
            team.StopAll();
        }

        [Test]
        public async Task ParallelRequests_HaveNoLimitByDefault_AnOptionalLimitOfOneMakesThemTakeTurns_AtRuntime()
        {
            PromptPrefixHarness harness = new(cacheStable: true, agentPrompt: true);
            HeldReplies replies = new(transport: harness.Transport);
            harness.Transport.ReplyAsync = replies.ReplyAsync;
            AiOrchestrationQueueOptions queueOptions = new();
            using QueuedAiOrchestrator queue = new(inner: harness.Orchestrator, options: queueOptions);
            OrchestratorModeOptions options = new() { Enabled = true };
            OrchestratorSession session = Session(runner: queue, options: options);

            Assert.AreEqual(expected: 0, actual: options.MaxParallelSubAgents, message: "no default limit");
            Assert.AreEqual(expected: 0, actual: queueOptions.MaxConcurrent, message: "no default limit");
            session.Team.BeginInstructionWindow();
            for (int i = 0; i < 5; i++) Assert.IsTrue(condition: session.Team.Start(subAgentId: "agent", task: "job " + i).Ok);
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => replies.InFlight == 5,
                    maxYields: 20000),
                message: "five model requests in flight together, in flight " + replies.InFlight);
            await FinishAllAsync(session: session, replies: replies);

            options.MaxParallelSubAgents = 1;
            await AssertTakeTurnsAsync(session: session, replies: replies, because: "the team's optional limit");
            options.MaxParallelSubAgents = 0;

            queueOptions.MaxConcurrent = 1;
            await AssertTakeTurnsAsync(session: session, replies: replies, because: "the queue's optional limit");
            queueOptions.MaxConcurrent = 0;

            replies.ResetPeak();
            session.Team.BeginInstructionWindow();
            for (int i = 0; i < 3; i++) Assert.IsTrue(condition: session.Team.Start(subAgentId: "agent", task: "again " + i).Ok);
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => replies.InFlight == 3,
                    maxYields: 20000),
                message: "both limits off again: three in flight, in flight " + replies.InFlight);
            await FinishAllAsync(session: session, replies: replies);
        }

        [Test]
        public async Task TheToolSet_SwitchesAtRuntime_ForTheNextStep_SameAsLeadReducedSameAsLead()
        {
            OrchestratorModeOptions options = new() { Enabled = true };
            ScriptedSubAgentRunner runner = new();
            SubAgentTeam team = Team(runner: runner, options: options);

            AiTaskRequest same = await RunOneAsync(team: team, runner: runner, task: "first");
            options.SubAgentToolSet = SubAgentToolSet.Reduced;
            AiTaskRequest reduced = await RunOneAsync(team: team, runner: runner, task: "second");
            options.SubAgentToolSet = SubAgentToolSet.SameAsLead;
            AiTaskRequest again = await RunOneAsync(team: team, runner: runner, task: "third");

            Assert.AreEqual(expected: SubAgentToolSet.SameAsLead, actual: new OrchestratorModeOptions().SubAgentToolSet);
            foreach (AiTaskRequest request in new[] { same, again })
            {
                Assert.IsNull(anObject: request.AllowedToolNames, message: "the role's whole list is offered");
                Assert.AreEqual(expected: 5, actual: request.RequestTools.Count, message: "lead controls and finish_task");
                Assert.IsNotNull(anObject: request.ToolCallGate.Check(toolName: "save_world"));
                Assert.IsNull(anObject: request.ToolCallGate.Check(toolName: "execute_lua"));
            }

            CollectionAssert.AreEqual(expected: new[] { "execute_lua" }, actual: reduced.AllowedToolNames);
            Assert.AreEqual(expected: FinishTaskTool.ToolName, actual: reduced.RequestTools.Single().Name);
            Assert.IsNull(anObject: reduced.ToolCallGate);
        }

        [Test]
        public async Task UnderTheDefaultPolicy_NoGatedToolActs_TheRefusalIsJournaled_AndTheTurnGoesOn()
        {
            SimulatedOrchestrationClock clock = new();
            GateLoopRunner runner = new(clock: clock, script: new[]
            {
                Call(callId: "c1", name: "memory", arguments: new Dictionary<string, object> { ["content"] = "x" }),
                Call(callId: "c2", name: "save_world", arguments: new Dictionary<string, object> { ["name"] = "a" }),
                Call(callId: "c3", name: SubAgentTeamToolNames.Start,
                    arguments: new Dictionary<string, object> { ["subagent"] = "agent", ["task"] = "deeper" }),
                Call(callId: "c4", name: "memory", arguments: new Dictionary<string, object> { ["content"] = "y" }),
                Call(callId: "c5", name: "execute_lua", arguments: new Dictionary<string, object> { ["code"] = "b()" }),
                Finish(report: "Built it; the chat agent should save the world.")
            });
            SubAgentTeam team = new(id: "conversation-1", options: new OrchestratorModeOptions { Enabled = true },
                registry: new SubAgentRegistry(definitions: new[] { AgentCopy() }), runner: runner,
                asyncMarshaler: clock);

            team.Start(subAgentId: "agent", task: "Build a hut.");
            await clock.RunUntilAsync(condition: () => team.Snapshot()[index: 0].State == SubAgentMemberState.Finished,
                maxSeconds: 600, because: "the copy finishes its turn after the refusals");

            CollectionAssert.AreEqual(expected: new[] { "execute_lua" }, actual: runner.Invoked,
                message: "memory and save_world never ran");
            Assert.AreEqual(expected: 1, actual: team.Snapshot().Count, message: "no sub-agent past the depth started");
            Assert.AreEqual(expected: "Built it; the chat agent should save the world.",
                actual: team.Snapshot()[index: 0].LastAnswer);

            StringAssert.Contains(expected: "\"refused\":true", actual: runner.Results[key: "c1"]);
            StringAssert.Contains(expected: "'memory' is kept for the chat agent", actual: runner.Results[key: "c1"]);
            StringAssert.Contains(expected: "not_this_agents_tool", actual: runner.Results[key: "c2"]);
            StringAssert.Contains(expected: "Nesting is off here (depth 1 of 1)", actual: runner.Results[key: "c3"]);

            IReadOnlyList<SubAgentToolRecord> journal = team.ToolCalls(agent: "agent-1");
            SubAgentToolRecord[] refused = journal.Where(record => record.ToolName == "memory" ||
                                                                   record.ToolName == "save_world").ToArray();
            Assert.AreEqual(expected: 3, actual: refused.Length, message: "every refusal is in the task's journal");
            Assert.IsTrue(condition: refused.All(record => record.Outcome == SubAgentToolOutcome.Failed &&
                                                           !record.IsMutating &&
                                                           record.Result.Contains(value: "\"refused\":true")));
            Assert.AreEqual(expected: SubAgentToolOutcome.Succeeded,
                actual: journal.Single(record => record.ToolName == "execute_lua").Outcome);
            Assert.AreEqual(expected: 3, actual: runner.Traces.Count(trace => trace.Source == "refused" &&
                                                                              trace.Detail == "not_this_agents_tool"),
                message: "the call trace records each refusal like any failed call");
        }

        [Test]
        public async Task TheCopyPolicy_IsTheDefinitionsAllowlist_AndChangesAtRuntime_ForTheNextSubAgent()
        {
            SimulatedOrchestrationClock clock = new();
            Func<GateLoopRunner> memoryWriter = () => new GateLoopRunner(clock: clock, script: new[]
            {
                Call(callId: "m1", name: "memory", arguments: new Dictionary<string, object> { ["content"] = "x" }),
                Finish(report: "done")
            });
            SubAgentRegistry registry = new(definitions: new[] { AgentCopy() });

            Assert.AreEqual(expected: 0, actual: (await RunWithAsync(registry: registry, runner: memoryWriter(), clock: clock))
                .Invoked.Count, message: "off: the default copy may not write the memory");
            registry.Remove(id: "agent");
            registry.Register(definition: AgentCopy("execute_lua", "memory"));
            CollectionAssert.AreEqual(expected: new[] { "memory" },
                actual: (await RunWithAsync(registry: registry, runner: memoryWriter(), clock: clock)).Invoked,
                message: "on: a definition that lists it lets the next copy call it");
            registry.Remove(id: "agent");
            registry.Register(definition: AgentCopy());
            Assert.AreEqual(expected: 0, actual: (await RunWithAsync(registry: registry, runner: memoryWriter(), clock: clock))
                .Invoked.Count, message: "off again");
        }

        [Test]
        public async Task WorkersWithTheSameNameHaveDifferentOwnersAcrossConversations()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorModeOptions options = new() { Enabled = true };
            using SubAgentTeam first = Team(runner: runner, options: options);
            using SubAgentTeam second = new(id: "conversation-2", options: options,
                registry: new SubAgentRegistry(definitions: new[] { AgentCopy() }), runner: runner,
                asyncMarshaler: new SimulatedOrchestrationClock());
            second.SetLeadContext(parent: SubAgentTestSupport.Parent());
            AiTaskRequest request1 = await RunOneAsync(team: first, runner: runner, task: "build here");
            AiTaskRequest request2 = await RunOneAsync(team: second, runner: runner, task: "build there");
            PromptPrefixHarness harness = new(cacheStable: true, agentPrompt: true);
            AgentSessionMember owner1 = harness.Orchestrator.ToolJobOwnerOf(task: request1);
            AgentSessionMember owner2 = harness.Orchestrator.ToolJobOwnerOf(task: request2);

            Assert.AreEqual(expected: "conversation-1|agent-1", actual: owner1.Key);
            Assert.AreEqual(expected: "conversation-2|agent-1", actual: owner2.Key);
        }

        [Test]
        public async Task TheToolLoop_TellsEachToolBodyWhichAgentCalls()
        {
            AgentSessionMember lead = new(sessionKey: "chat");
            AgentSessionMember copy = new(sessionKey: "chat", memberPath: new[] { "agent-1" });

            string[] seen = await Task.WhenAll(CallerSeenAsync(caller: lead), CallerSeenAsync(caller: copy));

            Assert.AreEqual(expected: lead.Key, actual: seen[0]);
            Assert.AreEqual(expected: copy.Key, actual: seen[1],
                message: "a per-agent budget in a tool (the Lua world-change limit) charges the agent that called");
            Assert.IsNull(anObject: AgentToolCallerScope.Current, message: "the scope stays inside the tool call");
        }

        private static async Task<string> CallerSeenAsync(AgentSessionMember caller)
        {
            string seen = null;
            ScriptedChat model = new(script: new[]
            {
                Call(callId: "c1", name: "execute_lua", arguments: new Dictionary<string, object> { ["code"] = "b()" }),
                new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: "done"))
            });
            using SmartToolCallingChatClient client = new(innerClient: model, logger: NullLog.Instance,
                settings: new CoreAISettingsOptions
                    { DefaultToolTimeoutMs = 0, MaxParallelToolCalls = 1, MaxToolCallRoundtrips = 5 },
                allowDuplicateToolCalls: true, tools: new List<ILlmTool>(), roleId: BuiltInAgentRoleIds.Agent,
                traceId: "caller-" + caller.Key)
            {
                ToolCaller = caller
            };
            MEAI.AIFunction probe = MEAI.AIFunctionFactory.Create(method: (Func<string, string>)(code =>
                {
                    seen = AgentToolCallerScope.Current?.Key;
                    return "{\"ok\":true}";
                }),
                options: new MEAI.AIFunctionFactoryOptions { Name = "execute_lua", Description = "Reads its caller." });
            await client.GetResponseAsync(
                chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: "go") },
                options: new MEAI.ChatOptions { Tools = new List<MEAI.AITool> { probe } });
            return seen;
        }

        private static async Task<GateLoopRunner> RunWithAsync(SubAgentRegistry registry, GateLoopRunner runner,
            SimulatedOrchestrationClock clock)
        {
            SubAgentTeam team = new(id: "conversation-1", options: new OrchestratorModeOptions { Enabled = true },
                registry: registry, runner: runner, asyncMarshaler: clock);
            team.Start(subAgentId: "agent", task: "Remember the hut.");
            await clock.RunUntilAsync(condition: () => team.Snapshot()[index: 0].State == SubAgentMemberState.Finished,
                maxSeconds: 600, because: "the copy finishes");
            return runner;
        }

        private static async Task<AiTaskRequest> RunOneAsync(SubAgentTeam team, ScriptedSubAgentRunner runner,
            string task)
        {
            int before = runner.Requests.Count;
            team.Start(subAgentId: "agent", task: task);
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                runner.Requests.Count > before && team.Snapshot().All(predicate: member => member.IsIdle)));
            return runner.Requests[index: before];
        }

        private static async Task AssertTakeTurnsAsync(OrchestratorSession session, HeldReplies replies,
            string because)
        {
            replies.ResetPeak();
            int entered = replies.Entered;
            session.Team.BeginInstructionWindow();
            for (int i = 0; i < 3; i++) Assert.IsTrue(condition: session.Team.Start(subAgentId: "agent", task: because + i).Ok);
            for (int turn = 1; turn <= 3; turn++)
            {
                int expected = entered + turn;
                Assert.IsTrue(condition: await WaitForQueueStateAsync(condition: () => replies.Entered >= expected),
                    message: $"{because}: request {turn} starts, entered {replies.Entered - entered}, " +
                             $"in flight {replies.InFlight}");
                for (int i = 0; i < 200; i++) await Task.Yield();

                Assert.AreEqual(expected: expected, actual: replies.Entered,
                    message: because + ": no second request while one is in flight");
                replies.ReleaseOne(reply: SubAgentTestSupport.FinishReply(transport: replies.Transport, report: "Built."));
            }

            Assert.IsTrue(condition: await WaitForQueueStateAsync(condition: () => session.Team.CountWorking() == 0),
                message: because + ": all three finish, " +
                $"requests entered {replies.Entered - entered}, in flight {replies.InFlight}, " +
                string.Join(separator: ", ", values: session.Team.Snapshot().Select(member =>
                    $"{member.Name} {member.State} {member.LastError}")));
            Assert.AreEqual(expected: entered + 3, actual: replies.Entered,
                message: because + ": each typed completion ends its request without a retry");
            Assert.IsTrue(condition: session.Team.Snapshot().TakeLast(count: 3)
                .All(member => member.State == SubAgentMemberState.Finished));
            Assert.AreEqual(expected: 1, actual: replies.Peak, message: because + ": never two at once");
        }

        private static async Task<bool> WaitForQueueStateAsync(Func<bool> condition)
        {
            using CancellationTokenSource timeout = new(delay: TimeSpan.FromSeconds(value: 5));
            try
            {
                while (!condition())
                    await Task.Delay(millisecondsDelay: 10, cancellationToken: timeout.Token);
                return true;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return condition();
            }
        }

        private static async Task FinishAllAsync(OrchestratorSession session, HeldReplies replies)
        {
            string finish = SubAgentTestSupport.FinishReply(transport: replies.Transport, report: "Built.");
            while (session.Team.CountWorking() > 0)
            {
                replies.ReleaseAll(reply: finish);
                await Task.Yield();
            }
        }

        private static SubAgentDefinition AgentCopy(params string[] callable)
        {
            return new SubAgentDefinition(id: "agent", roleId: BuiltInAgentRoleIds.Agent,
                description: "Does one whole job with the Lua tools.",
                allowedToolNames: callable.Length == 0 ? new[] { "execute_lua" } : callable);
        }

        private static OrchestratorSession Session(IAiTaskResultService runner, OrchestratorModeOptions options)
        {
            return new OrchestratorSession(conversationId: "limits", options: options,
                registry: new SubAgentRegistry(definitions: new[] { AgentCopy() }), subAgentRunner: runner,
                asyncMarshaler: new SimulatedOrchestrationClock());
        }

        private static SubAgentTeam Team(IAiTaskResultService runner, OrchestratorModeOptions options)
        {
            SubAgentTeam team = new(id: "conversation-1", options: options,
                registry: new SubAgentRegistry(definitions: new[] { AgentCopy() }), runner: runner,
                asyncMarshaler: new SimulatedOrchestrationClock());
            team.SetLeadContext(parent: SubAgentTestSupport.Parent());
            return team;
        }

        private static T Tool<T>(AiTaskRequest request) where T : class, ILlmTool
        {
            return request.RequestTools?.OfType<T>().FirstOrDefault();
        }

        private static string LastRole(JObject body)
        {
            JArray messages = body[propertyName: "messages"] as JArray ?? new JArray();
            return messages.Count > 0 ? messages[index: messages.Count - 1][key: "role"]?.ToString() : "";
        }

        private static IEnumerable<string> ToolResults(string body)
        {
            JArray messages = JObject.Parse(json: body)[propertyName: "messages"] as JArray ?? new JArray();
            return messages.Where(message => message[key: "role"]?.ToString() == "tool")
                .Select(message => message[key: "content"]?.ToString() ?? "");
        }

        private static MEAI.ChatResponse Call(string callId, string name, IDictionary<string, object> arguments)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent> { new MEAI.FunctionCallContent(callId: callId, name: name,
                    arguments: arguments) }));
        }

        private static MEAI.ChatResponse Finish(string report)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new MEAI.AIContent[]
                {
                    new MEAI.FunctionCallContent(callId: "finish", name: FinishTaskTool.ToolName,
                        arguments: new Dictionary<string, object> { ["done"] = true, ["report"] = report })
                }));
        }

        /// <summary>Holds every model response until the test releases it, and counts the requests in flight.</summary>
        private sealed class HeldReplies
        {
            private readonly object _lock = new();
            private readonly List<TaskCompletionSource<string>> _held = new();
            private int _inFlight;

            public HeldReplies(CapturingTransport transport) => Transport = transport;

            public CapturingTransport Transport { get; }

            public int InFlight
            {
                get
                {
                    lock (_lock)
                    {
                        return _inFlight;
                    }
                }
            }

            /// <summary>Requests that reached the transport so far.</summary>
            public int Entered
            {
                get
                {
                    lock (_lock)
                    {
                        return _held.Count;
                    }
                }
            }

            public int Peak { get; private set; }

            public async Task<string> ReplyAsync(JObject body, CancellationToken token)
            {
                TaskCompletionSource<string> held = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    _held.Add(item: held);
                    _inFlight++;
                    Peak = Math.Max(val1: Peak, val2: _inFlight);
                }

                using CancellationTokenRegistration registration =
                    token.Register(() => held.TrySetCanceled(cancellationToken: token));
                try
                {
                    return await held.Task;
                }
                finally
                {
                    lock (_lock)
                    {
                        _inFlight--;
                    }
                }
            }

            public void ReleaseOne(string reply)
            {
                TaskCompletionSource<string> next;
                lock (_lock)
                {
                    next = _held.FirstOrDefault(held => !held.Task.IsCompleted);
                }

                next?.TrySetResult(result: reply);
            }

            public void ReleaseAll(string reply)
            {
                TaskCompletionSource<string>[] all;
                lock (_lock)
                {
                    all = _held.ToArray();
                }

                foreach (TaskCompletionSource<string> held in all) held.TrySetResult(result: reply);
            }

            public void ResetPeak()
            {
                lock (_lock)
                {
                    Peak = _inFlight;
                }
            }
        }


        /// <summary>
        /// Runs each sub-agent step through a real <see cref="SmartToolCallingChatClient"/> and its tool policy over a
        /// scripted model, with the step's call-time gate and stand-ins for the role's tools (memory, save_world,
        /// execute_lua) beside the step's Team controls; records what ran, every result the model saw and the trace.
        /// </summary>
        private sealed class GateLoopRunner : IAiTaskResultService
        {
            private readonly SimulatedOrchestrationClock _clock;
            private readonly IReadOnlyList<MEAI.ChatResponse> _script;

            public GateLoopRunner(SimulatedOrchestrationClock clock, IReadOnlyList<MEAI.ChatResponse> script)
            {
                _clock = clock;
                _script = script;
            }

            public List<string> Invoked { get; } = new();

            public Dictionary<string, string> Results { get; } = new();

            public List<LlmToolCallTrace> Traces { get; } = new();

            public async Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                ScriptedChat model = new(script: _script);
                List<ILlmTool> registered = new()
                {
                    Recording(name: "memory", body: content => Record(name: "memory")),
                    Recording(name: "save_world", body: name => Record(name: "save_world")),
                    Recording(name: "execute_lua", body: code => Record(name: "execute_lua"))
                };
                registered.AddRange(collection: task.RequestTools);
                using SmartToolCallingChatClient client = new(innerClient: model, logger: NullLog.Instance,
                    settings: new CoreAISettingsOptions
                    {
                        DefaultToolTimeoutMs = 0, ToolInvocationMarshaler = _clock, MaxParallelToolCalls = 1,
                        MaxToolCallRoundtrips = 20
                    },
                    allowDuplicateToolCalls: true, tools: registered, roleId: BuiltInAgentRoleIds.Agent,
                    traceId: task.TraceId)
                {
                    ToolCallGate = new FinishTaskTool.CallGate(upstream: task.ToolCallGate)
                };
                List<MEAI.AITool> tools = registered.OfType<IAIFunctionLlmTool>()
                    .Select(selector: tool => (MEAI.AITool)tool.CreateAIFunction()).ToList();

                MEAI.ChatResponse response = await client.GetResponseAsync(
                    chatMessages: new List<MEAI.ChatMessage> { new(role: MEAI.ChatRole.User, content: task.Hint) },
                    options: new MEAI.ChatOptions { Tools = tools }, cancellationToken: cancellationToken);
                foreach (List<MEAI.ChatMessage> request in model.Requests)
                foreach (MEAI.ChatMessage message in request)
                foreach (MEAI.AIContent content in message.Contents)
                    if (content is MEAI.FunctionResultContent result)
                        Results[key: result.CallId] = SubAgentTestSupport.AsText(raw: result.Result);

                Traces.AddRange(collection: client.LastExecutedToolCalls);
                return new LlmCompletionResult { Ok = true, Content = response.Text };
            }

            private string Record(string name)
            {
                lock (Invoked)
                {
                    Invoked.Add(item: name);
                }

                return "{\"ok\":true}";
            }

            private static DelegateLlmTool Recording(string name, Func<string, string> body)
            {
                return new DelegateLlmTool(name: name, description: "Stand-in for " + name + ".", action: body);
            }
        }

        /// <summary>Answers each request with the next scripted response.</summary>
        private sealed class ScriptedChat : MEAI.IChatClient
        {
            private readonly IReadOnlyList<MEAI.ChatResponse> _script;
            private int _calls;

            public ScriptedChat(IReadOnlyList<MEAI.ChatResponse> script)
            {
                _script = script;
            }

            public List<List<MEAI.ChatMessage>> Requests { get; } = new();

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                Requests.Add(item: new List<MEAI.ChatMessage>(collection: chatMessages));
                int index = _calls++;
                if (index >= _script.Count)
                    throw new InvalidOperationException(message: "The loop asked the model more often than scripted.");

                return Task.FromResult(result: _script[index: index]);
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException(message: "The gate fixture runs buffered turns.");
            }

            public object GetService(Type serviceType, object serviceKey = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }
    }
}
#endif
