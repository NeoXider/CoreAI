using System.Collections.Generic;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for the model-discovery helpers behind
    /// <see cref="CoreAiBackend.ListModelsAsync"/>: URL building
    /// (<see cref="CoreAiBackend.BuildModelsUrl"/>) and response parsing
    /// (<see cref="CoreAiBackend.ParseModelIds"/>), both pure and network-free.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiBackendModelDiscoveryEditModeTests
    {
        // ===================== BuildModelsUrl =====================

        [Test]
        public void BuildModelsUrl_AppendsModelsSegment()
        {
            Assert.AreEqual(
                expected: "http://127.0.0.1:1234/v1/models",
                actual: CoreAiBackend.BuildModelsUrl(baseUrl: "http://127.0.0.1:1234/v1"));
        }

        [Test]
        public void BuildModelsUrl_TrimsTrailingSlashBeforeAppending()
        {
            Assert.AreEqual(
                expected: "http://127.0.0.1:1234/v1/models",
                actual: CoreAiBackend.BuildModelsUrl(baseUrl: "http://127.0.0.1:1234/v1/"));
        }

        [Test]
        public void BuildModelsUrl_AlreadyModelsUrl_IsIdempotent()
        {
            Assert.AreEqual(
                expected: "http://127.0.0.1:1234/v1/models",
                actual: CoreAiBackend.BuildModelsUrl(baseUrl: "http://127.0.0.1:1234/v1/models"));
        }

        [Test]
        public void BuildModelsUrl_ModelsSuffixMatch_IsCaseInsensitive()
        {
            Assert.AreEqual(
                expected: "http://localhost/v1/MODELS",
                actual: CoreAiBackend.BuildModelsUrl(baseUrl: "http://localhost/v1/MODELS"));
        }

        [Test]
        public void BuildModelsUrl_ModelsUrlWithTrailingSlash_IsNormalizedNotDoubled()
        {
            Assert.AreEqual(
                expected: "http://localhost/v1/models",
                actual: CoreAiBackend.BuildModelsUrl(baseUrl: "http://localhost/v1/models/"));
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        public void BuildModelsUrl_BlankInput_ReturnsEmpty(string baseUrl)
        {
            Assert.AreEqual(expected: "", actual: CoreAiBackend.BuildModelsUrl(baseUrl: baseUrl));
        }

        // ===================== ParseModelIds =====================

        [Test]
        public void ParseModelIds_StandardEnvelope_ReturnsIdsInServerOrder()
        {
            IReadOnlyList<string> ids =
                CoreAiBackend.ParseModelIds(json: "{\"data\":[{\"id\":\"a\"},{\"id\":\"b\"}]}");

            CollectionAssert.AreEqual(expected: new[] { "a", "b" }, actual: ids);
        }

        [Test]
        public void ParseModelIds_BareTopLevelArray_IsAccepted()
        {
            IReadOnlyList<string> ids =
                CoreAiBackend.ParseModelIds(json: "[{\"id\":\"x\"},{\"id\":\"y\"}]");

            CollectionAssert.AreEqual(expected: new[] { "x", "y" }, actual: ids);
        }

        [Test]
        public void ParseModelIds_DuplicateIds_AreDeDuplicatedPreservingFirstSeenOrder()
        {
            IReadOnlyList<string> ids = CoreAiBackend.ParseModelIds(
                json: "{\"data\":[{\"id\":\"b\"},{\"id\":\"a\"},{\"id\":\"b\"},{\"id\":\"a\"}]}");

            CollectionAssert.AreEqual(expected: new[] { "b", "a" }, actual: ids);
        }

        [TestCase(arguments: null)]
        [TestCase(arg: "")]
        [TestCase(arg: "   ")]
        [TestCase(arg: "<html>502 Bad Gateway</html>")]
        [TestCase(arg: "{\"data\":[{\"id\":\"a\"}")]
        public void ParseModelIds_BlankOrMalformedBody_ReturnsEmptyList(string json)
        {
            Assert.AreEqual(expected: 0, actual: CoreAiBackend.ParseModelIds(json: json).Count);
        }

        [Test]
        public void ParseModelIds_EnvelopeWithoutDataArray_ReturnsEmptyList()
        {
            Assert.AreEqual(expected: 0, actual: CoreAiBackend.ParseModelIds(json: "{\"object\":\"list\"}").Count);
        }
    }
}
