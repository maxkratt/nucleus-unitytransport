#if NUCLEUS_UNITY_TRANSPORT
using Unity.Networking.Transport.Relay;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// A Relay allocation the game created for this peer to host on, and the join code other peers reach it by.
    /// </summary>
    /// <remarks>Returned by <see cref="UnityTransportSessionHost.RelayAllocationHandler"/> when host migration promotes this peer under Relay.</remarks>
    public readonly struct UnityTransportRelayAllocation
    {
        /// <summary>
        /// The host's Relay data, as Multiplayer Services builds it from the allocation.
        /// </summary>
        public readonly RelayServerData RelayServerData;
        /// <summary>
        /// The join code of the allocation, which the session directory hands to every other peer.
        /// </summary>
        public readonly string JoinCode;

        /// <summary>
        /// Creates an allocation record.
        /// </summary>
        /// <param name="relayServerData">The host's Relay data.</param>
        /// <param name="joinCode">The join code of the allocation.</param>
        public UnityTransportRelayAllocation(RelayServerData relayServerData, string joinCode)
        {
            RelayServerData = relayServerData;
            JoinCode = joinCode;
        }
    }
}
#endif
