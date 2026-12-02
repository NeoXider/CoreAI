using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using CoreAI.Audit;
using CoreAI.Infrastructure;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using VContainer;

namespace CoreAI.Features.Audit
{
    /// <summary>
    /// Buffers audit entries with in-process coordination for a canonical file path. Construct on
    /// Unity's main thread. Hosts own folder isolation; cross-process writers are not coordinated.
    /// </summary>
    public sealed class AuditLogWriter : IAuditLog, IDisposable
    {
        private readonly ConcurrentQueue<AuditEntry> _queue = new();
        private readonly string _folder;
        private readonly string _filePath;
        private readonly JsonSerializerSettings _jsonSettings;
        private readonly object _flushGate = new();
        private readonly object _cancellationGate = new();
        private readonly AuditDiagnosticBuffer _diagnostics;
        private readonly AuditDiagnosticPump _diagnosticPump;
        private readonly CancellationTokenSource _cts = new();
        private AuditPathStateRegistry.Lease _pathLease;
        private long _queueCount;
        private long _droppedCount;
        private long _lastReportedDroppedCount;
        private int _disposeStarted;
        private bool _cancellationDisposed;
#if !UNITY_WEBGL
        private readonly Thread _worker;
        private int _workerCompleted;
#endif

        private const int FlushIntervalMs = 500;
        private const int MaxQueueSize = 10_000;
        private static readonly TimeSpan DisposeDrainDeadline = TimeSpan.FromSeconds(value: 2);

        private static readonly TimeSpan WorkerJoinTimeout =
            DisposeDrainDeadline + TimeSpan.FromMilliseconds(value: 500);

        /// <summary>Simulates a failed append before disk mutation for deterministic failure coverage.</summary>
        internal Func<bool> SimulateWriteFailureForTesting;

        internal Action AfterFirstLineFlushedForTesting;
        internal Action BeforeRollbackForTesting;
        internal Func<bool> PersistenceArmedForTesting;

        /// <summary>
        /// Maximum process-wide retained audit paths, including quarantines. Defaults to 1024.
        /// Must be positive and at least the current retained path count.
        /// </summary>
        public static int SharedPathCapacity
        {
            get => AuditPathStateRegistry.Capacity;
            set => AuditPathStateRegistry.Capacity = value;
        }

        /// <summary>
        /// Clears an existing process-local quarantine only after externally repaired bytes match
        /// the saved length and verifier-valid sequence/hash. Never writes or repairs file bytes.
        /// Call on Unity's main thread because the reused verifier can emit engine-backed diagnostics.
        /// Returns false with an error if no quarantine exists or verification cannot confirm recovery.
        /// </summary>
        public static bool TryRecoverQuarantinedPath(string folder, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(value: folder))
            {
                error = "An audit folder is required.";
                return false;
            }

            if (!PlayerLoopHelper.IsMainThread)
            {
                error = "Audit recovery must run on Unity's main thread.";
                return false;
            }

            try
            {
                string path = Path.Combine(path1: Path.GetFullPath(path: folder), path2: "audit.jsonl");
                using AuditPathStateRegistry.Lease operation = AuditPathStateRegistry.TryAcquireExisting(path: path);
                if (operation == null)
                {
                    error = "The audit path is not quarantined in this process.";
                    return false;
                }

                AuditPathStateRegistry.State state = operation.SharedState;
                lock (state.Gate)
                {
                    if (!state.Quarantined)
                    {
                        error = "The audit path is not quarantined in this process.";
                        return false;
                    }

                    long length = File.Exists(path: path) ? new FileInfo(fileName: path).Length : 0;
                    if (length != state.RecoveryLength)
                    {
                        error =
                            $"Audit recovery requires exactly {state.RecoveryLength} pre-append bytes; found {length}. " +
                            GetQuarantineReason(state: state);
                        return false;
                    }

                    AuditVerifyResult verification = AuditLogVerifier.Verify(filePath: path);
                    if (!verification.Ok)
                    {
                        error = "Audit recovery verification failed: " + verification.Error;
                        return false;
                    }

                    JObject tail = PeekLastLine(path: path);
                    long sequence = tail == null ? 0 : (long?)tail[propertyName: "Seq"] ?? 0;
                    string hash = tail == null ? "" : (string)tail[propertyName: "hash"] ?? "";
                    if (sequence != state.RecoverySequence ||
                        !string.Equals(a: hash, b: state.RecoveryHash, comparisonType: StringComparison.Ordinal))
                    {
                        error = "Audit recovery requires the saved pre-append sequence and hash head.";
                        return false;
                    }

                    state.Sequence = state.RecoverySequence;
                    state.PreviousHash = state.RecoveryHash;
                    state.AppendFailure = "";
                    state.RollbackFailure = "";
                    Volatile.Write(location: ref state.Quarantined, value: false);
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = "Audit recovery could not verify the file: " + ex.Message;
                return false;
            }
        }

