#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// <see cref="HttpClient"/> transport for non-WebGL players and editor tests (with
    /// <see cref="MeaiOpenAiChatClientEditorTestHooks"/>).
    /// </summary>
    public sealed class HttpClientOpenAiTransport : IOpenAiHttpTransport
    {
        public string DebugLabel => "HttpClient";

        public bool SupportsSseStreaming => true;

        /// <summary>
        /// Shared <see cref="HttpClient"/> for non-streaming requests. A single instance is reused across
        /// requests to avoid per-request socket exhaustion (a fresh <see cref="HttpClient"/> per call leaves
        /// sockets in <c>TIME_WAIT</c> and exhausts ephemeral ports under load). Per-request timeouts are
        /// enforced via a linked <see cref="CancellationTokenSource"/> instead of mutating
        /// <see cref="HttpClient.Timeout"/> (which is not thread-safe to change after first use).
        /// </summary>
        private static readonly Lazy<HttpClient> s_boundedLoopbackClient =
            new(() => CreateSharedHttpClient(bypassProxy: true));

        private static readonly Lazy<HttpClient> s_boundedExternalClient =
            new(() => CreateSharedHttpClient(bypassProxy: false));

        /// <summary>
        /// Shared <see cref="HttpClient"/> for SSE streaming requests. Streams are typically long-lived, so
        /// the client timeout is disabled and stall detection is left to the caller via cancellation.
        /// </summary>
        private static readonly Lazy<HttpClient> s_streamingLoopbackClient =
            new(() => CreateSharedHttpClient(bypassProxy: true));

        private static readonly Lazy<HttpClient> s_streamingExternalClient =
            new(() => CreateSharedHttpClient(bypassProxy: false));

        private static HttpClient CreateSharedHttpClient(bool bypassProxy)
        {
            HttpClientHandler handler = new() { AllowAutoRedirect = false };
            if (bypassProxy)
                try
                {
                    // WHY: local LLM sockets must not be routed through a system proxy or VPN filter.
                    handler.UseProxy = false;
                }
                catch
                {
                    // WHY: profiles without a writable UseProxy property retain their platform default.
                }

            return new HttpClient(handler: handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        internal static bool ShouldBypassProxy(string url)
        {
            return Uri.TryCreate(uriString: url, uriKind: UriKind.Absolute, result: out Uri uri) && uri.IsLoopback;
        }

        public async Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
            CancellationToken cancellationToken = default)
        {
            HttpClient client = GetBoundedHttpClient(url: request.Url);
            using CancellationTokenSource linkedCts =
                CreateWaitCancellation(request: request, cancellationToken: cancellationToken);

            using HttpRequestMessage httpRequest = new(method: HttpMethod.Post, requestUri: request.Url);
            httpRequest.Content = new StringContent(content: request.JsonBody ?? "", encoding: Encoding.UTF8,
                mediaType: "application/json");
            ApplyHeaders(httpRequest: httpRequest, headers: request.Headers,
                acceptEventStream: request.AcceptEventStream);

            // WHY: Mono buffers a ResponseContentRead body without the caller token, so a provider that sent
            // headers and then stalled ignored the response wait; read the body under the same token instead.
            using HttpResponseMessage response =
                await client.SendAsync(request: httpRequest, completionOption: HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken: linkedCts.Token);
            string bodyText = await ReadBodyTextAsync(content: response.Content, cancellationToken: linkedCts.Token);

            return new OpenAiHttpPostResult
            {
                StatusCode = (int)response.StatusCode,
                BodyText = bodyText ?? "",
                ResponseHeaders = CopyHeaders(response: response)
            };
        }

        public async Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
            CancellationToken cancellationToken = default)
        {
            HttpClient client = GetStreamingHttpClient(url: request.Url);

            using HttpRequestMessage httpRequest = new(method: HttpMethod.Post, requestUri: request.Url);
            httpRequest.Content = new StringContent(content: request.JsonBody ?? "", encoding: Encoding.UTF8,
                mediaType: "application/json");
            ApplyHeaders(httpRequest: httpRequest, headers: request.Headers,
                acceptEventStream: request.AcceptEventStream);

            // WHY: Response wait bounds headers; the core retains the same semantic clock while parsing the body.
            using CancellationTokenSource headerCts =
                CreateWaitCancellation(request: request, cancellationToken: cancellationToken);
            HttpResponseMessage response = await client.SendAsync(request: httpRequest,
                completionOption: HttpCompletionOption.ResponseHeadersRead,
                cancellationToken: headerCts.Token);

            int statusCode = (int)response.StatusCode;
            IReadOnlyDictionary<string, IEnumerable<string>> headers = CopyHeaders(response: response);

            if (!response.IsSuccessStatusCode)
            {
                string errBody;
                try
                {
                    errBody = await ReadBodyTextAsync(content: response.Content, cancellationToken: headerCts.Token);
                }
                finally
                {
                    response.Dispose();
                }

                return new OpenAiHttpSseOpenResult
                {
                    StatusCode = statusCode,
                    ErrorBodyText = errBody ?? "",
                    ResponseHeaders = headers
                };
            }

            Stream stream = await response.Content.ReadAsStreamAsync();
            return new OpenAiHttpSseOpenResult
            {
                StatusCode = statusCode,
                ErrorBodyText = "",
                ResponseHeaders = headers
            }.WithStreamResponse(stream: stream, response: response);
        }

        private static CancellationTokenSource CreateWaitCancellation(OpenAiHttpPostRequest request,
            CancellationToken cancellationToken)
        {
            CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            int seconds = request.ResponseWaitTimeoutSeconds > 0 ? request.ResponseWaitTimeoutSeconds : 0;
            if (request.TransportTimeoutSeconds > 0)
                seconds = seconds > 0
                    ? Math.Min(val1: seconds, val2: request.TransportTimeoutSeconds)
                    : request.TransportTimeoutSeconds;
            if (seconds > 0)
                linked.CancelAfter(delay: TimeSpan.FromSeconds(value: seconds));
            return linked;
        }

        /// <summary>
        /// Reads a response body as UTF-8 text with cancellation support. This profile has no
        /// <c>ReadAsStringAsync(CancellationToken)</c> overload, and after
        /// <see cref="HttpCompletionOption.ResponseHeadersRead"/> the body still comes from the
        /// network, so an uncancellable read could hang on a stalled backend.
        /// </summary>
        internal static async Task<string> ReadBodyTextAsync(HttpContent content,
            CancellationToken cancellationToken)
        {
            using Stream stream = await content.ReadAsStreamAsync();
            using MemoryStream buffer = new();
            await stream.CopyToAsync(destination: buffer, bufferSize: 81920, cancellationToken: cancellationToken);
            return Encoding.UTF8.GetString(bytes: buffer.ToArray());
        }

        private static void ApplyHeaders(HttpRequestMessage httpRequest,
            IReadOnlyList<KeyValuePair<string, string>> headers, bool acceptEventStream)
        {
            if (acceptEventStream)
                httpRequest.Headers.Accept.Add(
                    item: new MediaTypeWithQualityHeaderValue(mediaType: "text/event-stream"));

            if (headers == null) return;

            foreach (KeyValuePair<string, string> kv in headers)
            {
                if (string.Equals(a: kv.Key, b: "Accept", comparisonType: StringComparison.OrdinalIgnoreCase) &&
                    acceptEventStream) continue;

                httpRequest.Headers.TryAddWithoutValidation(name: kv.Key, value: kv.Value);
            }
        }

        private static Dictionary<string, IEnumerable<string>> CopyHeaders(HttpResponseMessage response)
        {
            Dictionary<string, IEnumerable<string>> d = new(comparer: StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, IEnumerable<string>> h in response.Headers) d[key: h.Key] = h.Value.ToList();

            if (response.Content?.Headers != null)
                foreach (KeyValuePair<string, IEnumerable<string>> h in response.Content.Headers)
                    d[key: h.Key] = h.Value.ToList();

            return d;
        }

        private static HttpClient GetBoundedHttpClient(string url)
        {
#if UNITY_EDITOR
            if (MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory != null)
                return MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory();
#endif
            return ShouldBypassProxy(url: url) ? s_boundedLoopbackClient.Value : s_boundedExternalClient.Value;
        }

        private static HttpClient GetStreamingHttpClient(string url)
        {
#if UNITY_EDITOR
            if (MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory != null)
                return MeaiOpenAiChatClientEditorTestHooks.HttpClientFactory();
#endif
            return ShouldBypassProxy(url: url) ? s_streamingLoopbackClient.Value : s_streamingExternalClient.Value;
        }
    }
}
#endif
