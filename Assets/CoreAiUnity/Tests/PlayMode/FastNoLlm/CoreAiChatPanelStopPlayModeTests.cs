using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Chat;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace CoreAI.Tests.PlayMode
{
    public sealed class CoreAiChatPanelStopPlayModeTests
    {
        [UnityTearDown]
        public IEnumerator UnloadLoadedScenes()
        {
            // Single-mode scene loads otherwise persist past this test and leak their scope into the
            // rest of the PlayMode run.
            yield return PlayModeSceneSandbox.UnloadToEmptyScene();
        }

        private sealed class PanelHarness : CoreAiChatPanel
        {
            public void AssignTest(CoreAiChatConfig cfg, CoreAiChatService svc)
            {
                config = cfg;
                ChatService = svc;
            }
        }

        private sealed class CancelThenRecoverStreamingOrchestrator : IAiOrchestrationService
        {
            private int _streamingCalls;
            private readonly TaskCompletionSource<bool> _secondStreamStarted = new();

            public Task SecondStreamStarted => _secondStreamStarted.Task;

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                int call = Interlocked.Increment(location: ref _streamingCalls);
                if (call == 1)
                {
                    yield return new LlmStreamChunk { Text = "first" };
                    yield return new LlmStreamChunk { IsDone = true };
                    yield break;
                }

                if (call == 2)
                {
                    _secondStreamStarted.TrySetResult(result: true);
                    while (!ct.IsCancellationRequested) await Task.Yield();

                    ct.ThrowIfCancellationRequested();
                    yield break;
                }

                yield return new LlmStreamChunk { Text = "third" };
                yield return new LlmStreamChunk { IsDone = true };
            }

            public void CancelTasks(string scopeId)
            {
            }
        }

        private sealed class SceneChatStreamingProbeOrchestrator : IAiOrchestrationService
        {
            private int _streamingCalls;
            private int _secondTextChunks;
            private readonly TaskCompletionSource<bool> _secondChunkGate = new();

            public int StreamingCalls => _streamingCalls;
            public int FirstTextChunks { get; private set; }
            public int SecondTextChunks => _secondTextChunks;
            public int ThirdTextChunks { get; private set; }
            public bool SecondCancellationObserved { get; private set; }
            public Task SecondChunkGate => _secondChunkGate.Task;

            public Task<string> RunTaskAsync(AiTaskRequest request, CancellationToken ct = default)
            {
                return Task.FromResult(result: string.Empty);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest request,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken ct = default)
            {
                int call = Interlocked.Increment(location: ref _streamingCalls);
                Debug.Log(
                    message: $"[CoreAI.Tests.ChatSceneStreaming] stream call {call} started; hint={request.Hint}");

                if (call == 1)
                {
                    yield return TextChunk(call: call, text: "scene-first-a ");
                    FirstTextChunks++;
                    await Task.Yield();
                    yield return TextChunk(call: call, text: "scene-first-b");
                    FirstTextChunks++;
                    yield return DoneChunk(call: call);
                    yield break;
                }

                if (call == 2)
                {
                    yield return TextChunk(call: call, text: "scene-stop-a ");
                    Interlocked.Increment(location: ref _secondTextChunks);
                    await Task.Yield();
                    yield return TextChunk(call: call, text: "scene-stop-b ");
                    Interlocked.Increment(location: ref _secondTextChunks);
                    _secondChunkGate.TrySetResult(result: true);

                    while (!ct.IsCancellationRequested) await Task.Yield();

                    SecondCancellationObserved = true;
                    Debug.Log(message: "[CoreAI.Tests.ChatSceneStreaming] stream call 2 cancellation observed");
                    ct.ThrowIfCancellationRequested();
                    yield break;
                }

                yield return TextChunk(call: call, text: "scene-third-a ");
                ThirdTextChunks++;
                await Task.Yield();
                yield return TextChunk(call: call, text: "scene-third-b");
                ThirdTextChunks++;
                yield return DoneChunk(call: call);
            }

            public void CancelTasks(string scopeId)
            {
                Debug.Log(message: $"[CoreAI.Tests.ChatSceneStreaming] CancelTasks({scopeId})");
            }

            private static LlmStreamChunk TextChunk(int call, string text)
            {
                Debug.Log(message: $"[CoreAI.Tests.ChatSceneStreaming] stream call {call} text chunk: {text}");
                return new LlmStreamChunk { Text = text };
            }

            private static LlmStreamChunk DoneChunk(int call)
            {
                Debug.Log(message: $"[CoreAI.Tests.ChatSceneStreaming] stream call {call} done");
                return new LlmStreamChunk { IsDone = true };
            }
        }

        [UnityTest]
        public IEnumerator StopAgent_CancelsAnInFlightCompactCommandWithoutAChatTurn()
        {
            GameObject go = new(name: "Compact command stop");
            go.SetActive(value: false);
            PanelHarness panel = go.AddComponent<PanelHarness>();
            PendingCompactionOrchestrator orchestrator = new();
            panel.AssignTest(cfg: null, svc: new CoreAiChatService(orchestrator: orchestrator));
            SetPrivateField(panel: panel, fieldName: "_cts", value: new CancellationTokenSource());
            MethodInfo run = typeof(CoreAiChatPanel).GetMethod(name: "TryRunCompactCommand",
                bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(anObject: run);
            Assert.AreEqual(expected: true, actual: run.Invoke(obj: panel, parameters: new object[] { "/compact", false }));
            yield return null;

            Assert.IsTrue(condition: orchestrator.Started);
            panel.StopAgent();
            bool cancelled = orchestrator.Token.IsCancellationRequested;
            orchestrator.Release.TrySetResult(result: true);
            yield return null;
            Object.DestroyImmediate(obj: go);
            Assert.IsTrue(condition: cancelled);
        }

        private sealed class PendingCompactionOrchestrator : IAiOrchestrationService
        {
            public bool Started { get; private set; }
            public CancellationToken Token { get; private set; }
            public TaskCompletionSource<bool> Release { get; } = new();

            public async Task<ConversationCompactionResult> CompactConversationAsync(ConversationCompactionRequest request,
                CancellationToken cancellationToken = default)
            {
                Token = cancellationToken;
                Started = true;
                await Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return new ConversationCompactionResult { Outcome = ConversationCompactionOutcome.NothingToCompact };
            }

            public void CancelTasks(string cancellationScope)
            {
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                throw new System.NotSupportedException();
            }
        }

        [UnityTest]
        [Timeout(timeout: 120000)]
        public IEnumerator StopAgent_WhenStreamingRequestActive_CancelsCtsAndUnlocksUiState()
        {
            GameObject go = new(name: "CoreAiChatPanel_StopAgent_PlayMode_Test");
            go.SetActive(value: false);

            CoreAiChatPanel panel = go.AddComponent<CoreAiChatPanel>();
            CancellationTokenSource rootCts = new();
            CancellationTokenSource activeRequestCts = new();

            // WHY the lifecycle flag: a stop re-arms the root source only on a LIVE panel - on a disabled or
            // destroyed one the replacement would have no owner left to dispose it. This panel is built on an
            // inactive object, so OnEnable never runs; the flag puts it in the state a scene panel is in.
            SetPrivateField(panel: panel, fieldName: "_lifecycleActive", value: true);
            SetPrivateField(panel: panel, fieldName: "_cts", value: rootCts);
            SetPrivateField(panel: panel, fieldName: "_isSending", value: true);
            SetPrivateField(panel: panel, fieldName: "_isStreaming", value: true);
            SetPrivateField(panel: panel, fieldName: "_activeRequestCts", value: activeRequestCts);

            yield return null;

            panel.StopAgent();

            yield return null;

            Assert.IsTrue(condition: activeRequestCts.IsCancellationRequested,
                message: "Active streaming/request CTS should be cancelled.");
            Assert.IsTrue(condition: rootCts.IsCancellationRequested,
                message: "Root CTS should be cancelled and replaced by StopAgent().");
            Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isSending"),
                message: "Chat panel should no longer be sending.");
            Assert.IsFalse(condition: GetPrivateField<bool>(panel: panel, fieldName: "_isStreaming"),
                message: "Chat panel should no longer be streaming.");
            Assert.IsNotNull(anObject: GetPrivateField<CancellationTokenSource>(panel: panel, fieldName: "_cts"),
                message: "Root CTS should be recreated for future sends.");

            Object.DestroyImmediate(obj: go);
        }

        [UnityTest]
        [Timeout(timeout: 120000)]
        public IEnumerator StopAgent_AfterCancellingStreamingRequest_AllowsNextStreamingSubmit()
        {
            GameObject go = new(name: "CoreAiChatPanel_StopAgent_Recover_PlayMode_Test");
            go.SetActive(value: false);

            PanelHarness panel = go.AddComponent<PanelHarness>();
            CoreAiChatConfig cfg = CreateChatConfig(streaming: true);
            CancelThenRecoverStreamingOrchestrator orchestrator = new();
            CoreAiChatService service = new(orchestrator: orchestrator);
            panel.AssignTest(cfg: cfg, svc: service);
            SetPrivateField(panel: panel, fieldName: "_cts", value: new CancellationTokenSource());
            // WHY: This no-UIDocument harness isolates stop/recovery; mark its synthetic lifecycle active
            // so each submit reaches the streaming pipeline instead of the inactive-panel guard.
            SetPrivateField(panel: panel, fieldName: "_lifecycleActive", value: true);

            int completedResponses = 0;
            panel.OnAiResponseCompleted += _ => completedResponses++;

            Task<string?> first = panel.SubmitMessageFromExternalAsync(
                messageText: "first",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false },
                cancellationToken: CancellationToken.None);

            yield return AwaitTask(task: first);

            Assert.IsFalse(condition: first.IsFaulted, message: first.Exception?.ToString());
            Assert.AreEqual(expected: "first", actual: first.Result);
            Assert.AreEqual(expected: 1, actual: completedResponses);
            Assert.IsFalse(condition: panel.IsBusy,
                message: "Panel must be idle after first successful streaming turn.");

            Task<string?> cancelled = panel.SubmitMessageFromExternalAsync(
                messageText: "cancel this stream",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false },
                cancellationToken: CancellationToken.None);

            yield return AwaitTask(task: orchestrator.SecondStreamStarted);

            Assert.IsTrue(condition: panel.IsBusy,
                message: "Panel must be busy while the second streaming turn is in flight.");
            Assert.DoesNotThrow(code: panel.StopAgent,
                message: "StopAgent must not throw while cancelling active streaming.");

            yield return AwaitTask(task: cancelled);

            Assert.IsFalse(condition: cancelled.IsFaulted, message: cancelled.Exception?.ToString());
            Assert.IsNull(anObject: cancelled.Result, message: "Cancelled streaming turn should return null.");
            Assert.AreEqual(expected: 1, actual: completedResponses,
                message: "Stop must not fire OnAiResponseCompleted for a cancelled turn.");
            Assert.IsFalse(condition: panel.IsBusy, message: "Panel must unlock after StopAgent cancellation.");

            Task<string?> third = panel.SubmitMessageFromExternalAsync(
                messageText: "third",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = false },
                cancellationToken: CancellationToken.None);

            yield return AwaitTask(task: third);

            Assert.IsFalse(condition: third.IsFaulted, message: third.Exception?.ToString());
            Assert.AreEqual(expected: "third", actual: third.Result);
            Assert.AreEqual(expected: 2, actual: completedResponses);
            Assert.IsFalse(condition: panel.IsBusy,
                message: "Panel must remain reusable after post-cancel streaming turn.");

            Object.DestroyImmediate(obj: cfg);
            Object.DestroyImmediate(obj: go);
        }

        [UnityTest]
        [Timeout(timeout: 120000)]
        public IEnumerator CoreAiChatDemoScene_WithStubOrchestrator_StreamsStopsAndStreamsAgain()
        {
            // WHY: yield once before any skip. Assert.Ignore thrown on the very first MoveNext() of a
            // [UnityTest] wedges the PlayMode runner instead of reporting a skip, and a wedged runner
            // blocks every remaining test in the suite.
            yield return null;

            if (!PlayModeSceneSandbox.IsSceneInBuildSettings(sceneName: "CoreAiChatDemo"))
            {
                Assert.Ignore(message: "CoreAiChatDemo scene is not in Build Settings; skipping the scene test.");
                yield break;
            }

            SceneManager.LoadScene(sceneName: "CoreAiChatDemo", mode: LoadSceneMode.Single);
            yield return null;
            yield return null;

            CoreAiChatPanel panel = null;
            for (int i = 0; i < 120 && panel == null; i++)
            {
                panel = Object.FindFirstObjectByType<CoreAiChatPanel>();
                yield return null;
            }

            Assert.IsNotNull(anObject: panel, message: "CoreAiChatDemo scene must contain CoreAiChatPanel.");
            panel.SetCollapsed(collapsed: false, persist: false);

            SceneChatStreamingProbeOrchestrator orchestrator = new();
            panel.ChatService = new CoreAiChatService(orchestrator: orchestrator);

            int completions = 0;
            string lastCompleted = null;
            panel.OnAiResponseCompleted += response =>
            {
                completions++;
                lastCompleted = response;
                Debug.Log(message: $"[CoreAI.Tests.ChatSceneStreaming] completed response {completions}: {response}");
            };

            Debug.Log(message: "[CoreAI.Tests.ChatSceneStreaming] first scene chat send");
            Task<string?> first = panel.SubmitMessageFromExternalAsync(
                messageText: "scene first",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = true },
                cancellationToken: CancellationToken.None);

            yield return AwaitTask(task: first);

            Assert.IsFalse(condition: first.IsFaulted, message: first.Exception?.ToString());
            Assert.AreEqual(expected: "scene-first-a scene-first-b", actual: first.Result);
            Assert.AreEqual(expected: 2, actual: orchestrator.FirstTextChunks);
            Assert.AreEqual(expected: 1, actual: completions);
            Assert.AreEqual(expected: first.Result, actual: lastCompleted);
            Assert.IsFalse(condition: panel.IsBusy,
                message: "Scene chat panel must be idle after first streaming turn.");

            Debug.Log(message: "[CoreAI.Tests.ChatSceneStreaming] second scene chat send; will stop after chunks");
            Task<string?> cancelled = panel.SubmitMessageFromExternalAsync(
                messageText: "scene stop",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = true },
                cancellationToken: CancellationToken.None);

            yield return AwaitTask(task: orchestrator.SecondChunkGate);

            int chunksAtStop = orchestrator.SecondTextChunks;
            Assert.GreaterOrEqual(arg1: chunksAtStop, arg2: 2,
                message: "Second streaming turn must emit visible chunks before Stop.");
            Assert.IsTrue(condition: panel.IsBusy, message: "Scene chat panel must be busy before StopAgent.");

            panel.StopAgent();

            yield return AwaitTask(task: cancelled);

            int chunksAfterStop = orchestrator.SecondTextChunks;
            for (int i = 0; i < 10; i++) yield return null;

            Assert.IsFalse(condition: cancelled.IsFaulted, message: cancelled.Exception?.ToString());
            Assert.IsNull(anObject: cancelled.Result,
                message: "Stopped scene streaming turn should not complete as assistant response.");
            Assert.IsTrue(condition: orchestrator.SecondCancellationObserved,
                message: "StopAgent must cancel the active scene streaming request.");
            Assert.AreEqual(expected: chunksAtStop, actual: chunksAfterStop,
                message: "No additional chunks should be emitted after StopAgent cancellation.");
            Assert.AreEqual(expected: 1, actual: completions,
                message: "Stopped turn must not fire completed response.");
            Assert.IsFalse(condition: panel.IsBusy, message: "Scene chat panel must unlock after StopAgent.");

            Debug.Log(message: "[CoreAI.Tests.ChatSceneStreaming] third scene chat send after stop");
            Task<string?> third = panel.SubmitMessageFromExternalAsync(
                messageText: "scene third",
                options: new CoreAiChatExternalSubmitOptions { AppendUserMessageToChat = true },
                cancellationToken: CancellationToken.None);

            yield return AwaitTask(task: third);

            Assert.IsFalse(condition: third.IsFaulted, message: third.Exception?.ToString());
            Assert.AreEqual(expected: "scene-third-a scene-third-b", actual: third.Result);
            Assert.AreEqual(expected: 2, actual: orchestrator.ThirdTextChunks);
            Assert.AreEqual(expected: 2, actual: completions);
            Assert.AreEqual(expected: third.Result, actual: lastCompleted);
            Assert.AreEqual(expected: 3, actual: orchestrator.StreamingCalls);
            Assert.IsFalse(condition: panel.IsBusy,
                message: "Scene chat panel must remain reusable after stop recovery.");
        }

        private static IEnumerator AwaitTask(Task task)
        {
            const int maxFrames = 1200;
            int frames = 0;
            while (!task.IsCompleted && frames++ < maxFrames) yield return null;

            Assert.IsTrue(condition: task.IsCompleted, message: "Task did not complete within the test frame budget.");
        }

        private static CoreAiChatConfig CreateChatConfig(bool streaming)
        {
            CoreAiChatConfig cfg = ScriptableObject.CreateInstance<CoreAiChatConfig>();
            FieldInfo field =
                typeof(CoreAiChatConfig).GetField(name: "_enableStreaming",
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field);
            field.SetValue(obj: cfg, value: streaming);
            return cfg;
        }

        private static void SetPrivateField<T>(CoreAiChatPanel panel, string fieldName, T value)
        {
            FieldInfo field =
                typeof(CoreAiChatPanel).GetField(name: fieldName,
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Private field not found: {fieldName}");
            field.SetValue(obj: panel, value: value);
        }

        private static T GetPrivateField<T>(CoreAiChatPanel panel, string fieldName)
        {
            FieldInfo field =
                typeof(CoreAiChatPanel).GetField(name: fieldName,
                    bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: field, message: $"Private field not found: {fieldName}");
            return (T)field.GetValue(obj: panel);
        }
    }
}
