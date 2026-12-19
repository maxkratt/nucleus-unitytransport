#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Threading.Tasks;
using Nucleus.Integrations.Unity.Transports;
using Nucleus.Managers.Core;
using Nucleus.Transports;
using Unity.Networking.Transport.Relay;

namespace Nucleus.Integrations.UnityTransport.Tests
{
    /// <summary>
    /// Adds a <see cref="UnityTransportSockets"/> to a play mode test's peer, standing in for the transport's own component.
    /// </summary>
    public class UnityTransportPlayTestTransport : NetworkTransport
    {
        /// <summary>
        /// The address and port the peer's client dials.
        /// </summary>
        public string RemoteAddress;
        /// <summary>
        /// The port the peer's server listens on.
        /// </summary>
        public ushort Port;
        /// <summary>
        /// How the peer's server listens and its client dials.
        /// </summary>
        public UnityTransportAddressing Addressing;
        /// <summary>
        /// The URL path the peer's WebSocket server accepts connections on and its WebSocket client dials.
        /// </summary>
        public string WebSocketPath = UnityTransportSockets.DefaultWebSocketPath;
        /// <summary>
        /// The Relay data the peer uses under <see cref="UnityTransportAddressing.Relay"/>, or <see langword="null"/> for none.
        /// </summary>
        [NonSerialized]
        public RelayServerData? RelayServerData;
        /// <summary>
        /// The certificate the peer's server presents, or <see langword="null"/> for a plain server.
        /// </summary>
        public string ServerCertificatePem;
        /// <summary>
        /// The private key of <see cref="ServerCertificatePem"/>.
        /// </summary>
        public string ServerPrivateKeyPem;
        /// <summary>
        /// The common name the peer's client expects of the server, or <see langword="null"/> for a plain client.
        /// </summary>
        public string ServerCommonName;
        /// <summary>
        /// The certificate authority the peer's secure client trusts, or <see langword="null"/> for the platform's trust store.
        /// </summary>
        public string CaCertificatePem;

        /// <inheritdoc/>
        public override async Task<Transport> AddTransportAsync(CoreManager coreManager)
        {
            UnityTransportSockets unityTransportSockets = (UnityTransportSockets)await coreManager.TransportManager.AddTransportAsync<UnityTransportSockets>();

            unityTransportSockets.RemoteAddress = RemoteAddress;
            unityTransportSockets.Addressing = Addressing;
            unityTransportSockets.WebSocketPath = WebSocketPath;
            unityTransportSockets.RelayServerData = RelayServerData;
            unityTransportSockets.ServerCertificatePem = ServerCertificatePem;
            unityTransportSockets.ServerPrivateKeyPem = ServerPrivateKeyPem;
            unityTransportSockets.ServerCommonName = ServerCommonName;
            unityTransportSockets.CaCertificatePem = CaCertificatePem;
            unityTransportSockets.SetPort(Port);
            unityTransportSockets.TrySetBindAddress(UnityTransportSockets.LocalhostText);

            return unityTransportSockets;
        }
    }
}
#endif
