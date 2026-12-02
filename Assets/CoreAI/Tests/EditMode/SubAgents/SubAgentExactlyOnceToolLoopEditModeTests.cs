#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// A continued sub-agent task applies each world edit once, through the real tool loop and tool policy, in both
    /// loops a player runs: the native MEAI loop and its threadless WebGL twin
    /// (<c>SmartToolCallingChatClient.GetWebGlResponseAsync</c>). The tool's world change reports to the task's
    /// journal the way the mods package's mutation gate does (<see cref="ToolCallJournalScope"/>), and time is
    /// simulated, so a task of several minutes with a stalled request runs in milliseconds.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentExactlyOnceToolLoopEditModeTests
    {
        private const string Agent = "scripter-1";
        private const string Tool = "execute_lua";

        private SynchronizationContext _previousContext;

        [SetUp]
        public void DetachSynchronizationContext()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void RestoreSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task FinishTask_RejectsInvalidAndMixedCalls_ThenEndsTheStepOnTheValidBlocker(bool webGlLoop)
        {
            SimulatedOrchestrationClock clock = new();
            MEAI.ChatResponse mixed = Finish(report: "Claimed flight without waiting.", callId: "mixed");
            mixed.Messages[index: 0].Contents.Add(item: new MEAI.FunctionCallContent(callId: "edit", name: Tool,
                arguments: new Dictionary<string, object> { ["code"] = "prepare_plane()" }));
            ToolLoopRunner runner = new(clock: clock, webGlLoop: webGlLoop, script: _ => new[]
            {
                Stream(seconds: 0).Then(response: Finish(report: "Plane parked.", callId: "invalid", done: false)),
                Stream(seconds: 0).Then(response: mixed),
                Stream(seconds: 0).Then(response: Finish(report: "Plane parked.", callId: "blocked", done: false,
                    remaining: "Press E to board.", blockedBy: "needs the player"))
            });
            using SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Verify flight");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Paused,
                maxSeconds: 20, because: "the valid finish_task pauses the worker");

            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: 3, actual: runner.ProviderRequests);
            Assert.That(actual: runner.ToolResults, expression: Has.Some.Contains(expected: "Provide remaining work"));
            Assert.That(actual: runner.ToolResults, expression: Has.Some.Contains(expected: "Call finish_task on its own"));
            Assert.AreEqual(expected: 1, actual: runner.Applied[key: "prepare_plane()"]);
            Assert.AreEqual(expected: "needs the player", actual: team.Snapshot()[index: 0].BlockedBy);
            StringAssert.Contains(expected: "Press E to board.", actual: team.TakeNotices()[index: 0].Text);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task FinishTask_DoneWithAccompanyingTextFinishesTheTeamTask(bool webGlLoop)
        {
            const string report = "The villager followed, stopped nearby and greeted the player.";
            SimulatedOrchestrationClock clock = new();
            MEAI.ChatResponse response = Finish(report: report);
            IList<MEAI.AIContent> contents = response.Messages[index: 0].Contents;
            contents.Insert(index: 0, item: new MEAI.TextContent(text: "The villager is in place."));
            contents.Add(item: new MEAI.TextContent(text: "NOT DONE: The follow check is pending."));
            ToolLoopRunner runner = new(clock: clock, webGlLoop: webGlLoop, script: _ => new[]
            {
                Stream(seconds: 0).Then(response: response)
            });
            using SubAgentTeam team = Team(runner: runner, clock: clock);

            SubAgentControlResult start = team.Start(subAgentId: "scripter", task: "Make a friendly villager");
            await clock.RunUntilAsync(condition: () => team.Snapshot()[index: 0].IsIdle,
                maxSeconds: 20, because: "finish_task ends the worker's step");

            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: State(team: team));
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count);
            Assert.AreEqual(expected: 1, actual: runner.ProviderRequests);
            string notice = team.TakeNotices()[index: 0].Text;
            StringAssert.Contains(expected: $"task {start.TaskId} ({Agent}): finished", actual: notice);
            StringAssert.Contains(expected: report, actual: notice);
            StringAssert.DoesNotContain(expected: "The follow check is pending.", actual: notice);
        }

        [TestCase(false, "{\"done\":1,\"report\":42}", "'done' must be a JSON boolean")]
        [TestCase(true, "{\"done\":1,\"report\":42}", "'done' must be a JSON boolean")]
        [TestCase(false, "{\"done\":true,\"report\":42}", "'report' must be a JSON string")]
        [TestCase(true, "{\"done\":true,\"report\":{\"text\":\"unsafe\"}}", "'report' must be a JSON string")]
        [TestCase(false, "{\"done\":false,\"report\":\"Working\",\"remaining\":[\"continue\"]}",
            "'remaining' must be a JSON string")]
        [TestCase(true, "{\"done\":false,\"report\":\"Working\",\"remaining\":\"Continue\",\"blocked_by\":null}",
            "'blocked_by' must be a JSON string")]
        public async Task FinishTask_RejectsRawTypesBeforeGenericRepair(
            bool webGlLoop, string rawArguments, string validationError)
        {
            const string timestamp = "2026-11-20T04:56:31.123+05:00";
            SimulatedOrchestrationClock clock = new();
            ToolLoopRunner runner = new(clock: clock, webGlLoop: webGlLoop, script: _ => new[]
            {
                Stream(seconds: 0).Then(response: FinishWithRawArguments(callId: "invalid", json: rawArguments)),
                Stream(seconds: 0).Then(response: FinishWithRawArguments(callId: "valid",
                    json: "{\"done\":true,\"report\":\"" + timestamp + "\"}"))
            });
            using SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Verify flight");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 20, because: "only the correctly typed finish_task can close the worker");

            Assert.AreEqual(expected: 2, actual: runner.ProviderRequests);
            Assert.That(actual: runner.ToolResults, expression: Has.Some.Contains(expected: validationError));
            StringAssert.Contains(expected: timestamp, actual: team.TakeNotices()[index: 0].Text);
        }

        private static MEAI.ChatResponse FinishWithRawArguments(string callId, string json)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: callId, name: FinishTaskTool.ToolName,
                        arguments: Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, object>>(
                            value: json, settings: ToolExecutionPolicy.RawArgumentJsonSettings(name: FinishTaskTool.ToolName)))
                }));
        }