        // WHY: VContainer must select the default constructor instead of resolving folder/options.
        [Inject]
        public AuditLogWriter()
            : this(folder: CoreAiStorageRoot.Combine(CoreAiPersistentPaths.Audit))
        {
        }

        internal AuditLogWriter(string folder) : this(folder: folder, options: new AuditLogWriterOptions())
        {
        }

        /// <summary>
        /// Creates a writer with copied limits and a main-thread diagnostic sink. Writers sharing a
        /// canonical path must supply identical storage limits. No cross-process lock is acquired.
        /// </summary>
        public AuditLogWriter(string folder, AuditLogWriterOptions options)
        {
            if (string.IsNullOrWhiteSpace(value: folder))
                throw new ArgumentException(message: "An audit folder is required.", paramName: nameof(folder));

            if (options == null) throw new ArgumentNullException(paramName: nameof(options));

            options.Validate();
            if (!PlayerLoopHelper.IsMainThread)
                throw new InvalidOperationException(
                    message: "AuditLogWriter must be constructed on Unity's main thread.");

            _folder = Path.GetFullPath(path: folder);
            _filePath = Path.Combine(path1: _folder, path2: "audit.jsonl");
            _jsonSettings = new JsonSerializerSettings
            {
                Formatting = Formatting.None,
                NullValueHandling = NullValueHandling.Ignore
            };
            _diagnostics = new AuditDiagnosticBuffer(options: options);
            _diagnosticPump = new AuditDiagnosticPump(buffer: _diagnostics);

            try
            {
                _pathLease = AuditPathStateRegistry.Acquire(path: _filePath, maxFileSizeBytes: options.MaxFileSizeBytes,
                    maxRetainedRotatedFiles: options.MaxRetainedRotatedFiles);
                AuditPathStateRegistry.State state = _pathLease.SharedState;
                lock (state.Gate)
                {
                    ThrowIfQuarantined(state: state);
                    Directory.CreateDirectory(path: _folder);
                    if (!state.Initialized)
                    {
                        ResumeChain(state: state);
                        ThrowIfQuarantined(state: state);
                        state.Initialized = true;
                        PruneRotatedFilesSafely(state: state);
                    }
                }

                PlayerLoopHelper.AddAction(timing: PlayerLoopTiming.Update, action: _diagnosticPump);
#if UNITY_WEBGL
                FlushLoop(ct: _cts.Token).Forget();
#else
                CancellationToken workerToken = _cts.Token;
                _worker = new Thread(() => WorkerLoop(workerToken))
                {
                    IsBackground = true,
                    Name = "CoreAI-AuditLogWriter"
                };
                _worker.Start();
#endif
            }
            catch
            {
                _diagnosticPump.Dispose();
                _diagnostics.Close();
                Interlocked.Exchange(location1: ref _pathLease, value: null)?.Dispose();
                DisposeCancellationSource();
                throw;
            }
        }

        internal string FilePath => _filePath;
        internal long DroppedCount => Interlocked.Read(location: ref _droppedCount);
        internal AuditDiagnosticPump DiagnosticPumpForTesting => _diagnosticPump;

        /// <summary>Current number of buffered diagnostics, bounded by the configured capacity.</summary>
        public int PendingDiagnosticCount => _diagnostics.Count;

        /// <summary>Cumulative diagnostics discarded by overflow or teardown, including late worker reports.</summary>
        public long DroppedDiagnosticCount => _diagnostics.DroppedCount;

        /// <summary>Cumulative diagnostic sink exceptions, isolated from file flushing and teardown.</summary>
        public long DiagnosticDeliveryFailureCount => _diagnostics.DeliveryFailureCount;

