#if COREAI_LLM && (!UNITY_WEBGL || UNITY_EDITOR)
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CoreAI.Infrastructure.Llm.Gateway
{
    /// <summary>Reusable HttpClient service transport with bounded reads and per-call cancellation.</summary>
    public sealed class HttpClientGatewayTransport : IGatewayHttpTransport, IDisposable
    {
        private readonly HttpClient _client;
        private readonly bool _ownsClient;
        private readonly CancellationTokenSource _lifetime = new();
        private int _disposed;

#if !UNITY_WEBGL || UNITY_EDITOR
        public HttpClientGatewayTransport() : this(client: new HttpClient(
                handler: new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = Timeout.InfiniteTimeSpan }, ownsClient: true)
        {
        }
#endif

        /// <summary>Injected clients must disable automatic redirects; ownership is explicit.</summary>
        public HttpClientGatewayTransport(HttpClient client, bool ownsClient = false)
        {
            _client = client ?? throw new ArgumentNullException(paramName: nameof(client));
            _ownsClient = ownsClient;
        }

        public async Task<GatewayHttpResponse> SendAsync(GatewayHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(location: ref _disposed) != 0)
                throw new ObjectDisposedException(objectName: GetType().Name);
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));
            if (request.TimeoutMilliseconds <= 0 || request.MaxResponseBytes <= 0)
                throw new ArgumentOutOfRangeException(paramName: nameof(request));
            cancellationToken.ThrowIfCancellationRequested();
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                token1: cancellationToken, token2: _lifetime.Token);
            linked.CancelAfter(millisecondsDelay: request.TimeoutMilliseconds);
            using HttpRequestMessage message = new(method: new HttpMethod(method: request.Method),
                requestUri: request.Url);
            if (request.Method == "POST")
                message.Content = new StringContent(content: request.JsonBody ?? "", encoding: Encoding.UTF8,
                    mediaType: "application/json");
            foreach (KeyValuePair<string, string> header in request.Headers)
                message.Headers.TryAddWithoutValidation(name: header.Key, value: header.Value);
            using HttpResponseMessage response = await _client.SendAsync(
                request: message, completionOption: HttpCompletionOption.ResponseHeadersRead,
                cancellationToken: linked.Token);
            if (response.RequestMessage?.RequestUri != null &&
                !Equals(objA: response.RequestMessage.RequestUri, objB: new Uri(uriString: request.Url)))
                throw new InvalidOperationException(message: "Gateway service redirects are not supported.");
            if (response.Content?.Headers.ContentLength > request.MaxResponseBytes)
                throw new InvalidDataException(message: "Gateway service response exceeded its byte limit.");
            using Stream body = response.Content == null ? Stream.Null : await response.Content.ReadAsStreamAsync();
            using MemoryStream buffer = new();
            byte[] bytes = new byte[Math.Min(val1: request.MaxResponseBytes, val2: 8192)];
            while (true)
            {
                int read = await body.ReadAsync(buffer: bytes, offset: 0, count: bytes.Length,
                    cancellationToken: linked.Token);
                if (read == 0) break;
                if (buffer.Length + read > request.MaxResponseBytes)
                    throw new InvalidDataException(message: "Gateway service response exceeded its byte limit.");
                buffer.Write(buffer: bytes, offset: 0, count: read);
            }

            Dictionary<string, IEnumerable<string>> headers = new(
                comparer: StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
                headers[key: header.Key] = new List<string>(collection: header.Value);
            return new GatewayHttpResponse
            {
                StatusCode = (int)response.StatusCode,
                BodyText =
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(
                        bytes: buffer.ToArray()),
                Headers = headers
            };
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(location1: ref _disposed, value: 1) != 0) return;
            try
            {
                _lifetime.Cancel();
            }
            finally
            {
                try
                {
                    if (_ownsClient) _client.Dispose();
                }
                finally
                {
                    _lifetime.Dispose();
                }
            }
        }
    }
}
#endif
