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
    /// driver accepts as a remote Connection.
    /// </summary>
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
        private readonly Dictionary<NetworkConnection, Connection> _connectionsByNetworkConnection = new();
        /// <summary>
        /// The driver connection carrying each remote client, so an outbound packet can be addressed.
        /// </summary>
        private readonly Dictionary<Connection, NetworkConnection> _networkConnectionsByConnection = new();
        /// <summary>
        /// Gives out the per-socket ids remote clients are known by, and takes back a departed client's id after a delay.
        /// </summary>
        private readonly DelayedUIntPool _idBySocketPool = new(isOwnTimerEnabled: false);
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

        /// <inheritdoc/>
        protected override void SweepIdPools() => _idBySocketPool.Sweep();

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> ConnectAsync() => GetResultTask(Start());

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> DisconnectAsync() => GetResultTask(Stop());

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> DisconnectRemoteClientAsync(Connection connection) => GetResultTask(DisconnectRemoteClient(connection));

        /// <inheritdoc/>
        /// <remarks>The frame's sends are flushed before the close, but delivery is not yet awaited.</remarks>
        protected override Task<ConnectionStateChangeResult> DisconnectRemoteClientAfterDeliveryAsync(Connection connection)
        {
            FlushSends();

            return GetResultTask(DisconnectRemoteClient(connection));
        }

        /// <inheritdoc/>
        protected override void SendPacket(OutgoingPacket outgoingPacket)
        {
            if (outgoingPacket.Receiver is null || !_networkConnectionsByConnection.TryGetValue(outgoingPacket.Receiver, out NetworkConnection networkConnection))
            {
                Nucleus.Managers.Transports.TransportManager.PacketFailed(outgoingPacket);

                return;
            }

            bool isReliable = outgoingPacket.Channel is Channel.Reliable;

            if (UnityTransportDriverIO.TrySend(ref _driver, isReliable ? _reliablePipeline : _unreliablePipeline, networkConnection, outgoingPacket.Payload, isReliable))
                Nucleus.Managers.Transports.TransportManager.PacketOffloaded(outgoingPacket);
            else
                Nucleus.Managers.Transports.TransportManager.PacketFailed(outgoingPacket);
        }

        /// <inheritdoc/>
        /// <remarks>Updates the driver, admits the clients it accepted, then drains every event it raised.</remarks>
        protected override void ReceivePackets(ref List<IncomingPacket> receivedPackets)
        {
            if (!IsListening)
                return;

            _driver.ScheduleUpdate().Complete();

            NetworkConnection acceptedNetworkConnection;

            // Admitting a client runs its authentication, which can stop the server and dispose the driver.
            while (IsListening && (acceptedNetworkConnection = _driver.Accept()).IsCreated)
                AdmitOrRefuse(acceptedNetworkConnection);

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
                        Logger<UnityTransportServerSocket>.LogInformation($"A client disconnected: [{(DisconnectReason)reader.ReadByte()}].");

                        if (_connectionsByNetworkConnection.Remove(networkConnection, out Connection departedConnection))
                        {
                            _networkConnectionsByConnection.Remove(departedConnection);
                            NotifyRemoteDisconnected(departedConnection);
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

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            _unityTransportSockets.CreateDriver(out _driver, out _reliablePipeline, out _unreliablePipeline);

            if (_driver.Bind(bindEndpoint) != 0 || _driver.Listen() != 0)
            {
                Logger<UnityTransportServerSocket>.LogError($"The server could not listen on [{bindEndpoint}].");
                ReleaseDriver();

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

            List<Connection> departingConnections = new(_networkConnectionsByConnection.Keys);

            foreach (Connection departingConnection in departingConnections)
                DisconnectRemoteClient(departingConnection);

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
        /// <returns>The result of the disconnect.</returns>
        private ConnectionStateChangeResult DisconnectRemoteClient(Connection connection)
        {
            if (!IsListening)
                return ConnectionStateChangeResult.InvalidSocketState;

            if (connection is null || !_networkConnectionsByConnection.Remove(connection, out NetworkConnection networkConnection))
                return ConnectionStateChangeResult.InvalidConnection;

            _connectionsByNetworkConnection.Remove(networkConnection);
            _driver.Disconnect(networkConnection);

            return NotifyRemoteDisconnected(connection);
        }

        /// <summary>
        /// Registers a client the driver accepted with the engine, unless the server is full.
        /// </summary>
        /// <param name="networkConnection">The driver connection the client arrived on.</param>
        /// <remarks>Both maps are filled before the engine hears of the client, because admitting it runs its authentication synchronously.</remarks>
        private void AdmitOrRefuse(NetworkConnection networkConnection)
        {
            uint maximumConnections = _unityTransportSockets.ServerConfiguration.MaximumConnections;
            string remoteAddress = _driver.GetRemoteEndpoint(networkConnection).ToString();

            if (maximumConnections is not ServerConfiguration.UnsetMaximumConnections && _networkConnectionsByConnection.Count >= maximumConnections)
            {
                Logger<UnityTransportServerSocket>.LogInformation($"Client [{remoteAddress}] was refused: the server is full.");
                _driver.Disconnect(networkConnection);

                return;
            }

            if (!_idBySocketPool.EnsureRent(out uint idBySocket))
            {
                Logger<UnityTransportServerSocket>.LogWarning($"Client [{remoteAddress}] was refused: the server has no socket id to give it.");
                _driver.Disconnect(networkConnection);

                return;
            }

            Connection connection = ResettableObjectPool<Connection>.Rent();
            connection.Initialize(idBySocket, isEmulated: false, Transport, remoteAddress);

            _connectionsByNetworkConnection[networkConnection] = connection;
            _networkConnectionsByConnection[connection] = networkConnection;

            ConnectionStateChangeResult connectionStateChangeResult = TransportManager.SetRemoteConnectionStateAsConnected(idBySocket, connection);

            // A client the engine dropped while admitting it has been released already, by the disconnect that dropped it.
            if (connectionStateChangeResult is ConnectionStateChangeResult.Success || !_networkConnectionsByConnection.ContainsKey(connection))
                return;

            Logger<UnityTransportServerSocket>.LogError($"Client [{remoteAddress}] could not be registered: [{connectionStateChangeResult}].");

            _connectionsByNetworkConnection.Remove(networkConnection);
            _networkConnectionsByConnection.Remove(connection);
            _idBySocketPool.ReturnUnsafe(idBySocket);
            ResettableObjectPool<Connection>.Return(connection);
            _driver.Disconnect(networkConnection);
        }

        /// <summary>
        /// Tells the engine a remote client has gone, and returns its socket id once the engine has let it go.
        /// </summary>
        /// <param name="connection">The departed client.</param>
        /// <returns>The result of the state change.</returns>
        private ConnectionStateChangeResult NotifyRemoteDisconnected(Connection connection)
        {
            // Read before the engine may recycle the Connection.
            uint idBySocket = connection.IdBySocket;
            ConnectionStateChangeResult connectionStateChangeResult = SetRemoteConnectionStateAsDisconnected(connection);

            if (connectionStateChangeResult is ConnectionStateChangeResult.Success && TransportManager is not null)
                _idBySocketPool.ReturnUnsafe(idBySocket);

            return connectionStateChangeResult;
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
        }

        /// <inheritdoc/>
        /// <remarks>The socket is returned only after it has stopped, so its driver is already disposed; it is disposed here too in case it was not.</remarks>
        public override void OnReturn()
        {
            ReleaseDriver();
            _idBySocketPool.OnReturn();
            ClearCollection(IncomingPackets);

            _unityTransportSockets = null;

            base.OnReturn();
        }
    }
}
#endif
