using System;
using System.Collections.Generic;
using CoreAI.ChatOverlay;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode.ChatOverlay
{
    /// <summary>
    /// The command registry packages and games add to at runtime: lookup by name and alias, conflicts,
    /// replacement and removal through the returned handle.
    /// </summary>
    [TestFixture]
    public sealed class ChatCommandRegistryEditModeTests
    {
        private static ChatCommand Make(string name, params string[] aliases)
        {
            return new ChatCommand(name: name, description: "Test command " + name,
                _ => ChatCommandResult.Handled(reply: name), usage: "", aliases: aliases);
        }

        [Test]
        public void Register_ResolvesByNameAndAlias_IgnoringCaseAndPrefix()
        {
            ChatCommandRegistry registry = new();
            ChatCommand fly = Make(name: "fly", "f");
            registry.Register(command: fly);

            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "FLY", command: out IChatCommand byName));
            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "f", command: out IChatCommand byAlias));
            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "/fly", command: out IChatCommand byPrefixed));
            Assert.AreSame(expected: fly, actual: byName);
            Assert.AreSame(expected: fly, actual: byAlias);
            Assert.AreSame(expected: fly, actual: byPrefixed);
            Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "flyy", command: out _));
        }

        [Test]
        public void Register_TakenName_Throws()
        {
            ChatCommandRegistry registry = new();
            registry.Register(command: Make(name: "undo"));

            Assert.Throws<InvalidOperationException>(() => registry.Register(command: Make(name: "Undo")));
        }

        [Test]
        public void Register_TakenAlias_Throws()
        {
            ChatCommandRegistry registry = new();
            registry.Register(command: Make(name: "fly", "f"));

            Assert.Throws<InvalidOperationException>(() => registry.Register(command: Make(name: "freeze", "F")));
        }

        [Test]
        public void Register_ReplaceExisting_ReplacesTheOwnerOfEveryKey()
        {
            ChatCommandRegistry registry = new();
            registry.Register(command: Make(name: "fly", "f"));
            ChatCommand replacement = Make(name: "fly");

            registry.Register(command: replacement, replaceExisting: true);

            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "fly", command: out IChatCommand resolved));
            Assert.AreSame(expected: replacement, actual: resolved);
            Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "f", command: out _),
                message: "the replaced command's alias goes with it");
            Assert.AreEqual(expected: 1, actual: registry.Commands.Count);
        }

        [Test]
        public void DisposeHandle_RemovesThatRegistration()
        {
            ChatCommandRegistry registry = new();
            IDisposable handle = registry.Register(command: Make(name: "time"));

            handle.Dispose();
            handle.Dispose();

            Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "time", command: out _));
        }

        [Test]
        public void DisposeHandle_OfReplacedCommand_LeavesTheReplacement()
        {
            ChatCommandRegistry registry = new();
            IDisposable original = registry.Register(command: Make(name: "time"));
            ChatCommand replacement = Make(name: "time");
            registry.Register(command: replacement, replaceExisting: true);

            original.Dispose();

            Assert.IsTrue(condition: registry.TryResolve(nameOrAlias: "time", command: out IChatCommand resolved));
            Assert.AreSame(expected: replacement, actual: resolved);
        }

        [Test]
        public void Unregister_ByAlias_RemovesAllKeys_UnknownReturnsFalse()
        {
            ChatCommandRegistry registry = new();
            registry.Register(command: Make(name: "autopilot", "ap"));

            Assert.IsTrue(condition: registry.Unregister(nameOrAlias: "ap"));
            Assert.IsFalse(condition: registry.TryResolve(nameOrAlias: "autopilot", command: out _));
            Assert.IsFalse(condition: registry.Unregister(nameOrAlias: "autopilot"));
        }

        [Test]
        public void Commands_AreSortedByName_AndChangedIsRaised()
        {
            ChatCommandRegistry registry = new();
            int changes = 0;
            registry.Changed += () => changes++;
            registry.Register(command: Make(name: "zoom"));
            registry.Register(command: Make(name: "agent"));
            registry.Register(command: Make(name: "Model"));

            List<string> names = new();
            foreach (IChatCommand command in registry.Commands) names.Add(item: command.Name);

            CollectionAssert.AreEqual(expected: new[] { "agent", "Model", "zoom" }, actual: names);
            Assert.AreEqual(expected: 3, actual: changes);
        }

        [Test]
        public void Register_NameWithSpace_IsRejected()
        {
            ChatCommandRegistry registry = new();

            Assert.Throws<ArgumentException>(() => registry.Register(command: Make(name: "two words")));
            Assert.IsFalse(condition: ChatCommandRegistry.IsValidName(name: ""));
            Assert.IsTrue(condition: ChatCommandRegistry.IsValidName(name: "?"));
        }
    }
}
