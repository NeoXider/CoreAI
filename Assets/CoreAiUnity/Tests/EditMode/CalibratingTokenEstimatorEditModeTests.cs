using System;
using System.IO;
using CoreAI.Ai;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers the real BPE token counter (R3): encoding resolution, byte-level BPE merge logic with a
    /// synthetic ranks table, and the automatic heuristic-estimator fallback when the model is unknown or
    /// tokenizer data is unavailable.
    /// </summary>
    public sealed class BpeTokenCounterEditModeTests
    {
        private sealed class StubRanks : IBpeRanksProvider
        {
            private readonly string _data;

            public StubRanks(string data)
            {
                _data = data;
            }

            public Stream OpenRanks(BpeEncoding encoding)
            {
                return new MemoryStream(buffer: System.Text.Encoding.UTF8.GetBytes(s: _data));
            }
        }

        [TestCase(arg1: "gpt-4o", arg2: BpeEncoding.O200kBase)]
        [TestCase(arg1: "gpt-4o-mini", arg2: BpeEncoding.O200kBase)]
        [TestCase(arg1: "o3-mini", arg2: BpeEncoding.O200kBase)]
        [TestCase(arg1: "gpt-4", arg2: BpeEncoding.Cl100kBase)]
        [TestCase(arg1: "gpt-3.5-turbo", arg2: BpeEncoding.Cl100kBase)]
        [TestCase(arg1: "text-embedding-3-small", arg2: BpeEncoding.Cl100kBase)]
        [TestCase(arg1: "mistral-7b", arg2: BpeEncoding.Unknown)]
        [TestCase(arg1: "", arg2: BpeEncoding.Unknown)]
        [TestCase(arg1: null, arg2: BpeEncoding.Unknown)]
        public void EncodingResolver_MapsModelFamilies(string model, BpeEncoding expected)
        {
            Assert.AreEqual(expected: expected, actual: BpeEncodingResolver.Resolve(modelName: model));
        }

        [Test]
        public void CountTokens_UnknownModel_UsesEstimatorFallback()
        {
            BpeTokenCounter counter = new(); // Null ranks provider, default estimator fallback.
            Assert.AreEqual(expected: counter.Fallback.EstimateText(text: "hello world"),
                actual: counter.CountTokens(text: "hello world", modelName: "llama-3"));
        }

        [Test]
        public void CountTokens_KnownModelButNoData_FallsBackToEstimator()
        {
            BpeTokenCounter counter = new(ranksProvider: NullBpeRanksProvider.Instance);
            Assert.AreEqual(expected: counter.Fallback.EstimateText(text: "hello world"),
                actual: counter.CountTokens(text: "hello world", modelName: "gpt-4o"));
        }

        [Test]
        public void CountTokens_NullOrEmpty_ReturnsZero()
        {
            BpeTokenCounter counter = new();
            Assert.AreEqual(expected: 0, actual: counter.CountTokens(text: "", modelName: "gpt-4o"));
            Assert.AreEqual(expected: 0, actual: counter.CountTokens(text: null, modelName: "gpt-4o"));
        }

        [Test]
        public void CountTokens_RealBpe_NoMerge_CountsSingleByteTokens()
        {
            string b64h = Convert.ToBase64String(inArray: new[] { (byte)'h' });
            string b64i = Convert.ToBase64String(inArray: new[] { (byte)'i' });
            string ranks = b64h + " 0\n" + b64i + " 1\n";
            BpeTokenCounter counter = new(ranksProvider: new StubRanks(data: ranks));

            // "hi" -> bytes h,i with no merge rank -> 2 single-byte tokens (real BPE, not the estimator).
            Assert.AreEqual(expected: 2, actual: counter.CountTokens(text: "hi", modelName: "gpt-4"));
        }

        [Test]
        public void CountTokens_RealBpe_WithMerge_MergesPair()
        {
            string b64h = Convert.ToBase64String(inArray: new[] { (byte)'h' });
            string b64i = Convert.ToBase64String(inArray: new[] { (byte)'i' });
            string b64hi = Convert.ToBase64String(inArray: new[] { (byte)'h', (byte)'i' });
            string ranks = b64h + " 0\n" + b64i + " 1\n" + b64hi + " 2\n";
            BpeTokenCounter counter = new(ranksProvider: new StubRanks(data: ranks));

            // "hi" merges h+i into the rank-2 piece -> 1 token.
            Assert.AreEqual(expected: 1, actual: counter.CountTokens(text: "hi", modelName: "gpt-4"));
        }
    }

    public sealed class CalibratingTokenEstimatorEditModeTests
    {
        private sealed class MemoryCalibrationStore : ITokenCalibrationStore
        {
            public readonly System.Collections.Generic.Dictionary<string, double> Values = new();

            public bool TryLoadScale(string modelKey, out double scale)
            {
                return Values.TryGetValue(key: modelKey, value: out scale);
            }

            public void SaveScale(string modelKey, double scale)
            {
                Values[key: modelKey] = scale;
            }
        }

        [Test]
        public void EstimateText_AllLatin_EqualsLegacyCharsDivFour()
        {
            CalibratingTokenEstimator estimator = new(settings: new CoreAISettingsOptions());
            string text = "The quick brown fox jumps over the lazy dog. 12345!?";

            Assert.AreEqual(expected: LegacyEstimate(text: text), actual: estimator.EstimateText(text: text));
        }

        [Test]
        public void EstimateText_Cyrillic_EstimatesMoreThanLegacyCharsDivFour()
        {
            CalibratingTokenEstimator estimator = new(settings: new CoreAISettingsOptions());
            string text = "\u041f\u0440\u0438\u0432\u0435\u0442 \u043c\u0438\u0440, " +
                          "\u043f\u0440\u043e\u0432\u0435\u0440\u043a\u0430 " +
                          "\u0442\u043e\u043a\u0435\u043d\u043e\u0432";

            Assert.Greater(arg1: estimator.EstimateText(text: text), arg2: LegacyEstimate(text: text));
        }

        [Test]
        public void RecordObservation_WhenEnabled_MovesScaleUpWithinClamp()
        {
            CalibratingTokenEstimator estimator = new(settings: new CoreAISettingsOptions());

            estimator.RecordObservation(estimatedPromptTokens: 100, realPromptTokens: 200);

            Assert.Greater(arg1: estimator.CurrentScale, arg2: 1.0d);
            Assert.LessOrEqual(arg1: estimator.CurrentScale, arg2: 2.0d);
        }

        [Test]
        public void RecordObservation_WhenDisabled_LeavesScaleAtOne()
        {
            CalibratingTokenEstimator estimator = new(settings: new CoreAISettingsOptions
            {
                EnableTokenCalibration = false
            });

            estimator.RecordObservation(estimatedPromptTokens: 100, realPromptTokens: 200);

            Assert.AreEqual(expected: 1.0d, actual: estimator.CurrentScale, delta: 0.0001d);
        }

        [Test]
        public void EstimateText_AllLatinAfterObservation_ReflectsScale()
        {
            CalibratingTokenEstimator estimator = new(settings: new CoreAISettingsOptions());
            string text = new(c: 'a', count: 100);
            int legacy = LegacyEstimate(text: text);

            estimator.RecordObservation(estimatedPromptTokens: 100, realPromptTokens: 200);

            Assert.Greater(arg1: estimator.EstimateText(text: text), arg2: legacy);
            Assert.AreEqual(
                expected: (int)Math.Ceiling(a: legacy * estimator.CurrentScale),
                actual: estimator.EstimateText(text: text));
        }

        [Test]
        public void Constructor_WithPersistedScale_LoadsModelSpecificCalibration()
        {
            MemoryCalibrationStore store = new();
            CoreAISettingsOptions settings = new()
            {
                TokenCalibrationModelKey = "qwen-test"
            };

            CalibratingTokenEstimator first = new(settings: settings, store: store);
            first.RecordObservation(estimatedPromptTokens: 100, realPromptTokens: 200);
            double saved = store.Values[key: "qwen-test"];

            CalibratingTokenEstimator second = new(settings: settings, store: store);

            Assert.AreEqual(expected: saved, actual: second.CurrentScale, delta: 0.0001d);
        }

        private static int LegacyEstimate(string text)
        {
            return string.IsNullOrEmpty(value: text) ? 0 : Math.Max(val1: 1, val2: (text.Length + 3) / 4);
        }
    }
}

