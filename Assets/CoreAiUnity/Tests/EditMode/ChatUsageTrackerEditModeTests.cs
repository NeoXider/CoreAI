using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Infrastructure.Llm;
using Newtonsoft.Json;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class ChatUsageTrackerEditModeTests
    {
        private ILlmUsageTotalsStore _previousStore;
        private ICoreAiUsageTracker _previousTracker;
        private MemoryUsageStore _store;

        private sealed class MemoryUsageStore : ILlmUsageTotalsStore
        {
            public LlmUsageState State { get; set; } = new();
            public int Loads { get; private set; }
            public int Saves { get; private set; }

            public LlmUsageState Load()
            {
                Loads++;
                return State;
            }

            public void Save(LlmUsageState state)
            {
                Saves++;
                State = state;
            }
        }

        private sealed class ReplacementTracker : ICoreAiUsageTracker
        {
            public event Action Changed;

            public CoreAiUsageSnapshot GetSnapshot()
            {
                return new CoreAiUsageSnapshot(
                    lastTurn: new CoreAiUsageAmount(tokens: new LlmUsageCounters(), estimatedCost: null),
                    session: new CoreAiUsageAmount(tokens: new LlmUsageCounters { Input = 42 }, estimatedCost: null));
            }

            public void Notify()
            {
                Changed?.Invoke();
            }
        }

        // WHY detached: these tests wait on tasks synchronously; a captured context would post their continuations
        // to the thread that is waiting (the F12 deadlock shape the sync-wait guard checks for).
        [SetUp]
        public void SetUp()
        {
            _savedContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            _previousStore = CoreAiApiUsage.Store;
            _previousTracker = CoreAiApiUsage.Tracker;
            CoreAiApiUsage.Tracker = null;
            CoreAiApiUsage.Store = _store = new MemoryUsageStore();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiApiUsage.Store = _previousStore;
            CoreAiApiUsage.Tracker = _previousTracker;
            SynchronizationContext.SetSynchronizationContext(syncContext: _savedContext);
        }

        private SynchronizationContext _savedContext;

        [Test]
        public void PublishedRatesYieldToManualRatesAndCanBeReplacedAtRuntime()
        {
            LlmPriceTable original = CoreAiApiUsage.PriceTable;
            try
            {
                CoreAiApiUsage.PriceTable = null;
                CoreAiApiUsage.Record(endpoint: "cloud", model: "gpt-6.2-sol", trace: "turn", input: 1000000,
                    output: 1000000, reasoning: 500000, cacheRead: 200000, cacheWrite: 0, contextWindowTokens: null,
                    pricingHost: "api.openai.com", local: false);
                CoreAiUsageAmount amount = CoreAiApiUsage.Tracker.GetSnapshot().Session;
                Assert.AreEqual(expected: 11.62d, actual: amount.EstimatedCost.Value, delta: 0.00001d);
                StringAssert.Contains(expected: "(estimate, table of 2026-11-20)",
                    actual: CoreAiChatUsageFormatter.FormatCost(amount: amount));

                CoreAiApiUsage.SetPrices(endpoint: "cloud", input: 3, output: 4);
                Assert.AreEqual(expected: 7d, actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.EstimatedCost);
                CoreAiApiUsage.SetPrices(endpoint: "cloud", input: null, output: null);
                CoreAiApiUsage.PriceTable = new LlmPriceTable(asOf: original.AsOf, prices: Array.Empty<LlmModelPrice>());
                StringAssert.Contains(expected: "AI Settings > Statistics", actual: CoreAiChatUsageFormatter.FormatCost(
                    amount: CoreAiApiUsage.Tracker.GetSnapshot().Session));

                CoreAiApiUsage.PriceTable = null;
                Assert.AreEqual(expected: amount.EstimatedCost, actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.EstimatedCost);
            }
            finally
            {
                CoreAiApiUsage.PriceTable = original;
            }
        }

        [Test]
        public void LocalRouteShowsFreeBeforeAndAfterTheProviderReportsTokens()
        {
            using (CoreAiApiUsage.TrackRequest(contextWindowTokens: 32768, local: true))
            {
                CoreAiUsageSnapshot pending = CoreAiApiUsage.Tracker.GetSnapshot();
                Assert.AreEqual(expected: 1, actual: pending.ActiveRequests);
                StringAssert.Contains(expected: "free (local)", actual: CoreAiChatUsageFormatter.FormatMultiline(
                    snapshot: pending, options: new CoreAiChatUsageOptions()));
                StringAssert.Contains(expected: "free (local)", actual: CoreAiChatUsageFormatter.Format(
                    snapshot: pending, options: new CoreAiChatUsageOptions()));
            }

            CoreAiApiUsage.Record(endpoint: "local", model: "example", trace: "turn", input: 80, output: 50,
                reasoning: 15, cacheRead: 10, cacheWrite: 0, contextWindowTokens: 32768,
                pricingHost: "localhost", local: true);
            CoreAiUsageSnapshot done = CoreAiApiUsage.Tracker.GetSnapshot();
            Assert.AreEqual(expected: 0, actual: done.ActiveRequests);
            Assert.AreEqual(expected: "free (local)", actual: CoreAiChatUsageFormatter.FormatCost(amount: done.Session));
        }

        private sealed class OpenRouterCatalogueHttp : ILlmConnectionHttp
        {
            public int Requests { get; private set; }
            public Queue<LlmConnectionHttpResponse> Failures { get; } = new();

            public Task<LlmConnectionHttpResponse> SendAsync(LlmConnectionHttpRequest request,
                CancellationToken cancellationToken)
            {
                Requests++;
                Assert.AreEqual(expected: "https://openrouter.ai/api/v1/models", actual: request.Url);
                Assert.IsTrue(condition: string.IsNullOrEmpty(value: request.ApiKey));
                if (Failures.Count > 0) return Task.FromResult(result: Failures.Dequeue());
                return Task.FromResult(result: new LlmConnectionHttpResponse
                {
                    StatusCode = 200,
                    Body = "{\"data\":[{\"id\":\"vendor/model\",\"pricing\":{\"prompt\":\"0.000002\"," +
                           "\"completion\":0.00001,\"input_cache_read\":\"0.0000001\"}}]}"
                });
            }
        }

        [Test]
        public async Task OpenRouterCatalogueRetriesFailuresThenSharesValidPerTokenRates()
        {
            ILlmConnectionHttp previous = CoreAiBackend.ConnectionHttp;
            OpenRouterCatalogueHttp http = new();
            CoreAiBackend.ConnectionHttp = http;
            try
            {
                string id = "router-" + Guid.NewGuid().ToString(format: "N");
                http.Failures.Enqueue(item: new LlmConnectionHttpResponse { StatusCode = 503, Body = "" });
                http.Failures.Enqueue(item: new LlmConnectionHttpResponse { StatusCode = 200, Body = "{" });
                http.Failures.Enqueue(item: new LlmConnectionHttpResponse { StatusCode = 200, Body = "{\"data\":[]}" });
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    await CoreAiApiUsage.EnsurePriceCatalogue(endpoint: id, host: "openrouter.ai");
                    Assert.AreEqual(expected: attempt + 1, actual: http.Requests);
                }
                await CoreAiApiUsage.EnsurePriceCatalogue(endpoint: id, host: "openrouter.ai");
                await CoreAiApiUsage.EnsurePriceCatalogue(endpoint: id, host: "openrouter.ai");
                await CoreAiApiUsage.EnsurePriceCatalogue(endpoint: id + "-other", host: "openrouter.ai");
                Assert.AreEqual(expected: 4, actual: http.Requests);
                CoreAiApiUsage.Record(endpoint: id, model: "vendor/model", trace: "live", input: 1000000,
                    output: 1000000, reasoning: 0, cacheRead: 200000, cacheWrite: 0, contextWindowTokens: null,
                    pricingHost: "openrouter.ai", local: false);
                CoreAiUsageAmount amount = CoreAiApiUsage.Tracker.GetSnapshot().Session;
                Assert.AreEqual(expected: 11.62d, actual: amount.EstimatedCost.Value, delta: 0.00001d);
                Assert.IsTrue(condition: amount.PriceTableDate.HasValue);
            }
            finally
            {
                CoreAiBackend.ConnectionHttp = previous;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RequestsOnReusedEndpointKeepTheOriginsTheyStartedWith(bool paidCompletesLast)
        {
            CoreAiApiUsage.SetPrices(endpoint: "shared", input: 2, output: 10);
            for (int index = 0; index < 2; index++)
            {
                bool local = (index == 1) != paidCompletesLast;
                CoreAiApiUsage.Record(endpoint: "shared", model: "model", trace: "overlap", input: 1000000,
                    output: 1000000, reasoning: null, cacheRead: null, cacheWrite: null,
                    contextWindowTokens: null, pricingHost: local ? "localhost" : "api.openai.com", local: local);
            }

            CoreAiUsageSnapshot usage = CoreAiApiUsage.Tracker.GetSnapshot();
            Assert.AreEqual(expected: 2000000, actual: usage.Session.Tokens.Input);
            Assert.AreEqual(expected: 12d, actual: usage.Session.EstimatedCost);
            Assert.IsFalse(condition: usage.Session.IsLocal);
            Assert.AreEqual(expected: 12d, actual: usage.LastTurn.EstimatedCost);
            Assert.AreEqual(expected: 12d, actual: usage.Endpoints.Single().Total.EstimatedCost);
            CoreAiApiUsage.Flush();
            CoreAiApiUsage.Store = _store;
            CoreAiApiUsage.Flush();
            Assert.AreEqual(expected: 12d, actual: CoreAiApiUsage.Tracker.GetSnapshot().Endpoints.Single().Total.EstimatedCost);
        }

        [Test]
        public void OriginalUsageConstructorsRemainAvailableToCompiledCallers()
        {
            Assert.NotNull(anObject: typeof(CoreAiUsageAmount).GetConstructor(types: new[]
                { typeof(LlmUsageCounters), typeof(double?) }));
            Assert.NotNull(anObject: typeof(CoreAiUsageSnapshot).GetConstructor(types: new[]
                { typeof(CoreAiUsageAmount), typeof(CoreAiUsageAmount), typeof(IEnumerable<CoreAiEndpointUsageSnapshot>),
                    typeof(long?), typeof(int?) }));
        }

        [Test]
        public void WarmedRequestUsageTrackingAllocatesNothing()
        {
            Action changed = static () => { };
            ICoreAiUsageTracker tracker = CoreAiApiUsage.Tracker;
            tracker.Changed += changed;
            try
            {
                for (int index = 0; index < 32; index++) RecordTrackedRequest(index: index);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int index = 0; index < 2000; index++) RecordTrackedRequest(index: index);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.AreEqual(expected: 0L, actual: allocated);
            }
            finally
            {
                tracker.Changed -= changed;
            }
        }

        private static void RecordTrackedRequest(int index)
        {
            using CoreAiApiUsage.ActiveRequest request = CoreAiApiUsage.TrackRequest(contextWindowTokens: 32768, local: false);
            CoreAiApiUsage.Record(endpoint: "selected", model: "model", trace: (index & 1) == 0 ? "a" : "b", input: 12,
                output: 5, reasoning: null, cacheRead: null, cacheWrite: null, contextWindowTokens: 32768,
                pricingHost: "api.openai.com", local: false);
        }

        [Test]
        public void Snapshot_AggregatesLatestTraceAcrossToolRequestsEndpointsAndModels()
        {
            CoreAiApiUsage.Record(endpoint: "old", model: "model", trace: "previous", input: 700, output: 80,
                reasoning: 5, cacheRead: 4, cacheWrite: 3);
            CoreAiApiUsage.Record(endpoint: "a", model: "one", trace: "current", input: 100, output: 20, reasoning: 3,
                cacheRead: 10, cacheWrite: 4);
            CoreAiApiUsage.Record(endpoint: "a", model: "one", trace: "current", input: 200, output: 40, reasoning: 7,
                cacheRead: 20, cacheWrite: 8);
            CoreAiApiUsage.Record(endpoint: "b", model: "two", trace: "current", input: 300, output: 60, reasoning: 9,
                cacheRead: 30, cacheWrite: 12);
            CoreAiApiUsage.Record(endpoint: "a", model: "three", trace: "current", input: 400, output: 80,
                reasoning: 11, cacheRead: 40, cacheWrite: 16);

            CoreAiUsageSnapshot snapshot = CoreAiApiUsage.Tracker.GetSnapshot();
            AssertCounters(tokens: snapshot.LastTurn.Tokens, input: 1000, output: 200, reasoning: 30, read: 100,
                write: 40);
            AssertCounters(tokens: snapshot.Session.Tokens, input: 1700, output: 280, reasoning: 35, read: 104,
                write: 43);
            Assert.AreEqual(expected: 4, actual: snapshot.Endpoints.Count);
            AssertCounters(tokens: snapshot.Endpoints.Single(row => row.EndpointId == "old").LastTurn.Tokens, input: 0,
                output: 0, reasoning: 0, read: 0, write: 0);
            AssertCounters(tokens: snapshot.Endpoints.Single(row => row.Model == "one").Session.Tokens, input: 300,
                output: 60, reasoning: 10, read: 30, write: 12);
        }

        [Test]
        public void Snapshot_TraceTransitionDoesNotResurrectOldEndpointCounters()
        {
            CoreAiApiUsage.Record(endpoint: "a", model: "one", trace: "first", input: 100, output: 10, reasoning: null,
                cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Record(endpoint: "b", model: "two", trace: "second", input: 200, output: 20, reasoning: null,
                cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Record(endpoint: "a", model: "one", trace: "first", input: 3, output: 1, reasoning: null,
                cacheRead: null, cacheWrite: null);
            Assert.AreEqual(expected: 3, actual: CoreAiApiUsage.Tracker.GetSnapshot().LastTurn.Tokens.Input);
            CoreAiApiUsage.Record(endpoint: "a", model: "one", trace: null, input: 4, output: 2, reasoning: null,
                cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Record(endpoint: "b", model: "two", trace: "", input: 5, output: 3, reasoning: null,
                cacheRead: null, cacheWrite: null);
            Assert.AreEqual(expected: 5, actual: CoreAiApiUsage.Tracker.GetSnapshot().LastTurn.Tokens.Input);
            Assert.AreEqual(expected: 312, actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.Tokens.Input);
        }

        [Test]
        public void Snapshot_IsImmutableDetachedAndContainsOnlyCredentialFreeUsage()
        {
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "private-trace", input: 123, output: 45,
                reasoning: 6, cacheRead: 7, cacheWrite: 8);
            CoreAiUsageSnapshot snapshot = CoreAiApiUsage.Tracker.GetSnapshot();
            snapshot.Session.Tokens.Input = 999;
            snapshot.Endpoints[index: 0].Total.Tokens.Input = 999;
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "private-trace", input: 1, output: 2,
                reasoning: 3, cacheRead: 4, cacheWrite: 5);
            AssertCounters(tokens: snapshot.Session.Tokens, input: 123, output: 45, reasoning: 6, read: 7, write: 8);
            Assert.AreEqual(expected: 123, actual: snapshot.Endpoints[index: 0].Total.Tokens.Input);
            Assert.AreEqual(expected: 124, actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.Tokens.Input);
            IList<CoreAiEndpointUsageSnapshot> endpoints = (IList<CoreAiEndpointUsageSnapshot>)snapshot.Endpoints;
            Assert.Throws<NotSupportedException>(() => endpoints.Clear());
            string json = JsonConvert.SerializeObject(value: snapshot);
            StringAssert.DoesNotContain(expected: "private-trace", actual: json);
            StringAssert.DoesNotContain(expected: "ApiKey", actual: json);
            StringAssert.DoesNotContain(expected: "Secret", actual: json);
        }

        [Test]
        public void Snapshot_ConstructorsDefensivelyCopyCallerOwnedCollectionsAndCounters()
        {
            LlmUsageCounters tokens = new() { Input = 123 };
            CoreAiUsageAmount amount = new(tokens: tokens, estimatedCost: 1);
            List<CoreAiEndpointUsageSnapshot> endpoints = new()
            {
                new CoreAiEndpointUsageSnapshot(endpointId: "cloud", model: "model", lastTurn: amount, session: amount,
                    total: amount)
            };
            CoreAiUsageSnapshot snapshot = new(lastTurn: amount, session: amount, endpoints: endpoints);
            tokens.Input = 999;
            endpoints.Clear();
            Assert.AreEqual(expected: 123, actual: snapshot.Session.Tokens.Input);
            Assert.AreEqual(expected: 1, actual: snapshot.Endpoints.Count);
        }

        [Test]
        public void Costs_AggregatePerEndpointWithoutDoubleCountingReasoningOrCache()
        {
            CoreAiApiUsage.SetPrices(endpoint: "a", input: 2, output: 4);
            CoreAiApiUsage.SetPrices(endpoint: "b", input: 3, output: 5);
            CoreAiApiUsage.Record(endpoint: "a", model: "one", trace: "turn", input: 1000000, output: 2000000,
                reasoning: 500000, cacheRead: 600000, cacheWrite: 100000);
            CoreAiApiUsage.Record(endpoint: "a", model: "two", trace: "turn", input: 1000000, output: 0,
                reasoning: null, cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Record(endpoint: "b", model: "three", trace: "turn", input: 2000000, output: 1000000,
                reasoning: 500000, cacheRead: null, cacheWrite: null);
            CoreAiUsageSnapshot snapshot = CoreAiApiUsage.Tracker.GetSnapshot();
            Assert.AreEqual(expected: 23d, actual: snapshot.LastTurn.EstimatedCost);
            Assert.AreEqual(expected: 23d, actual: snapshot.Session.EstimatedCost);
            Assert.AreEqual(expected: 10d,
                actual: snapshot.Endpoints.Single(row => row.Model == "one").Total.EstimatedCost);
        }

        [Test]
        public void Costs_AnyNonzeroUnpricedSliceMakesOnlyItsAggregateUnknown()
        {
            CoreAiApiUsage.SetPrices(endpoint: "priced", input: 2, output: 4);
            CoreAiApiUsage.Record(endpoint: "unpriced", model: "one", trace: "old", input: 1, output: 0,
                reasoning: null, cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Record(endpoint: "priced", model: "two", trace: "new", input: 1000000, output: 1000000,
                reasoning: null, cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Record(endpoint: "empty", model: "three", trace: "new", input: 0, output: 0, reasoning: 0,
                cacheRead: 0, cacheWrite: 0);
            CoreAiUsageSnapshot snapshot = CoreAiApiUsage.Tracker.GetSnapshot();
            Assert.IsNull(anObject: snapshot.Session.EstimatedCost);
            Assert.AreEqual(expected: 6d, actual: snapshot.LastTurn.EstimatedCost);
            CoreAiApiUsage.SetPrices(endpoint: "unpriced", input: 3, output: null);
            Assert.AreEqual(expected: 6.000003d,
                actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.EstimatedCost.Value, delta: 0.00000001d);
            CoreAiApiUsage.SetPrices(endpoint: "priced", input: 2, output: null);
            Assert.IsNull(anObject: CoreAiApiUsage.Tracker.GetSnapshot().LastTurn.EstimatedCost);
            CoreAiApiUsage.SetPrices(endpoint: "priced", input: 0, output: 0);
            Assert.AreEqual(expected: 0d, actual: CoreAiApiUsage.Tracker.GetSnapshot().LastTurn.EstimatedCost);
        }

        [TestCase(1, 0, 0, 2d, null)]
        [TestCase(0, 1, 0, null, 2d)]
        [TestCase(0, 0, 1, null, 2d)]
        public void Costs_ReasoningAndCacheOnlySlicesDoNotGuessMissingPrices(int reasoning, int read, int write,
            double? inputPrice, double? outputPrice)
        {
            CoreAiApiUsage.SetPrices(endpoint: "cloud", input: inputPrice, output: outputPrice);
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "turn", input: null, output: null,
                reasoning: reasoning, cacheRead: read, cacheWrite: write);
            Assert.IsNull(anObject: CoreAiApiUsage.Tracker.GetSnapshot().Session.EstimatedCost);
        }

        [Test]
        public void RecordAndSnapshot_DoNotLoadOrSaveUntilExplicitFlush()
        {
            _store.State.Totals.Add(item: new LlmEndpointUsage
            {
                EndpointId = "cloud", Model = "model",
                Total = new LlmUsageCounters { Input = 1000 }
            });
            _store.State.Prices[key: "cloud"] = new LlmTokenPrices { Input = 2, Output = 3 };
            Task.Run(() => CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "turn", input: 10, output: 5,
                reasoning: 1, cacheRead: 2, cacheWrite: 3)).GetAwaiter().GetResult();
            CoreAiUsageSnapshot before = Task.Run(() => CoreAiApiUsage.Tracker.GetSnapshot()).GetAwaiter().GetResult();
            Assert.AreEqual(expected: 0, actual: _store.Loads);
            Assert.AreEqual(expected: 0, actual: _store.Saves);
            Assert.AreEqual(expected: 10, actual: before.Endpoints[index: 0].Total.Tokens.Input);
            Assert.IsNull(anObject: before.Session.EstimatedCost);
            CoreAiApiUsage.Flush();
            CoreAiUsageSnapshot after = CoreAiApiUsage.Tracker.GetSnapshot();
            Assert.AreEqual(expected: 1, actual: _store.Loads);
            Assert.AreEqual(expected: 1, actual: _store.Saves);
            Assert.AreEqual(expected: 1010, actual: after.Endpoints[index: 0].Total.Tokens.Input);
            Assert.AreEqual(expected: 10, actual: after.Session.Tokens.Input);
            Assert.AreEqual(expected: 10, actual: after.LastTurn.Tokens.Input);
            Assert.AreEqual(expected: 0.000035d, actual: after.Session.EstimatedCost.Value, delta: 0.000000001d);
            Assert.AreEqual(expected: 10, actual: before.Endpoints[index: 0].Total.Tokens.Input);
            _store.State.Totals[index: 0].Total.Input = 9999;
            _store.State.Prices[key: "cloud"].Input = 9999;
            Assert.AreEqual(expected: 1010,
                actual: CoreAiApiUsage.Tracker.GetSnapshot().Endpoints[index: 0].Total.Tokens.Input);
            Assert.AreEqual(expected: after.Session.EstimatedCost,
                actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.EstimatedCost);
        }

        [Test]
        public void Changed_NotifiesAfterRecordPricesResetAndStoreChangeDespiteThrowingSubscriber()
        {
            ICoreAiUsageTracker tracker = CoreAiApiUsage.Tracker;
            int notifications = 0;
            Action throwing = () => throw new InvalidOperationException(message: "Subscriber failure");
            Action observing = () => notifications++;
            tracker.Changed += throwing;
            tracker.Changed += observing;
            try
            {
                Assert.DoesNotThrow(() => CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "turn",
                    input: 1, output: 2, reasoning: null, cacheRead: null, cacheWrite: null));
                Assert.AreEqual(expected: 1, actual: notifications);
                Assert.DoesNotThrow(() => CoreAiApiUsage.SetPrices(endpoint: "cloud", input: 2, output: 3));
                Assert.AreEqual(expected: 2, actual: notifications);
                Assert.DoesNotThrow(() => CoreAiApiUsage.Reset(endpoint: "cloud"));
                Assert.AreEqual(expected: 3, actual: notifications);
                Assert.IsEmpty(collection: tracker.GetSnapshot().Endpoints);
                Assert.DoesNotThrow(() => CoreAiApiUsage.Store = new MemoryUsageStore());
                Assert.AreEqual(expected: 4, actual: notifications);
                CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "turn", input: null, output: null,
                    reasoning: null, cacheRead: null, cacheWrite: null);
                Assert.AreEqual(expected: 4, actual: notifications,
                    message: "No measured usage must not produce a notification.");
            }
            finally
            {
                tracker.Changed -= throwing;
                tracker.Changed -= observing;
            }
        }

        [TestCase(arg1: "Record", arg2: 123)]
        [TestCase(arg1: "SetPrices", arg2: 0)]
        [TestCase(arg1: "Reset", arg2: 0)]
        [TestCase(arg1: "Store", arg2: 0)]
        [TestCase(arg1: "Flush", arg2: 0)]
        public void Changed_RunsOnReportingThreadOutsideUsageLockAndCanReadPublishedState(string operation,
            long expectedInput)
        {
            if (operation == "Flush")
                _store.State.Prices[key: "cloud"] = new LlmTokenPrices { Input = 2, Output = 3 };
            ICoreAiUsageTracker tracker = CoreAiApiUsage.Tracker;
            int reportingThread = 0;
            int callbackThread = 0;
            bool readCompleted = false;
            long observed = 0;
            Task<CoreAiUsageSnapshot> read = null;
            Action handler = () =>
            {
                callbackThread = Thread.CurrentThread.ManagedThreadId;
                read = Task.Run(() => tracker.GetSnapshot());
                readCompleted = read.Wait(timeout: TimeSpan.FromSeconds(value: 3));
                if (readCompleted) observed = read.Result.Session.Tokens.Input;
            };
            tracker.Changed += handler;
            try
            {
                Task.Run(() =>
                {
                    reportingThread = Thread.CurrentThread.ManagedThreadId;
                    switch (operation)
                    {
                        case "Record":
                            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "turn", input: 123,
                                output: 45, reasoning: null, cacheRead: null, cacheWrite: null); break;
                        case "SetPrices": CoreAiApiUsage.SetPrices(endpoint: "cloud", input: 2, output: 3); break;
                        case "Reset": CoreAiApiUsage.Reset(endpoint: "cloud"); break;
                        case "Store": CoreAiApiUsage.Store = new MemoryUsageStore(); break;
                        case "Flush": CoreAiApiUsage.Flush(); break;
                    }
                }).GetAwaiter().GetResult();
                Assert.IsTrue(condition: readCompleted,
                    message: "A subscriber's other-thread read must not wait for the recording lock.");
                Assert.AreEqual(expected: reportingThread, actual: callbackThread);
                Assert.AreEqual(expected: expectedInput, actual: observed);
            }
            finally
            {
                tracker.Changed -= handler;
                read?.GetAwaiter().GetResult();
            }
        }

        [Test]
        public void Changed_LoadedConfigurationIsPublishedBeforeNotificationOutsideLock()
        {
            _store.State.Prices[key: "cloud"] = new LlmTokenPrices { Input = 2, Output = 3 };
            ICoreAiUsageTracker tracker = CoreAiApiUsage.Tracker;
            CoreAiUsageSnapshot observed = null;
            Action handler = () => observed = tracker.GetSnapshot();
            tracker.Changed += handler;
            try
            {
                CoreAiApiUsage.Flush();
                Assert.IsNotNull(anObject: observed);
            }
            finally
            {
                tracker.Changed -= handler;
            }
        }

        [Test]
        public void Tracker_CanBeReplacedAndDefaultRestoredWithoutLosingMeasuredUsage()
        {
            ICoreAiUsageTracker original = CoreAiApiUsage.Tracker;
            ReplacementTracker replacement = new();
            CoreAiApiUsage.Tracker = replacement;
            int notifications = 0;
            replacement.Changed += () => notifications++;
            replacement.Notify();
            Assert.AreEqual(expected: 1, actual: notifications);
            Assert.AreEqual(expected: 42, actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.Tokens.Input);
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "turn", input: 123, output: 0,
                reasoning: null, cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Tracker = null;
            Assert.AreSame(expected: original, actual: CoreAiApiUsage.Tracker);
            Assert.AreEqual(expected: 123, actual: CoreAiApiUsage.Tracker.GetSnapshot().Session.Tokens.Input);
            CoreAiApiUsage.Tracker = replacement;
            Assert.AreSame(expected: replacement, actual: CoreAiApiUsage.Tracker);
        }

        [Test]
        public void Formatter_IsCompactInvariantAndLabelsEstimatesAndUnavailableCostsPerAmount()
        {
            CultureInfo previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name: "fr-FR");
                CoreAiUsageSnapshot snapshot = new(
                    lastTurn: new CoreAiUsageAmount(tokens: new LlmUsageCounters { Input = 12345, Output = 1100 },
                        estimatedCost: 0.04),
                    session: new CoreAiUsageAmount(tokens: new LlmUsageCounters { Input = 2300000, Output = 999 },
                        estimatedCost: null));
                CoreAiChatUsageOptions options = new();
                Assert.IsTrue(condition: options.ShowUsage);
                Assert.IsTrue(condition: options.ShowCost);
                Assert.AreEqual(expected: "$", actual: options.CurrencySymbol);
                Assert.AreEqual(
                    expected:
                    "Last: 12.3k in / 1.1k out - $0.04 (estimate) | Session: 2.3m in / 999 out - no price set (enter prices in AI Settings > Statistics)",
                    actual: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
                CoreAiUsageSnapshot missing = new(lastTurn: snapshot.Session, session: snapshot.Session);
                Assert.AreEqual(
                    expected:
                    "Last: 2.3m in / 999 out - no price set (enter prices in AI Settings > Statistics) | Session: 2.3m in / 999 out - no price set (enter prices in AI Settings > Statistics)",
                    actual: CoreAiChatUsageFormatter.Format(snapshot: missing, options: options));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Test]
        public void OverlayFormatter_SeparatesRowsAndShowsSubCentCostAndContextAvailability()
        {
            CoreAiUsageAmount amount = new(tokens: new LlmUsageCounters { Input = 4096, Output = 20 },
                estimatedCost: 0.000125);
            CoreAiChatUsageOptions options = new();
            CoreAiUsageSnapshot missing = new(lastTurn: amount, session: amount);
            StringAssert.EndsWith(expected: "\nContext: not reported by the provider",
                actual: CoreAiChatUsageFormatter.FormatMultiline(snapshot: missing, options: options));

            CoreAiUsageSnapshot measured = new(lastTurn: amount, session: amount, endpoints: null,
                lastRequestPromptTokens: 4096, contextWindowTokens: 8192);
            Assert.AreEqual(expected: "Tokens: last 4.1k in / 20 out | session 4.1k in / 20 out\n" +
                                      "Cost: last $0.000125 (estimate) | session $0.000125 (estimate)\n" +
                                      "Context: 4,096 of 8,192 tokens (50%)",
                actual: CoreAiChatUsageFormatter.FormatMultiline(snapshot: measured, options: options));

            options.ShowContextUsage = false;
            StringAssert.DoesNotContain(expected: "Context:",
                actual: CoreAiChatUsageFormatter.FormatMultiline(snapshot: measured, options: options));
            options.ShowCost = false;
            StringAssert.DoesNotContain(expected: "$",
                actual: CoreAiChatUsageFormatter.FormatMultiline(snapshot: measured, options: options));
            options.ShowUsage = false;
            Assert.IsEmpty(aString: CoreAiChatUsageFormatter.FormatMultiline(snapshot: measured, options: options));
        }

        [Test]
        public void BothFormatters_OmitLastTurnWhenNoTokensWereReported()
        {
            CoreAiUsageAmount totals = new(tokens: new LlmUsageCounters { Input = 42, Output = 6 },
                estimatedCost: 0.01);
            CoreAiUsageSnapshot snapshot = new(lastTurn: new CoreAiUsageAmount(tokens: new LlmUsageCounters(), estimatedCost: 0d),
                session: totals);
            CoreAiChatUsageOptions options = new() { ShowContextUsage = false };

            StringAssert.DoesNotContain(expected: "Last:",
                actual: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
            StringAssert.DoesNotContain(expected: "last ",
                actual: CoreAiChatUsageFormatter.FormatMultiline(snapshot: snapshot, options: options));
        }

        [Test]
        public void OverlayFormatter_DistinguishesMissingTelemetryCapacityAndPrices()
        {
            CoreAiChatUsageOptions options = new();
            CoreAiUsageAmount none = new(tokens: new LlmUsageCounters(), estimatedCost: 0d);
            Assert.AreEqual(expected: "Tokens: not reported yet\nCost: waiting for reported tokens\n" +
                                      "Context: not reported by the provider",
                actual: CoreAiChatUsageFormatter.FormatMultiline(
                    snapshot: new CoreAiUsageSnapshot(lastTurn: none, session: none), options: options),
                message: "No telemetry is never shown as a measured zero or a free turn.");

            CoreAiUsageAmount unpriced = new(tokens: new LlmUsageCounters { Input = 1500, Output = 40 },
                estimatedCost: null);
            CoreAiUsageAmount priced = new(tokens: new LlmUsageCounters { Input = 3000, Output = 80 },
                estimatedCost: 0.02);
            string noPrice = CoreAiChatUsageFormatter.FormatMultiline(
                snapshot: new CoreAiUsageSnapshot(lastTurn: unpriced, session: unpriced, endpoints: null,
                    lastRequestPromptTokens: 1500, contextWindowTokens: CoreAISettings.UnlimitedContextWindowTokens),
                options: options);
            StringAssert.Contains(expected: "Tokens: last 1.5k in / 40 out | session 1.5k in / 40 out", actual: noPrice);
            StringAssert.Contains(expected: "Cost: no price set (enter prices in AI Settings > Statistics)",
                actual: noPrice);
            StringAssert.Contains(expected: "Context: 1,500 tokens; capacity set by the provider", actual: noPrice);

            string mixed = CoreAiChatUsageFormatter.FormatMultiline(
                snapshot: new CoreAiUsageSnapshot(lastTurn: priced, session: unpriced, endpoints: null,
                    lastRequestPromptTokens: 3000, contextWindowTokens: 0), options: options);
            StringAssert.Contains(expected: "Cost: last $0.02 (estimate) | session no price set", actual: mixed);
            StringAssert.Contains(expected: "capacity set by the provider", actual: mixed,
                message: "A zero window means the provider decides; no percentage is invented.");
            foreach (string line in mixed.Split(separator: '\n'))
                Assert.IsTrue(condition: line.StartsWith(value: CoreAiChatUsageFormatter.TokensRowPrefix,
                                  comparisonType: StringComparison.Ordinal) ||
                              line.StartsWith(value: CoreAiChatUsageFormatter.CostRowPrefix,
                                  comparisonType: StringComparison.Ordinal) ||
                              line.StartsWith(value: CoreAiChatUsageFormatter.ContextRowPrefix,
                                  comparisonType: StringComparison.Ordinal),
                    message: "Every row starts with its prefix so a surface can hide it: " + line);
        }

        [Test]
        public void Formatter_RuntimeOptionsOffOnOffApplyOnNextOperationWithSameInstance()
        {
            CoreAiUsageAmount amount = new(tokens: new LlmUsageCounters { Input = 1000000000, Output = 1000 },
                estimatedCost: 0.04);
            CoreAiUsageSnapshot snapshot = new(lastTurn: amount, session: amount);
            CoreAiChatUsageOptions options = new() { ShowUsage = false, ShowCost = false, CurrencySymbol = "" };
            Assert.IsEmpty(aString: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
            options.ShowUsage = true;
            Assert.AreEqual(expected: "Last: 1b in / 1k out | Session: 1b in / 1k out",
                actual: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
            options.ShowCost = true;
            StringAssert.Contains(expected: " - 0.04",
                actual: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
            options.CurrencySymbol = "EUR ";
            StringAssert.Contains(expected: " - EUR 0.04",
                actual: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
            options.CurrencySymbol = "";
            StringAssert.DoesNotContain(expected: "EUR",
                actual: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
            options.ShowCost = false;
            StringAssert.DoesNotContain(expected: "0.04",
                actual: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
            options.ShowUsage = false;
            Assert.IsEmpty(aString: CoreAiChatUsageFormatter.Format(snapshot: snapshot, options: options));
        }

        [Test]
        public void Context_UsesLatestRequestNotAggregatedTurnOrSessionAndDoesNotPersistMetadata()
        {
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "same-turn", input: 100000, output: 1,
                reasoning: null, cacheRead: null, cacheWrite: null);
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "same-turn", input: 65536, output: 1,
                reasoning: null, cacheRead: null, cacheWrite: null);
            CoreAiUsageSnapshot snapshot = CoreAiApiUsage.Tracker.GetSnapshot();
            Assert.AreEqual(expected: 165536, actual: snapshot.LastTurn.Tokens.Input);
            Assert.AreEqual(expected: 65536, actual: snapshot.LastRequestPromptTokens);
            CoreAiChatUsageOptions options = new();
            Assert.AreEqual(expected: 131072, actual: options.ContextWindowTokens);
            Assert.AreEqual(expected: "Context: 65,536 / 131,072 (50%)",
                actual: CoreAiChatUsageFormatter.FormatContext(snapshot: snapshot, options: options));
            options.ShowContextUsage = false;
            Assert.IsEmpty(aString: CoreAiChatUsageFormatter.FormatContext(snapshot: snapshot, options: options));
            options.ShowContextUsage = true;
            options.ContextWindowTokens = CoreAISettings.UnlimitedContextWindowTokens;
            Assert.AreEqual(expected: "Context: 65,536 tokens",
                actual: CoreAiChatUsageFormatter.FormatContext(snapshot: snapshot, options: options));
            options.ContextWindowTokens = 131072;
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "same-turn", input: 32768, output: 1,
                reasoning: null, cacheRead: null, cacheWrite: null, contextWindowTokens: 65536);
            Assert.AreEqual(expected: "Context: 32,768 / 65,536 (50%)",
                actual: CoreAiChatUsageFormatter.FormatContext(snapshot: CoreAiApiUsage.Tracker.GetSnapshot(),
                    options: options));
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "same-turn", input: 7, output: 1,
                reasoning: null, cacheRead: null, cacheWrite: null,
                contextWindowTokens: CoreAISettings.UnlimitedContextWindowTokens);
            Assert.AreEqual(expected: "Context: 7 tokens",
                actual: CoreAiChatUsageFormatter.FormatContext(snapshot: CoreAiApiUsage.Tracker.GetSnapshot(),
                    options: options));
            CoreAiApiUsage.BeginRequest(contextWindowTokens: 131072);
            Assert.IsEmpty(
                aString: CoreAiChatUsageFormatter.FormatContext(snapshot: CoreAiApiUsage.Tracker.GetSnapshot(),
                    options: options),
                message: "An in-flight or unreported request must not show stale occupancy.");
            Assert.Greater(arg1: CoreAiApiUsage.Tracker.GetSnapshot().Session.Tokens.Input, arg2: 0);
            CoreAiApiUsage.Record(endpoint: "cloud", model: "model", trace: "same-turn", input: null, output: 1,
                reasoning: null, cacheRead: null, cacheWrite: null);
            Assert.IsEmpty(
                aString: CoreAiChatUsageFormatter.FormatContext(snapshot: CoreAiApiUsage.Tracker.GetSnapshot(),
                    options: options),
                message: "Missing prompt usage cannot produce a fabricated occupancy.");
            CoreAiApiUsage.Flush();
            StringAssert.DoesNotContain(expected: "ContextWindowTokens",
                actual: JsonConvert.SerializeObject(value: _store.State));
            CoreAiApiUsage.Store = new MemoryUsageStore();
            Assert.IsNull(anObject: CoreAiApiUsage.Tracker.GetSnapshot().LastRequestPromptTokens);
        }

        private static void AssertCounters(LlmUsageCounters tokens, long input, long output, long reasoning, long read,
            long write)
        {
            Assert.AreEqual(expected: input, actual: tokens.Input);
            Assert.AreEqual(expected: output, actual: tokens.Output);
            Assert.AreEqual(expected: reasoning, actual: tokens.Reasoning);
            Assert.AreEqual(expected: read, actual: tokens.CacheRead);
            Assert.AreEqual(expected: write, actual: tokens.CacheWrite);
        }
    }
}