#if NET8_0
        [Test]
        public void ToolBoundaryBookkeeping_DoesNotAllocateForAnEmptyInboxOrSingleCallBatch()
        {
            const int measuredCalls = 10000;
            LlmTurnInbox inbox = new();
            inbox.ConfigureLead(delegateTool: "agent_start", remindAfter: 3);
            FinishTaskTool finish = new();
            ToolExecutionPolicy policy = new(logger: NullLog.Instance, settings: new CoreAISettingsOptions(),
                originalTools: new ILlmTool[] { finish }, allowDuplicateToolCalls: true, roleId: "Agent");
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: "finish", name: FinishTaskTool.ToolName, arguments: null)
                })
            };
            for (int i = 0; i < measuredCalls; i++)
            {
                inbox.TakeForLeadRequest(reminder: out _);
                _ = inbox.HasDeliveryDue;
                _ = inbox.TracksToolCalls;
                policy.SetResultBatchAssistantMessages(messages: messages);
            }

            long beforeInbox = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < measuredCalls; i++)
            {
                inbox.TakeForLeadRequest(reminder: out _);
                _ = inbox.HasDeliveryDue;
                _ = inbox.TracksToolCalls;
            }
            long inboxBytes = GC.GetAllocatedBytesForCurrentThread() - beforeInbox;
            long beforeBatch = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < measuredCalls; i++)
                policy.SetResultBatchAssistantMessages(messages: messages);
            long batchBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBatch;

            TestContext.Progress.WriteLine(
                value: $"Allocated across {measuredCalls} calls: inbox {inboxBytes} B, batch {batchBytes} B.");
            Assert.AreEqual(expected: 0L, actual: inboxBytes, message: "empty lead inbox bookkeeping");
            Assert.AreEqual(expected: 0L, actual: batchBytes, message: "single-call batch bookkeeping");
        }
