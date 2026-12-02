using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Ai.SubAgents;
using CoreAI.Authority;

namespace CoreAI.Core.Tests.EditMode.SubAgents
{
    /// <summary>
    /// A scripted <see cref="IAiTaskResultService"/>: records every sub-agent request and the token it ran with,
    /// answers at once, holds runs until a test completes them, or runs a test-supplied body.
    /// </summary>
    internal sealed class ScriptedSubAgentRunner : IAiTaskResultService
    {
        private readonly object _lock = new();
        private int _active;

        public List<AiTaskRequest> Requests { get; } = new();

        public List<CancellationToken> Tokens { get; } = new();

        public List<TaskCompletionSource<LlmCompletionResult>> Held { get; } = new();

        public bool HoldRuns { get; set; }
        public bool UseTextFallback { get; set; }
        public bool SupportsSubAgentTokenBudget { get; set; } = true;
        public int BudgetPromptEstimate { get; set; } = 2;
        public int BudgetOutputLimit { get; set; } = 4;

        public Func<AiTaskRequest, CancellationToken, Task<LlmCompletionResult>> OnRun { get; set; }

        public int MaxActive { get; private set; }

        public int Active
        {
            get
            {
                lock (_lock)
                {
                    return _active;
                }
            }
        }

        public Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
            CancellationToken cancellationToken = default)
        {
            return task.SubAgentTokenBudget == null ? Dispatch(task: task, cancellationToken: cancellationToken) :
                DispatchReservedAsync(task: task, cancellationToken: cancellationToken);
        }

        private async Task<LlmCompletionResult> DispatchReservedAsync(AiTaskRequest task,
            CancellationToken cancellationToken)
        {
            SubAgentTokenBudget budget = task.SubAgentTokenBudget;
            long reservation = await budget.ReserveAsync(promptEstimate: BudgetPromptEstimate,
                maxOutputTokens: BudgetOutputLimit, cancellationToken: cancellationToken);
            LlmCompletionResult result = null;
            try
            {
                result = await Dispatch(task: task, cancellationToken: cancellationToken);
                return result;
            }
            finally
            {
                budget.Settle(reservation: reservation,
                    reportedUsage: OrchestrationBudgetLedger.ReportedStepTokens(result: result));
            }
        }

        private Task<LlmCompletionResult> Dispatch(AiTaskRequest task, CancellationToken cancellationToken)
        {
            if (task.FinishTask != null) task.FinishTask.UsesTextFallback = UseTextFallback;
            lock (_lock)
            {
                Requests.Add(item: task);
                Tokens.Add(item: cancellationToken);
                _active++;
                MaxActive = Math.Max(val1: MaxActive, val2: _active);
            }

            Task<LlmCompletionResult> work;
            if (OnRun != null)
            {
                work = OnRun(arg1: task, arg2: cancellationToken);
            }
            else if (HoldRuns)
            {
                TaskCompletionSource<LlmCompletionResult> held = new(creationOptions: TaskCreationOptions.None);
                cancellationToken.Register(() => held.TrySetCanceled(cancellationToken: cancellationToken));
                lock (_lock)
                {
                    Held.Add(item: held);
                }

                work = held.Task;
            }
            else
            {
                work = Task.FromResult(result: SubAgentTestSupport.Answer(content: "answer to: " + task.Hint));
            }

            return TrackAsync(task: task, work: work);
        }

