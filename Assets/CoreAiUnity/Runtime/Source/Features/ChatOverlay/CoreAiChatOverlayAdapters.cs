using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using CoreAI.Messaging;
using UnityEngine;

namespace CoreAI.ChatOverlay
{
    /// <summary>
    /// <see cref="IChatModelSelector"/> over <see cref="ICoreAiRoutingUiController"/>, the routing controller the Hub
    /// Settings page and the chat panel's API selector use, so <c>/model</c> changes the same per-role assignment.
    /// </summary>
    public sealed class CoreAiRoutingChatModelSelector : IChatModelSelector, IChatLocalModelDiscovery
    {
        private readonly Func<ICoreAiRoutingUiController> _controller;

        /// <summary>
        /// Creates the selector; <paramref name="controller"/> is read on every call so a controller attached
        /// later is picked up. Null reads <see cref="CoreAiRoutingUi.Controller"/>.
        /// </summary>
        public CoreAiRoutingChatModelSelector(Func<ICoreAiRoutingUiController> controller = null)
        {
            _controller = controller ?? (() => CoreAiRoutingUi.Controller);
        }

        /// <inheritdoc />
        public bool IsAvailable => _controller() != null;

        public async Task<IReadOnlyList<(string Label, Func<CancellationToken, Task<string>> Use)>> FindAsync(
            CancellationToken cancellationToken)
        {
            ICoreAiRoutingUiController controller = _controller();
            List<(string Label, Func<CancellationToken, Task<string>> Use)> result = new();
            if (controller is not ICoreAiPlayerEndpointUiController playerEndpoints ||
                controller.GetEndpoints().Count > 0 || CoreAiBackend.Status.Mode != LlmExecutionMode.Offline)
                return result;

            LlmEndpointDescriptor[] found = await CoreAiBackend.FindLocalModelServersAsync(cancellationToken: cancellationToken);
            foreach (LlmEndpointDescriptor endpoint in found)
            {
                string label = "Found a model server at " + new Uri(uriString: endpoint.BaseUrl).Authority + " - Use it";
                result.Add(item: (label, async token =>
                {
                    if (!CoreAiBackend.LocalModelDiscoveryEnabled ||
                        !ReferenceEquals(objA: controller, objB: _controller()) || controller.GetEndpoints().Count > 0)
                        return "The model setup changed. Open AI Settings to select an endpoint.";
                    CoreAiRoutingUiResult saved = await CoreAiRoutingUi.UseDiscoveredEndpointAsync(
                        controller: playerEndpoints, endpoint: endpoint, cancellationToken: token);
                    return saved.Ok ? saved.Message + " Send your message again." : saved.Message;
                }));
            }

            return result;
        }

        /// <inheritdoc />
        public IReadOnlyList<ChatModelProfile> GetProfiles()
        {
            ICoreAiRoutingUiController controller = _controller();
            IReadOnlyList<LlmRuntimeProfile> profiles = controller?.GetProfiles();
            if (profiles == null || profiles.Count == 0) return Array.Empty<ChatModelProfile>();

            IReadOnlyList<LlmEndpointSnapshot> endpoints = controller.GetEndpoints();
            List<ChatModelProfile> result = new(capacity: profiles.Count);
            foreach (LlmRuntimeProfile profile in profiles)
            {
                if (profile == null || string.IsNullOrWhiteSpace(value: profile.ProfileId)) continue;

                result.Add(item: new ChatModelProfile(id: profile.ProfileId, displayName: profile.DisplayName,
                    status: EndpointState(endpointId: profile.EndpointId, endpoints: endpoints)));
            }

            return result;
        }

        /// <inheritdoc />
        public string GetProfileForRole(string roleId)
        {
            return _controller()?.GetProfileForRole(roleId: roleId) ?? "";
        }

        public string GetEndpointLabel(string roleId)
        {
            ICoreAiRoutingUiController controller = _controller();
            string id = controller is ICoreAiPlayerEndpointUiController routes
                ? routes.ResolveChatEndpointId(roleId: roleId) : GetProfileForRole(roleId: roleId);
            return CoreAiChatPanel.DescribeEffectiveEndpoint(endpointId: id, profiles: controller?.GetProfiles(),
                endpoints: controller?.GetEndpoints(), defaultProfileId: controller?.GetProfileForRole(roleId: "*"));
        }

        /// <inheritdoc />
        public bool TryAssign(string roleId, string profileId, out string message)
        {
            ICoreAiRoutingUiController controller = _controller();
            if (controller == null)
            {
                message = "no model routing is configured";
                return false;
            }

            CoreAiRoutingUiResult result = controller.AssignProfileToRole(roleId: roleId, profileId: profileId ?? "");
            message = result.Message;
            return result.Ok;
        }

        private static string EndpointState(string endpointId, IReadOnlyList<LlmEndpointSnapshot> endpoints)
        {
            if (endpoints != null)
                foreach (LlmEndpointSnapshot snapshot in endpoints)
                    if (string.Equals(a: snapshot?.Descriptor?.EndpointId, b: endpointId,
                            comparisonType: StringComparison.Ordinal))
                        return snapshot.State.ToString();

            return "Unavailable";
        }
    }

    /// <summary>
    /// <see cref="IAgentToolEventSource"/> over the <c>CoreAi</c> tool-call events, the ones the chat panel and the
    /// chat service observe. Dispose to unsubscribe.
    /// </summary>
    public sealed class CoreAiToolEventSource : IAgentToolEventSource, IDisposable
    {
        private bool _subscribed;

        /// <summary>Subscribes to the <c>CoreAi</c> tool-call events.</summary>
        public CoreAiToolEventSource()
        {
            CoreAi.OnToolCallStarted += ForwardStarted;
            CoreAi.OnToolCallCompleted += ForwardCompleted;
            CoreAi.OnToolCallFailed += ForwardFailed;
            _subscribed = true;
        }

        /// <inheritdoc />
        public event Action<LlmToolCallStarted> ToolCallStarted;

        /// <inheritdoc />
        public event Action<LlmToolCallCompleted> ToolCallCompleted;

        /// <inheritdoc />
        public event Action<LlmToolCallFailed> ToolCallFailed;

        /// <inheritdoc />
        public void Dispose()
        {
            if (!_subscribed) return;

            _subscribed = false;
            CoreAi.OnToolCallStarted -= ForwardStarted;
            CoreAi.OnToolCallCompleted -= ForwardCompleted;
            CoreAi.OnToolCallFailed -= ForwardFailed;
        }

        private void ForwardStarted(LlmToolCallStarted evt)
        {
            ToolCallStarted?.Invoke(obj: evt);
        }

        private void ForwardCompleted(LlmToolCallCompleted evt)
        {
            ToolCallCompleted?.Invoke(obj: evt);
        }

        private void ForwardFailed(LlmToolCallFailed evt)
        {
            ToolCallFailed?.Invoke(obj: evt);
        }
    }

    /// <summary>Unscaled realtime clock: lines keep fading while the game is paused.</summary>
    public sealed class UnityChatOverlayClock : IChatOverlayClock
    {
        /// <inheritdoc />
        public double NowSeconds => Time.realtimeSinceStartupAsDouble;
    }
}
