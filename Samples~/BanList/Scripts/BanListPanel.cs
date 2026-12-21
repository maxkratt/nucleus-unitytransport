#if NUCLEUS_UNITY_TRANSPORT
using System;
using System.Collections.Generic;
using System.IO;
using Nucleus.Connections;
using Nucleus.Integrations.Unity;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Managers.Messages;
using Nucleus.Managers.Server;
using Nucleus.Managers.Transports;
using Nucleus.Transports;
using UnityEngine;

namespace Nucleus.Integrations.UnityTransport.Samples.BanList
{
    /// <summary>
    /// The Ban List panel: a host kicks, bans or blacklists connected players by address and lifts those entries, and a refused client
    /// reads why when the server can tell it.
    /// </summary>
    /// <remarks>
    /// A ban lasts until the server stops. A blacklist entry is an address on its own line of a text file, so an admin can edit it by
    /// hand, and the file is read again whenever hosting starts. The two are checked in different places. A ban is checked by this panel
    /// as the server's <see cref="IClientAuthenticator"/>, which has the client's Connection and so can refuse it with
    /// <see cref="ServerManager.DenyClient{T0}(Connection, T0)"/> and a reason. The blacklist is checked by
    /// <see cref="NucleusUnityTransport.ConnectingClientValidator"/>, which runs before the engine knows the client exists, so it costs
    /// nothing but can tell the client nothing.
    /// </remarks>
    [DisallowMultipleComponent]
    [HelpURL("https://github.com/maxkratt/nucleus-unitytransport/blob/master/Samples~/BanList/README.md")]
    public class BanListPanel : MonoBehaviour, IClientAuthenticator
    {
        /// <summary>
        /// The transport manager the panel starts and stops.
        /// </summary>
        [SerializeField]
        [Tooltip("The scene's Unity Transport Manager.")]
        private UnityTransportManager _unityTransportManager;
        /// <summary>
        /// The transport, which a join points at the typed address and whose connecting-client validator holds the blacklist.
        /// </summary>
        [SerializeField]
        [Tooltip("The scene's Nucleus Unity Transport.")]
        private NucleusUnityTransport _nucleusUnityTransport;
        /// <summary>
        /// The skin the panel draws with.
        /// </summary>
        /// <remarks>Left empty, the panel draws with Unity's default look.</remarks>
        [SerializeField]
        [Tooltip("The skin the panel draws with. Leave empty for Unity's default look.")]
        private GUISkin _guiSkin;

        /// <summary>
        /// Whether this peer is hosting.
        /// </summary>
        private bool _isHosting;
        /// <summary>
        /// Whether this peer has started a client that has not stopped yet.
        /// </summary>
        private bool _isJoining;
        /// <summary>
        /// The last thing that happened, shown on the panel.
        /// </summary>
        private string _statusText = "Not connected.";
        /// <summary>
        /// The reason the server last gave this client, or <see langword="null"/> when it gave none.
        /// </summary>
        private string _receivedReason;
        /// <summary>
        /// The host's address typed into the panel.
        /// </summary>
        private string _remoteAddressText = string.Empty;
        /// <summary>
        /// The full path of the blacklist file.
        /// </summary>
        private string _blacklistPath;
        /// <summary>
        /// How far the panel's lists are scrolled.
        /// </summary>
        private Vector2 _scrollPosition;
        /// <summary>
        /// The players connected to this host, its own client excluded.
        /// </summary>
        private readonly List<ConnectedPlayer> _connectedPlayers = new();
        /// <summary>
        /// The addresses banned until the server stops, each without its port.
        /// </summary>
        private readonly HashSet<string> _bannedAddresses = new();
        /// <summary>
        /// The addresses in the blacklist file, each without its port.
        /// </summary>
        private readonly HashSet<string> _blacklistedAddresses = new();
        /// <summary>
        /// The server manager whose events maintain <see cref="_connectedPlayers"/> and which refuses clients.
        /// </summary>
        private ServerManager _serverManager;
        /// <summary>
        /// The transport manager whose state changes tell a client that it stopped.
        /// </summary>
        private TransportManager _transportManager;
        /// <summary>
        /// The message manager the notice handler is registered with.
        /// </summary>
        private MessageManager _messageManager;

