#if NUCLEUS_UNITY_TRANSPORT
using System.Collections;
using NUnit.Framework;
using Nucleus.Connections;
using Nucleus.Integrations.Unity.Managers.Core;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Packets;
using Nucleus.Transports;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    public partial class UnityTransportPlayTests
    {
        /// <summary>
        /// The latency the connection status case asks each peer to add to its sends, in milliseconds.
        /// </summary>
        private const uint ConnectionStatusLatencyMilliseconds = 100;
        /// <summary>
        /// How long the connection status case sends reliable messages before it reads, in seconds, so the round trips have been measured.
        /// </summary>
        private const float ConnectionStatusTrafficSeconds = 2f;

        /// <summary>
        /// The server reads a remote client's link and the client reads its own, by either of its Connections, and the round trip time
        /// follows the simulated latency; the server's own Connection and an unknown one have none.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator TryGetConnectionStatus_RemoteClient_ReadsBothEnds_AndLatencyFollowsTheSimulation()
        {
            ushort port = ProbeFreePort();
            UnityCoreManager serverCoreManager = NewPeer("UdpServer", port, remoteAddress: null, out UnityTransportManager serverTransportManager);
            UnityCoreManager clientCoreManager = NewPeer("UdpClient", port, $"127.0.0.1:{port}", out UnityTransportManager clientTransportManager);

            yield return EnableSimulatedLatency(serverTransportManager, ConnectionStatusLatencyMilliseconds);
            yield return EnableSimulatedLatency(clientTransportManager, ConnectionStatusLatencyMilliseconds);
            yield return StartServerAndRemoteClient(serverCoreManager, serverTransportManager, clientCoreManager, clientTransportManager);

            Assert.IsTrue(TryGetRemoteClientConnection(serverCoreManager, out Connection remoteClientConnection), "The server holds no remote client.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The client holds no server connection.");
            Assert.IsTrue(clientCoreManager.CoreManager.TransportManager.TryGetLocalClientConnection(out Connection localClientConnection), "The client holds no local connection.");

            UnityTransportSockets serverSockets = (UnityTransportSockets)serverTransportManager.Transports[0];
            UnityTransportSockets clientSockets = (UnityTransportSockets)clientTransportManager.Transports[0];

            // Both ends send, so each measures round trips on its own reliable pipeline.
            float deadlineSeconds = Time.realtimeSinceStartup + ConnectionStatusTrafficSeconds;

            while (Time.realtimeSinceStartup < deadlineSeconds)
            {
                serverConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ClientText });
                remoteClientConnection.SendMessage(Channel.Reliable, new UnityTransportPlayTestText { Text = ServerText });

                yield return null;
            }

            yield return WaitSeconds(ConnectionStatusLatencyMilliseconds * 3f / 1000f);

            float roundTripFloorMilliseconds = ConnectionStatusLatencyMilliseconds * 2f * LatencyFloorShare;

            Assert.IsTrue(serverSockets.TryGetConnectionStatus(remoteClientConnection, out UnityTransportConnectionStatus serverStatus), "The server could not read the remote client's link.");
            Assert.Greater(serverStatus.ReliablePacketsSent, 0u, "The server's link counted no reliable packet sent.");
            Assert.Greater(serverStatus.ReliablePacketsReceived, 0u, "The server's link counted no reliable packet received.");
            Assert.GreaterOrEqual(serverStatus.SmoothedLatencyMilliseconds, roundTripFloorMilliseconds, "The server's round trip time ignored the simulated latency.");
            Assert.Greater(serverStatus.LatencyMilliseconds, 0u, "The server's latest round trip time is zero under simulated latency.");
            Assert.GreaterOrEqual(serverStatus.MaximumLatencyMilliseconds, serverStatus.MinimumLatencyMilliseconds, "The server's longest round trip is shorter than its shortest.");

            Assert.IsTrue(clientSockets.TryGetConnectionStatus(serverConnection, out UnityTransportConnectionStatus clientStatus), "The client could not read its link by the server's Connection.");
            Assert.IsTrue(clientSockets.TryGetConnectionStatus(localClientConnection, out UnityTransportConnectionStatus _), "The client could not read its link by its own Connection.");
            Assert.GreaterOrEqual(clientStatus.SmoothedLatencyMilliseconds, roundTripFloorMilliseconds, "The client's round trip time ignored the simulated latency.");
            Assert.AreEqual(0u, clientStatus.QueuedReliableBytes, "The client holds back reliable bytes on an idle link.");

            Assert.IsFalse(serverSockets.TryGetConnectionStatus(serverSockets.ServerSocket.Connection, out UnityTransportConnectionStatus _), "A server with no client of its own read a link for its own Connection.");
            Assert.IsFalse(serverSockets.TryGetConnectionStatus(null, out UnityTransportConnectionStatus _), "A null Connection had a link.");
            Assert.IsFalse(clientSockets.TryGetConnectionStatus(remoteClientConnection, out UnityTransportConnectionStatus _), "The client read a link for a Connection that is not its own.");
        }

        /// <summary>
        /// The host's own client, paired in process, has no link to read, from either of its Connections.
        /// </summary>
        /// <returns>The coroutine driving the case.</returns>
        [UnityTest]
        [Timeout(60000)]
        public IEnumerator TryGetConnectionStatus_HostsLocalClient_HasNoLink()
        {
            UnityCoreManager hostCoreManager = NewPeer("Host", ProbeFreePort(), remoteAddress: null, out UnityTransportManager hostTransportManager);

            yield return WaitForTask(hostTransportManager.StartHostAsync());
            yield return WaitUntil(() => IsClientAuthenticated(hostCoreManager));

            UnityTransportSockets hostSockets = (UnityTransportSockets)hostTransportManager.Transports[0];

            Assert.IsTrue(TryGetLocalClientConnection(hostCoreManager, hostSockets, out Connection localClientConnection), "The server does not report the host's client as its own.");
            Assert.IsFalse(hostSockets.TryGetConnectionStatus(localClientConnection, out UnityTransportConnectionStatus _), "The host's own client, paired in process, had a link.");
            Assert.IsTrue(hostCoreManager.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection), "The host holds no server connection.");
            Assert.IsFalse(hostSockets.TryGetConnectionStatus(serverConnection, out UnityTransportConnectionStatus _), "The host's own client had a link by its server Connection.");
        }
    }
}
#endif
