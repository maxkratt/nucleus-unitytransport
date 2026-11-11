#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using NUnit.Framework;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Managers.Messages;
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
