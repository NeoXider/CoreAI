using System;
using CoreAI.Authority;
using NUnit.Framework;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// EditMode coverage for <see cref="NetworkedAuthorityHost"/> execution policies.
    /// </summary>
    [TestFixture]
    public sealed class NetworkedAuthorityHostEditModeTests
    {
        #region AllPeers Policy

        [Test]
        public void AllPeers_HostPeer_CanRunAiTasks()
        {
            TestPeer peer = new(isHost: true, isPureClient: false);
            NetworkedAuthorityHost host = new(peer: peer, policy: AiNetworkExecutionPolicy.AllPeers);

            Assert.IsTrue(condition: host.CanRunAiTasks);
        }

        [Test]
        public void AllPeers_ClientPeer_CanRunAiTasks()
        {
            TestPeer peer = new(isHost: false, isPureClient: true);
            NetworkedAuthorityHost host = new(peer: peer, policy: AiNetworkExecutionPolicy.AllPeers);

            Assert.IsTrue(condition: host.CanRunAiTasks);
        }

        #endregion

        #region HostOnly Policy

        [Test]
        public void HostOnly_HostPeer_CanRunAiTasks()
        {
            TestPeer peer = new(isHost: true, isPureClient: false);
            NetworkedAuthorityHost host = new(peer: peer, policy: AiNetworkExecutionPolicy.HostOnly);

            Assert.IsTrue(condition: host.CanRunAiTasks);
        }

        [Test]
        public void HostOnly_ClientPeer_CannotRunAiTasks()
        {
            TestPeer peer = new(isHost: false, isPureClient: true);
            NetworkedAuthorityHost host = new(peer: peer, policy: AiNetworkExecutionPolicy.HostOnly);

            Assert.IsFalse(condition: host.CanRunAiTasks);
        }

        #endregion

        #region ClientPeersOnly Policy

        [Test]
        public void ClientPeersOnly_ClientPeer_CanRunAiTasks()
        {
            TestPeer peer = new(isHost: false, isPureClient: true);
            NetworkedAuthorityHost host = new(peer: peer, policy: AiNetworkExecutionPolicy.ClientPeersOnly);

            Assert.IsTrue(condition: host.CanRunAiTasks);
        }

        [Test]
        public void ClientPeersOnly_HostPeer_CannotRunAiTasks()
        {
            TestPeer peer = new(isHost: true, isPureClient: false);
            NetworkedAuthorityHost host = new(peer: peer, policy: AiNetworkExecutionPolicy.ClientPeersOnly);

            Assert.IsFalse(condition: host.CanRunAiTasks);
        }

        #endregion

        #region Constructor Validation

        [Test]
        public void Constructor_NullPeer_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() =>
                new NetworkedAuthorityHost(peer: null, policy: AiNetworkExecutionPolicy.AllPeers));
        }

        #endregion

        #region Test Helpers

        private sealed class TestPeer : IAiNetworkPeer
        {
            public bool IsHostAuthority { get; }
            public bool IsPureClient { get; }

            public TestPeer(bool isHost, bool isPureClient)
            {
                IsHostAuthority = isHost;
                IsPureClient = isPureClient;
            }
        }

        #endregion
    }
}
