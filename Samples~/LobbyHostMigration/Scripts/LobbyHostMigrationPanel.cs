#if NUCLEUS_UNITY_TRANSPORT && NUCLEUS_SAMPLES_MULTIPLAYER_SERVICES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Nucleus.Connections;
using Nucleus.Integrations.Unity;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Integrations.Unity.Systems;
using Nucleus.Managers.Client;
using Nucleus.Managers.Core;
using Nucleus.Managers.Messages;
using Nucleus.Managers.Server;
using Nucleus.Managers.Systems;
using Nucleus.Managers.Transports;
using Nucleus.Systems;
using Nucleus.Transports;
using Unity.Networking.Transport.Relay;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
using UnityEngine;

namespace Nucleus.Integrations.UnityTransport.Samples.LobbyHostMigration
{
    /// <summary>
    /// The lobby host migration panel: create a Unity Lobby and host its session through Relay, or join one by its lobby code, and
    /// carry the session on when its host leaves, with no Newfarm directory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The lobby is the rendezvous. Whoever hosts writes its Relay join code and the session's reign, a count of hosts so far, into
    /// its own lobby player data. Every peer keeps the world it was shown when the link drops, so when the host goes the survivors
    /// elect the first remaining lobby player. That player adopts the world, allocates Relay, hosts, and publishes its join code
    /// under the next reign; the others wait for it and follow. A player that does not take over in time is passed over for the next.
    /// </para>
    /// <para>
    /// Each client tells whoever hosts which capsule it controlled, by that capsule's retention token, so a survivor gets its own
    /// capsule back where it stood rather than a new one. The transport never touches Unity Services; this game code does.
    /// </para>
    /// </remarks>
    [DisallowMultipleComponent]
    [HelpURL("https://github.com/maxkratt/nucleus-unitytransport/blob/master/Samples~/LobbyHostMigration/README.md")]
    public partial class LobbyHostMigrationPanel : MonoBehaviour
    {
        /// <summary>
        /// The transport manager the panel starts and stops.
        /// </summary>
        [SerializeField]
        [Tooltip("The scene's Unity Transport Manager.")]
        private UnityTransportManager _unityTransportManager;
        /// <summary>
        /// The transport, which a host or join hands the Relay data and points at Relay.
        /// </summary>
        [SerializeField]
        [Tooltip("The scene's Nucleus Unity Transport.")]
        private NucleusUnityTransport _nucleusUnityTransport;
        /// <summary>
        /// The spawner that gives each player a capsule, set to spawn on request so a returning player can be given its old one.
        /// </summary>
        [SerializeField]
        [Tooltip("The scene's Network Player Spawner, with Spawn Mode set to On Request.")]
        private NetworkPlayerSpawner _networkPlayerSpawner;
        /// <summary>
        /// The skin the panel draws with.
        /// </summary>
        /// <remarks>Left empty, the panel draws with Unity's default look.</remarks>
        [SerializeField]
        [Tooltip("The skin the panel draws with. Leave empty for Unity's default look.")]
        private GUISkin _guiSkin;
        /// <summary>
        /// The most players a lobby holds, its host included.
        /// </summary>
        /// <remarks>A Relay allocation counts only the players who join the host, so each allocation asks for one fewer.</remarks>
        [SerializeField]
        [Tooltip("The most players a lobby holds, the host included.")]
        [Min(2)]
        private int _maximumPlayers = 4;
        /// <summary>
        /// The seconds survivors wait for an elected player to publish its join code before passing it over for the next.
        /// </summary>
        [SerializeField]
        [Tooltip("Seconds survivors wait for the elected player to take over before passing it over for the next.")]
        [Min(1f)]
        private float _promotionTimeoutSeconds = 15f;

