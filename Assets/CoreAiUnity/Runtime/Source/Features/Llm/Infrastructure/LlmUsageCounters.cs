using CoreAI.Diagnostics;
using Newtonsoft.Json;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Provider-reported counters; cached input and reasoning are subsets, not extra billable tokens.</summary>
    public sealed class LlmUsageCounters
    {
        public long Input { get; set; }
        public long Output { get; set; }
        public long Reasoning { get; set; }
        public long CacheRead { get; set; }
        public long CacheWrite { get; set; }

        /// <summary>Cached share of the input tokens, from 0 to 1; null when no input was reported.</summary>
        [JsonIgnore]
        public double? CacheHitRate =>
            Input > 0 ? System.Math.Min(val1: 1d, val2: (double)CacheRead / Input) : (double?)null;

        public void Add(LlmUsageCounters other)
            => Add(input: other.Input, output: other.Output, reasoning: other.Reasoning,
                cacheRead: other.CacheRead, cacheWrite: other.CacheWrite);

        internal void Add(long input, long output, long reasoning, long cacheRead, long cacheWrite)
        {
            Input += input;
            Output += output;
            Reasoning += reasoning;
            CacheRead += cacheRead;
            CacheWrite += cacheWrite;
        }

        internal void Clear() => Input = Output = Reasoning = CacheRead = CacheWrite = 0;

        public LlmUsageCounters Copy()
        {
            return new LlmUsageCounters
            {
                Input = Input, Output = Output, Reasoning = Reasoning,
                CacheRead = CacheRead, CacheWrite = CacheWrite
            };
        }
    }

    /// <summary>The latest request's timing of one endpoint, in milliseconds; null where it was not measured.</summary>
    public sealed class LlmRequestTiming
    {
        public double? TimeToFirstEventMs { get; set; }
        public double? TimeToFirstTextMs { get; set; }
    }

    /// <summary>Optional prices entered by the player in USD per million tokens.</summary>
    public sealed class LlmTokenPrices
    {
        public double? Input { get; set; }
        public double? Output { get; set; }
        public double? CacheRead { get; set; }
        public double? CacheWrite { get; set; }

        public LlmTokenPrices Copy() => new() { Input = Input, Output = Output, CacheRead = CacheRead, CacheWrite = CacheWrite };

        public double? Estimate(LlmUsageCounters counts)
            => LlmUsageCountKeys.EstimateCostUsd(input: counts.Input, output: counts.Output, reasoning: counts.Reasoning,
                cacheRead: counts.CacheRead, cacheWrite: counts.CacheWrite, inputPrice: Input, outputPrice: Output,
                cacheReadPrice: CacheRead, cacheWritePrice: CacheWrite);
    }
}
