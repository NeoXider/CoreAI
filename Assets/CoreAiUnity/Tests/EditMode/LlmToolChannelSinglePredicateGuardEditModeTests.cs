using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The prose-vs-native tool-channel decision lives in exactly one place:
    /// <c>LlmToolChannelPolicy.InterpretsProse</c>. Call sites (streaming loop, MeaiLlmClient,
    /// AiOrchestrator) only supply inputs — native capability, explicit fallback opt-in, tool
    /// mode — and never re-spell the rule inline. An inline re-spelling
    /// (<c>...AllowTextShapedToolCallsOnNativeEndpoint == true</c> next to a native check) is how
    /// the three gates drifted apart before; this guard fails the suite if one is added.
    /// </summary>
    [TestFixture]
    public sealed class LlmToolChannelSinglePredicateGuardEditModeTests
    {
        private static readonly string[] ScannedRoots =
        {
            "Assets/CoreAI/Runtime",
            "Assets/CoreAiUnity/Runtime",
            "Assets/CoreAIMods/Runtime"
        };

        private const string PolicyFile =
            "Assets/CoreAI/Runtime/Core/Features/Llm/SmartToolCallingChatClient.cs";

        private static readonly Regex InlineFallbackComparison = new(
            pattern: @"AllowTextShapedToolCallsOnNativeEndpoint\s*(==|!=)|explicitNativeFallback\s*(==|!=)",
            options: RegexOptions.Compiled);

        [Test]
        public void NoInlineRespellingOfTheChannelRule_OutsideTheSharedPredicate()
        {
            List<string> violations = new();
            int scannedFiles = 0;

            foreach (string root in ScannedRoots)
            {
                string absoluteRoot = ToAbsolute(relative: root);
                Assert.IsTrue(condition: Directory.Exists(path: absoluteRoot),
                    message: "Scan root not found: " + absoluteRoot);

                foreach (string file in Directory.EnumerateFiles(path: absoluteRoot, searchPattern: "*.cs",
                             searchOption: SearchOption.AllDirectories))
                {
                    scannedFiles++;
                    string relative = ToRelative(absolute: file);
                    if (string.Equals(a: relative, b: PolicyFile, comparisonType: System.StringComparison.Ordinal))
                        continue;

                    string code = StripCommentsAndStrings(text: File.ReadAllText(path: file));
                    foreach (Match match in InlineFallbackComparison.Matches(input: code))
                        violations.Add(item: relative + ": " + match.Value.Trim());
                }
            }

            Assert.Greater(arg1: scannedFiles, arg2: 0,
                message: "The scan found no files — the project path is broken.");
            Assert.IsEmpty(
                collection: violations,
                message:
                "The prose-vs-native rule is duplicated inline instead of calling LlmToolChannelPolicy.InterpretsProse:\n" +
                string.Join(separator: "\n", values: violations));
        }

        [Test]
        public void Matcher_FlagsInlineComparison_AndIgnoresArgumentsAndComments()
        {
            Assert.IsTrue(
                condition: InlineFallbackComparison.IsMatch(input: "x = explicitNativeFallback == true;"),
                message: "The matcher must flag a direct comparison of the flag.");
            Assert.IsFalse(
                condition: InlineFallbackComparison.IsMatch(input: StripCommentsAndStrings(
                    text: "// request.AllowTextShapedToolCallsOnNativeEndpoint == true — legacy code\n" +
                          "bool ok = InterpretsProse(native, request.AllowTextShapedToolCallsOnNativeEndpoint, mode);")),
                message: "Passing the flag as an argument, or mentioning it in a comment, is not a violation.");
        }

        private static string ToAbsolute(string relative)
        {
            string projectRoot = Directory.GetParent(path: Application.dataPath).FullName;
            return Path.Combine(path1: projectRoot,
                path2: relative.Replace(oldChar: '/', newChar: Path.DirectorySeparatorChar));
        }

        private static string ToRelative(string absolute)
        {
            string assets = Application.dataPath.Replace(oldChar: '\\', newChar: '/');
            string normalized = absolute.Replace(oldChar: '\\', newChar: '/');
            return normalized.StartsWith(value: assets, comparisonType: System.StringComparison.Ordinal)
                ? "Assets" + normalized.Substring(startIndex: assets.Length)
                : normalized;
        }

        private static string StripCommentsAndStrings(string text)
        {
            StringBuilder code = new(capacity: text.Length);
            int i = 0;
            while (i < text.Length)
            {
                char c = text[index: i];
                if (c == '/' && i + 1 < text.Length && text[index: i + 1] == '/')
                {
                    while (i < text.Length && text[index: i] != '\n') i++;

                    continue;
                }

                if (c == '/' && i + 1 < text.Length && text[index: i + 1] == '*')
                {
                    i += 2;
                    while (i < text.Length &&
                           !(text[index: i] == '*' && i + 1 < text.Length && text[index: i + 1] == '/'))
                    {
                        if (text[index: i] == '\n') code.Append(value: '\n');

                        i++;
                    }

                    i = System.Math.Min(val1: i + 2, val2: text.Length);
                    continue;
                }

                if (c == '"')
                {
                    i++;
                    while (i < text.Length && text[index: i] != '"' && text[index: i] != '\n')
                        i += text[index: i] == '\\' ? 2 : 1;

                    i = System.Math.Min(val1: i + 1, val2: text.Length);
                    continue;
                }

                code.Append(value: c);
                i++;
            }

            return code.ToString();
        }
    }
}
