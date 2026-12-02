using CoreAI.Ai;
using CoreAI.Diagnostics;
using CoreAI.Hub.UI;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Tests
{
    /// <summary>
    /// The request journal and the device usage provider together: entered prices give the journal's costs, an answered
    /// request leaves its first-event and first-text times for the Hub's statistics, and the usage panel shows the cache
    /// hit rate next to the cached counts.
    /// </summary>
    public sealed class CoreAiApiUsageJournalLinkEditModeTests
    {
        private ILlmUsageTotalsStore _previousStore;

        private sealed class MemoryStore : ILlmUsageTotalsStore
        {
            public string Json = "{}";

            public LlmUsageState Load()
            {
                return Newtonsoft.Json.JsonConvert.DeserializeObject<LlmUsageState>(value: Json);
            }

            public void Save(LlmUsageState state)
            {
                Json = Newtonsoft.Json.JsonConvert.SerializeObject(value: state);
            }
        }

        [SetUp]
        public void SetUp()
        {
            _previousStore = CoreAiApiUsage.Store;
            CoreAiApiUsage.Store = new MemoryStore();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiApiUsage.Store = _previousStore;
        }

        [Test]
        public void AnAnsweredRequest_IsPriced_AndLeavesItsTimingForTheHub()
        {
            CoreAiApiUsage.SetPrices(endpoint: "cloud", input: 2, output: 10);
            double now = 0d;
            AgentRequestJournal journal =
                CoreAiApiUsageJournalLink.Connect(journal: new AgentRequestJournal(monotonicSeconds: () => now));
            AgentRequestRecorder recorder = new AgentRequestJournalScope(journal: journal, roleId: "Lead",
                    endpointId: "cloud", model: "m")
                .Begin(streaming: true, effortResolved: "default", contentAllowed: true, partsOfBody: null);
            now = 0.4d;
            recorder.MarkFirstEvent();
            now = 0.9d;
            recorder.MarkFirstText();
            recorder.RecordUsage(usage: new Microsoft.Extensions.AI.UsageDetails
                { InputTokenCount = 1000000, OutputTokenCount = 100000 });
            recorder.Complete();

            AgentRequestRecord record = journal.Recent(max: 1)[index: 0];
            Assert.AreEqual(expected: 2d + 1d, actual: record.CostUsd.Value, delta: 1e-9);
            LlmRequestTiming timing = CoreAiApiUsage.GetLastRequestTiming(endpoint: "cloud");
            Assert.AreEqual(expected: 400d, actual: timing.TimeToFirstEventMs.Value, delta: 0.01);
            Assert.AreEqual(expected: 900d, actual: timing.TimeToFirstTextMs.Value, delta: 0.01);
            Assert.AreEqual(expected: "first event 400 ms, first text 900 ms",
                actual: HubPageWidgets.TimingText(timing: timing));

            CoreAiApiUsage.Reset(endpoint: "cloud");
            Assert.IsNull(anObject: CoreAiApiUsage.GetLastRequestTiming(endpoint: "cloud"));
        }

        [Test]
        public void TheUsagePanel_ShowsTheCacheHitRate()
        {
            LlmUsageCounters counts = new() { Input = 2000, Output = 10, CacheRead = 1500 };

            StringAssert.Contains(expected: "cached read/write 1,500/0 (cache hit 75%)",
                actual: HubPageWidgets.UsageText(amount: new CoreAiUsageAmount(tokens: counts, estimatedCost: null)));
            Assert.IsNull(anObject: new LlmUsageCounters().CacheHitRate);
            StringAssert.DoesNotContain(expected: "cache hit",
                actual: HubPageWidgets.UsageText(amount: new CoreAiUsageAmount(tokens: new LlmUsageCounters(), estimatedCost: null)));
            StringAssert.DoesNotContain(expected: "CacheHitRate",
                actual: Newtonsoft.Json.JsonConvert.SerializeObject(value: counts), message: "never persisted");
        }
    }
}
