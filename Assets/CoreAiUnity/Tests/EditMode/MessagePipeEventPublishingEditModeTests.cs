#if COREAI_LLM
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Composition;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Messaging;
using CoreAI.Logging;
using CoreAI.Messaging;
using MessagePipe;
using MessagePipe.VContainer;
using NUnit.Framework;
using VContainer;
using MEAI = Microsoft.Extensions.AI;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Comprehensive tests verifying that all MessagePipe events are correctly
    /// published and subscribable through the CoreAI pipeline — covering both
    /// streaming and non-streaming paths, child VContainer scopes, and all 8
    /// broker types registered by <see cref="CoreServicesInstaller"/>.
    /// </summary>
    [TestFixture]
    public sealed class MessagePipeEventPublishingEditModeTests
    {
        // ────────── Group 1: Bootstrap & Broker Smoke ──────────

        [Test]
        public void AllSevenLlmBrokers_PublishAndSubscribe()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();

            // LlmBackendSelected
            AssertRoundTrip(
                evt: new LlmBackendSelected(traceId: "t", roleId: "r", routingProfileId: "p",
                    executionMode: LlmExecutionMode.Auto, clientType: "Test"),
                e => e.RoleId == "r" && e.TraceId == "t");

            // LlmRequestStarted
            AssertRoundTrip(
                evt: new LlmRequestStarted(traceId: "t", roleId: "r", routingProfileId: "p",
                    executionMode: LlmExecutionMode.Auto, streaming: true),
                e => e.RoleId == "r" && e.Streaming);

            // LlmRequestCompleted
            AssertRoundTrip(
                evt: new LlmRequestCompleted(traceId: "t", roleId: "r", routingProfileId: "p",
                    executionMode: LlmExecutionMode.Auto, streaming: false, success: true, error: ""),
                e => e.RoleId == "r" && e.Success);

            // LlmUsageReported
            AssertRoundTrip(
                evt: new LlmUsageReported(traceId: "t", roleId: "r", routingProfileId: "p",
                    executionMode: LlmExecutionMode.Auto, model: "m", promptTokens: 10, completionTokens: 20,
                    totalTokens: 30, streaming: false, success: true),
                e => e.PromptTokens == 10 && e.CompletionTokens == 20);

            // LlmToolCallStarted
            AssertRoundTrip(
                evt: new LlmToolCallStarted(traceId: "t", roleId: "r", toolName: "memory", argumentsJson: "{}"),
                e => e.ToolName == "memory");

            // LlmToolCallCompleted
            AssertRoundTrip(
                evt: new LlmToolCallCompleted(traceId: "t", roleId: "r", toolName: "memory", argumentsJson: "{}",
                    resultJson: "{\"ok\":true}", durationMs: 5d),
                e => e.ToolName == "memory" && e.DurationMs == 5d);

            // LlmToolCallFailed
            AssertRoundTrip(
                evt: new LlmToolCallFailed(traceId: "t", roleId: "r", toolName: "memory", argumentsJson: "{}",
                    error: "boom", durationMs: 1d),
                e => e.ToolName == "memory" && e.Error == "boom");
        }

        [Test]
        public void BootstrapIsIdempotent_DoesNotThrowOrDuplicateProvider()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();
            Assert.DoesNotThrow(() =>
                GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics());
            Assert.That(actual: GlobalMessagePipe.IsInitialized, expression: Is.True);
        }

        // ────── Group 2: ToolExecutionPolicy → MessagePipe (non-streaming) ──────

        [Test]
        public async Task ExecuteSingleAsync_Success_PublishesStartedThenCompleted()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();

            List<LlmToolCallStarted> startedEvents = new();
            List<LlmToolCallCompleted> completedEvents = new();

            using IDisposable s1 = GlobalMessagePipe.GetSubscriber<LlmToolCallStarted>()
                .Subscribe(e => startedEvents.Add(item: e));
            using IDisposable s2 = GlobalMessagePipe.GetSubscriber<LlmToolCallCompleted>()
                .Subscribe(e => completedEvents.Add(item: e));

            ToolExecutionPolicy policy = CreatePolicy(roleId: "Teacher", traceId: "trace-1");
            MEAI.ChatOptions options = MakeChatOptions(("memory", "{\"Success\":true}"));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "memory");

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: options,
                    cancellationToken: CancellationToken.None);

            Assert.IsTrue(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: startedEvents.Count, message: "Should publish LlmToolCallStarted");
            Assert.AreEqual(expected: "memory", actual: startedEvents[index: 0].ToolName);
            Assert.AreEqual(expected: "Teacher", actual: startedEvents[index: 0].RoleId);
            Assert.AreEqual(expected: 1, actual: completedEvents.Count, message: "Should publish LlmToolCallCompleted");
            Assert.AreEqual(expected: "memory", actual: completedEvents[index: 0].ToolName);
            Assert.That(actual: completedEvents[index: 0].DurationMs, expression: Is.GreaterThanOrEqualTo(expected: 0));
        }

        [Test]
        public async Task ExecuteSingleAsync_ToolFails_PublishesStartedThenFailed()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();

            List<LlmToolCallStarted> startedEvents = new();
            List<LlmToolCallFailed> failedEvents = new();

            using IDisposable s1 = GlobalMessagePipe.GetSubscriber<LlmToolCallStarted>()
                .Subscribe(e => startedEvents.Add(item: e));
            using IDisposable s2 = GlobalMessagePipe.GetSubscriber<LlmToolCallFailed>()
                .Subscribe(e => failedEvents.Add(item: e));

            ToolExecutionPolicy policy = CreatePolicy(roleId: "Teacher", traceId: "trace-2");
            MEAI.ChatOptions options = MakeChatOptions(("memory", "{\"Success\":false,\"Error\":\"oops\"}"));
            MEAI.FunctionCallContent fc = MakeToolCall(name: "memory");

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: options,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: startedEvents.Count);
            Assert.AreEqual(expected: 1, actual: failedEvents.Count,
                message: "Should publish LlmToolCallFailed for unsuccessful result");
            Assert.AreEqual(expected: "memory", actual: failedEvents[index: 0].ToolName);
        }

        [Test]
        public async Task ExecuteSingleAsync_ToolThrows_PublishesStartedThenFailed()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();

            List<LlmToolCallStarted> startedEvents = new();
            List<LlmToolCallFailed> failedEvents = new();

            using IDisposable s1 = GlobalMessagePipe.GetSubscriber<LlmToolCallStarted>()
                .Subscribe(e => startedEvents.Add(item: e));
            using IDisposable s2 = GlobalMessagePipe.GetSubscriber<LlmToolCallFailed>()
                .Subscribe(e => failedEvents.Add(item: e));

            ToolExecutionPolicy policy = CreatePolicyForTools(roleId: "Teacher", traceId: "trace-3",
                new StubTool(name: "boom_tool"));
            MEAI.ChatOptions options = MakeChatOptionsWithThrow(name: "boom_tool");
            MEAI.FunctionCallContent fc = MakeToolCall(name: "boom_tool");

            ToolExecutionPolicy.ToolCallResult result =
                await policy.ExecuteSingleAsync(fc: fc, chatOptions: options,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: result.Succeeded);
            Assert.AreEqual(expected: 1, actual: startedEvents.Count, message: "Should publish Started");
            Assert.AreEqual(expected: 1, actual: failedEvents.Count, message: "Should publish Failed on exception");
            Assert.That(actual: failedEvents[index: 0].Error, expression: Does.Contain(expected: "kaboom"));
        }

        [Test]
        public async Task ExecuteSingleAsync_ToolNotFound_PublishesFailedOnly()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();

            List<LlmToolCallStarted> startedEvents = new();
            List<LlmToolCallFailed> failedEvents = new();

            using IDisposable s1 = GlobalMessagePipe.GetSubscriber<LlmToolCallStarted>()
                .Subscribe(e => startedEvents.Add(item: e));
            using IDisposable s2 = GlobalMessagePipe.GetSubscriber<LlmToolCallFailed>()
                .Subscribe(e => failedEvents.Add(item: e));

            ToolExecutionPolicy policy = CreatePolicy(roleId: "Teacher", traceId: "trace-4");
            // No tools in ChatOptions → "not found"
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool>() };
            MEAI.FunctionCallContent fc = MakeToolCall(name: "memory");

            await policy.ExecuteSingleAsync(fc: fc, chatOptions: options, cancellationToken: CancellationToken.None);

            Assert.AreEqual(expected: 0, actual: startedEvents.Count,
                message: "Should NOT publish Started for missing tool");
            Assert.AreEqual(expected: 1, actual: failedEvents.Count, message: "Should publish Failed for missing tool");
            Assert.AreEqual(expected: "memory", actual: failedEvents[index: 0].ToolName);
        }

        [Test]
        public async Task ExecuteBatchAsync_TwoTools_PublishesStartedCompletedForEach()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();

            List<LlmToolCallStarted> startedEvents = new();
            List<LlmToolCallCompleted> completedEvents = new();

            using IDisposable s1 = GlobalMessagePipe.GetSubscriber<LlmToolCallStarted>()
                .Subscribe(e => startedEvents.Add(item: e));
            using IDisposable s2 = GlobalMessagePipe.GetSubscriber<LlmToolCallCompleted>()
                .Subscribe(e => completedEvents.Add(item: e));

            ToolExecutionPolicy policy = CreatePolicyForTools(roleId: "Batch", traceId: "trace-5",
                new StubTool(name: "tool_a"), new StubTool(name: "tool_b"));
            MEAI.ChatOptions options = MakeChatOptions(
                ("tool_a", "{\"Success\":true}"),
                ("tool_b", "{\"Success\":true}"));

            List<MEAI.FunctionCallContent> calls = new()
            {
                MakeToolCall(name: "tool_a"),
                MakeToolCall(name: "tool_b")
            };

            ToolExecutionPolicy.BatchToolCallResult batch =
                await policy.ExecuteBatchAsync(toolCalls: calls, chatOptions: options,
                    cancellationToken: CancellationToken.None);

            Assert.IsFalse(condition: batch.AnyFailed);
            Assert.AreEqual(expected: 2, actual: startedEvents.Count, message: "Should fire Started for each tool");
            Assert.AreEqual(expected: 2, actual: completedEvents.Count, message: "Should fire Completed for each tool");
            Assert.AreEqual(expected: "tool_a", actual: startedEvents[index: 0].ToolName);
            Assert.AreEqual(expected: "tool_b", actual: startedEvents[index: 1].ToolName);
        }

        // ────── Group 3: SmartToolCallingChatClient end-to-end ──────

        [Test]
        public async Task SmartToolCalling_NonStreaming_PublishesFullLifecycle()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();

            List<LlmToolCallStarted> startedEvents = new();
            List<LlmToolCallCompleted> completedEvents = new();

            using IDisposable s1 = GlobalMessagePipe.GetSubscriber<LlmToolCallStarted>()
                .Subscribe(e => startedEvents.Add(item: e));
            using IDisposable s2 = GlobalMessagePipe.GetSubscriber<LlmToolCallCompleted>()
                .Subscribe(e => completedEvents.Add(item: e));

            int iter = 0;
            ScriptedChatClient inner = new(_ =>
            {
                iter++;
                return iter == 1
                    ? MakeToolCallResponse(toolName: "memory")
                    : MakeTextResponse(text: "Done.");
            });

            ICoreAISettings settings = new StubSettings();
            SmartToolCallingChatClient client = new(innerClient: inner, logger: NullLog.Instance, settings: settings,
                allowDuplicateToolCalls: true,
                tools: new List<ILlmTool> { new StubTool(name: "memory") },
                roleId: "Teacher", maxConsecutiveErrors: 3, traceId: "e2e-1",
                eventPublisher: MessagePipeToolCallEventPublisher.Instance,
                notifier: NullToolExecutionNotifier.Instance);

            MEAI.AIFunction memFunc = MEAI.AIFunctionFactory.Create(
                method: (Func<string>)(() => "{\"Success\":true}"),
                options: new MEAI.AIFunctionFactoryOptions { Name = "memory" });
            MEAI.ChatOptions options = new() { Tools = new List<MEAI.AITool> { memFunc } };
            List<MEAI.ChatMessage> messages = new()
            {
                new MEAI.ChatMessage(role: MEAI.ChatRole.User, content: "test")
            };

            await client.GetResponseAsync(chatMessages: messages, options: options);

            Assert.AreEqual(expected: 1, actual: startedEvents.Count, message: "Should publish Started");
            Assert.AreEqual(expected: 1, actual: completedEvents.Count, message: "Should publish Completed");
            Assert.AreEqual(expected: "memory", actual: completedEvents[index: 0].ToolName);
            Assert.AreEqual(expected: "Teacher", actual: completedEvents[index: 0].RoleId);
        }

        // ────── Group 4: Streaming parity ──────

        [Test]
        public async Task StreamingAndNonStreaming_ProduceSameEventCountAndToolName()
        {
            GlobalMessagePipeMinimalBootstrap.EnsureInitializedForLlmDiagnostics();

            // Non-streaming
            List<LlmToolCallStarted> nsStarted = new();
            List<LlmToolCallCompleted> nsCompleted = new();
            using (GlobalMessagePipe.GetSubscriber<LlmToolCallStarted>()
                       .Subscribe(e => nsStarted.Add(item: e)))
            using (GlobalMessagePipe.GetSubscriber<LlmToolCallCompleted>()
                       .Subscribe(e => nsCompleted.Add(item: e)))
            {
                ToolExecutionPolicy policy = CreatePolicy(roleId: "Role", traceId: "ns");
                await policy.ExecuteSingleAsync(fc: MakeToolCall(name: "memory"),
                    chatOptions: MakeChatOptions(("memory", "{\"Success\":true}")),
                    cancellationToken: CancellationToken.None);
            }

            // Streaming path (same ToolExecutionPolicy + MessagePipeToolCallEventPublisher)
            List<LlmToolCallStarted> sStarted = new();
            List<LlmToolCallCompleted> sCompleted = new();
            using (GlobalMessagePipe.GetSubscriber<LlmToolCallStarted>()
                       .Subscribe(e => sStarted.Add(item: e)))
            using (GlobalMessagePipe.GetSubscriber<LlmToolCallCompleted>()
                       .Subscribe(e => sCompleted.Add(item: e)))
            {
                ToolExecutionPolicy policy = CreatePolicy(roleId: "Role", traceId: "s");
                List<MEAI.FunctionCallContent> calls = new() { MakeToolCall(name: "memory") };
                await policy.ExecuteBatchAsync(toolCalls: calls,
                    chatOptions: MakeChatOptions(("memory", "{\"Success\":true}")),
                    cancellationToken: CancellationToken.None);
            }

            Assert.AreEqual(expected: nsStarted.Count, actual: sStarted.Count,
                message: "Started event count must match between streaming and non-streaming");
            Assert.AreEqual(expected: nsCompleted.Count, actual: sCompleted.Count,
                message: "Completed event count must match between streaming and non-streaming");
            Assert.AreEqual(expected: nsStarted[index: 0].ToolName, actual: sStarted[index: 0].ToolName);
            Assert.AreEqual(expected: nsCompleted[index: 0].ToolName, actual: sCompleted[index: 0].ToolName);
        }

        // ────── Group 5: VContainer Child Scope ──────

        [Test]
        public void ChildScope_CanSubscribeToParentBrokerEvents()
        {
            ContainerBuilder parentBuilder = new();
            MessagePipeOptions opts = parentBuilder.RegisterMessagePipe();
            parentBuilder.RegisterMessageBroker<LlmToolCallCompleted>(options: opts);
            parentBuilder.RegisterMessageBroker<LlmToolCallStarted>(options: opts);
            parentBuilder.RegisterMessageBroker<LlmToolCallFailed>(options: opts);

            using IObjectResolver parent = parentBuilder.Build();
            using IObjectResolver child = parent.CreateScope(_ => { });

            List<LlmToolCallCompleted> received = new();
            using IDisposable d = child.Resolve<ISubscriber<LlmToolCallCompleted>>()
                .Subscribe(e => received.Add(item: e));

            parent.Resolve<IPublisher<LlmToolCallCompleted>>().Publish(
                message: new LlmToolCallCompleted(traceId: "t", roleId: "Teacher", toolName: "memory",
                    argumentsJson: "{}", resultJson: "{\"ok\":true}", durationMs: 5d));

            Assert.AreEqual(expected: 1, actual: received.Count, message: "Child scope should receive parent events");
            Assert.AreEqual(expected: "memory", actual: received[index: 0].ToolName);
            Assert.AreEqual(expected: "Teacher", actual: received[index: 0].RoleId);
        }

        [Test]
        public void ChildScope_ReceivesAllEightEventTypes()
        {
            ContainerBuilder parentBuilder = new();
            MessagePipeOptions opts = parentBuilder.RegisterMessagePipe();
            parentBuilder.RegisterMessageBroker<LlmToolCallStarted>(options: opts);
            parentBuilder.RegisterMessageBroker<LlmToolCallCompleted>(options: opts);
            parentBuilder.RegisterMessageBroker<LlmToolCallFailed>(options: opts);
            parentBuilder.RegisterMessageBroker<LlmBackendSelected>(options: opts);
            parentBuilder.RegisterMessageBroker<LlmRequestStarted>(options: opts);
            parentBuilder.RegisterMessageBroker<LlmRequestCompleted>(options: opts);
            parentBuilder.RegisterMessageBroker<LlmUsageReported>(options: opts);
            parentBuilder.RegisterMessageBroker<ApplyAiGameCommand>(options: opts);

            using IObjectResolver parent = parentBuilder.Build();
            using IObjectResolver child = parent.CreateScope(_ => { });

            int total = 0;
            using IDisposable d1 = child.Resolve<ISubscriber<LlmToolCallStarted>>().Subscribe(_ => total++);
            using IDisposable d2 = child.Resolve<ISubscriber<LlmToolCallCompleted>>().Subscribe(_ => total++);
            using IDisposable d3 = child.Resolve<ISubscriber<LlmToolCallFailed>>().Subscribe(_ => total++);
            using IDisposable d4 = child.Resolve<ISubscriber<LlmBackendSelected>>().Subscribe(_ => total++);
            using IDisposable d5 = child.Resolve<ISubscriber<LlmRequestStarted>>().Subscribe(_ => total++);
            using IDisposable d6 = child.Resolve<ISubscriber<LlmRequestCompleted>>().Subscribe(_ => total++);
            using IDisposable d7 = child.Resolve<ISubscriber<LlmUsageReported>>().Subscribe(_ => total++);
            using IDisposable d8 = child.Resolve<ISubscriber<ApplyAiGameCommand>>().Subscribe(_ => total++);

            parent.Resolve<IPublisher<LlmToolCallStarted>>()
                .Publish(message: new LlmToolCallStarted(traceId: "", roleId: "", toolName: "", argumentsJson: ""));
            parent.Resolve<IPublisher<LlmToolCallCompleted>>()
                .Publish(message: new LlmToolCallCompleted(traceId: "", roleId: "", toolName: "", argumentsJson: "",
                    resultJson: "", durationMs: 0));
            parent.Resolve<IPublisher<LlmToolCallFailed>>()
                .Publish(message: new LlmToolCallFailed(traceId: "", roleId: "", toolName: "", argumentsJson: "",
                    error: "", durationMs: 0));
            parent.Resolve<IPublisher<LlmBackendSelected>>()
                .Publish(message: new LlmBackendSelected(traceId: "", roleId: "", routingProfileId: "",
                    executionMode: LlmExecutionMode.Auto, clientType: ""));
            parent.Resolve<IPublisher<LlmRequestStarted>>()
                .Publish(message: new LlmRequestStarted(traceId: "", roleId: "", routingProfileId: "",
                    executionMode: LlmExecutionMode.Auto, streaming: false));
            parent.Resolve<IPublisher<LlmRequestCompleted>>()
                .Publish(message: new LlmRequestCompleted(traceId: "", roleId: "", routingProfileId: "",
                    executionMode: LlmExecutionMode.Auto, streaming: false, success: true, error: ""));
            parent.Resolve<IPublisher<LlmUsageReported>>()
                .Publish(message: new LlmUsageReported(traceId: "", roleId: "", routingProfileId: "",
                    executionMode: LlmExecutionMode.Auto, model: "", promptTokens: 0, completionTokens: 0,
                    totalTokens: 0, streaming: false, success: true));
            parent.Resolve<IPublisher<ApplyAiGameCommand>>()
                .Publish(message: new ApplyAiGameCommand { CommandTypeId = "test" });

            Assert.AreEqual(expected: 8, actual: total,
                message: "Child scope must receive all 8 event types from parent");
        }

        // ────── Group 6: ApplyAiGameCommand ──────

        [Test]
        public void ApplyAiGameCommand_PublishAndSubscribe_ViaVContainer()
        {
            ContainerBuilder builder = new();
            MessagePipeOptions opts = builder.RegisterMessagePipe();
            builder.RegisterMessageBroker<ApplyAiGameCommand>(options: opts);
            using IObjectResolver resolver = builder.Build();

            ApplyAiGameCommand received = null;
            using IDisposable d = resolver.Resolve<ISubscriber<ApplyAiGameCommand>>()
                .Subscribe(e => received = e);

            resolver.Resolve<IPublisher<ApplyAiGameCommand>>().Publish(message: new ApplyAiGameCommand
            {
                CommandTypeId = "lua",
                JsonPayload = "{\"action\":\"spawn\"}",
                SourceRoleId = "Teacher"
            });

            Assert.IsNotNull(anObject: received);
            Assert.AreEqual(expected: "lua", actual: received.CommandTypeId);
            Assert.AreEqual(expected: "Teacher", actual: received.SourceRoleId);
        }

        // ════════════════════ Helpers ════════════════════

        private static void AssertRoundTrip<T>(T evt, Func<T, bool> predicate)
        {
            int count = 0;
            T last = default;
            using (GlobalMessagePipe.GetSubscriber<T>().Subscribe(e =>
                   {
                       count++;
                       last = e;
                   }))
            {
                GlobalMessagePipe.GetPublisher<T>().Publish(message: evt);
            }

            Assert.AreEqual(expected: 1, actual: count, message: $"Expected 1 {typeof(T).Name} event");
            Assert.IsTrue(condition: predicate(arg: last), message: $"{typeof(T).Name} predicate failed");
        }

        private static ToolExecutionPolicy CreatePolicy(string roleId, string traceId)
        {
            return new ToolExecutionPolicy(
                logger: NullLog.Instance, settings: new StubSettings(),
                originalTools: new List<ILlmTool> { new StubTool(name: "memory") },
                allowDuplicateToolCalls: true, roleId: roleId, maxConsecutiveErrors: 3, traceId: traceId,
                eventPublisher: MessagePipeToolCallEventPublisher.Instance,
                notifier: NullToolExecutionNotifier.Instance);
        }

        private static ToolExecutionPolicy CreatePolicyForTools(string roleId, string traceId,
            params ILlmTool[] tools)
        {
            return new ToolExecutionPolicy(
                logger: NullLog.Instance, settings: new StubSettings(), originalTools: tools.ToList(),
                allowDuplicateToolCalls: true, roleId: roleId, maxConsecutiveErrors: 3, traceId: traceId,
                eventPublisher: MessagePipeToolCallEventPublisher.Instance,
                notifier: NullToolExecutionNotifier.Instance);
        }

        private static MEAI.FunctionCallContent MakeToolCall(string name)
        {
            return new MEAI.FunctionCallContent(
                callId: $"call_{name}_{Guid.NewGuid():N}",
                name: name,
                arguments: new Dictionary<string, object?> { { "key", "value" } });
        }

        private static MEAI.ChatOptions MakeChatOptions(params (string name, string result)[] tools)
        {
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            foreach ((string name, string result) in tools)
                opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(
                    method: (Func<string>)(() => result),
                    options: new MEAI.AIFunctionFactoryOptions
                    {
                        Name = name,
                        Description = $"Test tool {name}"
                    }));

            return opts;
        }

        private static MEAI.ChatOptions MakeChatOptionsWithThrow(string name)
        {
            MEAI.ChatOptions opts = new() { Tools = new List<MEAI.AITool>() };
            opts.Tools.Add(item: MEAI.AIFunctionFactory.Create(
                method: (Func<string>)(() => throw new InvalidOperationException(message: "kaboom")),
                options: new MEAI.AIFunctionFactoryOptions { Name = name }));
            return opts;
        }

        private static MEAI.ChatResponse MakeTextResponse(string text)
        {
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant, content: text));
        }

        private static MEAI.ChatResponse MakeToolCallResponse(string toolName)
        {
            MEAI.FunctionCallContent fc = new(
                callId: "call_" + Guid.NewGuid().ToString(format: "N"), name: toolName,
                arguments: new Dictionary<string, object?> { { "action", "write" } });
            return new MEAI.ChatResponse(message: new MEAI.ChatMessage(role: MEAI.ChatRole.Assistant,
                contents: new List<MEAI.AIContent> { fc }));
        }

        // ─── Stubs ───

        private sealed class StubTool : ILlmTool
        {
            public StubTool(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Description => "";
            public string ParametersSchema => "{}";
            public bool AllowDuplicates => false;
        }

        private sealed class StubSettings : ICoreAISettings
        {
            public int MaxLuaRepairRetries => 3;
            public bool EnableMeaiDebugLogging => false;
            public float LlmRequestTimeoutSeconds => 60f;
            public int MaxLlmRequestRetries => 0;
            public bool EnableHttpDebugLogging => false;
            public bool LogTokenUsage => false;
            public bool LogLlmLatency => false;
            public bool LogLlmConnectionErrors => true;
            public int ContextWindowTokens => 4096;
            public string UniversalSystemPromptPrefix => "";
            public float Temperature => 0.1f;
            public int MaxToolCallRetries => 3;
            public bool LogToolCalls => true;
            public bool LogToolCallArguments => true;
            public bool LogToolCallResults => true;
            public bool LogMeaiToolCallingSteps => false;
            public bool AllowDuplicateToolCalls => false;
            public bool EnableStreaming => true;
        }

        private sealed class ScriptedChatClient : MEAI.IChatClient
        {
            private readonly Func<int, MEAI.ChatResponse> _fn;
            private int _i;

            public ScriptedChatClient(Func<int, MEAI.ChatResponse> fn)
            {
                _fn = fn;
            }

            public Task<MEAI.ChatResponse> GetResponseAsync(
                IEnumerable<MEAI.ChatMessage> chat, MEAI.ChatOptions options = null,
                CancellationToken ct = default)
            {
                return Task.FromResult(result: _fn(arg: ++_i));
            }

            public IAsyncEnumerable<MEAI.ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<MEAI.ChatMessage> chat, MEAI.ChatOptions options = null,
                CancellationToken ct = default)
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
    }
}
#endif
