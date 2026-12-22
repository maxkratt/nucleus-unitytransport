#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Net;
using System.Threading.Tasks;
using CodeBoost.Logging;
using Nucleus.Connections;
using Nucleus.Managers.Core;
using Nucleus.Managers.NetworkLoop;
using Nucleus.Managers.Server;
using Nucleus.Managers.Transports;
using Nucleus.Packets;
using Nucleus.Transports;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Error;
using Unity.Networking.Transport.Relay;
using Unity.Networking.Transport.TLS;
using Unity.Networking.Transport.Utilities;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// A <see cref="Transport"/> that carries a session over Unity Transport.
    /// </summary>
    /// <remarks>
    /// A pair of sockets on <see cref="SocketPairTransport{T0,T1}"/>, each owning its own <see cref="NetworkDriver"/>, updated and drained
    /// on the network loop thread when the socket receives, and flushed once a frame. The pipeline a packet arrives on says which channel
    /// it rides, so an unreliable packet carries no header byte. The reliable channel rides Unity Transport's reliable sequenced pipeline
    /// and the unreliable channel its plain one. A reliable packet longer than the pipeline carries is sent in pieces, and each piece
    /// carries one header byte marking whether another follows.
    /// </remarks>
    public class UnityTransportSockets : SocketPairTransport<UnityTransportServerSocket, UnityTransportClientSocket>, INetworkLoopStepCallback
    {
        /// <summary>
        /// Decides whether a client asking to connect may proceed, before the engine sees it.
        /// </summary>
        /// <param name="remoteAddress">Where the client connected from, as the driver reports it. Under Relay that is the Relay server, not the client.</param>
        /// <param name="connectPayload">The bytes the client set in <see cref="ConnectPayload"/>, or an empty span when it set none. Valid only during the call.</param>
        /// <returns><see langword="true"/> to accept the client.</returns>
        public delegate bool ConnectingClientValidatorHandler(string remoteAddress, ReadOnlySpan<byte> connectPayload);
        /// <summary>
        /// The former name of <see cref="ConnectingClientValidatorHandler"/>.
        /// </summary>
        /// <param name="remoteAddress">Where the client connected from, as the driver reports it. Under Relay that is the Relay server, not the client.</param>
        /// <param name="connectPayload">The bytes the client set in <see cref="ConnectPayload"/>, or an empty span when it set none. Valid only during the call.</param>
        /// <returns><see langword="true"/> to accept the client.</returns>
        [Obsolete("ConnectingClientFilterHandler was renamed to ConnectingClientValidatorHandler; use ConnectingClientValidatorHandler instead.")]
        public delegate bool ConnectingClientFilterHandler(string remoteAddress, ReadOnlySpan<byte> connectPayload);
        /// <summary>
        /// A message this transport's server or client handed Unity Transport was refused, and counted in
        /// <see cref="FailedReliableSendCount"/> or <see cref="FailedUnreliableSendCount"/>.
        /// </summary>
        /// <remarks>
        /// Raised on the network loop thread, from inside the send or the drain of waiting reliable bytes. A refused unreliable packet is
        /// dropped, and <see cref="StatusCode.NetworkSendQueueFull"/> means the driver's send queue was full, usually because the game sends
        /// more than the link carries. A refused reliable packet closes its link after the handlers return, so a handler still sees its
        /// <see cref="Connection"/> connected, because the peers can no longer agree. A handler that stops the transport or drops the link
        /// itself is respected, and the close is skipped. So does a link whose queue of waiting reliable bytes passed its cap, which reports
        /// <see cref="StatusCode.NetworkSendQueueFull"/> too. A reliable packet that is merely queued behind a full window raises nothing,
        /// and neither does a send to a link that is already gone, which is neither counted nor raised since the close is on its way.
        /// A handler that throws is logged and does not break the send.
        /// </remarks>
        public event SendFailedHandler SendFailed;
        /// <summary>
        /// Handler for the <see cref="SendFailed"/> event.
        /// </summary>
        /// <param name="networkRole">Which half of this transport was sending.</param>
        /// <param name="connection">Who the packet was for: the client on a server, or the server's Connection on a client.</param>
        /// <param name="channel">The channel it was sent on.</param>
        /// <param name="statusCode">Unity Transport's reason for refusing it.</param>
        public delegate void SendFailedHandler(NetworkRole networkRole, Connection connection, Channel channel, StatusCode statusCode);
        /// <summary>
        /// The address and port a client connects to, such as <c>203.0.113.7:7777</c> or <c>[2001:db8::7]:7777</c>.
        /// </summary>
        /// <remarks>
        /// <see langword="null"/> or empty joins this peer's own running server in process, and refuses to start when it runs none.
        /// Without a port, <see cref="Configuration.ServerPort"/> is used, and <c>localhost</c> is the IPv4 loopback; any other text that is not
        /// an IP address is a host name the driver looks up, and a failed lookup is logged. A peer running its own server always joins
        /// that server and ignores this. Ignored under <see cref="UnityTransportAddressing.Relay"/>, which dials the Relay server in
        /// <see cref="RelayServerData"/>. A secure WebSocket client on WebGL connects to <see cref="ServerCommonName"/> and uses only the
        /// port of this. Read at the next client start.
        /// </remarks>
        public string RemoteAddress;
        /// <summary>
        /// Optional bytes a client sends with its request to connect, which the server's <see cref="ConnectingClientValidator"/> reads before it
        /// admits the client, such as a build version, a ticket or a password.
        /// </summary>
        /// <remarks>
        /// <see langword="null"/> or empty sends none, and one longer than <see cref="MaximumConnectPayloadBytes"/> refuses the client's
        /// start with a logged reason. Unity Transport carries it in the connection handshake, so it passes through UDP, WebSocket and
        /// Relay alike. It travels in the clear unless the link is secure, the validator alone decides what it means, and a client that
        /// asks again after a refusal sends it again. A client that joins its own peer's server in process sends none. Read at the next
        /// client start, and set from code only.
        /// </remarks>
        public byte[] ConnectPayload;
        /// <summary>
        /// Which protocols a server listens on and a client dials.
        /// </summary>
        /// <remarks>
        /// The default is <see cref="UnityTransportAddressing.Udp"/>. Both peers of a game use the same mode, or at least protocols that
        /// meet. Read at the next start.
        /// </remarks>
        public UnityTransportAddressing Addressing;
        /// <summary>
        /// The URL path a WebSocket server accepts connections on and a WebSocket client dials, such as <c>/game</c>.
        /// </summary>
        /// <remarks>
        /// <see langword="null"/> or empty means <c>/</c>, and a path without its leading slash gets one. Both peers of a game use the same
        /// path. Applies to every WebSocket driver, including the WebSocket one under <see cref="UnityTransportAddressing.UdpAndWebSocket"/>,
        /// and is ignored under <see cref="UnityTransportAddressing.Relay"/>, whose path the Relay server fixes. Read at the next start.
        /// </remarks>
        public string WebSocketPath = DefaultWebSocketPath;
        /// <summary>
        /// The Relay allocation under <see cref="UnityTransportAddressing.Relay"/>: the host's data on a host, the join data on a client.
        /// </summary>
        /// <remarks>
        /// The game creates the allocation and signs in itself; this transport never touches Unity Services. Relay without it refuses to
        /// start. Its secure and WebSocket flags choose the protocol, and when it is secure the certificate fields below are ignored.
        /// Read at the next start.
        /// </remarks>
        public RelayServerData? RelayServerData;
        /// <summary>
        /// The join code of the host's Relay allocation in <see cref="RelayServerData"/>, which host migration hands to other peers.
        /// </summary>
        /// <remarks>
        /// Needed only by a Relay server that opens a migratable session, and set with <see cref="RelayServerData"/> by the game that
        /// created the allocation. A peer that takes the session over sets both itself from the allocation the game creates for it. A
        /// Relay server whose session could not open for want of it opens the session once it is set.
        /// </remarks>
        public string RelayJoinCode
        {
            get => _relayJoinCode;
            set
            {
                _relayJoinCode = value;

                RelayJoinCodeChanged?.Invoke(value);
            }
        }
        /// <summary>
        /// The server's certificate chain in PEM format, which with <see cref="ServerPrivateKeyPem"/> makes the server secure.
        /// </summary>
        /// <remarks>Secure means DTLS on UDP and TLS on WebSocket. Clients are not authenticated. Read at the next server start.</remarks>
        public string ServerCertificatePem;
        /// <summary>
        /// The server's private key in PEM format, which with <see cref="ServerCertificatePem"/> makes the server secure.
        /// </summary>
        public string ServerPrivateKeyPem;
        /// <summary>
        /// The common name the server's certificate must carry, which makes the client secure when set.
        /// </summary>
        /// <remarks>
        /// On WebGL it is the host of the <c>wss</c> address, and the browser checks the certificate. Read at the next client start.
        /// </remarks>
        public string ServerCommonName;
        /// <summary>
        /// An optional certificate authority in PEM format that a secure client trusts, or empty to use the platform's trust store.
        /// </summary>
        /// <remarks>Ignored on WebGL, where the browser decides. Read at the next client start.</remarks>
        public string CaCertificatePem;
        /// <summary>
        /// The largest packet the server accepts from a client, in bytes; a client that sends a larger one is disconnected.
        /// </summary>
        /// <remarks>
        /// <see cref="UnsetMaximumClientPacketBytes"/> takes the engine's <see cref="ClientLimits.MaximumPacketBytes"/> instead while
        /// <see cref="ServerManager.ClientLimits"/> is enabled, and sets no limit while it is not. Either way the limit is checked on each
        /// piece before it is joined, so a packet past it never grows the server's buffer. Read on every receive.
        /// </remarks>
        public uint MaximumClientPacketBytes = UnsetMaximumClientPacketBytes;
        /// <summary>
        /// An optional gate every client asking to connect passes before the engine sees it, such as a ban list, or <see langword="null"/>
        /// to accept anyone while the server has room.
        /// </summary>
        /// <remarks>
        /// Called on the network loop thread. A refused client is closed without a reason, because a Unity Transport disconnect carries
        /// none: it logs only that the other end closed. Give a game-facing reason through the engine's <c>DenyClient</c> instead. Under Relay
        /// the address is the Relay server's, so it cannot tell clients apart.
        /// </remarks>
        public ConnectingClientValidatorHandler ConnectingClientValidator;
        /// <summary>
        /// The former name of <see cref="ConnectingClientValidator"/>.
        /// </summary>
        [Obsolete("ConnectingClientFilter was renamed to ConnectingClientValidator; use ConnectingClientValidator instead.")]
        public ConnectingClientFilterHandler ConnectingClientFilter
        {
            get => ConnectingClientValidator is null ? null : new ConnectingClientFilterHandler(ConnectingClientValidator);
            set => ConnectingClientValidator = value is null ? null : new ConnectingClientValidatorHandler(value);
        }
        /// <inheritdoc/>
        /// <remarks>
        /// One, the header byte a reliable packet carries to mark its last piece; an unreliable packet carries none. The engine's
        /// transmission unit is set at each start to what the driver can carry on its reliable pipeline after its own headers, which is the
        /// smaller of the two pipelines.
        /// </remarks>
        public override uint DatagramOverheadBytes => UnityTransportDriverIO.ReliableHeaderBytes;
        /// <summary>
        /// How many unreliable sends Unity Transport has refused since this transport was added, each of which was dropped.
        /// </summary>
        /// <remarks>Counted when <see cref="SendFailed"/> is raised, so a send to a link that is already gone is not.</remarks>
        public int FailedUnreliableSendCount { get; private set; }
        /// <summary>
        /// How many reliable sends Unity Transport refused since this transport was added, each of which closed its link.
        /// </summary>
        /// <remarks>Counted when <see cref="SendFailed"/> is raised, so a send to a link that is already gone is not, and one queued behind a full window is not either.</remarks>
        public int FailedReliableSendCount { get; private set; }
        /// <summary>
        /// The former name of <see cref="FailedReliableSendCount"/>.
        /// </summary>
        [Obsolete("RefusedReliableSendCount was renamed to FailedReliableSendCount; use FailedReliableSendCount instead.")]
        public int RefusedReliableSendCount => FailedReliableSendCount;
        /// <summary>
        /// The former name of <see cref="FailedUnreliableSendCount"/>.
        /// </summary>
        [Obsolete("RefusedUnreliableSendCount was renamed to FailedUnreliableSendCount; use FailedUnreliableSendCount instead.")]
        public int RefusedUnreliableSendCount => FailedUnreliableSendCount;
        /// <summary>
        /// The largest reliable packet the engine has handed this transport since it was added, in bytes.
        /// </summary>
        public int LargestReliablePacketBytes { get; private set; }
        /// <summary>
        /// The largest unreliable packet the engine has handed this transport since it was added, in bytes.
        /// </summary>
        public int LargestUnreliablePacketBytes { get; private set; }
        /// <summary>
        /// True when the client's last link was closed by the server before the server admitted it: rejected by the validator, full, denied or
        /// stopped.
        /// </summary>
        /// <remarks>Cleared at each client start. Host migration reads it to tell a host that will not have this peer from one that never answered.</remarks>
        public bool IsLastConnectRejected { get; internal set; }
        /// <summary>
        /// The former name of <see cref="IsLastConnectRejected"/>.
        /// </summary>
        [Obsolete("IsLastConnectRefused was renamed to IsLastConnectRejected; use IsLastConnectRejected instead.")]
        public bool IsLastConnectRefused => IsLastConnectRejected;
        /// <summary>
        /// The launch-argument flag which sets <see cref="RemoteAddress"/>.
        /// </summary>
        public const string AddressArgument = "address";
        /// <summary>
        /// The launch-argument flag which sets <see cref="Addressing"/>, by the name of a <see cref="UnityTransportAddressing"/> member without regard to case.
        /// </summary>
        public const string AddressingArgument = "addressing";
        /// <summary>
        /// The <see cref="MaximumClientPacketBytes"/> that sets no limit.
        /// </summary>
        public const uint UnsetMaximumClientPacketBytes = 0;
        /// <summary>
        /// The most bytes <see cref="ConnectPayload"/> may hold.
        /// </summary>
        /// <remarks>Unity Transport sets no constant: the payload must fit a single message, whose room depends on the protocol, and 1300 bytes is what its documentation gives as safe on all of them.</remarks>
        public const int MaximumConnectPayloadBytes = 1300;
        /// <summary>
        /// The <see cref="WebSocketPath"/> that Unity Transport uses unless told otherwise.
        /// </summary>
        public const string DefaultWebSocketPath = "/";
        /// <summary>
        /// Raised when <see cref="RelayJoinCode"/> is set, which a Relay host migration waiting for it answers by opening its session.
        /// </summary>
        internal event RelayJoinCodeChangedHandler RelayJoinCodeChanged;
        /// <summary>
        /// Handler for the <see cref="RelayJoinCodeChanged"/> event.
        /// </summary>
        /// <param name="relayJoinCode">The join code that was set.</param>
        internal delegate void RelayJoinCodeChangedHandler(string relayJoinCode);
        /// <summary>
        /// True when <see cref="RelayServerData"/> says the Relay connection runs over WebSocket.
        /// </summary>
        internal bool IsRelayWebSocket => RelayServerData is { IsWebSocket: 1 };
        /// <summary>
        /// True while the conditions set simulate something, so a driver created now carries Unity Transport's simulator layer.
        /// </summary>
        internal bool IsSimulatingNetworkConditions => _networkConditions is { IsSimulating: true };
        /// <summary>
        /// The most reliable bytes a link may have waiting for room in the driver, past which the link is closed.
        /// </summary>
        /// <remarks>A field only so that tests can lower it.</remarks>
        internal int MaximumQueuedReliableBytes = DefaultMaximumQueuedReliableBytes;
        /// <summary>
        /// True on a WebGL player, where UDP does not exist and a server can only listen through Relay over WebSocket.
        /// </summary>
#if UNITY_WEBGL && !UNITY_EDITOR
        internal static readonly bool IsWebGlPlayer = true;
#else
        internal static readonly bool IsWebGlPlayer = false;
#endif
        /// <summary>
        /// The name read as the IPv4 loopback address wherever an address is accepted; any other text that is not an IP address is a host name the driver looks up.
        /// </summary>
        internal const string LocalhostText = "localhost";
        /// <summary>
        /// The reliable packets each link may have in flight.
        /// </summary>
        /// <remarks>A constant, because both peers must use the same window.</remarks>
        internal const int ReliableWindowSize = 128;
        /// <summary>
        /// The initial value of <see cref="MaximumQueuedReliableBytes"/>, in bytes.
        /// </summary>
        internal const int DefaultMaximumQueuedReliableBytes = 64 * 1024 * 1024;
        /// <summary>
        /// The most a reliable packet waits before it is resent, in milliseconds, on a direct connection.
        /// </summary>
        /// <remarks>
        /// Unity Transport resends every packet of the reliable window each time the resend time passes without an acknowledgement, and its
        /// resend time follows the round trip only up to 200 ms. Once the round trip passes 200 ms the whole window is resent every 200 ms,
        /// much of it already on its way, which fills the link with duplicates. This cap leaves room for a round trip well past that.
        /// </remarks>
        internal const int MaximumResendMilliseconds = 500;
        /// <summary>
        /// The most a reliable packet waits before it is resent, in milliseconds, under Relay.
        /// </summary>
        /// <remarks>A Relay server adds a hop to every round trip, so the cap is higher than <see cref="MaximumResendMilliseconds"/>.</remarks>
        internal const int RelayMaximumResendMilliseconds = 750;
        /// <summary>
        /// The send and receive queue capacity of a client's driver, and the least of a server's, in packets.
        /// </summary>
        internal const int MinimumQueueCapacity = NetworkParameterConstants.SendQueueCapacity;
        /// <summary>
        /// How many packets of queue a server's driver gets for each connection it may hold.
        /// </summary>
        internal const int ServerQueuePacketsPerConnection = 4;
        /// <summary>
        /// The reason given to the game, and logged, when the Relay server refuses or times out the allocation.
        /// </summary>
        internal const string RelayAllocationInvalidText = "the Relay allocation is invalid, because it was refused or timed out";
        /// <summary>
        /// The join code of the host's Relay allocation, or <see langword="null"/> for none.
        /// </summary>
        private string _relayJoinCode;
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
        public override bool IsOfflineTransport() => false;

        /// <inheritdoc/>
        public override void SetPort(ushort port) => Configuration.ServerPort = port;

        /// <inheritdoc/>
        /// <remarks>Applied to clients arriving after the call; clients already admitted stay.</remarks>
        public override void SetMaximumConnections(uint maximumConnections) => ServerConfiguration.MaximumConnections = maximumConnections;

        /// <inheritdoc/>
        /// <remarks>Used by the server only. Empty or <see langword="null"/> listens on every IPv4 interface.</remarks>
        public override bool TrySetBindAddress(string bindAddress)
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
        /// <remarks>
        /// Latency, jitter, loss and duplication are simulated by Unity Transport's simulator layer on the send side of each peer's drivers.
        /// A driver has the layer only when it was created while conditions were set, so conditions set on a running driver that was
        /// created without them apply from the next start, and a warning says so; changing or clearing conditions on a driver that has the
        /// layer applies at once. Unity Transport cannot reorder packets beyond what jitter does, so <see cref="NetworkConditions.OutOfOrderChance"/>
        /// is ignored, and it cannot be seeded, so <see cref="NetworkConditions.Seed"/> is too. The host's own client, paired in process,
        /// has no driver and is unaffected.
        /// </remarks>
        public override void SetNetworkConditions(NetworkConditions? networkConditions)
        {
            _networkConditions = networkConditions;

            if (networkConditions is { OutOfOrderChance: > 0f })
                Logger<UnityTransportSockets>.LogWarning("Unity Transport cannot reorder packets beyond what jitter does, so the out of order condition was ignored.");

            NetworkSimulatorParameter networkSimulatorParameter = CreateNetworkSimulatorParameter();

            // Both are applied, so neither is skipped when the other has no simulator layer.
            bool isServerApplied = ServerSocket?.TryModifyNetworkSimulator(networkSimulatorParameter) ?? true;
            bool isClientApplied = ClientSocket?.TryModifyNetworkSimulator(networkSimulatorParameter) ?? true;

            if (IsSimulatingNetworkConditions && !(isServerApplied && isClientApplied))
                Logger<UnityTransportSockets>.LogWarning("A running driver was created without simulated network conditions and cannot take them, so they apply from the next start.");
        }

        /// <inheritdoc/>
        public override NetworkConditions? GetNetworkConditions() => _networkConditions;

        /// <summary>
        /// Renamed to <see cref="TryGetConnectionStatus"/>.
        /// </summary>
        /// <param name="connection">A remote client on this peer's server, or, for its link to the server, this peer's own client Connection or its server Connection.</param>
        /// <param name="connectionStatus">The status, when there is a link to read.</param>
        /// <returns><see langword="true"/> when the Connection rides a driver's link that is connected.</returns>
        [Obsolete("TryGetLinkStatus was renamed to TryGetConnectionStatus; use TryGetConnectionStatus instead.")]
        public bool TryGetLinkStatus(Connection connection, out UnityTransportConnectionStatus connectionStatus) => TryGetConnectionStatus(connection, out connectionStatus);

        /// <summary>
        /// Reads Unity Transport's live status of the link carrying a Connection.
        /// </summary>
        /// <param name="connection">A remote client on this peer's server, or, for its link to the server, this peer's own client Connection or its server Connection.</param>
        /// <param name="connectionStatus">The status, when there is a link to read.</param>
        /// <returns><see langword="true"/> when the Connection rides a driver's link that is connected; the host's own client, paired in process, has none.</returns>
        /// <remarks>Reading it allocates nothing, but it walks the link's pipelines, so read it a few times a second rather than for every packet.</remarks>
        public bool TryGetConnectionStatus(Connection connection, out UnityTransportConnectionStatus connectionStatus)
        {
            connectionStatus = default;

            if (connection is null)
                return false;

            // A client's server Connection is the server socket's own. The host's own client is both of these Connections at once, and
            // has no driver link on either side.
            if (ClientSocket is not null && (connection == ClientSocket.Connection || connection == ServerSocket?.Connection))
                return ClientSocket.TryGetConnectionStatus(out connectionStatus);

            return ServerSocket is not null && ServerSocket.TryGetConnectionStatus(connection, out connectionStatus);
        }

        /// <inheritdoc/>
        public override async Task DeinitializeAsync()
        {
            await base.DeinitializeAsync();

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
        /// Creates a driver on an explicit network interface, with this transport's timeouts, security, and its two pipelines.
        /// </summary>
        /// <param name="isServer">True for a driver that listens, false for one that dials.</param>
        /// <param name="isWebSocket">True for the WebSocket interface, false for UDP. Ignored under Relay, where <see cref="RelayServerData"/> decides.</param>
        /// <param name="driver">The driver, which the caller owns and disposes.</param>
        /// <param name="reliablePipeline">The pipeline the reliable channel rides.</param>
        /// <param name="unreliablePipeline">The pipeline the unreliable channel rides.</param>
        /// <returns>The largest payload one reliable packet carries on this driver, in bytes, after every header it adds.</returns>
        /// <remarks>
        /// The interface is chosen here because on a WebGL player <see cref="NetworkDriver.Create(NetworkSettings)"/> silently picks an
        /// in-process one, and UDP does not exist there, so a caller refuses UDP on WebGL before asking. Every driver of one peer creates
        /// its pipelines in the same order, since a pipeline is known on the wire by its index and a multi driver needs equal counts. The
        /// reliable header is the wider of the two, so the engine's transmission unit is set from the returned size.
        /// </remarks>
        internal int CreateDriver(bool isServer, bool isWebSocket, out NetworkDriver driver, out NetworkPipeline reliablePipeline, out NetworkPipeline unreliablePipeline)
        {
            NetworkSettings networkSettings = new(Allocator.Temp);
            int connectTimeoutMilliseconds = NetworkParameterConstants.ConnectTimeoutMS;

            // The engine applies one second as the least connected timeout, and a connecting timeout of zero falls back to it.
            double connectedTimeoutSeconds = Math.Max(1d, Configuration.ConnectedTimeoutSeconds);
            double connectingTimeoutSeconds = Configuration.ConnectingTimeoutSeconds > 0 ? Configuration.ConnectingTimeoutSeconds : connectedTimeoutSeconds;
            int maximumConnectAttempts = Math.Max(1, (int)(connectingTimeoutSeconds * 1000d / connectTimeoutMilliseconds));
            int disconnectTimeoutMilliseconds = (int)(connectedTimeoutSeconds * 1000d);

            int queueCapacity = GetQueueCapacity(isServer);
            int maximumResendMilliseconds = Addressing is UnityTransportAddressing.Relay ? RelayMaximumResendMilliseconds : MaximumResendMilliseconds;

            networkSettings.WithNetworkConfigParameters(connectTimeoutMS: connectTimeoutMilliseconds, maxConnectAttempts: maximumConnectAttempts, disconnectTimeoutMS: disconnectTimeoutMilliseconds, receiveQueueCapacity: queueCapacity, sendQueueCapacity: queueCapacity);
            networkSettings.WithReliableStageParameters(windowSize: ReliableWindowSize, maximumResendTime: maximumResendMilliseconds);

            if (IsSimulatingNetworkConditions)
            {
                NetworkSimulatorParameter networkSimulatorParameter = CreateNetworkSimulatorParameter();

                networkSettings.AddRawParameterStruct(ref networkSimulatorParameter);
            }

            if (Addressing is UnityTransportAddressing.Relay)
            {
                RelayServerData relayServerData = RelayServerData.Value;
                isWebSocket = relayServerData.IsWebSocket == 1;

                if (relayServerData.IsSecure == 1 && (!string.IsNullOrEmpty(ServerCertificatePem) || !string.IsNullOrEmpty(ServerCommonName)))
                    Logger<UnityTransportSockets>.LogWarning($"The Relay data is secure, so [{nameof(ServerCertificatePem)}] and [{nameof(ServerCommonName)}] were ignored.");

                networkSettings.WithRelayParameters(ref relayServerData);
            }
            else if (isServer)
            {
                if (!string.IsNullOrEmpty(ServerCertificatePem) && !string.IsNullOrEmpty(ServerPrivateKeyPem))
                    networkSettings.WithSecureServerParameters(ServerCertificatePem, ServerPrivateKeyPem);
            }
            else if (!string.IsNullOrEmpty(ServerCommonName))
            {
                if (string.IsNullOrEmpty(CaCertificatePem))
                    networkSettings.WithSecureClientParameters(ServerCommonName);
                else
                    networkSettings.WithSecureClientParameters(CaCertificatePem, ServerCommonName);
            }

            if (isWebSocket && Addressing is not UnityTransportAddressing.Relay)
                networkSettings.WithWebSocketParameters(GetWebSocketPath());

#if !UNITY_WEBGL || UNITY_EDITOR
            if (!isWebSocket)
                driver = NetworkDriver.Create(new UDPNetworkInterface(), networkSettings);
            else
#endif
                driver = NetworkDriver.Create(new WebSocketNetworkInterface(), networkSettings);

            networkSettings.Dispose();

            reliablePipeline = driver.CreatePipeline(typeof(ReliableSequencedPipelineStage));
            unreliablePipeline = NetworkPipeline.Null;

            return NetworkParameterConstants.MaxMessageSize - driver.MaxHeaderSize(reliablePipeline);
        }

        /// <summary>
        /// Gets how many packets each of a driver's send and receive queues holds.
        /// </summary>
        /// <param name="isServer">True for a server's driver, which serves many clients, false for a client's.</param>
        /// <returns>
        /// <see cref="MinimumQueueCapacity"/> for a client, and for a server the larger of that and <see cref="ServerQueuePacketsPerConnection"/>
        /// packets for each of <see cref="ServerConfiguration.MaximumConnections"/>.
        /// </returns>
        /// <remarks>A server with no connection limit counts as having no connections, so it gets the minimum.</remarks>
        internal int GetQueueCapacity(bool isServer)
        {
            if (!isServer)
                return MinimumQueueCapacity;

            long serverCapacity = (long)ServerConfiguration.MaximumConnections * ServerQueuePacketsPerConnection;

            return (int)Math.Clamp(serverCapacity, MinimumQueueCapacity, int.MaxValue / 2);
        }

        /// <summary>
        /// Checks that <see cref="WebSocketPath"/> fits what Unity Transport stores, which is checked when a WebSocket driver is about to be created.
        /// </summary>
        /// <param name="isWebSocket">True when the driver to create speaks WebSocket directly, which is never the case under Relay.</param>
        /// <returns><see langword="true"/> when no driver needs the path or it fits, otherwise <see langword="false"/> after logging why.</returns>
        internal bool IsWebSocketPathValid(bool isWebSocket)
        {
            if (!isWebSocket || Addressing is UnityTransportAddressing.Relay)
                return true;

            string webSocketPath = GetWebSocketPath();
            int pathBytes = System.Text.Encoding.UTF8.GetByteCount(webSocketPath);

            if (pathBytes <= FixedString128Bytes.UTF8MaxLengthInBytes)
                return true;

            Logger<UnityTransportSockets>.LogError($"[{nameof(WebSocketPath)}] holds [{pathBytes}] bytes and Unity Transport keeps at most [{FixedString128Bytes.UTF8MaxLengthInBytes}], so the transport cannot start.");

            return false;
        }

        /// <summary>
        /// Gets the largest packet the server accepts from a client: <see cref="MaximumClientPacketBytes"/>, or the engine's own limit
        /// when it is unset.
        /// </summary>
        /// <returns>The limit in bytes, or <see cref="UnsetMaximumClientPacketBytes"/> for none.</returns>
        internal uint GetMaximumClientPacketBytes()
        {
            if (MaximumClientPacketBytes is not UnsetMaximumClientPacketBytes)
                return MaximumClientPacketBytes;

            ClientLimits clientLimits = CoreManager.ServerManager.ClientLimits;

            if (!clientLimits.Enabled || clientLimits.MaximumPacketBytes == ClientLimits.UnsetLimit)
                return UnsetMaximumClientPacketBytes;

            return (uint)clientLimits.MaximumPacketBytes;
        }

        /// <summary>
        /// Counts a packet Unity Transport refused and raises <see cref="SendFailed"/>, keeping a handler that throws from breaking the send it was raised from.
        /// </summary>
        /// <param name="networkRole">Which half of this transport was sending.</param>
        /// <param name="connection">Who the packet was for.</param>
        /// <param name="channel">The channel it was sent on.</param>
        /// <param name="statusCode">Unity Transport's reason for refusing it.</param>
        /// <remarks>A reason that says the link is already gone is neither counted nor raised, because the driver's report of the close is on its way.</remarks>
        internal void NotifySendFailed(NetworkRole networkRole, Connection connection, Channel channel, StatusCode statusCode)
        {
            if (statusCode is StatusCode.NetworkIdMismatch or StatusCode.NetworkVersionMismatch or StatusCode.NetworkStateMismatch)
                return;

            if (channel is Channel.Reliable)
                FailedReliableSendCount++;
            else
                FailedUnreliableSendCount++;

            try
            {
                SendFailed?.Invoke(networkRole, connection, channel, statusCode);
            }
            catch (Exception exception)
            {
                Logger<UnityTransportSockets>.LogError($"A [{nameof(SendFailed)}] handler threw: [{exception}].");
            }
        }

        /// <summary>
        /// Changes a socket's local Connection state, logging when the engine refuses.
        /// </summary>
        /// <param name="transportManager">The socket's TransportManager.</param>
        /// <param name="networkRole">The role to move.</param>
        /// <param name="localConnectionState">The state to move to.</param>
        /// <param name="connection">The role's Connection.</param>
        /// <returns><see langword="true"/> when the role is in that state afterwards.</returns>
        /// <param name="disconnectReason">Why the link went down, for a change to Disconnected, or <see langword="null"/> for none.</param>
        internal static bool TryChangeLocalState(TransportManager transportManager, NetworkRole networkRole, LocalConnectionState localConnectionState, Connection connection, string disconnectReason = null)
        {
            ConnectionStateChangeResult connectionStateChangeResult = transportManager.SetLocalConnectionState(networkRole, localConnectionState, connection, disconnectReason);

            if (connectionStateChangeResult is ConnectionStateChangeResult.Success or ConnectionStateChangeResult.AlreadyInState)
                return true;

            Logger<UnityTransportSockets>.LogError($"The [{networkRole}] could not be moved to [{localConnectionState}]: [{connectionStateChangeResult}].");

            return false;
        }

        /// <summary>
        /// Walks a socket's local Connection down through disconnecting to disconnected, unless it is already there.
        /// </summary>
        /// <param name="transportManager">The socket's TransportManager.</param>
        /// <param name="networkRole">The role to move.</param>
        /// <param name="connection">The role's Connection.</param>
        /// <param name="disconnectReason">Why the link went down, given to the game with the final change, or <see langword="null"/> for none.</param>
        internal static void ChangeLocalStateToDisconnected(TransportManager transportManager, NetworkRole networkRole, Connection connection, string disconnectReason = null)
        {
            if (connection.LocalState is LocalConnectionState.Disconnected)
                return;

            // Connecting goes straight down: passing through Disconnecting is for a link that was up.
            if (connection.LocalState is LocalConnectionState.Connected)
                TryChangeLocalState(transportManager, networkRole, LocalConnectionState.Disconnecting, connection);

            TryChangeLocalState(transportManager, networkRole, LocalConnectionState.Disconnected, connection, disconnectReason);
        }

        /// <summary>
        /// Gets the plain-words reason a link closed from the other end or from a timeout, which is also what the game is told.
        /// </summary>
        /// <param name="disconnectReason">The reason the driver reported.</param>
        /// <returns>The text, or <see langword="null"/> when the driver's reason has none.</returns>
        /// <remarks>The texts are constants, so a close allocates no string.</remarks>
        internal static string GetCloseText(DisconnectReason disconnectReason) => disconnectReason switch
        {
            DisconnectReason.Timeout => "nothing heard within the connected timeout",
            DisconnectReason.MaxConnectionAttempts => "the server never answered within the connecting timeout",
            DisconnectReason.ClosedByRemote => "closed by the other end (on a client: kicked, refused, server full or server stopped)",
            DisconnectReason.AuthenticationFailure => "DTLS or TLS authentication failed",
            DisconnectReason.ProtocolError => "Unity Transport protocol error",
            DisconnectReason.HostNotFound => "host name not found",
            _ => null
        };

        /// <summary>
        /// Logs why a link closed from the other end or from a timeout.
        /// </summary>
        /// <param name="subject">What closed, as the line names it, such as <c>A client</c>.</param>
        /// <param name="disconnectReason">The reason the driver reported.</param>
        /// <remarks>Only closes this peer did not ask for are logged, so a deliberate stop stays quiet.</remarks>
        internal static void LogClosed(string subject, DisconnectReason disconnectReason)
        {
            string text = GetCloseText(disconnectReason);
            string ending = text is null ? "." : $" {text}.";

            Logger<UnityTransportSockets>.LogInformation($"{subject} closed: [{disconnectReason}]{ending}");
        }

        /// <inheritdoc/>
        /// <remarks>Records the packet's size, then routes it to the sending role's socket.</remarks>
        protected override void OnSendPacket(OutgoingPacket outgoingPacket)
        {
            RecordPacketSize(outgoingPacket.Channel, outgoingPacket.Payload.Count);

            base.OnSendPacket(outgoingPacket);
        }

        /// <inheritdoc/>
        /// <remarks>Adds <see cref="AddressArgument"/> and <see cref="AddressingArgument"/>.</remarks>
        protected override void OnApplyCommandLineArguments(CommandLineArguments commandLineArguments)
        {
            base.OnApplyCommandLineArguments(commandLineArguments);

            if (commandLineArguments.TryGetValue(AddressArgument, out string address))
                RemoteAddress = address;

            if (!commandLineArguments.TryGetValue(AddressingArgument, out string addressingText))
                return;

            if (Enum.TryParse(addressingText, ignoreCase: true, out UnityTransportAddressing addressing) && Enum.IsDefined(typeof(UnityTransportAddressing), addressing))
                Addressing = addressing;
            else
                Logger<UnityTransportSockets>.LogError($"The launch argument [{AddressingArgument}] value [{addressingText}] is not one of [{string.Join(", ", Enum.GetNames(typeof(UnityTransportAddressing)))}].");
        }

        /// <summary>
        /// Gets <see cref="WebSocketPath"/> as Unity Transport accepts it.
        /// </summary>
        /// <returns>The path, <see cref="DefaultWebSocketPath"/> when none is set, and always with a leading slash.</returns>
        private string GetWebSocketPath()
        {
            if (string.IsNullOrEmpty(WebSocketPath))
                return DefaultWebSocketPath;

            return WebSocketPath[0] == '/' ? WebSocketPath : $"/{WebSocketPath}";
        }

        /// <summary>
        /// Builds Unity Transport's simulator parameters from the conditions set, or all zero when none are.
        /// </summary>
        /// <returns>The parameters, with every value inside the range <see cref="NetworkSimulatorParameter.Validate"/> accepts.</returns>
        /// <remarks>Negative delays are raised to zero, a chance that is not a number is read as zero, and percentages are clamped to 0 through 100, so conditions never fail validation.</remarks>
        private NetworkSimulatorParameter CreateNetworkSimulatorParameter()
        {
            if (_networkConditions is not { IsSimulating: true } networkConditions)
                return default;

            return new()
            {
                SendDelayMS = (uint)Math.Max(0, networkConditions.LatencyMilliseconds),
                SendJitterMS = (uint)Math.Max(0, networkConditions.JitterMilliseconds),
                SendPacketLossPercent = ToPercent(networkConditions.PacketLossChance),
                SendDuplicatePercent = ToPercent(networkConditions.DuplicateChance)
            };
        }

        /// <summary>
        /// Converts a chance from 0 to 1 into a percentage from 0 to 100.
        /// </summary>
        /// <param name="chance">The chance, where one that is not a number counts as zero.</param>
        /// <returns>The percentage, clamped to 0 through 100.</returns>
        private static float ToPercent(float chance) => float.IsNaN(chance) ? 0f : Math.Clamp(chance * 100f, 0f, 100f);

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
