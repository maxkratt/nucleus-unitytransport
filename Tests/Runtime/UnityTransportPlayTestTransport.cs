#if NUCLEUS_UNITY_TRANSPORT
using System.Threading.Tasks;
using Nucleus.Integrations.Unity.Transports;
using Nucleus.Managers.Core;
using Nucleus.Transports;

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
        public string ServerAddress;
        /// <summary>
        /// The port the peer's server listens on.
        /// </summary>
        public ushort Port;

        /// <inheritdoc/>
        public override async Task<Transport> AddToAsync(CoreManager coreManager)
        {
            UnityTransportSockets unityTransportSockets = (UnityTransportSockets)await coreManager.TransportManager.AddTransportAsync<UnityTransportSockets>();

            unityTransportSockets.ServerAddress = ServerAddress;
            unityTransportSockets.SetPort(Port);
            unityTransportSockets.SetBindAddress(UnityTransportSockets.LocalhostText);

            return unityTransportSockets;
        }
    }
}
#endif
