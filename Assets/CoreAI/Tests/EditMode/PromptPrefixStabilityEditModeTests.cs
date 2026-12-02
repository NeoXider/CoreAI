#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.ChatOverlay;
using CoreAI.Core.Tests.EditMode.SubAgents;
using CoreAI.Diagnostics;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Prompt-prefix stability of real requests (see <see cref="PromptPrefixHarness"/>): the serialized request of the
    /// next turn, tool roundtrip, continued step or sibling sub-agent must start with the exact bytes of the stable
    /// prefix of the request before it, because that start is all a provider's prompt cache can serve. Every check
    /// names the floor in bytes and tokens and fails with the first differing position. The per-flow sizes are
    /// written to the test output; <c>dev-docs/PROMPT_CACHING.md</c> lists them.
    /// </summary>
    [TestFixture]
    public sealed class PromptPrefixStabilityEditModeTests
    {
        /// <summary>OpenAI's caching minimum: a shared start below it is never served from the cache.</summary>
        private const int CacheMinimumTokens = 1024;

        [TestCase(false)]
        [TestCase(true)]
        public async Task OverdueReminderAndLiveModNoteAppendAfterTheSameWireHistory(bool anthropic)
        {
            PromptPrefixHarness harness = new(agentPrompt: true, anthropic: anthropic);
            LlmTurnInbox inbox = new();
            inbox.ConfigureLead(delegateTool: "agent_start", remindAfter: 2);
            const string ok = "{\"success\":true}";
            int round = 0;
            string WriteMod(string action, string mod_id, string code, string folder = "") => ok;
            string ReadLogs(string mod_id, string level, int max_entries, bool since_reload)
            {
                Assert.AreEqual(expected: "sign", actual: mod_id);
                Assert.IsTrue(condition: since_reload);
                int count = round == 3 ? 1 : 2;
                return $"{{\"success\":true,\"count\":{count},\"next_sequence\":{7 + count},\"logs\":\"[8] Missing hook\"}}";
            }

            harness.Transport.Reply = _ =>
            {
                round++;
                if (round == 1)
                {
                    inbox.TryPost(text: "and an airplane");
                    return harness.Transport.ToolCall(name: "paint", argumentsJson: "{}");
                }
                if (round == 2)
                    return harness.Transport.ToolCall(name: "file",
                        argumentsJson: "{\"action\":\"write\",\"file_path\":\"mods/hud/sign.lua\",\"content\":\"return true\"}");

                return "{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\"," +
                       "\"content\":\"The sign is ready to check.\"},\"finish_reason\":\"stop\"}]}";
            };

            await harness.Client.CompleteAsync(request: new LlmCompletionRequest
            {
                AgentRoleId = "Agent", SystemPrompt = "Stable system", UserPayload = "Paint and change the sign.",
                ChatHistory = new Microsoft.Extensions.AI.ChatMessage[]
                {
                    new(role: Microsoft.Extensions.AI.ChatRole.User, content: "Earlier player request"),
                    new(role: Microsoft.Extensions.AI.ChatRole.Assistant, content: "Earlier assistant answer")
                },
                Inbox = inbox, ModVerification = new LeadModVerification(), ReviewModErrors = true,
                Tools = new ILlmTool[]
                {
                    new DelegateLlmTool(name: "paint", description: "Paint the sign.", action: (Func<string>)(() => ok)),
                    new DelegateLlmTool(name: "manage_mods", description: "Write a mod.",
                        action: (Func<string, string, string, string, string>)WriteMod),
                    new DelegateLlmTool(name: "get_mod_logs", description: "Read mod logs.",
                        action: (Func<string, string, int, bool, string>)ReadLogs),
                    FileLlmTool.Create()
                }
            });

            Assert.AreEqual(expected: 5, actual: round);
            string original = harness.Transport.Bodies[index: 2];
            JObject followUp = JObject.Parse(json: harness.Transport.Bodies[index: 3]);
            JArray messages = (JArray)followUp[key: "messages"];
            JArray tail = anthropic ? (JArray)messages.Last[key: "content"] : messages;
            string Content(JToken item) => item[key: anthropic ? "text" : "content"]?.ToString();
            StringAssert.Contains(expected: "sign logged 1 runtime error(s) since load", actual: Content(item: tail.Last));
            StringAssert.Contains(expected: "[queued-player-1] and an airplane", actual: Content(item: tail[index: tail.Count - 2]));
            tail.RemoveAt(index: tail.Count - 1);
            tail.RemoveAt(index: tail.Count - 1);
            if (anthropic && tail.Count == 0) messages.RemoveAt(index: messages.Count - 1);

            CollectionAssert.AreEqual(expected: LlmChatMessageAssembly.PartsOfWireBody(bodyJson: original)
                    .Select(part => part.Text),
                actual: LlmChatMessageAssembly.PartsOfWireBody(bodyJson: followUp.ToString(formatting: Formatting.None))
                    .Select(part => part.Text));
            StringAssert.Contains(expected: "sign logged 2 runtime error(s) since load", actual: harness.Transport.Bodies[index: 4]);
        }

        [Test]
        public void AgentRolePrompt_StaysWithinItsBudget_AndRequiresVisibleVerifiedAction()
        {
            const int BudgetTokens = 500;
            string prompt = BuiltInAgentSystemPromptTexts.Agent;
            int tokens = new PromptTokenCostMeter().CountText(text: prompt);
            Assert.LessOrEqual(arg1: tokens, arg2: BudgetTokens,
                message: "Keep worked examples in on-demand skills. The previous role prompt cost 587 tokens.");
            foreach (string rule in new[]
                     {
                         "'I want a plane' as build requests", "make visible progress in the same turn or name the blocker",
                         "Declare or delegate work when required", "check clearance as needed", "first safe edit small",
                         "background jobs", "At most two camera captures",
                         "Read each needed section once per task", "clean mod logs", "not yet verified",
                         "Never write the state you check", "gui_tree to check the new UI against existing ScreenGuis",
                         "overlaps and off-screen elements"
                     })
                StringAssert.Contains(expected: rule, actual: prompt);
            TestContext.Out.WriteLine(value: $"Agent role prompt: {tokens} estimated tokens (budget {BudgetTokens}).");
        }

        [Test]
        public async Task FirstAgentRequest_LimitsWorldEditsToTheTaskAndCleansUpTemporaryChecks()
        {
            PromptPrefixHarness harness = new(agentPrompt: true);
            Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "Change the existing sign text to Welcome."));
            JArray messages = (JArray)JObject.Parse(json: harness.Transport.Bodies[0])[key: "messages"];
            string prompt = messages.First(message => (string)message[key: "role"] == "system")
                .Value<string>(key: "content");

            StringAssert.DoesNotContain(expected: "Add one visible part per edit", actual: prompt);
            StringAssert.Contains(expected: "Create only what the task requires", actual: prompt);
            StringAssert.Contains(expected: "Prefer read-only checks", actual: prompt);
            StringAssert.Contains(expected: "Destroy any temporary objects in the same call even on error", actual: prompt);
        }

        [Test]
        public async Task ProjectWarning_UsesExistingRequestAndCachedProjectTokens()
        {
            PromptPrefixHarness harness = new();
            ShortProjectContext project = new();
            harness.Policy.ProjectContextProvider = project;
            Assert.That(project.Context.Tokens, Is.LessThan(expected: 80));
            Assert.That(await harness.LeadTurnAsync(hint: "Explain our current project."), Is.True);
            StringAssert.Contains(expected: "Short project evidence", actual: harness.Transport.Bodies[0]);
            StringAssert.Contains(expected: "full request over the agent context budget", actual: harness.Transport.Bodies[0]);
        }

        private sealed class ShortProjectContext : ICoreAIProjectContextProvider
        {
            internal CoreAIProjectInstructionContext Context { get; }

            internal ShortProjectContext()
            {
                CoreAIProjectInstructions instructions = new();
                instructions.Budget.StartCeilingTokens = 80;
                Context = instructions.Render(files: CoreAIProjectFiles.FromFiles(files: new[]
                {
                    new CoreAIProjectFile(path: "AGENTS.md", content: "Short project evidence")
                }), scopes: null);
            }

            public string BuildContext(AiTaskRequest request, string roleId, string traceId) => Context.Text;

            public CoreAIProjectInstructionContext GetProjectContext(AiTaskRequest request) => Context;
        }

        [Test]
        public async Task MultiTurnSessionWithToolCalls_EveryRequestRepeatsThePreviousStablePrefix()
        {
            PromptPrefixHarness harness = new();

            for (int turn = 1; turn <= 3; turn++)
                Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "How much iron is in stock? (" + turn + ")"));

            List<List<PromptPrefixPart>> requests = harness.Requests();
            Assert.AreEqual(expected: 6, actual: requests.Count, message: "Three turns of a tool call and an answer.");
            AssertChain(flow: "multi-turn", requests: requests, from: 0);
        }

        [Test]
        public async Task StopMidTurnThenContinue_TheNextTurnRepeatsTheStoppedRequestsStablePrefix()
        {
            PromptPrefixHarness harness = new();
            Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "How much iron is in stock?"));

            using CancellationTokenSource stop = new();
            harness.Transport.Reply = body =>
            {
                if (LastRole(body: body) != "tool") return null;

                stop.Cancel();
                throw new OperationCanceledException(token: stop.Token);
            };
            Assert.IsFalse(condition: await harness.LeadTurnAsync(hint: "And how much gold?",
                    cancellationToken: stop.Token), message: "The player stops the turn after its tool call.");
            harness.Transport.Reply = null;
            Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "Continue."));

            List<List<PromptPrefixPart>> requests = harness.Requests();
            Assert.AreEqual(expected: 6, actual: requests.Count);
            AssertChain(flow: "stop then continue", requests: requests, from: 0);
            StringAssert.Contains(expected: "gold", actual: PromptPrefixDiff.Render(parts: requests[index: 4]),
                message: "The stopped turn's user line is in the history of the continued turn.");
        }

        [Test]
        public async Task SubAgentTimeoutAutoContinueThenAgentSend_ContinuedStepsRepeatSystemToolsAndTask()
        {
            PromptPrefixHarness harness = new();
            harness.Transport.Reply = body =>
            {
                if (!IsWorker(body: body)) return null;

                string payload = LastUserText(body: body);
                bool continuing = payload.Contains(value: "You are continuing");
                if (LastRole(body: body) == "user")
                    return continuing ? WorkerReply(harness: harness, report: "Counted 12 iron.") : null;

                if (!continuing) throw new TimeoutException(message: "the model server timed out");

                return WorkerReply(harness: harness, report: "Counted.");
            };
            SimulatedOrchestrationClock clock = new();
            SubAgentTeam team = Team(harness: harness, clock: clock);

            // WHY: the scripted timeout is logged as an error by the orchestrator; a host logger would fail the run.
            ILog hostLog = Log.Instance;
            CollectingLog collected = new();
            Log.Instance = collected;
            try
            {
                Assert.IsTrue(condition: team.Start(subAgentId: "counter", task: "Count the iron in stock.").Ok);
                await clock.RunUntilAsync(
                    condition: () => Member(team: team, index: 0).State == SubAgentMemberState.Finished,
                    maxSeconds: 600, because: "the step times out, continues and finishes");
                Assert.IsTrue(condition: team.Send(agent: "counter-1", message: "Now count the gold too.").Ok);
                await clock.RunUntilAsync(
                    condition: () => Member(team: team, index: 0).State == SubAgentMemberState.Finished,
                    maxSeconds: 600, because: "agent_send runs a second turn");
            }
            finally
            {
                Log.Instance = hostLog;
            }

            Assert.IsTrue(condition: collected.Errors.Any(predicate: error => error.Contains(value: "timed out")),
                message: "The scripted timeout is reported once as a task failure.");

            List<List<PromptPrefixPart>> worker = WorkerRequests(harness: harness);
            Assert.AreEqual(expected: 4, actual: worker.Count,
                message: "Step 1 (tool call, then a timeout), the continued step, and the agent_send turn.");
            AssertExtends(flow: "sub-agent step 1", previous: worker[index: 0], next: worker[index: 1]);
            PromptPrefixComparison continued = AssertFromUserMessage(flow: "auto-continue",
                previous: worker[index: 1], next: worker[index: 2]);
            Assert.Greater(arg1: continued.Column + continued.Line, arg2: 2,
                message: "A continued step starts with the task it continues: " + continued.Describe());
            AssertFromUserMessage(flow: "agent_send", previous: worker[index: 2], next: worker[index: 3]);
        }

        [Test]
        public async Task TwoSubAgentsOfOneKind_ShareEverythingBeforeTheirTask()
        {
            PromptPrefixHarness harness = new();
            harness.Transport.Reply = body => IsWorker(body: body) ? WorkerReply(harness: harness, report: "Counted.") : null;
            SimulatedOrchestrationClock clock = new();
            SubAgentTeam team = Team(harness: harness, clock: clock);

            Assert.IsTrue(condition: team.Start(subAgentId: "counter", task: "Count the iron in stock.").Ok);
            Assert.IsTrue(condition: team.Start(subAgentId: "counter", task: "Count the gold in stock.").Ok);
            await clock.RunUntilAsync(condition: () => team.Snapshot().All(member => member.State ==
                                                                                      SubAgentMemberState.Finished),
                maxSeconds: 600, because: "both workers answer");

            List<List<PromptPrefixPart>> worker = WorkerRequests(harness: harness);
            Assert.AreEqual(expected: 2, actual: worker.Count);
            AssertFromUserMessage(flow: "second sub-agent", previous: worker[index: 0], next: worker[index: 1]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AgentPrompt_SessionStopAndContinue_HoldTheFloors(bool anthropic)
        {
            PromptPrefixHarness harness = new(agentPrompt: true, anthropic: anthropic);
            for (int turn = 1; turn <= 2; turn++)
                Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "How much iron is in stock? (" + turn + ")"));

            using CancellationTokenSource stop = new();
            harness.Transport.Reply = body =>
            {
                if (LastRole(body: body) != "tool") return null;

                stop.Cancel();
                throw new OperationCanceledException(token: stop.Token);
            };
            Assert.IsFalse(condition: await harness.LeadTurnAsync(hint: "And how much gold?",
                cancellationToken: stop.Token));
            harness.Transport.Reply = null;
            Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "Continue."));

            List<List<PromptPrefixPart>> requests = harness.Requests();
            Assert.AreEqual(expected: 8, actual: requests.Count);
            if (anthropic)
            {
                AssertAnthropicShared(flow: "session continues", previous: harness.Transport.Bodies[index: 0],
                    next: harness.Transport.Bodies[index: 2]);
                AssertAnthropicShared(flow: "session grows", previous: harness.Transport.Bodies[index: 2],
                    next: harness.Transport.Bodies[index: 4]);
                AssertAnthropicShared(flow: "stop then continue", previous: harness.Transport.Bodies[index: 5],
                    next: harness.Transport.Bodies[index: 6]);
                Assert.Greater(arg1: AnthropicBreakpoints(json: harness.Transport.Bodies[index: 6]).Count,
                    arg2: AnthropicBreakpoints(json: harness.Transport.Bodies[index: 0]).Count);
            }
            else AssertChain(flow: "Agent prompt: session, stop, continue", requests: requests, from: 0);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AgentPrompt_CopyAutoContinueAgentSendAndASecondCopy_HoldTheFloors(bool anthropic)
        {
            PromptPrefixHarness harness = new(agentPrompt: true, anthropic: anthropic);
            harness.Transport.Reply = body =>
            {
                if (!IsAgentCopy(body: body)) return null;

                string payload = LastUserText(body: body);
                bool continuing = payload.Contains(value: "You are continuing");
                if (LastRole(body: body) == "user")
                    return continuing || payload.Contains(value: "gold")
                        ? WorkerReply(harness: harness, report: "Counted.")
                        : null;

                if (!continuing) throw new TimeoutException(message: "the model server timed out");

                return WorkerReply(harness: harness, report: "Counted.");
            };
            SimulatedOrchestrationClock clock = new();
            SubAgentTeam team = AgentTeam(harness: harness, clock: clock);

            // WHY: the scripted timeout is logged as an error by the orchestrator; a host logger would fail the run.
            ILog hostLog = Log.Instance;
            Log.Instance = new CollectingLog();
            try
            {
                Assert.IsTrue(condition: team.Start(subAgentId: "agent", task: "Count the iron in stock.").Ok);
                await clock.RunUntilAsync(
                    condition: () => Member(team: team, index: 0).State == SubAgentMemberState.Finished,
                    maxSeconds: 600, because: "the step times out, continues and finishes");
                Assert.IsTrue(condition: team.Send(agent: "agent-1", message: "Now count the copper too.").Ok);
                await clock.RunUntilAsync(
                    condition: () => Member(team: team, index: 0).State == SubAgentMemberState.Finished,
                    maxSeconds: 600, because: "agent_send runs a second turn");
                Assert.IsTrue(condition: team.Start(subAgentId: "agent", task: "Count the gold in stock.").Ok);
                await clock.RunUntilAsync(condition: () => team.Snapshot().All(member =>
                        member.State == SubAgentMemberState.Finished),
                    maxSeconds: 600, because: "the second copy answers");
            }
            finally
            {
                Log.Instance = hostLog;
            }

            List<string> copyBodies = harness.Transport.Bodies
                .Where(body => IsAgentCopy(body: JObject.Parse(json: body))).ToList();
            if (anthropic)
            {
                Assert.AreEqual(expected: 5, actual: copyBodies.Count);
                AssertAnthropicShared(flow: "copy auto-continue", previous: copyBodies[index: 1], next: copyBodies[index: 2]);
                AssertAnthropicShared(flow: "copy agent_send", previous: copyBodies[index: 2], next: copyBodies[index: 3]);
                AssertAnthropicShared(flow: "second copy", previous: copyBodies[index: 0], next: copyBodies[index: 4]);
                return;
            }
            List<List<PromptPrefixPart>> copies = copyBodies.Select(LlmChatMessageAssemblyParts).ToList();
            Assert.AreEqual(expected: 5, actual: copies.Count,
                message: "Step 1 (tool call, then a timeout), the continued step, the agent_send turn, the second copy.");
            AssertExtends(flow: "Agent copy step 1", previous: copies[index: 0], next: copies[index: 1]);
            AssertFromUserMessage(flow: "Agent copy auto-continue", previous: copies[index: 1], next: copies[index: 2]);
            AssertFromUserMessage(flow: "Agent copy agent_send", previous: copies[index: 2], next: copies[index: 3]);
            AssertFromUserMessage(flow: "second Agent copy", previous: copies[index: 0], next: copies[index: 4]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AgentPrompt_LeadAndCopy_ShareToolsAndSystemPrompt_TheAddOnsRideInTheTail(bool anthropic)
        {
            (List<PromptPrefixPart> lead, List<PromptPrefixPart> copy) =
                await LeadAndFirstCopyAsync(toolSet: SubAgentToolSet.SameAsLead, anthropic: anthropic);

            PromptPrefixPart leadSystem = lead.First(part => part.Label.EndsWith(value: "(system)") || part.Label == "instructions");
            Assert.AreEqual(expected: lead.First(part => part.Label == "tools").Text,
                actual: copy.First(part => part.Label == "tools").Text,
                message: "one tool list, byte for byte: the role's tools, then the Team controls");
            Assert.AreEqual(expected: leadSystem.Text, actual: copy.First(part => part.Label == leadSystem.Label).Text,
                message: "one Agent system prompt, byte for byte, for the lead and its copy");
            StringAssert.Contains(expected: "You are the Agent", actual: leadSystem.Text);
            StringAssert.DoesNotContain(expected: "## Sub-agents", actual: leadSystem.Text);
            StringAssert.Contains(expected: "## Sub-agents", actual: PromptPrefixDiff.Render(parts: lead),
                message: "the LEAD add-on is in the lead's tail");
            StringAssert.Contains(expected: "## Your task", actual: PromptPrefixDiff.Render(parts: copy),
                message: "the WORKER add-on is in the copy's tail");
            StringAssert.Contains(expected: FinishTaskTool.ToolName, actual: copy.First(part => part.Label == "tools").Text);
            StringAssert.DoesNotContain(expected: SubAgentOutcome.Instructions,
                actual: PromptPrefixDiff.Render(parts: copy));

            PromptPrefixComparison leadToCopy = PromptPrefixDiff.Compare(previous: lead, next: copy);
            int stableBytes = Encoding.UTF8.GetByteCount(s: PromptPrefixDiff.Render(
                parts: lead.TakeWhile(part => part.Label == "tools" || part.Label == leadSystem.Label).ToList()));
            Report(flow: "SameAsLead: lead to its first copy", comparison: leadToCopy, floorBytes: stableBytes);
            Assert.GreaterOrEqual(arg1: leadToCopy.CommonBytes, arg2: stableBytes,
                message: "the copy repeats the lead's tools and system prompt: " + leadToCopy.Describe());
            Assert.GreaterOrEqual(arg1: leadToCopy.CommonTokens, arg2: CacheMinimumTokens);
        }

        [Test]
        public async Task AgentPrompt_LeadAndCopy_Reduced_DifferInTheToolList()
        {
            (List<PromptPrefixPart> lead, List<PromptPrefixPart> copy) =
                await LeadAndFirstCopyAsync(toolSet: SubAgentToolSet.Reduced);

            PromptPrefixComparison leadToCopy = PromptPrefixDiff.Compare(previous: lead, next: copy);
            Report(flow: "Reduced: lead to its first copy", comparison: leadToCopy, floorBytes: 0);
            Assert.AreEqual(expected: "tools", actual: leadToCopy.PartLabel,
                message: "a reduced copy sends a smaller tool list, so it shares no cached start with the lead");
        }

        [TestCase(arg: SubAgentToolSet.SameAsLead)]
        [TestCase(arg: SubAgentToolSet.Reduced)]
        public async Task AgentPrompt_PlanStyle_LeadAndCopy_FollowTheSameRule(SubAgentToolSet toolSet)
        {
            (List<PromptPrefixPart> lead, List<PromptPrefixPart> copy) =
                await LeadAndFirstCopyAsync(toolSet: toolSet, style: OrchestrationStyle.Plan);

            PromptPrefixComparison leadToCopy = PromptPrefixDiff.Compare(previous: lead, next: copy);
            int stableBytes = Encoding.UTF8.GetByteCount(s: PromptPrefixDiff.Render(
                parts: lead.TakeWhile(part => part.Label == "tools" || part.Label.EndsWith(value: "(system)")).ToList()));
            Report(flow: toolSet + ", Plan style: lead to its first copy", comparison: leadToCopy,
                floorBytes: toolSet == SubAgentToolSet.SameAsLead ? stableBytes : 0);
            if (toolSet == SubAgentToolSet.SameAsLead)
                Assert.GreaterOrEqual(arg1: leadToCopy.CommonBytes, arg2: stableBytes,
                    message: "the copy carries the lead's plan tools too, refused at call time: " +
                             leadToCopy.Describe());
            else
                Assert.AreEqual(expected: "tools", actual: leadToCopy.PartLabel);
        }

        [Test]
        public async Task AgentPrompt_TheCopysFirstRequest_UnderEachToolSet_IsMeasured()
        {
            foreach (OrchestrationStyle style in new[] { OrchestrationStyle.Team, OrchestrationStyle.Plan })
            foreach (SubAgentToolSet toolSet in new[] { SubAgentToolSet.SameAsLead, SubAgentToolSet.Reduced })
            {
                (List<PromptPrefixPart> lead, List<PromptPrefixPart> copy) =
                    await LeadAndFirstCopyAsync(toolSet: toolSet, style: style);
                PromptPrefixComparison leadToCopy = PromptPrefixDiff.Compare(previous: lead, next: copy);
                int leadBytes = Encoding.UTF8.GetByteCount(s: PromptPrefixDiff.Render(parts: lead));
                int copyBytes = Encoding.UTF8.GetByteCount(s: PromptPrefixDiff.Render(parts: copy));
                int copyTools = Encoding.UTF8.GetByteCount(s: copy.First(part => part.Label == "tools").Text);
                TestContext.Out.WriteLine(value: $"{style}, {toolSet}: lead {leadBytes} bytes (~{leadBytes / 4} tokens), " +
                                                 $"copy {copyBytes} bytes (~{copyBytes / 4} tokens, tools {copyTools}), " +
                                                 $"shared start {leadToCopy.CommonBytes} bytes " +
                                                 $"(~{leadToCopy.CommonTokens} tokens), uncached copy part " +
                                                 $"{copyBytes - leadToCopy.CommonBytes} bytes");
                Assert.Greater(arg1: copyBytes, arg2: 0);
            }
        }

        /// <summary>The lead's first request and its first copy's, under <paramref name="toolSet"/> and <paramref name="style"/>.</summary>
        private static async Task<(List<PromptPrefixPart> Lead, List<PromptPrefixPart> Copy)> LeadAndFirstCopyAsync(
            SubAgentToolSet toolSet, OrchestrationStyle style = OrchestrationStyle.Team, bool anthropic = false)
        {
            PromptPrefixHarness harness = new(agentPrompt: true, anthropic: anthropic);
            harness.Transport.Reply = body => IsAgentCopy(body: body)
                ? WorkerReply(harness: harness, report: "Counted.")
                : CapturingTransport.Text(content: "Done.");
            SimulatedOrchestrationClock clock = new();
            OrchestratorSession session = new(conversationId: "prefix-lead",
                options: new OrchestratorModeOptions { Enabled = true, SubAgentToolSet = toolSet, Style = style },
                registry: new SubAgentRegistry(definitions: new[] { AgentCopy() }), subAgentRunner: harness.Orchestrator,
                asyncMarshaler: clock);
            AiTaskRequest host = new() { RoleId = BuiltInAgentRoleIds.Agent, Hint = "Count the iron.", SourceTag = "Chat" };
            if (style == OrchestrationStyle.Plan)
            {
                OrchestrationPlan plan = session.BeginPlan(goal: "Count the iron.", parent: SubAgentTestSupport.Parent());
                await harness.Orchestrator.RunTaskAsync(task: session.CreateLeadRequest(hostRequest: host, plan: plan));
                SubAgentDelegationResult delegated = await SubAgentTestSupport.Delegate(session: session,
                    task: "Count the iron in stock.", subAgent: "agent");
                Assert.IsTrue(condition: delegated.Ok, message: delegated.Message);
            }
            else
            {
                await harness.Orchestrator.RunTaskAsync(task: session.CreateTeamLeadRequest(hostRequest: host));
                Assert.IsTrue(condition: session.Team.Start(subAgentId: "agent", task: "Count the iron in stock.").Ok);
                await clock.RunUntilAsync(condition: () => session.Team.Snapshot().All(member =>
                        member.State == SubAgentMemberState.Finished),
                    maxSeconds: 600, because: "the copy answers");
            }

            string leadBody = harness.Transport.Bodies[index: 0];
            string copyBody = harness.Transport.Bodies.First(body => IsAgentCopy(body: JObject.Parse(json: body)));
            if (anthropic) AssertAnthropicShared(flow: "lead to copy", previous: leadBody, next: copyBody);
            return (LlmChatMessageAssemblyParts(body: leadBody), LlmChatMessageAssemblyParts(body: copyBody));
        }

        [Test]
        public async Task SwitchingThinkingEffort_DoesNotMoveThePrefixBytes()
        {
            PromptPrefixHarness harness = new();
            await harness.Orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = PromptPrefixHarness.LeadRole, Hint = "How much iron?", SourceTag = "Chat",
                Reasoning = new LlmReasoningOptions(effort: LlmReasoningEffort.Low)
            });
            await harness.Orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = PromptPrefixHarness.LeadRole, Hint = "And gold?", SourceTag = "Chat",
                Reasoning = new LlmReasoningOptions(effort: LlmReasoningEffort.High)
            });

            List<List<PromptPrefixPart>> requests = harness.Requests();
            JObject first = JObject.Parse(json: harness.Transport.Bodies[index: 1]);
            JObject next = JObject.Parse(json: harness.Transport.Bodies[index: 2]);
            Assert.AreNotEqual(expected: Effort(body: first), actual: Effort(body: next),
                message: "The two turns really sent different efforts.");
            AssertChain(flow: "effort switch", requests: requests, from: 0);
        }

        /// <summary>
        /// The context window of the long-session checks: small enough that forty stock-check turns cross the
        /// threshold twice (the conversation part grows by about 70 tokens a turn over a fixed part of about 3,000).
        /// </summary>
        private const int SessionWindowTokens = 9000;

        [Test]
        public async Task CustomRole_UsesUnlimitedDefaultAndRuntimeBudget()
        {
            PromptPrefixHarness harness = new(agentPrompt: false);
            int calls = 0;
            harness.Transport.Reply = body => body[propertyName: "tool_choice"]?.ToString() == "none"
                ? CapturingTransport.Text(content: "done")
                : ++calls <= 22
                    ? harness.Transport.ToolCall(name: "get_stock", argumentsJson: "{\"item\":\"ore" + calls + "\"}")
                    : CapturingTransport.Text(content: "done");
            await harness.LeadTurnAsync(hint: "Run the useful stock checks.");
            Assert.AreEqual(expected: 23, actual: calls);

            harness.Policy.SetMaxToolCallRoundtrips(roleId: harness.LeadRoleId, maxRoundtrips: 3);
            calls = 0;
            await harness.LeadTurnAsync(hint: "Check stock with the cap enabled.");
            Assert.Less(arg1: calls, arg2: 22);

            harness.Policy.SetMaxToolCallRoundtrips(roleId: harness.LeadRoleId, maxRoundtrips: null);
            calls = 0;
            await harness.LeadTurnAsync(hint: "Check stock with the cap removed.");
            Assert.AreEqual(expected: 23, actual: calls);
        }

        [Test]
        public async Task BoundedStore_PreservesUncoveredRowsAcrossTurns()
        {
            PromptPrefixHarness harness = new(maxChatHistoryMessages: 10, storeHistoryCapacity: 2);
            await harness.LeadTurnAsync(hint: "First player constraint.");
            await harness.LeadTurnAsync(hint: "Second player turn.");
            await harness.LeadTurnAsync(hint: "Third player turn.");

            StringAssert.Contains(expected: "First player constraint.",
                actual: harness.Transport.Bodies.Last().ToString());
        }

        [Test]
        public async Task ManualCompaction_ClearedWhileSummarizing_ReportsNoCommit()
        {
            PromptPrefixHarness harness = new();
            await harness.LeadTurnAsync(hint: "Build the preview.");
            TaskCompletionSource<bool> entered = new();
            TaskCompletionSource<bool> release = new();
            harness.Transport.ReplyAsync = async (body, token) =>
            {
                entered.TrySetResult(result: true);
                await release.Task;
                return harness.Transport.DefaultReply(body: body);
            };
            Task<ConversationCompactionResult> task = harness.Orchestrator.CompactConversationAsync(
                request: new ConversationCompactionRequest { RoleId = harness.LeadRoleId });
            await entered.Task;
            harness.Memory.ClearChatHistory(roleId: harness.LeadRoleId);
            harness.SummaryStore.ClearSummary(roleId: harness.LeadRoleId);
            release.TrySetResult(result: true);

            ConversationCompactionResult result = await task;
            Assert.IsFalse(condition: result.Compacted);
            Assert.AreEqual(expected: "", actual: harness.SummaryStore.LoadSummary(roleId: harness.LeadRoleId));
        }

        [Test]
        public async Task LongSession_AppendOnly_TwoCompactions_EachBreaksThePrefixOnce_TheSummaryIsSentByteIdentical()
        {
            PromptPrefixHarness harness = new();
            harness.SetWindow(tokens: SessionWindowTokens);

            List<List<int>> turns = await RunLeadTurnsAsync(harness: harness, turns: 40, hint: "Stock check");
            SessionStats stats = Measure(harness: harness, turns: turns);
            stats.Report(flow: "40-turn session");

            Assert.AreEqual(expected: 2, actual: harness.Transport.ConversationSummaries,
                message: "the session crosses the threshold twice");
            CollectionAssert.AreEqual(expected: stats.CompactionTurns, actual: stats.BreakTurns,
                message: "the prefix breaks exactly at the turns that compacted, and nowhere else");
            Assert.AreEqual(expected: 0, actual: stats.InTurnRewrites, message: "every tool roundtrip only appends");
            Assert.AreEqual(expected: 2, actual: stats.SummaryBlocks.Count,
                message: "two summaries, each written once");
            Assert.AreEqual(expected: 0, actual: stats.SummaryRewrites,
                message: "between compactions every request carries the same summary bytes");
            Assert.AreEqual(expected: 2, actual: stats.CacheableSummaryRequests,
                message: "each summarizing request repeats the conversation's prefix, so a provider can cache it");
        }

        [Test]
        public async Task LongSession_SummaryFails_TheWindowStepsOnce_AndTheNextCompactionSummarizesTheGap()
        {
            PromptPrefixHarness harness = new();
            harness.SetWindow(tokens: SessionWindowTokens);
            harness.Transport.FailNextCompactions = 1;
            CollectingLog log = new();
            ILog hostLog = Log.Instance;
            Log.Instance = log;
            List<List<int>> turns;
            try
            {
                turns = await RunLeadTurnsAsync(harness: harness, turns: 60, hint: "Stock check");
            }
            finally
            {
                Log.Instance = hostLog;
            }

            SessionStats stats = Measure(harness: harness, turns: turns);
            stats.Report(flow: "60-turn session, first summary fails");

            Assert.IsTrue(condition: log.Warnings.Any(w => w.Contains(value: "summary was empty")),
                message: "the fallback says why it dropped messages");
            Assert.GreaterOrEqual(arg1: harness.Transport.ConversationSummaries, arg2: 1,
                message: "a later compaction writes the summary the failed one could not");
            Assert.AreEqual(expected: 3, actual: stats.CompactionTurns.Count,
                message: "the failed attempt, the compaction that summarizes its gap, and one more");
            Assert.Less(arg1: stats.CompactionTurns[index: 1] - stats.CompactionTurns[index: 0],
                arg2: stats.CompactionTurns[index: 2] - stats.CompactionTurns[index: 1],
                message: "the window step keeps half of the room, so the next compaction comes sooner than a full one");
            Assert.IsTrue(condition: harness.Transport.Bodies.Select(body => JObject.Parse(json: body))
                    .Where(body => CapturingTransport.IsCompactionRequest(body: body,
                        marker: CapturingTransport.ConversationCompactionMarker))
                    .Skip(count: 1).Any(body => LastUserText(body: body).Contains(value: "were left out")),
                message: "the next summary covers the messages the window step dropped");
            CollectionAssert.AreEqual(expected: stats.CompactionTurns, actual: stats.BreakTurns,
                message: "the failed attempt's window step and the later compaction are the only breaks");
            Assert.AreEqual(expected: 0, actual: stats.InTurnRewrites);
        }

        [Test]
        public async Task CompactByApi_WithAnInstruction_OneBreak_TheConversationContinuesFromTheSummary()
        {
            PromptPrefixHarness harness = new();
            List<List<int>> before = await RunLeadTurnsAsync(harness: harness, turns: 5, hint: "Plan step");

            ConversationCompactionResult result = await harness.Orchestrator.CompactConversationAsync(
                request: new ConversationCompactionRequest
                {
                    RoleId = harness.LeadRoleId, Instruction = "keep the build plan", SourceTag = "Chat"
                });
            List<List<int>> after = await RunLeadTurnsAsync(harness: harness, turns: 3, hint: "After compaction");

            Assert.IsTrue(condition: result.Compacted, message: result.Describe());
            Assert.AreEqual(expected: 15, actual: result.CompactedMessages, message: "five turns of three messages");
            string summaryBody = harness.Transport.Bodies[index: before.Last().Last() + 1];
            StringAssert.Contains(expected: "keep the build plan", actual: LastUserText(body: JObject.Parse(json: summaryBody)));
            List<List<int>> turns = before.Concat(second: after).ToList();
            turns[index: 5].Insert(index: 0, item: before.Last().Last() + 1);
            SessionStats stats = Measure(harness: harness, turns: turns);
            stats.Report(flow: "/compact by API");
            CollectionAssert.AreEqual(expected: new[] { 5 }, actual: stats.BreakTurns,
                message: "only the first turn after /compact starts a new prefix");
            Assert.AreEqual(expected: 1, actual: stats.CacheableSummaryRequests);
        }

        [Test]
        public async Task CompactByCommand_RunsTheSameCompaction_AndPostsTheOutcome()
        {
            PromptPrefixHarness harness = new();
            await RunLeadTurnsAsync(harness: harness, turns: 3, hint: "Plan step");
            ChatCommandRegistry registry = new();
            using IDisposable builtIns = ChatOverlayBuiltInCommands.RegisterAll(registry: registry,
                agents: new ChatAgentSelector(initialRoleId: harness.LeadRoleId), models: null, turns: null,
                compactor: new OrchestratorCompactor(orchestrator: harness.Orchestrator));
            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "compact", command: out IChatCommand compact));
            RecordingMessages messages = new();

            ChatCommandResult reply = compact.Execute(context: new ChatCommandContext(
                invocation: new ChatCommandInvocation(name: "compact", argumentText: "keep the ore counts",
                    arguments: new[] { "keep", "the", "ore", "counts" }, rawText: "/compact keep the ore counts"),
                registry: registry, messages: messages, prefix: '/'));
            string posted = await messages.Posted.Task;

            Assert.AreEqual(expected: ChatCommandOutcome.Handled, actual: reply.Outcome);
            StringAssert.StartsWith(expected: "Compacted 9 messages", actual: posted);
            Assert.IsTrue(condition: harness.Transport.Bodies.Any(body =>
                    LastUserText(body: JObject.Parse(json: body)).Contains(value: "keep the ore counts")),
                message: "the command's instruction reaches the summarizing request");
        }

        [Test]
        public async Task Reasoning_NeverGoesBackToTheModel_InALaterTurn()
        {
            PromptPrefixHarness harness = new();
            int turn = 0;
            harness.Transport.Reply = body =>
            {
                if (LastRole(body: body) != "tool")
                    return ReasoningReply(content: null, reasoning: "CALL-REASONING-" + ++turn,
                        toolCall: harness.Transport.ToolCall(name: "get_stock", argumentsJson: "{\"item\":\"ore\"}"));

                return ReasoningReply(content: "<think>INLINE-REASONING-" + turn + "</think>There are 12.",
                    reasoning: "PROVIDER-REASONING-" + turn, toolCall: null);
            };

            for (int index = 0; index < 4; index++)
                Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: "How much ore? " + index));

            foreach (string body in harness.Transport.Bodies)
                StringAssert.DoesNotContain(expected: "REASONING-", actual: body,
                    message: "no request carries a reasoning text, inline or from the provider's channel");
            AgentTurnTrace first = harness.TraceSink.Snapshot()[0];
            Assert.AreEqual(expected: "There are 12.", actual: first.AssistantResponse);
            StringAssert.Contains(expected: "PROVIDER-REASONING-1", actual: first.ReasoningText);
            StringAssert.Contains(expected: "INLINE-REASONING-1", actual: first.ReasoningText);
            AssertChain(flow: "reasoning turns", requests: harness.Requests(), from: 0);
        }

        [Test]
        public async Task SubAgentLongToolLoop_CompactsInTheLoop_AndKeepsItsTaskVerbatim()
        {
            PromptPrefixHarness harness = new();
            harness.SetWindow(tokens: LoopWindowTokens);
            harness.Settings.MaxToolCallRoundtrips = 0;
            const string task = "Count every ore in stock, one get_stock call per ore, then answer with the total.";
            int calls = 0;
            harness.Transport.Reply = body =>
            {
                if (!IsWorker(body: body) ||
                    CapturingTransport.IsCompactionRequest(body: body, marker: CapturingTransport.LoopCompactionMarker))
                    return null;

                return ++calls <= 10
                    ? harness.Transport.ToolCall(name: "get_stock", argumentsJson: "{\"item\":\"ore" + calls + "\"}")
                    : WorkerReply(harness: harness, report: "Counted 10 ores.");
            };
            SimulatedOrchestrationClock clock = new();
            SubAgentTeam team = Team(harness: harness, clock: clock);

            Assert.IsTrue(condition: team.Start(subAgentId: "counter", task: task).Ok);
            await clock.RunUntilAsync(condition: () => Member(team: team, index: 0).State == SubAgentMemberState.Finished,
                maxSeconds: 600, because: "the worker counts every ore");

            List<JObject> worker = harness.Transport.Bodies.Select(body => JObject.Parse(json: body))
                .Where(IsWorker).ToList();
            List<JObject> steps = worker.Where(body => !CapturingTransport.IsCompactionRequest(body: body,
                marker: CapturingTransport.LoopCompactionMarker)).ToList();
            int loopSummaries = worker.Count - steps.Count;
            Assert.GreaterOrEqual(arg1: loopSummaries, arg2: 1, message: "the loop crossed its threshold");
            Assert.IsTrue(condition: steps.All(body => (body[propertyName: "messages"] as JArray ?? new JArray())
                    .Any(message => (message[key: "content"]?.ToString() ?? "").Contains(value: task))),
                message: "every request of the step carries the task verbatim");
            List<List<PromptPrefixPart>> parts = steps.Select(body => LlmChatMessageAssemblyParts(
                body: body.ToString(formatting: Newtonsoft.Json.Formatting.None))).ToList();
            int rewrites = 0;
            for (int index = 1; index < parts.Count; index++)
                if (!PromptPrefixDiff.Compare(previous: parts[index: index - 1], next: parts[index: index]).NextExtendsPrevious)
                    rewrites++;
            TestContext.WriteLine(value: FormattableString.Invariant(
                $"sub-agent tool loop of 10 calls, window {LoopWindowTokens}: {steps.Count} requests, {loopSummaries} loop compaction(s), {rewrites} prefix rewrite(s); answer '{Member(team: team, index: 0).LastAnswer}' error '{Member(team: team, index: 0).LastError}' calls {calls}"));
            Assert.AreEqual(expected: loopSummaries, actual: rewrites,
                message: "the loop only appends between its compactions");
            StringAssert.Contains(expected: "Counted 10 ores.", actual: Member(team: team, index: 0).LastAnswer ?? "");
        }

        /// <summary>
        /// The window of the sub-agent loop check: the worker's fixed part (about 4,400 tokens) and ten get_stock
        /// exchanges cross its threshold inside the step's twelve-roundtrip budget.
        /// </summary>
        private const int LoopWindowTokens = 8000;

        private static string ReasoningReply(string content, string reasoning, string toolCall)
        {
            JObject reply = JObject.Parse(json: toolCall ?? CapturingTransport.Text(content: content ?? ""));
            JObject message = (JObject)((JArray)reply[propertyName: "choices"])[index: 0][key: "message"];
            message[propertyName: "reasoning_content"] = reasoning;
            return reply.ToString(formatting: Newtonsoft.Json.Formatting.None);
        }

        private static async Task<List<List<int>>> RunLeadTurnsAsync(PromptPrefixHarness harness, int turns, string hint)
        {
            List<List<int>> perTurn = new();
            for (int turn = 0; turn < turns; turn++)
            {
                int before = harness.Transport.Bodies.Count;
                Assert.IsTrue(condition: await harness.LeadTurnAsync(hint: hint + " " + turn));
                perTurn.Add(item: Enumerable.Range(start: before, count: harness.Transport.Bodies.Count - before).ToList());
            }

            return perTurn;
        }

        /// <summary>Compares every turn's requests the way a provider's cache sees them.</summary>
        private static SessionStats Measure(PromptPrefixHarness harness, List<List<int>> turns)
        {
            List<List<PromptPrefixPart>> parts = harness.Requests();
            SessionStats stats = new();
            List<PromptPrefixPart> previousLast = null;
            string currentSummary = null;
            for (int turn = 0; turn < turns.Count; turn++)
            {
                List<int> requests = new();
                bool compacted = false;
                foreach (int index in turns[index: turn])
                {
                    JObject body = JObject.Parse(json: harness.Transport.Bodies[index: index]);
                    if (!CapturingTransport.IsCompactionRequest(body: body,
                            marker: CapturingTransport.ConversationCompactionMarker))
                    {
                        requests.Add(item: index);
                        continue;
                    }

                    compacted = true;
                    stats.SummaryRequestBytes += Encoding.UTF8.GetByteCount(s: harness.Transport.Bodies[index: index]);
                    if (previousLast == null) continue;

                    PromptPrefixComparison summary = PromptPrefixDiff.Compare(previous: previousLast,
                        next: parts[index: index]);
                    stats.SummaryRequestCommonBytes += summary.CommonBytes;
                    stats.SummaryRequestSentBytes += summary.NextBytes;
                    if (summary.CommonBytes >= PromptPrefixHarness.StablePrefixBytes(parts: previousLast))
                        stats.CacheableSummaryRequests++;
                }

                if (compacted) stats.CompactionTurns.Add(item: turn);

                for (int index = 1; index < requests.Count; index++)
                    if (!PromptPrefixDiff.Compare(previous: parts[index: requests[index: index - 1]],
                            next: parts[index: requests[index: index]]).NextExtendsPrevious)
                        stats.InTurnRewrites++;

                if (requests.Count == 0) continue;

                List<PromptPrefixPart> first = parts[index: requests[index: 0]];
                string summaryBlock = first.Select(part => part.Text).FirstOrDefault(text =>
                    text.Contains(value: ConversationCompactionPrompts.SummaryHeader));
                if (summaryBlock != null && summaryBlock != currentSummary)
                {
                    if (currentSummary != null && !compacted) stats.SummaryRewrites++;

                    currentSummary = summaryBlock;
                    stats.SummaryBlocks.Add(item: summaryBlock);
                }

                if (previousLast != null)
                {
                    PromptPrefixComparison comparison = PromptPrefixDiff.Compare(previous: previousLast, next: first);
                    stats.TurnRequests++;
                    stats.SharedBytes += comparison.CommonBytes;
                    stats.SentBytes += comparison.NextBytes;
                    stats.SmallestCommonBytes = Math.Min(val1: stats.SmallestCommonBytes, val2: comparison.CommonBytes);
                    int uncached = comparison.NextBytes - comparison.CommonBytes;
                    if (comparison.CommonBytes < PromptPrefixHarness.StablePrefixBytes(parts: previousLast))
                    {
                        stats.BreakTurns.Add(item: turn);
                        stats.UncachedOnBreaks += uncached;
                    }
                    else
                    {
                        stats.UncachedOnAppends += uncached;
                    }
                }

                stats.LargestRequestBytes = Math.Max(val1: stats.LargestRequestBytes,
                    val2: Encoding.UTF8.GetByteCount(s: harness.Transport.Bodies[index: requests[index: requests.Count - 1]]));
                previousLast = parts[index: requests[index: requests.Count - 1]];
            }

            return stats;
        }

        /// <summary>What <see cref="Measure"/> found.</summary>
        private sealed class SessionStats
        {
            public readonly List<int> BreakTurns = new();
            public readonly List<int> CompactionTurns = new();
            public readonly List<string> SummaryBlocks = new();
            public int InTurnRewrites;
            public int SummaryRewrites;
            public int CacheableSummaryRequests;
            public int TurnRequests;
            public long SharedBytes;
            public long SentBytes;
            public int SmallestCommonBytes = int.MaxValue;
            public int LargestRequestBytes;
            public long SummaryRequestBytes;
            public long SummaryRequestCommonBytes;
            public long SummaryRequestSentBytes;
            public long UncachedOnAppends;
            public long UncachedOnBreaks;

            public void Report(string flow)
            {
                int appends = TurnRequests - BreakTurns.Count;
                long perAppend = appends > 0 ? UncachedOnAppends / appends : 0;
                long perBreak = BreakTurns.Count > 0 ? UncachedOnBreaks / BreakTurns.Count : 0;
                long summaryUncached = SummaryRequestSentBytes - SummaryRequestCommonBytes;
                TestContext.WriteLine(value: FormattableString.Invariant(
                    $"{flow}, token honesty (~4 bytes a token): a turn that appends sends ~{perAppend / 4} tokens the cache cannot serve; a turn after a compaction ~{perBreak / 4}; a summarizing request ~{SummaryRequestSentBytes / 4 / Math.Max(val1: 1, val2: CompactionTurns.Count)} input tokens each, ~{summaryUncached / 4 / Math.Max(val1: 1, val2: CompactionTurns.Count)} of them past the cached prefix"));
                long shared = SentBytes == 0 ? 0 : SharedBytes * 100 / SentBytes;
                long summaryShared = SummaryRequestSentBytes == 0
                    ? 0
                    : SummaryRequestCommonBytes * 100 / SummaryRequestSentBytes;
                TestContext.WriteLine(value: FormattableString.Invariant(
                    $"{flow}: {TurnRequests} turn boundaries, prefix breaks {BreakTurns.Count} at turns [{string.Join(separator: ",", values: BreakTurns)}], compactions at [{string.Join(separator: ",", values: CompactionTurns)}], in-turn rewrites {InTurnRewrites}, summary rewrites {SummaryRewrites}; repeated share of the next request {shared}%; smallest common prefix {SmallestCommonBytes} bytes; largest request {LargestRequestBytes} bytes (~{LargestRequestBytes / 4} tokens); summarizing requests {SummaryRequestBytes} bytes in all (~{SummaryRequestBytes / 4} tokens), {summaryShared}% of them the previous request's prefix"));
            }
        }

        /// <summary>The chat's compaction port over the orchestrator, as the chat service wires it.</summary>
        private sealed class OrchestratorCompactor : IChatConversationCompactor
        {
            private readonly IAiOrchestrationService _orchestrator;

            public OrchestratorCompactor(IAiOrchestrationService orchestrator)
            {
                _orchestrator = orchestrator;
            }

            public Task<ConversationCompactionResult> CompactAsync(string roleId, string instruction,
                CancellationToken cancellationToken)
            {
                return _orchestrator.CompactConversationAsync(request: new ConversationCompactionRequest
                {
                    RoleId = roleId, Instruction = instruction, SourceTag = "Chat"
                }, cancellationToken: cancellationToken);
            }
        }

        /// <summary>Feed lines a command posts after it returned.</summary>
        private sealed class RecordingMessages : IChatOverlayMessages
        {
            public TaskCompletionSource<string> Posted { get; } = new();

            public void PostSystemMessage(string text)
            {
                Posted.TrySetResult(result: text);
            }

            public void PostMessage(string speaker, string text, ChatFeedLineKind kind = ChatFeedLineKind.System)
            {
                Posted.TrySetResult(result: text);
            }
        }

        [Test]
        public void MessageAssembly_SendsLineFeedsOnly_SoWindowsAndWebGlBuildsShareThePrefix()
        {
            LlmCompletionRequest request = new()
            {
                SystemPrompt = "rule one\r\nrule two\r",
                ChatHistory = new List<Microsoft.Extensions.AI.ChatMessage>
                {
                    new(role: Microsoft.Extensions.AI.ChatRole.User, content: "- user: a\r\n- tool: b"),
                    new(role: Microsoft.Extensions.AI.ChatRole.System, content: "## World State\r\ntick=1")
                },
                UserPayload = "Continue."
            };

            List<Microsoft.Extensions.AI.ChatMessage> messages = Infrastructure.Llm.LlmChatMessageAssembly.Build(
                request: request);

            Assert.AreEqual(expected: "rule one\nrule two\n", actual: messages[index: 0].Text);
            Assert.AreEqual(expected: "- user: a\n- tool: b", actual: messages[index: 1].Text);
            Assert.AreEqual(expected: "System context update:\n## World State\ntick=1",
                actual: messages[index: 2].Text);
        }

        [Test]
        public void Compare_ReportsTheFirstDifferenceWithPartLineAndColumn()
        {
            List<PromptPrefixPart> previous = new()
            {
                new PromptPrefixPart(label: "tools", text: "[]"),
                new PromptPrefixPart(label: "message 0 (system)", text: "rule one\nrule two\nrule three")
            };
            List<PromptPrefixPart> next = new()
            {
                new PromptPrefixPart(label: "tools", text: "[]"),
                new PromptPrefixPart(label: "message 0 (system)", text: "rule one\nrule 2\nrule three")
            };

            PromptPrefixComparison comparison = PromptPrefixDiff.Compare(previous: previous, next: next);

            Assert.IsFalse(condition: comparison.NextExtendsPrevious);
            Assert.AreEqual(expected: "message 0 (system)", actual: comparison.PartLabel);
            Assert.AreEqual(expected: 2, actual: comparison.Line);
            Assert.AreEqual(expected: 6, actual: comparison.Column);
            Assert.AreEqual(expected: Encoding.UTF8.GetByteCount(s: "[tools]\n[]\n[message 0 (system)]\nrule one\nrule "),
                actual: comparison.CommonBytes);
            StringAssert.Contains(expected: "message 0 (system), line 2, column 6", actual: comparison.Describe());
        }

        private static SubAgentTeam Team(PromptPrefixHarness harness, SimulatedOrchestrationClock clock)
        {
            SubAgentDefinition worker = new(id: "counter", roleId: PromptPrefixHarness.WorkerRole,
                description: "Counts items in stock.",
                allowedToolNames: PromptPrefixHarness.Tools().Select(tool => tool.Name),
                instructions: "Count with get_stock and answer with the number.");
            return new SubAgentTeam(id: "prefix-session", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[] { worker }), runner: harness.Orchestrator,
                asyncMarshaler: clock);
        }

        /// <summary>The default copy's shape: the Agent role, the harness tools, the WORKER add-on.</summary>
        private static SubAgentDefinition AgentCopy()
        {
            return new SubAgentDefinition(id: "agent", roleId: BuiltInAgentRoleIds.Agent,
                description: "A copy of you that does one whole job in the background.",
                allowedToolNames: PromptPrefixHarness.Tools().Select(tool => tool.Name),
                instructions: PromptPrefixHarness.AgentCopyAddOn);
        }

        private static SubAgentTeam AgentTeam(PromptPrefixHarness harness, SimulatedOrchestrationClock clock)
        {
            return new SubAgentTeam(id: "prefix-agent-session", options: new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[] { AgentCopy() }), runner: harness.Orchestrator,
                asyncMarshaler: clock);
        }

        private static bool IsAgentCopy(JObject body)
        {
            JArray messages = body[propertyName: "messages"] as JArray;
            return messages != null && messages.Any(message =>
                (message[key: "content"]?.ToString() ?? "").Contains(value: "## Your task"));
        }

        private static SubAgentMemberSnapshot Member(SubAgentTeam team, int index)
        {
            return team.Snapshot()[index: index];
        }

        private static List<List<PromptPrefixPart>> WorkerRequests(PromptPrefixHarness harness)
        {
            return harness.Transport.Bodies.Where(body => IsWorker(body: JObject.Parse(json: body)))
                .Select(LlmChatMessageAssemblyParts).ToList();
        }

        private static List<PromptPrefixPart> LlmChatMessageAssemblyParts(string body)
        {
            return Infrastructure.Llm.LlmChatMessageAssembly.PartsOfWireBody(bodyJson: body);
        }

        private static string WorkerReply(PromptPrefixHarness harness, string report) =>
            harness.Client.NativeTools
                ? SubAgentTestSupport.FinishReply(transport: harness.Transport, report: report)
                : CapturingTransport.Text(content: "DONE: " + report);

        private static bool IsWorker(JObject body)
        {
            JArray messages = body[propertyName: "messages"] as JArray;
            return messages != null && messages.Count > 0 &&
                   (messages[index: 0][key: "content"]?.ToString() ?? "").Contains(value: PromptPrefixHarness.WorkerRole);
        }

        private static string LastRole(JObject body)
        {
            return CapturingTransport.LastRole(body: body);
        }

        private static string LastUserText(JObject body)
        {
            JArray messages = body[propertyName: "messages"] as JArray ?? new JArray();
            JToken user = messages.LastOrDefault(message => message[key: "role"]?.ToString() == "user" &&
                (message[key: "content"] is not JArray blocks ||
                 blocks.Any(block => block[key: "type"]?.ToString() == "text")));
            return user?[key: "content"]?.ToString() ?? "";
        }

        private static string Effort(JObject body)
        {
            return body[propertyName: "reasoning_effort"]?.ToString() ??
                   body[propertyName: "reasoning"]?[key: "effort"]?.ToString() ?? "(none)";
        }

        /// <summary>Every request repeats the stable prefix of the one before it; a tool roundtrip repeats all of it.</summary>
        private static IEnumerable<(string Section, JObject Block)> AnthropicBlocks(JObject body)
        {
            foreach (string section in new[] { "tools", "system", "messages" })
                if (body[propertyName: section] is JArray array)
                    foreach (JObject item in array.OfType<JObject>())
                    {
                        if (section == "messages")
                            foreach (JObject block in item[propertyName: "content"].OfType<JObject>())
                                yield return (section + ":" + item[propertyName: "role"], block);
                        else yield return (section, item);
                    }
        }

        private static List<(int Index, string Section)> AnthropicBreakpoints(string json)
        {
            List<(int Index, string Section)> points = new();
            bool volatileContext = false;
            int index = 0;
            foreach ((string section, JObject block) in AnthropicBlocks(body: JObject.Parse(json: json)))
            {
                volatileContext |= (block[propertyName: "text"]?.ToString() ?? "")
                    .StartsWith(value: "System context update:", comparisonType: StringComparison.Ordinal);
                if (block[propertyName: "cache_control"] != null)
                {
                    Assert.IsFalse(condition: volatileContext, message: "A breakpoint precedes the per-turn context.");
                    Assert.AreEqual(expected: "ephemeral", actual: block[propertyName: "cache_control"]?["type"]?.ToString());
                    points.Add(item: (index, section));
                }
                index++;
            }
            Assert.LessOrEqual(arg1: points.Count, arg2: 3);
            Assert.AreEqual(expected: 1, actual: points.Count(point => point.Section == "system"));
            return points;
        }

        private static List<string> AnthropicPromptBytes(string json)
        {
            List<string> blocks = new();
            foreach ((string section, JObject block) in AnthropicBlocks(body: JObject.Parse(json: json)))
            {
                block.Remove(propertyName: "cache_control");
                blocks.Add(item: section + " " + block.ToString(formatting: Formatting.None));
            }
            return blocks;
        }

        private static void AssertAnthropicShared(string flow, string previous, string next)
        {
            List<string> earlier = AnthropicPromptBytes(json: previous);
            List<string> later = AnthropicPromptBytes(json: next);
            List<(int Index, string Section)> newPoints = AnthropicBreakpoints(json: next);
            foreach ((int index, string section) in AnthropicBreakpoints(json: previous))
            {
                CollectionAssert.AreEqual(expected: earlier.Take(count: index + 1), actual: later.Take(count: index + 1),
                    message: flow + " through " + section);
                Assert.IsTrue(condition: newPoints.Any(point => point.Index >= index && point.Index - index < 20));
                TestContext.WriteLine(value: $"{flow}, {section}: {Encoding.UTF8.GetByteCount(s: string.Join(separator: "\n", values: earlier.Take(count: index + 1)))} shared bytes");
            }
        }

        private static void AssertChain(string flow, List<List<PromptPrefixPart>> requests, int from)
        {
            for (int index = from + 1; index < requests.Count; index++)
            {
                PromptPrefixComparison comparison =
                    PromptPrefixDiff.Compare(previous: requests[index: index - 1], next: requests[index: index]);
                int floorBytes = PromptPrefixHarness.StablePrefixBytes(parts: requests[index: index - 1]);
                Report(flow: flow + " request " + index, comparison: comparison, floorBytes: floorBytes);
                Assert.GreaterOrEqual(arg1: comparison.CommonBytes, arg2: floorBytes,
                    message: flow + ": request " + index + " does not start with the stable prefix of request " +
                             (index - 1) + " (" + floorBytes + " bytes); " + comparison.Describe());
                Assert.GreaterOrEqual(arg1: comparison.CommonTokens, arg2: CacheMinimumTokens,
                    message: flow + ": the shared start is below the provider caching minimum; " +
                             comparison.Describe());
            }
        }

        private static void AssertExtends(string flow, List<PromptPrefixPart> previous, List<PromptPrefixPart> next)
        {
            PromptPrefixComparison comparison = PromptPrefixDiff.Compare(previous: previous, next: next);
            Report(flow: flow, comparison: comparison, floorBytes: comparison.PreviousBytes);
            Assert.IsTrue(condition: comparison.NextExtendsPrevious,
                message: flow + ": a tool roundtrip must only append; " + comparison.Describe());
        }

        /// <summary>The two requests share everything up to the user message, and differ only inside it or later.</summary>
        private static PromptPrefixComparison AssertFromUserMessage(string flow, List<PromptPrefixPart> previous,
            List<PromptPrefixPart> next)
        {
            PromptPrefixComparison comparison = PromptPrefixDiff.Compare(previous: previous, next: next);
            int userPart = PromptPrefixHarness.StablePartCount(parts: next);
            while (userPart < next.Count && next[index: userPart].Text.Contains(value: "System context update:"))
                userPart++;
            int floorBytes = Encoding.UTF8.GetByteCount(
                s: PromptPrefixDiff.Render(parts: next.Take(count: userPart).ToList()));
            Report(flow: flow, comparison: comparison, floorBytes: floorBytes);
            Assert.GreaterOrEqual(arg1: comparison.CommonBytes, arg2: floorBytes,
                message: flow + ": the system prompt, tools and request instructions must be shared; " +
                         comparison.Describe());
            Assert.GreaterOrEqual(arg1: comparison.CommonTokens, arg2: CacheMinimumTokens,
                message: flow + ": " + comparison.Describe());
            return comparison;
        }

        /// <summary>Keeps the errors and warnings a run logs so an expected failure is asserted instead of reaching the host.</summary>
        private sealed class CollectingLog : ILog
        {
            public List<string> Errors { get; } = new();

            public List<string> Warnings { get; } = new();

            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
            }

            public void Warn(string message, string tag = null)
            {
                lock (Warnings)
                    Warnings.Add(item: message ?? "");
            }

            public void Error(string message, string tag = null)
            {
                lock (Errors)
                    Errors.Add(item: message ?? "");
            }
        }

        private static void Report(string flow, PromptPrefixComparison comparison, int floorBytes)
        {
            TestContext.WriteLine(value: FormattableString.Invariant(
                $"{flow}: common {comparison.CommonBytes} of {comparison.PreviousBytes} bytes (~{comparison.CommonTokens} tokens), floor {floorBytes}") +
                (comparison.NextExtendsPrevious ? ", appends only" : "; " + comparison.Describe()));
        }
    }
}
#endif
