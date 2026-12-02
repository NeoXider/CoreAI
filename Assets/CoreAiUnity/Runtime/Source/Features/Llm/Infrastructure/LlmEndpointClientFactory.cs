using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using Cysharp.Threading.Tasks;
using CoreAI.Infrastructure.Logging;
#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL && COREAI_LLM
using LLMUnity;
using UnityEngine;
#endif

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Ready client returned by an endpoint activation.</summary>
    public sealed class LlmEndpointClientActivation
    {
        public ILlmClient Client { get; set; }
        public LlmExecutionMode Mode { get; set; }

        /// <summary>
        /// Releases a host activation owned by this activation. Null means the host was already active
        /// or the backend has no host lifecycle to release.
        /// </summary>
        public Func<Task> ReleaseOwnedHostAsync { get; set; }
    }

    /// <summary>Host adapter that creates and readies endpoint-specific clients.</summary>
    public interface ILlmEndpointClientFactory
    {
        Task<LlmEndpointClientActivation> ActivateAsync(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey,
            CancellationToken cancellationToken);

        /// <summary>Recreates a previously saved client. Hosts can avoid startup network checks.</summary>
        Task<LlmEndpointClientActivation> RestoreAsync(LlmEndpointDescriptor descriptor, string sessionApiKey,
            CancellationToken cancellationToken) => ActivateAsync(descriptor: descriptor, sessionApiKey: sessionApiKey,
                cancellationToken: cancellationToken);
    }

    internal sealed class LlmEndpointReadinessException : InvalidOperationException
    {
        internal LlmEndpointReadinessException(string message, int statusCode) : base(message: message)
        {
            StatusCode = statusCode;
            IsTransient = statusCode == 0 || statusCode is 408 or 429 || statusCode >= 500;
        }

        internal int StatusCode { get; }
        internal bool IsTransient { get; }
    }

    /// <summary>Default runtime endpoint factory for HTTP, Offline, and LLMUnity backends.</summary>
    public sealed class LlmEndpointClientFactory : ILlmEndpointClientFactory
    {
        private readonly ICoreAISettings _settings;
        private readonly CoreAISettingsAsset _unitySettings;
        private readonly IGameLogger _logger;
        private readonly IAgentMemoryStore _memoryStore;
        private readonly ILlmEndpointReadinessProbe _readinessProbe;
#if COREAI_LLM
        private readonly ILlmToolChannelProbe _toolChannelProbe;
#endif

        public LlmEndpointClientFactory(
            ICoreAISettings settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore = null,
            ILlmEndpointReadinessProbe readinessProbe = null)
#if COREAI_LLM
            : this(settings: settings, logger: logger, memoryStore: memoryStore, readinessProbe: readinessProbe,
                toolChannelProbe: null)
        {
        }

        /// <param name="toolChannelProbe">
        /// The tool-channel probe for HTTP and for the local llama.cpp under LLMUnity; <c>null</c> means the
        /// standard <see cref="UnityWebRequestToolChannelProbe"/>. Tests substitute a double to check the
        /// factory's decision without a server.
        /// </param>
        public LlmEndpointClientFactory(
            ICoreAISettings settings,
            IGameLogger logger,
            IAgentMemoryStore memoryStore,
            ILlmEndpointReadinessProbe readinessProbe,
            ILlmToolChannelProbe toolChannelProbe)
#endif
        {
            _settings = settings ?? throw new ArgumentNullException(paramName: nameof(settings));
            _unitySettings = settings as CoreAISettingsAsset;
            _logger = logger ?? throw new ArgumentNullException(paramName: nameof(logger));
            _memoryStore = memoryStore;
#if !COREAI_LLM
            // WHY: without COREAI_LLM the probe implementations are absent; HTTP/LLMUnity activation throws
            // before any probe is consulted, so no default instance is required.
            _readinessProbe = readinessProbe;
#else
            _readinessProbe = readinessProbe ?? new UnityWebRequestOpenAiReadinessProbe();
            _toolChannelProbe = toolChannelProbe ?? new UnityWebRequestToolChannelProbe();
#endif
        }

        public async Task<LlmEndpointClientActivation> ActivateAsync(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (descriptor.Kind == LlmEndpointKind.HttpOpenAi && string.IsNullOrWhiteSpace(value: descriptor.Model))
                throw new ArgumentException(message: "HTTP endpoint model is required.", paramName: nameof(descriptor));

            switch (descriptor.Kind)
            {
                case LlmEndpointKind.HttpOpenAi:
#if !COREAI_LLM
                    throw new PlatformNotSupportedException(
                        "HTTP LLM endpoints are unavailable: enable the COREAI_LLM module.");
#else
                    LlmApiSurface surface = ResolveReadinessSurface(descriptor: descriptor);
                    LlmEndpointReadinessResult readiness = await EnsureReadyAsync(
                        baseUrl: LlmReasoningDialectResolver.NormalizeBaseUrl(apiBaseUrl: descriptor.BaseUrl),
                        apiKey: sessionApiKey,
                        mode: OpenAiHttpSurface.For(surface: surface).ProbeMode(
                            requested: LlmEndpointReadinessMode.ModelsOnly, model: descriptor.Model),
                        cancellationToken: cancellationToken,
                        model: descriptor.Model,
                        apiSurface: surface);
                    if (readiness.ModelVerified)
                        descriptor.RequestCompatibility?.VerifyModel(surface: surface, source: "readiness check",
                            atUtc: DateTimeOffset.UtcNow, notify: false);
                    return await BuildHttpAsync(descriptor: descriptor, sessionApiKey: sessionApiKey,
                        cancellationToken: cancellationToken, restored: false);
#endif
                case LlmEndpointKind.Offline:
                    return new LlmEndpointClientActivation
                    {
                        Client = _unitySettings != null
                            ? new OfflineLlmClient(settings: _unitySettings)
                            : new StubLlmClient(),
                        Mode = LlmExecutionMode.Offline
                    };
                case LlmEndpointKind.LlmUnity:
                    return await ActivateLlmUnityAsync(descriptor: descriptor, sessionApiKey: sessionApiKey,
                        cancellationToken: cancellationToken);
                default:
                    throw new ArgumentOutOfRangeException(paramName: nameof(descriptor.Kind));
            }
        }

        public Task<LlmEndpointClientActivation> RestoreAsync(LlmEndpointDescriptor descriptor, string sessionApiKey,
            CancellationToken cancellationToken)
        {
#if COREAI_LLM
            if (descriptor.Kind == LlmEndpointKind.HttpOpenAi)
                return BuildHttpAsync(descriptor: descriptor, sessionApiKey: sessionApiKey,
                    cancellationToken: cancellationToken, restored: true);
#endif
            return ActivateAsync(descriptor: descriptor, sessionApiKey: sessionApiKey, cancellationToken: cancellationToken);
        }

#if COREAI_LLM
        private async Task<LlmEndpointClientActivation> BuildHttpAsync(
            LlmEndpointDescriptor descriptor, string sessionApiKey, CancellationToken cancellationToken, bool restored)
        {
            OpenAiHttpOptions options =
                BuildHttpOptions(descriptor: descriptor, sessionApiKey: sessionApiKey, settings: _settings);
            LlmApiSurface surface = OpenAiApiSurfaceResolver.ResolveToolSurface(settings: options,
                isGpt62: LlmReasoningDialectResolver.IsGpt62ReasoningModel(model: options.Model));
            LlmToolChannelDecision toolChannel = await DecideToolChannelAsync(
                setting: descriptor.ToolChannel, probe: restored ? null : _toolChannelProbe,
                request: new LlmToolChannelProbeRequest
                {
                    BaseUrl = options.ApiBaseUrl,
                    ApiKey = sessionApiKey ?? "",
                    Model = options.Model,
                    ApiSurface = surface
                }, cancellationToken: cancellationToken, compatibility: options.RequestCompatibility);
            string diagnostic = LlmToolChannelLog.Format(endpointId: descriptor.EndpointId,
                displayName: descriptor.DisplayName, decision: toolChannel);
            if (toolChannel.Source == LlmToolChannelDecisionSource.ProbeInconclusive)
                _logger.LogWarning(feature: GameLogFeature.Llm, message: diagnostic);
            else
                _logger.LogInfo(feature: GameLogFeature.Llm, message: diagnostic);
            OpenAiChatLlmClient client = new(settings: options, coreSettings: _settings, logger: _logger,
                supportsNativeToolCalling: toolChannel.Native, memoryStore: _memoryStore);
            await DiscoverVisionWithIsolatedProbeAsync(descriptor: descriptor, options: options,
                supportsNativeToolCalling: toolChannel.Native, cancellationToken: cancellationToken);
            return new LlmEndpointClientActivation { Client = client, Mode = LlmExecutionMode.ClientOwnedApi };
        }

        /// <summary>
        /// The channel decision for an HTTP endpoint once the server is ready. An explicit setting costs no
        /// request; <c>Auto</c> costs a single probe with a declared tool. The probe does NOT break
        /// activation: a transport exception turns into an inconclusive outcome and the conservative text
        /// channel; only cancellation propagates upwards.
        /// </summary>
        internal static async Task<LlmToolChannelDecision> DecideToolChannelAsync(
            LlmToolChannel setting,
            ILlmToolChannelProbe probe,
            LlmToolChannelProbeRequest request,
            CancellationToken cancellationToken,
            OpenAiRequestCompatibility compatibility = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!LlmToolChannelResolution.RequiresProbe(setting: setting))
                return LlmToolChannelResolution.Resolve(setting: setting, probe: null);

            string capability = OpenAiRequestCompatibility.ToolChannelKey(surface: request.ApiSurface);
            if (compatibility?.TryGet(name: capability, value: out string remembered) == true &&
                (remembered == "native" || remembered == "text"))
                return new LlmToolChannelDecision(native: remembered == "native",
                    source: LlmToolChannelDecisionSource.Known, reason: "restored a previous tool-channel probe");
            if (probe == null) return LlmToolChannelResolution.Resolve(setting: setting, probe: null);

            LlmToolChannelProbeResult result;
            try
            {
                result = await probe.ProbeAsync(request: request, cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = LlmToolChannelProbePolicy.Classify(statusCode: 0, body: "",
                    transportError: ex.GetType().Name + ": " + LlmErrorPresentation.ScrubProviderError(text: ex.Message,
                        authorization: request.ApiKey));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (result != null)
                result.Detail = LlmErrorPresentation.ScrubProviderError(text: result.Detail, authorization: request.ApiKey);
            LlmToolChannelDecision decision = LlmToolChannelResolution.Resolve(setting: setting, probe: result);
            // WHY: the registry saves after publishing activation, outside its mutation lock.
            if (decision.Source == LlmToolChannelDecisionSource.Probe)
                compatibility?.Remember(name: capability, value: decision.ChannelName, notify: false);
            return decision;
        }

        private static async UniTask DiscoverVisionAsync(LlmEndpointDescriptor descriptor, ILlmClient client,
            IOpenAiHttpSettings options, CancellationToken cancellationToken)
        {
            if (descriptor.ResolveVision().HasValue) return;
            string identity = descriptor.GetVisionIdentity();
            bool? metadata = await Vision.VisionSelfProbe.FetchMetadataAsync(http: CoreAiBackend.ConnectionHttp,
                baseUrl: options.ApiBaseUrl, model: options.Model, key: options.ApiKey,
                cancellationToken: cancellationToken);
            bool? probe = metadata.HasValue ? null : await Vision.VisionSelfProbe.ProbeClientAsync(client: client,
                timeoutSeconds: 8, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (metadata.HasValue || probe.HasValue)
            {
                descriptor.VisionEvidenceIdentity = identity;
                descriptor.VisionMetadata = metadata;
                descriptor.VisionProbeResult = probe;
            }
        }

        private async UniTask DiscoverVisionWithIsolatedProbeAsync(
            LlmEndpointDescriptor descriptor, OpenAiHttpOptions options, bool supportsNativeToolCalling,
            CancellationToken cancellationToken)
        {
            // WHY: DiscoverVisionAsync sends a synthetic image chat through an ILlmClient, and
            // MeaiOpenAiChatClient writes RecordSurfaceResult and VerifyModel(source:"chat") to the
            // request compatibility of the settings it was built with. If that were the descriptor's
            // compatibility, an internal diagnostic would claim the model works, pre-learn Responses
            // and reasoning adjustments before the player's first turn, and survive a dirty draft edit.
            // Give the probe a snapshot compatibility so it sees the same surface as user turns but
            // none of its writes reach the persisted descriptor; the returned client keeps the real one.
            if (descriptor.ResolveVision().HasValue) return;
            OpenAiHttpOptions probeOptions = OpenAiHttpOptions.From(source: options);
            probeOptions.RequestCompatibility =
                options.RequestCompatibility?.Copy() ?? new OpenAiRequestCompatibility();
            using MeaiLlmClient probeClient = MeaiLlmClient.CreateHttp(openAiSettings: probeOptions,
                settings: _settings, logger: _logger, supportsNativeToolCalling: supportsNativeToolCalling,
                memoryStore: null);
            await DiscoverVisionAsync(descriptor: descriptor, client: probeClient, options: probeOptions,
                cancellationToken: cancellationToken);
        }

        internal static OpenAiHttpOptions BuildHttpOptions(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey,
            ICoreAISettings settings)
        {
            if (string.IsNullOrWhiteSpace(value: descriptor.Model))
                throw new ArgumentException(message: "HTTP endpoint model is required.", paramName: nameof(descriptor));

            int httpTimeout = descriptor.RequestTimeoutSeconds ?? (settings is CoreAISettingsAsset unitySettings
                ? unitySettings.EffectiveHttpRequestTimeoutSeconds
                : settings.LlmRequestTimeoutSeconds <= 0f
                    ? 0
                    : Math.Max(val1: 1, val2: (int)Math.Ceiling(a: settings.LlmRequestTimeoutSeconds)));

            // WHY: descriptor-level behavior settings (max tokens, reasoning, extra body) must survive
            // a switch from the legacy backend to a runtime endpoint, otherwise the same model silently
            // changes behavior after routing.
            return new OpenAiHttpOptions
            {
                UseOpenAiCompatibleHttp = true,
                ExecutionMode = LlmExecutionMode.ClientOwnedApi,
                ApiBaseUrl = LlmReasoningDialectResolver.NormalizeBaseUrl(apiBaseUrl: descriptor.BaseUrl),
                ApiKey = sessionApiKey ?? "",
                Model = descriptor.Model.Trim(),
                VisionSupportResolver = () => descriptor.ResolveVision() == true,
                RequestTimeoutSeconds = httpTimeout,
                ResponseWaitTimeoutSeconds = descriptor.ResponseWaitTimeoutSeconds ??
                                             Math.Max(val1: 0,
                                                 val2: (int)Math.Ceiling(a: settings.LlmResponseWaitTimeoutSeconds)),
                Temperature = descriptor.Temperature ?? settings.Temperature,
                OverrideTemperature = descriptor.Temperature.HasValue,
                MaxTokens = Math.Max(val1: 0, val2: descriptor.MaxTokens),
                OverrideMaxTokens = descriptor.OverrideMaxTokens || descriptor.MaxTokens > 0,
                ReasoningEffort = LlmReasoningDialectResolver.ResolveEffort(effort: descriptor.ReasoningEffort,
                    legacyMode: descriptor.ReasoningMode, inherited: settings.ReasoningEffort),
                ReasoningDialect = descriptor.Kind == LlmEndpointKind.LlmUnity &&
                                   descriptor.ReasoningDialect == LlmReasoningDialect.Auto
                    ? LlmReasoningDialect.QwenTemplate
                    : descriptor.ReasoningDialect,
                ReasoningMode = descriptor.ReasoningMode,
                ApiSurface = descriptor.ApiSurface,
                RequestCompatibility = descriptor.RequestCompatibility,
                ManagedToolChannel = descriptor.Kind == LlmEndpointKind.HttpOpenAi && descriptor.RequestCompatibility != null
                    ? descriptor.ToolChannel : (LlmToolChannel?)null,

                DeclaredApiSurface = descriptor.DeclaredApiSurface,
                AnthropicPromptCache = descriptor.AnthropicPromptCache,
                ThinkingBudgetTokens = Math.Max(val1: 0, val2: descriptor.ThinkingBudgetTokens),
                ExtraBodyJson = descriptor.ExtraBodyJson ?? ""
            };
        }

        /// <summary>Shapes a local server request using its endpoint descriptor and resolved host address.</summary>
        internal static OpenAiHttpOptions BuildLlmUnityHttpOptions(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey,
            ICoreAISettings settings,
            int port,
            string modelName)
        {
            LlmEndpointDescriptor resolved = FileLlmEndpointRegistryStore.CloneDescriptor(source: descriptor);
            resolved.BaseUrl = $"http://localhost:{port}/v1";
            resolved.Model = modelName;
            OpenAiHttpOptions options = BuildHttpOptions(descriptor: resolved, sessionApiKey: sessionApiKey,
                settings: settings);
            options.VisionSupportResolver = () => descriptor.ResolveVision() == true;
            return options;
        }
#endif

#if !UNITY_WEBGL || UNITY_EDITOR
        internal static string FingerprintLocalModel(string path)
        {
            if (string.IsNullOrWhiteSpace(value: path)) return "";
            try
            {
                FileInfo file = new(fileName: path);
                if (!file.Exists) return path;
                using FileStream stream = file.OpenRead();
                using System.Security.Cryptography.SHA256 hash = System.Security.Cryptography.SHA256.Create();
                const int sampleSize = 4096;
                byte[] sample = new byte[sampleSize * 3];
                long last = Math.Max(val1: 0, val2: stream.Length - sampleSize);
                // WHY: the bounded read detects replaced weights without another full GGUF scan at startup.
                for (int i = 0; i < 3; i++)
                {
                    stream.Position = i * (last / 2);
                    stream.Read(sample, i * sampleSize, sampleSize);
                }
                return $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{Convert.ToBase64String(inArray: hash.ComputeHash(buffer: sample))}";
            }
            catch (IOException)
            {
                return path;
            }
            catch (UnauthorizedAccessException)
            {
                return path;
            }
        }
#endif

        private async Task<LlmEndpointClientActivation> ActivateLlmUnityAsync(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey,
            CancellationToken cancellationToken)
        {
#if !COREAI_HAS_LLMUNITY || UNITY_WEBGL || !COREAI_LLM
            await Task.Yield();
#if UNITY_WEBGL
            throw new PlatformNotSupportedException(
                message: LocalModelPlatformSupport.GetUnavailableMessage(platform: UnityEngine.Application.platform));
#else
            throw new PlatformNotSupportedException(LocalModelPlatformSupport.IntegrationUnavailableMessage);
#endif
#else
            if (!LocalModelPlatformSupport.IsSupported(Application.platform))
            {
                throw new PlatformNotSupportedException(
                    LocalModelPlatformSupport.GetUnavailableMessage(Application.platform));
            }

            LLMAgent agent = ResolveAgent(descriptor.UnityAgentName);
            if (agent == null)
            {
                throw new InvalidOperationException("LLMUnity endpoint has no matching LLMAgent.");
            }

            await LlmUnityActivationCoordinator.WaitAsync(agent, cancellationToken);
            try
            {
                return await ActivateOwnedLlmUnityAsync(descriptor, sessionApiKey, cancellationToken, agent);
            }
            finally
            {
                LlmUnityActivationCoordinator.Release(agent);
            }
#endif
        }

#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL && COREAI_LLM
        private async Task<LlmEndpointClientActivation> ActivateOwnedLlmUnityAsync(
            LlmEndpointDescriptor descriptor,
            string sessionApiKey,
            CancellationToken cancellationToken,
            LLMAgent agent)
        {
            LLM llm = agent.llm != null ? agent.llm : agent.GetComponent<LLM>();
            if (llm == null)
            {
                throw new InvalidOperationException("LLMUnity endpoint agent has no LLM host.");
            }

            string model = string.IsNullOrWhiteSpace(descriptor.LocalModelPath)
                ? descriptor.Model?.Trim()
                : descriptor.LocalModelPath.Trim();
            int requestedPort = descriptor.Port > 0 ? descriptor.Port : llm.port;
            LlmUnityActivationLogContext logContext = new(
                descriptor.EndpointId,
                descriptor.DisplayName,
                model,
                agent.gameObject.name,
                requestedPort);
            bool ownsHostActivation = !agent.gameObject.activeInHierarchy;
            if (ownsHostActivation && agent.gameObject.activeSelf)
            {
                throw new InvalidOperationException(
                    "LLMUnity endpoint agent is inactive through its parent. CoreAI only activates the exact host " +
                    "GameObject and never takes ownership of an external parent hierarchy.");
            }

            bool fingerprintChanged = !NativeConfigurationMatches(llm, descriptor, model);
            if (fingerprintChanged)
            {
                if (!ownsHostActivation)
                {
                    throw new InvalidOperationException(
                        "Cannot reconfigure an already-active LLMUnity host without racing native startup or " +
                        "interrupting published requests. Configure an inactive exact LLMAgent, or use a different " +
                        "LLMAgent name and port for zero-downtime switching.");
                }
            }

            Func<Task> releaseOwnedHostAsync;
            if (ownsHostActivation)
            {
                bool requiresManualRestart = LlmUnityOwnedHostLeases.RequiresManualRestart(agent);
                ApplyNativeConfiguration(llm, descriptor, model);
                agent.gameObject.SetActive(true);
                if (!agent.gameObject.activeInHierarchy)
                {
                    agent.gameObject.SetActive(false);
                    throw new InvalidOperationException("LLMUnity endpoint host could not be activated.");
                }

                if (requiresManualRestart)
                {
                    llm.Awake();
                }
            }

            releaseOwnedHostAsync = LlmUnityOwnedHostLeases.Acquire(agent, llm, ownsHostActivation);

            try
            {
                if (!llm.started)
                {
                    long nativeStart = LlmUnityActivationLog.StartTimer();
                    _logger.LogInfo(GameLogFeature.Llm, LlmUnityActivationLog.NativeStarted(logContext));
                    try
                    {
                        await WaitUntilReadyAsync(llm, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!llm.started || llm.failed)
                        {
                            throw new InvalidOperationException("LLMUnity failed to reach native readiness.");
                        }

                        _logger.LogInfo(
                            GameLogFeature.Llm,
                            LlmUnityActivationLog.NativeSucceeded(
                                logContext,
                                LlmUnityActivationLog.ElapsedMilliseconds(nativeStart)));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            GameLogFeature.Llm,
                            LlmUnityActivationLog.NativeFailed(
                                logContext,
                                LlmUnityActivationLog.ElapsedMilliseconds(nativeStart),
                                ex));
                        throw;
                    }
                }

                if (!llm.started || llm.failed)
                {
                    throw new InvalidOperationException("LLMUnity failed to reach native readiness.");
                }

                int port = descriptor.Port > 0 ? descriptor.Port : llm.port;
                string modelName = string.IsNullOrWhiteSpace(descriptor.Model)
                    ? Path.GetFileName(llm.model)
                    : descriptor.Model.Trim();
                string loadedModelPath = llm.model;
                await UniTask.SwitchToThreadPool();
                string modelFingerprint = FingerprintLocalModel(path: loadedModelPath);
                await UniTask.SwitchToMainThread(cancellationToken: cancellationToken);
                descriptor.UpdateVisionLocalModelFingerprint(fingerprint: modelFingerprint);
                IOpenAiHttpSettings http = BuildLlmUnityHttpOptions(
                    descriptor, sessionApiKey, _settings, port, modelName);
                long readinessStart = LlmUnityActivationLog.StartTimer();
                _logger.LogInfo(GameLogFeature.Llm, LlmUnityActivationLog.ReadinessStarted(logContext));
                try
                {
                    await EnsureReadyAsync(
                        http.ApiBaseUrl,
                        sessionApiKey,
                        LlmEndpointReadinessMode.CompletionsOnly,
                        cancellationToken);
                    _logger.LogInfo(
                        GameLogFeature.Llm,
                        LlmUnityActivationLog.ReadinessSucceeded(
                            logContext,
                            LlmUnityActivationLog.ElapsedMilliseconds(readinessStart)));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        GameLogFeature.Llm,
                        LlmUnityActivationLog.ReadinessFailed(
                            logContext,
                            LlmUnityActivationLog.ElapsedMilliseconds(readinessStart),
                            ex));
                    throw;
                }

                // WHY: llama.cpp DOES have a tool channel - native tool_calls on its OpenAI route, provided
                // the server was started with a jinja template; without jinja the server rejects `tools`
                // with the error "tools param requires --jinja flag". LLMUnity's LLM component starts the
                // server as StartServer(host, port, apiKey) - no arguments can be passed - so the answer
                // depends on the LlamaLib build rather than on us: v2.0.5, bundled with LLMUnity 3.0.3,
                // turns jinja on by default (verified by a live run on 2026-09-06). This used to be a
                // hardcoded `false` with the comment "llama.cpp has no channel" - and the local endpoint
                // silently got prose parsing instead of the native channel. Now the configuration declares
                // the channel, and under Auto the probe establishes it; the result and the reason are
                // written to the log below.
                LlmToolChannelDecision toolChannel = await DecideToolChannelAsync(
                    descriptor.ToolChannel,
                    _toolChannelProbe,
                    new LlmToolChannelProbeRequest
                    {
                        BaseUrl = http.ApiBaseUrl,
                        ApiKey = sessionApiKey ?? "",
                        Model = modelName
                    },
                    cancellationToken);
                string toolChannelLine = LlmUnityActivationLog.ToolChannel(logContext, toolChannel);
                if (toolChannel.Source == LlmToolChannelDecisionSource.ProbeInconclusive)
                {
                    _logger.LogWarning(GameLogFeature.Llm, toolChannelLine);
                }
                else
                {
                    _logger.LogInfo(GameLogFeature.Llm, toolChannelLine);
                }

                OpenAiChatLlmClient client = new(settings: http, coreSettings: _settings, logger: _logger,
                    supportsNativeToolCalling: toolChannel.Native, memoryStore: _memoryStore);
                await DiscoverVisionWithIsolatedProbeAsync(descriptor: descriptor, options: http,
                    supportsNativeToolCalling: toolChannel.Native, cancellationToken: cancellationToken);
                return new LlmEndpointClientActivation
                {
                    Client = client,
                    Mode = LlmExecutionMode.LocalModel,
                    ReleaseOwnedHostAsync = releaseOwnedHostAsync
                };
            }
            catch
            {
                if (releaseOwnedHostAsync != null)
                {
                    _ = releaseOwnedHostAsync();
                }

                throw;
            }
        }

        private static async Task WaitUntilReadyAsync(LLM llm, CancellationToken cancellationToken)
        {
            // WHY: an await-based wait instead of a Task.Yield poll — polling hot-spins a thread-pool
            // worker for the whole native model load when resumed off the Unity main thread.
            Task readiness = llm.WaitUntilReady();
            if (cancellationToken.CanBeCanceled && !readiness.IsCompleted)
            {
                TaskCompletionSource<bool> cancelled = new(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => cancelled.TrySetResult(true));
                await Task.WhenAny(readiness, cancelled.Task);
                cancellationToken.ThrowIfCancellationRequested();
            }

            await readiness;
            cancellationToken.ThrowIfCancellationRequested();
        }

        internal static bool NativeConfigurationMatches(
            LLM llm,
            LlmEndpointDescriptor descriptor,
            string model)
        {
            return (string.IsNullOrWhiteSpace(model) ||
                    string.Equals(llm.model ?? "", model, StringComparison.Ordinal)) &&
                   (descriptor.Port <= 0 || llm.port == descriptor.Port) &&
                   llm.numGPULayers == descriptor.GpuLayers &&
                   llm.flashAttention == descriptor.FlashAttention &&
                   llm.parallelPrompts == Math.Max(1, descriptor.ParallelSlots) &&
                   llm.contextSize == Math.Max(256, descriptor.ContextWindowTokens);
        }

        internal static void ApplyNativeConfiguration(
            LLM llm,
            LlmEndpointDescriptor descriptor,
            string model)
        {
            llm.remote = true;
            if (descriptor.Port > 0)
            {
                llm.port = descriptor.Port;
            }

            llm.numGPULayers = descriptor.GpuLayers;
            llm.flashAttention = descriptor.FlashAttention;
            llm.parallelPrompts = Math.Max(1, descriptor.ParallelSlots);
            llm.contextSize = Math.Max(256, descriptor.ContextWindowTokens);
            if (!string.IsNullOrWhiteSpace(model))
            {
                llm.SetModel(model);
            }
        }
#endif

#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL && COREAI_LLM
        private static LLMAgent ResolveAgent(string name)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                string exactName = name.Trim();
                LLMAgent[] namedAgents = UnityEngine.Object.FindObjectsByType<LLMAgent>(
                    FindObjectsInactive.Include,
                    FindObjectsSortMode.None);
                LLMAgent match = null;
                foreach (LLMAgent candidate in namedAgents)
                {
                    if (!string.Equals(candidate.gameObject.name, exactName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (match != null)
                    {
                        return null;
                    }

                    match = candidate;
                }

                return match;
            }

            LLMAgent[] agents = UnityEngine.Object.FindObjectsByType<LLMAgent>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            return agents.Length == 1 ? agents[0] : null;
        }
#endif

        internal static LlmApiSurface ResolveReadinessSurface(LlmEndpointDescriptor descriptor)
        {
            return OpenAiApiSurfaceResolver.ResolveEndpoint(setting: descriptor.ApiSurface,
                declaredSurface: descriptor.DeclaredApiSurface,
                compatibility: descriptor.RequestCompatibility);
        }

#if COREAI_LLM
        /// <summary>Total timeout for the endpoint readiness check.</summary>
        internal const int ReadinessTimeoutSeconds = 20;

        private async Task<LlmEndpointReadinessResult> EnsureReadyAsync(
            string baseUrl,
            string apiKey,
            LlmEndpointReadinessMode mode,
            CancellationToken cancellationToken,
            string model = "",
            LlmApiSurface apiSurface = LlmApiSurface.ChatCompletions)
        {
            LlmEndpointReadinessResult result = await _readinessProbe.ProbeAsync(
                request: new LlmEndpointReadinessRequest
                {
                    BaseUrl = OpenAiHttpSurface.For(surface: apiSurface).NormalizeBaseUrl(baseUrl: baseUrl ?? ""),
                    ApiKey = apiKey ?? "",
                    // WHY 20 s and not 5: a slow or VPN'd connection to a cloud API, or a local model still loading,
                    // took longer than 5 s and the endpoint failed before the player's first message.
                    TimeoutSeconds = ReadinessTimeoutSeconds,
                    Mode = mode,
                    Model = model ?? "",
                    ApiSurface = apiSurface
                },
                cancellationToken: cancellationToken);
            if (!result.IsReady)
                throw new LlmEndpointReadinessException(
                    message: result.StatusCode is 401 or 403 && !LlmProviderTemplateCatalog.IsLocalAddress(baseUrl: baseUrl)
                        ? LlmErrorPresentation.DescribeAuthorizationRefusal(subject: "The server", status: result.StatusCode,
                            keySent: !string.IsNullOrWhiteSpace(value: apiKey))
                        : string.IsNullOrWhiteSpace(value: result.Error)
                            ? $"Endpoint readiness probe failed ({result.StatusCode})."
                            : result.Error,
                    statusCode: result.StatusCode);
            return result;
        }
#endif
    }

