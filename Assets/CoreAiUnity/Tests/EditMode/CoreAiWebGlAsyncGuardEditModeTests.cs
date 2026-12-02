using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Source-level guards for the two async primitives that silently never resume on WebGL/Emscripten:
    /// <c>UniTask.SwitchToThreadPool()</c> (no thread pool in the browser) and <c>Task.Delay</c>
    /// (needs <c>System.Threading.Timer</c>). Both hang the caller forever instead of throwing, so the
    /// only cheap way to keep them out is to pin the guard in a test.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiWebGlAsyncGuardEditModeTests
    {
        private const string SwitchToThreadPoolCall = "UniTask.SwitchToThreadPool()";
        private const string WebGlGuard = "#if !UNITY_WEBGL || UNITY_EDITOR";
        private const string WebGlExclusion = "!UNITY_WEBGL";

        private static string RuntimeRoot =>
            Path.Combine(path1: Application.dataPath, path2: "CoreAiUnity", path3: "Runtime");

        private static string ModsRuntimeRoot =>
            Path.Combine(path1: Application.dataPath, path2: "CoreAIMods", path3: "Runtime");

        [Test]
        public void SwitchToThreadPool_EveryCallSite_IsWebGlGuarded()
        {
            List<string> unguarded = new();

            foreach (string file in Directory.GetFiles(path: RuntimeRoot, searchPattern: "*.cs",
                         searchOption: SearchOption.AllDirectories))
            {
                string[] lines = File.ReadAllLines(path: file);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].Contains(value: SwitchToThreadPoolCall) ||
                        lines[i].TrimStart().StartsWith(value: "//")) continue;

                    if (!IsWebGlGuarded(lines: lines, lineIndex: i))
                        unguarded.Add(item: $"{Path.GetFileName(path: file)}:{i + 1}");
                }
            }

            CollectionAssert.IsEmpty(
                collection: unguarded,
                message: "WebGL has no thread pool: awaiting SwitchToThreadPool there never resumes and the whole " +
                         "tool call hangs until the request timeout. Put each call site inside a compile-time " +
                         $"region that excludes UNITY_WEBGL (for example '{WebGlGuard}'). Unguarded: " +
                         string.Join(separator: ", ", values: unguarded));
        }

        [Test]
        public void LlmEndpointClientFactory_SwitchToThreadPool_ReliesOnEnclosingWebGlExclusion()
        {
            string file = Path.Combine(
                RuntimeRoot, "Source", "Features", "Llm", "Infrastructure", "LlmEndpointClientFactory.cs");
            string[] lines = File.ReadAllLines(path: file);

            int callIndex = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(value: SwitchToThreadPoolCall) &&
                    !lines[i].TrimStart().StartsWith(value: "//"))
                {
                    callIndex = i;
                    break;
                }
            }

            Assert.Greater(
                arg1: callIndex,
                arg2: -1,
                message: $"Expected a '{SwitchToThreadPoolCall}' call site in LlmEndpointClientFactory.cs.");

            string controllingDirective = FindEnclosingDirective(lines: lines, lineIndex: callIndex);

            StringAssert.Contains(
                expected: "COREAI_HAS_LLMUNITY && !UNITY_WEBGL && COREAI_LLM",
                actual: controllingDirective,
                message:
                "ActivateOwnedLlmUnityAsync is compiled only inside the method-level WebGL exclusion, so the " +
                "ThreadPool hop must rely on that outer directive. A nested '#if !UNITY_WEBGL || UNITY_EDITOR' " +
                "wrapper is dead code (the method is never compiled for WebGL) and hides the real guard.");
        }

        [Test]
        public void LlmClientRegistry_OwnedHostDrain_DoesNotUseTaskDelay()
        {
            string source = File.ReadAllText(path: Path.Combine(
                RuntimeRoot, "Source", "Features", "Llm", "Infrastructure", "LlmClientRegistry.cs"));

            StringAssert.DoesNotContain(
                expected: "await Task.Delay(",
                actual: source,
                message:
                "Task.Delay is built on System.Threading.Timer, which does not exist on WebGL: the owned-host " +
                "drain loop would never resume, HostReleaseTask would never complete and the next activation " +
                "would hang in WaitingForHttp forever. Use UniTask.Delay instead.");
            StringAssert.Contains(expected: "await UniTask.Delay(", actual: source);
        }

        [Test]
        public void LuaCsRbxHttpServiceAdapter_AwaitsPreserveUnitySynchronizationContext()
        {
            string source = File.ReadAllText(path: Path.Combine(
                path1: ModsRuntimeRoot, path2: "Scripting", path3: "LuaCs", path4: "LuaCsRbxHttpServiceAdapter.cs"));

            StringAssert.DoesNotMatch(
                pattern: @"\.ConfigureAwait\s*\(\s*(?:\w+\s*:\s*)?false\s*\)",
                actual: source,
                message:
                "Mod HTTP must resume through Unity's synchronization context in a single-threaded WebGL player.");
            // WHY: assert the guarantee — both calls are awaited without hopping context — rather
            // than one spelling of it. The adapter awaits through local Task variables, so matching
            // a literal `await _field.Call(` expression failed on a refactor that never touched the
            // WebGL-relevant behaviour.
            StringAssert.Contains(expected: "_resolver.ResolveAsync(", actual: source);
            StringAssert.Contains(expected: "_transport.SendAsync(", actual: source);
        }

        [Test]
        public void LlmClientRegistry_ReleaseWithNothingToRelease_SkipsTheDrainLoop()
        {
            string source = File.ReadAllText(path: Path.Combine(
                RuntimeRoot, "Source", "Features", "Llm", "Infrastructure", "LlmClientRegistry.cs"));

            // WHY the optional labels: the call sites may name their arguments (location1:, value:, location:).
            Match exchange = Regex.Match(input: source,
                pattern: @"Interlocked\.Exchange\((?:\w+:\s*)?ref runtime\.ReleaseOwnedHostAsync,\s*(?:\w+:\s*)?null\)");
            Match drain = Regex.Match(input: source,
                pattern: @"while \(Volatile\.Read\((?:\w+:\s*)?ref runtime\.InFlightRequests\) > 0\)");
            int exchangeIndex = exchange.Success ? exchange.Index : -1;
            int drainIndex = drain.Success ? drain.Index : -1;

            Assert.Greater(arg1: exchangeIndex, arg2: 0, message: "Owned-host release delegate exchange not found.");
            Assert.Greater(arg1: drainIndex, arg2: 0, message: "Owned-host drain loop not found.");
            Assert.Less(
                arg1: exchangeIndex,
                arg2: drainIndex,
                message:
                "The release delegate must be claimed BEFORE the drain loop, so a deactivation with no owned " +
                "host returns immediately instead of polling (which never ends on WebGL).");
        }

        /// <summary>
        /// Whether any enclosing <c>#if</c> region excludes <c>UNITY_WEBGL</c> for the given line. An outer
        /// compile-time exclusion (for example the method-level
        /// <c>#if COREAI_HAS_LLMUNITY &amp;&amp; !UNITY_WEBGL &amp;&amp; COREAI_LLM</c>) keeps the call out of a
        /// WebGL player just as well as a nearest-directive guard: that region is never compiled for WebGL.
        /// </summary>
        private static bool IsWebGlGuarded(IReadOnlyList<string> lines, int lineIndex)
        {
            int depth = 0;
            bool inElseBranch = false;

            for (int i = lineIndex - 1; i >= 0; i--)
            {
                string trimmed = lines[i].Trim();

                // A region that opened and closed entirely above the call site does not enclose it.
                if (trimmed.StartsWith(value: "#endif"))
                {
                    depth++;
                    continue;
                }

                // Past #else/#elif the #if condition above no longer describes the code at the call site,
                // so it must not be credited as that call site's WebGL guard.
                if (trimmed.StartsWith(value: "#else") || trimmed.StartsWith(value: "#elif"))
                {
                    if (depth == 0) inElseBranch = true;
                    continue;
                }

                if (!trimmed.StartsWith(value: "#if")) continue;

                if (depth > 0)
                {
                    // This #if pairs with an #endif seen above: the pair sits entirely above the call site.
                    depth--;
                    continue;
                }

                // An enclosing region. Its WebGL exclusion covers the call site only when the call site is
                // in the region's initial branch (not an #else/#elif branch).
                if (!inElseBranch && trimmed.Contains(value: WebGlExclusion)) return true;

                inElseBranch = false;
            }

            return false;
        }

        /// <summary>The text of the nearest <c>#if</c> directive enclosing the given line.</summary>
        private static string FindEnclosingDirective(IReadOnlyList<string> lines, int lineIndex)
        {
            int depth = 0;
            for (int i = lineIndex - 1; i >= 0; i--)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith(value: "#endif"))
                {
                    depth++;
                }
                else if (trimmed.StartsWith(value: "#if"))
                {
                    if (depth == 0) return trimmed;

                    depth--;
                }
            }

            return string.Empty;
        }
    }
}
