using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CoreAI.Ai;
using CoreAI.Authority;
using NUnit.Framework;

namespace CoreAI.Core.Tests.EditMode
{
    /// <summary>
    /// MVP11 gate N11.1, the half that needs no transport: what an admission decision may be.
    /// </summary>
    /// <remarks>
    /// WHY these are contract tests rather than implementation tests: admission is the one point where
    /// a remote stranger becomes an actor with a Player, mods, chat and world access. Every mistake
    /// here is a privilege escalation, and each is cheap to make — an "admitted" result carrying no
    /// context, a context minted with the host's own grants, a rejection that states no reason. The
    /// type refuses all three at construction, so these tests pin the refusal instead of trusting a
    /// comment to be read.
    /// </remarks>
    public sealed class ActorAdmissionEditModeTests
    {
        [Test]
        public void Admit_CarriesTheIdentityLuaWillRead()
        {
            ActorContext context = RestrictedContext();

            ActorAdmissionResult result =
                ActorAdmissionResult.Admit(context: context, userId: 7331L, name: "neo", displayName: "Neo");

            Assert.IsTrue(condition: result.Admitted);
            Assert.AreEqual(expected: context.ActorId, actual: result.Context.ActorId);
            Assert.IsTrue(condition: result.Context.IsTrusted);
            Assert.AreEqual(expected: 7331L, actual: result.UserId);
            Assert.AreEqual(expected: "neo", actual: result.Name);
            Assert.AreEqual(expected: "Neo", actual: result.DisplayName);
            Assert.AreEqual(expected: "", actual: result.Reason, message: "an admission has nothing to explain");
        }

        [Test]
        public void Admit_WithoutADisplayName_FallsBackToTheAccountName()
        {
            // Roblox shows DisplayName where it has one and the username otherwise; a blank string
            // reaching Lua as Player.DisplayName renders as an empty label in every UI built on it.
            ActorAdmissionResult result =
                ActorAdmissionResult.Admit(context: RestrictedContext(), userId: 12L, name: "builder",
                    displayName: "   ");

            Assert.AreEqual(expected: "builder", actual: result.DisplayName);
        }

        [Test]
        public void Negative_Admit_RefusesAnUnrestrictedContext()
        {
            // The one that matters: an unrestricted context IS the host's authority. A provider that
            // hands one to a connecting client has given away the world, and from the outside it
            // would look exactly like an ordinary successful join.
            ActorContext hostContext = HostContext();
            Assert.IsTrue(condition: hostContext.Grants.IsUnrestricted,
                message: "the fixture must really be unrestricted");

            ArgumentException error =
                Assert.Throws<ArgumentException>(() =>
                    ActorAdmissionResult.Admit(context: hostContext, userId: 1L, name: "host", displayName: "Host"));
            StringAssert.Contains(expected: "unrestricted", actual: error.Message);
        }

        [Test]
        public void Negative_Admit_RefusesAContextNoIdentityProviderIssued()
        {
            // A default-constructed context is not "an actor with no grants" — it is no actor at all,
            // and the authorization paths downstream assert IsTrusted rather than inspecting grants.
            ArgumentException error =
                Assert.Throws<ArgumentException>(() =>
                    ActorAdmissionResult.Admit(context: default, userId: 5L, name: "ghost", displayName: "Ghost"));
            StringAssert.Contains(expected: "IActorIdentityProvider", actual: error.Message);
        }

        [Test]
        public void Negative_Admit_RefusesAbsentIdentity()
        {
            ActorContext context = RestrictedContext();

            Assert.Throws<ArgumentOutOfRangeException>(
                () => ActorAdmissionResult.Admit(context: context, userId: 0L, name: "n", displayName: "N"),
                message: "UserId 0 is the absent-identity value; admitting it would give every anonymous "
                         + "connection one shared Player identity");
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                ActorAdmissionResult.Admit(context: context, userId: -1L, name: "n", displayName: "N"));
            Assert.Throws<ArgumentException>(() =>
                ActorAdmissionResult.Admit(context: context, userId: 5L, name: "  ", displayName: "N"));
        }

        [Test]
        public void Reject_StatesWhy()
        {
            ActorAdmissionResult result = ActorAdmissionResult.Reject(reason: "signature mismatch");

            Assert.IsFalse(condition: result.Admitted);
            Assert.AreEqual(expected: "signature mismatch", actual: result.Reason);
            Assert.IsFalse(condition: result.Context.IsTrusted,
                message: "a rejected connection carries no actor that could authorize anything");
            Assert.AreEqual(expected: 0L, actual: result.UserId);
        }

