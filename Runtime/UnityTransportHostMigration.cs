#if NUCLEUS_UNITY_TRANSPORT
using System.Threading.Tasks;
using CodeBoost.Logging;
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
    /// <see cref="RelayJoiner"/>, since the transport never touches Unity Services itself. A Relay server that starts before the game has
    /// set <see cref="NucleusUnityTransport.RelayJoinCode"/> plays on without a session, and opens it the moment the join code is set.
    /// The directory is reached over UDP, so a WebGL player has no host migration.
    /// Sessions need Nucleus Pro. This compiles in both editions, but with a Free <c>Nucleus.dll</c>
    /// <see cref="Nucleus.Managers.Server.ServerManager.IsHostMigrationAvailableInEdition"/> reads <see langword="false"/> and every session call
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

        /// <summary>
        /// The transport this tracks, or <see langword="null"/> until <see cref="CreateSessionHost"/> has run.
        /// </summary>
        private UnityTransportSockets _unityTransportSockets;

        /// <summary>
        /// True from the moment a Relay server's session failed to open for want of a join code until one is set.
        /// </summary>
        /// <remarks>Set by <see cref="OnSessionOpenFailed"/> and cleared by <see cref="OnRelayJoinCodeChanged"/>, so the retry follows the join code being set rather than polling for it.</remarks>
        private bool _isAwaitingRelayJoinCode;

        /// <summary>
        /// True when the join code was set while no attempt was waiting for it, so the next failed attempt may have missed it.
        /// </summary>
        /// <remarks>Consumed by <see cref="OnSessionOpenFailed"/>, so one join code change causes at most one retry.</remarks>
        private bool _isJoinCodeSetUnclaimed;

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

                _unityTransportSockets = unityTransportSockets;
                _unityTransportSockets.RelayJoinCodeChanged += OnRelayJoinCodeChanged;

                return _unityTransportSessionHost;
            }

            Debug.LogError($"[{nameof(UnityTransportHostMigration)}] on [{name}] needs a {nameof(NucleusUnityTransport)} beside it and found [{transport.GetType().Name}], so host migration is off.");

            return null;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A Relay server with no join code has nothing to publish, so its session waits for <see cref="NucleusUnityTransport.RelayJoinCode"/>.
        /// If the code was set while the attempt ran, the session opens again at once.
        /// </remarks>
        protected override void OnSessionOpenFailed(SessionOpenResult sessionOpenResult)
        {
            base.OnSessionOpenFailed(sessionOpenResult);

            if (sessionOpenResult is not SessionOpenResult.HostedCredentialUnavailable || _unityTransportSockets is not { Addressing: UnityTransportAddressing.Relay })
                return;

            if (string.IsNullOrEmpty(_unityTransportSockets.RelayJoinCode))
            {
                _isJoinCodeSetUnclaimed = false;
                _isAwaitingRelayJoinCode = true;

                return;
            }

            /* Any other failure with a code set (such as one the transport refuses) is not cured by trying again; only a code set during the attempt is. */
            if (!_isJoinCodeSetUnclaimed)
                return;

            _isJoinCodeSetUnclaimed = false;

            _ = OpenSessionAgainAsync();
        }

        /// <inheritdoc/>
        /// <remarks>Stops listening for the join code before the base hands the session on.</remarks>
        protected override void OnDestroy()
        {
            if (_unityTransportSockets is not null)
                _unityTransportSockets.RelayJoinCodeChanged -= OnRelayJoinCodeChanged;

            _unityTransportSockets = null;
            _isAwaitingRelayJoinCode = false;
            _isJoinCodeSetUnclaimed = false;

            base.OnDestroy();
        }

        /// <summary>
        /// Opens the session of a Relay server that was waiting for its join code, now that one is set.
        /// </summary>
        /// <param name="relayJoinCode">The join code that was set.</param>
        private void OnRelayJoinCodeChanged(string relayJoinCode)
        {
            if (string.IsNullOrEmpty(relayJoinCode))
                return;

            if (!_isAwaitingRelayJoinCode)
            {
                _isJoinCodeSetUnclaimed = true;

                return;
            }

            _isAwaitingRelayJoinCode = false;

            _ = OpenSessionAgainAsync();
        }

        /// <summary>
        /// Asks the coordinator to open the session of the server that is running, which it could not when the server started.
        /// </summary>
        /// <returns>The attempt.</returns>
        /// <remarks>The result is logged rather than raised, so a failure here does not wait for another join code on its own.</remarks>
        private async Task OpenSessionAgainAsync()
        {
            try
            {
                NewfarmHostMigration newfarmHostMigration = Migration;

                if (newfarmHostMigration is null)
                    return;

                SessionOpenResult sessionOpenResult = await newfarmHostMigration.OpenSessionAsync(NewfarmHostMigration.DefaultTimeoutMilliseconds);

                if (sessionOpenResult is not SessionOpenResult.Success)
                    Logger<UnityTransportHostMigration>.LogWarning($"The session did not open after the Relay join code was set: [{sessionOpenResult}].");
            }
            catch (System.Exception exception)
            {
                Logger<UnityTransportHostMigration>.LogError($"Opening the session after the Relay join code was set threw [{exception}].");
            }
        }
    }
}
#endif
