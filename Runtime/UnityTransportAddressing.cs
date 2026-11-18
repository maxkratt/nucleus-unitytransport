#if NUCLEUS_UNITY_TRANSPORT
namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// How a <see cref="UnityTransportSockets"/> reaches the other peer: which protocols a server listens on and which a client dials.
    /// </summary>
    public enum UnityTransportAddressing : byte
    {
        /// <summary>
        /// Plain UDP, which is not available on WebGL.
        /// </summary>
        Udp,
        /// <summary>
        /// WebSocket over TCP, the only direct protocol a WebGL build can use.
        /// </summary>
        WebSocket,
        /// <summary>
        /// A server listens on UDP and on WebSocket at once, on the same port number, so native and browser clients can join one game.
        /// A client dials UDP, or WebSocket on WebGL.
        /// </summary>
        UdpAndWebSocket,
        /// <summary>
        /// Unity Relay: both peers reach each other through the Relay server named by <see cref="UnityTransportSockets.RelayServerData"/>, over
        /// UDP or WebSocket as that data says.
        /// </summary>
        Relay
    }
}
#endif