        /// <summary>
        /// The name of the blacklist file under <see cref="Application.persistentDataPath"/>.
        /// </summary>
        private const string BlacklistFileName = "UnityTransportBanListBlacklist.txt";
        /// <summary>
        /// The reason a banned player is given.
        /// </summary>
        private const string BannedReason = "You are banned from this server until it restarts.";
        /// <summary>
        /// The reason a blacklisted player is given.
        /// </summary>
        private const string BlacklistedReason = "You are blacklisted on this server.";
        /// <summary>
        /// The reason a kicked player is given.
        /// </summary>
        private const string KickedReason = "You were kicked by the host.";

        /// <inheritdoc/>
        /// <remarks>Refuses a banned address with its reason, and approves anyone else identified by their address.</remarks>
        public void OnClientConnecting(Connection connection)
        {
            // A host's own client joins in process, so it has no address to ban.
            if (connection.IsHostLoopback)
            {
                _serverManager.ApproveClient(connection, identity: null);

                return;
            }

            string address = connection.RemoteAddress;

            if (_bannedAddresses.Contains(address))
                _serverManager.DenyClient(connection, new BanNotice { Reason = BannedReason });
            else
                _serverManager.ApproveClient(connection, address);
        }

        /// <summary>
        /// Registers the authenticator and the validator before the server can listen, then the events and the notice handler.
        /// </summary>
        private void Awake()
        {
            if (_unityTransportManager == null || _nucleusUnityTransport == null || NucleusUnity.CoreManager is null)
            {
                Debug.LogError($"[{nameof(BanListPanel)}] needs its [{nameof(UnityTransportManager)}] and [{nameof(NucleusUnityTransport)}] set, and a linked CoreManager.");
                enabled = false;

                return;
            }

            _blacklistPath = Path.Combine(Application.persistentDataPath, BlacklistFileName);
            _nucleusUnityTransport.Addressing = UnityTransportAddressing.Udp;
            _nucleusUnityTransport.ConnectingClientValidator = OnConnectingClient;
            _remoteAddressText = _nucleusUnityTransport.RemoteAddress;

            _serverManager = NucleusUnity.CoreManager.ServerManager;
            _transportManager = NucleusUnity.CoreManager.TransportManager;
            _messageManager = NucleusUnity.CoreManager.MessageManager;
            _serverManager.SetAuthenticator(this);
            _serverManager.ClientAuthenticated += OnClientAuthenticated;
            _serverManager.ClientDisconnecting += OnClientDisconnecting;
            _transportManager.ConnectionLocalStateChanged += OnConnectionLocalStateChanged;
            _messageManager.RegisterMessageHandler<BanNotice>(OnBanNoticeReceived);
        }

        /// <summary>
        /// Draws the panel.
        /// </summary>
        private void OnGUI()
        {
            SampleGUI.StartPanel(_guiSkin, 460f, "Ban List");
            GUILayout.Label(_statusText);

            if (_isHosting)
                DrawHost();
            else if (_isJoining)
                DrawClient();
            else
                DrawStart();

            SampleGUI.StopPanel();
        }

        /// <summary>
        /// Drops the registrations.
        /// </summary>
        private void OnDestroy()
        {
            if (_serverManager is null)
                return;

            _nucleusUnityTransport.ConnectingClientValidator = null;
            _serverManager.SetAuthenticator(null);
            _serverManager.ClientAuthenticated -= OnClientAuthenticated;
            _serverManager.ClientDisconnecting -= OnClientDisconnecting;
            _transportManager.ConnectionLocalStateChanged -= OnConnectionLocalStateChanged;
            _messageManager.UnregisterMessageHandler<BanNotice>(OnBanNoticeReceived);
        }

        /// <summary>
        /// Draws Host and joining by a typed address.
        /// </summary>
        private void DrawStart()
        {
            if (SampleGUI.PrimaryButton("Host"))
                Host();

            SampleGUI.Section("Join");
            _remoteAddressText = SampleGUI.Field("Host address", _remoteAddressText);

            if (GUILayout.Button("Join"))
                Join();
        }

