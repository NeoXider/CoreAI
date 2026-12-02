using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using Cysharp.Threading.Tasks;
using Microsoft.Extensions.AI;
using UnityEngine;

namespace CoreAI.Vision
{
    /// <summary>Discovers image input with a synthetic image, without taking a game screenshot.</summary>
    public sealed class VisionSelfProbe
    {
        private static readonly byte[] ProbePng = Convert.FromBase64String(s:
            "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAK0lEQVR4nO3PsQkAAAgEsd9/aR1CLJTA9eGSym4AAAAAuAE8WAAAAABApjU4afwu1uWnaAAAAABJRU5ErkJggg==");

        private static readonly Dictionary<(string Origin, string Model), bool> DefaultResults = new();
        private static readonly object CacheGate = new();

        /// <summary>Reads a default-route probe result for the current endpoint and supplied model.</summary>
        public bool TryGetCached(string modelName, out bool visionOk)
        {
            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
            return TryReadDefault(origin: settings?.ApiBaseUrl, model: modelName, visionOk: out visionOk);
        }

        internal static bool TryReadDefault(string origin, string model, out bool visionOk)
        {
            lock (CacheGate)
                return DefaultResults.TryGetValue(key: (origin ?? "", model ?? ""), value: out visionOk);
        }

        /// <summary>Probes the legacy default backend and caches definitive results.</summary>
        public async Task<bool> ProbeAsync(int timeoutSeconds = 30, CancellationToken ct = default)
        {
            CoreAISettingsAsset settings = CoreAISettingsAsset.Instance;
            LlmClientRegistry registry = ResolveRegistry();
            if (settings == null || registry == null) return false;
            ILlmClient client = registry.ResolveDefaultVisionProbeClient();
            return await ResolveDefaultAsync(client: client, origin: settings.ApiBaseUrl, model: settings.ModelName, key: settings.ApiKey,
                timeoutSeconds: timeoutSeconds, cancellationToken: ct) == true;
        }

        /// <summary>Runs detection for the selected saved endpoint and saves the result on that endpoint.</summary>
        public Task<bool?> DetectEndpointAsync(string endpointId, CancellationToken cancellationToken)
        {
            LlmClientRegistry registry = ResolveRegistry() ??
                throw new InvalidOperationException(message: "Start CoreAI before detecting endpoint vision.");
            return registry.DetectEndpointVisionAsync(endpointId: endpointId, cancellationToken: cancellationToken);
        }

        /// <summary>Detects vision for the legacy default route without replacing its explicit override.</summary>
        public async Task<VisionSupportMode> DetectAndApplyAsync(
            CoreAISettingsAsset asset, int timeoutSeconds = 30, CancellationToken ct = default)
        {
            LlmClientRegistry registry = ResolveRegistry();
            if (asset == null || registry == null) return VisionSupportMode.Auto;
            ILlmClient client = registry.ResolveDefaultVisionProbeClient();
            bool? verdict = await ResolveDefaultAsync(client: client, origin: asset.ApiBaseUrl, model: asset.ModelName, key: asset.ApiKey,
                timeoutSeconds: timeoutSeconds, cancellationToken: ct);
            return verdict == true ? VisionSupportMode.On : verdict == false ? VisionSupportMode.Off : VisionSupportMode.Auto;
        }

        internal static async UniTask<bool?> ResolveDefaultAsync(ILlmClient client, string origin, string model,
            string key, int timeoutSeconds, CancellationToken cancellationToken)
        {
            bool? known = LlmConnectionCheck.KnownModelVision(baseUrl: origin, model: model);
            if (known.HasValue) return known;
            if (TryReadDefault(origin: origin, model: model, visionOk: out bool cached)) return cached;
            bool? tested = await FetchMetadataAsync(http: CoreAiBackend.ConnectionHttp, baseUrl: origin,
                model: model, key: key, cancellationToken: cancellationToken);
            tested ??= await ProbeClientAsync(client: client, timeoutSeconds: timeoutSeconds,
                cancellationToken: cancellationToken);
            if (tested.HasValue)
                lock (CacheGate)
                    DefaultResults[(origin ?? "", model ?? "")] = tested.Value;
            return tested;
        }

