using System.Collections.Generic;
using CoreAI.Ai;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// <see cref="LlmToolArgumentNormalizer"/> is the single chokepoint every tool-call
    /// shape (native policy, text-extracted, skill resolver) must go through, because
    /// MEAI's <c>AIFunctionFactory</c> cannot bind Newtonsoft tokens to string parameters.
    /// These tests pin the normalization contract so the three call sites cannot drift apart.
    /// </summary>
    public sealed class LlmToolArgumentNormalizerEditModeTests
    {
        [Test]
        public void NormalizeValue_NullToken_ReturnsNull()
        {
            Assert.IsNull(anObject: LlmToolArgumentNormalizer.NormalizeValue(token: null));
        }

        [Test]
        public void NormalizeValue_NullAndUndefinedJson_ReturnsNull()
        {
            Assert.IsNull(anObject: LlmToolArgumentNormalizer.NormalizeValue(token: JToken.Parse(json: "null")));
            Assert.IsNull(anObject: LlmToolArgumentNormalizer.NormalizeValue(token: JToken.Parse(json: "undefined")));
        }

        [Test]
        public void NormalizeValue_ObjectToken_ReturnsCompactJsonString()
        {
            JToken token = JToken.Parse(json: "{\"a\": 1, \"b\": [true]}");

            object result = LlmToolArgumentNormalizer.NormalizeValue(token: token);

            Assert.AreEqual(expected: "{\"a\":1,\"b\":[true]}", actual: result);
        }

        [Test]
        public void NormalizeValue_ArrayToken_ReturnsCompactJsonString()
        {
            JToken token = JToken.Parse(json: "[1, \"x\"]");

            object result = LlmToolArgumentNormalizer.NormalizeValue(token: token);

            Assert.AreEqual(expected: "[1,\"x\"]", actual: result);
        }

        [Test]
        public void NormalizeValue_ScalarToken_UnwrapsClrValue()
        {
            Assert.AreEqual(expected: "hi",
                actual: LlmToolArgumentNormalizer.NormalizeValue(token: JToken.Parse(json: "\"hi\"")));
            Assert.AreEqual(expected: 7L,
                actual: LlmToolArgumentNormalizer.NormalizeValue(token: JToken.Parse(json: "7")));
            Assert.AreEqual(expected: true,
                actual: LlmToolArgumentNormalizer.NormalizeValue(token: JToken.Parse(json: "true")));
        }

        [Test]
        public void NormalizeDictionaryValues_NullDictionary_DoesNotThrow()
        {
            Assert.DoesNotThrow(() => LlmToolArgumentNormalizer.NormalizeDictionaryValues(arguments: null));
        }

        [Test]
        public void NormalizeDictionaryValues_TokenValues_BecomeStringsInPlace()
        {
            Dictionary<string, object> arguments = new()
            {
                [key: "obj"] = JObject.Parse(json: "{\"a\":1}"),
                [key: "arr"] = JArray.Parse(json: "[1,2]"),
                [key: "plain"] = "keep",
                [key: "num"] = 5
            };

            LlmToolArgumentNormalizer.NormalizeDictionaryValues(arguments: arguments);

            Assert.AreEqual(expected: "{\"a\":1}", actual: arguments[key: "obj"]);
            Assert.AreEqual(expected: "[1,2]", actual: arguments[key: "arr"]);
            Assert.AreEqual(expected: "keep", actual: arguments[key: "plain"]);
            Assert.AreEqual(expected: 5, actual: arguments[key: "num"]);
        }

        [Test]
        public void NormalizedCopy_NullSource_ReturnsNull()
        {
            Assert.IsNull(anObject: LlmToolArgumentNormalizer.NormalizedCopy(arguments: null));
        }

        [Test]
        public void NormalizedCopy_NormalizesCopyAndKeepsSourceTokens()
        {
            JObject rawObject = JObject.Parse(json: "{\"a\":1}");
            Dictionary<string, object> source = new() { [key: "obj"] = rawObject };

            Dictionary<string, object> copy =
                LlmToolArgumentNormalizer.NormalizedCopy(arguments: source);

            Assert.AreEqual(expected: "{\"a\":1}", actual: copy[key: "obj"]);
            Assert.AreSame(expected: rawObject, actual: source[key: "obj"]);
        }
    }
}
