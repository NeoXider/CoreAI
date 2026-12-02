using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode.Decisions
{
    /// <summary>
    /// Architecture fitness of the decision core (<c>Docs/ARCHITECTURE_RULES.md</c> §5): engine-free, no static
    /// service locator or settings singleton, explicit types, no timer-backed or thread-pool primitives (dead in a
    /// WebGL player), no blocking waits, no socket of its own outside the one GET seam, and a <c>.meta</c> beside
    /// every file.
    /// </summary>
    [TestFixture]
    public sealed class DecisionArchitectureFitnessEditModeTests
    {
        private const string Folder = "Assets/CoreAI/Runtime/Core/Features/Decisions";

        private const string GetSeamFile = "DecisionCapability.cs";

        private static readonly (string Rule, Regex Pattern)[] Forbidden =
        {
            ("engine reference", new Regex(pattern: @"\bUnityEngine\b")),
            ("static settings", new Regex(pattern: @"\bCoreAISettings\.")),
            ("static singleton", new Regex(pattern: @"\bstatic\s+(?:readonly\s+)?\w+\s+Instance\b")),
            ("implicit type", new Regex(pattern: @"\bvar\s+[A-Za-z_(]")),
            ("pool continuation", new Regex(pattern: @"\bRunContinuationsAsynchronously\b")),
            ("timer cancellation", new Regex(pattern: @"\.CancelAfter\s*\(")),
            ("timer delay", new Regex(pattern: @"\bTask\.Delay\s*\(")),
            ("thread pool", new Regex(pattern: @"\bTask\.Run\s*\(|\bThreadPool\b|\bnew\s+Thread\s*\(")),
            ("context escape", new Regex(pattern: @"\.ConfigureAwait\s*\(\s*(?:\w+\s*:\s*)?false\s*\)")),
            ("blocking wait",
                new Regex(
                    pattern:
                    @"\.Wait\s*\(|\bThread\.Sleep\s*\(|\)\s*\.Result\b|GetAwaiter\s*\(\s*\)\s*\.\s*GetResult")),
            ("async void", new Regex(pattern: @"\basync\s+void\b"))
        };

        private static readonly Regex OwnSocket =
            new(pattern: @"\bnew\s+HttpClient\b|\bHttpClient\s*\(|\bSocket\b|\bWebRequest\b");

        [Test]
        public void DecisionCore_KeepsItsArchitectureRules()
        {
            List<string> violations = new();
            int scanned = 0;
            foreach (string file in Files())
            {
                scanned++;
                string[] lines = File.ReadAllLines(path: file);
                bool getSeam = Path.GetFileName(path: file) == GetSeamFile;
                for (int i = 0; i < lines.Length; i++)
                {
                    string code = StripCommentsAndStrings(line: lines[i]);
                    foreach ((string rule, Regex pattern) in Forbidden)
                        if (pattern.IsMatch(input: code))
                            violations.Add(item: $"{Path.GetFileName(path: file)}:{i + 1} {rule}: {lines[i].Trim()}");

                    if (!getSeam && OwnSocket.IsMatch(input: code))
                        violations.Add(
                            item:
                            $"{Path.GetFileName(path: file)}:{i + 1} own socket outside the GET seam: {lines[i].Trim()}");
                }
            }

            Assert.Greater(arg1: scanned, arg2: 0);
            Assert.IsEmpty(collection: violations, message: string.Join(separator: "\n", values: violations));
        }

        [Test]
        public void DecisionCore_EveryFileHasAUnityMeta()
        {
            string root = Path.Combine(path1: Directory.GetCurrentDirectory(), path2: Folder);
            Assert.IsTrue(condition: File.Exists(path: root + ".meta"), message: "The folder itself needs a .meta.");
            foreach (string file in Files())
                Assert.IsTrue(condition: File.Exists(path: file + ".meta"),
                    message: "Missing .meta for " + Path.GetFileName(path: file));
        }

        [Test]
        public void HttpBackends_AreCompiledOnlyWithTheLlmModule()
        {
            string[] gated =
            {
                "DecisionHttpExchange.cs", "SystemOneHttpDecisionClient.cs", "OpenRouterDecisionClient.cs",
                "LogprobDecisionClient.cs"
            };
            string root = Path.Combine(path1: Directory.GetCurrentDirectory(), path2: Folder);
            foreach (string name in gated)
            {
                string text = File.ReadAllText(path: Path.Combine(path1: root, path2: name));
                Assert.IsTrue(condition: text.StartsWith(value: "#if COREAI_LLM"),
                    message: name + " must be gated like the transport it uses.");
            }
        }

        private static IEnumerable<string> Files()
        {
            string root = Path.Combine(path1: Directory.GetCurrentDirectory(), path2: Folder);
            Assert.IsTrue(condition: Directory.Exists(path: root), message: "Decision core folder not found: " + root);
            return Directory.GetFiles(path: root, searchPattern: "*.cs", searchOption: SearchOption.AllDirectories);
        }

        private static string StripCommentsAndStrings(string line)
        {
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith(value: "//") || trimmed.StartsWith(value: "*") ||
                trimmed.StartsWith(value: "/*")) return "";

            string withoutStrings =
                Regex.Replace(input: line, pattern: "\"(?:[^\"\\\\]|\\\\.)*\"", replacement: "\"\"");
            int comment = withoutStrings.IndexOf(value: "//", comparisonType: System.StringComparison.Ordinal);
            return comment >= 0 ? withoutStrings.Substring(startIndex: 0, length: comment) : withoutStrings;
        }
    }
}
