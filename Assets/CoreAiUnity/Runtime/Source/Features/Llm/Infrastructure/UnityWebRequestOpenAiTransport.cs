#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>
    /// WebGL-safe OpenAI HTTP chat transport (<see cref="UnityWebRequest"/>).
    /// Does not support SSE streaming; <see cref="MeaiOpenAiChatClient"/> falls back to non-stream JSON + simulated updates.
    /// </summary>
    public sealed class UnityWebRequestOpenAiTransport : IOpenAiHttpTransport
    {
        public string DebugLabel => "UnityWebRequest";

        public bool SupportsSseStreaming => false;

        public async Task<OpenAiHttpPostResult> PostNonStreamingAsync(OpenAiHttpPostRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] raw = Encoding.UTF8.GetBytes(s: request.JsonBody ?? "");
            UnityWebRequest uwr = new(url: request.Url, method: UnityWebRequest.kHttpVerbPOST);
            try
            {
                uwr.redirectLimit = 0;
                uwr.uploadHandler = new UploadHandlerRaw(data: raw);
                uwr.downloadHandler = new DownloadHandlerBuffer();
                uwr.SetRequestHeader(name: "Content-Type", value: "application/json");
                ApplyHeaders(uwr: uwr, request: request);

                int total = Math.Max(val1: 0, val2: request.TransportTimeoutSeconds);
                int wait = Math.Max(val1: 0, val2: request.ResponseWaitTimeoutSeconds);
                int t = total == 0 ? wait : wait == 0 ? total : Math.Min(val1: total, val2: wait);
                uwr.timeout = t;

                UnityWebRequestAsyncOperation op = uwr.SendWebRequest();
                await AwaitCompletionAsync(op: op, uwr: uwr, cancellationToken: cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    AbortQuietly(uwr: uwr);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                string body = uwr.downloadHandler?.text ?? "";
                Dictionary<string, IEnumerable<string>> headers = ReadResponseHeaders(uwr: uwr);
                int code = UnityWebRequestLlmConnectionHttp.ReadableStatus(responseCode: uwr.responseCode,
                    connectionError: uwr.result == UnityWebRequest.Result.ConnectionError, hasHeaders: headers.Count > 0,
                    hasBody: body.Length > 0);

                return new OpenAiHttpPostResult
                {
                    StatusCode = code > 0 ? code : MapFailureToStatus(uwr: uwr),
                    BodyText = body,
                    TransportError = code > 0 ? "" : uwr.error ?? "",
                    ResponseHeaders = headers
                };
            }
            finally
            {
                uwr.Dispose();
            }
        }

        /// <summary>
        /// Awaits the request through <see cref="UnityWebRequestAsyncOperation.completed"/> instead of
        /// polling, aborting the in-flight request when <paramref name="cancellationToken"/> fires.
        /// </summary>
        internal static async Task AwaitCompletionAsync(
            UnityWebRequestAsyncOperation op,
            UnityWebRequest uwr,
            CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> completion =
                new(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously);
            Action<AsyncOperation> onCompleted = _ => completion.TrySetResult(result: true);
            op.completed += onCompleted;
            try
            {
                if (op.isDone) completion.TrySetResult(result: true);

                // WHY: cancellation may run off-thread. Only signal there; abort on the captured Unity
                // context after await, so registration disposal never waits for a Unity callback.
                using (cancellationToken.Register(() =>
                           completion.TrySetCanceled(cancellationToken: cancellationToken)))
                {
                    await completion.Task;
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException)
            {
                AbortQuietly(uwr: uwr);
                throw;
            }
            finally
            {
                op.completed -= onCompleted;
            }
        }

        /// <summary>
        /// Copies the response headers off <paramref name="uwr"/>. Without them a <c>429</c> carries no
        /// <c>Retry-After</c> and every backoff decorator falls back to a blind delay.
        /// </summary>
        private static Dictionary<string, IEnumerable<string>> ReadResponseHeaders(UnityWebRequest uwr)
        {
            Dictionary<string, IEnumerable<string>> headers =
                new(comparer: StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> raw = uwr.GetResponseHeaders();
            if (raw == null) return headers;

            foreach (KeyValuePair<string, string> kv in raw)
                if (!string.IsNullOrEmpty(value: kv.Key))
                    headers[key: kv.Key] = new[] { kv.Value ?? "" };

            return headers;
        }

        private static void AbortQuietly(UnityWebRequest uwr)
        {
            if (uwr == null) return;

            try
            {
                uwr.Abort();
            }
            catch
            {
                // Abort() can throw if the request already completed/disposed; the subsequent
                // Dispose() in finally still runs, so swallow and proceed.
            }
        }

        public Task<OpenAiHttpSseOpenResult> OpenSseResponseStreamAsync(OpenAiHttpPostRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException(
                message:
                $"{nameof(UnityWebRequestOpenAiTransport)} does not support SSE; use non-stream completion on WebGL.");
        }

        private static void ApplyHeaders(UnityWebRequest uwr, OpenAiHttpPostRequest request)
        {
            if (request.AcceptEventStream) uwr.SetRequestHeader(name: "Accept", value: "text/event-stream");

            if (request.Headers == null) return;

            foreach (KeyValuePair<string, string> kv in request.Headers)
            {
                if (string.IsNullOrEmpty(value: kv.Key)) continue;

                uwr.SetRequestHeader(name: kv.Key, value: kv.Value ?? "");
            }
        }

        private static int MapFailureToStatus(UnityWebRequest uwr)
        {
            if (uwr.result == UnityWebRequest.Result.Success) return 200;

            return 0;
        }
    }
}
#endif
