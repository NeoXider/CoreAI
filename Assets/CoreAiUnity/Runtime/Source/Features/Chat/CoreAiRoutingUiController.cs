using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.ChatOverlay;
using CoreAI.Infrastructure.Llm;

namespace CoreAI.Chat
{
    /// <summary>Persistence and activation outcome of an endpoint save operation.</summary>
    public enum CoreAiRoutingUiSaveStatus
    {
        NotSaved = 0,
        SavedAndReady = 1,
        SavedActivationFailed = 2,
        SavedUnverified = 3
    }

    /// <summary>Result returned by an endpoint-management UI operation.</summary>
    public readonly struct CoreAiRoutingUiResult
    {
        public CoreAiRoutingUiResult(
            bool ok,
            string message = "",
            LlmEndpointSnapshot endpoint = null,
            CoreAiRoutingUiSaveStatus? saveStatus = null)
        {
            Ok = ok;
            Message = message ?? "";
            Endpoint = endpoint;
            SaveStatus = saveStatus ?? (ok
                ? CoreAiRoutingUiSaveStatus.SavedAndReady
                : CoreAiRoutingUiSaveStatus.NotSaved);
        }

        public bool Ok { get; }
        public string Message { get; }
        public LlmEndpointSnapshot Endpoint { get; }
        public CoreAiRoutingUiSaveStatus SaveStatus { get; }
    }

    /// <summary>
    /// Optional adapter between the built-in Hub/Chat UI and a runtime endpoint registry.
    /// Session API keys are write-only and must never be returned by this interface.
    /// </summary>
    public interface ICoreAiRoutingUiController
    {
        event Action Changed;

        IReadOnlyList<LlmEndpointSnapshot> GetEndpoints();
        IReadOnlyList<LlmRuntimeProfile> GetProfiles();
        string GetProfileForRole(string roleId);
        string GetRoleProfileOverride(string roleId) => GetProfileForRole(roleId: roleId);
        CoreAiRoutingUiResult AssignProfileToRole(string roleId, string profileId);
        CoreAiRoutingUiResult SetProfileThinking(string profileId, LlmReasoningEffort effort) =>
            new(ok: false, message: "This host does not support editing profile Thinking.");

        Task<CoreAiRoutingUiResult> SaveEndpointAsync(
            LlmEndpointDescriptor endpoint,
            string sessionApiKey,
            CancellationToken cancellationToken = default);

        Task<CoreAiRoutingUiResult> RemoveEndpointAsync(
            string endpointId,
            CancellationToken cancellationToken = default);
    }

    /// <summary>Optional session credential access, excluded from endpoint snapshots and exports.</summary>
    public interface ICoreAiCredentialUiController
    {
        string GetKey(string endpointId);
        bool HasKey(string endpointId) => !string.IsNullOrEmpty(value: GetKey(endpointId: endpointId));
        void SetRemember(string endpointId, bool remember) { }
        CoreAiRoutingUiResult ForgetKey(string endpointId);
    }

    /// <summary>Read-only tests of a draft, with host credentials handled inside the host.</summary>
    public interface ICoreAiEndpointProbeUiController
    {
        Task<LlmConnectionCheckResult> TestEndpointAsync(LlmEndpointDescriptor endpoint, string playerKey,
            int timeoutSeconds, CancellationToken cancellationToken);
    }

    /// <summary>Player endpoint setup and the effective route used for the next chat turn.</summary>
    public interface ICoreAiPlayerEndpointUiController
    {
        Task<CoreAiRoutingUiResult> SavePlayerEndpointAsync(LlmEndpointDescriptor endpoint, string sessionApiKey,
            bool rememberKey, bool useForChat, CancellationToken cancellationToken = default);
        CoreAiRoutingUiResult SelectPlayerEndpoint(string endpointId);
        CoreAiRoutingUiResult SelectRoleEndpoint(string roleId, string endpointId) =>
            new(ok: false, message: "This host does not support selecting an endpoint for one role.");
        string ResolveChatEndpointId(string roleId, string explicitProfileId = "");
    }

    /// <summary>Optional UI capability for persisting live reasoning changes.</summary>
    public interface ICoreAiThinkingUiController
    {
        CoreAiRoutingUiResult SetThinking(string endpointId, LlmReasoningEffort effort);
    }

    /// <summary>Optional live price editing for an endpoint without reactivation.</summary>
    public interface ICoreAiPricingUiController
    {
        CoreAiRoutingUiResult SetPrices(string endpointId, double? input, double? output);
    }

