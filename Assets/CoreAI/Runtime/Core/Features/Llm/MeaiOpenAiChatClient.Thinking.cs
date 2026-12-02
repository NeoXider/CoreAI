#if COREAI_LLM
using System;
using System.Collections.Generic;
using CoreAI.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// Learning which Claude thinking shape an OpenAI-compatible Chat Completions server accepts. Adaptive thinking
    /// (<c>thinking:{type:"adaptive"}</c> with <c>output_config.effort</c>) is the native Messages shape of current Claude
    /// models; Anthropic's OpenAI compatibility endpoint refuses it with HTTP 400 ("Adaptive thinking is not available
    /// via the OpenAI compatibility endpoint") and accepts a fixed budget, <c>thinking:{type:"enabled",budget_tokens:N}</c>.
    /// The client decides from the server's answer, not from the host: the first refusal is remembered for the endpoint
    /// and model during the session, the same request is retried once with the fixed budget, and if that is refused too
    /// it is sent once more without thinking. Each fallback logs one warning per endpoint and model.
    /// </summary>
    public sealed partial class MeaiOpenAiChatClient
    {
        /// <summary>Session capability key: the thinking shape this endpoint and model accept instead of adaptive.</summary>
        private const string LearnedThinkingShape = "thinking.adaptive";

        /// <summary>Value of <see cref="LearnedThinkingShape"/>: send a fixed <c>budget_tokens</c> instead of adaptive.</summary>
        private const string ThinkingShapeBudget = "budget";

        /// <summary>Value of <see cref="LearnedThinkingShape"/>: send no thinking field; the server refused both shapes.</summary>
        private const string ThinkingShapeOff = "off";

        /// <summary>Anthropic's smallest accepted <c>budget_tokens</c>.</summary>
        internal const int MinimumThinkingBudgetTokens = 1024;

        /// <summary>Tokens a fixed budget leaves of <c>max_tokens</c> for the visible answer.</summary>
        internal const int AnswerReserveTokens = 1024;

        /// <summary>
        /// Repairs a 400 that refuses the request's thinking shape: adaptive becomes a fixed budget, a refused fixed
        /// budget becomes no thinking. At most two repairs per request, so the chain ends.
        /// </summary>
        private bool TryRepairRejectedThinking(int status, string body, Dictionary<string, object> request,
            ref int steps)
        {
            if (status != 400 || steps >= 2 || string.IsNullOrEmpty(value: body)) return false;

            string type = ThinkingType(request: request);
            if (type != "adaptive" && type != "enabled") return false;

            string message = ErrorMessageOf(body: body);
            string lower = message.ToLowerInvariant();
            if (type == "adaptive")
            {
                if (!(lower.Contains(value: "adaptive") && lower.Contains(value: "thinking"))) return false;

                steps++;
                string applied = ApplyThinkingShape(request: request, shape: ThinkingShapeBudget, note: out string note);
                // WHY Info for a plain budget: thinking still runs, so the only warning the player sees is the one
                // that says thinking was not applied or that the effort was approximated.
                RememberThinkingShape(shape: applied,
                    asWarning: applied != ThinkingShapeBudget || note.Contains(value: "no fixed-budget equivalent"),
                    message: applied == ThinkingShapeBudget
                    ? "MeaiOpenAiChatClient: the server refused adaptive thinking (" + Clip(text: message) +
                      "); retrying once with " + note + ". Requests to this endpoint and model send that shape " +
                      "during this session."
                    : "MeaiOpenAiChatClient: thinking was not applied: the server refused adaptive thinking (" +
                      Clip(text: message) + ") and " + note + ". Requests to this endpoint and model are sent " +
                      "without thinking during this session.");
                return true;
            }

            if (!(lower.Contains(value: "thinking") || lower.Contains(value: "budget_tokens"))) return false;

            steps++;
            ApplyThinkingShape(request: request, shape: ThinkingShapeOff, note: out _);
            RememberThinkingShape(shape: ThinkingShapeOff, asWarning: true,
                message: "MeaiOpenAiChatClient: thinking was not applied: the server refused a fixed thinking budget (" +
                         Clip(text: message) + "). Requests to this endpoint and model are sent without thinking " +
                         "during this session.");
            return true;
        }

        /// <summary>Applies the learned thinking shape of this endpoint and model to a Chat Completions body.</summary>
        private void ApplyLearnedThinking(Dictionary<string, object> request)
        {
            if (!TryReadCapability(name: LearnedThinkingShape, value: out string learned)) return;

            string type = ThinkingType(request: request);
            if (learned == ThinkingShapeBudget && type == "adaptive")
                ApplyThinkingShape(request: request, shape: ThinkingShapeBudget, note: out _);
            else if (learned == ThinkingShapeOff && (type == "adaptive" || type == "enabled"))
                ApplyThinkingShape(request: request, shape: ThinkingShapeOff, note: out _);
        }

        /// <summary>
        /// Rewrites the thinking fields to <paramref name="shape"/> and returns the shape actually applied: a fixed budget
        /// that does not fit <c>max_tokens</c> becomes no thinking. <paramref name="note"/> says what was sent.
        /// </summary>
        private static string ApplyThinkingShape(Dictionary<string, object> request, string shape, out string note)
        {
            string effort = OutputEffort(request: request);
            RemoveOutputEffort(request: request);
            note = "no thinking";
            if (shape == ThinkingShapeBudget)
            {
                int? budget = FixedThinkingBudget(effort: effort, maxTokens: RequestMaxTokens(request: request),
                    approximated: out bool approximated);
                if (budget.HasValue)
                {
                    request[key: "thinking"] = new Dictionary<string, object>
                    {
                        [key: "type"] = "enabled", [key: "budget_tokens"] = budget.Value
                    };
                    note = FormattableString.Invariant($"a fixed thinking budget of {budget.Value} tokens") +
                           (approximated
                               ? " (" + effort + " effort has no fixed-budget equivalent; this is the largest " +
                                 "budget sent for it)"
                               : "");
                    return ThinkingShapeBudget;
                }

                note = FormattableString.Invariant(
                    $"max_tokens {RequestMaxTokens(request: request)} leaves no room for the {MinimumThinkingBudgetTokens}-token minimum thinking budget");
            }

            request.Remove(key: "thinking");
            return ThinkingShapeOff;
        }

        /// <summary>
        /// The fixed budget for <paramref name="effort"/>: 1,024 / 4,096 / 8,192 tokens for low / medium / high, 16,384 and
        /// 32,000 for xhigh and max (flagged as approximated), capped so <see cref="AnswerReserveTokens"/> of
        /// <paramref name="maxTokens"/> stay for the answer. Null when no budget of at least
        /// <see cref="MinimumThinkingBudgetTokens"/> fits.
        /// </summary>
        internal static int? FixedThinkingBudget(string effort, int? maxTokens, out bool approximated)
        {
            string normalized = (effort ?? "").Trim().ToLowerInvariant();
            approximated = normalized == "xhigh" || normalized == "max";
            int wanted = normalized switch
            {
                "minimal" => MinimumThinkingBudgetTokens,
                "low" => 1024,
                "high" => 8192,
                "xhigh" => 16384,
                "max" => 32000,
                _ => 4096
            };
            if (maxTokens.HasValue && maxTokens.Value > 0)
            {
                int room = maxTokens.Value - AnswerReserveTokens;
                if (room < MinimumThinkingBudgetTokens) return null;

                wanted = Math.Min(val1: wanted, val2: room);
            }

            return Math.Max(val1: MinimumThinkingBudgetTokens, val2: wanted);
        }

        /// <summary>The thinking shape a serialized request body carries, for diagnostics: <c>adaptive (effort)</c>,
        /// <c>enabled (budget N)</c>, <c>disabled</c>, or <c>none</c>.</summary>
        public static string DescribeThinkingShape(string bodyJson)
        {
            try
            {
                JObject body = JObject.Parse(json: bodyJson ?? "{}");
                JObject thinking = body[propertyName: "thinking"] as JObject;
                string type = thinking?["type"]?.ToString() ?? "";
                string effort = body[propertyName: "output_config"]?["effort"]?.ToString() ?? "";
                return type switch
                {
                    "adaptive" => "adaptive" + (effort.Length > 0 ? " (" + effort + ")" : ""),
                    "enabled" => "enabled (budget " + (thinking?["budget_tokens"]?.ToString() ?? "?") + ")",
                    "disabled" => "disabled",
                    "between_tools" => "between_tools",
                    _ => effort.Length > 0 ? "none, output_config.effort " + effort : "none"
                };
            }
            catch (JsonException)
            {
                return "unknown";
            }
        }

        private void RememberThinkingShape(string shape, bool asWarning, string message)
        {
            if (!RememberCapability(name: LearnedThinkingShape, value: shape)) return;

            if (asWarning) _log.Warn(message: message, tag: LogTag.Llm);
            else _log.Info(message: message, tag: LogTag.Llm);
        }

        private static string ThinkingType(Dictionary<string, object> request)
        {
            if (!request.TryGetValue(key: "thinking", value: out object value) || value == null) return "";

            return JToken.FromObject(o: value) is JObject thinking ? thinking[propertyName: "type"]?.ToString() ?? "" : "";
        }

        private static string OutputEffort(Dictionary<string, object> request)
        {
            if (!request.TryGetValue(key: "output_config", value: out object value) || value == null) return "";

            return JToken.FromObject(o: value) is JObject config ? config[propertyName: "effort"]?.ToString() ?? "" : "";
        }

        private static void RemoveOutputEffort(Dictionary<string, object> request)
        {
            if (!request.TryGetValue(key: "output_config", value: out object value) || value == null) return;

            if (!(JToken.FromObject(o: value) is JObject config)) return;

            config.Remove(propertyName: "effort");
            if (config.Count == 0) request.Remove(key: "output_config");
            else request[key: "output_config"] = config;
        }

        private static int? RequestMaxTokens(Dictionary<string, object> request)
        {
            foreach (string key in new[] { "max_tokens", "max_completion_tokens" })
                if (request.TryGetValue(key: key, value: out object value) && value != null &&
                    int.TryParse(s: Convert.ToString(value: value, provider: System.Globalization.CultureInfo.InvariantCulture),
                        result: out int tokens))
                    return tokens;

            return null;
        }

        private static string ErrorMessageOf(string body)
        {
            try
            {
                JToken message = JObject.Parse(json: body)[propertyName: "error"]?["message"];
                if (message?.Type == JTokenType.String) return message.Value<string>();
            }
            catch (JsonException)
            {
            }

            return body;
        }

        private static string Clip(string text)
        {
            string value = (text ?? "").Trim();
            return value.Length <= 200 ? value : value.Substring(startIndex: 0, length: 200) + "...";
        }
    }
}
#endif