        public void Record(AuditEntry entry)
        {
            if (Volatile.Read(location: ref _disposeStarted) != 0) return;

            EnqueueRaw(entry: entry);
            while (Interlocked.Read(location: ref _queueCount) > MaxQueueSize)
            {
                if (!_queue.TryDequeue(result: out _)) break;

                Interlocked.Decrement(location: ref _queueCount);
                Interlocked.Increment(location: ref _droppedCount);
            }
        }

        private void EnqueueRaw(AuditEntry entry)
        {
            _queue.Enqueue(item: entry);
            Interlocked.Increment(location: ref _queueCount);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(location1: ref _disposeStarted, value: 1) != 0) return;

            DateTime deadline = DateTime.UtcNow + WorkerJoinTimeout;
            _diagnosticPump.Dispose();
            try
            {
                lock (_cancellationGate)
                {
                    if (!_cancellationDisposed) _cts.Cancel();
                }

#if !UNITY_WEBGL
                bool joined = _worker == null || (Thread.CurrentThread != _worker &&
                    _worker.Join(RemainingMilliseconds(deadline)));
                if (joined)
                {
                    DrainOnDispose(deadline);
                }
                else if (!_queue.IsEmpty)
                {
                    EnqueueLog(LogType.Warning,
                        "[AuditLogWriter] Dispose drain deadline reached with entries still queued.");
                }
#else
                DrainOnDispose(deadline: deadline);
#endif
                _diagnostics.Drain();
            }
            finally
            {
                _diagnosticPump.Dispose();
                Interlocked.Exchange(location1: ref _pathLease, value: null)?.Dispose();
                _diagnostics.Close();
#if !UNITY_WEBGL
                if (_worker == null || Volatile.Read(ref _workerCompleted) != 0)
#endif
                {
                    DisposeCancellationSource();
                }
            }
        }

        /// <summary>Synchronously flushes and pumps diagnostics on the main thread.</summary>
        internal void FlushForTesting()
        {
            FlushForTesting(drainDiagnostics: true);
        }

        internal void FlushForTesting(bool drainDiagnostics)
        {
            FlushBatch();
            if (drainDiagnostics) _diagnostics.Drain();
        }

        internal void RotateForTesting()
        {
            using AuditPathStateRegistry.Lease operation = Volatile.Read(location: ref _pathLease)?.Retain();
            if (operation == null) return;

            lock (_flushGate)
            {
                lock (operation.SharedState.Gate)
                {
                    RotateNow(state: operation.SharedState);
                }
            }
        }

        private void DisposeCancellationSource()
        {
            lock (_cancellationGate)
            {
                if (!_cancellationDisposed)
                {
                    _cts.Dispose();
                    _cancellationDisposed = true;
                }
            }
        }

        private static int RemainingMilliseconds(DateTime deadline)
        {
            return (int)Math.Max(val1: 0,
                val2: Math.Min(val1: int.MaxValue, val2: (deadline - DateTime.UtcNow).TotalMilliseconds));
        }

        private void DrainOnDispose(DateTime deadline)
        {
            while (!_queue.IsEmpty && RemainingMilliseconds(deadline: deadline) > 0)
                if (!TryFlushBatch(deadline: deadline))
                    break;

            if (!_queue.IsEmpty)
                EnqueueLog(level: LogType.Warning,
                    message:
                    "[AuditLogWriter] Dispose completed with entries still queued after a failed or timed-out drain.");
        }

        private void ResumeChain(AuditPathStateRegistry.State state)
        {
            InitializeRotationIndex(state: state);
            if (!File.Exists(path: _filePath)) return;

            try
            {
                ReadTailState(state: state);
            }
            catch (Exception ex)
            {
                EnqueueLog(level: LogType.Error,
                    message: $"[AuditLogWriter] Failed to resume audit chain, starting fresh: {ex.Message}");
                state.Sequence = 0;
                state.PreviousHash = "";
                EnqueueRaw(entry: AuditEntry.ForChainReset(seq: 0, actor: "system",
                    reason: $"resume failed: {ex.Message}"));
                FlushBatch();
                return;
            }

            try
            {
                if (NeedsRotation(state: state)) RotateNow(state: state);
            }
            catch (Exception ex)
            {
                EnqueueLog(level: LogType.Warning,
                    message: $"[AuditLogWriter] Startup rotation failed, will retry on next flush: {ex.Message}");
            }
        }

