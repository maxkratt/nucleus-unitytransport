#if NUCLEUS_UNITY_TRANSPORT
using Nucleus.Integrations.Newfarm;
using Nucleus.Integrations.Unity.Transports;
using Nucleus.Transports;
using UnityEngine;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// Host migration over Unity Transport: a session survives losing whoever hosts it, whether peers reach each other by address or
    /// through Unity Relay.
    /// </summary>
    /// <remarks>
    /// Put it beside a <see cref="NucleusUnityTransport"/>; having it there is what turns host migration on. A game then starts and joins as
    /// it would without it: a server opens a session with the directory once it is running, and every client that authenticates is told
    /// which session it is in, so a peer that joined by address or join code survives losing that host. A host addressed over UDP or
    /// WebSocket publishes <see cref="HostedAddress"/>, or its bind address when that is empty. A Relay host publishes
    /// <see cref="NucleusUnityTransport.RelayJoinCode"/>, and under Relay the game sets <see cref="RelayAllocator"/> and
    /// <see cref="RelayJoiner"/>, since the transport never touches Unity Services itself.
    /// The directory is reached over UDP, so a WebGL player has no host migration.
    /// Sessions need Nucleus Pro. This compiles in both editions, but with a Free <c>Nucleus.dll</c>
    /// <see cref="Nucleus.Managers.Server.ServerManager.IsHostMigrationAvailable"/> reads <see langword="false"/> and every session call
    /// returns <see langword="false"/>.
    /// </remarks>
    [RequireComponent(typeof(NucleusUnityTransport))]
    [HelpURL("https://github.com/maxkratt/nucleus-unitytransport#host-migration")]
    public class UnityTransportHostMigration : NetworkHostMigration
    {
        /// <summary>
        /// The address other peers reach this peer at when it hosts over UDP or WebSocket.
        /// </summary>
        /// <remarks>Read when the transport is added. Has no effect under Relay.</remarks>
        public string HostedAddress { get => _hostedAddress; set => _hostedAddress = value; }

        /// <summary>
        /// Creates a Relay allocation for this peer when it takes the session over under Relay.
        /// </summary>
        /// <remarks>Accepted at any time and used at the next handover. Without it this peer cannot be promoted under Relay.</remarks>
        public UnityTransportSessionHost.RelayAllocationHandler RelayAllocator
        {
            get => _relayAllocator;
            set
            {
                _relayAllocator = value;

                if (_unityTransportSessionHost is not null)
                    _unityTransportSessionHost.RelayAllocator = value;
            }
        }

        /// <summary>
        /// Turns a join code into join data when this peer follows the session to a new host under Relay.
        /// </summary>
        /// <remarks>Accepted at any time and used at the next handover. Without it this peer cannot rejoin under Relay.</remarks>
        public UnityTransportSessionHost.RelayJoinHandler RelayJoiner
        {
            get => _relayJoiner;
            set
            {
                _relayJoiner = value;

                if (_unityTransportSessionHost is not null)
                    _unityTransportSessionHost.RelayJoiner = value;
            }
        }

        /// <summary>
        /// The address other peers reach this peer at when it hosts over UDP or WebSocket.
        /// </summary>
        [SerializeField]
        [Tooltip("Address other peers reach this peer at when it hosts over UDP or WebSocket, such as a public address with a forwarded port. Leave empty to use the bind address, or this machine's own IPv4 address, which only reaches the same network. Ignored under Relay.")]
        private string _hostedAddress = string.Empty;

        /// <summary>
        /// The Relay allocation callback set from code, or <see langword="null"/> for none.
        /// </summary>
        private UnityTransportSessionHost.RelayAllocationHandler _relayAllocator;

        /// <summary>
        /// The Relay join callback set from code, or <see langword="null"/> for none.
        /// </summary>
        private UnityTransportSessionHost.RelayJoinHandler _relayJoiner;

        /// <summary>
        /// The session host this created, or <see langword="null"/> until <see cref="CreateSessionHost"/> has run.
        /// </summary>
        private UnityTransportSessionHost _unityTransportSessionHost;

        /// <inheritdoc/>
        protected override ISessionHost CreateSessionHost(Transport transport)
        {
            if (UnityTransportSockets.IsWebGlPlayer)
            {
                Debug.LogWarning($"[{nameof(UnityTransportHostMigration)}] on [{name}] is off in a WebGL player, which cannot reach a session directory over UDP.");

                return null;
            }

            if (transport is UnityTransportSockets unityTransportSockets)
            {
                _unityTransportSessionHost = new(unityTransportSockets)
                {
                    HostedAddress = _hostedAddress,
                    RelayAllocator = _relayAllocator,
                    RelayJoiner = _relayJoiner
                };

                return _unityTransportSessionHost;
            }

            Debug.LogError($"[{nameof(UnityTransportHostMigration)}] on [{name}] needs a {nameof(NucleusUnityTransport)} beside it and found [{transport.GetType().Name}], so host migration is off.");

            return null;
        }
    }
}
#endif