        /// <summary>
        /// Draws the connected players with their actions, the banned and blacklisted addresses, and Stop.
        /// </summary>
        private void DrawHost()
        {
            if (GUILayout.Button("Stop"))
                Stop();

            // A button must not change a list while it is being walked, so each click is applied once the lists are drawn.
            ConnectedPlayer kickedPlayer = null;
            ConnectedPlayer bannedPlayer = null;
            ConnectedPlayer blacklistedPlayer = null;
            string unbannedAddress = null;
            string unlistedAddress = null;

            _scrollPosition = GUILayout.BeginScrollView(_scrollPosition);
            SampleGUI.Section($"Players {_connectedPlayers.Count}");

            foreach (ConnectedPlayer connectedPlayer in _connectedPlayers)
            {
                GUILayout.Label(connectedPlayer.Text);
                GUILayout.BeginHorizontal();

                if (GUILayout.Button("Kick"))
                    kickedPlayer = connectedPlayer;

                if (GUILayout.Button("Ban"))
                    bannedPlayer = connectedPlayer;

                if (GUILayout.Button("Blacklist"))
                    blacklistedPlayer = connectedPlayer;

                GUILayout.EndHorizontal();
            }

            SampleGUI.Section($"Banned until restart {_bannedAddresses.Count}");

            foreach (string bannedAddress in _bannedAddresses)
            {
                if (SampleGUI.PlayerRow(avatar: null, bannedAddress, buttonText: "Unban"))
                    unbannedAddress = bannedAddress;
            }

            SampleGUI.Section($"Blacklist {_blacklistedAddresses.Count}");

            foreach (string blacklistedAddress in _blacklistedAddresses)
            {
                if (SampleGUI.PlayerRow(avatar: null, blacklistedAddress, buttonText: "Unlist"))
                    unlistedAddress = blacklistedAddress;
            }

            GUILayout.EndScrollView();

            if (kickedPlayer is not null)
                kickedPlayer.Connection.Kick(new BanNotice { Reason = KickedReason });

            if (bannedPlayer is not null)
            {
                _bannedAddresses.Add(bannedPlayer.Address);
                bannedPlayer.Connection.Kick(new BanNotice { Reason = BannedReason });
            }

            if (blacklistedPlayer is not null)
            {
                _blacklistedAddresses.Add(blacklistedPlayer.Address);
                WriteBlacklist();
                blacklistedPlayer.Connection.Kick(new BanNotice { Reason = BlacklistedReason });
            }

            if (unbannedAddress is not null)
                _bannedAddresses.Remove(unbannedAddress);

            if (unlistedAddress is not null)
            {
                _blacklistedAddresses.Remove(unlistedAddress);
                WriteBlacklist();
            }
        }

        /// <summary>
        /// Draws Leave.
        /// </summary>
        private void DrawClient()
        {
            if (GUILayout.Button("Leave"))
                Stop();
        }

        /// <summary>
        /// Starts this peer as a host with an empty ban list and the blacklist as the file now holds it.
        /// </summary>
        private async void Host()
        {
            _isHosting = true;
            _bannedAddresses.Clear();
            ReadBlacklist();
            _statusText = "Hosting.";

            await _unityTransportManager.StartHostAsync();
        }

        /// <summary>
        /// Starts this peer as a client of the typed address.
        /// </summary>
        private async void Join()
        {
            string remoteAddress = _remoteAddressText.Trim();

            if (remoteAddress.Length == 0)
            {
                _statusText = "Type the host's address.";

                return;
            }

            _isJoining = true;
            _receivedReason = null;
            _nucleusUnityTransport.RemoteAddress = remoteAddress;
            _statusText = $"Connecting to [{remoteAddress}].";

            await _unityTransportManager.StartClientAsync();
        }

        /// <summary>
        /// Stops every role this peer runs.
        /// </summary>
        private void Stop()
        {
            // Cleared before the shutdown, whose client stop would otherwise report a dropped session.
            _isHosting = false;
            _isJoining = false;
            _connectedPlayers.Clear();

            _unityTransportManager.ShutdownAll();

            _statusText = "Not connected.";
        }

