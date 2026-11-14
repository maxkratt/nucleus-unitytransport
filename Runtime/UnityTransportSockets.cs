#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Net;
using System.Threading.Tasks;
using CodeBoost.Logging;
using Nucleus.Connections;
using Nucleus.Managers.Core;
using Nucleus.Managers.NetworkLoop;
using Nucleus.Managers.Transports;
using Nucleus.Packets;
using Nucleus.Transports;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Error;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// A <see cref="Transport"/> that carries a session over Unity Transport.
    /// </summary>
    /// <remarks>
    /// A pair of sockets on <see cref="SocketPairTransport{T0,T1}"/>, each owning its own <see cref="NetworkDriver"/>, updated and drained
    /// on the network loop thread when the socket receives, and flushed once a frame. The pipeline a packet arrives on says which channel
    /// it rides, so no header byte is added. The reliable channel rides Unity Transport's reliable sequenced pipeline and the unreliable
    /// channel its plain one.
    /// </remarks>
    public class UnityTransportSockets : SocketPairTransport<UnityTransportServerSocket, UnityTransportClientSocket>, INetworkLoopStepCallback
    {
        /// <summary>
        /// Decides whether a client asking to connect may proceed, before the engine sees it.
        /// </summary>
        /// <param name="remoteAddress">Where the client connected from, as the driver reports it. Under Relay that is the Relay server, not the client.</param>
        /// <returns><see langword="true"/> to accept the client.</returns>
        public delegate bool ConnectingClientFilterHandler(string remoteAddress);
        /// <summary>
        /// The address and port a client connects to, such as <c>203.0.113.7:7777</c> or <c>[2001:db8::7]:7777</c>.
        /// </summary>
        /// <remarks>
        /// <see langword="null"/> or empty joins this peer's own running server in process, and refuses to start when it runs none.
        /// Without a port, <see cref="Configuration.Port"/> is used, and <c>localhost</c> is the IPv4 loopback; host names are not looked
        /// up. A peer running its own server always joins that server and ignores this. Read at the next client start.
        /// </remarks>
        public string ServerAddress;
        /// <summary>
        /// An optional gate every client asking to connect passes before the engine sees it, such as a ban list, or <see langword="null"/>
        /// to accept anyone while the server has room.
        /// </summary>
        /// <remarks>
        /// Called on the network loop thread. A refused client is closed without a reason, because a Unity Transport disconnect carries
        /// none: it logs only that the other end closed. Give a game-facing reason through the engine's <c>DenyClient</c> instead. Under Relay
        /// the address is the Relay server's, so it cannot tell clients apart.
        /// </remarks>
        public ConnectingClientFilterHandler ConnectingClientFilter;
        /// <inheritdoc/>
        /// <remarks>
        /// Zero, because the engine's transmission unit is set at each start to what the driver can carry on its reliable pipeline after
        /// its own headers, which is the smaller of the two pipelines.
        /// </remarks>
        public override uint DatagramOverheadBytes => 0;
        /// <summary>
        /// The largest reliable packet the engine has handed this transport since it was added, in bytes.
        /// </summary>
        public int LargestReliablePacketBytes { get; private set; }
        /// <summary>
        /// The largest unreliable packet the engine has handed this transport since it was added, in bytes.
        /// </summary>
        public int LargestUnreliablePacketBytes { get; private set; }
        /// <summary>
        /// The launch-argument flag which sets <see cref="ServerAddress"/>.
        /// </summary>
        public const string AddressArgument = "address";
        /// <summary>
        /// The name read as the IPv4 loopback address wherever an address is accepted; no other host name is looked up.
        /// </summary>
        internal const string LocalhostText = "localhost";
        /// <summary>
        /// The conditions to simulate, or <see langword="null"/> for none.
        /// </summary>
        private NetworkConditions? _networkConditions;
        /// <summary>
        /// True while this transport's step callback is registered with the network loop.
        /// </summary>
        private bool _isStepCallbackRegistered;

        /// <inheritdoc/>
        /// <remarks>Registers the frame's flush once both sockets are rented and initialized.</remarks>
        public override async Task InitializeAsync(CoreManager coreManager, uint transportId)
        {
            await base.InitializeAsync(coreManager, transportId);

            coreManager.NetworkLoopManager.RegisterNetworkLoopStepCallbacks(this);
            _isStepCallbackRegistered = true;
        }

        /// <inheritdoc/>
        public override bool IsLocalTransport() => false;

        /// <inheritdoc/>
        public override void SetPort(ushort port) => Configuration.Port = port;

        /// <inheritdoc/>
        /// <remarks>Applied to clients arriving after the call; clients already admitted stay.</remarks>
        public override void SetMaximumConnections(uint maximumConnections) => ServerConfiguration.MaximumConnections = maximumConnections;

        /// <inheritdoc/>
        /// <remarks>Used by the server only. Empty or <see langword="null"/> listens on every IPv4 interface.</remarks>
        public override bool SetBindAddress(string bindAddress)
        {
            if (string.IsNullOrEmpty(bindAddress))
            {
                Configuration.BindAddress = null;

                return true;
            }

            if (!string.Equals(bindAddress, LocalhostText, StringComparison.OrdinalIgnoreCase) && !IPAddress.TryParse(bindAddress, out _))
            {
                Logger<UnityTransportSockets>.LogError($"The bind address [{bindAddress}] is not an IP address or [{LocalhostText}].");

                return false;
            }

            Configuration.BindAddress = bindAddress;

            return true;
        }

        /// <inheritdoc/>
        /// <remarks>Recorded only; simulated conditions are not applied to the driver yet.</remarks>
        public override void SetNetworkConditions(NetworkConditions? networkConditions)
        {
            _networkConditions = networkConditions;

            if (networkConditions is { IsSimulating: true })
                Logger<UnityTransportSockets>.LogWarning("Simulated network conditions are not supported by this transport yet, so they were ignored.");
        }

        /// <inheritdoc/>
        public override NetworkConditions? GetNetworkConditions() => _networkConditions;

        /// <inheritdoc/>
        public override async Task ShutdownAsync()
        {
            await base.ShutdownAsync();

            if (!_isStepCallbackRegistered)
                return;

            CoreManager.NetworkLoopManager.UnregisterNetworkLoopStepCallbacks(this);
            _isStepCallbackRegistered = false;
        }

        /// <inheritdoc/>
        NetworkLoopSteps INetworkLoopStepCallback.GetNetworkLoopSteps() => NetworkLoopSteps.LateVariableUpdate;

        /// <summary>
        /// Hands the frame's sends of both sockets to the network, the engine having sent everything it will this frame.
        /// </summary>
        /// <param name="networkLoopStep">The step being performed.</param>
        /// <param name="stepDelta">Delta information about the step.</param>
        void INetworkLoopStepCallback.OnNetworkLoopStep(NetworkLoopSteps networkLoopStep, StepDelta stepDelta)
        {
            ServerSocket?.FlushSends();
            ClientSocket?.FlushSends();
        }

        /// <summary>
        /// Creates a driver with this transport's timeouts, and its two pipelines.
        /// </summary>
        /// <param name="driver">The driver, which the caller owns and disposes.</param>
        /// <param name="reliablePipeline">The pipeline the reliable channel rides.</param>
        /// <param name="unreliablePipeline">The pipeline the unreliable channel rides.</param>
        /// <remarks>
        /// Both peers create the pipelines in the same order, since a pipeline is known on the wire by its index. The engine's transmission
        /// unit is set to what fits on the reliable pipeline, whose header is the wider.
        /// </remarks>
        internal void CreateDriver(out NetworkDriver driver, out NetworkPipeline reliablePipeline, out NetworkPipeline unreliablePipeline)
        {
            NetworkSettings networkSettings = new(Allocator.Temp);
            int connectTimeoutMilliseconds = NetworkParameterConstants.ConnectTimeoutMS;

            // The engine applies one second as the least connected timeout, and a connecting timeout of zero falls back to it.
            double connectedTimeoutSeconds = Math.Max(1d, Configuration.ConnectedTimeoutSeconds);
            double connectingTimeoutSeconds = Configuration.ConnectingTimeoutSeconds > 0 ? Configuration.ConnectingTimeoutSeconds : connectedTimeoutSeconds;
            int maximumConnectAttempts = Math.Max(1, (int)(connectingTimeoutSeconds * 1000d / connectTimeoutMilliseconds));
            int disconnectTimeoutMilliseconds = (int)(connectedTimeoutSeconds * 1000d);

            networkSettings.WithNetworkConfigParameters(connectTimeoutMS: connectTimeoutMilliseconds, maxConnectAttempts: maximumConnectAttempts, disconnectTimeoutMS: disconnectTimeoutMilliseconds);

            driver = NetworkDriver.Create(networkSettings);
            networkSettings.Dispose();

            reliablePipeline = driver.CreatePipeline(typeof(ReliableSequencedPipelineStage));
            unreliablePipeline = NetworkPipeline.Null;

            Configuration.MaximumTransmissionUnit = (ushort)(NetworkParameterConstants.MaxMessageSize - driver.MaxHeaderSize(reliablePipeline));
        }

        /// <summary>
        /// Changes a socket's local Connection state, logging when the engine refuses.
        /// </summary>
        /// <param name="transportManager">The socket's TransportManager.</param>
        /// <param name="invoker">The role to move.</param>
        /// <param name="localConnectionState">The state to move to.</param>
        /// <param name="connection">The role's Connection.</param>
        /// <returns><see langword="true"/> when the role is in that state afterwards.</returns>
        internal static bool ChangeLocalState(TransportManager transportManager, Invoker invoker, LocalConnectionState localConnectionState, Connection connection)
        {
            ConnectionStateChangeResult connectionStateChangeResult = transportManager.ChangeLocalConnectionState(invoker, localConnectionState, connection);

            if (connectionStateChangeResult is ConnectionStateChangeResult.Success or ConnectionStateChangeResult.AlreadyInState)
                return true;

            Logger<UnityTransportSockets>.LogError($"The {invoker} could not be moved to [{localConnectionState}]: [{connectionStateChangeResult}].");

            return false;
        }

        /// <summary>
        /// Walks a socket's local Connection down through disconnecting to disconnected, unless it is already there.
        /// </summary>
        /// <param name="transportManager">The socket's TransportManager.</param>
        /// <param name="invoker">The role to move.</param>
        /// <param name="connection">The role's Connection.</param>
        internal static void ChangeLocalStateToDisconnected(TransportManager transportManager, Invoker invoker, Connection connection)
        {
            if (connection.LocalState is LocalConnectionState.Disconnected)
                return;

            // Connecting goes straight down: passing through Disconnecting is for a link that was up.
            if (connection.LocalState is LocalConnectionState.Connected)
                ChangeLocalState(transportManager, invoker, LocalConnectionState.Disconnecting, connection);

            ChangeLocalState(transportManager, invoker, LocalConnectionState.Disconnected, connection);
        }

        /// <summary>
        /// Logs why a link closed from the other end or from a timeout.
        /// </summary>
        /// <param name="subject">What closed, as the line names it, such as <c>A client</c>.</param>
        /// <param name="disconnectReason">The reason the driver reported.</param>
        /// <remarks>Only closes this peer did not ask for are logged, so a deliberate stop stays quiet.</remarks>
        internal static void LogClosed(string subject, DisconnectReason disconnectReason)
        {
            string text = disconnectReason switch
            {
                DisconnectReason.Timeout => "nothing heard within the connected timeout",
                DisconnectReason.MaxConnectionAttempts => "the server never answered within the connecting timeout",
                DisconnectReason.ClosedByRemote => "closed by the other end (on a client: kicked, refused, server full or server stopped)",
                DisconnectReason.AuthenticationFailure => "DTLS or TLS authentication failed",
                DisconnectReason.ProtocolError => "Unity Transport protocol error",
                DisconnectReason.HostNotFound => "host name not found",
                _ => string.Empty
            };

            string ending = text.Length == 0 ? "." : $" {text}.";

            Logger<UnityTransportSockets>.LogInformation($"{subject} closed: [{disconnectReason}]{ending}");
        }

        /// <summary>
        /// Gets the channel a pipeline carries.
        /// </summary>
        /// <param name="pipeline">The pipeline a packet arrived on.</param>
        /// <param name="reliablePipeline">The socket's reliable pipeline.</param>
        /// <returns>The channel.</returns>
        internal static Channel GetChannel(NetworkPipeline pipeline, NetworkPipeline reliablePipeline) => pipeline == reliablePipeline ? Channel.Reliable : Channel.Unreliable;

        /// <inheritdoc/>
        /// <remarks>Records the packet's size, then routes it to the sending role's socket.</remarks>
        protected override void OnSendPacket(OutgoingPacket outgoingPacket)
        {
            RecordPacketSize(outgoingPacket.Channel, outgoingPacket.Payload.Count);

            base.OnSendPacket(outgoingPacket);
        }

        /// <inheritdoc/>
        /// <remarks>Adds <see cref="AddressArgument"/>.</remarks>
        protected override void OnApplyCommandLineArguments(CommandLineArguments commandLineArguments)
        {
            base.OnApplyCommandLineArguments(commandLineArguments);

            if (commandLineArguments.TryGetValue(AddressArgument, out string address))
                ServerAddress = address;
        }

        /// <summary>
        /// Records the size of a packet the engine handed either socket.
        /// </summary>
        /// <param name="channel">The channel the packet rides.</param>
        /// <param name="payloadBytes">The packet's length, in bytes.</param>
        private void RecordPacketSize(Channel channel, int payloadBytes)
        {
            if (channel is Channel.Reliable)
            {
                if (payloadBytes > LargestReliablePacketBytes)
                    LargestReliablePacketBytes = payloadBytes;
            }
            else if (payloadBytes > LargestUnreliablePacketBytes)
            {
                LargestUnreliablePacketBytes = payloadBytes;
            }
        }
    }
}
#endif
