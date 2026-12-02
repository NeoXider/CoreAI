using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;

namespace CoreAI.Tests.EditMode
{
    public static class CoreAiBatchTestRunner
    {
        private const double TimeoutSeconds = 300d;
        private static double _startedAt;

        public static void RunEditMode()
        {
            Run(mode: TestMode.EditMode);
        }

        public static void RunPlayMode()
        {
            Run(mode: TestMode.PlayMode);
        }

        private static void Run(TestMode mode)
        {
            string[] args = Environment.GetCommandLineArgs();
            string namesCsv = ReadArg(args: args, name: "-coreAiTestNames");
            string output = ReadArg(args: args, name: "-coreAiTestResults");
            string[] names = namesCsv
                .Split(separator: new[] { ';' }, options: StringSplitOptions.RemoveEmptyEntries)
                .Select(static s => s.Trim())
                .Where(static s => s.Length > 0)
                .ToArray();

            if (names.Length == 0)
            {
                Debug.LogError(message: "[CoreAiBatchTestRunner] -coreAiTestNames is required.");
                EditorApplication.Exit(returnValue: 2);
                return;
            }

            if (string.IsNullOrWhiteSpace(value: output))
                output = Path.Combine(path1: Path.GetTempPath(), path2: "coreai-test-results.xml");

            Directory.CreateDirectory(path: Path.GetDirectoryName(path: output) ?? ".");
            _startedAt = EditorApplication.timeSinceStartup;

            TestRunnerApi api = ScriptableObject.CreateInstance<TestRunnerApi>();
            RunnerCallbacks callbacks = new(output: output);
            api.RegisterCallbacks(testCallbacks: callbacks);
            EditorApplication.update += Watchdog;

            ExecutionSettings settings = new(new Filter
            {
                testMode = mode,
                testNames = names
            });

            Debug.Log(
                message: $"[CoreAiBatchTestRunner] Running {mode} tests: {string.Join(separator: ", ", value: names)}");
            api.Execute(executionSettings: settings);
        }

        private static void Watchdog()
        {
            if (EditorApplication.timeSinceStartup - _startedAt < TimeoutSeconds) return;

            EditorApplication.update -= Watchdog;
            Debug.LogError(message: $"[CoreAiBatchTestRunner] Timed out after {TimeoutSeconds:0} seconds.");
            EditorApplication.Exit(returnValue: 124);
        }

        private static string ReadArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(a: args[i], b: name, comparisonType: StringComparison.Ordinal))
                    return args[i + 1] ?? "";

            return "";
        }

        private sealed class RunnerCallbacks : ICallbacks
        {
            private readonly string _output;

            public RunnerCallbacks(string output)
            {
                _output = output;
            }

            public void RunStarted(ITestAdaptor testsToRun)
            {
                Debug.Log(message: $"[CoreAiBatchTestRunner] Run started: {testsToRun?.FullName}");
            }

            public void RunFinished(ITestResultAdaptor result)
            {
                EditorApplication.update -= Watchdog;
                TestRunnerApi.SaveResultToFile(results: result, xmlFilePath: _output);
                int total = result.PassCount + result.FailCount + result.SkipCount + result.InconclusiveCount;
                Debug.Log(
                    message: $"[CoreAiBatchTestRunner] Run finished: total={total}, passed={result.PassCount}, " +
                             $"failed={result.FailCount}, skipped={result.SkipCount}, inconclusive={result.InconclusiveCount}, " +
                             $"state={result.ResultState}, results={_output}");

                if (result.FailCount > 0 ||
                    (result.ResultState ?? "").StartsWith(value: "Failed", comparisonType: StringComparison.Ordinal))
                {
                    EditorApplication.Exit(returnValue: 1);
                    return;
                }

                EditorApplication.Exit(returnValue: total > 0 ? 0 : 2);
            }

            public void TestStarted(ITestAdaptor test)
            {
            }

            public void TestFinished(ITestResultAdaptor result)
            {
                if ((result.ResultState ?? "").StartsWith(value: "Failed", comparisonType: StringComparison.Ordinal))
                    Debug.LogError(
                        message:
                        $"[CoreAiBatchTestRunner] Failed: {result.FullName}\n{result.Message}\n{result.StackTrace}");
            }
        }
    }
}
