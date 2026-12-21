using System;
using System.Threading.Tasks;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Integrations.Unity.Transports;
using Nucleus.Managers.Core;
using Nucleus.Transports;
using UnityEngine;
#if NUCLEUS_UNITY_TRANSPORT
using Unity.Networking.Transport.Relay;
#endif

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// Inspector-configurable component for the <see cref="UnityTransportSockets"/> transport. Place it on the UnityCoreManager's GameObject;
    /// the <see cref="UnityTransportManager"/> adds it to the CoreManager with these settings applied.
    /// </summary>
    /// <remarks>
    /// Unity Services, sign-in and Relay allocation belong to the game, never to this component, which is handed the result through <see cref="RelayServerData"/>.
    /// What cannot be serialized is set from code: <see cref="RelayServerData"/>, <see cref="RelayJoinCode"/> and <see cref="ConnectingClientValidator"/>
    /// here, and the bytes a client sends with its request to connect, <see cref="UnityTransportSockets.ConnectPayload"/>, on the transport
    /// itself once it has been added.
    /// </remarks>
    [DisallowMultipleComponent]
    [HelpURL("https://github.com/maxkratt/nucleus-unitytransport#nucleusunitytransport")]
    public class NucleusUnityTransport : NetworkTransport
    {
#if NUCLEUS_UNITY_TRANSPORT
        /// <summary>
        /// The address and port a client connects to.
        /// </summary>
        /// <remarks>Accepted at any time and applied at the next client start. Ignored under <see cref="UnityTransportAddressing.Relay"/>.</remarks>
        public string RemoteAddress
        {
            get => _remoteAddress;
            set
            {
                _remoteAddress = value;

                if (_unityTransportSockets is not null)
                    _unityTransportSockets.RemoteAddress = value;
            }
        }
        /// <summary>
        /// The local address a server listens on: an IPv4 or IPv6 address, <c>localhost</c>, or empty to listen on every IPv4 interface.
        /// </summary>
        /// <remarks>Accepted at any time and applied at the next server start. Ignored under <see cref="UnityTransportAddressing.Relay"/>.</remarks>
        public string BindAddress
        {
            get => _bindAddress;
            set
            {
                _bindAddress = value;

                if (_unityTransportSockets is not null)
                    _unityTransportSockets.TrySetBindAddress(value);
            }
        }
        /// <summary>
        /// Which protocols a server listens on and a client dials.
        /// </summary>
        /// <remarks>Accepted at any time and applied at the next start.</remarks>
        public UnityTransportAddressing Addressing
        {
            get => _addressing;
            set
            {
                _addressing = value;

                if (_unityTransportSockets is not null)
                    _unityTransportSockets.Addressing = value;
            }
        }
        /// <summary>
        /// The URL path a WebSocket server accepts connections on and a WebSocket client dials.
        /// </summary>
        /// <remarks><see langword="null"/> or empty means <c>/</c>. Accepted at any time and applied at the next start. Ignored under <see cref="UnityTransportAddressing.Relay"/>.</remarks>
        public string WebSocketPath
        {
            get => _webSocketPath;
            set
            {
                _webSocketPath = value;

                if (_unityTransportSockets is not null)
                    _unityTransportSockets.WebSocketPath = value;
            }
        }
        /// <summary>
        /// The Relay allocation used under <see cref="UnityTransportAddressing.Relay"/>: the host's data on a host, the join data on a client.
        /// </summary>
        /// <remarks>
        /// It cannot be serialized, so the game sets it from code once it holds the allocation. Accepted at any time and applied at the
        /// next start.
        /// </remarks>
        public RelayServerData? RelayServerData
        {
            get => _relayServerData;
            set
            {
                _relayServerData = value;

                if (_unityTransportSockets is not null)
                    _unityTransportSockets.RelayServerData = value;
            }
        }
        /// <summary>
        /// The join code of the host's Relay allocation in <see cref="RelayServerData"/>, which host migration hands to other peers.
        /// </summary>
        /// <remarks>Needed only by a Relay host with a <see cref="UnityTransportHostMigration"/> beside this component. Accepted at any time and read when its session opens; a Relay server whose session could not open for want of it opens the session once it is set.</remarks>
        public string RelayJoinCode
        {
            get => _relayJoinCode;
            set
            {
                _relayJoinCode = value;

                if (_unityTransportSockets is not null)
                    _unityTransportSockets.RelayJoinCode = value;
            }
        }
        /// <summary>
        /// An optional gate every client asking to connect passes before the engine sees it, or <see langword="null"/> to accept anyone while the server has room.
        /// </summary>
        /// <remarks>Accepted at any time and applied at once. The validator also reads the bytes a client set in <see cref="UnityTransportSockets.ConnectPayload"/>.</remarks>
        public UnityTransportSockets.ConnectingClientValidatorHandler ConnectingClientValidator
        {
            get => _connectingClientValidator;
            set
            {
                _connectingClientValidator = value;

                if (_unityTransportSockets is not null)
                    _unityTransportSockets.ConnectingClientValidator = value;
            }
        }
        /// <summary>
        /// The former name of <see cref="ConnectingClientValidator"/>.
        /// </summary>
        [Obsolete("ConnectingClientFilter was renamed to ConnectingClientValidator; use ConnectingClientValidator instead.")]
        public UnityTransportSockets.ConnectingClientFilterHandler ConnectingClientFilter
        {
            get => ConnectingClientValidator is null ? null : new UnityTransportSockets.ConnectingClientFilterHandler(ConnectingClientValidator);
            set => ConnectingClientValidator = value is null ? null : new UnityTransportSockets.ConnectingClientValidatorHandler(value);
        }
#endif
        /// <summary>
        /// The message logged, and thrown from a start, while Unity Transport is not available.
        /// </summary>
        public const string UnityTransportMissingText = "Unity Transport (com.unity.transport) is not available, so the Unity Transport transport is compiled out and cannot start. The package is built into Unity 6.5 and newer, so open this project in Unity 6.5 or newer.";
        /// <summary>
        /// The fewest connections the inspector lets a server accept.
        /// </summary>
        /// <remarks>Zero is left out because the engine reads it as <see cref="ServerConfiguration.UnsetMaximumConnections"/>, any number.</remarks>
        public const uint MaximumConnectionsFloor = 1;
        /// <summary>
        /// Renamed to <see cref="MaximumConnectionsFloor"/>.
        /// </summary>
        [Obsolete("MinimumMaximumConnections was renamed to MaximumConnectionsFloor; use MaximumConnectionsFloor instead.")]
        public const uint MinimumMaximumConnections = MaximumConnectionsFloor;
        /// <summary>
        /// Which protocols a server listens on and a client dials.
        /// </summary>
        [SerializeField]
        [Tooltip("Which protocols a server listens on and a client dials: UDP, WebSocket (the only direct protocol a WebGL build has), both at once, or Unity Relay. Both peers use the same mode.")]
        private UnityTransportAddressing _addressing;
        /// <summary>
        /// The address and port a client connects to.
        /// </summary>
        [SerializeField]
        [Tooltip("IP address or host name and port a client connects to, such as 203.0.113.7:7777 or [2001:db8::7]:7777. Without a port, the port below is used. Empty joins this peer's own server. Ignored while this peer runs a server; its client joins that server.")]
        private string _remoteAddress = string.Empty;
        /// <summary>
        /// The port a server listens on and a client dials when its address has none.
        /// </summary>
        [SerializeField]
        [Tooltip("Port the server listens on, and clients dial when the address has none. A UDP and WebSocket server uses it for both.")]
        private ushort _port = 7777;
        /// <summary>
        /// The URL path a WebSocket server accepts connections on and a WebSocket client dials.
        /// </summary>
        [SerializeField]
        [Tooltip("URL path a WebSocket server accepts connections on and a WebSocket client dials, such as /game. Empty means /. Both peers use the same path. Ignored under Relay.")]
        private string _webSocketPath = "/";
        /// <summary>
        /// The local IPv4 or IPv6 address a server listens on.
        /// </summary>
        [SerializeField]
        [Tooltip("Local IPv4 or IPv6 address, or localhost, a server listens on. Empty listens on every IPv4 interface.")]
        private string _bindAddress = string.Empty;
        /// <summary>
        /// Seconds a link may spend connecting before Unity Transport gives up on it.
        /// </summary>
        /// <remarks>Zero uses the idle timeout.</remarks>
        [SerializeField]
        [Tooltip("Seconds a link may spend connecting before it gives up. Zero uses the idle timeout.")]
        private ushort _connectingTimeoutSeconds = 10;
        /// <summary>
        /// Seconds a connected peer waits without hearing from the other side before Unity Transport drops the link.
        /// </summary>
        /// <remarks>Unity Transport applies at least one second.</remarks>
        [SerializeField]
        [Tooltip("Seconds a peer waits without hearing from the other side before the link drops. At least one second.")]
        private ushort _idleTimeoutSeconds = 15;
        /// <summary>
        /// The most clients the server accepts at once, the host's own client included.
        /// </summary>
        [SerializeField]
        [Tooltip("Most clients the server accepts at once. A host's own client takes one place, so 4 seats the host and three others.")]
        private uint _maximumConnections = 250;
        /// <summary>
        /// The largest packet a client may send the server, in bytes, before the server disconnects it.
        /// </summary>
        /// <remarks><see cref="UnityTransportSockets.UnsetMaximumClientPacketBytes"/> uses the engine's limit.</remarks>
        [SerializeField]
        [Tooltip("Largest packet a client may send the server; a client that sends a larger one is disconnected. Zero uses the engine's own client limit, and sets none while that is disabled.")]
        private uint _maximumClientPacketBytes;
        /// <summary>
        /// The server's certificate chain in PEM format.
        /// </summary>
        [SerializeField]
        [Tooltip("Certificate chain of a secure server, in PEM format. With the private key it makes the server secure: DTLS over UDP, TLS over WebSocket. Ignored under Relay.")]
        private string _serverCertificatePem = string.Empty;
        /// <summary>
        /// The server's private key in PEM format.
        /// </summary>
        [SerializeField]
        [Tooltip("Private key of the server's certificate, in PEM format. Keep it out of version control where the project is shared. Ignored under Relay.")]
        private string _serverPrivateKeyPem = string.Empty;
        /// <summary>
        /// The common name the server's certificate must carry.
        /// </summary>
        [SerializeField]
        [Tooltip("Common name the server's certificate must carry. Setting it makes a client secure. On WebGL it is the host of the wss address. Ignored under Relay.")]
        private string _serverCommonName = string.Empty;
        /// <summary>
        /// The certificate authority a secure client trusts, in PEM format.
        /// </summary>
        [SerializeField]
        [Tooltip("Certificate authority a secure client trusts, in PEM format. Empty uses the platform's trust store. Ignored on WebGL and under Relay.")]
        private string _caCertificatePem = string.Empty;
#if NUCLEUS_UNITY_TRANSPORT
        /// <summary>
        /// The Relay data set from code, or <see langword="null"/> for none.
        /// </summary>
        private RelayServerData? _relayServerData;
        /// <summary>
        /// The Relay join code set from code, or <see langword="null"/> for none.
        /// </summary>
        private string _relayJoinCode;
        /// <summary>
        /// The client gate set from code, or <see langword="null"/> for none.
        /// </summary>
        private UnityTransportSockets.ConnectingClientValidatorHandler _connectingClientValidator;
        /// <summary>
        /// The transport this component configured, or <see langword="null"/> before it has.
        /// </summary>
        private UnityTransportSockets _unityTransportSockets;

        /// <inheritdoc/>
        public override async Task<Transport> AddTransportAsync(CoreManager coreManager)
        {
            _unityTransportSockets = (UnityTransportSockets)await coreManager.TransportManager.AddTransportAsync<UnityTransportSockets>();

            _unityTransportSockets.Addressing = _addressing;
            _unityTransportSockets.RemoteAddress = _remoteAddress;
            _unityTransportSockets.WebSocketPath = _webSocketPath;
            _unityTransportSockets.RelayServerData = _relayServerData;
            _unityTransportSockets.RelayJoinCode = _relayJoinCode;
            _unityTransportSockets.ConnectingClientValidator = _connectingClientValidator;
            _unityTransportSockets.SetPort(_port);
            _unityTransportSockets.TrySetBindAddress(_bindAddress);
            _unityTransportSockets.Configuration.ConnectingTimeoutSeconds = _connectingTimeoutSeconds;
            _unityTransportSockets.Configuration.ConnectedTimeoutSeconds = _idleTimeoutSeconds;
            _unityTransportSockets.SetMaximumConnections(_maximumConnections);
            _unityTransportSockets.MaximumClientPacketBytes = _maximumClientPacketBytes;
            _unityTransportSockets.ServerCertificatePem = _serverCertificatePem;
            _unityTransportSockets.ServerPrivateKeyPem = _serverPrivateKeyPem;
            _unityTransportSockets.ServerCommonName = _serverCommonName;
            _unityTransportSockets.CaCertificatePem = _caCertificatePem;

            return _unityTransportSockets;
        }
#else
        /// <inheritdoc/>
        /// <remarks>Unity Transport is not available here, so there is no transport to add; the transport manager logs the refusal and skips it.</remarks>
        public override Task<Transport> AddTransportAsync(CoreManager coreManager) => throw new InvalidOperationException(UnityTransportMissingText);
#endif
    }
}
