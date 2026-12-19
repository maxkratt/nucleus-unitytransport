#if NUCLEUS_UNITY_TRANSPORT
using Nucleus.Connections;
using Nucleus.Integrations.Unity;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Managers.Transports;
using Nucleus.Transports;
using UnityEngine;

namespace Nucleus.Integrations.UnityTransport.Samples.QuickStart
{
    /// <summary>
    /// The Quick Start panel: host, run a server, or join by address over UDP or WebSocket, and leave.
    /// </summary>
    /// <remarks>
    /// Joining is two properties and one call: <see cref="NucleusUnityTransport.Addressing"/> picks the protocol,
    /// <see cref="NucleusUnityTransport.RemoteAddress"/> names the server, and <see cref="UnityTransportManager.StartClientAsync()"/>
    /// dials it. A WebGL build joins over WebSocket, the only protocol a browser has.
    /// </remarks>
    [DisallowMultipleComponent]
    [HelpURL("https://github.com/maxkratt/nucleus-unitytransport/blob/master/Samples~/QuickStart/README.md")]
    public class QuickStartPanel : MonoBehaviour
    {
        /// <summary>
        /// The transport manager the panel starts and stops.
        /// </summary>
        [SerializeField]
        [Tooltip("The scene's Unity Transport Manager.")]
        private UnityTransportManager _unityTransportManager;
        /// <summary>
        /// The transport, which a start points at the chosen protocol and a join points at the typed address.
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
        /// The labels of the protocol toolbar, in the order of <see cref="UnityTransportAddressing"/>.
        /// </summary>
        private readonly string[] _protocolLabels = new[] { "UDP", "WebSocket", "UDP + WebSocket" };
        /// <summary>
        /// The remote address as typed into the panel.
        /// </summary>
        private string _remoteAddressText = string.Empty;
        /// <summary>
        /// The linked transport manager, watched for this peer's connections connecting or stopping.
        /// </summary>
        private TransportManager _transportManager;
        /// <summary>
        /// The line under the title saying what the session is doing.
        /// </summary>
        private string _statusText = StartStatusText;
        /// <summary>
        /// The index of the chosen protocol in <see cref="_protocolLabels"/>, which is also its <see cref="UnityTransportAddressing"/> value.
        /// </summary>
        private int _protocolIndex;
        /// <summary>
        /// Whether this peer has started or joined since it last left, which swaps the start buttons for Leave.
        /// </summary>
        private bool _isStarted;
        /// <summary>
        /// Whether this peer runs a server, as a host or alone, whose own client stopping is part of its own Leave.
        /// </summary>
        private bool _isServer;
        /// <summary>
        /// Whether this peer's client connected since it joined, which tells a server that left from a join that never connected.
        /// </summary>
        private bool _hasConnected;
        /// <summary>
        /// Whether this peer's client began connecting since it joined, which tells a join the transport refused, such as one to an
        /// address it cannot read.
        /// </summary>
        private bool _hasStartedConnecting;

        /// <summary>
        /// The status shown while the panel is on its start buttons.
        /// </summary>
#if UNITY_WEBGL && !UNITY_EDITOR
        private const string StartStatusText = "Join an address.";
#else
        private const string StartStatusText = "Host, run a server, or join an address.";
#endif

        /// <summary>
        /// Checks that every reference is set, reads the transport's current settings, then watches this peer's connections.
        /// </summary>
        private void Awake()
        {
            if (_unityTransportManager == null || _nucleusUnityTransport == null || NucleusUnity.CoreManager is null)
            {
                Debug.LogError($"[{nameof(QuickStartPanel)}] needs its [{nameof(UnityTransportManager)}] and [{nameof(NucleusUnityTransport)}] set, and a linked CoreManager.");
                enabled = false;

                return;
            }

            _remoteAddressText = _nucleusUnityTransport.RemoteAddress;
            _protocolIndex = _nucleusUnityTransport.Addressing is UnityTransportAddressing.Relay ? (int)UnityTransportAddressing.Udp : (int)_nucleusUnityTransport.Addressing;

#if UNITY_WEBGL && !UNITY_EDITOR
            _protocolIndex = (int)UnityTransportAddressing.WebSocket;
#endif

            _transportManager = NucleusUnity.CoreManager.TransportManager;
            _transportManager.ConnectionLocalStateChanged += OnConnectionLocalStateChanged;
        }