        private async Task<LlmCompletionResult> TrackAsync(AiTaskRequest task, Task<LlmCompletionResult> work)
        {
            try
            {
                return SubAgentTestSupport.ApplyFinish(task: task, result: await work);
            }
            finally
            {
                lock (_lock)
                {
                    _active--;
                }
            }
        }
    }

    /// <summary>A host delay a test elapses by hand, recording every requested delay and its token.</summary>
    internal sealed class ManualDelayMarshaler : ILlmAsyncMarshaler
    {
        public List<(int Milliseconds, TaskCompletionSource<bool> Source, CancellationToken Token)> Delays { get; } =
            new();

        public Task<T> InvokeAsync<T>(Func<Task<T>> factory, CancellationToken cancellationToken)
        {
            return factory();
        }

        public Task DelayAsync(int milliseconds, CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> source = new(creationOptions: TaskCreationOptions.None);
            cancellationToken.Register(() => source.TrySetCanceled(cancellationToken: cancellationToken));
            Delays.Add(item: (milliseconds, source, cancellationToken));
            return source.Task;
        }

        public void ElapseAll()
        {
            foreach ((int Milliseconds, TaskCompletionSource<bool> Source, CancellationToken Token) delay in
                     Delays.ToArray())
                delay.Source.TrySetResult(result: true);
        }
    }

    /// <summary>Shared builders for the sub-agent fixtures.</summary>
    internal static class SubAgentTestSupport
    {
        public const string LeadTrace = "lead-trace";
        public const string LeadScope = "lead-scope";
        public const string ActorId = "player-1";
        private static readonly ConditionalWeakTable<LlmCompletionResult, ScriptedFinish> Finishes = new();

        public static LlmCompletionResult Answer(string content, int? totalTokens = null) =>
            Finish(done: true, report: content, remaining: "", blockedBy: "", totalTokens: totalTokens);

        public static LlmCompletionResult Incomplete(string remaining, string report = "", string blockedBy = "") =>
            Finish(done: false, report: report, remaining: remaining, blockedBy: blockedBy, totalTokens: null);

        public static string FinishReply(CapturingTransport transport, string report) =>
            transport.ToolCall(name: FinishTaskTool.ToolName, argumentsJson: JsonSerializer.Serialize(value: new
            {
                done = true,
                report
            }));

        public static LlmCompletionResult ProviderFinish(LlmCompletionRequest request, string report, int? totalTokens = null)
        {
            foreach (ILlmTool tool in request.Tools)
            {
                if (tool is not FinishTaskTool finish) continue;

                string response = finish.Submit(done: true, report: report);
                if (response != "{\"success\":true}") throw new InvalidOperationException(message: response);
                return ModelReply(content: "", totalTokens: totalTokens);
            }

            throw new InvalidOperationException(message: "The scripted provider did not receive finish_task.");
        }

        private static LlmCompletionResult Finish(bool done, string report, string remaining, string blockedBy,
            int? totalTokens)
        {
            LlmCompletionResult result = ModelReply(content: done ? report : remaining, totalTokens: totalTokens);
            Finishes.Add(key: result, value: new ScriptedFinish(done: done, report: report, remaining: remaining,
                blockedBy: blockedBy));
            return result;
        }

        internal static LlmCompletionResult ApplyFinish(AiTaskRequest task, LlmCompletionResult result)
        {
            if (task.FinishTask == null || result == null || !Finishes.TryGetValue(key: result, value: out ScriptedFinish finish))
                return result;

            if (task.FinishTask.UsesTextFallback)
                return ModelReply(content: finish.Done ? "DONE: " + finish.Report : "NOT DONE: " + finish.Remaining,
                    totalTokens: result.TotalTokens);

            string response = task.FinishTask.Submit(done: finish.Done, report: finish.Report,
                remaining: finish.Remaining, blocked_by: finish.BlockedBy);
            if (response != "{\"success\":true}")
                throw new InvalidOperationException(message: "Scripted finish_task failed: " + response);
            return result;
        }

        private sealed class ScriptedFinish
        {
            internal ScriptedFinish(bool done, string report, string remaining, string blockedBy)
            {
                Done = done;
                Report = report;
                Remaining = remaining;
                BlockedBy = blockedBy;
            }

            internal bool Done { get; }
            internal string Report { get; }
            internal string Remaining { get; }
            internal string BlockedBy { get; }
        }

        public static LlmCompletionResult ModelReply(string content, int? totalTokens = null)
        {
            return new LlmCompletionResult { Ok = true, Content = content, TotalTokens = totalTokens };
        }

        public static SubAgentDefinition Builder(
            int maxResultChars = SubAgentDefinition.DefaultMaxResultChars,
            TimeSpan? deadline = null)
        {
            return new SubAgentDefinition(
                id: "builder",
                roleId: "Builder",
                description: "Builds structures in the world.",
                allowedToolNames: new[] { "world_command" },
                routingProfileId: "fast",
                maxOutputTokens: 512,
                maxToolCallRoundtrips: 6,
                maxResultChars: maxResultChars,
                deadline: deadline,
                instructions: "Report what you built.");
        }

        public static SubAgentDefinition Scripter()
        {
            return new SubAgentDefinition(id: "scripter", roleId: "Agent",
                description: "Writes game logic in Lua.",
                allowedToolNames: new[] { "execute_lua", "get_mod_logs" });
        }

        public static ActorContext Actor()
        {
            return new LocalActorIdentityProvider(actorId: ActorId).GetActorContext(
                roleId: ExampleAgentRoleIds.Creator);
        }

        public static SubAgentParentContext Parent(string trace = LeadTrace, string scope = LeadScope)
        {
            return new SubAgentParentContext(leadRoleId: ExampleAgentRoleIds.Creator, leadTraceId: trace,
                leadCancellationScope: scope, actorContext: Actor(), priority: 3);
        }

        public static OrchestratorSession Session(
            IAiTaskResultService runner,
            OrchestratorModeOptions options = null,
            ILlmAsyncMarshaler marshaler = null,
            params SubAgentDefinition[] definitions)
        {
            SubAgentDefinition[] resolved = definitions == null || definitions.Length == 0
                ? new[] { Builder(), Scripter() }
                : definitions;
            return new OrchestratorSession(conversationId: "conversation-1",
                options: options ?? new OrchestratorModeOptions(),
                registry: new SubAgentRegistry(definitions: resolved), subAgentRunner: runner,
                asyncMarshaler: marshaler);
        }

        public static Task<SubAgentDelegationResult> Delegate(
            OrchestratorSession session,
            string task,
            string subAgent = "builder",
            string context = "",
            string taskId = "",
            CancellationToken cancellationToken = default)
        {
            return session.Delegator.DelegateAsync(request: new SubAgentDelegationRequest
            {
                SubAgentId = subAgent,
                Task = task,
                Context = context,
                TaskId = taskId
            }, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Awaits <paramref name="action"/> and returns the exception it must throw. Used instead of
        /// <c>Assert.ThrowsAsync</c>, which blocks the calling thread and deadlocks under the editor's
        /// synchronization context.
        /// </summary>
        public static async Task<TException> CaptureExceptionAsync<TException>(Func<Task> action)
            where TException : Exception
        {
            try
            {
                await action();
            }
            catch (TException expected)
            {
                return expected;
            }

            NUnit.Framework.Assert.Fail(
                message: "Expected " + typeof(TException).Name + ", but the operation completed without throwing.");
            return null;
        }

        /// <summary>Yields until <paramref name="condition"/> holds; the bound turns a missed wake-up into a failure.</summary>
        public static async Task<bool> EventuallyAsync(Func<bool> condition, int maxYields = 500)
        {
            for (int i = 0; i < maxYields; i++)
            {
                if (condition()) return true;

                await Task.Yield();
            }

            return condition();
        }

        /// <summary>The text of an AIFunction result, whether the binder returned a string or a JSON string element.</summary>
        public static string AsText(object raw)
        {
            if (raw is JsonElement element)
                return element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();

            return raw?.ToString() ?? "";
        }
    }
}
