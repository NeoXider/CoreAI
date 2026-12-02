using CoreAI;
using CoreAI.Ai;
using CoreAI.Audit;
using CoreAI.Config;
using CoreAI.Features.Audit;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.Config;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Messaging;
using MessagePipe;
using UnityEngine;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Composition
{
    /// <summary>
    /// Registers world-command routing and execution services in the DI container.
    /// </summary>
    public static class WorldCommandsInstaller
    {
        /// <summary>
        /// Registers world commands.
        /// </summary>
        /// <param name="builder">Container builder.</param>
        /// <param name="worldPrefabRegistry">Prefab whitelist for Lua spawn commands.</param>
        /// <param name="allowedLuaScenes">
        /// Optional scene whitelist for <c>load_scene</c> (native tool AND <c>coreai_world_load_scene</c>).
        /// <b>Security note:</b> null or empty is DELIBERATELY permissive — it does NOT block scene loads;
        /// any scene present/enabled in Build Settings stays loadable (legacy default). To actually
        /// restrict which scenes the model may load, pass a NON-EMPTY list; then only listed names pass and
        /// everything else is rejected. Pinned by CoreAiWorldCommandExecutorLoadSceneEditModeTests.
        /// </param>
        /// <param name="enableFullLuaAccess">
        /// Obsolete, ignored. It never granted the Full Lua tier: that grant is the
        /// <c>enableFullLuaAccess</c> argument of <c>CoreAiModsInstaller.RegisterCoreAiMods</c>
        /// (package <c>com.neoxider.coreaimods</c>), set in scenes by
        /// <c>CoreAiModsLifetimeScope.FullLuaAccessEnabled</c>.
        /// </param>
        /// <param name="enableFullLuaPrivateAccess">
        /// Obsolete, ignored. Full-tier private access is the <c>enableFullLuaPrivateAccess</c> argument of
        /// <c>CoreAiModsInstaller.RegisterCoreAiMods</c>, set in scenes by
        /// <c>CoreAiModsLifetimeScope.FullLuaPrivateAccessEnabled</c>.
        /// </param>
        public static void RegisterWorldCommands(
            this IContainerBuilder builder,
            CoreAiPrefabRegistryAsset worldPrefabRegistry,
            System.Collections.Generic.IEnumerable<string> allowedLuaScenes = null,
            bool enableFullLuaAccess = false,
            bool enableFullLuaPrivateAccess = false)
        {
            // WHY: the two Full-tier flags stay in the signature only because existing callers compile
            // against it (named arguments included). This package cannot reference the Lua mods package
            // that owns the tier, so nothing here can honour them; CoreAiModsInstaller reads its own copies.
            RegisterWorldCommandsCore(builder: builder, worldPrefabRegistry: worldPrefabRegistry,
                allowedLuaScenes: allowedLuaScenes, worldStateSnapshotPath: null);
        }

        /// <summary>
        /// Registers world commands and selects the file the <see cref="WorldStateManager"/> restores from,
        /// auto-saves to and resets. Use it to keep two worlds (save slots, server rooms, a test fixture)
        /// from sharing one snapshot without replacing the manager's registration.
        /// </summary>
        /// <param name="builder">Container builder.</param>
        /// <param name="worldPrefabRegistry">Prefab whitelist for Lua spawn commands.</param>
        /// <param name="allowedLuaScenes">
        /// Scene whitelist for <c>load_scene</c>; null or empty allows any Build Settings scene, as in the
        /// other overload.
        /// </param>
        /// <param name="worldStateSnapshotPath">
        /// Absolute snapshot file. Null keeps the default, <c>CoreAI/WorldState/world_state.json</c> under
        /// <see cref="CoreAiStorageRoot.PersistentDataRoot"/>. Any other value is validated here, so an empty,
        /// relative, traversal or directory path fails at registration rather than at first resolve.
        /// </param>
        /// <exception cref="System.ArgumentException">The snapshot path is not an absolute file path.</exception>
        public static void RegisterWorldCommands(
            this IContainerBuilder builder,
            CoreAiPrefabRegistryAsset worldPrefabRegistry,
            System.Collections.Generic.IEnumerable<string> allowedLuaScenes,
            string worldStateSnapshotPath)
        {
            string snapshotPath = worldStateSnapshotPath == null
                ? null
                : WorldStateManager.NormalizeSaveFilePath(saveFilePath: worldStateSnapshotPath);
            RegisterWorldCommandsCore(builder: builder, worldPrefabRegistry: worldPrefabRegistry,
                allowedLuaScenes: allowedLuaScenes, worldStateSnapshotPath: snapshotPath);
        }

        private static void RegisterWorldCommandsCore(
            IContainerBuilder builder,
            CoreAiPrefabRegistryAsset worldPrefabRegistry,
            System.Collections.Generic.IEnumerable<string> allowedLuaScenes,
            string worldStateSnapshotPath)
        {
            CoreAiPrefabRegistryAsset registry;
            if (worldPrefabRegistry != null)
            {
                registry = worldPrefabRegistry;
            }
            else
            {
                // WHY: No inspector-assigned registry: create a throwaway one. ScriptableObjects are not
                // garbage-collected, so register a container-owned disposable that destroys it on scope
                // teardown instead of leaking one instance per container build (scene reload / play-mode).
                registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
                registry.hideFlags = HideFlags.DontSave;
                CoreAiPrefabRegistryAsset autoCreated = registry;
                builder.Register(_ => new AutoCreatedPrefabRegistryOwner(asset: autoCreated),
                        lifetime: Lifetime.Singleton)
                    .AsSelf();
                builder.RegisterBuildCallback(container =>
                {
                    // WHY: Force instantiation so the container tracks it and disposes it on teardown.
                    container.Resolve<AutoCreatedPrefabRegistryOwner>();
                });
            }

            builder.RegisterInstance<ICoreAiPrefabRegistry, CoreAiPrefabRegistryAsset>(instance: registry);

            // WHY: Factory registration so the load_scene whitelist (allowedLuaScenes) reaches the executor.
            // Enforcing it here makes the native world_command tool honour the same restriction as the
            // Lua coreai_world_load_scene binding, instead of the native path bypassing it.
            builder.Register(c =>
                    {
                        CoreAiWorldCommandExecutor inner = new(
                            logger: c.Resolve<IGameLogger>(),
                            prefabRegistry: c.Resolve<ICoreAiPrefabRegistry>(),
                            allowedScenes: allowedLuaScenes,
                            allowPrimitives: c.ResolveOrDefault<ICoreAISettings>()?.AllowWorldPrimitives ?? true);
                        IAuditLog audit = c.ResolveOrDefault<IAuditLog>();
                        return audit != null
                            ? (ICoreAiWorldCommandExecutor)new AuditedWorldCommandExecutor(inner: inner,
                                auditLog: audit)
                            : inner;
                    },
                    lifetime: Lifetime.Singleton)
                .As<ICoreAiWorldCommandExecutor>();

            builder.Register(c => new CoreAiComponentCommandExecutor(logger: c.Resolve<IGameLogger>(),
                    options: c.ResolveOrDefault<CoreAiComponentCommandOptions>()), lifetime: Lifetime.Singleton)
                .As<ICoreAiComponentCommandExecutor>();

            builder.Register(c => new UnityGameConfigStore(logger: c.Resolve<IGameLogger>()),
                    lifetime: Lifetime.Singleton)
                .As<IGameConfigStore>();

            builder.Register(c =>
                    {
                        IGameLogger logger = c.Resolve<IGameLogger>();
                        ICoreAiPrefabRegistry prefabs = c.Resolve<ICoreAiPrefabRegistry>();
                        bool allowPrimitives = c.ResolveOrDefault<ICoreAISettings>()?.AllowWorldPrimitives ?? true;
                        return worldStateSnapshotPath == null
                            ? new WorldStateManager(logger: logger, prefabRegistry: prefabs,
                                allowPrimitives: allowPrimitives)
                            : new WorldStateManager(logger: logger, prefabRegistry: prefabs,
                                allowPrimitives: allowPrimitives, saveFilePath: worldStateSnapshotPath);
                    },
                    lifetime: Lifetime.Singleton)
                .As<IWorldStateManager>()
                .As<IWorldStateWriteResults>()
                .AsSelf();

            RegisterAgentVision(builder: builder);
            RegisterWorldBuildingRolesTool(builder: builder);
            RegisterInventoryProfileTool(builder: builder);
        }

        /// <summary>
        /// Registers the native <c>world_command</c> tool (<see cref="WorldLlmTool"/>) into the
        /// <see cref="BuiltInToolProfileIds.WorldBuilder"/> profile, which the example Creator role
        /// (<see cref="ExampleAgentRoles"/>) and a game's own native-world roles reference. Legacy: no built-in role
        /// lists this profile; the Agent builds through the Lua/Rbx surface instead (see <c>CoreAiModsInstaller</c>).
        /// </summary>
        private static void RegisterWorldBuildingRolesTool(IContainerBuilder builder)
        {
            builder.RegisterBuildCallback(container =>
            {
                try
                {
                    AgentMemoryPolicy policy = container.Resolve<AgentMemoryPolicy>();
                    ICoreAiWorldCommandExecutor executor = container.Resolve<ICoreAiWorldCommandExecutor>();
                    ICoreAISettings settings = container.Resolve<ICoreAISettings>();
                    IGameLogger logger = container.Resolve<IGameLogger>();

                    // WHY a factory: each role of the profile gets its own lightweight instance, as before. The
                    // profile replaces an entry by name, so a second pass (Play-Mode re-entry, a rebuilt or
                    // shared policy across scopes) still leaves one world_command per role.
                    policy.AddToolToProfile(profileId: BuiltInToolProfileIds.WorldBuilder, toolName: "world_command",
                        _ => new WorldLlmTool(executor: executor, settings: settings, logger: logger));
                }
                catch (VContainerException)
                {
                    // WHY: Minimal containers (tests, headless tools) may omit the orchestration services;
                    // the world tool is an additive convenience, not a requirement.
                }
            });
        }

        /// <summary>
        /// Registers <c>get_inventory</c> (<see cref="InventoryLlmTool"/>) into the
        /// <see cref="BuiltInToolProfileIds.Inventory"/> profile, which a game's shopkeeper role lists, when the
        /// container holds an <see cref="InventoryTool.IInventoryProvider"/>. Without a provider nothing is registered.
        /// </summary>
        private static void RegisterInventoryProfileTool(IContainerBuilder builder)
        {
            builder.RegisterBuildCallback(container =>
            {
                try
                {
                    InventoryTool.IInventoryProvider provider =
                        container.ResolveOrDefault<InventoryTool.IInventoryProvider>();
                    if (provider == null) return;

                    container.Resolve<AgentMemoryPolicy>()
                        .AddToolToProfile(profileId: BuiltInToolProfileIds.Inventory,
                            tool: new InventoryLlmTool(provider: provider));
                }
                catch (VContainerException)
                {
                    // WHY: Minimal containers (tests, headless tools) may omit the orchestration services.
                }
            });
        }

        /// <summary>
        /// Registers the agent-vision blocks (<see cref="Vision.AgentCameraOptions"/>,
        /// <see cref="Vision.ICameraFrameReadback"/>, <see cref="Vision.IAgentCameraRig"/>), the service built from
        /// them, and the <c>camera</c> tool (<c>camera_capture</c>/<c>camera_look</c>/<c>camera_orbit</c>/
        /// <c>camera_list</c>) into the <see cref="BuiltInToolProfileIds.Vision"/> profile, which the built-in
        /// Agent role references. A block registered before this call is kept, so a game configures or
        /// replaces one without touching the others. Capture is always read-only-safe on any camera; movement is
        /// gated by the opt-in <see cref="CoreAI.Vision.CoreAiAgentCamera"/> marker (or the free agent camera) so
        /// the player's camera is never hijacked. See <c>Docs/CoreAI/agent-vision.md</c>. SmartChat is
        /// intentionally not given the profile by default (hosts can add it via
        /// <see cref="AgentMemoryPolicy.SetToolProfilesForRole"/> or <see cref="AgentMemoryPolicy.AddToolForRole"/>).
        /// </summary>
        internal static void RegisterAgentVision(IContainerBuilder builder)
        {
            if (!builder.Exists(type: typeof(Vision.AgentCameraOptions)))
                builder.RegisterInstance(instance: Vision.AgentCameraOptions.CreateDefault());

            if (!builder.Exists(type: typeof(Vision.ICameraFrameReadback), includeInterfaceTypes: true))
                builder.Register<Vision.ICameraFrameReadback>(_ => Vision.CameraFrameReadback.CreateDefault(),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(Vision.IAgentCameraRig), includeInterfaceTypes: true))
                builder.Register<Vision.IAgentCameraRig>(
                    r => new Vision.AgentCameraRig(options: r.Resolve<Vision.AgentCameraOptions>(),
                        targets: r.ResolveOrDefault<Vision.ICameraTargetResolver>()),
                    lifetime: Lifetime.Singleton);

            if (!builder.Exists(type: typeof(Vision.IAgentCameraService), includeInterfaceTypes: true))
                // WHY a factory: the clock argument is not container-resolvable; null keeps the monotonic default.
                builder.Register(r => new Vision.AgentCameraService(
                            options: r.Resolve<Vision.AgentCameraOptions>(),
                            readback: r.Resolve<Vision.ICameraFrameReadback>(),
                            rig: r.Resolve<Vision.IAgentCameraRig>(),
                            clockSeconds: null),
                        lifetime: Lifetime.Singleton)
                    .As<Vision.IAgentCameraService>();

            builder.RegisterBuildCallback(container =>
            {
                try
                {
                    AgentMemoryPolicy policy = container.Resolve<AgentMemoryPolicy>();
                    Vision.IAgentCameraService cameraService =
                        container.Resolve<Vision.IAgentCameraService>();
                    policy.AddToolToProfile(profileId: BuiltInToolProfileIds.Vision, toolName: "camera",
                        roleId => new CoreAI.Vision.CameraLlmTool(service: cameraService, agentRoleId: roleId,
                            rig: null));
                    policy.AddSkillToProfile(profileId: BuiltInToolProfileIds.Vision,
                        skill: SkillSet.FromTextContent(name: "camera-vision",
                            description: "Inspect player UI, survey the world and verify visual changes with screenshots.",
                            instructionsContent:
                                "Use camera_capture with {\"cameraName\":\"main\"} to see the player view with visible UI. " +
                                "Set \"include_ui\":false for the camera rendering alone.\n" +
                                "Use your own offscreen camera to inspect the world without interrupting the player. " +
                                "Create and aim it with camera_look {\"cameraName\":\"agent\",\"posX\":8,\"posY\":12,\"posZ\":-6,\"lookAt\":\"Tower\"}. " +
                                "Call camera_list to see its pose, then camera_capture {\"cameraName\":\"agent\"} to see its frame.\n" +
                                "Orbit with camera_orbit {\"target\":\"Tower\",\"yaw\":45,\"pitch\":30,\"distance\":16}. " +
                                "For a top-down survey, use camera_look {\"posX\":0,\"posY\":80,\"posZ\":0,\"rotX\":-90}. " +
                                "To inspect along a route, repeat camera_look at successive waypoints and capture at each stop. " +
                                "Positions and distances are in studs. In streaming worlds, keep waypoints inside the terrain loaded around the player. " +
                                "Far terrain can be missing because the agent camera does not extend the streaming radius. If you need both views, " +
                                "pass \"include_ui\":true with \"cameraName\":\"agent\" to receive two images."));
                }
                catch (VContainerException)
                {
                    // WHY: Minimal containers (tests, headless tools) may omit the orchestration services; the
                    // camera tool is an additive convenience, not a requirement.
                }
            });
        }

        /// <summary>
        /// Container-owned holder that destroys an auto-created <see cref="CoreAiPrefabRegistryAsset"/>
        /// (one with no inspector-assigned asset) when the DI scope is disposed, so the ScriptableObject
        /// is not leaked across scope rebuilds.
        /// </summary>
        private sealed class AutoCreatedPrefabRegistryOwner : System.IDisposable
        {
            private CoreAiPrefabRegistryAsset _asset;

            public AutoCreatedPrefabRegistryOwner(CoreAiPrefabRegistryAsset asset)
            {
                _asset = asset;
            }

            public void Dispose()
            {
                if (_asset == null) return;

                // WHY both: an edit-mode scope (a test, an editor tool) is disposed outside Play Mode, where
                // Object.Destroy is refused with an error log and the asset would leak.
                if (Application.isPlaying)
                    Object.Destroy(obj: _asset);
                else
                    Object.DestroyImmediate(obj: _asset);

                _asset = null;
            }
        }
    }
}
