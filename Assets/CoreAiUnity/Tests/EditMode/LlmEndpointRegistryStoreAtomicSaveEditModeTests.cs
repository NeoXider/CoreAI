using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// <see cref="FileLlmEndpointRegistryStore"/> must never leave the registry file missing or truncated:
    /// a failed swap has to keep the previously persisted endpoints, profiles and role assignments.
    /// </summary>
    [TestFixture]
    public sealed class LlmEndpointRegistryStoreAtomicSaveEditModeTests
    {
        private string _directory;
        private string _path;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(path1: Path.GetTempPath(),
                path2: "CoreAiRegistryStore_" + Guid.NewGuid().ToString(format: "N"));
            Directory.CreateDirectory(path: _directory);
            _path = Path.Combine(path1: _directory, path2: "llm-endpoints.json");
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(path: _directory)) Directory.Delete(path: _directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        [Test]
        public void Save_WhenWebGlPersistenceIsDisabled_ReportsFailureInsteadOfSuccess()
        {
            FileLlmEndpointRegistryStore store = new(path: _path, () => false);
            IOException failure = Assert.Throws<IOException>(() => store.Save(state: StateWith(endpointId: "cloud")));
            StringAssert.Contains(expected: "automatic persistence", actual: failure.Message);
        }

        [Test]
        public void Save_Twice_ReplacesContentAndLeavesNoTempFile()
        {
            FileLlmEndpointRegistryStore store = new(path: _path);
            store.Save(state: StateWith(endpointId: "first"));
            store.Save(state: StateWith(endpointId: "second"));

            Assert.AreEqual(expected: "second", actual: store.Load().Endpoints.Single().EndpointId);
            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.tmp"),
                message: "The temp file must not survive a successful save.");
        }

        [Test]
        public void Save_WhenTheSwapFails_KeepsThePreviouslyPersistedStateAndCleansUp()
        {
            FileLlmEndpointRegistryStore store = new(path: _path);
            store.Save(state: StateWith(endpointId: "first"));

            using (new FileStream(path: _path, mode: FileMode.Open, access: FileAccess.ReadWrite,
                       share: FileShare.None))
            {
                Assert.Catch(() => store.Save(state: StateWith(endpointId: "second")));
            }

            Assert.IsTrue(condition: File.Exists(path: _path),
                message: "A failed save must not delete the existing registry file.");
            Assert.AreEqual(expected: "first", actual: store.Load().Endpoints.Single().EndpointId);
            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.tmp"),
                message: "A failed save must clean up its temp file.");
        }

        [Test]
        public void Save_ConcurrentInstancesUsingEquivalentPaths_CommitCompleteSnapshots()
        {
            FileLlmEndpointRegistryStore first = new(path: _path);
            FileLlmEndpointRegistryStore second =
                new(path: Path.Combine(path1: _directory, path2: ".", path3: "llm-endpoints.json"));

            Assert.DoesNotThrow(() => Parallel.For(fromInclusive: 0, toExclusive: 64, index =>
            {
                FileLlmEndpointRegistryStore writer = index % 2 == 0 ? first : second;
                writer.Save(state: StateWith(endpointId: "endpoint-" + index));
                Assert.That(actual: writer.Load().Endpoints.Single().EndpointId,
                    expression: Does.StartWith(expected: "endpoint-"));
            }));

            Assert.AreEqual(expected: 1, actual: new FileLlmEndpointRegistryStore(path: _path).Load().Endpoints.Count);
            Assert.IsEmpty(collection: Directory.GetFiles(path: _directory, searchPattern: "*.tmp"));
        }

        private static LlmEndpointRegistryState StateWith(string endpointId)
        {
            return new LlmEndpointRegistryState
            {
                Endpoints = new[]
                {
                    new LlmEndpointDescriptor
                    {
                        EndpointId = endpointId,
                        DisplayName = endpointId,
                        BaseUrl = "http://localhost:1234/v1",
                        Model = "test-model"
                    }
                }
            };
        }
    }
}
