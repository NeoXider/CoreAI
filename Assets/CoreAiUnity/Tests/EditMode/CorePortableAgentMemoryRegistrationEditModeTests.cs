using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using NUnit.Framework;
using UnityEngine;
using VContainer;
using Assert = NUnit.Framework.Assert;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Guards against two <see cref="IAgentMemoryStore"/> singleton registrations:
    /// <see cref="CorePortableInstaller.RegisterCorePortable"/> defaults to <see cref="NullAgentMemoryStore"/>,
    /// while <see cref="CoreAILifetimeScope"/> registers <see cref="FileAgentMemoryStore"/> (or null store on WebGL).
    /// </summary>
    public sealed class CorePortableAgentMemoryRegistrationEditModeTests
    {
#if !UNITY_WEBGL
        /// <summary>
        /// Mirrors successful <see cref="CoreAILifetimeScope.Configure"/>: summary + portable with suppressed
        /// default agent memory, then host file store - container must build and resolve a single implementation.
        /// </summary>
        [Test]
        public void RegisterCorePortable_SuppressAgentMemory_ThenFileStore_BuildsAndResolvesFileStore()
        {
            ContainerBuilder builder = CreateMinimalBuilderForPortableStack(out CoreAISettingsAsset settings);
            try
            {
                builder.Register<IConversationSummaryStore>(_ =>
                        new FileConversationSummaryStore(
                            CoreAiStorageRoot.Combine(CoreAiPersistentPaths.ConversationSummaries),
                            null),
                    Lifetime.Singleton);

                builder.RegisterCorePortable(
                    true,
                    true);

                builder.Register(_ => new FileAgentMemoryStore(), Lifetime.Singleton)
                    .As<IAgentMemoryStore>()
                    .As<IConversationTranscriptStore>();

                using IObjectResolver container = builder.Build();
                IAgentMemoryStore mem = container.Resolve<IAgentMemoryStore>();
                Assert.IsInstanceOf<FileAgentMemoryStore>(mem);

                // Must not stack portable Null + host File under one contract (desktop: VContainer keeps both in collection).
                IReadOnlyList<IAgentMemoryStore> all = container.Resolve<IReadOnlyList<IAgentMemoryStore>>();
                Assert.AreEqual(1, all.Count,
                    "suppressDefaultAgentMemoryStore must leave a single IAgentMemoryStore binding.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        /// <summary>
        /// Without <c>suppressDefaultAgentMemoryStore</c>, portable registers <see cref="NullAgentMemoryStore"/> and
        /// the host adds <see cref="FileAgentMemoryStore"/> - different implementation types, so
        /// <see cref="ContainerBuilder.Build"/> does not throw; VContainer exposes both via
        /// <see cref="IReadOnlyList{IAgentMemoryStore}"/>. That broken state is what <see cref="CoreAILifetimeScope"/>
        /// avoids (two bindings for one role store). Duplicate <b>same</b> type (e.g. two Null on WebGL) throws
        /// <see cref="VContainerException"/> during build.
        /// </summary>
        [Test]
        public void RegisterCorePortable_DoesNotSuppressAgentMemory_WithHostFileStore_BindsTwoMemoryStores()
        {
            ContainerBuilder builder = CreateMinimalBuilderForPortableStack(out CoreAISettingsAsset settings);
            try
            {
                builder.Register<IConversationSummaryStore>(_ =>
                        new FileConversationSummaryStore(
                            CoreAiStorageRoot.Combine(CoreAiPersistentPaths.ConversationSummaries),
                            null),
                    Lifetime.Singleton);

                builder.RegisterCorePortable(
                    true,
                    false);

                builder.Register(_ => new FileAgentMemoryStore(), Lifetime.Singleton)
                    .As<IAgentMemoryStore>()
                    .As<IConversationTranscriptStore>();

                using IObjectResolver container = builder.Build();
                IReadOnlyList<IAgentMemoryStore> all = container.Resolve<IReadOnlyList<IAgentMemoryStore>>();
                Assert.AreEqual(2, all.Count);
                Assert.IsTrue(all.Any(s => s is NullAgentMemoryStore));
                Assert.IsTrue(all.Any(s => s is FileAgentMemoryStore));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }
#endif

        [Test]
        public void RegisterCorePortable_HostMemoryScopeProviderWinsDefault()
        {
            ContainerBuilder builder = CreateMinimalBuilderForPortableStack(settings: out CoreAISettingsAsset settings);
            FixedScopeProvider hostProvider = new(userId: "student-from-host");
            try
            {
                CoreAILifetimeScope.RegisterAgentMemoryScopeProvider(builder: builder, provider: hostProvider);
                builder.RegisterCorePortable(
                    suppressDefaultConversationSummaryStore: false,
                    suppressDefaultAgentMemoryStore: false);

                using IObjectResolver container = builder.Build();
                IAgentMemoryScopeProvider resolved = container.Resolve<IAgentMemoryScopeProvider>();
                IReadOnlyList<IAgentMemoryScopeProvider> all =
                    container.Resolve<IReadOnlyList<IAgentMemoryScopeProvider>>();

                Assert.AreSame(expected: hostProvider, actual: resolved);
                Assert.AreEqual(expected: 1, actual: all.Count,
                    message: "The portable empty default must not stack with or replace a host provider.");
                Assert.AreEqual(expected: "student-from-host", actual: resolved.GetScope(roleId: "Teacher").UserId);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        [Test]
        public void RegisterConversationSummary_HostProviderScopesProductionStore()
        {
            ContainerBuilder builder = CreateMinimalBuilderForPortableStack(settings: out CoreAISettingsAsset settings);
            MutableScopeProvider provider = new();
            string roleId = "summary-scope-" + Guid.NewGuid().ToString(format: "N");
            try
            {
                CoreAILifetimeScope.RegisterAgentMemoryScopeProvider(builder: builder, provider: provider);
                CoreAILifetimeScope.RegisterConversationSummaryForCoreAiLifetimeScope(builder: builder);
                CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder);

                using IObjectResolver container = builder.Build();
                IConversationSummaryStore summaries = container.Resolve<IConversationSummaryStore>();
                Assert.IsInstanceOf<ScopedConversationSummaryStoreDecorator>(actual: summaries);
                Assert.AreEqual(expected: 1,
                    actual: container.Resolve<IReadOnlyList<IConversationSummaryStore>>().Count);

                provider.UserId = "student-a";
                summaries.SaveSummary(roleId: roleId, summary: "summary-a");
                provider.UserId = "student-b";
                Assert.AreEqual(expected: "", actual: summaries.LoadSummary(roleId: roleId));
                summaries.SaveSummary(roleId: roleId, summary: "summary-b");
                provider.UserId = "student-a";
                Assert.AreEqual(expected: "summary-a", actual: summaries.LoadSummary(roleId: roleId));
                provider.UserId = "student-b";
                Assert.AreEqual(expected: "summary-b", actual: summaries.LoadSummary(roleId: roleId));

                provider.UserId = "student-a";
                summaries.ClearSummary(roleId: roleId);
                provider.UserId = "student-b";
                summaries.ClearSummary(roleId: roleId);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: settings);
            }
        }

        private static ContainerBuilder CreateMinimalBuilderForPortableStack(out CoreAISettingsAsset settings)
        {
            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();

            settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureOffline();

            builder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: settings);
            builder.RegisterAgentPrompts(manifest: null);
            builder.RegisterLlmPipeline(settings: settings, routingManifest: null);
            builder.Register<DefaultSoloNetworkPeer>(lifetime: Lifetime.Singleton).As<IAiNetworkPeer>();
            builder.Register<IAuthorityHost>(c =>
                    new NetworkedAuthorityHost(peer: c.Resolve<IAiNetworkPeer>(),
                        policy: AiNetworkExecutionPolicy.AllPeers),
                lifetime: Lifetime.Singleton);
            return builder;
        }

        private sealed class FixedScopeProvider : IAgentMemoryScopeProvider
        {
            private readonly string _userId;

            public FixedScopeProvider(string userId)
            {
                _userId = userId;
            }

            public AgentMemoryScope GetScope(string roleId)
            {
                return new AgentMemoryScope(tenantId: "host-app", userId: _userId, sessionId: "", topicId: "");
            }
        }

        private sealed class MutableScopeProvider : IAgentMemoryScopeProvider
        {
            public string UserId { get; set; } = "";

            public AgentMemoryScope GetScope(string roleId)
            {
                return new AgentMemoryScope(tenantId: "host-app", userId: UserId, sessionId: "", topicId: "");
            }
        }
    }
}
