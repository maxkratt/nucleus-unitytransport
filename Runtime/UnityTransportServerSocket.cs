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

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// The server half of <see cref="UnityTransportSockets"/>: listens on its own <see cref="NetworkDriver"/> and treats every client the
    /// driver accepts, and this peer's own client paired in process, as an ordinary remote Connection.
    /// </summary>
    /// <remarks>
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
        /// True while the server is listening.
        /// </summary>
        internal bool IsListening => _driver.IsCreated;
        /// <summary>
        /// The transport this socket belongs to, which holds the settings it reads.
        /// </summary>
        private UnityTransportSockets _unityTransportSockets;
        /// <summary>
        /// The driver the server listens on, not created while the server is stopped.
        /// </summary>
        private NetworkDriver _driver;
        /// <summary>
        /// The pipeline the reliable channel rides.
        /// </summary>
        private NetworkPipeline _reliablePipeline;
        /// <summary>
        /// The pipeline the unreliable channel rides.
        /// </summary>
        private NetworkPipeline _unreliablePipeline;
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
            if (IsListening)
                _driver.ScheduleFlushSend().Complete();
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
        /// has no linger, so a reason sent just before can be lost to packet loss, which the reliable channel would have recovered.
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

            bool isReliable = outgoingPacket.Channel is Channel.Reliable;

            if (UnityTransportDriverIO.TrySend(ref _driver, isReliable ? _reliablePipeline : _unreliablePipeline, networkConnection, outgoingPacket.Payload, isReliable))
                Nucleus.Managers.Transports.TransportManager.PacketOffloaded(outgoingPacket);
            else
                Nucleus.Managers.Transports.TransportManager.PacketFailed(outgoingPacket);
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

            NetworkConnection acceptedNetworkConnection;

            // Admitting a client runs its authentication, which can stop the server and dispose the driver.
            while (IsListening && (acceptedNetworkConnection = _driver.Accept()).IsCreated)
                AcceptOrRefuse(acceptedNetworkConnection);

            NetworkEvent.Type eventType;

            while (IsListening && (eventType = _driver.PopEvent(out NetworkConnection networkConnection, out DataStreamReader reader, out NetworkPipeline pipeline)) is not NetworkEvent.Type.Empty)
            {
                switch (eventType)
                {
                    case NetworkEvent.Type.Data:
                    {
                        if (_connectionsByNetworkConnection.TryGetValue(networkConnection, out Connection sender))
                            receivedPackets.Add(new(UnityTransportDriverIO.CopyPayload(ref reader), UnityTransportSockets.GetChannel(pipeline, _reliablePipeline), sender));

                        break;
                    }
                    case NetworkEvent.Type.Disconnect:
                    {
                        DisconnectReason disconnectReason = (DisconnectReason)reader.ReadByte();

                        // The engine hears of the departure on the next pass, after the packets read in this one have dispatched.
                        if (_connectionsByNetworkConnection.ContainsKey(networkConnection))
                        {
                            UnityTransportSockets.LogClosed("A client", disconnectReason);
                            _departedNetworkConnections.Add(networkConnection);
                        }
                        else
                        {
                            Logger<UnityTransportServerSocket>.LogInformation($"A connection that was not admitted closed: [{disconnectReason}].");
                        }

                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Creates the driver, binds it to <see cref="Configuration.Port"/> and listens.
        /// </summary>
        /// <returns>The result of the start.</returns>
        private ConnectionStateChangeResult Start()
        {
            if (IsListening)
                return ConnectionStateChangeResult.AlreadyInState;

            // A fresh Connection, so the new server's bookkeeping starts clean rather than carrying the last session's ticks.
            RecycleConnection();

            Configuration configuration = _unityTransportSockets.Configuration;

            if (!UnityTransportDriverIO.TryParseEndpoint(configuration.BindAddress, configuration.Port, out NetworkEndpoint bindEndpoint, isPortForced: true))
            {
                Logger<UnityTransportServerSocket>.LogError($"The bind address [{configuration.BindAddress}] could not be read.");
                UnityTransportSockets.ChangeLocalState(TransportManager, Invoker.Server, LocalConnectionState.Disconnected, Connection);

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            _unityTransportSockets.CreateDriver(out _driver, out _reliablePipeline, out _unreliablePipeline);

            if (_driver.Bind(bindEndpoint) != 0 || _driver.Listen() != 0)
            {
                Logger<UnityTransportServerSocket>.LogError($"The server could not listen on [{bindEndpoint}].");
                ReleaseDriver();
                UnityTransportSockets.ChangeLocalState(TransportManager, Invoker.Server, LocalConnectionState.Disconnected, Connection);

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            if (TryDriveLocalStateTo(Invoker.Server, LocalConnectionState.Connected))
            {
                Logger<UnityTransportServerSocket>.LogInformation($"Unity Transport server listening on [{bindEndpoint}].");

                return ConnectionStateChangeResult.Success;
            }

            Stop();

            return ConnectionStateChangeResult.UnspecifiedError;
        }

        /// <summary>
        /// Drops every client, disposes the driver, and walks the server's state down.
        /// </summary>
        /// <returns>The result of the stop.</returns>
        private ConnectionStateChangeResult Stop()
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

            UnityTransportSockets.ChangeLocalStateToDisconnected(TransportManager, Invoker.Server, Connection);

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

            return NotifyRemoteDisconnected(connection, connection.IdBySocket);
        }

        /// <summary>
        /// Accepts a client the driver accepted, unless the server is full or <see cref="UnityTransportSockets.ConnectingClientFilter"/> refuses it.
        /// </summary>
        /// <param name="networkConnection">The driver connection the client arrived on.</param>
        /// <remarks>A refused client is closed without a reason, because a Unity Transport disconnect carries none.</remarks>
        private void AcceptOrRefuse(NetworkConnection networkConnection)
        {
            uint maximumConnections = _unityTransportSockets.ServerConfiguration.MaximumConnections;
            string remoteAddress = _driver.GetRemoteEndpoint(networkConnection).ToString();

            if (maximumConnections is not ServerConfiguration.UnsetMaximumConnections && _networkConnectionsByConnection.Count >= maximumConnections)
            {
                Logger<UnityTransportServerSocket>.LogInformation($"Client [{remoteAddress}] was refused: the server is full.");
                _driver.Disconnect(networkConnection);

                return;
            }

            UnityTransportSockets.ConnectingClientFilterHandler connectingClientFilter = _unityTransportSockets.ConnectingClientFilter;

            if (connectingClientFilter is not null && !connectingClientFilter(remoteAddress))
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
        /// <returns>The result of the state change.</returns>
        /// <remarks>
        /// The engine refuses a client that was never registered or has already left, so no id goes back twice. A departure handler can
        /// shut the transport down, which returns this socket and its id pool, so the id goes back only while the socket is still in use.
        /// </remarks>
        private ConnectionStateChangeResult NotifyRemoteDisconnected(Connection connection, uint idBySocket)
        {
            ConnectionStateChangeResult connectionStateChangeResult = SetRemoteConnectionStateAsDisconnected(connection);

            if (connectionStateChangeResult is ConnectionStateChangeResult.Success && TransportManager is not null)
                _idBySocketPool.ReturnUnsafe(idBySocket);

            return connectionStateChangeResult;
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
            NotifyRemoteDisconnected(connection, connection.IdBySocket);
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
            _connectionsByNetworkConnection.Clear();
            _networkConnectionsByConnection.Clear();
            _departedNetworkConnections.Clear();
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
