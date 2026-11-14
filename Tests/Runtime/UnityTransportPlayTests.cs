#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Managers.Messages;
using Nucleus.Managers.Server;
using Nucleus.Serializers;
using Nucleus.Transports;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    /// <summary>
    /// Play mode coverage of <see cref="UnityTransportSockets"/> over UDP on the loopback: a server and a remote client in this process,
    /// each on its own driver.
    /// </summary>
    public class UnityTransportPlayTests
    {
        /// <summary>
        /// The longest any wait runs before it gives up, in seconds.
        /// </summary>
        private const float MaximumWaitSeconds = 15f;
        /// <summary>
        /// The text the client sends the server.
        /// </summary>
        private const string ClientText = "From the client.";
        /// <summary>
        /// The text the server sends the client.
        /// </summary>
        private const string ServerText = "From the server.";

        /// <summary>
        /// The reason the server gives a client it kicks or refuses.
        /// </summary>
        private const string KickReason = "Kicked by the Unity Transport play mode test.";
        /// <summary>
        /// How long a case waits for something that should not happen, such as a refused client being admitted, in seconds.
        /// </summary>
        private const float QuietWaitSeconds = 3f;

        /// <summary>
        /// Every GameObject the case created, destroyed at teardown.
        /// </summary>
        private readonly List<GameObject> _createdObjects = new();
        /// <summary>
        /// The texts the server received, in arrival order.
        /// </summary>
        private readonly List<string> _serverReceivedTexts = new();
        /// <summary>
        /// The texts the client received, in arrival order.
        /// </summary>
        private readonly List<string> _clientReceivedTexts = new();
        /// <summary>
        /// The addresses the connecting-client filter was asked about, in order.
        /// </summary>
        private readonly List<string> _filteredAddresses = new();
        /// <summary>
        /// The reason the kicked or refused client received, or <see langword="null"/> before one arrives.
        /// </summary>
        private string _receivedKickReason;
        /// <summary>
        /// How many remote clients, never the host's own, the server has authenticated.
        /// </summary>
        private int _remoteAuthenticatedCount;
        /// <summary>
        /// The server's transport, which tells the host's own client from a remote one.
        /// </summary>
        private UnityTransportSockets _watchedServerSockets;

        /// <summary>
        /// Destroys every object the case created, which shuts their peers down.
        /// </summary>
        /// <returns>The coroutine driving the teardown.</returns>
        [UnityTearDown]
        public IEnumerator TearDown()
        {
            foreach (GameObject createdObject in _createdObjects)
            {
                if (createdObject != null)
                    Object.Destroy(createdObject);
            }

            _createdObjects.Clear();
            _serverReceivedTexts.Clear();
            _clientReceivedTexts.Clear();
            _filteredAddresses.Clear();
            _receivedKickReason = null;
            _remoteAuthenticatedCount = 0;
            _watchedServerSockets = null;

            yield return null;
        }

        /// <summary>
        /// A client connects to a server over UDP, a message crosses each way on both channels, and the client's disconnect reaches the
        /// server. The driver's header and payload sizes per pipeline, and the largest packets the engine sent, are logged.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_ExchangesMessagesAndDisconnects()
        {
            ushort port = ProbeFreeUdpPort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, serverAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.StartServerAsync());
            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server never started.");

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(clientCoreManager) && TryGetRemoteClientConnection(serverCoreManager, out Connection _));

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client never authenticated.");
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);

            try
            {
                serverConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ClientText });
                serverConnection.SendMessage(Channel.Unreliable, new UnityTransportPlayTestText { Text = ClientText });
                remoteClientConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ServerText });
                remoteClientConnection.SendMessage(Channel.Unreliable, new UnityTransportPlayTestText { Text = ServerText });

                yield return WaitUntil(() => _serverReceivedTexts.Count >= 2 && _clientReceivedTexts.Count >= 2);
            }
            finally
            {
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);
            }

            CollectionAssert.AreEqual(new[] { ClientText, ClientText }, _serverReceivedTexts, "The server did not receive the client's two messages.");
            CollectionAssert.AreEqual(new[] { ServerText, ServerText }, _clientReceivedTexts, "The client did not receive the server's two messages.");

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];
            LogMeasurements(serverSockets, clientSockets);

            Assert.IsTrue(clientSockets.ClientSocket.TryMeasurePipeline(Channel.Reliable, out int _, out int reliablePayloadBytes), "The client has no driver to measure.");
            Assert.AreEqual(reliablePayloadBytes, (int)clientSockets.Configuration.MaximumTransmissionUnit, "The engine's transmission unit is not what one reliable packet carries.");

            yield return WaitForTask(clientSockets.DisconnectLocalConnectionAsync(Invoker.Client));
            yield return WaitUntil(() => !TryGetRemoteClientConnection(serverCoreManager, out Connection _));

            Assert.IsFalse(IsClientConnected(clientCoreManager), "The client is still connected after stopping.");
            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server never heard the client leave.");
        }

        /// <summary>
        /// A host's own client joins its server in process and is reported as the server's own client.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Host_OwnClient_JoinsInProcess()
        {
            UnityCoreManager hostCoreManager = NewPeer("UdpHost", ProbeFreeUdpPort(), serverAddress: null, out UnityTransportManager hostTransportManager);

            yield return WaitForTask(hostTransportManager.StartHostAsync());
            yield return WaitUntil(() => IsClientAuthenticated(hostCoreManager));

            Assert.IsTrue(IsClientAuthenticated(hostCoreManager), "The host's own client never authenticated.");

            UnityTransportSockets unityTransportSockets = (UnityTransportSockets)hostTransportManager.Transports[0];
            Assert.IsTrue(TryGetOwnClientConnection(hostCoreManager, unityTransportSockets, out Connection _), "The server does not report the host's client as its own.");
        }

        /// <summary>
        /// A host that kicks its own client with a reason delivers the reason before the client's link drops, keeps its server running,
        /// and pairs its client again when it rejoins.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Host_KicksOwnClientWithAReason_ClientReceivesTheReasonAndRejoins()
        {
            UnityCoreManager hostCoreManager = NewPeer("UdpHost", ProbeFreeUdpPort(), serverAddress: null, out UnityTransportManager hostTransportManager);

            yield return WaitForTask(hostTransportManager.StartHostAsync());
            yield return WaitUntil(() => IsClientAuthenticated(hostCoreManager));

            UnityTransportSockets unityTransportSockets = (UnityTransportSockets)hostTransportManager.Transports[0];
            Assert.IsTrue(TryGetOwnClientConnection(hostCoreManager, unityTransportSockets, out Connection ownClientConnection), "The server holds no own client to kick.");

            MessageManager hostMessageManager = hostCoreManager.CoreManager.MessageManager;
            hostMessageManager.RegisterMessageHandler<UnityTransportPlayTestKickNotice>(OnKickNoticeReceived);

            try
            {
                ownClientConnection.Kick(new UnityTransportPlayTestKickNotice { Reason = KickReason });

                yield return WaitUntil(() => !IsClientConnected(hostCoreManager));
            }
            finally
            {
                hostMessageManager.UnregisterMessageHandler<UnityTransportPlayTestKickNotice>(OnKickNoticeReceived);
            }

            Assert.IsFalse(IsClientConnected(hostCoreManager), "The kicked own client's link never dropped.");
            Assert.AreEqual(KickReason, _receivedKickReason, "The kick's reason did not reach the host's own client before its link dropped.");
            Assert.IsTrue(hostCoreManager.CoreManager.TransportManager.IsServerStarted, "The server stopped when it kicked its own client.");
            Assert.IsFalse(TryGetOwnClientConnection(hostCoreManager, unityTransportSockets, out Connection _), "The server still holds the own client it kicked.");

            yield return WaitForTask(hostTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(hostCoreManager));

            Assert.IsTrue(IsClientAuthenticated(hostCoreManager), "The host's own client never authenticated again after rejoining.");
            Assert.IsTrue(TryGetOwnClientConnection(hostCoreManager, unityTransportSockets, out Connection _), "The server does not report the rejoined client as its own.");
        }

        /// <summary>
        /// A client kicked with a reason receives the reason before its link drops.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_KickedWithAReason_ReceivesTheReasonBeforeTheDrop()
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager _);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client to kick.");

            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestKickNotice>(OnKickNoticeReceived);

            try
            {
                remoteClientConnection.Kick(new UnityTransportPlayTestKickNotice { Reason = KickReason });

                yield return WaitUntil(() => !IsClientConnected(clientCoreManager));
            }
            finally
            {
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestKickNotice>(OnKickNoticeReceived);
            }

            Assert.IsFalse(IsClientConnected(clientCoreManager), "The kicked client's link never dropped.");
            Assert.AreEqual(KickReason, _receivedKickReason, "The kick's reason did not reach the client before its link dropped.");

            yield return WaitUntil(() => !TryGetRemoteClientConnection(serverCoreManager, out Connection _));
            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server still holds the kicked client.");
        }

        /// <summary>
        /// A client the authenticator denies with a notice receives the reason before its link drops, and is never authenticated.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_DeniedByAuthenticator_ReceivesTheReasonBeforeTheDrop()
        {
            ushort port = ProbeFreeUdpPort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, serverAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());

            ServerManager serverManager = serverCoreManager.CoreManager.ServerManager;
            serverManager.SetAuthenticator(new UnityTransportPlayTestDenyingAuthenticator(serverManager, KickReason));

            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestDenyNotice>(OnDenyNoticeReceived);

            try
            {
                yield return WaitForTask(serverTransportManager.StartServerAsync());
                yield return WaitForTask(clientTransportManager.StartClientAsync());
                yield return WaitUntil(() => _receivedKickReason is not null && !IsClientConnected(clientCoreManager));
            }
            finally
            {
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestDenyNotice>(OnDenyNoticeReceived);
                serverManager.SetAuthenticator(null);
            }

            Assert.AreEqual(KickReason, _receivedKickReason, "The refusal's reason did not reach the client.");
            Assert.IsFalse(IsClientConnected(clientCoreManager), "The refused client's link never dropped.");
            Assert.IsFalse(IsClientAuthenticated(clientCoreManager), "The refused client was authenticated.");
        }

        /// <summary>
        /// A client the server turns away before the engine sees it, because the server is full or the filter says no, is never admitted
        /// or authenticated, and its link ends.
        /// </summary>
        /// <param name="isServerFull">True to refuse it because the host's own client fills the server, false to refuse it through the filter.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_RefusedBeforeAdmission_NeverReachesTheEngine([Values(false, true)] bool isServerFull)
        {
            ushort port = ProbeFreeUdpPort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, serverAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];

            if (isServerFull)
                serverSockets.SetMaximumConnections(1);
            else
                serverSockets.ConnectingClientFilter = OnConnectingClientFiltered;

            _watchedServerSockets = serverSockets;

            ServerManager serverManager = serverCoreManager.CoreManager.ServerManager;
            serverManager.ClientAuthenticated += OnRemoteClientAuthenticated;

            try
            {
                if (isServerFull)
                {
                    yield return WaitForTask(serverTransportManager.StartHostAsync());
                    yield return WaitUntil(() => IsClientAuthenticated(serverCoreManager));
                    Assert.IsTrue(IsClientAuthenticated(serverCoreManager), "The host's own client never authenticated, so the server is not full.");
                }
                else
                {
                    yield return WaitForTask(serverTransportManager.StartServerAsync());
                }

                yield return WaitForTask(clientTransportManager.StartClientAsync());
                yield return WaitSeconds(QuietWaitSeconds);
            }
            finally
            {
                serverManager.ClientAuthenticated -= OnRemoteClientAuthenticated;
            }

            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, serverSockets, out Connection _), "The server holds the refused client.");
            Assert.AreEqual(0, _remoteAuthenticatedCount, "The refused client was authenticated.");
            Assert.IsFalse(IsClientConnected(clientCoreManager), "The refused client's link never ended.");

            if (!isServerFull)
            {
                Assert.AreEqual(1, _filteredAddresses.Count, "The filter was not asked about the client exactly once.");
                StringAssert.StartsWith("127.0.0.1:", _filteredAddresses[0], "The filter was not given the client's address.");
            }
        }

        /// <summary>
        /// A client that disconnects is released by the server, and joins again on the same transport.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_DisconnectsAndRejoins_IsAdmittedAgain()
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager clientTransportManager);
            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The remote client never authenticated.");

            Transport clientTransport = clientTransportManager.Transports[0];

            yield return WaitForTask(clientTransport.DisconnectLocalConnectionAsync(Invoker.Client));
            yield return WaitUntil(() => !IsClientConnected(clientCoreManager) && !TryGetRemoteClientConnection(serverCoreManager, out Connection _));

            Assert.IsFalse(IsClientConnected(clientCoreManager), "The client was still connected after disconnecting.");
            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server still holds the client that disconnected.");

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(clientCoreManager) && TryGetRemoteClientConnection(serverCoreManager, out Connection _));

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client never authenticated again after rejoining.");
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server does not hold the rejoined client.");
        }

        /// <summary>
        /// A client with no address and no server of its own to join refuses to start.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Client_NoAddressAndNoServer_RefusesToStart()
        {
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", ProbeFreeUdpPort(), serverAddress: null, out UnityTransportManager clientTransportManager);

            LogAssert.Expect(LogType.Error, new Regex("No server to join"));

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitSeconds(1f);

            Assert.IsFalse(IsClientConnected(clientCoreManager), "A client with nothing to join was connected.");
            Assert.IsFalse(clientCoreManager.CoreManager.TransportManager.IsClientStarted, "A client with nothing to join was started.");
        }

        /// <summary>
        /// A client dialling a port nobody listens on gives up within its connecting timeout.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_NoServer_GivesUpWithinTheConnectingTimeout()
        {
            ushort port = ProbeFreeUdpPort();
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return WaitForTask(clientTransportManager.EnsureAddedAsync());

            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];
            clientSockets.Configuration.ConnectingTimeoutSeconds = 2;

            yield return WaitForTask(clientTransportManager.StartClientAsync());

            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetLocalClientConnection(out Connection clientConnection), "The client has no connection.");
            Assert.AreEqual(LocalConnectionState.Connecting, clientConnection.LocalState, "The client was not connecting.");

            float startSeconds = Time.realtimeSinceStartup;

            yield return WaitUntil(() => clientConnection.LocalState is LocalConnectionState.Disconnected);

            float elapsedSeconds = Time.realtimeSinceStartup - startSeconds;

            Assert.AreEqual(LocalConnectionState.Disconnected, clientConnection.LocalState, "The client never gave up.");
            Assert.That(elapsedSeconds, Is.InRange(1.5f, 5f), "The client gave up outside its connecting timeout.");
        }

        /// <summary>
        /// Logs the driver's sizes per pipeline and the largest packets the engine handed either peer.
        /// </summary>
        /// <param name="serverSockets">The server's transport.</param>
        /// <param name="clientSockets">The client's transport.</param>
        private static void LogMeasurements(UnityTransportSockets serverSockets, UnityTransportSockets clientSockets)
        {
            clientSockets.ClientSocket.TryMeasurePipeline(Channel.Reliable, out int reliableHeaderBytes, out int reliablePayloadBytes);
            clientSockets.ClientSocket.TryMeasurePipeline(Channel.Unreliable, out int unreliableHeaderBytes, out int unreliablePayloadBytes);

            Debug.Log($"UDP reliable pipeline: header [{reliableHeaderBytes}] bytes, payload [{reliablePayloadBytes}] bytes. Unreliable pipeline: header [{unreliableHeaderBytes}] bytes, payload [{unreliablePayloadBytes}] bytes. Engine transmission unit [{clientSockets.Configuration.MaximumTransmissionUnit}] bytes.");
            Debug.Log($"Largest packets: server reliable [{serverSockets.LargestReliablePacketBytes}], unreliable [{serverSockets.LargestUnreliablePacketBytes}]; client reliable [{clientSockets.LargestReliablePacketBytes}], unreliable [{clientSockets.LargestUnreliablePacketBytes}] bytes.");
        }

        /// <summary>
        /// Records the reason of a kick the client received.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestKickNotice">The notice.</param>
        private void OnKickNoticeReceived(in MessageContext messageContext, UnityTransportPlayTestKickNotice unityTransportPlayTestKickNotice) => _receivedKickReason = unityTransportPlayTestKickNotice.Reason;

        /// <summary>
        /// Records the reason of a refusal the client received.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestDenyNotice">The notice.</param>
        private void OnDenyNoticeReceived(in MessageContext messageContext, UnityTransportPlayTestDenyNotice unityTransportPlayTestDenyNotice) => _receivedKickReason = unityTransportPlayTestDenyNotice.Reason;

        /// <summary>
        /// Records the address of a client the filter was asked about, and refuses it.
        /// </summary>
        /// <param name="remoteAddress">Where the client connected from.</param>
        /// <returns><see langword="false"/>, always.</returns>
        private bool OnConnectingClientFiltered(string remoteAddress)
        {
            _filteredAddresses.Add(remoteAddress);

            return false;
        }

        /// <summary>
        /// Counts a client the server authenticated, unless it is the host's own.
        /// </summary>
        /// <param name="connection">The client.</param>
        private void OnRemoteClientAuthenticated(Connection connection)
        {
            if (!_watchedServerSockets.IsOwnClientConnection(connection))
                _remoteAuthenticatedCount++;
        }

        /// <summary>
        /// Records a text the server received.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestText">The message.</param>
        private void OnServerTextReceived(in MessageContext messageContext, UnityTransportPlayTestText unityTransportPlayTestText) => _serverReceivedTexts.Add(unityTransportPlayTestText.Text);

        /// <summary>
        /// Records a text the client received.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestText">The message.</param>
        private void OnClientTextReceived(in MessageContext messageContext, UnityTransportPlayTestText unityTransportPlayTestText) => _clientReceivedTexts.Add(unityTransportPlayTestText.Text);

        /// <summary>
        /// Starts a server peer listening on a loopback port, then a client peer that joins it by address, and waits for the join.
        /// </summary>
        /// <param name="serverCoreManager">The server peer.</param>
        /// <param name="clientCoreManager">The client peer.</param>
        /// <param name="clientTransportManager">The client peer's transport manager.</param>
        /// <returns>The coroutine driving the start.</returns>
        private IEnumerator StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager clientTransportManager)
        {
            ushort port = ProbeFreeUdpPort();

            serverCoreManager = NewPeer("UdpServer", port, serverAddress: null, out UnityTransportManager serverTransportManager);
            clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out clientTransportManager);

            return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);
        }

        /// <summary>
        /// Starts the server, then the client, and waits until the client is admitted.
        /// </summary>
        /// <param name="serverCoreManager">The server peer.</param>
        /// <param name="serverTransportManager">The server peer's transport manager.</param>
        /// <param name="clientCoreManager">The client peer.</param>
        /// <param name="clientTransportManager">The client peer's transport manager.</param>
        /// <returns>The coroutine driving the start.</returns>
        private static IEnumerator StartServerAndRemoteClient(UnityCoreManager serverCoreManager, UnityTransportManager serverTransportManager, UnityCoreManager clientCoreManager, UnityTransportManager clientTransportManager)
        {
            yield return WaitForTask(serverTransportManager.StartServerAsync());
            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server never started.");

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(clientCoreManager) && TryGetRemoteClientConnection(serverCoreManager, out Connection _));
        }

        /// <summary>
        /// Creates an active peer carrying a core manager, a transport manager and the test transport, owned by the case.
        /// </summary>
        /// <param name="objectName">The name of the object.</param>
        /// <param name="port">The port the server listens on.</param>
        /// <param name="serverAddress">The address the peer's client dials.</param>
        /// <param name="unityTransportManager">The peer's transport manager.</param>
        /// <returns>The peer's core manager.</returns>
        private UnityCoreManager NewPeer(string objectName, ushort port, string serverAddress, out UnityTransportManager unityTransportManager)
        {
            GameObject peerObject = new(objectName);
            peerObject.SetActive(false);
            _createdObjects.Add(peerObject);

            UnityCoreManager unityCoreManager = peerObject.AddComponent<UnityCoreManager>();
            unityTransportManager = peerObject.AddComponent<UnityTransportManager>();

            UnityTransportPlayTestTransport playTestTransport = peerObject.AddComponent<UnityTransportPlayTestTransport>();
            playTestTransport.Port = port;
            playTestTransport.ServerAddress = serverAddress;

            peerObject.SetActive(true);

            return unityCoreManager;
        }

        /// <summary>
        /// Returns whether a peer's local client is connected.
        /// </summary>
        /// <param name="unityCoreManager">The peer to ask.</param>
        /// <returns><see langword="true"/> while its client is connected.</returns>
        private static bool IsClientConnected(UnityCoreManager unityCoreManager) =>
            unityCoreManager.CoreManager.TransportManager.TryGetLocalClientConnection(out Connection localClientConnection) && localClientConnection.LocalState is LocalConnectionState.Connected;

        /// <summary>
        /// Returns whether a peer's local client is connected and authenticated.
        /// </summary>
        /// <param name="unityCoreManager">The peer to ask.</param>
        /// <returns><see langword="true"/> once its client is admitted.</returns>
        private static bool IsClientAuthenticated(UnityCoreManager unityCoreManager) =>
            unityCoreManager.CoreManager.TransportManager.TryGetLocalClientConnection(out Connection localClientConnection) && localClientConnection is { LocalState: LocalConnectionState.Connected, IsAuthenticated: true };

        /// <summary>
        /// Finds the server's connection for its own host client.
        /// </summary>
        /// <param name="serverCoreManager">The server peer.</param>
        /// <param name="unityTransportSockets">The server's transport.</param>
        /// <param name="ownClientConnection">The connection, when found.</param>
        /// <returns><see langword="true"/> when the server holds its own client.</returns>
        private static bool TryGetOwnClientConnection(UnityCoreManager serverCoreManager, UnityTransportSockets unityTransportSockets, out Connection ownClientConnection)
        {
            foreach (Connection connection in serverCoreManager.CoreManager.TransportManager.ActiveConnections)
            {
                if (!unityTransportSockets.IsOwnClientConnection(connection))
                    continue;

                ownClientConnection = connection;

                return true;
            }

            ownClientConnection = null;

            return false;
        }

        /// <summary>
        /// Finds a connection of the server's that is not its own client.
        /// </summary>
        /// <param name="serverCoreManager">The server peer.</param>
        /// <param name="unityTransportSockets">The server's transport.</param>
        /// <param name="remoteClientConnection">The connection, when found.</param>
        /// <returns><see langword="true"/> when the server holds a remote client.</returns>
        private static bool TryGetRemoteClientConnection(UnityCoreManager serverCoreManager, UnityTransportSockets unityTransportSockets, out Connection remoteClientConnection)
        {
            foreach (Connection connection in serverCoreManager.CoreManager.TransportManager.ActiveConnections)
            {
                if (unityTransportSockets.IsOwnClientConnection(connection))
                    continue;

                remoteClientConnection = connection;

                return true;
            }

            remoteClientConnection = null;

            return false;
        }

        /// <summary>
        /// Finds the server's connection for its one remote client.
        /// </summary>
        /// <param name="serverCoreManager">The server peer.</param>
        /// <param name="remoteClientConnection">The connection, when found.</param>
        /// <returns><see langword="true"/> when the server holds a client.</returns>
        private static bool TryGetRemoteClientConnection(UnityCoreManager serverCoreManager, out Connection remoteClientConnection)
        {
            foreach (Connection connection in serverCoreManager.CoreManager.TransportManager.ActiveConnections)
            {
                remoteClientConnection = connection;

                return true;
            }

            remoteClientConnection = null;

            return false;
        }

        /// <summary>
        /// Finds a UDP port free on the loopback.
        /// </summary>
        /// <returns>The port.</returns>
        private static ushort ProbeFreeUdpPort()
        {
            using (UdpClient probe = new(new IPEndPoint(IPAddress.Loopback, 0)))
                return (ushort)((IPEndPoint)probe.Client.LocalEndPoint).Port;
        }

        /// <summary>
        /// Waits for a transport Task, rethrowing its fault.
        /// </summary>
        /// <param name="task">The Task.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private static IEnumerator WaitForTask(Task task)
        {
            yield return WaitUntil(() => task.IsCompleted);

            if (task.IsFaulted)
                throw task.Exception;
            if (!task.IsCompleted)
                throw new TimeoutException($"A transport Task did not complete within {MaximumWaitSeconds} s.");
        }

        /// <summary>
        /// Waits a frame at a time for a fixed time.
        /// </summary>
        /// <param name="seconds">How long to wait, in seconds.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private static IEnumerator WaitSeconds(float seconds)
        {
            float deadlineSeconds = Time.realtimeSinceStartup + seconds;

            while (Time.realtimeSinceStartup < deadlineSeconds)
                yield return null;
        }

        /// <summary>
        /// Waits a frame at a time until a condition holds or <see cref="MaximumWaitSeconds"/> passes.
        /// </summary>
        /// <param name="condition">The condition.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private static IEnumerator WaitUntil(Func<bool> condition)
        {
            float deadlineSeconds = Time.realtimeSinceStartup + MaximumWaitSeconds;

            while (!condition() && Time.realtimeSinceStartup < deadlineSeconds)
                yield return null;
        }
    }

    /// <summary>
    /// Refuses every client it is asked about, telling it why through a notice.
    /// </summary>
    public sealed class UnityTransportPlayTestDenyingAuthenticator : IClientAuthenticator
    {
        /// <summary>
        /// The server manager that refuses the clients.
        /// </summary>
        private readonly ServerManager _serverManager;
        /// <summary>
        /// The reason each refused client is given.
        /// </summary>
        private readonly string _reason;

        /// <summary>
        /// Creates an authenticator that refuses every client with a reason.
        /// </summary>
        /// <param name="serverManager">The server manager that refuses the clients.</param>
        /// <param name="reason">The reason each refused client is given.</param>
        public UnityTransportPlayTestDenyingAuthenticator(ServerManager serverManager, string reason)
        {
            _serverManager = serverManager;
            _reason = reason;
        }

        /// <inheritdoc/>
        public void OnClientConnecting(Connection connection) => _serverManager.DenyClient(connection, new UnityTransportPlayTestDenyNotice { Reason = _reason });
    }

    /// <summary>
    /// The reason a play mode test's server gives a client it kicks, which arrives before that client's link drops.
    /// </summary>
    [NetworkType]
    public struct UnityTransportPlayTestKickNotice : IMessage
    {
        /// <inheritdoc/>
        public bool IsAuthenticationRequired => true;

        /// <summary>
        /// The reason the server gave for the kick.
        /// </summary>
        public string Reason;
    }

    /// <summary>
    /// The reason a play mode test's server gives a client it refuses, which arrives before that client is authenticated.
    /// </summary>
    [NetworkType]
    public struct UnityTransportPlayTestDenyNotice : IMessage
    {
        /// <inheritdoc/>
        public bool IsAuthenticationRequired => false;

        /// <summary>
        /// The reason the server gave for the refusal.
        /// </summary>
        public string Reason;
    }

    /// <summary>
    /// A short text a play mode test's peers send each other.
    /// </summary>
    [NetworkType]
    public struct UnityTransportPlayTestText : IMessage
    {
        /// <inheritdoc/>
        public bool IsAuthenticationRequired => true;

        /// <summary>
        /// The text carried.
        /// </summary>
        public string Text;
    }
}
#endif
