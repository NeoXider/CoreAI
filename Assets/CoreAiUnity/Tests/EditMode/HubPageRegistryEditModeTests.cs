using System;
using System.Collections.Generic;
using CoreAI.Hub;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    public sealed class HubPageRegistryEditModeTests
    {
        [Test]
        public void Register_ListContainsPage()
        {
            HubPageRegistry registry = new();

            registry.Register(pageId: "settings",
                () => new TestHubPage(pageId: "settings", displayName: "Settings", order: 20), order: 20);

            IReadOnlyList<(string pageId, int order)> pages = registry.List();
            Assert.AreEqual(expected: 1, actual: pages.Count);
            Assert.AreEqual(expected: "settings", actual: pages[index: 0].pageId);
            Assert.AreEqual(expected: 20, actual: pages[index: 0].order);
        }

        [Test]
        public void Register_SameId_ReplacesFactoryAndKeepsSingleEntry()
        {
            HubPageRegistry registry = new();
            TestHubPage first = new(pageId: "chat", displayName: "Chat v1", order: 10);
            TestHubPage second = new(pageId: "chat", displayName: "Chat v2", order: 5);

            registry.Register(pageId: "chat", () => first, order: 10);
            registry.Register(pageId: "chat", () => second, order: 5);

            Assert.IsTrue(condition: registry.TryGet(pageId: "chat", factory: out Func<IHubPage> factory));
            Assert.AreSame(expected: second, actual: factory());
            IReadOnlyList<(string pageId, int order)> pages = registry.List();
            Assert.AreEqual(expected: 1, actual: pages.Count);
            Assert.AreEqual(expected: "chat", actual: pages[index: 0].pageId);
            Assert.AreEqual(expected: 5, actual: pages[index: 0].order);
        }

        [Test]
        public void Unregister_RemovesPageAndFiresEvent()
        {
            HubPageRegistry registry = new();
            List<string> unregistered = new();
            registry.PageUnregistered += unregistered.Add;
            registry.Register(pageId: "mods", () => new TestHubPage(pageId: "mods", displayName: "Mods", order: 30),
                order: 30);

            bool removed = registry.Unregister(pageId: "mods");

            Assert.IsTrue(condition: removed);
            Assert.IsFalse(condition: registry.TryGet(pageId: "mods", factory: out _));
            Assert.AreEqual(expected: 0, actual: registry.List().Count);
            CollectionAssert.AreEqual(expected: new[] { "mods" }, actual: unregistered);
        }

        [Test]
        public void List_OrdersByOrderThenPageId()
        {
            HubPageRegistry registry = new();
            registry.Register(pageId: "zeta", () => new TestHubPage(pageId: "zeta", displayName: "Zeta", order: 20),
                order: 20);
            registry.Register(pageId: "alpha", () => new TestHubPage(pageId: "alpha", displayName: "Alpha", order: 10),
                order: 10);
            registry.Register(pageId: "beta", () => new TestHubPage(pageId: "beta", displayName: "Beta", order: 10),
                order: 10);

            IReadOnlyList<(string pageId, int order)> pages = registry.List();

            CollectionAssert.AreEqual(expected: new[] { "alpha", "beta", "zeta" },
                actual: new[] { pages[index: 0].pageId, pages[index: 1].pageId, pages[index: 2].pageId });
        }

        [Test]
        public void Register_FiresEventForRegisterAndReplace()
        {
            HubPageRegistry registry = new();
            List<string> registered = new();
            registry.PageRegistered += registered.Add;

            registry.Register(pageId: "chat", () => new TestHubPage(pageId: "chat", displayName: "Chat", order: 0));
            registry.Register(pageId: "chat", () => new TestHubPage(pageId: "chat", displayName: "Chat 2", order: 1),
                order: 1);

            CollectionAssert.AreEqual(expected: new[] { "chat", "chat" }, actual: registered);
        }

        [Test]
        public void OwnedRegistration_ReplacementAndRemovalReleaseOnlyTheirOwnLifetimeOnce()
        {
            HubPageRegistry registry = new();
            CountingLifetime first = new();
            CountingLifetime second = new();
            Func<IHubPage> firstFactory = () => new TestHubPage(pageId: "mods", displayName: "First", order: 0);
            Func<IHubPage> secondFactory = () => new TestHubPage(pageId: "mods", displayName: "Second", order: 0);
            registry.RegisterOwned(pageId: "mods", factory: firstFactory, lifetime: first);
            registry.RegisterOwned(pageId: "mods", factory: secondFactory, lifetime: second);

            Assert.AreEqual(expected: 1, actual: first.Disposals);
            Assert.AreEqual(expected: 0, actual: second.Disposals);
            Assert.IsFalse(condition: registry.Unregister(pageId: "mods", expectedFactory: firstFactory),
                message: "An old binder cannot remove a replacement registration.");
            Assert.IsTrue(condition: registry.TryGet(pageId: "mods", factory: out Func<IHubPage> retained));
            Assert.AreSame(expected: secondFactory, actual: retained);
            Assert.AreEqual(expected: 0, actual: second.Disposals);
            Assert.IsTrue(condition: registry.Unregister(pageId: "mods", expectedFactory: secondFactory));
            Assert.IsFalse(condition: registry.Unregister(pageId: "mods", expectedFactory: secondFactory));
            Assert.AreEqual(expected: 1, actual: second.Disposals);
        }

        [Test]
        public void OwnedRegistration_TransferringSameLifetimeDoesNotDisposeItPrematurely()
        {
            HubPageRegistry registry = new();
            CountingLifetime lifetime = new();
            registry.RegisterOwned(pageId: "mods", () => new TestHubPage(pageId: "mods", displayName: "Old", order: 0),
                lifetime: lifetime);
            registry.RegisterOwned(pageId: "mods", () => new TestHubPage(pageId: "mods", displayName: "New", order: 0),
                lifetime: lifetime);

            Assert.AreEqual(expected: 0, actual: lifetime.Disposals);
            registry.Unregister(pageId: "mods");
            Assert.AreEqual(expected: 1, actual: lifetime.Disposals);
        }

        [Test]
        public void OwnedRegistration_DisposalFailureStillPublishesTheReplacementAndRemoval()
        {
            HubPageRegistry registry = new();
            CountingLifetime first = new() { Failure = new InvalidOperationException(message: "dispose refused") };
            CountingLifetime second = new() { Failure = new InvalidOperationException(message: "dispose refused") };
            registry.RegisterOwned(pageId: "mods", () => new TestHubPage(pageId: "mods", displayName: "Old", order: 0),
                lifetime: first);
            int replacements = 0;
            int removals = 0;
            registry.PageRegistered += _ => replacements++;
            registry.PageUnregistered += _ => removals++;
            Func<IHubPage> replacement = () => new TestHubPage(pageId: "mods", displayName: "New", order: 0);

            Assert.Throws<InvalidOperationException>(() =>
                registry.RegisterOwned(pageId: "mods", factory: replacement, lifetime: second));
            Assert.IsTrue(condition: registry.TryGet(pageId: "mods", factory: out Func<IHubPage> actual));
            Assert.AreSame(expected: replacement, actual: actual);
            Assert.AreEqual(expected: 1, actual: replacements);
            Assert.Throws<InvalidOperationException>(() =>
                registry.Unregister(pageId: "mods", expectedFactory: replacement));
            Assert.AreEqual(expected: 1, actual: removals);
            Assert.IsFalse(condition: registry.TryGet(pageId: "mods", factory: out _));
            Assert.AreEqual(expected: 1, actual: first.Disposals);
            Assert.AreEqual(expected: 1, actual: second.Disposals);
        }

        [Test]
        public void OrdinaryRegistration_DoesNotAcquireOrDisposeThePageInstancesService()
        {
            HubPageRegistry registry = new();
            TestHubPage page = new(pageId: "shared", displayName: "Shared", order: 0);
            registry.Register(pageId: "shared", () => page);
            registry.Unregister(pageId: "shared");
            Assert.AreEqual(expected: 0, actual: page.Destructions,
                message: "The registry owns explicit registration lifetimes; windows own resolved page lifetimes.");
        }

        private sealed class CountingLifetime : IDisposable
        {
            public int Disposals { get; private set; }
            public Exception Failure { get; set; }

            public void Dispose()
            {
                Disposals++;
                if (Failure != null) throw Failure;
            }
        }

        private sealed class TestHubPage : IHubPage
        {
            public TestHubPage(string pageId, string displayName, int order)
            {
                PageId = pageId;
                DisplayName = displayName;
                Order = order;
            }

            public string PageId { get; }
            public string DisplayName { get; }
            public int Order { get; }
            public int Destructions { get; private set; }
            public Func<object> CreatePageContent => () => new object();

            public void OnActivated()
            {
            }

            public void OnDeactivated()
            {
            }

            public void OnDestroyed()
            {
                Destructions++;
            }
        }
    }
}
