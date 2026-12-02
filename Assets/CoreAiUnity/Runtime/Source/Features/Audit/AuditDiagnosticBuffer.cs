using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace CoreAI.Features.Audit
{
    internal sealed class AuditDiagnosticBuffer
    {
        private readonly object _gate = new();
        private readonly Queue<(LogType Level, string Message)> _queue = new();
        private readonly int _capacity;
        private readonly int _deliveryBudget;
        private readonly Action<LogType, string> _sink;
        private long _droppedCount;
        private long _deliveryFailureCount;
        private int _draining;
        private bool _closed;

        internal AuditDiagnosticBuffer(AuditLogWriterOptions options)
        {
            _capacity = options.DiagnosticQueueCapacity;
            _deliveryBudget = options.MaxDiagnosticsPerPump;
            _sink = options.DiagnosticSink ?? WriteUnityLog;
        }

        internal int Count
        {
            get
            {
                lock (_gate)
                {
                    return _queue.Count;
                }
            }
        }

        internal long DroppedCount => Interlocked.Read(location: ref _droppedCount);
        internal long DeliveryFailureCount => Interlocked.Read(location: ref _deliveryFailureCount);

        internal void Enqueue(LogType level, string message)
        {
            lock (_gate)
            {
                if (_closed)
                {
                    Interlocked.Increment(location: ref _droppedCount);
                    return;
                }

                if (_queue.Count == _capacity)
                {
                    _queue.Dequeue();
                    Interlocked.Increment(location: ref _droppedCount);
                }

                _queue.Enqueue(item: (level, message));
            }
        }

        internal void Drain()
        {
            if (!PlayerLoopHelper.IsMainThread ||
                Interlocked.CompareExchange(location1: ref _draining, value: 1, comparand: 0) != 0) return;

            try
            {
                int count;
                lock (_gate)
                {
                    count = Math.Min(val1: _queue.Count, val2: _deliveryBudget);
                }

                for (int i = 0; i < count; i++)
                {
                    (LogType Level, string Message) diagnostic;
                    lock (_gate)
                    {
                        if (_queue.Count == 0) break;

                        diagnostic = _queue.Dequeue();
                    }

                    try
                    {
                        _sink(arg1: diagnostic.Level, arg2: diagnostic.Message);
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(location: ref _deliveryFailureCount);
                    }
                }
            }
            finally
            {
                Volatile.Write(location: ref _draining, value: 0);
            }
        }

        internal void Close()
        {
            lock (_gate)
            {
                _closed = true;
                Interlocked.Add(location1: ref _droppedCount, value: _queue.Count);
                _queue.Clear();
            }
        }

        private static void WriteUnityLog(LogType level, string message)
        {
            switch (level)
            {
                case LogType.Warning:
                    Debug.LogWarning(message: message);
                    break;
                case LogType.Error:
                case LogType.Exception:
                case LogType.Assert:
                    Debug.LogError(message: message);
                    break;
                default:
                    Debug.Log(message: message);
                    break;
            }
        }
    }

    internal sealed class AuditDiagnosticPump : IPlayerLoopItem, IDisposable
    {
        private AuditDiagnosticBuffer _buffer;

        internal AuditDiagnosticPump(AuditDiagnosticBuffer buffer)
        {
            _buffer = buffer;
        }

        internal bool IsAttached => Volatile.Read(location: ref _buffer) != null;

        public bool MoveNext()
        {
            AuditDiagnosticBuffer buffer = Volatile.Read(location: ref _buffer);
            if (buffer == null) return false;

            buffer.Drain();
            return Volatile.Read(location: ref _buffer) != null;
        }

        public void Dispose()
        {
            Interlocked.Exchange(location1: ref _buffer, value: null);
        }
    }
}
