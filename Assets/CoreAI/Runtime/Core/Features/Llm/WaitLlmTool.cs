using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;

namespace CoreAI.Ai
{
    /// <summary>
    /// Lets an agent deliberately wait before continuing the same tool-calling turn.
    /// </summary>
    public sealed class WaitLlmTool : LlmToolBase, IAIFunctionLlmTool
    {
        public const double DefaultMaxSeconds = 60d;

        /// <summary>The longest background wait (a reminder), in seconds.</summary>
        public const double MaxBackgroundSeconds = 3600d;

        private const string BackgroundDescription =
            "Run in the background: answers at once; you are told when it is over, with reason as your note.";

        private readonly double _maxSeconds;
        private readonly ILlmAsyncMarshaler _asyncMarshaler;

        public WaitLlmTool(double maxSeconds = DefaultMaxSeconds, ILlmAsyncMarshaler asyncMarshaler = null)
        {
            _maxSeconds = maxSeconds > 0d && !double.IsNaN(d: maxSeconds) && !double.IsInfinity(d: maxSeconds)
                ? maxSeconds
                : DefaultMaxSeconds;
            // WHY: the portable default is PassThrough, whose DelayAsync falls back to Task.Delay.
            // On WebGL Task.Delay never fires (there is no timer), so a Unity host must pass its
            // frame-driven marshaler here (UnityMainThreadLlmAsyncMarshaler.DelayAsync).
            _asyncMarshaler = asyncMarshaler ?? PassThroughLlmAsyncMarshaler.Instance;
        }

        public override string Name => "wait";

        public override string Description =>
            "Pause for a requested number of seconds, then return control to the model so it can continue. " +
            "Use for polling, cooldowns, async game state changes, or waiting for an external process.";

        public override string ParametersSchema => JsonParams(
            ("seconds", "number", true,
                $"Seconds to wait. Must be greater than 0; values above {_maxSeconds:0.###} are clamped to that maximum."),
            ("reason", "string", false, "Short reason for the wait, used only for diagnostics."),
            ("background", "boolean", false, BackgroundDescription)
        );

        public override bool AllowDuplicates => true;

        public AIFunction CreateAIFunction()
        {
            Func<double, string, bool, CancellationToken, Task<string>> func = ExecuteAsync;
            AIFunctionFactoryOptions options = new()
            {
                Name = Name,
                Description = Description
            };
            return AIFunctionFactory.Create(method: func, options: options);
        }

        /// <summary>Runs the wait and returns the serialized result.</summary>
        /// <param name="seconds">Seconds to wait. Must be greater than 0; values above the configured maximum are clamped.</param>
        /// <param name="reason">Short reason for the wait, used only for diagnostics.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        // WHY: MEAI awaits this task with ConfigureAwait(false) inside its binary. In the WebGL player
        // the result must be published with the host SynchronizationContext cleared, or the model turn
        // never resumes after an asynchronously completed body (see MeaiToolTaskBridge).
        public Task<string> ExecuteAsync(
            [Description(
                description:
                "Seconds to wait. Must be greater than 0; values above the configured maximum are clamped.")]
            double seconds,
            [Description(description: "Short reason for the wait, used only for diagnostics.")]
            string reason = "",
            [Description(description: BackgroundDescription)]
            bool background = false,
            CancellationToken cancellationToken = default)
        {
            return MeaiToolTaskBridge.Publish(body: ExecuteBodyAsync(seconds: seconds, reason: reason,
                background: background, cancellationToken: cancellationToken));
        }

        private async Task<string> ExecuteBodyAsync(double seconds, string reason, bool background,
            CancellationToken cancellationToken)
        {
            if (double.IsNaN(d: seconds) || double.IsInfinity(d: seconds) || seconds <= 0d)
                return Serialize(result: new WaitResult
                {
                    Success = false,
                    Error = "seconds must be greater than 0."
                });

            if (background)
            {
                // WHY a timer job and no delay: the turn goes on or ends, and the registry's pump (frame-driven in a
                // player, the fake clock in a test) ends the wait; its completion carries the agent's own note.
                double length = Math.Min(val1: seconds, val2: MaxBackgroundSeconds);
                string label = string.IsNullOrWhiteSpace(value: reason)
                    ? "a " + length.ToString(format: "0.#", provider: CultureInfo.InvariantCulture) + " s wait"
                    : reason.Trim();
                return ToolJobScope.TryStartInBackground(kind: Name, label: label,
                    work: ToolJobWorks.Timer(seconds: length, note: reason), toolResult: out string started,
                    refusal: out string refusal)
                    ? started
                    : Serialize(result: new WaitResult { Success = false, Error = refusal });
            }

            double clamped = Math.Min(val1: seconds, val2: _maxSeconds);
            // WHY: the delay is scheduled by the host, not by System.Threading.Timer. On WebGL a
            // direct Task.Delay never fires, so calling it here would hang the model turn silently.
            int milliseconds = (int)Math.Min(val1: Math.Max(val1: clamped * 1000d, val2: 1d), val2: int.MaxValue);
            await _asyncMarshaler.DelayAsync(milliseconds: milliseconds, cancellationToken: cancellationToken);

            return Serialize(result: new WaitResult
            {
                Success = true,
                Message = $"DONE: waited {clamped:0.###} second(s).",
                RequestedSeconds = seconds,
                WaitedSeconds = clamped,
                Reason = reason ?? ""
            });
        }

        private static string Serialize(WaitResult result)
        {
            return JsonConvert.SerializeObject(value: result);
        }

        public sealed class WaitResult
        {
            public bool Success { get; set; }
            public string Message { get; set; }
            public string Error { get; set; }
            public double RequestedSeconds { get; set; }
            public double WaitedSeconds { get; set; }
            public string Reason { get; set; }
        }
    }
}
