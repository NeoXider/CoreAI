#if COREAI_LLM
using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Cysharp.Threading.Tasks;


namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Unity and WebGL HTTP adapter for the portable endpoint readiness contract.</summary>
    public sealed class UnityWebRequestOpenAiReadinessProbe : ILlmEndpointReadinessProbe
    {
        private readonly ILlmConnectionHttp _http;
        private readonly bool _inBrowser;

        public UnityWebRequestOpenAiReadinessProbe() : this(http: new UnityWebRequestLlmConnectionHttp(),
#if UNITY_WEBGL && !UNITY_EDITOR
            inBrowser: true)
#else
            inBrowser: false)
#endif
        {
        }

        internal UnityWebRequestOpenAiReadinessProbe(ILlmConnectionHttp http, bool inBrowser)
        {
            _http = http ?? throw new ArgumentNullException(paramName: nameof(http));
            _inBrowser = inBrowser;
        }

        public async Task<LlmEndpointReadinessResult> ProbeAsync(
            LlmEndpointReadinessRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token1: cancellationToken, token2: CancellationToken.None);
            using IDisposable timer = deadline.CancelAfterSlim(delayTimeSpan: TimeSpan.FromSeconds(
                value: Math.Max(val1: 1, val2: request.TimeoutSeconds)), delayType: DelayType.Realtime);
            try
            {
                return await ProbeCoreAsync(request: request, cancellationToken: deadline.Token);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Failed(statusCode: 0, error: LlmEndpointReadinessPolicy.DescribeNoReply(
                    timeoutSeconds: request.TimeoutSeconds, transportError: "timed out", baseUrl: request.BaseUrl, inBrowser: _inBrowser));
            }
        }

        private async Task<LlmEndpointReadinessResult> ProbeCoreAsync(LlmEndpointReadinessRequest request,
            CancellationToken cancellationToken)
        {
            OpenAiHttpSurface protocol = OpenAiHttpSurface.For(surface: request.ApiSurface);
            string baseUrl = protocol.NormalizeBaseUrl(baseUrl: (request.BaseUrl ?? "").Trim().TrimEnd(trimChar: '/'));
            if (!Uri.TryCreate(uriString: baseUrl, uriKind: UriKind.Absolute,
                    result: out Uri baseUri) ||
                (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(value: baseUri.UserInfo) ||
                !string.IsNullOrEmpty(value: baseUri.Query) ||
                !string.IsNullOrEmpty(value: baseUri.Fragment))
                return Failed(statusCode: 0, error: "Endpoint base URL is invalid.");

            int? modelsStatus = null;
            LlmEndpointReadinessMode mode = protocol.ProbeMode(requested: request.Mode, model: request.Model);
            if (mode != LlmEndpointReadinessMode.CompletionsOnly)
            {
                LlmEndpointReadinessResult models = await SendAsync(
                    uri: BuildRoute(baseUri: baseUri, route: "models"),
                    method: "GET",
                    modelsRoute: true,
                    request: request,
                    cancellationToken: cancellationToken);
                modelsStatus = models.StatusCode;
                if (LlmEndpointReadinessPolicy.IsLocalAuthorizationFailure(status: models.StatusCode, baseUrl: baseUrl))
                    return models;
                if (mode == LlmEndpointReadinessMode.ModelsOnly)
                    return LlmEndpointReadinessPolicy.ShouldTryCompletions(modelsStatus: models.StatusCode)
                        ? new LlmEndpointReadinessResult { IsReady = true, StatusCode = models.StatusCode }
                        : models;
                if (models.IsReady) return models;
                if (!LlmEndpointReadinessPolicy.ShouldTryCompletions(modelsStatus: models.StatusCode))
                    return models.StatusCode > 0
                        ? Failed(statusCode: models.StatusCode,
                            error: LlmEndpointReadinessPolicy.DescribeSteps(modelsStatus: modelsStatus,
                                emptyBodyStatus: null, validRequestStatus: null))
                        : models;
            }

            LlmEndpointReadinessResult empty = await SendAsync(
                uri: BuildRoute(baseUri: baseUri, route: LlmEndpointReadinessPolicy.CompletionRoute(surface: request.ApiSurface)),
                method: "POST",
                modelsRoute: false,
                request: request,
                cancellationToken: cancellationToken,
                body: LlmEndpointReadinessPolicy.InitialCompletionBody(request: request));
            if (empty.IsReady) return empty;
            if (LlmEndpointReadinessPolicy.IsLocalAuthorizationFailure(status: empty.StatusCode, baseUrl: baseUrl))
                return empty;

            int? validStatus = null;
            if (request.ApiSurface is not (LlmApiSurface.Responses or LlmApiSurface.AnthropicMessages) &&
                LlmEndpointReadinessPolicy.ShouldTryValidCompletion(emptyBodyStatus: empty.StatusCode,
                    model: request.Model))
            {
                LlmEndpointReadinessResult valid = await SendAsync(
                    uri: BuildRoute(baseUri: baseUri, route: "chat/completions"),
                    method: "POST",
                    modelsRoute: false,
                    request: request,
                    cancellationToken: cancellationToken,
                    validCompletion: true, body: LlmEndpointReadinessPolicy.MinimalCompletionBody(model: request.Model));
                if (valid.IsReady) return valid;
                if (LlmEndpointReadinessPolicy.IsLocalAuthorizationFailure(status: valid.StatusCode, baseUrl: baseUrl))
                    return valid;

                validStatus = valid.StatusCode;
            }

            return empty.StatusCode > 0
                ? Failed(statusCode: validStatus ?? empty.StatusCode,
                    error: LlmEndpointReadinessPolicy.DescribeSteps(modelsStatus: modelsStatus,
                        emptyBodyStatus: empty.StatusCode, validRequestStatus: validStatus, surface: request.ApiSurface))
                : empty;
        }

        private async Task<LlmEndpointReadinessResult> SendAsync(Uri uri, string method, bool modelsRoute,
            LlmEndpointReadinessRequest request, CancellationToken cancellationToken, string body = null,
            bool validCompletion = false)
        {
            LlmConnectionHttpRequest wire = new()
            {
                Method = method, Url = uri.AbsoluteUri, TimeoutSeconds = request.TimeoutSeconds, JsonBody = body
            };
            OpenAiHttpSurface.For(surface: request.ApiSurface).ConfigureAuthentication(
                request: wire, key: request.ApiKey, browser: _inBrowser);
            LlmConnectionHttpResponse reply = await _http.SendAsync(request: wire, cancellationToken: cancellationToken);

            if (reply.StatusCode == 0)
                return Failed(statusCode: 0,
                    error: LlmEndpointReadinessPolicy.DescribeNoReply(timeoutSeconds: request.TimeoutSeconds,
                        transportError: reply.TimedOut ? "timed out" : LlmErrorPresentation.ScrubProviderError(
                            text: reply.TransportError, authorization: request.ApiKey),
                        baseUrl: request.BaseUrl, inBrowser: _inBrowser));

            bool checkedModel = !modelsRoute &&
                (validCompletion || request.ApiSurface is LlmApiSurface.Responses or LlmApiSurface.AnthropicMessages);
            bool ready = modelsRoute ? reply.StatusCode is >= 200 and < 300 :
                checkedModel ? LlmEndpointReadinessPolicy.ModelAnswered(body: reply.Body, status: reply.StatusCode,
                    surface: request.ApiSurface) : LlmEndpointReadinessPolicy.IsHandlerReached(status: reply.StatusCode);
            return ready ? new LlmEndpointReadinessResult { IsReady = true, StatusCode = reply.StatusCode, ModelVerified = checkedModel }
                : Failed(statusCode: reply.StatusCode, error: LlmErrorPresentation.ForChatTurn(
                    code: LlmErrorCode.ProviderError, detail: "", status: reply.StatusCode,
                    body: LlmErrorPresentation.ScrubProviderError(text: reply.Body, authorization: request.ApiKey),
                    localEndpoint: LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: request.BaseUrl)));
        }

        private static LlmEndpointReadinessResult Failed(int statusCode, string error)
        {
            return new LlmEndpointReadinessResult
            {
                IsReady = false,
                StatusCode = statusCode,
                Error = error ?? ""
            };
        }

        private static Uri BuildRoute(Uri baseUri, string route)
        {
            UriBuilder builder = new(uri: baseUri)
            {
                Path = baseUri.AbsolutePath.TrimEnd(trimChar: '/') + "/" + route,
                Query = "",
                Fragment = ""
            };
            return builder.Uri;
        }
    }
}
#endif
