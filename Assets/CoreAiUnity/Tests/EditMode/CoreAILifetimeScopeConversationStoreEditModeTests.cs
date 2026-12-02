using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Infrastructure;
using CoreAI.Infrastructure.AiMemory;
using CoreAI.Infrastructure.Llm;
using CoreAI.Infrastructure.Logging;
using CoreAI.Logging;
using NUnit.Framework;
using UnityEngine;
using VContainer;
using VContainer.Unity;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers <see cref="CoreAILifetimeScope"/> store registration: persistent and session-only
    /// conversation backings, always exposed through the same scoped facades, on every player the same way.
    /// </summary>
    public sealed class CoreAILifetimeScopeConversationStoreEditModeTests
    {
        /// <summary>
        /// Persistent summaries must survive container replacement on every platform. A platform constant
        /// cannot prove this behavior: a memory-only WebGL backing loses the compacted prefix on reload.
        /// </summary>
        [Test]
        public async Task PersistentMode_ConversationSummary_IsFileBacked_AndSurvivesANewContainer()
        {
            string roleId = "persistent-summary-" + Guid.NewGuid().ToString(format: "N");
            const string summaryText = "lesson so far: variables, print, first loop";
            CoreAISettingsAsset firstSettings = null;
            CoreAISettingsAsset secondSettings = null;
            IObjectResolver first = null;
            IObjectResolver second = null;
            try
            {
                first = BuildPersistentContainer(settings: out firstSettings);
                Assert.IsInstanceOf<FileConversationSummaryStore>(actual: first.Resolve<FileConversationSummaryStore>(),
                    message: "Persistent mode must back the summary with a file on every player, WebGL included.");
                Assert.IsInstanceOf<ScopedConversationSummaryStoreDecorator>(
                    actual: first.Resolve<IConversationSummaryStore>());
                IAsyncConversationSummaryStore firstStore =
                    (IAsyncConversationSummaryStore)first.Resolve<IConversationSummaryStore>();
                await firstStore.SaveSummaryAsync(roleId: roleId, summary: summaryText);
                DisposeContainer(container: first);
                first = null;

                second = BuildPersistentContainer(settings: out secondSettings);
                IAsyncConversationSummaryStore secondStore =
                    (IAsyncConversationSummaryStore)second.Resolve<IConversationSummaryStore>();
                Assert.AreEqual(expected: summaryText, actual: await secondStore.LoadSummaryAsync(roleId: roleId),
                    message: "A summary written by one process must be readable by the next one: it IS the memory of " +
                             "everything older than the history window.");
                await secondStore.ClearSummaryAsync(roleId: roleId);
            }
            finally
            {
                DisposeContainer(container: first);
                DisposeContainer(container: second);
                if (firstSettings != null) UnityEngine.Object.DestroyImmediate(obj: firstSettings);

                if (secondSettings != null) UnityEngine.Object.DestroyImmediate(obj: secondSettings);
            }
        }

        [Test]
        public void RegisterAgentMemoryStore_PassesConfiguredCapsToTheBacking()
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<ILog>(instance: NullLog.Instance);
            builder.Register<DefaultAgentMemoryScopeProvider>(lifetime: Lifetime.Singleton)
                .As<IAgentMemoryScopeProvider>();
            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder, mode: AgentMemoryPersistenceMode.Persistent,
                maxChatHistoryMessages: 7, maxTranscriptEntries: 11);
            using IObjectResolver container = builder.Build();

            FileAgentMemoryStore backing = container.Resolve<FileAgentMemoryStore>();

            Assert.AreEqual(expected: 7, actual: backing.MaxChatHistoryMessages,
                message:
                "The host's configured caps must reach the backing store instead of fixed registration defaults.");
            Assert.AreEqual(expected: 11, actual: backing.MaxTranscriptEntries);
        }

        [Test]
        public void SetConversationHistoryCaps_BeforeBuild_RejectsInvalidValues_AndChangesAfterBuild()
        {
            GameObject root = new(name: "CoreAILifetimeScope-history-caps-test");
            root.SetActive(value: false);
            IObjectResolver container = null;
            try
            {
                CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
                Assert.AreEqual(expected: FileAgentMemoryStore.DefaultMaxChatHistoryMessages,
                    actual: scope.ConfiguredChatHistoryMessageCap);
                Assert.AreEqual(expected: FileAgentMemoryStore.DefaultMaxTranscriptEntries,
                    actual: scope.ConfiguredTranscriptEntryCap);

                scope.SetConversationHistoryCaps(maxChatHistoryMessages: 1200, maxTranscriptEntries: 4800);
                Assert.AreEqual(expected: 1200, actual: scope.ConfiguredChatHistoryMessageCap);
                Assert.AreEqual(expected: 4800, actual: scope.ConfiguredTranscriptEntryCap);
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    scope.SetConversationHistoryCaps(maxChatHistoryMessages: 0, maxTranscriptEntries: 10));
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    scope.SetConversationHistoryCaps(maxChatHistoryMessages: 10, maxTranscriptEntries: 0));

                container = new ContainerBuilder().Build();
                System.Reflection.PropertyInfo containerProperty = typeof(LifetimeScope).GetProperty(
                    name: nameof(LifetimeScope.Container));
                Assert.IsNotNull(anObject: containerProperty);
                containerProperty.SetValue(obj: scope, value: container);

                InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                    scope.SetConversationHistoryCaps(maxChatHistoryMessages: 10, maxTranscriptEntries: 10));
                StringAssert.Contains(expected: "before CoreAILifetimeScope builds", actual: error.Message);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: root);
                DisposeContainer(container: container);
            }
        }

        private static IObjectResolver BuildPersistentContainer(out CoreAISettingsAsset settings)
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

            CoreAILifetimeScope.RegisterConversationSummaryForCoreAiLifetimeScope(builder: builder);
            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder);
            return builder.Build();
        }

        private static void DisposeContainer(IObjectResolver container)
        {
            if (container is IDisposable disposable) disposable.Dispose();
        }

        [Test]
        public void ClearContextStores_ClearChatHistory_ClearsPortableChatAndSummary()
        {
            InMemoryAgentMemoryStore memory = new();
            InMemoryConversationSummaryStore summary = new();
            const string roleId = "Teacher";
            memory.AppendChatMessage(roleId: roleId, role: "user", content: "portable chat", persistToDisk: true);
            summary.SaveSummary(roleId: roleId, summary: "portable summary");

            CoreAi.ClearContextStores(memoryStore: memory, summaryStore: summary, roleId: roleId,
                clearChatHistory: true, clearLongTermMemory: false);

            Assert.IsEmpty(collection: memory.GetChatHistory(roleId: roleId));
            Assert.AreEqual(expected: "", actual: summary.LoadSummary(roleId: roleId));
        }

        [Test]
        public void RegisterAgentMemoryStore_ResolvesScopedMemory_AndKeepsFileTranscriptStore()
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<ILog>(instance: NullLog.Instance);
            builder.Register<DefaultAgentMemoryScopeProvider>(lifetime: Lifetime.Singleton)
                .As<IAgentMemoryScopeProvider>();
            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder);
            using IObjectResolver container = builder.Build();
            try
            {
                IAgentMemoryStore mem = container.Resolve<IAgentMemoryStore>();
                IConversationTranscriptStore transcript = container.Resolve<IConversationTranscriptStore>();
                FileAgentMemoryStore backing = container.Resolve<FileAgentMemoryStore>();
                Assert.IsInstanceOf<ScopedAgentMemoryStoreDecorator>(actual: mem);
                Assert.IsInstanceOf<ScopedConversationTranscriptStoreDecorator>(actual: transcript);
                Assert.IsFalse(condition: mem is IConversationTranscriptStore,
                    message: "A memory-only decorator must not falsely advertise the optional transcript capability.");
                Assert.AreNotSame(expected: backing, actual: transcript);
                Assert.IsInstanceOf<IAtomicAgentMemoryStore>(actual: mem);
                Assert.AreEqual(expected: 1,
                    actual: container.Resolve<IReadOnlyList<IAgentMemoryStore>>().Count);
                Assert.AreEqual(expected: 1,
                    actual: container.Resolve<IReadOnlyList<IConversationTranscriptStore>>().Count);
            }
            finally
            {
                if (container is IDisposable disposable) disposable.Dispose();
            }
        }

        [Test]
        public void RegisterAgentMemoryStore_SessionOnly_UsesInMemoryBacking_AndWritesNoFiles()
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<ILog>(instance: NullLog.Instance);
            builder.Register<DefaultAgentMemoryScopeProvider>(lifetime: Lifetime.Singleton)
                .As<IAgentMemoryScopeProvider>();
            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder,
                mode: AgentMemoryPersistenceMode.SessionOnly);
            using IObjectResolver container = builder.Build();

            string roleId = "session-only-" + Guid.NewGuid().ToString(format: "N");
            IAgentMemoryStore memory = container.Resolve<IAgentMemoryStore>();
            IConversationTranscriptStore transcript = container.Resolve<IConversationTranscriptStore>();
            InMemoryAgentMemoryStore backing = container.Resolve<InMemoryAgentMemoryStore>();

            Assert.IsInstanceOf<ScopedAgentMemoryStoreDecorator>(actual: memory);
            Assert.IsInstanceOf<ScopedConversationTranscriptStoreDecorator>(actual: transcript);
            Assert.IsInstanceOf<IAtomicAgentMemoryStore>(actual: memory);
            Assert.AreEqual(expected: 0,
                actual: container.Resolve<IReadOnlyList<FileAgentMemoryStore>>().Count,
                message: "SessionOnly must not register the file memory backing at all.");

            memory.Save(roleId: roleId, state: new AgentMemoryState { Memory = "session memory" });
            memory.AppendChatMessage(roleId: roleId, role: "user", content: "session chat", persistToDisk: true);
            transcript.AppendTranscriptEntry(roleId: roleId, entry: new ConversationEntry
            {
                Kind = ConversationEntryKind.User,
                Key = "user",
                Content = "session transcript"
            }, persistToDisk: true);

            Assert.IsTrue(condition: memory.TryLoad(roleId: roleId, state: out AgentMemoryState state));
            Assert.AreEqual(expected: "session memory", actual: state.Memory);
            Assert.AreEqual(expected: "session chat", actual: memory.GetChatHistory(roleId: roleId)[0].Content);
            Assert.AreEqual(expected: "session transcript",
                actual: transcript.GetTranscriptEntries(roleId: roleId, maxEntries: 0)[index: 0].Content);
            Assert.AreEqual(expected: "session chat", actual: backing.GetChatHistory(roleId: roleId)[0].Content,
                message: "The scoped facade must still use the one private session backing store.");
        }

        [Test]
        public void RegisterAgentMemoryStore_TwoUserScopesWithSameRole_AreIsolated()
        {
            MutableScopeProvider provider = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<ILog>(instance: NullLog.Instance);
            builder.RegisterInstance<IAgentMemoryScopeProvider>(instance: provider);
            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder);
            using IObjectResolver container = builder.Build();

            IAgentMemoryStore memory = container.Resolve<IAgentMemoryStore>();
            IConversationTranscriptStore transcript = container.Resolve<IConversationTranscriptStore>();
            string roleId = "scope-isolation-" + Guid.NewGuid().ToString(format: "N");
            try
            {
                provider.UserId = "student-a";
                memory.AppendChatMessage(roleId: roleId, role: "user", content: "student-a-message",
                    persistToDisk: false);
                transcript.AppendTranscriptEntry(roleId: roleId, entry: new ConversationEntry
                {
                    Kind = ConversationEntryKind.User,
                    Key = "user",
                    Content = "student-a-transcript"
                }, persistToDisk: false);

                provider.UserId = "student-b";
                Assert.AreEqual(expected: 0, actual: memory.GetChatHistory(roleId: roleId).Length,
                    message: "A new user scope must not inherit the prior user's role history.");
                Assert.AreEqual(expected: 0,
                    actual: transcript.GetTranscriptEntries(roleId: roleId, maxEntries: 0).Count,
                    message: "Structured transcript must cross the same user-scope boundary as flat chat.");
                memory.AppendChatMessage(roleId: roleId, role: "user", content: "student-b-message",
                    persistToDisk: false);
                transcript.AppendTranscriptEntry(roleId: roleId, entry: new ConversationEntry
                {
                    Kind = ConversationEntryKind.User,
                    Key = "user",
                    Content = "student-b-transcript"
                }, persistToDisk: false);

                provider.UserId = "student-a";
                ChatMessage[] studentA = memory.GetChatHistory(roleId: roleId);
                IReadOnlyList<ConversationEntry> studentATranscript =
                    transcript.GetTranscriptEntries(roleId: roleId, maxEntries: 0);
                provider.UserId = "student-b";
                ChatMessage[] studentB = memory.GetChatHistory(roleId: roleId);
                IReadOnlyList<ConversationEntry> studentBTranscript =
                    transcript.GetTranscriptEntries(roleId: roleId, maxEntries: 0);

                Assert.AreEqual(expected: 1, actual: studentA.Length);
                Assert.AreEqual(expected: "student-a-message", actual: studentA[0].Content);
                Assert.AreEqual(expected: 1, actual: studentB.Length);
                Assert.AreEqual(expected: "student-b-message", actual: studentB[0].Content);
                Assert.IsTrue(condition: System.Linq.Enumerable.Any(source: studentATranscript,
                    entry => entry.Content == "student-a-transcript"));
                Assert.IsTrue(condition: System.Linq.Enumerable.Any(source: studentBTranscript,
                    entry => entry.Content == "student-b-transcript"));
            }
            finally
            {
                provider.UserId = "student-a";
                memory.Clear(roleId: roleId);
                provider.UserId = "student-b";
                memory.Clear(roleId: roleId);
            }
        }

        [Test]
        public void RegisterAgentMemoryStore_DefaultEmptyScope_PreservesLegacyRoleKey()
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<ILog>(instance: NullLog.Instance);
            builder.Register<DefaultAgentMemoryScopeProvider>(lifetime: Lifetime.Singleton)
                .As<IAgentMemoryScopeProvider>();
            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder);
            using IObjectResolver container = builder.Build();

            IAgentMemoryStore memory = container.Resolve<IAgentMemoryStore>();
            FileAgentMemoryStore backing = container.Resolve<FileAgentMemoryStore>();
            string roleId = "legacy-role-" + Guid.NewGuid().ToString(format: "N");
            try
            {
                memory.AppendChatMessage(roleId: roleId, role: "user", content: "legacy-message", persistToDisk: false);
                ChatMessage[] rawRoleHistory = backing.GetChatHistory(roleId: roleId);
                Assert.AreEqual(expected: 1, actual: rawRoleHistory.Length,
                    message: "AgentMemoryScope.Empty must keep the historical unscoped role key.");
                Assert.AreEqual(expected: "legacy-message", actual: rawRoleHistory[0].Content);
            }
            finally
            {
                memory.Clear(roleId: roleId);
            }
        }

        [Test]
        public void AgentMemoryScopeProvider_CanBeConfiguredByInspectorOrCodeBeforeBuild()
        {
            System.Reflection.FieldInfo serializedField = typeof(CoreAILifetimeScope).GetField(
                name: "agentMemoryScopeProvider",
                bindingAttr: System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: serializedField);
            Assert.AreEqual(expected: typeof(AgentMemoryScopeProviderBehaviour), actual: serializedField.FieldType);

            GameObject root = new(name: "CoreAILifetimeScope-memory-provider-test");
            root.SetActive(value: false);
            try
            {
                CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
                MutableScopeProvider provider = new() { UserId = "student-from-code" };
                scope.SetAgentMemoryScopeProvider(provider: provider);
                Assert.AreSame(expected: provider, actual: scope.ConfiguredAgentMemoryScopeProvider);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: root);
            }
        }

        [Test]
        public void AgentMemoryPersistenceMode_CanBeConfiguredBeforeBuild_AndRejectsChangesAfterBuild()
        {
            System.Reflection.FieldInfo serializedField = typeof(CoreAILifetimeScope).GetField(
                name: "agentMemoryPersistenceMode",
                bindingAttr: System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: serializedField);
            Assert.AreEqual(expected: typeof(AgentMemoryPersistenceMode), actual: serializedField.FieldType);

            GameObject root = new(name: "CoreAILifetimeScope-memory-persistence-test");
            root.SetActive(value: false);
            IObjectResolver container = null;
            try
            {
                CoreAILifetimeScope scope = root.AddComponent<CoreAILifetimeScope>();
                Assert.AreEqual(expected: AgentMemoryPersistenceMode.Persistent,
                    actual: scope.ConfiguredAgentMemoryPersistenceMode,
                    message: "Persistent must remain the backward-compatible default.");

                scope.SetAgentMemoryPersistenceMode(mode: AgentMemoryPersistenceMode.SessionOnly);
                Assert.AreEqual(expected: AgentMemoryPersistenceMode.SessionOnly,
                    actual: scope.ConfiguredAgentMemoryPersistenceMode);
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    scope.SetAgentMemoryPersistenceMode(mode: (AgentMemoryPersistenceMode)999));

                container = new ContainerBuilder().Build();
                System.Reflection.PropertyInfo containerProperty = typeof(LifetimeScope).GetProperty(
                    name: nameof(LifetimeScope.Container));
                Assert.IsNotNull(anObject: containerProperty);
                containerProperty.SetValue(obj: scope, value: container);

                InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                    scope.SetAgentMemoryPersistenceMode(mode: AgentMemoryPersistenceMode.Persistent));
                StringAssert.Contains(expected: "before CoreAILifetimeScope builds", actual: error.Message);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: root);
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

        [Test]
        public void RegisterConversationSummaryForLifetimeScope_Resolves_FileConversationSummaryStore()
        {
            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();

            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureOffline();

            builder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: settings);
            builder.RegisterAgentPrompts(manifest: null);
            builder.RegisterLlmPipeline(settings: settings, routingManifest: null);
            builder.Register<DefaultSoloNetworkPeer>(lifetime: Lifetime.Singleton).As<IAiNetworkPeer>();
            builder.Register<IAuthorityHost>(c =>
                    new NetworkedAuthorityHost(peer: c.Resolve<IAiNetworkPeer>(),
                        policy: AiNetworkExecutionPolicy.AllPeers),
                lifetime: Lifetime.Singleton);

            CoreAILifetimeScope.RegisterConversationSummaryForCoreAiLifetimeScope(builder: builder);

            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder);

            using IObjectResolver container = builder.Build();
            HashSet<string> filesBefore = SnapshotConversationFiles();
            try
            {
                IConversationSummaryStore store = container.Resolve<IConversationSummaryStore>();
                Assert.IsInstanceOf<ScopedConversationSummaryStoreDecorator>(actual: store);
                Assert.IsInstanceOf<FileConversationSummaryStore>(
                    actual: container.Resolve<FileConversationSummaryStore>());
                IAgentMemoryStore memory = container.Resolve<IAgentMemoryStore>();
                Assert.IsInstanceOf<ScopedAgentMemoryStoreDecorator>(actual: memory);
                string roleId = "persistent-clear-" + Guid.NewGuid().ToString(format: "N");
                memory.AppendChatMessage(roleId: roleId, role: "user", content: "persistent chat", persistToDisk: true);
                store.SaveSummary(roleId: roleId, summary: "persistent summary");

                CoreAi.ClearContextStores(memoryStore: memory, summaryStore: store, roleId: roleId,
                    clearChatHistory: true, clearLongTermMemory: false);

                Assert.IsEmpty(collection: memory.GetChatHistory(roleId: roleId));
                Assert.AreEqual(expected: "", actual: store.LoadSummary(roleId: roleId));
                memory.Clear(roleId: roleId);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: settings);
                if (container is IDisposable disposable) disposable.Dispose();
            }
        }

        [Test]
        public void RegisterConversationStores_SessionOnly_UsesInMemorySummaryAndMemoryBackings()
        {
            ContainerBuilder builder = new();
            builder.Register<DefaultGameLogSettings>(lifetime: Lifetime.Singleton).As<IGameLogSettings>();
            builder.RegisterCore();

            CoreAISettingsAsset settings = ScriptableObject.CreateInstance<CoreAISettingsAsset>();
            settings.ConfigureOffline();

            builder.RegisterInstance<ICoreAISettings, CoreAISettingsAsset>(instance: settings);
            builder.RegisterAgentPrompts(manifest: null);
            builder.RegisterLlmPipeline(settings: settings, routingManifest: null);
            builder.Register<DefaultSoloNetworkPeer>(lifetime: Lifetime.Singleton).As<IAiNetworkPeer>();
            builder.Register<IAuthorityHost>(c =>
                    new NetworkedAuthorityHost(peer: c.Resolve<IAiNetworkPeer>(),
                        policy: AiNetworkExecutionPolicy.AllPeers),
                lifetime: Lifetime.Singleton);

            CoreAILifetimeScope.RegisterConversationSummaryForCoreAiLifetimeScope(
                builder: builder,
                mode: AgentMemoryPersistenceMode.SessionOnly);
            CoreAILifetimeScope.RegisterAgentMemoryStore(builder: builder,
                mode: AgentMemoryPersistenceMode.SessionOnly);

            using IObjectResolver container = builder.Build();
            HashSet<string> filesBefore = SnapshotConversationFiles();
            try
            {
                IConversationSummaryStore summary = container.Resolve<IConversationSummaryStore>();
                IAgentMemoryStore memory = container.Resolve<IAgentMemoryStore>();
                Assert.IsInstanceOf<ScopedConversationSummaryStoreDecorator>(actual: summary);
                Assert.IsInstanceOf<ScopedAgentMemoryStoreDecorator>(actual: memory);
                Assert.IsInstanceOf<InMemoryConversationSummaryStore>(
                    actual: container.Resolve<InMemoryConversationSummaryStore>());
                Assert.IsInstanceOf<InMemoryAgentMemoryStore>(actual: container.Resolve<InMemoryAgentMemoryStore>());
                Assert.AreEqual(expected: 0,
                    actual: container.Resolve<IReadOnlyList<FileConversationSummaryStore>>().Count);
                Assert.AreEqual(expected: 0,
                    actual: container.Resolve<IReadOnlyList<FileAgentMemoryStore>>().Count);

                string roleId = "session-summary-" + Guid.NewGuid().ToString(format: "N");
                memory.Save(roleId: roleId, state: new AgentMemoryState { Memory = "session memory" });
                memory.AppendChatMessage(roleId: roleId, role: "user", content: "session chat", persistToDisk: true);
                container.Resolve<IConversationTranscriptStore>().AppendTranscriptEntry(roleId: roleId,
                    entry: new ConversationEntry
                    {
                        Kind = ConversationEntryKind.User,
                        Key = "user",
                        Content = "session transcript"
                    },
                    persistToDisk: true);
                summary.SaveSummary(roleId: roleId, summary: "session summary");
                Assert.AreEqual(expected: "session summary", actual: summary.LoadSummary(roleId: roleId));

                CoreAi.ClearContextStores(memoryStore: memory, summaryStore: summary, roleId: roleId,
                    clearChatHistory: true, clearLongTermMemory: false);

                Assert.IsEmpty(collection: memory.GetChatHistory(roleId: roleId));
                Assert.AreEqual(expected: "", actual: summary.LoadSummary(roleId: roleId));
                CollectionAssert.AreEquivalent(expected: filesBefore, actual: SnapshotConversationFiles(),
                    message: "SessionOnly memory, flat chat, transcript, and summary writes must create no files.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(obj: settings);
                if (container is IDisposable disposable) disposable.Dispose();
            }
        }

        private static HashSet<string> SnapshotConversationFiles()
        {
            HashSet<string> files = new(comparer: StringComparer.OrdinalIgnoreCase);
            string root = CoreAiStorageRoot.CoreAiDirectory;
            foreach (string folder in new[]
                     {
                         CoreAiPersistentPaths.AgentMemory,
                         CoreAiPersistentPaths.ConversationSummaries
                     })
            {
                string path = Path.Combine(path1: root, path2: folder);
                if (!Directory.Exists(path: path)) continue;

                foreach (string file in Directory.GetFiles(path: path, searchPattern: "*",
                             searchOption: SearchOption.AllDirectories))
                    files.Add(item: Path.GetFullPath(path: file));
            }

            return files;
        }
    }
}
