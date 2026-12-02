using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace CoreAI.Tests
{
    public sealed class RoslynAnalyzerDeploymentTests
    {
        [Test]
        public void CoreAI_UnityAsyncAnalyzers_dll_exists_under_CoreAiUnity()
        {
            string path = Path.GetFullPath(path: Path.Combine(path1: Application.dataPath, path2: "CoreAiUnity",
                path3: "RoslynAnalyzers",
                path4: "CoreAI.UnityAsyncAnalyzers.dll"));
            Assert.That(actual: File.Exists(path: path), expression: Is.True,
                message:
                "Run Tools/build-analyzers.ps1 at CoreAI repo root, then commit Assets/CoreAiUnity/RoslynAnalyzers.");
        }
    }
}
