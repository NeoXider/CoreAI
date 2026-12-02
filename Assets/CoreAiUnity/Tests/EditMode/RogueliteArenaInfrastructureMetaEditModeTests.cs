using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Regression: Unity ignores folder assets when <c>guid:</c> in <c>.meta</c> is not exactly 32 hex chars.
    /// </summary>
    public sealed class RogueliteArenaInfrastructureMetaEditModeTests
    {
        private const string RelativeMeta =
            "_exampleGame/RogueliteArena/Features/ArenaBootstrap/Infrastructure.meta";

        [Test]
        public void InfrastructureFolderMeta_GuidLine_Is32HexChars()
        {
            string fullPath = Path.Combine(path1: Application.dataPath, path2: RelativeMeta);
            Assert.That(actual: File.Exists(path: fullPath), expression: Is.True, message: $"Missing {fullPath}");

            string text = File.ReadAllText(path: fullPath);
            Match match = Regex.Match(input: text, pattern: @"^guid:\s*([0-9a-fA-F]+)\s*$",
                options: RegexOptions.Multiline);
            Assert.That(actual: match.Success, expression: Is.True,
                message: "Expected a guid: line in Infrastructure.meta");

            string guid = match.Groups[groupnum: 1].Value;
            Assert.That(actual: guid.Length, expression: Is.EqualTo(expected: 32),
                message: $"Unity requires a 32-char hex guid; got length {guid.Length} ({guid}).");
        }
    }
}
