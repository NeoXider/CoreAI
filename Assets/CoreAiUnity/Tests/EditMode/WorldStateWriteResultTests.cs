using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    public sealed class WorldStateWriteResultTests
    {
        private string _directory;
        private string _path;
        private WorldStateManager _manager;
        private RecordingLogger _logger;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiWorldWrite_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _directory);
            _path = Path.Combine(path1: _directory, path2: "world.json");
            _logger = new RecordingLogger();
            _manager = new WorldStateManager(logger: _logger)
            {
                WebGlFlushSync = () => true,
                WebGlFlushAsync = () => UniTask.FromResult(value: true)
            };
            typeof(WorldStateManager).GetField(name: "_saveFilePath",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(obj: _manager, value: _path);
        }

        [TearDown]
        public void TearDown()
        {
            _manager?.Dispose();
            if (File.Exists(path: _path)) File.SetAttributes(path: _path, fileAttributes: FileAttributes.Normal);

            if (Directory.Exists(path: _directory)) Directory.Delete(path: _directory, recursive: true);
        }

        [Test]
        public void DefaultReceipt_IsUnsupportedAndUnconfirmed()
        {
            WorldStateWriteResult result = default;
            Assert.AreEqual(expected: WorldStateWriteStatus.Unsupported, actual: result.Status);
            Assert.IsFalse(condition: result.IsConfirmed);
        }

        [Test]
        public void Save_WriteFailure_RemainsUnconfirmedAfterIndependentArmingCheck()
        {
            File.WriteAllText(path: _path, contents: "previous snapshot");
            Directory.CreateDirectory(path: _path + ".tmp");

            WorldStateWriteResult failure = _manager.SaveWithResult();
            bool? armed = null;
            _manager.ConfirmDurability(value => armed = value);

            Assert.AreEqual(expected: WorldStateWriteStatus.Failed, actual: failure.Status);
            Assert.IsFalse(condition: failure.LocalOperationSucceeded);
            Assert.IsFalse(condition: failure.IsConfirmed);
            Assert.AreEqual(expected: true, actual: armed,
                message: "Arming is an independent observation, not a local write receipt.");
            Assert.AreEqual(expected: "previous snapshot", actual: File.ReadAllText(path: _path));
            StringAssert.DoesNotContain(expected: _directory, actual: failure.Error);

            Directory.Delete(path: _path + ".tmp");
            WorldStateWriteResult success = _manager.SaveWithResult();
            Assert.IsTrue(condition: success.IsConfirmed);
            Assert.IsFalse(condition: failure.IsConfirmed,
                message: "A later operation must not change an earlier receipt.");
        }

        [Test]
        public void Save_LocalSuccessWithoutArming_IsNotConfirmed()
        {
            _manager.WebGlFlushSync = () => false;
            WorldStateWriteResult result = _manager.SaveWithResult();
            Assert.IsTrue(condition: result.LocalOperationSucceeded);
            Assert.IsTrue(condition: File.Exists(path: _path));
            Assert.IsFalse(condition: result.PersistenceArmed);
            Assert.IsFalse(condition: result.IsConfirmed);
        }

        [Test]
        public void Save_ReplaceFailure_PreservesPreviousSnapshot()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore(message: "This native file-sharing fault fixture requires Windows.");

            File.WriteAllText(path: _path, contents: "previous snapshot");
            using (FileStream lease = File.Open(path: _path, mode: FileMode.Open, access: FileAccess.Read,
                       share: FileShare.None))
            {
                WorldStateWriteResult result = _manager.SaveWithResult();
                Assert.AreEqual(expected: WorldStateWriteStatus.Failed, actual: result.Status);
                Assert.IsFalse(condition: result.IsConfirmed);
            }

            Assert.AreEqual(expected: "previous snapshot", actual: File.ReadAllText(path: _path));
        }

        [Test]
        public void Reset_DeleteFailure_CannotBeConfirmedByArmedPersistence()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
                Assert.Ignore(message: "This native read-only deletion fault fixture requires Windows.");

            if (UnityEngine.Object.FindObjectsByType<WorldObjectComponent>(
                    findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None).Length != 0)
                Assert.Ignore(
                    message: "Reset fixtures require an empty tracked world to preserve external scene objects.");

            File.WriteAllText(path: _path, contents: "previous snapshot");
            File.SetAttributes(path: _path, fileAttributes: FileAttributes.ReadOnly);
            WorldStateWriteResult result = _manager.ResetWithResult();
            Assert.AreEqual(expected: WorldStateWriteStatus.Failed, actual: result.Status);
            Assert.IsTrue(condition: result.PersistenceArmed);
            Assert.IsFalse(condition: result.IsConfirmed);
            Assert.AreEqual(expected: "previous snapshot", actual: File.ReadAllText(path: _path));
            StringAssert.DoesNotContain(expected: _directory, actual: result.Error);
            Assert.IsFalse(condition: _logger.Info.Exists(message => message.Contains(value: "snapshot deleted")),
                message: "A failed deletion must not emit the success log.");
        }

        [Test]
        public void Reset_ThrowingObserver_DoesNotHideLocalReceiptOrBlockOtherObservers()
        {
            if (UnityEngine.Object.FindObjectsByType<WorldObjectComponent>(
                    findObjectsInactive: FindObjectsInactive.Include, sortMode: FindObjectsSortMode.None).Length != 0)
                Assert.Ignore(
                    message: "Reset fixtures require an empty tracked world to preserve external scene objects.");

            File.WriteAllText(path: _path, contents: "previous snapshot");
            int observed = 0;
            _manager.StateReset += () => throw new InvalidOperationException(message: "Injected observer failure.");
            _manager.StateReset += () => observed++;

            WorldStateWriteResult result = _manager.ResetWithResult();
            Assert.IsTrue(condition: result.IsConfirmed);
            Assert.AreEqual(expected: 1, actual: observed);
            Assert.IsFalse(condition: File.Exists(path: _path));
        }

        [Test]
        public void DisposedManager_ReportsUnsupportedInsteadOfSuccess()
        {
            _manager.Dispose();
            Assert.AreEqual(expected: WorldStateWriteStatus.Unsupported, actual: _manager.SaveWithResult().Status);
            Assert.AreEqual(expected: WorldStateWriteStatus.Unsupported, actual: _manager.ResetWithResult().Status);
        }

        private sealed class RecordingLogger : IGameLogger
        {
            public List<string> Info { get; } = new();

            public void LogDebug(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
                Info.Add(item: message);
            }

            public void LogWarning(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogError(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }
        }
    }
}
