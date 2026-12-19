#if NUCLEUS_UNITY_TRANSPORT && NUCLEUS_SAMPLES_MULTIPLAYER_SERVICES
using System;
using System.Threading.Tasks;
using Nucleus.Connections;
using Nucleus.Integrations.Unity;
using Nucleus.Integrations.Unity.Managers.Transports;
using Nucleus.Managers.Transports;
using Nucleus.Transports;
using Unity.Networking.Transport.Relay;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
using UnityEngine;

namespace Nucleus.Integrations.UnityTransport.Samples.Relay
{
    /// <summary>
    /// The Relay panel: sign in, host through Unity Relay and share a join code, or join with one, over DTLS or secure WebSocket.
    /// </summary>
    /// <remarks>
    /// The transport never signs in or allocates; this game code does. Hosting creates an allocation and asks for its join code, then
    /// hands the transport <see cref="NucleusUnityTransport.RelayServerData"/> and sets <see cref="NucleusUnityTransport.Addressing"/>
    /// to <see cref="UnityTransportAddressing.Relay"/>. Joining trades the code for a join allocation and hands over its data the same way.
    /// </remarks>
    [DisallowMultipleComponent]
    [HelpURL("https://github.com/maxkratt/nucleus-unitytransport/blob/master/Samples~/Relay/README.md")]
    public class RelayPanel : MonoBehaviour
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
        /// The skin the panel draws with.
        /// </summary>
        /// <remarks>Left empty, the panel draws with Unity's default look.</remarks>
        [SerializeField]
        [Tooltip("The skin the panel draws with. Leave empty for Unity's default look.")]
        private GUISkin _guiSkin;
        /// <summary>
        /// The most players a host's session holds, itself included.
        /// </summary>
        /// <remarks>A Relay allocation counts only the players who join the host, so the allocation asks for one fewer.</remarks>
        [SerializeField]
        [Tooltip("The most players a hosted session holds, the host included.")]
        [Min(2)]
        private int _maximumPlayers = 4;

        /// <summary>
        /// The labels of the protocol toolbar, in the order of <see cref="ConnectionTypes"/>.
        /// </summary>
        private readonly string[] _protocolLabels = new[] { "UDP (DTLS)", "WebSocket (WSS)" };
        /// <summary>
        /// The join code as typed into the panel.
        /// </summary>
        private string _joinCodeText = string.Empty;
        /// <summary>
        /// The join code of the session this peer hosts, shown for sharing.
        /// </summary>
        private string _hostedJoinCode = string.Empty;
        /// <summary>
        /// The linked transport manager, watched for this peer's connections connecting or stopping.
        /// </summary>
        private TransportManager _transportManager;
        /// <summary>
        /// The line under the title saying what the session is doing.
        /// </summary>
        private string _statusText = string.Empty;
        /// <summary>
        /// The index of the chosen protocol in <see cref="_protocolLabels"/>, which is also its place in <see cref="ConnectionTypes"/>.
        /// </summary>
        private int _protocolIndex;
        /// <summary>
        /// Whether this peer is signed in to Unity Authentication, which the Relay calls need.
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
        /// Whether this peer has started or joined since it last left, which swaps the start buttons for Leave.
        /// </summary>
        private bool _isStarted;
        /// <summary>
        /// Whether this peer runs a server, as a host, whose own client stopping is part of its own Leave.
        /// </summary>
        private bool _isServer;
        /// <summary>
        /// Whether this peer's client connected since it joined, which tells a host that left from a join that never connected.
        /// </summary>
        private bool _hasConnected;
        /// <summary>
        /// Whether this peer's client began connecting since it joined, which tells a join the transport refused.
        /// </summary>
        private bool _hasStartedConnecting;

        /// <summary>
        /// The Relay connection types, in the order of the protocol toolbar: DTLS over UDP, and secure WebSocket.
        /// </summary>
        private static readonly string[] ConnectionTypes = new[] { "dtls", "wss" };

        /// <summary>
        /// The status shown while the panel is on its start buttons.
        /// </summary>
        private const string StartStatusText = "Signed in. Host, or type a join code.";

        /// <summary>
        /// Checks that every reference is set, then watches this peer's connections.
        /// </summary>
        private void Awake()
        {
            if (_unityTransportManager == null || _nucleusUnityTransport == null || NucleusUnity.CoreManager is null)
            {
                Debug.LogError($"[{nameof(RelayPanel)}] needs its [{nameof(UnityTransportManager)}] and [{nameof(NucleusUnityTransport)}] set, and a linked CoreManager.");
                enabled = false;

                return;
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            // A browser has WebSocket only.
            _protocolIndex = 1;
#endif

            _transportManager = NucleusUnity.CoreManager.TransportManager;
            _transportManager.ConnectionLocalStateChanged += OnConnectionLocalStateChanged;
        }

        /// <summary>
        /// Signs in once, which the panel's buttons wait for.
        /// </summary>
        private async void Start() => await SignInAsync();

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
            SampleGUI.StartPanel(_guiSkin, 364f, "Relay");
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
                if (_hostedJoinCode.Length != 0)
                {
                    GUILayout.Label("Join code");

                    // Not assigned back, so the code can be selected and copied but not changed.
                    GUILayout.TextField(_hostedJoinCode);

                    if (SampleGUI.PrimaryButton("Copy join code"))
                        GUIUtility.systemCopyBuffer = _hostedJoinCode;
                }

                if (GUILayout.Button("Leave"))
                    Leave();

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

            if (SampleGUI.PrimaryButton("Host"))
                Host();

            GUILayout.Label("Join code");
            _joinCodeText = GUILayout.TextField(_joinCodeText);

            if (GUILayout.Button("Join"))
                Join();

            GUI.enabled = true;
            SampleGUI.StopPanel();
        }

