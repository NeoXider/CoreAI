using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using CoreAI.Authority;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Diagnostics;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    [TestFixture]
    public sealed class SubAgentWorldHistoryEditModeTests
    {
        private const string Recent =
            "Recent world changes:\n{\"id\":8,\"agent\":\"lead\",\"summary\":\"added Workspace.Statue\"}\n" +
            "world_history id=<n> gives the details of one change.";

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task DelegateTool_AppendsOnlyNonemptyHistoryAfterTheLeadContext(bool available)
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: SubAgentTestSupport.Answer(content: "Done."))
            };
            History history = new() { Context = available ? Recent : "" };
            using OrchestratorSession session = PlanSession(runner: runner, history: history);

            await session.DelegateTool.ExecuteAsync(subagent: "builder", task: "Put flags around the statue",
                context: "Four flags");

            const string brief = "Put flags around the statue\n\nContext from the lead:\nFour flags";
            Assert.AreEqual(expected: available ? brief + "\n\n" + Recent : brief, actual: runner.Requests[index: 0].Hint);
        }

        [Test]
        public void TeamStart_AppendsRecentHistoryToTheFirstCopyTurn()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            using SubAgentTeam team = new(id: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                runner: runner, worldHistory: new History { Context = Recent });

            Assert.IsTrue(condition: team.Start(subAgentId: "builder", task: "Put four flags around the statue").Ok);
            Assert.AreEqual(expected: "Put four flags around the statue\n\n" + Recent,
                actual: runner.Requests[index: 0].Hint);
        }

