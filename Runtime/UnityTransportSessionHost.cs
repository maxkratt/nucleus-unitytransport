#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CodeBoost.Logging;
using Newfarm.Wire;
using Nucleus.Connections;
using Nucleus.Integrations.Newfarm;
using Nucleus.Managers.Client;
using Nucleus.Managers.Transports;
using Nucleus.Transports;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Relay;

namespace Nucleus.Integrations.UnityTransport
{
    /// <summary>
    /// Carries a session over Unity Transport on behalf of a newfarm directory, which is the whole of what this transport contributes to a
    /// handover.
    /// </summary>
    /// <remarks>
    /// Noticing the host go, being elected, adopting the world and finding where the session moved to all belong to
    /// <see cref="NewfarmHostMigration"/>. This is only the part that is Unity Transport: listening, naming where, connecting to somebody
    /// else, and leaving.
    /// The credential follows <see cref="UnityTransportSockets.Addressing"/>. Over UDP, WebSocket or both it is an address and port, which
    /// is <see cref="HostedAddress"/> when set and otherwise this machine's own IPv4 address, which only reaches peers on the same network.
    /// Under Relay it is the join code of the host's allocation. The transport never touches Unity Services, so under Relay the game hands
    /// over two callbacks: <see cref="RelayAllocationHandler"/> creates an allocation for a peer taking the session over, and
    /// <see cref="RelayJoinHandler"/> turns a join code into join data. Addresses and join codes are filed under different tags, so a peer
    /// never tries to read one as the other.
    /// </remarks>
    /// <seealso cref="UnityTransportHostMigration"/>
    public sealed class UnityTransportSessionHost : ISessionHost
    {
        /// <summary>
        /// Creates a Relay allocation for this peer to host the session on, once it has been elected to take the session over under Relay.
        /// </summary>
        /// <returns>The allocation and its join code, or <see langword="null"/> when none could be created.</returns>
        /// <remarks>
        /// Called on the thread that polls the directory, the main thread in Unity, so it may call Multiplayer Services directly. A
        /// callback that throws is logged and counts as no allocation.
        /// </remarks>
        public delegate Task<UnityTransportRelayAllocation?> RelayAllocationHandler();
        /// <summary>
        /// Joins a Relay allocation by its join code, so this peer can follow the session to whoever hosts it now.
        /// </summary>
        /// <param name="joinCode">The join code the directory named.</param>
        /// <returns>The join data, or <see langword="null"/> when the join code leads to no allocation, which tells the directory the host is gone.</returns>
        /// <remarks>
        /// Called on the thread that polls the directory, the main thread in Unity. A callback that throws is logged and counts as this
        /// peer's own failure, such as a lost line to Unity Services, rather than the host's.
        /// </remarks>
        public delegate Task<RelayServerData?> RelayJoinHandler(string joinCode);

        /// <inheritdoc/>
        public string AdapterTag => _unityTransportSockets.Addressing is UnityTransportAddressing.Relay ? RelayAdapterTag : AddressAdapterTag;

        /// <inheritdoc/>
        /// <remarks>
        /// A server started some other way than <see cref="StartHostingAsync"/>, which is how a session opens on its own, is named the first
        /// time this is read while it is up, and forgotten once it is down. Under Relay that name is
        /// <see cref="UnityTransportSockets.RelayJoinCode"/>.
        /// </remarks>
        public string HostedCredential
        {
            get
            {
                if (!IsHosting)
                {
                    _hostedCredential = string.Empty;
                    _isUnnamedServerLogged = false;

                    return string.Empty;
                }

                if (_hostedCredential.Length > 0)
                    return _hostedCredential;

                // Read repeatedly while the server is up, so a server with nothing to name says why once per run.
                if (TryGetHostedCredential(out string hostedCredential, isFailureLogged: !_isUnnamedServerLogged))
                    _hostedCredential = hostedCredential;
                else
                    _isUnnamedServerLogged = true;

                return _hostedCredential;
            }
        }

        /// <inheritdoc/>
        public bool IsHosting => IsLocalStateConnected(NetworkRole.Server);

