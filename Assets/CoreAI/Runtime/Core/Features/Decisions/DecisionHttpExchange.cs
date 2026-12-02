#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;

namespace CoreAI.Decisions
{
    /// <summary>
    /// The HTTP fields of an endpoint descriptor that a decision client needs, copied at construction so a later
    /// edit of the descriptor object cannot change a client mid-call. The credential is never stored here: it is
    /// resolved from <see cref="SecretReference"/> through the host's <see cref="ILlmEndpointSecretProvider"/> on
    /// every call and never logged.
    /// </summary>
    public sealed class DecisionHttpEndpoint
    {
        /// <summary>Transport ceiling used when the descriptor leaves its timeouts unset.</summary>
        public const int DefaultTransportTimeoutSeconds = 30;

        private readonly ILlmEndpointSecretProvider _secrets;

        /// <summary>Copies the decision-relevant fields of <paramref name="descriptor"/>.</summary>
        public DecisionHttpEndpoint(LlmEndpointDescriptor descriptor, ILlmEndpointSecretProvider secrets = null)
        {
            if (descriptor == null) throw new ArgumentNullException(paramName: nameof(descriptor));

            EndpointId = descriptor.EndpointId?.Trim() ?? "";
            BaseUrl = descriptor.BaseUrl?.Trim() ?? "";
            Model = descriptor.Model?.Trim() ?? "";
            SecretReference = descriptor.SecretReference?.Trim() ?? "";
            TransportTimeoutSeconds = Math.Max(val1: 0,
                val2: descriptor.RequestTimeoutSeconds ?? DefaultTransportTimeoutSeconds);
            ResponseWaitTimeoutSeconds =
                Math.Max(val1: 0, val2: descriptor.ResponseWaitTimeoutSeconds ?? DefaultTransportTimeoutSeconds);
            _secrets = secrets;
        }

        /// <summary>Endpoint id.</summary>
        public string EndpointId { get; }

        /// <summary>OpenAI-style base URL (normally ending in <c>/v1</c>).</summary>
        public string BaseUrl { get; }

        /// <summary>Model id sent in the body; llama.cpp ignores it.</summary>
        public string Model { get; }

        /// <summary>Host-owned lookup key of the credential; empty for keyless local servers.</summary>
        public string SecretReference { get; }

        /// <summary>Transport ceiling in seconds; the per-call deadline lives in <see cref="BudgetedDecisionClient"/>.</summary>
        public int TransportTimeoutSeconds { get; }

        /// <summary>Response wait ceiling in seconds.</summary>
        public int ResponseWaitTimeoutSeconds { get; }

        /// <summary>The credential for this call, or empty. Never log the value.</summary>
        internal string ResolveSecret()
        {
            if (SecretReference.Length == 0 || _secrets == null) return "";

            return _secrets.TryResolve(secretReference: SecretReference, secret: out string secret)
                ? secret?.Trim() ?? ""
                : "";
        }
    }

    /// <summary>One decision POST over the shared <see cref="IOpenAiHttpTransport"/>, with failures as results.</summary>
    internal static class DecisionHttpExchange
    {
        internal readonly struct Outcome
        {
            public Outcome(string body, DecisionResult failure)
            {
                Body = body ?? "";
                Failure = failure;
            }

            public string Body { get; }

            public DecisionResult Failure { get; }
        }

        internal static List<KeyValuePair<string, string>> BuildHeaders(string url, string secret)
        {
            List<KeyValuePair<string, string>> headers = new();
            if (!string.IsNullOrEmpty(value: secret))
                headers.Add(item: new KeyValuePair<string, string>(key: "Authorization", value: "Bearer " + secret));

            if ((url ?? "").IndexOf(value: "openrouter", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0)
            {
                headers.Add(item: new KeyValuePair<string, string>(key: OpenAiHttpConstants.HttpRefererHeaderName,
                    value: OpenAiHttpConstants.HttpRefererUnityUrl));
                headers.Add(item: new KeyValuePair<string, string>(key: "X-Title", value: "CoreAI"));
            }

            return headers;
        }

        internal static async Task<Outcome> PostAsync(
            IOpenAiHttpTransport transport,
            DecisionHttpEndpoint endpoint,
            string url,
            string json,
            IReadOnlyList<KeyValuePair<string, string>> headers,
            string backend,
            string secret,
            CancellationToken cancellationToken)
        {
            try
            {
                OpenAiHttpPostResult result = await transport.PostNonStreamingAsync(request: new OpenAiHttpPostRequest
                {
                    Url = url,
                    JsonBody = json,
                    AcceptEventStream = false,
                    TransportTimeoutSeconds = endpoint.TransportTimeoutSeconds,
                    ResponseWaitTimeoutSeconds = endpoint.ResponseWaitTimeoutSeconds,
                    Headers = headers
                }, cancellationToken: cancellationToken);

                if (result == null)
                    return new Outcome(body: "", failure: DecisionResult.Failure(
                        errorCode: LlmErrorCode.BackendUnavailable,
                        errorReason: DecisionErrorReasons.TransportFailed,
                        error: "The decision transport returned no result.", backend: backend));

                if (!result.IsSuccessStatusCode)
                    return new Outcome(body: "", failure: DecisionErrorMapper.FromHttpFailure(status: result.StatusCode,
                        body: result.BodyText,
                        backend: backend, secret: secret));

                return new Outcome(body: result.BodyText, failure: null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new Outcome(body: "", failure: DecisionResult.Failure(errorCode: LlmErrorCode.Timeout,
                    errorReason: DecisionErrorReasons.TransportFailed,
                    error: "The decision transport timed out.", backend: backend));
            }
            catch (LlmClientException ex)
            {
                return new Outcome(body: "", failure: DecisionResult.Failure(errorCode: ex.ErrorCode,
                    errorReason: DecisionErrorReasons.TransportFailed,
                    error: DecisionErrorMapper.Redact(text: ex.Message, secret: secret), backend: backend, usage: null,
                    httpStatus: ex.HttpStatus));
            }
            catch (Exception ex)
            {
                return new Outcome(body: "", failure: DecisionResult.Failure(errorCode: LlmErrorCode.BackendUnavailable,
                    errorReason: DecisionErrorReasons.TransportFailed,
                    error: "Decision transport failed (" + ex.GetType().Name + "): " +
                           DecisionErrorMapper.Redact(text: ex.Message, secret: secret), backend: backend));
            }
        }
    }
}
#endif
