using System;
using CoreAI.Authority;
using CoreAI.ChatOverlay;
using CoreAI.Logging;
using UnityEngine;
using UnityEngine.UIElements;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Ai.Npc
{
    /// <summary>
    /// Registers the NPC block for a Unity scope: the director (<see cref="INpcDirector"/>), the speech sinks (the
    /// in-world chat feed when the chat overlay is present, and the bubble board), the bubble anchors, the clock and
    /// the entry point that ticks them and draws the bubbles. A registration of any of those interfaces made before
    /// this call wins, so a game replaces one block (an arbiter, a line-of-sight query, a moderation filter, a sink)
    /// without touching the rest. A scope without a model pipeline still gets NPCs that speak their fallback lines.
    /// </summary>
    public static class CoreAiNpcInstaller
    {
        /// <summary>Registers the services and the entry point; nothing when <see cref="CoreAiNpcSettings.Enabled"/> is false.</summary>
        public static void RegisterCoreAiNpcs(this IContainerBuilder builder, CoreAiNpcSettings settings = null)
        {
            CoreAiNpcSettings resolved = settings ?? new CoreAiNpcSettings();
            if (!resolved.Enabled || builder.Exists(type: typeof(CoreAiNpcEntryPoint))) return;

            builder.RegisterCoreAiNpcServices(settings: resolved);
            builder.RegisterEntryPoint(c => new CoreAiNpcEntryPoint(
                    director: c.Resolve<INpcDirector>(),
                    board: c.Resolve<NpcSpeechBubbleBoard>(),
                    view: new NpcSpeechBubbleView(board: c.Resolve<NpcSpeechBubbleBoard>(),
                        anchors: c.Resolve<INpcSpeechAnchors>(),
                        maxDistance: resolved.BubbleMaxDistance),
                    settings: resolved,
                    overlay: resolved.HearChat ? c.ResolveOrDefault<ChatOverlayController>() : null,
                    identity: c.ResolveOrDefault<IActorIdentityProvider>(),
                    listener: c.ResolveOrDefault<INpcListenerPosition>()),
                lifetime: Lifetime.Singleton);
        }

        /// <summary>Registers everything except the entry point, for a host that ticks the director and draws bubbles itself.</summary>
        public static void RegisterCoreAiNpcServices(this IContainerBuilder builder, CoreAiNpcSettings settings = null)
        {
            CoreAiNpcSettings resolved = settings ?? new CoreAiNpcSettings();
            if (!builder.Exists(type: typeof(CoreAiNpcSettings))) builder.RegisterInstance(instance: resolved);

            if (!builder.Exists(type: typeof(INpcClock), includeInterfaceTypes: true))
                builder.Register<INpcClock>(_ => new UnityNpcClock(), lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(NpcSpeechBubbleBoard)))
                builder.Register(
                    c => new NpcSpeechBubbleBoard(options: resolved.ResolveBubbleOptions(),
                        clock: c.Resolve<INpcClock>()),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(INpcSpeechAnchors), includeInterfaceTypes: true))
                builder.Register(_ => new NpcSpeechAnchorRegistry(), lifetime: Lifetime.Singleton)
                    .AsSelf()
                    .As<INpcSpeechAnchors>();

            if (!builder.Exists(type: typeof(INpcSpeechSink), includeInterfaceTypes: true))
                builder.Register<INpcSpeechSink>(c => CreateSinks(c: c, settings: resolved),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(INpcListenerPosition), includeInterfaceTypes: true))
                // WHY a relay: the listener is the local character, which only the mods scope's world knows; it
                // attaches its source here, so NPCs hear the player by distance once a world exists.
                builder.Register(_ => new NpcListenerPositionRelay(), lifetime: Lifetime.Singleton)
                    .AsSelf()
                    .As<INpcListenerPosition>();

            if (!builder.Exists(type: typeof(INpcDirector), includeInterfaceTypes: true))
                builder.Register<INpcDirector>(c => new NpcDirector(
                        orchestrator: c.ResolveOrDefault<IAiOrchestrationService>() ??
                                      UnavailableAiOrchestrationService.Instance,
                        sink: c.Resolve<INpcSpeechSink>(),
                        options: resolved.ResolveDirectorOptions(),
                        clock: c.Resolve<INpcClock>(),
                        arbiter: c.ResolveOrDefault<INpcAddressArbiter>(),
                        lineOfSight: c.ResolveOrDefault<INpcLineOfSight>(),
                        actors: c.ResolveOrDefault<INpcActorContextFactory>() ?? new NpcActorContextFactory(
                            hostIdentity: c.ResolveOrDefault<IActorIdentityProvider>(),
                            scopeProvider: c.ResolveOrDefault<IAgentMemoryScopeProvider>()),
                        prompts: c.ResolveOrDefault<INpcTurnPromptBuilder>(),
                        moderation: c.ResolveOrDefault<ITextModerationFilter>(),
                        log: c.ResolveOrDefault<ILog>()),
                    lifetime: Lifetime.Singleton);
        }

        private static INpcSpeechSink CreateSinks(IObjectResolver c, CoreAiNpcSettings settings)
        {
            CompositeNpcSpeechSink sinks = new(sinks: null, log: c.ResolveOrDefault<ILog>());
            if (settings.PostToChat)
            {
                IChatOverlayMessages messages = c.ResolveOrDefault<IChatOverlayMessages>();
                if (messages != null) sinks.Add(sink: new ChatOverlayNpcSpeechSink(messages: messages));
            }

            if (settings.ShowBubbles) sinks.Add(sink: c.Resolve<NpcSpeechBubbleBoard>());

            return sinks;
        }
    }

    /// <summary>
    /// Scope entry point of the NPC block: puts the bubble view on its own document, lets NPCs hear the local
    /// player's chat, and every frame ticks the director and the bubble board and draws the bubbles.
    /// </summary>
    public sealed class CoreAiNpcEntryPoint : IStartable, ITickable, IDisposable
    {
        private readonly INpcDirector _director;
        private readonly NpcSpeechBubbleBoard _board;
        private readonly NpcSpeechBubbleView _view;
        private readonly CoreAiNpcSettings _settings;
        private readonly ChatOverlayController _overlay;
        private readonly IActorIdentityProvider _identity;
        private readonly INpcListenerPosition _listener;
        private NpcSpeechBubbleSurface _surface;
        private VisualElement _attachedRoot;
        private NpcChatHearing _hearing;
        private bool _started;
        private bool _disposed;

        /// <summary>Creates the entry point; the last three arguments may be null.</summary>
        public CoreAiNpcEntryPoint(INpcDirector director, NpcSpeechBubbleBoard board, NpcSpeechBubbleView view,
            CoreAiNpcSettings settings, ChatOverlayController overlay = null, IActorIdentityProvider identity = null,
            INpcListenerPosition listener = null)
        {
            _director = director ?? throw new ArgumentNullException(paramName: nameof(director));
            _board = board ?? throw new ArgumentNullException(paramName: nameof(board));
            _view = view ?? throw new ArgumentNullException(paramName: nameof(view));
            _settings = settings ?? new CoreAiNpcSettings();
            _overlay = overlay;
            _identity = identity;
            _listener = listener;
        }

        /// <summary>The bubbles' own document; null before <see cref="Start"/> or without bubbles.</summary>
        public NpcSpeechBubbleSurface Surface => _surface;

        /// <summary>The chat hearing adapter; null when NPCs do not hear the chat.</summary>
        public NpcChatHearing Hearing => _hearing;

        /// <summary>The bubble view.</summary>
        public NpcSpeechBubbleView View => _view;

        /// <inheritdoc />
        public void Start()
        {
            if (_started || _disposed) return;

            _started = true;
            if (_settings.ShowBubbles)
            {
                _surface = NpcSpeechBubbleSurface.Create(settings: _settings);
                AttachToSurfaceRoot();
            }

            if (_settings.HearChat && _overlay != null)
            {
                INpcListenerPosition listener = _listener;
                _hearing = new NpcChatHearing(director: _director, playerId: _settings.PlayerId,
                    playerName: _settings.PlayerName,
                    playerPosition: listener != null ? () => listener.Current : (Func<NpcPosition?>)null,
                    identity: _identity);
                _hearing.AiAddressAliases = _settings.AiAddressAliases ?? Array.Empty<string>();
                if (_settings.AddressAiByName)
                {
                    ChatOverlayController overlay = _overlay;
                    _hearing.AiDisplayName = () => AssistantName(overlay: overlay);
                }

                _hearing.AttachTo(hooks: _overlay);
            }
        }

        /// <summary>The name the overlay shows before the AI's lines, for the current role.</summary>
        internal static string AssistantName(ChatOverlayController overlay)
        {
            string template = overlay?.Options?.AssistantSpeakerName ?? "";
            return template.Replace(oldValue: "{role}", newValue: overlay?.ActiveRoleId ?? "").Trim();
        }

        /// <inheritdoc />
        public void Tick()
        {
            if (!_started || _disposed) return;

            _director.Tick();
            _board.Tick();
            if (!_settings.ShowBubbles) return;

            AttachToSurfaceRoot();
            _view.Render(camera: _settings.Camera != null ? _settings.Camera : Camera.main);
        }

        /// <summary>
        /// Puts the view on the surface's root once it exists and again after the panel rebuilt it.
        /// </summary>
        /// <remarks>
        /// WHY on every tick: the PanelRenderer hands over its root after activation, so at <see cref="Start"/> it
        /// is usually still null; attaching only there left every bubble off the panel, where it was never drawn.
        /// </remarks>
        private void AttachToSurfaceRoot()
        {
            VisualElement root = _surface?.Root;
            if (root == null || (ReferenceEquals(objA: root, objB: _attachedRoot) && _view.Root.parent == root)) return;

            _view.Attach(host: root);
            _attachedRoot = root;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            _hearing?.Dispose();
            _hearing = null;
            _view.Dispose();
            _surface?.Dispose();
            _surface = null;
            _attachedRoot = null;
        }
    }
}
