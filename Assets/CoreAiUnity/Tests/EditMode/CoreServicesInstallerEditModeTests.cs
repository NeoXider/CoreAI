using System;
using System.Collections;
using System.Reflection;
using System.Threading;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Features.Audit;
using CoreAI.Infrastructure.Logging;
using CoreAI.Infrastructure.Messaging;
using CoreAI.Logging;
using CoreAI.Messaging;
using NUnit.Framework;
using UnityEngine;
using VContainer;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Ensures <see cref="CoreServicesInstaller.RegisterCore"/> builds on all targets (incl. WebGL/IL2CPP):
    /// <see cref="IAiGameCommandSink"/> must resolve without VContainer constructor analysis on
    /// <see cref="MessagePipeAiCommandSink"/>.
    /// </summary>
    /// <remarks>
    /// No <c>[TearDown]</c>: <c>GlobalMessagePipe.SetProvider(null)</c> is invalid (MessagePipe always resolves
    /// <c>EventFactory</c> from the argument). The next <c>RegisterCore</c> build replaces the static provider;
    /// <see cref="CoreAI.Logging.Log.Instance"/> is refreshed in the same callback.
    /// </remarks>
    public sealed class CoreServicesInstallerEditModeTests
    {
        [Test]
        public void RegisterCore_Builds_AndResolves_IAiGameCommandSink_As_MessagePipeSink()
        {
            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();

            IObjectResolver container = builder.Build();
            try
            {
                IAiGameCommandSink sink = container.Resolve<IAiGameCommandSink>();
                ActorContext actor = container.Resolve<IActorIdentityProvider>()
                    .GetActorContext(roleId: ExampleAgentRoleIds.Creator);

                Assert.That(actual: sink, expression: Is.Not.Null);
                Assert.That(actual: sink, expression: Is.InstanceOf<MessagePipeAiCommandSink>());
                Assert.IsTrue(condition: actor.Grants.IsUnrestricted);
            }
            finally
            {
                if (container is IDisposable disposable) disposable.Dispose();
            }
        }

        [Test]
        public void RegisterCore_PassesFormattingSettingsToFinalUnitySink()
        {
            ILog savedLog = Log.Instance;
            string token = "coreai-di-prefix-probe-" + Guid.NewGuid().ToString(format: "N");
            string captured = null;
            GameLogSettingsOptions settings = new()
            {
                EnabledFeatures = GameLogFeature.All,
                MinimumLevel = GameLogLevel.Debug,
                IncludeCoreAiPrefix = false,
                IncludeFeaturePrefix = false
            };
            ContainerBuilder builder = new();
            builder.RegisterInstance<IGameLogSettings>(instance: settings);
            builder.RegisterCore();

            void Handler(string condition, string stackTrace, LogType type)
            {
                if (condition != null && condition.Contains(value: token)) captured = condition;
            }

            IObjectResolver container = builder.Build();
            Application.logMessageReceived += Handler;
            try
            {
                container.Resolve<IGameLogger>().LogInfo(feature: GameLogFeature.Core, message: token);

                Assert.AreEqual(expected: token, actual: captured);
            }
            finally
            {
                Application.logMessageReceived -= Handler;
                Log.Instance = savedLog;
                if (container is IDisposable disposable) disposable.Dispose();
            }
        }

        /// <summary>
        /// A WebGL/IL2CPP player did not see <c>[Inject]</c> on the audit writer's default constructor, so the
        /// container asked for a <c>string</c> and the failure stopped every later build callback (no in-world
        /// chat). The audit types are therefore registered through factories, which need no constructor metadata.
        /// </summary>
        [Test]
        public void RegisterCore_RegistersTheAuditTypesThroughFactories_NotConstructorAnalysis()
        {
            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();

            IObjectResolver container = builder.Build();
            try
            {
                foreach (Type type in new[]
                         {
                             typeof(AuditLogWriter), typeof(LlmAuditInterceptor), typeof(ToolCallAuditInterceptor)
                         })
                {
                    Assert.IsTrue(
                        condition: container.TryGetRegistration(type: type,
                            registration: out Registration registration), message: type.Name);
                    Assert.AreEqual(expected: "FuncInstanceProvider", actual: registration.Provider.GetType().Name,
                        message: type.Name + " must be built by a factory");
                }
            }
            finally
            {
                ((IDisposable)container).Dispose();
            }
        }

        [Test]
        public void RegisterCore_InitializesAuditInterceptor_AndDisposesWriterWithScope()
        {
            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();

            IObjectResolver container = builder.Build();
            LlmAuditInterceptor interceptor = container.Resolve<LlmAuditInterceptor>();
            AuditLogWriter writer = container.Resolve<AuditLogWriter>();
            FieldInfo subscriptionsField = typeof(LlmAuditInterceptor).GetField(
                name: "_subscriptions", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo cancellationField = typeof(AuditLogWriter).GetField(
                name: "_cts", bindingAttr: BindingFlags.Instance | BindingFlags.NonPublic);

            CancellationTokenSource cancellation = (CancellationTokenSource)cancellationField.GetValue(obj: writer);
            CancellationToken token = cancellation.Token;
            try
            {
                Assert.AreEqual(expected: 3,
                    actual: ((ICollection)subscriptionsField.GetValue(obj: interceptor)).Count);
                Assert.IsTrue(condition: writer.DiagnosticPumpForTesting.IsAttached);

                ((IDisposable)container).Dispose();

                Assert.AreEqual(expected: 0,
                    actual: ((ICollection)subscriptionsField.GetValue(obj: interceptor)).Count);
                Assert.IsTrue(condition: token.IsCancellationRequested);
                Assert.Throws<ObjectDisposedException>(() => { _ = cancellation.Token; });
                Assert.IsFalse(condition: writer.DiagnosticPumpForTesting.IsAttached);
                Assert.IsFalse(condition: writer.DiagnosticPumpForTesting.MoveNext(),
                    message: "The detached loop item must not retain its writer until a later player-loop tick.");
            }
            finally
            {
                ((IDisposable)container).Dispose();
            }
        }
    }
}
