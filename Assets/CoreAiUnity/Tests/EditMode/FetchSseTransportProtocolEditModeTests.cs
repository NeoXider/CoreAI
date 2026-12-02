using System.Collections.Generic;
using System.Linq;
using CoreAI.Infrastructure.Llm;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Wire-format tests for the WebGL fetch/SSE bridge protocol helpers. The transport class
    /// itself only compiles on the WebGL player, so this is the C#-side coverage of the bridge:
    /// the newline-flattened header strings crossing the jslib boundary in both directions and
    /// the cancel-message contract. The JS side is covered by
    /// <c>Assets/CoreAiUnity/Tests/Node~/fetch_sse_jslib_test.js</c> (run with node).
    /// </summary>
    public class FetchSseTransportProtocolEditModeTests
    {
        private static KeyValuePair<string, string> H(string k, string v)
        {
            return new KeyValuePair<string, string>(key: k, value: v);
        }

        [Test]
        public void BuildHeaderString_AddsContentTypeWhenMissing()
        {
            string flat = FetchSseTransportProtocol.BuildHeaderString(
                headers: new List<KeyValuePair<string, string>> { H(k: "Authorization", v: "Bearer k") });

            StringAssert.Contains(expected: "Authorization:Bearer k", actual: flat);
            StringAssert.Contains(expected: "Content-Type:application/json", actual: flat);
        }

        [Test]
        public void BuildHeaderString_NullOrEmptyHeaders_StillEmitsContentType()
        {
            Assert.AreEqual(expected: "Content-Type:application/json",
                actual: FetchSseTransportProtocol.BuildHeaderString(headers: null));
            Assert.AreEqual(expected: "Content-Type:application/json",
                actual: FetchSseTransportProtocol.BuildHeaderString(headers: new List<KeyValuePair<string, string>>()));
        }

        [Test]
        public void BuildHeaderString_PreservesExistingContentType_CaseInsensitive()
        {
            string flat = FetchSseTransportProtocol.BuildHeaderString(
                headers: new List<KeyValuePair<string, string>> { H(k: "content-type", v: "text/event-stream") });

            StringAssert.Contains(expected: "content-type:text/event-stream", actual: flat);
            StringAssert.DoesNotContain(expected: "application/json", actual: flat);
        }

        [Test]
        public void BuildHeaderString_StripsCrLfFromNamesAndValues()
        {
            // A CR/LF inside a value would break the one-header-per-line wire format (header
            // injection) or make the browser's fetch throw synchronously on an invalid header.
            string flat = FetchSseTransportProtocol.BuildHeaderString(
                headers: new List<KeyValuePair<string, string>>
                {
                    H(k: "X-Trace\r\n", v: "abc\r\ndef"),
                    H(k: "Authorization", v: "Bearer k\n")
                });

            string[] lines = flat.Split(separator: '\n');
            Assert.AreEqual(expected: 3, actual: lines.Length, message: flat);
            Assert.AreEqual(expected: "X-Trace:abcdef", actual: lines[0]);
            Assert.AreEqual(expected: "Authorization:Bearer k", actual: lines[1]);
            Assert.AreEqual(expected: "Content-Type:application/json", actual: lines[2]);
        }

        [Test]
        public void BuildHeaderString_SkipsEmptyHeaderNames()
        {
            string flat = FetchSseTransportProtocol.BuildHeaderString(
                headers: new List<KeyValuePair<string, string>> { H(k: "", v: "value"), H(k: "\r\n", v: "x") });

            Assert.AreEqual(expected: "Content-Type:application/json", actual: flat);
        }

        [Test]
        public void ParseFlatHeaders_RoundTripsAndIsCaseInsensitive()
        {
            IReadOnlyDictionary<string, IEnumerable<string>> map =
                FetchSseTransportProtocol.ParseFlatHeaders(flat: "Content-Type: text/event-stream\nRetry-After: 14");

            Assert.AreEqual(expected: "text/event-stream", actual: map[key: "content-type"].Single());
            Assert.AreEqual(expected: "14", actual: map[key: "RETRY-AFTER"].Single());
        }

        [Test]
        public void ParseFlatHeaders_CollectsRepeatedHeaderValues()
        {
            IReadOnlyDictionary<string, IEnumerable<string>> map =
                FetchSseTransportProtocol.ParseFlatHeaders(flat: "Set-Cookie: a=1\nSet-Cookie: b=2");

            CollectionAssert.AreEqual(expected: new[] { "a=1", "b=2" }, actual: map[key: "Set-Cookie"].ToArray());
        }

        [Test]
        public void ParseFlatHeaders_SkipsMalformedLines()
        {
            IReadOnlyDictionary<string, IEnumerable<string>> map =
                FetchSseTransportProtocol.ParseFlatHeaders(flat: "no-colon-line\n:empty-name\nOk: yes\n\n");

            Assert.AreEqual(expected: 1, actual: map.Count);
            Assert.AreEqual(expected: "yes", actual: map[key: "Ok"].Single());
        }

        [Test]
        public void ParseFlatHeaders_EmptyInput_ReturnsEmptyMap()
        {
            Assert.AreEqual(expected: 0, actual: FetchSseTransportProtocol.ParseFlatHeaders(flat: null).Count);
            Assert.AreEqual(expected: 0, actual: FetchSseTransportProtocol.ParseFlatHeaders(flat: "").Count);
        }

        [Test]
        public void ParseFlatHeaders_ValueMayContainColons()
        {
            IReadOnlyDictionary<string, IEnumerable<string>> map =
                FetchSseTransportProtocol.ParseFlatHeaders(flat: "Location: https://a.example:8443/x");

            Assert.AreEqual(expected: "https://a.example:8443/x", actual: map[key: "Location"].Single());
        }

        [TestCase(arg1: "cancelled", arg2: true)]
        [TestCase(arg1: "canceled", arg2: true)]
        [TestCase(arg1: "Cancelled", arg2: true)]
        [TestCase(arg1: "CANCELED", arg2: true)]
        [TestCase(arg1: "Timeout", arg2: false)]
        [TestCase(arg1: "Failed to fetch", arg2: false)]
        [TestCase(arg1: "", arg2: false)]
        [TestCase(arg1: null, arg2: false)]
        public void IsCancelledMessage_MatchesOnlyCancelSpellings(string message, bool expected)
        {
            Assert.AreEqual(expected: expected, actual: FetchSseTransportProtocol.IsCancelledMessage(message: message));
        }
    }
}