        /// <inheritdoc/>
        public bool IsJoined => IsLocalStateConnected(NetworkRole.Client);

        /// <summary>
        /// Renamed to <see cref="IsHosting"/>.
        /// </summary>
        [Obsolete("IsHostingLinkUp was renamed to IsHosting; use IsHosting instead.")]
        public bool IsHostingLinkUp => IsHosting;

        /// <summary>
        /// Renamed to <see cref="IsJoined"/>.
        /// </summary>
        [Obsolete("IsJoinedLinkUp was renamed to IsJoined; use IsJoined instead.")]
        public bool IsJoinedLinkUp => IsJoined;

        /// <summary>
        /// The address other peers reach this peer's server at when it hosts over UDP or WebSocket, such as a public address with a
        /// forwarded port. Empty uses the bind address when one is set, and otherwise this machine's own IPv4 address.
        /// </summary>
        /// <remarks>
        /// Read when hosting starts. The configured port is added when this names none. The address and port together may run to
        /// <see cref="NewfarmWireFormat.MaximumTextLength"/> characters, which any IPv4 address fits and a full IPv6 one may not. Ignored
        /// under Relay.
        /// </remarks>
        public string HostedAddress = string.Empty;

        /// <summary>
        /// Creates a Relay allocation for this peer when it takes the session over under Relay, or <see langword="null"/> for none, in
        /// which case this peer cannot be promoted under Relay.
        /// </summary>
        public RelayAllocationHandler RelayAllocator;

        /// <summary>
        /// Turns a join code into join data when this peer follows the session under Relay, or <see langword="null"/> for none, in which
        /// case this peer cannot rejoin under Relay.
        /// </summary>
        public RelayJoinHandler RelayJoiner;

        /// <summary>
        /// The tag a session addressed by IP address or host name and port is filed under with a directory.
        /// </summary>
        public const string AddressAdapterTag = "unity-transport-address";

        /// <summary>
        /// The tag a session addressed by Relay join code is filed under with a directory.
        /// </summary>
        public const string RelayAdapterTag = "unity-transport-relay";

        /// <summary>
        /// The transport this stands a session up on.
        /// </summary>
        private readonly UnityTransportSockets _unityTransportSockets;

        /// <summary>
        /// Where the session this peer is hosting can be reached, set when hosting starts or when first asked for.
        /// </summary>
        private string _hostedCredential = string.Empty;

        /// <summary>
        /// True once the running server has logged that it has nothing to name, so reading <see cref="HostedCredential"/> again stays quiet.
        /// </summary>
        private bool _isUnnamedServerLogged;

        /// <summary>
        /// Completed with whether the client was admitted, or <see langword="null"/> while no join is under way.
        /// </summary>
        private TaskCompletionSource<bool> _joinTaskCompletionSource;

        /// <summary>
        /// The client Connection the join under way is waiting on, so a change to an earlier link is never read as this one's.
        /// </summary>
        private Connection _joinConnection;

        /// <summary>
        /// The budget value that sets no limit on a join or a Relay callback.
        /// </summary>
        private const uint UnsetTimeoutMilliseconds = 0;

        /// <summary>
        /// Creates an adapter over a Unity Transport transport.
        /// </summary>
        /// <param name="unityTransportSockets">The transport carrying the session.</param>
        public UnityTransportSessionHost(UnityTransportSockets unityTransportSockets)
        {
            _unityTransportSockets = unityTransportSockets ?? throw new ArgumentNullException(nameof(unityTransportSockets));
        }

        /// <inheritdoc/>
        /// <remarks>Empty. Both sockets are driven by the engine's own loop.</remarks>
        public void Poll() { }

