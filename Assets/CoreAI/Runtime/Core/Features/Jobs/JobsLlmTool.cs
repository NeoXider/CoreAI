using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;

namespace CoreAI.Ai
{
    /// <summary>
    /// <c>jobs</c>: the one generic tool over the background jobs an agent started (<see cref="ToolJobRegistry"/>).
    /// With a job id it reads the job's status, result and output after a cursor; <c>wait_seconds</c> waits up to that
    /// long and answers as soon as the job ends or another line reaches the agent; <c>cancel</c> stops it. Without an
    /// id it lists the agent's jobs with their age and last progress, so a hang shows (and waits for any of them with
    /// <c>wait_seconds</c>). Only the agent that started a job reaches it. The wait is scheduled by the host's
    /// <see cref="ILlmAsyncMarshaler.DelayAsync"/>, frame-driven in a Unity player, so it runs on WebGL.
    /// </summary>
    public sealed class JobsLlmTool : LlmToolBase, IAIFunctionLlmTool
    {
        /// <summary>The tool's name.</summary>
        public const string ToolName = "jobs";

        private const string JobDescription = "Job id (j1); omit to list yours.";
        private const string WaitDescription = "Wait up to N s for its end.";
        private const string CancelDescription = "Stop it.";
        private const string CursorDescription = "Output lines read so far.";
        private const int WaitStepMilliseconds = 100;

        private readonly ILlmAsyncMarshaler _asyncMarshaler;

        /// <param name="asyncMarshaler">Schedules waits; null answers at once. A Unity host passes its frame-driven one.</param>
        public JobsLlmTool(ILlmAsyncMarshaler asyncMarshaler = null)
        {
            _asyncMarshaler = asyncMarshaler;
        }

        /// <inheritdoc />
        public override string Name => ToolName;

        /// <inheritdoc />
        public override string Description =>
            "Your background jobs: status, result, output. You are told when one finishes; do not poll. Cancel ones you no longer need.";

        /// <inheritdoc />
        public override string ParametersSchema => JsonParams(
            ("job", "string", false, JobDescription),
            ("wait_seconds", "integer", false, WaitDescription),
            ("cancel", "boolean", false, CancelDescription),
            ("cursor", "integer", false, CursorDescription));

        /// <inheritdoc />
        public override bool AllowDuplicates => true;

        /// <inheritdoc />
        public AIFunction CreateAIFunction()
        {
            Func<string, int, bool, int, CancellationToken, Task<string>> func = ExecuteAsync;
            return AIFunctionFactory.Create(method: func,
                options: new AIFunctionFactoryOptions { Name = Name, Description = Description });
        }

        /// <summary>Reads, waits for, cancels or lists jobs of the calling agent.</summary>
        // WHY: MEAI awaits this task with ConfigureAwait(false) inside its binary; on WebGL the result must be
        // published with the host SynchronizationContext cleared (see MeaiToolTaskBridge).
        public Task<string> ExecuteAsync(
            [Description(description: JobDescription)]
            string job = "",
            [Description(description: WaitDescription)]
            int wait_seconds = 0,
            [Description(description: CancelDescription)]
            bool cancel = false,
            [Description(description: CursorDescription)]
            int cursor = 0,
            CancellationToken cancellationToken = default)
        {
            return MeaiToolTaskBridge.Publish(body: ExecuteBodyAsync(job: job, waitSeconds: wait_seconds,
                cancel: cancel, cursor: cursor, cancellationToken: cancellationToken));
        }

        private async Task<string> ExecuteBodyAsync(string job, int waitSeconds, bool cancel, int cursor,
            CancellationToken cancellationToken)
        {
            ToolJobRegistry registry = ToolJobScope.Registry;
            AgentSessionMember caller = ToolJobScope.Owner;
            if (registry == null || caller == null)
                return Error(message: "background jobs are not available in this context");

            string id = (job ?? "").Trim();
            if (cancel)
            {
                if (id.Length == 0) return Error(message: "cancel needs a job id");

                if (!registry.Cancel(caller: caller, id: id, refusal: out string refusal))
                    return Error(message: refusal);

                registry.TryGet(caller: caller, id: id, job: out ToolJobSnapshot cancelled, refusal: out _);
                string undo = cancelled?.Undo ?? "";
                return JsonConvert.SerializeObject(value: new
                    { job = id, status = "cancelled", result = undo.Length > 0 ? undo : null }, settings: Trim);
            }

            int wait = Math.Max(val1: 0, val2: Math.Min(val1: waitSeconds, val2: registry.Settings.MaxWaitSeconds));
            if (wait > 0 && _asyncMarshaler != null)
            {
                string answer = await WaitAsync(registry: registry, caller: caller, id: id, cursor: cursor,
                    seconds: wait, cancellationToken: cancellationToken);
                if (answer != null) return answer;
            }

            return id.Length == 0
                ? DescribeList(registry: registry, caller: caller)
                : Read(registry: registry, caller: caller, id: id, cursor: cursor);
        }