        /// <summary>
        /// Drops the subscription.
        /// </summary>
        private void OnDestroy()
        {
            if (_transportManager is not null)
                _transportManager.ConnectionLocalStateChanged -= OnConnectionLocalStateChanged;
        }

        /// <summary>
        /// Draws the panel.
        /// </summary>
        private void OnGUI()
        {
            SampleGUI.StartPanel(_guiSkin, 364f, "Quick Start");
            GUILayout.Label(_statusText);

            if (_isStarted)
            {
                if (GUILayout.Button("Leave"))
                    Leave();

                SampleGUI.StopPanel();

                return;
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            GUILayout.Label("Browser build: joins over WebSocket.");
#else
            GUILayout.Label("Protocol");
            _protocolIndex = GUILayout.Toolbar(_protocolIndex, _protocolLabels);

            if (SampleGUI.PrimaryButton("Host"))
                Host();

            if (GUILayout.Button("Server"))
                Server();
#endif

            GUILayout.Label("Remote address (IP or host:port)");
            _remoteAddressText = GUILayout.TextField(_remoteAddressText);

            if (GUILayout.Button("Join"))
                Join();

            SampleGUI.StopPanel();
        }

        /// <summary>
        /// Starts this peer as a host: a server, and a client of its own that joins it in process.
        /// </summary>
        private async void Host()
        {
            _nucleusUnityTransport.Addressing = (UnityTransportAddressing)_protocolIndex;
            _isStarted = true;
            _isServer = true;
            _statusText = "Hosting.";
            await _unityTransportManager.StartHostAsync();
        }

        /// <summary>
        /// Starts this peer as a server alone, with no client of its own.
        /// </summary>
        private async void Server()
        {
            _nucleusUnityTransport.Addressing = (UnityTransportAddressing)_protocolIndex;
            _isStarted = true;
            _isServer = true;
            _statusText = "Running a server.";
            await _unityTransportManager.StartServerAsync();
        }

        /// <summary>
        /// Starts this peer as a client of the typed address.
        /// </summary>
        private async void Join()
        {
            string remoteAddress = _remoteAddressText.Trim();

            if (remoteAddress.Length == 0)
            {
                Debug.LogWarning($"[{nameof(QuickStartPanel)}] has no remote address to join; type an IP address or host name, with a port if it is not the default.");

                return;
            }

            _nucleusUnityTransport.Addressing = (UnityTransportAddressing)_protocolIndex;
            _nucleusUnityTransport.RemoteAddress = remoteAddress;
            _isStarted = true;
            _isServer = false;
            _hasConnected = false;
            _hasStartedConnecting = false;
            _statusText = "Connecting.";
            await _unityTransportManager.StartClientAsync();

            // A refused start raises no state change, so the panel would wait on it forever.
            if (_isStarted && !_isServer && !_hasStartedConnecting)
                Leave("Could not start the client. Is the address right?");
        }

        /// <summary>
        /// Stops every role this peer runs. A server's players are despawned, and a client drops what it received.
        /// </summary>
        /// <param name="statusText">The line shown once the panel is back on its start buttons.</param>
        private void Leave(string statusText = StartStatusText)
        {
            _isStarted = false;
            _isServer = false;
            _statusText = statusText;
            _unityTransportManager.ShutdownAll();
        }

        /// <summary>
        /// Shows a joined client's progress, and returns to the start buttons once it stops or fails to connect, since the server it
        /// dialled is gone. A server that stops without being asked, such as one whose port is taken, returns to them too.
        /// </summary>
        /// <param name="connectionStateChange">The state change that was raised.</param>
        private void OnConnectionLocalStateChanged(ConnectionStateChange connectionStateChange)
        {
            if (!_isStarted)
                return;

            if (connectionStateChange.NetworkRole is NetworkRole.Server)
            {
                if (connectionStateChange.Connection.LocalState is LocalConnectionState.Disconnected)
                    Leave("The server stopped. Is the port in use?");

                return;
            }

            if (_isServer || connectionStateChange.NetworkRole is not NetworkRole.Client)
                return;

            switch (connectionStateChange.Connection.LocalState)
            {
                case LocalConnectionState.Connecting:
                    _hasStartedConnecting = true;

                    break;
                case LocalConnectionState.Connected:
                    _hasStartedConnecting = true;
                    _hasConnected = true;
                    _statusText = "Connected to the server.";

                    break;
                case LocalConnectionState.Disconnected:
                    Leave(_hasConnected ? "The server left, or the connection dropped." : "Could not connect to the server.");
                    break;
            }
        }
    }
}
#endif
