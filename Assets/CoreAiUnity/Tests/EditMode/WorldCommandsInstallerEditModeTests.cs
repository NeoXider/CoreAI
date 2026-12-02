using System.Collections.Generic;
using System.IO;
using CoreAI.Ai;
using CoreAI.Config;
using CoreAI.Composition;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Config;
using CoreAI.Infrastructure.World;
using CoreAI.Logging;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;
using VContainer;

namespace CoreAI.Tests.EditMode
{
    public sealed class WorldCommandsInstallerEditModeTests
    {
        private sealed class NoopSink : IAiGameCommandSink
        {
            public void Publish(ApplyAiGameCommand command)
            {
            }
        }

        private static bool HasTool(IReadOnlyList<ILlmTool> tools, string name)
        {
            foreach (ILlmTool tool in tools)
                if (tool != null && tool.Name == name)
                    return true;

            return false;
        }

        [Test]
        public void RegisterWorldCommands_PassesHostPositionBudgetToComponentExecutor()
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            GameObject target = new(name: "HostComponentBudget_" + System.Guid.NewGuid().ToString(format: "N"));
            try
            {
                ContainerBuilder builder = new();
                builder.RegisterInstance<IGameLogger>(instance: new NullGameLogger());
                builder.RegisterInstance<ILog>(instance: Log.Instance);
                builder.Register<NoopSink>(lifetime: Lifetime.Singleton).As<IAiGameCommandSink>();
                builder.RegisterInstance(instance: new CoreAiComponentCommandOptions(maxLineRendererPositions: 2));
                builder.RegisterWorldCommands(worldPrefabRegistry: registry);
                using IObjectResolver container = builder.Build();
                ICoreAiComponentCommandExecutor executor = container.Resolve<ICoreAiComponentCommandExecutor>();
                CoreAiComponentCommandEnvelope rejected = CoreAiComponentCommandEnvelope.SetFloat(
                    targetName: target.name, type: "linerenderer", propertyName: "positioncount", value: 3f);

                Assert.IsFalse(condition: executor.TryExecute(cmd: new ApplyAiGameCommand
                {
                    CommandTypeId = AiGameCommandTypeIds.ComponentCommand,
                    JsonPayload = JsonUtility.ToJson(obj: rejected)
                }));
                Assert.IsNull(anObject: target.GetComponent<LineRenderer>());
                rejected.floatValue = 2f;
                Assert.IsTrue(condition: executor.TryExecute(cmd: new ApplyAiGameCommand
                {
                    CommandTypeId = AiGameCommandTypeIds.ComponentCommand,
                    JsonPayload = JsonUtility.ToJson(obj: rejected)
                }));
                Assert.AreEqual(expected: 2, actual: target.GetComponent<LineRenderer>().positionCount);
                Assert.AreSame(expected: container.Resolve<IWorldStateManager>(),
                    actual: container.Resolve<IWorldStateWriteResults>());
            }
            finally
            {
                Object.DestroyImmediate(obj: target);
                Object.DestroyImmediate(obj: registry);
            }
        }

