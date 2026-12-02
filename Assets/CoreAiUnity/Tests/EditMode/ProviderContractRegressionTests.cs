using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using NUnit.Framework;
#if UNITY_5_3_OR_NEWER
using CoreAI.Infrastructure.Logging;
using CoreAI.Messaging;
using MessagePipe;
#endif

namespace CoreAI.Tests.EditMode
{
#if !UNITY_5_3_OR_NEWER
    // WHY: Portable NUnit supports this attribute; Unity's stripped NUnit runs EditMode tests sequentially.
    [NonParallelizable]
#endif
    public sealed class ProviderContractRegressionTests
    {
        private SynchronizationContext _previousContext;
#if UNITY_5_3_OR_NEWER
        private readonly List<UnityEngine.Object> _ownedUnityObjects = new();
#endif

        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
#if UNITY_5_3_OR_NEWER
            try
            {
                foreach (UnityEngine.Object owned in _ownedUnityObjects)
                    UnityEngine.Object.DestroyImmediate(obj: owned);
            }
            finally
            {
                _ownedUnityObjects.Clear();
            }
#endif
#if COREAI_LLM && UNITY_5_3_OR_NEWER
            ServerManagedAuthorization.ClearProvider();
#endif
        }

        [Test]
        public async Task LLM002_DefaultAdapter_PreservesFailureReceiptsAndMetadata()
        {
            LlmCompletionResult failure = Failure(code: LlmErrorCode.BackendUnavailable, executed: true);
            failure.Content = "partial";
            failure.ReasoningContent = "hidden";
            failure.Model = "served-model";
            failure.PromptTokens = 11;
            failure.LastRoundtripPromptTokens = 7;
            failure.CompletionTokens = 5;
            failure.TotalTokens = 16;
            failure.ReasoningTokens = 3;
            failure.CacheReadTokens = 4;
            failure.CacheWriteTokens = 2;
            ILlmClient client = new CompletionOnlyClient(result: failure);
            List<LlmStreamChunk> chunks = await Drain(client: client);
            Assert.AreEqual(expected: 1, actual: chunks.Count);
            LlmStreamChunk terminal = chunks[index: 0];
            Assert.IsTrue(condition: terminal.IsDone);
            Assert.AreEqual(expected: failure.ErrorCode, actual: terminal.ErrorCode);
            Assert.AreEqual(expected: failure.HttpStatus, actual: terminal.HttpStatus);
            Assert.AreEqual(expected: failure.RetryAfterSeconds, actual: terminal.RetryAfterSeconds);
            Assert.AreEqual(expected: "partial", actual: terminal.Text);
            Assert.AreEqual(expected: "hidden", actual: terminal.ReasoningText);
            Assert.AreEqual(expected: "served-model", actual: terminal.Model);
            Assert.AreSame(expected: failure.ExecutedToolCalls, actual: terminal.ExecutedToolCalls);
            Assert.AreEqual(expected: 11, actual: terminal.PromptTokens);
            Assert.AreEqual(expected: 7, actual: terminal.LastRoundtripPromptTokens);
            Assert.AreEqual(expected: 5, actual: terminal.CompletionTokens);
            Assert.AreEqual(expected: 16, actual: terminal.TotalTokens);
            Assert.AreEqual(expected: 3, actual: terminal.ReasoningTokens);
            Assert.AreEqual(expected: 4, actual: terminal.CacheReadTokens);
            Assert.AreEqual(expected: 2, actual: terminal.CacheWriteTokens);
        }

        [Test]
        public async Task LLM002_DefaultAdapter_FlagOnlyFailure_RemainsFailure()
        {
            List<LlmStreamChunk> chunks =
                await Drain(client: new CompletionOnlyClient(result: new LlmCompletionResult { Ok = false }));
            Assert.AreEqual(expected: LlmErrorCode.ProviderError, actual: chunks.Single().ErrorCode);
        }

#if COREAI_LLM
        [Test]
        public async Task LLM002_DefaultAdapter_ExecutedFailureCannotReplayThroughRetry()
        {
            CompletionOnlyClient primary = new(result: Failure(code: LlmErrorCode.BackendUnavailable, executed: true));
            RetryingStreamingLlmClientDecorator client = new(inner: primary, maxRetryAttempts: 2);
            List<LlmStreamChunk> chunks = await Drain(client: client);
            Assert.AreEqual(expected: 1, actual: primary.Calls);
            Assert.AreEqual(expected: 0, actual: client.RetryCount);
            Assert.AreEqual(expected: 1, actual: chunks.Single().ExecutedToolCalls.Count);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: chunks.Single().ErrorCode);
            Assert.AreEqual(expected: 503, actual: chunks.Single().HttpStatus);
        }