        internal static async UniTask<bool?> ProbeClientAsync(ILlmClient client, int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            if (client == null) return null;
            await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
            using CancellationTokenSource deadline =
                CancellationTokenSource.CreateLinkedTokenSource(token1: cancellationToken, token2: CancellationToken.None);
            using IDisposable timer = deadline.CancelAfterSlim(delayTimeSpan: TimeSpan.FromSeconds(
                value: Math.Max(val1: 1, val2: timeoutSeconds)), delayType: DelayType.Realtime);
            try
            {
                Microsoft.Extensions.AI.ChatMessage message = new(role: ChatRole.User, contents: new List<AIContent>
                {
                    new TextContent(text: "Reply with the two colors in the image from top to bottom, separated by a space."),
                    new DataContent(data: ProbePng, mediaType: "image/png")
                });
                LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
                {
                    AgentRoleId = BuiltInAgentRoleIds.SmartChat,
                    ChatHistory = new[] { message },
                    Reasoning = new LlmReasoningOptions(effort: LlmReasoningEffort.None),
                    MaxOutputTokens = 128
                }, cancellationToken: deadline.Token).AsUniTask().AttachExternalCancellation(cancellationToken: deadline.Token);
                if (result?.Ok != true) return RejectsImageInput(error: result?.Error) ? false : null;
                if (string.IsNullOrWhiteSpace(value: result.Content)) return null;
                int green = result.Content.IndexOf(value: "green", comparisonType: StringComparison.OrdinalIgnoreCase);
                int blue = result.Content.IndexOf(value: "blue", comparisonType: StringComparison.OrdinalIgnoreCase);
                return green >= 0 && blue > green;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private static bool RejectsImageInput(string error) =>
            error != null &&
            (error.IndexOf(value: "does not support image", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
             error.IndexOf(value: "image input is not supported", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
             error.IndexOf(value: "does not support vision", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0 ||
             error.IndexOf(value: "only supports text", comparisonType: StringComparison.OrdinalIgnoreCase) >= 0);

        internal static async UniTask<bool?> FetchMetadataAsync(ILlmConnectionHttp http, string baseUrl,
            string model, string key, CancellationToken cancellationToken)
        {
            if (http == null || !Uri.TryCreate(uriString: baseUrl, uriKind: UriKind.Absolute, result: out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return null;

            string root = baseUrl.TrimEnd('/');
            string models = root + "/models";
            string info = (root.EndsWith(value: "/v1", comparisonType: StringComparison.OrdinalIgnoreCase)
                ? root.Substring(startIndex: 0, length: root.Length - 3) : root) + "/model/info";
            string[] urls = uri.IdnHost == "openrouter.ai" ? new[] { models } : new[] { models, info };
            foreach (string url in urls)
            {
                try
                {
                    await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
                    LlmConnectionHttpResponse response = await http.SendAsync(request: new LlmConnectionHttpRequest
                    {
                        Url = url, ApiKey = key, TimeoutSeconds = 3
                    }, cancellationToken: cancellationToken);
                    if (response?.StatusCode is >= 200 and < 300)
                    {
                        bool? verdict = LlmConnectionCheck.ReadModelVision(json: response.Body, model: model);
                        if (verdict.HasValue) return verdict;
                    }
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }
            }
            return null;
        }

        private static LlmClientRegistry ResolveRegistry()
        {
            CoreAILifetimeScope scope = UnityEngine.Object.FindAnyObjectByType<CoreAILifetimeScope>(
                findObjectsInactive: FindObjectsInactive.Include);
            return scope?.Container?.Resolve(type: typeof(ILlmClientRegistry)) as LlmClientRegistry;
        }
    }
}
