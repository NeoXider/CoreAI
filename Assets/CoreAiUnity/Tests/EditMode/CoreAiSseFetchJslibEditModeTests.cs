using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    public sealed class CoreAiSseFetchJslibEditModeTests
    {
        private static string ReadBridge()
        {
            string path = Path.Combine(
                Application.dataPath,
                "CoreAiUnity",
                "Runtime",
                "Plugins",
                "WebGL",
                "CoreAiSseFetch.jslib");

            return File.ReadAllText(path: path);
        }

        [Test]
        public void Bridge_CSharpCallbacks_AreCalledThroughSafeWrappers()
        {
            string js = ReadBridge();

            StringAssert.Contains(expected: "function callOpen", actual: js);
            StringAssert.Contains(expected: "function callChunk", actual: js);
            StringAssert.Contains(expected: "function callDone", actual: js);
            StringAssert.Contains(expected: "function callError", actual: js);
            StringAssert.Contains(expected: "CoreAi_FetchSseSelfTest: function", actual: js);

            Assert.AreEqual(
                expected: 7,
                actual: Regex.Matches(input: js, pattern: @"makeDynCall\(").Count,
                message: "Every direct makeDynCall should live in a safe production or WebGL self-test wrapper.");
        }

        [Test]
        public void Bridge_CancelledFetch_DoesNotCallErrorCallback()
        {
            string js = ReadBridge();

            StringAssert.Contains(expected: "if (msg !== 'cancelled')", actual: js);
            StringAssert.Contains(expected: "callError(msg, 'read-error')", actual: js);
            StringAssert.Contains(expected: "callError(msg, 'fetch-rejected')", actual: js);
        }

        [Test]
        public void Bridge_Abort_IsGuardedAgainstBrowserCallbackFailures()
        {
            string js = ReadBridge();

            StringAssert.Contains(expected: "CoreAi_FetchSseAbort: function", actual: js);
            StringAssert.Contains(expected: "try {", actual: js);
            StringAssert.Contains(expected: "if (c && c.abort) c.abort();", actual: js);
            StringAssert.Contains(expected: "abort failed", actual: js);
        }
    }
}