#endif

        [TestCase(arg: LlmErrorCode.AuthExpired)]
        [TestCase(arg: LlmErrorCode.BackendUnavailable)]
        [TestCase(arg: LlmErrorCode.PaymentRequired)]
        public async Task LLM003_Logging_CodeOnlyErrorIsFailure(LlmErrorCode code)
        {
            CapturingLog log = new();
            ILlmClient client = new LoggingLlmClientDecorator(inner: new ChunkClient(
                new LlmStreamChunk { ErrorCode = code, IsDone = true },
                new LlmStreamChunk { TotalTokens = 9 }), logger: log);
            await Drain(client: client);
            Assert.AreEqual(expected: 1, actual: log.Warnings.Count(line => line.Contains(value: "LLM x (stream)")));
            Assert.IsFalse(condition: log.Information.Any(line => line.Contains(value: "LLM < (stream)")));
            StringAssert.Contains(expected: code.ToString(),
                actual: log.Warnings.Single(line => line.Contains(value: "LLM x (stream)")));
        }

#if UNITY_5_3_OR_NEWER
        private CoreAISettingsAsset CreateSettings()
        {
            CoreAISettingsAsset settings = UnityEngine.ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            _ownedUnityObjects.Add(item: settings);
            return settings;
        }

        [TestCase(arg1: LlmErrorCode.PaymentRequired, arg2: false)]
        [TestCase(arg1: LlmErrorCode.AuthExpired, arg2: false)]
        [TestCase(arg1: LlmErrorCode.InvalidRequest, arg2: false)]
        [TestCase(arg1: LlmErrorCode.Cancelled, arg2: false)]
        [TestCase(arg1: LlmErrorCode.BackendUnavailable, arg2: true)]
        public async Task LLM003_CodeOnlyDefaultAdapter_UsesFailureClassification(LlmErrorCode code,
            bool shouldFallback)
        {
            CompletionOnlyClient primary = new(result: Failure(code: code, executed: false));
            CompletionOnlyClient secondary = new(result: new LlmCompletionResult { Ok = true, Content = "secondary" });
            FallbackLlmClientDecorator fallback = new(primary: primary, secondary: secondary);
            List<LlmStreamChunk> chunks = await Drain(client: fallback);
            Assert.AreEqual(expected: 1, actual: primary.Calls);
            Assert.AreEqual(expected: shouldFallback ? 1 : 0, actual: secondary.Calls);
            Assert.AreEqual(expected: shouldFallback ? LlmErrorCode.None : code, actual: chunks.Single().ErrorCode);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LLM002_DefaultAdapter_ExecutedFailureCannotReplayThroughFallback(bool withRetry)
        {
            CompletionOnlyClient primary = new(result: Failure(code: LlmErrorCode.BackendUnavailable, executed: true));
            CompletionOnlyClient secondary = new(result: new LlmCompletionResult { Ok = true, Content = "secondary" });
            ILlmClient client = new FallbackLlmClientDecorator(primary: primary, secondary: secondary);
#if COREAI_LLM
            if (withRetry) client = new RetryingStreamingLlmClientDecorator(inner: client, maxRetryAttempts: 2);
#endif
            List<LlmStreamChunk> chunks = await Drain(client: client);
            Assert.AreEqual(expected: 1, actual: primary.Calls);
            Assert.AreEqual(expected: 0, actual: secondary.Calls);
            Assert.AreEqual(expected: 1, actual: chunks.Single().ExecutedToolCalls.Count);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: chunks.Single().ErrorCode);
        }

