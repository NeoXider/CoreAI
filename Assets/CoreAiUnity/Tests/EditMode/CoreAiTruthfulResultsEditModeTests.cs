using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Chat;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Newcomer audit A5 and A6. A provider failure used to come back from <c>CoreAi.AskAsync</c> as the reply
    /// (<c>AiOrchestrator</c> returns the error text for <c>Chat</c>-tagged tasks), so <c>"HTTP 503 ..."</c> became
    /// an NPC line, and <c>SmartAskAsync</c> joined the streamed text and never read the error chunk. Now every
    /// string entry point throws <see cref="LlmRequestFailedException"/>, the <c>*ResultAsync</c> twins return
    /// <c>Ok = false</c>, and the failure text is never a reply value.
    /// </summary>
    [TestFixture]
    public sealed class CoreAiTruthfulResultsEditModeTests
    {
        private const string ProviderErrorText = "HTTP 503: upstream unavailable";

        private SynchronizationContext _previousContext;

        /// <summary>
        /// WHY detached: the facade's buffered paths are awaited from the test thread, and Unity's context would post
        /// their continuations back to that same thread.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            _previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext: null);
            CoreAi.Invalidate();
        }

        [TearDown]
        public void TearDown()
        {
            CoreAi.Invalidate();
            SynchronizationContext.SetSynchronizationContext(syncContext: _previousContext);
        }

        private static readonly AiAttachment Text = AiAttachment.FromText(fileName: "notes.md", text: "# notes");

        private static readonly Dictionary<string, Func<Task<string>>> StringEntryPoints = new()
        {
            [key: "AskAsync"] = () => CoreAi.AskAsync(userMessage: "q"),
            [key: "AskAsync+attachment"] = () => CoreAi.AskAsync(userMessage: "q", attachment: Text),
            [key: "AskAsync+attachments"] = () => CoreAi.AskAsync(userMessage: "q", attachments: new[] { Text }),
            [key: "SmartAskAsync buffered"] = () => CoreAi.SmartAskAsync(userMessage: "q", uiStreamingOverride: false),
            [key: "SmartAskAsync streamed"] = () => CoreAi.SmartAskAsync(userMessage: "q", uiStreamingOverride: true),
            [key: "SmartAskAsync+attachment streamed"] = () =>
                CoreAi.SmartAskAsync(userMessage: "q", attachment: Text, uiStreamingOverride: true),
            [key: "SmartAskAsync+attachments buffered"] = () =>
                CoreAi.SmartAskAsync(userMessage: "q", attachments: new[] { Text }, uiStreamingOverride: false),
            [key: "StreamAsync"] = () => CollectAsync(stream: CoreAi.StreamAsync(userMessage: "q")),
            [key: "StreamAsync+attachment"] = () =>
                CollectAsync(stream: CoreAi.StreamAsync(userMessage: "q", attachment: Text)),
            [key: "StreamAsync+attachments"] = () =>
                CollectAsync(stream: CoreAi.StreamAsync(userMessage: "q", attachments: new[] { Text })),
            [key: "OrchestrateAsync"] = () =>
                CoreAi.OrchestrateAsync(task: new AiTaskRequest { RoleId = "Creator", Hint = "q" }),
            [key: "OrchestrateStreamCollectAsync"] = () =>
                CoreAi.OrchestrateStreamCollectAsync(task: new AiTaskRequest { RoleId = "Creator", Hint = "q" })
        };

        private static IEnumerable<string> EntryPointNames => StringEntryPoints.Keys;

        [TestCaseSource(sourceName: nameof(EntryPointNames))]
        public async Task ProviderFailure_ThroughEveryStringEntryPoint_ThrowsAndNeverBecomesTheReply(string entryPoint)
        {
            ScriptedOrchestrator orchestrator = UseFacade(orchestrator: ScriptedOrchestrator.Failing());

            Exception failure = await CaptureAsync(run: StringEntryPoints[key: entryPoint]);

            Assert.IsInstanceOf<LlmRequestFailedException>(actual: failure,
                message: $"{entryPoint} must surface the failure instead of returning it as the reply.");
            Assert.IsInstanceOf<InvalidOperationException>(actual: failure,
                message: "Existing StreamAsync handlers keep catching it.");
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable,
                actual: ((LlmRequestFailedException)failure).ErrorCode);
            Assert.AreEqual(expected: 503, actual: ((LlmRequestFailedException)failure).HttpStatus);
            Assert.AreEqual(expected: 0, actual: orchestrator.LegacyCalls,
                message:
                "The legacy string path returns the error text for chat tasks; a typed orchestrator is never asked it.");
        }

        [TestCaseSource(sourceName: nameof(EntryPointNames))]
        public async Task Success_ThroughEveryStringEntryPoint_ReturnsTheReply(string entryPoint)
        {
            UseFacade(orchestrator: ScriptedOrchestrator.Succeeding(reply: "the reply"));

            string reply = await StringEntryPoints[key: entryPoint]();

            Assert.AreEqual(expected: "the reply", actual: reply);
        }

        [Test]
        public async Task AskResultAsync_ReturnsTheTypedFailure_WithoutThrowing()
        {
            UseFacade(orchestrator: ScriptedOrchestrator.Failing());

            LlmCompletionResult result = await CoreAi.AskResultAsync(userMessage: "q");

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: result.ErrorCode);
            Assert.AreEqual(expected: 503, actual: result.HttpStatus);
            Assert.AreNotEqual(expected: ProviderErrorText, actual: result.Content);
        }

        [Test]
        public async Task AskResultAsync_ReturnsTheReply_OnSuccess()
        {
            UseFacade(orchestrator: ScriptedOrchestrator.Succeeding(reply: "hello"));

            LlmCompletionResult result = await CoreAi.AskResultAsync(userMessage: "q", attachment: Text);

            Assert.IsTrue(condition: result.Ok);
            Assert.AreEqual(expected: "hello", actual: result.Content);
        }

        [Test]
        public async Task SmartAskResultAsync_Streamed_ReturnsTheFailure_WithThePartialText()
        {
            UseFacade(orchestrator: ScriptedOrchestrator.Failing());
            List<string> fragments = new();

            LlmCompletionResult result = await CoreAi.SmartAskResultAsync(userMessage: "q", onChunk: fragments.Add,
                uiStreamingOverride: true);

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: result.ErrorCode);
            Assert.AreEqual(expected: "half an ans", actual: result.Content,
                message: "The text streamed before the failure is reported as partial.");
            CollectionAssert.AreEqual(expected: new[] { "half an ans" }, actual: fragments);
        }

        [Test]
        public async Task SmartAskResultAsync_BothPaths_ReturnTheReply_OnSuccess()
        {
            UseFacade(orchestrator: ScriptedOrchestrator.Succeeding(reply: "all of it"));

            LlmCompletionResult streamed =
                await CoreAi.SmartAskResultAsync(userMessage: "q", uiStreamingOverride: true);
            LlmCompletionResult buffered = await CoreAi.SmartAskResultAsync(userMessage: "q",
                attachments: new[] { Text },
                uiStreamingOverride: false);

            Assert.IsTrue(condition: streamed.Ok);
            Assert.AreEqual(expected: "all of it", actual: streamed.Content);
            Assert.IsTrue(condition: buffered.Ok);
            Assert.AreEqual(expected: "all of it", actual: buffered.Content);
        }

        [Test]
        public async Task SmartAskAsync_Streamed_DeliversTheFragmentsBeforeItThrows()
        {
            UseFacade(orchestrator: ScriptedOrchestrator.Failing());
            List<string> fragments = new();

            Exception failure = await CaptureAsync(() =>
                CoreAi.SmartAskAsync(userMessage: "q", onChunk: fragments.Add, uiStreamingOverride: true));

            Assert.IsInstanceOf<LlmRequestFailedException>(actual: failure);
            CollectionAssert.AreEqual(expected: new[] { "half an ans" }, actual: fragments);
        }

        [Test]
        public async Task OrchestrateResultAsync_ReturnsTheTypedFailure()
        {
            UseFacade(orchestrator: ScriptedOrchestrator.Failing());

            LlmCompletionResult result = await CoreAi.OrchestrateResultAsync(
                task: new AiTaskRequest { RoleId = "Creator", Hint = "q" });

            Assert.IsFalse(condition: result.Ok);
            Assert.AreEqual(expected: LlmErrorCode.BackendUnavailable, actual: result.ErrorCode);
        }

        [Test]
        public async Task AuthFailure_ThroughAskAsync_KeepsTheProviderTextOutOfTheException()
        {
            UseFacade(orchestrator: new ScriptedOrchestrator(result: new LlmCompletionResult
            {
                Ok = false, Error = "HTTP 401: key sk-live-secret rejected", ErrorCode = LlmErrorCode.AuthExpired,
                HttpStatus = 401
            }, legacyText: "HTTP 401: key sk-live-secret rejected", stream: Array.Empty<LlmStreamChunk>()));

            Exception failure = await CaptureAsync(() => CoreAi.AskAsync(userMessage: "q"));

            Assert.IsInstanceOf<LlmRequestFailedException>(actual: failure);
            Assert.That(actual: failure.ToString(), expression: Does.Not.Contain(expected: "sk-live-secret"));
            Assert.AreEqual(expected: LlmErrorCode.AuthExpired, actual: ((LlmRequestFailedException)failure).ErrorCode);
        }

        [Test]
        public async Task LegacyStringOrchestrator_KeepsItsOwnString()
        {
            LegacyStringOrchestrator orchestrator = new(text: "whatever the host says");
            CoreAi.SetResolver(() => orchestrator);
            InstallChatService(orchestrator: orchestrator);

            Assert.AreEqual(expected: "whatever the host says", actual: await CoreAi.AskAsync(userMessage: "q"),
                message:
                "Without typed results nothing else is known about the turn: the documented boundary of the rule.");
        }

        [Test]
        public async Task ChatService_SmartSend_ThrowsOnAnErrorChunk_AndReturnsTheTextOfACleanStream()
        {
            ScriptedOrchestrator failing = ScriptedOrchestrator.Failing();
            ScriptedOrchestrator clean = ScriptedOrchestrator.Succeeding(reply: "abc");
            CoreAiChatService failingService = new(orchestrator: failing, settings: new StubSettings(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "smart-send"));
            CoreAiChatService cleanService = new(orchestrator: clean, settings: new StubSettings(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "smart-send"));

            Exception failure = await CaptureAsync(() =>
                failingService.SendMessageSmartAsync(userText: "hi", roleId: "Role", onChunk: null,
                    uiStreamingOverride: true));
            string text = await cleanService.SendMessageSmartAsync(userText: "hi", roleId: "Role", onChunk: null,
                uiStreamingOverride: true);

            Assert.IsInstanceOf<LlmRequestFailedException>(actual: failure,
                message: "An {IsDone, Error} chunk used to be joined away, leaving half an answer as the reply.");
            Assert.AreEqual(expected: "abc", actual: text);
        }

        private static async Task<string> CollectAsync(IAsyncEnumerable<string> stream)
        {
            string text = "";
            await foreach (string chunk in stream) text += chunk;

            return text;
        }

        private static async Task<Exception> CaptureAsync(Func<Task> run)
        {
            try
            {
                await run();
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail(message: "Expected the call to throw.");
            return null;
        }

        private static ScriptedOrchestrator UseFacade(ScriptedOrchestrator orchestrator)
        {
            CoreAi.SetResolver(() => orchestrator);
            InstallChatService(orchestrator: orchestrator);
            return orchestrator;
        }

        private static void InstallChatService(IAiOrchestrationService orchestrator)
        {
            // WHY: without a CoreAILifetimeScope the resolver supplies only the orchestrator, so the chat service the
            // string overloads run through is installed over it the way a scene scope would provide one.
            typeof(CoreAi).GetField(name: "_chatService", bindingAttr: BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(obj: null, value: new CoreAiChatService(orchestrator: orchestrator,
                    settings: new StubSettings(),
                    actorIdentityProvider: new LocalActorIdentityProvider(actorId: "truthful-results")));
        }

        /// <summary>
        /// A typed orchestrator whose legacy string path behaves like <c>AiOrchestrator</c> for chat tasks: it
        /// returns the failure text as if it were the reply.
        /// </summary>
        private sealed class ScriptedOrchestrator : IAiOrchestrationService, IAiTaskResultService,
            IAiActorContextResolver
        {
            private readonly LlmCompletionResult _result;
            private readonly string _legacyText;
            private readonly LlmStreamChunk[] _stream;

            private readonly IActorIdentityProvider _identity =
                new LocalActorIdentityProvider(actorId: "truthful-results");

            public ScriptedOrchestrator(LlmCompletionResult result, string legacyText, LlmStreamChunk[] stream)
            {
                _result = result;
                _legacyText = legacyText;
                _stream = stream;
            }

            public int LegacyCalls { get; private set; }

            public static ScriptedOrchestrator Failing()
            {
                return new ScriptedOrchestrator(
                    result: new LlmCompletionResult
                    {
                        Ok = false, Error = ProviderErrorText, ErrorCode = LlmErrorCode.BackendUnavailable,
                        HttpStatus = 503
                    },
                    legacyText: ProviderErrorText,
                    stream: new[]
                    {
                        new LlmStreamChunk { Text = "half an ans" },
                        new LlmStreamChunk
                        {
                            IsDone = true, Error = ProviderErrorText, ErrorCode = LlmErrorCode.BackendUnavailable,
                            HttpStatus = 503
                        }
                    });
            }

            public static ScriptedOrchestrator Succeeding(string reply)
            {
                return new ScriptedOrchestrator(
                    result: new LlmCompletionResult { Ok = true, Content = reply },
                    legacyText: reply,
                    stream: new[]
                    {
                        new LlmStreamChunk { Text = reply.Substring(startIndex: 0, length: 1) },
                        new LlmStreamChunk { Text = reply.Substring(startIndex: 1) },
                        new LlmStreamChunk { IsDone = true }
                    });
            }

            public ActorContext ResolveActorContext(AiTaskRequest request)
            {
                request.ActorContext ??= _identity.GetActorContext(roleId: request.RoleId);
                return request.ActorContext.Value;
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                LegacyCalls++;
                return Task.FromResult(result: _legacyText);
            }

            public Task<LlmCompletionResult> RunTaskResultAsync(AiTaskRequest task,
                CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: _result);
            }

            public async IAsyncEnumerable<LlmStreamChunk> RunStreamingAsync(
                AiTaskRequest task,
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                foreach (LlmStreamChunk chunk in _stream)
                {
                    await Task.Yield();
                    yield return chunk;
                }
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class LegacyStringOrchestrator : IAiOrchestrationService
        {
            private readonly string _text;

            public LegacyStringOrchestrator(string text)
            {
                _text = text;
            }

            public Task<string> RunTaskAsync(AiTaskRequest task, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(result: _text);
            }

            public void CancelTasks(string cancellationScope)
            {
            }
        }

        private sealed class StubSettings : ICoreAISettings
        {
            public string UniversalSystemPromptPrefix { get; set; } = "";
            public float Temperature { get; set; } = 0.1f;
            public int ContextWindowTokens => 8192;
            public int MaxLuaRepairRetries => 3;
            public int MaxToolCallRetries => 3;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableHttpDebugLogging => false;
            public bool LogMeaiToolCallingSteps => false;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 0f;
            public int MaxLlmRequestRetries => 2;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => false;
            public bool LogToolCalls => false;
            public bool LogToolCallArguments => false;
            public bool LogToolCallResults => false;
            public bool EnableStreaming { get; set; } = true;
        }
    }
}
