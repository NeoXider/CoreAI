using System;
using System.Collections.Generic;
using System.IO;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.Logging;
using CoreAI.Look;
using NUnit.Framework;
using Object = UnityEngine.Object;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The graphics options file: round trip across store instances (a restart), defaults for a missing
    /// file, defaults plus exactly one warning for a corrupt one, and a reported failure when the write
    /// will not survive a WebGL reload.
    /// </summary>
    public sealed class FileGraphicsOptionsStoreEditModeTests
    {
        private string _directory;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(path1: Path.GetTempPath(),
                path2: "cai-graphics-" + Guid.NewGuid().ToString(format: "N").Substring(startIndex: 0, length: 10));
            Directory.CreateDirectory(path: _directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _directory)) Directory.Delete(path: _directory, recursive: true);
        }

        [Test]
        public void MissingFile_LoadsDefaults_WithoutAWarning()
        {
            CapturingLogger logger = new();
            FileGraphicsOptionsStore store = new(path: FilePath(), logger: logger, () => true);

            GraphicsOptions loaded = store.Load();

            Assert.AreEqual(expected: GraphicsOptions.Default, actual: loaded);
            Assert.IsEmpty(collection: logger.Warnings);
            Assert.IsEmpty(collection: logger.Errors);
        }

        [Test]
        public void SavedOptions_SurviveANewStoreInstance()
        {
            GraphicsOptions options = new(preset: GraphicsQualityPreset.Low, postProcessing: true,
                antiAliasing: GraphicsAntiAliasing.Fxaa, renderScale: 0.9f);
            FileGraphicsOptionsStore writer = new(path: FilePath(), logger: new CapturingLogger(), () => true);

            bool saved = writer.Save(options: options);
            FileGraphicsOptionsStore reader = new(path: FilePath(), logger: new CapturingLogger(), () => true);
            GraphicsOptionsService restarted = new(store: reader, platformDefaultPreset: GraphicsQualityPreset.High);

            Assert.IsTrue(condition: saved);
            Assert.AreEqual(expected: options, actual: restarted.Options);
            Assert.AreEqual(expected: GraphicsQualityPreset.Low, actual: restarted.Effective.Preset);
            Assert.IsTrue(condition: restarted.Effective.PostProcessing);
            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.tmp"),
                message: "the temp file is cleaned up");
        }

        [Test]
        public void SecondSave_ReplacesTheFirst()
        {
            FileGraphicsOptionsStore store = new(path: FilePath(), logger: new CapturingLogger(), () => true);

            store.Save(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low));
            store.Save(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.High));

            Assert.AreEqual(expected: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.High),
                actual: store.Load());
        }

        [Test]
        public void CorruptFile_LoadsDefaults_WithExactlyOneWarning()
        {
            File.WriteAllText(path: FilePath(), contents: "{ this is not json");
            CapturingLogger logger = new();
            FileGraphicsOptionsStore store = new(path: FilePath(), logger: logger, () => true);

            GraphicsOptions first = store.Load();
            GraphicsOptions second = store.Load();

            Assert.AreEqual(expected: GraphicsOptions.Default, actual: first);
            Assert.AreEqual(expected: GraphicsOptions.Default, actual: second);
            Assert.AreEqual(expected: 1, actual: logger.Warnings.Count,
                message: string.Join(separator: "\n", values: logger.Warnings));
            StringAssert.Contains(expected: FileGraphicsOptionsStore.FileName, actual: logger.Warnings[index: 0]);
            Assert.IsEmpty(collection: logger.Errors);
        }

        [Test]
        public void CorruptFile_IsReplacedByTheNextSave()
        {
            File.WriteAllText(path: FilePath(), contents: "[]");
            FileGraphicsOptionsStore store = new(path: FilePath(), logger: new CapturingLogger(), () => true);
            store.Load();

            store.Save(options: GraphicsOptions.Default.WithFog(value: false));

            Assert.AreEqual(expected: GraphicsOptions.Default.WithFog(value: false),
                actual: new FileGraphicsOptionsStore(path: FilePath(), logger: new CapturingLogger(), () => true)
                    .Load());
        }

        [Test]
        public void WriteThatWillNotSurviveAReload_IsReportedAsAFailure()
        {
            CapturingLogger logger = new();
            FileGraphicsOptionsStore store = new(path: FilePath(), logger: logger, () => false);

            bool saved = store.Save(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Medium));

            Assert.IsFalse(condition: saved);
            Assert.AreEqual(expected: 1, actual: logger.Errors.Count);
            StringAssert.Contains(expected: "will not survive", actual: logger.Errors[index: 0]);
        }

        [Test]
        public void DefaultPath_LivesUnderTheStorageRoot()
        {
            using (CoreAiStorageRoot.Override(rootDirectory: _directory))
            {
                FileGraphicsOptionsStore store = new(logger: new CapturingLogger(), durabilityCheck: () => true);

                StringAssert.StartsWith(expected: Path.GetFullPath(path: _directory), actual: store.FilePath);
                StringAssert.EndsWith(expected: FileGraphicsOptionsStore.FileName, actual: store.FilePath);
            }
        }

        private string FilePath()
        {
            return Path.Combine(path1: _directory, path2: FileGraphicsOptionsStore.FileName);
        }

        private sealed class CapturingLogger : IGameLogger
        {
            public List<string> Warnings { get; } = new();

            public List<string> Errors { get; } = new();

            public void LogDebug(GameLogFeature feature, string message, Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, Object context = null)
            {
                Warnings.Add(item: message);
            }

            public void LogError(GameLogFeature feature, string message, Object context = null)
            {
                Errors.Add(item: message);
            }
        }
    }
}
