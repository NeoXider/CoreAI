using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Infrastructure.Llm;

namespace CoreAI.Ai
{
    /// <summary>OpenAI-compatible route used to prove that an endpoint handler is reachable.</summary>
    public enum LlmEndpointReadinessMode
    {
        /// <summary>Checks <c>/models</c>, then falls back to <c>/chat/completions</c> when unsupported.</summary>
        ModelsThenCompletions = 0,

        /// <summary>Checks the completions handler directly, as required by embedded llama.cpp hosts.</summary>
        CompletionsOnly = 1,

        /// <summary>Checks the model list with no inference request. An unsupported list leaves the model unverified.</summary>
        ModelsOnly = 2
    }

    /// <summary>Portable input for an OpenAI-compatible endpoint readiness probe.</summary>
    public sealed class LlmEndpointReadinessRequest
    {
        public string BaseUrl { get; set; } = "";
        public string ApiKey { get; set; } = "";
        public int TimeoutSeconds { get; set; } = 5;
        public LlmEndpointReadinessMode Mode { get; set; }

        /// <summary>The endpoint's effective wire API after the model-list check.</summary>
        public LlmApiSurface ApiSurface { get; set; }

        /// <summary>
        /// The endpoint's model. When set, a server error to the empty completion probe is checked once more with a
        /// minimal valid request (<see cref="LlmEndpointReadinessPolicy.MinimalCompletionBody"/>), so a server that
        /// answers an invalid body with 500 (llama.cpp for a missing <c>messages</c>) is told apart from a broken one.
        /// </summary>
        public string Model { get; set; } = "";
    }

    /// <summary>Portable readiness outcome without host-specific HTTP types.</summary>
    public sealed class LlmEndpointReadinessResult
    {
        public bool IsReady { get; set; }
        public bool ModelVerified { get; set; }
        public int StatusCode { get; set; }
        public string Error { get; set; } = "";
    }

    /// <summary>Host-supplied probe for OpenAI-compatible endpoint readiness.</summary>
    public interface ILlmEndpointReadinessProbe
    {
        Task<LlmEndpointReadinessResult> ProbeAsync(
            LlmEndpointReadinessRequest request,
            CancellationToken cancellationToken = default);
    }

    /// <summary>Shared status policy used by .NET and Unity HTTP adapters.</summary>
    public static class LlmEndpointReadinessPolicy
    {
        public static string CompletionRoute(LlmApiSurface surface) =>
            OpenAiHttpSurface.For(surface: surface).CompletionRoute;

        public static string InitialCompletionBody(LlmEndpointReadinessRequest request)
        {
            OpenAiHttpSurface protocol = OpenAiHttpSurface.For(surface: request.ApiSurface);
            return request.ApiSurface is LlmApiSurface.Auto or LlmApiSurface.ChatCompletions
                ? "{}" : protocol.MinimalBody(model: request.Model, prompt: "ok", maxTokens: 16);
        }

        public static bool IsHandlerReached(long status)
        {
            return status is >= 200 and < 300 or 400 or 422;
        }

        internal static bool IsLocalAuthorizationFailure(int status, string baseUrl) =>
            status is 401 or 403 && LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: baseUrl);

        internal static bool ModelAnswered(string body, int status, LlmApiSurface surface)
        {
            return status is >= 200 and < 300 && LlmConnectionCheck.TryReadCompletion(body: body, surface: surface,
                answeredModel: out _);
        }

        public static bool ShouldTryCompletions(long modelsStatus)
        {
            return modelsStatus is 404 or 405;
        }

        /// <summary>
        /// True when an empty-body completion probe answered with a server error and a model is known: the empty
        /// body may be what failed, so one minimal valid request decides. A 5xx alone never counts as reached.
        /// </summary>
        public static bool ShouldTryValidCompletion(long emptyBodyStatus, string model)
        {
            return emptyBodyStatus >= 500 && !string.IsNullOrWhiteSpace(value: model);
        }

        /// <summary>The smallest valid chat request: one user word, one output token, no stream, no tools.</summary>
        public static string MinimalCompletionBody(string model) => OpenAiHttpSurface.For(
            surface: LlmApiSurface.ChatCompletions).MinimalBody(model: (model ?? "").Trim(), prompt: "ok", maxTokens: 1);

        /// <summary>
        /// One line that says what the probe asked and what came back, such as
        /// <c>GET /models -> 404, POST /chat/completions -> 500, POST /chat/completions (one-token request) -> 500</c>.
        /// A step that did not run is left out; 0 reads as "no answer".
        /// </summary>
        public static string DescribeSteps(int? modelsStatus, int? emptyBodyStatus, int? validRequestStatus,
            LlmApiSurface surface = LlmApiSurface.ChatCompletions)
        {
            System.Collections.Generic.List<string> steps = new();
            if (modelsStatus.HasValue) steps.Add(item: "GET /models -> " + Status(status: modelsStatus.Value));
            if (emptyBodyStatus.HasValue)
                steps.Add(item: "POST /" + CompletionRoute(surface: surface) + " -> " + Status(status: emptyBodyStatus.Value));
            if (validRequestStatus.HasValue)
                steps.Add(item: "POST /chat/completions (one-token request) -> " + Status(status: validRequestStatus.Value));
            return "Endpoint readiness probe failed: " + string.Join(separator: ", ", values: steps) + ".";
        }

        /// <summary>
        /// The probe's words when nothing could be read: no answer, a timeout, or (in a browser) an answer the browser
        /// would not expose. Never an HTTP status.
        /// </summary>
        public static string DescribeNoReply(int timeoutSeconds, string transportError, string baseUrl = "",
            bool inBrowser = true)
        {
            string error = (transportError ?? "").Trim();
            LlmConnectionProblem cause = LlmConnectionCheck.ClassifyNoReply(transportError: error, inBrowser: inBrowser);
            string address = string.IsNullOrWhiteSpace(value: baseUrl) ? "the endpoint" : baseUrl;
            return cause switch
            {
                LlmConnectionProblem.Timeout => "No reply within " + timeoutSeconds.ToString(
                    provider: System.Globalization.CultureInfo.InvariantCulture) + " s: the server is slow or unreachable.",
                LlmConnectionProblem.HostNotFound => "The address " + address + " could not be found.",
                LlmConnectionProblem.BrowserBlockedOrUnreachable => "No reply that could be read from " + address +
                    ". The browser may have hidden the reply, including a refused API key.",
                _ => LlmConnectionCheck.DescribeUnreachable(baseUrl: address, transportError: error)
            };
        }

        private static string Status(int status)
        {
            return status > 0
                ? status.ToString(provider: System.Globalization.CultureInfo.InvariantCulture)
                : "no answer";
        }
    }
}
