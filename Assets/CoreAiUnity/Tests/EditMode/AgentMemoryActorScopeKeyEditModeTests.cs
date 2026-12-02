using System;
using System.Collections.Generic;
using CoreAI.Ai;
using CoreAI.Authority;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The memory key of a named actor. <see cref="ActorContext.MemoryScope"/> is promised to be the "tenant,
    /// user, session and topic that persistence uses", which means two lessons of the same actor must not share
    /// one file, and a host with named actors can obtain the same key outside a turn as it does inside one.
    /// </summary>
    public sealed class AgentMemoryActorScopeKeyEditModeTests
    {
        private sealed class KeyCapturingStore : IAgentMemoryStore
        {
            public readonly List<string> SavedKeys = new();

            public bool TryLoad(string roleId, out AgentMemoryState state)
            {
                state = null;
                return false;
            }

            public void Save(string roleId, AgentMemoryState state)
            {
                SavedKeys.Add(item: roleId);
            }

            public void Clear(string roleId)
            {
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

        private sealed class FixedScopeProvider : IAgentMemoryScopeProvider
        {
            private readonly AgentMemoryScope _scope;

            public FixedScopeProvider(AgentMemoryScope scope)
            {
                _scope = scope;
            }

            public AgentMemoryScope GetScope(string roleId)
            {
                return _scope;
            }
        }

        private static ActorContext NamedActor(string actorId, AgentMemoryScope scope, string roleId = "Teacher")
        {
            return new LocalActorIdentityProvider(actorId: actorId, sessionId: "connection-1", worldId: "",
                    grants: ActorGrantSet.None, memoryScope: scope)
                .GetActorContext(roleId: roleId);
        }

        private static string KeyInsideTurn(ActorContext actor, IAgentMemoryScopeProvider provider)
        {
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store, scopeProvider: provider);
            using (AgentMemoryActorScope.Enter(actorContext: actor))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            return store.SavedKeys[index: 0];
        }

        private static string KeyOutsideTurn(IAgentMemoryScopeProvider provider)
        {
            KeyCapturingStore store = new();
            new ScopedAgentMemoryStoreDecorator(inner: store, scopeProvider: provider).Save(roleId: "Teacher",
                state: new AgentMemoryState());
            return store.SavedKeys[index: 0];
        }

        [Test]
        public void NamedActor_TwoTopicsOfTheSameActor_DoNotShareMemory()
        {
            IAgentMemoryScopeProvider host = new DefaultAgentMemoryScopeProvider();
            string lesson1 =
                KeyInsideTurn(
                    actor: NamedActor(actorId: "player-42",
                        scope: new AgentMemoryScope(tenantId: "school", userId: "u1", sessionId: "",
                            topicId: "lesson-1")), provider: host);
            string lesson2 =
                KeyInsideTurn(
                    actor: NamedActor(actorId: "player-42",
                        scope: new AgentMemoryScope(tenantId: "school", userId: "u1", sessionId: "",
                            topicId: "lesson-2")), provider: host);

            Assert.AreNotEqual(expected: lesson1, actual: lesson2,
                message:
                "The scope fields used to be dropped for a named actor: two lessons shared one file, even though " +
                "ActorContext.MemoryScope is documented as part of the key.");
            StringAssert.IsMatch(pattern: "^actor-v1-[0-9a-f]{64}$", actual: lesson1);
            StringAssert.IsMatch(pattern: "^actor-v1-[0-9a-f]{64}$", actual: lesson2);
        }

        [Test]
        public void NamedActor_TwoTenantsWithTheSameActorId_DoNotShareMemory()
        {
            IAgentMemoryScopeProvider host = new DefaultAgentMemoryScopeProvider();
            string tenantA =
                KeyInsideTurn(
                    actor: NamedActor(actorId: "player-1",
                        scope: new AgentMemoryScope(tenantId: "tenant-a", userId: "", sessionId: "", topicId: "")),
                    provider: host);
            string tenantB =
                KeyInsideTurn(
                    actor: NamedActor(actorId: "player-1",
                        scope: new AgentMemoryScope(tenantId: "tenant-b", userId: "", sessionId: "", topicId: "")),
                    provider: host);

            Assert.AreNotEqual(expected: tenantA, actual: tenantB,
                message:
                "The same actor id under two tenants is ordinary (a connection counter); their memory must never be mixed.");
        }

        [Test]
        public void NamedActor_OneLongLivedDecorator_TenantChangeStillForksMemory()
        {
            // WHY: production registers ScopedAgentMemoryStoreDecorator as a process-wide Singleton, so a
            // regression that pins the first scope seen per ActorId only shows up when ONE decorator
            // instance serves multiple calls - the tests above build a fresh decorator per call and cannot
            // see it. Two tenants sharing an ActorId (a connection counter, say) must never share memory.
            IAgentMemoryScopeProvider host = new DefaultAgentMemoryScopeProvider();
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store, scopeProvider: host);

            using (AgentMemoryActorScope.Enter(actorContext: NamedActor(actorId: "player-1",
                       scope: new AgentMemoryScope(tenantId: "tenant-a", userId: "", sessionId: "", topicId: ""))))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            using (AgentMemoryActorScope.Enter(actorContext: NamedActor(actorId: "player-1",
                       scope: new AgentMemoryScope(tenantId: "tenant-b", userId: "", sessionId: "", topicId: ""))))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            Assert.AreEqual(expected: 2, actual: store.SavedKeys.Count,
                message: "A single long-lived decorator must not merge two tenants that happen to share an ActorId.");
            Assert.AreNotEqual(expected: store.SavedKeys[index: 0], actual: store.SavedKeys[index: 1]);
        }

        [Test]
        public void NamedActor_OneLongLivedDecorator_TopicChangeStillForksMemory()
        {
            IAgentMemoryScopeProvider host = new DefaultAgentMemoryScopeProvider();
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store, scopeProvider: host);

            using (AgentMemoryActorScope.Enter(
                       actorContext: NamedActor(actorId: "player-42",
                           scope: new AgentMemoryScope(tenantId: "school", userId: "u1", sessionId: "",
                               topicId: "lesson-1"))))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            using (AgentMemoryActorScope.Enter(
                       actorContext: NamedActor(actorId: "player-42",
                           scope: new AgentMemoryScope(tenantId: "school", userId: "u1", sessionId: "",
                               topicId: "lesson-2"))))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            Assert.AreEqual(expected: 2, actual: store.SavedKeys.Count,
                message: "A single long-lived decorator must not merge two topics of the same actor into one lesson.");
            Assert.AreNotEqual(expected: store.SavedKeys[index: 0], actual: store.SavedKeys[index: 1]);
        }

        [Test]
        public void NamedActor_WithoutOwnScope_TakesTheHostDeclaredScope()
        {
            ActorContext actor = NamedActor(actorId: "player-7", scope: AgentMemoryScope.Empty);
            string learnerA = KeyInsideTurn(actor: actor,
                provider: new FixedScopeProvider(scope: new AgentMemoryScope(tenantId: "school", userId: "learner-a",
                    sessionId: "", topicId: "")));
            string learnerB = KeyInsideTurn(actor: actor,
                provider: new FixedScopeProvider(scope: new AgentMemoryScope(tenantId: "school", userId: "learner-b",
                    sessionId: "", topicId: "")));

            Assert.AreNotEqual(expected: learnerA, actual: learnerB,
                message:
                "The identity provider left the scope empty, but the host declared the learner through IAgentMemoryScopeProvider: " +
                "two learners sharing one actor id must not read each other.");
        }

        [Test]
        public void NamedActor_EmptyScopeEverywhere_KeepsTheLegacyActorKey()
        {
            // WHY: files of already existing named actors with no scope (server hosts) must not be orphaned.
            string legacy = KeyInsideTurn(actor: NamedActor(actorId: "durable-actor", scope: AgentMemoryScope.Empty),
                provider: new DefaultAgentMemoryScopeProvider());
            string again = KeyInsideTurn(actor: NamedActor(actorId: "durable-actor", scope: AgentMemoryScope.Empty),
                provider: new DefaultAgentMemoryScopeProvider());

            Assert.AreEqual(expected: legacy, actual: again);
            StringAssert.IsMatch(pattern: "^actor-v1-[0-9a-f]{64}$", actual: legacy);
        }

        [Test]
        public void NamedActor_OutsideTurn_HostReproducesTheInTurnKeyByEnteringTheActor()
        {
            FixedScopeProvider host =
                new(scope: new AgentMemoryScope(tenantId: "school", userId: "learner-a", sessionId: "", topicId: ""));
            ActorContext actor = NamedActor(actorId: "player-7",
                scope: new AgentMemoryScope(tenantId: "school", userId: "learner-a", sessionId: "",
                    topicId: "lesson-3"));

            string inside = KeyInsideTurn(actor: actor, provider: host);
            string outsideWithoutActor = KeyOutsideTurn(provider: host);
            string outsideEntered =
                KeyInsideTurn(actor: actor, provider: host); // the same entry point the host has outside a turn

            Assert.AreNotEqual(expected: inside, actual: outsideWithoutActor,
                message:
                "Outside a turn there is no actor and the key is derived from the provider: a host with named actors read and " +
                "cleared a different file than the turn wrote. The divergence is honest, and the entry below closes it.");
            Assert.AreEqual(expected: inside, actual: outsideEntered,
                message: "AgentMemoryActorScope.Enter yields from the outside exactly the key the turn writes under.");
        }

        [Test]
        public void Enter_RejectsAContextThatNoProviderIssued()
        {
            Assert.Throws<InvalidOperationException>(
                () => AgentMemoryActorScope.Enter(actorContext: default),
                message: "A hand-assembled context must not unlock somebody else's memory.");
        }

        [Test]
        public void Enter_WithPlainScope_MatchesTheProviderKeyForThatScope()
        {
            AgentMemoryScope scope = new(tenantId: "school", userId: "learner-z", sessionId: "s1", topicId: "");
            KeyCapturingStore store = new();
            ScopedAgentMemoryStoreDecorator decorator = new(inner: store,
                scopeProvider: new DefaultAgentMemoryScopeProvider());

            using (AgentMemoryActorScope.Enter(scope: scope))
            {
                decorator.Save(roleId: "Teacher", state: new AgentMemoryState());
            }

            Assert.AreEqual(expected: KeyOutsideTurn(provider: new FixedScopeProvider(scope: scope)),
                actual: store.SavedKeys[index: 0]);
        }
    }
}