#if COREAI_LLM
        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LLM001_AuthRefresh_PreservesExecutedFailureWithoutReplay(bool streaming)
        {
            CountingRefresher refresher = new();
            ServerManagedAuthorization.SetRefresher(refresher: refresher);
            LlmCompletionResult failure = Failure(code: LlmErrorCode.AuthExpired, executed: true);
            failure.HttpStatus = 401;
            CompletionOnlyClient primary = new(result: failure);
            ILlmClient client = new RefreshOnUnauthorizedDecorator(inner: primary);
            if (streaming)
            {
                LlmStreamChunk terminal = (await Drain(client: client)).Single();
                Assert.AreEqual(expected: 1, actual: terminal.ExecutedToolCalls.Count);
                Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: terminal.ErrorCode);
                Assert.AreEqual(expected: 401, actual: terminal.HttpStatus);
                Assert.AreEqual(expected: 17, actual: terminal.RetryAfterSeconds);
            }
            else
            {
                Assert.AreSame(expected: failure, actual: await client.CompleteAsync(request: Request()));
            }

            Assert.AreEqual(expected: 1, actual: primary.Calls);
            Assert.AreEqual(expected: 1, actual: refresher.Calls,
                message: "Credentials may refresh for a future turn without replaying this one.");
        }

        [Test]
        public async Task LLM001_AuthRefresh_PriorReceiptOnlyChunkCommitsBeforeThrownFailure()
        {
            CountingRefresher refresher = new();
            ServerManagedAuthorization.SetRefresher(refresher: refresher);
            ReceiptThenAuthThrowClient inner = new();
            List<LlmStreamChunk> chunks = await Drain(client: new RefreshOnUnauthorizedDecorator(inner: inner));
            Assert.AreEqual(expected: 1, actual: inner.Calls);
            Assert.AreEqual(expected: 1, actual: chunks[index: 0].ExecutedToolCalls.Count);
            Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: chunks.Last().ErrorCode);
            Assert.AreEqual(expected: 403, actual: chunks.Last().HttpStatus);
            Assert.AreEqual(expected: 17, actual: chunks.Last().RetryAfterSeconds);
        }
