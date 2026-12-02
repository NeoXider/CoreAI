using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Authority;
using CoreAI.Logging;

namespace CoreAI.Ai
{
    /// <summary>
    /// Convenience methods that run an <see cref="AgentConfig"/> through the global
    /// <see cref="CoreAIAgent"/> facade or an explicitly supplied orchestrator.
    /// </summary>
    public static class AgentConfigExtensions
    {
        /// <summary>
        /// Sends a single prompt through the global orchestrator using this agent's role id.
        /// </summary>
        /// <param name="config">Agent configuration produced by <see cref="AgentBuilder.Build"/>.</param>
        /// <param name="message">User or gameplay prompt to send to the agent.</param>
        /// <param name="priority">Queue priority forwarded to <see cref="AiTaskRequest.Priority"/>.</param>
        /// <param name="cancellationToken">Cancellation token for the orchestration call.</param>
        /// <example>
        /// await merchant.AskAsync("Show me your swords");
        /// </example>
        public static Task<string> AskAsync(
            this AgentConfig config,
            string message,
            int priority = 0,
            CancellationToken cancellationToken = default)
        {
            return AskAsync(config: config, orchestrator: CoreAIAgent.Orchestrator, message: message,
                priority: priority, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Sends a single prompt through the supplied orchestrator using this agent's role id.
        /// The first ask for a role waits for asynchronous skill hydration; a ready role uses the
        /// cheap existing readiness path with no storage reread.
        /// </summary>
        public static Task<string> AskAsync(
            this AgentConfig config,
            IAiOrchestrationService orchestrator,
            string message,
            int priority = 0,
            CancellationToken cancellationToken = default)
        {
            AgentMemoryPolicy policy = ResolvePolicyForAsk(config: config);
            if (policy.HasRole(roleId: config.RoleId))
                return RunAskAsync(config: config, orchestrator: orchestrator, message: message, priority: priority,
                    cancellationToken: cancellationToken, policy: policy);

            return EnsureRegisteredAndAskAsync(config: config, orchestrator: orchestrator, message: message,
                priority: priority,
                cancellationToken: cancellationToken, policy: policy);
        }

        private static AgentMemoryPolicy ResolvePolicyForAsk(AgentConfig config)
        {
            if (string.IsNullOrWhiteSpace(value: config?.RoleId))
                throw new InvalidOperationException(message: "Role id is missing. Provide RoleId in AgentBuilder.");

            AgentMemoryPolicy policy = CoreAIAgent.Policy;
            if (policy == null)
                throw new InvalidOperationException(
                    message:
                    $"Cannot run agent '{config.RoleId}': CoreAIAgent.Policy is null. Initialize CoreAI first " +
                    "(add CoreAILifetimeScope to the scene / run CoreAI setup) before asking an agent.");

            return policy;
        }

        private static Task<string> RunAskAsync(
            AgentConfig config,
            IAiOrchestrationService orchestrator,
            string message,
            int priority,
            CancellationToken cancellationToken,
            AgentMemoryPolicy policy = null)
        {
            if (orchestrator == null)
                throw new InvalidOperationException(
                    message:
                    "Orchestrator is null. Make sure CoreAILifetimeScope is initialized or pass orchestrator explicitly.");

            IActorIdentityProvider actorIdentityProvider = CoreAIAgent.ActorIdentityProvider;
            if (actorIdentityProvider == null)
                throw new InvalidOperationException(
                    message: "Actor identity provider is null. Initialize CoreAI before asking an agent.");

            ActorContext actorContext = actorIdentityProvider.GetActorContext(roleId: config.RoleId);

            return orchestrator.RunTaskAsync(task: new AiTaskRequest
            {
                RoleId = config.RoleId,
                RoutingProfileId = ResolveRoutingProfileId(config: config, policy: policy),
                Hint = message,
                Priority = priority,
                ActorContext = actorContext,
                CancellationScope = actorContext.SessionId
            }, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// The agent's own routing profile, else the one its role definition prefers, else none.
        /// </summary>
        private static string ResolveRoutingProfileId(AgentConfig config, AgentMemoryPolicy policy)
        {
            if (!string.IsNullOrWhiteSpace(value: config.LlmProfileId)) return config.LlmProfileId;

            return policy != null &&
                   policy.TryGetRoutingProfile(roleId: config.RoleId, routingProfileId: out string routingProfileId)
                ? routingProfileId
                : "";
        }

        private static async Task<string> EnsureRegisteredAndAskAsync(
            AgentConfig config,
            IAiOrchestrationService orchestrator,
            string message,
            int priority,
            CancellationToken cancellationToken,
            AgentMemoryPolicy policy)
        {
            // WHY: The first ask for a role registers the built config, so `Build()` + `Ask*()` just
            // works without an explicit `ApplyToPolicy(CoreAIAgent.Policy)` call. Registration hydrates
            // asynchronously before dispatch; concurrent first asks share one registration.
            await AgentRoleRegistration.EnsureReadyAsync(policy: policy, config: config,
                cancellationToken: cancellationToken);
            return await RunAskAsync(config: config, orchestrator: orchestrator, message: message, priority: priority,
                cancellationToken: cancellationToken, policy: policy);
        }

        /// <summary>
        /// Convenience fire-and-forget prompt through the global orchestrator; invokes
        /// <paramref name="onDone"/> with the final response. The primary idiom is
        /// <see cref="AskAsync(AgentConfig, string, int, CancellationToken)"/> — use this overload
        /// only from callback-style call sites (UnityEvents, legacy code) where awaiting is awkward.
        /// The callback is marshaled to the caller's <see cref="SynchronizationContext"/> when one
        /// exists, for example the Unity main thread; when called from a thread without a
        /// <see cref="SynchronizationContext"/>, the callback may be invoked on a background thread,
        /// and the caller must not touch UnityEngine APIs in that case.
        /// Errors are logged, not thrown.
        /// </summary>
        /// <param name="config">Agent configuration produced by <see cref="AgentBuilder.Build"/>.</param>
        /// <param name="message">User or gameplay prompt to send to the agent.</param>
        /// <param name="onDone">
        /// Optional callback invoked after a successful response; a failed turn (no answer) is logged and does not call
        /// it.
        /// </param>
        /// <param name="priority">Queue priority forwarded to <see cref="AiTaskRequest.Priority"/>.</param>
        public static void AskWithCallback(
            this AgentConfig config,
            string message,
            Action<string> onDone = null,
            int priority = 0)
        {
            AskWithCallback(config: config, message: message, onDone: onDone, cancellationToken: CancellationToken.None,
                priority: priority);
        }

        /// <summary>
        /// <see cref="AskWithCallback(AgentConfig,string,Action{string},int)"/> bound to the caller's lifetime: when
        /// <paramref name="cancellationToken"/> is cancelled (for example a destroyed component's
        /// <c>destroyCancellationToken</c>) the request is cancelled and <paramref name="onDone"/> is never called,
        /// even when the answer arrives later. The token comes before the callback, so an existing positional call
        /// such as <c>AskWithCallback("hi", done, default)</c> still binds to the priority overload.
        /// </summary>
        public static void AskWithCallback(
            this AgentConfig config,
            string message,
            CancellationToken cancellationToken,
            Action<string> onDone,
            int priority = 0)
        {
            // WHY: Capture the caller's synchronization context (Unity main thread when called from it)
            // WHY: so onDone is safe to use with Unity APIs even when the awaited work resumed elsewhere.
            // WHY: The awaits inside no longer detach from the context themselves: a detached continuation
            // WHY: is not merely "on another thread" in a WebGL player, it is a continuation that never runs.
            _ = RunAskFireAndForgetAsync(config: config, message: message, onDone: onDone, priority: priority,
                callbackContext: SynchronizationContext.Current, cancellationToken: cancellationToken);
        }

        /// <summary>Legacy alias of <see cref="AskWithCallback"/>.</summary>
        [Obsolete(message: "Use AskAsync (primary, awaitable) or AskWithCallback (fire-and-forget convenience).")]
        public static void Ask(
            this AgentConfig config,
            string message,
            Action<string> onDone = null,
            int priority = 0)
        {
            AskWithCallback(config: config, message: message, onDone: onDone, priority: priority);
        }

        private static async Task RunAskFireAndForgetAsync(
            AgentConfig config,
            string message,
            Action<string> onDone,
            int priority,
            SynchronizationContext callbackContext,
            CancellationToken cancellationToken)
        {
            try
            {
                string result = await AskAsync(config: config, message: message, priority: priority,
                    cancellationToken: cancellationToken);
                if (onDone == null || cancellationToken.IsCancellationRequested) return;

                if (result == null)
                {
                    Log.Instance.Warn(message: $"AskWithCallback for agent '{config.RoleId}' got no answer; the " +
                                               "callback is not called for a failed turn.", tag: LogTag.Llm);
                    return;
                }

                if (callbackContext != null)
                    callbackContext.Post(state =>
                    {
                        // WHY: the owner may be destroyed between the post and this run.
                        if (!cancellationToken.IsCancellationRequested) onDone(obj: (string)state);
                    }, state: result);
                else
                    onDone(obj: result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // WHY: the caller's lifetime ended; there is nobody left to tell.
            }
            catch (Exception ex)
            {
                Log.Instance.Error(message: $"AskWithCallback failed for agent '{config.RoleId}': {ex}",
                    tag: LogTag.Llm);
            }
        }

        /// <summary>Clears the persisted chat history of this agent role.</summary>
        public static void ClearChatHistory(this AgentConfig config)
        {
            if (CoreAIAgent.MemoryStore == null)
            {
                Log.Instance.Warn(message: "Cannot clear memory: CoreAIAgent.MemoryStore is not initialized.",
                    tag: LogTag.Memory);
                return;
            }

            CoreAIAgent.MemoryStore.ClearChatHistory(roleId: config.RoleId);
        }

        /// <summary>Clears the long-term memory of this agent role.</summary>
        public static void ClearLongTermMemory(this AgentConfig config)
        {
            if (CoreAIAgent.MemoryStore == null)
            {
                Log.Instance.Warn(message: "Cannot clear memory: CoreAIAgent.MemoryStore is not initialized.",
                    tag: LogTag.Memory);
                return;
            }

            CoreAIAgent.MemoryStore.Clear(roleId: config.RoleId);
        }

        /// <summary>Clears either or both stores of this agent role when a memory store is registered.</summary>
        public static void ClearContext(this AgentConfig config, bool clearChatHistory = true,
            bool clearLongTermMemory = true)
        {
            if (clearChatHistory) config.ClearChatHistory();
            if (clearLongTermMemory) config.ClearLongTermMemory();
        }

        /// <summary>Clears both stores; use <see cref="ClearContext"/> to name what should be cleared.</summary>
        [Obsolete(message: "Use ClearContext, ClearChatHistory or ClearLongTermMemory.")]
        public static void ClearMemory(this AgentConfig config)
        {
            config.ClearContext(clearChatHistory: true, clearLongTermMemory: true);
        }
    }

    /// <summary>
    /// Per-policy/per-role asynchronous registration gate. Concurrent first registrations share one
    /// hydration; an explicit apply performs a serialized replacement. Lifetime is bounded: the
    /// table dies with the policy, and per-role slots are cleared when their registration settles.
    /// A failed or canceled registration stays retryable and never marks the role ready.
    /// </summary>
    internal static class AgentRoleRegistration
    {
        private sealed class PolicySlots
        {
            public readonly object Sync = new();
            public readonly Dictionary<string, Task> Active = new(comparer: StringComparer.Ordinal);
        }

        private static readonly ConditionalWeakTable<AgentMemoryPolicy, PolicySlots> Tables = new();

        private static readonly object PendingSync = new();
        private static readonly List<AgentConfig> PendingConfigs = new();

        /// <summary>Number of configs built before CoreAI started and not applied yet.</summary>
        internal static int PendingCount
        {
            get
            {
                lock (PendingSync)
                {
                    return PendingConfigs.Count;
                }
            }
        }

        /// <summary>
        /// Queues a config built while no global policy existed; a later config for the same role replaces it.
        /// </summary>
        internal static void QueuePending(AgentConfig config)
        {
            string roleId = config?.RoleId?.Trim();
            if (string.IsNullOrEmpty(value: roleId)) return;

            lock (PendingSync)
            {
                PendingConfigs.RemoveAll(queued =>
                    string.Equals(a: queued.RoleId?.Trim(), b: roleId, comparisonType: StringComparison.Ordinal));
                PendingConfigs.Add(item: config);
            }
        }

        /// <summary>True when a config for <paramref name="roleId"/> is waiting for CoreAI to start.</summary>
        internal static bool IsPending(string roleId)
        {
            string trimmed = roleId?.Trim();
            if (string.IsNullOrEmpty(value: trimmed)) return false;

            lock (PendingSync)
            {
                foreach (AgentConfig queued in PendingConfigs)
                    if (string.Equals(a: queued.RoleId?.Trim(), b: trimmed, comparisonType: StringComparison.Ordinal))
                        return true;
            }

            return false;
        }

        /// <summary>
        /// Applies and clears the queue in build order. A config that fails to apply is logged and skipped, so
        /// one broken agent cannot stop CoreAI's initialisation or the agents queued after it.
        /// </summary>
        internal static int ApplyPending(AgentMemoryPolicy policy)
        {
            List<AgentConfig> batch;
            lock (PendingSync)
            {
                if (PendingConfigs.Count == 0) return 0;

                batch = new List<AgentConfig>(collection: PendingConfigs);
                PendingConfigs.Clear();
            }

            int applied = 0;
            foreach (AgentConfig config in batch)
                try
                {
                    config.ApplyToPolicy(policy: policy);
                    applied++;
                }
                catch (Exception ex)
                {
                    (Log.Instance ?? NullLog.Instance).Error(
                        message: $"[AgentBuilder:{config.RoleId}] The agent built before CoreAI started could not be " +
                                 $"registered: {ex.GetType().Name}: {ex.Message}",
                        tag: LogTag.Core);
                }

            return applied;
        }

        /// <summary>Drops every queued config.</summary>
        internal static void ClearPending()
        {
            lock (PendingSync)
            {
                PendingConfigs.Clear();
            }
        }

        public static Task EnsureReadyAsync(AgentMemoryPolicy policy, AgentConfig config,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return policy.HasRole(roleId: config.RoleId)
                ? Task.CompletedTask
                : EnsureReadySlowAsync(policy: policy, config: config, cancellationToken: cancellationToken);
        }

        public static async Task ApplyReplacementAsync(AgentMemoryPolicy policy, AgentConfig config,
            CancellationToken cancellationToken)
        {
            string roleId = config.RoleId;
            if (string.IsNullOrWhiteSpace(value: roleId))
                throw new InvalidOperationException(message: "Role id is missing. Provide RoleId in AgentBuilder.");

            roleId = roleId.Trim();
            cancellationToken.ThrowIfCancellationRequested();
            PolicySlots table = Tables.GetValue(key: policy, _ => new PolicySlots());
            while (true)
            {
                TaskCompletionSource<bool> owned = null;
                Task prior;
                lock (table.Sync)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!table.Active.TryGetValue(key: roleId, value: out prior))
                    {
                        owned = new TaskCompletionSource<bool>(
                            creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                        table.Active.Add(key: roleId, value: owned.Task);
                    }
                }

                if (owned != null)
                {
                    // WHY: Once ownership is published, all exits must settle and remove it,
                    // including cancellation between acquisition and preparation.
                    await PublishOwnedAsync(table: table, roleId: roleId, owned: owned, config: config, policy: policy,
                        cancellationToken: cancellationToken);
                    await owned.Task;
                    return;
                }

                try
                {
                    await AwaitSharedAsync(shared: prior, cancellationToken: cancellationToken);
                }
                catch (Exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // WHY: An explicit replacement may recover after the previous owner failed.
                }
            }
        }

        private static Task EnsureReadySlowAsync(AgentMemoryPolicy policy, AgentConfig config,
            CancellationToken cancellationToken)
        {
            string roleId = config.RoleId.Trim();
            PolicySlots table = Tables.GetValue(key: policy, _ => new PolicySlots());
            TaskCompletionSource<bool> owned = null;
            Task shared;
            lock (table.Sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (policy.HasRole(roleId: roleId)) return Task.CompletedTask;

                if (!table.Active.TryGetValue(key: roleId, value: out shared))
                {
                    owned = new TaskCompletionSource<bool>(
                        creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
                    shared = owned.Task;
                    table.Active.Add(key: roleId, value: shared);
                }
            }

            if (owned != null)
                // WHY: Shared hydration outlives any individual waiter, including its initiator.
                // This runner catches all failures; the shared completion exposes them to waiters.
                _ = PublishOwnedAsync(table: table, roleId: roleId, owned: owned, config: config, policy: policy,
                    cancellationToken: CancellationToken.None);

            return AwaitSharedAsync(shared: shared, cancellationToken: cancellationToken);
        }

        private static async Task PublishOwnedAsync(PolicySlots table, string roleId,
            TaskCompletionSource<bool> owned, AgentConfig config, AgentMemoryPolicy policy,
            CancellationToken cancellationToken)
        {
            Exception failure = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await config.PublishPreparedAsync(policy: policy, cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                lock (table.Sync)
                {
                    // WHY: Remove and settle in one critical section. No waiter can acquire a
                    // detached slot, and completed role ids consume no registration-table entries.
                    if (table.Active.TryGetValue(key: roleId, value: out Task current) &&
                        ReferenceEquals(objA: current, objB: owned.Task))
                        table.Active.Remove(key: roleId);

                    if (failure is OperationCanceledException canceled)
                    {
                        owned.TrySetCanceled(cancellationToken: canceled.CancellationToken);
                    }
                    else if (failure != null)
                    {
                        owned.TrySetException(exception: failure);
                        // WHY: All waiters may have canceled; observe without consuming the
                        // failure, which still propagates to every remaining shared waiter.
                        _ = owned.Task.Exception;
                    }
                    else
                    {
                        owned.TrySetResult(result: true);
                    }
                }
            }
        }

        private static async Task AwaitSharedAsync(Task shared, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (shared.IsCompleted || !cancellationToken.CanBeCanceled)
            {
                await shared;
                return;
            }

            // WHY not Task.WhenAny(shared, canceled.Task): `shared` deliberately completes with
            // RunContinuationsAsynchronously (it is settled UNDER the role table lock, see
            // PublishOwnedAsync), and WhenAny's internal continuation captures no SynchronizationContext.
            // In a WebGL player that continuation is handed to a thread pool that does not exist, so
            // waiting for a role to become ready - and with it the preparation of its skills - hangs
            // silently and forever. Here the continuation is scheduled on the host context explicitly,
            // and what we await is a plain promise without the inline ban, i.e. a normal
            // context-capturing await.
            TaskScheduler continuationScheduler = SynchronizationContext.Current != null
                ? TaskScheduler.FromCurrentSynchronizationContext()
                : TaskScheduler.Default;
            TaskCompletionSource<bool> settled = new();
            using (cancellationToken.Register(
                       state => ((TaskCompletionSource<bool>)state).TrySetResult(result: true), state: settled,
                       useSynchronizationContext: false))
            {
                _ = shared.ContinueWith(
                    (_, state) => ((TaskCompletionSource<bool>)state).TrySetResult(result: true),
                    state: settled, cancellationToken: CancellationToken.None,
                    continuationOptions: TaskContinuationOptions.None, scheduler: continuationScheduler);
                await settled.Task;
                cancellationToken.ThrowIfCancellationRequested();
                await shared;
            }
        }
    }
}
