using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
#if UNITY_WEBGL && !UNITY_EDITOR
using Cysharp.Threading.Tasks;
#endif
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm
{
    internal static class OpenRouterLlmPrices
    {
        internal const string Host = "openrouter.ai";

        internal static async Task<LlmPriceTable> FetchAsync(ILlmConnectionHttp http)
        {
            LlmConnectionHttpResponse response = await http.SendAsync(request: new LlmConnectionHttpRequest
                {
                    Url = "https://openrouter.ai/api/v1/models",
                    Method = "GET",
                    TimeoutSeconds = 15
                },
                cancellationToken: CancellationToken.None);
            if (response.StatusCode != 200) return null;
            DateTimeOffset receivedAt = DateTimeOffset.UtcNow;
#if UNITY_WEBGL && !UNITY_EDITOR
            return await ParseInFramesAsync(json: response.Body, receivedAt: receivedAt);
#else
            return await Task.Run(function: () => Parse(json: response.Body, receivedAt: receivedAt));
#endif
        }

        internal static LlmPriceTable Parse(string json, DateTimeOffset receivedAt)
        {
            try
            {
                List<LlmModelPrice> prices = ReadPrices(json: json).Where(price => price != null).ToList();
                return prices.Count == 0 ? null : new LlmPriceTable(asOf: receivedAt, prices: prices);
            }
            catch (JsonException)
            {
                return null;
            }
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private static async Task<LlmPriceTable> ParseInFramesAsync(string json, DateTimeOffset receivedAt)
        {
            List<LlmModelPrice> prices = new();
            try
            {
                int inspected = 0;
                foreach (LlmModelPrice price in ReadPrices(json: json))
                {
                    if (price != null) prices.Add(item: price);
                    if (++inspected % 32 == 0) await UniTask.Yield(timing: PlayerLoopTiming.Update);
                }
                return prices.Count == 0 ? null : new LlmPriceTable(asOf: receivedAt, prices: prices);
            }
            catch (JsonException)
            {
                return null;
            }
        }
#endif

        private static IEnumerable<LlmModelPrice> ReadPrices(string json)
        {
            using StringReader input = new(s: json ?? "");
            using JsonTextReader reader = new(reader: input);
            if (!reader.Read() || reader.TokenType != JsonToken.StartObject) yield break;
            while (reader.Read() && reader.TokenType != JsonToken.EndObject)
            {
                if (reader.TokenType != JsonToken.PropertyName) throw new JsonException(message: "Invalid catalogue property.");
                bool data = string.Equals(a: reader.Value as string, b: "data", comparisonType: StringComparison.Ordinal);
                if (!reader.Read()) throw new JsonException(message: "Incomplete catalogue property.");
                if (!data || reader.TokenType != JsonToken.StartArray)
                {
                    reader.Skip();
                    continue;
                }

                while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                    yield return ReadPrice(model: JToken.ReadFrom(reader: reader) as JObject);
                if (reader.TokenType != JsonToken.EndArray) throw new JsonException(message: "Incomplete catalogue model list.");
            }
            if (reader.TokenType != JsonToken.EndObject || reader.Read())
                throw new JsonException(message: "Invalid catalogue envelope.");
        }

        private static LlmModelPrice ReadPrice(JObject model)
        {
            string id = model?["id"]?.ToString();
            if (string.IsNullOrWhiteSpace(value: id) || model["pricing"] is not JObject pricing) return null;
            double? input = PerMillion(token: pricing["prompt"]);
            double? output = PerMillion(token: pricing["completion"]);
            return input.HasValue && output.HasValue
                ? new LlmModelPrice(host: Host, model: id, input: input.Value, output: output.Value,
                    cachedInput: PerMillion(token: pricing["input_cache_read"]))
                : null;
        }

        private static double? PerMillion(JToken token)
        {
            if (!double.TryParse(s: token?.ToString(formatting: Formatting.None).Trim(trimChar: '"'),
                    style: NumberStyles.Float, provider: CultureInfo.InvariantCulture, result: out double value)) return null;
            double perMillion = value * 1000000d;
            return perMillion >= 0 && !double.IsInfinity(d: perMillion) ? perMillion : null;
        }
    }
}