#endif

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LLM007_CodeOnlyRoutingFailure_IsStickyForHealthAndEvents(bool abandon)
        {
            CapturingRegistry registry = new(client: new ChunkClient(null,
                new LlmStreamChunk { ErrorCode = LlmErrorCode.BackendUnavailable, IsDone = true, TotalTokens = 9 },
                new LlmStreamChunk { TotalTokens = 9 }));
            CapturingPublisher<LlmRequestCompleted> completed = new();
            CapturingPublisher<LlmUsageReported> usage = new();
            RoutingLlmClient client = new(registry: registry,
                requestCompletedPublisher: completed, usageReportedPublisher: usage);
            if (abandon)
            {
                IAsyncEnumerator<LlmStreamChunk> stream =
                    client.CompleteStreamingAsync(request: Request()).GetAsyncEnumerator();
                try
                {
                    Assert.IsTrue(condition: await stream.MoveNextAsync());
                    Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: stream.Current.ErrorCode);
                    Assert.AreEqual(expected: 0, actual: completed.Messages.Count,
                        message: "A yielded failure does not finish an iterator until its consumer closes it.");
                }
                finally
                {
                    await stream.DisposeAsync();
                    await stream.DisposeAsync();
                }
            }
            else
            {
                await Drain(client: client);
            }

            Assert.AreEqual(expected: 1, actual: completed.Messages.Count);
            Assert.IsFalse(condition: completed.Messages.Single().Success);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: completed.Messages.Single().ErrorCode);
            Assert.AreEqual(expected: 1, actual: usage.Messages.Count);
            Assert.IsFalse(condition: usage.Messages.Single().Success);
            Assert.AreEqual(expected: 9, actual: usage.Messages.Single().TotalTokens);
            CollectionAssert.AreEqual(expected: new[] { LlmErrorCode.BackendUnavailable },
                actual: registry.HealthReports);
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task LLM007_CodeOnlyRoutingFailure_WithoutMeasuredUsageDoesNotInventTokens(bool abandon)
        {
            CapturingRegistry registry = new(client: new ChunkClient(
                new LlmStreamChunk { ErrorCode = LlmErrorCode.BackendUnavailable, IsDone = true }));
            CapturingPublisher<LlmRequestCompleted> completed = new();
            CapturingPublisher<LlmUsageReported> usage = new();
            RoutingLlmClient client = new(registry: registry,
                requestCompletedPublisher: completed, usageReportedPublisher: usage);
            if (abandon)
            {
                IAsyncEnumerator<LlmStreamChunk> stream =
                    client.CompleteStreamingAsync(request: Request()).GetAsyncEnumerator();
                try
                {
                    Assert.IsTrue(condition: await stream.MoveNextAsync());
                    Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: stream.Current.ErrorCode);
                }
                finally
                {
                    await stream.DisposeAsync();
                    await stream.DisposeAsync();
                }
            }
            else
            {
                await Drain(client: client);
            }

            Assert.AreEqual(expected: 1, actual: completed.Messages.Count);
            Assert.IsFalse(condition: completed.Messages.Single().Success);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: completed.Messages.Single().ErrorCode);
            Assert.IsEmpty(collection: usage.Messages,
                message: "A failed request without measured usage must not invent token charges.");
            CollectionAssert.AreEqual(expected: new[] { LlmErrorCode.BackendUnavailable },
                actual: registry.HealthReports);
        }

        [Test]
        public void LLM004_Backlog_BoundsBytesChunksAndRetainsPartialChunkUntilAcknowledged()
        {
            FetchSseBacklog backlog = new(maxBytes: 4, maxChunks: 2);
            Assert.IsTrue(condition: backlog.TryEnqueue(chunk: "é"));
            Assert.IsTrue(condition: backlog.TryEnqueue(chunk: "ab"));
            Assert.IsFalse(condition: backlog.TryEnqueue(chunk: "x"));
            Assert.AreEqual(expected: 4, actual: backlog.BufferedBytes);
            byte[] buffer = new byte[8];
            Assert.AreEqual(expected: 1,
                actual: backlog.Read(buffer: buffer, offset: 0, count: 1, acknowledgedBytes: out int partialAck));
            Assert.AreEqual(expected: 0, actual: partialAck);
            Assert.AreEqual(expected: 4, actual: backlog.BufferedBytes);
            Assert.IsFalse(condition: backlog.TryEnqueue(chunk: "x"));
            Assert.AreEqual(expected: 1,
                actual: backlog.Read(buffer: buffer, offset: 1, count: 1, acknowledgedBytes: out int fullAck));
            Assert.AreEqual(expected: 2, actual: fullAck);
            Assert.AreEqual(expected: 2, actual: backlog.BufferedBytes);
            Assert.IsTrue(condition: backlog.TryEnqueue(chunk: "x"));
            Assert.IsFalse(condition: backlog.TryEnqueue(chunk: "y"),
                message: "The fragment limit applies even below the byte limit.");
            backlog.Clear();
            Assert.AreEqual(expected: 0, actual: backlog.BufferedBytes);
            Assert.AreEqual(expected: 0, actual: backlog.BufferedChunks);
            Assert.AreEqual(expected: 0,
                actual: backlog.Read(buffer: buffer, offset: 0, count: buffer.Length,
                    acknowledgedBytes: out int clearedAck));
            Assert.AreEqual(expected: 0, actual: clearedAck);
            LlmClientException failure =
                (LlmClientException)FetchSseTransportProtocol.CreateTransportException(message: "BacklogOverflow");
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: failure.ErrorCode);
        }

        [TestCase(arg1: false, arg2: false)]
        [TestCase(arg1: true, arg2: true)]
        [TestCase(arg1: false, arg2: true)]
        [TestCase(arg1: true, arg2: false)]
        public async Task LLM005_ReusedRegistryHandle_ReleasesEveryConcurrentInvocation(bool firstStream,
            bool secondStream)
        {
            CoreAISettingsAsset settingsObject = CreateSettings();
            GateClient inner = new();
            LlmClientRegistry registry = CreateRegistry(settings: (CoreAISettingsAsset)settingsObject, client: inner);
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor());
                registry.AssignRoleProfile(rolePattern: "role", profileId: "endpoint");
                ILlmClient handle = registry.ResolveClientForRole(roleId: "role");
                ((IDisposable)handle).Dispose();
                Assert.AreEqual(expected: 0, actual: InFlight(registry: registry));
                Task first = firstStream
                    ? ConsumeGateStream(handle: handle, gate: "a")
                    : handle.CompleteAsync(request: Request(payload: "a"));
                Task second = secondStream
                    ? ConsumeGateStream(handle: handle, gate: "b")
                    : handle.CompleteAsync(request: Request(payload: "b"));
                Assert.AreEqual(expected: 2, actual: InFlight(registry: registry));
                ((IDisposable)handle).Dispose();
                Assert.AreEqual(expected: 2, actual: InFlight(registry: registry),
                    message: "Disposing a reusable handle cannot release active operations.");
                inner.First.TrySetResult(result: true);
                await first;
                Assert.AreEqual(expected: 1, actual: InFlight(registry: registry));
                inner.Second.TrySetResult(result: true);
                await second;
                Assert.AreEqual(expected: 0, actual: InFlight(registry: registry));
                ((IDisposable)handle).Dispose();
                Assert.AreEqual(expected: 0, actual: InFlight(registry: registry));
            }
            finally
            {
                inner.First.TrySetResult(result: true);
                inner.Second.TrySetResult(result: true);
                registry.Dispose();
            }
        }

        [Test]
        public async Task LLM005_RegistryLease_EarlyStreamDisposalAndCancellationReleaseOnce()
        {
            CoreAISettingsAsset settings = CreateSettings();
            GateClient inner = new();
            LlmClientRegistry registry = CreateRegistry(settings: settings, client: inner);
            using CancellationTokenSource cancellation = new();
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor());
                registry.AssignRoleProfile(rolePattern: "role", profileId: "endpoint");
                ILlmClient handle = registry.ResolveClientForRole(roleId: "role");
                IAsyncEnumerator<LlmStreamChunk> stream =
                    handle.CompleteStreamingAsync(request: Request(payload: "a")).GetAsyncEnumerator();
                Assert.IsTrue(condition: await stream.MoveNextAsync());
                Task<LlmCompletionResult> completion = handle.CompleteAsync(request: Request(payload: "b"),
                    cancellationToken: cancellation.Token);
                Assert.AreEqual(expected: 2, actual: InFlight(registry: registry));
                await stream.DisposeAsync();
                await stream.DisposeAsync();
                Assert.AreEqual(expected: 1, actual: InFlight(registry: registry));
                cancellation.Cancel();
                Assert.ThrowsAsync<TaskCanceledException>(async () => await completion);
                Assert.AreEqual(expected: 0, actual: InFlight(registry: registry));
            }
            finally
            {
                inner.First.TrySetResult(result: true);
                inner.Second.TrySetResult(result: true);
                registry.Dispose();
            }
        }

        [TestCase(arg1: "deactivate", arg2: false)]
        [TestCase(arg1: "deactivate", arg2: true)]
        [TestCase(arg1: "remove", arg2: false)]
        [TestCase(arg1: "remove", arg2: true)]
        [TestCase(arg1: "replace", arg2: false)]
        [TestCase(arg1: "replace", arg2: true)]
        [TestCase(arg1: "dispose", arg2: false)]
        [TestCase(arg1: "dispose", arg2: true)]
        public async Task RegistryRetirement_RefusesResolvedButUnadmittedHandles(string retirement, bool streaming)
        {
            CoreAISettingsAsset settings = CreateSettings();
            RetirementClient inner = new();
            int releases = 0;
            LlmClientRegistry registry = CreateRegistry(settings: settings, client: inner, () =>
            {
                releases++;
                return Task.CompletedTask;
            });
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor());
                registry.AssignRoleProfile(rolePattern: "role", profileId: "endpoint");
                ILlmClient handle = registry.ResolveClientForRole(roleId: "role");
                IAsyncEnumerable<LlmStreamChunk> stream = handle.CompleteStreamingAsync(request: Request());
                handle.ResolveRequestSettings(request: Request());
                handle.SupportsNativeToolCallingForRole(agentRoleId: "role");
                Assert.AreEqual(expected: 0, actual: InFlight(registry: registry),
                    message: "Metadata handles and unenumerated streams take no lease.");
                if (retirement == "deactivate")
                {
                    await registry.SetEndpointActiveAsync(endpointId: "endpoint", active: false);
                }
                else if (retirement == "remove")
                {
                    await registry.RemoveEndpointAsync(endpointId: "endpoint");
                }
                else if (retirement == "replace")
                {
                    LlmEndpointDescriptor replacement = Descriptor();
                    replacement.Model = "replacement";
                    await registry.AddOrUpdateEndpointAsync(descriptor: replacement);
                }
                else
                {
                    registry.Dispose();
                }

                Assert.AreEqual(expected: 1, actual: releases,
                    message: "An unused handle must not hold the old owned host alive.");

                Exception failure = null;
                try
                {
                    if (streaming)
                        await foreach (LlmStreamChunk chunk in stream)
                        {
                        }
                    else await handle.CompleteAsync(request: Request());
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                Assert.IsInstanceOf<LlmClientException>(actual: failure,
                    message: "A retired generation must refuse before invoking its old client.");
                Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                    actual: ((LlmClientException)failure).ErrorCode);
                Assert.AreEqual(expected: 0, actual: inner.Calls,
                    message: "No request may enter a host after its release callback ran.");
            }
            finally
            {
                registry.Dispose();
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RegistryRetirement_ReactivationCannotReadmitAnOldGeneration(bool streaming)
        {
            CoreAISettingsAsset settings = CreateSettings();
            RetirementClient inner = new();
            LlmClientRegistry registry = CreateRegistry(settings: settings, client: inner);
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor());
                registry.AssignRoleProfile(rolePattern: "role", profileId: "endpoint");
                ILlmClient stale = registry.ResolveClientForRole(roleId: "role");
                await registry.SetEndpointActiveAsync(endpointId: "endpoint", active: false);
                await registry.SetEndpointActiveAsync(endpointId: "endpoint", active: true);
                Exception failure = null;
                try
                {
                    if (streaming)
                        await foreach (LlmStreamChunk chunk in stale.CompleteStreamingAsync(request: Request()))
                        {
                        }
                    else await stale.CompleteAsync(request: Request());
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                Assert.IsInstanceOf<LlmClientException>(actual: failure);
                Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                    actual: ((LlmClientException)failure).ErrorCode);
                Assert.AreEqual(expected: 0, actual: inner.Calls);
                Assert.IsTrue(
                    condition: (await registry.ResolveClientForRole(roleId: "role").CompleteAsync(request: Request()))
                    .Ok,
                    message: "Fresh handles may enter the newly activated generation.");
                Assert.AreEqual(expected: 1, actual: inner.Calls);
            }
            finally
            {
                registry.Dispose();
            }
        }

        [TestCase(arg: false)]
        [TestCase(arg: true)]
        public async Task RegistryRetirement_DrainsAnAdmittedOperationAndRefusesAnotherOnTheSameHandle(bool streaming)
        {
            CoreAISettingsAsset settings = CreateSettings();
            GateClient inner = new();
            inner.Second.TrySetResult(result: true);
            int releases = 0;
            LlmClientRegistry registry = CreateRegistry(settings: settings, client: inner, () =>
            {
                Interlocked.Increment(location: ref releases);
                return Task.CompletedTask;
            });
            Task<LlmCompletionResult> activeTask = null;
            IAsyncEnumerator<LlmStreamChunk> activeStream = null;
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor());
                registry.AssignRoleProfile(rolePattern: "role", profileId: "endpoint");
                ILlmClient handle = registry.ResolveClientForRole(roleId: "role");
                if (streaming)
                {
                    activeStream = handle.CompleteStreamingAsync(request: Request(payload: "a")).GetAsyncEnumerator();
                    Assert.IsTrue(condition: await activeStream.MoveNextAsync());
                }
                else
                {
                    activeTask = handle.CompleteAsync(request: Request(payload: "a"));
                }

                Assert.AreEqual(expected: 1, actual: InFlight(registry: registry));
                await registry.SetEndpointActiveAsync(endpointId: "endpoint", active: false);
                Assert.AreEqual(expected: 0, actual: Volatile.Read(location: ref releases),
                    message: "An admitted operation must keep its owned host alive while draining.");
                Exception failure = null;
                try
                {
                    await handle.CompleteAsync(request: Request(payload: "b"));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                Assert.IsInstanceOf<LlmClientException>(actual: failure);
                Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                    actual: ((LlmClientException)failure).ErrorCode);
                Assert.AreEqual(expected: 1, actual: InFlight(registry: registry),
                    message: "Refused admission cannot alter the active operation's lease.");
                inner.First.TrySetResult(result: true);
                if (activeTask != null)
                {
                    Assert.IsTrue(condition: (await activeTask).Ok);
                }
                else
                {
                    Assert.IsTrue(condition: await activeStream.MoveNextAsync());
                    Assert.IsTrue(condition: activeStream.Current.IsDone);
                    Assert.IsFalse(condition: await activeStream.MoveNextAsync());
                }

                Assert.AreEqual(expected: 0, actual: InFlight(registry: registry));
            }
            finally
            {
                inner.First.TrySetResult(result: true);
                if (activeTask != null) await activeTask;
                if (activeStream != null) await activeStream.DisposeAsync();
                registry.Dispose();
            }
        }

        [Test]
        public async Task RegistryRetirement_ReentrantActivationWaitsForTheOwnedHostRelease()
        {
            CoreAISettingsAsset settings = CreateSettings();
            RetirementClient inner = new();
            TaskCompletionSource<bool> releaseGate = new();
            Task<LlmEndpointSnapshot> reactivation = null;
            Task<LlmEndpointSnapshot> deactivation = null;
            LlmClientRegistry registry = null;
            bool reactivateOnRelease = true;
            EndpointFactory factory = new(client: inner, () =>
            {
                if (reactivateOnRelease)
                {
                    reactivateOnRelease = false;
                    reactivation = registry.SetEndpointActiveAsync(endpointId: "endpoint", active: true);
                    return releaseGate.Task;
                }

                return Task.CompletedTask;
            });
            registry = new LlmClientRegistry(logger: GameLoggerUnscopedFallback.Instance, settings: settings,
                memoryStore: null,
                persistenceStore: new RegistryStore(), endpointClientFactory: factory);
            try
            {
                await registry.AddOrUpdateEndpointAsync(descriptor: Descriptor());
                registry.AssignRoleProfile(rolePattern: "role", profileId: "endpoint");
                Assert.AreEqual(expected: 1, actual: factory.Activations);
                deactivation = registry.SetEndpointActiveAsync(endpointId: "endpoint", active: false);
                Assert.IsNotNull(anObject: reactivation,
                    message: "The release hook must exercise synchronous registry reentry.");
                Assert.AreEqual(expected: 1, actual: factory.Activations,
                    message: "The successor host must wait until its predecessor release has settled.");
                Assert.IsFalse(condition: reactivation.IsCompleted);
                releaseGate.TrySetResult(result: true);
                await reactivation;
                await deactivation;
                Assert.AreEqual(expected: 2, actual: factory.Activations);
                Assert.IsTrue(condition: (await registry.ResolveClientForRole(roleId: "role")
                    .CompleteAsync(request: Request())).Ok);
            }
            finally
            {
                releaseGate.TrySetResult(result: true);
                if (reactivation != null) await reactivation;
                if (deactivation != null) await deactivation;
                registry.Dispose();
            }
        }

        private sealed class RetirementClient : ILlmClient
        {
            internal int Calls;

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "done" });
            }
        }

        private static async Task ConsumeGateStream(ILlmClient handle, string gate)
        {
            await foreach (LlmStreamChunk chunk in handle.CompleteStreamingAsync(request: Request(payload: gate)))
            {
            }
        }

        private static int InFlight(LlmClientRegistry registry)
        {
            return registry.GetEndpoints().Single().InFlightRequests;
        }

        private static LlmClientRegistry CreateRegistry(CoreAISettingsAsset settings, ILlmClient client,
            Func<Task> release = null)
        {
            return new LlmClientRegistry(logger: GameLoggerUnscopedFallback.Instance, settings: settings,
                memoryStore: null,
                persistenceStore: new RegistryStore(),
                endpointClientFactory: new EndpointFactory(client: client, release: release));
        }

        private static LlmEndpointDescriptor Descriptor()
        {
            return new LlmEndpointDescriptor
            {
                EndpointId = "endpoint", DisplayName = "endpoint", Kind = LlmEndpointKind.HttpOpenAi,
                BaseUrl = "https://example.invalid/v1", Model = "test", Active = true, ContextWindowTokens = 8192
            };
        }

        private sealed class RegistryStore : ILlmEndpointRegistryStore
        {
            public LlmEndpointRegistryState Load()
            {
                return new LlmEndpointRegistryState();
            }

            public void Save(LlmEndpointRegistryState state)
            {
            }
        }

        private sealed class EndpointFactory : ILlmEndpointClientFactory
        {
            private readonly ILlmClient _client;
            private readonly Func<Task> _release;
            internal int Activations;

            public EndpointFactory(ILlmClient client, Func<Task> release = null)
            {
                _client = client;
                _release = release;
            }

            public Task<LlmEndpointClientActivation> ActivateAsync(LlmEndpointDescriptor descriptor,
                string sessionApiKey, CancellationToken cancellationToken)
            {
                Interlocked.Increment(location: ref Activations);
                return Task.FromResult(result: new LlmEndpointClientActivation
                {
                    Client = _client, Mode = LlmExecutionMode.ClientOwnedApi,
                    ReleaseOwnedHostAsync = _release
                });
            }
        }

        private sealed class GateClient : ILlmClient
        {
            internal readonly TaskCompletionSource<bool> First = new();
            internal readonly TaskCompletionSource<bool> Second = new();

            public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<bool> gate = request.UserPayload == "a" ? First : Second;
                using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => gate.TrySetCanceled(cancellationToken: cancellationToken));
                await gate.Task;
                return new LlmCompletionResult { Ok = true, Content = "done" };
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                yield return new LlmStreamChunk { Text = "partial" };
                await CompleteAsync(request: request, cancellationToken: cancellationToken);
                yield return new LlmStreamChunk { IsDone = true };
            }
        }

        private sealed class CapturingRegistry : ILlmClientRegistry
        {
            private readonly ILlmClient _client;
            internal readonly List<LlmErrorCode> HealthReports = new();

            internal CapturingRegistry(ILlmClient client)
            {
                _client = client;
            }

            public ILlmClient ResolveClientForRole(string roleId)
            {
                return _client;
            }

            public int ResolveContextWindowForRole(string roleId)
            {
                return 8192;
            }

            public LlmExecutionMode ResolveExecutionModeForRole(string roleId)
            {
                return LlmExecutionMode.ClientOwnedApi;
            }

            public string ResolveProfileIdForRole(string roleId)
            {
                return "endpoint";
            }

            public void ReportRouteFailure(string profileId, long generation, LlmErrorCode errorCode, string error)
            {
                HealthReports.Add(item: errorCode);
            }
        }

        private sealed class CapturingPublisher<T> : IPublisher<T>
        {
            internal readonly List<T> Messages = new();

            public void Publish(T message)
            {
                Messages.Add(item: message);
            }
        }

