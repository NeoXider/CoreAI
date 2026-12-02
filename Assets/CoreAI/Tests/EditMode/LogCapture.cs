using System;
using System.Collections.Generic;
using CoreAI.Logging;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Routes <see cref="Log.Instance"/> to a list for the scope of a test and restores the host's logger on dispose,
    /// so an error the test provokes on purpose is asserted instead of failing a Unity run as an unexpected log.
    /// </summary>
    internal sealed class LogCapture : ILog, IDisposable
    {
        private readonly ILog _host;
        private readonly List<string> _errors = new();

        public LogCapture()
        {
            _host = Log.Instance;
            Log.Instance = this;
        }

        /// <summary>The errors logged while the capture was active, oldest first.</summary>
        public IReadOnlyList<string> Errors
        {
            get
            {
                lock (_errors)
                    return _errors.ToArray();
            }
        }

        /// <summary>True when an error containing <paramref name="text"/> was logged.</summary>
        public bool HasError(string text)
        {
            lock (_errors)
                return _errors.Exists(match: error => error.Contains(value: text));
        }

        public void Debug(string message, string tag = null)
        {
        }

        public void Info(string message, string tag = null)
        {
        }

        public void Warn(string message, string tag = null)
        {
        }

        public void Error(string message, string tag = null)
        {
            lock (_errors)
                _errors.Add(item: message ?? "");
        }

        public void Dispose()
        {
            if (ReferenceEquals(objA: Log.Instance, objB: this)) Log.Instance = _host;
        }
    }
}
