#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CodeBoost.Performance;
using NUnit.Framework;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Managers.Messages;
using Nucleus.Managers.NetworkLoop;
using Nucleus.Managers.Server;
using Nucleus.Managers.Transports;
using Nucleus.Packets;
using Nucleus.Serializers;
using Nucleus.Transports;
using Unity.Networking.Transport.Error;
using Unity.Networking.Transport.Relay;
using Unity.Networking.Transport.TLS;
using Unity.Networking.Transport.Utilities;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.TestTools;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;
using Object = UnityEngine.Object;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    /// <summary>
    /// Play mode coverage of <see cref="UnityTransportSockets"/> over UDP, WebSocket, secure links and Relay on the loopback: a server and
    /// remote clients in this process, each on its own driver, and host migration against a directory run in the editor.
    /// </summary>
    public partial class UnityTransportPlayTests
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
        /// The latency the simulation cases ask each peer to add to its sends, in milliseconds.
        /// </summary>
        private const int SimulatedLatencyMilliseconds = 400;
        /// <summary>
        /// The one way latency the resend case simulates, in milliseconds, which puts the round trip past Unity Transport's default resend cap of 200 ms.
        /// </summary>
        private const int ResendLatencyMilliseconds = 250;
        /// <summary>
        /// How long the resend case sends reliable messages, in seconds.
        /// </summary>
        private const float ResendTrafficSeconds = 2f;
        /// <summary>
        /// The most resends per reliable packet sent that the resend case allows.
        /// </summary>
        /// <remarks>
        /// Unity Transport times a resend by the round trip it measures, which is a little under what an acknowledgement takes, so even a
        /// healthy link resends about once per packet. Measured over a 500 ms round trip, Unity Transport's default 200 ms cap resends 2.5
        /// times per packet and this transport's cap 1.5 times, so the ceiling sits between the two.
        /// </remarks>
        private const float ResendShareCeiling = 2f;
        /// <summary>
        /// The most connections the queue capacity case lets its server hold.
        /// </summary>
        private const uint QueueCapacityMaximumConnections = 300;
        /// <summary>
        /// The share of the simulated latency a message must take at least, allowing for the clock's granularity.
        /// </summary>
        private const float LatencyFloorShare = 0.75f;
        /// <summary>
        /// The share of the simulated latency a message must take less than once the simulation is cleared on live drivers.
        /// </summary>
        private const float LatencyCeilingShare = 0.6f;
        /// <summary>
        /// The text of the unreliable message a case sends every frame.
        /// </summary>
        private const string TickText = "tick";
        /// <summary>
        /// The multiplier of the byte pattern a bytes message carries, so that a byte is its index times this plus the message's number.
        /// </summary>
        private const int BytePatternMultiplier = 31;
        /// <summary>
        /// How many reliable messages the burst case sends in one frame.
        /// </summary>
        private const int BurstMessageCount = 1000;
        /// <summary>
        /// How many bytes each message of the burst carries.
        /// </summary>
        private const int BurstMessageBytes = 1024;
        /// <summary>
        /// The most bytes the server accepts in one client packet in the packet limit case.
        /// </summary>
        private const uint PacketLimitBytes = 1024 * 1024;
        /// <summary>
        /// The size of a message under <see cref="PacketLimitBytes"/>, in bytes.
        /// </summary>
        private const int UnderLimitMessageBytes = 600 * 1024;
        /// <summary>
        /// The size of a message past <see cref="PacketLimitBytes"/>, in bytes.
        /// </summary>
        private const int OverLimitMessageBytes = 1536 * 1024;
        /// <summary>
        /// The cap on waiting reliable bytes in the queue cap case.
        /// </summary>
        private const int QueueCapBytes = 256 * 1024;
        /// <summary>
        /// The size of the message that passes <see cref="QueueCapBytes"/>, in bytes.
        /// </summary>
        private const int QueueOverCapMessageBytes = 1024 * 1024;
        /// <summary>
        /// The size of the message a client leaves in the middle of receiving, in bytes.
        /// </summary>
        private const int DisconnectTransferBytes = 8 * 1024 * 1024;
        /// <summary>
        /// How many frames the leaving client takes part in the transfer before it stops.
        /// </summary>
        private const int FramesBeforeDisconnect = 3;
        /// <summary>
        /// The size of the bulk world state, in bytes.
        /// </summary>
        private const int BulkMessageBytes = 50 * 1024 * 1024;
        /// <summary>
        /// How many bytes apart the bulk case checks the pattern.
        /// </summary>
        private const int BulkCheckStride = 4096;
        /// <summary>
        /// The longest the bulk case waits for the world state, in seconds.
        /// </summary>
        private const float BulkWaitSeconds = 240f;
        /// <summary>
        /// How many frames of traffic the allocation case runs before it measures, so every pool and collection the transport uses has grown to what the traffic needs.
        /// </summary>
        private const int WarmUpFrameCount = 200;
        /// <summary>
        /// How many frames of traffic the allocation case measures.
        /// </summary>
        private const int MeasuredFrameCount = 100;
        /// <summary>
        /// How many frames apart the allocation case sends a burst of reliable packets that queues behind the window.
        /// </summary>
        private const int BurstIntervalFrames = 10;
        /// <summary>
        /// The sizes of the messages the large message case sends each way, in bytes and in sending order.
        /// </summary>
        private static readonly int[] LargeMessageBytes = { 16, 4096, 1024 * 1024 + 7, 16 };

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
        /// The numbers of the bytes messages the server received, in arrival order.
        /// </summary>
        private readonly List<int> _serverReceivedSequences = new();
        /// <summary>
        /// The numbers of the bytes messages the client received, in arrival order.
        /// </summary>
        private readonly List<int> _clientReceivedSequences = new();
        /// <summary>
        /// The lengths of the bytes messages the server received, in arrival order.
        /// </summary>
        private readonly List<int> _serverReceivedLengths = new();
        /// <summary>
        /// The lengths of the bytes messages the client received, in arrival order.
        /// </summary>
        private readonly List<int> _clientReceivedLengths = new();
        /// <summary>
        /// The messages the application logged while a case listened, in order.
        /// </summary>
        private readonly List<string> _loggedTexts = new();
        /// <summary>
        /// The addresses the connecting-client filter was asked about, in order.
        /// </summary>
        private readonly List<string> _filteredAddresses = new();
        /// <summary>
        /// The reason the kicked or refused client received, or <see langword="null"/> before one arrives.
        /// </summary>
        private string _receivedKickReason;
        /// <summary>
        /// The reason the client's link went down, as the engine reported it, or <see langword="null"/> while none has.
        /// </summary>
        private string _clientDisconnectReason;
        /// <summary>
        /// The reason the server's last remote client departed, as the engine reported it, or <see langword="null"/> while none has.
        /// </summary>
        private string _remoteDepartureReason;
        /// <summary>
        /// How long the last measured message took to arrive, in seconds.
        /// </summary>
        private float _measuredSeconds;
        /// <summary>
        /// How many remote clients, never the host's own, the server has authenticated.
        /// </summary>
        private int _remoteAuthenticatedCount;
        /// <summary>
        /// How many bytes messages arrived with bytes that broke the pattern.
        /// </summary>
        private int _corruptedBytesMessageCount;
        /// <summary>
        /// The server's transport, which tells the host's own client from a remote one.
        /// </summary>
        private UnityTransportSockets _watchedServerSockets;
        /// <summary>
        /// The traffic the allocation case drives through the sockets, or <see langword="null"/> outside that case.
        /// </summary>
        private UnityTransportPlayTestTraffic _traffic;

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

            _traffic?.Release();
            _traffic = null;

            _createdObjects.Clear();
            _serverReceivedTexts.Clear();
            _clientReceivedTexts.Clear();
            _filteredAddresses.Clear();
            _loggedTexts.Clear();
            _receivedKickReason = null;
            _clientDisconnectReason = null;
            _remoteDepartureReason = null;
            _remoteAuthenticatedCount = 0;
            _corruptedBytesMessageCount = 0;
            _serverReceivedSequences.Clear();
            _clientReceivedSequences.Clear();
            _serverReceivedLengths.Clear();
            _clientReceivedLengths.Clear();
            _watchedServerSockets = null;
            _sendFailedCalls.Clear();
            _filteredPayloads.Clear();

            yield return null;

            // Stopped once the peers are gone, so a host migration peer hands its session on to a directory that still answers.
            StopDirectory();
        }

        /// <summary>
        /// A client connects to a server over UDP or WebSocket, plain or secure, a message crosses each way on both channels, and the
        /// client's disconnect reaches the server. The driver's header and payload sizes per pipeline, and the largest packets the engine
        /// sent, are logged, and the engine's transmission unit is what one reliable packet carries.
        /// </summary>
        /// <param name="addressing">The protocol both peers use.</param>
        /// <param name="isSecure">True to secure the link with DTLS or TLS, trusting the test certificate.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_ExchangesMessagesAndDisconnects([Values(UnityTransportAddressing.Udp, UnityTransportAddressing.WebSocket)] UnityTransportAddressing addressing, [Values(false, true)] bool isSecure)
        {
            string label = isSecure ? $"{addressing} secure" : $"{addressing}";
            string secureCommonName = isSecure ? UnityTransportPlayTestCertificate.CommonName : null;
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("Server", port, remoteAddress: null, addressing, secureCommonName, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("Client", port, $"127.0.0.1:{port}", addressing, secureCommonName, out UnityTransportManager clientTransportManager);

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
            LogMeasurements(label, serverSockets, clientSockets);

            Assert.IsTrue(clientSockets.ClientSocket.TryMeasurePipeline(Channel.Reliable, out int _, out int reliablePayloadBytes), "The client has no driver to measure.");
            Assert.AreEqual(reliablePayloadBytes, (int)clientSockets.Configuration.MaximumTransmissionUnit, "The engine's transmission unit is not what one reliable packet carries.");

            yield return WaitForTask(clientSockets.DisconnectLocalConnectionAsync(Invoker.Client));
            yield return WaitUntil(() => !TryGetRemoteClientConnection(serverCoreManager, out Connection _));

            Assert.IsFalse(IsClientConnected(clientCoreManager), "The client is still connected after stopping.");
            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server never heard the client leave.");
        }

        /// <summary>
        /// A host's own client joins its server in process, whichever protocols the server listens on, and is reported as the server's own client.
        /// </summary>
        /// <param name="addressing">How the host's server listens.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Host_OwnClient_JoinsInProcess([Values(UnityTransportAddressing.Udp, UnityTransportAddressing.WebSocket, UnityTransportAddressing.UdpAndWebSocket)] UnityTransportAddressing addressing)
        {
            UnityCoreManager hostCoreManager = NewPeer("Host", ProbeFreePort(), remoteAddress: null, addressing, secureCommonName: null, out UnityTransportManager hostTransportManager);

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
            UnityCoreManager hostCoreManager = NewPeer("UdpHost", ProbeFreePort(), remoteAddress: null, out UnityTransportManager hostTransportManager);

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
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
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
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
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
                Assert.AreEqual("127.0.0.1", _filteredAddresses[0], "The filter was not given the client's address without its port.");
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
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", ProbeFreePort(), remoteAddress: null, out UnityTransportManager clientTransportManager);

            LogAssert.Expect(LogType.Error, new Regex("No server to join"));

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitSeconds(1f);

            Assert.IsFalse(IsClientConnected(clientCoreManager), "A client with nothing to join was connected.");
            Assert.IsFalse(clientCoreManager.CoreManager.TransportManager.IsClientStarted, "A client with nothing to join was started.");
        }

        /// <summary>
        /// A client dialling a port nobody listens on gives up within its connecting timeout.
        /// </summary>
        /// <param name="addressing">The protocol the client dials.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_NoServer_GivesUpWithinTheConnectingTimeout([Values(UnityTransportAddressing.Udp, UnityTransportAddressing.WebSocket)] UnityTransportAddressing addressing)
        {
            ushort port = ProbeFreePort();
            UnityCoreManager clientCoreManager = NewPeer("Client", port, $"127.0.0.1:{port}", addressing, secureCommonName: null, out UnityTransportManager clientTransportManager);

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
            // A refused TCP connection ends a WebSocket attempt at once, ahead of the timeout.
            Assert.That(elapsedSeconds, Is.InRange(addressing is UnityTransportAddressing.Udp ? 1.5f : 0f, 5f), "The client gave up outside its connecting timeout.");
        }

        /// <summary>
        /// A server listening on UDP and WebSocket at one port number admits a client of each, both exchange messages with it, the
        /// engine's transmission unit is the smaller of the two protocols', a kick drops only the kicked client, and stopping the server
        /// drops the other.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator UdpAndWebSocket_OneClientOfEach_BothExchangeAndLeave()
        {
            ushort port = ProbeFreePort();
            string remoteAddress = $"127.0.0.1:{port}";
            UnityCoreManager serverCoreManager = NewPeer("DualServer", port, remoteAddress: null, UnityTransportAddressing.UdpAndWebSocket, secureCommonName: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager udpClientCoreManager = NewPeer("UdpClient", port, remoteAddress, UnityTransportAddressing.Udp, secureCommonName: null, out UnityTransportManager udpClientTransportManager);
            UnityCoreManager webSocketClientCoreManager = NewPeer("WebSocketClient", port, remoteAddress, UnityTransportAddressing.WebSocket, secureCommonName: null, out UnityTransportManager webSocketClientTransportManager);

            yield return WaitForTask(serverTransportManager.StartServerAsync());
            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server never started.");

            yield return WaitForTask(udpClientTransportManager.StartClientAsync());
            yield return WaitForTask(webSocketClientTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(udpClientCoreManager) && IsClientAuthenticated(webSocketClientCoreManager) && CountConnections(serverCoreManager) == 2);

            Assert.IsTrue(IsClientAuthenticated(udpClientCoreManager), "The UDP client never authenticated.");
            Assert.IsTrue(IsClientAuthenticated(webSocketClientCoreManager), "The WebSocket client never authenticated.");
            Assert.AreEqual(2, CountConnections(serverCoreManager), "The server does not hold both clients.");

            List<Connection> remoteClientConnections = new(serverCoreManager.CoreManager.TransportManager.ActiveConnections);
            Assert.IsTrue(udpClientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection udpServerConnection), "The UDP client holds no server connection.");
            Assert.IsTrue(webSocketClientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection webSocketServerConnection), "The WebSocket client holds no server connection.");

            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            MessageManager udpClientMessageManager = udpClientCoreManager.CoreManager.MessageManager;
            MessageManager webSocketClientMessageManager = webSocketClientCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
            udpClientMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);
            webSocketClientMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);

            try
            {
                udpServerConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ClientText });
                webSocketServerConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ClientText });

                foreach (Connection remoteClientConnection in remoteClientConnections)
                    remoteClientConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ServerText });

                yield return WaitUntil(() => _serverReceivedTexts.Count >= 2 && _clientReceivedTexts.Count >= 2);
            }
            finally
            {
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
                udpClientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);
                webSocketClientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);
            }

            Assert.AreEqual(2, _serverReceivedTexts.Count, "The server did not hear from both clients.");
            Assert.AreEqual(2, _clientReceivedTexts.Count, "The server did not reach both clients.");

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            UnityTransportSockets udpClientSockets = (UnityTransportSockets)udpClientTransportManager.Transports[0];
            UnityTransportSockets webSocketClientSockets = (UnityTransportSockets)webSocketClientTransportManager.Transports[0];
            ushort udpTransmissionUnit = udpClientSockets.Configuration.MaximumTransmissionUnit;
            ushort webSocketTransmissionUnit = webSocketClientSockets.Configuration.MaximumTransmissionUnit;

            Debug.Log($"MTU [UdpAndWebSocket] server transmission unit [{serverSockets.Configuration.MaximumTransmissionUnit}] bytes, UDP client [{udpTransmissionUnit}], WebSocket client [{webSocketTransmissionUnit}].");
            Assert.AreEqual(Math.Min(udpTransmissionUnit, webSocketTransmissionUnit), (int)serverSockets.Configuration.MaximumTransmissionUnit, "The server's transmission unit is not the smaller of its protocols'.");

            remoteClientConnections[0].Kick(new UnityTransportPlayTestKickNotice { Reason = KickReason });

            yield return WaitUntil(() => CountConnections(serverCoreManager) == 1 && IsClientConnected(udpClientCoreManager) != IsClientConnected(webSocketClientCoreManager));

            Assert.AreEqual(1, CountConnections(serverCoreManager), "The kick did not drop exactly one client.");
            Assert.AreNotEqual(IsClientConnected(udpClientCoreManager), IsClientConnected(webSocketClientCoreManager), "The kick did not leave exactly one client connected.");

            yield return WaitForTask(serverSockets.DisconnectLocalConnectionAsync(Invoker.Server));
            yield return WaitUntil(() => !IsClientConnected(udpClientCoreManager) && !IsClientConnected(webSocketClientCoreManager));

            Assert.IsFalse(IsClientConnected(udpClientCoreManager), "The UDP client survived the server stopping.");
            Assert.IsFalse(IsClientConnected(webSocketClientCoreManager), "The WebSocket client survived the server stopping.");
        }

        /// <summary>
        /// A secure client that expects another common name than the server's certificate carries is refused. Over WebSocket its link closes
        /// with an authentication failure; over UDP the DTLS handshake never completes, so its connecting attempts run out.
        /// </summary>
        /// <param name="addressing">The protocol both peers use.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Secure_WrongCommonName_ClientIsRefused([Values(UnityTransportAddressing.Udp, UnityTransportAddressing.WebSocket)] UnityTransportAddressing addressing)
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("Server", port, remoteAddress: null, addressing, UnityTransportPlayTestCertificate.CommonName, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("Client", port, $"127.0.0.1:{port}", addressing, UnityTransportPlayTestCertificate.WrongCommonName, out UnityTransportManager clientTransportManager);

            yield return WaitForTask(clientTransportManager.EnsureAddedAsync());

            ((UnityTransportSockets)clientTransportManager.Transports[0]).Configuration.ConnectingTimeoutSeconds = 3;

            // The driver logs its own errors on a failed handshake, which are not what the case asserts.
            LogAssert.ignoreFailingMessages = true;
            Application.logMessageReceived += OnLogMessageReceived;

            try
            {
                yield return WaitForTask(serverTransportManager.StartServerAsync());
                yield return WaitForTask(clientTransportManager.StartClientAsync());
                yield return WaitUntil(() => IsClientAuthenticated(clientCoreManager) || (clientCoreManager.CoreManager.TransportManager.TryGetLocalClientConnection(out Connection localClientConnection) && localClientConnection.LocalState is LocalConnectionState.Disconnected));
            }
            finally
            {
                Application.logMessageReceived -= OnLogMessageReceived;
                LogAssert.ignoreFailingMessages = false;
            }

            Assert.IsFalse(IsClientAuthenticated(clientCoreManager), "The client was authenticated by a server whose name it does not trust.");
            Assert.IsFalse(IsClientConnected(clientCoreManager), "The client connected to a server whose name it does not trust.");

            // A TLS client is told its handshake failed. A DTLS client only never hears an answer, so its attempts run out.
            string expectedReason = addressing is UnityTransportAddressing.Udp ? nameof(DisconnectReason.MaxConnectionAttempts) : nameof(DisconnectReason.AuthenticationFailure);

            Assert.IsTrue(_loggedTexts.Exists(text => text.Contains(expectedReason)), $"The client's close was not logged as [{expectedReason}].");
            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server admitted the refused client.");
        }

        /// <summary>
        /// A server whose certificate the driver cannot take, and a client whose certificate authority it cannot take, fail to start
        /// cleanly with a logged error and no leftover driver, and a valid start on the same transports then succeeds.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Secure_UnusableCertificate_FailsCleanlyAndAValidStartSucceeds()
        {
            ushort port = ProbeFreePort();
            string commonName = UnityTransportPlayTestCertificate.CommonName;
            UnityCoreManager serverCoreManager = NewPeer("Server", port, remoteAddress: null, UnityTransportAddressing.Udp, commonName, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("Client", port, $"127.0.0.1:{port}", UnityTransportAddressing.Udp, commonName, out UnityTransportManager clientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());
            yield return WaitForTask(clientTransportManager.EnsureAddedAsync());

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];

            // Longer than the driver's fixed PEM buffer, so creating the driver throws.
            string unusablePem = new('A', FixedPEMString.MaxLength + 1);

            serverSockets.ServerCertificatePem = unusablePem;
            LogAssert.Expect(LogType.Error, new Regex("The server driver could not be created"));

            yield return WaitForTask(serverTransportManager.StartServerAsync());

            Assert.IsFalse(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "A server with an unusable certificate was started.");
            Assert.IsFalse(serverSockets.ServerSocket.IsListening, "A failed start left the server listening.");

            serverSockets.ServerCertificatePem = UnityTransportPlayTestCertificate.CertificatePem;

            yield return WaitForTask(serverTransportManager.StartServerAsync());

            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "A valid start after a failed one did not start the server.");

            clientSockets.CaCertificatePem = unusablePem;
            LogAssert.Expect(LogType.Error, new Regex("The client driver could not be created"));

            yield return WaitForTask(clientTransportManager.StartClientAsync());

            Assert.IsFalse(IsClientConnected(clientCoreManager), "A client with an unusable certificate authority connected.");
            Assert.IsFalse(clientCoreManager.CoreManager.TransportManager.IsClientStarted, "A client with an unusable certificate authority was started.");

            clientSockets.CaCertificatePem = UnityTransportPlayTestCertificate.CertificatePem;

            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(clientCoreManager));

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "A valid start after a failed one did not connect the client.");
        }

        /// <summary>
        /// Relay mode without Relay data refuses to start, on a server and on a client, and the error names the field.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Relay_WithoutData_RefusesToStart()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("RelayServer", port, remoteAddress: null, UnityTransportAddressing.Relay, secureCommonName: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("RelayClient", port, remoteAddress: null, UnityTransportAddressing.Relay, secureCommonName: null, out UnityTransportManager clientTransportManager);

            LogAssert.Expect(LogType.Error, new Regex("The server cannot start under Relay.*RelayServerData"));
            LogAssert.Expect(LogType.Error, new Regex("The client cannot start under Relay.*RelayServerData"));

            yield return WaitForTask(serverTransportManager.StartServerAsync());
            yield return WaitForTask(clientTransportManager.StartClientAsync());
            yield return WaitSeconds(1f);

            Assert.IsFalse(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "A Relay server without data was started.");
            Assert.IsFalse(clientCoreManager.CoreManager.TransportManager.IsClientStarted, "A Relay client without data was started.");
        }

        /// <summary>
        /// A Relay server reports started at once, and stops with a logged reason when the Relay server never confirms the allocation.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Relay_FakeServer_StartsAndStopsWhenTheAllocationIsInvalid()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("RelayServer", port, remoteAddress: null, UnityTransportAddressing.Relay, secureCommonName: null, out UnityTransportManager serverTransportManager);
            serverCoreManager.GetComponent<UnityTransportPlayTestTransport>().RelayServerData = NewFakeRelayServerData(isWebSocket: false, port);

            LogAssert.Expect(LogType.Error, new Regex("Failed to establish connection with the Relay server"));
            LogAssert.Expect(LogType.Error, new Regex("The Relay allocation is invalid"));

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            serverSockets.Configuration.ConnectingTimeoutSeconds = 2;

            yield return WaitForTask(serverTransportManager.StartServerAsync());

            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The Relay server did not report started at once.");
            Debug.Log($"MTU [Relay UDP] server transmission unit [{serverSockets.Configuration.MaximumTransmissionUnit}] bytes.");

            float startSeconds = Time.realtimeSinceStartup;

            yield return WaitUntil(() => !serverCoreManager.CoreManager.TransportManager.IsServerStarted);

            float elapsedSeconds = Time.realtimeSinceStartup - startSeconds;

            Assert.IsFalse(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server kept running on an invalid allocation.");
            Assert.That(elapsedSeconds, Is.InRange(1f, 8f), "The server stopped outside the connecting timeout.");
        }

        /// <summary>
        /// Relay data that says WebSocket creates a WebSocket driver, without the driver's mismatch exception.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Relay_WebSocketData_CreatesAWebSocketDriver()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("RelayServer", port, remoteAddress: null, UnityTransportAddressing.Relay, secureCommonName: null, out UnityTransportManager serverTransportManager);
            serverCoreManager.GetComponent<UnityTransportPlayTestTransport>().RelayServerData = NewFakeRelayServerData(isWebSocket: true, port);

            yield return WaitForTask(serverTransportManager.StartServerAsync());

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];

            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The WebSocket Relay server did not start.");
            Assert.IsTrue(serverSockets.IsRelayWebSocket, "The Relay data was not read as WebSocket.");
            Debug.Log($"MTU [Relay WebSocket] server transmission unit [{serverSockets.Configuration.MaximumTransmissionUnit}] bytes.");

            yield return WaitForTask(serverSockets.DisconnectLocalConnectionAsync(Invoker.Server));

            Assert.IsFalse(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The WebSocket Relay server did not stop.");
        }

        /// <summary>
        /// A client dialling a Relay server that never answers gives up within its connecting timeout.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Relay_Client_FakeData_GivesUpWithinTheConnectingTimeout()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager clientCoreManager = NewPeer("RelayClient", port, remoteAddress: null, UnityTransportAddressing.Relay, secureCommonName: null, out UnityTransportManager clientTransportManager);
            clientCoreManager.GetComponent<UnityTransportPlayTestTransport>().RelayServerData = NewFakeRelayServerData(isWebSocket: false, port);

            LogAssert.Expect(LogType.Error, new Regex("Failed to establish connection with the Relay server"));
            LogAssert.Expect(LogType.Error, new Regex("The Relay allocation is invalid"));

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
            Assert.That(elapsedSeconds, Is.InRange(1.5f, 8f), "The client gave up outside its connecting timeout.");
        }

        /// <summary>
        /// Reliable messages from 16 bytes to past 1 MiB, sent both ways in one frame, arrive whole and in order, which takes more than one
        /// packet of the engine's transmission unit.
        /// </summary>
        /// <param name="addressing">The protocol the server listens on and the client dials.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_LargeReliableMessages_ArriveWholeAndInOrder([Values(UnityTransportAddressing.Udp, UnityTransportAddressing.WebSocket, UnityTransportAddressing.UdpAndWebSocket)] UnityTransportAddressing addressing)
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("Server", port, remoteAddress: null, addressing, secureCommonName: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("Client", port, $"127.0.0.1:{port}", addressing, secureCommonName: null, out UnityTransportManager clientTransportManager);

            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);

            try
            {
                for (int i = 0; i < LargeMessageBytes.Length; i++)
                {
                    serverConnection.SendMessage(Channel.Reliable, NewBytesMessage(i, LargeMessageBytes[i]));
                    remoteClientConnection.SendMessage(Channel.Reliable, NewBytesMessage(i, LargeMessageBytes[i]));
                }

                yield return WaitUntil(() => _serverReceivedSequences.Count >= LargeMessageBytes.Length && _clientReceivedSequences.Count >= LargeMessageBytes.Length);
            }
            finally
            {
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
            }

            int[] expectedSequences = { 0, 1, 2, 3 };

            CollectionAssert.AreEqual(expectedSequences, _serverReceivedSequences, "The server did not receive the client's messages in order.");
            CollectionAssert.AreEqual(expectedSequences, _clientReceivedSequences, "The client did not receive the server's messages in order.");
            CollectionAssert.AreEqual(LargeMessageBytes, _serverReceivedLengths, "A message of the client's did not arrive whole.");
            CollectionAssert.AreEqual(LargeMessageBytes, _clientReceivedLengths, "A message of the server's did not arrive whole.");
            Assert.AreEqual(0, _corruptedBytesMessageCount, "A message arrived with wrong bytes.");

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];

            Assert.Greater(serverSockets.LargestReliablePacketBytes, (int)serverSockets.Configuration.MaximumTransmissionUnit, "The server never sent a reliable packet that needed splitting.");
            Assert.Greater(clientSockets.LargestReliablePacketBytes, (int)clientSockets.Configuration.MaximumTransmissionUnit, "The client never sent a reliable packet that needed splitting.");
        }

        /// <summary>
        /// A thousand reliable messages sent in one frame, far past the reliable window, all arrive in order while the link stays up and
        /// unreliable state keeps flowing.
        /// </summary>
        /// <param name="isClientSending">True to send from the client to the server, false to send from the server to the client.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_ReliableBurstPastTheWindow_ArrivesInOrder([Values(false, true)] bool isClientSending)
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager clientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            UnityCoreManager receiverCoreManager = isClientSending ? serverCoreManager : clientCoreManager;
            Connection senderConnection = isClientSending ? serverConnection : remoteClientConnection;
            UnityTransportSockets senderSockets = (UnityTransportSockets)(isClientSending ? clientTransportManager : serverCoreManager.GetComponent<UnityTransportManager>()).Transports[0];
            List<int> receivedSequences = isClientSending ? _serverReceivedSequences : _clientReceivedSequences;
            List<string> receivedTexts = isClientSending ? _serverReceivedTexts : _clientReceivedTexts;

            MessageManager receiverMessageManager = receiverCoreManager.CoreManager.MessageManager;

            if (isClientSending)
            {
                receiverMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
                receiverMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
            }
            else
            {
                receiverMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
                receiverMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);
            }

            try
            {
                for (int i = 0; i < BurstMessageCount; i++)
                    senderConnection.SendMessage(Channel.Reliable, NewBytesMessage(i, BurstMessageBytes));

                yield return SendTicksUntil(senderConnection, () => receivedSequences.Count >= BurstMessageCount, MaximumWaitSeconds);
            }
            finally
            {
                if (isClientSending)
                {
                    receiverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
                    receiverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
                }
                else
                {
                    receiverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
                    receiverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);
                }
            }

            Assert.AreEqual(BurstMessageCount, receivedSequences.Count, "Not every message of the burst arrived.");

            for (int i = 0; i < receivedSequences.Count; i++)
            {
                if (receivedSequences[i] != i)
                    Assert.Fail($"The message at position [{i}] was number [{receivedSequences[i]}], so the burst arrived out of order.");
            }

            Assert.AreEqual(0, _corruptedBytesMessageCount, "A message arrived with wrong bytes.");
            Assert.IsTrue(IsClientConnected(clientCoreManager), "The link dropped during the burst.");
            Assert.GreaterOrEqual(receivedTexts.Count, 1, "No unreliable message arrived during the burst.");
            Assert.AreEqual(0, senderSockets.RefusedUnreliableSendCount, "The driver refused an unreliable send during the burst.");
        }

        /// <summary>
        /// A reliable packet under the server's packet limit arrives whole, and one past it gets the client disconnected with a logged warning
        /// while the server keeps running.
        /// </summary>
        /// <param name="isEngineLimit">True to leave the transport's limit unset and enable the engine's, which the transport then applies to pieces before joining them.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_SendsPacketPastTheLimit_IsDisconnected([Values(false, true)] bool isEngineLimit)
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager _);
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            // Read on every receive, so it applies to the running server.
            if (isEngineLimit)
            {
                ClientLimits clientLimits = serverCoreManager.CoreManager.ServerManager.ClientLimits;
                clientLimits.Enabled = true;
                clientLimits.MaximumPacketBytes = PacketLimitBytes;
                serverCoreManager.CoreManager.ServerManager.ClientLimits = clientLimits;
            }
            else
            {
                UnityTransportSockets serverSockets = (UnityTransportSockets)serverCoreManager.GetComponent<UnityTransportManager>().Transports[0];
                serverSockets.MaximumClientPacketBytes = PacketLimitBytes;
            }

            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
            LogAssert.Expect(LogType.Warning, new Regex("sent a packet larger than"));

            try
            {
                serverConnection.SendMessage(Channel.Reliable, NewBytesMessage(0, UnderLimitMessageBytes));

                yield return WaitUntil(() => _serverReceivedSequences.Count >= 1);
                Assert.AreEqual(1, _serverReceivedSequences.Count, "A split packet under the limit did not arrive.");
                Assert.AreEqual(UnderLimitMessageBytes, _serverReceivedLengths[0], "A split packet under the limit did not arrive whole.");

                serverConnection.SendMessage(Channel.Reliable, NewBytesMessage(1, OverLimitMessageBytes));

                yield return WaitUntil(() => !IsClientConnected(clientCoreManager) && !TryGetRemoteClientConnection(serverCoreManager, out Connection _));
            }
            finally
            {
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
            }

            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server still holds the client that went past the limit.");
            Assert.IsFalse(IsClientConnected(clientCoreManager), "The client's link never dropped after it went past the limit.");
            Assert.AreEqual(1, _serverReceivedSequences.Count, "The packet past the limit reached the server.");
            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server stopped when it dropped the client.");
        }

        /// <summary>
        /// A sender whose waiting reliable bytes pass the cap has its link closed with a logged reason, on both peers, and its server keeps running.
        /// </summary>
        /// <param name="isClientSending">True for a client that sends too much to the server, false for a server that sends too much to a client.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator ReliableQueuePastTheCap_ClosesTheLinkWithALoggedReason([Values(false, true)] bool isClientSending)
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager clientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            UnityTransportSockets senderSockets = (UnityTransportSockets)(isClientSending ? clientTransportManager : serverCoreManager.GetComponent<UnityTransportManager>()).Transports[0];
            Connection senderConnection = isClientSending ? serverConnection : remoteClientConnection;
            senderSockets.MaximumQueuedReliableBytes = QueueCapBytes;

            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
            LogAssert.Expect(LogType.Error, new Regex("past the cap"));

            try
            {
                senderConnection.SendMessage(Channel.Reliable, NewBytesMessage(0, QueueOverCapMessageBytes));

                yield return WaitUntil(() => !IsClientConnected(clientCoreManager) && !TryGetRemoteClientConnection(serverCoreManager, out Connection _));
            }
            finally
            {
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnServerBytesReceived);
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
            }

            Assert.IsFalse(IsClientConnected(clientCoreManager), "The client's link never dropped.");
            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server still holds the client whose link was closed.");
            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server stopped when a link was closed.");
        }

        /// <summary>
        /// A client that leaves while the server is still sending it a large reliable message is released without an error, and the next client
        /// joins and exchanges a message.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_DisconnectsMidTransfer_ServerReleasesItAndServesTheNext()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager firstClientCoreManager = NewPeer("UdpFirstClient", port, $"127.0.0.1:{port}", out UnityTransportManager firstClientTransportManager);
            UnityCoreManager secondClientCoreManager = NewPeer("UdpSecondClient", port, $"127.0.0.1:{port}", out UnityTransportManager secondClientTransportManager);

            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, firstClientCoreManager, firstClientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection firstRemoteClientConnection), "The server holds no remote client.");

            MessageManager firstClientMessageManager = firstClientCoreManager.CoreManager.MessageManager;
            firstClientMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);

            try
            {
                firstRemoteClientConnection.SendMessage(Channel.Reliable, NewBytesMessage(0, DisconnectTransferBytes));

                for (int i = 0; i < FramesBeforeDisconnect; i++)
                    yield return null;

                yield return WaitForTask(firstClientTransportManager.Transports[0].DisconnectLocalConnectionAsync(Invoker.Client));
                yield return WaitUntil(() => !TryGetRemoteClientConnection(serverCoreManager, out Connection _));
            }
            finally
            {
                firstClientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBytesReceived);
            }

            Assert.IsFalse(TryGetRemoteClientConnection(serverCoreManager, out Connection _), "The server still holds the client that left mid transfer.");
            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server stopped when a client left.");

            yield return WaitForTask(secondClientTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(secondClientCoreManager) && TryGetRemoteClientConnection(serverCoreManager, out Connection _));

            Assert.IsTrue(IsClientAuthenticated(secondClientCoreManager), "The second client never authenticated.");
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection secondRemoteClientConnection), "The server does not hold the second client.");
            Assert.IsTrue(secondClientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection secondServerConnection), "The second client holds no server connection.");

            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            MessageManager secondClientMessageManager = secondClientCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
            secondClientMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);

            try
            {
                secondServerConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ClientText });
                secondRemoteClientConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ServerText });

                yield return WaitUntil(() => _serverReceivedTexts.Count >= 1 && _clientReceivedTexts.Count >= 1);
            }
            finally
            {
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
                secondClientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);
            }

            CollectionAssert.AreEqual(new[] { ClientText }, _serverReceivedTexts, "The server did not hear the second client.");
            CollectionAssert.AreEqual(new[] { ServerText }, _clientReceivedTexts, "The second client did not hear the server.");
        }

        /// <summary>
        /// A client is sent a 50 MiB reliable world state at once, and it arrives whole while unreliable messages keep arriving.
        /// </summary>
        /// <param name="addressing">The protocol both peers use.</param>
        /// <returns>The coroutine driving the case.</returns>
        /// <remarks>Explicit, since it moves 50 MiB. It logs the seconds to arrive, the frames it took, the reliable window and the peak managed memory of both peers, which share this process.</remarks>
        [UnityTest]
        [Explicit]
        [Timeout(300000)]
        public IEnumerator RemoteClient_IsSentABulkWorldState_ArrivesWholeWhileStateFlows([Values(UnityTransportAddressing.Udp, UnityTransportAddressing.WebSocket)] UnityTransportAddressing addressing)
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("Server", port, remoteAddress: null, addressing, secureCommonName: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("Client", port, $"127.0.0.1:{port}", addressing, secureCommonName: null, out UnityTransportManager clientTransportManager);

            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            MessageManager clientMessageManager = clientCoreManager.CoreManager.MessageManager;
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBulkReceived);
            clientMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);

            byte[] bulkBytes = new byte[BulkMessageBytes];

            for (int i = 0; i < bulkBytes.Length; i++)
                bulkBytes[i] = (byte)(i * BytePatternMultiplier);

            long baselineMemoryBytes = GC.GetTotalMemory(forceFullCollection: true);
            long peakMemoryBytes = baselineMemoryBytes;
            int tickCountBeforeArrival = 0;
            int frameCount = 0;
            float startSeconds = Time.realtimeSinceStartup;

            try
            {
                remoteClientConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestBytes { Sequence = 0, Bytes = new(bulkBytes) });

                float deadlineSeconds = startSeconds + BulkWaitSeconds;

                while (_clientReceivedSequences.Count == 0 && IsClientConnected(clientCoreManager) && Time.realtimeSinceStartup < deadlineSeconds)
                {
                    remoteClientConnection.SendMessage(Channel.Unreliable, new UnityTransportPlayTestText { Text = TickText });

                    peakMemoryBytes = Math.Max(peakMemoryBytes, GC.GetTotalMemory(forceFullCollection: false));
                    frameCount++;
                    tickCountBeforeArrival = _clientReceivedTexts.Count;

                    yield return null;
                }
            }
            finally
            {
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestBytes>(OnClientBulkReceived);
                clientMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnClientTextReceived);
            }

            float arrivalSeconds = Time.realtimeSinceStartup - startSeconds;
            Debug.Log($"[{nameof(UnityTransportPlayTests)}] bulk world state over [{addressing}]: [{(_clientReceivedLengths.Count > 0 ? _clientReceivedLengths[0] : 0)}] bytes in [{arrivalSeconds:F2}] s over [{frameCount}] frames, reliable window [{UnityTransportSockets.ReliableWindowSize}], peak managed memory [{(peakMemoryBytes - baselineMemoryBytes) / (1024 * 1024)}] MiB over the baseline, [{tickCountBeforeArrival}] unreliable messages received during the transfer, refused unreliable [{serverSockets.RefusedUnreliableSendCount}].");

            Assert.AreEqual(1, _clientReceivedSequences.Count, "The world state did not arrive.");
            Assert.AreEqual(BulkMessageBytes, _clientReceivedLengths[0], "The world state did not arrive whole.");
            Assert.AreEqual(0, _corruptedBytesMessageCount, "The world state arrived with wrong bytes.");
            Assert.IsTrue(IsClientConnected(clientCoreManager), "The client's link dropped during the transfer.");
            Assert.Greater(tickCountBeforeArrival, 0, "No unreliable message reached the client during the transfer.");
            Assert.AreEqual(0, serverSockets.RefusedUnreliableSendCount, "The driver refused an unreliable send during the transfer.");
        }

        /// <summary>
        /// Once warm, the transport's receive, send and flush allocate no managed memory over a UDP link that carries a small reliable,
        /// a small unreliable and a split reliable packet each frame both ways, plus bursts that queue behind the window and drain in
        /// later receives. Every reliable packet still arrives whole.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        /// <remarks>
        /// Both peers' network loops are paused once the client is admitted, and the case drives the sockets itself with raw bytes, so the
        /// engine's serializing is never measured. Warm-up bursts are twice as deep as measured ones, and a measured burst starts only from
        /// empty send queues, so a measured frame never needs more from a pool or queue than warm-up gave it.
        /// </remarks>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_SteadyTrafficOnceWarm_TransportAllocatesNothing()
        {
            yield return StartServerAndRemoteClient(out UnityCoreManager serverCoreManager, out UnityCoreManager clientCoreManager, out UnityTransportManager clientTransportManager);
            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverCoreManager.GetComponent<UnityTransportManager>().Transports[0];
            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];
            Assert.IsTrue(clientSockets.ClientSocket.TryMeasurePipeline(Channel.Reliable, out int _, out int reliablePayloadBytes), "The client has no driver to measure.");
            Assert.Greater(CountAllocations(Allocate), 0, "The measurement does not detect allocations in this player.");

            PauseNetworkLoop(serverCoreManager);
            PauseNetworkLoop(clientCoreManager);

            _traffic = new(serverSockets.ServerSocket, remoteClientConnection, clientSockets.ClientSocket, serverConnection, reliablePayloadBytes);

            // In the engine's order: receive, then send, then flush.
            for (int frame = 0; frame < WarmUpFrameCount; frame++)
            {
                _traffic.Receive();
                _traffic.ReturnReceivedPackets();
                _traffic.Send();

                if (frame % BurstIntervalFrames == 0)
                {
                    _traffic.SendBurst();
                    _traffic.SendBurst();
                }

                _traffic.Flush();

                yield return null;
            }

            yield return DrainTraffic(() => !_traffic.IsAnySendQueued);
            Assert.IsFalse(_traffic.IsAnySendQueued, "The warm-up backlog never drained.");

            TestDelegate receive = _traffic.Receive;
            TestDelegate send = _traffic.Send;
            TestDelegate sendBurst = _traffic.SendBurst;
            TestDelegate flush = _traffic.Flush;
            int serverQueuedReceiveCount = 0;
            int clientQueuedReceiveCount = 0;

            for (int frame = 0; frame < MeasuredFrameCount; frame++)
            {
                if (_traffic.IsServerSendQueued)
                    serverQueuedReceiveCount++;
                if (_traffic.IsClientSendQueued)
                    clientQueuedReceiveCount++;

                AssertAllocatesNothing(receive, "receiving", frame);
                _traffic.ReturnReceivedPackets();
                AssertAllocatesNothing(send, "sending", frame);

                if (frame % BurstIntervalFrames == 0 && !_traffic.IsAnySendQueued)
                    AssertAllocatesNothing(sendBurst, "sending a burst", frame);

                AssertAllocatesNothing(flush, "flushing", frame);

                yield return null;
            }

            Assert.Greater(serverQueuedReceiveCount, 0, "No measured receive on the server drained a queued reliable packet.");
            Assert.Greater(clientQueuedReceiveCount, 0, "No measured receive on the client drained a queued reliable packet.");

            yield return DrainTraffic(() => _traffic.IsEveryReliablePacketReceived);

            UnityTransportPlayTestTraffic.ReceivedPacketCounts serverReceived = _traffic.ServerReceived;
            UnityTransportPlayTestTraffic.ReceivedPacketCounts clientReceived = _traffic.ClientReceived;

            Assert.AreEqual(_traffic.SentSplitPacketCount, serverReceived.SplitPacketCount, "Not every split packet of the client's reached the server whole.");
            Assert.AreEqual(_traffic.SentSplitPacketCount, clientReceived.SplitPacketCount, "Not every split packet of the server's reached the client whole.");
            Assert.AreEqual(_traffic.SentSmallPacketCount, serverReceived.SmallReliablePacketCount, "Not every small reliable packet of the client's reached the server.");
            Assert.AreEqual(_traffic.SentSmallPacketCount, clientReceived.SmallReliablePacketCount, "Not every small reliable packet of the server's reached the client.");
            Assert.Greater(serverReceived.UnreliablePacketCount, 0, "No unreliable packet of the client's reached the server.");
            Assert.Greater(clientReceived.UnreliablePacketCount, 0, "No unreliable packet of the server's reached the client.");
            Assert.AreEqual(0, serverSockets.RefusedUnreliableSendCount, "The server's driver refused an unreliable send.");
            Assert.AreEqual(0, clientSockets.RefusedUnreliableSendCount, "The client's driver refused an unreliable send.");
            Assert.IsTrue(IsClientConnected(clientCoreManager), "The link dropped during the traffic.");
        }

        /// <summary>
        /// Conditions set before a start put the simulator in both peers' drivers: a message from the client takes at least the latency to reach the server.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_SimulatedLatencySetBeforeStart_DelaysMessagesByAtLeastTheLatency()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return EnableSimulatedLatency(serverTransportManager);
            yield return EnableSimulatedLatency(clientTransportManager);
            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client never authenticated through the simulated link.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            yield return MeasureClientMessage(serverCoreManager, serverConnection);

            Assert.AreEqual(1, _serverReceivedTexts.Count, "The message never reached the server.");
            Assert.GreaterOrEqual(_measuredSeconds, SimulatedLatencyMilliseconds / 1000f * LatencyFloorShare, "The message arrived sooner than the simulated latency allows.");
        }

        /// <summary>
        /// Conditions cleared on drivers that carry the simulator take effect at once: the next message is no longer delayed.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_SimulatedLatencyClearedWhileConnected_StopsDelayingMessages()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return EnableSimulatedLatency(serverTransportManager);
            yield return EnableSimulatedLatency(clientTransportManager);
            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client never authenticated through the simulated link.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            ((UnityTransportSockets)serverTransportManager.Transports[0]).SetNetworkConditions(networkConditions: null);
            ((UnityTransportSockets)clientTransportManager.Transports[0]).SetNetworkConditions(networkConditions: null);

            yield return MeasureClientMessage(serverCoreManager, serverConnection);

            Assert.AreEqual(1, _serverReceivedTexts.Count, "The message never reached the server.");
            Assert.Less(_measuredSeconds, SimulatedLatencyMilliseconds / 1000f * LatencyCeilingShare, "The message was still delayed after the conditions were cleared.");
        }

        /// <summary>
        /// Conditions set on drivers created without the simulator cannot apply, so the transport warns that they wait for the next start.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator SimulatedLatencySetOnPlainDrivers_WarnsThatItAppliesFromTheNextStart()
        {
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", ProbeFreePort(), remoteAddress: null, out UnityTransportManager serverTransportManager);

            yield return WaitForTask(serverTransportManager.StartServerAsync());

            LogAssert.Expect(LogType.Warning, new Regex("created without simulated network conditions"));
            ((UnityTransportSockets)serverTransportManager.Transports[0]).SetNetworkConditions(new NetworkConditions { LatencyMilliseconds = SimulatedLatencyMilliseconds });

            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server stopped.");
        }

        /// <summary>
        /// A reliable stream over a round trip longer than Unity Transport's default resend cap is not resent wholesale every 200 ms: the
        /// transport's own cap leaves the acknowledgements time to arrive.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_ReliableStreamOverALongRoundTrip_IsResentRarely()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return EnableSimulatedLatency(serverTransportManager, ResendLatencyMilliseconds);
            yield return EnableSimulatedLatency(clientTransportManager, ResendLatencyMilliseconds);
            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client never authenticated through the simulated link.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");

            UnityTransportClientSocket clientSocket = ((UnityTransportSockets)clientTransportManager.Transports[0]).ClientSocket;
            Assert.IsTrue(clientSocket.TryGetLinkStatus(out UnityTransportLinkStatus startStatus), "The client has no link to read.");

            float deadlineSeconds = Time.realtimeSinceStartup + ResendTrafficSeconds;

            while (Time.realtimeSinceStartup < deadlineSeconds)
            {
                serverConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ClientText });

                yield return null;
            }

            // The acknowledgements of the last packets are still on their way, which a resend would not wait for.
            yield return WaitSeconds(ResendLatencyMilliseconds * 3f / 1000f);

            Assert.IsTrue(clientSocket.TryGetLinkStatus(out UnityTransportLinkStatus endStatus), "The client's link was lost.");

            uint packetsSent = endStatus.ReliablePacketsSent - startStatus.ReliablePacketsSent;
            uint packetsResent = endStatus.ReliablePacketsResent - startStatus.ReliablePacketsResent;

            Debug.Log($"Resend [{ResendLatencyMilliseconds}] ms each way: [{packetsResent}] of [{packetsSent}] reliable packets were resent.");
            Assert.Greater(packetsSent, 0, "The client sent nothing.");
            Assert.LessOrEqual(packetsResent, packetsSent * ResendShareCeiling, "The reliable window was resent far more than its round trip calls for.");
        }

        /// <summary>
        /// A server that stops gives the client a reason for its link going down, and a client the server hears nothing from for the
        /// connected timeout gives both ends one.
        /// </summary>
        /// <param name="isTimeout">True to cut the client's sends so both ends time out, false for the server to stop.</param>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator RemoteClient_LinkClosedByTheOtherEndOrATimeout_GivesTheGameAReason([Values(false, true)] bool isTimeout)
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            // The simulator layer is what lets the case cut the client's sends later.
            yield return EnableSimulatedLatency(serverTransportManager, 1);
            yield return EnableSimulatedLatency(clientTransportManager, 1);

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];
            serverSockets.Configuration.ConnectedTimeoutSeconds = 1;
            clientSockets.Configuration.ConnectedTimeoutSeconds = 1;

            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);

            Assert.IsTrue(IsClientAuthenticated(clientCoreManager), "The client never authenticated.");

            TransportManager serverTransport = serverCoreManager.CoreManager.TransportManager;
            TransportManager clientTransport = clientCoreManager.CoreManager.TransportManager;
            serverTransport.ConnectionRemoteStateChanged += OnServerRemoteStateChanged;
            clientTransport.ConnectionLocalStateChanged += OnClientLocalStateChanged;

            try
            {
                if (isTimeout)
                    clientSockets.SetNetworkConditions(new NetworkConditions { LatencyMilliseconds = 1, PacketLossChance = 1f });
                else
                    yield return WaitForTask(serverSockets.DisconnectLocalConnectionAsync(Invoker.Server));

                yield return WaitUntil(() => _clientDisconnectReason is not null && (!isTimeout || _remoteDepartureReason is not null));
            }
            finally
            {
                serverTransport.ConnectionRemoteStateChanged -= OnServerRemoteStateChanged;
                clientTransport.ConnectionLocalStateChanged -= OnClientLocalStateChanged;
            }

            Assert.IsNotEmpty(_clientDisconnectReason, "The client's drop carried no reason.");

            if (isTimeout)
                Assert.IsNotEmpty(_remoteDepartureReason, "The server's departure carried no reason.");
        }

        /// <summary>
        /// A WebSocket client connects to a server on the same non-default path, and one on another path does not.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator WebSocket_NonDefaultPath_ConnectsOnlyOnAMatchingPath()
        {
            const string ServerPath = "/nucleus-test";

            ushort port = ProbeFreePort();
            string remoteAddress = $"127.0.0.1:{port}";
            UnityCoreManager serverCoreManager = NewPeer("WebSocketServer", port, remoteAddress: null, UnityTransportAddressing.WebSocket, secureCommonName: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager matchingClientCoreManager = NewPeer("MatchingClient", port, remoteAddress, UnityTransportAddressing.WebSocket, secureCommonName: null, out UnityTransportManager matchingClientTransportManager);
            UnityCoreManager otherClientCoreManager = NewPeer("OtherClient", port, remoteAddress, UnityTransportAddressing.WebSocket, secureCommonName: null, out UnityTransportManager otherClientTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());
            yield return WaitForTask(matchingClientTransportManager.EnsureAddedAsync());
            yield return WaitForTask(otherClientTransportManager.EnsureAddedAsync());

            ((UnityTransportSockets)serverTransportManager.Transports[0]).WebSocketPath = ServerPath;
            ((UnityTransportSockets)matchingClientTransportManager.Transports[0]).WebSocketPath = ServerPath;
            ((UnityTransportSockets)otherClientTransportManager.Transports[0]).WebSocketPath = "/elsewhere";

            yield return WaitForTask(serverTransportManager.StartServerAsync());
            yield return WaitForTask(otherClientTransportManager.StartClientAsync());
            yield return WaitSeconds(QuietWaitSeconds);

            Assert.IsFalse(IsClientAuthenticated(otherClientCoreManager), "A client on another path was admitted.");
            Assert.AreEqual(0, CountConnections(serverCoreManager), "The server holds a client on another path.");

            yield return WaitForTask(matchingClientTransportManager.StartClientAsync());
            yield return WaitUntil(() => IsClientAuthenticated(matchingClientCoreManager));

            Assert.IsTrue(IsClientAuthenticated(matchingClientCoreManager), "A client on the matching path never authenticated.");
            Assert.AreEqual(1, CountConnections(serverCoreManager), "The server does not hold the client on its path.");
        }

        /// <summary>
        /// A server's driver queues grow with its connection limit, never below the client's, and its send queue shares half of them
        /// with a flush's reliable pieces.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Server_MaximumConnections_SizesTheQueues()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);

            yield return WaitForTask(serverTransportManager.EnsureAddedAsync());

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            serverSockets.SetMaximumConnections(QueueCapacityMaximumConnections);

            Assert.AreEqual(1200, serverSockets.GetQueueCapacity(isServer: true), "The server's queues are not four packets per connection.");
            Assert.AreEqual(512, serverSockets.GetQueueCapacity(isServer: false), "The client's queues grew with the server's limit.");

            serverSockets.SetMaximumConnections(10);

            Assert.AreEqual(512, serverSockets.GetQueueCapacity(isServer: true), "A small server went below the minimum.");

            serverSockets.SetMaximumConnections(QueueCapacityMaximumConnections);

            yield return WaitForTask(serverTransportManager.StartServerAsync());

            Assert.IsTrue(serverCoreManager.CoreManager.TransportManager.IsServerStarted, "The server never started.");
            Assert.AreEqual(600, UnityTransportPlayTestTraffic.GetSendQueue(serverSockets.ServerSocket).ReliablePiecesPerFlush, "A flush may not queue half of the server's send queue.");
        }

        /// <summary>
        /// The addressing launch argument reads a member name without regard to case, and text that names none is refused with an error and leaves the setting alone.
        /// </summary>
        [Test]
        public void AddressingArgument_ReadsAnyCaseAndRefusesBadText()
        {
            UnityTransportSockets unityTransportSockets = new();

            unityTransportSockets.ApplyCommandLineArguments(new CommandLineArguments(new[] { "game.exe", "-addressing", "websocket" }));
            Assert.AreEqual(UnityTransportAddressing.WebSocket, unityTransportSockets.Addressing);

            unityTransportSockets.ApplyCommandLineArguments(new CommandLineArguments(new[] { "--addressing=UDPANDWEBSOCKET" }));
            Assert.AreEqual(UnityTransportAddressing.UdpAndWebSocket, unityTransportSockets.Addressing);

            LogAssert.Expect(LogType.Error, new Regex("is not one of"));
            unityTransportSockets.ApplyCommandLineArguments(new CommandLineArguments(new[] { "-addressing", "carrier-pigeon" }));

            LogAssert.Expect(LogType.Error, new Regex("is not one of"));
            unityTransportSockets.ApplyCommandLineArguments(new CommandLineArguments(new[] { "-addressing", "9" }));

            Assert.AreEqual(UnityTransportAddressing.UdpAndWebSocket, unityTransportSockets.Addressing, "A refused value changed the setting.");
        }

        /// <summary>
        /// The component applies its serialized fields to the transport it adds, and forwards the properties a game sets at runtime.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator Component_AppliesItsFieldsToTheTransportAndForwardsRuntimeProperties()
        {
            ushort port = ProbeFreePort();
            GameObject peerObject = new("Component");
            peerObject.SetActive(false);
            _createdObjects.Add(peerObject);

            peerObject.AddComponent<UnityCoreManager>();
            UnityTransportManager unityTransportManager = peerObject.AddComponent<UnityTransportManager>();
            NucleusUnityTransport nucleusUnityTransport = peerObject.AddComponent<NucleusUnityTransport>();

            SetSerializedField(nucleusUnityTransport, "_port", port);
            SetSerializedField(nucleusUnityTransport, "_maximumConnections", 7u);
            SetSerializedField(nucleusUnityTransport, "_connectingTimeoutSeconds", (ushort)4);
            SetSerializedField(nucleusUnityTransport, "_idleTimeoutSeconds", (ushort)9);
            SetSerializedField(nucleusUnityTransport, "_maximumClientPacketBytes", 2048u);
            SetSerializedField(nucleusUnityTransport, "_serverCommonName", "example.test");
            SetSerializedField(nucleusUnityTransport, "_webSocketPath", "/game");
            nucleusUnityTransport.Addressing = UnityTransportAddressing.WebSocket;
            nucleusUnityTransport.BindAddress = UnityTransportSockets.LocalhostText;
            nucleusUnityTransport.RemoteAddress = "127.0.0.1:1234";

            peerObject.SetActive(true);

            yield return WaitForTask(unityTransportManager.StartServerAsync());

            UnityTransportSockets unityTransportSockets = (UnityTransportSockets)unityTransportManager.Transports[0];

            Assert.AreSame(unityTransportSockets, nucleusUnityTransport.Transport, "The component does not hold the transport it added.");
            Assert.AreEqual(port, unityTransportSockets.Configuration.Port);
            Assert.AreEqual(UnityTransportSockets.LocalhostText, unityTransportSockets.Configuration.BindAddress);
            Assert.AreEqual(4, (int)unityTransportSockets.Configuration.ConnectingTimeoutSeconds);
            Assert.AreEqual(9, (int)unityTransportSockets.Configuration.ConnectedTimeoutSeconds);
            Assert.AreEqual(7u, (uint)unityTransportSockets.ServerConfiguration.MaximumConnections);
            Assert.AreEqual(2048u, unityTransportSockets.MaximumClientPacketBytes);
            Assert.AreEqual("example.test", unityTransportSockets.ServerCommonName);
            Assert.AreEqual("/game", unityTransportSockets.WebSocketPath);
            Assert.AreEqual(UnityTransportAddressing.WebSocket, unityTransportSockets.Addressing);
            Assert.AreEqual("127.0.0.1:1234", unityTransportSockets.RemoteAddress);
            Assert.IsTrue(unityTransportSockets.ServerSocket.IsListening, "The server did not listen with the component's settings.");

            nucleusUnityTransport.Addressing = UnityTransportAddressing.Udp;
            nucleusUnityTransport.RemoteAddress = "127.0.0.1:4321";

            Assert.AreEqual(UnityTransportAddressing.Udp, unityTransportSockets.Addressing, "The addressing was not forwarded.");
            Assert.AreEqual("127.0.0.1:4321", unityTransportSockets.RemoteAddress, "The remote address was not forwarded.");
        }

        /// <summary>
        /// Adds a peer's transports, then has them simulate latency, before any of them starts.
        /// </summary>
        /// <param name="unityTransportManager">The peer's transport manager.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private static IEnumerator EnableSimulatedLatency(UnityTransportManager unityTransportManager) => EnableSimulatedLatency(unityTransportManager, SimulatedLatencyMilliseconds);

        /// <summary>
        /// Adds a peer's transports, then has them simulate a latency, before any of them starts.
        /// </summary>
        /// <param name="unityTransportManager">The peer's transport manager.</param>
        /// <param name="latencyMilliseconds">The latency to add to each send, in milliseconds.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private static IEnumerator EnableSimulatedLatency(UnityTransportManager unityTransportManager, uint latencyMilliseconds)
        {
            yield return WaitForTask(unityTransportManager.EnsureAddedAsync());

            unityTransportManager.SetNetworkConditions(new NetworkConditions { LatencyMilliseconds = latencyMilliseconds });
        }

        /// <summary>
        /// Sends one reliable message from the client to the server and records, in <see cref="_measuredSeconds"/>, how long it took to arrive.
        /// </summary>
        /// <param name="serverCoreManager">The server peer.</param>
        /// <param name="serverConnection">The client's connection to the server.</param>
        /// <returns>The coroutine driving the measurement.</returns>
        private IEnumerator MeasureClientMessage(UnityCoreManager serverCoreManager, Connection serverConnection)
        {
            int receivedCount = _serverReceivedTexts.Count;
            MessageManager serverMessageManager = serverCoreManager.CoreManager.MessageManager;
            serverMessageManager.RegisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);

            try
            {
                float startSeconds = Time.realtimeSinceStartup;

                serverConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ClientText });

                yield return WaitUntil(() => _serverReceivedTexts.Count > receivedCount);

                _measuredSeconds = Time.realtimeSinceStartup - startSeconds;
            }
            finally
            {
                serverMessageManager.UnregisterMessageHandler<UnityTransportPlayTestText>(OnServerTextReceived);
            }
        }

        /// <summary>
        /// Sets a private serialized field of a component, as the inspector would.
        /// </summary>
        /// <param name="component">The component.</param>
        /// <param name="fieldName">The field's name.</param>
        /// <param name="value">The value, of the field's type.</param>
        private static void SetSerializedField(Component component, string fieldName, object value) =>
            component.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(component, value);

        /// <summary>
        /// Builds a message whose bytes follow the pattern <see cref="IsBytesMessageIntact"/> checks.
        /// </summary>
        /// <param name="sequence">The message's number.</param>
        /// <param name="byteCount">How many bytes the message carries.</param>
        /// <returns>The message.</returns>
        private static UnityTransportPlayTestBytes NewBytesMessage(int sequence, int byteCount)
        {
            byte[] bytes = new byte[byteCount];

            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i * BytePatternMultiplier + sequence);

            return new UnityTransportPlayTestBytes { Sequence = sequence, Bytes = new(bytes) };
        }

        /// <summary>
        /// Returns whether a received message's bytes follow the pattern of <see cref="NewBytesMessage"/>.
        /// </summary>
        /// <param name="unityTransportPlayTestBytes">The message.</param>
        /// <param name="stride">How many bytes apart the checked bytes are, where one checks every byte. The last byte is always checked.</param>
        /// <returns><see langword="true"/> when every checked byte matches.</returns>
        private static bool IsBytesMessageIntact(in UnityTransportPlayTestBytes unityTransportPlayTestBytes, int stride)
        {
            ArraySegment<byte> bytes = unityTransportPlayTestBytes.Bytes;

            for (int i = 0; i < bytes.Count; i += stride)
            {
                if (bytes[i] != (byte)(i * BytePatternMultiplier + unityTransportPlayTestBytes.Sequence))
                    return false;
            }

            return bytes.Count == 0 || bytes[bytes.Count - 1] == (byte)((bytes.Count - 1) * BytePatternMultiplier + unityTransportPlayTestBytes.Sequence);
        }

        /// <summary>
        /// Sends an unreliable message every frame until a condition holds or the time runs out.
        /// </summary>
        /// <param name="senderConnection">The connection to send on.</param>
        /// <param name="isDone">The condition.</param>
        /// <param name="seconds">The longest to wait, in seconds.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private static IEnumerator SendTicksUntil(Connection senderConnection, Func<bool> isDone, float seconds)
        {
            float deadlineSeconds = Time.realtimeSinceStartup + seconds;

            while (!isDone() && Time.realtimeSinceStartup < deadlineSeconds)
            {
                senderConnection.SendMessage(Channel.Unreliable, new UnityTransportPlayTestText { Text = TickText });

                yield return null;
            }
        }

        /// <summary>
        /// Asserts that one section of the allocation case's traffic allocates no managed memory.
        /// </summary>
        /// <param name="section">The section, which this runs once.</param>
        /// <param name="sectionName">What the section does, as the failure names it.</param>
        /// <param name="frame">The measured frame, as the failure names it.</param>
        private static void AssertAllocatesNothing(TestDelegate section, string sectionName, int frame) =>
            Assert.AreEqual(0, CountAllocations(section), $"The transport allocated managed memory while {sectionName} in measured frame [{frame}].");

        /// <summary>
        /// Counts the managed allocations a section makes on the calling thread.
        /// </summary>
        /// <param name="section">The section, which this runs once.</param>
        /// <returns>How many allocation sample blocks the profiler recorded while the section ran.</returns>
        /// <remarks>
        /// This is <c>Is.AllocatingGCMemory</c> without its final step, which widens the recorder to every thread before it reads the count. Unity's
        /// own background threads allocate about twice a second, so a section that happened to run at that moment would be blamed for their
        /// allocations. Left filtered to the calling thread, the recorder counts only what the section itself allocates.
        /// </remarks>
        private static int CountAllocations(TestDelegate section)
        {
            Recorder recorder = Recorder.Get("GC.Alloc");

            // The recorder was created enabled, so it captured its own creation; disabling it flushes that out before the section runs.
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            recorder.enabled = true;

            try
            {
                section();
            }
            finally
            {
                recorder.enabled = false;
            }

            return recorder.sampleBlockCount;
        }

        /// <summary>
        /// Allocates one object, so the allocation case can check that its measurement detects allocations.
        /// </summary>
        private static void Allocate() => GC.KeepAlive(new object());

        /// <summary>
        /// Pauses a peer's network loop by disabling the component that drives it, so the engine no longer receives, sends or flushes.
        /// </summary>
        /// <param name="unityCoreManager">The peer.</param>
        private static void PauseNetworkLoop(UnityCoreManager unityCoreManager)
        {
            INetworkLoopStepProvider networkLoopStepProvider = unityCoreManager.GetComponentInChildren<INetworkLoopStepProvider>();
            Assert.IsNotNull(networkLoopStepProvider, "The peer has no network loop step provider to pause.");

            ((Behaviour)networkLoopStepProvider).enabled = false;
        }

        /// <summary>
        /// Receives and flushes the allocation case's traffic a frame at a time, sending nothing new, until a condition holds or
        /// <see cref="MaximumWaitSeconds"/> passes.
        /// </summary>
        /// <param name="isDone">The condition.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private IEnumerator DrainTraffic(Func<bool> isDone)
        {
            float deadlineSeconds = Time.realtimeSinceStartup + MaximumWaitSeconds;

            while (!isDone() && Time.realtimeSinceStartup < deadlineSeconds)
            {
                _traffic.Receive();
                _traffic.ReturnReceivedPackets();
                _traffic.Flush();

                yield return null;
            }
        }

        /// <summary>
        /// Records a bytes message the server received, and returns its array to the pool.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestBytes">The message.</param>
        private void OnServerBytesReceived(in MessageContext messageContext, UnityTransportPlayTestBytes unityTransportPlayTestBytes) =>
            RecordBytesMessage(messageContext, unityTransportPlayTestBytes, _serverReceivedSequences, _serverReceivedLengths, stride: 1);

        /// <summary>
        /// Records a bytes message the client received, and returns its array to the pool.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestBytes">The message.</param>
        private void OnClientBytesReceived(in MessageContext messageContext, UnityTransportPlayTestBytes unityTransportPlayTestBytes) =>
            RecordBytesMessage(messageContext, unityTransportPlayTestBytes, _clientReceivedSequences, _clientReceivedLengths, stride: 1);

        /// <summary>
        /// Records the bulk bytes message the client received, checking one byte in every <see cref="BulkCheckStride"/>, and returns its array to the pool.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestBytes">The message.</param>
        private void OnClientBulkReceived(in MessageContext messageContext, UnityTransportPlayTestBytes unityTransportPlayTestBytes) =>
            RecordBytesMessage(messageContext, unityTransportPlayTestBytes, _clientReceivedSequences, _clientReceivedLengths, BulkCheckStride);

        /// <summary>
        /// Records a received bytes message's number and length, counts it when its bytes are wrong, and returns its array to the pool.
        /// </summary>
        /// <param name="messageContext">The context the message arrived in.</param>
        /// <param name="unityTransportPlayTestBytes">The message.</param>
        /// <param name="receivedSequences">The numbers received so far, which this one is added to.</param>
        /// <param name="receivedLengths">The lengths received so far, which this one is added to.</param>
        /// <param name="stride">How many bytes apart the checked bytes are.</param>
        private void RecordBytesMessage(in MessageContext messageContext, in UnityTransportPlayTestBytes unityTransportPlayTestBytes, List<int> receivedSequences, List<int> receivedLengths, int stride)
        {
            if (!IsBytesMessageIntact(unityTransportPlayTestBytes, stride))
                _corruptedBytesMessageCount++;

            receivedSequences.Add(unityTransportPlayTestBytes.Sequence);
            receivedLengths.Add(unityTransportPlayTestBytes.Bytes.Count);

            if (messageContext.IsDeserialized && unityTransportPlayTestBytes.Bytes.Array is not null)
                TrackedArrayPool<byte>.Return(unityTransportPlayTestBytes.Bytes.Array, clearArray: false);
        }

        /// <summary>
        /// Builds Relay data that points at a loopback port nobody serves, with made-up bytes of the right lengths.
        /// </summary>
        /// <param name="isWebSocket">True for data that says the connection runs over WebSocket.</param>
        /// <param name="port">The loopback port the fake Relay server is said to listen on.</param>
        /// <returns>The data.</returns>
        private static RelayServerData NewFakeRelayServerData(bool isWebSocket, ushort port)
        {
            System.Random random = new(7);

            return new RelayServerData("127.0.0.1", port, NewNonZeroBytes(random, RelayAllocationId.k_Length), NewNonZeroBytes(random, RelayConnectionData.k_Length), NewNonZeroBytes(random, RelayConnectionData.k_Length), NewNonZeroBytes(random, RelayHMACKey.k_Length), isSecure: false, isWebSocket);
        }

        /// <summary>
        /// Fills an array with random bytes that are never zero.
        /// </summary>
        /// <param name="random">The source of the bytes.</param>
        /// <param name="length">How many bytes to make.</param>
        /// <returns>The bytes.</returns>
        private static byte[] NewNonZeroBytes(System.Random random, int length)
        {
            byte[] bytes = new byte[length];

            for (int i = 0; i < length; i++)
                bytes[i] = (byte)random.Next(1, 256);

            return bytes;
        }

        /// <summary>
        /// Counts the connections a server holds.
        /// </summary>
        /// <param name="serverCoreManager">The server peer.</param>
        /// <returns>How many connections are active.</returns>
        private static int CountConnections(UnityCoreManager serverCoreManager)
        {
            int connectionCount = 0;

            foreach (Connection _ in serverCoreManager.CoreManager.TransportManager.ActiveConnections)
                connectionCount++;

            return connectionCount;
        }

        /// <summary>
        /// Records a message the application logged.
        /// </summary>
        /// <param name="condition">The message.</param>
        /// <param name="stackTrace">The stack trace.</param>
        /// <param name="logType">The kind of message.</param>
        private void OnLogMessageReceived(string condition, string stackTrace, LogType logType) => _loggedTexts.Add(condition);

        /// <summary>
        /// Logs the driver's sizes per pipeline and the largest packets the engine handed either peer.
        /// </summary>
        /// <param name="label">The mode the sizes were measured in.</param>
        /// <param name="serverSockets">The server's transport.</param>
        /// <param name="clientSockets">The client's transport.</param>
        private static void LogMeasurements(string label, UnityTransportSockets serverSockets, UnityTransportSockets clientSockets)
        {
            clientSockets.ClientSocket.TryMeasurePipeline(Channel.Reliable, out int reliableHeaderBytes, out int reliablePayloadBytes);
            clientSockets.ClientSocket.TryMeasurePipeline(Channel.Unreliable, out int unreliableHeaderBytes, out int unreliablePayloadBytes);

            Debug.Log($"MTU [{label}] reliable pipeline: header [{reliableHeaderBytes}] bytes, payload [{reliablePayloadBytes}] bytes. Unreliable pipeline: header [{unreliableHeaderBytes}] bytes, payload [{unreliablePayloadBytes}] bytes. Engine transmission unit [{clientSockets.Configuration.MaximumTransmissionUnit}] bytes.");
            Debug.Log($"Largest packets: server reliable [{serverSockets.LargestReliablePacketBytes}], unreliable [{serverSockets.LargestUnreliablePacketBytes}]; client reliable [{clientSockets.LargestReliablePacketBytes}], unreliable [{clientSockets.LargestUnreliablePacketBytes}] bytes.");
        }

        /// <summary>
        /// Records the reason the local client's link went down.
        /// </summary>
        /// <param name="connectionStateChange">The change.</param>
        private void OnClientLocalStateChanged(ConnectionStateChange connectionStateChange)
        {
            if (connectionStateChange.Invoker is Invoker.Client && connectionStateChange.Connection.LocalState is LocalConnectionState.Disconnected)
                _clientDisconnectReason = connectionStateChange.DisconnectReason;
        }

        /// <summary>
        /// Records the reason a remote client departed the server.
        /// </summary>
        /// <param name="connectionStateChange">The change.</param>
        private void OnServerRemoteStateChanged(ConnectionStateChange connectionStateChange)
        {
            if (connectionStateChange.Connection.RemoteState is RemoteConnectionState.Disconnected)
                _remoteDepartureReason = connectionStateChange.DisconnectReason;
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
        /// <param name="connectPayload">The bytes the client sent with its request to connect.</param>
        /// <returns><see langword="false"/>, always.</returns>
        private bool OnConnectingClientFiltered(string remoteAddress, ReadOnlySpan<byte> connectPayload)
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
            ushort port = ProbeFreePort();

            serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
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
        /// <param name="remoteAddress">The address the peer's client dials.</param>
        /// <param name="unityTransportManager">The peer's transport manager.</param>
        /// <returns>The peer's core manager.</returns>
        private UnityCoreManager NewPeer(string objectName, ushort port, string remoteAddress, out UnityTransportManager unityTransportManager) =>
            NewPeer(objectName, port, remoteAddress, UnityTransportAddressing.Udp, secureCommonName: null, out unityTransportManager);

        /// <summary>
        /// Creates an active peer carrying a core manager, a transport manager and the test transport, owned by the case.
        /// </summary>
        /// <param name="objectName">The name of the object.</param>
        /// <param name="port">The port the server listens on.</param>
        /// <param name="remoteAddress">The address the peer's client dials.</param>
        /// <param name="addressing">How the peer's server listens and its client dials.</param>
        /// <param name="secureCommonName">The common name the peer's client expects, which also gives its server the test certificate, or <see langword="null"/> for a plain peer.</param>
        /// <param name="unityTransportManager">The peer's transport manager.</param>
        /// <returns>The peer's core manager.</returns>
        /// <remarks>The transport's settings are read when its manager first adds it, so a case may still change them on the transport component.</remarks>
        private UnityCoreManager NewPeer(string objectName, ushort port, string remoteAddress, UnityTransportAddressing addressing, string secureCommonName, out UnityTransportManager unityTransportManager)
        {
            GameObject peerObject = new(objectName);
            peerObject.SetActive(false);
            _createdObjects.Add(peerObject);

            UnityCoreManager unityCoreManager = peerObject.AddComponent<UnityCoreManager>();
            unityTransportManager = peerObject.AddComponent<UnityTransportManager>();

            UnityTransportPlayTestTransport playTestTransport = peerObject.AddComponent<UnityTransportPlayTestTransport>();
            playTestTransport.Port = port;
            playTestTransport.RemoteAddress = remoteAddress;
            playTestTransport.Addressing = addressing;

            if (secureCommonName is not null)
            {
                playTestTransport.ServerCertificatePem = UnityTransportPlayTestCertificate.CertificatePem;
                playTestTransport.ServerPrivateKeyPem = UnityTransportPlayTestCertificate.PrivateKeyPem;
                playTestTransport.ServerCommonName = secureCommonName;
                playTestTransport.CaCertificatePem = UnityTransportPlayTestCertificate.CertificatePem;
            }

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
        /// Finds a port free on the loopback for both UDP and TCP, since a server may listen on both at one port number.
        /// </summary>
        /// <returns>The port.</returns>
        private static ushort ProbeFreePort()
        {
            while (true)
            {
                using (UdpClient udpProbe = new(new IPEndPoint(IPAddress.Loopback, 0)))
                {
                    int port = ((IPEndPoint)udpProbe.Client.LocalEndPoint).Port;
                    TcpListener tcpProbe = new(IPAddress.Loopback, port);

                    try
                    {
                        tcpProbe.Start();

                        return (ushort)port;
                    }
                    catch (SocketException)
                    {
                    }
                    finally
                    {
                        tcpProbe.Stop();
                    }
                }
            }
        }

        /// <summary>
        /// Waits for a transport Task, rethrowing its fault.
        /// </summary>
        /// <param name="task">The Task.</param>
        /// <param name="seconds">The longest the wait runs, in seconds.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private static IEnumerator WaitForTask(Task task, float seconds = MaximumWaitSeconds)
        {
            yield return WaitUntil(() => task.IsCompleted, seconds);

            if (task.IsFaulted)
                throw task.Exception;
            if (!task.IsCompleted)
                throw new TimeoutException($"A transport Task did not complete within {seconds} s.");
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
        /// Waits a frame at a time until a condition holds or a time passes.
        /// </summary>
        /// <param name="condition">The condition.</param>
        /// <param name="seconds">The longest the wait runs, in seconds.</param>
        /// <returns>The coroutine driving the wait.</returns>
        private static IEnumerator WaitUntil(Func<bool> condition, float seconds = MaximumWaitSeconds)
        {
            float deadlineSeconds = Time.realtimeSinceStartup + seconds;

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
    /// Drives the server socket and the client socket of one live link directly with packets of raw bytes, so a case can measure the
    /// transport's own receiving, sending and flushing apart from the engine's.
    /// </summary>
    /// <remarks>
    /// Both peers' network loops must be paused, or the engine would read the raw packets as its own. The sockets' protected send and
    /// receive are bound once and every packet is built once. The packets' sender belongs to no CoreManager, so the engine returns each
    /// sent packet at once instead of queueing it for the paused loop to return.
    /// </remarks>
    internal sealed class UnityTransportPlayTestTraffic
    {
        /// <summary>
        /// What the server socket has received.
        /// </summary>
        public readonly ReceivedPacketCounts ServerReceived = new();
        /// <summary>
        /// What the client socket has received.
        /// </summary>
        public readonly ReceivedPacketCounts ClientReceived = new();
        /// <summary>
        /// The split reliable packets each socket has sent.
        /// </summary>
        public int SentSplitPacketCount { get; private set; }
        /// <summary>
        /// The small reliable packets each socket has sent, which is also how many small unreliable packets it has sent.
        /// </summary>
        public int SentSmallPacketCount { get; private set; }
        /// <summary>
        /// True while the server socket has reliable packets waiting for room in the driver.
        /// </summary>
        public bool IsServerSendQueued => _serverSendQueue.PendingNetworkConnections.Count > 0;
        /// <summary>
        /// True while the client socket has reliable packets waiting for room in the driver.
        /// </summary>
        public bool IsClientSendQueued => _clientSendQueue.PendingNetworkConnections.Count > 0;
        /// <summary>
        /// True while either socket has reliable packets waiting for room in the driver.
        /// </summary>
        public bool IsAnySendQueued => IsServerSendQueued || IsClientSendQueued;
        /// <summary>
        /// True once each socket has received every reliable packet the other sent.
        /// </summary>
        public bool IsEveryReliablePacketReceived => ServerReceived.IsEveryReliablePacketReceived(SentSplitPacketCount, SentSmallPacketCount) && ClientReceived.IsEveryReliablePacketReceived(SentSplitPacketCount, SentSmallPacketCount);
        /// <summary>
        /// The server socket.
        /// </summary>
        private readonly UnityTransportServerSocket _serverSocket;
        /// <summary>
        /// The client socket.
        /// </summary>
        private readonly UnityTransportClientSocket _clientSocket;
        /// <summary>
        /// The server socket's send queue, read to tell when it has packets waiting.
        /// </summary>
        private readonly UnityTransportSendQueue _serverSendQueue;
        /// <summary>
        /// The client socket's send queue, read to tell when it has packets waiting.
        /// </summary>
        private readonly UnityTransportSendQueue _clientSendQueue;
        /// <summary>
        /// The server socket's send.
        /// </summary>
        private readonly SendPacketHandler _sendServerPacket;
        /// <summary>
        /// The client socket's send.
        /// </summary>
        private readonly SendPacketHandler _sendClientPacket;
        /// <summary>
        /// The server socket's receive.
        /// </summary>
        private readonly ReceivePacketsHandler _receiveServerPackets;
        /// <summary>
        /// The client socket's receive.
        /// </summary>
        private readonly ReceivePacketsHandler _receiveClientPackets;
        /// <summary>
        /// The server's small reliable packet.
        /// </summary>
        private readonly OutgoingPacket _serverReliablePacket;
        /// <summary>
        /// The server's small unreliable packet.
        /// </summary>
        private readonly OutgoingPacket _serverUnreliablePacket;
        /// <summary>
        /// The server's split reliable packet.
        /// </summary>
        private readonly OutgoingPacket _serverSplitPacket;
        /// <summary>
        /// The client's small reliable packet.
        /// </summary>
        private readonly OutgoingPacket _clientReliablePacket;
        /// <summary>
        /// The client's small unreliable packet.
        /// </summary>
        private readonly OutgoingPacket _clientUnreliablePacket;
        /// <summary>
        /// The client's split reliable packet.
        /// </summary>
        private readonly OutgoingPacket _clientSplitPacket;
        /// <summary>
        /// The length of a split reliable packet, in bytes.
        /// </summary>
        private readonly int _splitPacketBytes;
        /// <summary>
        /// How many split reliable packets a burst sends each way: more pieces than one flush may queue in the smaller of the two drivers, so part of every
        /// burst waits in the send queue.
        /// </summary>
        private readonly int _burstPacketCount;
        /// <summary>
        /// The sender of every packet, rented from <see cref="ResettableObjectPool{T0}"/> and returned by <see cref="Release"/>.
        /// </summary>
        private Connection _senderConnection;
        /// <summary>
        /// The packets the server socket received in the last receive.
        /// </summary>
        /// <remarks>Created with room for a frame's packets, so a measured receive never grows it.</remarks>
        private List<IncomingPacket> _serverReceivedPackets = new(ReceivedPacketCapacity);
        /// <summary>
        /// The packets the client socket received in the last receive.
        /// </summary>
        /// <remarks>Created with room for a frame's packets, so a measured receive never grows it.</remarks>
        private List<IncomingPacket> _clientReceivedPackets = new(ReceivedPacketCapacity);
        /// <summary>
        /// The length of a small packet, in bytes.
        /// </summary>
        private const int SmallPacketBytes = 37;
        /// <summary>
        /// The value of every byte of a small packet, so one is told apart from an engine packet of the same length.
        /// </summary>
        private const byte SmallPacketByte = 0xA5;
        /// <summary>
        /// How many full pieces a split reliable packet is sent in.
        /// </summary>
        private const int SplitPacketPieceCount = 3;
        /// <summary>
        /// The packets each receive collection has room for.
        /// </summary>
        private const int ReceivedPacketCapacity = 1024;

        /// <summary>
        /// Binds the sockets' send and receive, finds their send queues and builds the packets.
        /// </summary>
        /// <param name="serverSocket">The server socket.</param>
        /// <param name="remoteClientConnection">The server's Connection for the client, which the server's packets are sent to.</param>
        /// <param name="clientSocket">The client socket.</param>
        /// <param name="serverConnection">The client's Connection for the server, which the client's packets are sent to.</param>
        /// <param name="reliablePayloadBytes">The largest payload one packet on the reliable pipeline carries, in bytes, which sizes the split packet.</param>
        public UnityTransportPlayTestTraffic(UnityTransportServerSocket serverSocket, Connection remoteClientConnection, UnityTransportClientSocket clientSocket, Connection serverConnection, int reliablePayloadBytes)
        {
            _serverSocket = serverSocket;
            _clientSocket = clientSocket;
            _serverSendQueue = GetSendQueue(serverSocket);
            _clientSendQueue = GetSendQueue(clientSocket);
            _burstPacketCount = Math.Min(_serverSendQueue.ReliablePiecesPerFlush, _clientSendQueue.ReliablePiecesPerFlush) / SplitPacketPieceCount + 1;
            _sendServerPacket = BindSocketMethod<SendPacketHandler>(serverSocket, "SendPacket");
            _sendClientPacket = BindSocketMethod<SendPacketHandler>(clientSocket, "SendPacket");
            _receiveServerPackets = BindSocketMethod<ReceivePacketsHandler>(serverSocket, "ReceivePackets");
            _receiveClientPackets = BindSocketMethod<ReceivePacketsHandler>(clientSocket, "ReceivePackets");
            _senderConnection = ResettableObjectPool<Connection>.Rent();

            byte[] smallBytes = new byte[SmallPacketBytes];

            for (int i = 0; i < smallBytes.Length; i++)
                smallBytes[i] = SmallPacketByte;

            ArraySegment<byte> smallPayload = new(smallBytes);
            ArraySegment<byte> splitPayload = new(new byte[SplitPacketPieceCount * (reliablePayloadBytes - UnityTransportDriverIO.ReliableHeaderBytes)]);
            _splitPacketBytes = splitPayload.Count;

            _serverReliablePacket = new(smallPayload, Channel.Reliable, writer: null, _senderConnection, remoteClientConnection);
            _serverUnreliablePacket = new(smallPayload, Channel.Unreliable, writer: null, _senderConnection, remoteClientConnection);
            _serverSplitPacket = new(splitPayload, Channel.Reliable, writer: null, _senderConnection, remoteClientConnection);
            _clientReliablePacket = new(smallPayload, Channel.Reliable, writer: null, _senderConnection, serverConnection);
            _clientUnreliablePacket = new(smallPayload, Channel.Unreliable, writer: null, _senderConnection, serverConnection);
            _clientSplitPacket = new(splitPayload, Channel.Reliable, writer: null, _senderConnection, serverConnection);
        }

        /// <summary>
        /// Receives on both sockets, which also drains their queued reliable packets.
        /// </summary>
        public void Receive()
        {
            _receiveServerPackets(ref _serverReceivedPackets);
            _receiveClientPackets(ref _clientReceivedPackets);
        }

        /// <summary>
        /// Counts the packets received since the last call and returns their payloads to the pool.
        /// </summary>
        public void ReturnReceivedPackets()
        {
            CountAndReturnPackets(_serverReceivedPackets, ServerReceived);
            CountAndReturnPackets(_clientReceivedPackets, ClientReceived);
        }

        /// <summary>
        /// Sends a small reliable, a small unreliable and a split reliable packet each way.
        /// </summary>
        public void Send()
        {
            _sendServerPacket(_serverReliablePacket);
            _sendServerPacket(_serverUnreliablePacket);
            _sendServerPacket(_serverSplitPacket);
            _sendClientPacket(_clientReliablePacket);
            _sendClientPacket(_clientUnreliablePacket);
            _sendClientPacket(_clientSplitPacket);

            SentSmallPacketCount++;
            SentSplitPacketCount++;
        }

        /// <summary>
        /// Sends <see cref="_burstPacketCount"/> split reliable packets each way.
        /// </summary>
        public void SendBurst()
        {
            for (int i = 0; i < _burstPacketCount; i++)
            {
                _sendServerPacket(_serverSplitPacket);
                _sendClientPacket(_clientSplitPacket);
            }

            SentSplitPacketCount += _burstPacketCount;
        }

        /// <summary>
        /// Hands both sockets' sends to the network.
        /// </summary>
        public void Flush()
        {
            _serverSocket.FlushSends();
            _clientSocket.FlushSends();
        }

        /// <summary>
        /// Returns the payloads still held and the sender.
        /// </summary>
        public void Release()
        {
            ReturnReceivedPackets();
            ResettableObjectPool<Connection>.ReturnAndNullifyReference(ref _senderConnection);
        }

        /// <summary>
        /// Counts received packets by kind, returns every payload to its pool and empties the collection.
        /// </summary>
        /// <param name="receivedPackets">The received packets.</param>
        /// <param name="receivedPacketCounts">The counts of the socket that received them.</param>
        /// <remarks>A packet of the engine's still in flight when the loops paused is returned without being counted.</remarks>
        private void CountAndReturnPackets(List<IncomingPacket> receivedPackets, ReceivedPacketCounts receivedPacketCounts)
        {
            foreach (IncomingPacket incomingPacket in receivedPackets)
            {
                ArraySegment<byte> payload = incomingPacket.Payload;

                if (incomingPacket.Channel is Channel.Reliable && payload.Count == _splitPacketBytes)
                    receivedPacketCounts.SplitPacketCount++;
                else if (IsSmallPacket(payload) && incomingPacket.Channel is Channel.Reliable)
                    receivedPacketCounts.SmallReliablePacketCount++;
                else if (IsSmallPacket(payload))
                    receivedPacketCounts.UnreliablePacketCount++;

                incomingPacket.ReturnPayloadArray();
            }

            receivedPackets.Clear();
        }

        /// <summary>
        /// Returns whether a received payload is one of the small packets.
        /// </summary>
        /// <param name="payload">The payload.</param>
        /// <returns><see langword="true"/> when it has the small packets' length and every byte is <see cref="SmallPacketByte"/>.</returns>
        private static bool IsSmallPacket(ArraySegment<byte> payload)
        {
            if (payload.Count != SmallPacketBytes)
                return false;

            for (int i = 0; i < payload.Count; i++)
            {
                if (payload.Array[payload.Offset + i] != SmallPacketByte)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Reads a socket's private send queue.
        /// </summary>
        /// <param name="socket">The socket.</param>
        /// <returns>The queue.</returns>
        public static UnityTransportSendQueue GetSendQueue(object socket) =>
            (UnityTransportSendQueue)socket.GetType().GetField("_sendQueue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(socket);

        /// <summary>
        /// Binds a protected method of a socket to a delegate.
        /// </summary>
        /// <typeparam name="T0">The delegate type, whose signature the method's matches.</typeparam>
        /// <param name="socket">The socket.</param>
        /// <param name="methodName">The method's name.</param>
        /// <returns>The delegate, bound to <paramref name="socket"/>.</returns>
        private static T0 BindSocketMethod<T0>(object socket, string methodName) where T0 : Delegate =>
            (T0)Delegate.CreateDelegate(typeof(T0), socket, socket.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic));

        /// <summary>
        /// The packets one socket has received, by kind.
        /// </summary>
        public sealed class ReceivedPacketCounts
        {
            /// <summary>
            /// The split reliable packets received whole.
            /// </summary>
            public int SplitPacketCount;
            /// <summary>
            /// The small reliable packets received.
            /// </summary>
            public int SmallReliablePacketCount;
            /// <summary>
            /// The small unreliable packets received.
            /// </summary>
            public int UnreliablePacketCount;

            /// <summary>
            /// Returns whether every reliable packet the other socket sent has arrived.
            /// </summary>
            /// <param name="sentSplitPacketCount">The split reliable packets sent.</param>
            /// <param name="sentSmallPacketCount">The small reliable packets sent.</param>
            /// <returns><see langword="true"/> when both counts are reached.</returns>
            public bool IsEveryReliablePacketReceived(int sentSplitPacketCount, int sentSmallPacketCount) =>
                SplitPacketCount == sentSplitPacketCount && SmallReliablePacketCount == sentSmallPacketCount;
        }

        /// <summary>
        /// Hands one packet to a socket's protected send.
        /// </summary>
        /// <param name="outgoingPacket">The packet.</param>
        private delegate void SendPacketHandler(OutgoingPacket outgoingPacket);
        /// <summary>
        /// Drains a socket's received packets through its protected receive.
        /// </summary>
        /// <param name="receivedPackets">The collection receiving the packets.</param>
        private delegate void ReceivePacketsHandler(ref List<IncomingPacket> receivedPackets);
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
    /// A numbered run of patterned bytes a play mode test's peers send each other, which the receiver reads into an array rented from <c>TrackedArrayPool</c> and returns.
    /// </summary>
    [NetworkType]
    public struct UnityTransportPlayTestBytes : IMessage
    {
        /// <inheritdoc/>
        public bool IsAuthenticationRequired => true;

        /// <summary>
        /// The message's number among those sent in its direction.
        /// </summary>
        public int Sequence;
        /// <summary>
        /// The bytes carried.
        /// </summary>
        public ArraySegment<byte> Bytes;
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
