using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests.EditMode
{
    public sealed class RepositoryGitAttributesEditModeTests
    {
        private static readonly string[] RequiredRules =
        {
            "* text=auto",
            ".gitattributes text eol=lf",
            "*.cs text eol=lf diff=csharp",
            "*.asmdef text eol=lf",
            "*.asmref text eol=lf",
            "*.meta text eol=lf",
            "*.unity text eol=lf",
            "*.prefab text eol=lf",
            "*.asset text eol=lf",
            "*.mat text eol=lf",
            "*.sln text eol=crlf",
            "*.csproj text eol=crlf",
            "*.png binary",
            "*.jpg binary",
            "*.fbx binary",
            "*.dll binary",
            "*.unitypackage binary"
        };

        [Test]
        public void GitAttributes_DefinesUnityFriendlyTextAndBinaryRules()
        {
            string root = Path.GetFullPath(path: Path.Combine(path1: Application.dataPath, path2: ".."));
            string path = Path.Combine(path1: root, path2: ".gitattributes");

            Assert.That(actual: File.Exists(path: path), expression: Is.True, message: $"Missing {path}");

            HashSet<string> lines = File.ReadAllLines(path: path)
                .Select(static line => line.Trim())
                .Where(static line =>
                    line.Length > 0 && !line.StartsWith(value: "#", comparisonType: StringComparison.Ordinal))
                .ToHashSet(comparer: StringComparer.Ordinal);

            foreach (string rule in RequiredRules)
                Assert.That(actual: lines.Contains(item: rule), expression: Is.True,
                    message: $"Missing .gitattributes rule: {rule}");
        }
    }
}
