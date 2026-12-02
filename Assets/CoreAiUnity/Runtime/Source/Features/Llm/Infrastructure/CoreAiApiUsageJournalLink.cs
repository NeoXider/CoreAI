using CoreAI.Diagnostics;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Connects a request journal to the device usage provider (<see cref="CoreAiApiUsage"/>): the entered endpoint
    /// prices give the journal's cost estimates, and every answered request reports its time to the first event and
    /// the first text for the Hub's statistics. Neither direction calls Unity APIs.
    /// </summary>
    public sealed class CoreAiApiUsageJournalLink : IAgentRequestPriceSource
    {
        /// <summary>Links <paramref name="journal"/> (keeping a price source it already has) and returns it.</summary>
        public static AgentRequestJournal Connect(AgentRequestJournal journal)
        {
            if (journal == null) return null;

            CoreAiApiUsageJournalLink link = new();
            journal.PriceSource ??= link;
            journal.RequestCompleted += link.OnCompleted;
            return journal;
        }

        /// <inheritdoc />
        public bool TryGetPrices(string endpointId, string model, out double? inputPerMillion,
            out double? outputPerMillion)
            => TryGetPrices(endpointId: endpointId, model: model, inputPerMillion: out inputPerMillion,
                outputPerMillion: out outputPerMillion, cacheReadPerMillion: out _, cacheWritePerMillion: out _);

        /// <inheritdoc />
        public bool TryGetPrices(string endpointId, string model, out double? inputPerMillion,
            out double? outputPerMillion, out double? cacheReadPerMillion, out double? cacheWritePerMillion)
        {
            inputPerMillion = null;
            outputPerMillion = null;
            cacheReadPerMillion = null;
            cacheWritePerMillion = null;
            if (!CoreAiApiUsage.TryPeekPrices(endpoint: EndpointOf(endpointId: endpointId),
                    prices: out LlmTokenPrices prices))
                return false;

            inputPerMillion = prices.Input;
            outputPerMillion = prices.Output;
            cacheReadPerMillion = prices.CacheRead;
            cacheWritePerMillion = prices.CacheWrite;
            return true;
        }

        private void OnCompleted(AgentRequestRecord record)
        {
            if (record == null || record.Status != AgentRequestJournal.StatusOk) return;

            CoreAiApiUsage.RecordRequestTiming(endpoint: EndpointOf(endpointId: record.EndpointId),
                timeToFirstEventMs: record.TimeToFirstEventMs, timeToFirstTextMs: record.TimeToFirstTextMs);
        }

        private static string EndpointOf(string endpointId)
        {
            return string.IsNullOrEmpty(value: endpointId) ? CoreAiDeviceKeys.DefaultHttpEndpoint : endpointId;
        }
    }
}