        /// <summary>
        /// The labels of the protocol toolbar, in the order of <see cref="ConnectionTypes"/>.
        /// </summary>
        private readonly string[] _protocolLabels = new[] { "UDP (DTLS)", "WebSocket (WSS)" };
        /// <summary>
        /// The latest handover events, newest first, shown under the panel's buttons.
        /// </summary>
        private readonly List<string> _eventLines = new();
        /// <summary>
        /// The lobby code as typed into the panel.
        /// </summary>
        private string _lobbyCodeText = string.Empty;
        /// <summary>
        /// The line under the title saying what the session is doing.
        /// </summary>
        private string _statusText = string.Empty;
        /// <summary>
        /// The lobby player id of the peer this one is connected to or is, or <see langword="null"/> outside a session.
        /// </summary>
        private string _hostPlayerId;
        /// <summary>
        /// The linked transport manager, watched for this peer's connections connecting or stopping.
        /// </summary>
        private TransportManager _transportManager;
        /// <summary>
        /// The linked client manager, which decides what this peer keeps when its link drops.
        /// </summary>
        private ClientManager _clientManager;
        /// <summary>
        /// The linked server manager, which adopts the kept world when this peer takes over.
        /// </summary>
        private ServerManager _serverManager;
        /// <summary>
        /// The linked system manager, which hands a returning player its retained capsule.
        /// </summary>
        private SystemManager _systemManager;
        /// <summary>
        /// The linked message manager, which carries <see cref="LobbyPlayerReturn"/>.
        /// </summary>
        private MessageManager _messageManager;
        /// <summary>
        /// This peer's copy of the lobby, kept current by lobby events, or <see langword="null"/> outside a lobby.
        /// </summary>
        private Lobby _lobby;
        /// <summary>
        /// The lobby events subscription, or <see langword="null"/> when there is none.
        /// </summary>
        private ILobbyEvents _lobbyEvents;
        /// <summary>
        /// Completed by the next lobby change while a handover waits for one, or <see langword="null"/> when nothing waits.
        /// </summary>
        private TaskCompletionSource<bool> _lobbyChangedSource;
        /// <summary>
        /// Completed with whether this peer's client connected, while a join waits for it, or <see langword="null"/> when nothing waits.
        /// </summary>
        private TaskCompletionSource<bool> _clientOutcomeSource;
        /// <summary>
        /// The retention token the host reserved for this peer's capsule, presented to whoever hosts next.
        /// </summary>
        private ControllerRetentionToken _retentionToken;
        /// <summary>
        /// Counts the sessions this peer has started or left, so a flow still awaiting a service call after a Leave knows it is stale.
        /// </summary>
        private int _sessionNumber;
        /// <summary>
        /// The number of hosts the session has had, this peer's own host included, or zero outside a session.
        /// </summary>
        private int _reign;
        /// <summary>
        /// The index of the chosen protocol in <see cref="_protocolLabels"/>, which is also its place in <see cref="ConnectionTypes"/>.
        /// </summary>
        private int _protocolIndex;
        /// <summary>
        /// Whether this peer is signed in to Unity Authentication, which the Lobby and Relay calls need.
        /// </summary>
        private bool _isSignedIn;
        /// <summary>
        /// Whether sign-in has failed, which adds the line about linking the project and offers another try.
        /// </summary>
        private bool _isSignInFailed;
        /// <summary>
        /// Whether a service call is in flight, which keeps a second click from starting another.
        /// </summary>
        private bool _isBusy;
        /// <summary>
        /// Whether this peer is in a session, which swaps the start buttons for Leave.
        /// </summary>
        private bool _isStarted;
        /// <summary>
        /// Whether this peer hosts, as opposed to being connected to the host.
        /// </summary>
        private bool _isServer;
        /// <summary>
        /// Whether this peer is finding or becoming the next host after losing the last one.
        /// </summary>
        private bool _isMigrating;
        /// <summary>
        /// Whether a handover failed, which leaves this peer holding a world it cannot serve or rejoin.
        /// </summary>
        private bool _isSessionLost;
        /// <summary>
        /// Whether this peer's client began connecting since the last join started, which tells a join the transport refused.
        /// </summary>
        private bool _hasStartedConnecting;

        /// <summary>
        /// The Relay connection types, in the order of the protocol toolbar: DTLS over UDP, and secure WebSocket.
        /// </summary>
        private static readonly string[] ConnectionTypes = new[] { "dtls", "wss" };

        /// <summary>
        /// This peer's lobby player id, which is its Unity Authentication player id.
        /// </summary>
        private static string LocalPlayerId => AuthenticationService.Instance.PlayerId;

