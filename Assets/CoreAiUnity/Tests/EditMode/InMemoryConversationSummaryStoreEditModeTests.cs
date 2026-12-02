using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class InMemoryConversationSummaryStoreEditModeTests
    {
        private static async Task<Exception> CaptureAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(continueOnCapturedContext: false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private sealed class FixedScopeProvider : IAgentMemoryScopeProvider
        {
            public bool ResolveCalled;

            public AgentMemoryScope GetScope(string roleId)
            {
                ResolveCalled = true;
                return new AgentMemoryScope(tenantId: "tenant", userId: "user", sessionId: "session", topicId: "");
            }
        }

        private sealed class SyncOnlyStore : IConversationSummaryStore
        {
            public int SaveCalls;
            public string LastRole;

            public string LoadSummary(string roleId)
            {
                return "sync:" + roleId;
            }

            public void SaveSummary(string roleId, string summary)
            {
                SaveCalls++;
                LastRole = roleId;
            }

            public void ClearSummary(string roleId)
            {
            }
        }

        private sealed class AsyncCapableStore : IConversationSummaryStore, IAsyncConversationSummaryStore
        {
            public int SyncCalls;
            public string LastAsyncRole;

            public string LoadSummary(string roleId)
            {
                SyncCalls++;
                throw new NotImplementedException(message: "Async path must not use the synchronous fallback.");
            }

            public void SaveSummary(string roleId, string summary)
            {
                SyncCalls++;
                throw new NotImplementedException(message: "Async path must not use the synchronous fallback.");
            }

            public void ClearSummary(string roleId)
            {
                SyncCalls++;
                throw new NotImplementedException(message: "Async path must not use the synchronous fallback.");
            }

            public Task<string> LoadSummaryAsync(string roleId, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LastAsyncRole = roleId;
                return Task.FromResult(result: "async:" + roleId);
            }

            public Task SaveSummaryAsync(string roleId, string summary, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LastAsyncRole = roleId;
                return Task.CompletedTask;
            }

            public Task ClearSummaryAsync(string roleId, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LastAsyncRole = roleId;
                return Task.CompletedTask;
            }
        }

        [Test]
        public void RoundTrip_PerRoleIsolation()
        {
            InMemoryConversationSummaryStore store = new();
            Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "a"));
            store.SaveSummary(roleId: "a", summary: "summary-a");
            store.SaveSummary(roleId: "b", summary: "summary-b");

            Assert.AreEqual(expected: "summary-a", actual: store.LoadSummary(roleId: "a"));
            Assert.AreEqual(expected: "summary-b", actual: store.LoadSummary(roleId: "b"));
        }

        [Test]
        public void ClearSummary_RemovesKey()
        {
            InMemoryConversationSummaryStore store = new();
            store.SaveSummary(roleId: "r", summary: "x");
            store.ClearSummary(roleId: "r");
            Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: "r"));
        }

        [Test]
        public void SaveSummary_Whitespace_TrimsRoleId()
        {
            InMemoryConversationSummaryStore store = new();
            store.SaveSummary(roleId: "  role  ", summary: "v");
            Assert.AreEqual(expected: "v", actual: store.LoadSummary(roleId: "role"));
        }

        [Test]
        public async Task AsyncContract_RoundTripsDirectly()
        {
            IAsyncConversationSummaryStore store = new InMemoryConversationSummaryStore();
            Assert.AreEqual(expected: "", actual: await store.LoadSummaryAsync(roleId: "a"));
            await store.SaveSummaryAsync(roleId: "a", summary: "v");
            Assert.AreEqual(expected: "v", actual: await store.LoadSummaryAsync(roleId: "a"));
            await store.ClearSummaryAsync(roleId: "a");
            Assert.AreEqual(expected: "", actual: await store.LoadSummaryAsync(roleId: "a"));
        }

        [Test]
        public async Task NullStore_AsyncIsNoOpAndHonoursCancellation()
        {
            IAsyncConversationSummaryStore store = new NullConversationSummaryStore();
            await store.SaveSummaryAsync(roleId: "a", summary: "v");
            Assert.AreEqual(expected: "", actual: await store.LoadSummaryAsync(roleId: "a"));
            await store.ClearSummaryAsync(roleId: "a");

            using (CancellationTokenSource cts = new())
            {
                cts.Cancel();
                Exception failure = await CaptureAsync(() =>
                    store.SaveSummaryAsync(roleId: "a", summary: "v", cancellationToken: cts.Token));
                Assert.That(actual: failure, expression: Is.InstanceOf<OperationCanceledException>());
            }
        }

        [Test]
        public async Task Adapter_ForwardsAsyncCapableWithoutBlockingFallback()
        {
            AsyncCapableStore inner = new();
            BlockingSyncSummaryStoreAsyncAdapter adapter = new(inner: inner);
            await adapter.SaveSummaryAsync(roleId: "role", summary: "v");
            Assert.AreEqual(expected: 0, actual: inner.SyncCalls);
            Assert.That(actual: inner.LastAsyncRole, expression: Does.StartWith(expected: "role"));
        }

        [Test]
        public async Task Adapter_ExplicitSyncFallbackIsDocumentedOptIn()
        {
            SyncOnlyStore inner = new();
            BlockingSyncSummaryStoreAsyncAdapter adapter = new(inner: inner);
            await adapter.SaveSummaryAsync(roleId: "role", summary: "v");
            Assert.AreEqual(expected: 1, actual: inner.SaveCalls);
            Assert.AreEqual(expected: "role", actual: inner.LastRole);
            Assert.AreEqual(expected: "sync:role", actual: await adapter.LoadSummaryAsync(roleId: "role"));
        }

        [Test]
        public async Task ScopedAsync_ResolvesScopeBeforeAwaitsAndSkipsSyncFallback()
        {
            FixedScopeProvider provider = new();
            AsyncCapableStore inner = new();
            ScopedConversationSummaryStoreDecorator decorator = new(inner: inner, scopeProvider: provider);

            Task save = decorator.SaveSummaryAsync(roleId: "role", summary: "v");
            Assert.IsTrue(condition: provider.ResolveCalled,
                message: "Scope must resolve synchronously before any await.");
            await save;

            Assert.AreEqual(expected: 0, actual: inner.SyncCalls,
                message: "Async-capable inner must not hit the sync fallback.");
            Assert.That(actual: inner.LastAsyncRole, expression: Does.StartWith(expected: "scope-v1-"));

            string loaded = await decorator.LoadSummaryAsync(roleId: "role");
            Assert.That(actual: loaded, expression: Does.StartWith(expected: "async:scope-v1-"));
        }

        [Test]
        public async Task ScopedAsync_SyncOnlyBackendRejectedUnlessExplicitOptIn()
        {
            FixedScopeProvider provider = new();
            SyncOnlyStore inner = new();
            ScopedConversationSummaryStoreDecorator strict = new(inner: inner, scopeProvider: provider);

            Exception failure = await CaptureAsync(() => strict.SaveSummaryAsync(roleId: "role", summary: "v"));
            Assert.That(actual: failure, expression: Is.InstanceOf<NotSupportedException>());
            Assert.AreEqual(expected: 0, actual: inner.SaveCalls);

            ScopedConversationSummaryStoreDecorator explicitFallback =
                new(inner: inner, scopeProvider: provider, allowBlockingSyncFallback: true);
            await explicitFallback.SaveSummaryAsync(roleId: "role", summary: "v");
            Assert.AreEqual(expected: 1, actual: inner.SaveCalls);
            Assert.That(actual: inner.LastRole, expression: Does.StartWith(expected: "scope-v1-"));
        }

        [Test]
        public async Task ScopedAsync_CancelledBeforeCall_DoesNotTouchInner()
        {
            FixedScopeProvider provider = new();
            SyncOnlyStore inner = new();
            ScopedConversationSummaryStoreDecorator decorator = new(inner: inner, scopeProvider: provider,
                allowBlockingSyncFallback: true);

            using (CancellationTokenSource cts = new())
            {
                cts.Cancel();
                Exception failure = await CaptureAsync(() =>
                    decorator.SaveSummaryAsync(roleId: "role", summary: "v", cancellationToken: cts.Token));
                Assert.That(actual: failure, expression: Is.InstanceOf<OperationCanceledException>());
            }

            Assert.AreEqual(expected: 0, actual: inner.SaveCalls);
        }
    }
}
