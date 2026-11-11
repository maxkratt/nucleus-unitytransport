#if NUCLEUS_UNITY_TRANSPORT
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

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// The client half of <see cref="UnityTransportSockets"/>: dials <see cref="UnityTransportSockets.ServerAddress"/> on its own
    /// <see cref="NetworkDriver"/>.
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
        /// The driver the client dials on, not created while the client is stopped.
        /// </summary>
        private NetworkDriver _driver;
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
            if (_driver.IsCreated)
                _driver.ScheduleFlushSend().Complete();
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

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> ConnectAsync() => GetResultTask(Start());

        /// <inheritdoc/>
        protected override Task<ConnectionStateChangeResult> DisconnectAsync() => GetResultTask(Stop());

        /// <inheritdoc/>
        protected override void SendPacket(OutgoingPacket outgoingPacket)
        {
            if (!_driver.IsCreated || Connection.LocalState is not LocalConnectionState.Connected)
            {
                Nucleus.Managers.Transports.TransportManager.PacketFailed(outgoingPacket);

                return;
            }

            bool isReliable = outgoingPacket.Channel is Channel.Reliable;

            if (UnityTransportDriverIO.TrySend(ref _driver, isReliable ? _reliablePipeline : _unreliablePipeline, _networkConnection, outgoingPacket.Payload, isReliable))
                Nucleus.Managers.Transports.TransportManager.PacketOffloaded(outgoingPacket);
            else
                Nucleus.Managers.Transports.TransportManager.PacketFailed(outgoingPacket);
        }

        /// <inheritdoc/>
        /// <remarks>Updates the driver, then walks the client up or down and collects data as the driver's events say.</remarks>
        protected override void ReceivePackets(ref List<IncomingPacket> receivedPackets)
        {
            if (!_driver.IsCreated)
                return;

            _driver.ScheduleUpdate().Complete();

            Connection serverConnection = _unityTransportSockets.ServerSocket.Connection;
            NetworkEvent.Type eventType;

            while (_driver.IsCreated && (eventType = _driver.PopEventForConnection(_networkConnection, out DataStreamReader reader, out NetworkPipeline pipeline)) is not NetworkEvent.Type.Empty)
            {
                switch (eventType)
                {
                    case NetworkEvent.Type.Connect:
                        UnityTransportSockets.ChangeLocalState(TransportManager, Invoker.Client, LocalConnectionState.Connected, Connection);
                        break;
                    case NetworkEvent.Type.Data:
                        receivedPackets.Add(new(UnityTransportDriverIO.CopyPayload(ref reader), UnityTransportSockets.GetChannel(pipeline, _reliablePipeline), serverConnection));
                        break;
                    case NetworkEvent.Type.Disconnect:
                        Logger<UnityTransportClientSocket>.LogInformation($"The link to the server closed: [{(DisconnectReason)reader.ReadByte()}].");

                        // The driver has forgotten the connection already, so there is nothing to close.
                        _networkConnection = default;
                        Stop();

                        break;
                }
            }
        }

        /// <summary>
        /// Creates the driver and starts connecting to <see cref="UnityTransportSockets.ServerAddress"/>.
        /// </summary>
        /// <returns>The result of the start. The link is still connecting when this returns.</returns>
        private ConnectionStateChangeResult Start()
        {
            if (_driver.IsCreated)
                return ConnectionStateChangeResult.AlreadyInState;

            string serverAddress = _unityTransportSockets.ServerAddress;
            ushort port = _unityTransportSockets.Configuration.Port;
            NetworkEndpoint serverEndpoint;

            if (string.IsNullOrWhiteSpace(serverAddress))
            {
                serverEndpoint = NetworkEndpoint.LoopbackIpv4.WithPort(port);
            }
            else if (!UnityTransportDriverIO.TryParseEndpoint(serverAddress, port, out serverEndpoint, isPortForced: false))
            {
                Logger<UnityTransportClientSocket>.LogError($"[{serverAddress}] is not an IP address, such as 203.0.113.7:7777 or [2001:db8::7]:7777. Host names are not looked up.");

                return ConnectionStateChangeResult.UnspecifiedError;
            }

            // Fresh Connections, so a new link carries none of the last one's ticks or authentication.
            RecycleConnection();
            _unityTransportSockets.ServerSocket.RecycleConnectionUnlessListening();

            if (!UnityTransportSockets.ChangeLocalState(TransportManager, Invoker.Client, LocalConnectionState.Connecting, Connection))
                return ConnectionStateChangeResult.UnspecifiedError;

            _unityTransportSockets.CreateDriver(out _driver, out _reliablePipeline, out _unreliablePipeline);
            _networkConnection = _driver.Connect(serverEndpoint);

            if (_networkConnection.IsCreated)
            {
                Logger<UnityTransportClientSocket>.LogInformation($"Connecting to [{serverEndpoint}].");

                return ConnectionStateChangeResult.Success;
            }

            Logger<UnityTransportClientSocket>.LogError($"Unity Transport refused to connect to [{serverEndpoint}].");
            Stop();

            return ConnectionStateChangeResult.UnspecifiedError;
        }

        /// <summary>
        /// Leaves the server, disposes the driver, and walks the client's state down.
        /// </summary>
        /// <returns>The result of the stop.</returns>
        private ConnectionStateChangeResult Stop()
        {
            if (!_driver.IsCreated && Connection.LocalState is LocalConnectionState.Disconnected)
                return ConnectionStateChangeResult.AlreadyInState;

            ReleaseDriver();
            UnityTransportSockets.ChangeLocalStateToDisconnected(TransportManager, Invoker.Client, Connection);

            return ConnectionStateChangeResult.Success;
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
            _networkConnection = default;
        }

        /// <inheritdoc/>
        /// <remarks>The socket is returned only after it has stopped, so its driver is already disposed; it is disposed here too in case it was not.</remarks>
        public override void OnReturn()
        {
            ReleaseDriver();
            ClearCollection(IncomingPackets);

            _unityTransportSockets = null;

            base.OnReturn();
        }
    }
}
#endif