#if COREAI_LLM
        [TestCase(arg: OrchestrationStyle.Plan)]
        [TestCase(arg: OrchestrationStyle.Team)]
        public async Task UnusableWorldRoutePreservesLeadCopyAndLuaSkillWireBytes(OrchestrationStyle style)
        {
            (string[] Wire, string Result) baseline = await RunLuaSkillCopy(style: style, unrelatedWorld: false);
            (string[] Wire, string Result) observed = await RunLuaSkillCopy(style: style, unrelatedWorld: true);
            Assert.AreEqual(expected: baseline.Result, actual: observed.Result);
            CollectionAssert.AreEqual(expected: baseline.Wire, actual: observed.Wire);
        }

        private static async Task<(string[] Wire, string Result)> RunLuaSkillCopy(OrchestrationStyle style, bool unrelatedWorld)
        {
            PromptPrefixHarness harness = new(agentPrompt: true);
            harness.Policy.AddSkillForRole(roleId: BuiltInAgentRoleIds.Agent, skill: SkillSet.FromTextContent(
                name: BuiltInLuaModdingSkillText.SkillName, description: BuiltInLuaModdingSkillText.SkillDescription,
                instructionsContent: BuiltInLuaModdingSkillText.Instructions));
            using IDisposable route = unrelatedWorld
                ? harness.Policy.WorldHistoryRoutes.Register(worldId: "unrelated-world", provider: new History { Context = Recent })
                : null;
            if (unrelatedWorld)
                harness.Policy.AddToolForRole(roleId: BuiltInAgentRoleIds.Agent, tool: new RoutedHistoryTool());

            TaskCompletionSource<bool> skillRead = new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (request, cancellationToken) =>
                {
                    try { return await harness.Orchestrator.RunTaskResultAsync(task: request, cancellationToken: cancellationToken); }
                    finally { skillRead.TrySetResult(result: true); }
                }
            };
            using OrchestratorSession session = new(conversationId: "conversation-1",
                options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[]
                {
                    new SubAgentDefinition(id: "builder", roleId: BuiltInAgentRoleIds.Agent, description: "Builds.",
                        allowedToolNames: new[] { "read_skill", "world_history" })
                }), subAgentRunner: runner, worldHistory: null, worldHistoryRoutes: harness.Policy.WorldHistoryRoutes);
            AiTaskRequest host = new()
            {
                RoleId = BuiltInAgentRoleIds.Agent, ConversationId = "conversation-1", TraceId = "lead-trace", Hint = "Build flags"
            };
            AiTaskRequest lead = style == OrchestrationStyle.Plan
                ? session.CreateLeadRequest(hostRequest: host,
                    plan: session.BeginPlan(goal: host.Hint, parent: SubAgentTestSupport.Parent()))
                : session.CreateTeamLeadRequest(hostRequest: host);
            harness.Transport.Reply = _ => CapturingTransport.Text(content: "I will assign a copy.");
            await harness.Orchestrator.RunTaskAsync(task: lead);

            int copyCalls = 0;
            harness.Transport.Reply = _ => ++copyCalls == 1
                ? harness.Transport.ToolCall(name: "read_skill", argumentsJson: new JObject { ["skill_name"] = "Lua Modding" }
                    .ToString(formatting: Newtonsoft.Json.Formatting.None))
                : SubAgentTestSupport.FinishReply(transport: harness.Transport, report: "Read the Lua skill.");
            string result = style == OrchestrationStyle.Plan
                ? await session.DelegateTool.ExecuteAsync(subagent: "builder", task: "Read the Lua skill", task_id: "skill")
                : await ((AgentStartTool)session.TeamTools[0]).ExecuteAsync(subagent: "builder", task: "Read the Lua skill");
            Assert.IsTrue(condition: (bool)JObject.Parse(json: result)["ok"], message: result);
            Task finished = await Task.WhenAny(skillRead.Task, Task.Delay(millisecondsDelay: 5_000));
            Assert.AreSame(expected: skillRead.Task, actual: finished);
            Assert.AreEqual(expected: 3, actual: harness.Transport.Bodies.Count);
            JToken toolMessage = JObject.Parse(json: harness.Transport.Bodies[2])["messages"]
                .Single(message => (string)message["role"] == "tool");
            string content = (string)toolMessage["content"];
            Assert.IsTrue(condition: (bool)JObject.Parse(json: content)["success"]);
            StringAssert.DoesNotContain(expected: "world_history", actual: content);
            StringAssert.DoesNotContain(expected: "world_history", actual: harness.Transport.Bodies[0]);
            StringAssert.DoesNotContain(expected: "world_history", actual: harness.Transport.Bodies[1]);
            return (harness.Transport.Bodies.ToArray(), result);
        }

        private sealed class RoutedHistoryTool : LlmToolBase, IAIFunctionLlmTool, IRoutedWorldHistoryTool
        {
            public override string Name => "world_history";
            public override string Description => "Reads world changes.";
            public bool RequiresWorldRoute => true;
            public Microsoft.Extensions.AI.AIFunction CreateAIFunction() =>
                new DelegateLlmTool(name: Name, description: Description, action: (Func<string>)(() =>
                    throw new InvalidOperationException(message: "This request has no history route."))).CreateAIFunction();
        }

        [Test]
        public async Task RecentChanges_MoveOnlyIntoTheCopyUserMessage()
        {
            PromptPrefixHarness harness = new(agentPrompt: true);
            harness.Transport.Reply = body => body.ToString().Contains(value: "Place four flags")
                ? SubAgentTestSupport.FinishReply(transport: harness.Transport, report: "Placed the flags.")
                : CapturingTransport.Text(content: "Done.");
            SubAgentDefinition copy = new(id: "builder", roleId: BuiltInAgentRoleIds.Agent,
                description: "Builds structures.", allowedToolNames: null);
            SubAgentRegistry definitions = new(definitions: new[] { copy });
            using OrchestratorSession withoutHistory = new(conversationId: "without-history",
                options: new OrchestratorModeOptions(), registry: definitions, subAgentRunner: harness.Orchestrator);
            using OrchestratorSession withHistory = new(conversationId: "with-history",
                options: new OrchestratorModeOptions(), registry: definitions, subAgentRunner: harness.Orchestrator,
                worldHistory: new History { Context = Recent });
            AiTaskRequest host = new() { RoleId = BuiltInAgentRoleIds.Agent, Hint = "Place flags" };
            OrchestrationPlan first = withoutHistory.BeginPlan(goal: host.Hint, parent: SubAgentTestSupport.Parent());
            OrchestrationPlan second = withHistory.BeginPlan(goal: host.Hint, parent: SubAgentTestSupport.Parent());

            await harness.Orchestrator.RunTaskAsync(task: withoutHistory.CreateLeadRequest(hostRequest: host, plan: first));
            await harness.Orchestrator.RunTaskAsync(task: withHistory.CreateLeadRequest(hostRequest: host, plan: second));
            await withHistory.DelegateTool.ExecuteAsync(subagent: "builder", task: "Place four flags", context: "Near the statue");

            List<List<PromptPrefixPart>> wire = harness.Requests();
            string prefix = StablePrefix(parts: wire[index: 0]);
            Assert.AreEqual(expected: prefix, actual: StablePrefix(parts: wire[index: 1]));
            Assert.AreEqual(expected: prefix, actual: StablePrefix(parts: wire[index: 2]));
            StringAssert.DoesNotContain(expected: "Recent world changes:", actual: PromptPrefixDiff.Render(parts: wire[index: 1]));
            PromptPrefixPart history = wire[index: 2].Single(
                part => part.Text.Contains(value: "Recent world changes:"));
            StringAssert.EndsWith(expected: "(user)", actual: history.Label);
            StringAssert.Contains(expected: Recent, actual: (string)JObject.Parse(json: history.Text)[propertyName: "content"]);
        }

        private static string StablePrefix(List<PromptPrefixPart> parts)
        {
            return PromptPrefixDiff.Render(parts: parts.Take(count: PromptPrefixHarness.StablePartCount(parts: parts)).ToList());
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task DelegateTool_ReportsChangesFromTheRealToolCallerScope(bool fail)
        {
            // WHY captured: the failing turn logs its error on purpose, which a Unity run treats as unexpected.
            using LogCapture log = fail ? new LogCapture() : null;
            PromptPrefixHarness harness = new(agentPrompt: true);
            History history = new();
            SubAgentDefinition copy = new(id: "builder", roleId: BuiltInAgentRoleIds.Agent,
                description: "Builds structures.", allowedToolNames: new[] { "place_flag" });
            harness.Policy.AddToolForRole(roleId: BuiltInAgentRoleIds.Agent, tool: new DelegateLlmTool(
                name: "place_flag", description: "Places a flag.",
                action: new Func<string>(() =>
                {
                    history.Record(caller: AgentToolCallerScope.Current, id: 9, summary: "added Workspace.Flag");
                    return "placed";
                })));
            int calls = 0;
            harness.Transport.Reply = _ =>
            {
                if (++calls == 1) return harness.Transport.ToolCall(name: "place_flag", argumentsJson: "{}");
                if (fail) throw new TimeoutException(message: "The provider cut the turn.");

                return SubAgentTestSupport.FinishReply(transport: harness.Transport, report: "Placed one flag.");
            };
            using OrchestratorSession session = new(conversationId: "conversation-1",
                options: new OrchestratorModeOptions(), registry: new SubAgentRegistry(definitions: new[] { copy }),
                subAgentRunner: harness.Orchestrator, worldHistory: history);
            session.BeginPlan(goal: "Build flags", parent: SubAgentTestSupport.Parent());

            JObject result = JObject.Parse(json: await session.DelegateTool.ExecuteAsync(subagent: "builder",
                task: "Place a flag", task_id: "flag"));

            Assert.AreEqual(expected: !fail, actual: (bool)result[propertyName: "ok"]);
            Assert.AreEqual(expected: "conversation-1|flag", actual: history.Caller?.Key);
            Assert.AreEqual(expected: "lead-trace.sub.flag.1", actual: history.Caller?.TraceId);
            Assert.AreEqual(expected: "[{\"id\":9,\"summary\":\"added Workspace.Flag\"}]",
                actual: result[propertyName: "world_changes"]?.ToString(formatting: Newtonsoft.Json.Formatting.None));
            if (fail)
            {
                Assert.AreEqual(expected: "Read world_changes before delegating again.",
                    actual: (string)result[propertyName: "world_changes_note"]);
                Assert.IsTrue(condition: log.HasError(text: "Task execution failed"),
                    message: string.Join(separator: " | ", values: log.Errors));
            }
        }
#endif

        [Test]
        public async Task DelegateTool_PlanCutReportsPartialChanges()
        {
            History history = new();
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = async (task, cancellationToken) =>
                {
                    history.Record(caller: new AgentSessionMember(sessionKey: task.ConversationId,
                        memberPath: task.AgentMemberPath) { TraceId = task.TraceId }, id: 9, summary: "placed one flag");
                    await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                    return SubAgentTestSupport.Answer(content: "Done.");
                }
            };
            using OrchestratorSession session = PlanSession(runner: runner, history: history);
            Task<string> running = session.DelegateTool.ExecuteAsync(subagent: "builder", task: "Place four flags");
            session.Stop();

            JObject result = JObject.Parse(json: await running);
            Assert.AreEqual(expected: "plan_cancelled", actual: (string)result[propertyName: "error"]);
            Assert.AreEqual(expected: 9L, actual: (long)result[propertyName: "world_changes"][key: 0][key: "id"]);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task DelegateTool_WithoutProviderPreservesRequestAndResultBytes(bool fail)
        {
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: fail
                    ? new LlmCompletionResult { Ok = false, Error = "Stopped." }
                    : SubAgentTestSupport.Answer(content: "Done."))
            };
            using OrchestratorSession session = PlanSession(runner: runner, history: null);

            string result = await session.DelegateTool.ExecuteAsync(subagent: "builder", task: "Place flags",
                context: "Four flags", task_id: "flags");

            Assert.AreEqual(expected: "Place flags\n\nContext from the lead:\nFour flags",
                actual: runner.Requests[index: 0].Hint);
            Assert.AreEqual(expected: "Report what you built.",
                actual: runner.Requests[index: 0].RequestSystemInstructions);
            Assert.AreEqual(expected: fail
                ? "{\"ok\":false,\"error\":\"subagent_failed\",\"message\":\"The sub-agent run failed: Stopped.\",\"task_id\":\"flags\",\"subagent\":\"builder\"}"
                : "{\"ok\":true,\"task_id\":\"flags\",\"subagent\":\"builder\",\"result\":\"Done.\",\"truncated\":false}",
                actual: result);
        }

        [Test]
        public async Task ProviderAttachedAtRuntime_ReachesTheExistingSessionsNextPlan()
        {
            ScriptedSubAgentRunner runner = new();
            using OrchestratorSessionRegistry sessions = new(options: new OrchestratorModeOptions(),
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner);
            OrchestratorSession session = sessions.GetOrCreate(conversationKey: "conversation-1");
            session.BeginPlan(goal: "Place flags", parent: SubAgentTestSupport.Parent());

            sessions.WorldHistory = new History { Context = Recent };
            await session.DelegateTool.ExecuteAsync(subagent: "builder", task: "Place one flag");
            session.CompletePlan(outcome: OrchestrationPlanState.Completed);
            session.BeginPlan(goal: "Continue", parent: SubAgentTestSupport.Parent());
            sessions.WorldHistory = null;
            await session.DelegateTool.ExecuteAsync(subagent: "builder", task: "Place the next flag");

            Assert.AreEqual(expected: "Place one flag", actual: runner.Requests[index: 0].Hint);
            Assert.AreEqual(expected: "Place the next flag\n\n" + Recent, actual: runner.Requests[index: 1].Hint);
        }

        [TestCase(arg: OrchestrationStyle.Plan)]
        [TestCase(arg: OrchestrationStyle.Team)]
        public async Task AdmissionBeforeFirstWorldRouteCannotReadTheReplacement(OrchestrationStyle style)
        {
            ScriptedSubAgentRunner runner = new();
            SubAgentWorldHistoryRoutes routes = new();
            using OrchestratorSessionRegistry sessions = new(worldHistory: null,
                options: new OrchestratorModeOptions(),
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner, worldHistoryRoutes: routes);
            OrchestratorSession session = sessions.GetOrCreate(conversationKey: "unchanged-turn");
            SubAgentParentContext parent = SubAgentTestSupport.Parent();
            if (style == OrchestrationStyle.Plan) session.BeginPlan(goal: "Build", parent: parent);
            else session.Team.SetLeadContext(parent: parent);

            using IDisposable published = routes.Register(worldId: "", provider: new History { Context = "NewWorldOnly" });
            if (style == OrchestrationStyle.Plan)
                await session.DelegateTool.ExecuteAsync(subagent: "builder", task: "Place flags");
            else
                Assert.IsTrue(condition: session.Team.Start(subAgentId: "builder", task: "Place flags").Ok);

            AiTaskRequest copy = runner.Requests.Single();
            Assert.AreEqual(expected: "Place flags", actual: copy.Hint);
            Assert.IsNotNull(anObject: copy.WorldHistory);
            Assert.IsNull(anObject: copy.WorldHistory.Provider);
            Assert.AreEqual(expected: "NewWorldOnly", actual: routes.Resolve(actor: parent.ActorContext).GetStartContext());
        }

        [TestCase(OrchestrationStyle.Team, false)]
        [TestCase(OrchestrationStyle.Plan, false)]
        [TestCase(OrchestrationStyle.Team, true)]
        [TestCase(OrchestrationStyle.Plan, true)]
        public async Task ReplacingWorldWhileCopyRuns_BlocksContinuationAndOldWorldSuccess(
            OrchestrationStyle style, bool reportedDone)
        {
            object generation = new();
            SubAgentWorldHistoryRoutes routes = new();
            using IDisposable registration = routes.Register(currentWorld: () => ("world", generation),
                provider: new History(), allowUnidentified: true);
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) =>
                {
                    generation = new object();
                    return Task.FromResult(result: reportedDone ? SubAgentTestSupport.Answer(content: "Built the walls")
                        : SubAgentTestSupport.ModelReply(content: "I only read the docs"));
                }
            };
            using OrchestratorSessionRegistry sessions = new(
                worldHistory: null, options: new OrchestratorModeOptions { Style = style },
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner, worldHistoryRoutes: routes);
            OrchestratorSession session = sessions.GetOrCreate(conversationKey: "retiring");
            SubAgentParentContext parent = new(leadRoleId: "Agent", leadTraceId: "retiring");
            if (style == OrchestrationStyle.Team)
            {
                session.Team.SetLeadContext(parent: parent);
                session.Team.Start(subAgentId: "builder", task: "Build walls");
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                    session.Team.Snapshot()[index: 0].IsIdle));
                Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: session.Team.Snapshot()[index: 0].State);
                StringAssert.Contains(expected: "world was retired", actual: session.Team.TakeNotices()[index: 0].Text);
            }
            else
            {
                session.BeginPlan(goal: "Build walls", parent: parent);
                SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "Build walls");
                Assert.IsFalse(condition: result.Done);
            }
            Assert.IsTrue(condition: runner.Requests.Single().WorldHistory.Retired);
        }

        [TestCase(OrchestrationStyle.Team, "no_routes")]
        [TestCase(OrchestrationStyle.Team, "different_route")]
        [TestCase(OrchestrationStyle.Team, "new_generation")]
        [TestCase(OrchestrationStyle.Plan, "no_routes")]
        [TestCase(OrchestrationStyle.Plan, "different_route")]
        [TestCase(OrchestrationStyle.Plan, "new_generation")]
        public async Task MatchingLabelInAnotherWorldStartsWithoutPreviousWork(OrchestrationStyle style, string change)
        {
            const string firstWorld = "first-world";
            string nextWorld = change == "new_generation" ? firstWorld : "second-world";
            object generation = new();
            SubAgentWorldHistoryRoutes routes = change == "no_routes" ? null : new SubAgentWorldHistoryRoutes();
            using IDisposable registration = routes?.Register(currentWorld: () => (firstWorld, generation),
                provider: new History(), allowUnidentified: false);
            using IDisposable other = nextWorld == firstWorld ? null :
                routes?.Register(worldId: nextWorld, provider: new History());
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, _) => Task.FromResult(result: request.Hint == "Build the new launch pad"
                    ? SubAgentTestSupport.Answer(content: "New pad complete")
                    : SubAgentTestSupport.Incomplete(remaining: "Wire the old launch pad"))
            };
            using OrchestratorSessionRegistry sessions = new(worldHistory: null,
                options: new OrchestratorModeOptions { Style = style, MaxSubAgentAutoContinues = 0 },
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner, worldHistoryRoutes: routes);
            OrchestratorSession session = sessions.GetOrCreate(conversationKey: "shared-conversation");
            SubAgentParentContext InWorld(string id) =>
                new(leadRoleId: "Agent", leadTraceId: id, actorContext: new LocalActorIdentityProvider(
                    actorId: "player", sessionId: "session", worldId: id, grants: ActorGrantSet.None,
                    memoryScope: AgentMemoryScope.Empty).GetActorContext(roleId: "Agent"));

            if (style == OrchestrationStyle.Team)
            {
                session.Team.SetLeadContext(parent: InWorld(id: firstWorld));
                Assert.IsTrue(condition: session.Team.Start(subAgentId: "builder", task: "Build the old launch pad",
                    label: "Fireworks").Ok);
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                    session.Team.Snapshot()[index: 0].State == SubAgentMemberState.Paused));

                generation = new object();
                session.Team.SetLeadContext(parent: InWorld(id: nextWorld));
                SubAgentControlResult fresh = session.Team.Start(subAgentId: "builder", task: "Build the new launch pad",
                    label: "Fireworks");

                Assert.AreEqual(expected: "builder-2", actual: fresh.Agent);
                Assert.AreEqual(expected: "", actual: fresh.Message);
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                    session.Team.Snapshot()[index: 1].State == SubAgentMemberState.Finished));
                Assert.AreEqual(expected: 1, actual: session.Team.Snapshot()[index: 0].Turns);
            }
            else
            {
                OrchestrationPlan old = session.BeginPlan(goal: "Fireworks", parent: InWorld(id: firstWorld));
                string oldTask = old.DeclareTask(title: "Fireworks", subAgentId: "builder");
                SubAgentDelegationResult incomplete = await SubAgentTestSupport.Delegate(session: session,
                    task: "Build the old launch pad", taskId: oldTask);
                Assert.IsFalse(condition: incomplete.Done);
                session.CompletePlan(outcome: OrchestrationPlanState.Completed);

                generation = new object();
                OrchestrationPlan fresh = session.BeginPlan(goal: "Fireworks", parent: InWorld(id: nextWorld));
                string freshTask = fresh.DeclareTask(title: "Fireworks", subAgentId: "builder");
                SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session,
                    task: "Build the new launch pad", taskId: freshTask);

                Assert.IsTrue(condition: result.Done);
                Assert.AreEqual(expected: "", actual: result.Message);
            }

            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            Assert.AreEqual(expected: "Build the new launch pad", actual: runner.Requests[index: 1].Hint);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RebindingRefusesAWorkingTaskAndDiscardsItsRetiredReply(bool completed)
        {
            object generation = new();
            SubAgentWorldHistoryRoutes routes = new();
            using IDisposable registration = routes.Register(currentWorld: () => ("world", generation),
                provider: new History(), allowUnidentified: true);
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            using OrchestratorSessionRegistry sessions = new(worldHistory: null,
                options: new OrchestratorModeOptions(), subAgents: new SubAgentRegistry(definitions: new[]
                    { SubAgentTestSupport.Builder() }), subAgentRunner: runner, worldHistoryRoutes: routes);
            SubAgentTeam team = sessions.GetOrCreate(conversationKey: "rebind").Team;
            team.SetLeadContext(parent: new SubAgentParentContext(leadRoleId: "Agent", leadTraceId: "old"));
            SubAgentControlResult original = team.Start(subAgentId: "builder", task: "Build walls");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => runner.Held.Count == 1));
            generation = new object();
            team.SetLeadContext(parent: new SubAgentParentContext(leadRoleId: "Agent", leadTraceId: "new"));
            Assert.AreEqual(expected: SubAgentErrorCode.TaskWorldChanged,
                actual: team.SendTask(taskId: original.TaskId, message: "Build in the replacement world").ErrorCode);

            SubAgentControlResult replacement = team.Start(subAgentId: "builder", task: "Build in the replacement world");
            Assert.IsTrue(condition: replacement.Ok);
            Assert.That(actual: replacement.TaskId, expression: Is.Not.EqualTo(expected: original.TaskId));

            runner.Held[index: 0].SetResult(result: completed ? SubAgentTestSupport.Answer(content: "Old walls built")
                : SubAgentTestSupport.Incomplete(remaining: "Old walls remain"));

            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => runner.Held.Count == 2));
            Assert.IsTrue(condition: runner.Requests[index: 0].WorldHistory.Retired);
            Assert.IsFalse(condition: runner.Requests[index: 1].WorldHistory.Retired);
            Assert.AreEqual(expected: "", actual: team.Snapshot()[index: 0].LastAnswer);
            StringAssert.DoesNotContain(expected: "Old walls", actual: runner.Requests[index: 1].Hint);
            runner.Held[index: 1].SetResult(result: SubAgentTestSupport.Answer(content: "Replacement walls built"));
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                team.Snapshot()[index: 1].State == SubAgentMemberState.Finished));
            Assert.AreEqual(expected: "Replacement walls built", actual: team.Snapshot()[index: 1].LastAnswer);
        }

        [TestCase(arg: OrchestrationStyle.Team)]
        [TestCase(arg: OrchestrationStyle.Plan)]
        public async Task PausedTaskCanResumeOnlyInItsAdmittedWorld(OrchestrationStyle style)
        {
            History worldA = new() { Context = "World A context" };
            History worldB = new() { Context = "World B context" };
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (request, _) =>
                {
                    if (!request.Hint.StartsWith(value: "Place a flag", comparisonType: StringComparison.Ordinal))
                        return Task.FromResult(result: SubAgentTestSupport.Answer(content: "Flag work completed."));

                    IToolCallJournal journal = ToolCallJournalScope.Current;
                    ToolCallJournalCall call = new(traceId: request.TraceId, callId: "flag", toolName: "execute_lua",
                        canonicalArguments: "{}", isMutating: true);
                    journal.CallStarted(call: call);
                    journal.SideEffectStarted(call: call, source: "Placed a flag in world A");
                    journal.SideEffectFinished(call: call, source: "Placed a flag in world A", completed: true);
                    journal.CallFinished(call: call, resultText: "Old flag placed", succeeded: true);
                    return Task.FromResult(result: SubAgentTestSupport.Incomplete(remaining: "Mount the banner",
                        blockedBy: "needs the player"));
                }
            };
            using OrchestratorSessionRegistry sessions = new(worldHistory: worldA,
                options: new OrchestratorModeOptions { Style = style },
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner);
            OrchestratorSession session = sessions.GetOrCreate(conversationKey: "world-scoped-task");
            string taskId;
            if (style == OrchestrationStyle.Team)
            {
                taskId = session.Team.Start(subAgentId: "builder", task: "Place a flag").TaskId;
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () =>
                    session.Team.Snapshot()[index: 0].State == SubAgentMemberState.Paused));
            }
            else
            {
                session.BeginPlan(goal: "Place a flag", parent: SubAgentTestSupport.Parent());
                taskId = (await SubAgentTestSupport.Delegate(session: session, task: "Place a flag")).TaskId;
                session.CompletePlan(outcome: OrchestrationPlanState.Completed);
            }

            sessions.WorldHistory = worldB;
            if (style == OrchestrationStyle.Team)
                Assert.AreEqual(expected: SubAgentErrorCode.TaskWorldChanged,
                    actual: session.Team.SendTask(taskId: taskId, message: "Mount the banner").ErrorCode);
            else
            {
                session.BeginPlan(goal: "Continue in world B", parent: SubAgentTestSupport.Parent());
                Assert.AreEqual(expected: SubAgentErrorCode.TaskWorldChanged,
                    actual: (await SubAgentTestSupport.Delegate(session: session, task: "Mount the banner", taskId: taskId)).ErrorCode);
                session.CompletePlan(outcome: OrchestrationPlanState.Completed);
            }

            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            sessions.WorldHistory = worldA;
            if (style == OrchestrationStyle.Team)
            {
                Assert.IsTrue(condition: session.Team.SendTask(taskId: taskId, message: "Mount the banner").Ok);
                Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(condition: () => runner.Requests.Count == 2));
            }
            else
            {
                session.BeginPlan(goal: "Continue in world A", parent: SubAgentTestSupport.Parent());
                await SubAgentTestSupport.Delegate(session: session, task: "Mount the banner", taskId: taskId);
            }

            StringAssert.Contains(expected: "Old flag placed", actual: runner.Requests[index: 1].Hint);
            Assert.That(actual: runner.Requests[index: 1].WorldHistory.Provider, expression: Is.SameAs(expected: worldA));
        }

        [Test]
        public void ForwardingFallbackCarriesTheBoundWorldIdentity()
        {
            static ActorContext InWorld(string id) =>
                new LocalActorIdentityProvider(actorId: "player", sessionId: "session", worldId: id,
                    grants: ActorGrantSet.None, memoryScope: AgentMemoryScope.Empty).GetActorContext(roleId: "Agent");

            const string WorldA = "WorldAOnly";
            SubAgentWorldHistoryRoutes source = new();
            using IDisposable registration = source.Register(worldId: "world-a",
                provider: new History { Context = WorldA });
            ISubAgentWorldHistory bound = source.Resolve(actor: InWorld(id: "world-a"));
            Assert.IsNotNull(anObject: bound);
            ISubAgentWorldHistory wrapped = new ForwardingHistory(inner: bound);

            SubAgentWorldHistoryRoutes fallbackRoutes = new();
            ActorContext actorA = InWorld(id: "world-a");
            ISubAgentWorldHistory servedA = fallbackRoutes.Resolve(actor: actorA, fallback: wrapped);
            Assert.IsNotNull(anObject: servedA);
            Assert.AreEqual(expected: WorldA, actual: servedA.GetStartContext(actor: actorA));
            Assert.IsNull(anObject: fallbackRoutes.Resolve(actor: InWorld(id: "world-b"), fallback: wrapped));
        }

        [TestCase(arguments: new object[] { false, false })]
        [TestCase(arguments: new object[] { true, false })]
        [TestCase(arguments: new object[] { true, true })]
        public async Task ResolvedProviderUsedAsFallbackStillRetiresHeldResultsAndPlanStatus(bool wrap, bool copyRows)
        {
            object generation = new();
            History provider = new() { Context = "WorldOneOnly" };
            SubAgentWorldHistoryRoutes routes = new();
            using IDisposable published = routes.Register(currentWorld: () => ("unchanged", generation),
                provider: provider, allowUnidentified: true);
            ISubAgentWorldHistory bound = routes.Resolve(actor: null);
            ISubAgentWorldHistory supplied = wrap ? new ForwardingHistory(inner: bound, copyRows: copyRows) : bound;
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (task, _) =>
                {
                    provider.Record(caller: new AgentSessionMember(sessionKey: task.ConversationId, memberPath: task.AgentMemberPath)
                        { TraceId = task.TraceId }, id: 4, summary: "WorldOneOnly");
                    return Task.FromResult(result: SubAgentTestSupport.Answer(content: "Done."));
                }
            };
            using OrchestratorSession session = PlanSession(runner: runner, history: supplied);
            SubAgentDelegationResult result = await session.Delegator.DelegateAsync(request: new SubAgentDelegationRequest
            { SubAgentId = "builder", Task = "Place flags" });
            OrchestrationStatus status = session.Current;
            PlanTaskSnapshot taskBeforeLoad = status.Plan.Tasks.Single();
            IReadOnlyList<SubAgentWorldChange> retained = taskBeforeLoad.WorldChanges;
            Assert.AreEqual(expected: "WorldOneOnly", actual: retained.Single().Summary);
            StringAssert.Contains(expected: "WorldOneOnly", actual: result.ToToolResultJson());
            int storedRows = SubAgentWorldChangeReceipt.RetainedSize.Rows;

            generation = new object();
            provider.Context = "ReplacementOnly";
            Assert.IsNull(anObject: result.WorldChanges);
            Assert.IsNull(anObject: taskBeforeLoad.WorldChanges);
            Assert.AreEqual(expected: 0, actual: retained.Count);
            Assert.Throws<InvalidOperationException>(code: () => _ = retained[0]);
            Assert.AreEqual(expected: SubAgentWorldHistoryRoutes.Binding.Replaced, actual: status.WorldHistoryNotice);
            Assert.AreEqual(expected: storedRows - 1, actual: SubAgentWorldChangeReceipt.RetainedSize.Rows);
            JObject retired = JObject.Parse(json: result.ToToolResultJson());
            Assert.IsNull(anObject: retired["world_changes"]);
            Assert.AreEqual(expected: SubAgentWorldHistoryRoutes.Binding.Replaced, actual: (string)retired["world_history_notice"]);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task CompletedReceiptsAndSnapshotsDoNotHoldTheProvidersBuffer(bool scoped)
        {
            (WeakReference Provider, WeakReference Buffer, SubAgentDelegationResult Result, OrchestrationStatus Status)
                probe = await CompleteAndReleaseProvider(scoped: scoped);
            await Task.Yield();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.IsFalse(condition: probe.Provider.IsAlive);
            Assert.IsFalse(condition: probe.Buffer.IsAlive);
            Assert.AreEqual(expected: SubAgentWorldHistoryRoutes.Binding.Replaced, actual: probe.Result.WorldHistoryNotice);
            Assert.AreEqual(expected: SubAgentWorldHistoryRoutes.Binding.Replaced, actual: probe.Status.WorldHistoryNotice);
            Assert.IsNull(anObject: probe.Status.Plan.Tasks.Single().WorldChanges);
            Assert.IsNull(anObject: JObject.Parse(json: probe.Result.ToToolResultJson())["world_changes"]);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task<(WeakReference Provider, WeakReference Buffer, SubAgentDelegationResult Result, OrchestrationStatus Status)>
            CompleteAndReleaseProvider(bool scoped)
        {
            ISubAgentWorldHistory history = new FixedHistory(rows: new[] { new SubAgentWorldChange(id: 13, summary: "Placed one flag.") });
            SubAgentWorldHistoryRoutes routes = new();
            using IDisposable route = scoped ? routes.Register(worldId: "", provider: history) : null;
            ForwardingHistory provider = new(inner: scoped ? routes.Resolve(actor: null) : history, bufferBytes: 1_048_576);
            using OrchestratorSession session = PlanSession(runner: new ScriptedSubAgentRunner(), history: provider);
            SubAgentDelegationResult result = await session.Delegator.DelegateAsync(request: new SubAgentDelegationRequest
            { SubAgentId = "builder", Task = "Place flags" });
            session.CompletePlan(outcome: OrchestrationPlanState.Completed);
            OrchestrationStatus status = session.Current;
            Assert.AreEqual(expected: 13, actual: result.WorldChanges.Single().Id);
            Assert.AreEqual(expected: 13, actual: status.Plan.Tasks.Single().WorldChanges.Single().Id);
            if (route != null)
            {
                int beforeDisposal = SubAgentWorldChangeReceipt.RetainedSize.Rows;
                route.Dispose();
                Assert.AreEqual(expected: beforeDisposal - 1, actual: SubAgentWorldChangeReceipt.RetainedSize.Rows);
            }

            return (new WeakReference(target: provider), new WeakReference(target: provider.Buffer), result, status);
        }

        private sealed class ForwardingHistory : ISubAgentWorldHistory
        {
            private readonly ISubAgentWorldHistory _inner;
            private readonly bool _copyRows;
            internal readonly byte[] Buffer;

            internal ForwardingHistory(ISubAgentWorldHistory inner, int bufferBytes = 0, bool copyRows = false)
            {
                _inner = inner;
                _copyRows = copyRows;
                Buffer = bufferBytes > 0 ? new byte[bufferBytes] : Array.Empty<byte>();
            }

            public string WorldHistoryNotice => _inner.WorldHistoryNotice;
            public string BoundWorldId => _inner.BoundWorldId;
            public string GetStartContext() => _inner.GetStartContext();
            public string GetStartContext(ActorContext? actor) => _inner.GetStartContext(actor: actor);
            public IReadOnlyList<SubAgentWorldChange> GetRunChanges(AgentSessionMember member, string traceId)
            {
                IReadOnlyList<SubAgentWorldChange> changes = _inner.GetRunChanges(member: member, traceId: traceId);
                return _copyRows ? changes.ToArray() : changes;
            }
            public ISubAgentWorldChangeRun TrackRun(AgentSessionMember member, string traceId) =>
                _inner.TrackRun(member: member, traceId: traceId);
        }

        [TestCase(arg: 1)]
        [TestCase(arg: 8)]
        public async Task CompletedConversationsShareOneReceiptBudget(int rowsPerCall)
        {
            SubAgentWorldChange[] rows = new SubAgentWorldChange[rowsPerCall];
            string oversized = new(c: 'x', count: 8000);
            for (int index = 0; index < rows.Length; index++)
                rows[index] = new SubAgentWorldChange(id: index + 1, summary: oversized, status: oversized,
                    observedWrites: true, expired: false, origin: oversized);

            using OrchestratorSessionRegistry sessions = new(worldHistory: new FixedHistory(rows: rows),
                options: new OrchestratorModeOptions(),
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: new ScriptedSubAgentRunner());
            List<OrchestrationStatus> completed = new();
            SubAgentDelegationResult oldest = null;
            IReadOnlyList<SubAgentWorldChange> heldRows = null;
            for (int index = 0; index < 300; index++)
            {
                OrchestratorSession session = sessions.GetOrCreate(conversationKey: "conversation-" + index);
                session.BeginPlan(goal: "Build", parent: SubAgentTestSupport.Parent());
                SubAgentDelegationResult result = await session.Delegator.DelegateAsync(request: new SubAgentDelegationRequest
                { SubAgentId = "builder", Task = "Build a flag" });
                Assert.IsTrue(condition: result.Ok);
                if (index == 0)
                {
                    oldest = result;
                    heldRows = result.WorldChanges;
                    Assert.AreEqual(expected: rowsPerCall, actual: heldRows.Count);
                }
                session.CompletePlan(outcome: OrchestrationPlanState.Completed);
                completed.Add(item: session.Current);
            }

            PlanTaskSnapshot[] tasks = completed.Select(status => status.Plan.Tasks.Single()).ToArray();
            int retained = tasks.Sum(task => task.WorldChanges.Count);
            int characters = tasks.SelectMany(task => task.WorldChanges)
                .Sum(row => row.Summary.Length + row.Status.Length + row.Origin.Length);
            Assert.LessOrEqual(arg1: retained, arg2: SubAgentWorldChangeReceipt.MaximumRetainedRows);
            Assert.LessOrEqual(arg1: characters, arg2: SubAgentWorldChangeReceipt.MaximumRetainedChars);
            Assert.LessOrEqual(arg1: tasks.Count(task => task.WorldChanges.Count != 0),
                arg2: SubAgentWorldChangeReceipt.MaximumRetainedReceipts);
            Assert.AreEqual(expected: rowsPerCall, actual: tasks[299].WorldChanges.Count);
            Assert.AreEqual(expected: 0, actual: heldRows.Count);
            Assert.AreEqual(expected: rowsPerCall, actual: tasks[0].WorldChangesOmitted);
            Assert.AreEqual(expected: SubAgentWorldChangeReceipt.EvictionNotice, actual: tasks[0].WorldHistoryNotice);

            JObject evicted = JObject.Parse(json: oldest.ToToolResultJson());
            Assert.AreEqual(expected: rowsPerCall, actual: (int)evicted["world_changes_omitted"]);
            Assert.AreEqual(expected: SubAgentWorldChangeReceipt.EvictionNotice, actual: (string)evicted["world_changes_note"]);
            (int receipts, int totalRows, int text) = SubAgentWorldChangeReceipt.RetainedSize;
            Assert.LessOrEqual(arg1: receipts, arg2: SubAgentWorldChangeReceipt.MaximumRetainedReceipts);
            Assert.LessOrEqual(arg1: totalRows, arg2: SubAgentWorldChangeReceipt.MaximumRetainedRows);
            Assert.LessOrEqual(arg1: text, arg2: SubAgentWorldChangeReceipt.MaximumRetainedChars);
        }

        [Test]
        public async Task FailedReceiptDoesNotAppendAdviceToTheLegacyError()
        {
            string message = new(c: 'x', count: 200_000);
            ScriptedSubAgentRunner runner = new()
            {
                OnRun = (_, _) => Task.FromResult(result: new LlmCompletionResult { Error = message })
            };
            using OrchestratorSession observed = PlanSession(runner: runner, history: new FixedHistory(rows: new[]
            {
                new SubAgentWorldChange(id: 1, summary: "Placed a flag.")
            }));
            using OrchestratorSession ordinary = PlanSession(runner: runner, history: null);

            SubAgentDelegationRequest request = new() { SubAgentId = "builder", Task = "Build a flag" };
            SubAgentDelegationResult expected = await ordinary.Delegator.DelegateAsync(request: request);
            SubAgentDelegationResult failed = await observed.Delegator.DelegateAsync(request: request);
            Assert.AreEqual(expected: expected.Message, actual: failed.Message);
            JObject result = JObject.Parse(json: failed.ToToolResultJson());
            Assert.AreEqual(expected: "Read world_changes before delegating again.", actual: (string)result["world_changes_note"]);
        }

        private sealed class FixedHistory : ISubAgentWorldHistory
        {
            private readonly IReadOnlyList<SubAgentWorldChange> _rows;
            internal FixedHistory(IReadOnlyList<SubAgentWorldChange> rows) => _rows = rows;
            public string GetStartContext() => "";
            public IReadOnlyList<SubAgentWorldChange> GetRunChanges(AgentSessionMember member, string traceId) => _rows;
        }

        [Test]
        public async Task FaultingHistoryProviderCannotChangeTheDelegatedOutcome()
        {
            ScriptedSubAgentRunner ordinaryRunner = new();
            using OrchestratorSession ordinary = PlanSession(runner: ordinaryRunner, history: null);
            string expected = await ordinary.DelegateTool.ExecuteAsync(subagent: "builder", task: "Place flags");

            ScriptedSubAgentRunner faultedRunner = new();
            using OrchestratorSession observed = PlanSession(runner: faultedRunner, history: new ThrowingHistory());
            string actual = await observed.DelegateTool.ExecuteAsync(subagent: "builder", task: "Place flags");
            Assert.AreEqual(expected: expected, actual: actual);
            Assert.AreEqual(expected: ordinaryRunner.Requests[0].Hint, actual: faultedRunner.Requests[0].Hint);
        }

        private sealed class ThrowingHistory : ISubAgentWorldHistory
        {
            public string GetStartContext() => throw new InvalidOperationException(message: "Context failed.");
            public ISubAgentWorldChangeRun TrackRun(AgentSessionMember member, string traceId) =>
                throw new InvalidOperationException(message: "Tracking failed.");
            public IReadOnlyList<SubAgentWorldChange> GetRunChanges(AgentSessionMember member, string traceId) =>
                throw new InvalidOperationException(message: "Receipt failed.");
        }

        private static OrchestratorSession PlanSession(IAiTaskResultService runner, ISubAgentWorldHistory history)
        {
            OrchestratorSession session = new(conversationId: "conversation-1", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: runner, worldHistory: history);
            session.BeginPlan(goal: "Build flags", parent: SubAgentTestSupport.Parent());
            return session;
        }

        private sealed class History : ISubAgentWorldHistory
        {
            public string Context = "";
            public AgentSessionMember Caller;
            private SubAgentWorldChange _change;

            public string GetStartContext() => Context;

            public void Record(AgentSessionMember caller, long id, string summary)
            {
                Caller = caller;
                _change = new SubAgentWorldChange(id: id, summary: summary);
            }

            public IReadOnlyList<SubAgentWorldChange> GetRunChanges(AgentSessionMember member, string traceId)
            {
                return member.Equals(other: Caller) && string.Equals(a: traceId, b: Caller.TraceId,
                    comparisonType: StringComparison.Ordinal)
                    ? new[] { _change }
                    : Array.Empty<SubAgentWorldChange>();
            }
        }
    }
}