        /// <summary>
        /// Starts a sign-in from a button.
        /// </summary>
        private async void SignIn() => await SignInAsync();

        /// <summary>
        /// Initializes Unity Services and signs in anonymously, unless this peer already is.
        /// </summary>
        private async Task SignInAsync()
        {
            _isBusy = true;
            _isSignInFailed = false;
            _statusText = "Signing in.";

            try
            {
                if (UnityServices.State is not ServicesInitializationState.Initialized)
                    await UnityServices.InitializeAsync();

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
        /// Allocates on Relay, takes the join code, hands the transport the host's Relay data and starts this peer as a host.
        /// </summary>
        private async void Host()
        {
            if (_isBusy)
                return;

            _isBusy = true;
            _statusText = "Creating a Relay allocation.";

            string connectionType = ConnectionTypes[_protocolIndex];
            RelayServerData relayServerData;
            string joinCode;

            try
            {
                // An allocation counts the players who join the host, so the host takes no place in it.
                Allocation allocation = await RelayService.Instance.CreateAllocationAsync(_maximumPlayers - 1);
                joinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);
                relayServerData = allocation.ToRelayServerData(connectionType);
            }
            catch (RequestFailedException requestFailedException)
            {
                _isBusy = false;
                _statusText = requestFailedException.Message;

                return;
            }
            catch (ArgumentException argumentException)
            {
                // The allocation has no endpoint for the chosen protocol.
                _isBusy = false;
                _statusText = argumentException.Message;

                return;
            }

            // The panel can be destroyed while Relay answers, such as when play mode stops.
            if (this == null)
                return;

            _nucleusUnityTransport.Addressing = UnityTransportAddressing.Relay;
            _nucleusUnityTransport.RelayServerData = relayServerData;
            _hostedJoinCode = joinCode;
            _isBusy = false;
            _isStarted = true;
            _isServer = true;
            _statusText = "Hosting. Share the join code.";
            await _unityTransportManager.StartHostAsync();
        }

        /// <summary>
        /// Trades the typed join code for a join allocation, hands the transport its Relay data and starts this peer as a client.
        /// </summary>
        private async void Join()
        {
            if (_isBusy)
                return;

            string joinCode = _joinCodeText.Trim().ToUpperInvariant();

            if (joinCode.Length == 0)
            {
                _statusText = "Type a join code first.";
                Debug.LogWarning($"[{nameof(RelayPanel)}] has no join code to join; type the code the host shows.");

                return;
            }

            _isBusy = true;
            _statusText = "Joining the Relay allocation.";

            RelayServerData relayServerData;

            try
            {
                JoinAllocation joinAllocation = await RelayService.Instance.JoinAllocationAsync(joinCode);
                relayServerData = joinAllocation.ToRelayServerData(ConnectionTypes[_protocolIndex]);
            }
            catch (RequestFailedException requestFailedException)
            {
                _isBusy = false;
                _statusText = requestFailedException.Message;

                return;
            }
            catch (ArgumentException argumentException)
            {
                // The allocation has no endpoint for the chosen protocol.
                _isBusy = false;
                _statusText = argumentException.Message;

                return;
            }

            // The panel can be destroyed while Relay answers, such as when play mode stops.
            if (this == null)
                return;

            _nucleusUnityTransport.Addressing = UnityTransportAddressing.Relay;
            _nucleusUnityTransport.RelayServerData = relayServerData;
            _isBusy = false;
            _isStarted = true;
            _isServer = false;
            _hasConnected = false;
            _hasStartedConnecting = false;
            _statusText = "Connecting.";
            await _unityTransportManager.StartClientAsync();

            // A refused start raises no state change, so the panel would wait on it forever.
            if (_isStarted && !_isServer && !_hasStartedConnecting)
                Leave("Could not start the client.");
        }

        /// <summary>
        /// Stops every role this peer runs and returns to the start buttons, still signed in.
        /// </summary>
        /// <param name="statusText">The line shown once the panel is back on its start buttons.</param>
        private void Leave(string statusText = StartStatusText)
        {
            _isStarted = false;
            _isServer = false;
            _hostedJoinCode = string.Empty;
            _statusText = statusText;
            _unityTransportManager.ShutdownAll();
        }

        /// <summary>
        /// Shows a joined client's progress, and returns to the start buttons once it stops or fails to connect, since the host it
        /// dialled is gone. A server that stops without being asked returns to them too.
        /// </summary>
        /// <param name="connectionStateChange">The state change that was raised.</param>
        private void OnConnectionLocalStateChanged(ConnectionStateChange connectionStateChange)
        {
            if (!_isStarted)
                return;

            if (connectionStateChange.NetworkRole is NetworkRole.Server)
            {
                if (connectionStateChange.Connection.LocalState is LocalConnectionState.Disconnected)
                    Leave("The server stopped. The Relay allocation may have expired.");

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
                    _statusText = "Connected to the host.";

                    break;
                case LocalConnectionState.Disconnected:
                    Leave(_hasConnected ? "The host left, or the connection dropped." : "Could not connect to the host.");
                    break;
            }
        }
    }
}
#endif
