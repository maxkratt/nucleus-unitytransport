#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CodeBoost.Logging;
using CodeBoost.Performance;
using Nucleus.Connections;
using Nucleus.Packets;
using Nucleus.Transports;
using Nucleus.Transports.Sockets;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Error;
using Unity.Networking.Transport.Relay;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// The server half of <see cref="UnityTransportSockets"/>: listens on its own <see cref="MultiNetworkDriver"/>, one driver per protocol
    /// of <see cref="UnityTransportSockets.Addressing"/>, and treats every client a driver accepts, and this peer's own client paired in
    /// process, as an ordinary remote Connection.
    /// </summary>
    /// <remarks>
    /// A driver connection carries the id of its driver, so connections of different drivers never collide as keys.
    /// This peer's own client is keyed by <c>default(NetworkConnection)</c>, which no driver connection equals, and its roster entry is the
    /// client socket's own Connection, which this socket only borrows.
    /// </remarks>
    public class UnityTransportServerSocket : CommonSocket
    {
        /// <inheritdoc/>
        public override bool IsServer { get; protected set; } = true;
        /// <inheritdoc/>
        public override bool IsEmulated { get; protected set; } = false;
        /// <summary>
        /// True while the server listens through Relay and the Relay server has confirmed its allocation.
        /// </summary>
        public bool IsRelayAllocationEstablished => _isRelay && _relayConnectionStatus is RelayConnectionStatus.Established;
        /// <summary>
        /// True while the server is listening.
        /// </summary>
        internal bool IsListening => _driver.DriverCount > 0;
        /// <summary>
        /// The transport this socket belongs to, which holds the settings it reads.
        /// </summary>
        private UnityTransportSockets _unityTransportSockets;
        /// <summary>
        /// The drivers the server listens on, none added while the server is stopped.
        /// </summary>
        /// <remarks>Every driver creates its pipelines in the same order, so the two pipeline fields below name them on all of them.</remarks>
        private MultiNetworkDriver _driver;
        /// <summary>
        /// True while the listening drivers were created with Unity Transport's simulator layer.
        /// </summary>
        private bool _isDriverSimulated;
        /// <summary>
        /// The pipeline the reliable channel rides.
        /// </summary>
        private NetworkPipeline _reliablePipeline;
        /// <summary>
        /// The pipeline the unreliable channel rides.
        /// </summary>
        private NetworkPipeline _unreliablePipeline;
        /// <summary>
        /// The last status read from the Relay driver, so a change is logged once.
        /// </summary>
        private RelayConnectionStatus _relayConnectionStatus = RelayConnectionStatus.NotEstablished;
        /// <summary>
        /// True while the server listens through a Relay allocation, whose status is read after each update.
        /// </summary>
        private bool _isRelay;
        /// <summary>
        /// Remote clients by the driver connection carrying them.
        /// </summary>
        /// <remarks>The host's own client paired in process is keyed by <c>default(NetworkConnection)</c>.</remarks>
        private readonly Dictionary<NetworkConnection, Connection> _connectionsByNetworkConnection = new();
        /// <summary>
        /// The driver connection carrying each remote client, so an outbound packet can be addressed.
        /// </summary>
        private readonly Dictionary<Connection, NetworkConnection> _networkConnectionsByConnection = new();
        /// <summary>
        /// Admitted clients whose links the driver has closed, and whose drop is due on the next receive.
        /// </summary>
        /// <remarks>
        /// Each client stays mapped for one pass, so the packets read in the pass that saw the close reach the game before it hears the
        /// client has gone. A list rather than a set, because a departure handler can drop another entry while the list is drained.
        /// </remarks>
        private readonly List<NetworkConnection> _departedNetworkConnections = new();
        /// <summary>
        /// Why each departed client's link closed, for the clients the other end or a timeout closed.
        /// </summary>
        /// <remarks>A client this peer closed has no entry, so the game is given no reason for it.</remarks>
        private readonly Dictionary<NetworkConnection, string> _departureReasonsByNetworkConnection = new();
        /// <summary>
        /// The reliable packets waiting for room in the driver, by client.
        /// </summary>
        private readonly UnityTransportSendQueue _sendQueue = new();
        /// <summary>
        /// The pieces received so far of each client's split reliable packet.
        /// </summary>
        private readonly Dictionary<NetworkConnection, ArraySegment<byte>> _splitPackets = new();
        /// <summary>
        /// Gives out the per-socket ids remote clients are known by, and takes back a departed client's id after a delay.
        /// </summary>
        private readonly DelayedUIntPool _idBySocketPool = new(isOwnTimerEnabled: false);
        /// <summary>
        /// The socket id this peer's own client was admitted with, or <see cref="Connection.UnsetId"/> while it is not paired.
        /// </summary>
        /// <remarks>Kept apart, because its roster entry is the client socket's Connection, which was not initialized with it.</remarks>
        private uint _loopbackIdBySocket = Connection.UnsetId;
        /// <summary>
        /// How long a departed client's socket id is held before it is given out again, in minutes.
        /// </summary>
        private const double IdReturnMinutes = 5d;

        /// <inheritdoc/>
        public override void Initialize(Transport transport)
        {
            base.Initialize(transport);

            InitializeConnection();

            _unityTransportSockets = (UnityTransportSockets)transport;
            LocalConnectionStateChanged += OnLocalConnectionStateChanged;

            _idBySocketPool.OnRent();
            _idBySocketPool.Initialize(IdReturnMinutes, firstRentedValue: Connection.UnsetId + 1);
        }

        /// <summary>
        /// Hands the frame's sends to the network.
        /// </summary>
        internal void FlushSends()
        {
            if (!IsListening)
                return;

            _driver.ScheduleFlushSend().Complete();
            _sendQueue.OnFlushed();
        }

        /// <summary>
        /// Rents a fresh Connection for this socket unless the server is running.
        /// </summary>
        /// <remarks>A pure client attributes inbound packets to this socket's Connection, so a new client link needs it clean too.</remarks>
        internal void RecycleConnectionUnlessListening()
        {
            if (!IsListening)
                RecycleConnection();
        }

        /// <summary>
        /// Pairs this peer's own client with the running server, adopting the client socket's Connection as its roster entry.
        /// </summary>
        /// <returns><see langword="true"/> when the engine admitted the client.</returns>
        /// <remarks>The server sees its own client arrive as any other, so authentication and spawning treat it alike.</remarks>
        internal bool TryPairLoopbackClient() => TryAdmitClient(default, UnityTransportSockets.LocalhostText);

        /// <summary>
        /// Tells the engine this peer's own client has left the server, if it was paired.
        /// </summary>
        /// <remarks>Called while the client link's Connection still names its roster entry, before the client socket walks its link down.</remarks>
        internal void UnpairLoopbackClient()
        {
            if (!_connectionsByNetworkConnection.Remove(default, out Connection loopbackConnection))
                return;

            _networkConnectionsByConnection.Remove(loopbackConnection);
            ClearCollection(IncomingPackets);

            NotifyRemoteDisconnected(loopbackConnection, TakeLoopbackIdBySocket());
        }

        /// <summary>
        /// Takes a packet this peer's own client sent, for the next receive, as a packet from its roster entry.
        /// </summary>
        /// <param name="outgoingPacket">The client's packet. Its payload is copied, so the caller hands it back to the engine.</param>
        /// <returns><see langword="true"/> when the client is paired and the packet was taken.</returns>
        internal bool TryEnqueueLoopbackPacket(OutgoingPacket outgoingPacket)
        {
            if (!_connectionsByNetworkConnection.TryGetValue(default, out Connection loopbackConnection))
                return false;

            IncomingPackets.Enqueue(new(CopyIntoOwnedPayload(outgoingPacket.Payload, out _), outgoingPacket.Channel, loopbackConnection));

            return true;
        }

        /// <summary>
        /// Reads Unity Transport's live status of the link carrying a remote client.
        /// </summary>
        /// <param name="connection">The remote client.</param>
        /// <param name="linkStatus">The status, when the client has a connected link to read.</param>
        /// <returns><see langword="true"/> when the client rides a connected driver link; this peer's own client has none.</returns>
        internal bool TryGetLinkStatus(Connection connection, out UnityTransportLinkStatus linkStatus)
        {
            linkStatus = default;

            if (!IsListening || !_networkConnectionsByConnection.TryGetValue(connection, out NetworkConnection networkConnection) || !networkConnection.IsCreated || _departedNetworkConnections.Contains(networkConnection))
                return false;

            // A copy shares the driver's native state, so a read through it is the driver's own.
            NetworkDriver driver = _driver.GetDriverForConnection(networkConnection);

            if (driver.GetConnectionState(networkConnection) is not NetworkConnection.State.Connected)
                return false;

            linkStatus = new(driver.GetConnectionStatistics(networkConnection), _sendQueue.GetQueuedBytes(networkConnection));

            return true;
        }

        /// <summary>
        /// Gives every listening driver new simulator parameters.
        /// </summary>
        /// <param name="networkSimulatorParameter">The parameters to apply.</param>
        /// <returns><see langword="false"/> when the server is listening on drivers created without the simulator layer, which cannot take them; otherwise <see langword="true"/>, including when it is not listening.</returns>
        internal bool TryModifyNetworkSimulator(NetworkSimulatorParameter networkSimulatorParameter)
        {
            if (!IsListening)
                return true;

            if (!_isDriverSimulated)
                return false;

            for (int id = 1; id <= _driver.DriverCount; id++)
                _driver.GetDriver(id).ModifyNetworkSimulatorParameters(networkSimulatorParameter);

            return true;
        }

        /// <inheritdoc/>
        protected override void SweepIdPools() => _idBySocketPool.Sweep();

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> ConnectAsync() => GetResultTask(Start());

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> DisconnectAsync() => GetResultTask(Stop());

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> DisconnectRemoteClientAsync(Connection connection) => GetResultTask(DisconnectRemoteClient(connection, isAfterDelivery: false));

        /// <inheritdoc/>
        /// <remarks>
        /// The frame's sends are flushed and the link is closed at once, and the engine is told the client is gone at once. Unity Transport
        /// has no linger, so a reason sent just before can be lost to packet loss, which the reliable channel would have recovered. Reliable
        /// bytes still queued behind a full window, a reason among them, are discarded with the link.
        /// </remarks>
        protected override Task<ConnectionStateChangeResult> DisconnectRemoteClientAfterDeliveryAsync(Connection connection) => GetResultTask(DisconnectRemoteClient(connection, isAfterDelivery: true));

        /// <inheritdoc/>
        protected override void SendPacket(OutgoingPacket outgoingPacket)
        {
            if (outgoingPacket.Receiver is null || !_networkConnectionsByConnection.TryGetValue(outgoingPacket.Receiver, out NetworkConnection networkConnection) || _departedNetworkConnections.Contains(networkConnection))
            {
                Nucleus.Managers.Transports.TransportManager.PacketFailed(outgoingPacket);

                return;
            }

            if (!networkConnection.IsCreated)
            {
                _unityTransportSockets.ClientSocket.EnqueueLoopbackPacket(new(CopyIntoOwnedPayload(outgoingPacket.Payload, out _), outgoingPacket.Channel, Connection));
                Nucleus.Managers.Transports.TransportManager.PacketOffloaded(outgoingPacket);

                return;
            }

            // A copy shares the driver's native state, so a send through it is the driver's own.
            NetworkDriver driver = _driver.GetDriverForConnection(networkConnection);

            if (outgoingPacket.Channel is Channel.Reliable)
            {
                if (_sendQueue.TrySendReliable(ref driver, _reliablePipeline, networkConnection, outgoingPacket.Payload, _unityTransportSockets.MaximumQueuedReliableBytes, out StatusCode reliableStatusCode))
                {
                    Nucleus.Managers.Transports.TransportManager.PacketOffloaded(outgoingPacket);
                }
                else
                {
                    Nucleus.Managers.Transports.TransportManager.PacketFailed(outgoingPacket);

                    // The handlers see the Connection still connected. One of them may stop the server or drop this client, so the close waits on both.
                    _unityTransportSockets.NotifySendFailed(Invoker.Server, outgoingPacket.Receiver, Channel.Reliable, reliableStatusCode);

                    if (IsListening && _connectionsByNetworkConnection.ContainsKey(networkConnection))
                        CloseLink(networkConnection);
                }

                return;
            }

            if (UnityTransportDriverIO.TrySendUnreliable(ref driver, _unreliablePipeline, networkConnection, outgoingPacket.Payload, out StatusCode unreliableStatusCode))
            {
                Nucleus.Managers.Transports.TransportManager.PacketOffloaded(outgoingPacket);
            }
            else
            {
                _unityTransportSockets.NotifySendFailed(Invoker.Server, outgoingPacket.Receiver, Channel.Unreliable, unreliableStatusCode);
                Nucleus.Managers.Transports.TransportManager.PacketFailed(outgoingPacket);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Drops the clients closed during the previous pass, hands over what this peer's own client sent, then updates the driver, admits
        /// the clients it accepted and drains every event it raised.
        /// </remarks>
        protected override void ReceivePackets(ref List<IncomingPacket> receivedPackets)
        {
            // Taken off the end before each drop, so a departure handler that drops another entry leaves the drain intact.
            while (_departedNetworkConnections.Count > 0)
            {
                int lastIndex = _departedNetworkConnections.Count - 1;
                NetworkConnection departedNetworkConnection = _departedNetworkConnections[lastIndex];
                _departedNetworkConnections.RemoveAt(lastIndex);

                DropDepartedClient(departedNetworkConnection);
            }

            // A departure handler that shut the transport down has returned this socket.
            if (TransportManager is null)
                return;

            while (IncomingPackets.TryDequeue(out IncomingPacket incomingPacket))
                receivedPackets.Add(incomingPacket);

            if (!IsListening)
                return;

            _driver.ScheduleUpdate().Complete();

            if (_isRelay && !IsRelayAllocationValid())
                return;

            NetworkConnection acceptedNetworkConnection;

            // Admitting a client runs its authentication, which can stop the server and dispose the driver.
            while (IsListening && (acceptedNetworkConnection = _driver.Accept(out NativeArray<byte> acceptedConnectPayload)).IsCreated)
                AcceptOrRefuse(acceptedNetworkConnection, acceptedConnectPayload.IsCreated ? acceptedConnectPayload.AsReadOnlySpan() : default);

            NetworkEvent.Type eventType;
            uint maximumClientPacketBytes = _unityTransportSockets.GetMaximumClientPacketBytes();

            while (IsListening && (eventType = _driver.PopEvent(out NetworkConnection networkConnection, out DataStreamReader reader, out NetworkPipeline pipeline)) is not NetworkEvent.Type.Empty)
            {
                switch (eventType)
                {
                    case NetworkEvent.Type.Data:
                    {
                        // A client being closed sends nothing more that the game should hear.
                        if (_departedNetworkConnections.Count > 0 && _departedNetworkConnections.Contains(networkConnection))
                            break;

                        if (!_connectionsByNetworkConnection.TryGetValue(networkConnection, out Connection sender))
                            break;

                        if (pipeline != _reliablePipeline)
                        {
                            receivedPackets.Add(new(UnityTransportDriverIO.CopyPayload(ref reader), Channel.Unreliable, sender));
                        }
                        else if (UnityTransportDriverIO.TryReadReliablePacket(ref reader, networkConnection, _splitPackets, maximumClientPacketBytes, out ArraySegment<byte> payload, out bool isOverLimit))
                        {
                            receivedPackets.Add(new(payload, Channel.Reliable, sender));
                        }
                        else if (isOverLimit)
                        {
                            Logger<UnityTransportServerSocket>.LogWarning($"Client [{sender.RemoteAddress}] sent a packet larger than [{maximumClientPacketBytes}] bytes, so it was disconnected.");
                            CloseLink(networkConnection);
                        }

                        break;
                    }
                    case NetworkEvent.Type.Disconnect:
                    {
                        DisconnectReason disconnectReason = (DisconnectReason)reader.ReadByte();

                        // The engine hears of the departure on the next pass, after the packets read in this one have dispatched.
                        if (_connectionsByNetworkConnection.ContainsKey(networkConnection))
                        {
                            _sendQueue.Discard(networkConnection);
                            UnityTransportDriverIO.DiscardSplitPacket(_splitPackets, networkConnection);

                            // A link this socket closed itself is departed already.
                            if (!_departedNetworkConnections.Contains(networkConnection))
                            {
                                UnityTransportSockets.LogClosed("A client", disconnectReason);
                                _departedNetworkConnections.Add(networkConnection);

                                string closeText = UnityTransportSockets.GetCloseText(disconnectReason);

                                if (closeText is not null)
                                    _departureReasonsByNetworkConnection[networkConnection] = closeText;
                            }
                        }
                        else
                        {
                            Logger<UnityTransportServerSocket>.LogInformation($"A connection that was not admitted closed: [{disconnectReason}].");
                        }

                        break;
                    }
                }
            }

            if (!IsListening)
                return;

            // Drained after the events, so a client whose disconnect was waiting is discarded first. Taken from the end, because a close removes its entry.
            for (int i = _sendQueue.PendingNetworkConnections.Count - 1; i >= 0; i--)
            {
                // A SendFailed handler can stop the server or drop other clients, which shortens the list.
                if (!IsListening)
                    return;

                if (i >= _sendQueue.PendingNetworkConnections.Count)
                    continue;

                NetworkConnection pendingNetworkConnection = _sendQueue.PendingNetworkConnections[i];
                NetworkDriver driver = _driver.GetDriverForConnection(pendingNetworkConnection);

                if (_sendQueue.TryDrain(ref driver, _reliablePipeline, pendingNetworkConnection, out StatusCode drainStatusCode))
                    continue;

                // The handlers see the Connection still connected, and may stop the server or drop this client, so the close waits on both.
                if (_connectionsByNetworkConnection.TryGetValue(pendingNetworkConnection, out Connection drainedConnection))
                    _unityTransportSockets.NotifySendFailed(Invoker.Server, drainedConnection, Channel.Reliable, drainStatusCode);

                if (IsListening && _connectionsByNetworkConnection.ContainsKey(pendingNetworkConnection))
                    CloseLink(pendingNetworkConnection);
            }
        }

        /// <summary>
        /// Creates one driver per protocol of <see cref="UnityTransportSockets.Addressing"/>, binds each to <see cref="Configuration.Port"/>
        /// and listens.
        /// </summary>
        /// <returns>The result of the start.</returns>
        /// <remarks>
        /// Under Relay the driver binds to no port of its own and reports started at once, since the allocation is confirmed later. The
        /// engine's transmission unit is the smallest reliable payload any driver carries.
        /// </remarks>
        private ConnectionStateChangeResult Start()
        {
            if (IsListening)
                return ConnectionStateChangeResult.AlreadyInState;

            // A fresh Connection, so the new server's bookkeeping starts clean rather than carrying the last session's ticks.
            RecycleConnection();

            Configuration configuration = _unityTransportSockets.Configuration;
            UnityTransportAddressing addressing = _unityTransportSockets.Addressing;
            bool isRelay = addressing is UnityTransportAddressing.Relay;

            if (isRelay && _unityTransportSockets.RelayServerData is null)
            {
                Logger<UnityTransportServerSocket>.LogError($"The server cannot start under Relay: set [{nameof(UnityTransportSockets)}.{nameof(UnityTransportSockets.RelayServerData)}].");

                return FailStart();
            }

            if (UnityTransportSockets.IsWebGlPlayer && !(isRelay && _unityTransportSockets.IsRelayWebSocket))
            {
                Logger<UnityTransportServerSocket>.LogError($"A WebGL player cannot listen on [{addressing}]. It can only host through Relay over WebSocket.");

                return FailStart();
            }

            if (!_unityTransportSockets.IsWebSocketPathValid(addressing is UnityTransportAddressing.WebSocket or UnityTransportAddressing.UdpAndWebSocket))
                return FailStart();

            NetworkEndpoint bindEndpoint = NetworkEndpoint.AnyIpv4;

            if (!isRelay && (!UnityTransportDriverIO.TryParseEndpoint(configuration.BindAddress, configuration.Port, out bindEndpoint, out string bindHostName, out ushort _, isPortForced: true) || bindHostName is not null))
            {
                Logger<UnityTransportServerSocket>.LogError($"The bind address [{configuration.BindAddress}] could not be read.");

                return FailStart();
            }

            _driver = MultiNetworkDriver.Create();

            int minimumPayloadBytes = int.MaxValue;
            bool isStarted;

            // Malformed security settings, such as a certificate that is not PEM, make the driver's creation throw.
            try
            {
                isStarted = addressing switch
                {
                    UnityTransportAddressing.WebSocket => TryAddDriver(isWebSocket: true, bindEndpoint, ref minimumPayloadBytes),
                    UnityTransportAddressing.UdpAndWebSocket => TryAddDriver(isWebSocket: false, bindEndpoint, ref minimumPayloadBytes) && TryAddDriver(isWebSocket: true, bindEndpoint, ref minimumPayloadBytes),
                    _ => TryAddDriver(isWebSocket: false, bindEndpoint, ref minimumPayloadBytes)
                };
            }
            catch (Exception exception)
            {
                Logger<UnityTransportServerSocket>.LogError($"The server driver could not be created, so check [{nameof(UnityTransportSockets.ServerCertificatePem)}], [{nameof(UnityTransportSockets.ServerPrivateKeyPem)}] and [{nameof(UnityTransportSockets.RelayServerData)}]: [{exception.Message}]");
                isStarted = false;
            }

            if (!isStarted)
                return FailStart();

            _unityTransportSockets.Configuration.MaximumTransmissionUnit = (ushort)minimumPayloadBytes;
            _isRelay = isRelay;
            _relayConnectionStatus = RelayConnectionStatus.NotEstablished;

            if (TryDriveLocalStateTo(Invoker.Server, LocalConnectionState.Connected))
            {
                if (isRelay)
                    Logger<UnityTransportServerSocket>.LogInformation($"Unity Transport server started through Relay, with a transmission unit of [{minimumPayloadBytes}] bytes. The allocation is confirmed when the Relay server answers.");
                else
                    Logger<UnityTransportServerSocket>.LogInformation($"Unity Transport server listening on [{bindEndpoint}] over [{addressing}], with a transmission unit of [{minimumPayloadBytes}] bytes.");

                return ConnectionStateChangeResult.Success;
            }

            Stop();

            return ConnectionStateChangeResult.UnspecifiedError;
        }

        /// <summary>
        /// Creates a driver, binds it, listens and adds it to the multi driver.
        /// </summary>
        /// <param name="isWebSocket">True to listen on WebSocket, false on UDP. Under Relay the Relay data decides.</param>
        /// <param name="bindEndpoint">The endpoint to bind to.</param>
        /// <param name="minimumPayloadBytes">The smallest reliable payload of the drivers added so far, which this driver's lowers when it is smaller.</param>
        /// <returns><see langword="true"/> when the driver is listening and added.</returns>
        private bool TryAddDriver(bool isWebSocket, NetworkEndpoint bindEndpoint, ref int minimumPayloadBytes)
        {
            int reliablePayloadBytes = _unityTransportSockets.CreateDriver(isServer: true, isWebSocket, out NetworkDriver driver, out NetworkPipeline reliablePipeline, out NetworkPipeline unreliablePipeline);

            if (driver.Bind(bindEndpoint) != 0 || driver.Listen() != 0)
            {
                Logger<UnityTransportServerSocket>.LogError($"The server could not listen on [{bindEndpoint}] over [{(isWebSocket ? "WebSocket" : "UDP")}].");
                driver.Dispose();

                return false;
            }

            _driver.AddDriver(driver);
            _isDriverSimulated = _unityTransportSockets.IsSimulatingNetworkConditions;
            _sendQueue.SetSendQueueCapacity(_unityTransportSockets.GetQueueCapacity(isServer: true));

            _reliablePipeline = reliablePipeline;
            _unreliablePipeline = unreliablePipeline;
            minimumPayloadBytes = Math.Min(minimumPayloadBytes, reliablePayloadBytes);

            return true;
        }

        /// <summary>
        /// Releases whatever a failed start created and walks the server's state back down.
        /// </summary>
        /// <returns>The result of a failed start.</returns>
        private ConnectionStateChangeResult FailStart()
        {
            ReleaseDriver();
            UnityTransportSockets.ChangeLocalState(TransportManager, Invoker.Server, LocalConnectionState.Disconnected, Connection);

            return ConnectionStateChangeResult.UnspecifiedError;
        }

        /// <summary>
        /// Reads the Relay allocation's status after an update, logging a change, and stops the server when the allocation is invalid.
        /// </summary>
        /// <returns><see langword="false"/> when the allocation was invalid and the server stopped.</returns>
        /// <remarks>An invalid allocation raises no driver event, so the status is read after each update.</remarks>
        private bool IsRelayAllocationValid()
        {
            RelayConnectionStatus relayConnectionStatus = _driver.GetDriver(1).GetRelayConnectionStatus();

            if (relayConnectionStatus == _relayConnectionStatus)
                return true;

            _relayConnectionStatus = relayConnectionStatus;

            if (relayConnectionStatus is RelayConnectionStatus.Established)
            {
                Logger<UnityTransportServerSocket>.LogInformation("The Relay allocation is established.");

                return true;
            }

            if (relayConnectionStatus is not RelayConnectionStatus.AllocationInvalid)
                return true;

            Logger<UnityTransportServerSocket>.LogError("The Relay allocation is invalid, because it was refused or timed out, so the server stopped.");
            Stop(UnityTransportSockets.RelayAllocationInvalidText);

            return false;
        }

        /// <summary>
        /// Drops every client, disposes the driver, and walks the server's state down.
        /// </summary>
        /// <param name="disconnectReason">Why the server stopped, given to the game, or <see langword="null"/> when this peer asked for it.</param>
        /// <returns>The result of the stop.</returns>
        private ConnectionStateChangeResult Stop(string disconnectReason = null)
        {
            if (!IsListening)
                return ConnectionStateChangeResult.AlreadyInState;

            // A host's own client loses its server with it, as it would over a socket.
            if (_connectionsByNetworkConnection.ContainsKey(default))
                _unityTransportSockets.ClientSocket.Stop();

            List<Connection> departingConnections = new(_networkConnectionsByConnection.Keys);

            foreach (Connection departingConnection in departingConnections)
                DisconnectRemoteClient(departingConnection, isAfterDelivery: false);

            // The disconnects are queued in the driver, so one more update sends them before it is disposed.
            _driver.ScheduleUpdate().Complete();
            ReleaseDriver();

            UnityTransportSockets.ChangeLocalStateToDisconnected(TransportManager, Invoker.Server, Connection, disconnectReason);

            return ConnectionStateChangeResult.Success;
        }

        /// <summary>
        /// Closes one remote client's driver connection and tells the engine it is gone.
        /// </summary>
        /// <param name="connection">The client to drop.</param>
        /// <param name="isAfterDelivery">True to hand the driver the frame's sends before the close, so a reason staged this frame goes out.</param>
        /// <returns>The result of the disconnect.</returns>
        private ConnectionStateChangeResult DisconnectRemoteClient(Connection connection, bool isAfterDelivery)
        {
            if (!IsListening)
                return ConnectionStateChangeResult.InvalidSocketState;

            if (connection is null || !_networkConnectionsByConnection.Remove(connection, out NetworkConnection networkConnection))
                return ConnectionStateChangeResult.InvalidConnection;

            _connectionsByNetworkConnection.Remove(networkConnection);

            bool isDeparted = _departedNetworkConnections.Remove(networkConnection);

            _departureReasonsByNetworkConnection.Remove(networkConnection, out string departureReason);

            if (!networkConnection.IsCreated)
            {
                ClearCollection(IncomingPackets);

                // The host's own client is told its server dropped it, as a remote client would be, once what it was already sent has dispatched.
                _unityTransportSockets.ClientSocket.OnLoopbackDropped();

                return NotifyRemoteDisconnected(connection, TakeLoopbackIdBySocket());
            }

            // A departed client's link is closed already, and the driver has forgotten it.
            if (!isDeparted)
            {
                if (isAfterDelivery)
                    FlushSends();

                _driver.Disconnect(networkConnection);
            }

            _sendQueue.Discard(networkConnection);
            UnityTransportDriverIO.DiscardSplitPacket(_splitPackets, networkConnection);

            return NotifyRemoteDisconnected(connection, connection.IdBySocket, departureReason);
        }

        /// <summary>
        /// Accepts a client the driver accepted, unless the server is full or <see cref="UnityTransportSockets.ConnectingClientFilter"/> refuses it.
        /// </summary>
        /// <param name="networkConnection">The driver connection the client arrived on.</param>
        /// <param name="connectPayload">The bytes the client sent with its request to connect, or an empty span when it sent none.</param>
        /// <remarks>A refused client is closed without a reason, because a Unity Transport disconnect carries none.</remarks>
        private void AcceptOrRefuse(NetworkConnection networkConnection, ReadOnlySpan<byte> connectPayload)
        {
            uint maximumConnections = _unityTransportSockets.ServerConfiguration.MaximumConnections;
            string remoteAddress = UnityTransportDriverIO.GetBareAddress(_driver.GetRemoteEndpoint(networkConnection).ToFixedStringNoPort().ToString());

            if (maximumConnections is not ServerConfiguration.UnsetMaximumConnections && _networkConnectionsByConnection.Count >= maximumConnections)
            {
                Logger<UnityTransportServerSocket>.LogInformation($"Client [{remoteAddress}] was refused: the server is full.");
                _driver.Disconnect(networkConnection);

                return;
            }

            UnityTransportSockets.ConnectingClientFilterHandler connectingClientFilter = _unityTransportSockets.ConnectingClientFilter;

            if (connectingClientFilter is not null && !connectingClientFilter(remoteAddress, connectPayload))
            {
                Logger<UnityTransportServerSocket>.LogInformation($"Client [{remoteAddress}] was refused by the connecting-client filter.");
                _driver.Disconnect(networkConnection);

                return;
            }

            TryAdmitClient(networkConnection, remoteAddress);
        }

        /// <summary>
        /// Registers a client with the engine.
        /// </summary>
        /// <param name="networkConnection">The driver connection carrying it, or <c>default</c> for this peer's own client.</param>
        /// <param name="remoteAddress">Where it connected from.</param>
        /// <returns><see langword="true"/> when the engine admitted the client, or dropped it while admitting it.</returns>
        /// <remarks>
        /// This peer's own client is admitted on the client socket's Connection rather than one rented here, so the engine can tell it is
        /// the host's own; the address is written onto it. It passes neither the full check nor the filter. Both maps are filled before the
        /// engine hears of the client, because admitting it runs its authentication synchronously. A remote client that cannot be
        /// registered is disconnected.
        /// </remarks>
        private bool TryAdmitClient(NetworkConnection networkConnection, string remoteAddress)
        {
            bool isLoopback = !networkConnection.IsCreated;

            if (!_idBySocketPool.EnsureRent(out uint idBySocket))
            {
                Logger<UnityTransportServerSocket>.LogWarning($"Client [{remoteAddress}] was refused: the server has no socket id to give it.");

                if (!isLoopback)
                    _driver.Disconnect(networkConnection);

                return false;
            }

            Connection connection;

            if (isLoopback)
            {
                connection = _unityTransportSockets.ClientSocket.Connection;
                connection.SetRemoteAddress(remoteAddress);
                _loopbackIdBySocket = idBySocket;
            }
            else
            {
                connection = ResettableObjectPool<Connection>.Rent();
                connection.Initialize(idBySocket, isEmulated: false, Transport, remoteAddress);
            }

            _connectionsByNetworkConnection[networkConnection] = connection;
            _networkConnectionsByConnection[connection] = networkConnection;

            ConnectionStateChangeResult connectionStateChangeResult = TransportManager.SetRemoteConnectionStateAsConnected(idBySocket, connection);

            // A client the engine dropped while admitting it has been released already, by the disconnect that dropped it.
            if (connectionStateChangeResult is ConnectionStateChangeResult.Success || !_networkConnectionsByConnection.ContainsKey(connection))
                return true;

            Logger<UnityTransportServerSocket>.LogError($"Client [{remoteAddress}] could not be registered: [{connectionStateChangeResult}].");

            _connectionsByNetworkConnection.Remove(networkConnection);
            _networkConnectionsByConnection.Remove(connection);
            _idBySocketPool.ReturnUnsafe(idBySocket);

            // Borrowed from the client socket, which alone returns it to the pool, so it is released rather than pooled.
            if (isLoopback)
            {
                _loopbackIdBySocket = Connection.UnsetId;
                connection.ReleaseServerRole();
            }
            else
            {
                ResettableObjectPool<Connection>.Return(connection);
                _driver.Disconnect(networkConnection);
            }

            return false;
        }

        /// <summary>
        /// Takes the socket id this peer's own client was admitted with.
        /// </summary>
        /// <returns>The id, or <see cref="Connection.UnsetId"/> when it was not paired.</returns>
        private uint TakeLoopbackIdBySocket()
        {
            uint idBySocket = _loopbackIdBySocket;
            _loopbackIdBySocket = Connection.UnsetId;

            return idBySocket;
        }

        /// <summary>
        /// Tells the engine a remote client has gone, and returns its socket id once the engine has let it go.
        /// </summary>
        /// <param name="connection">The departed client.</param>
        /// <param name="idBySocket">The id the client was admitted with, read before the engine may recycle the Connection.</param>
        /// <param name="disconnectReason">Why the link closed, given to the game, or <see langword="null"/> when this peer closed it.</param>
        /// <returns>The result of the state change.</returns>
        /// <remarks>
        /// The engine refuses a client that was never registered or has already left, so no id goes back twice. A departure handler can
        /// shut the transport down, which returns this socket and its id pool, so the id goes back only while the socket is still in use.
        /// </remarks>
        private ConnectionStateChangeResult NotifyRemoteDisconnected(Connection connection, uint idBySocket, string disconnectReason = null)
        {
            ConnectionStateChangeResult connectionStateChangeResult = SetRemoteConnectionStateAsDisconnected(connection, disconnectReason);

            if (connectionStateChangeResult is ConnectionStateChangeResult.Success && TransportManager is not null)
                _idBySocketPool.ReturnUnsafe(idBySocket);

            return connectionStateChangeResult;
        }

        /// <summary>
        /// Closes a client's link after a failure of its own, and has the engine told on the next pass.
        /// </summary>
        /// <param name="networkConnection">The client's driver connection.</param>
        /// <remarks>
        /// The waiting reliable packets and split packet are released, and the client joins the departed, so what it sent before is still
        /// heard and nothing more is read from or sent to it.
        /// </remarks>
        private void CloseLink(NetworkConnection networkConnection)
        {
            if (_departedNetworkConnections.Contains(networkConnection))
                return;

            _driver.Disconnect(networkConnection);
            _sendQueue.Discard(networkConnection);
            UnityTransportDriverIO.DiscardSplitPacket(_splitPackets, networkConnection);
            _departedNetworkConnections.Add(networkConnection);
        }

        /// <summary>
        /// Tells the engine a client whose link the driver closed during the previous pass is gone.
        /// </summary>
        /// <param name="networkConnection">The departed client's driver connection.</param>
        private void DropDepartedClient(NetworkConnection networkConnection)
        {
            if (!_connectionsByNetworkConnection.Remove(networkConnection, out Connection connection))
                return;

            _networkConnectionsByConnection.Remove(connection);
            _departureReasonsByNetworkConnection.Remove(networkConnection, out string departureReason);

            NotifyRemoteDisconnected(connection, connection.IdBySocket, departureReason);
        }

        /// <summary>
        /// Unpairs this peer's own client when its link drops by any path other than this transport's own, such as the engine walking it down.
        /// </summary>
        /// <param name="connectionStateChange">The change.</param>
        /// <param name="localConnectionState">The state the role moved to.</param>
        /// <param name="isServerStarted">True when this peer's server is running.</param>
        /// <remarks>
        /// Heard while the client link's Connection still names its roster entry, so the server can still release it. A drop this transport
        /// makes itself has already unpaired, and finds nothing here.
        /// </remarks>
        private void OnLocalConnectionStateChanged(ConnectionStateChange connectionStateChange, LocalConnectionState localConnectionState, bool isServerStarted)
        {
            if (connectionStateChange.Invoker is not Invoker.Client || localConnectionState is not LocalConnectionState.Disconnected)
                return;

            if (!_connectionsByNetworkConnection.TryGetValue(default, out Connection loopbackConnection) || !ReferenceEquals(connectionStateChange.Connection, loopbackConnection))
                return;

            _unityTransportSockets.ClientSocket.OnLoopbackDropped();
            UnpairLoopbackClient();
        }

        /// <summary>
        /// Disposes the driver, if one is created.
        /// </summary>
        private void ReleaseDriver()
        {
            if (_driver.IsCreated)
                _driver.Dispose();

            _driver = default;
            _isDriverSimulated = false;
            _isRelay = false;
            _connectionsByNetworkConnection.Clear();
            _networkConnectionsByConnection.Clear();
            _departedNetworkConnections.Clear();
            _departureReasonsByNetworkConnection.Clear();
            _sendQueue.Clear();
            UnityTransportDriverIO.DiscardSplitPackets(_splitPackets);
        }

        /// <inheritdoc/>
        /// <remarks>The socket is returned only after it has stopped, so its driver is already disposed; it is disposed here too in case it was not.</remarks>
        public override void OnReturn()
        {
            if (TransportManager is not null)
                LocalConnectionStateChanged -= OnLocalConnectionStateChanged;

            ReleaseDriver();
            _idBySocketPool.OnReturn();
            ClearCollection(IncomingPackets);

            _loopbackIdBySocket = Connection.UnsetId;
            _unityTransportSockets = null;

            base.OnReturn();
        }
    }
}
#endif