        [Test]
        public void Negative_Reject_WithoutAReasonIsRefused()
        {
            // A silent rejection is indistinguishable from a transport fault in a log, and admission
            // failures are precisely what an operator has to diagnose from a log.
            Assert.Throws<ArgumentException>(() => ActorAdmissionResult.Reject(reason: ""));
            Assert.Throws<ArgumentException>(() => ActorAdmissionResult.Reject(reason: "   "));
            Assert.Throws<ArgumentException>(() => ActorAdmissionResult.Reject(reason: null));
        }

        [Test]
        public void Credential_KeepsTheBytesOpaqueAndNeverNull()
        {
            ActorCredential unset = default;
            Assert.IsNotNull(anObject: unset.Opaque, message: "an unset credential reads as empty, it does not throw");
            Assert.AreEqual(expected: 0, actual: unset.Opaque.Length);
            Assert.AreEqual(expected: "", actual: unset.TransportAddress);

            ActorCredential credential = new(opaque: new byte[] { 1, 2, 3 }, transportAddress: "127.0.0.1:7777");
            Assert.AreEqual(expected: 3, actual: credential.Opaque.Length);
            Assert.AreEqual(expected: "127.0.0.1:7777", actual: credential.TransportAddress);
        }

        [Test]
        public void Negative_NoShippedTypeImplementsTheAdmissionPort()
        {
            // Decision 1: no anonymous fallback. A shipped implementation — whatever it were called —
            // becomes the default that every composition which forgot to configure admission ends up
            // with, which is the open door this port exists to close. Hosts implement it; CoreAI does
            // not. Test doubles live in test assemblies, which this scan excludes by name.
            List<string> shipped = AppDomain.CurrentDomain.GetAssemblies()
                .Where(assembly =>
                    assembly.GetName().Name.StartsWith(value: "CoreAI", comparisonType: StringComparison.Ordinal)
                    && assembly.GetName().Name.IndexOf(value: "Test", comparisonType: StringComparison.Ordinal) < 0)
                .SelectMany(selector: SafeTypes)
                .Where(type => !type.IsInterface
                               && !type.IsAbstract
                               && typeof(IActorAdmissionProvider).IsAssignableFrom(c: type))
                .Select(type => type.FullName)
                .ToList();

            Assert.IsEmpty(collection: shipped,
                message: "CoreAI must ship no IActorAdmissionProvider; found: " +
                         string.Join(separator: ", ", values: shipped));
        }

        private static ActorContext RestrictedContext(string actorId = "remote-1")
        {
            return new LocalActorIdentityProvider(
                    actorId: actorId,
                    sessionId: "session-" + actorId,
                    worldId: "world-a",
                    grants: ActorGrantSet.Create(grants: new[] { "read" }),
                    memoryScope: AgentMemoryScope.Empty)
                .GetActorContext(roleId: BuiltInAgentRoleIds.SmartChat);
        }

        private static ActorContext HostContext()
        {
            // WHY reflection: the unrestricted capability is deliberately unreachable — it is guarded
            // by a proof object nested inside CoreAI.Source's installer. Reaching past that guard here
            // is what makes the fixture the REAL host context and not a lookalike, which is the only
            // version worth asserting against.
            Type composition = typeof(ActorContext).Assembly
                .GetType(name: "CoreAI.Authority.ActorIdentityComposition", throwOnError: true);
            FieldInfo capabilityField = composition.GetField(
                name: "IssuanceCapability", bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: capabilityField,
                message: "ActorIdentityComposition.IssuanceCapability moved; this fixture asserts against a "
                         + "shape that no longer exists");

            MethodInfo issue = typeof(ActorContext).GetMethod(
                name: "IssueForComposition", bindingAttr: BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(anObject: issue);
            return (ActorContext)issue.Invoke(obj: null, parameters: new[]
            {
                capabilityField.GetValue(obj: null), "host", "session-host",
                BuiltInAgentRoleIds.SmartChat, "world-a", (object)AgentMemoryScope.Empty
            });
        }

        private static IEnumerable<Type> SafeTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(type => type != null);
            }
        }
    }
}
