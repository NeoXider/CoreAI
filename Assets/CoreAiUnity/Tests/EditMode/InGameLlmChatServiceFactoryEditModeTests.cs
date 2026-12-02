using System;
using System.Threading;
using System.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Authority;
using CoreAI.Composition;
using CoreAI.Presentation.PlayerChat;
using NUnit.Framework;
using UnityEngine;
using VContainer;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// Covers actor isolation and default resolution for in-game chat services.
    /// </summary>
    public sealed class InGameLlmChatServiceFactoryEditModeTests
    {
        [Test]
        public async Task Resolve_TwoActors_HaveIndependentHistories()
        {
            StubLlmClient llm = new();
            ActorKeyedInGameLlmChatServiceFactory factory = CreateFactory(llm: llm);
            IInGameLlmChatService actorA = factory.Resolve(actorContext: CreateActor(actorId: "actor-a"));
            IInGameLlmChatService actorB = factory.Resolve(actorContext: CreateActor(actorId: "actor-b"));

            await actorA.SendPlayerMessageAsync(message: "message-a");

            Assert.AreEqual(expected: 1, actual: actorA.HistoryPairCount);
            Assert.AreEqual(expected: 0, actual: actorB.HistoryPairCount);

            await actorB.SendPlayerMessageAsync(message: "message-b");

            Assert.AreEqual(expected: 1, actual: actorA.HistoryPairCount);
            Assert.AreEqual(expected: 1, actual: actorB.HistoryPairCount);
        }

        [Test]
        public async Task ClearHistory_ActorA_LeavesActorBHistoryIntact()
        {
            StubLlmClient llm = new();
            ActorKeyedInGameLlmChatServiceFactory factory = CreateFactory(llm: llm);
            IInGameLlmChatService actorA = factory.Resolve(actorContext: CreateActor(actorId: "actor-a"));
            IInGameLlmChatService actorB = factory.Resolve(actorContext: CreateActor(actorId: "actor-b"));
            await actorA.SendPlayerMessageAsync(message: "message-a");
            await actorB.SendPlayerMessageAsync(message: "message-b");

            actorA.ClearHistory();

            Assert.AreEqual(expected: 0, actual: actorA.HistoryPairCount);
            Assert.AreEqual(expected: 1, actual: actorB.HistoryPairCount);
        }

        [Test]
        public async Task RateLimit_ActorAIsThrottled_ActorBRemainsAvailable()
        {
            StubLlmClient llm = new();
            ActorKeyedInGameLlmChatServiceFactory factory = CreateFactory(llm: llm, maxRequestsPerWindow: 1);
            IInGameLlmChatService actorA = factory.Resolve(actorContext: CreateActor(actorId: "actor-a"));
            IInGameLlmChatService actorB = factory.Resolve(actorContext: CreateActor(actorId: "actor-b"));

            LlmCompletionResult firstA = await actorA.SendPlayerMessageAsync(message: "first-a");
            LlmCompletionResult blockedA = await actorA.SendPlayerMessageAsync(message: "second-a");
            LlmCompletionResult firstB = await actorB.SendPlayerMessageAsync(message: "first-b");

            Assert.IsTrue(condition: firstA.Ok);
            Assert.IsFalse(condition: blockedA.Ok);
            StringAssert.StartsWith(expected: "rate_limited", actual: blockedA.Error);
            Assert.IsTrue(condition: firstB.Ok);
            Assert.AreEqual(expected: 2, actual: llm.CallCount);
        }

        [Test]
        public void InGameChatPanel_ReconnectOldDeparture_DoesNotEvictLiveActorAndFinalDepartureFreesCapacity()
        {
            StubLlmClient llm = new();
            ActorKeyedInGameLlmChatServiceFactory factory =
                CreateFactory(llm: llm, maxRequestsPerWindow: 10, maxActorInstances: 1);
            LocalActorIdentityProvider oldIdentity = CreateIdentity(actorId: "actor-a", sessionId: "session-old");
            LocalActorIdentityProvider newIdentity = CreateIdentity(actorId: "actor-a", sessionId: "session-new");
            ActorContext oldActor = oldIdentity.GetActorContext(roleId: BuiltInAgentRoleIds.SmartChat);
            ActorContext actorB = CreateIdentity(actorId: "actor-b", sessionId: "session-b")
                .GetActorContext(roleId: BuiltInAgentRoleIds.SmartChat);
            using IObjectResolver oldResolver = CreatePanelResolver(factory: factory, identityProvider: oldIdentity);
            using IObjectResolver newResolver = CreatePanelResolver(factory: factory, identityProvider: newIdentity);
            GameObject oldPanelObject = new(name: "old-session-chat-panel");
            GameObject newPanelObject = new(name: "new-session-chat-panel");

            try
            {
                InGameChatPanel oldPanel = oldPanelObject.AddComponent<InGameChatPanel>();
                InGameChatPanel newPanel = newPanelObject.AddComponent<InGameChatPanel>();
                oldPanel.ResolveCurrentActorChat(resolver: oldResolver);
                newPanel.ResolveCurrentActorChat(resolver: newResolver);

                Assert.AreSame(expected: factory.Resolve(actorContext: oldActor), actual: oldPanel.BoundChatService);
                Assert.AreSame(expected: oldPanel.BoundChatService, actual: newPanel.BoundChatService);

                oldPanel.ReleaseCurrentActorChat();
                UnityEngine.Object.DestroyImmediate(obj: oldPanelObject);
                oldPanelObject = null;

                Assert.Throws<InvalidOperationException>(() => factory.Resolve(actorContext: actorB));

                newPanel.ReleaseCurrentActorChat();
                UnityEngine.Object.DestroyImmediate(obj: newPanelObject);
                newPanelObject = null;

                Assert.IsNotNull(anObject: factory.Resolve(actorContext: actorB));
            }
            finally
            {
                if (oldPanelObject != null) UnityEngine.Object.DestroyImmediate(obj: oldPanelObject);

                if (newPanelObject != null) UnityEngine.Object.DestroyImmediate(obj: newPanelObject);

                factory.Dispose();
            }
        }

        [Test]
        public async Task InGameChatPanel_TwoActors_CannotObserveClearOrConsumeEachOthersChatState()
        {
            StubLlmClient llm = new();
            ActorKeyedInGameLlmChatServiceFactory factory = CreateFactory(llm: llm, maxRequestsPerWindow: 1);
            IInGameLlmChatService legacySingleton =
                factory.Resolve(actorContext: CreateActor(actorId: "legacy-singleton"));
            LocalActorIdentityProvider identityA = CreateIdentity(actorId: "actor-a", sessionId: "session-a");
            LocalActorIdentityProvider identityB = CreateIdentity(actorId: "actor-b", sessionId: "session-b");
            using IObjectResolver resolverA = CreatePanelResolver(factory: factory, identityProvider: identityA,
                legacySingleton: legacySingleton);
            using IObjectResolver resolverB = CreatePanelResolver(factory: factory, identityProvider: identityB,
                legacySingleton: legacySingleton);

            try
            {
                IInGameLlmChatService chatA = InGameChatPanel.ResolveCurrentActorChatService(
                    resolver: resolverA, actor: out ActorContext actorA,
                    factory: out IInGameLlmChatServiceFactory resolvedFactoryA);
                IInGameLlmChatService chatB = InGameChatPanel.ResolveCurrentActorChatService(
                    resolver: resolverB, actor: out ActorContext actorB,
                    factory: out IInGameLlmChatServiceFactory resolvedFactoryB);

                Assert.AreSame(expected: factory, actual: resolvedFactoryA);
                Assert.AreSame(expected: factory, actual: resolvedFactoryB);
                Assert.AreEqual(expected: "actor-a", actual: actorA.ActorId);
                Assert.AreEqual(expected: "actor-b", actual: actorB.ActorId);
                Assert.AreNotSame(expected: legacySingleton, actual: chatA);
                Assert.AreNotSame(expected: legacySingleton, actual: chatB);
                Assert.AreNotSame(expected: chatA, actual: chatB);

                LlmCompletionResult firstA = await chatA.SendPlayerMessageAsync(message: "message-a");
                LlmCompletionResult blockedA = await chatA.SendPlayerMessageAsync(message: "message-a-over-limit");

                Assert.IsTrue(condition: firstA.Ok);
                Assert.IsFalse(condition: blockedA.Ok);
                Assert.AreEqual(expected: 1, actual: chatA.HistoryPairCount);
                Assert.AreEqual(expected: 0, actual: chatB.HistoryPairCount);
                Assert.AreEqual(expected: 0, actual: chatB.GetRateLimiterMetrics().AcceptedInWindow);
                Assert.AreEqual(expected: 0, actual: chatB.GetRateLimiterMetrics().TotalRejected);

                LlmCompletionResult firstB = await chatB.SendPlayerMessageAsync(message: "message-b");
                Assert.IsTrue(condition: firstB.Ok);
                Assert.AreEqual(expected: 1, actual: chatA.HistoryPairCount);
                Assert.AreEqual(expected: 1, actual: chatB.HistoryPairCount);
                Assert.AreEqual(expected: 1, actual: chatB.GetRateLimiterMetrics().AcceptedInWindow);
                Assert.AreEqual(expected: 0, actual: chatB.GetRateLimiterMetrics().TotalRejected);

                chatA.ClearHistory();

                Assert.AreEqual(expected: 0, actual: chatA.HistoryPairCount);
                Assert.AreEqual(expected: 1, actual: chatB.HistoryPairCount,
                    message: "Actor A's shipped clear path must never clear actor B's history.");
            }
            finally
            {
                factory.Dispose();
            }
        }

        [Test]
        public void RegisterCorePortable_DefaultSinglePlayerServiceResolvesFromFactory()
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance<ILlmClient>(instance: new StubLlmClient());
            builder.RegisterInstance<IAgentSystemPromptProvider>(instance: new StubPromptProvider());
            builder.RegisterCorePortable();

            using IObjectResolver container = builder.Build();
            IInGameLlmChatService defaultService = container.Resolve<IInGameLlmChatService>();
            IInGameLlmChatServiceFactory factory = container.Resolve<IInGameLlmChatServiceFactory>();
            ActorContext defaultActor = container.Resolve<IActorIdentityProvider>()
                .GetActorContext(roleId: BuiltInAgentRoleIds.SmartChat);

            Assert.IsNotNull(anObject: defaultService);
            Assert.AreSame(expected: defaultService, actual: factory.Resolve(actorContext: defaultActor));
            Assert.AreSame(expected: defaultService, actual: container.Resolve<IInGameLlmChatService>());
            Assert.AreEqual(expected: LocalActorIdentityProvider.DefaultActorId, actual: defaultActor.ActorId);
            Assert.IsTrue(condition: defaultActor.Grants.IsUnrestricted);
        }

        private static ActorKeyedInGameLlmChatServiceFactory CreateFactory(
            StubLlmClient llm,
            int maxRequestsPerWindow = 10,
            int maxActorInstances = ActorKeyedInGameLlmChatServiceFactory.DefaultMaxActorInstances)
        {
            StubPromptProvider prompts = new();
            return new ActorKeyedInGameLlmChatServiceFactory(
                () => new InGameLlmChatService(llm: llm, systemPrompts: prompts, maxMessages: 24,
                    maxRequestsPerWindow: maxRequestsPerWindow, rateLimitWindowSeconds: 60),
                maxActorInstances: maxActorInstances);
        }

        private static ActorContext CreateActor(string actorId)
        {
            LocalActorIdentityProvider provider = new(actorId: actorId);
            return provider.GetActorContext(roleId: BuiltInAgentRoleIds.SmartChat);
        }

        private static LocalActorIdentityProvider CreateIdentity(string actorId, string sessionId)
        {
            return new LocalActorIdentityProvider(
                actorId: actorId,
                sessionId: sessionId,
                worldId: "",
                grants: ActorGrantSet.None,
                memoryScope: AgentMemoryScope.Empty);
        }

        private static IObjectResolver CreatePanelResolver(
            IInGameLlmChatServiceFactory factory,
            IActorIdentityProvider identityProvider,
            IInGameLlmChatService legacySingleton = null)
        {
            ContainerBuilder builder = new();
            builder.RegisterInstance(instance: factory);
            builder.RegisterInstance(instance: identityProvider);
            if (legacySingleton != null) builder.RegisterInstance<IInGameLlmChatService>(instance: legacySingleton);

            return builder.Build();
        }

        private sealed class StubLlmClient : ILlmClient
        {
            public int CallCount { get; private set; }

            public Task<LlmCompletionResult> CompleteAsync(
                LlmCompletionRequest request,
                CancellationToken cancellationToken = default)
            {
                CallCount++;
                return Task.FromResult(result: new LlmCompletionResult { Ok = true, Content = "reply" });
            }
        }

        private sealed class StubPromptProvider : IAgentSystemPromptProvider
        {
            public bool TryGetSystemPrompt(string roleId, out string prompt)
            {
                prompt = "system";
                return true;
            }
        }
    }
}
