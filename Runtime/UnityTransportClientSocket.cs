#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CodeBoost.Logging;
using Nucleus.Connections;
using Nucleus.Packets;
using Nucleus.Transports;
using Nucleus.Transports.Sockets;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Error;
using Unity.Networking.Transport.Relay;
using Unity.Networking.Transport.Utilities;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// The client half of <see cref="UnityTransportSockets"/>: dials <see cref="UnityTransportSockets.RemoteAddress"/>, or the Relay server,
    /// on its own <see cref="NetworkDriver"/>, or pairs in process with this peer's own server.
    /// </summary>
    /// <remarks>Inbound packets are attributed to the server socket's Connection, which is what the engine expects of a client.</remarks>
    public class UnityTransportClientSocket : CommonSocket
    {
        /// <inheritdoc/>
        public override bool IsServer { get; protected set; } = false;
        /// <inheritdoc/>
        public override bool IsEmulated { get; protected set; } = false;
        /// <summary>
        /// The transport this socket belongs to, which holds the settings it reads.
        /// </summary>
        private UnityTransportSockets _unityTransportSockets;
        /// <summary>
        /// The driver the client dials on, not created while the client is stopped or paired in process.
        /// </summary>
        private NetworkDriver _driver;
        /// <summary>
        /// True while the driver was created with Unity Transport's simulator layer.
        /// </summary>
        private bool _isDriverSimulated;
        /// <summary>
        /// The client's connection to the server.
        /// </summary>
        private NetworkConnection _networkConnection;
        /// <summary>
        /// The pipeline the reliable channel rides.
        /// </summary>
        private NetworkPipeline _reliablePipeline;
        /// <summary>
        /// The pipeline the unreliable channel rides.
        /// </summary>
        private NetworkPipeline _unreliablePipeline;
        /// <summary>
        /// True while this client is paired in process with this peer's own server, with no driver of its own.
        /// </summary>
        private bool _isLocallyPaired;
        /// <summary>
        /// True while the driver dials through a Relay allocation, whose status is read after each update.
        /// </summary>
        private bool _isRelay;
        /// <summary>
        /// The reliable packets waiting for room in the driver.
        /// </summary>
        private readonly UnityTransportSendQueue _sendQueue = new();
        /// <summary>
        /// The pieces received so far of the server's split reliable packet.
        /// </summary>
        private readonly Dictionary<NetworkConnection, ArraySegment<byte>> _splitPackets = new();

        /// <inheritdoc/>
        public override void Initialize(Transport transport)
        {
            base.Initialize(transport);

            InitializeConnection();

            _unityTransportSockets = (UnityTransportSockets)transport;
        }

        /// <summary>
        /// Hands the frame's sends to the network.
        /// </summary>
        internal void FlushSends()
        {
            if (!_driver.IsCreated)
                return;

            _driver.ScheduleFlushSend().Complete();
            _sendQueue.OnFlushed();
        }

        /// <summary>
        /// Reads what the driver adds to, and can carry in, one packet on a channel's pipeline.
        /// </summary>
        /// <param name="channel">The channel whose pipeline to read.</param>
        /// <param name="headerBytes">The widest header the driver puts on a packet there, in bytes.</param>
        /// <param name="payloadBytes">The largest payload one packet there carries to the server, in bytes.</param>
        /// <returns><see langword="true"/> while the client has a driver to read.</returns>
        internal bool TryMeasurePipeline(Channel channel, out int headerBytes, out int payloadBytes)
        {
            headerBytes = 0;
            payloadBytes = 0;

            if (!_driver.IsCreated)
                return false;

            NetworkPipeline pipeline = channel is Channel.Reliable ? _reliablePipeline : _unreliablePipeline;
            headerBytes = _driver.MaxHeaderSize(pipeline);
            payloadBytes = _driver.GetMaxSupportedPayloadSize(_networkConnection, pipeline);

            return true;
        }

        /// <summary>
        /// Reads Unity Transport's live status of the client's link to the server.
        /// </summary>
        /// <param name="connectionStatus">The status, when the client has a connected link to read.</param>
        /// <returns><see langword="true"/> while the client rides a connected driver link; a client paired in process has none.</returns>
        internal bool TryGetConnectionStatus(out UnityTransportConnectionStatus connectionStatus)
        {
            connectionStatus = default;

            if (!_driver.IsCreated || !_networkConnection.IsCreated || _driver.GetConnectionState(_networkConnection) is not NetworkConnection.State.Connected)
                return false;

            connectionStatus = new(_driver.GetConnectionStatistics(_networkConnection), _sendQueue.GetQueuedBytes(_networkConnection));

            return true;
        }

        /// <summary>
        /// Gives the driver new simulator parameters.
        /// </summary>
        /// <param name="networkSimulatorParameter">The parameters to apply.</param>
        /// <returns><see langword="false"/> when the client has a driver created without the simulator layer, which cannot take them; otherwise <see langword="true"/>, including when it has no driver.</returns>
        internal bool TryModifyNetworkSimulator(NetworkSimulatorParameter networkSimulatorParameter)
        {
            if (!_driver.IsCreated)
                return true;

            if (!_isDriverSimulated)
                return false;

            _driver.ModifyNetworkSimulatorParameters(networkSimulatorParameter);

            return true;
        }

        /// <summary>
        /// Leaves the server, or unpairs from this peer's own, and walks the client's state down.
        /// </summary>
        /// <returns>The result of the stop.</returns>
        /// <remarks>A link the engine has yet to walk down, such as one whose server dropped it in process, is walked down here too.</remarks>
        internal ConnectionStateChangeResult Stop()
        {
            if (!_isLocallyPaired && !_driver.IsCreated && Connection.LocalState is LocalConnectionState.Disconnected)
                return ConnectionStateChangeResult.AlreadyInState;

            if (_isLocallyPaired)
                DisconnectLocallyPaired();
            else
                ReleaseDriver();

            UnityTransportSockets.ChangeLocalStateToDisconnected(TransportManager, NetworkRole.Client, Connection);

            return ConnectionStateChangeResult.Success;
        }

        /// <summary>
        /// Ends the in-process pairing from the server's side, which has dropped this peer's own client or heard its link drop.
        /// </summary>
        /// <remarks>
        /// The link is dropped once the packets the server already handed over, a kick's reason among them, have dispatched; they stay
        /// queued for the next receive.
        /// </remarks>
        internal void NotifyLocalPairingStopped()
        {
            if (!_isLocallyPaired)
                return;

            _isLocallyPaired = false;

            if (State is LocalConnectionState.Connected)
                DeferLocalClientLinkDrop();
        }

        /// <summary>
        /// Takes a packet this peer's own server sent its paired client, for the next receive.
        /// </summary>
        /// <param name="incomingPacket">The packet, owning its payload.</param>
        internal void EnqueueLocalPacket(IncomingPacket incomingPacket) => IncomingPackets.Enqueue(incomingPacket);

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> ConnectAsync() => GetResultTask(Start());

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> DisconnectAsync() => GetResultTask(Stop());

        /// <inheritdoc/>
        protected override void SendPacket(OutgoingPacket outgoingPacket)
        {
            if (_isLocallyPaired)
            {
                if (State is LocalConnectionState.Connected && _unityTransportSockets.ServerSocket.TryReceiveLocalPacket(outgoingPacket))
                    Nucleus.Managers.Transports.TransportManager.NotifyPacketOffloaded(outgoingPacket);
                else
                    Nucleus.Managers.Transports.TransportManager.NotifyPacketFailed(outgoingPacket);

                return;
            }

            if (!_driver.IsCreated || Connection.LocalState is not LocalConnectionState.Connected)
            {
                Nucleus.Managers.Transports.TransportManager.NotifyPacketFailed(outgoingPacket);

                return;
            }

            if (outgoingPacket.Channel is Channel.Reliable)
            {
                if (_sendQueue.TrySendReliable(ref _driver, _reliablePipeline, _networkConnection, outgoingPacket.Payload, _unityTransportSockets.MaximumQueuedReliableBytes, out StatusCode reliableStatusCode))
                {
                    Nucleus.Managers.Transports.TransportManager.NotifyPacketOffloaded(outgoingPacket);
                }
                else
                {
                    NetworkConnection refusedNetworkConnection = _networkConnection;

                    Nucleus.Managers.Transports.TransportManager.NotifyPacketFailed(outgoingPacket);

                    // The handlers see the Connection still connected. One of them may drop the client, so the drop waits on the link being the same.
                    _unityTransportSockets.NotifySendFailed(NetworkRole.Client, _unityTransportSockets.ServerSocket.Connection, Channel.Reliable, reliableStatusCode);

                    if (_driver.IsCreated && _networkConnection == refusedNetworkConnection)
                        DropRefusedLink();
                }

                return;
            }

            if (UnityTransportDriverIO.TrySendUnreliable(ref _driver, _unreliablePipeline, _networkConnection, outgoingPacket.Payload, out StatusCode unreliableStatusCode))
            {
                Nucleus.Managers.Transports.TransportManager.NotifyPacketOffloaded(outgoingPacket);
            }
            else
            {
                _unityTransportSockets.NotifySendFailed(NetworkRole.Client, _unityTransportSockets.ServerSocket.Connection, Channel.Unreliable, unreliableStatusCode);
                Nucleus.Managers.Transports.TransportManager.NotifyPacketFailed(outgoingPacket);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Hands over what this peer's own server sent in process, even after it dropped the pairing, then updates the driver, walks the
        /// client up or down and collects data as the driver's events say.
        /// </remarks>
        protected override void ReceivePackets(ref List<IncomingPacket> receivedPackets)
        {
            while (IncomingPackets.TryDequeue(out IncomingPacket incomingPacket))
                receivedPackets.Add(incomingPacket);

            if (!_driver.IsCreated)
                return;

            _driver.ScheduleUpdate().Complete();

            // An invalid allocation raises no driver event, so the status is read after each update.
            if (_isRelay && _driver.GetRelayConnectionStatus() is RelayConnectionStatus.AllocationInvalid)
            {
                Logger<UnityTransportClientSocket>.LogError("The Relay allocation is invalid, because it was refused or timed out, so the client's link dropped.");
                DropLink(UnityTransportSockets.RelayAllocationInvalidText);

                return;
            }

            Connection serverConnection = _unityTransportSockets.ServerSocket.Connection;
            NetworkEvent.Type eventType;

            while (_driver.IsCreated && (eventType = _driver.PopEventForConnection(_networkConnection, out DataStreamReader reader, out NetworkPipeline pipeline)) is not NetworkEvent.Type.Empty)
            {
                switch (eventType)
                {
                    case NetworkEvent.Type.Connect:
                        UnityTransportSockets.TryChangeLocalState(TransportManager, NetworkRole.Client, LocalConnectionState.Connected, Connection);
                        break;
                    case NetworkEvent.Type.Data:
                        if (pipeline != _reliablePipeline)
                            receivedPackets.Add(new(UnityTransportDriverIO.CopyPayload(ref reader), Channel.Unreliable, serverConnection));
                        else if (UnityTransportDriverIO.TryReadReliablePacket(ref reader, _networkConnection, _splitPackets, UnityTransportSockets.UnsetMaximumClientPacketBytes, out ArraySegment<byte> payload, out bool _))
                            receivedPackets.Add(new(payload, Channel.Reliable, serverConnection));

                        break;
                    case NetworkEvent.Type.Disconnect:
                    {
                        DisconnectReason disconnectReason = (DisconnectReason)reader.ReadByte();
                        UnityTransportSockets.LogClosed("The link to the server", disconnectReason);

                        // Unity Transport opens the link before the server's validator or a full server closes it, so admission is what tells a refusal apart.
                        _unityTransportSockets.IsLastConnectRejected = disconnectReason is DisconnectReason.ClosedByRemote && !Connection.IsAuthenticated;

                        // The driver has forgotten the connection already, so there is nothing to close.
                        _networkConnection = default;

                        DropLink(UnityTransportSockets.GetCloseText(disconnectReason));

                        break;
                    }
                }
            }

            // Drained after the events, so a link the server closed is released before anything more is sent on it.
            if (_driver.IsCreated && !_sendQueue.TryDrain(ref _driver, _reliablePipeline, _networkConnection, out StatusCode drainStatusCode))
            {
                NetworkConnection refusedNetworkConnection = _networkConnection;

                // The handlers see the Connection still connected. One of them may drop the client, so the drop waits on the link being the same.
                _unityTransportSockets.NotifySendFailed(NetworkRole.Client, serverConnection, Channel.Reliable, drainStatusCode);

                if (_driver.IsCreated && _networkConnection == refusedNetworkConnection)
                    DropRefusedLink();
            }
        }

        /// <summary>
        /// Pairs with this peer's own server when it runs, otherwise creates the driver and starts connecting through Relay or to
        /// <see cref="UnityTransportSockets.RemoteAddress"/>.
        /// </summary>
        /// <returns>The result of the start. A dialled link is still connecting when this returns.</returns>
        /// <remarks>
        /// The order is this peer's own server, then the Relay data under Relay, then the address, and a client with none of them refuses
        /// to start.
        /// </remarks>
        private ConnectionStateChangeResult Start()
        {
            if (_isLocallyPaired || _driver.IsCreated)
                return ConnectionStateChangeResult.AlreadyInState;

            // Fresh Connections, so a new link carries none of the last one's ticks or authentication.
            RecycleConnection();

            UnityTransportServerSocket serverSocket = _unityTransportSockets.ServerSocket;
            serverSocket.RecycleStandInUnlessHosting();

            ReturnPackets(IncomingPackets);

            _unityTransportSockets.IsLastConnectRejected = false;

            string remoteAddress = _unityTransportSockets.RemoteAddress;
            bool isRelay = _unityTransportSockets.Addressing is UnityTransportAddressing.Relay;

            // A peer running its own server only ever joins that server, so an address left over from an earlier join is ignored.
            if (serverSocket.IsListening)
            {
                if (!isRelay && !string.IsNullOrWhiteSpace(remoteAddress))
                    Logger<UnityTransportClientSocket>.LogWarning($"Ignoring the address [{remoteAddress}] because this peer is running a server, whose client joins it. Stop the server first to join another.");

                return ConnectLocallyPaired(serverSocket);
            }

            if (isRelay)
            {
                if (_unityTransportSockets.RelayServerData is null)
                {
                    Logger<UnityTransportClientSocket>.LogError($"The client cannot start under Relay: set [{nameof(UnityTransportSockets)}.{nameof(UnityTransportSockets.RelayServerData)}].");

                    return ConnectionStateChangeResult.UnspecifiedError;
                }

                return OpenConnection(_unityTransportSockets.IsRelayWebSocket, _unityTransportSockets.RelayServerData.Value.Endpoint, hostName: null, port: 0);
            }

            if (string.IsNullOrWhiteSpace(remoteAddress))
            {
                Logger<UnityTransportClientSocket>.LogError($"No server to join. Set [{nameof(UnityTransportSockets)}.{nameof(UnityTransportSockets.RemoteAddress)}] or [{nameof(UnityTransportSockets)}.{nameof(UnityTransportSockets.RelayServerData)}], or start this peer's server first.");

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            if (!UnityTransportDriverIO.TryParseEndpoint(remoteAddress, _unityTransportSockets.Configuration.ServerPort, out NetworkEndpoint serverEndpoint, out string hostName, out ushort port, isPortForced: false))
            {
                Logger<UnityTransportClientSocket>.LogError($"[{remoteAddress}] is not an IP address or a host name, such as 203.0.113.7:7777, [2001:db8::7]:7777 or game.example.com:7777.");

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            UnityTransportAddressing addressing = _unityTransportSockets.Addressing;
            bool isWebSocket = addressing is UnityTransportAddressing.WebSocket || (addressing is UnityTransportAddressing.UdpAndWebSocket && UnityTransportSockets.IsWebGlPlayer);

            // A secure WebSocket on WebGL connects to the common name and uses only the port of the address.
            if (UnityTransportSockets.IsWebGlPlayer && hostName is not null && !string.IsNullOrEmpty(_unityTransportSockets.ServerCommonName))
            {
                serverEndpoint = NetworkEndpoint.LoopbackIpv4.WithPort(port);
                hostName = null;
            }

            return OpenConnection(isWebSocket, serverEndpoint, hostName, port);
        }

        /// <summary>
        /// Creates the driver and starts connecting.
        /// </summary>
        /// <param name="isWebSocket">True to dial over WebSocket, false over UDP.</param>
        /// <param name="serverEndpoint">The endpoint to dial, used when <paramref name="hostName"/> is <see langword="null"/>.</param>
        /// <param name="hostName">The host name the driver looks up, or <see langword="null"/> to dial the endpoint.</param>
        /// <param name="port">The port to dial on the host name.</param>
        /// <returns>The result of the start. The link is still connecting when this returns, and a host name that cannot be found ends it with a logged close.</returns>
        private ConnectionStateChangeResult OpenConnection(bool isWebSocket, NetworkEndpoint serverEndpoint, string hostName, ushort port)
        {
            if (UnityTransportSockets.IsWebGlPlayer && !isWebSocket)
            {
                Logger<UnityTransportClientSocket>.LogError($"A WebGL player cannot dial over UDP. Set [{nameof(UnityTransportSockets)}.{nameof(UnityTransportSockets.Addressing)}] to [{nameof(UnityTransportAddressing.WebSocket)}], [{nameof(UnityTransportAddressing.UdpAndWebSocket)}] or a WebSocket Relay.");

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            byte[] connectPayload = _unityTransportSockets.ConnectPayload;

            if (connectPayload is not null && connectPayload.Length > UnityTransportSockets.MaximumConnectPayloadBytes)
            {
                Logger<UnityTransportClientSocket>.LogError($"The client cannot start: [{nameof(UnityTransportSockets)}.{nameof(UnityTransportSockets.ConnectPayload)}] holds [{connectPayload.Length}] bytes and a connect payload is at most [{UnityTransportSockets.MaximumConnectPayloadBytes}].");

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            if (!_unityTransportSockets.IsWebSocketPathValid(isWebSocket))
                return ConnectionStateChangeResult.UnspecifiedError;

            if (!UnityTransportSockets.TryChangeLocalState(TransportManager, NetworkRole.Client, LocalConnectionState.Connecting, Connection))
                return ConnectionStateChangeResult.UnspecifiedError;

            // Malformed security settings, such as a certificate that is not PEM, make the driver's creation throw.
            try
            {
                _unityTransportSockets.Configuration.MaximumTransmissionUnit = (ushort)_unityTransportSockets.CreateDriver(isServer: false, isWebSocket, out _driver, out _reliablePipeline, out _unreliablePipeline);
            }
            catch (Exception exception)
            {
                Logger<UnityTransportClientSocket>.LogError($"The client driver could not be created, so check [{nameof(UnityTransportSockets.CaCertificatePem)}], [{nameof(UnityTransportSockets.ServerCommonName)}] and [{nameof(UnityTransportSockets.RelayServerData)}]: [{exception.Message}].");
                Stop();

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            _isDriverSimulated = _unityTransportSockets.IsSimulatingNetworkConditions;
            _isRelay = _unityTransportSockets.Addressing is UnityTransportAddressing.Relay;
            _sendQueue.SetSendQueueCapacity(_unityTransportSockets.GetQueueCapacity(isServer: false));

            if (connectPayload is { Length: > 0 })
            {
                NativeArray<byte> connectPayloadArray = new(connectPayload, Allocator.Temp);

                try
                {
                    _networkConnection = hostName is null ? _driver.Connect(serverEndpoint, connectPayloadArray) : _driver.Connect(new FixedString512Bytes(hostName), port, connectPayloadArray);
                }
                finally
                {
                    connectPayloadArray.Dispose();
                }
            }
            else
            {
                _networkConnection = hostName is null ? _driver.Connect(serverEndpoint) : _driver.Connect(new FixedString512Bytes(hostName), port);
            }

            string target = hostName is null ? serverEndpoint.ToString() : $"{hostName}:{port}";

            if (_networkConnection.IsCreated)
            {
                Logger<UnityTransportClientSocket>.LogInformation($"Connecting to [{target}] over [{_unityTransportSockets.Addressing}].");

                return ConnectionStateChangeResult.Success;
            }

            Logger<UnityTransportClientSocket>.LogError($"Unity Transport refused to connect to [{target}].");
            Stop();

            return ConnectionStateChangeResult.UnspecifiedError;
        }

        /// <summary>
        /// Pairs the client with this peer's own running server.
        /// </summary>
        /// <param name="serverSocket">This peer's server socket.</param>
        /// <returns>The result of the start.</returns>
        /// <remarks>
        /// The pairing is recorded before the server admits the client, because admitting it runs its authentication synchronously, and
        /// anything sent from there must find this socket already paired.
        /// </remarks>
        private ConnectionStateChangeResult ConnectLocallyPaired(UnityTransportServerSocket serverSocket)
        {
            if (!TryDriveLocalStateTo(NetworkRole.Client, LocalConnectionState.Connected))
            {
                UnityTransportSockets.TryChangeLocalState(TransportManager, NetworkRole.Client, LocalConnectionState.Disconnected, Connection);

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            _isLocallyPaired = true;

            if (serverSocket.TryPairLocalClient())
                return ConnectionStateChangeResult.Success;

            Stop();

            return ConnectionStateChangeResult.UnspecifiedError;
        }

        /// <summary>
        /// Ends the in-process pairing, telling the server its own client left while the client's Connection still names its roster entry.
        /// </summary>
        private void DisconnectLocallyPaired()
        {
            _isLocallyPaired = false;
            ReturnPackets(IncomingPackets);

            _unityTransportSockets.ServerSocket.UnpairLocalClient();
        }

        /// <summary>
        /// Releases the driver after the other end or a timeout closed the link, and walks the client's state down.
        /// </summary>
        /// <param name="disconnectReason">Why the link went down, given to the game, or <see langword="null"/> for none.</param>
        /// <remarks>A link that was up drops once the packets read in this pass, a kick's reason among them, have dispatched.</remarks>
        private void DropLink(string disconnectReason)
        {
            bool isConnected = Connection.LocalState is LocalConnectionState.Connected;

            ReleaseDriver();

            if (isConnected)
                DeferLocalClientLinkDrop(disconnectReason);
            else
                UnityTransportSockets.ChangeLocalStateToDisconnected(TransportManager, NetworkRole.Client, Connection, disconnectReason);
        }

        /// <summary>
        /// Drops the link after the driver refused a reliable packet, once the packets already read have dispatched.
        /// </summary>
        private void DropRefusedLink()
        {
            ReleaseDriver();
            DeferLocalClientLinkDrop();
        }

        /// <summary>
        /// Tells the server the client is leaving, if it is linked, and disposes the driver.
        /// </summary>
        private void ReleaseDriver()
        {
            if (_driver.IsCreated)
            {
                // The disconnect is queued in the driver, so one more update sends it before it is disposed.
                if (_networkConnection.IsCreated)
                {
                    _driver.Disconnect(_networkConnection);
                    _driver.ScheduleUpdate().Complete();
                }

                _driver.Dispose();
            }

            _driver = default;
            _isDriverSimulated = false;
            _isRelay = false;
            _networkConnection = default;
            _sendQueue.Clear();
            UnityTransportDriverIO.DiscardSplitPackets(_splitPackets);
        }

        /// <inheritdoc/>
        /// <remarks>The socket is returned only after it has stopped, so its driver is already disposed; it is disposed here too in case it was not.</remarks>
        public override void OnReturn()
        {
            ReleaseDriver();
            ReturnPackets(IncomingPackets);

            _isLocallyPaired = false;
            _unityTransportSockets = null;

            base.OnReturn();
        }
    }
}
#endif