        /// <summary>
        /// Replaces the blacklist with the file's addresses, skipping any empty line.
        /// </summary>
        private void ReadBlacklist()
        {
            _blacklistedAddresses.Clear();

            if (!File.Exists(_blacklistPath))
                return;

            try
            {
                foreach (string line in File.ReadAllLines(_blacklistPath))
                {
                    string address = line.Trim();

                    if (address.Length > 0)
                        _blacklistedAddresses.Add(address);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogError($"[{nameof(BanListPanel)}] could not read the blacklist at [{_blacklistPath}]: [{exception.Message}].");
            }
        }

        /// <summary>
        /// Writes the blacklist to its file, one address per line.
        /// </summary>
        private void WriteBlacklist()
        {
            try
            {
                File.WriteAllLines(_blacklistPath, _blacklistedAddresses);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogError($"[{nameof(BanListPanel)}] could not write the blacklist at [{_blacklistPath}]: [{exception.Message}].");
            }
        }

        /// <summary>
        /// Refuses a blacklisted address before the engine knows the client.
        /// </summary>
        /// <param name="remoteAddress">Where the client connected from, without its port.</param>
        /// <param name="connectPayload">The bytes the client sent with its request to connect, which this sample does not use.</param>
        /// <returns><see langword="true"/> when the client may continue to the authenticator.</returns>
        /// <remarks>
        /// The client is told nothing, because a Unity Transport disconnect carries no reason and the engine has no Connection to send a
        /// notice on yet. Under Relay every client arrives from the Relay server, so an address cannot tell clients apart; a game that
        /// hosts through Relay has the client send a token in <see cref="UnityTransportSockets.ConnectPayload"/> and checks that here.
        /// </remarks>
        private bool OnConnectingClient(string remoteAddress, ReadOnlySpan<byte> connectPayload) => !_blacklistedAddresses.Contains(remoteAddress);

        /// <summary>
        /// Lists an admitted player, unless it is this host's own client.
        /// </summary>
        /// <param name="connection">The admitted client.</param>
        private void OnClientAuthenticated(Connection connection)
        {
            if (connection.IsHostLoopback)
                return;

            _connectedPlayers.Add(new(connection, connection.Identity));
        }

        /// <summary>
        /// Removes a departing player from the list.
        /// </summary>
        /// <param name="connection">The departing client.</param>
        private void OnClientDisconnecting(Connection connection)
        {
            for (int i = _connectedPlayers.Count - 1; i >= 0; i--)
            {
                if (_connectedPlayers[i].Connection == connection)
                    _connectedPlayers.RemoveAt(i);
            }
        }

        /// <summary>
        /// Shows the reason the server gave this client.
        /// </summary>
        /// <param name="messageContext">The context the notice arrived in.</param>
        /// <param name="banNotice">The notice.</param>
        /// <remarks>A notice is unauthenticated, so anything a client sends a host is ignored.</remarks>
        private void OnBanNoticeReceived(in MessageContext messageContext, BanNotice banNotice)
        {
            if (!_isHosting)
                _receivedReason = banNotice.Reason;
        }

        /// <summary>
        /// Shows this client's progress, and returns it to the start buttons once it stops.
        /// </summary>
        /// <param name="connectionStateChange">The state change that was raised.</param>
        /// <remarks>
        /// A client with no notice shows the transport's own reason for the close, which says when the other end closed the link, as the
        /// blacklist's validator does.
        /// </remarks>
        private void OnConnectionLocalStateChanged(ConnectionStateChange connectionStateChange)
        {
            if (!_isJoining || connectionStateChange.NetworkRole is not NetworkRole.Client)
                return;

            switch (connectionStateChange.Connection.LocalState)
            {
                case LocalConnectionState.Connected:
                    _statusText = "Connected to the host.";
                    break;
                case LocalConnectionState.Disconnected:
                    _isJoining = false;
                    _statusText = _receivedReason ?? connectionStateChange.DisconnectReason ?? "The connection ended.";

                    break;
            }
        }

        /// <summary>
        /// A player connected to this host.
        /// </summary>
        private sealed class ConnectedPlayer
        {
            /// <summary>
            /// The player's connection.
            /// </summary>
            public readonly Connection Connection;
            /// <summary>
            /// The player's address, without its port.
            /// </summary>
            public readonly string Address;
            /// <summary>
            /// The text the player is listed under.
            /// </summary>
            public readonly string Text;

            /// <summary>
            /// Creates the entry.
            /// </summary>
            /// <param name="connection">The player's connection.</param>
            /// <param name="address">The player's address, without its port.</param>
            public ConnectedPlayer(Connection connection, string address)
            {
                Connection = connection;
                Address = address;
                Text = $"Player {connection.Id} ({address})";
            }
        }
    }
}
#endif
