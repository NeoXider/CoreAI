using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using CoreAI.Authority;
using CoreAI.Logging;


namespace CoreAI.Ai
{
    /// <summary>
    /// Adds per-actor fair queueing, concurrency limits, and cancellation scopes around an orchestrator.
    /// </summary>
    public sealed class QueuedAiOrchestrator : IAiOrchestrationService, IAiTaskResultService, IAiActorContextResolver,
        IScopedAiTaskCancellation, IRoleAiTaskCancellation, IActorAiTaskCancellation, IActorScopedAiTaskCancellation,
        IAgentMemoryScopeProviderSource, IDisposable
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        private const TaskCreationOptions CompletionOptions = TaskCreationOptions.None;
#else
        private const TaskCreationOptions CompletionOptions = TaskCreationOptions.RunContinuationsAsynchronously;
#endif

        private readonly IAiOrchestrationService _inner;
        private readonly IAiActorContextResolver _actorContextResolver;
        private readonly IUnstartedAiTurnRecorder _unstartedTurnRecorder;
        private readonly IAgentMemoryScopeProvider _scopeProvider;
        private readonly AiOrchestrationQueueOptions _options;
        private readonly int _maxPending;
        private readonly int _maxBufferedStreamChunks;
        private readonly int _maxBufferedStreamBytes;

        // WHY: BUG-1 fix: single lock for both queue and scope operations to eliminate deadlock risk.
        // Previously _scopeLock was nested inside _queueLock in some paths but taken independently
        // in ReleaseScopeToken, creating an inconsistent lock ordering hazard.
        private readonly object _lock = new();
        private readonly List<WorkItem> _pending = new();
        private readonly List<StreamWorkItem> _streamPending = new();
        private readonly Dictionary<string, ActorQueueState> _actorQueues = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, ScopeEntry> _scopeTokens = new(comparer: StringComparer.Ordinal);
        private readonly HashSet<WorkItem> _workItems = new();
        private readonly HashSet<StreamWorkItem> _streamWorkItems = new();
        private List<(long ClaimOrdinal, string ActorId)> _admissionClaimsForTests;

        // WHY: F-10: cancelled on Dispose() so in-flight work observes teardown even though its own
        // caller/scope token was never cancelled. Never disposed (only Cancel()'d): work already
        // reading its .Token racing with a Dispose()-time Dispose() call would risk ObjectDisposedException;
        // an unreferenced, timer-less CTS is reclaimed by GC once this orchestrator is collected.
        private readonly CancellationTokenSource _lifetimeCts = new();

        private static readonly IComparer<WorkItem> WorkItemComparer =
            Comparer<WorkItem>.Create(comparison: CompareWorkItems);

        private static readonly IComparer<StreamWorkItem> StreamWorkItemComparer =
            Comparer<StreamWorkItem>.Create(comparison: CompareStreamWorkItems);

        private int _inFlight;
        private long _fairDispatchOrdinal;
        private long _nextSequence;
        private volatile bool _disposed;

        /// <param name="inner">The inner value.</param>
        /// <param name="options">The options value.</param>
        public QueuedAiOrchestrator(
            IAiOrchestrationService inner,
            AiOrchestrationQueueOptions options,
            IAgentMemoryScopeProvider scopeProvider = null)
        {
            _inner = inner ?? throw new ArgumentNullException(paramName: nameof(inner));
            _actorContextResolver = inner as IAiActorContextResolver;
            _unstartedTurnRecorder = inner as IUnstartedAiTurnRecorder;
            _scopeProvider = scopeProvider ?? AgentMemoryScopeKey.ResolveKnownProvider(candidate: inner);
            _options = options ?? new AiOrchestrationQueueOptions();
            int maxPending = options?.MaxPending ?? 64;
            _maxPending = maxPending < 1 ? 1 : maxPending;
            _maxBufferedStreamChunks = options?.MaxBufferedStreamChunks ?? 64;
            _maxBufferedStreamBytes = options?.MaxBufferedStreamBytes ?? 1024 * 1024;
            if (_maxBufferedStreamChunks <= 0)
                throw new ArgumentOutOfRangeException(paramName: nameof(options),
                    message: "Stream chunk budget must be positive.");
            if (_maxBufferedStreamBytes <= 0)
                throw new ArgumentOutOfRangeException(paramName: nameof(options),
                    message: "Stream byte budget must be positive.");
        }

        /// <summary>The configured maximum number of concurrent provider calls.</summary>
        public int MaxConcurrent => _options.MaxConcurrent < 0 ? 0 : _options.MaxConcurrent;

        /// <summary>The running cap: <see cref="MaxConcurrent"/>, or no cap for 0.</summary>
        private int ConcurrencyLimit => MaxConcurrent == 0 ? int.MaxValue : MaxConcurrent;

        /// <summary>The configured maximum number of pending requests.</summary>
        public int MaxPending => _maxPending;

        /// <inheritdoc />
        public bool TryGetMemoryScopeProvider(out IAgentMemoryScopeProvider provider)
        {
            provider = _scopeProvider;
            return provider != null;
        }

        /// <summary>
        /// Maximum number of other actor admissions that can occur while an admitted actor remains pending.
        /// </summary>
        public long MaximumActorBypasses => (long)_maxPending + (MaxConcurrent == 0 ? 1 : MaxConcurrent) - 1L;

        /// <summary>Enables authoritative claim-order capture for friend test assemblies.</summary>
        internal void EnableAdmissionClaimTrackingForTests()
        {
            lock (_lock)
            {
                if (_fairDispatchOrdinal != 0)
                    throw new InvalidOperationException(
                        message: "Admission claim tracking must be enabled before the first claim.");

                _admissionClaimsForTests ??= new List<(long ClaimOrdinal, string ActorId)>();
            }
        }

        /// <summary>Returns a read-only-by-copy snapshot of claims recorded under the admission lock.</summary>
        internal (long ClaimOrdinal, string ActorId)[] GetAdmissionClaimSnapshotForTests()
        {
            lock (_lock)
            {
                if (_admissionClaimsForTests == null)
                    throw new InvalidOperationException(message: "Admission claim tracking is not enabled.");

                return _admissionClaimsForTests.ToArray();
            }
        }

        internal (int BufferedChunks, long BufferedBytes, bool HasOversizedChunk)[]
            GetStreamingBufferSnapshotsForTests()
        {
            lock (_lock)
            {
                List<(int BufferedChunks, long BufferedBytes, bool HasOversizedChunk)> snapshots = new();
                foreach (StreamWorkItem work in _streamWorkItems)
                    snapshots.Add(item: work.Queue.Snapshot());
                return snapshots.ToArray();
            }
        }

        /// <inheritdoc />
        public ActorContext ResolveActorContext(AiTaskRequest task)
        {
            ActorContext? actorContext = CaptureActorContext(task: task);
            if (!actorContext.HasValue)
                throw new InvalidOperationException(
                    message:
                    "Queued AI orchestration requires an actor-aware inner service or an explicit actor context.");

            return actorContext.Value;
        }

        /// <inheritdoc />
        public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
        {
            return EnqueueTask(task: task, typedResult: false, cancellationToken: cancellationToken).Tcs.Task;
        }

        /// <inheritdoc />
        /// <remarks>
        /// WHY not queued: a compaction is not a turn and must not wait behind a long one; the inner orchestrator
        /// serializes compactions of one conversation itself, and a turn that runs beside one keeps the request it
        /// built (the checkpoint's compare-and-save tells the later writer it lost).
        /// </remarks>
        public Task<ConversationCompactionResult> CompactConversationAsync(ConversationCompactionRequest request,
            CancellationToken cancellationToken = default)
        {
            return _inner.CompactConversationAsync(request: request, cancellationToken: cancellationToken);
        }

        /// <inheritdoc />
        public bool SupportsTaskResults => _inner is IAiTaskResultService typed && typed.SupportsTaskResults;

        /// <inheritdoc />
        public bool SupportsSubAgentTokenBudget => _inner is IAiTaskResultService typed && typed.SupportsSubAgentTokenBudget;