        /// <summary>
        /// The status shown while the panel is on its start buttons.
        /// </summary>
        private const string StartStatusText = "Signed in. Create a lobby, or type a lobby code.";
        /// <summary>
        /// The lobby player data key holding a host's Relay join code.
        /// </summary>
        private const string JoinCodeKey = "joinCode";
        /// <summary>
        /// The lobby player data key holding the reign a host's join code belongs to.
        /// </summary>
        private const string ReignKey = "reign";
        /// <summary>
        /// The lobby data key holding the Relay connection type every peer in the lobby uses.
        /// </summary>
        private const string ProtocolKey = "protocol";
        /// <summary>
        /// The reign of the host that created the lobby.
        /// </summary>
        private const int FirstReign = 1;
        /// <summary>
        /// The seconds between heartbeats the lobby's host sends, inside Lobby's 30 second limit.
        /// </summary>
        private const float HeartbeatSeconds = 15f;
        /// <summary>
        /// The longest a join waits for its client to connect or fail, beyond the transport's own connecting timeout.
        /// </summary>
        private const float ClientOutcomeSeconds = 20f;
        /// <summary>
        /// The most handover events the panel shows.
        /// </summary>
        private const int MaximumEventLines = 6;
        /// <summary>
        /// The characters of a lobby player id the panel shows.
        /// </summary>
        private const int ShortIdLength = 6;

