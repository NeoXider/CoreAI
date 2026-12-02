using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Ai
{
    /// <summary>
    /// Deterministic LLM client for EditMode/PlayMode scenarios that must not depend on a real provider.
    /// </summary>
    public sealed class ScriptedLlmClient : ILlmClient
    {
        private readonly List<ScriptedLlmRule> _rules = new();
        private string _fallback = "";

        /// <summary>Adds a rule that matches when system or user text contains the marker.</summary>
        public ScriptedLlmClient WhenContextContains(string marker, string reply)
        {
            _rules.Add(item: new ScriptedLlmRule(marker: marker, reply: reply));
            return this;
        }

        /// <summary>Configures the reply returned when none of the scripted marker rules match.</summary>
        public ScriptedLlmClient OtherwiseReply(string reply)
        {
            _fallback = reply ?? "";
            return this;
        }

        /// <inheritdoc />
        public Task<LlmCompletionResult> CompleteAsync(
            LlmCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            string reply = ResolveReply(request: request);
            return Task.FromResult(result: new LlmCompletionResult
            {
                Ok = true,
                Content = reply,
                Model = "scripted"
            });
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<LlmStreamChunk> CompleteStreamingAsync(
            LlmCompletionRequest request,
            [EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            string reply = ResolveReply(request: request);
            if (!string.IsNullOrEmpty(value: reply))
            {
                yield return new LlmStreamChunk { Text = reply, Model = "scripted" };
                await Task.Delay(millisecondsDelay: 0, cancellationToken: cancellationToken)
                    .ConfigureAwait(continueOnCapturedContext: false);
            }

            yield return new LlmStreamChunk { IsDone = true, Model = "scripted" };
        }

        private string ResolveReply(LlmCompletionRequest request)
        {
            string haystack = (request?.SystemPrompt ?? "") + "\n" + (request?.UserPayload ?? "");
            foreach (ScriptedLlmRule rule in _rules)
                if (rule.Matches(value: haystack))
                    return rule.Reply;

            return _fallback;
        }

        private readonly struct ScriptedLlmRule
        {
            private readonly string _marker;

            public ScriptedLlmRule(string marker, string reply)
            {
                _marker = marker ?? "";
                Reply = reply ?? "";
            }

            public string Reply { get; }

            public bool Matches(string value)
            {
                return string.IsNullOrEmpty(value: _marker) ||
                       (value ?? "").Contains(value: _marker, comparisonType: System.StringComparison.Ordinal);
            }
        }
    }
}