        /// <inheritdoc />
        public Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
            CancellationToken cancellationToken = default)
        {
            if (!SupportsTaskResults)
                throw new NotSupportedException(message: "The inner orchestrator does not expose typed task results.");
            return EnqueueTask(task: task, typedResult: true, cancellationToken: cancellationToken).TypedTcs.Task;
        }

        private WorkItem EnqueueTask(AiTaskRequest task, bool typedResult, CancellationToken cancellationToken)
        {
            if (_disposed) throw new ObjectDisposedException(objectName: nameof(QueuedAiOrchestrator));

            AiTaskRequest effectiveTask = task ?? new AiTaskRequest();
            ActorContext? actorContext = CaptureActorContext(task: effectiveTask);
            effectiveTask = effectiveTask.Clone();
            (_inner as AiOrchestrator)?.BindWorldHistory(task: effectiveTask);
            WorkItem work = new()
            {
                Task = effectiveTask,
                RoleId = NormalizeRoleId(roleId: effectiveTask.RoleId),
                OuterCt = cancellationToken,
                Tcs = typedResult
                    ? null
                    : new TaskCompletionSource<string>(
                        creationOptions: CompletionOptions),
                TypedTcs = typedResult
                    ? new TaskCompletionSource<LlmCompletionResult>(
                        creationOptions: CompletionOptions)
                    : null,
                Priority = effectiveTask.Priority,
                Sequence = NextSequence(),
                ActorContext = actorContext,
                ActorId = ResolveAdmissionActorId(actorContext: actorContext),
                ToolJournal = ToolCallJournalScope.Current,
                MemoryScope = actorContext.HasValue
                    ? actorContext.Value.MemoryScope
                    : CaptureMemoryScope(roleId: effectiveTask.RoleId),
                HasCapturedMemoryScope = _scopeProvider != null
            };

            if (cancellationToken.IsCancellationRequested)
            {
                RecordUnstartedTurn(work: work, outcome: "pre-cancelled");
                work.TrySetCanceled(token: cancellationToken);
                return work;
            }

            if (cancellationToken.CanBeCanceled)
                work.PendingCancellation = cancellationToken.Register(() => CancelPending(work: work));

            Enqueue(work: work);

            return work;
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
            AiTaskRequest task,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            if (_disposed) throw new ObjectDisposedException(objectName: nameof(QueuedAiOrchestrator));

            AsyncChunkQueue queue = new(maxChunks: _maxBufferedStreamChunks, maxBytes: _maxBufferedStreamBytes);
            CancellationTokenSource consumerCancellation = new();
            AiTaskRequest effectiveTask = task ?? new AiTaskRequest();
            ActorContext? actorContext = CaptureActorContext(task: effectiveTask);
            effectiveTask = effectiveTask.Clone();
            (_inner as AiOrchestrator)?.BindWorldHistory(task: effectiveTask);

            StreamWorkItem work = new()
            {
                Task = effectiveTask,
                RoleId = NormalizeRoleId(roleId: effectiveTask.RoleId),
                OuterCt = cancellationToken,
                Queue = queue,
                ConsumerCancellation = consumerCancellation,
                Priority = effectiveTask.Priority,
                Sequence = NextSequence(),
                ActorContext = actorContext,
                ActorId = ResolveAdmissionActorId(actorContext: actorContext),
                ToolJournal = ToolCallJournalScope.Current,
                MemoryScope = actorContext.HasValue
                    ? actorContext.Value.MemoryScope
                    : CaptureMemoryScope(roleId: effectiveTask.RoleId),
                HasCapturedMemoryScope = _scopeProvider != null
            };

            if (cancellationToken.IsCancellationRequested)
            {
                RecordUnstartedTurn(work: work, outcome: "pre-cancelled stream");
                yield return new LlmStreamChunk
                {
                    IsDone = true,
                    Error = "cancelled",
                    ErrorCode = LlmErrorCode.Cancelled
                };
                yield break;
            }

            if (cancellationToken.CanBeCanceled)
                work.PendingCancellation = cancellationToken.Register(() => CancelPending(work: work));

            Enqueue(work: work);

            if (queue.IsCompleted)
            {
                foreach (LlmStreamChunk chunk in queue.DrainSync()) yield return chunk;

                yield break;
            }

            try
            {
                // WHY: Drain with CancellationToken.None on purpose: when the caller cancels, the producer
                // observes it, writes the terminal "cancelled" chunk and completes the queue, and the
                // consumer must deliver that terminal chunk rather than bail out early. Consumer
                // abandonment (break without cancelling) is handled by the finally below.
                await foreach (LlmStreamChunk chunk in ReadStreamingQueue(queue: queue)) yield return chunk;
            }
            finally
            {
                // WHY: Consumer finished or abandoned enumeration (e.g. broke out of the await foreach without
                // cancelling its own token). Signal the producer so it stops draining the inner LLM stream
                // while waiting for reader capacity instead of running silently to completion. Intentionally not
                // disposed: a producer that starts after this point still links to its token, and a CTS
                // with no timer and no allocated WaitHandle is reclaimed by GC once unreferenced. Nothing
                // disposes consumerCancellation, so Cancel() cannot throw ObjectDisposedException here.
                SafeCancel(cts: consumerCancellation);
                CancelPending(work: work);
            }
        }

        /// <summary>
        /// Claims free concurrency slots under <see cref="_lock"/>, then starts the claimed work
        /// <b>after</b> the lock is released. Never call this while already holding <see cref="_lock"/>.
        /// </summary>
        /// <remarks>
        /// WHY: Starting work inside the lock ran <see cref="RunOneAsync"/> synchronously up to (and, for an
        /// inner service that completes synchronously, past) its first await while the lock was held. Its
        /// first statement disposes the pending-cancellation registration, which blocks until a concurrently
        /// running <c>CancelPending</c> callback returns - and that callback waits for this very lock, so the
        /// two wedged each other permanently. Slots are claimed (<c>_inFlight++</c>) before the release, so
        /// the concurrency limit still holds while the start is in flight.
        /// </remarks>
        private void Pump()
        {
            List<WorkItem> readyTasks = null;
            List<StreamWorkItem> readyStreams = null;

            lock (_lock)
            {
                while (_inFlight < ConcurrencyLimit)
                {
                    string actorId = SelectNextActorIdLocked();
                    if (actorId == null) break;

                    int taskIndex = FindNextTaskIndexLocked(actorId: actorId);
                    int streamIndex = FindNextStreamIndexLocked(actorId: actorId);
                    bool hasTask = taskIndex >= 0;
                    bool hasStream = streamIndex >= 0;
                    if (hasTask && (!hasStream || ComesBefore(task: _pending[index: taskIndex],
                            stream: _streamPending[index: streamIndex])))
                    {
                        WorkItem w = _pending[index: taskIndex];
                        _pending.RemoveAt(index: taskIndex);
                        MarkActorDispatchedLocked(actorId: actorId);
                        readyTasks ??= new List<WorkItem>();
                        readyTasks.Add(item: w);
                        continue;
                    }

                    StreamWorkItem sw = _streamPending[index: streamIndex];
                    _streamPending.RemoveAt(index: streamIndex);
                    MarkActorDispatchedLocked(actorId: actorId);
                    readyStreams ??= new List<StreamWorkItem>();
                    readyStreams.Add(item: sw);
                }
            }

            if (readyTasks != null)
                foreach (WorkItem w in readyTasks)
                    _ = RunOneAsync(w: w);

            if (readyStreams != null)
                foreach (StreamWorkItem sw in readyStreams)
                    _ = RunOneStreamingAsync(w: sw);
        }

        private string SelectNextActorIdLocked()
        {
            ActorQueueState selected = null;
            foreach (ActorQueueState candidate in _actorQueues.Values)
            {
                if (candidate.PendingCount == 0 || !ComesBefore(candidate: candidate, selected: selected)) continue;

                selected = candidate;
            }

            return selected?.ActorId;
        }

        private static bool ComesBefore(ActorQueueState candidate, ActorQueueState selected)
        {
            if (selected == null) return true;

            if (candidate.LastDispatchOrdinal != selected.LastDispatchOrdinal)
                return candidate.LastDispatchOrdinal < selected.LastDispatchOrdinal;

            if (candidate.HasBeenDispatched != selected.HasBeenDispatched) return !candidate.HasBeenDispatched;

            return candidate.ActivationSequence < selected.ActivationSequence;
        }

        private int FindNextTaskIndexLocked(string actorId)
        {
            for (int index = 0; index < _pending.Count; index++)
                if (string.Equals(a: _pending[index: index].ActorId, b: actorId,
                        comparisonType: StringComparison.Ordinal))
                    return index;

            return -1;
        }

        private int FindNextStreamIndexLocked(string actorId)
        {
            for (int index = 0; index < _streamPending.Count; index++)
                if (string.Equals(a: _streamPending[index: index].ActorId, b: actorId,
                        comparisonType: StringComparison.Ordinal))
                    return index;

            return -1;
        }

        private void MarkActorDispatchedLocked(string actorId)
        {
            ActorQueueState state = _actorQueues[key: actorId];
            state.PendingCount--;
            state.InFlightCount++;
            state.HasBeenDispatched = true;
            long claimOrdinal = ++_fairDispatchOrdinal;
            state.LastDispatchOrdinal = claimOrdinal;
            _admissionClaimsForTests?.Add(item: (claimOrdinal, actorId));
            _inFlight++;
        }

        private void ReleaseActorDispatchLocked(string actorId)
        {
            _inFlight--;
            if (!_actorQueues.TryGetValue(key: actorId, value: out ActorQueueState state)) return;

            state.InFlightCount--;
            RemoveIdleActorLocked(state: state);
        }

        private async Task RunOneAsync(WorkItem w)
        {
            // WHY: This blocks until a concurrently running CancelPending callback returns, and that
            // callback waits for _lock - so this method must never be started while _lock is held.
            // See Pump().
            w.PendingCancellation.Dispose();
            CancellationTokenSource linkedCts = null;
            CancellationToken token = CancellationToken.None;
            try
            {
                // WHY: Pump may run from another request's completion with a live or retired tool journal.
                using (ToolCallJournalScope.Enter(journal: w.ToolJournal))
                using (ToolCallJournalScope.EnterCall(call: null))
                using (AiCancellationAttributionContext.Push(attribution: w.CancellationAttribution))
                using (EnterMemoryScope(actorContext: w.ActorContext, scope: w.MemoryScope,
                           hasCapturedScope: w.HasCapturedMemoryScope))
                {
                    CancellationToken baseToken = w.ScopeCancellation?.Token ?? w.OuterCt;
                    // WHY: Link the orchestrator's lifetime signal so Dispose() cancels in-flight work even
                    // when neither the caller nor the cancellation scope token was ever cancelled.
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token1: baseToken,
                        token2: _lifetimeCts.Token);
                    token = linkedCts.Token;
                    if (token.IsCancellationRequested || w.OuterCt.IsCancellationRequested)
                    {
                        // WHY: Pump already removed the item, so CancelPending can no longer own persistence.
                        // Finish it here before inner starts; if cancellation arrives after this check, inner is
                        // always invoked and owns the normal per-invocation teardown instead.
                        RecordUnstartedTurn(work: w, outcome: "cancelled after queue claim");
                        w.TrySetCanceled(token: w.OuterCt.IsCancellationRequested ? w.OuterCt : token);
                        return;
                    }

                    // WHY: WebGL player: keep continuation on Unity SynchronizationContext.
                    // ConfigureAwait(false) on single-threaded IL2CPP queues to TaskScheduler.Default
                    object result;
                    if (w.TypedResult)
                    {
                        IAiTaskResultService typed = (IAiTaskResultService)_inner;
#if UNITY_WEBGL && !UNITY_EDITOR
                        result = await typed.RunTaskResultAsync(w.Task, token);
#else
                        result = await typed.RunTaskResultAsync(task: w.Task, cancellationToken: token)
                            .ConfigureAwait(continueOnCapturedContext: false);
#endif
                    }
                    else
                    {
#if UNITY_WEBGL && !UNITY_EDITOR
                        result = await _inner.RunTaskAsync(w.Task, token);
#else
                        result = await _inner.RunTaskAsync(task: w.Task, cancellationToken: token)
                            .ConfigureAwait(continueOnCapturedContext: false);
#endif
                    }

                    w.TrySetResult(result: result);
                }
            }
            // WHY: A library timeout derives from OperationCanceledException, but it is NOT a cancellation:
            // nobody (neither the learner, nor the scope, nor Dispose) asked to stop the turn. Collapsing
            // it into TrySetCanceled() handed the caller a bare TaskCanceledException, and the presentation
            // told the child "the request was stopped" - i.e. that they themselves had interrupted the
            // teacher's answer.
            catch (Exception ex) when (TryFindLibraryTimeout(ex: ex, token: token,
                                           timeout: out LlmOperationTimeoutException timeout))
            {
                w.TrySetException(error: timeout);
            }
            catch (Exception ex) when (IsCancellationLike(ex: ex, token: token))
            {
                w.TrySetCanceled();
            }
            catch (Exception ex)
            {
                w.TrySetException(error: ex);
            }
            finally
            {
                linkedCts?.Dispose();
                ReleaseWork(work: w);

                lock (_lock)
                {
                    ReleaseActorDispatchLocked(actorId: w.ActorId);
                }

                Pump();
            }
        }

        private async Task RunOneStreamingAsync(StreamWorkItem w)
        {
            // WHY: Blocking dispose - see RunOneAsync. This method must never be started under _lock.
            w.PendingCancellation.Dispose();
            CancellationTokenSource linkedCts = null;
            CancellationToken token = CancellationToken.None;
            LlmStreamChunk undeliveredChunk = null;
            bool terminalWritten = false;
            try
            {
                using (ToolCallJournalScope.Enter(journal: w.ToolJournal))
                using (ToolCallJournalScope.EnterCall(call: null))
                using (AiCancellationAttributionContext.Push(attribution: w.CancellationAttribution))
                using (EnterMemoryScope(actorContext: w.ActorContext, scope: w.MemoryScope,
                           hasCapturedScope: w.HasCapturedMemoryScope))
                {
                    CancellationToken baseToken = w.ScopeCancellation?.Token ?? w.OuterCt;
                    // WHY: Always link the lifetime signal (Dispose() teardown) and, when present, the
                    // consumer-abandonment signal so breaking enumeration without cancelling the caller
                    // token still stops the inner stream.
                    linkedCts = w.ConsumerCancellation != null
                        ? CancellationTokenSource.CreateLinkedTokenSource(
                            baseToken, w.ConsumerCancellation.Token, _lifetimeCts.Token)
                        : CancellationTokenSource.CreateLinkedTokenSource(token1: baseToken,
                            token2: _lifetimeCts.Token);
                    token = linkedCts.Token;

                    if (token.IsCancellationRequested || w.OuterCt.IsCancellationRequested)
                    {
                        RecordUnstartedTurn(work: w, outcome: "stream cancelled after queue claim");
                        w.Queue.Complete(terminal: new LlmStreamChunk
                        {
                            IsDone = true,
                            Error = "cancelled",
                            ErrorCode = LlmErrorCode.Cancelled
                        });

                        return;
                    }

                    await foreach (LlmStreamChunk chunk in _inner.RunStreamingAsync(task: w.Task,
                                       cancellationToken: token))
                    {
                        undeliveredChunk = chunk;
                        await w.Queue.WriteAsync(chunk: chunk, cancellationToken: token);
                        undeliveredChunk = null;
                        if (chunk?.IsDone == true) terminalWritten = true;
                    }

                    w.Queue.Complete();
                }
            }
            // WHY: See RunOneAsync - a library timeout stays a timeout, not "the learner stopped the answer".
            catch (Exception ex) when (TryFindLibraryTimeout(ex: ex, token: token,
                                           timeout: out LlmOperationTimeoutException timeout))
            {
                CompleteStreamFailure(work: w, failure: new LlmStreamChunk
                {
                    IsDone = true,
                    Error = timeout.Message,
                    ErrorCode = LlmErrorCode.Timeout
                }, undelivered: undeliveredChunk, terminalWritten: terminalWritten);
            }
            catch (Exception ex) when (IsCancellationLike(ex: ex, token: token))
            {
                CompleteStreamFailure(work: w, failure: new LlmStreamChunk
                {
                    IsDone = true,
                    Error = "cancelled",
                    ErrorCode = LlmErrorCode.Cancelled
                }, undelivered: undeliveredChunk, terminalWritten: terminalWritten);
            }
            catch (Exception ex)
            {
                // WHY: The full reason goes to the log; what goes to the chat is a typed code and a
                // player-facing phrase. A terminal chunk with Error = ex.Message and ErrorCode = None
                // showed the child the text of an internal exception as the teacher's reply: the consumer
                // picks its banner by the code, and None belongs to no unavailability category.
                Log.Instance.Error(
                    message: $"[QueuedAiOrchestrator] Stream for actor '{w.ActorId}' failed: {ex}",
                    tag: LogTag.Llm);
                CompleteStreamFailure(work: w, failure: DescribeStreamFailure(ex: ex), undelivered: undeliveredChunk,
                    terminalWritten: terminalWritten);
            }
            finally
            {
                linkedCts?.Dispose();
                ReleaseWork(work: w);

                lock (_lock)
                {
                    ReleaseActorDispatchLocked(actorId: w.ActorId);
                }

                Pump();
            }
        }

        private static void CompleteStreamFailure(StreamWorkItem work, LlmStreamChunk failure,
            LlmStreamChunk undelivered, bool terminalWritten)
        {
            if (terminalWritten)
            {
                work.Queue.Complete();
                return;
            }

            if (undelivered != null)
            {
                // WHY: A write waiting for capacity still owns upstream evidence. Preserve that one
                // item in the final outcome so cancellation cannot erase an already executed effect.
                LlmStreamChunk retained = undelivered.WithError(error: failure.Error, errorCode: failure.ErrorCode);
                retained.IsDone = true;
                retained.HttpStatus = failure.HttpStatus ?? retained.HttpStatus;
                retained.RetryAfterSeconds = failure.RetryAfterSeconds ?? retained.RetryAfterSeconds;
                failure = retained;
            }

            work.Queue.Complete(terminal: failure);
        }

        private sealed class WorkItem
        {
            public AiTaskRequest Task;
            public string RoleId;
            public CancellationToken OuterCt;
            public TaskCompletionSource<string> Tcs;
            public TaskCompletionSource<LlmCompletionResult> TypedTcs;
            public bool TypedResult => TypedTcs != null;

            public void TrySetResult(object result)
            {
                if (TypedTcs != null) TypedTcs.TrySetResult(result: (LlmCompletionResult)result);
                else Tcs.TrySetResult(result: (string)result);
            }

            public void TrySetCanceled(CancellationToken token = default)
            {
                if (TypedTcs != null) TypedTcs.TrySetCanceled(cancellationToken: token);
                else Tcs.TrySetCanceled(cancellationToken: token);
            }

            public void TrySetException(Exception error)
            {
                if (TypedTcs != null) TypedTcs.TrySetException(exception: error);
                else Tcs.TrySetException(exception: error);
            }

            public int Priority;
            public long Sequence;
            public CancellationTokenRegistration PendingCancellation;
            public string ScopeKey;
            public CancellationTokenSource ScopeCancellation;
            public ActorContext? ActorContext;
            public string ActorId;
            public IToolCallJournal ToolJournal;
            public AgentMemoryScope MemoryScope;
            public bool HasCapturedMemoryScope;
            public int UnstartedPersistenceAttempted;
            public readonly AiCancellationAttribution CancellationAttribution = new();
        }

        private sealed class StreamWorkItem
        {
            public AiTaskRequest Task;
            public string RoleId;
            public CancellationToken OuterCt;
            public AsyncChunkQueue Queue;
            public int Priority;
            public long Sequence;
            public CancellationTokenRegistration PendingCancellation;
            public string ScopeKey;
            public CancellationTokenSource ScopeCancellation;
            public ActorContext? ActorContext;
            public string ActorId;
            public IToolCallJournal ToolJournal;
            public AgentMemoryScope MemoryScope;
            public bool HasCapturedMemoryScope;
            public int UnstartedPersistenceAttempted;
            public readonly AiCancellationAttribution CancellationAttribution = new();

            // WHY: Cancelled by the public RunStreamingAsync iterator's finally when the consumer stops
            // enumerating (including an early break that does not cancel its own token). The producer
            // links its inner-stream token to this so it stops draining instead of running off-screen.
            public CancellationTokenSource ConsumerCancellation;
        }

        private sealed class ActorQueueState
        {
            public string ActorId;
            public long ActivationSequence;
            public long LastDispatchOrdinal;
            public bool HasBeenDispatched;
            public int PendingCount;
            public int InFlightCount;
        }

        private sealed class ScopeEntry
        {
            public string CancellationScope;
            public string RoleId;
            public ActorContext? ActorContext;
            public CancellationTokenSource Cancellation;
            public AiCancellationAttribution CancellationAttribution;
        }

        /// <inheritdoc />
        public void CancelTasks(string cancellationScope)
        {
            if (string.IsNullOrWhiteSpace(value: cancellationScope)) return;

            CancelScopeKeys(
                scopeKeys: ResolveCurrentScopeKeys(cancellationScope: cancellationScope.Trim(), roleId: null));
        }

        /// <inheritdoc />
        public void CancelTasks(string cancellationScope, string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: cancellationScope)) return;

            CancelScopeKeys(scopeKeys: ResolveCurrentScopeKeys(
                cancellationScope: cancellationScope.Trim(),
                roleId: NormalizeRoleId(roleId: roleId)));
        }

        /// <summary>Cancels every admitted request for a role across actor sessions and memory partitions.</summary>
        public void CancelRoleTasks(string roleId)
        {
            if (string.IsNullOrWhiteSpace(value: roleId)) return;

            string normalizedRoleId = NormalizeRoleId(roleId: roleId);
            CancelMatchingWork(
                work => string.Equals(a: work.RoleId, b: normalizedRoleId, comparisonType: StringComparison.Ordinal),
                work => string.Equals(a: work.RoleId, b: normalizedRoleId, comparisonType: StringComparison.Ordinal));
        }

        /// <inheritdoc />
        public void CancelActorTasks(ActorContext actorContext, string roleId = null)
        {
            CancelActorWork(actorContext: actorContext, roleId: roleId, cancellationScope: null);
        }

        /// <inheritdoc />
        public void CancelActorScope(ActorContext actorContext, string roleId, string cancellationScope)
        {
            if (string.IsNullOrWhiteSpace(value: cancellationScope)) return;
            CancelActorWork(actorContext: actorContext, roleId: roleId, cancellationScope: cancellationScope.Trim());
        }

        private void CancelActorWork(ActorContext actorContext, string roleId, string cancellationScope)
        {
            actorContext.AssertTrusted();
            string normalizedRoleId = roleId == null ? null : NormalizeRoleId(roleId: roleId);

            bool Matches(ActorContext? candidate, string candidateRole, string candidateScope)
            {
                return candidate.HasValue &&
                       (cancellationScope == null || string.Equals(a: cancellationScope, b: candidateScope,
                           comparisonType: StringComparison.Ordinal)) &&
                       string.Equals(a: candidate.Value.ActorId, b: actorContext.ActorId,
                           comparisonType: StringComparison.Ordinal) &&
                       string.Equals(a: candidate.Value.SessionId, b: actorContext.SessionId,
                           comparisonType: StringComparison.Ordinal) &&
                       (normalizedRoleId == null ||
                        string.Equals(a: candidateRole, b: normalizedRoleId, comparisonType: StringComparison.Ordinal));
            }

            CancelMatchingWork(work => Matches(candidate: work.ActorContext, candidateRole: work.RoleId,
                    candidateScope: work.Task.CancellationScope?.Trim()),
                work => Matches(candidate: work.ActorContext, candidateRole: work.RoleId,
                    candidateScope: work.Task.CancellationScope?.Trim()));
        }

        private void CancelMatchingWork(Func<WorkItem, bool> taskMatch, Func<StreamWorkItem, bool> streamMatch)
        {
            List<WorkItem> removedPending;
            List<StreamWorkItem> removedStreams;
            HashSet<CancellationTokenSource> toCancel = new();
            lock (_lock)
            {
                foreach (WorkItem work in _workItems)
                    if (taskMatch(arg: work))
                        toCancel.Add(item: work.ScopeCancellation);
                foreach (StreamWorkItem work in _streamWorkItems)
                    if (streamMatch(arg: work))
                        toCancel.Add(item: work.ScopeCancellation);
                removedPending = _pending.FindAll(work => taskMatch(arg: work));
                removedStreams = _streamPending.FindAll(work => streamMatch(arg: work));
                _pending.RemoveAll(work => taskMatch(arg: work));
                _streamPending.RemoveAll(work => streamMatch(arg: work));
                foreach (WorkItem work in removedPending) RemovePendingActorLocked(actorId: work.ActorId);
                foreach (StreamWorkItem work in removedStreams) RemovePendingActorLocked(actorId: work.ActorId);
                List<string> scopeKeys = new();
                foreach (KeyValuePair<string, ScopeEntry> pair in _scopeTokens)
                    if (toCancel.Contains(item: pair.Value.Cancellation))
                        scopeKeys.Add(item: pair.Key);
                foreach (string scopeKey in scopeKeys) _scopeTokens.Remove(key: scopeKey);
            }

            try
            {
                CancelRemovedPending(removedPending: removedPending, removedStreamPending: removedStreams);
                foreach (CancellationTokenSource cancellation in toCancel) SafeCancel(cts: cancellation);
            }
            finally
            {
                Pump();
            }
        }

        private List<string> ResolveCurrentScopeKeys(string cancellationScope, string roleId)
        {
            List<KeyValuePair<string, ScopeEntry>> candidates = new();
            lock (_lock)
            {
                foreach (KeyValuePair<string, ScopeEntry> pair in _scopeTokens)
                    if ((string.Equals(
                             a: pair.Value.CancellationScope,
                             b: cancellationScope,
                             comparisonType: StringComparison.Ordinal) ||
                         (pair.Value.ActorContext.HasValue && string.Equals(a: pair.Value.ActorContext.Value.SessionId,
                             b: cancellationScope, comparisonType: StringComparison.Ordinal))) &&
                        (roleId == null || string.Equals(a: pair.Value.RoleId, b: roleId,
                            comparisonType: StringComparison.Ordinal)))
                        candidates.Add(item: pair);
            }

            List<string> currentScopeKeys = new();
            foreach (KeyValuePair<string, ScopeEntry> pair in candidates)
            {
                if (pair.Value.ActorContext.HasValue)
                {
                    currentScopeKeys.Add(item: pair.Key);
                    continue;
                }

                AgentMemoryScope currentScope = CaptureMemoryScope(roleId: pair.Value.RoleId);
                string currentKey = ResolveLegacyCancellationScopeKey(
                    cancellationScope: cancellationScope,
                    roleId: pair.Value.RoleId,
                    memoryScope: currentScope);
                if (string.Equals(a: pair.Key, b: currentKey, comparisonType: StringComparison.Ordinal))
                    currentScopeKeys.Add(item: pair.Key);
            }

            return currentScopeKeys;
        }

        private void CancelScopeKeys(IReadOnlyCollection<string> scopeKeys)
        {
            if (scopeKeys == null || scopeKeys.Count == 0) return;

            HashSet<string> keySet = new(collection: scopeKeys, comparer: StringComparer.Ordinal);
            List<WorkItem> removedPending = null;
            List<StreamWorkItem> removedStreamPending = null;
            List<CancellationTokenSource> activeToCancel = new();

            lock (_lock)
            {
                removedPending = _pending.FindAll(w =>
                    keySet.Contains(item: w.ScopeKey));
                removedStreamPending = _streamPending.FindAll(w =>
                    keySet.Contains(item: w.ScopeKey));
                _pending.RemoveAll(w =>
                    keySet.Contains(item: w.ScopeKey));
                _streamPending.RemoveAll(w =>
                    keySet.Contains(item: w.ScopeKey));

                foreach (WorkItem removed in removedPending) RemovePendingActorLocked(actorId: removed.ActorId);

                foreach (StreamWorkItem removed in removedStreamPending)
                    RemovePendingActorLocked(actorId: removed.ActorId);

                foreach (string scopeKey in keySet)
                    if (_scopeTokens.TryGetValue(key: scopeKey, value: out ScopeEntry entry))
                    {
                        activeToCancel.Add(item: entry.Cancellation);
                        _scopeTokens.Remove(key: scopeKey);
                    }
            }

            try
            {
                CancelRemovedPending(removedPending: removedPending, removedStreamPending: removedStreamPending);
                foreach (CancellationTokenSource cancellation in activeToCancel) SafeCancel(cts: cancellation);
            }
            finally
            {
                Pump();
            }
        }

        private long NextSequence()
        {
            return Interlocked.Increment(location: ref _nextSequence);
        }

        private static int CompareWorkItems(WorkItem a, WorkItem b)
        {
            int byPriority = b.Priority.CompareTo(value: a.Priority);
            return byPriority != 0 ? byPriority : a.Sequence.CompareTo(value: b.Sequence);
        }

        private static int CompareStreamWorkItems(StreamWorkItem a, StreamWorkItem b)
        {
            int byPriority = b.Priority.CompareTo(value: a.Priority);
            return byPriority != 0 ? byPriority : a.Sequence.CompareTo(value: b.Sequence);
        }

        private static bool ComesBefore(WorkItem task, StreamWorkItem stream)
        {
            if (task.Priority != stream.Priority) return task.Priority > stream.Priority;

            return task.Sequence < stream.Sequence;
        }

        /// <summary>Inserts into a list kept sorted by <paramref name="comparer"/> via binary search
        /// instead of re-sorting the whole list on every enqueue.</summary>
        private static void InsertSorted<T>(List<T> list, T item, IComparer<T> comparer)
        {
            int index = list.BinarySearch(item: item, comparer: comparer);
            if (index < 0) index = ~index;

            list.Insert(index: index, item: item);
        }

        private void AddPendingActorLocked(string actorId, long activationSequence)
        {
            if (!_actorQueues.TryGetValue(key: actorId, value: out ActorQueueState state))
            {
                state = new ActorQueueState
                {
                    ActorId = actorId,
                    ActivationSequence = activationSequence,
                    LastDispatchOrdinal = _fairDispatchOrdinal
                };
                _actorQueues.Add(key: actorId, value: state);
            }

            state.PendingCount++;
        }

        private void RemovePendingActorLocked(string actorId)
        {
            if (!_actorQueues.TryGetValue(key: actorId, value: out ActorQueueState state)) return;

            state.PendingCount--;
            RemoveIdleActorLocked(state: state);
        }

        private void RemoveIdleActorLocked(ActorQueueState state)
        {
            if (state.PendingCount == 0 && state.InFlightCount == 0) _actorQueues.Remove(key: state.ActorId);
        }

        private void Enqueue(WorkItem work)
        {
            if (work.OuterCt.IsCancellationRequested)
            {
                work.PendingCancellation.Dispose();
                RecordUnstartedTurn(work: work, outcome: "cancelled before task admission");
                work.TrySetCanceled(token: work.OuterCt);
                return;
            }

            string scopeKey = ResolveCancellationScopeKey(
                task: work.Task,
                actorContext: work.ActorContext,
                memoryScope: work.MemoryScope);
            work.ScopeKey = scopeKey;
            CancellationTokenSource activeToCancel = null;
            List<WorkItem> removedPending = null;
            List<StreamWorkItem> removedStreamPending = null;
            bool rejected = false;
            bool disposedDuringAdmission = false;
            bool cancelledDuringAdmission = false;

            lock (_lock)
            {
                List<WorkItem> replaceablePending = null;
                List<StreamWorkItem> replaceableStreamPending = null;
                if (!string.IsNullOrEmpty(value: scopeKey))
                {
                    replaceablePending = _pending.FindAll(w =>
                        string.Equals(a: w.ScopeKey, b: scopeKey, comparisonType: StringComparison.Ordinal));
                    replaceableStreamPending = _streamPending.FindAll(w =>
                        string.Equals(a: w.ScopeKey, b: scopeKey, comparisonType: StringComparison.Ordinal));
                }

                int replaceableCount = (replaceablePending?.Count ?? 0) +
                                       (replaceableStreamPending?.Count ?? 0);
                int projectedPending = _pending.Count + _streamPending.Count - replaceableCount;
                disposedDuringAdmission = _disposed;
                cancelledDuringAdmission = work.OuterCt.IsCancellationRequested;
                if (disposedDuringAdmission || cancelledDuringAdmission || projectedPending >= _maxPending)
                {
                    rejected = true;
                }
                else
                {
                    work.ScopeCancellation = CancellationTokenSource.CreateLinkedTokenSource(work.OuterCt);
                    _workItems.Add(item: work);
                    if (!string.IsNullOrEmpty(value: scopeKey))
                    {
                        if (_scopeTokens.TryGetValue(key: scopeKey, value: out ScopeEntry previous))
                        {
                            previous.CancellationAttribution.MarkReplaced();
                            activeToCancel = previous.Cancellation;
                        }

                        removedPending = replaceablePending;
                        removedStreamPending = replaceableStreamPending;
                        _pending.RemoveAll(w =>
                            string.Equals(a: w.ScopeKey, b: scopeKey, comparisonType: StringComparison.Ordinal));
                        _streamPending.RemoveAll(w =>
                            string.Equals(a: w.ScopeKey, b: scopeKey, comparisonType: StringComparison.Ordinal));

                        foreach (WorkItem removed in removedPending) RemovePendingActorLocked(actorId: removed.ActorId);

                        foreach (StreamWorkItem removed in removedStreamPending)
                            RemovePendingActorLocked(actorId: removed.ActorId);

                        _scopeTokens[key: scopeKey] = CreateScopeEntry(
                            task: work.Task,
                            actorContext: work.ActorContext,
                            cancellation: work.ScopeCancellation,
                            cancellationAttribution: work.CancellationAttribution);
                    }

                    InsertSorted(list: _pending, item: work, comparer: WorkItemComparer);
                    AddPendingActorLocked(actorId: work.ActorId, activationSequence: work.Sequence);
                }
            }

            if (rejected)
            {
                work.PendingCancellation.Dispose();
                RecordUnstartedTurn(work: work,
                    outcome: disposedDuringAdmission ? "task queue disposed during admission" :
                    cancelledDuringAdmission ? "task cancelled during admission" : "task queue full");
                if (disposedDuringAdmission)
                    work.TrySetException(error: new ObjectDisposedException(objectName: nameof(QueuedAiOrchestrator)));
                else if (cancelledDuringAdmission) work.TrySetCanceled(token: work.OuterCt);
                else
                    work.TrySetException(
                        error: new AiOrchestrationQueueFullException(actorId: work.ActorId, maxPending: _maxPending));
                return;
            }

            // WHY: BUG-2 fix: Cancel outside lock, guarded against concurrent Dispose.
            try
            {
                CancelRemovedPending(removedPending: removedPending, removedStreamPending: removedStreamPending);
                SafeCancel(cts: activeToCancel);
            }
            finally
            {
                Pump();
            }
        }

        private void Enqueue(StreamWorkItem work)
        {
            if (work.OuterCt.IsCancellationRequested)
            {
                work.PendingCancellation.Dispose();
                RecordUnstartedTurn(work: work, outcome: "cancelled before stream admission");
                work.Queue.Complete(terminal: new LlmStreamChunk
                {
                    IsDone = true,
                    Error = "cancelled",
                    ErrorCode = LlmErrorCode.Cancelled
                });

                return;
            }

            string scopeKey = ResolveCancellationScopeKey(
                task: work.Task,
                actorContext: work.ActorContext,
                memoryScope: work.MemoryScope);
            work.ScopeKey = scopeKey;
            CancellationTokenSource activeToCancel = null;
            List<WorkItem> removedPending = null;
            List<StreamWorkItem> removedStreamPending = null;
            bool rejected = false;
            bool disposedDuringAdmission = false;
            bool cancelledDuringAdmission = false;

            lock (_lock)
            {
                List<WorkItem> replaceablePending = null;
                List<StreamWorkItem> replaceableStreamPending = null;
                if (!string.IsNullOrEmpty(value: scopeKey))
                {
                    replaceablePending = _pending.FindAll(w =>
                        string.Equals(a: w.ScopeKey, b: scopeKey, comparisonType: StringComparison.Ordinal));
                    replaceableStreamPending = _streamPending.FindAll(w =>
                        string.Equals(a: w.ScopeKey, b: scopeKey, comparisonType: StringComparison.Ordinal));
                }

                int replaceableCount = (replaceablePending?.Count ?? 0) +
                                       (replaceableStreamPending?.Count ?? 0);
                int projectedPending = _pending.Count + _streamPending.Count - replaceableCount;
                disposedDuringAdmission = _disposed;
                cancelledDuringAdmission = work.OuterCt.IsCancellationRequested;
                if (disposedDuringAdmission || cancelledDuringAdmission || projectedPending >= _maxPending)
                {
                    rejected = true;
                }
                else
                {
                    work.ScopeCancellation = CancellationTokenSource.CreateLinkedTokenSource(work.OuterCt);
                    _streamWorkItems.Add(item: work);
                    if (!string.IsNullOrEmpty(value: scopeKey))
                    {
                        if (_scopeTokens.TryGetValue(key: scopeKey, value: out ScopeEntry previous))
                        {
                            previous.CancellationAttribution.MarkReplaced();
                            activeToCancel = previous.Cancellation;
                        }

                        removedPending = replaceablePending;
                        removedStreamPending = replaceableStreamPending;
                        _pending.RemoveAll(w =>
                            string.Equals(a: w.ScopeKey, b: scopeKey, comparisonType: StringComparison.Ordinal));
                        _streamPending.RemoveAll(w =>
                            string.Equals(a: w.ScopeKey, b: scopeKey, comparisonType: StringComparison.Ordinal));

                        foreach (WorkItem removed in removedPending) RemovePendingActorLocked(actorId: removed.ActorId);

                        foreach (StreamWorkItem removed in removedStreamPending)
                            RemovePendingActorLocked(actorId: removed.ActorId);

                        _scopeTokens[key: scopeKey] = CreateScopeEntry(
                            task: work.Task,
                            actorContext: work.ActorContext,
                            cancellation: work.ScopeCancellation,
                            cancellationAttribution: work.CancellationAttribution);
                    }

                    InsertSorted(list: _streamPending, item: work, comparer: StreamWorkItemComparer);
                    AddPendingActorLocked(actorId: work.ActorId, activationSequence: work.Sequence);
                }
            }

            if (rejected)
            {
                work.PendingCancellation.Dispose();
                if (disposedDuringAdmission || cancelledDuringAdmission)
                {
                    RecordUnstartedTurn(work: work,
                        outcome: disposedDuringAdmission
                            ? "stream queue disposed during admission"
                            : "stream cancelled during admission");
                    work.Queue.Complete(terminal: new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = disposedDuringAdmission ? "AI orchestration queue disposed." : "cancelled",
                        ErrorCode = disposedDuringAdmission ? LlmErrorCode.BackendUnavailable : LlmErrorCode.Cancelled
                    });
                    return;
                }

                RecordUnstartedTurn(work: work, outcome: "stream queue full");
                // WHY: The exception text, with its internal actorId and MaxPending, is for the developer
                // and goes to the log in full; what reaches the learner's chat is only the code and the
                // phrase the consumer would have shown for that code on its own.
                AiOrchestrationQueueFullException rejection =
                    new(actorId: work.ActorId, maxPending: _maxPending);
                Log.Instance.Warn(message: $"[QueuedAiOrchestrator] {rejection.Message}", tag: LogTag.Llm);
                work.Queue.Complete(terminal: new LlmStreamChunk
                {
                    IsDone = true,
                    Error = LlmErrorPresentation.ForErrorCode(errorCode: LlmErrorCode.BackendUnavailable),
                    ErrorCode = LlmErrorCode.BackendUnavailable
                });

                return;
            }

            // WHY: BUG-2 fix: Cancel outside lock, guarded against concurrent Dispose.
            try
            {
                CancelRemovedPending(removedPending: removedPending, removedStreamPending: removedStreamPending);
                SafeCancel(cts: activeToCancel);
            }
            finally
            {
                Pump();
            }
        }

        private static string ResolveCancellationScopeKey(
            AiTaskRequest task,
            ActorContext? actorContext,
            AgentMemoryScope memoryScope)
        {
            if (task == null || string.IsNullOrWhiteSpace(value: task.CancellationScope)) return null;

            return actorContext.HasValue
                ? ResolveActorCancellationScopeKey(actor: actorContext.Value, roleId: task.RoleId,
                    logicalScope: task.CancellationScope)
                : ResolveLegacyCancellationScopeKey(cancellationScope: task.CancellationScope, roleId: task.RoleId,
                    memoryScope: memoryScope);
        }

        private static string ResolveActorCancellationScopeKey(ActorContext actor, string roleId, string logicalScope)
        {
            string normalizedSessionId = actor.SessionId;
            string normalizedRoleId = NormalizeRoleId(roleId: roleId);
            string normalizedScope = logicalScope.Trim();
            return "actor:" + actor.ActorId.Length + ":" + actor.ActorId +
                   normalizedSessionId.Length + ":" + normalizedSessionId +
                   normalizedRoleId.Length + ":" + normalizedRoleId +
                   normalizedScope.Length + ":" + normalizedScope;
        }

        private static string ResolveLegacyCancellationScopeKey(
            string cancellationScope,
            string roleId,
            AgentMemoryScope memoryScope)
        {
            if (string.IsNullOrWhiteSpace(value: cancellationScope)) return null;

            string logicalScope = cancellationScope.Trim();
            string normalizedRole = string.IsNullOrWhiteSpace(value: roleId)
                ? BuiltInAgentRoleIds.Agent
                : roleId.Trim();
            string identityKey = AgentMemoryScopeKey.Resolve(scope: memoryScope, roleId: normalizedRole);
            if (string.Equals(a: identityKey, b: normalizedRole, comparisonType: StringComparison.Ordinal))
                return "legacy:" + logicalScope.Length + ":" + logicalScope;

            return "legacy:" + logicalScope.Length + ":" + logicalScope + identityKey;
        }

        private AgentMemoryScope CaptureMemoryScope(string roleId)
        {
            string normalizedRole = NormalizeRoleId(roleId: roleId);
            return _scopeProvider?.GetScope(roleId: normalizedRole) ?? AgentMemoryScope.Empty;
        }

        private static IDisposable EnterMemoryScope(ActorContext? actorContext, AgentMemoryScope scope,
            bool hasCapturedScope)
        {
            if (actorContext.HasValue) return AgentMemoryScopeExecutionContext.Push(actorContext: actorContext.Value);
            return hasCapturedScope ? AgentMemoryScopeExecutionContext.Push(scope: scope) : null;
        }

        private ActorContext? CaptureActorContext(AiTaskRequest task)
        {
            ActorContext? actorContext = task?.ActorContext;
            if (!actorContext.HasValue && task != null && _actorContextResolver != null)
                actorContext = _actorContextResolver.ResolveActorContext(task: task);

            if (!actorContext.HasValue) return null;

            ActorContext trusted = actorContext.Value;
            trusted.AssertTrusted();
            trusted = AgentMemoryScopeKey.CaptureKnownActorScope(actor: trusted, provider: _scopeProvider,
                roleId: NormalizeRoleId(roleId: task.RoleId));
            task.ActorContext = trusted;
            return trusted;
        }

        private static string ResolveAdmissionActorId(ActorContext? actorContext)
        {
            return actorContext.HasValue
                ? actorContext.Value.ActorId
                : LocalActorIdentityProvider.DefaultActorId;
        }

        private static ScopeEntry CreateScopeEntry(
            AiTaskRequest task,
            ActorContext? actorContext,
            CancellationTokenSource cancellation,
            AiCancellationAttribution cancellationAttribution)
        {
            return new ScopeEntry
            {
                CancellationScope = task.CancellationScope.Trim(),
                RoleId = NormalizeRoleId(roleId: task.RoleId),
                ActorContext = actorContext,
                Cancellation = cancellation,
                CancellationAttribution = cancellationAttribution
            };
        }

        private static string NormalizeRoleId(string roleId)
        {
            return string.IsNullOrWhiteSpace(value: roleId) ? BuiltInAgentRoleIds.Agent : roleId.Trim();
        }

        private void CancelPending(WorkItem work)
        {
            bool removed;
            lock (_lock)
            {
                removed = _pending.Remove(item: work);
                if (removed) RemovePendingActorLocked(actorId: work.ActorId);
            }

            if (removed)
            {
                ReleaseWork(work: work);
                RecordUnstartedTurn(work: work, outcome: "pending task cancelled");
                work.TrySetCanceled(token: work.OuterCt);
            }
        }

        private void CancelPending(StreamWorkItem work)
        {
            bool removed;
            lock (_lock)
            {
                removed = _streamPending.Remove(item: work);
                if (removed) RemovePendingActorLocked(actorId: work.ActorId);
            }

            if (removed)
            {
                ReleaseWork(work: work);
                RecordUnstartedTurn(work: work, outcome: "pending stream cancelled");
                work.Queue.Complete(terminal: new LlmStreamChunk
                {
                    IsDone = true,
                    Error = "cancelled",
                    ErrorCode = LlmErrorCode.Cancelled
                });
            }
        }

        private void CancelRemovedPending(
            List<WorkItem> removedPending,
            List<StreamWorkItem> removedStreamPending)
        {
            if (removedPending != null)
                foreach (WorkItem w in removedPending)
                {
                    w.PendingCancellation.Dispose();
                    ReleaseWork(work: w);
                    RecordUnstartedTurn(work: w, outcome: "pending scoped task cancelled");
                    w.TrySetCanceled();
                }

            if (removedStreamPending != null)
                foreach (StreamWorkItem w in removedStreamPending)
                {
                    w.PendingCancellation.Dispose();
                    ReleaseWork(work: w);
                    RecordUnstartedTurn(work: w, outcome: "pending scoped stream cancelled");
                    w.Queue.Complete(terminal: new LlmStreamChunk
                    {
                        IsDone = true,
                        Error = "cancelled",
                        ErrorCode = LlmErrorCode.Cancelled
                    });
                }
        }

        private void RecordUnstartedTurn(WorkItem work, string outcome)
        {
            if (work == null ||
                Interlocked.Exchange(location1: ref work.UnstartedPersistenceAttempted, value: 1) != 0) return;

            using (EnterMemoryScope(actorContext: work.ActorContext, scope: work.MemoryScope,
                       hasCapturedScope: work.HasCapturedMemoryScope))
            {
                RecordUnstartedTurn(task: work.Task, outcome: outcome);
            }
        }

        private void RecordUnstartedTurn(StreamWorkItem work, string outcome)
        {
            if (work == null ||
                Interlocked.Exchange(location1: ref work.UnstartedPersistenceAttempted, value: 1) != 0) return;

            using (EnterMemoryScope(actorContext: work.ActorContext, scope: work.MemoryScope,
                       hasCapturedScope: work.HasCapturedMemoryScope))
            {
                RecordUnstartedTurn(task: work.Task, outcome: outcome);
            }
        }

        private void RecordUnstartedTurn(AiTaskRequest task, string outcome)
        {
            if (_unstartedTurnRecorder == null) return;

            try
            {
                _unstartedTurnRecorder.RecordUnstartedUserTurn(task: task);
            }
            catch (Exception ex)
            {
                // WHY: a best-effort history append must never replace queue cancellation, rejection or dispose.
                Log.Instance.Warn(
                    message: $"[QueuedAiOrchestrator] Could not persist {outcome} user turn: {ex.Message}",
                    tag: LogTag.Llm);
            }
        }

        /// <summary>
        /// BUG-1 fix: uses the single <see cref="_lock"/> instead of the removed _scopeLock.
        /// </summary>
        private void ReleaseScopeToken(string scopeKey, CancellationTokenSource scopeCancellation)
        {
            if (scopeCancellation == null) return;

            lock (_lock)
            {
                if (!string.IsNullOrEmpty(value: scopeKey) &&
                    _scopeTokens.TryGetValue(key: scopeKey, value: out ScopeEntry current) &&
                    ReferenceEquals(objA: current.Cancellation, objB: scopeCancellation))
                    _scopeTokens.Remove(key: scopeKey);
            }

            SafeDispose(cts: scopeCancellation);
        }

        private void ReleaseWork(WorkItem work)
        {
            lock (_lock)
            {
                _workItems.Remove(item: work);
            }

            ReleaseScopeToken(scopeKey: work.ScopeKey, scopeCancellation: work.ScopeCancellation);
        }

        private void ReleaseWork(StreamWorkItem work)
        {
            lock (_lock)
            {
                _streamWorkItems.Remove(item: work);
            }

            ReleaseScopeToken(scopeKey: work.ScopeKey, scopeCancellation: work.ScopeCancellation);
        }

        /// <summary>
        /// A library timeout (<see cref="LlmOperationTimeoutException"/>, including one wrapped in an
        /// <see cref="AggregateException"/>) that arrived while the work item's token was still alive. If
        /// the token is already cancelled it is not a timeout but a cancellation - one of the owners (the
        /// learner, the scope, Dispose) really did ask to stop, and the race with the timer is settled in
        /// favour of the cancellation.
        /// </summary>
        private static bool TryFindLibraryTimeout(
            Exception ex,
            CancellationToken token,
            out LlmOperationTimeoutException timeout)
        {
            timeout = token.IsCancellationRequested ? null : LlmCancellation.FindTimeout(exception: ex);
            return timeout != null;
        }

        /// <summary>
        /// A cancellation by the single <see cref="LlmCancellation"/> rule: <see cref="OperationCanceledException"/>
        /// on its own or inside an <see cref="AggregateException"/>, with the <see cref="Exception.InnerException"/>
        /// chain walked ONLY when the work item's token really is cancelled. While the token is alive, a transport
        /// error with a nested <see cref="TaskCanceledException"/> is a failure, not "the learner stopped the answer".
        /// Library timeouts are caught before this filter by <see cref="TryFindLibraryTimeout"/>.
        /// </summary>
        private static bool IsCancellationLike(Exception ex, CancellationToken token)
        {
            return LlmCancellation.IsCancellation(exception: ex, callerToken: token);
        }

        /// <summary>
        /// The terminal chunk for a failure of the stream's producer: the category is always meaningful and
        /// the text is a player-facing phrase. For an <see cref="LlmClientException"/> the adapter's
        /// classification (code, HTTP status, retry-after) is preserved while the text goes through
        /// <see cref="LlmErrorPresentation"/>: the adapter's raw <c>Message</c> is an
        /// <c>HTTP error 4xx: ...</c> with the provider's body, i.e. a line for the log, not for a chat
        /// bubble. The internal messages of other exceptions never reach the chat.
        /// </summary>
        private static LlmStreamChunk DescribeStreamFailure(Exception ex)
        {
            if (ex is LlmClientException typed)
                return new LlmStreamChunk
                {
                    IsDone = true,
                    Error = LlmErrorPresentation.ToUserMessage(exception: typed),
                    ErrorCode = typed.ErrorCode,
                    HttpStatus = typed.HttpStatus,
                    RetryAfterSeconds = typed.RetryAfterSeconds
                };

            LlmErrorCode code = ex is AiOrchestrationQueueFullException || ex is ObjectDisposedException
                ? LlmErrorCode.BackendUnavailable
                : LlmErrorCode.ProviderError;
            return new LlmStreamChunk
            {
                IsDone = true,
                Error = LlmErrorPresentation.ForErrorCode(errorCode: code),
                ErrorCode = code
            };
        }

        /// <summary>
        /// BUG-2 fix: Cancel a CTS that may have already been disposed by a concurrent ReleaseScopeToken.
        /// </summary>
        private static void SafeCancel(CancellationTokenSource cts)
        {
            if (cts == null) return;

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException ex)
            {
                Log.Instance.Warn(
                    message:
                    $"[QueuedAiOrchestrator] Cancellation callback failed after mandatory queue settlement: {ex}",
                    tag: LogTag.Llm);
            }
        }

        /// <summary>
        /// Safe dispose that swallows ObjectDisposedException (double-dispose guard).
        /// </summary>
        private static void SafeDispose(CancellationTokenSource cts)
        {
            if (cts == null) return;

            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// What the streaming reader needs from the producer/consumer queue. Internal so the reader's
        /// interleaving with a producer can be scripted in tests; <see cref="AsyncChunkQueue"/> is the
        /// only production implementation.
        /// </summary>
        internal interface IStreamingChunkSource
        {
            /// <summary>Whether the producer has finished writing; set after its last write.</summary>
            bool IsCompleted { get; }

            /// <summary>Dequeues the next chunk when one is queued.</summary>
            bool TryTake(out LlmStreamChunk chunk);

            /// <summary>Completes once a chunk or the completion flag became observable after an empty look.</summary>
            ValueTask<bool> WaitForSignalAsync();
        }

        internal static async IAsyncEnumerable<LlmStreamChunk> ReadStreamingQueue(IStreamingChunkSource queue)
        {
            while (true)
            {
                if (queue.TryTake(chunk: out LlmStreamChunk chunk))
                {
                    yield return chunk;
                    continue;
                }

                if (queue.IsCompleted)
                {
                    // WHY the second look: the producer enqueues its last chunk and THEN marks the queue
                    // complete. A reader that saw an empty queue a moment before the write and the
                    // completion flag a moment after it used to stop here with that chunk still queued -
                    // on a multi-threaded host the terminal chunk (usage, executed tool calls, the error)
                    // vanished. Completion is observed after the write, so one more dequeue is exact.
                    if (queue.TryTake(chunk: out chunk))
                    {
                        yield return chunk;
                        continue;
                    }

                    yield break;
                }

                // WHY: No ConfigureAwait(false): WebGL has no working ThreadPool, and the
                // continuation must come back through UnitySynchronizationContext.
                // No cancellation token on purpose: termination is driven by the producer completing the
                // queue (it writes a terminal "cancelled" chunk on cancellation), so the consumer drains
                // to completion instead of dropping that terminal chunk on the caller's cancel.
                await queue.WaitForSignalAsync();
            }
        }

        /// <summary>
        /// ARCH-5 / F-10: cancels in-flight work via the lifetime token, completes every still-pending
        /// task/stream (so callers never await forever past scene teardown), and disposes outstanding
        /// scope CancellationTokenSources. Safe to call multiple times. After this call, <see cref="RunTaskAsync"/>
        /// and <see cref="RunStreamingAsync"/> throw <see cref="ObjectDisposedException"/>.
        /// </summary>
        public void Dispose()
        {
            HashSet<CancellationTokenSource> cancellations = new();
            List<WorkItem> drainedPending;
            List<StreamWorkItem> drainedStreamPending;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (WorkItem work in _workItems) cancellations.Add(item: work.ScopeCancellation);
                foreach (StreamWorkItem work in _streamWorkItems) cancellations.Add(item: work.ScopeCancellation);
                _workItems.Clear();
                _streamWorkItems.Clear();
                _scopeTokens.Clear();

                drainedPending = new List<WorkItem>(collection: _pending);
                _pending.Clear();

                drainedStreamPending = new List<StreamWorkItem>(collection: _streamPending);
                _streamPending.Clear();
                _actorQueues.Clear();
            }

            // WHY: Pending callers must settle before invoking replaceable cancellation callbacks,
            // which may throw or belong to an active client that never cooperates with cancellation.
            foreach (WorkItem w in drainedPending)
            {
                w.PendingCancellation.Dispose();
                ReleaseWork(work: w);
                RecordUnstartedTurn(work: w, outcome: "task queue disposed");
                w.TrySetException(error: new ObjectDisposedException(objectName: nameof(QueuedAiOrchestrator)));
            }

            foreach (StreamWorkItem w in drainedStreamPending)
            {
                w.PendingCancellation.Dispose();
                ReleaseWork(work: w);
                RecordUnstartedTurn(work: w, outcome: "stream queue disposed");
                w.Queue.Complete(terminal: new LlmStreamChunk
                {
                    IsDone = true,
                    Error = "AI orchestration queue disposed.",
                    ErrorCode = LlmErrorCode.BackendUnavailable
                });
            }

            foreach (CancellationTokenSource cancellation in cancellations) SafeCancel(cts: cancellation);
            SafeCancel(cts: _lifetimeCts);
        }

        /// <summary>
        /// Bounded single-producer, single-reader async queue used to bridge streamed chunks between the producer task
        /// and the consumer's iterator.
        /// <para>
        /// WHY it is its own <see cref="IValueTaskSource{TResult}"/>: parking the reader used to cost a
        /// <see cref="TaskCompletionSource{TResult}"/>, its <see cref="Task"/>, the async state machine of
        /// the take method and its result task - four heap objects for every chunk that arrived after the
        /// reader had already drained the queue, which on a live stream is nearly every chunk. The wake-up
        /// promise is now a reusable <see cref="ManualResetValueTaskSourceCore{TResult}"/> owned by the
        /// queue; parking and waking allocate nothing, and a write with a free reader never touches it.
        /// </para>
        /// <para>
        /// WebGL has context-free callers as well as Unity-context callers. The wake-up can run inline when
        /// there is no context to post to. All reader and writer signals settle outside the buffer lock.
        /// </para>
        /// </summary>
        internal sealed class AsyncChunkQueue : IValueTaskSource<bool>, IStreamingChunkSource
        {
            private readonly Queue<(LlmStreamChunk Chunk, long Bytes)> _queue = new();
            private readonly object _signalLock = new();
            private readonly int _maxChunks;
            private readonly int _maxBytes;
#if UNITY_WEBGL && !UNITY_EDITOR
            private ManualResetValueTaskSourceCore<bool> _signal;
#else
            private ManualResetValueTaskSourceCore<bool> _signal = new() { RunContinuationsAsynchronously = true };
#endif
            private TaskCompletionSource<bool> _spaceAvailable;
            private TaskCompletionSource<bool> _handoffTaken;
            private LlmStreamChunk _handoff;
            private LlmStreamChunk _completionChunk;
            private long _bufferedBytes;
            private bool _parked;
            private volatile bool _completed;

            internal AsyncChunkQueue(int maxChunks, int maxBytes)
            {
                if (maxChunks <= 0) throw new ArgumentOutOfRangeException(paramName: nameof(maxChunks));
                if (maxBytes <= 0) throw new ArgumentOutOfRangeException(paramName: nameof(maxBytes));
                _maxChunks = maxChunks;
                _maxBytes = maxBytes;
            }

            public bool IsCompleted => _completed;

            internal int BufferedCount
            {
                get
                {
                    lock (_signalLock)
                    {
                        return _queue.Count;
                    }
                }
            }

            internal long BufferedBytes
            {
                get
                {
                    lock (_signalLock)
                    {
                        return _bufferedBytes;
                    }
                }
            }

            internal (int BufferedChunks, long BufferedBytes, bool HasOversizedChunk) Snapshot()
            {
                lock (_signalLock)
                {
                    return (_queue.Count, _bufferedBytes, _handoffTaken != null);
                }
            }

            internal ValueTask WriteAsync(LlmStreamChunk chunk, CancellationToken cancellationToken)
            {
                long bytes = EstimateBytes(chunk: chunk);
                bool queued = false;
                if (!cancellationToken.IsCancellationRequested)
                    lock (_signalLock)
                    {
                        if (!cancellationToken.IsCancellationRequested && !_completed && bytes <= _maxBytes &&
                            _queue.Count < _maxChunks && _bufferedBytes + bytes <= _maxBytes)
                        {
                            _queue.Enqueue(item: (chunk, bytes));
                            _bufferedBytes += bytes;
                            queued = true;
                        }
                    }

                // WHY: Keep cancellation closures and the debug async state object off the free-capacity
                // path. A completed write needs only the enqueue and reader signal.
                if (!queued)
                    return WriteWhenBlockedAsync(chunk: chunk, bytes: bytes, cancellationToken: cancellationToken);
                FireSignal();
                return default;
            }

            private async ValueTask WriteWhenBlockedAsync(LlmStreamChunk chunk, long bytes,
                CancellationToken cancellationToken)
            {
                while (true)
                {
                    TaskCompletionSource<bool> wait = null;
                    TaskCompletionSource<bool> handoff = null;
                    bool queued = false;
                    cancellationToken.ThrowIfCancellationRequested();
                    lock (_signalLock)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (_completed)
                            throw new InvalidOperationException(message: "The stream buffer is already complete.");
                        if (bytes > _maxBytes && _queue.Count == 0)
                        {
                            _handoff = chunk;
                            handoff = new TaskCompletionSource<bool>(creationOptions: CompletionOptions);
                            _handoffTaken = handoff;
                        }
                        else if (bytes <= _maxBytes && _queue.Count < _maxChunks && _bufferedBytes + bytes <= _maxBytes)
                        {
                            _queue.Enqueue(item: (chunk, bytes));
                            _bufferedBytes += bytes;
                            queued = true;
                        }
                        else
                        {
                            _spaceAvailable ??=
                                new TaskCompletionSource<bool>(
                                    creationOptions: CompletionOptions);
                            wait = _spaceAvailable;
                        }
                    }

                    if (queued)
                    {
                        FireSignal();
                        return;
                    }

                    if (handoff != null)
                    {
                        FireSignal();
                        using CancellationTokenRegistration registration =
                            cancellationToken.Register(() =>
                                handoff.TrySetCanceled(cancellationToken: cancellationToken));
                        try
                        {
                            await handoff.Task;
                            return;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            lock (_signalLock)
                            {
                                if (!ReferenceEquals(objA: _handoffTaken, objB: handoff)) return;
                                _handoffTaken = null;
                                _handoff = null;
                            }

                            throw;
                        }
                    }

                    using (cancellationToken.Register(() => wait.TrySetCanceled(cancellationToken: cancellationToken)))
                    {
                        try
                        {
                            await wait.Task;
                        }
                        finally
                        {
                            lock (_signalLock)
                            {
                                if (ReferenceEquals(objA: _spaceAvailable, objB: wait)) _spaceAvailable = null;
                            }
                        }
                    }
                }
            }

            internal void Complete(LlmStreamChunk terminal = null)
            {
                TaskCompletionSource<bool> space;
                lock (_signalLock)
                {
                    if (_completed) return;
                    _completionChunk = terminal;
                    _completed = true;
                    space = _spaceAvailable;
                    _spaceAvailable = null;
                }

                space?.TrySetResult(result: true);
                FireSignal();
            }

            public List<LlmStreamChunk> DrainSync()
            {
                List<LlmStreamChunk> result = new();
                while (TryTake(chunk: out LlmStreamChunk chunk)) result.Add(item: chunk);
                return result;
            }

            public bool TryTake(out LlmStreamChunk chunk)
            {
                TaskCompletionSource<bool> space = null;
                TaskCompletionSource<bool> handoff = null;
                lock (_signalLock)
                {
                    if (_queue.Count > 0)
                    {
                        (LlmStreamChunk Chunk, long Bytes) entry = _queue.Dequeue();
                        chunk = entry.Chunk;
                        _bufferedBytes -= entry.Bytes;
                        space = _spaceAvailable;
                        _spaceAvailable = null;
                    }
                    else if (_handoffTaken != null)
                    {
                        chunk = _handoff;
                        _handoff = null;
                        handoff = _handoffTaken;
                        _handoffTaken = null;
                    }
                    else if (_completionChunk != null)
                    {
                        chunk = _completionChunk;
                        _completionChunk = null;
                    }
                    else
                    {
                        chunk = null;
                        return false;
                    }
                }

                space?.TrySetResult(result: true);
                handoff?.TrySetResult(result: true);
                return true;
            }

            public ValueTask<bool> WaitForSignalAsync()
            {
                lock (_signalLock)
                {
                    if (_queue.Count > 0 || _handoffTaken != null || _completionChunk != null || _completed)
                        return new ValueTask<bool>(result: true);
                    _signal.Reset();
                    _parked = true;
                    return new ValueTask<bool>(source: this, token: _signal.Version);
                }
            }

            private static long EstimateBytes(LlmStreamChunk chunk)
            {
                if (chunk == null) return 128;
                long bytes = 128 + StringBytes(value: chunk.Text) + StringBytes(value: chunk.ReasoningText) +
                             StringBytes(value: chunk.Model) + StringBytes(value: chunk.Error);
                if (chunk.ExecutedToolCalls != null)
                    foreach (LlmToolCallTrace trace in chunk.ExecutedToolCalls)
                        bytes += 64 + StringBytes(value: trace.Name) + StringBytes(value: trace.Source) +
                                 StringBytes(value: trace.Detail);
                return bytes;
            }

            private static long StringBytes(string value)
            {
                return 2L * (value?.Length ?? 0);
            }

            private void FireSignal()
            {
                bool wake;
                lock (_signalLock)
                {
                    wake = _parked;
                    _parked = false;
                }

                if (wake) _signal.SetResult(result: true);
            }

            bool IValueTaskSource<bool>.GetResult(short token)
            {
                return _signal.GetResult(token: token);
            }

            ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token)
            {
                return _signal.GetStatus(token: token);
            }

            void IValueTaskSource<bool>.OnCompleted(Action<object> continuation, object state, short token,
                ValueTaskSourceOnCompletedFlags flags)
            {
                _signal.OnCompleted(continuation: continuation, state: state, token: token, flags: flags);
            }
        }
    }
}
