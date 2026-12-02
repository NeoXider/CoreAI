using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure.AiMemory;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class AgentMemoryConcurrencyEditModeTests
    {
        private static string CreateTempRoot()
        {
            string root = Path.Combine(path1: Path.GetTempPath(), path2: "CoreAITestAgentMemoryConcurrency_" +
                                                                         Path.GetRandomFileName());
            Directory.CreateDirectory(path: root);
            return root;
        }

        private static void DeleteTempRoot(string root)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(value: root) && Directory.Exists(path: root))
                    Directory.Delete(path: root, recursive: true);
            }
            catch
            {
                /* best effort */
            }
        }

        [Test]
        public async Task FileStore_MutateAsync_ConcurrentAppends_AllLinesSurvive()
        {
            string root = CreateTempRoot();
            try
            {
                const int writers = 32;
                const string roleId = "concurrent_memory_mutate";
                FileAgentMemoryStore store = new(log: null, rootDirectory: root);
                TaskCompletionSource<bool> start = new();

                Task[] tasks = Enumerable.Range(start: 0, count: writers)
                    .Select(i => Task.Run(async () =>
                    {
                        await start.Task.ConfigureAwait(continueOnCapturedContext: false);
                        string line = $"fact_{i:D2}";
                        await store.MutateAsync(roleId: roleId, state =>
                        {
                            string current = state.Memory ?? "";
                            state.Memory = string.IsNullOrEmpty(value: current) ? line : current + "\n" + line;
                            return true;
                        }).ConfigureAwait(continueOnCapturedContext: false);
                    }))
                    .ToArray();

                start.SetResult(result: true);
                await Task.WhenAll(tasks: tasks).ConfigureAwait(continueOnCapturedContext: false);

                FileAgentMemoryStore reloaded = new(log: null, rootDirectory: root);
                Assert.IsTrue(condition: reloaded.TryLoad(roleId: roleId, state: out AgentMemoryState state));

                string[] lines = (state.Memory ?? "")
                    .Split(separator: new[] { '\n' }, options: StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .OrderBy(s => s, comparer: StringComparer.Ordinal)
                    .ToArray();

                Assert.AreEqual(expected: writers, actual: lines.Length);
                for (int i = 0; i < writers; i++) Assert.AreEqual(expected: $"fact_{i:D2}", actual: lines[i]);
            }
            finally
            {
                DeleteTempRoot(root: root);
            }
        }

        [Test]
        public async Task MemoryTool_ConcurrentAppendCalls_AllLinesSurvive()
        {
            string root = CreateTempRoot();
            try
            {
                const int writers = 32;
                const string roleId = "concurrent_memory_tool_append";
                FileAgentMemoryStore store = new(log: null, rootDirectory: root);
                MemoryTool tool = new(store: store, roleId: roleId);
                TaskCompletionSource<bool> start = new();

                Task[] tasks = Enumerable.Range(start: 0, count: writers)
                    .Select(i => Task.Run(async () =>
                    {
                        await start.Task.ConfigureAwait(continueOnCapturedContext: false);
                        await tool.ExecuteAsync(action: "append", content: $"tool_fact_{i:D2}")
                            .ConfigureAwait(continueOnCapturedContext: false);
                    }))
                    .ToArray();

                start.SetResult(result: true);
                await Task.WhenAll(tasks: tasks).ConfigureAwait(continueOnCapturedContext: false);

                FileAgentMemoryStore reloaded = new(log: null, rootDirectory: root);
                Assert.IsTrue(condition: reloaded.TryLoad(roleId: roleId, state: out AgentMemoryState state));

                string[] lines = (state.Memory ?? "")
                    .Split(separator: new[] { '\n' }, options: StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .OrderBy(s => s, comparer: StringComparer.Ordinal)
                    .ToArray();

                Assert.AreEqual(expected: writers, actual: lines.Length);
                for (int i = 0; i < writers; i++) Assert.AreEqual(expected: $"tool_fact_{i:D2}", actual: lines[i]);
            }
            finally
            {
                DeleteTempRoot(root: root);
            }
        }
    }
}