        /// <inheritdoc/>
        /// <remarks>
        /// Over UDP or WebSocket the server is named before it starts, so a peer that cannot say where it is never stands up a session
        /// nobody can reach. Under Relay the budget is spent waiting for <see cref="RelayAllocator"/>, and the allocation it returns becomes
        /// the transport's <see cref="UnityTransportSockets.RelayServerData"/> and <see cref="UnityTransportSockets.RelayJoinCode"/>.
        /// </remarks>
        public async Task<SessionHostResult> StartHostingAsync(uint timeoutMilliseconds)
        {
            string hostedCredential;

            if (_unityTransportSockets.Addressing is UnityTransportAddressing.Relay)
            {
                UnityTransportRelayAllocation? relayAllocation = await AllocateRelayAsync(timeoutMilliseconds);

                if (relayAllocation is not { } allocation)
                    return SessionHostResult.LocalFailure;

                _unityTransportSockets.RelayServerData = allocation.RelayServerData;
                _unityTransportSockets.RelayJoinCode = allocation.JoinCode;
                hostedCredential = allocation.JoinCode;
            }
            else if (!TryGetHostedCredential(out hostedCredential, isFailureLogged: true))
            {
                return SessionHostResult.LocalFailure;
            }

            if (await _unityTransportSockets.ConnectAsync(NetworkRole.Server) is not ConnectionStateChangeResult.Success)
                return SessionHostResult.LocalFailure;

            _hostedCredential = hostedCredential;

            return SessionHostResult.Success;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The join succeeds once the server admits this peer, not when the link opens, because Unity Transport opens the link before the
        /// server's validator or a full server closes it again. The client's connecting timeout is the shorter of the budget and its own, and
        /// the whole join, Relay callback included, gives up at the budget. A refusal from the server, or a Relay join code that leads
        /// nowhere, is reported as <see cref="SessionHostResult.CredentialRefused"/>; anything else is this peer's own failure.
        /// </remarks>
        public async Task<SessionHostResult> JoinAsync(string credential, uint timeoutMilliseconds)
        {
            if (string.IsNullOrEmpty(credential))
            {
                Logger<UnityTransportSessionHost>.LogError("A join was asked for with nowhere to join, which is this peer's own fault rather than the host's.");

                return SessionHostResult.LocalFailure;
            }

            long deadlineTimestamp = GetDeadlineTimestamp(timeoutMilliseconds);

            // Whatever this peer was in is left before another is tried, so a retry never builds on the attempt before it.
            await LeaveAsync();

            if (_unityTransportSockets.Addressing is UnityTransportAddressing.Relay)
            {
                SessionHostResult relayJoinResult = await JoinRelayAsync(credential, GetRemainingMilliseconds(deadlineTimestamp));

                if (relayJoinResult is not SessionHostResult.Success)
                    return relayJoinResult;
            }
            else
            {
                _unityTransportSockets.RemoteAddress = credential;
            }

            // Cleared here as well as at the client's start, so a start that does not run cannot leave an earlier refusal behind.
            _unityTransportSockets.IsLastConnectRejected = false;

            if (await TryConnectClientAsync(deadlineTimestamp))
                return SessionHostResult.Success;

            /* The server closing the link before admitting this peer is the one thing a directory should hear: the host is not there, or
             * will not have this peer. A host that never answered is left to the directory, which stops hearing its heartbeat anyway, so a
             * peer whose own line dropped never has a healthy host challenged. */
            return _unityTransportSockets.IsLastConnectRejected ? SessionHostResult.CredentialRefused : SessionHostResult.LocalFailure;
        }

        /// <inheritdoc/>
        public async Task StopHostingAsync()
        {
            _hostedCredential = string.Empty;

            // A transport that has been shut down holds no sockets, and so nothing to stop.
            if (_unityTransportSockets.TryGetLocalConnection(NetworkRole.Server, out Connection _))
                await _unityTransportSockets.DisconnectAsync(NetworkRole.Server);
        }

        /// <inheritdoc/>
        public async Task LeaveAsync()
        {
            if (_unityTransportSockets.TryGetLocalConnection(NetworkRole.Client, out Connection _))
                await _unityTransportSockets.DisconnectAsync(NetworkRole.Client);
        }

        /// <summary>
        /// Asks the game for a Relay allocation to host on, within the budget.
        /// </summary>
        /// <param name="timeoutMilliseconds">The budget, or <see cref="UnsetTimeoutMilliseconds"/> for none.</param>
        /// <returns>The allocation, or <see langword="null"/> after logging why there is none.</returns>
        private async Task<UnityTransportRelayAllocation?> AllocateRelayAsync(uint timeoutMilliseconds)
        {
            if (RelayAllocator is null)
            {
                Logger<UnityTransportSessionHost>.LogError($"This peer cannot host the session under Relay: set [{nameof(UnityTransportHostMigration)}.{nameof(UnityTransportHostMigration.RelayAllocator)}] so it can create an allocation.");

                return null;
            }

            UnityTransportRelayAllocation? relayAllocation;

            try
            {
                Task<UnityTransportRelayAllocation?> allocationTask = RelayAllocator();

                if (!await WaitAsync(allocationTask, timeoutMilliseconds))
                {
                    Logger<UnityTransportSessionHost>.LogError($"The Relay allocation did not arrive within [{timeoutMilliseconds}] ms, so this peer cannot host the session.");
                    _ = ObserveLateFaultAsync(allocationTask, "Relay allocation");

                    return null;
                }

                relayAllocation = await allocationTask;
            }
            catch (Exception exception)
            {
                Logger<UnityTransportSessionHost>.LogError($"The Relay allocation failed, so this peer cannot host the session: [{exception.Message}].");

                return null;
            }

            if (relayAllocation is { JoinCode: { Length: > 0 } joinCode } && joinCode.Length <= NewfarmWireFormat.MaximumTextLength)
                return relayAllocation;

            Logger<UnityTransportSessionHost>.LogError("The Relay allocation came back without a join code other peers could use, so this peer cannot host the session.");

            return null;
        }

        /// <summary>
        /// Asks the game for the join data of a Relay join code, within the budget, and sets it on the transport.
        /// </summary>
        /// <param name="joinCode">The join code the directory named.</param>
        /// <param name="timeoutMilliseconds">The budget, or <see cref="UnsetTimeoutMilliseconds"/> for none.</param>
        /// <returns><see cref="SessionHostResult.Success"/> once the transport holds the join data.</returns>
        private async Task<SessionHostResult> JoinRelayAsync(string joinCode, uint timeoutMilliseconds)
        {
            if (RelayJoiner is null)
            {
                Logger<UnityTransportSessionHost>.LogError($"This peer cannot rejoin the session under Relay: set [{nameof(UnityTransportHostMigration)}.{nameof(UnityTransportHostMigration.RelayJoiner)}] so it can join by join code.");

                return SessionHostResult.LocalFailure;
            }

            RelayServerData? relayServerData;

            try
            {
                Task<RelayServerData?> joinTask = RelayJoiner(joinCode);

                if (!await WaitAsync(joinTask, timeoutMilliseconds))
                {
                    Logger<UnityTransportSessionHost>.LogError($"The Relay join data for [{joinCode}] did not arrive within [{timeoutMilliseconds}] ms.");
                    _ = ObserveLateFaultAsync(joinTask, "Relay join");

                    return SessionHostResult.LocalFailure;
                }

                relayServerData = await joinTask;
            }
            catch (Exception exception)
            {
                Logger<UnityTransportSessionHost>.LogError($"Joining the Relay allocation [{joinCode}] failed: [{exception.Message}].");

                return SessionHostResult.LocalFailure;
            }

            if (relayServerData is null)
                return SessionHostResult.CredentialRefused;

            _unityTransportSockets.RelayServerData = relayServerData;

            return SessionHostResult.Success;
        }

        /// <summary>
        /// Starts the client toward the target already set and waits until the server admits it or its link comes back down.
        /// </summary>
        /// <param name="deadlineTimestamp">The <see cref="Stopwatch"/> timestamp the join gives up at, or <see cref="long.MaxValue"/> for none.</param>
        /// <returns><see langword="true"/> when the client was admitted.</returns>
        /// <remarks>
        /// The client reads its connecting timeout as it creates its driver, inside the connect, so the budget left is lent only for the
        /// call and the transport's own is back before anything else could read it. The wait is heard only once the connect has returned,
        /// and the state read then covers a link that was admitted or failed inside it; both run on the network loop thread, so no change
        /// falls between them. A join still waiting at the deadline leaves.
        /// </remarks>
        private async Task<bool> TryConnectClientAsync(long deadlineTimestamp)
        {
            // Configuration is a struct, so it is written through the transport's own field rather than a copy.
            ushort configuredConnectingTimeoutSeconds = _unityTransportSockets.Configuration.ConnectingTimeoutSeconds;

            if (deadlineTimestamp != long.MaxValue)
            {
                ushort effectiveConnectingTimeoutSeconds = configuredConnectingTimeoutSeconds > 0 ? configuredConnectingTimeoutSeconds : _unityTransportSockets.Configuration.ConnectedTimeoutSeconds;
                ushort budgetSeconds = (ushort)Math.Clamp((GetRemainingMilliseconds(deadlineTimestamp) + 999L) / 1000L, 1L, ushort.MaxValue);

                if (budgetSeconds < effectiveConnectingTimeoutSeconds || effectiveConnectingTimeoutSeconds == 0)
                    _unityTransportSockets.Configuration.ConnectingTimeoutSeconds = budgetSeconds;
            }

            ConnectionStateChangeResult connectionStateChangeResult;

            try
            {
                connectionStateChangeResult = await _unityTransportSockets.ConnectAsync(NetworkRole.Client);
            }
            finally
            {
                _unityTransportSockets.Configuration.ConnectingTimeoutSeconds = configuredConnectingTimeoutSeconds;
            }

            if (connectionStateChangeResult is not ConnectionStateChangeResult.Success || !_unityTransportSockets.TryGetLocalConnection(NetworkRole.Client, out Connection connection))
                return false;

            if (connection is { LocalState: LocalConnectionState.Connected, IsAuthenticated: true })
                return true;

            if (connection.LocalState is LocalConnectionState.Disconnected)
                return false;

            TransportManager transportManager = _unityTransportSockets.CoreManager.TransportManager;
            ClientManager clientManager = _unityTransportSockets.CoreManager.ClientManager;
            _joinTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _joinConnection = connection;
            transportManager.ConnectionLocalStateChanged += OnConnectionLocalStateChanged;
            clientManager.LocalClientAuthenticated += OnLocalClientAuthenticated;

            bool isAdmitted;

            try
            {
                Task<bool> joinTask = _joinTaskCompletionSource.Task;
                isAdmitted = await WaitAsync(joinTask, GetRemainingMilliseconds(deadlineTimestamp)) && await joinTask;
            }
            finally
            {
                transportManager.ConnectionLocalStateChanged -= OnConnectionLocalStateChanged;
                clientManager.LocalClientAuthenticated -= OnLocalClientAuthenticated;
                _joinTaskCompletionSource = null;
                _joinConnection = null;
            }

            if (isAdmitted)
                return true;

            if (connection.LocalState is not LocalConnectionState.Disconnected)
            {
                Logger<UnityTransportSessionHost>.LogWarning("The server did not admit this peer within the join's budget, so it left again.");

                await LeaveAsync();
            }

            return false;
        }

        /// <summary>
        /// Names where another peer reaches this one's server once it is listening.
        /// </summary>
        /// <param name="hostedCredential">The Relay join code, or the address and port the server listens on.</param>
        /// <param name="isFailureLogged">True to log why there is nothing to name.</param>
        /// <returns><see langword="true"/> when there is something another peer could be pointed at.</returns>
        private bool TryGetHostedCredential(out string hostedCredential, bool isFailureLogged)
        {
            if (_unityTransportSockets.Addressing is UnityTransportAddressing.Relay)
            {
                hostedCredential = _unityTransportSockets.RelayJoinCode ?? string.Empty;

                if (hostedCredential.Length is > 0 and <= NewfarmWireFormat.MaximumTextLength)
                    return true;

                if (isFailureLogged)
                    Logger<UnityTransportSessionHost>.LogError($"This Relay server has no join code to give other peers. Set [{nameof(UnityTransportSockets)}.{nameof(UnityTransportSockets.RelayJoinCode)}] with [{nameof(UnityTransportSockets.RelayServerData)}] before it starts.");

                hostedCredential = string.Empty;

                return false;
            }

            string address = HostedAddress;

            if (string.IsNullOrWhiteSpace(address))
                address = _unityTransportSockets.Configuration.BindAddress;

            if (string.IsNullOrWhiteSpace(address) || IsAnyAddress(address))
                address = GetOwnIPv4Address();

            if (string.IsNullOrEmpty(address))
            {
                if (isFailureLogged)
                    Logger<UnityTransportSessionHost>.LogError($"This machine has no IPv4 address to give other peers. Set [{nameof(HostedAddress)}] to the address they reach this peer at.");

                hostedCredential = string.Empty;

                return false;
            }

            address = address.Trim();

            // An address that already carries a port is kept as it is; the client adds the configured one only when it names none.
            hostedCredential = UnityTransportDriverIO.TryParseEndpoint(address, defaultPort: 0, out NetworkEndpoint _, out string _, out ushort port, isPortForced: false) && port != 0
                ? address
                : FormatAddressWithPort(address, _unityTransportSockets.Configuration.ServerPort);

            // The directory carries a credential of limited length, and a full IPv6 address with its port can run past it.
            if (hostedCredential.Length <= NewfarmWireFormat.MaximumTextLength)
                return true;

            if (isFailureLogged)
                Logger<UnityTransportSessionHost>.LogError($"[{hostedCredential}] runs to [{hostedCredential.Length}] characters and a session directory carries at most [{NewfarmWireFormat.MaximumTextLength}]. Set [{nameof(HostedAddress)}] to a shorter address, such as an IPv4 one.");

            hostedCredential = string.Empty;

            return false;
        }

        /// <summary>
        /// Returns whether one side of the transport is connected.
        /// </summary>
        /// <param name="networkRole">Which side to ask about.</param>
        /// <returns><see langword="true"/> when that side is connected.</returns>
        private bool IsLocalStateConnected(NetworkRole networkRole) => _unityTransportSockets.TryGetLocalConnection(networkRole, out Connection connection) && connection.LocalState is LocalConnectionState.Connected;

        /// <summary>
        /// Ends the wait for a join once this transport's client link has come back down.
        /// </summary>
        /// <param name="connectionStateChange">The state change that was raised.</param>
        private void OnConnectionLocalStateChanged(ConnectionStateChange connectionStateChange)
        {
            if (connectionStateChange.IsRemoteStateChange || connectionStateChange.NetworkRole is not NetworkRole.Client || !ReferenceEquals(connectionStateChange.Connection, _joinConnection))
                return;

            if (connectionStateChange.Connection.LocalState is LocalConnectionState.Disconnected)
                _joinTaskCompletionSource?.TrySetResult(false);
        }

        /// <summary>
        /// Ends the wait for a join once the server has admitted this peer.
        /// </summary>
        /// <param name="localClientConnection">This peer's own client Connection.</param>
        private void OnLocalClientAuthenticated(Connection localClientConnection)
        {
            if (ReferenceEquals(localClientConnection, _joinConnection))
                _joinTaskCompletionSource?.TrySetResult(true);
        }

        /// <summary>
        /// Waits for a task, or for a budget to run out, whichever comes first.
        /// </summary>
        /// <param name="task">The task to wait for.</param>
        /// <param name="timeoutMilliseconds">The budget, in milliseconds, or <see cref="UnsetTimeoutMilliseconds"/> for none.</param>
        /// <returns><see langword="true"/> when the task completed within the budget.</returns>
        private static async Task<bool> WaitAsync(Task task, uint timeoutMilliseconds)
        {
            if (task is null)
                return false;

            if (timeoutMilliseconds is UnsetTimeoutMilliseconds || task.IsCompleted)
            {
                await Task.WhenAny(task);

                return true;
            }

            using (CancellationTokenSource cancellationTokenSource = new())
            {
                Task delayTask = Task.Delay((int)Math.Min(timeoutMilliseconds, int.MaxValue), cancellationTokenSource.Token);
                Task completedTask = await Task.WhenAny(task, delayTask);

                cancellationTokenSource.Cancel();

                return completedTask == task;
            }
        }

        /// <summary>
        /// Waits for a game callback's task that outlived its budget, so a late failure is logged rather than left unobserved.
        /// </summary>
        /// <param name="task">The task that outlived its budget.</param>
        /// <param name="operationName">What the task was doing, as the log names it.</param>
        /// <returns>The wait.</returns>
        /// <remarks>Its result is discarded: the handover has moved on, and a late Relay allocation simply expires unused.</remarks>
        private static async Task ObserveLateFaultAsync(Task task, string operationName)
        {
            try
            {
                await task;
            }
            catch (Exception exception)
            {
                Logger<UnityTransportSessionHost>.LogWarning($"The [{operationName}] that ran past its budget later failed: [{exception.Message}].");
            }
        }

        /// <summary>
        /// Returns the <see cref="Stopwatch"/> timestamp a budget runs out at.
        /// </summary>
        /// <param name="timeoutMilliseconds">The budget, in milliseconds, or <see cref="UnsetTimeoutMilliseconds"/> for none.</param>
        /// <returns>The timestamp, or <see cref="long.MaxValue"/> when there is no budget.</returns>
        private static long GetDeadlineTimestamp(uint timeoutMilliseconds) => timeoutMilliseconds is UnsetTimeoutMilliseconds ? long.MaxValue : Stopwatch.GetTimestamp() + timeoutMilliseconds * Stopwatch.Frequency / 1000;

        /// <summary>
        /// Returns what is left of a budget.
        /// </summary>
        /// <param name="deadlineTimestamp">The <see cref="Stopwatch"/> timestamp the budget runs out at, or <see cref="long.MaxValue"/> for none.</param>
        /// <returns>The milliseconds left, at least one while there is a budget, or <see cref="UnsetTimeoutMilliseconds"/> when there is none.</returns>
        private static uint GetRemainingMilliseconds(long deadlineTimestamp)
        {
            if (deadlineTimestamp == long.MaxValue)
                return UnsetTimeoutMilliseconds;

            long remainingMilliseconds = (deadlineTimestamp - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;

            return (uint)Math.Clamp(remainingMilliseconds, 1, uint.MaxValue);
        }

        /// <summary>
        /// Returns whether an address names every interface rather than one a peer could dial.
        /// </summary>
        /// <param name="address">The address.</param>
        /// <returns><see langword="true"/> for the IPv4 or IPv6 any address.</returns>
        private static bool IsAnyAddress(string address) => IPAddress.TryParse(address.Trim(), out IPAddress ipAddress) && (ipAddress.Equals(IPAddress.Any) || ipAddress.Equals(IPAddress.IPv6Any));

        /// <summary>
        /// Writes an address with a port, an IPv6 one in brackets so its own colons are not read as the port's.
        /// </summary>
        /// <param name="address">The address, with no port.</param>
        /// <param name="port">The port.</param>
        /// <returns>The address and port, such as <c>203.0.113.7:7777</c> or <c>[2001:db8::7]:7777</c>.</returns>
        private static string FormatAddressWithPort(string address, ushort port) => IPAddress.TryParse(address, out IPAddress ipAddress) && ipAddress.AddressFamily is AddressFamily.InterNetworkV6 ? $"[{address}]:{port}" : $"{address}:{port}";

        /// <summary>
        /// Returns this machine's first IPv4 address that is not loopback, or an empty string when it has none.
        /// </summary>
        /// <returns>The address.</returns>
        /// <remarks>Reaches peers on the same network only. A peer behind a router hosting players outside it sets <see cref="HostedAddress"/>.</remarks>
        private static string GetOwnIPv4Address()
        {
            try
            {
                foreach (IPAddress ipAddress in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (ipAddress.AddressFamily is AddressFamily.InterNetwork && !IPAddress.IsLoopback(ipAddress))
                        return ipAddress.ToString();
                }
            }
            catch (Exception exception)
            {
                Logger<UnityTransportSessionHost>.LogWarning($"Could not read this machine's addresses: [{exception.Message}].");
            }

            return string.Empty;
        }
    }
}
#endif