#if COREAI_LLM
        private sealed class CountingRefresher : IServerManagedAuthRefresher
        {
            internal int Calls;

            public Task<bool> RefreshAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Calls++;
                return Task.FromResult(result: true);
            }
        }

        private sealed class ReceiptThenAuthThrowClient : ILlmClient
        {
            internal int Calls;

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                Calls++;
                yield return new LlmStreamChunk
                    { ExecutedToolCalls = Failure(code: LlmErrorCode.AuthExpired, executed: true).ExecutedToolCalls };
                await Task.CompletedTask;
                throw new LlmClientException(message: "expired", errorCode: LlmErrorCode.AuthExpired, httpStatus: 403,
                    retryAfterSeconds: 17);
            }
        }
#endif
#endif

        private static LlmCompletionRequest Request(string payload = "hi")
        {
            return new LlmCompletionRequest
            {
                AgentRoleId = "role", UserPayload = payload, TraceId = "provider-regression"
            };
        }

        private static LlmCompletionResult Failure(LlmErrorCode code, bool executed)
        {
            return new LlmCompletionResult
            {
                Ok = false, ErrorCode = code, HttpStatus = 503, RetryAfterSeconds = 17,
                ExecutedToolCalls = executed
                    ? new[]
                    {
                        new LlmToolCallTrace(name: "mutate", success: false, durationMs: 1, source: "native",
                            detail: "failed after mutation")
                    }
                    : Array.Empty<LlmToolCallTrace>()
            };
        }

        private static async Task<List<LlmStreamChunk>> Drain(ILlmClient client)
        {
            List<LlmStreamChunk> chunks = new();
            await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: Request()))
                chunks.Add(item: chunk);
            return chunks;
        }

        private sealed class CompletionOnlyClient : ILlmClient
        {
            private readonly LlmCompletionResult _result;
            internal int Calls;

            internal CompletionOnlyClient(LlmCompletionResult result)
            {
                _result = result;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Calls++;
                return Task.FromResult(result: _result);
            }
        }

        private sealed class ChunkClient : ILlmClient
        {
            private readonly LlmStreamChunk[] _chunks;

            internal ChunkClient(params LlmStreamChunk[] chunks)
            {
                _chunks = chunks;
            }

            public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(LlmCompletionRequest request,
                [EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                foreach (LlmStreamChunk chunk in _chunks) yield return chunk;
                await Task.CompletedTask;
            }
        }

        private sealed class CapturingLog : ILog
        {
            internal readonly List<string> Warnings = new();
            internal readonly List<string> Information = new();

            public void Debug(string message, string tag = null)
            {
            }

            public void Info(string message, string tag = null)
            {
                Information.Add(item: message);
            }

            public void Warn(string message, string tag = null)
            {
                Warnings.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
                Warnings.Add(item: message);
            }
        }
    }
}