        /// <summary>
        /// Checks that every reference is set, prepares this peer to keep the world across a handover, and watches its connections.
        /// </summary>
        private void Awake()
        {
            CoreManager coreManager = NucleusUnity.CoreManager;

            if (_unityTransportManager == null || _nucleusUnityTransport == null || _networkPlayerSpawner == null || coreManager is null)
            {
                Debug.LogError($"[{nameof(LobbyHostMigrationPanel)}] needs its [{nameof(UnityTransportManager)}], [{nameof(NucleusUnityTransport)}] and [{nameof(NetworkPlayerSpawner)}] set, and a linked CoreManager.");
                enabled = false;

                return;
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            // A browser has WebSocket only.
            _protocolIndex = 1;
#endif

            _transportManager = coreManager.TransportManager;
            _clientManager = coreManager.ClientManager;
            _serverManager = coreManager.ServerManager;
            _systemManager = coreManager.SystemManager;
            _messageManager = coreManager.MessageManager;

            // Set on every peer, since any of them may host next: the world stays standing when the link drops, and every capsule
            // carries its retention token to every peer, so whoever takes over can hand each one back.
            _clientManager.DisconnectResetMode = DisconnectResetMode.RetainReceivedWorld;
            _systemManager.HostMigrationEnabled = true;

            _transportManager.ConnectionLocalStateChanged += OnConnectionLocalStateChanged;
            _clientManager.LocalClientAuthenticated += OnLocalClientAuthenticated;
            _systemManager.LocalControllerRetentionTokenReceived += OnLocalControllerRetentionTokenReceived;
            _messageManager.RegisterMessageHandler<LobbyPlayerReturn>(OnPlayerReturned);
            _networkPlayerSpawner.PlayerObjectSpawned += OnPlayerObjectSpawned;
        }

        /// <summary>
        /// Signs in once, which the panel's buttons wait for.
        /// </summary>
        private async void Start() => await SignInAsync();

        /// <summary>
        /// Drops the subscriptions and leaves the lobby.
        /// </summary>
        private void OnDestroy()
        {
            if (_transportManager is null)
                return;

            _transportManager.ConnectionLocalStateChanged -= OnConnectionLocalStateChanged;
            _clientManager.LocalClientAuthenticated -= OnLocalClientAuthenticated;
            _systemManager.LocalControllerRetentionTokenReceived -= OnLocalControllerRetentionTokenReceived;
            _messageManager.UnregisterMessageHandler<LobbyPlayerReturn>(OnPlayerReturned);

            if (_networkPlayerSpawner != null)
                _networkPlayerSpawner.PlayerObjectSpawned -= OnPlayerObjectSpawned;

            LeaveLobby();
        }

        /// <summary>
        /// Draws the panel.
        /// </summary>
        private void OnGUI()
        {
            SampleGUI.StartPanel(_guiSkin, 364f, "Lobby Host Migration");
            GUILayout.Label(_statusText);

            if (_isSignInFailed)
            {
                GUILayout.Label("Link the project to a Unity Cloud project in Edit > Project Settings > Services.");

                GUI.enabled = !_isBusy;

                if (GUILayout.Button("Try again"))
                    SignIn();

                GUI.enabled = true;
                SampleGUI.StopPanel();

                return;
            }

            if (_isStarted)
            {
                DrawSession();
                SampleGUI.StopPanel();

                return;
            }

            GUI.enabled = _isSignedIn && !_isBusy;

#if UNITY_WEBGL && !UNITY_EDITOR
            GUILayout.Label("Browser build: Relay over secure WebSocket.");
#else
            GUILayout.Label("Protocol");
            _protocolIndex = GUILayout.Toolbar(_protocolIndex, _protocolLabels);
#endif

            if (SampleGUI.PrimaryButton("Create lobby"))
                CreateLobby();

            GUILayout.Label("Lobby code");
            _lobbyCodeText = GUILayout.TextField(_lobbyCodeText);

            if (GUILayout.Button("Join lobby"))
                JoinLobby();

            GUI.enabled = true;
            SampleGUI.StopPanel();
        }

        /// <summary>
        /// Draws the lobby code, Leave and the latest handover events while this peer is in a session.
        /// </summary>
        private void DrawSession()
        {
            if (_lobby is not null)
            {
                GUILayout.Label("Lobby code");

                // Not assigned back, so the code can be selected and copied but not changed.
                GUILayout.TextField(_lobby.LobbyCode);

                if (SampleGUI.PrimaryButton("Copy lobby code"))
                    GUIUtility.systemCopyBuffer = _lobby.LobbyCode;
            }

            // A lost session holds a world nothing here can clear, so it offers no way back to the start buttons.
            if (!_isSessionLost)
            {
                GUI.enabled = !_isMigrating;

                if (GUILayout.Button("Leave"))
                    Leave();

                GUI.enabled = true;
            }

            if (_eventLines.Count == 0)
                return;

            SampleGUI.Section("Handovers");

            foreach (string eventLine in _eventLines)
                GUILayout.Label(eventLine);
        }

        /// <summary>
        /// Starts a sign-in from a button.
        /// </summary>
        private async void SignIn() => await SignInAsync();

        /// <summary>
        /// Initializes Unity Services under a profile of this process's own and signs in anonymously, unless this peer already is.
        /// </summary>
        /// <remarks>
        /// A fresh profile per process signs every editor and player on one machine in as a different lobby player, which testing a
        /// handover needs. It also makes a new anonymous player each launch; a game would keep one profile per player.
        /// </remarks>
        private async Task SignInAsync()
        {
            _isBusy = true;
            _isSignInFailed = false;
            _statusText = "Signing in.";

            try
            {
                if (UnityServices.State is not ServicesInitializationState.Initialized)
                    await UnityServices.InitializeAsync(new InitializationOptions().SetProfile($"Peer{Guid.NewGuid():N}".Substring(0, 16)));

                if (!AuthenticationService.Instance.IsSignedIn)
                    await AuthenticationService.Instance.SignInAnonymouslyAsync();
            }
            catch (ServicesInitializationException servicesInitializationException)
            {
                FailSignIn(servicesInitializationException.Message);

                return;
            }
            catch (RequestFailedException requestFailedException)
            {
                FailSignIn(requestFailedException.Message);

                return;
            }

            // The panel can be destroyed while signing in, such as when play mode stops.
            if (this == null)
                return;

            _isBusy = false;
            _isSignedIn = true;
            _statusText = StartStatusText;
        }

        /// <summary>
        /// Shows why sign-in failed and offers another try.
        /// </summary>
        /// <param name="message">The reason the service gave.</param>
        private void FailSignIn(string message)
        {
            _isBusy = false;
            _isSignInFailed = true;
            _statusText = message;
        }

        /// <summary>
        /// Allocates on Relay, creates a private lobby whose only player is this peer carrying the join code, and hosts.
        /// </summary>
        private async void CreateLobby()
        {
            if (_isBusy)
                return;

            _isBusy = true;
            _statusText = "Creating a Relay allocation.";

            int sessionNumber = ++_sessionNumber;
            string connectionType = ConnectionTypes[_protocolIndex];
            (RelayServerData RelayServerData, string JoinCode)? hostedAllocation = await AllocateRelayAsync(connectionType);

            // The panel can be destroyed while Relay answers, such as when play mode stops.
            if (!IsSession(sessionNumber))
                return;

            if (hostedAllocation is null)
            {
                _isBusy = false;

                return;
            }

            _statusText = "Creating the lobby.";

            CreateLobbyOptions createLobbyOptions = new()
            {
                IsPrivate = true,
                Player = new(data: CreateHostPlayerData(hostedAllocation.Value.JoinCode, FirstReign)),
                Data = new() { [ProtocolKey] = new(DataObject.VisibilityOptions.Member, connectionType) }
            };

            Lobby lobby;

            try
            {
                lobby = await LobbyService.Instance.CreateLobbyAsync("Nucleus host migration", _maximumPlayers, createLobbyOptions);
            }
            catch (RequestFailedException requestFailedException)
            {
                _isBusy = false;
                _statusText = requestFailedException.Message;

                return;
            }

            if (!IsSession(sessionNumber))
                return;

            _lobby = lobby;
            await SubscribeToLobbyAsync();

            if (!IsSession(sessionNumber))
                return;

            _reign = FirstReign;
            _hostPlayerId = LocalPlayerId;
            _isBusy = false;
            _isStarted = true;
            _statusText = "Hosting. Share the lobby code.";
            AddEvent("Created the lobby and hosted it.");

            // A refused start raises no state change, so it is caught here.
            if (!await StartHostingAsync(hostedAllocation.Value.RelayServerData) && IsSession(sessionNumber))
                Leave("Could not start the server.");
        }

        /// <summary>
        /// Joins the lobby whose code was typed, finds who hosts it from the lobby's player data, and joins that host through Relay.
        /// </summary>
        private async void JoinLobby()
        {
            if (_isBusy)
                return;

            string lobbyCode = _lobbyCodeText.Trim().ToUpperInvariant();

            if (lobbyCode.Length == 0)
            {
                _statusText = "Type a lobby code first.";
                Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] has no lobby code to join; type the code the host shows.");

                return;
            }

            _isBusy = true;
            _statusText = "Joining the lobby.";

            int sessionNumber = ++_sessionNumber;

            try
            {
                _lobby = await LobbyService.Instance.JoinLobbyByCodeAsync(lobbyCode);
            }
            catch (RequestFailedException requestFailedException)
            {
                _isBusy = false;
                _statusText = requestFailedException.Message;

                return;
            }

            if (!IsSession(sessionNumber))
                return;

            string connectionType = GetLobbyConnectionType();

#if UNITY_WEBGL && !UNITY_EDITOR
            if (connectionType != ConnectionTypes[1])
            {
                _isBusy = false;
                _statusText = "This lobby uses UDP, which a browser cannot reach. Join a WebSocket lobby.";
                LeaveLobby();

                return;
            }
#endif

            if (!TryFindAnnouncement(FirstReign, passedOverPlayerIds: null, out string hostPlayerId, out string joinCode, out int reign))
            {
                _isBusy = false;
                _statusText = "The lobby has no host yet. Try again in a moment.";
                LeaveLobby();

                return;
            }

            await SubscribeToLobbyAsync();

            if (!IsSession(sessionNumber))
                return;

            // Known before the link comes up, so a link that drops at once still knows which host it lost.
            _reign = reign;
            _hostPlayerId = hostPlayerId;
            _isBusy = false;
            _isStarted = true;
            _statusText = "Joining the host's Relay allocation.";

            RelayServerData? relayServerData = await JoinRelayAsync(joinCode, connectionType);

            if (!IsSession(sessionNumber))
                return;

            if (relayServerData is null)
            {
                Leave(_statusText);

                return;
            }

            _statusText = "Connecting.";

            if (!await StartClientAndWaitAsync(relayServerData.Value))
            {
                if (IsSession(sessionNumber))
                    Leave("Could not connect to the host.");

                return;
            }

            if (!IsSession(sessionNumber))
                return;

            _statusText = $"Connected to the host, {FormatPlayer(hostPlayerId)}.";
            AddEvent($"Joined the session hosted by {FormatPlayer(hostPlayerId)}.");
        }

