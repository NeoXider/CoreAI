using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Disposal guards and resolve-time generation leases of the real LLM client registry.
    /// </summary>
    [TestFixture]
    public sealed class LlmClientRegistryLeaseEditModeTests
    {
        private sealed class CapturingClient : ILlmClient
        {
            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "ok" });
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
                LlmCompletionRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new LlmStreamChunk { Text = "ok" };
                await Task.Yield();
                yield return new LlmStreamChunk { IsDone = true, Text = string.Empty };
            }
        }

        private sealed class PerEndpointFactory : ILlmEndpointClientFactory
        {
            private readonly ILlmClient _client;

            public PerEndpointFactory(ILlmClient client)
            {
                _client = client;
            }

            public Task<LlmEndpointClientActivation> ActivateAsync(
                LlmEndpointDescriptor descriptor,
                string sessionApiKey,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(result: new LlmEndpointClientActivation
                {
                    Client = _client,
                    Mode = LlmExecutionMode.ClientOwnedApi
                });
            }
        }

        private sealed class MemoryStore : ILlmEndpointRegistryStore
        {
            public LlmEndpointRegistryState Load()
            {
                return new LlmEndpointRegistryState();
            }

            public void Save(LlmEndpointRegistryState state)
            {
            }
        }

        private CoreAISettingsAsset _settings;
        private SynchronizationContext _previousSynchronizationContext;

        /// <summary>
        /// WHY: <see cref="AddOrUpdateEndpointAsync_AfterDispose_ThrowsObjectDisposedException"/> below is
        /// a synchronous [Test] that blocks on Assert.ThrowsAsync; detaching the context sends the awaited
        /// delegate's continuation to the thread pool instead of back onto this same blocked thread, which
        /// would deadlock.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            _previousSynchronizationContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(obj: _settings);
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousSynchronizationContext);
        }

        [Test]
        public async Task ResolveClientForRole_TakesNoLease_AndCompletionReturnsToZero()
        {
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-a"));
                registry.AssignRoleProfile(rolePattern: "role-a", profileId: "endpoint-a");

                ILlmClient client = registry.ResolveClientForRole(roleId: "role-a");
                Assert.AreEqual(expected: 0, actual: InFlightRequests(registry: registry),
                    message: "Resolving alone must not take a lease: callers that only read the tool contract " +
                             "or the context window never execute or dispose the handle, so the count would leak.");

                LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
                {
                    AgentRoleId = "role-a",
                    UserPayload = "hi"
                });
                Assert.IsTrue(condition: result.Ok);
                Assert.AreEqual(expected: 0, actual: InFlightRequests(registry: registry),
                    message: "The lease must be released when the request finishes.");
            }
            finally
            {
                registry.Dispose();
            }
        }

        [Test]
        public async Task ResolvedEndpoint_CannotEnterARequestAfterTheRegistryIsDisposed()
        {
            using LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-a"));
            registry.AssignRoleProfile(rolePattern: "role-a", profileId: "endpoint-a");
            ILlmClient client = registry.ResolveClientForRole(roleId: "role-a");
            Assert.AreEqual(expected: 0, actual: InFlightRequests(registry: registry));

            registry.Dispose();

            LlmClientException failure = Assert.ThrowsAsync<LlmClientException>(async () =>
                await client.CompleteAsync(request: new LlmCompletionRequest { AgentRoleId = "role-a" }));
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: failure.ErrorCode);
        }

        [Test]
        public async Task RepeatedResolveWithoutExecuting_DoesNotLeakTheInFlightCount()
        {
            // WHY: RoutingLlmClient resolves a route on every SupportsNativeToolCallingForRole and
            // ResolveContextWindowTokensForRole call and neither executes nor disposes the handle. A
            // lease taken at resolve time therefore never comes back, and the endpoint drain — which
            // waits for InFlightRequests to reach zero — hangs forever.
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-a"));
                registry.AssignRoleProfile(rolePattern: "role-a", profileId: "endpoint-a");

                for (int i = 0; i < 25; i++) registry.ResolveClientForRole(roleId: "role-a");

                Assert.AreEqual(expected: 0, actual: InFlightRequests(registry: registry),
                    message: "25 resolves without a request must leave the in-flight count at zero");
            }
            finally
            {
                registry.Dispose();
            }
        }

        [Test]
        public async Task ResolveClientForRole_TakesNoLease_AndStreamReturnsToZero()
        {
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-a"));
                registry.AssignRoleProfile(rolePattern: "role-a", profileId: "endpoint-a");

                ILlmClient client = registry.ResolveClientForRole(roleId: "role-a");
                Assert.AreEqual(expected: 0, actual: InFlightRequests(registry: registry),
                    message: "Resolving alone must not take a lease.");

                await foreach (LlmStreamChunk _ in client.CompleteStreamingAsync(request: new LlmCompletionRequest
                               {
                                   AgentRoleId = "role-a",
                                   UserPayload = "hi"
                               }))
                {
                }

                Assert.AreEqual(expected: 0, actual: InFlightRequests(registry: registry));
            }
            finally
            {
                registry.Dispose();
            }
        }

        [Test]
        public async Task ResolveClientForRole_AfterDispose_ThrowsObjectDisposedException()
        {
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-a"));
            registry.AssignRoleProfile(rolePattern: "role-a", profileId: "endpoint-a");
            registry.Dispose();

            Assert.Throws<ObjectDisposedException>(() => registry.ResolveClientForRole(roleId: "role-a"));
        }

        [Test]
        public void ResolveRouteForRole_AfterDispose_ThrowsObjectDisposedException()
        {
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            registry.Dispose();

            Assert.Throws<ObjectDisposedException>(() =>
                registry.ResolveRouteForRole(roleId: "role-a", explicitProfileId: ""));
        }

        [Test]
        public void GetEndpoints_AfterDispose_ThrowsObjectDisposedException()
        {
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            registry.Dispose();

            Assert.Throws<ObjectDisposedException>(() => registry.GetEndpoints());
        }

        [Test]
        public void AssignRoleProfile_AfterDispose_ThrowsObjectDisposedException()
        {
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            registry.Dispose();

            Assert.Throws<ObjectDisposedException>(() =>
                registry.AssignRoleProfile(rolePattern: "role-a", profileId: "endpoint-a"));
        }

        [Test]
        public void ReportRouteFailure_AfterDispose_ThrowsObjectDisposedException()
        {
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            registry.Dispose();

            Assert.Throws<ObjectDisposedException>(() =>
                registry.ReportRouteFailure(profileId: "endpoint-a", generation: 1,
                    errorCode: LlmErrorCode.BackendUnavailable, error: "down"));
        }

        [Test]
        public void AddOrUpdateEndpointAsync_AfterDispose_ThrowsObjectDisposedException()
        {
            LlmClientRegistry registry = CreateRegistry(client: new CapturingClient());
            registry.Dispose();

            Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor(id: "endpoint-a")));
        }

        private LlmClientRegistry CreateRegistry(ILlmClient client)
        {
            return new LlmClientRegistry(
                logger: GameLoggerUnscopedFallback.Instance,
                settings: _settings,
                memoryStore: null,
                persistenceStore: new MemoryStore(),
                endpointClientFactory: new PerEndpointFactory(client: client));
        }

        private static int InFlightRequests(LlmClientRegistry registry)
        {
            IReadOnlyList<LlmEndpointSnapshot> endpoints = registry.GetEndpoints();
            Assert.AreEqual(expected: 1, actual: endpoints.Count);
            return endpoints[index: 0].InFlightRequests;
        }

        private static LlmEndpointDescriptor Descriptor(string id)
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = id,
                DisplayName = id,
                Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = "https://example.test/v1",
                Model = "test",
                Active = true,
                ContextWindowTokens = 8192
            };
        }
    }
}
