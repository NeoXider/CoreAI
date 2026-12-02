#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace CoreAI.Infrastructure.Llm.Gateway
{
    /// <summary>Main-thread service HTTP adapter with bounded response storage and player-loop deadline.</summary>
    public sealed class UnityWebRequestGatewayTransport : IGatewayHttpTransport
    {
        public Task<GatewayHttpResponse> SendAsync(GatewayHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            return UnityMainThreadLlmAsyncMarshaler.Instance.InvokeAsync(
                () => SendOnMainThreadAsync(request: request, cancellationToken: cancellationToken),
                cancellationToken: cancellationToken);
        }

        private static async Task<GatewayHttpResponse> SendOnMainThreadAsync(GatewayHttpRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null) throw new ArgumentNullException(paramName: nameof(request));
            if (request.MaxResponseBytes <= 0 || request.TimeoutMilliseconds <= 0)
                throw new ArgumentOutOfRangeException(paramName: nameof(request));
            cancellationToken.ThrowIfCancellationRequested();
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using CancellationTokenSource deadlineStop =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using UnityWebRequest operation = new(url: request.Url, method: request.Method);
            BoundedDownload body = new(maximum: request.MaxResponseBytes);
            operation.downloadHandler = body;
            operation.redirectLimit = 0;
            operation.timeout = Math.Max(val1: 1, val2: (int)Math.Ceiling(a: request.TimeoutMilliseconds / 1000d));
            if (request.Method == "POST")
            {
                operation.uploadHandler = new UploadHandlerRaw(data: Encoding.UTF8.GetBytes(s: request.JsonBody ?? ""));
                operation.SetRequestHeader(name: "Content-Type", value: "application/json");
            }

            foreach (KeyValuePair<string, string> header in request.Headers)
                operation.SetRequestHeader(name: header.Key, value: header.Value);
            Task complete = UnityWebRequestOpenAiTransport.AwaitCompletionAsync(
                op: operation.SendWebRequest(), uwr: operation, cancellationToken: stop.Token);
            Task deadline = UnityMainThreadLlmAsyncMarshaler.Instance.DelayAsync(
                milliseconds: request.TimeoutMilliseconds, cancellationToken: deadlineStop.Token);
            Task first = await Task.WhenAny(complete, deadline);
            if (first == deadline && !complete.IsCompleted)
            {
                stop.Cancel();
                try
                {
                    await complete;
                }
                catch (OperationCanceledException)
                {
                }

                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException(message: "Gateway service request exceeded its deadline.");
            }

            deadlineStop.Cancel();
            await complete;
            cancellationToken.ThrowIfCancellationRequested();
            if (body.Exceeded)
                throw new InvalidDataException(message: "Gateway service response exceeded its byte limit.");
            Dictionary<string, IEnumerable<string>> headers = new(comparer: StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> responseHeaders = operation.GetResponseHeaders();
            if (responseHeaders != null)
                foreach (KeyValuePair<string, string> header in responseHeaders)
                    headers[key: header.Key] = new[] { header.Value ?? "" };
            return new GatewayHttpResponse
            {
                StatusCode = operation.responseCode > 0 ? (int)operation.responseCode : 0,
                BodyText = body.ReadText(), Headers = headers
            };
        }

        private sealed class BoundedDownload : DownloadHandlerScript
        {
            private readonly int _maximum;
            private readonly MemoryStream _body = new();

            public BoundedDownload(int maximum) : base(
                preallocatedBuffer: new byte[Math.Min(val1: maximum, val2: 8192)])
            {
                _maximum = maximum;
            }

            public bool Exceeded { get; private set; }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (dataLength <= 0) return true;
                if (data == null || _body.Length + dataLength > _maximum)
                {
                    Exceeded = true;
                    return false;
                }

                _body.Write(buffer: data, offset: 0, count: dataLength);
                return true;
            }

            public string ReadText()
            {
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(
                    bytes: _body.ToArray());
            }
        }
    }
}
#endif