        /// <summary>
        /// Stops every role this peer runs, clears the world it held, leaves the lobby, and returns to the start buttons, still signed in.
        /// </summary>
        /// <param name="statusText">The line shown once the panel is back on its start buttons.</param>
        private void Leave(string statusText = StartStatusText)
        {
            // Every flow still awaiting a service call or a connection sees it is stale and stops.
            _sessionNumber++;
            _clientOutcomeSource?.TrySetResult(false);
            _clientOutcomeSource = null;
            _lobbyChangedSource?.TrySetResult(false);
            _lobbyChangedSource = null;
            _isStarted = false;
            _isBusy = false;
            _isSessionLost = false;
            _isServer = false;
            _isMigrating = false;
            _reign = 0;
            _hostPlayerId = null;
            _retentionToken = default;
            _statusText = statusText;
            _eventLines.Clear();

            // Leaving on purpose takes the world down with the link; the next start keeps it again.
            _clientManager.DisconnectResetMode = DisconnectResetMode.ClearReceivedWorld;
            _unityTransportManager.ShutdownAll();
            LeaveLobby();
        }

        /// <summary>
        /// Stops the heartbeat, drops the lobby events subscription and removes this peer from the lobby, which hands the lobby to
        /// another player when this one owned it.
        /// </summary>
        private async void LeaveLobby()
        {
            CancelInvoke(nameof(SendHeartbeat));

            Lobby lobby = _lobby;
            ILobbyEvents lobbyEvents = _lobbyEvents;

            _lobby = null;
            _lobbyEvents = null;

            if (lobby is null)
                return;

            // Each step is tried on its own, so a failed unsubscribe still removes this peer, which would otherwise be elected later.
            try
            {
                if (lobbyEvents is not null)
                    await lobbyEvents.UnsubscribeAsync();
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] could not unsubscribe from lobby [{lobby.LobbyCode}] events: [{exception.Message}].");
            }

