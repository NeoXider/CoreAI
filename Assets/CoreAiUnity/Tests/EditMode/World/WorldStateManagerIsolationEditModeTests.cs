using System;
using System.IO;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    public sealed class WorldStateManagerIsolationEditModeTests
    {
        [Test]
        public void DefaultConstructor_PreservesPublishedSnapshotLocationWithoutReadingIt()
        {
            using WorldStateManager manager = new(logger: GameLoggerUnscopedFallback.Instance);
            Assert.AreEqual(expected: Path.GetFullPath(path: Path.Combine(path1: CoreAiStorageRoot.PersistentDataRoot,
                    path2: CoreAiPersistentPaths.RootFolderName, path3: CoreAiPersistentPaths.WorldState,
                    path4: "world_state.json")),
                actual: Path.GetFullPath(path: manager.SaveFilePath));
            Assert.AreEqual(expected: Path.GetFullPath(path: manager.SaveFilePath),
                actual: Path.GetFullPath(path: WorldStateManager.DefaultSaveFilePath()));
        }

        [Test]
        public void ExplicitPath_InitializesLoadsSavesAndResetsOnlyItsOwnedSnapshot()
        {
            Assert.IsEmpty(collection: UnityEngine.Object.FindObjectsByType<WorldObjectComponent>(
                    findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None),
                message: "This test requires a clean test scene.");
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAI-world-isolation-" + Guid.NewGuid().ToString(format: "N"));
            string path = Path.Combine(path1: root, path2: "world_state.json");
            Directory.CreateDirectory(path: root);
            try
            {
                File.WriteAllText(path: path,
                    contents:
                    "{\"version\":\"1.1\",\"objects\":[{\"id\":\"owned-unresolved\",\"prefabKey\":\"\",\"name\":\"retained\"}]}");
                using WorldStateManager manager = new(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: null,
                    allowPrimitives: true, saveFilePath: path);
                manager.WebGlFlushSync = () => true;
                Assert.AreEqual(expected: Path.GetFullPath(path: path), actual: manager.SaveFilePath);
                Assert.IsTrue(condition: manager.HasSavedState);
                manager.Initialize();
                Assert.IsTrue(condition: manager.WorldRestoreCompleted);
                Assert.IsTrue(condition: manager.SaveWithResult().LocalOperationSucceeded);
                StringAssert.Contains(expected: "owned-unresolved", actual: File.ReadAllText(path: path),
                    message: "Startup must load the owned snapshot and retain its unresolved entries on save.");
                File.WriteAllText(path: path + ".tmp", contents: "owned temporary file");
                manager.Reset();
                Assert.IsFalse(condition: File.Exists(path: path));
                Assert.IsFalse(condition: File.Exists(path: path + ".tmp"));
            }
            finally
            {
                Directory.Delete(path: root, recursive: true);
            }
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: " ")]
        [TestCase(arg: "world_state.json")]
        public void ExplicitPath_RejectsMissingOrRelativePath(string path)
        {
            Assert.Throws<ArgumentException>(() =>
                new WorldStateManager(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: null,
                    allowPrimitives: true, saveFilePath: path));
        }

        [Test]
        public void ExplicitPath_RejectsTraversalAndDirectoryPaths()
        {
            string root = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAI-world-isolation-" + Guid.NewGuid().ToString(format: "N"));
            Assert.Throws<ArgumentException>(() => new WorldStateManager(logger: GameLoggerUnscopedFallback.Instance,
                prefabRegistry: null, allowPrimitives: true,
                saveFilePath: Path.Combine(path1: root, path2: "..", path3: "world_state.json")));
            Assert.Throws<ArgumentException>(() => new WorldStateManager(logger: GameLoggerUnscopedFallback.Instance,
                prefabRegistry: null, allowPrimitives: true, saveFilePath: root + Path.DirectorySeparatorChar));
        }
    }
}
