using System;
using System.IO;
using System.Reflection;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.World;
using CoreAI.Hub;
using CoreAI.Hub.UI;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Regression coverage for the WebGL save-resurrection bug: <see cref="WorldStateManager.Reset"/>
    /// must delete both the save file and its <c>.tmp</c> sibling AND flush the IDBFS tree to
    /// IndexedDB afterwards, or the deleted save resurrects from IndexedDB on the next page reload.
    /// The flush is observed through the internal <c>WebGlFlushSync</c> seam.
    /// </summary>
    public sealed class WorldStateManagerResetPersistenceEditModeTests
    {
        private string _saveFilePath;
        private DirectoryInfo _ownedDirectory;

        [SetUp]
        public void SetUp()
        {
            _ownedDirectory = Directory.CreateDirectory(path: Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAI-world-reset-" + Guid.NewGuid().ToString(format: "N")));
            _saveFilePath = Path.Combine(path1: _ownedDirectory.FullName, path2: "world_state.json");
        }

        [TearDown]
        public void TearDown()
        {
            if (_ownedDirectory != null && _ownedDirectory.Exists) _ownedDirectory.Delete(recursive: true);
        }

        [Test]
        public void LegacyOnlyWorldTab_CancelKeepsExistingSnapshot_ConfirmRemovesIt()
        {
            File.WriteAllText(path: _saveFilePath, contents: "{\"objects\":[]}");
            using WorldStateManager manager = new(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: null,
                allowPrimitives: true, saveFilePath: _saveFilePath) { WebGlFlushSync = () => true };
            HubPageRegistry registry = new();
            HubBuiltInPages.RegisterLegacyWorld(registry: registry, manager: manager);
            Assert.IsTrue(condition: registry.TryGet(pageId: HubBuiltInPages.WorldPageId, factory: out _));
            Assert.IsFalse(condition: registry.TryGet(pageId: WorldStateHubPage.DefaultPageId, factory: out _));
            using HubContractRegressionTests.WindowHarness window = new(registry: registry);
            window.Window.SetCollapsed(collapsed: false);
            window.Window.ActivatePage(pageId: HubBuiltInPages.WorldPageId);
            VisualElement root = window.Window.PopupBounds;
            Button remove = root.Q<Button>(name: "coreai-hub-worldstate-reset");
            HubContractRegressionTests.Submit(control: remove);
            HubContractRegressionTests.Submit(control: root.Q<Button>(name: "coreai-hub-worldstate-cancel"));
            Assert.AreEqual(expected: "{\"objects\":[]}", actual: File.ReadAllText(path: _saveFilePath));
            HubContractRegressionTests.Submit(control: remove);
            HubContractRegressionTests.Submit(control: root.Q<Button>(name: "coreai-hub-worldstate-confirm"));
            Assert.IsFalse(condition: File.Exists(path: _saveFilePath));
        }

        [Test]
        public void Reset_DeletesSaveFileAndTmpFile_AndFlushesPersistence()
        {
            int flushCount = 0;
            using WorldStateManager manager = new(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: null,
                allowPrimitives: true, saveFilePath: _saveFilePath)
            {
                WebGlFlushSync = () =>
                {
                    flushCount++;
                    return true;
                }
            };

            Directory.CreateDirectory(path: Path.GetDirectoryName(path: _saveFilePath));
            File.WriteAllText(path: _saveFilePath, contents: "{}");
            File.WriteAllText(path: _saveFilePath + ".tmp", contents: "{}");

            manager.Reset();

            Assert.IsFalse(condition: File.Exists(path: _saveFilePath), message: "Reset must delete the save file.");
            Assert.IsFalse(condition: File.Exists(path: _saveFilePath + ".tmp"),
                message: "Reset must delete the .tmp file.");
            Assert.AreEqual(expected: 1, actual: flushCount,
                message: "Reset must flush persistence after the deletes, or a WebGL reload resurrects the save.");

            typeof(WorldStateManager).GetMethod(name: "OnApplicationQuitting",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic).Invoke(obj: manager, parameters: null);
            Assert.IsFalse(condition: File.Exists(path: _saveFilePath), message: "An empty automatic save must not recreate the removed file.");
            Assert.AreEqual(expected: 1, actual: flushCount);
        }

        [Test]
        public void Reset_WithoutSaveFile_StillFlushesPersistence()
        {
            int flushCount = 0;
            using WorldStateManager manager = new(logger: GameLoggerUnscopedFallback.Instance, prefabRegistry: null,
                allowPrimitives: true, saveFilePath: _saveFilePath)
            {
                WebGlFlushSync = () =>
                {
                    flushCount++;
                    return true;
                }
            };

            Assert.IsFalse(condition: File.Exists(path: _saveFilePath));
            manager.Reset();

            Assert.AreEqual(expected: 1, actual: flushCount,
                message: "Flush must not be conditioned on the save file existing: a WebGL reload would still " +
                         "serve the IndexedDB copy of a file deleted in an earlier session.");
        }
    }
}