namespace CoreAI.Tests.EditMode
{
    public sealed class FileTokenCalibrationStoreEditModeTests
    {
        private string _directory;
        private string _path;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiCalibration_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _directory);
            _path = Path.Combine(path1: _directory, path2: "scales.json");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(path: _directory)) Directory.Delete(path: _directory, recursive: true);
        }

        [Test]
        public void SaveScale_IndependentStores_PreserveCommittedModelValues()
        {
            Infrastructure.Llm.FileTokenCalibrationStore first = new(filePath: _path);
            Infrastructure.Llm.FileTokenCalibrationStore second =
                new(filePath: Path.Combine(path1: _directory, path2: ".", path3: "scales.json"));
            Assert.IsFalse(condition: second.TryLoadScale(modelKey: "second", scale: out _));

            first.SaveScale(modelKey: "first", scale: 1.25d);
            second.SaveScale(modelKey: "second", scale: 1.5d);

            Assert.IsTrue(condition: first.TryLoadScale(modelKey: "second", scale: out double secondScale));
            Assert.AreEqual(expected: 1.5d, actual: secondScale);
            Assert.IsTrue(condition: second.TryLoadScale(modelKey: "first", scale: out double firstScale));
            Assert.AreEqual(expected: 1.25d, actual: firstScale);
        }

        [TestCase(arg: "not json")]
        [TestCase(arg: "null")]
        public void SaveScale_UnreadableDocument_PreservesBytesAndDoesNotPublish(string contents)
        {
            File.WriteAllText(path: _path, contents: contents);
            Infrastructure.Llm.FileTokenCalibrationStore store = new(filePath: _path);

            store.SaveScale(modelKey: "model", scale: 1.5d);

            Assert.AreEqual(expected: contents, actual: File.ReadAllText(path: _path));
            Assert.IsFalse(condition: store.TryLoadScale(modelKey: "model", scale: out double scale));
            Assert.AreEqual(expected: 1d, actual: scale);
        }

        [TestCase(arg: "Infinity")]
        [TestCase(arg: "-Infinity")]
        [TestCase(arg: "NaN")]
        [TestCase(arg: "0")]
        [TestCase(arg: "-1")]
        public void TryLoadScale_InvalidPersistedNumber_ReturnsUncalibratedFallback(string value)
        {
            File.WriteAllText(path: _path, contents: "{\"model\":" + value + "}");
            Infrastructure.Llm.FileTokenCalibrationStore store = new(filePath: _path);

            Assert.IsFalse(condition: store.TryLoadScale(modelKey: "model", scale: out double scale));
            Assert.AreEqual(expected: 1d, actual: scale);
        }

        [Test]
        public void SaveScale_FailedWrite_DoesNotPublishAndCanRetryAfterRecovery()
        {
            string parentFile = Path.Combine(path1: _directory, path2: "parent");
            File.WriteAllText(path: parentFile, contents: "blocks the directory");
            Infrastructure.Llm.FileTokenCalibrationStore store =
                new(filePath: Path.Combine(path1: parentFile, path2: "scales.json"));

            store.SaveScale(modelKey: "model", scale: 1.5d);
            Assert.IsFalse(condition: store.TryLoadScale(modelKey: "model", scale: out double failedScale));
            Assert.AreEqual(expected: 1d, actual: failedScale);

            File.Delete(path: parentFile);
            store.SaveScale(modelKey: "model", scale: 1.25d);
            Assert.IsTrue(condition: store.TryLoadScale(modelKey: "model", scale: out double recoveredScale));
            Assert.AreEqual(expected: 1.25d, actual: recoveredScale);
            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.tmp",
                searchOption: SearchOption.AllDirectories));
        }

        [Test]
        public void SaveScale_ConcurrentStores_PreserveEveryDistinctModel()
        {
            System.Threading.Tasks.Parallel.For(fromInclusive: 0, toExclusive: 24, index =>
            {
                Infrastructure.Llm.FileTokenCalibrationStore writer = new(filePath: _path);
                writer.SaveScale(modelKey: "model-" + index, scale: 1d + index / 100d);
            });

            Infrastructure.Llm.FileTokenCalibrationStore reader = new(filePath: _path);
            for (int index = 0; index < 24; index++)
            {
                Assert.IsTrue(condition: reader.TryLoadScale(modelKey: "model-" + index, scale: out double scale));
                Assert.AreEqual(expected: 1d + index / 100d, actual: scale);
            }

            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.tmp"));
        }
    }
}
