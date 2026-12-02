using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;

namespace CoreAI.Threading
{
    /// <summary>
    /// Unity convenience APIs for managed Core work. Code reachable on Web must keep
    /// its await context, including async wrappers around these operations. Do not use
    /// <c>ConfigureAwait(false)</c> there.
    /// </summary>
    public static class CoreAiWork
    {
        /// <summary>Force subsequent managed, kernel and job operations onto the sliced path.</summary>
        public static bool ForceSliced
        {
            get => UnityWorkScheduler.Default.ForceSliced;
            set => UnityWorkScheduler.Default.ForceSliced = value;
        }

        /// <summary>True when managed work can run on a native pool worker.</summary>
        public static bool Threaded => UnityWorkScheduler.Default.Threaded;

        /// <summary>Describes the managed work path in Unity.</summary>
        public static string ThreadingReason => Threaded
            ? "Managed work uses the native pool."
            : "Managed work uses PlayerLoop slices.";

        /// <summary>Runs detached managed work through the tracked Unity session.</summary>
        public static ValueTask<T> RunAsync<T>(T work, TimeSpan budget, CancellationToken cancellationToken = default)
            where T : struct, IWorkItem =>
            UnityWorkScheduler.Default.RunWithBudget(work: work, budget: budget, cancellationToken: cancellationToken);

        [Conditional("UNITY_EDITOR")]
        [Conditional("DEVELOPMENT_BUILD")]
        internal static void AssertMainThread()
        {
            if (!PlayerLoopHelper.IsMainThread)
                throw new InvalidOperationException(message: "Start Unity work on the Unity main thread.");
        }
    }
}
