using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// The plan object the HUD renders, the player instruction queue (enqueue, promote, cancel) and the one
    /// status source both are read through.
    /// </summary>
    [TestFixture]
    public sealed class OrchestrationPlanAndQueueEditModeTests
    {
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>WHY: scripted runs complete inline only without a context; see the delegation fixture.</summary>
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
        public void Submit_WithoutARunningPlan_StartsOne()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());

            InstructionSubmission submission =
                session.Submit(text: "make me a survival game", parent: SubAgentTestSupport.Parent());

            Assert.AreEqual(expected: InstructionDisposition.Started, actual: submission.Disposition);
            Assert.AreSame(expected: submission.Plan, actual: session.ActivePlan);
            Assert.AreEqual(expected: "make me a survival game", actual: submission.Plan.Goal);
            Assert.AreEqual(expected: 0, actual: session.Queue.Count);
        }

        [Test]
        public async Task Submit_WhileAPlanRuns_IsQueued_AndNeverReachesTheRunningSubAgent()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.Submit(text: "build a castle", parent: SubAgentTestSupport.Parent());
            Task<SubAgentDelegationResult> running =
                SubAgentTestSupport.Delegate(session: session, task: "Build the keep");
            string hintBefore = runner.Requests[index: 0].Hint;

            InstructionSubmission second = session.Submit(text: "also add a moat",
                parent: SubAgentTestSupport.Parent(trace: "trace-2"));

            Assert.AreEqual(expected: InstructionDisposition.Queued, actual: second.Disposition);
            Assert.AreEqual(expected: "also add a moat", actual: second.Queued.Text);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count,
                message: "A queued instruction starts nothing.");
            Assert.AreEqual(expected: hintBefore, actual: runner.Requests[index: 0].Hint,
                message: "The running sub-agent's request is untouched.");
            Assert.AreEqual(expected: "build a castle", actual: session.ActivePlan.Goal);
            Assert.AreEqual(expected: "next: also add a moat",
                actual: OrchestrationStatusText.FormatNextLine(status: session.Current));

            runner.Held[index: 0].TrySetResult(result: SubAgentTestSupport.Answer(content: "keep built"));
            Assert.IsTrue(condition: (await running).Ok);
            Assert.AreEqual(expected: 1, actual: runner.Requests.Count,
                message: "The queue does not run while the plan is still open.");
        }

        [Test]
        public void QueuedInstruction_StartsTheNextPlan_OnlyAfterTheCurrentOneEnds()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            session.Submit(text: "first", parent: SubAgentTestSupport.Parent());
            session.Submit(text: "second", parent: SubAgentTestSupport.Parent(trace: "trace-2"));

            Assert.IsFalse(
                condition: session.TryStartNext(parent: SubAgentTestSupport.Parent(trace: "trace-2"), plan: out _,
                    instruction: out _),
                message: "Nothing starts while a plan is running.");
            session.CompletePlan(outcome: OrchestrationPlanState.Completed);
            bool started = session.TryStartNext(parent: SubAgentTestSupport.Parent(trace: "trace-2"),
                plan: out OrchestrationPlan next, instruction: out QueuedInstructionSnapshot instruction);

            Assert.IsTrue(condition: started);
            Assert.AreEqual(expected: "second", actual: instruction.Text);
            Assert.AreEqual(expected: "second", actual: next.Goal);
            Assert.AreSame(expected: next, actual: session.ActivePlan);
            Assert.AreEqual(expected: 0, actual: session.Queue.Count);
            Assert.AreEqual(expected: "trace-2", actual: next.Parent.LeadTraceId);
        }

        [Test]
        public void Promote_MovesAnInstructionToTheFront()
        {
            PlayerInstructionQueue queue = new(capacity: 8);
            queue.Enqueue(text: "a");
            queue.Enqueue(text: "b");
            string c = queue.Enqueue(text: "c").Entry.Id;

            Assert.IsTrue(condition: queue.Promote(id: c));

            IReadOnlyList<QueuedInstructionSnapshot> order = queue.Snapshot();
            Assert.AreEqual(expected: "c", actual: order[index: 0].Text);
            Assert.AreEqual(expected: 0, actual: order[index: 0].Position);
            Assert.AreEqual(expected: "a", actual: order[index: 1].Text);
            Assert.AreEqual(expected: "b", actual: order[index: 2].Text);
            Assert.AreEqual(expected: "c", actual: queue.Next.Text);
        }

        [Test]
        public void Promote_OfTheFrontOrAnUnknownInstruction_ChangesNothing()
        {
            PlayerInstructionQueue queue = new(capacity: 8);
            string a = queue.Enqueue(text: "a").Entry.Id;
            queue.Enqueue(text: "b");
            int changes = 0;
            queue.Changed += () => changes++;

            Assert.IsTrue(condition: queue.Promote(id: a));
            Assert.IsFalse(condition: queue.Promote(id: "q99"));
            Assert.AreEqual(expected: 0, actual: changes);
            Assert.AreEqual(expected: "a", actual: queue.Next.Text);
        }

        [Test]
        public void Cancel_DropsOnlyThatInstruction()
        {
            PlayerInstructionQueue queue = new(capacity: 8);
            queue.Enqueue(text: "a");
            string b = queue.Enqueue(text: "b").Entry.Id;
            queue.Enqueue(text: "c");

            Assert.IsTrue(condition: queue.Cancel(id: b));
            Assert.IsFalse(condition: queue.Cancel(id: b), message: "A dropped instruction cannot be dropped twice.");

            IReadOnlyList<QueuedInstructionSnapshot> order = queue.Snapshot();
            Assert.AreEqual(expected: 2, actual: order.Count);
            Assert.AreEqual(expected: "a", actual: order[index: 0].Text);
            Assert.AreEqual(expected: "c", actual: order[index: 1].Text);
        }

        [Test]
        public void FullQueue_RefusesWithATypedReason_AndBlankIsRefused()
        {
            PlayerInstructionQueue queue = new(capacity: 2);
            Assert.IsTrue(condition: queue.Enqueue(text: "a").Accepted);
            Assert.IsTrue(condition: queue.Enqueue(text: "b").Accepted);

            InstructionQueueResult full = queue.Enqueue(text: "c");
            InstructionQueueResult blank = queue.Enqueue(text: "   ");

            Assert.IsFalse(condition: full.Accepted);
            Assert.AreEqual(expected: PlayerInstructionQueue.QueueFullRefusal, actual: full.Refusal);
            Assert.IsFalse(condition: blank.Accepted);
            Assert.AreEqual(expected: PlayerInstructionQueue.EmptyInstructionRefusal, actual: blank.Refusal);
            Assert.AreEqual(expected: 2, actual: queue.Count);
        }

        [Test]
        public void Submit_IntoAFullQueue_IsRefused()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner(),
                options: new OrchestratorModeOptions { MaxQueuedInstructions = 1 });
            session.Submit(text: "running", parent: SubAgentTestSupport.Parent());
            session.Submit(text: "queued", parent: SubAgentTestSupport.Parent());

            InstructionSubmission refused = session.Submit(text: "one too many", parent: SubAgentTestSupport.Parent());

            Assert.AreEqual(expected: InstructionDisposition.Refused, actual: refused.Disposition);
            Assert.AreEqual(expected: PlayerInstructionQueue.QueueFullRefusal, actual: refused.Refusal);
        }

        [Test]
        public void Stop_ClearsTheQueueByDefault_AndCanKeepIt()
        {
            OrchestratorSession clearing = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            clearing.Submit(text: "running", parent: SubAgentTestSupport.Parent());
            clearing.Submit(text: "queued", parent: SubAgentTestSupport.Parent());
            OrchestratorSession keeping = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            keeping.Submit(text: "running", parent: SubAgentTestSupport.Parent());
            keeping.Submit(text: "queued", parent: SubAgentTestSupport.Parent());

            Assert.IsTrue(condition: clearing.Stop());
            Assert.IsTrue(condition: keeping.Stop(clearQueue: false));

            Assert.AreEqual(expected: 0, actual: clearing.Queue.Count);
            Assert.AreEqual(expected: 1, actual: keeping.Queue.Count);
            Assert.IsNull(anObject: clearing.ActivePlan);
            Assert.IsNull(anObject: keeping.ActivePlan);
        }

        [Test]
        public void Stop_WithNothingRunning_ReportsNothingStopped()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());

            Assert.IsFalse(condition: session.Stop());
        }

        [Test]
        public void BeginPlan_WhileOneRuns_Throws()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            session.BeginPlan(goal: "first", parent: SubAgentTestSupport.Parent());

            Assert.Throws<InvalidOperationException>(() =>
                session.BeginPlan(goal: "second", parent: SubAgentTestSupport.Parent()));
        }

        [Test]
        public async Task StatusLine_FollowsThePlan()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            Assert.AreEqual(expected: "", actual: OrchestrationStatusText.FormatLine(status: session.Current),
                message: "No plan, no line.");
            OrchestrationPlan plan = session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());
            string walls = plan.DeclareTask(title: "walls", subAgentId: "builder");
            plan.DeclareTask(title: "towers", subAgentId: "builder");
            plan.DeclareTask(title: "gate logic", subAgentId: "scripter");
            Assert.AreEqual(expected: "planning 0/3",
                actual: OrchestrationStatusText.FormatLine(status: session.Current));

            Task<SubAgentDelegationResult>
                running = SubAgentTestSupport.Delegate(session: session, task: "Build walls", taskId: walls);
            Assert.AreEqual(expected: "builder: walls 0/3",
                actual: OrchestrationStatusText.FormatLine(status: session.Current));
            runner.Held[index: 0]
                .TrySetResult(result: SubAgentTestSupport.Answer(content: "Walls up.\nDetails follow."));
            await running;

            OrchestrationPlanSnapshot snapshot = session.Current.Plan;
            Assert.AreEqual(expected: 1, actual: snapshot.CompletedTasks);
            Assert.AreEqual(expected: "Walls up.", actual: snapshot.Tasks[index: 0].ResultSummary);
            Assert.AreEqual(expected: "planning 1/3",
                actual: OrchestrationStatusText.FormatLine(status: session.Current));
            session.CompletePlan(outcome: OrchestrationPlanState.Completed);
            Assert.AreEqual(expected: "done 1/3", actual: OrchestrationStatusText.FormatLine(status: session.Current),
                message: "The last plan stays visible after it ends.");
        }

        [Test]
        public async Task LongLeadTaskIds_SharingAPrefix_StayTwoTasksWithTheirWholeIds()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());
            string prefix = new string(c: 'w', count: 70);

            await SubAgentTestSupport.Delegate(session: session, task: "Build the north wall", taskId: prefix + "-north");
            await SubAgentTestSupport.Delegate(session: session, task: "Build the south wall", taskId: prefix + "-south");

            OrchestrationPlanSnapshot snapshot = session.Current.Plan;
            Assert.AreEqual(expected: 2, actual: snapshot.Tasks.Count);
            Assert.AreEqual(expected: prefix + "-north", actual: snapshot.Tasks[index: 0].Id);
            Assert.AreEqual(expected: prefix + "-south", actual: snapshot.Tasks[index: 1].Id);
        }

        [Test]
        public async Task LeadTaskIds_DifferingAfterALineBreak_StayTwoTasks()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            session.BeginPlan(goal: "castle", parent: SubAgentTestSupport.Parent());

            await SubAgentTestSupport.Delegate(session: session, task: "Build the north wall", taskId: "walls\nnorth");
            await SubAgentTestSupport.Delegate(session: session, task: "Build the south wall", taskId: "walls\nsouth");

            OrchestrationPlanSnapshot snapshot = session.Current.Plan;
            Assert.AreEqual(expected: 2, actual: snapshot.Tasks.Count);
            Assert.AreEqual(expected: "walls\nsouth", actual: snapshot.Tasks[index: 1].Id);
        }

        [Test]
        public void Changed_RaisesWithAGrowingRevision()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            List<long> revisions = new();
            session.Changed += status => revisions.Add(item: status.Revision);

            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            plan.DeclareTask(title: "walls");
            session.Queue.Enqueue(text: "later");

            Assert.GreaterOrEqual(arg1: revisions.Count, arg2: 3);
            for (int i = 1; i < revisions.Count; i++)
                Assert.Greater(arg1: revisions[index: i], arg2: revisions[index: i - 1]);
        }

        [Test]
        public async Task ThrowingObserver_DoesNotWedgeTheNextDelegation()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            session.Changed += _ => throw new InvalidOperationException(message: "HUD bug");
            session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            SubAgentDelegationResult first = await SubAgentTestSupport.Delegate(session: session, task: "one");
            SubAgentDelegationResult second = await SubAgentTestSupport.Delegate(session: session, task: "two");

            Assert.IsTrue(condition: first.Ok, message: first.Message);
            Assert.IsTrue(condition: second.Ok, message: "The slot was released although an observer threw.");
        }

        [Test]
        public async Task RecordActivity_CountsStepsOfTheRunningTaskOnly()
        {
            ScriptedSubAgentRunner runner = new() { HoldRuns = true };
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            Task<SubAgentDelegationResult>
                running = SubAgentTestSupport.Delegate(session: session, task: "Build walls");
            string trace = runner.Requests[index: 0].TraceId;

            Assert.IsTrue(condition: plan.TryRecordActivity(traceId: trace));
            Assert.IsTrue(condition: plan.TryRecordActivity(traceId: trace));
            Assert.IsFalse(condition: plan.TryRecordActivity(traceId: "someone-else"));
            Assert.AreEqual(expected: 2, actual: plan.Snapshot().Tasks[index: 0].Steps);

            runner.Held[index: 0].TrySetResult(result: SubAgentTestSupport.Answer(content: "done"));
            await running;
            Assert.IsFalse(condition: plan.TryRecordActivity(traceId: trace),
                message: "A finished task takes no more activity.");
        }

        [Test]
        public void DeclaredTasks_AreCancelledWhenThePlanStops()
        {
            OrchestratorSession session = SubAgentTestSupport.Session(runner: new ScriptedSubAgentRunner());
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            plan.DeclareTask(title: "walls");

            session.Stop();

            Assert.AreEqual(expected: PlanTaskState.Cancelled, actual: plan.Snapshot().Tasks[index: 0].State);
        }

        [Test]
        public async Task StoppedPlan_RefusesNewDelegations()
        {
            ScriptedSubAgentRunner runner = new();
            OrchestratorSession session = SubAgentTestSupport.Session(runner: runner);
            OrchestrationPlan plan = session.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());
            session.Stop();

            SubAgentDelegationResult result = await SubAgentTestSupport.Delegate(session: session, task: "late");

            Assert.AreEqual(expected: SubAgentErrorCode.PlanNotActive, actual: result.ErrorCode,
                message: "A stopped plan is no longer the session's plan.");
            Assert.AreEqual(expected: OrchestrationPlanState.Cancelled, actual: plan.State);
            Assert.AreEqual(expected: 0, actual: runner.Requests.Count);
        }

        [Test]
        public void SessionRegistry_KeepsOneSessionPerConversation()
        {
            using OrchestratorSessionRegistry sessions = new(options: new OrchestratorModeOptions(),
                subAgents: new SubAgentRegistry(definitions: new[] { SubAgentTestSupport.Builder() }),
                subAgentRunner: new ScriptedSubAgentRunner());

            OrchestratorSession a = sessions.GetOrCreate(conversationKey: "chat-a");
            OrchestratorSession again = sessions.GetOrCreate(conversationKey: " chat-a ");
            OrchestratorSession b = sessions.GetOrCreate(conversationKey: "chat-b");
            a.BeginPlan(goal: "goal", parent: SubAgentTestSupport.Parent());

            Assert.AreSame(expected: a, actual: again);
            Assert.AreNotSame(expected: a, actual: b);
            Assert.AreNotSame(expected: a.DelegateTool, actual: b.DelegateTool,
                message: "Each conversation has its own bound tool.");
            Assert.IsNull(anObject: b.ActivePlan);
            Assert.IsTrue(condition: sessions.Remove(conversationKey: "chat-a"));
            Assert.AreEqual(expected: OrchestrationPlanState.Cancelled, actual: a.LastPlan.State,
                message: "Removing a session stops it.");
            Assert.IsFalse(condition: sessions.TryGet(conversationKey: "chat-a", session: out _));
        }

        [Test]
        public void ConversationKey_FallsBackFromConversationToActorToRole()
        {
            Assert.AreEqual(expected: "chat-7",
                actual: OrchestratorSessionRegistry.ResolveConversationKey(conversationId: " chat-7 ",
                    actor: SubAgentTestSupport.Actor(), leadRoleId: "Creator"));
            string actorKey =
                OrchestratorSessionRegistry.ResolveConversationKey(conversationId: "",
                    actor: SubAgentTestSupport.Actor(), leadRoleId: "Creator");
            StringAssert.StartsWith(expected: "actor:" + SubAgentTestSupport.ActorId + "/", actual: actorKey);
            StringAssert.EndsWith(expected: "/Creator", actual: actorKey);
            Assert.AreEqual(expected: "Creator",
                actual: OrchestratorSessionRegistry.ResolveConversationKey(conversationId: null, actor: null,
                    leadRoleId: "Creator"));
        }
    }
}
