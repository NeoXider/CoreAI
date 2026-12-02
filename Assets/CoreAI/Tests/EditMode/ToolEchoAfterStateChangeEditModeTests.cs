#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Logging;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// Echo suppression inside one request after a call that changed state. A repeat of a call that already
    /// succeeded is answered "use its earlier result"; for a read that answer goes stale once state changed, so a
    /// successful state-changing call makes the earlier reads run again. What the rule is for stays: identical
    /// reads with nothing changed in between are still suppressed, and an echoed state-changing call is never
    /// replayed. Covered on the batch and the streamed path, sequential and parallel.
    /// </summary>
    public sealed class ToolEchoAfterStateChangeEditModeTests
    {
        private sealed class PlainTool : ILlmTool
        {
            public string Name { get; set; } = "";
            public string Description => "test tool";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
            public bool IsMutating { get; set; }
        }

        /// <summary>A tool whose <c>read</c> action only reads and whose other actions change state.</summary>
        private sealed class ActionTool : ILlmTool, ILlmToolCallEffects
        {
            public string Name { get; set; } = "";
            public string Description => "test tool with actions";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
            public bool Throws { get; set; }

            public bool ChangesState(string functionName, IDictionary<string, object> arguments)
            {
                if (Throws) throw new InvalidOperationException(message: "classifier failed");

                return LlmToolCallArguments.GetAction(arguments: arguments) != "read";
            }
        }

        private sealed class Harness
        {
            private readonly bool _streamed;
            private int _callNumber;

            public Harness(bool streamed, int maxParallel, params ILlmTool[] tools)
            {
                _streamed = streamed;
                Options = new MEAI.ChatOptions { Tools = new List<MEAI.AITool>() };
                foreach (ILlmTool tool in tools)
                {
                    string name = tool.Name;
                    Func<string, string, string> body = (action, target) =>
                        Run(tool: name, action: action, target: target);
                    Options.Tools.Add(item: MEAI.AIFunctionFactory.Create(method: body,
                        options: new MEAI.AIFunctionFactoryOptions { Name = name, Description = "test" }));
                }

                Policy = new ToolExecutionPolicy(logger: NullLog.Instance,
                    settings: new CoreAISettingsOptions
                        { MaxParallelToolCalls = maxParallel, LogMeaiToolCallingSteps = false },
                    originalTools: new List<ILlmTool>(collection: tools), allowDuplicateToolCalls: false,
                    roleId: "test", maxConsecutiveErrors: 3);
            }

            public ToolExecutionPolicy Policy { get; }

            public MEAI.ChatOptions Options { get; }

            public List<string> Runs { get; } = new();

            private string Run(string tool, string action, string target)
            {
                lock (Runs)
                {
                    Runs.Add(item: tool + ":" + action + ":" + target);
                }

                return target == "fail" ? "{\"success\":false,\"message\":\"failed\"}" : "{\"success\":true}";
            }

            /// <summary>One turn; answers true for each call that was suppressed as an echo.</summary>
            public async Task<bool[]> TurnAsync(params (string Tool, string Action, string Target)[] calls)
            {
                List<MEAI.FunctionCallContent> contents = new();
                foreach ((string tool, string action, string target) in calls)
                {
                    _callNumber++;
                    contents.Add(item: new MEAI.FunctionCallContent(callId: "call-" + _callNumber, name: tool,
                        arguments: new Dictionary<string, object>
                            { [key: "action"] = action, [key: "target"] = target }));
                }

                List<MEAI.AIContent> results;
                if (_streamed)
                {
                    ToolExecutionPolicy.StreamedTurn turn = Policy.BeginStreamedTurn();
                    foreach (MEAI.FunctionCallContent content in contents)
                        await Policy.ExecuteStreamedAsync(turn: turn, fc: content, chatOptions: Options,
                            cancellationToken: CancellationToken.None);

                    results = (await Policy.CompleteStreamedTurnAsync(turn: turn,
                        cancellationToken: CancellationToken.None)).Results;
                }
                else
                {
                    results = (await Policy.ExecuteBatchAsync(toolCalls: contents, chatOptions: Options,
                        cancellationToken: CancellationToken.None)).Results;
                }

                bool[] echoes = new bool[results.Count];
                for (int index = 0; index < results.Count; index++)
                {
                    JObject json =
                        JObject.Parse(json: ((MEAI.FunctionResultContent)results[index: index]).Result?.ToString() ??
                                            "{}");
                    echoes[index] = json.Value<bool?>(key: "duplicate") == true;
                }

                return echoes;
            }
        }

        private static IEnumerable<TestCaseData> Paths()
        {
            yield return new TestCaseData(arg1: false, arg2: 1).SetName(name: "{m}(batch, sequential)");
            yield return new TestCaseData(arg1: false, arg2: 4).SetName(name: "{m}(batch, parallel)");
            yield return new TestCaseData(arg1: true, arg2: 1).SetName(name: "{m}(streamed, sequential)");
            yield return new TestCaseData(arg1: true, arg2: 4).SetName(name: "{m}(streamed, parallel)");
        }

        [TestCaseSource(sourceName: nameof(Paths))]
        public async Task ARead_RepeatedAfterASuccessfulChange_RunsAgain(bool streamed, int maxParallel)
        {
            Harness harness = new(streamed: streamed, maxParallel: maxParallel, new PlainTool { Name = "reader" },
                new PlainTool { Name = "writer", IsMutating = true });

            await harness.TurnAsync(("reader", "get", "a"));
            await harness.TurnAsync(("writer", "set", "b"));
            bool[] reread = await harness.TurnAsync(("reader", "get", "a"));

            Assert.IsFalse(condition: reread[0], message: "the earlier result of the read is stale after the change");
            CollectionAssert.AreEqual(expected: new[] { "reader:get:a", "writer:set:b", "reader:get:a" },
                actual: harness.Runs);
        }

        [TestCaseSource(sourceName: nameof(Paths))]
        public async Task ARead_RepeatedWithNothingChanged_IsStillAnEcho(bool streamed, int maxParallel)
        {
            Harness harness = new(streamed: streamed, maxParallel: maxParallel, new PlainTool { Name = "reader" },
                new PlainTool { Name = "other" });

            await harness.TurnAsync(("reader", "get", "a"));
            await harness.TurnAsync(("other", "get", "b"));
            bool[] reread = await harness.TurnAsync(("reader", "get", "a"));

            Assert.IsTrue(condition: reread[0],
                message: "a read between them changes nothing, so the loop guard still answers the echo");
            Assert.AreEqual(expected: 2, actual: harness.Runs.Count);
        }

        [TestCaseSource(sourceName: nameof(Paths))]
        public async Task AnEchoedChange_IsNeverReplayed_EvenAfterAnotherChange(bool streamed, int maxParallel)
        {
            Harness harness = new(streamed: streamed, maxParallel: maxParallel,
                new PlainTool { Name = "writer", IsMutating = true });

            await harness.TurnAsync(("writer", "set", "a"));
            await harness.TurnAsync(("writer", "set", "b"));
            bool[] echo = await harness.TurnAsync(("writer", "set", "a"));

            Assert.IsTrue(condition: echo[0]);
            CollectionAssert.AreEqual(expected: new[] { "writer:set:a", "writer:set:b" }, actual: harness.Runs);
        }

        [TestCaseSource(sourceName: nameof(Paths))]
        public async Task AFailedChange_LeavesEarlierReadsSuppressed(bool streamed, int maxParallel)
        {
            Harness harness = new(streamed: streamed, maxParallel: maxParallel, new PlainTool { Name = "reader" },
                new PlainTool { Name = "writer", IsMutating = true });

            await harness.TurnAsync(("reader", "get", "a"));
            await harness.TurnAsync(("writer", "set", "fail"));
            bool[] reread = await harness.TurnAsync(("reader", "get", "a"));

            Assert.IsTrue(condition: reread[0],
                message: "a failed change changed nothing, so the read is still an echo");
        }

        [TestCaseSource(sourceName: nameof(Paths))]
        public async Task AReadInTheTurnOfAChange_IsNotRegistered_SoItRunsOnceMore(bool streamed, int maxParallel)
        {
            Harness harness = new(streamed: streamed, maxParallel: maxParallel, new PlainTool { Name = "reader" },
                new PlainTool { Name = "writer", IsMutating = true });

            await harness.TurnAsync(("reader", "get", "a"), ("writer", "set", "b"));
            bool[] second = await harness.TurnAsync(("reader", "get", "a"));
            bool[] third = await harness.TurnAsync(("reader", "get", "a"));

            Assert.IsFalse(condition: second[0], message: "the read may have run before the change in its turn");
            Assert.IsTrue(condition: third[0], message: "once read after the change, it is an echo again");
        }

        [TestCaseSource(sourceName: nameof(Paths))]
        public async Task PerCallEffects_ReadAndEditOfOneTool_BehaveLikeGetSourceAndEdit(bool streamed, int maxParallel)
        {
            Harness harness = new(streamed: streamed, maxParallel: maxParallel,
                new ActionTool { Name = "manage_mods" });

            await harness.TurnAsync(("manage_mods", "read", "page1"));
            bool[] echo = await harness.TurnAsync(("manage_mods", "read", "page1"));
            await harness.TurnAsync(("manage_mods", "edit", "x"));
            bool[] reread = await harness.TurnAsync(("manage_mods", "read", "page1"));
            bool[] editEcho = await harness.TurnAsync(("manage_mods", "edit", "x"));

            Assert.IsTrue(condition: echo[0], message: "nothing changed between the two reads");
            Assert.IsFalse(condition: reread[0],
                message: "the read after the edit runs again although the tool name is a mutating one");
            Assert.IsTrue(condition: editEcho[0], message: "the edit echo is never replayed");
            CollectionAssert.AreEqual(
                expected: new[] { "manage_mods:read:page1", "manage_mods:edit:x", "manage_mods:read:page1" },
                actual: harness.Runs);
        }

        [Test]
        public async Task AClassifierThatThrows_CountsAsAChange()
        {
            Harness harness = new(streamed: false, maxParallel: 1, new PlainTool { Name = "reader" },
                new ActionTool { Name = "odd", Throws = true });

            await harness.TurnAsync(("reader", "get", "a"));
            await harness.TurnAsync(("odd", "read", "b"));
            bool[] reread = await harness.TurnAsync(("reader", "get", "a"));

            Assert.IsFalse(condition: reread[0]);
        }

        [Test]
        public void ArgumentReader_ReadsStringsJsonElementsAndTokens()
        {
            System.Text.Json.JsonElement element = System.Text.Json.JsonDocument.Parse(json: "{\"action\":\" Edit \"}")
                .RootElement.GetProperty(propertyName: "action");
            Dictionary<string, object> arguments = new()
            {
                [key: "text"] = "get_source",
                [key: "element"] = element,
                [key: "token"] = new JValue(value: "list"),
                [key: "number"] = 3,
                [key: "missing"] = null
            };

            Assert.AreEqual(expected: "get_source",
                actual: LlmToolCallArguments.GetString(arguments: arguments, name: "text"));
            Assert.AreEqual(expected: "edit",
                actual: LlmToolCallArguments.GetAction(arguments: arguments, name: "element"));
            Assert.AreEqual(expected: "list",
                actual: LlmToolCallArguments.GetString(arguments: arguments, name: "token"));
            Assert.AreEqual(expected: "3",
                actual: LlmToolCallArguments.GetString(arguments: arguments, name: "number"));
            Assert.AreEqual(expected: "",
                actual: LlmToolCallArguments.GetString(arguments: arguments, name: "missing"));
            Assert.AreEqual(expected: "", actual: LlmToolCallArguments.GetString(arguments: arguments, name: "absent"));
        }

        [Test]
        public void MemoryTool_OnlyReadReads()
        {
            MemoryLlmTool memory = new();

            Assert.IsFalse(condition: memory.ChangesState(functionName: "memory",
                arguments: new Dictionary<string, object> { [key: "action"] = "read" }));
            foreach (string action in new[] { "write", "append", "clear", "str_replace", "insert", "delete", "rename" })
                Assert.IsTrue(
                    condition: memory.ChangesState(functionName: "memory",
                        arguments: new Dictionary<string, object> { [key: "action"] = action }),
                    message: action);
        }
    }
}
#endif
