using System;
using System.Linq;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Authority;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>Contract tests for actor identity and narrowing-only grants.</summary>
    public sealed class ActorContextEditModeTests
    {
        [Test]
        public void Grants_CannotBeWidenedAfterNarrowing()
        {
            ActorGrantSet original = ActorGrantSet.Create(grants: new[] { "read" });
            LocalActorIdentityProvider provider = new(
                actorId: "actor-a",
                sessionId: "session-a",
                worldId: "world-a",
                grants: original,
                memoryScope: AgentMemoryScope.Empty);
            ActorContext context = provider.GetActorContext(roleId: "shared-role");

            ActorContext attemptedWidening = context.NarrowGrants(
                restriction: ActorGrantSet.Create(grants: new[] { "read", "write" }));

            Assert.IsTrue(condition: attemptedWidening.Grants.Contains(grant: "read"));
            Assert.IsFalse(condition: attemptedWidening.Grants.Contains(grant: "write"));
        }

        [Test]
        public void Grants_NarrowByIntersectionWithoutMutatingSource()
        {
            ActorGrantSet source = ActorGrantSet.Create(grants: new[] { "read", "write" });

            ActorGrantSet narrowed = source.NarrowTo(restriction: ActorGrantSet.Create(grants: new[] { "read" }));

            Assert.IsTrue(condition: source.Contains(grant: "read"));
            Assert.IsTrue(condition: source.Contains(grant: "write"));
            Assert.IsTrue(condition: narrowed.Contains(grant: "read"));
            Assert.IsFalse(condition: narrowed.Contains(grant: "write"));
        }

        [Test]
        public void DirectConstruction_CannotProduceTrustedContext()
        {
            ActorContext forged = new();

            Assert.IsFalse(condition: forged.IsTrusted);
            Assert.AreEqual(expected: 0, actual: typeof(ActorContext).GetConstructors(
                bindingAttr: BindingFlags.Instance | BindingFlags.Public).Length);
            Assert.Throws<InvalidOperationException>(() =>
                forged.NarrowGrants(restriction: ActorGrantSet.Unrestricted));
        }

        [Test]
        public void RuntimeLocalProvider_CannotIssueUnrestrictedContext()
        {
            ActorContext context = new LocalActorIdentityProvider(actorId: "runtime-actor")
                .GetActorContext(roleId: "runtime-role");

            Assert.IsTrue(condition: context.IsTrusted);
            Assert.IsFalse(condition: context.Grants.IsUnrestricted);
            Assert.IsNull(anObject: typeof(LocalActorIdentityProvider).GetProperty(
                name: "Default",
                bindingAttr: BindingFlags.Public | BindingFlags.Static));
            Assert.Throws<InvalidOperationException>(() => new LocalActorIdentityProvider(
                actorId: "runtime-actor",
                sessionId: "runtime-session",
                worldId: "",
                grants: ActorGrantSet.Unrestricted,
                memoryScope: AgentMemoryScope.Empty));
        }

        [Test]
        public void PublicProviderSubclass_CannotEscalate()
        {
            ActorContext context = new PublicProviderSubclass().GetActorContext(roleId: "runtime-role");
            MethodInfo[] subclassIssuers = typeof(ActorIdentityProviderBase)
                .GetMethods(bindingAttr: BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic)
                .Where(method =>
                    (method.IsFamily || method.IsFamilyOrAssembly) &&
                    !method.IsAbstract &&
                    typeof(ActorContext).IsAssignableFrom(c: method.ReturnType))
                .ToArray();

            Assert.IsTrue(condition: context.IsTrusted);
            Assert.IsFalse(condition: context.Grants.IsUnrestricted);
            Assert.IsEmpty(collection: subclassIssuers);
        }

        [Test]
        public void FriendAssemblyCallers_CannotForgeCompositionOrIssuanceCapabilities()
        {
            Assert.Throws<InvalidOperationException>(() => ActorIdentityComposition.CreateLocalHost(
                compositionEntryPoint: new ForgedCompositionEntryPoint()));
            Assert.Throws<InvalidOperationException>(() => ActorContext.IssueForComposition(
                issuanceCapability: new object(),
                actorId: "forged-actor",
                sessionId: "forged-session",
                roleId: "runtime-role",
                worldId: "",
                memoryScope: AgentMemoryScope.Empty));
            Assert.Throws<InvalidOperationException>(() => LocalActorIdentityProvider.CreateForComposition(
                issuanceCapability: new object(),
                actorId: "forged-actor",
                sessionId: "forged-session",
                worldId: "",
                memoryScope: AgentMemoryScope.Empty));
        }

        [Test]
        public void SameRoleActors_RemainDistinctIdentities()
        {
            ActorContext first =
                new LocalActorIdentityProvider(actorId: "actor-a").GetActorContext(roleId: "shared-role");
            ActorContext second =
                new LocalActorIdentityProvider(actorId: "actor-b").GetActorContext(roleId: "shared-role");

            Assert.AreEqual(expected: first.RoleId, actual: second.RoleId);
            Assert.AreNotEqual(expected: first.ActorId, actual: second.ActorId);
        }

        [Test]
        public void Reconnect_RotatesSessionWithoutChangingActorId()
        {
            ActorContext firstConnection = new LocalActorIdentityProvider(actorId: "durable-actor")
                .GetActorContext(roleId: "shared-role");
            ActorContext secondConnection = new LocalActorIdentityProvider(actorId: "durable-actor")
                .GetActorContext(roleId: "shared-role");

            Assert.AreEqual(expected: firstConnection.ActorId, actual: secondConnection.ActorId);
            Assert.AreNotEqual(expected: firstConnection.SessionId, actual: secondConnection.SessionId);
        }

        private sealed class PublicProviderSubclass : ActorIdentityProviderBase
        {
            public override ActorContext GetActorContext(string roleId)
            {
                return new LocalActorIdentityProvider(actorId: "subclass-actor").GetActorContext(roleId: roleId);
            }
        }

        private sealed class ForgedCompositionEntryPoint
        {
        }
    }
}