        [Test]
        public void RegisterWorldCommands_AttachesWorldCommandTool_ToTheExampleCreatorAndBuilderRoles()
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            try
            {
                ContainerBuilder builder = new();
                builder.RegisterInstance<IGameLogger>(instance: GameLoggerUnscopedFallback.Instance);
                builder.RegisterInstance<ILog>(instance: Log.Instance);
                builder.Register<NoopSink>(lifetime: Lifetime.Singleton).As<IAiGameCommandSink>();
                builder.Register<AgentMemoryPolicy>(lifetime: Lifetime.Singleton);
                builder.RegisterInstance<ICoreAISettings>(instance: settings);

                builder.RegisterWorldCommands(worldPrefabRegistry: registry);

                using IObjectResolver container = builder.Build();
                AgentMemoryPolicy policy = container.Resolve<AgentMemoryPolicy>();
                // WHY: the native world tool reaches only the example roles that list its profile, once registered.
                Assert.IsFalse(
                    condition: HasTool(tools: policy.GetToolsForRole(roleId: BuiltInAgentRoleIds.Agent),
                        name: "world_command"), message: "no built-in role lists the legacy world-builder profile");
                ExampleAgentRoles.Apply(policy: policy);

                Assert.IsTrue(
                    condition: HasTool(tools: policy.GetToolsForRole(roleId: ExampleAgentRoleIds.Creator),
                        name: "world_command"),
                    message: "Creator must get world_command so it can build/spawn what its system prompt promises.");
            }
            finally
            {
                Object.DestroyImmediate(obj: registry);
                Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void RegisterWorldCommands_BuildsContainer_WithPrefabRegistryContracts()
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            try
            {
                ContainerBuilder builder = new();

                // Services the real composition root registers elsewhere; the installer's entry
                // points resolve them eagerly at Build().
                builder.RegisterInstance<IGameLogger>(instance: GameLoggerUnscopedFallback.Instance);
                builder.RegisterInstance<ILog>(instance: Log.Instance);
                builder.Register<NoopSink>(lifetime: Lifetime.Singleton).As<IAiGameCommandSink>();
                builder.Register<NullLuaScriptVersionStore>(lifetime: Lifetime.Singleton).As<ILuaScriptVersionStore>();
                builder.Register<NullDataOverlayVersionStore>(lifetime: Lifetime.Singleton)
                    .As<IDataOverlayVersionStore>();

                builder.RegisterWorldCommands(worldPrefabRegistry: registry);

                using IObjectResolver container = builder.Build();
                ICoreAiPrefabRegistry asInterface = container.Resolve<ICoreAiPrefabRegistry>();
                CoreAiPrefabRegistryAsset asConcrete = container.Resolve<CoreAiPrefabRegistryAsset>();

                Assert.AreSame(expected: registry, actual: asInterface);
                Assert.AreSame(expected: registry, actual: asConcrete);
            }
            finally
            {
                Object.DestroyImmediate(obj: registry);
            }
        }