            try
            {
                await LobbyService.Instance.RemovePlayerAsync(lobby.Id, LocalPlayerId);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] could not leave lobby [{lobby.LobbyCode}]: [{exception.Message}].");
            }
        }

        /// <summary>
        /// Subscribes to the lobby's events, which keep <see cref="_lobby"/> current, and starts the heartbeat.
        /// </summary>
        /// <remarks>Without events this peer still works, but sees another player's join code only when a handover rereads the lobby.</remarks>
        private async Task SubscribeToLobbyAsync()
        {
            LobbyEventCallbacks lobbyEventCallbacks = new();
            lobbyEventCallbacks.LobbyChanged += OnLobbyChanged;
            lobbyEventCallbacks.KickedFromLobby += OnKickedFromLobby;

            try
            {
                _lobbyEvents = await LobbyService.Instance.SubscribeToLobbyEventsAsync(_lobby.Id, lobbyEventCallbacks);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] could not subscribe to lobby events, so a handover waits out its timeout before rereading the lobby: [{exception.Message}].");
            }

            if (this == null || _lobby is null)
                return;

            InvokeRepeating(nameof(SendHeartbeat), HeartbeatSeconds, HeartbeatSeconds);
        }

        /// <summary>
        /// Applies a lobby change to this peer's copy, and wakes a handover waiting for one.
        /// </summary>
        /// <param name="lobbyChanges">The changes the lobby service sent.</param>
        private void OnLobbyChanged(ILobbyChanges lobbyChanges)
        {
            if (_lobby is null)
                return;

            if (lobbyChanges.LobbyDeleted)
            {
                AddEvent("The lobby was deleted, so the session can no longer move.");
                LeaveLobby();

                return;
            }

            lobbyChanges.ApplyToLobby(_lobby);
            _lobbyChangedSource?.TrySetResult(true);
        }

        /// <summary>
        /// Notes that the lobby service removed this peer, which keeps the session running but ends any later handover.
        /// </summary>
        private void OnKickedFromLobby()
        {
            AddEvent("Removed from the lobby, so the session can no longer move.");
            CancelInvoke(nameof(SendHeartbeat));
            _lobby = null;
            _lobbyEvents = null;
        }

        /// <summary>
        /// Keeps the lobby alive while this peer owns it.
        /// </summary>
        /// <remarks>Lobby moves ownership to another player when its owner leaves, and the new owner's heartbeat takes over.</remarks>
        private async void SendHeartbeat()
        {
            if (_lobby is null || _lobby.HostId != LocalPlayerId)
                return;

            try
            {
                await LobbyService.Instance.SendHeartbeatPingAsync(_lobby.Id);
            }
            catch (RequestFailedException requestFailedException)
            {
                Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] could not send the lobby heartbeat: [{requestFailedException.Message}].");
            }
        }

        /// <summary>
        /// Creates a Relay allocation for this peer to host on, and its join code.
        /// </summary>
        /// <param name="connectionType">The Relay connection type the allocation's data is for.</param>
        /// <returns>The host's Relay data and join code, or <see langword="null"/> when Relay refused, with the reason in the status line.</returns>
        private async Task<(RelayServerData RelayServerData, string JoinCode)?> AllocateRelayAsync(string connectionType)
        {
            try
            {
                // An allocation counts the players who join the host, so the host takes no place in it.
                Allocation allocation = await RelayService.Instance.CreateAllocationAsync(_maximumPlayers - 1);
                string joinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);

                return (allocation.ToRelayServerData(connectionType), joinCode);
            }
            catch (RequestFailedException requestFailedException)
            {
                _statusText = requestFailedException.Message;
            }
            catch (ArgumentException argumentException)
            {
                // The allocation has no endpoint for the chosen protocol.
                _statusText = argumentException.Message;
            }

            Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] could not allocate on Relay: [{_statusText}].");

            return null;
        }

        /// <summary>
        /// Trades a host's join code for this peer's Relay join data.
        /// </summary>
        /// <param name="joinCode">The host's Relay join code.</param>
        /// <param name="connectionType">The Relay connection type the data is for.</param>
        /// <returns>The join data, or <see langword="null"/> when Relay refused, with the reason in the status line.</returns>
        private async Task<RelayServerData?> JoinRelayAsync(string joinCode, string connectionType)
        {
            try
            {
                JoinAllocation joinAllocation = await RelayService.Instance.JoinAllocationAsync(joinCode);

                return joinAllocation.ToRelayServerData(connectionType);
            }
            catch (RequestFailedException requestFailedException)
            {
                _statusText = requestFailedException.Message;
            }
            catch (ArgumentException argumentException)
            {
                // The allocation has no endpoint for the chosen protocol.
                _statusText = argumentException.Message;
            }

            Debug.LogWarning($"[{nameof(LobbyHostMigrationPanel)}] could not join Relay allocation [{joinCode}]: [{_statusText}].");

            return null;
        }

        /// <summary>
        /// Hands the transport a host's Relay data and starts this peer as a host, keeping the world across a later handover.
        /// </summary>
        /// <param name="relayServerData">This peer's own Relay data as a host.</param>
        /// <returns><see langword="true"/> when the server started.</returns>
        private async Task<bool> StartHostingAsync(RelayServerData relayServerData)
        {
            _nucleusUnityTransport.Addressing = UnityTransportAddressing.Relay;
            _nucleusUnityTransport.RelayServerData = relayServerData;
            _clientManager.DisconnectResetMode = DisconnectResetMode.RetainReceivedWorld;
            _isServer = true;
            await _unityTransportManager.StartHostAsync();

            return _transportManager.IsServerStarted;
        }

        /// <summary>
        /// Hands the transport Relay join data, starts this peer as a client and waits for it to connect or fail.
        /// </summary>
        /// <param name="relayServerData">This peer's Relay join data.</param>
        /// <returns><see langword="true"/> when the client connected.</returns>
        /// <remarks>A client still connecting when the wait ends is left to the caller, which leaves or tries another host.</remarks>
        private async Task<bool> StartClientAndWaitAsync(RelayServerData relayServerData)
        {
            _nucleusUnityTransport.Addressing = UnityTransportAddressing.Relay;
            _nucleusUnityTransport.RelayServerData = relayServerData;
            _clientManager.DisconnectResetMode = DisconnectResetMode.RetainReceivedWorld;
            _isServer = false;
            _hasStartedConnecting = false;

            TaskCompletionSource<bool> clientOutcomeSource = new();
            _clientOutcomeSource = clientOutcomeSource;
            await _unityTransportManager.StartClientAsync();

            // A refused start raises no state change, so there is nothing to wait for.
            if (!_hasStartedConnecting)
            {
                ForgetClientOutcomeSource(clientOutcomeSource);

                return false;
            }

            Task finishedTask = await Task.WhenAny(clientOutcomeSource.Task, DelayAsync(ClientOutcomeSeconds));
            ForgetClientOutcomeSource(clientOutcomeSource);

            return finishedTask == clientOutcomeSource.Task && clientOutcomeSource.Task.Result;
        }

        /// <summary>
        /// Stops waiting on a client outcome, unless a later join has already replaced it.
        /// </summary>
        /// <param name="clientOutcomeSource">The outcome the finished wait used.</param>
        private void ForgetClientOutcomeSource(TaskCompletionSource<bool> clientOutcomeSource)
        {
            if (_clientOutcomeSource == clientOutcomeSource)
                _clientOutcomeSource = null;
        }

        /// <summary>
        /// Returns whether this panel still exists and is still in the session a flow started in.
        /// </summary>
        /// <param name="sessionNumber">The <see cref="_sessionNumber"/> the flow captured.</param>
        /// <returns><see langword="true"/> when the flow may carry on.</returns>
        private bool IsSession(int sessionNumber) => this != null && _sessionNumber == sessionNumber;

        /// <summary>
        /// Settles a join waiting on this peer's client, starts a handover when a connected client loses its host, and returns to the
        /// start buttons when this peer's server stops without being asked.
        /// </summary>
        /// <param name="connectionStateChange">The state change that was raised.</param>
        private void OnConnectionLocalStateChanged(ConnectionStateChange connectionStateChange)
        {
            if (!_isStarted)
                return;

            LocalConnectionState localConnectionState = connectionStateChange.Connection.LocalState;

            if (connectionStateChange.NetworkRole is NetworkRole.Server)
            {
                // A handover checks its own server start, so a failed one is not mistaken for a server that stopped.
                if (localConnectionState is LocalConnectionState.Disconnected && !_isMigrating)
                    Leave("The server stopped. The Relay allocation may have expired.");

                return;
            }

            if (_isServer || connectionStateChange.NetworkRole is not NetworkRole.Client)
                return;

            switch (localConnectionState)
            {
                case LocalConnectionState.Connecting:
                    _hasStartedConnecting = true;
                    break;
                case LocalConnectionState.Connected:
                    _hasStartedConnecting = true;
                    _clientOutcomeSource?.TrySetResult(true);

                    break;
                case LocalConnectionState.Disconnected:
                    if (_clientOutcomeSource is not null)
                    {
                        _clientOutcomeSource.TrySetResult(false);

                        break;
                    }

                    if (!_isMigrating)
                        StartMigration();

                    break;
            }
        }

        /// <summary>
        /// Returns the Relay connection type the lobby's creator chose, which every peer in it uses.
        /// </summary>
        /// <returns>The lobby's connection type, or DTLS when the lobby names none.</returns>
        private string GetLobbyConnectionType()
        {
            if (_lobby?.Data is not null && _lobby.Data.TryGetValue(ProtocolKey, out DataObject protocolDataObject))
                return protocolDataObject.Value;

            return ConnectionTypes[0];
        }

        /// <summary>
        /// Returns the player data a host publishes: its Relay join code and the reign it hosts.
        /// </summary>
        /// <param name="joinCode">The host's Relay join code.</param>
        /// <param name="reign">The reign the host hosts.</param>
        /// <returns>The player data, visible to the lobby's members only.</returns>
        private static Dictionary<string, PlayerDataObject> CreateHostPlayerData(string joinCode, int reign) => new()
        {
            [JoinCodeKey] = new(PlayerDataObject.VisibilityOptions.Member, joinCode),
            [ReignKey] = new(PlayerDataObject.VisibilityOptions.Member, reign.ToString(CultureInfo.InvariantCulture))
        };

        /// <summary>
        /// Adds a line to the handover events, dropping the oldest past <see cref="MaximumEventLines"/>.
        /// </summary>
        /// <param name="eventLine">The line to add.</param>
        private void AddEvent(string eventLine)
        {
            _eventLines.Insert(0, eventLine);

            if (_eventLines.Count > MaximumEventLines)
                _eventLines.RemoveAt(_eventLines.Count - 1);
        }

        /// <summary>
        /// Returns how the panel names a lobby player: "you", or the start of its player id.
        /// </summary>
        /// <param name="playerId">The lobby player id, or <see langword="null"/>.</param>
        /// <returns>The player's name for the panel.</returns>
        private static string FormatPlayer(string playerId)
        {
            if (playerId is null)
                return "nobody";

            if (playerId == LocalPlayerId)
                return "you";

            return $"player {(playerId.Length > ShortIdLength ? playerId.Substring(0, ShortIdLength) : playerId)}";
        }

        /// <summary>
        /// Waits a number of real seconds on Unity's player loop, which a WebGL player can run.
        /// </summary>
        /// <param name="seconds">The seconds to wait.</param>
        /// <returns>A task that completes once they have passed.</returns>
        /// <remarks>Measured in real time, so a paused game with a time scale of zero still times its waits out.</remarks>
        private static async Task DelayAsync(float seconds)
        {
            float endTime = Time.realtimeSinceStartup + seconds;

            while (Time.realtimeSinceStartup < endTime)
                await Awaitable.NextFrameAsync();
        }
    }
}
#endif
