using System;
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.AgentMemory;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Messaging;
using CoreAI.Messaging;
using CoreAI.Session;
using MessagePipe;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using static CoreAI.Messaging.AiGameCommandTypeIds;

namespace CoreAI.Tests.PlayMode
{
    /// <summary>
    /// Play Mode: ,  <see cref="AiGameCommandRouter"/> 
    /// <see cref="AiGameCommandRouter.CommandReceived"/>    Unity,   MessagePipe
    ///      (  <c>ConfigureAwait(false)</c>  <see cref="QueuedAiOrchestrator"/>).
    /// </summary>
    public sealed class AiGameCommandRouterMainThreadPlayModeTests
    {
        private sealed class NoOpGameLogger : IGameLogger
        {
            public void LogDebug(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogInfo(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogWarning(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }

            public void LogError(GameLogFeature feature, string message, UnityEngine.Object context = null)
            {
            }
        }

        /// <summary>
        ///  pub/sub: <see cref="Publish"/>      ,   
        /// ( <see cref="MessageBrokerCore{TMessage}.Publish"/>),  DI MessagePipe.
        /// </summary>
        private sealed class CurrentThreadPublishBus : IPublisher<ApplyAiGameCommand>, ISubscriber<ApplyAiGameCommand>
        {
            private IMessageHandler<ApplyAiGameCommand> _handler;

            public void Publish(ApplyAiGameCommand message)
            {
                _handler?.Handle(message: message);
            }

            public IDisposable Subscribe(IMessageHandler<ApplyAiGameCommand> handler,
                params MessageHandlerFilter<ApplyAiGameCommand>[] filters)
            {
                _handler = handler;
                return new Unsubscribe(() => _handler = null);
            }

            private sealed class Unsubscribe : IDisposable
            {
                private Action _onDispose;

                public Unsubscribe(Action onDispose)
                {
                    _onDispose = onDispose;
                }

                public void Dispose()
                {
                    Interlocked.Exchange(location1: ref _onDispose, value: null)?.Invoke();
                }
            }
        }

        /// <summary>      (  async    main thread).</summary>
        private sealed class ThreadPoolDeliverySubscriber : ISubscriber<ApplyAiGameCommand>
        {
            private IMessageHandler<ApplyAiGameCommand> _handler;

            public IDisposable Subscribe(IMessageHandler<ApplyAiGameCommand> handler,
                params MessageHandlerFilter<ApplyAiGameCommand>[] filters)
            {
                _handler = handler;
                return new Unsubscribe(() => _handler = null);
            }

            public void DeliverFromThreadPool(ApplyAiGameCommand cmd)
            {
                IMessageHandler<ApplyAiGameCommand> h = _handler ??
                                                        throw new InvalidOperationException(
                                                            message: "Subscribe before DeliverFromThreadPool.");
                _ = Task.Run(() => h.Handle(message: cmd));
            }

            private sealed class Unsubscribe : IDisposable
            {
                private Action _onDispose;

                public Unsubscribe(Action onDispose)
                {
                    _onDispose = onDispose;
                }

                public void Dispose()
                {
                    Interlocked.Exchange(location1: ref _onDispose, value: null)?.Invoke();
                }
            }
        }

        private static ApplyAiGameCommand SampleEnvelope()
        {
            return new ApplyAiGameCommand
            {
                CommandTypeId = Envelope,
                JsonPayload = "{}",
                SourceRoleId = ExampleAgentRoleIds.Creator,
                SourceTaskHint = "main_thread_test",
                TraceId = "main-thread-test"
            };
        }

        private sealed class NullWorldExecutor : Infrastructure.World.ICoreAiWorldCommandExecutor
        {
            public string[] LastListedAnimations { get; } = Array.Empty<string>();

            public System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>>
                LastListedObjects { get; } = new();

            public bool TryExecute(ApplyAiGameCommand cmd)
            {
                return false;
            }
        }

        [Test]
        public void ResetStatics_ClearsSubscribersAndActiveRouterCount()
        {
            CurrentThreadPublishBus bus = new();
            _ = new AiGameCommandRouter(subscriber: bus, logger: new NoOpGameLogger(),
                worldExecutor: new NullWorldExecutor());
            AiGameCommandRouter.CommandReceived += _ => { };

            AiGameCommandRouter.ResetStatics();

            System.Reflection.FieldInfo countField = typeof(AiGameCommandRouter).GetField(
                name: "_activeRouterCount",
                bindingAttr: System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            System.Reflection.FieldInfo eventField = typeof(AiGameCommandRouter).GetField(
                name: "CommandReceived",
                bindingAttr: System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(anObject: countField);
            Assert.NotNull(anObject: eventField);
            Assert.AreEqual(expected: 0, actual: countField.GetValue(obj: null));
            Assert.IsNull(anObject: eventField.GetValue(obj: null));
        }

        [Test]
        public void Dispose_AfterResetStatics_DoesNotUnderflowAndNextLastRouterClearsSubscribers()
        {
            AiGameCommandRouter.ResetStatics();
            AiGameCommandRouter oldRouter = new(
                subscriber: new CurrentThreadPublishBus(), logger: new NoOpGameLogger(),
                worldExecutor: new NullWorldExecutor());
            AiGameCommandRouter.ResetStatics();

            oldRouter.Dispose();

            System.Reflection.FieldInfo countField = typeof(AiGameCommandRouter).GetField(
                name: "_activeRouterCount",
                bindingAttr: System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            System.Reflection.FieldInfo eventField = typeof(AiGameCommandRouter).GetField(
                name: "CommandReceived",
                bindingAttr: System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(anObject: countField);
            Assert.NotNull(anObject: eventField);
            Assert.AreEqual(expected: 0, actual: countField.GetValue(obj: null),
                message: "Disposing a router from before the static reset must not underflow the count.");

            AiGameCommandRouter nextRouter = new(
                subscriber: new CurrentThreadPublishBus(), logger: new NoOpGameLogger(),
                worldExecutor: new NullWorldExecutor());
            AiGameCommandRouter.CommandReceived += _ => { };
            nextRouter.Dispose();

            Assert.AreEqual(expected: 0, actual: countField.GetValue(obj: null));
            Assert.IsNull(anObject: eventField.GetValue(obj: null),
                message: "The next real last router must still clear static subscribers.");
        }

        [UnityTest]
        public IEnumerator Router_CommandReceived_OnMainThread_WhenSubscribeInvokedFromThreadPool()
        {
            yield return null;

            int mainThreadId = Thread.CurrentThread.ManagedThreadId;

            ThreadPoolDeliverySubscriber subscriber = new();
            AiGameCommandRouter router = new(subscriber: subscriber, logger: new NoOpGameLogger(),
                worldExecutor: new NullWorldExecutor());

            bool received = false;
            int receivedThreadId = -1;

            void OnCommandReceived(ApplyAiGameCommand _)
            {
                receivedThreadId = Thread.CurrentThread.ManagedThreadId;
                received = true;
            }

            AiGameCommandRouter.CommandReceived += OnCommandReceived;
            try
            {
                router.Start();
                subscriber.DeliverFromThreadPool(cmd: SampleEnvelope());

                float deadline = Time.realtimeSinceStartup + 8f;
                while (!received && Time.realtimeSinceStartup < deadline) yield return null;

                Assert.IsTrue(condition: received, message: "CommandReceived     .");
                Assert.AreEqual(
                    expected: mainThreadId,
                    actual: receivedThreadId,
                    message: "CommandReceived      Unity  SwitchToMainThread.");
            }
            finally
            {
                AiGameCommandRouter.CommandReceived -= OnCommandReceived;
                router.Dispose();
            }
        }

        /// <summary>
        /// Regression coverage for the stale-subscriber audit finding: <see cref="AiGameCommandRouter.CommandReceived"/>
        /// is process-global (static), so a scene-scoped subscriber that misses its own unsubscribe used to
        /// survive a scene reload and receive commands routed by the next scene's router (duplicate world
        /// mutations against destroyed objects). Disposing the router (scope teardown) must clear the event.
        /// </summary>
        [UnityTest]
        public IEnumerator Router_Dispose_ClearsStaleStaticSubscribers_FromPreviousScope()
        {
            yield return null;

            CurrentThreadPublishBus oldBus = new();
            AiGameCommandRouter oldRouter = new(subscriber: oldBus, logger: new NoOpGameLogger(),
                worldExecutor: new NullWorldExecutor());
            CurrentThreadPublishBus newBus = new();
            AiGameCommandRouter newRouter = null;

            int staleCalls = 0;
            bool freshReceived = false;

            void OnStaleCommand(ApplyAiGameCommand _)
            {
                staleCalls++;
            }

            void OnFreshCommand(ApplyAiGameCommand _)
            {
                freshReceived = true;
            }

            try
            {
                oldRouter.Start();
                AiGameCommandRouter.CommandReceived += OnStaleCommand;

                // Scene reload: the old scope tears down while its subscriber never unsubscribed.
                oldRouter.Dispose();

                newRouter = new AiGameCommandRouter(subscriber: newBus, logger: new NoOpGameLogger(),
                    worldExecutor: new NullWorldExecutor());
                newRouter.Start();
                AiGameCommandRouter.CommandReceived += OnFreshCommand;

                newBus.Publish(message: SampleEnvelope());

                float deadline = Time.realtimeSinceStartup + 8f;
                while (!freshReceived && Time.realtimeSinceStartup < deadline) yield return null;

                Assert.IsTrue(condition: freshReceived,
                    message: "A subscriber attached after the new router started must receive the command.");
                Assert.AreEqual(expected: 0, actual: staleCalls,
                    message:
                    "A subscriber left over from a disposed router's scope must not receive commands routed by the next scope.");
            }
            finally
            {
                AiGameCommandRouter.CommandReceived -= OnStaleCommand;
                AiGameCommandRouter.CommandReceived -= OnFreshCommand;
                oldRouter.Dispose();
                newRouter?.Dispose();
            }
        }

        /// <summary>
        /// Verifies that disposing one router does not clear subscribers while another scope's router remains alive.
        /// </summary>
        [UnityTest]
        public IEnumerator Router_Dispose_OldScope_PreservesSubscriberFromCoexistingScope()
        {
            yield return null;

            CurrentThreadPublishBus oldBus = new();
            AiGameCommandRouter oldRouter = new(subscriber: oldBus, logger: new NoOpGameLogger(),
                worldExecutor: new NullWorldExecutor());
            CurrentThreadPublishBus newBus = new();
            AiGameCommandRouter newRouter = new(subscriber: newBus, logger: new NoOpGameLogger(),
                worldExecutor: new NullWorldExecutor());
            bool newScopeReceived = false;

            void OnNewScopeCommand(ApplyAiGameCommand _)
            {
                newScopeReceived = true;
            }

            try
            {
                oldRouter.Start();
                newRouter.Start();
                AiGameCommandRouter.CommandReceived += OnNewScopeCommand;

                oldRouter.Dispose();
                newBus.Publish(message: SampleEnvelope());

                float deadline = Time.realtimeSinceStartup + 8f;
                while (!newScopeReceived && Time.realtimeSinceStartup < deadline) yield return null;

                Assert.IsTrue(condition: newScopeReceived,
                    message: "Disposing the old router must not remove a subscriber owned by a coexisting live scope.");
            }
            finally
            {
                AiGameCommandRouter.CommandReceived -= OnNewScopeCommand;
                oldRouter.Dispose();
                newRouter.Dispose();
            }
        }

        [UnityTest]
        public IEnumerator Pipeline_QueuedOrchestrator_Publish_CommandReceived_OnMainThread()
        {
            yield return null;

            int mainThreadId = Thread.CurrentThread.ManagedThreadId;

            CurrentThreadPublishBus bus = new();
            MessagePipeAiCommandSink mpSink = new(publisher: bus);
            SoloAuthorityHost host = new();
            SessionTelemetryCollector telemetry = new();
            AiPromptComposer composer = new(
                systemPrompts: new BuiltInDefaultAgentSystemPromptProvider(),
                userTemplates: new NoAgentUserPromptTemplateProvider(),
                luaScriptVersions: new NullLuaScriptVersionStore());
            AgentMemoryPolicy memPolicy = new();
            string creator = ExampleAgentRoleIds.Creator;
            AgentConfig toolMemCfg = new AgentBuilder(roleId: creator)
                .WithMode(mode: AgentMode.ToolsAndChat)
                .WithMemory(defaultAction: MemoryToolAction.Append)
                .Build();
            toolMemCfg.ApplyToPolicy(policy: memPolicy);
            AiOrchestrator inner = new(
                authority: host,
                llm: new StubLlmClient(),
                commandSink: mpSink,
                telemetry: telemetry,
                promptComposer: composer,
                memoryStore: new NullAgentMemoryStore(),
                memoryPolicy: memPolicy,
                structuredPolicy: new NoOpRoleStructuredResponsePolicy(),
                metrics: new NullAiOrchestrationMetrics(),
                settings: ScriptableObject.CreateInstance<Infrastructure.Llm.CoreAISettingsAsset>(),
                actorIdentityProvider: new LocalActorIdentityProvider(actorId: "command-router-test"));
            QueuedAiOrchestrator queued = new(inner: inner,
                options: new AiOrchestrationQueueOptions { MaxConcurrent = 2 });

            AiGameCommandRouter router = new(subscriber: bus, logger: new NoOpGameLogger(),
                worldExecutor: new NullWorldExecutor());

            bool received = false;
            int receivedThreadId = -1;

            void OnCommandReceived(ApplyAiGameCommand _)
            {
                receivedThreadId = Thread.CurrentThread.ManagedThreadId;
                received = true;
            }

            AiGameCommandRouter.CommandReceived += OnCommandReceived;
            try
            {
                router.Start();

                Task run = queued.RunTaskAsync(task: new AiTaskRequest
                {
                    RoleId = ExampleAgentRoleIds.Creator,
                    Hint = "pipeline_main_thread_test"
                });

                float deadline = Time.realtimeSinceStartup + 15f;
                while (!run.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;

                Assert.IsTrue(condition: run.IsCompleted, message: "      .");
                Assert.IsFalse(condition: run.IsFaulted, message: run.Exception?.ToString());

                deadline = Time.realtimeSinceStartup + 8f;
                while (!received && Time.realtimeSinceStartup < deadline) yield return null;

                Assert.IsTrue(condition: received, message: "CommandReceived       .");
                Assert.AreEqual(
                    expected: mainThreadId,
                    actual: receivedThreadId,
                    message: " QueuedAiOrchestrator  CommandReceived     .");
            }
            finally
            {
                AiGameCommandRouter.CommandReceived -= OnCommandReceived;
                router.Dispose();
            }
        }
    }
}