#if COREAI_HAS_LLMUNITY && !UNITY_WEBGL && COREAI_LLM
    internal static class LlmUnityActivationCoordinator
    {
        private static readonly ConditionalWeakTable<LLMAgent, SemaphoreSlim> Gates = new();

        public static Task WaitAsync(LLMAgent agent, CancellationToken cancellationToken)
        {
            return Gates.GetValue(agent, _ => new SemaphoreSlim(1, 1)).WaitAsync(cancellationToken);
        }

        public static void Release(LLMAgent agent)
        {
            Gates.GetValue(agent, _ => new SemaphoreSlim(1, 1)).Release();
        }
    }

    internal static class LlmUnityOwnedHostLeases
    {
        private sealed class LeaseState
        {
            public int Count;
            public bool RestartRequired;
            public bool Cleaning;
        }

        private static readonly object Gate = new();
        private static readonly ConditionalWeakTable<LLMAgent, LeaseState> States = new();

        public static bool RequiresManualRestart(LLMAgent agent)
        {
            lock (Gate)
            {
                return States.TryGetValue(agent, out LeaseState state) &&
                       state.Count == 0 && !state.Cleaning && state.RestartRequired;
            }
        }

        public static Func<Task> Acquire(LLMAgent agent, LLM llm, bool newlyActivatedByCoreAi)
        {
            lock (Gate)
            {
                if (!States.TryGetValue(agent, out LeaseState state))
                {
                    if (!newlyActivatedByCoreAi)
                    {
                        return null;
                    }

                    state = States.GetValue(agent, _ => new LeaseState());
                }
                else if (!newlyActivatedByCoreAi && state.Count == 0 && !state.Cleaning)
                {
                    States.Remove(agent);
                    return null;
                }

                state.Count++;
                state.RestartRequired = false;
            }

            int released = 0;
            return async () =>
            {
                if (Interlocked.Exchange(ref released, 1) != 0)
                {
                    return;
                }

                LeaseState ownedState;
                lock (Gate)
                {
                    if (!States.TryGetValue(agent, out ownedState))
                    {
                        return;
                    }

                    ownedState.Count--;
                    if (ownedState.Count > 0)
                    {
                        return;
                    }

                    ownedState.Cleaning = true;
                }

                if (agent != null)
                {
                    try
                    {
                        await llm.WaitUntilReady();
                    }
                    catch
                    {
                    }

                    bool deactivate;
                    lock (Gate)
                    {
                        deactivate = ownedState.Count == 0;
                        ownedState.Cleaning = false;
                        ownedState.RestartRequired = deactivate;
                    }

                    if (deactivate)
                    {
                        llm.Destroy();
                        agent.gameObject.SetActive(false);
                    }
                }
            };
        }
    }
