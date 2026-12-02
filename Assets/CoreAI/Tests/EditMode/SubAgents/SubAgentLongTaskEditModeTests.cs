#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Diagnostics;
using CoreAI.Infrastructure.Llm;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// An hour-long sub-agent task under the default limits, through the real pipeline (orchestrator, message assembly,
    /// OpenAI client with its retries and response wait, tool loop and policy, task journal, background jobs, Team and
    /// chat driver) over a scripted transport on a virtual clock: 320 tool calls across many steps with a slow reply,
    /// a 429 with Retry-After, a 5xx, a dropped connection, a stall the watchdog cuts, in-step history compaction, a
    /// background job and a player message in the middle. It finishes, applies every change once, keeps its first and
    /// last work, keeps its cached start and wakes the lead once. A task without progress is ended with its reason; a
    /// Stop ends one cleanly and the lead's next turn learns it. No wall-clock waits.
    /// </summary>
    [TestFixture]
    public sealed class SubAgentLongTaskEditModeTests
    {
        private static readonly ActorContext Player = SubAgentTestSupport.Actor();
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
        public async Task AnHourLongTask_Of320ToolCalls_SurvivesEveryInterruption_AndFinishesUnderTheDefaults()
        {
            // WHY captured: the scripted 5xx and stalls are logged as task failures, which a Unity run treats as errors.
            using LogCapture log = new();
            Rig rig = new(script: LongTaskScript.Mode.Healthy);
            await rig.StartAsync();

            await rig.Clock.RunUntilAsync(condition: () => rig.Script.PlayerMessageDue ||
                                                          rig.Member.State >= SubAgentMemberState.Finished,
                maxSeconds: 7200, because: "the task reaches its middle");
            Assert.IsTrue(condition: rig.Script.PlayerMessageDue, message: rig.Describe());
            LeadTurn player = await rig.Driver.BeginTurnAsync(request: ChatTurn(text: "What is the weather like?"),
                cancellationToken: CancellationToken.None);
            StringAssert.Contains(expected: "Sub-agents working now: 1 of 16",
                actual: player.Request.RequestSystemInstructions,
                message: "the lead knows the copy still works: " + rig.Describe());
            rig.Driver.EndTurn(turn: player, outcome: OrchestrationPlanState.Completed);
            await rig.Clock.RunUntilAsync(condition: () => rig.Member.State >= SubAgentMemberState.Finished,
                maxSeconds: 4 * 3600, because: "the task finishes");

            SubAgentMemberSnapshot member = rig.Member;
            TestContext.Out.WriteLine(value: "long task: " + rig.Clock.Elapsed.ToString(format: "0") + " s, " +
                                             rig.Script.Requests + " requests, " + member.Step + " steps, " +
                                             rig.Script.Compactions + " in-step compactions (" + rig.Script.LoopSummaries + " summarizing calls); " +
                                             string.Join(separator: " | ", values: rig.Script.Events) + "\n" +
                                             string.Join(separator: "\n", values: rig.Session.Team
                                                 .Transcript(agent: member.Name)
                                                 .Where(entry => entry.Kind == SubAgentTranscriptKind.Resume)
                                                 .Select(entry => entry.Text)));
            Assert.AreEqual(expected: SubAgentMemberState.Finished, actual: member.State, message: member.LastError);
            Assert.GreaterOrEqual(arg1: rig.Clock.Elapsed, arg2: 3600d, message: "more than an hour of virtual time");
            Assert.AreEqual(expected: LongTaskScript.Parts, actual: rig.Script.Applied.Count);
            Assert.IsTrue(condition: rig.Script.Applied.Values.All(count => count == 1),
                message: "no change is applied twice");
            Assert.IsTrue(condition: rig.Script.SawReplay, message: "the repeat after the cut is answered by the journal");
            CollectionAssert.IsSubsetOf(
                subset: new[] { "slow reply", "429 with Retry-After", "5xx", "dropped connection", "stall" },
                superset: rig.Script.Events);
            Assert.GreaterOrEqual(arg1: rig.Script.Compactions, arg2: 2, message: "the in-step history was compacted");
            Assert.AreEqual(expected: rig.Script.Compactions, actual: rig.Script.LoopSummaries,
                message: "each in-step compaction is one summarizing call, not a trim");
            Assert.Greater(arg1: rig.Script.CopyRequests, arg2: LongTaskScript.Parts, message: "the copy's requests were read");
            Assert.AreEqual(expected: 0, actual: rig.Script.RequestsWithoutTheTask,
                message: "every request of every step carries the task statement verbatim");
            Assert.Greater(arg1: member.Step, arg2: 10, message: "split into many resumable steps");

            Match report = Regex.Match(input: member.LastAnswer, pattern: @"Earliest: build\((\d+)\)\. Latest: build\((\d+)\)");
            Assert.IsTrue(condition: report.Success, message: member.LastAnswer);
            Assert.LessOrEqual(arg1: int.Parse(s: report.Groups[groupnum: 1].Value), arg2: 50,
                message: "the last step still reads work from the first ten minutes");
            Assert.AreEqual(expected: LongTaskScript.Parts, actual: int.Parse(s: report.Groups[groupnum: 2].Value));
            StringAssert.Contains(expected: "terrain import done", actual: member.LastAnswer,
                message: "the background job started in the middle finished inside the task");
            Assert.AreEqual(expected: ToolJobState.Succeeded, actual: rig.Script.ImportState());

            Assert.AreEqual(expected: 1, actual: rig.Wakes, message: "the idle lead is woken once, with the result");
            Assert.IsTrue(condition: rig.Driver.TryTakeWake(conversationKey: rig.Session.ConversationId,
                wake: out LeadWake wake));
            StringAssert.Contains(expected: "task t1 (agent-1): finished: The city is built", actual: wake.Text);
            Assert.IsFalse(condition: rig.Session.Team.Snapshot().Any(predicate: m => m.State == SubAgentMemberState.Paused),
                message: "no run, token or continuation budget stopped anything");

            List<PromptPrefixPart> first = Parts(body: rig.Script.StepStarts[index: 0]);
            int floor = Encoding.UTF8.GetByteCount(s: PromptPrefixDiff.Render(
                parts: first.TakeWhile(part => part.Label == "tools" || part.Label.EndsWith(value: "(system)")).ToList()));
            foreach (string body in rig.Script.StepStarts.Skip(count: 1))
            {
                PromptPrefixComparison comparison = PromptPrefixDiff.Compare(previous: first, next: Parts(body: body));
                Assert.GreaterOrEqual(arg1: comparison.CommonBytes, arg2: floor,
                    message: "every step repeats the cached start: " + comparison.Describe());
            }
        }

        [Test]
        public async Task ATaskThatMakesNoProgress_IsEnded_WithItsReason_ToTheLeadAndThePlayer()
        {
            // WHY captured: each step that ends without progress is logged as a task failure.
            using LogCapture log = new();
            Rig rig = new(script: LongTaskScript.Mode.NoProgress);
            await rig.StartAsync();

            await rig.Clock.RunUntilAsync(condition: () => rig.Member.State >= SubAgentMemberState.Finished,
                maxSeconds: 4 * 3600, because: "the task without progress is ended");

            SubAgentMemberSnapshot member = rig.Member;
            Assert.AreEqual(expected: SubAgentMemberState.Paused, actual: member.State);
            StringAssert.Contains(expected: "it made no progress in 6 steps in a row (MaxSubAgentAutoContinues 5)",
                actual: member.LastError);
            Assert.AreEqual(expected: 6, actual: member.Step);
            Assert.AreEqual(expected: 1, actual: rig.Wakes, message: "the lead is told");
            Assert.IsTrue(condition: rig.Driver.TryTakeWake(conversationKey: rig.Session.ConversationId,
                wake: out LeadWake wake));
            StringAssert.Contains(expected: "task t1 (agent-1): not finished: ", actual: wake.Text);
            StringAssert.Contains(expected: "made no progress in 6 steps in a row", actual: wake.Text,
                message: "the reason reaches the lead, which tells the player");
            Assert.Less(arg1: rig.Clock.Elapsed, arg2: 3600d, message: "ended by the lack of progress, not a clock");
        }

        [Test]
        public async Task Stop_InTheMiddleOfTheLongTask_EndsItCleanly_AndTheLeadsNextTurnLearnsIt()
        {
            Rig rig = new(script: LongTaskScript.Mode.Healthy);
            await rig.StartAsync();
            await rig.Clock.RunUntilAsync(condition: () => rig.Script.Applied.Count >= 80, maxSeconds: 7200,
                because: "the task is well under way");

            Assert.IsTrue(condition: rig.Driver.Stop(roleId: BuiltInAgentRoleIds.Agent,
                actor: Player));
            int applied = rig.Script.Applied.Count;
            await rig.Clock.RunUntilAsync(condition: () => rig.Member.State == SubAgentMemberState.Stopped,
                maxSeconds: 60, because: "the stop ends the step");
            rig.Clock.Advance(seconds: 1800d);
            for (int i = 0; i < 200; i++) await Task.Yield();

            Assert.AreEqual(expected: applied, actual: rig.Script.Applied.Count, message: "nothing runs after Stop");
            Assert.AreEqual(expected: 0, actual: rig.Wakes, message: "a Stop never wakes the lead");
            LeadTurn next = await rig.Driver.BeginTurnAsync(request: ChatTurn(text: "Where are we?"),
                cancellationToken: CancellationToken.None);
            StringAssert.Contains(expected: "task t1 (agent-1): stopped by the player. Done so far: " + applied +
                                            " tool calls done (" + applied + " world changes)",
                actual: next.Request.RequestSystemInstructions, message: "the lead learns what was stopped");
            rig.Driver.EndTurn(turn: next, outcome: OrchestrationPlanState.Completed);
        }

        private static List<PromptPrefixPart> Parts(string body)
        {
            return LlmChatMessageAssembly.PartsOfWireBody(bodyJson: body);
        }

        private static AiTaskRequest ChatTurn(string text)
        {
            return new AiTaskRequest
            {
                RoleId = BuiltInAgentRoleIds.Agent,
                Hint = text,
                SourceTag = OrchestratorChatDriver.ChatSourceTag,
                TraceId = "trace-" + Guid.NewGuid().ToString(format: "N"),
                ActorContext = Player
            };
        }

        /// <summary>
        /// The context window of the long task: the Agent's fixed part and a step's first exchanges reach its tool-loop
        /// threshold, so a step compacts its loop once (the next compaction would wait for a summary budget of new
        /// exchanges, more than a step makes).
        /// </summary>
        private const int LoopWindowTokens = 4000;

        /// <summary>The real pipeline on a virtual clock, with the default options, one copy and the chat driver.</summary>
        private sealed class Rig
        {
            public Rig(LongTaskScript.Mode script)
            {
                Clock = new SimulatedOrchestrationClock();
                PromptPrefixHarness harness = new(agentPrompt: true);
                harness.Settings.LlmRequestTimeoutSeconds = 0f;
                // WHY a small window: a step's tool loop then crosses its compaction threshold, so the in-step history
                // is summarized (ToolLoopCompaction) several times during the task.
                harness.Settings.ContextWindowTokens = LoopWindowTokens;
                harness.Client.AsyncMarshaler = Clock;
                Jobs = new ToolJobRegistry(clock: () => Clock.NowSeconds);
                harness.Orchestrator.ToolJobs = Jobs;
                Script = new LongTaskScript(mode: script, clock: Clock, transport: harness.Transport, jobs: Jobs);
                harness.Policy.SetToolsForRole(roleId: BuiltInAgentRoleIds.Agent, tools: Script.Tools());
                harness.Transport.RespondAsync = Script.RespondAsync;
                Driver = new OrchestratorChatDriver(sessions: new OrchestratorSessionRegistry(
                    options: new OrchestratorModeOptions { Enabled = true },
                    subAgents: new SubAgentRegistry(definitions: new[]
                    {
                        new SubAgentDefinition(id: "agent", roleId: BuiltInAgentRoleIds.Agent,
                            description: "A copy of you that does one whole job in the background.",
                            allowedToolNames: new[] { "execute_lua", "start_import" },
                            instructions: PromptPrefixHarness.AgentCopyAddOn)
                    }),
                    subAgentRunner: harness.Orchestrator, asyncMarshaler: Clock));
                Driver.WakeDue += _ => Wakes++;
            }

            public SimulatedOrchestrationClock Clock { get; }

            public ToolJobRegistry Jobs { get; }

            public LongTaskScript Script { get; }

            public OrchestratorChatDriver Driver { get; }

            public OrchestratorSession Session { get; private set; }

            public int Wakes { get; private set; }

            public SubAgentMemberSnapshot Member => Session.Team.Snapshot()[index: 0];

            public string Describe()
            {
                SubAgentMemberSnapshot member = Member;
                return member.State + " at " + Clock.Elapsed.ToString(format: "0") + " s, step " + member.Step +
                       ", applied " + Script.Applied.Count + ", events " + string.Join(separator: ", ",
                           values: Script.Events) + "; error: " + member.LastError + "; answer: " + member.LastAnswer +
                       "; transcript: " + string.Join(separator: " | ",
                           values: Session.Team.Transcript(agent: member.Name).Select(entry => entry.Kind + ": " + entry.Text));
            }

            public async Task StartAsync()
            {
                LeadTurn lead = await Driver.BeginTurnAsync(request: ChatTurn(text: "Build the city"),
                    cancellationToken: CancellationToken.None);
                Session = lead.Session;
                AgentStartTool start = lead.Request.RequestTools.OfType<AgentStartTool>().First();
                string started = await start.ExecuteAsync(subagent: "agent", task: LongTaskScript.TaskText);
                Assert.IsTrue(condition: JObject.Parse(json: started).Value<bool>(key: "ok"), message: started);
                Driver.EndTurn(turn: lead, outcome: OrchestrationPlanState.Completed);
            }
        }

        /// <summary>
        /// The scripted model and world: one <c>execute_lua build(N)</c> per request for N from 1 to 320, about 11.5 s
        /// each, with the interruptions at fixed parts; the world counts every applied change.
        /// </summary>
        private sealed class LongTaskScript
        {
            public const int Parts = 320;

            public const string TaskText = "Build the city: call execute_lua with build(N) for every part from the " +
                                           "first to the last, one call each, and start the terrain import with " +
                                           "start_import when you reach part 120. Report the earliest and the latest part.";

            private const int SecondsPerCall = 11;
            private static readonly Regex BuildPattern = new(pattern: @"build\((\d+)\)");
            private readonly SimulatedOrchestrationClock _clock;
            private readonly CapturingTransport _transport;
            private readonly ToolJobRegistry _jobs;
            private readonly Mode _mode;
            private readonly HashSet<string> _done = new();
            private readonly object _lock = new();
            private bool _summaryPending;
            private int _serverErrors;
            private bool _repeatAfterStall;
            private bool _importStarted;

            public LongTaskScript(Mode mode, SimulatedOrchestrationClock clock, CapturingTransport transport,
                ToolJobRegistry jobs)
            {
                _mode = mode;
                _clock = clock;
                _transport = transport;
                _jobs = jobs;
            }

            public enum Mode
            {
                Healthy,
                NoProgress
            }

            public Dictionary<int, int> Applied { get; } = new();

            public List<string> Events { get; } = new();

            public List<string> StepStarts { get; } = new();

            public int Requests { get; private set; }

            public int Compactions { get; private set; }

            /// <summary>The tool loop's summarizing calls (answered with a short summary, never counted as a step).</summary>
            public int LoopSummaries { get; private set; }

            /// <summary>Requests the copy sent (its steps' requests).</summary>
            public int CopyRequests { get; private set; }

            /// <summary>Requests of a step that did not carry the task statement.</summary>
            public int RequestsWithoutTheTask { get; private set; }

            public bool SawReplay { get; private set; }

            public bool SawImportFinished { get; private set; }

            public bool PlayerMessageDue { get; private set; }

            public ToolJobState ImportState()
            {
                foreach (ToolJobSnapshot job in _jobs.ListAll())
                    if (job.Kind == "import")
                        return job.State;

                return ToolJobState.Running;
            }

            public ILlmTool[] Tools()
            {
                return new ILlmTool[]
                {
                    new DelegateLlmTool(name: "execute_lua", description: "Runs Lua in the world.",
                        action: new Func<string, string>(Build)) { IsMutating = true },
                    new DelegateLlmTool(name: "start_import", description: "Starts the terrain import in the background.",
                        action: new Func<string, string>(StartImport))
                };
            }

            public async Task<OpenAiHttpPostResult> RespondAsync(JObject body, CancellationToken token)
            {
                _jobs.Pump();
                JArray messages = body[propertyName: "messages"] as JArray ?? new JArray();
                string text = body.ToString();
                if (CapturingTransport.IsCompactionRequest(body: body, marker: CapturingTransport.LoopCompactionMarker))
                {
                    lock (_lock)
                    {
                        LoopSummaries++;
                        _summaryPending = true;
                    }

                    return Ok(reply: CapturingTransport.Text(content: "Loop summary: the earlier calls of this step " +
                                                                      "built their parts in order; go on with the next part."));
                }

                bool copy = text.Contains(value: "## Your task");
                lock (_lock)
                {
                    if (copy) CopyRequests++;
                    if (copy && !messages.Any(message =>
                            CapturingTransport.TextOf(message: message).Contains(value: TaskText)))
                        RequestsWithoutTheTask++;
                }

                bool stepStart = messages.All(message => message[key: "role"]?.ToString() != "tool");
                lock (_lock)
                {
                    Requests++;
                    if (stepStart) StepStarts.Add(item: body.ToString(formatting: Newtonsoft.Json.Formatting.None));
                    else if (_summaryPending && messages.Any(message =>
                                 CapturingTransport.TextOf(message: message)
                                     .StartsWith(value: ToolLoopCompaction.SummaryHeader, comparisonType: StringComparison.Ordinal)))
                        Compactions++;

                    _summaryPending = false;
                    SawReplay |= LastToolResult(messages: messages).Contains(value: "\"replayed\":true");
                    SawImportFinished |= text.Contains(value: "[background job") && text.Contains(value: "import");
                }

                if (_mode == Mode.NoProgress)
                {
                    await _clock.DelayAsync(milliseconds: int.MaxValue, cancellationToken: token);
                    return Ok(reply: CapturingTransport.Text(content: "unreachable"));
                }

                int next = NextPart();
                if (stepStart && _repeatAfterStall)
                {
                    _repeatAfterStall = false;
                    await _clock.DelayAsync(milliseconds: SecondsPerCall * 1000, cancellationToken: token);
                    return Ok(reply: Build(part: next - 1));
                }

                if (next > Parts)
                    return Ok(reply: SubAgentTestSupport.FinishReply(transport: _transport, report: FinalReport(text: text)));

                if (next == 30 && Once(name: "slow reply"))
                {
                    await _clock.DelayAsync(milliseconds: 170 * 1000, cancellationToken: token);
                    return Ok(reply: Build(part: next));
                }

                if (next == 60 && Once(name: "429 with Retry-After"))
                    return new OpenAiHttpPostResult
                    {
                        StatusCode = 429, BodyText = "{\"error\":{\"message\":\"rate limited\"}}",
                        ResponseHeaders = new Dictionary<string, IEnumerable<string>> { ["Retry-After"] = new[] { "45" } }
                    };

                if (next == 100 && _serverErrors < 2)
                {
                    _serverErrors++;
                    if (_serverErrors == 1) Events.Add(item: "5xx");

                    return new OpenAiHttpPostResult { StatusCode = 503, BodyText = "{\"error\":{\"message\":\"overloaded\"}}" };
                }

                if (next == 120 && !_importStarted)
                {
                    _importStarted = true;
                    await _clock.DelayAsync(milliseconds: SecondsPerCall * 1000, cancellationToken: token);
                    return Ok(reply: _transport.ToolCall(name: "start_import", argumentsJson: "{\"region\":\"north\"}"));
                }

                if (next == 150 && Once(name: "dropped connection"))
                {
                    await _clock.DelayAsync(milliseconds: 20 * 1000, cancellationToken: token);
                    throw new System.IO.IOException(message: "the connection dropped in the middle of the response");
                }

                if (next == 160) PlayerMessageDue = true;

                if (next == 200 && Once(name: "stall"))
                {
                    _repeatAfterStall = true;
                    await _clock.DelayAsync(milliseconds: int.MaxValue, cancellationToken: token);
                }

                await _clock.DelayAsync(milliseconds: SecondsPerCall * 1000 + 500, cancellationToken: token);
                return Ok(reply: Build(part: next));
            }

            private string Build(int part)
            {
                return _transport.ToolCall(name: "execute_lua", argumentsJson: "{\"code\":\"build(" + part + ")\"}");
            }

            private string Build(string code)
            {
                Match match = BuildPattern.Match(input: code ?? "");
                int part = match.Success ? int.Parse(s: match.Groups[groupnum: 1].Value) : 0;
                ToolCallJournalScope.ReportSideEffectStarted(source: "long-task-world");
                lock (_lock)
                {
                    Applied.TryGetValue(key: part, value: out int count);
                    Applied[key: part] = count + 1;
                }

                ToolCallJournalScope.ReportSideEffectFinished(source: "long-task-world", completed: true);
                return "{\"ok\":true,\"built\":" + part + "}";
            }

            private string StartImport(string region)
            {
                return ToolJobScope.TryStartInBackground(kind: "import", label: "terrain " + region,
                    work: new ImportWork(steps: 30), toolResult: out string result, refusal: out string refusal)
                    ? result
                    : "{\"ok\":false,\"error\":\"" + refusal + "\"}";
            }

            private int NextPart()
            {
                lock (_lock)
                {
                    int next = 1;
                    while (Applied.ContainsKey(key: next)) next++;

                    return next;
                }
            }

            private bool Once(string name)
            {
                lock (_lock)
                {
                    if (!_done.Add(item: name)) return false;

                    Events.Add(item: name);
                    return true;
                }
            }

            private string FinalReport(string text)
            {
                List<int> seen = BuildPattern.Matches(input: text).Cast<Match>()
                    .Select(match => int.Parse(s: match.Groups[groupnum: 1].Value)).ToList();
                return "The city is built: " + Parts + " parts. Earliest: build(" + seen.Min() + "). Latest: build(" +
                       seen.Max() + "). " + (SawImportFinished ? "terrain import done." : "terrain import pending.");
            }

            private static string LastToolResult(JArray messages)
            {
                for (int i = messages.Count - 1; i >= 0; i--)
                    if (messages[index: i][key: "role"]?.ToString() == "tool")
                        return messages[index: i][key: "content"]?.ToString() ?? "";

                return "";
            }

            private static OpenAiHttpPostResult Ok(string reply)
            {
                return new OpenAiHttpPostResult { StatusCode = 200, BodyText = reply };
            }
        }

        /// <summary>A background import that reports a new row on each step and finishes after <c>steps</c> steps.</summary>
        private sealed class ImportWork : IToolJobWork
        {
            private readonly int _steps;
            private int _done;

            public ImportWork(int steps)
            {
                _steps = steps;
            }

            public ToolJobStep Step(ToolJobContext context)
            {
                _done++;
                return _done >= _steps
                    ? ToolJobStep.Succeeded(result: "terrain imported")
                    : ToolJobStep.Running(progress: "row " + _done + " of " + _steps);
            }

            public string Cancel(string reason)
            {
                return "";
            }
        }
    }
}
#endif
