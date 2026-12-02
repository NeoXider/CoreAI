using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// PlayMode parity tests for the unified tool-calling pipeline. Runs the full
    /// <see cref="MeaiLlmClient"/> streaming and non-streaming paths with a scripted
    /// inner client, asserting that:
    /// <list type="bullet">
    ///   <item>Text-shaped tool calls are executed; memory is updated; terminal chunk carries traces.</item>
    ///   <item>With live streaming and bound tools, raw tool JSON may appear in intermediate <see cref="LlmStreamChunk.Text"/> before extraction (same as production OpenRouter-style deltas); non-streaming content stays stripped.</item>
    ///   <item>The diagnostic <c>[ToolCall]</c> log line is emitted with status + args.</item>
    ///   <item>The final stream chunk carries <see cref="LlmStreamChunk.ExecutedToolCalls"/>.</item>
    /// </list>
    /// These complement the EditMode unit tests with a real Unity player frame so the
    /// async streaming machinery behaves the same way it does at runtime.
    /// </summary>
#if COREAI_LLM
    public sealed class ToolCallStreamingParityPlayModeTests
    {
        [TearDown]
        public void TearDown()
        {
            Log.Instance = NullLog.Instance;
        }

        [UnityTest]
        public IEnumerator Streaming_TextShapedToolCall_ExecutesAndStripsFromChunks()
        {
            return UniTask.ToCoroutine(async () =>
            {
                CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
                SpyLogger spy = new();
                Log.Instance = spy; // ToolExecutionPolicy writes [ToolCall] via Log.Instance
                InMemoryMemoryStore memStore = new();

                // Two-script: first stream emits text + JSON; second stream finishes with text.
                ScriptedStreamClient inner = new(
                    new[]
                    {
                        "Hi! ",
                        "{\"name\":\"memory\",\"arguments\":{\"action\":\"append\",\"content\":\"play-mode-streaming\"}}"
                    },
                    new[] { "Saved." });

                MeaiLlmClient client = new(innerClient: inner, logger: spy, settings: settings,
                    supportsNativeToolCalling: false, memoryStore: memStore);
                LlmCompletionRequest request = new()
                {
                    AgentRoleId = "Teacher",
                    SystemPrompt = "x",
                    UserPayload = "x",
                    TraceId = "play-stream-1",
                    Tools = new List<ILlmTool> { new MemoryLlmTool() }
                };

                string concatVisible = "";
                LlmStreamChunk lastChunk = null;
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                                   cancellationToken: CancellationToken.None))
                {
                    if (!string.IsNullOrEmpty(value: chunk.Text)) concatVisible += chunk.Text;

                    if (chunk.IsDone) lastChunk = chunk;
                }

                // 1. Visible stream contains greeting and final text. With live streaming + bound tools,
                // raw tool-shaped JSON may pass through Text before TryExtractToolCallsFromText runs (parity with EditMode).
                StringAssert.Contains(expected: "Hi!", actual: concatVisible);
                StringAssert.Contains(expected: "Saved.", actual: concatVisible);
                Assert.GreaterOrEqual(arg1: inner.StreamCalls, arg2: 2,
                    message: "Tool cycle should trigger a second stream iteration.");

                // 2. Memory tool actually executed (store has the new content).
                Assert.IsTrue(condition: memStore.States.TryGetValue(key: "Teacher", value: out AgentMemoryState state),
                    message: "Memory tool should have written the role state.");
                StringAssert.Contains(expected: "play-mode-streaming", actual: state.Memory ?? "");

                // 3. Final chunk carries the tool-call diagnostic.
                Assert.IsNotNull(anObject: lastChunk, message: "Expected a terminal chunk.");
                Assert.IsNotNull(anObject: lastChunk!.ExecutedToolCalls);
                Assert.That(actual: lastChunk.ExecutedToolCalls.Count,
                    expression: Is.GreaterThanOrEqualTo(expected: 1));
                Assert.That(actual: lastChunk.ExecutedToolCalls[index: 0].Name,
                    expression: Is.EqualTo(expected: "memory"));
                Assert.That(actual: lastChunk.ExecutedToolCalls[index: 0].Success, expression: Is.True);

                // 4. Per-call diagnostic line exists in the log stream.
                string toolLine = spy.AllLines.FirstOrDefault(l => l.Contains(value: "[ToolCall]"));
                Assert.IsNotNull(anObject: toolLine,
                    message:
                    $"Expected a [ToolCall] line. Lines:\n{string.Join(separator: "\n", values: spy.AllLines)}");
                StringAssert.Contains(expected: "traceId=play-stream-1", actual: toolLine);
                StringAssert.Contains(expected: "tool=memory", actual: toolLine);
                StringAssert.Contains(expected: "status=OK", actual: toolLine);
            });
        }

        [UnityTest]
        public IEnumerator NonStreaming_TextShapedToolCall_ExecutesAndStripsFromContent()
        {
            return UniTask.ToCoroutine(async () =>
            {
                CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
                SpyLogger spy = new();
                Log.Instance = spy; // ToolExecutionPolicy writes [ToolCall] via Log.Instance
                InMemoryMemoryStore memStore = new();

                int iter = 0;
                ScriptedNonStreamClient inner = new(_ =>
                {
                    iter++;
                    return iter == 1
                        ? MakeTextResponse(
                            text:
                            "Hi! {\"name\":\"memory\",\"arguments\":{\"action\":\"append\",\"content\":\"play-mode-sync\"}}")
                        : MakeTextResponse(text: "Saved.");
                });

                MeaiLlmClient client = new(innerClient: inner, logger: spy, settings: settings,
                    supportsNativeToolCalling: false, memoryStore: memStore);
                LlmCompletionResult result = await client.CompleteAsync(request: new LlmCompletionRequest
                {
                    AgentRoleId = "Teacher",
                    SystemPrompt = "x",
                    UserPayload = "x",
                    TraceId = "play-sync-1",
                    Tools = new List<ILlmTool> { new MemoryLlmTool() }
                }, cancellationToken: CancellationToken.None);

                Assert.IsTrue(condition: result.Ok, message: "Non-streaming call should complete successfully.");
                StringAssert.DoesNotContain(expected: "\"name\":\"memory\"", actual: result.Content ?? "",
                    message: "Non-streaming Content must not contain raw tool-call JSON.");
                StringAssert.Contains(expected: "Saved.", actual: result.Content ?? "");

                Assert.IsTrue(
                    condition: memStore.States.TryGetValue(key: "Teacher", value: out AgentMemoryState state));
                StringAssert.Contains(expected: "play-mode-sync", actual: state.Memory ?? "");

                Assert.That(actual: result.ExecutedToolCalls, expression: Is.Not.Null);
                Assert.That(actual: result.ExecutedToolCalls.Count, expression: Is.GreaterThanOrEqualTo(expected: 1));
                Assert.That(actual: result.ExecutedToolCalls.Any(t => t.Name == "memory" && t.Success),
                    expression: Is.True);

                string toolLine = spy.AllLines.FirstOrDefault(l => l.Contains(value: "[ToolCall]"));
                Assert.IsNotNull(anObject: toolLine, message: "Expected a [ToolCall] line in non-streaming flow.");
                StringAssert.Contains(expected: "traceId=play-sync-1", actual: toolLine);
            });
        }

        [UnityTest]
        public IEnumerator Streaming_FailedToolThenEmptyModelTurn_FeedsRetryInstructionAndRecovers()
        {
            return UniTask.ToCoroutine(async () =>
            {
                CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
                SpyLogger spy = new();
                Log.Instance = spy;

                CapturingScriptedStreamClient inner = new(
                    new[]
                    {
                        "{\"name\":\"manage_mods\",\"arguments\":{\"action\":\"load\",\"code\":\"broken\"}}"
                    },
                    new[] { " \n " },
                    new[]
                    {
                        "{\"name\":\"manage_mods\",\"arguments\":{\"action\":\"load\",\"code\":\"fixed\"}}"
                    },
                    new[] { "Recovered." });

                FlakyManageModsTool tool = new();
                MeaiLlmClient client = new(innerClient: inner, logger: spy, settings: settings,
                    supportsNativeToolCalling: false, memoryStore: new InMemoryMemoryStore());
                LlmCompletionRequest request = new()
                {
                    AgentRoleId = BuiltInAgentRoleIds.Agent,
                    SystemPrompt = "x",
                    UserPayload = "make boss reward",
                    TraceId = "play-stream-retry-after-empty",
                    Tools = new List<ILlmTool> { tool }
                };

                string visible = "";
                LlmStreamChunk lastChunk = null;
                await foreach (LlmStreamChunk chunk in client.CompleteStreamingAsync(request: request,
                                   cancellationToken: CancellationToken.None))
                {
                    if (!string.IsNullOrEmpty(value: chunk.Text)) visible += chunk.Text;

                    if (chunk.IsDone) lastChunk = chunk;
                }

                Assert.AreEqual(expected: 2, actual: tool.CallCount,
                    message: "The failed tool call should be retried after the empty model turn.");
                Assert.AreEqual(expected: 4, actual: inner.StreamCalls,
                    message: "Expected fail call, empty turn, corrected call, final prose.");
                Assert.IsTrue(condition: inner.UserMessages.Any(m =>
                        m.Contains(value: "attempt to index a function value") &&
                        m.Contains(value: "retry with a corrected tool call")),
                    message: "The model should receive explicit retry feedback after returning whitespace.");
                StringAssert.Contains(expected: "Recovered.", actual: visible);
                Assert.IsNotNull(anObject: lastChunk);
                Assert.That(actual: lastChunk!.ExecutedToolCalls.Count,
                    expression: Is.GreaterThanOrEqualTo(expected: 2));
                Assert.IsTrue(condition: lastChunk.ExecutedToolCalls.Any(t => t.Name == "manage_mods" && !t.Success));
                Assert.IsTrue(condition: lastChunk.ExecutedToolCalls.Any(t => t.Name == "manage_mods" && t.Success));
            });
        }

        // ------------ Helpers ------------

        private static MEAI.ChatResponse MakeTextResponse(string text)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: text));
        }

        private sealed class ScriptedStreamClient : MEAI.IChatClient
        {
            private readonly Queue<string[]> _scripts;
            public int StreamCalls { get; private set; }

            public ScriptedStreamClient(params string[][] scripts)
            {
                _scripts = new Queue<string[]>(collection: scripts);
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chat,
                MEAI.ChatOptions o = null, CancellationToken ct = default)
            {
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "")));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chat, MEAI.ChatOptions o = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                StreamCalls++;
                if (_scripts.Count == 0) yield break;

                foreach (string s in _scripts.Dequeue())
                {
                    ct.ThrowIfCancellationRequested();
                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: s);
                    await Task.Yield();
                }
            }

            public object GetService(Type t, object key = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class ScriptedNonStreamClient : MEAI.IChatClient
        {
            private readonly Func<int, MEAI.ChatResponse> _fn;
            private int _i;

            public ScriptedNonStreamClient(Func<int, MEAI.ChatResponse> fn)
            {
                _fn = fn;
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chat,
                MEAI.ChatOptions o = null, CancellationToken ct = default)
            {
                _i++;
                return Task.FromResult(result: _fn(arg: _i));
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chat, MEAI.ChatOptions o = null, CancellationToken ct = default)
            {
                throw new NotSupportedException();
            }

            public object GetService(Type t, object key = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class CapturingScriptedStreamClient : MEAI.IChatClient
        {
            private readonly Queue<string[]> _scripts;
            public readonly List<string> UserMessages = new();
            public int StreamCalls { get; private set; }

            public CapturingScriptedStreamClient(params string[][] scripts)
            {
                _scripts = new Queue<string[]>(collection: scripts);
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(IEnumerable<MEAI.ChatMessage> chat,
                MEAI.ChatOptions o = null, CancellationToken ct = default)
            {
                return Task.FromResult(
                    result: new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                        content: "")));
            }

            public async IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chat, MEAI.ChatOptions o = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                StreamCalls++;
                UserMessages.AddRange(collection: chat.Where(m => m.Role == MEAI.ChatRole.User)
                    .Select(m => m.Text ?? ""));
                if (_scripts.Count == 0) yield break;

                foreach (string s in _scripts.Dequeue())
                {
                    ct.ThrowIfCancellationRequested();
                    yield return new MEAI.ChatResponseUpdate(role: MEAI.ChatRole.Assistant, content: s);
                    await Task.Yield();
                }
            }

            public object GetService(Type t, object key = null)
            {
                return null;
            }

            public void Dispose()
            {
            }
        }

        private sealed class FlakyManageModsTool : ILlmTool, IAIFunctionLlmTool
        {
            public int CallCount { get; private set; }
            public string Name => "manage_mods";
            public string Description => "Test manage_mods tool.";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;

            public MEAI.AIFunction CreateAIFunction()
            {
                Func<string, string, string> fn = (action, code) =>
                {
                    CallCount++;
                    return code == "fixed"
                        ? "{\"success\":true,\"message\":\"loaded\"}"
                        : "{\"success\":false,\"message\":\"manage_mods 'load' failed: attempt to index a function value\"}";
                };
                return MEAI.AIFunctionFactory.Create(
                    method: fn,
                    name: Name,
                    description: Description);
            }
        }

        private sealed class InMemoryMemoryStore : IAgentMemoryStore
        {
            public readonly Dictionary<string, AgentMemoryState> States = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                return States.TryGetValue(key: roleId, value: out state);
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                States[key: roleId] = state;
            }

            public void Clear(string roleId)
            {
                States.Remove(key: roleId);
            }

            public void ClearChatHistory(string roleId)
            {
            }

            public void AppendChatMessage(string roleId, string role, string content, bool persistToDisk = true)
            {
            }

            public ChatMessage[] GetChatHistory(string roleId, int maxMessages = 0)
            {
                return Array.Empty<ChatMessage>();
            }
        }

        private sealed class SpyLogger : IGameLogger, ILog
        {
            public readonly List<string> AllLines = new();

            // IGameLogger
            public void LogDebug(GameLogFeature f, string m, UnityEngine.Object c = null)
            {
                AllLines.Add(item: m);
            }

            public void LogInfo(GameLogFeature f, string m, UnityEngine.Object c = null)
            {
                AllLines.Add(item: m);
            }

            public void LogWarning(GameLogFeature f, string m, UnityEngine.Object c = null)
            {
                AllLines.Add(item: m);
            }

            public void LogError(GameLogFeature f, string m, UnityEngine.Object c = null)
            {
                AllLines.Add(item: m);
            }

            // ILog (used by ToolExecutionPolicy via Log.Instance)
            public void Debug(string message, string tag = null)
            {
                AllLines.Add(item: message);
            }

            public void Info(string message, string tag = null)
            {
                AllLines.Add(item: message);
            }

            public void Warn(string message, string tag = null)
            {
                AllLines.Add(item: message);
            }

            public void Error(string message, string tag = null)
            {
                AllLines.Add(item: message);
            }
        }
    }
#endif
}