        /// <summary>Waits for job <paramref name="id"/> (any job of the caller when empty); null once the wait ran out.</summary>
        private async Task<string> WaitAsync(ToolJobRegistry registry, AgentSessionMember caller, string id,
            int cursor, int seconds, CancellationToken cancellationToken)
        {
            if (id.Length > 0 && !registry.TryGet(caller: caller, id: id, job: out _, refusal: out string refusal))
                return Error(message: refusal);

            HashSet<string> awaited = new(comparer: StringComparer.Ordinal);
            if (id.Length > 0)
                awaited.Add(item: id);
            else
                foreach (ToolJobSnapshot running in registry.List(caller: caller))
                    if (!running.IsOver)
                        awaited.Add(item: running.Id);

            if (awaited.Count == 0) return null;

            double deadline = registry.NowSeconds + seconds;
            using IDisposable awaiting = registry.Await(caller: caller, ids: awaited);
            while (true)
            {
                foreach (string awaitedId in awaited)
                    if (registry.TryGet(caller: caller, id: awaitedId, job: out ToolJobSnapshot snapshot,
                            refusal: out _) && snapshot.IsOver)
                        return Read(registry: registry, caller: caller, id: awaitedId,
                            cursor: string.Equals(a: awaitedId, b: id, comparisonType: StringComparison.Ordinal)
                                ? cursor
                                : 0);

                if (registry.HasWaitingLine(owner: caller))
                    return id.Length > 0
                        ? Read(registry: registry, caller: caller, id: id, cursor: cursor, news: true)
                        : DescribeList(registry: registry, caller: caller, news: true);

                if (registry.NowSeconds >= deadline) return null;

                await _asyncMarshaler.DelayAsync(milliseconds: WaitStepMilliseconds,
                    cancellationToken: cancellationToken);
            }
        }

        private static string Read(ToolJobRegistry registry, AgentSessionMember caller, string id, int cursor,
            bool news = false)
        {
            if (!registry.TryRead(caller: caller, id: id, cursor: cursor, job: out ToolJobSnapshot snapshot,
                    output: out IReadOnlyList<string> output, nextCursor: out int next, refusal: out string refusal))
                return Error(message: refusal);

            return JsonConvert.SerializeObject(value: new JobView
            {
                job = snapshot.Id,
                kind = snapshot.Kind,
                status = snapshot.StatusWord,
                progress = snapshot.IsOver ? null : snapshot.DescribeForAgent(),
                progress_version = snapshot.ProgressVersion,
                result = snapshot.State == ToolJobState.Succeeded ? snapshot.Result : null,
                error = snapshot.IsOver && snapshot.State != ToolJobState.Succeeded ? snapshot.Outcome : null,
                output = output.Count > 0 ? output : null,
                cursor = output.Count > 0 ? next : (int?)null,
                news = news ? "a new message is waiting for you" : null
            }, settings: Trim);
        }

        private static string DescribeList(ToolJobRegistry registry, AgentSessionMember caller, bool news = false)
        {
            List<string> lines = new();
            Dictionary<string, long> versions = new(comparer: StringComparer.Ordinal);
            foreach (ToolJobSnapshot job in registry.List(caller: caller))
            {
                lines.Add(item: job.DescribeForAgent());
                versions[key: job.Id + ":" + job.StatusWord] = job.ProgressVersion;
            }

            return JsonConvert.SerializeObject(value: new
            {
                jobs = lines,
                progress_versions = versions,
                news = news ? "a new message is waiting for you" : null
            }, settings: Trim);
        }

        private static string Error(string message)
        {
            return JsonConvert.SerializeObject(value: new { error = message });
        }

        private static readonly JsonSerializerSettings Trim = new() { NullValueHandling = NullValueHandling.Ignore };

        private sealed class JobView
        {
            public string job;
            public string kind;
            public string status;
            public string progress;
            public long progress_version;
            public string result;
            public string error;
            public IReadOnlyList<string> output;
            public int? cursor;
            public string news;
        }
    }
}