#endif

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LongTask_Over300Seconds_ResumesAfterAStall_AndFinishes(bool webGlLoop)
        {
            SimulatedOrchestrationClock clock = new();
            ToolLoopRunner runner = new(clock: clock, webGlLoop: webGlLoop, script: step => step == 1
                ? new[]
                {
                    Stream(seconds: 100).Then(response: Call(callId: "c1", code: "part1()")),
                    Stream(seconds: 100).Then(response: Call(callId: "c2", code: "part2()")),
                    Stream(seconds: 60).ThenHang()
                }
                : new[]
                {
                    Stream(seconds: 50).Then(response: Call(callId: "c3", code: "part3()")),
                    Stream(seconds: 20).Then(response: Finish(report: "Kart race scripted."))
                });
            SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Script a mini-karting race");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 3000, because: "the long task resumes and finishes");

            SubAgentMemberSnapshot member = team.Snapshot()[index: 0];
            Assert.AreEqual(expected: "Kart race scripted.", actual: member.LastAnswer);
            Assert.AreEqual(expected: 2, actual: runner.Requests.Count);
            Assert.AreEqual(expected: 2, actual: member.Step);
            Assert.AreEqual(expected: 440d, actual: runner.StepStarts[index: 1], delta: 0.01,
                message: "The stalled request was cut 180 s after its last chunk (260 s).");
            Assert.GreaterOrEqual(arg1: clock.Elapsed, arg2: 500d, message: "The task outlived 300 s.");
            CollectionAssert.AreEquivalent(
                expected: new Dictionary<string, int> { ["part1()"] = 1, ["part2()"] = 1, ["part3()"] = 1 },
                actual: runner.Applied, message: "Every edit was applied exactly once.");
            StringAssert.Contains(expected: "part2()", actual: runner.Requests[index: 1].Hint,
                message: "The continuation knows what is done.");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ToolFinished_ButTheAnswerWasLost_TheRepeatIsNotAppliedAgain(bool webGlLoop)
        {
            SimulatedOrchestrationClock clock = new();
            ToolLoopRunner runner = new(clock: clock, webGlLoop: webGlLoop, script: step => step == 1
                ? new[]
                {
                    Stream(seconds: 60).Then(response: Call(callId: "c1", code: "track()")),
                    Stream(seconds: 10).ThenHang()
                }
                : new[]
                {
                    Stream(seconds: 10).Then(response: Call(callId: "c2", code: "track()")),
                    Stream(seconds: 10).Then(response: Finish(report: "Track built."))
                });
            SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Build the kart track");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "the task finishes after its lost answer");

            Assert.AreEqual(expected: 1, actual: runner.Applied[key: "track()"],
                message: "The change is in the world once although the model asked for it twice.");
            StringAssert.Contains(expected: "its change is in the world", actual: runner.Requests[index: 1].Hint);
            IReadOnlyList<SubAgentToolRecord> calls = team.ToolCalls(agent: Agent);
            Assert.AreEqual(expected: SubAgentToolOutcome.Succeeded, actual: calls[index: 0].Outcome);
            Assert.AreEqual(expected: SubAgentToolOutcome.Replayed, actual: calls[index: 1].Outcome);
            Assert.IsTrue(condition: runner.ToolResults.Exists(result => result.StartsWith(value: "c2|") &&
                                                                         result.Contains(value: "\"replayed\":true")),
                message: "The model is told the repeat was answered from the journal: " +
                         string.Join(separator: "\n", values: runner.ToolResults));
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ToolNeverRan_TheContinuationRunsIt_Once(bool webGlLoop)
        {
            SimulatedOrchestrationClock clock = new();
            ToolLoopRunner runner = new(clock: clock, webGlLoop: webGlLoop, script: step => step == 1
                ? new[] { Stream(seconds: 30).ThenHang() }
                : new[]
                {
                    Stream(seconds: 10).Then(response: Call(callId: "c1", code: "track()")),
                    Stream(seconds: 10).Then(response: Finish(report: "Track built."))
                });
            SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Build the kart track");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "the task finishes");

            Assert.AreEqual(expected: 1, actual: runner.Applied[key: "track()"]);
            StringAssert.DoesNotContain(expected: Tool, actual: runner.Requests[index: 1].Hint,
                message: "Nothing ran, so the continuation lists no call.");
            IReadOnlyList<SubAgentToolRecord> calls = team.ToolCalls(agent: Agent);
            Assert.AreEqual(expected: 2, actual: calls.Count);
            Assert.AreEqual(expected: Tool, actual: calls[index: 0].ToolName);
            Assert.AreEqual(expected: SubAgentToolOutcome.Succeeded,
                actual: calls[index: 0].Outcome);
            Assert.AreEqual(expected: FinishTaskTool.ToolName, actual: calls[index: 1].ToolName);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task HalfApplied_TheWorldGateReportedTheChange_TheCallIsKnownAppliedAndNotRepeated(bool webGlLoop)
        {
            SimulatedOrchestrationClock clock = new();
            ToolLoopRunner runner = new(clock: clock, webGlLoop: webGlLoop, script: step => step == 1
                ? new[] { Stream(seconds: 10).Then(response: Call(callId: "c1", code: "track()")) }
                : new[]
                {
                    Stream(seconds: 10).Then(response: Call(callId: "c2", code: "track()")),
                    Stream(seconds: 10).Then(response: Finish(report: "Track built."))
                })
            {
                HangAfterTheChange = "track()"
            };
            SubAgentTeam team = Team(runner: runner, clock: clock);

            team.Start(subAgentId: "scripter", task: "Build the kart track");
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "the task finishes after the interrupted call");

            Assert.AreEqual(expected: 1, actual: runner.Applied[key: "track()"]);
            IReadOnlyList<SubAgentToolRecord> calls = team.ToolCalls(agent: Agent);
            Assert.AreEqual(expected: SubAgentToolOutcome.Interrupted, actual: calls[index: 0].Outcome);
            Assert.AreEqual(expected: SubAgentSideEffect.Applied, actual: calls[index: 0].SideEffect);
            Assert.IsTrue(condition: calls[index: 0].IsApplied);
            Assert.AreEqual(expected: SubAgentToolOutcome.Replayed, actual: calls[index: 1].Outcome);
            StringAssert.Contains(expected: "its change IS in the world, only its result was lost",
                actual: runner.Requests[index: 1].Hint);
        }

        [Test]
        public async Task Replay_TurnsOnAtRuntime_FromTheNextStep_AndOffAgain()
        {
            SimulatedOrchestrationClock clock = new();
            OrchestratorModeOptions options = new() { ReplayAppliedSubAgentChanges = false };
            ToolLoopRunner runner = new(clock: clock, webGlLoop: false, script: LostAnswerScript);
            SubAgentTeam team = Team(runner: runner, clock: clock, options: options);

            team.Start(subAgentId: "scripter", task: "Build the kart track");
            await clock.RunUntilAsync(condition: () => runner.Applied.ContainsKey(key: "track()"), maxSeconds: 500,
                because: "step one applies the change");
            options.ReplayAppliedSubAgentChanges = true;
            await clock.RunUntilAsync(condition: () => State(team: team) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "the task finishes");
            Assert.AreEqual(expected: 1, actual: runner.Applied[key: "track()"],
                message: "Turned on during step one, it applies from step two.");

            options.ReplayAppliedSubAgentChanges = false;
            ToolLoopRunner second = new(clock: clock, webGlLoop: false, script: LostAnswerScript);
            SubAgentTeam other = Team(runner: second, clock: clock, options: options);
            other.Start(subAgentId: "scripter", task: "Build the kart track");
            await clock.RunUntilAsync(condition: () => State(team: other) == SubAgentMemberState.Finished,
                maxSeconds: 2000, because: "the second task finishes");
            Assert.AreEqual(expected: 2, actual: second.Applied[key: "track()"],
                message: "Off again, the repeat runs.");
        }

        private static IReadOnlyList<ModelMove> LostAnswerScript(int step)
        {
            return step == 1
                ? new[]
                {
                    Stream(seconds: 60).Then(response: Call(callId: "c1", code: "track()")),
                    Stream(seconds: 10).ThenHang()
                }
                : new[]
                {
                    Stream(seconds: 10).Then(response: Call(callId: "c2", code: "track()")),
                    Stream(seconds: 10).Then(response: Finish(report: "Track built."))
                };
        }

        private static SubAgentTeam Team(ToolLoopRunner runner, SimulatedOrchestrationClock clock,
            OrchestratorModeOptions options = null)
        {
            return new SubAgentTeam(id: "conversation-1", options: options ?? new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Scripter() }),
                runner: runner, asyncMarshaler: clock);
        }

        private static SubAgentMemberState State(SubAgentTeam team)
        {
            return team.Snapshot()[index: 0].State;
        }

        private static ModelMove Stream(int seconds)
        {
            return new ModelMove(streamSeconds: seconds);
        }

        private static MEAI.ChatResponse Call(string callId, string code)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: callId, name: Tool,
                        arguments: new Dictionary<string, object> { ["code"] = code })
                }));
        }

        private static MEAI.ChatResponse Finish(string report, string callId = "finish", bool done = true,
            string remaining = "", string blockedBy = "")
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent>
                {
                    new MEAI.FunctionCallContent(callId: callId, name: FinishTaskTool.ToolName,
                        arguments: new Dictionary<string, object>
                        {
                            ["done"] = done, ["report"] = report, ["remaining"] = remaining, ["blocked_by"] = blockedBy
                        })
                }));
        }

        /// <summary>One model request of a step: streams for a while (a progress report per chunk), then answers or hangs.</summary>
        private sealed class ModelMove
        {
            public ModelMove(int streamSeconds)
            {
                StreamSeconds = streamSeconds;
            }

            public int StreamSeconds { get; }

            public MEAI.ChatResponse Response { get; private set; }

            public bool Hangs { get; private set; }

            public ModelMove Then(MEAI.ChatResponse response)
            {
                Response = response;
                return this;
            }

            public ModelMove ThenHang()
            {
                Hangs = true;
                return this;
            }
        }

        /// <summary>
        /// Runs each sub-agent step through a fresh <see cref="SmartToolCallingChatClient"/> (the native MEAI loop or the
        /// WebGL twin) over a scripted model, with one mutating tool whose world change reports to the step's journal.
        /// </summary>
        private sealed class ToolLoopRunner : IAiTaskResultService
        {
            private readonly SimulatedOrchestrationClock _clock;
            private readonly bool _webGlLoop;
            private readonly Func<int, IReadOnlyList<ModelMove>> _script;
            private readonly object _lock = new();
            private bool _hung;

            public ToolLoopRunner(SimulatedOrchestrationClock clock, bool webGlLoop,
                Func<int, IReadOnlyList<ModelMove>> script)
            {
                _clock = clock;
                _webGlLoop = webGlLoop;
                _script = script;
            }

            public List<AiTaskRequest> Requests { get; } = new();

            public List<double> StepStarts { get; } = new();

            public Dictionary<string, int> Applied { get; } = new();

            public List<string> ToolResults { get; } = new();
            public int ProviderRequests { get; private set; }

            /// <summary>The code whose first call applies its change and then never returns (its answer is lost).</summary>
            public string HangAfterTheChange { get; set; } = "";

            public async Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                int step;
                lock (_lock)
                {
                    Requests.Add(item: task);
                    StepStarts.Add(item: _clock.Elapsed);
                    step = Requests.Count;
                }

                ScriptedModel model = new(clock: _clock, progress: task.Progress, moves: _script(arg: step));
                DelegateLlmTool executeLua = ExecuteLua();
                SmartToolCallingChatClient client = new(innerClient: model, logger: NullLog.Instance,
                    settings: new CoreAISettingsOptions
                    {
                        DefaultToolTimeoutMs = 0,
                        ToolInvocationMarshaler = _clock,
                        MaxParallelToolCalls = 1,
                        MaxToolCallRoundtrips = 20
                    },
                    allowDuplicateToolCalls: true, tools: new ILlmTool[] { executeLua, task.FinishTask }, roleId: "Agent",
                    traceId: task.TraceId);
                MEAI.ChatOptions options = new()
                {
                    Tools = new List<MEAI.AITool> { executeLua.CreateAIFunction(), task.FinishTask.CreateAIFunction() }
                };
                List<MEAI.ChatMessage> messages = new()
                    { new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: task.Hint) };
                MEAI.ChatResponse response;
                if (_webGlLoop)
                {
                    MethodInfo loop = typeof(SmartToolCallingChatClient).GetMethod(name: "GetWebGlResponseAsync",
                        bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.IsNotNull(anObject: loop, message: "The threadless WebGL loop is compiled on every platform.");
                    response = await (Task<MEAI.ChatResponse>)loop.Invoke(obj: client,
                        parameters: new object[] { messages, options, cancellationToken });
                }
                else
                {
                    response = await client.GetResponseAsync(chatMessages: messages, options: options,
                        cancellationToken: cancellationToken);
                }

                RecordToolResults(response: response, model: model);
                return new LlmCompletionResult { Ok = true, Content = response.Text };
            }

            private void RecordToolResults(MEAI.ChatResponse response, ScriptedModel model)
            {
                lock (_lock)
                {
                    ProviderRequests += model.Requests.Count;
                    foreach (List<MEAI.ChatMessage> request in model.Requests)
                    foreach (MEAI.ChatMessage message in request)
                    foreach (MEAI.AIContent content in message.Contents)
                    {
                        if (!(content is MEAI.FunctionResultContent result)) continue;

                        string line = result.CallId + "|" + SubAgentTestSupport.AsText(raw: result.Result);
                        if (!ToolResults.Contains(item: line)) ToolResults.Add(item: line);
                    }
                }
            }

            private DelegateLlmTool ExecuteLua()
            {
                return new DelegateLlmTool(name: Tool, description: "Runs Lua in the world.",
                    action: (Func<string, CancellationToken, Task<string>>)(async (code, token) =>
                    {
                        bool hang;
                        lock (_lock)
                        {
                            Applied.TryGetValue(key: code, value: out int count);
                            Applied[key: code] = count + 1;
                            hang = !_hung && code == HangAfterTheChange;
                            _hung |= hang;
                        }

                        ToolCallJournalScope.ReportSideEffectStarted(source: "test-gate");
                        ToolCallJournalScope.ReportSideEffectFinished(source: "test-gate", completed: true);
                        if (hang) await _clock.DelayAsync(milliseconds: int.MaxValue, cancellationToken: token);

                        return "{\"ok\":true,\"applied\":\"" + code + "\"}";
                    })) { IsMutating = true };
            }
        }

        /// <summary>Answers each request of one step with its next move, streaming on simulated time.</summary>
        private sealed class ScriptedModel : MEAI.IChatClient
        {
            private readonly SimulatedOrchestrationClock _clock;
            private readonly LlmRequestProgress _progress;
            private readonly IReadOnlyList<ModelMove> _moves;
            private int _calls;

            public ScriptedModel(SimulatedOrchestrationClock clock, LlmRequestProgress progress,
                IReadOnlyList<ModelMove> moves)
            {
                _clock = clock;
                _progress = progress;
                _moves = moves;
            }

            public List<List<MEAI.ChatMessage>> Requests { get; } = new();

            public async Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chatMessages,
                MEAI.ChatOptions options = null, CancellationToken cancellationToken = default)
            {
                Requests.Add(item: new List<MEAI.ChatMessage>(collection: chatMessages));
                int index = _calls++;
                if (index >= _moves.Count)
                    throw new InvalidOperationException(message: "The loop asked the model more often than scripted.");

                ModelMove move = _moves[index: index];
                for (int elapsed = 0; elapsed < move.StreamSeconds; elapsed += 10)
                {
                    await _clock.DelayAsync(milliseconds: Math.Min(val1: 10, val2: move.StreamSeconds - elapsed) * 1000,
                        cancellationToken: cancellationToken);
                    // WHY: the orchestrator reports every streamed chunk on the task's progress signal.
                    _progress?.Report();
                }

                if (move.Hangs) await _clock.DelayAsync(milliseconds: int.MaxValue, cancellationToken: cancellationToken);

                return move.Response;
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chatMessages, MEAI.ChatOptions options = null,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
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