    /// <summary>Default UI adapter over the portable runtime endpoint registry.</summary>
    public sealed class LlmEndpointRegistryUiController : ICoreAiRoutingUiController, ICoreAiThinkingUiController,
        ICoreAiEndpointProbeUiController,
        ICoreAiCredentialUiController, ICoreAiPricingUiController, ICoreAiPlayerEndpointUiController, IPlayerChatRoleStore
    {
        private readonly ILlmEndpointRegistry _registry;

        public string ReadPlayerChatRole() => (_registry as IPlayerChatRoleStore)?.ReadPlayerChatRole() ?? "";

        public string SavePlayerChatRole(string roleId) => (_registry as IPlayerChatRoleStore)?.SavePlayerChatRole(roleId: roleId) ?? "";

        /// <inheritdoc />
        public CoreAiRoutingUiResult SetPrices(string endpointId, double? input, double? output)
        {
            try
            {
                if (_registry is not ILlmEndpointPricingController pricing)
                    return new CoreAiRoutingUiResult(ok: false,
                        message: "Prices changed in this draft; Apply to save them on this host.");
                pricing.SetEndpointPrices(endpointId: endpointId, input: input, output: output);
                return _registry is ILlmEndpointRegistryPersistenceStatus status &&
                       !string.IsNullOrEmpty(value: status.PersistenceError)
                    ? new CoreAiRoutingUiResult(ok: false, message: status.PersistenceError)
                    : new CoreAiRoutingUiResult(ok: true, message: "Prices saved for subsequent usage estimates.");
            }
            catch (Exception ex)
            {
                return new CoreAiRoutingUiResult(ok: false, message: ex.Message);
            }
        }

        /// <inheritdoc />
        public string GetKey(string endpointId)
        {
            return _registry is ILlmEndpointCredentialController credentials
                ? credentials.GetEndpointKey(endpointId: endpointId)
                : "";
        }

        public bool HasKey(string endpointId) => _registry is LlmClientRegistry registry
            ? registry.HasEndpointCredential(endpointId: endpointId) : !string.IsNullOrEmpty(value: GetKey(endpointId: endpointId));

        public void SetRemember(string endpointId, bool remember)
        {
            if (_registry is LlmClientRegistry registry) registry.SetEndpointRemember(endpointId: endpointId, remember: remember);
        }

        public Task<LlmConnectionCheckResult> TestEndpointAsync(LlmEndpointDescriptor endpoint, string playerKey,
            int timeoutSeconds, CancellationToken cancellationToken)
        {
            string key = string.IsNullOrEmpty(value: playerKey) && _registry is LlmClientRegistry registry
                ? registry.ResolveHostKeyForProbe(endpoint: endpoint) : playerKey;
            return CoreAiBackend.CheckConnectionAsync(baseUrl: endpoint.BaseUrl, apiKey: key, model: endpoint.Model,
                timeoutSeconds: timeoutSeconds, cancellationToken: cancellationToken,
                apiSurface: endpoint.ApiSurface, declaredApiSurface: endpoint.DeclaredApiSurface, endpoint: endpoint);
        }

        /// <inheritdoc />
        public CoreAiRoutingUiResult ForgetKey(string endpointId)
        {
            try
            {
                if (_registry is not ILlmEndpointCredentialController credentials)
                    return new CoreAiRoutingUiResult(ok: false,
                        message: "This host does not support forgetting live credentials.");
                credentials.ForgetEndpointKey(endpointId: endpointId);
                return new CoreAiRoutingUiResult(ok: true,
                    message: HasKey(endpointId: endpointId) ? "This endpoint can still use its host credential." :
                        "Key forgotten on this device and for the next request.");
            }
            catch (Exception ex)
            {
                return new CoreAiRoutingUiResult(ok: false, message: ex.Message);
            }
        }

        /// <inheritdoc />
        public CoreAiRoutingUiResult SetThinking(string endpointId, LlmReasoningEffort effort)
        {
            try
            {
                if (_registry is not ILlmEndpointThinkingController thinking)
                    return new CoreAiRoutingUiResult(ok: false,
                        message: "This host does not support live Thinking changes.");
                thinking.SetEndpointThinking(endpointId: endpointId, effort: effort);
                return _registry is ILlmEndpointRegistryPersistenceStatus status &&
                       !string.IsNullOrEmpty(value: status.PersistenceError)
                    ? new CoreAiRoutingUiResult(ok: false, message: status.PersistenceError)
                    : new CoreAiRoutingUiResult(ok: true,
                        message: "Thinking saved; the next turn uses it without reconnecting.");
            }
            catch (Exception ex)
            {
                return new CoreAiRoutingUiResult(ok: false, message: ex.Message);
            }
        }

        public LlmEndpointRegistryUiController(ILlmEndpointRegistry registry)
        {
            _registry = registry ?? throw new ArgumentNullException(paramName: nameof(registry));
        }

        public event Action Changed
        {
            add => _registry.Changed += value;
            remove => _registry.Changed -= value;
        }

        public IReadOnlyList<LlmEndpointSnapshot> GetEndpoints()
        {
            return _registry.GetEndpoints();
        }

        public IReadOnlyList<LlmRuntimeProfile> GetProfiles()
        {
            return _registry.GetProfiles();
        }

        public CoreAiRoutingUiResult SetProfileThinking(string profileId, LlmReasoningEffort effort)
        {
            try
            {
                foreach (LlmRuntimeProfile profile in _registry.GetProfiles())
                {
                    if (profile.ProfileId != profileId) continue;
                    profile.ReasoningEffort = effort;
                    _registry.AddOrUpdateProfile(profile: profile);
                    return _registry is ILlmEndpointRegistryPersistenceStatus status &&
                           !string.IsNullOrEmpty(value: status.PersistenceError)
                        ? new CoreAiRoutingUiResult(ok: false, message: status.PersistenceError)
                        : new CoreAiRoutingUiResult(ok: true, message: "Profile Thinking applies on the next request.");
                }

                return new CoreAiRoutingUiResult(ok: false, message: "Choose a saved API profile first.");
            }
            catch (Exception ex)
            {
                return new CoreAiRoutingUiResult(ok: false, message: ex.Message);
            }
        }

        public string GetProfileForRole(string roleId)
        {
            return _registry.GetRoleProfile(roleId: roleId);
        }

        public string GetRoleProfileOverride(string roleId) =>
            _registry is ILlmPlayerEndpointRegistry player ? player.GetRoleProfileOverride(rolePattern: roleId) : GetProfileForRole(roleId: roleId);

        public CoreAiRoutingUiResult AssignProfileToRole(string roleId, string profileId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(value: profileId))
                    _registry.ClearRoleProfile(rolePattern: roleId);
                else
                    _registry.AssignRoleProfile(rolePattern: roleId, profileId: profileId);

                return _registry is ILlmEndpointRegistryPersistenceStatus persistence &&
                       !string.IsNullOrWhiteSpace(value: persistence.PersistenceError)
                    ? new CoreAiRoutingUiResult(ok: false,
                        message: "Selection changed for this session, but could not be persisted: " +
                                 persistence.PersistenceError)
                    : new CoreAiRoutingUiResult(ok: true);
            }
            catch (Exception ex)
            {
                return new CoreAiRoutingUiResult(ok: false, message: ex.Message);
            }
        }

        public async Task<CoreAiRoutingUiResult> SaveEndpointAsync(
            LlmEndpointDescriptor endpoint,
            string sessionApiKey,
            CancellationToken cancellationToken = default)
        {
            return await SaveEndpointCoreAsync(endpoint: endpoint, sessionApiKey: sessionApiKey, rememberKey: null,
                useForChat: false, cancellationToken: cancellationToken);
        }

        public Task<CoreAiRoutingUiResult> SavePlayerEndpointAsync(LlmEndpointDescriptor endpoint, string sessionApiKey,
            bool rememberKey, bool useForChat, CancellationToken cancellationToken = default)
        {
            return SaveEndpointCoreAsync(endpoint: endpoint, sessionApiKey: sessionApiKey, rememberKey: rememberKey,
                useForChat: useForChat, cancellationToken: cancellationToken);
        }

        public CoreAiRoutingUiResult SelectPlayerEndpoint(string endpointId)
        {
            return SelectEndpoint(endpointId: endpointId, roleId: null);
        }

        public CoreAiRoutingUiResult SelectRoleEndpoint(string roleId, string endpointId)
        {
            return SelectEndpoint(endpointId: endpointId, roleId: roleId);
        }

        private CoreAiRoutingUiResult SelectEndpoint(string endpointId, string roleId)
        {
            try
            {
                if (_registry is not ILlmPlayerEndpointRegistry registry)
                    return new CoreAiRoutingUiResult(ok: false, message: "This host does not support saving a player selection.");
                if (roleId == null) registry.SelectPlayerEndpoint(endpointId: endpointId);
                else registry.SelectRoleEndpoint(roleId: roleId, endpointId: endpointId);
                string message = "";
                foreach (LlmEndpointSnapshot endpoint in _registry.GetEndpoints())
                {
                    if (endpoint?.Descriptor is not LlmEndpointDescriptor descriptor || descriptor.EndpointId != endpointId ||
                        descriptor.Active) continue;
                    _registry.SetEndpointActiveAsync(endpointId: endpointId, active: true, keepWarm: descriptor.KeepWarm).Forget();
                    message = "Starting " + descriptor.DescribeForPlayer() + ". See AI Settings > Model for its status.";
                    break;
                }

                return _registry is ILlmEndpointRegistryPersistenceStatus status &&
                       !string.IsNullOrEmpty(value: status.PersistenceError)
                    ? new CoreAiRoutingUiResult(ok: false, message: status.PersistenceError)
                    : new CoreAiRoutingUiResult(ok: true, message: message);
            }
            catch (Exception ex)
            {
                return new CoreAiRoutingUiResult(ok: false, message: ex.Message);
            }
        }

        public string ResolveChatEndpointId(string roleId, string explicitProfileId = "")
        {
            if (_registry is LlmClientRegistry registry)
                return registry.ResolveRuntimeChatEndpointId(roleId: roleId, explicitProfileId: explicitProfileId);

            string id = string.IsNullOrEmpty(value: explicitProfileId)
                ? _registry.GetRoleProfile(roleId: roleId)
                : explicitProfileId;
            foreach (LlmRuntimeProfile profile in _registry.GetProfiles())
                if (profile.ProfileId == id) return profile.EndpointId;
            return id;
        }

        private async Task<CoreAiRoutingUiResult> SaveEndpointCoreAsync(LlmEndpointDescriptor endpoint,
            string sessionApiKey, bool? rememberKey, bool useForChat, CancellationToken cancellationToken)
        {
            try
            {
                LlmEndpointSnapshot snapshot;
                if (rememberKey.HasValue || useForChat)
                {
                    if (_registry is not ILlmPlayerEndpointRegistry registry)
                        return new CoreAiRoutingUiResult(ok: false, message: "This host does not support saving player credentials and routes.");
                    snapshot = await registry.SavePlayerEndpointAsync(descriptor: endpoint, sessionApiKey: sessionApiKey,
                        rememberKey: rememberKey ?? true, useForChat: useForChat, cancellationToken: cancellationToken);
                }
                else
                    snapshot = await _registry.AddOrUpdateEndpointAsync(descriptor: endpoint, sessionApiKey: sessionApiKey,
                        cancellationToken: cancellationToken);
                foreach (LlmEndpointSnapshot published in _registry.GetEndpoints())
                    if (published.Descriptor.EndpointId == endpoint.EndpointId && snapshot != null &&
                        published.Generation != snapshot.Generation)
                        return new CoreAiRoutingUiResult(ok: false,
                            message: "The update could not activate; the previous endpoint is still used. " +
                                     snapshot.Error,
                            endpoint: snapshot, saveStatus: CoreAiRoutingUiSaveStatus.NotSaved);

                if (_registry is ILlmEndpointRegistryPersistenceStatus persistence &&
                    !string.IsNullOrWhiteSpace(value: persistence.PersistenceError))
                    return new CoreAiRoutingUiResult(ok: false,
                        message: "Endpoint changed for this session, but could not be persisted: " +
                                 persistence.PersistenceError,
                        endpoint: snapshot, saveStatus: CoreAiRoutingUiSaveStatus.NotSaved);
                CoreAiApiUsage.SetPrices(endpoint: endpoint.EndpointId, input: endpoint.InputPricePerMillion,
                    output: endpoint.OutputPricePerMillion, cacheRead: endpoint.CacheReadPricePerMillion,
                    cacheWrite: endpoint.CacheWritePricePerMillion);
                bool ready = snapshot == null ||
                             snapshot.State == LlmEndpointLifecycleState.Ready ||
                             snapshot.State == LlmEndpointLifecycleState.Inactive;
                bool unverified = snapshot?.Descriptor?.Kind == LlmEndpointKind.HttpOpenAi && !snapshot.ModelVerified;
                string message = ready
                    ? snapshot?.State == LlmEndpointLifecycleState.Inactive
                        ? "Saved; activation is inactive."
                        : unverified
                            ? "Saved. The model will be verified when it answers a message."
                            : "Saved and ready."
                    : string.IsNullOrWhiteSpace(value: snapshot.Error)
                        ? "Saved; activation failed with state " + snapshot.State + "."
                        : "Saved; activation failed: " + snapshot.Error;
                return new CoreAiRoutingUiResult(
                    ok: true,
                    message: message,
                    endpoint: snapshot,
                    saveStatus: !ready ? CoreAiRoutingUiSaveStatus.SavedActivationFailed : unverified
                        ? CoreAiRoutingUiSaveStatus.SavedUnverified : CoreAiRoutingUiSaveStatus.SavedAndReady);
            }
            catch (Exception ex)
            {
                return new CoreAiRoutingUiResult(
                    ok: false,
                    message: ex.Message,
                    endpoint: null,
                    saveStatus: CoreAiRoutingUiSaveStatus.NotSaved);
            }
        }

        public async Task<CoreAiRoutingUiResult> RemoveEndpointAsync(
            string endpointId,
            CancellationToken cancellationToken = default)
        {
            try
            {
                if (_registry is LlmClientRegistry registry)
                {
                    (bool live, string problem) = registry.RemovePlayerEndpoint(endpointId: endpointId,
                        cancellationToken: cancellationToken);
                    if (live && problem.Length > 0)
                        return new CoreAiRoutingUiResult(ok: false, message:
                            "Removed for this session only. The endpoint can return after a reload. " + problem);
                    return new CoreAiRoutingUiResult(ok: live, message: live ? "" : "Endpoint was not removed.");
                }
                bool removed = await _registry.RemoveEndpointAsync(
                    endpointId: endpointId,
                    mode: LlmEndpointRemovalMode.Drain,
                    cancellationToken: cancellationToken);
                return new CoreAiRoutingUiResult(ok: removed, message: removed ? "" : "Endpoint was not removed.");
            }
            catch (Exception ex)
            {
                return new CoreAiRoutingUiResult(ok: false, message: ex.Message);
            }
        }
    }

    /// <summary>Process-local attachment point for the optional runtime routing UI adapter.</summary>
    public static class CoreAiRoutingUi
    {
        private static ICoreAiRoutingUiController _controller;

        public static event Action ControllerChanged;

        public static ICoreAiRoutingUiController Controller
        {
            get => _controller;
            set
            {
                if (ReferenceEquals(objA: _controller, objB: value)) return;

                _controller = value;
                ControllerChanged?.Invoke();
            }
        }

        /// <summary>Saves and selects a discovered endpoint using the normal player setup path.</summary>
        public static Task<CoreAiRoutingUiResult> UseDiscoveredEndpointAsync(ICoreAiPlayerEndpointUiController controller,
            LlmEndpointDescriptor endpoint, CancellationToken cancellationToken = default) =>
            UseDiscoveredEndpointForRoleAsync(controller: controller, endpoint: endpoint, roleId: null,
                cancellationToken: cancellationToken);

        internal static async Task<CoreAiRoutingUiResult> UseDiscoveredEndpointForRoleAsync(
            ICoreAiPlayerEndpointUiController controller, LlmEndpointDescriptor endpoint, string roleId,
            CancellationToken cancellationToken)
        {
            if (!CoreAiBackend.LocalModelDiscoveryEnabled || !ContainsLocalAddress(address: endpoint.BaseUrl))
                return new CoreAiRoutingUiResult(ok: false,
                    message: "Local model discovery changed. Open AI Settings to scan again.");

            endpoint.EndpointId = LlmEndpointDescriptor.DeriveEndpointSlug(displayName: endpoint.DisplayName);
            CoreAiRoutingUiResult saved = await controller.SavePlayerEndpointAsync(endpoint: endpoint, sessionApiKey: "",
                rememberKey: true, useForChat: roleId == null, cancellationToken: cancellationToken);
            if (roleId == null || !saved.Ok) return saved;

            cancellationToken.ThrowIfCancellationRequested();
            return controller.SelectRoleEndpoint(roleId: roleId, endpointId: endpoint.EndpointId);
        }

        private static bool ContainsLocalAddress(string address)
        {
            foreach (string candidate in CoreAiBackend.LocalModelAddresses)
                if (string.Equals(a: candidate, b: address, comparisonType: StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    /// <summary>Scope-owned attachment that prevents a disposed registry from remaining in the static UI facade.</summary>
    internal sealed class CoreAiRoutingUiAttachment : IDisposable
    {
        private readonly ICoreAiRoutingUiController _controller;

        public CoreAiRoutingUiAttachment(ILlmEndpointRegistry registry)
        {
            _controller = new LlmEndpointRegistryUiController(registry: registry);
            CoreAiRoutingUi.Controller = _controller;
        }

        public void Dispose()
        {
            if (ReferenceEquals(objA: CoreAiRoutingUi.Controller, objB: _controller)) CoreAiRoutingUi.Controller = null;
        }
    }
}
