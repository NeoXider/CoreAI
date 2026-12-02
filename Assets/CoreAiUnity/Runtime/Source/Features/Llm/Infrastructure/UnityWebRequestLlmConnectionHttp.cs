#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using UnityEngine.Networking;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// <see cref="ILlmConnectionHttp"/> over <see cref="UnityWebRequest"/>, so the connection check and the model
    /// list work in a WebGL player (which has no sockets) as in the Editor and on desktop.
    /// </summary>
    /// <remarks>
    /// WHY no redirects: a key must never follow a redirect to another host (the readiness probe's rule).
    /// </remarks>
    public sealed class UnityWebRequestLlmConnectionHttp : ILlmConnectionHttp
    {
        /// <inheritdoc />
        public async Task<LlmConnectionHttpResponse> SendAsync(LlmConnectionHttpRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));

            cancellationToken.ThrowIfCancellationRequested();
            bool post = string.Equals(a: request.Method, b: "POST", comparisonType: StringComparison.OrdinalIgnoreCase);
            using UnityWebRequest web = new(url: request.Url,
                method: post ? UnityWebRequest.kHttpVerbPOST : UnityWebRequest.kHttpVerbGET);
            web.redirectLimit = 0;
            web.downloadHandler = new DownloadHandlerBuffer();
            web.timeout = Math.Max(val1: 1, val2: request.TimeoutSeconds);
            if (post)
            {
                web.uploadHandler = new UploadHandlerRaw(data: Encoding.UTF8.GetBytes(s: request.JsonBody ?? "{}"));
                web.SetRequestHeader(name: "Content-Type", value: "application/json");
            }

            bool explicitAuthentication = false;
            if (request.Headers != null)
                foreach (KeyValuePair<string, string> header in request.Headers)
                {
                    web.SetRequestHeader(name: header.Key, value: header.Value);
                    explicitAuthentication |=
                        string.Equals(a: header.Key, b: "Authorization",
                            comparisonType: StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a: header.Key, b: "x-api-key",
                            comparisonType: StringComparison.OrdinalIgnoreCase);
                }

            if (!explicitAuthentication && !string.IsNullOrWhiteSpace(value: request.ApiKey))
                web.SetRequestHeader(name: "Authorization", value: "Bearer " + request.ApiKey.Trim());

            UnityWebRequestAsyncOperation operation = web.SendWebRequest();
            await UnityWebRequestOpenAiTransport.AwaitCompletionAsync(op: operation, uwr: web,
                cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            string body = web.downloadHandler?.text ?? "";
            int status = ReadableStatus(responseCode: web.responseCode, connectionError: web.result == UnityWebRequest.Result.ConnectionError,
                hasHeaders: web.GetResponseHeaders()?.Count > 0, hasBody: body.Length > 0);
            string error = web.error ?? "";
            string lower = error.ToLowerInvariant();
            return new LlmConnectionHttpResponse
            {
                StatusCode = status,
                Body = body,
                TransportError = status == 0 ? error : "",
                TimedOut = status == 0 && (lower.Contains(value: "timeout") || lower.Contains(value: "timed out"))
            };
        }
        internal static int ReadableStatus(long responseCode, bool connectionError, bool hasHeaders, bool hasBody)
        {
            // WHY: WebGL can represent an unreadable browser fetch as a synthetic 500.
            if (connectionError || responseCode <= 0 || (responseCode >= 500 && !hasHeaders && !hasBody)) return 0;
            return (int)responseCode;
        }
    }
}
#endif
