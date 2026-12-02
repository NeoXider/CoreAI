using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace CoreAI.Ai
{
    /// <summary>Where a background tool job is.</summary>
    public enum ToolJobState
    {
        /// <summary>The work goes on; the registry steps it once per pump.</summary>
        Running,

        /// <summary>The work ended with a result.</summary>
        Succeeded,

        /// <summary>The work ended with an error.</summary>
        Failed,

        /// <summary>Its owner cancelled it, or the player stopped the agent, or the turn that started it failed.</summary>
        Cancelled,

        /// <summary>It never ended: its registry went away (the world or the app closed) while it ran.</summary>
        Interrupted,

        /// <summary>
        /// It made no progress for <see cref="ToolJobSettings.MaxJobIdleSeconds"/>, or ran past the optional
        /// <see cref="ToolJobSettings.MaxJobLifetimeSeconds"/>, and was ended with the cleanup of a cancel.
        /// </summary>
        TimedOut
    }

    /// <summary>What Stop does to the background jobs of the agent the player stopped (<see cref="ToolJobSettings.StopPolicy"/>).</summary>
    public enum ToolJobStopPolicy
    {
        /// <summary>
        /// The default: Stop cancels the agent's running jobs (a detachable one survives), each with its cleanup, and its
        /// owner gets one record of it with its next turn. After Stop nothing continues by itself.
        /// </summary>
        CancelJobsOnStop,

        /// <summary>
        /// As in Claude Code: the jobs keep running after Stop, stay listed and readable, and their completions wait for
        /// the owner's next turn instead of waking it.
        /// </summary>
        KeepJobsOnStop
    }

    /// <summary>What one step of a job's work reports.</summary>
    public readonly struct ToolJobStep
    {
        private ToolJobStep(ToolJobState state, string text, double fraction)
        {
            State = state;
            Text = text ?? "";
            Fraction = fraction;
        }

        /// <summary><see cref="ToolJobState.Running"/>, <see cref="ToolJobState.Succeeded"/> or <see cref="ToolJobState.Failed"/>.</summary>
        public ToolJobState State { get; }

        /// <summary>The progress line while running, the result or the error once over.</summary>
        public string Text { get; }

        /// <summary>Done share from 0 to 1, or -1 when the work cannot tell.</summary>
        public double Fraction { get; }

        /// <summary>The work goes on; <paramref name="progress"/> is a short honest line such as <c>12 frames, 3,400 parts</c>.</summary>
        public static ToolJobStep Running(string progress = "", double fraction = -1d)
        {
            return new ToolJobStep(state: ToolJobState.Running, text: progress, fraction: fraction);
        }

        /// <summary>The work ended; <paramref name="result"/> is what the owner is told (bounded by the registry).</summary>
        public static ToolJobStep Succeeded(string result)
        {
            return new ToolJobStep(state: ToolJobState.Succeeded, text: result, fraction: 1d);
        }

        /// <summary>The work ended with <paramref name="error"/>.</summary>
        public static ToolJobStep Failed(string error)
        {
            return new ToolJobStep(state: ToolJobState.Failed, text: error, fraction: -1d);
        }
    }

    /// <summary>
    /// The work behind one background tool job. The registry calls <see cref="Step"/> once per pump (once per frame in
    /// a player) on the pumping thread, never re-entrantly; a step does a bounded share of the work and returns. No
    /// threads and no timers are needed, so a work runs in a WebGL player as it runs anywhere else.
    /// </summary>
    public interface IToolJobWork
    {
        /// <summary>Does the next share of the work.</summary>
        ToolJobStep Step(ToolJobContext context);

        /// <summary>
        /// Stops the work for good and undoes what it promises to undo (an execute_lua job removes what it built).
        /// Called at most once, never during <see cref="Step"/>, and never after the work reported its end.
        /// </summary>
        /// <returns>
        /// What the work had done and what this cancel undid, one or two short sentences for its owner's record
        /// (<c>it had run 12 frames and created 340 new instances; those were removed</c>); empty when there is nothing to
        /// say.
        /// </returns>
        string Cancel(string reason);
    }

    /// <summary>
    /// A work that ends by itself within a time it knows (a timer): <see cref="ToolJobSettings.MaxJobLifetimeSeconds"/>
    /// does not cut it.
    /// </summary>
    public interface ISelfLimitedToolJobWork : IToolJobWork
    {
    }

    /// <summary>What a step of a job knows; one instance per job, refreshed before every step.</summary>
    public sealed class ToolJobContext
    {
        private readonly List<string> _output;
        private readonly int _maxLines;
        private readonly Func<double> _clock;
        private long _lastProgressAt;
        private long _progressVersion;

        internal ToolJobContext(List<string> output, int maxLines, double startedAtSeconds, Func<double> clock)
        {
            _output = output;
            _maxLines = maxLines;
            StartedAtSeconds = startedAtSeconds;
            _clock = clock;
            _lastProgressAt = BitConverter.DoubleToInt64Bits(value: startedAtSeconds);
        }

        internal long ProgressVersion => Interlocked.Read(location: ref _progressVersion);

        internal double LastProgressAt => BitConverter.Int64BitsToDouble(value: Interlocked.Read(location: ref _lastProgressAt));

        /// <summary>Rearms the idle deadline after useful work. Safe to call from asynchronous work.</summary>
        public void ReportProgress()
        {
            long now = BitConverter.DoubleToInt64Bits(value: _clock());
            Interlocked.Exchange(location1: ref _lastProgressAt, value: now);
            Interlocked.Increment(location: ref _progressVersion);
        }

        /// <summary>The registry clock now, in seconds.</summary>
        public double NowSeconds { get; internal set; }

        /// <summary>The registry clock when the job started.</summary>
        public double StartedAtSeconds { get; }

        /// <summary>Seconds since the job started.</summary>
        public double ElapsedSeconds => NowSeconds - StartedAtSeconds;

        /// <summary>Steps run so far, this one included.</summary>
        public int Steps { get; internal set; }

        /// <summary>Lines of output dropped past the registry's limit.</summary>
        internal int DroppedLines { get; private set; }

        /// <summary>Adds a line the owner can read with the jobs tool (bounded; the oldest lines go first).</summary>
        public void AppendOutput(string line)
        {
            if (line == null) return;

            _output.Add(item: line);
            if (_output.Count <= _maxLines) return;

            _output.RemoveAt(index: 0);
            DroppedLines++;
        }
    }

    /// <summary>Ready-made works.</summary>
    public static class ToolJobWorks
    {
        /// <summary>
        /// A wait of <paramref name="seconds"/> on the registry clock whose result is the owner's own
        /// <paramref name="note"/>: a background <c>wait</c> is a timer, a reminder an agent sets itself.
        /// </summary>
        public static IToolJobWork Timer(double seconds, string note)
        {
            return new TimerWork(seconds: seconds, note: note);
        }

        /// <summary>
        /// A work over an asynchronous body: the step only looks whether its task finished. The task must complete
        /// through the host's own scheduling (a frame-driven marshaler on WebGL), as any tool body does; a cancel
        /// cancels the token the body got.
        /// </summary>
        public static IToolJobWork FromTask(Func<CancellationToken, Task<string>> body)
        {
            if (body == null) throw new ArgumentNullException(paramName: nameof(body));
            return FromTask(body: (reportProgress, token) => body(arg: token));
        }

        /// <summary>Runs async work that invokes the supplied callback after each meaningful unit of progress.</summary>
        public static IToolJobWork FromTask(Func<Action, CancellationToken, Task<string>> body)
        {
            return new TaskWork(body: body ?? throw new ArgumentNullException(paramName: nameof(body)));
        }

        private sealed class TimerWork : ISelfLimitedToolJobWork
        {
            private readonly double _seconds;
            private readonly string _note;
            private double _elapsed;

            public TimerWork(double seconds, string note)
            {
                _seconds = double.IsNaN(d: seconds) || seconds < 0d ? 0d : seconds;
                _note = (note ?? "").Trim();
            }

            public ToolJobStep Step(ToolJobContext context)
            {
                _elapsed = context.ElapsedSeconds;
                double left = _seconds - context.ElapsedSeconds;
                if (left > 0d)
                    return ToolJobStep.Running(
                        progress: left.ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + " s left",
                        fraction: _seconds <= 0d ? 1d : Math.Min(val1: 1d, val2: context.ElapsedSeconds / _seconds));

                return ToolJobStep.Succeeded(result: "the wait of " +
                                                     _seconds.ToString(format: "0.###",
                                                         provider: CultureInfo.InvariantCulture) +
                                                     " s is over" + (_note.Length > 0 ? ": " + _note : ""));
            }

            public string Cancel(string reason)
            {
                return _elapsed.ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + " of " +
                       _seconds.ToString(format: "0.###", provider: CultureInfo.InvariantCulture) + " s had passed.";
            }
        }

        private sealed class TaskWork : IToolJobWork
        {
            private readonly Func<Action, CancellationToken, Task<string>> _body;
            private readonly CancellationTokenSource _cancel = new();
            private Task<string> _task;

            public TaskWork(Func<Action, CancellationToken, Task<string>> body)
            {
                _body = body;
            }

            public ToolJobStep Step(ToolJobContext context)
            {
                if (_task == null)
                    try
                    {
                        _task = _body(arg1: context.ReportProgress, arg2: _cancel.Token) ?? Task.FromResult(result: "");
                    }
                    catch (Exception ex)
                    {
                        return ToolJobStep.Failed(error: ex.Message);
                    }

                if (!_task.IsCompleted) return ToolJobStep.Running();

                if (_task.IsCanceled) return ToolJobStep.Failed(error: "the job's body was cancelled");

                if (_task.IsFaulted)
                    return ToolJobStep.Failed(error: _task.Exception?.GetBaseException().Message ?? "failed");

                return ToolJobStep.Succeeded(result: _task.Result);
            }

            public string Cancel(string reason)
            {
                try
                {
                    _cancel.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                return "";
            }
        }
    }

    /// <summary>
    /// Limits and switches of background tool jobs; one live instance per registry, read at every start, pump and
    /// delivery, so a change applies at once.
    /// </summary>
    public sealed class ToolJobSettings
    {
        private int _maxRunningJobsPerOwner = 4;
        private int _maxRunningJobs = 16;
        private int _maxWaitSeconds = 30;
        private int _maxConsecutiveWakes = 3;
        private int _maxNoticeChars = 600;
        private int _maxOutputLines = 200;
        private int _maxFinishedJobsKept = 64;
        private double _maxJobLifetimeSeconds;
        private double _maxJobIdleSeconds = 600d;
        private double _noProgressSeconds = 30d;

        /// <summary>False refuses new jobs (running ones go on); true by default.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// What Stop (and a turn that failed) does to the agent's running jobs: <see cref="ToolJobStopPolicy.CancelJobsOnStop"/>
        /// by default, or <see cref="ToolJobStopPolicy.KeepJobsOnStop"/>. Either way nothing wakes the agent until the
        /// player's next message.
        /// </summary>
        public ToolJobStopPolicy StopPolicy { get; set; } = ToolJobStopPolicy.CancelJobsOnStop;

        /// <summary>
        /// An optional cap on the seconds a job may run in all before it ends as timed out, with the cleanup of a
        /// cancel, and its owner is told. Default 0, none. WHY off by default: a clock would end a healthy long job;
        /// a job that stops making progress is ended by <see cref="MaxJobIdleSeconds"/>. A timer is bounded by its
        /// own length and is not cut. Read at every pump.
        /// </summary>
        public double MaxJobLifetimeSeconds
        {
            get => _maxJobLifetimeSeconds;
            set => _maxJobLifetimeSeconds = double.IsNaN(d: value) ? 0d : value;
        }

        /// <summary>
        /// Seconds a running job may go without progress (a new progress line or fraction, an output line) before it
        /// ends as timed out, with the cleanup of a cancel, and its owner is told. Default 600; 0 or less switches it
        /// off. A job that keeps making progress is never ended by it. A timer is bounded by its own length and is not
        /// cut. Read at every pump.
        /// </summary>
        public double MaxJobIdleSeconds
        {
            get => _maxJobIdleSeconds;
            set => _maxJobIdleSeconds = double.IsNaN(d: value) ? 0d : value;
        }

        /// <summary>
        /// Seconds without progress (a new progress line, share or output line) after which the jobs list marks a
        /// running job <c>no progress for N s</c>, so its agent can see a hang. Default 30.
        /// </summary>
        public double NoProgressSeconds
        {
            get => _noProgressSeconds;
            set => _noProgressSeconds = double.IsNaN(d: value) ? 30d : Math.Max(val1: 1d, val2: value);
        }

        /// <summary>Running jobs one agent may hold; more are refused, not queued. Default 4.</summary>
        public int MaxRunningJobsPerOwner
        {
            get => _maxRunningJobsPerOwner;
            set => _maxRunningJobsPerOwner = Math.Max(val1: 1, val2: value);
        }

        /// <summary>Running jobs in the registry as a whole. Default 16.</summary>
        public int MaxRunningJobs
        {
            get => _maxRunningJobs;
            set => _maxRunningJobs = Math.Max(val1: 1, val2: value);
        }

        /// <summary>The longest <c>wait_seconds</c> of the jobs tool. Default 30.</summary>
        public int MaxWaitSeconds
        {
            get => _maxWaitSeconds;
            set => _maxWaitSeconds = Math.Max(val1: 1, val2: value);
        }

        /// <summary>
        /// Turns a job's completion may start for an idle lead in a row; a turn the player starts resets the count.
        /// Default 3.
        /// </summary>
        public int MaxConsecutiveWakes
        {
            get => _maxConsecutiveWakes;
            set => _maxConsecutiveWakes = Math.Max(val1: 0, val2: value);
        }

        /// <summary>Characters of a result a completion notice carries; the rest is read with the jobs tool. Default 600.</summary>
        public int MaxNoticeChars
        {
            get => _maxNoticeChars;
            set => _maxNoticeChars = Math.Max(val1: 80, val2: value);
        }

        /// <summary>Output lines a job keeps for reading. Default 200.</summary>
        public int MaxOutputLines
        {
            get => _maxOutputLines;
            set => _maxOutputLines = Math.Max(val1: 1, val2: value);
        }

        /// <summary>Finished jobs kept readable; the oldest go first. Default 64.</summary>
        public int MaxFinishedJobsKept
        {
            get => _maxFinishedJobsKept;
            set => _maxFinishedJobsKept = Math.Max(val1: 1, val2: value);
        }
    }

    /// <summary>A read-only view of one job.</summary>
    public sealed class ToolJobSnapshot
    {
        internal ToolJobSnapshot(string id, AgentSessionMember owner, string kind, string label, ToolJobState state,
            string progress, double fraction, string result, string error, double elapsedSeconds, int steps,
            bool detachable, int outputLines, string undo, double secondsSinceProgress, bool noProgress, long progressVersion)
        {
            Id = id;
            Owner = owner;
            Kind = kind;
            Label = label;
            State = state;
            Progress = progress;
            Fraction = fraction;
            Result = result;
            Error = error;
            ElapsedSeconds = elapsedSeconds;
            Steps = steps;
            Detachable = detachable;
            OutputLines = outputLines;
            Undo = undo;
            SecondsSinceProgress = secondsSinceProgress;
            NoProgress = noProgress;
            ProgressVersion = progressVersion;
        }

        /// <summary>Short id, unique in its session: <c>j1</c>, <c>j2</c>, ...</summary>
        public string Id { get; }

        /// <summary>The agent that started it.</summary>
        public AgentSessionMember Owner { get; }

        /// <summary>The tool kind, for example <c>wait</c> or <c>execute_lua</c>.</summary>
        public string Kind { get; }

        /// <summary>A short label the starting tool gave it.</summary>
        public string Label { get; }

        public ToolJobState State { get; }

        /// <summary>The latest progress line.</summary>
        public string Progress { get; }

        /// <summary>Done share from 0 to 1, or -1 when unknown.</summary>
        public double Fraction { get; }

        /// <summary>The result once succeeded; empty otherwise.</summary>
        public string Result { get; }

        /// <summary>The error once failed, cancelled or interrupted; empty otherwise.</summary>
        public string Error { get; }

        /// <summary>Seconds it ran (until now while running).</summary>
        public double ElapsedSeconds { get; }

        /// <summary>Steps (frames) it ran.</summary>
        public int Steps { get; }

        /// <summary>True when stopping the turn that started it does not cancel it.</summary>
        public bool Detachable { get; }

        /// <summary>Lines of output kept for reading.</summary>
        public int OutputLines { get; }

        /// <summary>What its work said it had done and undid when it was cancelled or timed out; empty otherwise.</summary>
        public string Undo { get; }

        /// <summary>Seconds since its last progress (a new progress line, share or output line); 0 once over.</summary>
        public double SecondsSinceProgress { get; }

        /// <summary>True while it runs and made no progress for <see cref="ToolJobSettings.NoProgressSeconds"/>.</summary>
        public bool NoProgress { get; }

        internal long ProgressVersion { get; }

        /// <summary>True once it ended, whichever way.</summary>
        public bool IsOver => State != ToolJobState.Running;

        /// <summary>A name for the player: its label, or its kind when it has none.</summary>
        public string Title => Label.Length > 0 ? Label : Kind;

        /// <summary>The error with what the work undid, for a job that did not succeed; empty otherwise.</summary>
        public string Outcome => State == ToolJobState.Succeeded || State == ToolJobState.Running
            ? ""
            : Undo.Length > 0
                ? Error + (Error.Length > 0 ? ". " : "") + Undo
                : Error;

        /// <summary>The status word of the notice envelope: running, ok, failed, cancelled, interrupted or timed out.</summary>
        public string StatusWord => State switch
        {
            ToolJobState.Running => "running",
            ToolJobState.Succeeded => "ok",
            ToolJobState.Failed => "failed",
            ToolJobState.Cancelled => "cancelled",
            ToolJobState.TimedOut => "timed out",
            _ => "interrupted"
        };

        /// <summary>
        /// One line for the agent's own list, with its age and its last progress, so a hang shows:
        /// <c>j3 execute_lua running 42% (12 frames, 340 new instances; age 31.2 s, last progress 0.1 s ago)</c>, or
        /// <c>j4 import running (age 95.0 s; no progress for 62 s)</c>.
        /// </summary>
        public string DescribeForAgent()
        {
            StringBuilder line = new();
            line.Append(value: Id).Append(value: ' ').Append(value: Kind);
            if (Label.Length > 0) line.Append(value: " '").Append(value: Label).Append(value: '\'');
            line.Append(value: ' ').Append(value: StatusWord);
            if (!IsOver && Fraction >= 0d)
                line.Append(value: ' ').Append(value: Math.Round(a: Fraction * 100d)
                    .ToString(format: "0", provider: CultureInfo.InvariantCulture)).Append(value: '%');

            line.Append(value: " (");
            // WHY only while running: a finished job's last progress line ("7 s left") would read as its state.
            if (!IsOver && Progress.Length > 0) line.Append(value: Progress).Append(value: "; ");
            if (IsOver)
                line.Append(value: "ran ").Append(value: Seconds(value: ElapsedSeconds));
            else
                line.Append(value: "age ").Append(value: Seconds(value: ElapsedSeconds))
                    .Append(value: NoProgress ? "; no progress for " : ", last progress ")
                    .Append(value: NoProgress
                        ? Math.Floor(d: SecondsSinceProgress).ToString(format: "0",
                            provider: CultureInfo.InvariantCulture) + " s"
                        : Seconds(value: SecondsSinceProgress) + " ago");

            return line.Append(value: ')').ToString();
        }

        private static string Seconds(double value)
        {
            return value.ToString(format: "0.0", provider: CultureInfo.InvariantCulture) + " s";
        }

        /// <summary>One line for a status bar: <c>j3 execute_lua 42% (12 frames, 3.1 s)</c>.</summary>
        public string Describe()
        {
            StringBuilder line = new();
            line.Append(value: Id).Append(value: ' ').Append(value: Kind);
            if (Label.Length > 0) line.Append(value: " '").Append(value: Label).Append(value: '\'');
            if (State != ToolJobState.Running)
                line.Append(value: ' ').Append(value: StatusWord);
            else if (Fraction >= 0d)
                line.Append(value: ' ').Append(value: Math.Round(a: Fraction * 100d)
                    .ToString(format: "0", provider: CultureInfo.InvariantCulture)).Append(value: '%');

            line.Append(value: " (");
            if (Progress.Length > 0) line.Append(value: Progress).Append(value: ", ");
            line.Append(value: ElapsedSeconds.ToString(format: "0.0", provider: CultureInfo.InvariantCulture))
                .Append(value: " s)");
            return line.ToString();
        }
    }

    /// <summary>A start the registry refused (switched off, a limit reached); the message says why and what to do.</summary>
    public sealed class ToolJobRefusedException : InvalidOperationException
    {
        public ToolJobRefusedException(string message) : base(message: message)
        {
        }
    }

    /// <summary>What a stop did to a session's background jobs (<see cref="ToolJobRegistry.StopSession"/>).</summary>
    public sealed class ToolJobStopReport
    {
        /// <summary>A report of a stop that touched no job.</summary>
        public static readonly ToolJobStopReport None =
            new(cancelled: Array.Empty<ToolJobSnapshot>(), stillRunning: Array.Empty<ToolJobSnapshot>());

        private const int MaxTitlesNamed = 4;

        internal ToolJobStopReport(IReadOnlyList<ToolJobSnapshot> cancelled, IReadOnlyList<ToolJobSnapshot> stillRunning)
        {
            Cancelled = cancelled;
            StillRunning = stillRunning;
        }

        /// <summary>The jobs the stop cancelled, each with its cleanup.</summary>
        public IReadOnlyList<ToolJobSnapshot> Cancelled { get; }

        /// <summary>
        /// The jobs that keep running: all of them under <see cref="ToolJobStopPolicy.KeepJobsOnStop"/>, the detachable ones
        /// otherwise. Their completions wait for the owner's next turn.
        /// </summary>
        public IReadOnlyList<ToolJobSnapshot> StillRunning { get; }

        /// <summary>
        /// The sentence the chat's Stopped line adds, such as <c>Cancelled 2 background jobs: building the city, a 10 s
        /// wait.</c>; empty when no job was touched.
        /// </summary>
        public string DescribeForPlayer()
        {
            StringBuilder text = new();
            if (Cancelled.Count > 0)
                text.Append(value: "Cancelled ").Append(value: Count(count: Cancelled.Count)).Append(value: ": ")
                    .Append(value: Titles(jobs: Cancelled)).Append(value: '.');

            if (StillRunning.Count > 0)
            {
                if (text.Length > 0) text.Append(value: ' ');

                text.Append(value: Count(count: StillRunning.Count))
                    .Append(value: StillRunning.Count == 1 ? " keeps running: " : " keep running: ")
                    .Append(value: Titles(jobs: StillRunning)).Append(value: '.');
            }

            return text.ToString();
        }

        private static string Count(int count)
        {
            return count.ToString(provider: CultureInfo.InvariantCulture) +
                   (count == 1 ? " background job" : " background jobs");
        }

        private static string Titles(IReadOnlyList<ToolJobSnapshot> jobs)
        {
            List<string> titles = new();
            for (int index = 0; index < jobs.Count && index < MaxTitlesNamed; index++)
                titles.Add(item: jobs[index: index].Title);

            string named = string.Join(separator: ", ", values: titles);
            return jobs.Count > MaxTitlesNamed
                ? named + " and " + (jobs.Count - MaxTitlesNamed).ToString(provider: CultureInfo.InvariantCulture) +
                  " more"
                : named;
        }
    }

    /// <summary>
    /// A running turn of an agent in the job registry (<see cref="ToolJobRegistry.BeginTurn"/>); dispose it when the turn
    /// ends.
    /// </summary>
    public sealed class ToolJobTurn : IDisposable
    {
        private readonly Action<string> _endedWithoutAnswer;
        private Action _end;

        internal ToolJobTurn(Action<string> endedWithoutAnswer, Action end)
        {
            _endedWithoutAnswer = endedWithoutAnswer;
            _end = end;
        }

        /// <summary>
        /// The turn ended without an answer for another reason than a stop (a provider failure, a timeout). Its jobs
        /// are handled as on Stop under <see cref="ToolJobSettings.StopPolicy"/>, with <paramref name="cause"/> in their
        /// owner's record (<c>cancelled: the turn failed</c>), and nothing wakes the lead until the player's next
        /// message. A resumable step (a turn begun with a job stop token) is not the end of its task: its jobs go on.
        /// </summary>
        public void EndedWithoutAnswer(string cause = ToolJobRegistry.TurnFailedCause)
        {
            _endedWithoutAnswer?.Invoke(obj: string.IsNullOrWhiteSpace(value: cause)
                ? ToolJobRegistry.TurnFailedCause
                : cause.Trim());
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Interlocked.Exchange(location1: ref _end, value: null)?.Invoke();
        }
    }

    /// <summary>
    /// The harness's registry of background tool jobs. A tool that runs long starts a job here
    /// (<see cref="ToolJobScope.StartInBackground"/>), answers its tool call at once with the job's id, and the
    /// registry steps the work once per pump (<see cref="Pump"/>, once per frame in a player) until it ends. The job
    /// belongs to the agent that started it (<see cref="AgentSessionMember"/>): only that agent reads, waits for or
    /// cancels it, and its completion notice reaches that agent only - inside its running turn through the turn's
    /// <see cref="LlmTurnInbox"/>, or, when it is idle, on its next turn (the lead is woken through
    /// <see cref="WakeRequested"/>, a sub-agent's parent is told that a result waits). Every notice is delivered once.
    /// Stop (<see cref="StopSession"/>, or the cancelled token of the turn that started a job) cancels the agent's jobs,
    /// or keeps them running, by <see cref="ToolJobSettings.StopPolicy"/>; each cancelled job leaves its owner one record
    /// for its next turn, and nothing wakes the agent until the player's next message. Design and rules:
    /// <c>dev-docs/BACKGROUND_TOOL_JOBS.md</c>. Thread-safe; works run on the pumping thread.
    /// </summary>
    public sealed class ToolJobRegistry : IDisposable
    {
        /// <summary>The first line of every completion notice and stop record starts with this.</summary>
        public const string NoticePrefix = "[background job ";

        /// <summary>The cause of a stop the player asked for (the chat's Stop).</summary>
        public const string PlayerStopCause = "the player pressed Stop";

        /// <summary>The cause of a turn that ended without an answer because its request failed.</summary>
        public const string TurnFailedCause = "the turn failed";

        /// <summary>The cause of a turn whose cancellation token a host cancelled without saying why.</summary>
        public const string TurnStoppedCause = "its turn was stopped";

        /// <summary>The cause of a resumable task (a sub-agent's) its team stopped.</summary>
        public const string TaskStoppedCause = "its task was stopped";

        private readonly object _gate = new();
        private readonly Dictionary<string, Job> _jobs = new(comparer: StringComparer.Ordinal);
        private readonly List<Job> _order = new();
        private readonly Dictionary<string, int> _nextIdBySession = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, List<ActiveTurn>> _activeTurns = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, List<PendingNotice>> _pending = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, int> _consecutiveWakes = new(comparer: StringComparer.Ordinal);
        private readonly HashSet<string> _wakesAsked = new(comparer: StringComparer.Ordinal);
        private readonly HashSet<string> _nextTurnIsWake = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, AgentSessionMember> _deferredWakes = new(comparer: StringComparer.Ordinal);
        private readonly HashSet<string> _quietSessions = new(comparer: StringComparer.Ordinal);
        private readonly List<Job> _stepScratch = new();
        private readonly List<Job> _timeoutScratch = new();
        private readonly Func<double> _clock;
        private bool _disposed;

        /// <param name="settings">The live limits; null builds one with the defaults.</param>
        /// <param name="clock">Seconds of a monotonic clock; null uses <see cref="Stopwatch"/>. Tests pass a fake one.</param>
        public ToolJobRegistry(ToolJobSettings settings = null, Func<double> clock = null)
        {
            Settings = settings ?? new ToolJobSettings();
            _clock = clock ?? StopwatchSeconds;
        }

        /// <summary>The live limits.</summary>
        public ToolJobSettings Settings { get; }

        /// <summary>
        /// The host's frame-driven scheduler: when set, the registry pumps itself once per <see cref="PumpIntervalMs"/>
        /// through its <see cref="ILlmAsyncMarshaler.DelayAsync"/> while a job runs, and stops when none runs. A Unity
        /// host passes its main-thread marshaler, so jobs step on the main thread and on WebGL; null (tests, headless
        /// tools) leaves <see cref="Pump"/> to the caller.
        /// </summary>
        public ILlmAsyncMarshaler PumpMarshaler { get; set; }

        /// <summary>Milliseconds between two pumps of the self-pump (about one frame).</summary>
        public int PumpIntervalMs { get; set; } = 16;

        /// <summary>The registry's clock now, in seconds.</summary>
        public double NowSeconds => _clock();

        /// <summary>
        /// Raised after a job started, made progress in a pump, or ended: the status line follows it. Raised on the
        /// pumping (or starting) thread; must be quick and must not throw.
        /// </summary>
        public event Action<ToolJobSnapshot> Changed;

        /// <summary>
        /// Raised when a completion waits for an idle lead agent and the lead may still be woken
        /// (<see cref="ToolJobSettings.MaxConsecutiveWakes"/>, and its session was not stopped since the player's last
        /// message): the host starts a turn for that agent's session, and the turn receives the waiting notices. A host
        /// that does not handle it leaves them for the agent's next turn.
        /// </summary>
        public event Action<AgentSessionMember> WakeRequested;

        /// <summary>Jobs running now.</summary>
        public int RunningCount
        {
            get
            {
                lock (_gate)
                {
                    int running = 0;
                    foreach (Job job in _order)
                        if (job.State == ToolJobState.Running)
                            running++;

                    return running;
                }
            }
        }

        /// <summary>
        /// Starts <paramref name="work"/> as a job of <paramref name="owner"/> and runs its first step at once, so a job
        /// that ends right away is already over when this returns. Throws <see cref="ToolJobRefusedException"/> when
        /// jobs are off or a limit is reached.
        /// </summary>
        /// <param name="traceId">The trace of the turn that starts it, for diagnostics.</param>
        /// <param name="detachable">
        /// True when stopping the owner's running turn (the one this start happened in) must not cancel it.
        /// </param>
        public ToolJobSnapshot Start(AgentSessionMember owner, string kind, string label, IToolJobWork work,
            string traceId = "", bool detachable = false)
        {
            if (owner == null) throw new ArgumentNullException(paramName: nameof(owner));
            if (work == null) throw new ArgumentNullException(paramName: nameof(work));

            Job job;
            lock (_gate)
            {
                if (_disposed) throw new ToolJobRefusedException(message: "background jobs are closed (the world is gone)");

                if (!Settings.Enabled)
                    throw new ToolJobRefusedException(
                        message: "background jobs are switched off; run the work in smaller steps instead");

                int ownerRunning = 0;
                int allRunning = 0;
                foreach (Job other in _order)
                {
                    if (other.State != ToolJobState.Running) continue;

                    allRunning++;
                    if (other.Owner.Equals(other: owner)) ownerRunning++;
                }

                if (ownerRunning >= Settings.MaxRunningJobsPerOwner)
                    throw new ToolJobRefusedException(message: "you already run " + ownerRunning +
                                                               " background jobs (the limit); wait for one or cancel one with the jobs tool");

                if (allRunning >= Settings.MaxRunningJobs)
                    throw new ToolJobRefusedException(message: "the game already runs " + allRunning +
                                                               " background jobs (the limit); try again when one ended");

                _nextIdBySession.TryGetValue(key: owner.SessionKey, value: out int last);
                string id = "j" + (last + 1).ToString(provider: CultureInfo.InvariantCulture);
                _nextIdBySession[key: owner.SessionKey] = last + 1;
                double now = _clock();
                job = new Job(id: id, owner: owner, kind: kind ?? "", label: (label ?? "").Trim(), work: work,
                    traceId: traceId ?? "", detachable: detachable, startedAt: now,
                    maxOutputLines: Settings.MaxOutputLines, settings: Settings, clock: _clock)
                {
                    Journal = ToolCallJournalScope.JournalForBackgroundWork,
                    JournalCall = ToolCallJournalScope.CurrentCall,
                    StartedInTurn = LatestTurnLocked(owner: owner)
                };
                _jobs[key: KeyOf(sessionKey: owner.SessionKey, id: id)] = job;
                _order.Add(item: job);
            }

            ReportSideEffect(job: job, started: true, completed: false);
            EnsurePumping();
            job.Starting = true;
            StepJob(job: job);
            lock (_gate)
            {
                job.Starting = false;
            }

            // WHY after the first step: a job of a resumable step belongs to its task, so the task's stop token (not
            // the step's) stops it, whenever it fires; registered here, an already cancelled token cannot end the job
            // before its first step answered the call.
            ActiveTurn startedIn = job.StartedInTurn;
            if (startedIn != null && startedIn.Resumable && startedIn.JobStopToken.CanBeCanceled &&
                !job.Detachable && job.State == ToolJobState.Running)
                job.StopRegistration = startedIn.JobStopToken.Register(callback: () => StopTaskJob(job: job));

            RaiseChanged(job: job);
            lock (_gate)
            {
                return job.Snapshot(now: _clock());
            }
        }

        /// <summary>
        /// The job <paramref name="id"/> of <paramref name="caller"/>; false with <paramref name="refusal"/> when there is
        /// none in the caller's session, or it belongs to another agent of it.
        /// </summary>
        public bool TryGet(AgentSessionMember caller, string id, out ToolJobSnapshot job, out string refusal)
        {
            job = null;
            refusal = "";
            lock (_gate)
            {
                Job found = FindLocked(caller: caller, id: id, refusal: out refusal);
                if (found == null) return false;

                job = found.Snapshot(now: _clock());
                return true;
            }
        }

        /// <summary>
        /// Reads job <paramref name="id"/> for its owner: the snapshot and the output lines after
        /// <paramref name="cursor"/>. A read that sees the job over marks it reported: its notice is not delivered any
        /// more, since the owner already knows.
        /// </summary>
        public bool TryRead(AgentSessionMember caller, string id, int cursor, out ToolJobSnapshot job,
            out IReadOnlyList<string> output, out int nextCursor, out string refusal)
        {
            job = null;
            output = Array.Empty<string>();
            nextCursor = cursor;
            lock (_gate)
            {
                Job found = FindLocked(caller: caller, id: id, refusal: out refusal);
                if (found == null) return false;

                int first = Math.Max(val1: 0, val2: cursor - found.Context.DroppedLines);
                List<string> lines = new();
                for (int index = first; index < found.Output.Count; index++) lines.Add(item: found.Output[index: index]);

                output = lines;
                nextCursor = found.Context.DroppedLines + found.Output.Count;
                if (found.State != ToolJobState.Running) MarkReportedLocked(job: found);

                job = found.Snapshot(now: _clock());
                return true;
            }
        }

        /// <summary>The jobs of <paramref name="caller"/>, oldest first.</summary>
        public IReadOnlyList<ToolJobSnapshot> List(AgentSessionMember caller)
        {
            List<ToolJobSnapshot> jobs = new();
            lock (_gate)
            {
                double now = _clock();
                foreach (Job job in _order)
                    if (caller != null && job.Owner.Equals(other: caller))
                        jobs.Add(item: job.Snapshot(now: now));
            }

            return jobs;
        }

        /// <summary>Every running job, for a status line; oldest first.</summary>
        public IReadOnlyList<ToolJobSnapshot> ListRunning()
        {
            List<ToolJobSnapshot> jobs = new();
            lock (_gate)
            {
                double now = _clock();
                foreach (Job job in _order)
                    if (job.State == ToolJobState.Running)
                        jobs.Add(item: job.Snapshot(now: now));
            }

            return jobs;
        }

        /// <summary>Every job the registry keeps (running and recently ended), oldest first, for diagnostics.</summary>
        public IReadOnlyList<ToolJobSnapshot> ListAll()
        {
            List<ToolJobSnapshot> jobs = new();
            lock (_gate)
            {
                double now = _clock();
                foreach (Job job in _order) jobs.Add(item: job.Snapshot(now: now));
            }

            return jobs;
        }

        /// <summary>
        /// One status line for the running jobs of <paramref name="sessionKey"/> (all sessions when null), empty when
        /// none runs: <c>background: j3 execute_lua 42% (12 frames, 3.1 s)</c>.
        /// </summary>
        public string DescribeRunning(string sessionKey = null)
        {
            List<string> parts = new();
            foreach (ToolJobSnapshot job in ListRunning())
                if (sessionKey == null || string.Equals(a: job.Owner.SessionKey, b: sessionKey,
                        comparisonType: StringComparison.Ordinal))
                    parts.Add(item: job.Describe());

            return parts.Count == 0 ? "" : "background: " + string.Join(separator: "; ", values: parts);
        }

        /// <summary>
        /// Cancels job <paramref name="id"/> of <paramref name="caller"/>: its work stops and undoes what it promises to
        /// undo (<see cref="ToolJobSnapshot.Undo"/> says what). No notice follows (the caller asked). False with
        /// <paramref name="refusal"/> for a job that is not the caller's or is over already (then
        /// <paramref name="refusal"/> says how it ended).
        /// </summary>
        public bool Cancel(AgentSessionMember caller, string id, out string refusal)
        {
            Job job;
            lock (_gate)
            {
                job = FindLocked(caller: caller, id: id, refusal: out refusal);
                if (job == null) return false;

                if (job.State != ToolJobState.Running)
                {
                    refusal = "job " + job.Id + " is over already (" + job.StatusWordLocked() + ")";
                    MarkReportedLocked(job: job);
                    return false;
                }

                job.Reported = true;
            }

            CancelJob(job: job, state: ToolJobState.Cancelled, reason: "cancelled by its agent");
            return true;
        }

        /// <summary>
        /// Runs one step of every running job, ends the ones past <see cref="ToolJobSettings.MaxJobLifetimeSeconds"/> as
        /// timed out, and delivers the notices of the ones that ended. A host calls it once per frame; a test calls it
        /// after moving its fake clock.
        /// </summary>
        public void Pump()
        {
            RetryDeferredWakes();

            double lifetime;
            double idle;
            List<string> reasons = null;
            lock (_gate)
            {
                if (_disposed) return;

                double now = _clock();
                lifetime = Settings.MaxJobLifetimeSeconds;
                idle = Settings.MaxJobIdleSeconds;
                _stepScratch.Clear();
                _timeoutScratch.Clear();
                foreach (Job job in _order)
                {
                    if (job.State != ToolJobState.Running || job.Stepping) continue;

                    bool selfLimited = job.Work is ISelfLimitedToolJobWork;
                    string reason = selfLimited
                        ? null
                        : lifetime > 0d && now - job.StartedAt >= lifetime
                            ? "it ran past the job lifetime of " + Seconds(value: lifetime)
                            : idle > 0d && now - job.LastProgressAt >= idle
                                ? "it made no progress for " + Seconds(value: idle)
                                : null;
                    if (reason == null)
                    {
                        _stepScratch.Add(item: job);
                        continue;
                    }

                    _timeoutScratch.Add(item: job);
                    (reasons ??= new List<string>()).Add(item: reason);
                }
            }

            for (int index = 0; index < _timeoutScratch.Count; index++)
                CancelJob(job: _timeoutScratch[index: index], state: ToolJobState.TimedOut,
                    reason: reasons[index: index]);

            _timeoutScratch.Clear();
            for (int index = 0; index < _stepScratch.Count; index++)
            {
                Job job = _stepScratch[index: index];
                StepJob(job: job);
                RaiseChanged(job: job);
            }

            _stepScratch.Clear();
            PruneFinished();
        }

        private static string Seconds(double value)
        {
            return value.ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + " s";
        }

        /// <summary>
        /// Marks a turn of <paramref name="owner"/> as running until the returned turn is disposed: completions of its
        /// jobs go into <paramref name="inbox"/> from now on, and the notices and stop records that waited while it was
        /// idle are posted into it now, in order, once. A lead's turn that is not a wake also ends the quiet a stop left
        /// (the player spoke again). When <paramref name="turnToken"/> is cancelled, the turn is stopped
        /// (<see cref="TurnStoppedCause"/>): under <see cref="ToolJobStopPolicy.CancelJobsOnStop"/> its non-detachable
        /// jobs are cancelled, each leaving its owner a record for the next turn.
        /// </summary>
        /// <param name="isWake">True for a turn a completion started (it counts against the wake limit).</param>
        /// <param name="jobStopToken">
        /// For one step of a resumable task (a sub-agent step its team continues after a stall, a checkpoint or a
        /// provider failure): the task's own stop token. The jobs this step starts then belong to the task: this token
        /// stops them whenever it fires, while the step's <paramref name="turnToken"/> and a failed step leave them
        /// running for the next step. Null for an ordinary turn.
        /// </param>
        public ToolJobTurn BeginTurn(AgentSessionMember owner, LlmTurnInbox inbox, string traceId,
            CancellationToken turnToken = default, bool isWake = false, CancellationToken? jobStopToken = null)
        {
            if (owner == null) throw new ArgumentNullException(paramName: nameof(owner));

            ActiveTurn turn = new(owner: owner, inbox: inbox, traceId: traceId ?? "")
            {
                Resumable = jobStopToken.HasValue,
                JobStopToken = jobStopToken ?? default
            };
            List<PendingNotice> waiting = null;
            lock (_gate)
            {
                if (!_activeTurns.TryGetValue(key: owner.Key, value: out List<ActiveTurn> turns))
                {
                    turns = new List<ActiveTurn>();
                    _activeTurns[key: owner.Key] = turns;
                }

                turns.Add(item: turn);
                _deferredWakes.Remove(key: owner.Key);
                _wakesAsked.Remove(item: owner.Key);
                if (_nextTurnIsWake.Remove(item: owner.Key)) isWake = true;

                if (isWake)
                {
                    _consecutiveWakes.TryGetValue(key: owner.Key, value: out int wakes);
                    _consecutiveWakes[key: owner.Key] = wakes + 1;
                }
                else
                {
                    _consecutiveWakes.Remove(key: owner.Key);
                    if (owner.IsLead) _quietSessions.Remove(item: owner.SessionKey);
                }

                if (inbox != null && _pending.TryGetValue(key: owner.Key, value: out waiting))
                    _pending.Remove(key: owner.Key);
            }

            if (waiting != null)
                foreach (PendingNotice notice in waiting)
                    if (!inbox.TryPost(text: notice.Text))
                        Keep(owner: owner, notice: notice);

            if (turnToken.CanBeCanceled)
                turn.Registration = turnToken.Register(callback: () => StopTurn(turn: turn, cause: TurnStoppedCause));

            return new ToolJobTurn(endedWithoutAnswer: cause => StopTurn(turn: turn, cause: cause),
                end: () => EndTurn(turn: turn));
        }

        /// <summary>
        /// Stops what the AI of session <paramref name="sessionKey"/> is doing in the background, for the player's Stop:
        /// under <see cref="ToolJobStopPolicy.CancelJobsOnStop"/> every running non-detachable job of the session (its lead
        /// and its members, whichever turn started it) is cancelled with its cleanup, and its owner gets one record of it
        /// with its next turn (<c>[background job j3 cancelled: the player pressed Stop] ...</c>); under
        /// <see cref="ToolJobStopPolicy.KeepJobsOnStop"/> they keep running. Either way the session is quiet until the
        /// player's next message: nothing wakes it, and completions wait for that turn. A host calls this before it
        /// cancels the stopped turn, so the records name the player's Stop.
        /// </summary>
        public ToolJobStopReport StopSession(string sessionKey, string cause = PlayerStopCause)
        {
            if (string.IsNullOrEmpty(value: sessionKey)) return ToolJobStopReport.None;

            List<Job> stopped = new();
            List<Job> kept = new();
            lock (_gate)
            {
                _quietSessions.Add(item: sessionKey);
                foreach (List<ActiveTurn> turns in _activeTurns.Values)
                    foreach (ActiveTurn turn in turns)
                        if (string.Equals(a: turn.Owner.SessionKey, b: sessionKey,
                                comparisonType: StringComparison.Ordinal))
                            turn.Stopped = true;

                bool cancel = Settings.StopPolicy == ToolJobStopPolicy.CancelJobsOnStop;
                foreach (Job job in _order)
                {
                    if (job.State != ToolJobState.Running ||
                        !string.Equals(a: job.Owner.SessionKey, b: sessionKey, comparisonType: StringComparison.Ordinal))
                        continue;

                    if (cancel && !job.Detachable)
                        stopped.Add(item: job);
                    else
                        kept.Add(item: job);
                }
            }

            StopJobs(jobs: stopped, cause: string.IsNullOrWhiteSpace(value: cause) ? PlayerStopCause : cause.Trim());
            return new ToolJobStopReport(cancelled: Snapshots(jobs: stopped), stillRunning: Snapshots(jobs: kept));
        }

        /// <summary>
        /// Removes and returns the notices waiting for <paramref name="owner"/> (an idle agent's completions), for a
        /// host that delivers them another way than a turn inbox; empty when none waits.
        /// </summary>
        public IReadOnlyList<string> TakePendingNotices(AgentSessionMember owner)
        {
            if (owner == null) return Array.Empty<string>();

            lock (_gate)
            {
                if (!_pending.TryGetValue(key: owner.Key, value: out List<PendingNotice> waiting))
                    return Array.Empty<string>();

                _pending.Remove(key: owner.Key);
                List<string> texts = new(capacity: waiting.Count);
                foreach (PendingNotice notice in waiting) texts.Add(item: notice.Text);

                return texts;
            }
        }

        /// <summary>Notices waiting for <paramref name="owner"/>.</summary>
        public int PendingNoticeCount(AgentSessionMember owner)
        {
            if (owner == null) return 0;

            lock (_gate)
            {
                return _pending.TryGetValue(key: owner.Key, value: out List<PendingNotice> waiting) ? waiting.Count : 0;
            }
        }

        /// <summary>
        /// Marks jobs <paramref name="ids"/> of <paramref name="caller"/> as awaited until the returned scope is disposed:
        /// a job that ends meanwhile gets no notice, because the waiting jobs tool answers with its outcome.
        /// </summary>
        internal IDisposable Await(AgentSessionMember caller, IEnumerable<string> ids)
        {
            List<Job> awaited = new();
            lock (_gate)
            {
                foreach (string id in ids)
                {
                    Job job = FindLocked(caller: caller, id: id, refusal: out _);
                    if (job == null) continue;

                    job.Waiters++;
                    awaited.Add(item: job);
                }
            }

            return new AwaitScope(owner: this, jobs: awaited);
        }

        private void EndAwait(List<Job> jobs)
        {
            lock (_gate)
            {
                foreach (Job job in jobs) job.Waiters = Math.Max(val1: 0, val2: job.Waiters - 1);
            }
        }

        /// <summary>
        /// True while a turn of <paramref name="owner"/> runs and a line waits in its inbox (a player line or another
        /// notice): the jobs tool's wait answers early then.
        /// </summary>
        internal bool HasWaitingLine(AgentSessionMember owner)
        {
            lock (_gate)
            {
                if (owner == null || !_activeTurns.TryGetValue(key: owner.Key, value: out List<ActiveTurn> turns))
                    return false;

                foreach (ActiveTurn turn in turns)
                    if (turn.Inbox != null && turn.Inbox.PendingCount > 0)
                        return true;

                return false;
            }
        }

        /// <summary>
        /// Ends every running job as interrupted (the world or the app closes): works are cancelled, nothing is
        /// delivered, and later starts are refused.
        /// </summary>
        public void Dispose()
        {
            List<Job> running = new();
            lock (_gate)
            {
                if (_disposed) return;

                _disposed = true;
                foreach (Job job in _order)
                    if (job.State == ToolJobState.Running)
                    {
                        job.Reported = true;
                        running.Add(item: job);
                    }
            }

            foreach (Job job in running)
                CancelJob(job: job, state: ToolJobState.Interrupted, reason: "its world closed while it ran");
        }

        private bool _pumping;

        private void EnsurePumping()
        {
            ILlmAsyncMarshaler marshaler = PumpMarshaler;
            if (marshaler == null) return;

            lock (_gate)
            {
                if (_pumping || _disposed) return;

                _pumping = true;
            }

            _ = PumpLoopAsync(marshaler: marshaler);
        }

        private async Task PumpLoopAsync(ILlmAsyncMarshaler marshaler)
        {
            try
            {
                while (true)
                {
                    await marshaler.DelayAsync(milliseconds: Math.Max(val1: 1, val2: PumpIntervalMs),
                        cancellationToken: CancellationToken.None);
                    Pump();
                    lock (_gate)
                    {
                        if (_disposed || (RunningCountLocked() == 0 && _deferredWakes.Count == 0))
                        {
                            _pumping = false;
                            return;
                        }
                    }
                }
            }
            catch (Exception)
            {
                lock (_gate)
                {
                    _pumping = false;
                }
            }
        }

        private int RunningCountLocked()
        {
            int running = 0;
            foreach (Job job in _order)
                if (job.State == ToolJobState.Running)
                    running++;

            return running;
        }

        /// <summary>
        /// Marks the next turn of <paramref name="owner"/> as a wake (it counts against
        /// <see cref="ToolJobSettings.MaxConsecutiveWakes"/>), for a host that starts the turn through a path that
        /// cannot set <see cref="AiTaskRequest.IsToolJobWake"/>.
        /// </summary>
        public void MarkNextTurnAsWake(AgentSessionMember owner)
        {
            if (owner == null) return;

            lock (_gate)
            {
                _nextTurnIsWake.Add(item: owner.Key);
            }
        }

        /// <summary>Undoes <see cref="MarkNextTurnAsWake"/> for a wake turn the host could not start.</summary>
        public void ClearNextTurnWake(AgentSessionMember owner)
        {
            if (owner == null) return;

            lock (_gate)
            {
                _nextTurnIsWake.Remove(item: owner.Key);
                _wakesAsked.Remove(item: owner.Key);
            }
        }

        internal void DeferWakeUntilNextPump(AgentSessionMember owner)
        {
            lock (_gate)
            {
                _nextTurnIsWake.Remove(item: owner.Key);
                _wakesAsked.Remove(item: owner.Key);
                if (_disposed || _quietSessions.Contains(item: owner.SessionKey) || !_pending.ContainsKey(key: owner.Key))
                    return;

                _deferredWakes[key: owner.Key] = owner;
            }

            EnsurePumping();
        }

        private void RetryDeferredWakes()
        {
            List<AgentSessionMember> owners;
            lock (_gate)
            {
                if (_disposed || _deferredWakes.Count == 0) return;

                owners = new List<AgentSessionMember>(collection: _deferredWakes.Values);
                _deferredWakes.Clear();
            }

            foreach (AgentSessionMember owner in owners) RequestWake(owner: owner);
        }

        private ActiveTurn LatestTurnLocked(AgentSessionMember owner)
        {
            return _activeTurns.TryGetValue(key: owner.Key, value: out List<ActiveTurn> turns) && turns.Count > 0
                ? turns[index: turns.Count - 1]
                : null;
        }

        /// <summary>
        /// A turn was stopped or ended without an answer: it takes no more lines, a lead's session goes quiet until the
        /// player's next message, and under <see cref="ToolJobStopPolicy.CancelJobsOnStop"/> the non-detachable jobs it
        /// started are cancelled with records of <paramref name="cause"/>. A resumable step only stops taking lines: its
        /// jobs belong to its task.
        /// </summary>
        private void StopTurn(ActiveTurn turn, string cause)
        {
            List<Job> stopped = new();
            lock (_gate)
            {
                turn.Stopped = true;
                if (turn.Resumable) return;

                if (turn.Owner.IsLead) _quietSessions.Add(item: turn.Owner.SessionKey);

                if (Settings.StopPolicy != ToolJobStopPolicy.CancelJobsOnStop) return;

                foreach (Job job in _order)
                    if (job.State == ToolJobState.Running && !job.Detachable &&
                        ReferenceEquals(objA: job.StartedInTurn, objB: turn))
                        stopped.Add(item: job);
            }

            StopJobs(jobs: stopped, cause: cause);
        }

        private void StopTaskJob(Job job)
        {
            lock (_gate)
            {
                if (job.State != ToolJobState.Running ||
                    Settings.StopPolicy != ToolJobStopPolicy.CancelJobsOnStop)
                    return;
            }

            StopJobs(jobs: new List<Job> { job }, cause: TaskStoppedCause);
        }

        /// <summary>Cancels <paramref name="jobs"/>, each leaving its owner one record of <paramref name="cause"/> for its next turn.</summary>
        private void StopJobs(List<Job> jobs, string cause)
        {
            lock (_gate)
            {
                foreach (Job job in jobs) job.RecordCause ??= cause;
            }

            foreach (Job job in jobs) CancelJob(job: job, state: ToolJobState.Cancelled, reason: cause);
        }

        private IReadOnlyList<ToolJobSnapshot> Snapshots(List<Job> jobs)
        {
            if (jobs.Count == 0) return Array.Empty<ToolJobSnapshot>();

            List<ToolJobSnapshot> snapshots = new(capacity: jobs.Count);
            lock (_gate)
            {
                double now = _clock();
                foreach (Job job in jobs) snapshots.Add(item: job.Snapshot(now: now));
            }

            return snapshots;
        }

        private void StepJob(Job job)
        {
            ToolJobStep step;
            lock (_gate)
            {
                if (job.State != ToolJobState.Running || job.Stepping) return;

                job.Stepping = true;
                job.Context.NowSeconds = _clock();
                job.Context.Steps++;
            }

            try
            {
                step = job.Work.Step(context: job.Context);
            }
            catch (Exception ex)
            {
                step = ToolJobStep.Failed(error: ex.Message);
            }

            bool ended;
            string pendingCancel;
            ToolJobState pendingState;
            lock (_gate)
            {
                job.Stepping = false;
                pendingCancel = job.PendingCancelReason;
                pendingState = job.PendingCancelState;
                job.PendingCancelReason = null;
                if (job.State != ToolJobState.Running) return;

                ended = step.State != ToolJobState.Running;
                int outputSeen = job.Context.DroppedLines + job.Output.Count;
                if (!ended && (step.Fraction > job.Fraction || outputSeen != job.OutputSeen))
                    job.Context.ReportProgress();

                job.Fraction = step.Fraction;
                job.OutputSeen = outputSeen;
                if (!ended)
                {
                    job.Progress = step.Text;
                }
                else
                {
                    // WHY the step's end wins over a cancel asked during it: the work is over and must not be
                    // cancelled after it ended; the canceller already marked the job reported, or a stop asked for a
                    // record, which then carries the job's real end.
                    job.State = step.State;
                    job.FinishedAt = _clock();
                    if (step.State == ToolJobState.Succeeded)
                        job.Result = step.Text;
                    else
                        job.Error = step.Text;
                }
            }

            if (ended)
                Settle(job: job);
            else if (pendingCancel != null) CancelJob(job: job, state: pendingState, reason: pendingCancel);
        }

        private void CancelJob(Job job, ToolJobState state, string reason)
        {
            lock (_gate)
            {
                if (job.State != ToolJobState.Running) return;

                // WHY deferred: a work is never cancelled inside its own step; the step's end runs the cancel.
                if (job.Stepping)
                {
                    job.PendingCancelReason = reason;
                    job.PendingCancelState = state;
                    return;
                }

                job.State = state;
                job.Error = reason;
                job.FinishedAt = _clock();
            }

            string undo;
            try
            {
                undo = (job.Work.Cancel(reason: reason) ?? "").Trim();
            }
            catch (Exception ex)
            {
                undo = "Undoing it failed: " + ex.Message;
            }

            lock (_gate)
            {
                job.Undo = undo;
            }

            Settle(job: job);
            RaiseChanged(job: job);
        }

        private void Settle(Job job)
        {
            ReportSideEffect(job: job, started: false, completed: job.State == ToolJobState.Succeeded);
            job.StopRegistration.Dispose();
            string text;
            bool recordOnly;
            lock (_gate)
            {
                // WHY a stop's record ignores waiters: the waiting call ran in the turn the stop ended, so its answer may
                // never reach the model; the record does, once.
                recordOnly = job.RecordCause != null;
                // WHY: a job its first step ended answers its own tool call, so no notice repeats it.
                if (job.Starting || (job.Waiters > 0 && !recordOnly)) job.Reported = true;

                if (job.NoticeIssued || job.Reported) return;

                job.NoticeIssued = true;
                text = recordOnly && job.State == ToolJobState.Cancelled
                    ? BuildRecordLocked(job: job)
                    : BuildNoticeLocked(job: job);
            }

            PendingNotice notice = new(jobId: job.Id, text: text);
            // WHY kept, never posted or woken: a stop's record (or a job that ended while it was being stopped) is for
            // the owner's next turn; the stopped turn takes no more lines and nothing starts by itself after a stop.
            if (recordOnly)
                Keep(owner: job.Owner, notice: notice);
            else
                Deliver(owner: job.Owner, notice: notice, job: job);
        }

        /// <summary>
        /// The record a stop leaves for a cancelled job's owner:
        /// <c>[background job j3 cancelled: the player pressed Stop] execute_lua 'build the city' after 4.2 s</c> and,
        /// on the next line, what the work had done and undid.
        /// </summary>
        private string BuildRecordLocked(Job job)
        {
            StringBuilder record = new();
            record.Append(value: NoticePrefix).Append(value: job.Id).Append(value: " cancelled: ")
                .Append(value: job.RecordCause).Append(value: "] ").Append(value: job.Kind);
            if (job.Label.Length > 0) record.Append(value: " '").Append(value: job.Label).Append(value: '\'');
            record.Append(value: " after ").Append(value: Math.Max(val1: 0d, val2: job.FinishedAt - job.StartedAt)
                .ToString(format: "0.0", provider: CultureInfo.InvariantCulture)).Append(value: " s");
            string done = job.Undo.Length > 0
                ? job.Undo
                : job.Progress.Length > 0
                    ? "Its last progress: " + job.Progress + "."
                    : "";
            if (done.Length > 0) record.Append(value: '\n').Append(value: Clip(text: done, max: Settings.MaxNoticeChars));

            return record.ToString();
        }

        private static string Clip(string text, int max)
        {
            return text.Length <= max ? text : text.Substring(startIndex: 0, length: max) + "...";
        }

        private string BuildNoticeLocked(Job job)
        {
            string body = job.State == ToolJobState.Succeeded
                ? job.Result
                : job.Undo.Length > 0
                    ? job.Error + ". " + job.Undo
                    : job.Error;
            int max = Settings.MaxNoticeChars;
            bool clipped = body.Length > max;
            StringBuilder notice = new();
            notice.Append(value: NoticePrefix).Append(value: job.Id).Append(value: " finished: ")
                .Append(value: job.StatusWordLocked()).Append(value: "] ").Append(value: job.Kind);
            if (job.Label.Length > 0) notice.Append(value: " '").Append(value: job.Label).Append(value: '\'');
            notice.Append(value: '\n').Append(value: clipped ? body.Substring(startIndex: 0, length: max) + "..." : body);
            if (clipped || job.Output.Count > 0)
                notice.Append(value: "\n(read the rest with jobs job=\"").Append(value: job.Id).Append(value: "\")");

            return notice.ToString();
        }

        private void Deliver(AgentSessionMember owner, PendingNotice notice, Job job)
        {
            if (TryPostToActiveTurn(owner: owner, text: notice.Text)) return;

            Keep(owner: owner, notice: notice);
            if (owner.IsLead)
            {
                RequestWake(owner: owner);
                return;
            }

            // WHY the parent and only the parent: the member's result is its own, read when it continues; the level
            // above learns that a result waits, so it can continue the member, and nothing reaches the lead or the
            // player past the member's own report.
            AgentSessionMember parent = owner.Parent;
            string line = NoticePrefix + job.Id + " of sub-agent '" + owner.Name + "' finished: " + job.StatusWord() +
                          "] its result waits for " + owner.Name + "; it reads it when it continues";
            if (TryPostToActiveTurn(owner: parent, text: line)) return;

            Keep(owner: parent, notice: new PendingNotice(jobId: job.Id, text: line));
            if (parent.IsLead) RequestWake(owner: parent);
        }

        private bool TryPostToActiveTurn(AgentSessionMember owner, string text)
        {
            LlmTurnInbox inbox = null;
            lock (_gate)
            {
                if (_activeTurns.TryGetValue(key: owner.Key, value: out List<ActiveTurn> turns))
                    for (int index = turns.Count - 1; index >= 0; index--)
                        if (!turns[index: index].Stopped && turns[index: index].Inbox != null &&
                            !turns[index: index].Inbox.IsClosed)
                        {
                            inbox = turns[index: index].Inbox;
                            break;
                        }
            }

            return inbox != null && inbox.TryPost(text: text);
        }

        private void Keep(AgentSessionMember owner, PendingNotice notice)
        {
            lock (_gate)
            {
                if (!_pending.TryGetValue(key: owner.Key, value: out List<PendingNotice> waiting))
                {
                    waiting = new List<PendingNotice>();
                    _pending[key: owner.Key] = waiting;
                }

                waiting.Add(item: notice);
            }
        }

        private void RequestWake(AgentSessionMember owner)
        {
            lock (_gate)
            {
                // WHY quiet: after a stop (or a failed turn) nothing starts by itself; the player's next message
                // receives what finished meanwhile.
                if (_disposed || _quietSessions.Contains(item: owner.SessionKey) || !_pending.ContainsKey(key: owner.Key))
                    return;

                _consecutiveWakes.TryGetValue(key: owner.Key, value: out int wakes);
                if (wakes >= Settings.MaxConsecutiveWakes || !_wakesAsked.Add(item: owner.Key)) return;
            }

            Action<AgentSessionMember> handlers = WakeRequested;
            if (handlers == null) return;

            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((Action<AgentSessionMember>)handler)(obj: owner);
                }
                catch (Exception)
                {
                    // WHY: a host's wake failure leaves the notice waiting for the agent's next turn; it must not fail
                    // the job or the pump.
                }
        }

        private void MarkReportedLocked(Job job)
        {
            job.Reported = true;
            if (!_pending.TryGetValue(key: job.Owner.Key, value: out List<PendingNotice> waiting)) return;

            waiting.RemoveAll(match: notice =>
                string.Equals(a: notice.JobId, b: job.Id, comparisonType: StringComparison.Ordinal));
            if (waiting.Count == 0) _pending.Remove(key: job.Owner.Key);
        }

        private void ReportSideEffect(Job job, bool started, bool completed)
        {
            IToolCallJournal journal = job.Journal;
            ToolCallJournalCall call = job.JournalCall;
            if (journal == null || call == null) return;

            try
            {
                if (started)
                    journal.SideEffectStarted(call: call, source: "tool-job:" + job.Id);
                else
                    journal.SideEffectFinished(call: call, source: "tool-job:" + job.Id, completed: completed);
            }
            catch (Exception)
            {
                // WHY: a journal fault must never fail the job that reports to it.
            }
        }

        private Job FindLocked(AgentSessionMember caller, string id, out string refusal)
        {
            refusal = "";
            string jobId = (id ?? "").Trim();
            if (caller == null || jobId.Length == 0)
            {
                refusal = "a job id is required";
                return null;
            }

            if (!_jobs.TryGetValue(key: KeyOf(sessionKey: caller.SessionKey, id: jobId), value: out Job job))
            {
                refusal = "there is no job " + jobId + " in this conversation";
                return null;
            }

            if (!job.Owner.Equals(other: caller))
            {
                refusal = "job " + jobId + " belongs to " + (job.Owner.IsLead ? "the lead agent" : "sub-agent '" +
                    job.Owner.Name + "'") + "; only the agent that started a job reads, waits for or cancels it";
                return null;
            }

            return job;
        }

        private void PruneFinished()
        {
            lock (_gate)
            {
                int finished = 0;
                foreach (Job job in _order)
                    if (job.State != ToolJobState.Running)
                        finished++;

                for (int index = 0; index < _order.Count && finished > Settings.MaxFinishedJobsKept;)
                {
                    Job job = _order[index: index];
                    if (job.State == ToolJobState.Running)
                    {
                        index++;
                        continue;
                    }

                    _order.RemoveAt(index: index);
                    _jobs.Remove(key: KeyOf(sessionKey: job.Owner.SessionKey, id: job.Id));
                    finished--;
                }
            }
        }

        /// <summary>True while session <paramref name="sessionKey"/> is quiet after a stop: nothing wakes it until the player's next message.</summary>
        public bool IsQuiet(string sessionKey)
        {
            lock (_gate)
            {
                return sessionKey != null && _quietSessions.Contains(item: sessionKey);
            }
        }

        private void RaiseChanged(Job job)
        {
            Action<ToolJobSnapshot> handlers = Changed;
            if (handlers == null) return;

            ToolJobSnapshot snapshot;
            lock (_gate)
            {
                snapshot = job.Snapshot(now: _clock());
            }

            foreach (Delegate handler in handlers.GetInvocationList())
                try
                {
                    ((Action<ToolJobSnapshot>)handler)(obj: snapshot);
                }
                catch (Exception)
                {
                    // WHY: a status line's fault must not fail the job.
                }
        }

        private void EndTurn(ActiveTurn turn)
        {
            turn.Registration.Dispose();
            lock (_gate)
            {
                if (!_activeTurns.TryGetValue(key: turn.Owner.Key, value: out List<ActiveTurn> turns)) return;

                turns.Remove(item: turn);
                if (turns.Count == 0) _activeTurns.Remove(key: turn.Owner.Key);
            }
        }

        private static string KeyOf(string sessionKey, string id)
        {
            return sessionKey + "/" + id;
        }

        private static double StopwatchSeconds()
        {
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        private sealed class Job
        {
            private readonly ToolJobSettings _settings;

            public Job(string id, AgentSessionMember owner, string kind, string label, IToolJobWork work,
                string traceId, bool detachable, double startedAt, int maxOutputLines, ToolJobSettings settings,
                Func<double> clock)
            {
                Id = id;
                Owner = owner;
                Kind = kind;
                Label = label;
                Work = work;
                TraceId = traceId;
                Detachable = detachable;
                StartedAt = startedAt;
                _settings = settings;
                Context = new ToolJobContext(output: Output, maxLines: maxOutputLines, startedAtSeconds: startedAt,
                    clock: clock);
            }

            public string Id { get; }
            public AgentSessionMember Owner { get; }
            public string Kind { get; }
            public string Label { get; }
            public IToolJobWork Work { get; }
            public string TraceId { get; }
            public bool Detachable { get; }
            public double StartedAt { get; }
            public List<string> Output { get; } = new();
            public ToolJobContext Context { get; }
            public ToolJobState State = ToolJobState.Running;
            public string Progress = "";
            public double Fraction = -1d;
            public string Result = "";
            public string Error = "";
            public double FinishedAt;
            public bool Stepping;
            public bool Starting;
            public int Waiters;
            public string PendingCancelReason;
            public ToolJobState PendingCancelState;
            public bool Reported;
            public bool NoticeIssued;
            public IToolCallJournal Journal;
            public ToolCallJournalCall JournalCall;
            public ActiveTurn StartedInTurn;
            public double LastProgressAt => Context.LastProgressAt;
            public int OutputSeen;
            public string Undo = "";

            /// <summary>Set by a stop: the job leaves its owner a record of this cause for its next turn.</summary>
            public string RecordCause;

            public CancellationTokenRegistration StopRegistration;

            public string StatusWord()
            {
                return StatusWordLocked();
            }

            public string StatusWordLocked()
            {
                return Snapshot(now: FinishedAt).StatusWord;
            }

            public ToolJobSnapshot Snapshot(double now)
            {
                bool running = State == ToolJobState.Running;
                double end = running ? now : FinishedAt;
                double sinceProgress = running ? Math.Max(val1: 0d, val2: now - LastProgressAt) : 0d;
                return new ToolJobSnapshot(id: Id, owner: Owner, kind: Kind, label: Label, state: State,
                    progress: Progress, fraction: Fraction, result: Result, error: Error,
                    elapsedSeconds: Math.Max(val1: 0d, val2: end - StartedAt), steps: Context.Steps,
                    detachable: Detachable, outputLines: Output.Count, undo: Undo,
                    secondsSinceProgress: sinceProgress,
                    noProgress: running && sinceProgress >= _settings.NoProgressSeconds,
                    progressVersion: Context.ProgressVersion);
            }
        }

        private sealed class ActiveTurn
        {
            public ActiveTurn(AgentSessionMember owner, LlmTurnInbox inbox, string traceId)
            {
                Owner = owner;
                Inbox = inbox;
                TraceId = traceId;
            }

            public AgentSessionMember Owner { get; }
            public LlmTurnInbox Inbox { get; }
            public string TraceId { get; }
            public CancellationTokenRegistration Registration;

            /// <summary>True for one step of a resumable task: its jobs belong to the task and stop by <see cref="JobStopToken"/>.</summary>
            public bool Resumable;

            public CancellationToken JobStopToken;

            /// <summary>Set once the turn was stopped or ended without an answer: it takes no more lines.</summary>
            public bool Stopped;
        }

        private readonly struct PendingNotice
        {
            public PendingNotice(string jobId, string text)
            {
                JobId = jobId;
                Text = text;
            }

            public string JobId { get; }
            public string Text { get; }
        }

        private sealed class AwaitScope : IDisposable
        {
            private readonly ToolJobRegistry _owner;
            private List<Job> _jobs;

            public AwaitScope(ToolJobRegistry owner, List<Job> jobs)
            {
                _owner = owner;
                _jobs = jobs;
            }

            public void Dispose()
            {
                List<Job> jobs = Interlocked.Exchange(location1: ref _jobs, value: null);
                if (jobs != null) _owner.EndAwait(jobs: jobs);
            }
        }

    }

    /// <summary>
    /// The execution-flow scope that tells a tool body which registry and which agent its background job belongs to.
    /// The orchestrator enters it around every turn (with the turn's owner and trace); outside a scope a tool cannot
    /// start a background job and runs in the foreground. WHY <see cref="AsyncLocal{T}"/>: as
    /// <see cref="ToolCallJournalScope"/>, it flows from the turn into every tool body through every await, on every
    /// platform, and a sibling turn never sees another's.
    /// </summary>
    public static class ToolJobScope
    {
        /// <summary>The note of every started job's tool result: the model is told, it need not poll.</summary>
        public const string StartedNote = "You will be told when it finishes; do not poll.";

        private static readonly AsyncLocal<Frame> Current = new();

        /// <summary>The registry of the current flow; null outside a scope.</summary>
        public static ToolJobRegistry Registry => Current.Value?.Registry;

        /// <summary>The agent the current flow's turn belongs to; null outside a scope.</summary>
        public static AgentSessionMember Owner => Current.Value?.Owner;

        /// <summary>The trace of the current flow's turn; empty outside a scope.</summary>
        public static string TraceId => Current.Value?.TraceId ?? "";

        /// <summary>Makes <paramref name="registry"/> and <paramref name="owner"/> the scope of the rest of the calling flow.</summary>
        public static IDisposable Enter(ToolJobRegistry registry, AgentSessionMember owner, string traceId)
        {
            Frame previous = Current.Value;
            Current.Value = registry == null || owner == null
                ? null
                : new Frame(registry: registry, owner: owner, traceId: traceId ?? "");
            return new Restore(previous: previous);
        }

        /// <summary>
        /// Starts <paramref name="work"/> as a background job of the current turn's agent and returns the tool result to
        /// answer the call with at once: <c>{"status":"running","job":"j3","note":"..."}</c>, or the job's outcome when its
        /// first step already ended it. Outside a scope, or when the registry refuses, returns false with the reason in
        /// <paramref name="refusal"/>; the tool then runs in the foreground or reports the refusal.
        /// </summary>
        public static bool TryStartInBackground(string kind, string label, IToolJobWork work, out string toolResult,
            out string refusal, bool detachable = false)
        {
            toolResult = "";
            refusal = "";
            Frame frame = Current.Value;
            if (frame == null)
            {
                refusal = "background jobs are not available in this context";
                return false;
            }

            ToolJobSnapshot job;
            try
            {
                job = frame.Registry.Start(owner: frame.Owner, kind: kind, label: label, work: work,
                    traceId: frame.TraceId, detachable: detachable);
            }
            catch (ToolJobRefusedException ex)
            {
                refusal = ex.Message;
                return false;
            }

            toolResult = DescribeStart(job: job);
            return true;
        }

        /// <summary>The tool result of a job just started (or already over after its first step).</summary>
        public static string DescribeStart(ToolJobSnapshot job)
        {
            if (job == null) return "{}";

            if (!job.IsOver)
                return JsonConvert.SerializeObject(value: new StartedResult
                    { status = "running", job = job.Id, note = StartedNote }, settings: TrimNulls);

            // WHY the result itself when the first step ended the job: the model gets an ordinary answer and no
            // notice follows, so a small piece of work behaves as in the foreground.
            return JsonConvert.SerializeObject(value: new StartedResult
            {
                status = job.StatusWord,
                job = job.Id,
                result = job.State == ToolJobState.Succeeded ? job.Result : null,
                error = job.State == ToolJobState.Succeeded ? null : job.Error
            }, settings: TrimNulls);
        }

        private static readonly JsonSerializerSettings TrimNulls = new() { NullValueHandling = NullValueHandling.Ignore };

        private sealed class StartedResult
        {
            public string status;
            public string job;
            public string note;
            public string result;
            public string error;
        }

        private sealed class Frame
        {
            public Frame(ToolJobRegistry registry, AgentSessionMember owner, string traceId)
            {
                Registry = registry;
                Owner = owner;
                TraceId = traceId;
            }

            public ToolJobRegistry Registry { get; }
            public AgentSessionMember Owner { get; }
            public string TraceId { get; }
        }

        private sealed class Restore : IDisposable
        {
            private Frame _previous;
            private bool _done;

            public Restore(Frame previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (_done) return;

                _done = true;
                Current.Value = _previous;
                _previous = null;
            }
        }
    }
}