#endif

    internal readonly struct LlmUnityActivationLogContext
    {
        public LlmUnityActivationLogContext(
            string endpointId,
            string displayName,
            string model,
            string agentName,
            int port)
        {
            EndpointId = endpointId;
            DisplayName = displayName;
            Model = model;
            AgentName = agentName;
            Port = port;
        }

        public string EndpointId { get; }
        public string DisplayName { get; }
        public string Model { get; }
        public string AgentName { get; }
        public int Port { get; }
    }

    internal static class LlmUnityActivationLog
    {
        public static long StartTimer()
        {
            return Stopwatch.GetTimestamp();
        }

        public static long ElapsedMilliseconds(long startTimestamp)
        {
            double ticks = Stopwatch.GetTimestamp() - startTimestamp;
            return Math.Max(val1: 0L, val2: (long)Math.Round(a: ticks * 1000d / Stopwatch.Frequency));
        }

        public static string NativeStarted(LlmUnityActivationLogContext context)
        {
            return Format(phase: "native_startup", status: "started", context: context, durationMs: null, error: null);
        }

        public static string NativeSucceeded(LlmUnityActivationLogContext context, long durationMs)
        {
            return Format(phase: "native_startup", status: "succeeded", context: context, durationMs: durationMs,
                error: null);
        }

        public static string NativeFailed(
            LlmUnityActivationLogContext context,
            long durationMs,
            Exception error)
        {
            return Format(phase: "native_startup", status: "failed", context: context, durationMs: durationMs,
                error: error);
        }

        public static string ReadinessStarted(LlmUnityActivationLogContext context)
        {
            return Format(phase: "http_readiness", status: "started", context: context, durationMs: null, error: null);
        }

        public static string ReadinessSucceeded(LlmUnityActivationLogContext context, long durationMs)
        {
            return Format(phase: "http_readiness", status: "succeeded", context: context, durationMs: durationMs,
                error: null);
        }

        public static string ReadinessFailed(
            LlmUnityActivationLogContext context,
            long durationMs,
            Exception error)
        {
            return Format(phase: "http_readiness", status: "failed", context: context, durationMs: durationMs,
                error: error);
        }

#if COREAI_LLM
        /// <summary>The chosen tool channel and the reason for it - in the same line format as the other phases.</summary>
        public static string ToolChannel(LlmUnityActivationLogContext context, LlmToolChannelDecision decision)
        {
            return Format(phase: "tool_channel", status: decision.ChannelName, context: context, durationMs: null,
                       error: null) +
                   " reason=\"" + Safe(value: decision.Reason) + "\"";
        }
#endif

        private static string Format(
            string phase,
            string status,
            LlmUnityActivationLogContext context,
            long? durationMs,
            Exception error)
        {
            string message =
                "[CoreAI.LLMUnity] phase=" + phase +
                " status=" + status +
                " endpointId=\"" + Safe(value: context.EndpointId) + "\"" +
                " endpoint=\"" + Safe(value: context.DisplayName) + "\"" +
                " model=\"" + SafeModel(value: context.Model) + "\"" +
                " agent=\"" + Safe(value: context.AgentName) + "\"" +
                " port=" + context.Port.ToString(provider: CultureInfo.InvariantCulture);
            if (durationMs.HasValue)
                message += " durationMs=" + durationMs.Value.ToString(provider: CultureInfo.InvariantCulture);

            if (error != null)
                message +=
                    " errorType=\"" + Safe(value: error.GetType().Name) + "\"" +
                    " error=\"" + SafeError(value: error.Message, model: context.Model) + "\"";

            return message;
        }

        private static string SafeModel(string value)
        {
            string safe = Safe(value: value);
            int separator = Math.Max(val1: safe.LastIndexOf(value: '/'), val2: safe.LastIndexOf(value: '\\'));
            return separator >= 0 && separator + 1 < safe.Length ? safe.Substring(startIndex: separator + 1) : safe;
        }

        private static string SafeError(string value, string model)
        {
            string safe = Safe(value: value);
            string modelPath = Safe(value: model);
            if (!string.IsNullOrWhiteSpace(value: modelPath))
                safe = safe.Replace(oldValue: modelPath, newValue: SafeModel(value: model));

            return safe;
        }

        private static string Safe(string value)
        {
            return (value ?? "")
                .Trim()
                .Replace(oldChar: '\r', newChar: ' ')
                .Replace(oldChar: '\n', newChar: ' ')
                .Replace(oldChar: '\t', newChar: ' ')
                .Replace(oldChar: '"', newChar: '\'');
        }
    }
}