        private void ReadTailState(AuditPathStateRegistry.State state)
        {
            string lastLine = null;
            long count = 0;
            using (StreamReader reader = new(path: _filePath))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (count == 0)
                    {
                        JObject first = TryParseLine(line: line);
                        if (first != null && (int?)first[propertyName: "Kind"] == (int)AuditEntryKind.RotationAnchor &&
                            TryGetRotatedIndex(name: (string)first[propertyName: "ToolName"], index: out long index))
                            state.LastRotationIndex = Math.Max(val1: state.LastRotationIndex, val2: index);
                    }

                    lastLine = line;
                    count++;
                }
            }

            state.Sequence = count;
            if (lastLine == null) return;

            try
            {
                JObject tail = ParseLine(line: lastLine);
                state.Sequence = (long?)tail[propertyName: "Seq"] ?? count;
                state.PreviousHash = (string)tail[propertyName: "hash"] ?? "";
                state.RotationPending = (int?)tail[propertyName: "Kind"] == (int)AuditEntryKind.RotationMarker;
            }
            catch (Exception ex)
            {
                EnqueueLog(level: LogType.Error,
                    message: $"[AuditLogWriter] Audit log tail line is corrupt, chain cannot be resumed: {ex.Message}");
                state.PreviousHash = "";
                EnqueueRaw(entry: AuditEntry.ForChainReset(seq: 0, actor: "system",
                    reason: $"corrupt tail line: {ex.Message}"));
                FlushBatch();
            }
        }

        private bool NeedsRotation(AuditPathStateRegistry.State state)
        {
            return state.RotationPending ||
                   (File.Exists(path: _filePath) && new FileInfo(fileName: _filePath).Length > state.MaxFileSizeBytes);
        }

        /// <summary>Links a completed marker/anchor rotation before attempting best-effort retention.</summary>
        private void RotateNow(AuditPathStateRegistry.State state)
        {
            ThrowIfQuarantined(state: state);
            JObject tail = PeekLastLine(path: _filePath);
            string markerHash;
            if (tail != null && (int?)tail[propertyName: "Kind"] == (int)AuditEntryKind.RotationMarker)
            {
                markerHash = (string)tail[propertyName: "hash"] ?? state.PreviousHash;
                state.Sequence = (long?)tail[propertyName: "Seq"] ?? state.Sequence;
            }
            else
            {
                long markerSequence = state.Sequence + 1;
                AuditEntry marker = AuditEntry.ForRotationMarker(seq: markerSequence, actor: "system",
                    prevHash: state.PreviousHash);
                string markerPreimage = JsonConvert.SerializeObject(value: marker, settings: _jsonSettings);
                markerHash = AuditHash.Chain(prevHash: state.PreviousHash, jsonLine: markerPreimage);
                AppendLinesToFile(path: _filePath,
                    lines: new List<string>
                    {
                        JsonConvert.SerializeObject(value: marker.WithHash(hash: markerHash), settings: _jsonSettings)
                    }, state: state);
                state.Sequence = markerSequence;
            }

            // WHY: A persisted marker belongs to the shared head even when replacement fails.
            state.PreviousHash = markerHash;
            state.RotationPending = true;
            long rotationIndex = state.LastRotationIndex;
            string rotatedPath;
            do
            {
                rotationIndex = checked(rotationIndex + 1);
                rotatedPath = Path.Combine(path1: _folder, path2: GetRotatedName(index: rotationIndex));
            } while (File.Exists(path: rotatedPath) || Directory.Exists(path: rotatedPath));

            AuditEntry anchor = AuditEntry.ForRotationAnchor(seq: 0, actor: "system",
                previousFileName: Path.GetFileName(path: rotatedPath), previousFileHash: markerHash);
            string anchorPreimage = JsonConvert.SerializeObject(value: anchor, settings: _jsonSettings);
            string anchorHash = AuditHash.Chain(prevHash: markerHash, jsonLine: anchorPreimage);
            string anchorPath = _filePath + ".rotation.tmp";
            File.WriteAllText(path: anchorPath,
                contents: JsonConvert.SerializeObject(value: anchor.WithHash(hash: anchorHash),
                    settings: _jsonSettings) + Environment.NewLine);
            File.Replace(sourceFileName: anchorPath, destinationFileName: _filePath,
                destinationBackupFileName: rotatedPath);

            state.Sequence = 0;
            state.PreviousHash = anchorHash;
            state.RotationPending = false;
            state.LastRotationIndex = rotationIndex;
            ReportPersistence();
            PruneRotatedFilesSafely(state: state);
        }

        private void InitializeRotationIndex(AuditPathStateRegistry.State state)
        {
            foreach (string path in Directory.EnumerateFiles(path: _folder, searchPattern: "audit_*.jsonl",
                         searchOption: SearchOption.TopDirectoryOnly))
                if (TryGetRotatedIndex(name: Path.GetFileName(path: path), index: out long index))
                    state.LastRotationIndex = Math.Max(val1: state.LastRotationIndex, val2: index);
        }

        private void PruneRotatedFilesSafely(AuditPathStateRegistry.State state)
        {
            if (state.Quarantined) return;

            try
            {
                List<(long Index, string Path)> owned = new();
                foreach (string path in Directory.EnumerateFiles(path: _folder, searchPattern: "audit_*.jsonl",
                             searchOption: SearchOption.TopDirectoryOnly))
                {
                    if (!TryGetRotatedIndex(name: Path.GetFileName(path: path), index: out long index) ||
                        (File.GetAttributes(path: path) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    JObject tail = PeekLastLine(path: path);
                    if (tail != null && (int?)tail[propertyName: "Kind"] == (int)AuditEntryKind.RotationMarker &&
                        (string)tail[propertyName: "PolicyDecision"] == "rotated" &&
                        !string.IsNullOrEmpty(value: (string)tail[propertyName: "hash"]))
                        owned.Add(item: (index, path));
                }

                owned.Sort((left, right) => left.Index.CompareTo(value: right.Index));
                for (int i = 0; i < owned.Count - state.MaxRetainedRotatedFiles; i++)
                    File.Delete(path: owned[index: i].Path);

                if (owned.Count > state.MaxRetainedRotatedFiles) ReportPersistence();
            }
            catch (Exception ex)
            {
                // WHY: Rotation already committed; pruning failure must not requeue its entries.
                EnqueueLog(level: LogType.Warning,
                    message: $"[AuditLogWriter] Rotated-file retention failed: {ex.Message}");
            }
        }

        private static string GetRotatedName(long index)
        {
            return "audit_" + index.ToString(format: "D4", provider: CultureInfo.InvariantCulture) + ".jsonl";
        }

        private static bool TryGetRotatedIndex(string name, out long index)
        {
            index = 0;
            const string prefix = "audit_";
            const string suffix = ".jsonl";
            if (string.IsNullOrEmpty(value: name) ||
                !name.StartsWith(value: prefix, comparisonType: StringComparison.Ordinal) ||
                !name.EndsWith(value: suffix, comparisonType: StringComparison.Ordinal))
                return false;

            string digits = name.Substring(startIndex: prefix.Length,
                length: name.Length - prefix.Length - suffix.Length);
            return digits.Length >= 4 && long.TryParse(s: digits, style: NumberStyles.None,
                provider: CultureInfo.InvariantCulture,
                result: out index) && index > 0 && string.Equals(a: name, b: GetRotatedName(index: index),
                comparisonType: StringComparison.Ordinal);
        }

        private static JObject PeekLastLine(string path)
        {
            if (!File.Exists(path: path)) return null;

            using FileStream stream = new(path: path, mode: FileMode.Open, access: FileAccess.Read,
                share: FileShare.ReadWrite);
            long start = Math.Max(val1: 0, val2: stream.Length - 64 * 1024);
            stream.Seek(offset: start, origin: SeekOrigin.Begin);
            using StreamReader reader = new(stream: stream);
            if (start > 0) reader.ReadLine();

            string last = null;
            string line;
            while ((line = reader.ReadLine()) != null) last = line;

            if (last == null && start > 0)
            {
                stream.Seek(offset: 0, origin: SeekOrigin.Begin);
                reader.DiscardBufferedData();
                while ((line = reader.ReadLine()) != null) last = line;
            }

            return TryParseLine(line: last);
        }

        private static JObject TryParseLine(string line)
        {
            try
            {
                return string.IsNullOrWhiteSpace(value: line) ? null : ParseLine(line: line);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static JObject ParseLine(string line)
        {
            using StringReader stringReader = new(s: line);
            using JsonTextReader jsonReader = new(reader: stringReader) { DateParseHandling = DateParseHandling.None };
            return JObject.Load(reader: jsonReader);
        }

#if UNITY_WEBGL
        private async UniTaskVoid FlushLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
                try
                {
                    await UniTask.Delay(millisecondsDelay: FlushIntervalMs, cancellationToken: ct);
                    FlushBatch();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    EnqueueLog(level: LogType.Warning, message: $"[AuditLogWriter] Flush failed: {ex.Message}");
                }
        }
#else
        private void WorkerLoop(CancellationToken ct)
        {
            try
            {
                while (!ct.WaitHandle.WaitOne(FlushIntervalMs))
                {
                    try
                    {
                        FlushBatch();
                    }
                    catch (Exception ex)
                    {
                        EnqueueLog(LogType.Warning, $"[AuditLogWriter] Flush failed: {ex.Message}");
                    }
                }

                DrainOnDispose(DateTime.UtcNow + DisposeDrainDeadline);
            }
            finally
            {
                Volatile.Write(ref _workerCompleted, 1);
                if (Volatile.Read(ref _disposeStarted) != 0)
                {
                    DisposeCancellationSource();
                }
            }
        }
#endif

        private void EnqueueLog(LogType level, string message)
        {
            _diagnostics.Enqueue(level: level, message: message);
        }

        private void FlushBatch()
        {
            if (_queue.IsEmpty && Interlocked.Read(location: ref _droppedCount) ==
                Interlocked.Read(location: ref _lastReportedDroppedCount))
                return;

            using AuditPathStateRegistry.Lease operation = Volatile.Read(location: ref _pathLease)?.Retain();
            if (operation == null) return;

            lock (_flushGate)
            {
                lock (operation.SharedState.Gate)
                {
                    FlushBatchCore(state: operation.SharedState);
                }
            }
        }

        private bool TryFlushBatch(DateTime deadline)
        {
            using AuditPathStateRegistry.Lease operation = Volatile.Read(location: ref _pathLease)?.Retain();
            if (operation == null) return false;

            bool enteredWriter = false;
            bool enteredPath = false;
            try
            {
#if UNITY_WEBGL
                enteredWriter = Monitor.TryEnter(obj: _flushGate);
                enteredPath = enteredWriter && Monitor.TryEnter(obj: operation.SharedState.Gate);
#else
                enteredWriter = Monitor.TryEnter(_flushGate, RemainingMilliseconds(deadline));
                enteredPath = enteredWriter && Monitor.TryEnter(operation.SharedState.Gate,
                    RemainingMilliseconds(deadline));
#endif
                return enteredPath && FlushBatchCore(state: operation.SharedState);
            }
            finally
            {
                if (enteredPath) Monitor.Exit(obj: operation.SharedState.Gate);

                if (enteredWriter) Monitor.Exit(obj: _flushGate);
            }
        }

        private bool FlushBatchCore(AuditPathStateRegistry.State state)
        {
            if (state.Quarantined)
            {
                EnqueueLog(level: LogType.Error, message: "[AuditLogWriter] " + GetQuarantineReason(state: state));
                return false;
            }

            ReportDroppedEntriesIfAny();
            if (_queue.IsEmpty) return true;

            List<AuditEntry> batch = new();
            while (_queue.TryDequeue(result: out AuditEntry entry))
            {
                Interlocked.Decrement(location: ref _queueCount);
                batch.Add(item: entry);
            }

            if (batch.Count == 0) return true;

            try
            {
                if (NeedsRotation(state: state)) RotateNow(state: state);
            }
            catch (Exception ex)
            {
                EnqueueLog(level: LogType.Warning,
                    message: $"[AuditLogWriter] Rotation failed, re-queuing {batch.Count} entries: {ex.Message}");
                RequeueFront(failedBatch: batch);
                return false;
            }

            long localSequence = state.Sequence;
            string localPreviousHash = state.PreviousHash;
            List<string> lines = new(capacity: batch.Count);
            foreach (AuditEntry entry in batch)
            {
                localSequence++;
                // WHY: diagnostic text may contain unpaired UTF-16 surrogates produced by a normal
                // post-marshalling cut. Normalize them to U+FFFD before hashing/serialization so the
                // strict UTF-8 writer never throws and stored preimages match the verifier.
                AuditEntry finalEntry = new(
                    seq: localSequence, kind: entry.Kind, traceId: NormalizeAuditText(value: entry.TraceId),
                    actor: NormalizeAuditText(value: entry.Actor),
                    model: NormalizeAuditText(value: entry.Model),
                    promptHash: NormalizeAuditText(value: entry.PromptHash),
                    toolName: NormalizeAuditText(value: entry.ToolName), args: NormalizeAuditText(value: entry.Args),
                    policyDecision: NormalizeAuditText(value: entry.PolicyDecision),
                    result: NormalizeAuditText(value: entry.Result),
                    resultDetail: NormalizeAuditText(value: entry.ResultDetail), durationMs: entry.DurationMs,
                    worldDiff: NormalizeAuditText(value: entry.WorldDiff),
                    rollbackHandle: NormalizeAuditText(value: entry.RollbackHandle),
                    sourceTag: NormalizeAuditText(value: entry.SourceTag),
                    prevHash: localPreviousHash, hash: "", role: NormalizeAuditText(value: entry.Role));
                string preimage = JsonConvert.SerializeObject(value: finalEntry, settings: _jsonSettings);
                string hash = AuditHash.Chain(prevHash: localPreviousHash, jsonLine: preimage);
                localPreviousHash = hash;
                lines.Add(item: JsonConvert.SerializeObject(value: finalEntry.WithHash(hash: hash),
                    settings: _jsonSettings));
            }

            try
            {
                AppendLinesToFile(path: _filePath, lines: lines, state: state);
                state.Sequence = localSequence;
                state.PreviousHash = localPreviousHash;
                return true;
            }
            catch (Exception ex)
            {
                EnqueueLog(level: LogType.Warning,
                    message: $"[AuditLogWriter] Write failed, re-queuing {batch.Count} entries: {ex.Message}");
                RequeueFront(failedBatch: batch);
                return false;
            }
        }

        private void RequeueFront(List<AuditEntry> failedBatch)
        {
            List<AuditEntry> trailing = new();
            while (_queue.TryDequeue(result: out AuditEntry entry))
            {
                Interlocked.Decrement(location: ref _queueCount);
                trailing.Add(item: entry);
            }

            foreach (AuditEntry entry in failedBatch) EnqueueRaw(entry: entry);

            foreach (AuditEntry entry in trailing) EnqueueRaw(entry: entry);
        }

        private void ReportDroppedEntriesIfAny()
        {
            long dropped = Interlocked.Read(location: ref _droppedCount);
            if (dropped != _lastReportedDroppedCount)
            {
                _lastReportedDroppedCount = dropped;
                EnqueueRaw(entry: AuditEntry.ForQueueDropped(seq: 0, actor: "system", droppedCount: dropped));
            }
        }

        private void AppendLinesToFile(string path, List<string> lines, AuditPathStateRegistry.State state)
        {
            ThrowIfQuarantined(state: state);
            Func<bool> simulateFailure = SimulateWriteFailureForTesting;
            if (simulateFailure != null && simulateFailure())
                throw new IOException(message: "Simulated write failure (test hook).");

            long originalLength = File.Exists(path: path) ? new FileInfo(fileName: path).Length : 0;
            bool appendWriteAttempted = false;
            try
            {
                using FileStream stream = new(path: path, mode: FileMode.OpenOrCreate, access: FileAccess.ReadWrite,
                    share: FileShare.Read);
                bool needsNewline = originalLength > 0 && !EndsWithNewline(stream: stream);
                stream.Seek(offset: 0, origin: SeekOrigin.End);
                using (StreamWriter writer = new(stream: stream,
                           encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false,
                               throwOnInvalidBytes: true), bufferSize: 1024, leaveOpen: true))
                {
                    if (needsNewline)
                    {
                        appendWriteAttempted = true;
                        writer.WriteLine();
                    }

                    for (int i = 0; i < lines.Count; i++)
                    {
                        appendWriteAttempted = true;
                        writer.WriteLine(value: lines[index: i]);
                        Action afterFirstLine = AfterFirstLineFlushedForTesting;
                        if (i == 0 && afterFirstLine != null)
                        {
                            writer.Flush();
                            stream.Flush();
                            afterFirstLine();
                        }
                    }
                }

                stream.Flush();
            }
            catch (Exception appendFailure)
            {
                if (!appendWriteAttempted) throw;

                // WHY: Both using scopes have ended before rollback, including their failing disposals.
                try
                {
                    BeforeRollbackForTesting?.Invoke();
                    using FileStream rollback = new(path: path, mode: FileMode.OpenOrCreate, access: FileAccess.Write,
                        share: FileShare.Read);
                    rollback.SetLength(value: originalLength);
                    rollback.Flush();
                }
                catch (Exception rollbackFailure)
                {
                    state.RecoveryLength = originalLength;
                    state.RecoverySequence = state.Sequence;
                    state.RecoveryHash = state.PreviousHash;
                    Volatile.Write(location: ref state.Quarantined, value: true);
                    state.AppendFailure = appendFailure.ToString();
                    state.RollbackFailure = rollbackFailure.ToString();
                    throw new IOException(message: GetQuarantineReason(state: state),
                        innerException: new AggregateException(appendFailure, rollbackFailure));
                }

                throw;
            }

            ReportPersistence();
        }

        private static string GetQuarantineReason(AuditPathStateRegistry.State state)
        {
            return "Audit path is quarantined after append rollback failed. " +
                   "Restore the saved pre-append bytes and request verified recovery. Append failure: " +
                   state.AppendFailure + " Rollback failure: " + state.RollbackFailure;
        }

        private static void ThrowIfQuarantined(AuditPathStateRegistry.State state)
        {
            if (state.Quarantined) throw new InvalidOperationException(message: GetQuarantineReason(state: state));
        }

        private void ReportPersistence()
        {
            try
            {
                Func<bool> persistenceArmed = PersistenceArmedForTesting;
                if (!(persistenceArmed == null ? CoreAiWebGlPersistence.Sync() : persistenceArmed()))
                    EnqueueLog(level: LogType.Error,
                        message:
                        "[AuditLogWriter] Audit bytes were written, but automatic WebGL persistence is not armed.");
            }
            catch (Exception ex)
            {
                EnqueueLog(level: LogType.Error,
                    message:
                    "[AuditLogWriter] Audit bytes were written, but persistence arming could not be checked: " +
                    ex.Message);
            }
        }

        private static bool EndsWithNewline(FileStream stream)
        {
            if (stream.Length == 0) return true;

            stream.Seek(offset: -1, origin: SeekOrigin.End);
            return stream.ReadByte() == '\n';
        }

        // WHY: unpaired UTF-16 surrogates cannot be encoded by the strict UTF-8 writer and would
        // poison a whole requeued batch. Replace only lone surrogates; valid pairs stay unchanged.
        private static string NormalizeAuditText(string value)
        {
            if (string.IsNullOrEmpty(value: value)) return value ?? "";

            char[] buffer = null;
            int write = 0;
            bool changed = false;
            int i = 0;
            while (i < value.Length)
            {
                char current = value[index: i];
                if (char.IsHighSurrogate(c: current) && i + 1 < value.Length &&
                    char.IsLowSurrogate(c: value[index: i + 1]))
                {
                    if (changed)
                    {
                        buffer[write++] = current;
                        buffer[write++] = value[index: i + 1];
                    }

                    i += 2;
                    continue;
                }

                if (char.IsHighSurrogate(c: current) || char.IsLowSurrogate(c: current))
                {
                    if (!changed)
                    {
                        buffer = value.ToCharArray();
                        changed = true;
                        write = i;
                    }

                    buffer[write++] = '\uFFFD';
                    i++;
                    continue;
                }

                if (changed) buffer[write++] = current;

                i++;
            }

            if (!changed) return value;

            return new string(value: buffer, startIndex: 0, length: write);
        }
    }
}