        [Test]
        public void FullScope_ResolvesUnityGameConfigStore_WhenPortableDefaultsRegisterLater()
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            try
            {
                ContainerBuilder builder = new();
                builder.RegisterInstance<IGameLogger>(instance: GameLoggerUnscopedFallback.Instance);
                builder.RegisterInstance<ILog>(instance: Log.Instance);
                builder.Register<NoopSink>(lifetime: Lifetime.Singleton).As<IAiGameCommandSink>();
                builder.Register<NullLuaScriptVersionStore>(lifetime: Lifetime.Singleton).As<ILuaScriptVersionStore>();
                builder.Register<NullDataOverlayVersionStore>(lifetime: Lifetime.Singleton)
                    .As<IDataOverlayVersionStore>();
                builder.RegisterWorldCommands(worldPrefabRegistry: registry);
                builder.RegisterCorePortable();

                using IObjectResolver container = builder.Build();

                Assert.That(actual: container.Resolve<IGameConfigStore>(),
                    expression: Is.InstanceOf<UnityGameConfigStore>());
            }
            finally
            {
                Object.DestroyImmediate(obj: registry);
            }
        }

        [Test]
        public void RegisterWorldCommands_WithSnapshotPath_RestoresSavesAndResetsOnlyThatFile()
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "cai-wci-" + System.Guid.NewGuid().ToString(format: "N").Substring(startIndex: 0, length: 10));
            string snapshot = Path.Combine(path1: root, path2: "slot-a", path3: "world.json");
            // WHY: a fresh default root, so "the default snapshot stays untouched" is not confused by
            // another test of this run having saved the shared run root's default snapshot.
            System.IDisposable defaultRoot =
                CoreAiStorageRoot.Override(rootDirectory: Path.Combine(path1: root, path2: "default-root"));
            try
            {
                ContainerBuilder builder = NewWorldBuilder();
                builder.RegisterWorldCommands(worldPrefabRegistry: registry, allowedLuaScenes: null,
                    worldStateSnapshotPath: snapshot);
                using IObjectResolver container = builder.Build();

                WorldStateManager manager = container.Resolve<WorldStateManager>();
                Assert.AreSame(expected: manager, actual: container.Resolve<IWorldStateManager>());
                Assert.AreEqual(expected: Path.GetFullPath(path: snapshot), actual: manager.SaveFilePath,
                    message:
                    "The installer option must select the manager's snapshot before anything restores from it.");
                Assert.AreNotEqual(expected: Path.GetFullPath(path: WorldStateManager.DefaultSaveFilePath()),
                    actual: Path.GetFullPath(path: manager.SaveFilePath));

                manager.WebGlFlushSync = () => true;
                Assert.IsTrue(condition: manager.SaveWithResult().LocalOperationSucceeded);
                Assert.IsTrue(condition: File.Exists(path: snapshot),
                    message: "The save must land at the selected snapshot path.");
                Assert.IsFalse(condition: File.Exists(path: WorldStateManager.DefaultSaveFilePath()),
                    message: "Selecting a path must leave the default snapshot untouched.");
                manager.Reset();
                Assert.IsFalse(condition: File.Exists(path: snapshot));
            }
            finally
            {
                defaultRoot.Dispose();
                Object.DestroyImmediate(obj: registry);
                if (Directory.Exists(path: root)) Directory.Delete(path: root, recursive: true);
            }
        }

        [Test]
        public void RegisterWorldCommands_NullSnapshotPath_KeepsTheDefaultUnderTheStorageRoot()
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            try
            {
                ContainerBuilder builder = NewWorldBuilder();
                builder.RegisterWorldCommands(worldPrefabRegistry: registry, allowedLuaScenes: null,
                    worldStateSnapshotPath: null);
                using IObjectResolver container = builder.Build();

                Assert.AreEqual(expected: Path.GetFullPath(path: WorldStateManager.DefaultSaveFilePath()),
                    actual: Path.GetFullPath(path: container.Resolve<WorldStateManager>().SaveFilePath));
                StringAssert.StartsWith(expected: Path.GetFullPath(path: CoreAiStorageRoot.PersistentDataRoot),
                    actual: Path.GetFullPath(path: container.Resolve<WorldStateManager>().SaveFilePath));
            }
            finally
            {
                Object.DestroyImmediate(obj: registry);
            }
        }

        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        [TestCase(arg: "relative/world.json")]
        public void RegisterWorldCommands_InvalidSnapshotPath_FailsAtRegistration(string snapshot)
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            try
            {
                ContainerBuilder builder = NewWorldBuilder();
                Assert.Throws<System.ArgumentException>(() =>
                    builder.RegisterWorldCommands(worldPrefabRegistry: registry, allowedLuaScenes: null,
                        worldStateSnapshotPath: snapshot));
            }
            finally
            {
                Object.DestroyImmediate(obj: registry);
            }
        }

        [Test]
        public void RegisterWorldCommands_TraversalOrDirectorySnapshotPath_FailsAtRegistration()
        {
            CoreAiPrefabRegistryAsset registry = ScriptableObject.CreateInstance<CoreAiPrefabRegistryAsset>();
            try
            {
                string temp = Path.GetFullPath(path: Path.GetTempPath());
                ContainerBuilder builder = NewWorldBuilder();
                Assert.Throws<System.ArgumentException>(() => builder.RegisterWorldCommands(
                    worldPrefabRegistry: registry, allowedLuaScenes: null,
                    worldStateSnapshotPath: Path.Combine(path1: temp, path2: "a", path3: "..", path4: "world.json")));
                Assert.Throws<System.ArgumentException>(() => builder.RegisterWorldCommands(
                    worldPrefabRegistry: registry, allowedLuaScenes: null,
                    worldStateSnapshotPath: Path.Combine(path1: temp, path2: "slot") + Path.DirectorySeparatorChar));
            }
            finally
            {
                Object.DestroyImmediate(obj: registry);
            }
        }

        [Test]
        public void RegisterWorldCommands_PublishedOverloadSignatureIsRetained()
        {
            System.Reflection.MethodInfo published = typeof(WorldCommandsInstaller).GetMethod(
                name: nameof(WorldCommandsInstaller.RegisterWorldCommands),
                types: new[]
                {
                    typeof(IContainerBuilder), typeof(CoreAiPrefabRegistryAsset), typeof(IEnumerable<string>),
                    typeof(bool), typeof(bool)
                });
            Assert.IsNotNull(anObject: published,
                message: "Adding the snapshot option must not change the published CLR signature.");
        }

        private static ContainerBuilder NewWorldBuilder()
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<IGameLogger>(instance: GameLoggerUnscopedFallback.Instance);
            builder.RegisterInstance<ILog>(instance: Log.Instance);
            builder.Register<NoopSink>(lifetime: Lifetime.Singleton).As<IAiGameCommandSink>();
            return builder;
        }
    }
}
