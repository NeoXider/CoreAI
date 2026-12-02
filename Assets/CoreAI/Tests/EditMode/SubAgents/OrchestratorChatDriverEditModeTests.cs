using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;
using CoreAI.Messaging;
using CoreAI.Session;
using Microsoft.Extensions.AI;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// Integration change I4 (and the conversation keys of I8): the chat driver turns a chat turn into a lead
    /// turn, runs a three-task plan through the real orchestrator, queues an instruction behind a running plan
    /// and runs it afterwards in its own caller's flow, and Stop ends the plan, empties the queue and cancels the
    /// waiting turn so nothing further runs.
    /// </summary>
    [TestFixture]
    public sealed class OrchestratorChatDriverEditModeTests
    {
        /// <summary>WHY one actor: a host's identity is stable, and its session id is part of the conversation key.</summary>
        private static readonly ActorContext Player = SubAgentTestSupport.Actor();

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
        public void ThreeTaskPlan_RunsThroughTheRealOrchestrator_AndCompletes()
        {
            PumpedSynchronizationContext.Run(body: ThreeTaskPlan_RunsThroughTheRealOrchestrator_AndCompletesAsync);
        }

        private async Task ThreeTaskPlan_RunsThroughTheRealOrchestrator_AndCompletesAsync()
        {
            ScriptedModel model = new();
            AiOrchestrator orchestrator = CreateOrchestrator(model: model);
            OrchestratorChatDriver driver = CreateDriver(runner: orchestrator);

            LlmCompletionResult result = await driver.RunAsync(request: ChatTurn(text: "build a castle"),
                (lead, token) => orchestrator.RunTaskResultAsync(task: lead, cancellationToken: token),
                cancellationToken: CancellationToken.None,
                r => r.Ok);

            Assert.IsTrue(condition: result.Ok, message: result.Error);
            Assert.AreEqual(expected: "castle built", actual: result.Content);
            OrchestratorSession session = SingleSession(driver: driver);
            OrchestrationPlanSnapshot plan = session.Current.Plan;
            Assert.AreEqual(expected: OrchestrationPlanState.Completed, actual: plan.State);
            Assert.AreEqual(expected: 3, actual: plan.TotalTasks);
            Assert.AreEqual(expected: 3, actual: plan.CompletedTasks);
            Assert.AreEqual(expected: 3, actual: model.SubAgentRequests.Count);
            Assert.IsEmpty(collection: session.Queue.Snapshot());
            Assert.AreSame(expected: session.LastPlan.Progress, actual: model.LeadRequests[index: 0].Progress,
                message: "The lead's provider request carries the plan's progress (I5).");
            Assert.IsNotNull(anObject: model.SubAgentRequests[index: 0].Progress,
                message: "Each sub-agent run carries its own progress.");
            CollectionAssert.IsSubsetOf(subset: new[] { DelegateTaskTool.DefaultName, DeclareTasksTool.DefaultName },
                superset: ToolNames(request: model.LeadRequests[index: 0]));
        }

        /// <summary>WHY pumped: under a main-thread context the unwinding after Stop runs on later pumps, as in the game.</summary>
        [Test]
        public void StopMidPlan_EndsThePlan_EmptiesTheQueue_AndNothingFurtherRuns()
        {
            PumpedSynchronizationContext.Run(body: StopMidPlanAsync);
        }

        private async Task StopMidPlanAsync()
        {
            ScriptedModel model = new() { HoldTask = 2 };
            AiOrchestrator orchestrator = CreateOrchestrator(model: model);
            OrchestratorChatDriver driver = CreateDriver(runner: orchestrator);
            Task<LlmCompletionResult> first = driver.RunAsync(request: ChatTurn(text: "build a castle"),
                (lead, token) => orchestrator.RunTaskResultAsync(task: lead, cancellationToken: token),
                cancellationToken: CancellationToken.None);
            Assert.IsTrue(condition: await WithinAsync(() => model.SubAgentRequests.Count == 2),
                message: "The plan reaches its second task.");
            Task<LlmCompletionResult> queued = driver.RunAsync(request: ChatTurn(text: "then add a moat"),
                (lead, token) => orchestrator.RunTaskResultAsync(task: lead, cancellationToken: token),
                cancellationToken: CancellationToken.None);
            OrchestratorSession session = SingleSession(driver: driver);
            Assert.AreEqual(expected: 1, actual: session.Queue.Snapshot().Count,
                message: "The second instruction waits in the queue.");

            bool stopped = driver.Stop(roleId: ExampleAgentRoleIds.Creator, actor: Player);

            Assert.IsTrue(condition: stopped);
            Assert.IsTrue(condition: await WithinAsync(() => first.IsCompleted && queued.IsCompleted),
                message: "lead " + first.Status + ", queued " + queued.Status + ", " +
                         Describe(plan: session.LastPlan) +
                         ", held token cancelled " + model.HeldToken.IsCancellationRequested);
            Assert.IsTrue(condition: first.IsCanceled,
                message: "The lead turn ends as stopped: " + Outcome(task: first));
            Assert.IsTrue(condition: queued.IsCanceled, message: "The waiting turn is cancelled, not started.");
            Assert.IsEmpty(collection: session.Queue.Snapshot());
            Assert.AreEqual(expected: 0, actual: driver.WaitingTurns);
            Assert.AreEqual(expected: OrchestrationPlanState.Cancelled, actual: session.LastPlan.Snapshot().State);
            for (int i = 0; i < 50; i++) await Task.Yield();

            Assert.AreEqual(expected: 2, actual: model.SubAgentRequests.Count, message: "The third task never runs.");
            Assert.AreEqual(expected: 1, actual: model.LeadRequests.Count,
                message: "No queued plan starts after Stop.");
        }

        [Test]
        public void InstructionArrivingDuringAPlan_WaitsAndRunsAfterIt_InItsOwnTurn()
        {
            PumpedSynchronizationContext.Run(
                body: InstructionArrivingDuringAPlan_WaitsAndRunsAfterIt_InItsOwnTurnAsync);
        }

        private async Task InstructionArrivingDuringAPlan_WaitsAndRunsAfterIt_InItsOwnTurnAsync()
        {
            TaskCompletionSource<string> releaseFirst = new();
            List<string> leadHints = new();
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            Func<AiTaskRequest, CancellationToken, Task<string>> runLead = async (lead, token) =>
            {
                leadHints.Add(item: lead.Hint);
                return lead.Hint == "first" ? await releaseFirst.Task : "second done";
            };

            Task<string> first = driver.RunAsync(request: ChatTurn(text: "first"), runLead: runLead,
                cancellationToken: CancellationToken.None);
            Task<string> second = driver.RunAsync(request: ChatTurn(text: "second"), runLead: runLead,
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: second.IsCompleted);
            CollectionAssert.AreEqual(expected: new[] { "first" }, actual: leadHints,
                message: "The queued instruction does not run yet.");
            Assert.IsTrue(condition: driver.TryGetStatusForLeadTrace(leadTraceId: "trace-second",
                status: out OrchestrationStatus waitingStatus,
                waiting: out bool waiting));
            Assert.IsTrue(condition: waiting);
            Assert.AreEqual(expected: "first", actual: waitingStatus.Plan.Goal);

            releaseFirst.SetResult(result: "first done");

            Assert.AreEqual(expected: "first done", actual: await first);
            Assert.AreEqual(expected: "second done", actual: await second);
            CollectionAssert.AreEqual(expected: new[] { "first", "second" }, actual: leadHints);
            Assert.AreEqual(expected: "second", actual: SingleSession(driver: driver).LastPlan.Goal);
            Assert.AreEqual(expected: OrchestrationPlanState.Completed,
                actual: SingleSession(driver: driver).LastPlan.Snapshot().State);
        }

        [Test]
        public void WaitingTurn_CancelledByItsCaller_LeavesTheQueue_AndNeverRuns()
        {
            PumpedSynchronizationContext.Run(body: WaitingTurn_CancelledByItsCaller_LeavesTheQueue_AndNeverRunsAsync);
        }

        private async Task WaitingTurn_CancelledByItsCaller_LeavesTheQueue_AndNeverRunsAsync()
        {
            TaskCompletionSource<string> releaseFirst = new();
            List<string> leadHints = new();
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            Func<AiTaskRequest, CancellationToken, Task<string>> runLead = async (lead, token) =>
            {
                leadHints.Add(item: lead.Hint);
                return await releaseFirst.Task;
            };
            using CancellationTokenSource secondCaller = new();
            Task<string> first = driver.RunAsync(request: ChatTurn(text: "first"), runLead: runLead,
                cancellationToken: CancellationToken.None);
            Task<string> second = driver.RunAsync(request: ChatTurn(text: "second"), runLead: runLead,
                cancellationToken: secondCaller.Token);

            secondCaller.Cancel();
            releaseFirst.SetResult(result: "first done");

            Assert.AreEqual(expected: "first done", actual: await first);
            Assert.IsTrue(condition: await WithinAsync(() => second.IsCompleted));
            Assert.IsTrue(condition: second.IsCanceled);
            Assert.IsEmpty(collection: SingleSession(driver: driver).Queue.Snapshot());
            CollectionAssert.AreEqual(expected: new[] { "first" }, actual: leadHints);
        }

        [Test]
        public void ModeOff_OrANonChatTurn_PassesThroughUnchanged()
        {
            PumpedSynchronizationContext.Run(body: ModeOff_OrANonChatTurn_PassesThroughUnchangedAsync);
        }

        private async Task ModeOff_OrANonChatTurn_PassesThroughUnchangedAsync()
        {
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            List<AiTaskRequest> seen = new();
            Func<AiTaskRequest, CancellationToken, Task<string>> runLead = (request, token) =>
            {
                seen.Add(item: request);
                return Task.FromResult(result: "ok");
            };
            AiTaskRequest npc = ChatTurn(text: "hello");
            npc.SourceTag = "Npc";
            AiTaskRequest subAgent = ChatTurn(text: "hello");
            subAgent.SourceTag = SubAgentRequestFactory.SourceTag;

            driver.IsActive = false;
            AiTaskRequest offTurn = ChatTurn(text: "hello");
            await driver.RunAsync(request: offTurn, runLead: runLead, cancellationToken: CancellationToken.None);
            driver.IsActive = true;
            await driver.RunAsync(request: npc, runLead: runLead, cancellationToken: CancellationToken.None);
            await driver.RunAsync(request: subAgent, runLead: runLead, cancellationToken: CancellationToken.None);
            await driver.RunAsync(request: ChatTurn(text: "build"), runLead: runLead,
                cancellationToken: CancellationToken.None);

            Assert.AreSame(expected: offTurn, actual: seen[index: 0]);
            Assert.AreSame(expected: npc, actual: seen[index: 1]);
            Assert.AreSame(expected: subAgent, actual: seen[index: 2]);
            Assert.IsNull(anObject: seen[index: 0].RequestTools);
            Assert.IsNotNull(anObject: seen[index: 3].RequestTools,
                message: "The chat turn with the mode on is a lead turn.");
            Assert.AreEqual(expected: 1, actual: driver.Sessions.Sessions.Count,
                message: "Only the lead turn opened a session.");
        }

        [Test]
        public void FullQueue_RefusesTheInstruction()
        {
            PumpedSynchronizationContext.Run(body: FullQueue_RefusesTheInstructionAsync);
        }

        private async Task FullQueue_RefusesTheInstructionAsync()
        {
            TaskCompletionSource<string> hold = new();
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner(),
                options: new OrchestratorModeOptions
                    { Enabled = true, Style = OrchestrationStyle.Plan, MaxQueuedInstructions = 1 });
            Func<AiTaskRequest, CancellationToken, Task<string>> runLead = (lead, token) => hold.Task;
            Task<string> first = driver.RunAsync(request: ChatTurn(text: "first"), runLead: runLead,
                cancellationToken: CancellationToken.None);
            Task<string> second = driver.RunAsync(request: ChatTurn(text: "second"), runLead: runLead,
                cancellationToken: CancellationToken.None);

            // WHY: Assert.ThrowsAsync blocks the editor's main thread and deadlocks the awaited continuation.
            await SubAgentTestSupport.CaptureExceptionAsync<OrchestratorInstructionRefusedException>(() =>
                driver.RunAsync(request: ChatTurn(text: "third"), runLead: runLead,
                    cancellationToken: CancellationToken.None));

            driver.Stop(roleId: ExampleAgentRoleIds.Creator);
            hold.SetResult(result: "done");
            await WithinAsync(() => first.IsCompleted && second.IsCompleted);
            Assert.IsTrue(condition: second.IsCanceled);
        }

        [Test]
        public void TwoConversationsOnOneRole_RunSideBySide_AndStopMatchesItsRoleOnly()
        {
            PumpedSynchronizationContext.Run(
                body: TwoConversationsOnOneRole_RunSideBySide_AndStopMatchesItsRoleOnlyAsync);
        }

        private async Task TwoConversationsOnOneRole_RunSideBySide_AndStopMatchesItsRoleOnlyAsync()
        {
            TaskCompletionSource<string> hold = new();
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            Func<AiTaskRequest, CancellationToken, Task<string>> runLead = async (lead, token) =>
            {
                using (token.Register(() => hold.TrySetCanceled()))
                {
                    return await hold.Task;
                }
            };
            AiTaskRequest chatA = ChatTurn(text: "castle");
            chatA.ConversationId = "chat-a";
            AiTaskRequest chatB = ChatTurn(text: "bridge");
            chatB.ConversationId = "chat-b";

            Task<string> a = driver.RunAsync(request: chatA, runLead: runLead,
                cancellationToken: CancellationToken.None);
            Task<string> b = driver.RunAsync(request: chatB, runLead: runLead,
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 2, actual: driver.Sessions.Sessions.Count,
                message: "Each conversation id has its own session.");
            Assert.AreEqual(expected: 0, actual: driver.WaitingTurns, message: "Neither waits for the other.");
            Assert.IsFalse(condition: driver.Stop(roleId: BuiltInAgentRoleIds.Agent),
                message: "Stop for another role stops nothing.");
            Assert.IsTrue(condition: driver.Stop(roleId: ExampleAgentRoleIds.Creator, actor: Player));
            await WithinAsync(() => a.IsCompleted && b.IsCompleted);
            Assert.IsTrue(condition: a.IsCanceled && b.IsCanceled, message: "a " + a.Status + ", b " + b.Status);
        }

        [Test]
        public void ToolActivityOfASubAgent_CountsASteps_AndReportsProgressToBothDeadlines()
        {
            PumpedSynchronizationContext.Run(
                body: ToolActivityOfASubAgent_CountsASteps_AndReportsProgressToBothDeadlinesAsync);
        }

        private async Task ToolActivityOfASubAgent_CountsASteps_AndReportsProgressToBothDeadlinesAsync()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorChatDriver driver = CreateDriver(runner: runner);
            LeadTurn turn = await driver.BeginTurnAsync(request: ChatTurn(text: "castle"),
                cancellationToken: CancellationToken.None);
            Task<SubAgentDelegationResult> delegation =
                SubAgentTestSupport.Delegate(session: turn.Session, task: "Build four walls");
            Assert.IsTrue(condition: await SubAgentTestSupport.EventuallyAsync(() => runner.Requests.Count == 1));
            AiTaskRequest subRequest = runner.Requests[index: 0];
            long leadBefore = turn.Plan.Progress.Reports;
            long runBefore = subRequest.Progress.Reports;

            int recorded = driver.RecordActivity(traceId: subRequest.TraceId);

            Assert.AreEqual(expected: 1, actual: recorded);
            Assert.AreEqual(expected: 1, actual: turn.Plan.Snapshot().Tasks[index: 0].Steps);
            Assert.Greater(arg1: subRequest.Progress.Reports, arg2: runBefore,
                message: "The sub-agent's own deadline is re-armed.");
            Assert.Greater(arg1: turn.Plan.Progress.Reports, arg2: leadBefore,
                message: "The waiting lead's deadline is re-armed.");
            Assert.AreEqual(expected: 0, actual: driver.RecordActivity(traceId: "unrelated-trace"));
            Assert.AreSame(expected: turn.Plan.Progress, actual: turn.Request.Progress);

            runner.Held[index: 0].SetResult(result: SubAgentTestSupport.Answer(content: "walls"));
            await delegation;
            driver.EndTurn(turn: turn, outcome: OrchestrationPlanState.Completed);
            Assert.AreEqual(expected: OrchestrationPlanState.Completed, actual: turn.Plan.Snapshot().State);
        }

        [Test]
        public void StreamingLeadTurn_EndsThePlanWithTheStream()
        {
            PumpedSynchronizationContext.Run(body: StreamingLeadTurn_EndsThePlanWithTheStreamAsync);
        }

        private async Task StreamingLeadTurn_EndsThePlanWithTheStreamAsync()
        {
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
            List<string> texts = new();

            await foreach (LlmStreamChunk chunk in driver.RunStreamingAsync(request: ChatTurn(text: "castle"),
                               runLead: StreamTwo))
                texts.Add(item: chunk.Text);

            CollectionAssert.AreEqual(expected: new[] { "plan", "done" }, actual: texts);
            Assert.AreEqual(expected: OrchestrationPlanState.Completed,
                actual: SingleSession(driver: driver).LastPlan.Snapshot().State);
        }

        [Test]
        public void StreamingLeadTurn_WithAnErrorChunk_EndsThePlanAsFailed()
        {
            PumpedSynchronizationContext.Run(body: StreamingLeadTurn_WithAnErrorChunk_EndsThePlanAsFailedAsync);
        }

        private async Task StreamingLeadTurn_WithAnErrorChunk_EndsThePlanAsFailedAsync()
        {
            OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());

            await foreach (LlmStreamChunk unused in driver.RunStreamingAsync(request: ChatTurn(text: "castle"),
                               runLead: StreamError))
            {
            }

            Assert.AreEqual(expected: OrchestrationPlanState.Failed,
                actual: SingleSession(driver: driver).LastPlan.Snapshot().State);
        }

        /// <summary>
        /// Stop wins over however the stopped lead run reports itself: a reply it finished anyway, or an error it
        /// raised while unwinding, still ends the caller's turn as stopped. The twin without Stop returns the reply.
        /// </summary>
        [TestCase(arg1: false, arg2: false)]
        [TestCase(arg1: true, arg2: false)]
        [TestCase(arg1: true, arg2: true)]
        public void LeadRunThatEndsAfterStop_IsReportedAsStopped(bool stop, bool fault)
        {
            PumpedSynchronizationContext.Run(async () =>
            {
                TaskCompletionSource<bool> release = new();
                OrchestratorChatDriver driver = CreateDriver(runner: new ScriptedSubAgentRunner());
                Func<AiTaskRequest, CancellationToken, Task<string>> runLead = async (lead, token) =>
                {
                    await release.Task;
                    if (fault) throw new InvalidOperationException(message: "unwound badly");

                    return "finished anyway";
                };
                Task<string> turn = driver.RunAsync(request: ChatTurn(text: "castle"), runLead: runLead,
                    cancellationToken: CancellationToken.None);
                if (stop) driver.Stop(roleId: ExampleAgentRoleIds.Creator, actor: Player);

                release.SetResult(result: true);
                Exception error = null;
                string reply = null;
                try
                {
                    reply = await turn;
                }
                catch (Exception caught)
                {
                    error = caught;
                }

                if (stop)
                {
                    Assert.IsInstanceOf<OperationCanceledException>(actual: error, message: "Stop wins: " + error);
                    Assert.AreEqual(expected: OrchestrationPlanState.Cancelled,
                        actual: SingleSession(driver: driver).LastPlan.Snapshot().State);
                }
                else
                {
                    Assert.IsNull(anObject: error);
                    Assert.AreEqual(expected: "finished anyway", actual: reply);
                    Assert.AreEqual(expected: OrchestrationPlanState.Completed,
                        actual: SingleSession(driver: driver).LastPlan.Snapshot().State);
                }
            });
        }

        private static async IAsyncEnumerable<LlmStreamChunk> StreamTwo(
            AiTaskRequest request,
            [EnumeratorCancellation]
            CancellationToken token)
        {
            await Task.Yield();
            yield return new LlmStreamChunk { Text = "plan" };
            yield return new LlmStreamChunk { Text = "done", IsDone = true };
        }

        private static async IAsyncEnumerable<LlmStreamChunk> StreamError(
            AiTaskRequest request,
            [EnumeratorCancellation]
            CancellationToken token)
        {
            await Task.Yield();
            yield return new LlmStreamChunk { IsDone = true, Error = "boom", ErrorCode = LlmErrorCode.ProviderError };
        }

        /// <summary>
        /// WHY real time, not a yield count: the real orchestrator unwinds a cancelled run through timers and pool
        /// hops, so how many yields that takes depends on the machine.
        /// </summary>
        private static async Task<bool> WithinAsync(Func<bool> condition, int milliseconds = 10000)
        {
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && clock.ElapsedMilliseconds < milliseconds) await Task.Delay(millisecondsDelay: 5);

            return condition();
        }

        private static string Outcome(Task<LlmCompletionResult> task)
        {
            if (task.IsFaulted)
            {
                Exception error = task.Exception.GetBaseException();
                return "faulted " + error.GetType().Name + ": " + error.Message;
            }

            return task.Status == TaskStatus.RanToCompletion
                ? "ok=" + task.Result.Ok + " code=" + task.Result.ErrorCode + " content=" + task.Result.Content
                : task.Status.ToString();
        }

        private static string Describe(OrchestrationPlan plan)
        {
            if (plan == null) return "no plan";

            OrchestrationPlanSnapshot snapshot = plan.Snapshot();
            List<string> parts = new() { "plan " + snapshot.State };
            foreach (PlanTaskSnapshot task in snapshot.Tasks) parts.Add(item: task.Id + "=" + task.State);

            return string.Join(separator: " ", values: parts);
        }

        private static AiTaskRequest ChatTurn(string text)
        {
            return new AiTaskRequest
            {
                RoleId = ExampleAgentRoleIds.Creator,
                Hint = text,
                SourceTag = OrchestratorChatDriver.ChatSourceTag,
                TraceId = "trace-" + text.Split(separator: ' ')[0],
                ActorContext = Player
            };
        }

        private static OrchestratorChatDriver CreateDriver(IAiTaskResultService runner,
            OrchestratorModeOptions options = null)
        {
            OrchestratorModeOptions resolved = options ?? new OrchestratorModeOptions
                { Enabled = true, Style = OrchestrationStyle.Plan };
            return new OrchestratorChatDriver(sessions: new OrchestratorSessionRegistry(options: resolved,
                subAgents: new SubAgentRegistry(definitions: new[]
                    { SubAgentTestSupport.Builder(), SubAgentTestSupport.Scripter() }),
                subAgentRunner: runner));
        }

        private static OrchestratorSession SingleSession(OrchestratorChatDriver driver)
        {
            Assert.AreEqual(expected: 1, actual: driver.Sessions.Sessions.Count);
            return driver.Sessions.Sessions[index: 0];
        }

        private static List<string> ToolNames(LlmCompletionRequest request)
        {
            List<string> names = new();
            foreach (ILlmTool tool in request.Tools ?? Array.Empty<ILlmTool>()) names.Add(item: tool.Name);

            return names;
        }

        private static AiOrchestrator CreateOrchestrator(ILlmClient model)
        {
            AgentMemoryPolicy policy = new();
            AiPromptComposer composer = new(systemPrompts: new StubSystemPrompts(),
                userTemplates: new StubUserTemplates(), luaScriptVersions: null);
            return new AiOrchestrator(
                authority: new SoloAuthorityHost(),
                llm: model,
                commandSink: new NoOpCommandSink(),
                telemetry: new SessionTelemetryCollector(),
                promptComposer: composer,
                memoryStore: new InMemoryAgentMemoryStore(),
                memoryPolicy: policy,
                structuredPolicy: null,
                metrics: null,
                settings: new CoreAISettingsOptions(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: SubAgentTestSupport.ActorId));
        }

        /// <summary>
        /// A scripted model in place of a provider and its tool loop: on a lead request it calls the request's own
        /// tools as the loop would (declare three tasks, then delegate them one by one) and reports; on a sub-agent
        /// request it answers at once, or holds task <see cref="HoldTask"/> until its run is cancelled.
        /// </summary>
        internal sealed class ScriptedModel : ILlmClient
        {
            private readonly object _lock = new();

            public int HoldTask { get; set; }
            public bool SupportsNativeToolCalling => true;

            public CancellationToken HeldToken { get; private set; }

            public List<LlmCompletionRequest> LeadRequests { get; } = new();

            public List<LlmCompletionRequest> SubAgentRequests { get; } = new();

            public async Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                ILlmTool delegateTool = Find(request: request, name: DelegateTaskTool.DefaultName);
                // WHY by trace: a sub-agent's request carries the lead's plan tools too (SameAsLead), refused at call
                // time, so the tool list no longer tells a sub-agent from the lead.
                string trace = request.TraceId ?? "";
                if (delegateTool == null || trace.Contains(value: ".sub.") ||
                    trace.StartsWith(value: "sub.", comparisonType: StringComparison.Ordinal))
                {
                    int ordinal;
                    lock (_lock)
                    {
                        SubAgentRequests.Add(item: request);
                        ordinal = SubAgentRequests.Count;
                    }

                    if (ordinal == HoldTask)
                    {
                        HeldToken = cancellationToken;
                        await Task.Delay(millisecondsDelay: Timeout.Infinite, cancellationToken: cancellationToken);
                    }

                    return SubAgentTestSupport.ProviderFinish(request: request, report: "done " + ordinal, totalTokens: 10);
                }

                lock (_lock)
                {
                    LeadRequests.Add(item: request);
                }

                AIFunction declare =
                    ((IAIFunctionLlmTool)Find(request: request, name: DeclareTasksTool.DefaultName)).CreateAIFunction();
                await declare.InvokeAsync(arguments: new AIFunctionArguments(arguments: new Dictionary<string, object>
                {
                    [key: "tasks"] =
                        "builder: Build four walls\nbuilder: Add two towers\nscripter: Open the gate on touch"
                }), cancellationToken: cancellationToken);
                AIFunction delegation = ((IAIFunctionLlmTool)delegateTool).CreateAIFunction();
                string[] subAgents = { "builder", "builder", "scripter" };
                string[] tasks = { "Build four walls", "Add two towers", "Open the gate on touch" };
                for (int i = 0; i < tasks.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await delegation.InvokeAsync(arguments: new AIFunctionArguments(
                        arguments: new Dictionary<string, object>
                        {
                            [key: "subagent"] = subAgents[i],
                            [key: "task"] = tasks[i],
                            [key: "task_id"] = "t" + (i + 1)
                        }), cancellationToken: cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return new LlmCompletionResult { Ok = true, Content = "castle built" };
            }

            private static ILlmTool Find(LlmCompletionRequest request, string name)
            {
                foreach (ILlmTool tool in request.Tools ?? Array.Empty<ILlmTool>())
                    if (tool.Name == name)
                        return tool;

                return null;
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
