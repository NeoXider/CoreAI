using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The background tool job contract (<c>dev-docs/BACKGROUND_TOOL_JOBS.md</c>) on a fake clock: a background
    /// <c>wait 10</c> answers at once, and its completion reaches the agent that started it, and only it, exactly once -
    /// in its running turn, by a wake when it is idle, or on a sub-agent's next turn while its parent is told. Stop
    /// cancels (or keeps, by the stop policy) and leaves each owner one record for its next turn, with nothing waking
    /// meanwhile; a job past its lifetime times out; only the owner reads, waits for or cancels a job; the switches
    /// change at runtime.
    /// </summary>
    [TestFixture]
    public sealed class ToolJobRegistryEditModeTests
    {
        private double _now;
        private ToolJobRegistry _registry;

        private static readonly AgentSessionMember Lead = new(sessionKey: "session-1");
        private static readonly AgentSessionMember OtherSession = new(sessionKey: "session-2");

        [SetUp]
        public void SetUp()
        {
            _now = 100d;
            _registry = new ToolJobRegistry(clock: () => _now);
        }

        [TearDown]
        public void TearDown()
        {
            _registry.Dispose();
        }

        [Test]
        public async Task Wait10InTheBackground_AnswersAtOnce_AndTheRunningTurnGetsExactlyOneNoticeAtTenSeconds()
        {
            LlmTurnInbox inbox = new();
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: inbox, traceId: "t1");

            string result = await StartWait(owner: Lead, seconds: 10d, note: "check the tower");
            StringAssert.Contains(expected: "\"status\":\"running\"", actual: result);
            StringAssert.Contains(expected: "\"job\":\"j1\"", actual: result);
            StringAssert.Contains(expected: "do not poll", actual: result);

            Advance(seconds: 9.9d);
            Assert.AreEqual(expected: 0, actual: inbox.PendingCount, message: "nothing before 10 s");

            Advance(seconds: 0.1d);
            IReadOnlyList<string> lines = inbox.TakeForDelivery();
            Assert.AreEqual(expected: 1, actual: lines.Count);
            StringAssert.StartsWith(expected: "[background job j1 finished: ok] wait 'check the tower'",
                actual: lines[index: 0]);
            StringAssert.Contains(expected: "check the tower", actual: lines[index: 0]);

            Advance(seconds: 5d);
            Assert.AreEqual(expected: 0, actual: inbox.PendingCount, message: "exactly once");
        }

        [Test]
        public async Task Wait10_TheTurnEndedFirst_WakesTheLeadOnce_AndTheWakeTurnGetsTheNotice()
        {
            List<AgentSessionMember> wakes = new();
            _registry.WakeRequested += wakes.Add;
            LlmTurnInbox first = new();
            IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: first, traceId: "t1");
            await StartWait(owner: Lead, seconds: 10d, note: "check the tower");
            first.Close();
            turn.Dispose();

            Advance(seconds: 10d);
            Advance(seconds: 1d);
            Assert.AreEqual(expected: 1, actual: wakes.Count, message: "one wake for the idle lead");
            Assert.AreEqual(expected: Lead, actual: wakes[index: 0]);
            Assert.AreEqual(expected: 1, actual: _registry.PendingNoticeCount(owner: Lead));

            LlmTurnInbox wake = new();
            using (_registry.BeginTurn(owner: Lead, inbox: wake, traceId: "t2", isWake: true))
            {
                IReadOnlyList<string> lines = wake.TakeForDelivery();
                Assert.AreEqual(expected: 1, actual: lines.Count);
                StringAssert.StartsWith(expected: "[background job j1 finished: ok]", actual: lines[index: 0]);
            }

            Assert.AreEqual(expected: 0, actual: _registry.PendingNoticeCount(owner: Lead));
            using (_registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t3"))
            {
                Assert.AreEqual(expected: 1, actual: wakes.Count);
            }
        }

        [Test]
        public async Task StopBeforeTenSeconds_CancelsTheWait_NothingWakes_AndTheNextTurnGetsOneRecordOfIt()
        {
            List<AgentSessionMember> wakes = new();
            _registry.WakeRequested += wakes.Add;
            using CancellationTokenSource stop = new();
            LlmTurnInbox inbox = new();
            using (_registry.BeginTurn(owner: Lead, inbox: inbox, traceId: "t1", turnToken: stop.Token))
            {
                await StartWait(owner: Lead, seconds: 10d, note: "check the tower");
                Advance(seconds: 3d);
                stop.Cancel();
            }

            Advance(seconds: 20d);
            Assert.IsTrue(condition: _registry.TryGet(caller: Lead, id: "j1", job: out ToolJobSnapshot job,
                refusal: out _));
            Assert.AreEqual(expected: ToolJobState.Cancelled, actual: job.State);
            Assert.AreEqual(expected: 0, actual: inbox.PendingCount, message: "the stopped turn takes no more lines");
            CollectionAssert.IsEmpty(collection: wakes, message: "nothing starts by itself after a stop");
            Assert.AreEqual(expected: 1, actual: _registry.PendingNoticeCount(owner: Lead));

            LlmTurnInbox next = new();
            using (_registry.BeginTurn(owner: Lead, inbox: next, traceId: "t2"))
            {
                IReadOnlyList<string> lines = next.TakeForDelivery();
                Assert.AreEqual(expected: 1, actual: lines.Count);
                StringAssert.StartsWith(
                    expected: "[background job j1 cancelled: its turn was stopped] wait 'check the tower' after 3.0 s",
                    actual: lines[index: 0]);
                StringAssert.Contains(expected: "3 of 10 s had passed", actual: lines[index: 0],
                    message: "the record says what the job had done");
            }

            using (_registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t3"))
            {
                Assert.AreEqual(expected: 0, actual: _registry.PendingNoticeCount(owner: Lead), message: "exactly once");
            }
        }

        [Test]
        public async Task PlayerStop_CancelsEveryJobOfTheSession_EachOwnerGetsItsRecordOnce_AndNothingWakesMeanwhile()
        {
            AgentSessionMember x = Lead.Child(name: "X");
            List<AgentSessionMember> wakes = new();
            _registry.WakeRequested += wakes.Add;
            IDisposable earlier = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            await StartWork(owner: Lead, kind: "execute_lua", label: "building the city", work: Endless());
            earlier.Dispose();
            using CancellationTokenSource stop = new();
            LlmTurnInbox running = new();
            IDisposable current = _registry.BeginTurn(owner: Lead, inbox: running, traceId: "t2",
                turnToken: stop.Token);
            await StartWait(owner: Lead, seconds: 10d, note: "");
            await StartWork(owner: Lead, kind: "wait", label: "kept", work: ToolJobWorks.Timer(seconds: 5d, note: "kept"),
                detachable: true);
            IDisposable member = _registry.BeginTurn(owner: x, inbox: new LlmTurnInbox(), traceId: "x");
            await StartWait(owner: x, seconds: 20d, note: "the bridge");
            member.Dispose();
            await StartWait(owner: OtherSession, seconds: 30d, note: "theirs");

            ToolJobStopReport report = _registry.StopSession(sessionKey: Lead.SessionKey);
            stop.Cancel();
            current.Dispose();

            Assert.AreEqual(
                expected: "Cancelled 3 background jobs: building the city, a 10 s wait, the bridge. " +
                          "1 background job keeps running: kept.",
                actual: report.DescribeForPlayer());
            Assert.AreEqual(expected: ToolJobState.Running, actual: Snapshot(owner: OtherSession, id: "j1").State,
                message: "another session is not stopped");
            Advance(seconds: 6d);
            Assert.AreEqual(expected: ToolJobState.Succeeded, actual: Snapshot(owner: Lead, id: "j3").State);
            CollectionAssert.IsEmpty(collection: wakes,
                message: "the detachable job finished quietly: nothing wakes the lead until the player speaks");
            Assert.AreEqual(expected: 0, actual: running.PendingCount);

            LlmTurnInbox next = new();
            using (_registry.BeginTurn(owner: Lead, inbox: next, traceId: "t3"))
            {
                IReadOnlyList<string> lines = next.TakeForDelivery();
                Assert.AreEqual(expected: 3, actual: lines.Count, message: string.Join(separator: " | ", values: lines));
                StringAssert.StartsWith(
                    expected: "[background job j1 cancelled: the player pressed Stop] execute_lua 'building the city'",
                    actual: lines[index: 0]);
                StringAssert.StartsWith(expected: "[background job j2 cancelled: the player pressed Stop] wait 'a 10 s wait'",
                    actual: lines[index: 1]);
                StringAssert.StartsWith(expected: "[background job j3 finished: ok] wait 'kept'", actual: lines[index: 2]);
            }

            LlmTurnInbox continued = new();
            using (_registry.BeginTurn(owner: x, inbox: continued, traceId: "x.2"))
            {
                IReadOnlyList<string> lines = continued.TakeForDelivery();
                Assert.AreEqual(expected: 1, actual: lines.Count);
                StringAssert.StartsWith(expected: "[background job j4 cancelled: the player pressed Stop] wait 'the bridge'",
                    actual: lines[index: 0]);
            }

            Assert.AreEqual(expected: 0, actual: _registry.PendingNoticeCount(owner: Lead));
            Assert.AreEqual(expected: 0, actual: _registry.PendingNoticeCount(owner: x));
        }

        [Test]
        public async Task KeepJobsOnStop_TheJobsRunOn_FinishQuietly_AndThePlayersNextTurnGetsTheCompletionOnce()
        {
            _registry.Settings.StopPolicy = ToolJobStopPolicy.KeepJobsOnStop;
            List<AgentSessionMember> wakes = new();
            _registry.WakeRequested += wakes.Add;
            using CancellationTokenSource stop = new();
            LlmTurnInbox stopped = new();
            using (_registry.BeginTurn(owner: Lead, inbox: stopped, traceId: "t1", turnToken: stop.Token))
            {
                await StartWait(owner: Lead, seconds: 10d, note: "check the tower");
                ToolJobStopReport report = _registry.StopSession(sessionKey: Lead.SessionKey);
                Assert.AreEqual(expected: "1 background job keeps running: check the tower.",
                    actual: report.DescribeForPlayer());
                stop.Cancel();
            }

            Advance(seconds: 3d);
            StringAssert.Contains(expected: "j1 wait 'check the tower' running", actual: await ListJobs(owner: Lead),
                message: "the job stays listed and readable");
            Advance(seconds: 7d);
            Assert.AreEqual(expected: ToolJobState.Succeeded, actual: Snapshot(owner: Lead, id: "j1").State);
            CollectionAssert.IsEmpty(collection: wakes, message: "it finished silently");
            Assert.AreEqual(expected: 0, actual: stopped.PendingCount);

            LlmTurnInbox next = new();
            IDisposable nextTurn = _registry.BeginTurn(owner: Lead, inbox: next, traceId: "t2");
            IReadOnlyList<string> lines = next.TakeForDelivery();
            Assert.AreEqual(expected: 1, actual: lines.Count);
            StringAssert.StartsWith(expected: "[background job j1 finished: ok] wait 'check the tower'",
                actual: lines[index: 0]);

            await StartWait(owner: Lead, seconds: 1d, note: "after the player spoke");
            nextTurn.Dispose();
            Advance(seconds: 2d);
            Assert.AreEqual(expected: 1, actual: wakes.Count, message: "the player's message ended the quiet");
        }

        [Test]
        public async Task ATurnThatFailed_CancelsItsJobsBecauseTheTurnFailed_AndNothingWakes()
        {
            List<AgentSessionMember> wakes = new();
            _registry.WakeRequested += wakes.Add;
            using (ToolJobTurn turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1"))
            {
                await StartWait(owner: Lead, seconds: 10d, note: "check the tower");
                turn.EndedWithoutAnswer();
            }

            Advance(seconds: 20d);
            Assert.AreEqual(expected: ToolJobState.Cancelled, actual: Snapshot(owner: Lead, id: "j1").State);
            CollectionAssert.IsEmpty(collection: wakes);
            LlmTurnInbox next = new();
            using (_registry.BeginTurn(owner: Lead, inbox: next, traceId: "t2"))
            {
                StringAssert.StartsWith(expected: "[background job j1 cancelled: the turn failed] wait 'check the tower'",
                    actual: next.TakeForDelivery()[index: 0]);
            }
        }

        [Test]
        public async Task AResumableStep_ItsCutAndItsFailureLeaveItsJobsToTheNextStep_StoppingTheTaskCancelsThem()
        {
            AgentSessionMember x = Lead.Child(name: "X");
            using CancellationTokenSource task = new();
            using CancellationTokenSource firstStep = new();
            using (ToolJobTurn step = _registry.BeginTurn(owner: x, inbox: new LlmTurnInbox(), traceId: "x.1",
                       turnToken: firstStep.Token, jobStopToken: task.Token))
            {
                await StartWait(owner: x, seconds: 30d, note: "the bridge");
                firstStep.Cancel();
                step.EndedWithoutAnswer();
            }

            Advance(seconds: 5d);
            Assert.AreEqual(expected: ToolJobState.Running, actual: Snapshot(owner: x, id: "j1").State,
                message: "a cut or failed step is not the end of its task");
            LlmTurnInbox second = new();
            using (_registry.BeginTurn(owner: x, inbox: second, traceId: "x.2", jobStopToken: task.Token))
            {
                Assert.AreEqual(expected: 0, actual: second.PendingCount);
                StringAssert.Contains(expected: "j1 wait 'the bridge' running", actual: await ListJobs(owner: x),
                    message: "the next step of the same member reaches the job");
            }

            task.Cancel();
            Assert.AreEqual(expected: ToolJobState.Cancelled, actual: Snapshot(owner: x, id: "j1").State);
            LlmTurnInbox third = new();
            using (_registry.BeginTurn(owner: x, inbox: third, traceId: "x.3"))
            {
                StringAssert.StartsWith(expected: "[background job j1 cancelled: its task was stopped] wait 'the bridge'",
                    actual: third.TakeForDelivery()[index: 0]);
            }
        }

        [Test]
        public async Task AJobPastItsLifetime_EndsTimedOut_WithTheCleanupOfACancel_AndItsOwnerIsTold_ATimerIsNotCut()
        {
            _registry.Settings.MaxJobLifetimeSeconds = 60d;
            LlmTurnInbox inbox = new();
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: inbox, traceId: "t1");
            CancellationToken bodyToken = default;
            await StartWork(owner: Lead, kind: "import", label: "the asset", work: ToolJobWorks.FromTask(body: token =>
            {
                bodyToken = token;
                return new TaskCompletionSource<string>().Task;
            }));
            await StartWait(owner: Lead, seconds: 120d, note: "a long timer");

            Advance(seconds: 59d);
            Assert.AreEqual(expected: 0, actual: inbox.PendingCount);
            Advance(seconds: 1d);

            Assert.AreEqual(expected: ToolJobState.TimedOut, actual: Snapshot(owner: Lead, id: "j1").State);
            Assert.IsTrue(condition: bodyToken.IsCancellationRequested, message: "the cleanup of a cancel ran");
            IReadOnlyList<string> lines = inbox.TakeForDelivery();
            Assert.AreEqual(expected: 1, actual: lines.Count);
            StringAssert.StartsWith(expected: "[background job j1 finished: timed out] import 'the asset'",
                actual: lines[index: 0]);
            StringAssert.Contains(expected: "it ran past the job lifetime of 60 s", actual: lines[index: 0]);
            Assert.AreEqual(expected: ToolJobState.Running, actual: Snapshot(owner: Lead, id: "j2").State,
                message: "a timer is bounded by its own length");
            Advance(seconds: 60d);
            Assert.AreEqual(expected: ToolJobState.Succeeded, actual: Snapshot(owner: Lead, id: "j2").State);
        }

        [Test]
        public async Task AJobThatKeepsMakingProgress_IsNeverEndedByAClock_AnIdleOneEndsAfterTheIdleLimit_OffOnOff()
        {
            Assert.AreEqual(expected: 0d, actual: _registry.Settings.MaxJobLifetimeSeconds, message: "no total cap");
            Assert.AreEqual(expected: 600d, actual: _registry.Settings.MaxJobIdleSeconds);
            LlmTurnInbox inbox = new();
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: inbox, traceId: "t1");
            await StartWork(owner: Lead, kind: "import", label: "the big build", work: new ProgressingWork());
            await StartWork(owner: Lead, kind: "import", label: "the silent one", work: Endless());

            for (int minute = 0; minute < 60; minute++) Advance(seconds: 60d);

            Assert.AreEqual(expected: ToolJobState.Running, actual: Snapshot(owner: Lead, id: "j1").State,
                message: "an hour of steady progress is not cut");
            Assert.AreEqual(expected: ToolJobState.TimedOut, actual: Snapshot(owner: Lead, id: "j2").State);
            StringAssert.Contains(expected: "it made no progress for 600 s", actual: inbox.TakeForDelivery()[index: 0]);

            _registry.Settings.MaxJobIdleSeconds = 0d;
            await StartWork(owner: Lead, kind: "import", label: "silent, idle limit off", work: Endless());
            Advance(seconds: 3600d);
            Assert.AreEqual(expected: ToolJobState.Running, actual: Snapshot(owner: Lead, id: "j3").State);
            _registry.Settings.MaxJobIdleSeconds = 600d;
            Advance(seconds: 1d);
            Assert.AreEqual(expected: ToolJobState.TimedOut, actual: Snapshot(owner: Lead, id: "j3").State,
                message: "on again at runtime: it has been idle past the limit");
        }

        /// <summary>A work that reports a new progress line on every step and never ends by itself.</summary>
        [Test]
        public async Task DisplayOnlyChangesDoNotResetTheIdleCutoff()
        {
            _registry.Settings.MaxJobIdleSeconds = 5d;
            await StartWork(owner: Lead, kind: "import", label: "waiting", work: new DisplayOnlyWork());
            double started = _now;
            for (int frame = 0; frame <= 6; frame++)
            {
                _now = started + frame;
                _registry.Pump();
            }

            Assert.AreEqual(expected: ToolJobState.TimedOut, actual: _registry.List(caller: Lead)[index: 0].State);
        }

        [Test]
        public async Task AsyncWorkThatReportsProgressOutlivesTheIdleWindow()
        {
            TaskCompletionSource<string> done = new();
            Action report = null;
            await StartWork(owner: Lead, kind: "import", label: "transfer", work: ToolJobWorks.FromTask(
                body: (onProgress, token) =>
                {
                    report = onProgress;
                    return done.Task;
                }));

            for (int part = 1; part <= 5; part++)
            {
                _now = part * 500d;
                report();
                _registry.Pump();
                Assert.AreEqual(expected: ToolJobState.Running, actual: _registry.List(caller: Lead)[index: 0].State);
            }

            done.SetResult(result: "transferred");
            _registry.Pump();
            Assert.AreEqual(expected: ToolJobState.Succeeded, actual: _registry.List(caller: Lead)[index: 0].State);
        }

        private sealed class DisplayOnlyWork : IToolJobWork
        {
            public ToolJobStep Step(ToolJobContext context) =>
                ToolJobStep.Running(progress: context.Steps + " frames");

            public string Cancel(string reason) => "";
        }

        private sealed class ProgressingWork : IToolJobWork
        {
            private int _steps;

            public ToolJobStep Step(ToolJobContext context)
            {
                _steps++;
                context.ReportProgress();
                return ToolJobStep.Running(progress: "row " + _steps);
            }

            public string Cancel(string reason)
            {
                return "";
            }
        }

        [Test]
        public async Task JobsList_ShowsAgeAndLastProgress_AndMarksAJobThatMadeNoProgress()
        {
            _registry.Settings.NoProgressSeconds = 20d;
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            await StartWork(owner: Lead, kind: "import", label: "the asset", work: Endless());
            await StartWait(owner: Lead, seconds: 100d, note: "a timer");

            Advance(seconds: 5d);
            string early = await ListJobs(owner: Lead);
            StringAssert.Contains(expected: "j1 import 'the asset' running (age 5.0 s, last progress 5.0 s ago)",
                actual: early);

            for (int step = 0; step < 4; step++) Advance(seconds: 5d);

            string late = await ListJobs(owner: Lead);
            StringAssert.Contains(expected: "j1 import 'the asset' running (age 25.0 s; no progress for 25 s)",
                actual: late);
            StringAssert.Contains(expected: "75 s left; age 25.0 s, last progress 0.0 s ago", actual: late,
                message: "a job that moves is not marked");
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task ChatBridge_RetriesABusyWakeAndDeliversTheNoticeOnce(bool stopBeforeRetry)
        {
            AgentSessionMember owner = ToolJobChatWakeBridge.OwnerOfRole(sessionId: "local-session", roleId: "Agent");
            bool busy = true;
            int attempts = 0;
            List<string> notices = new();
            using ToolJobChatWakeBridge bridge = new(registry: _registry,
                roleOf: member => ToolJobChatWakeBridge.RoleOfSession(owner: member, sessionId: "local-session"),
                startHostTurn: _ =>
                {
                    attempts++;
                    if (busy) return false;
                    LlmTurnInbox inbox = new();
                    using ToolJobTurn wake = _registry.BeginTurn(owner: owner, inbox: inbox, traceId: "wake");
                    notices.AddRange(collection: inbox.TakeForDelivery());
                    return true;
                },
                ownerOfRole: role => ToolJobChatWakeBridge.OwnerOfRole(sessionId: "local-session", roleId: role));
            await StartWait(owner: owner, seconds: 1d, note: "the tower");

            Advance(seconds: 2d);
            Assert.AreEqual(expected: 1, actual: attempts);
            Assert.AreEqual(expected: 1, actual: _registry.PendingNoticeCount(owner: owner));

            if (stopBeforeRetry) bridge.StopForPlayer(roleId: "Agent");
            busy = false;
            Advance(seconds: 1d);
            Advance(seconds: 1d);

            Assert.AreEqual(expected: stopBeforeRetry ? 1 : 2, actual: attempts);
            Assert.AreEqual(expected: stopBeforeRetry ? 0 : 1, actual: notices.Count);
            Assert.AreEqual(expected: stopBeforeRetry ? 1 : 0,
                actual: _registry.PendingNoticeCount(owner: owner));
        }

        [Test]
        public async Task ChatBridge_StopForPlayer_StopsItsOwnSessionOnly_AndNamesTheJobsForTheStoppedLine()
        {
            AgentSessionMember mine = ToolJobChatWakeBridge.OwnerOfRole(sessionId: "local-session", roleId: "Agent");
            AgentSessionMember npc = new(sessionKey: "npc-session/Merchant");
            using ToolJobChatWakeBridge bridge = new(registry: _registry,
                roleOf: owner => ToolJobChatWakeBridge.RoleOfSession(owner: owner, sessionId: "local-session"),
                startHostTurn: _ => true,
                ownerOfRole: role => ToolJobChatWakeBridge.OwnerOfRole(sessionId: "local-session", roleId: role));
            using (_registry.BeginTurn(owner: mine, inbox: new LlmTurnInbox(), traceId: "a"))
            {
                await StartWork(owner: mine, kind: "execute_lua", label: "building the city", work: Endless());
                await StartWait(owner: mine, seconds: 10d, note: "");
            }

            await StartWait(owner: npc, seconds: 10d, note: "stall");

            Assert.AreEqual(expected: "Cancelled 2 background jobs: building the city, a 10 s wait.",
                actual: bridge.StopForPlayer(roleId: "Agent"));
            Assert.AreEqual(expected: ToolJobState.Running, actual: Snapshot(owner: npc, id: "j1").State);
            Assert.AreEqual(expected: "", actual: bridge.StopForPlayer(roleId: "Agent"),
                message: "a second Stop finds nothing to stop");
        }

        [Test]
        public async Task JobsTool_Cancel_SaysWhatTheJobHadDone()
        {
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            await StartWait(owner: Lead, seconds: 10d, note: "check the tower");
            Advance(seconds: 4d);
            using (ToolJobScope.Enter(registry: _registry, owner: Lead, traceId: "t1"))
            {
                string cancelled = await new JobsLlmTool().ExecuteAsync(job: "j1", cancel: true);
                StringAssert.Contains(expected: "\"status\":\"cancelled\"", actual: cancelled);
                StringAssert.Contains(expected: "4 of 10 s had passed", actual: cancelled);
            }
        }

        [Test]
        public async Task Stop_LeavesADetachableJobRunning()
        {
            using CancellationTokenSource stop = new();
            using (_registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1", turnToken: stop.Token))
            using (ToolJobScope.Enter(registry: _registry, owner: Lead, traceId: "t1"))
            {
                Assert.IsTrue(condition: ToolJobScope.TryStartInBackground(kind: "wait", label: "kept",
                    work: ToolJobWorks.Timer(seconds: 5d, note: "kept"), toolResult: out _, refusal: out _,
                    detachable: true));
                stop.Cancel();
            }

            await Task.Yield();
            Assert.IsTrue(condition: _registry.TryGet(caller: Lead, id: "j1", job: out ToolJobSnapshot job,
                refusal: out _));
            Assert.AreEqual(expected: ToolJobState.Running, actual: job.State);
        }

        [Test]
        public async Task TwoWaitsOfTwoSessions_EachSessionGetsOnlyItsOwn()
        {
            LlmTurnInbox first = new();
            LlmTurnInbox second = new();
            using IDisposable a = _registry.BeginTurn(owner: Lead, inbox: first, traceId: "a");
            using IDisposable b = _registry.BeginTurn(owner: OtherSession, inbox: second, traceId: "b");
            await StartWait(owner: Lead, seconds: 2d, note: "first");
            await StartWait(owner: OtherSession, seconds: 1d, note: "second");

            Advance(seconds: 3d);

            IReadOnlyList<string> firstLines = first.TakeForDelivery();
            IReadOnlyList<string> secondLines = second.TakeForDelivery();
            Assert.AreEqual(expected: 1, actual: firstLines.Count);
            Assert.AreEqual(expected: 1, actual: secondLines.Count);
            StringAssert.Contains(expected: "first", actual: firstLines[index: 0]);
            StringAssert.Contains(expected: "second", actual: secondLines[index: 0]);
            StringAssert.Contains(expected: "job j1 ", actual: firstLines[index: 0]);
            StringAssert.Contains(expected: "job j1 ", actual: secondLines[index: 0],
                message: "ids count per session");
            Assert.IsFalse(condition: _registry.TryGet(caller: OtherSession, id: "j2", job: out _, refusal: out _));
        }

        [Test]
        public async Task LeadAndTwoSubAgents_FinishingInAMixedOrder_EachOwnerGetsExactlyItsOwnOnce()
        {
            AgentSessionMember x = Lead.Child(name: "X");
            AgentSessionMember y = Lead.Child(name: "Y");
            LlmTurnInbox leadInbox = new();
            LlmTurnInbox xInbox = new();
            LlmTurnInbox yInbox = new();
            using IDisposable leadTurn = _registry.BeginTurn(owner: Lead, inbox: leadInbox, traceId: "lead");
            using IDisposable xTurn = _registry.BeginTurn(owner: x, inbox: xInbox, traceId: "x");
            using IDisposable yTurn = _registry.BeginTurn(owner: y, inbox: yInbox, traceId: "y");
            await StartWait(owner: Lead, seconds: 3d, note: "A of the lead");
            await StartWait(owner: x, seconds: 1d, note: "B of X");
            await StartWait(owner: y, seconds: 2d, note: "C of Y");

            Advance(seconds: 1d);
            Advance(seconds: 1d);
            Advance(seconds: 1d);
            Advance(seconds: 1d);

            AssertOnly(inbox: leadInbox, expectedJob: "j1", expectedNote: "A of the lead");
            AssertOnly(inbox: xInbox, expectedJob: "j2", expectedNote: "B of X");
            AssertOnly(inbox: yInbox, expectedJob: "j3", expectedNote: "C of Y");
        }

        [Test]
        public async Task ASubAgentThatIsNotRunning_KeepsItsResult_ItsParentIsToldOnce_AndItGetsItOnItsNextTurn()
        {
            AgentSessionMember x = Lead.Child(name: "X");
            LlmTurnInbox leadInbox = new();
            using IDisposable leadTurn = _registry.BeginTurn(owner: Lead, inbox: leadInbox, traceId: "lead");
            LlmTurnInbox xInbox = new();
            IDisposable xTurn = _registry.BeginTurn(owner: x, inbox: xInbox, traceId: "x");
            await StartWait(owner: x, seconds: 2d, note: "the bridge");
            xInbox.Close();
            xTurn.Dispose();

            Advance(seconds: 2d);
            Advance(seconds: 1d);

            Assert.AreEqual(expected: 1, actual: _registry.PendingNoticeCount(owner: x));
            IReadOnlyList<string> told = leadInbox.TakeForDelivery();
            Assert.AreEqual(expected: 1, actual: told.Count);
            StringAssert.Contains(expected: "of sub-agent 'X'", actual: told[index: 0]);
            StringAssert.DoesNotContain(expected: "the bridge", actual: told[index: 0],
                message: "the parent learns that a result waits, not the result");

            LlmTurnInbox continued = new();
            using (_registry.BeginTurn(owner: x, inbox: continued, traceId: "x.2"))
            {
                IReadOnlyList<string> lines = continued.TakeForDelivery();
                Assert.AreEqual(expected: 1, actual: lines.Count);
                StringAssert.Contains(expected: "the bridge", actual: lines[index: 0]);
            }

            using (_registry.BeginTurn(owner: x, inbox: new LlmTurnInbox(), traceId: "x.3"))
            {
                Assert.AreEqual(expected: 0, actual: _registry.PendingNoticeCount(owner: x), message: "exactly once");
            }
        }

        [Test]
        public async Task ANestedSubAgentsJob_ReachesItself_ItsParentIsTold_TheLeadHearsNothing()
        {
            AgentSessionMember a = Lead.Child(name: "A");
            AgentSessionMember a1 = a.Child(name: "A1");
            CollectionAssert.AreEqual(expected: new[] { "A", "A1" }, actual: a1.MemberPath);
            Assert.AreEqual(expected: a, actual: a1.Parent);
            List<AgentSessionMember> wakes = new();
            _registry.WakeRequested += wakes.Add;
            LlmTurnInbox leadInbox = new();
            LlmTurnInbox aInbox = new();
            using IDisposable leadTurn = _registry.BeginTurn(owner: Lead, inbox: leadInbox, traceId: "lead");
            using IDisposable aTurn = _registry.BeginTurn(owner: a, inbox: aInbox, traceId: "a");
            IDisposable a1Turn = _registry.BeginTurn(owner: a1, inbox: new LlmTurnInbox(), traceId: "a1");
            await StartWait(owner: a1, seconds: 1d, note: "the inner result");
            a1Turn.Dispose();

            Advance(seconds: 2d);

            Assert.AreEqual(expected: 1, actual: _registry.PendingNoticeCount(owner: a1));
            IReadOnlyList<string> aLines = aInbox.TakeForDelivery();
            Assert.AreEqual(expected: 1, actual: aLines.Count);
            StringAssert.Contains(expected: "of sub-agent 'A1'", actual: aLines[index: 0]);
            Assert.AreEqual(expected: 0, actual: leadInbox.PendingCount, message: "never the lead");
            CollectionAssert.IsEmpty(collection: wakes, message: "nothing wakes the lead for a nested member");
        }

        [Test]
        public async Task OnlyTheOwnerReadsOrCancels_AnotherAgentIsRefusedWithAReason()
        {
            AgentSessionMember x = Lead.Child(name: "X");
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            await StartWait(owner: Lead, seconds: 5d, note: "mine");

            Assert.IsFalse(condition: _registry.TryGet(caller: x, id: "j1", job: out _, refusal: out string refusal));
            StringAssert.Contains(expected: "belongs to the lead agent", actual: refusal);
            Assert.IsFalse(condition: _registry.Cancel(caller: x, id: "j1", refusal: out refusal));
            StringAssert.Contains(expected: "only the agent that started a job", actual: refusal);
            Assert.IsFalse(condition: _registry.TryGet(caller: OtherSession, id: "j1", job: out _, refusal: out refusal));
            StringAssert.Contains(expected: "no job j1 in this conversation", actual: refusal);
            Assert.IsTrue(condition: _registry.Cancel(caller: Lead, id: "j1", refusal: out _));
        }

        [Test]
        public async Task JobsTool_WaitReturnsEarlyAtTheEnd_WithTheResult_AndNoNoticeRepeatsIt()
        {
            LlmTurnInbox inbox = new();
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: inbox, traceId: "t1");
            await StartWait(owner: Lead, seconds: 4d, note: "the tower");
            JobsLlmTool jobs = new(asyncMarshaler: new PumpingMarshaler(test: this, secondsPerStep: 1d));

            string waited;
            using (ToolJobScope.Enter(registry: _registry, owner: Lead, traceId: "t1"))
            {
                waited = await jobs.ExecuteAsync(job: "j1", wait_seconds: 20);
            }

            StringAssert.Contains(expected: "\"status\":\"ok\"", actual: waited);
            StringAssert.Contains(expected: "the tower", actual: waited);
            Assert.Less(arg1: _now, arg2: 110d, message: "the wait answered at the end, not after 20 s");
            Assert.AreEqual(expected: 0, actual: inbox.PendingCount, message: "the waiter already reported it");
        }

        [Test]
        public async Task JobsTool_CancelAndList_ReachOnlyTheCallersJobs()
        {
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            await StartWait(owner: Lead, seconds: 5d, note: "first");
            await StartWait(owner: OtherSession, seconds: 5d, note: "theirs");
            JobsLlmTool jobs = new();
            using (ToolJobScope.Enter(registry: _registry, owner: Lead, traceId: "t1"))
            {
                string list = await jobs.ExecuteAsync();
                StringAssert.Contains(expected: "first", actual: list);
                StringAssert.DoesNotContain(expected: "theirs", actual: list);
                StringAssert.Contains(expected: "cancelled", actual: await jobs.ExecuteAsync(job: "j1", cancel: true));
                StringAssert.Contains(expected: "over already", actual: await jobs.ExecuteAsync(job: "j1", cancel: true));
            }
        }

        [Test]
        public async Task Settings_OffOnOff_AtRuntime()
        {
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            _registry.Settings.Enabled = false;
            StringAssert.Contains(expected: "switched off", actual: await StartWait(owner: Lead, seconds: 5d, note: "a"));

            _registry.Settings.Enabled = true;
            StringAssert.Contains(expected: "\"status\":\"running\"",
                actual: await StartWait(owner: Lead, seconds: 5d, note: "b"));

            _registry.Settings.Enabled = false;
            Advance(seconds: 6d);
            Assert.IsTrue(condition: _registry.TryGet(caller: Lead, id: "j1", job: out ToolJobSnapshot job,
                refusal: out _));
            Assert.AreEqual(expected: ToolJobState.Succeeded, actual: job.State,
                message: "switching off refuses new jobs; a running one ends");
            StringAssert.Contains(expected: "switched off", actual: await StartWait(owner: Lead, seconds: 5d, note: "c"));
        }

        [Test]
        public async Task PerAgentLimit_RefusesWithWhatToDo()
        {
            _registry.Settings.MaxRunningJobsPerOwner = 1;
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            await StartWait(owner: Lead, seconds: 5d, note: "one");
            StringAssert.Contains(expected: "cancel one", actual: await StartWait(owner: Lead, seconds: 5d, note: "two"));
        }

        [Test]
        public async Task AJobItsFirstStepEnds_AnswersItsCallWithTheResult_AndSendsNoNotice()
        {
            LlmTurnInbox inbox = new();
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: inbox, traceId: "t1");
            string result;
            using (ToolJobScope.Enter(registry: _registry, owner: Lead, traceId: "t1"))
            {
                Assert.IsTrue(condition: ToolJobScope.TryStartInBackground(kind: "quick", label: "",
                    work: ToolJobWorks.FromTask(body: _ => Task.FromResult(result: "done")), toolResult: out result,
                    refusal: out _));
            }

            await Task.Yield();
            StringAssert.Contains(expected: "\"status\":\"ok\"", actual: result);
            StringAssert.Contains(expected: "done", actual: result);
            Advance(seconds: 1d);
            Assert.AreEqual(expected: 0, actual: inbox.PendingCount);
        }

        [Test]
        public async Task AJobStartedInsideAJournaledCall_ReportsItsWorldChangeToThatCall()
        {
            RecordingJournal journal = new();
            ToolCallJournalCall call = new(traceId: "t1", callId: "c1", toolName: "wait",
                canonicalArguments: "{}", isMutating: true);
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            using (ToolCallJournalScope.Enter(journal: journal))
            using (ToolCallJournalScope.EnterCall(call: call))
            {
                await StartWait(owner: Lead, seconds: 2d, note: "journaled");
            }

            Advance(seconds: 3d);
            CollectionAssert.AreEqual(expected: new[] { "started tool-job:j1", "finished tool-job:j1 True" },
                actual: journal.Events);
        }

        [Test]
        public async Task Dispose_InterruptsRunningJobs_AndRefusesNewOnes()
        {
            using IDisposable turn = _registry.BeginTurn(owner: Lead, inbox: new LlmTurnInbox(), traceId: "t1");
            await StartWait(owner: Lead, seconds: 5d, note: "a");
            _registry.Dispose();
            Assert.IsTrue(condition: _registry.TryGet(caller: Lead, id: "j1", job: out ToolJobSnapshot job,
                refusal: out _));
            Assert.AreEqual(expected: ToolJobState.Interrupted, actual: job.State);
            StringAssert.Contains(expected: "closed", actual: await StartWait(owner: Lead, seconds: 1d, note: "b"));
        }

        [Test]
        public async Task ChatWakeBridge_StartsOneHostTurnForTheIdleLeadOfItsOwnSessionOnly()
        {
            AgentSessionMember mine = new(sessionKey: "local-session/Agent");
            AgentSessionMember npc = new(sessionKey: "npc-session/Merchant");
            List<ChatOverlayHostTurnRequest> started = new();
            using ToolJobChatWakeBridge bridge = new(registry: _registry,
                roleOf: owner => ToolJobChatWakeBridge.RoleOfSession(owner: owner, sessionId: "local-session"),
                startHostTurn: request =>
                {
                    started.Add(item: request);
                    return true;
                });
            IDisposable first = _registry.BeginTurn(owner: mine, inbox: new LlmTurnInbox(), traceId: "a");
            await StartWait(owner: mine, seconds: 2d, note: "tower");
            first.Dispose();
            IDisposable second = _registry.BeginTurn(owner: npc, inbox: new LlmTurnInbox(), traceId: "b");
            await StartWait(owner: npc, seconds: 2d, note: "stall");
            second.Dispose();

            Advance(seconds: 3d);

            Assert.AreEqual(expected: 1, actual: started.Count, message: "only this chat's own session is woken");
            Assert.AreEqual(expected: "Agent", actual: started[index: 0].RoleId);
            Assert.AreEqual(expected: 1, actual: _registry.PendingNoticeCount(owner: npc),
                message: "another session's notice waits for its own next turn");
        }

        private async Task<string> StartWait(AgentSessionMember owner, double seconds, string note)
        {
            using (ToolJobScope.Enter(registry: _registry, owner: owner, traceId: "t"))
            {
                return await new WaitLlmTool().ExecuteAsync(seconds: seconds, reason: note, background: true);
            }
        }

        private async Task<string> StartWork(AgentSessionMember owner, string kind, string label, IToolJobWork work,
            bool detachable = false)
        {
            await Task.Yield();
            using (ToolJobScope.Enter(registry: _registry, owner: owner, traceId: "t"))
            {
                Assert.IsTrue(condition: ToolJobScope.TryStartInBackground(kind: kind, label: label, work: work,
                    toolResult: out string result, refusal: out string refusal, detachable: detachable), message: refusal);
                return result;
            }
        }

        private static IToolJobWork Endless()
        {
            return ToolJobWorks.FromTask(body: _ => new TaskCompletionSource<string>().Task);
        }

        private ToolJobSnapshot Snapshot(AgentSessionMember owner, string id)
        {
            Assert.IsTrue(condition: _registry.TryGet(caller: owner, id: id, job: out ToolJobSnapshot job,
                refusal: out string refusal), message: refusal);
            return job;
        }

        private async Task<string> ListJobs(AgentSessionMember owner)
        {
            using (ToolJobScope.Enter(registry: _registry, owner: owner, traceId: "t"))
            {
                return await new JobsLlmTool().ExecuteAsync();
            }
        }

        private void Advance(double seconds)
        {
            _now += seconds;
            _registry.Pump();
        }

        private static void AssertOnly(LlmTurnInbox inbox, string expectedJob, string expectedNote)
        {
            IReadOnlyList<string> lines = inbox.TakeForDelivery();
            Assert.AreEqual(expected: 1, actual: lines.Count, message: string.Join(separator: " | ", values: lines));
            StringAssert.StartsWith(expected: "[background job " + expectedJob + " finished: ok]",
                actual: lines[index: 0]);
            StringAssert.Contains(expected: expectedNote, actual: lines[index: 0]);
        }

        private sealed class PumpingMarshaler : ILlmAsyncMarshaler
        {
            private readonly ToolJobRegistryEditModeTests _test;
            private readonly double _secondsPerStep;

            public PumpingMarshaler(ToolJobRegistryEditModeTests test, double secondsPerStep)
            {
                _test = test;
                _secondsPerStep = secondsPerStep;
            }

            public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
            {
                return factory();
            }

            public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
            {
                _test.Advance(seconds: _secondsPerStep);
                return Task.CompletedTask;
            }
        }

        private sealed class RecordingJournal : IToolCallJournal
        {
            public List<string> Events { get; } = new();

            public bool TryReplay(ToolCallJournalCall call, out string resultText)
            {
                resultText = "";
                return false;
            }

            public void CallStarted(ToolCallJournalCall call)
            {
            }

            public void CallFinished(ToolCallJournalCall call, string resultText, bool succeeded)
            {
            }

            public void CallInterrupted(ToolCallJournalCall call, string reason)
            {
            }

            public void SideEffectStarted(ToolCallJournalCall call, string source)
            {
                Events.Add(item: "started " + source);
            }

            public void SideEffectFinished(ToolCallJournalCall call, string source, bool completed)
            {
                Events.Add(item: "finished " + source + " " + completed);
            }
        }
    }
}
