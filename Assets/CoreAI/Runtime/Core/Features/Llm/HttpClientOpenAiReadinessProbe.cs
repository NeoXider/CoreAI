#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Portable <see cref="HttpClient"/> readiness adapter for ordinary .NET hosts.</summary>
    public sealed class HttpClientOpenAiReadinessProbe : ILlmEndpointReadinessProbe
    {
        private static readonly Lazy<HttpClient> s_loopbackClient =
            new(() => CreateClient(bypassProxy: true));

        private static readonly Lazy<HttpClient> s_externalClient =
            new(() => CreateClient(bypassProxy: false));

        private readonly HttpClient _client;

        public HttpClientOpenAiReadinessProbe()
        {
        }

        internal HttpClientOpenAiReadinessProbe(HttpClient client)
        {
            _client = client ?? throw new ArgumentNullException(paramName: nameof(client));
        }

        public async Task<LlmEndpointReadinessResult> ProbeAsync(
            LlmEndpointReadinessRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            OpenAiHttpSurface protocol = OpenAiHttpSurface.For(surface: request.ApiSurface);
            string baseUrl = protocol.NormalizeBaseUrl(baseUrl: (request.BaseUrl ?? "").Trim().TrimEnd(trimChar: '/'));
            if (!TryParseHttpBaseUri(value: baseUrl, uri: out Uri baseUri))
                return Failed(statusCode: 0, error: "Endpoint base URL is invalid.");

            int timeoutSeconds = Math.Max(val1: 1, val2: request.TimeoutSeconds);
            using CancellationTokenSource timeout = new(delay: TimeSpan.FromSeconds(value: timeoutSeconds));
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(token1: cancellationToken, token2: timeout.Token);

            try
            {
                int? modelsStatus = null;
                LlmEndpointReadinessMode mode = protocol.ProbeMode(requested: request.Mode, model: request.Model);
                if (mode != LlmEndpointReadinessMode.CompletionsOnly)
                {
                    LlmEndpointReadinessResult models = await SendAsync(
                        uri: BuildRoute(baseUri: baseUri, route: "models"),
                        method: HttpMethod.Get,
                        apiKey: request.ApiKey,
                        modelsRoute: true, request: request,
                        cancellationToken: linked.Token).ConfigureAwait(continueOnCapturedContext: false);
                    modelsStatus = models.StatusCode;
                    if (LlmEndpointReadinessPolicy.IsLocalAuthorizationFailure(status: models.StatusCode, baseUrl: baseUrl))
                        return models;
                    if (mode == LlmEndpointReadinessMode.ModelsOnly)
                        return LlmEndpointReadinessPolicy.ShouldTryCompletions(modelsStatus: models.StatusCode)
                            ? new LlmEndpointReadinessResult { IsReady = true, StatusCode = models.StatusCode }
                            : models;
                    if (models.IsReady ||
                        !LlmEndpointReadinessPolicy.ShouldTryCompletions(modelsStatus: models.StatusCode))
                        return models.IsReady
                            ? models
                            : Failed(statusCode: models.StatusCode,
                                error: LlmEndpointReadinessPolicy.DescribeSteps(modelsStatus: modelsStatus,
                                    emptyBodyStatus: null, validRequestStatus: null));
                }

                LlmEndpointReadinessResult empty = await SendAsync(
                    uri: BuildRoute(baseUri: baseUri, route: LlmEndpointReadinessPolicy.CompletionRoute(surface: request.ApiSurface)),
                    method: HttpMethod.Post,
                    apiKey: request.ApiKey,
                    modelsRoute: false, request: request,
                    cancellationToken: linked.Token, body: LlmEndpointReadinessPolicy.InitialCompletionBody(request: request))
                    .ConfigureAwait(continueOnCapturedContext: false);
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
                        method: HttpMethod.Post, validCompletion: true,
                        apiKey: request.ApiKey,
                        modelsRoute: false, request: request,
                        cancellationToken: linked.Token,
                        body: LlmEndpointReadinessPolicy.MinimalCompletionBody(model: request.Model))
                        .ConfigureAwait(continueOnCapturedContext: false);
                    if (valid.IsReady) return valid;
                    if (LlmEndpointReadinessPolicy.IsLocalAuthorizationFailure(status: valid.StatusCode, baseUrl: baseUrl))
                        return valid;

                    validStatus = valid.StatusCode;
                }

                return Failed(statusCode: validStatus ?? empty.StatusCode,
                    error: LlmEndpointReadinessPolicy.DescribeSteps(modelsStatus: modelsStatus,
                        emptyBodyStatus: empty.StatusCode, validRequestStatus: validStatus, surface: request.ApiSurface));
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Failed(statusCode: 0, error: LlmEndpointReadinessPolicy.DescribeNoReply(timeoutSeconds: timeoutSeconds,
                    transportError: "timed out", baseUrl: baseUrl, inBrowser: false));
            }
            catch (HttpRequestException ex)
            {
                return Failed(statusCode: 0, error: LlmEndpointReadinessPolicy.DescribeNoReply(timeoutSeconds: timeoutSeconds,
                    transportError: LlmErrorPresentation.ScrubProviderError(text: ex.Message, authorization: request.ApiKey),
                    baseUrl: baseUrl, inBrowser: false));
            }
        }

        private static bool TryParseHttpBaseUri(string value, out Uri uri)
        {
            bool valid = Uri.TryCreate(uriString: (value ?? "").TrimEnd(trimChar: '/'), uriKind: UriKind.Absolute,
                             result: out uri) &&
                         (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                         string.IsNullOrEmpty(value: uri.UserInfo) &&
                         string.IsNullOrEmpty(value: uri.Query) &&
                         string.IsNullOrEmpty(value: uri.Fragment);
            return valid;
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

        private async Task<LlmEndpointReadinessResult> SendAsync(
            Uri uri,
            HttpMethod method,
            string apiKey,
            bool modelsRoute,
            LlmEndpointReadinessRequest request,
            CancellationToken cancellationToken,
            string body = "{}", bool validCompletion = false)
        {
            using HttpRequestMessage message = new(method: method, requestUri: uri);
            if (method == HttpMethod.Post)
                message.Content =
                    new StringContent(content: body ?? "{}", encoding: Encoding.UTF8, mediaType: "application/json");

            LlmConnectionHttpRequest wire = new();
            OpenAiHttpSurface.For(surface: request.ApiSurface).ConfigureAuthentication(request: wire, key: apiKey, browser: false);
            foreach (KeyValuePair<string, string> header in wire.Headers)
                if (!string.Equals(a: header.Key, b: "Content-Type", comparisonType: StringComparison.OrdinalIgnoreCase))
                    message.Headers.TryAddWithoutValidation(name: header.Key, value: header.Value);
            if (!string.IsNullOrWhiteSpace(value: wire.ApiKey))
                message.Headers.Authorization = new AuthenticationHeaderValue(scheme: "Bearer", parameter: wire.ApiKey.Trim());

            HttpClient client = _client ?? GetSharedClient(uri: uri);
            using HttpResponseMessage response = await client.SendAsync(
                request: message,
                completionOption: HttpCompletionOption.ResponseHeadersRead,
                cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            int status = (int)response.StatusCode;
            if (LlmEndpointReadinessPolicy.IsLocalAuthorizationFailure(status: status, baseUrl: request.BaseUrl))
            {
                string providerBody = response.Content == null
                    ? ""
                    : await HttpClientOpenAiTransport.ReadBodyTextAsync(content: response.Content,
                        cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                return Failed(statusCode: status, error: LlmErrorPresentation.ForChatTurn(
                    code: LlmErrorCode.AuthExpired, detail: "", status: status, localEndpoint: true,
                    body: LlmErrorPresentation.ScrubProviderError(text: providerBody, authorization: apiKey)));
            }
            bool checkedModel = validCompletion || request.ApiSurface is LlmApiSurface.Responses or LlmApiSurface.AnthropicMessages;
            bool ready = modelsRoute ? status is >= 200 and < 300 :
                checkedModel ? status is >= 200 and < 300 && LlmEndpointReadinessPolicy.ModelAnswered(body: await HttpClientOpenAiTransport.ReadBodyTextAsync(
                    content: response.Content, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false),
                    status: status, surface: request.ApiSurface) : LlmEndpointReadinessPolicy.IsHandlerReached(status: status);
            return ready
                ? new LlmEndpointReadinessResult { IsReady = true, StatusCode = status, ModelVerified = !modelsRoute && checkedModel }
                : Failed(statusCode: status, error: $"Endpoint readiness probe failed ({status}).");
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

        private static HttpClient GetSharedClient(Uri uri)
        {
            return uri.IsLoopback ? s_loopbackClient.Value : s_externalClient.Value;
        }

        private static HttpClient CreateClient(bool bypassProxy)
        {
            HttpClientHandler handler = new();
            handler.AllowAutoRedirect = false;
            if (bypassProxy)
                try
                {
                    handler.UseProxy = false;
                }
                catch
                {
                    // WHY: runtimes without a writable proxy setting retain their platform default.
                }

            return new HttpClient(handler: handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }
}
#endif
