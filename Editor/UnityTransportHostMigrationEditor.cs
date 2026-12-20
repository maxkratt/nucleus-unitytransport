#if NUCLEUS_UNITY_TRANSPORT
using Nucleus.Integrations.Unity.Editor;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace Nucleus.Integrations.UnityTransport.Editor
{
    /// <summary>
    /// Inspector presentation for <see cref="UnityTransportHostMigration"/>: the shared host migration inspector, with the address a host
    /// is reached at, or under Relay a note that the Relay callbacks are set from code.
    /// </summary>
    [CustomEditor(typeof(UnityTransportHostMigration))]
    [CanEditMultipleObjects]
    public class UnityTransportHostMigrationEditor : NetworkHostMigrationEditor
    {
        /// <summary>
        /// The address a host is reached at, shown unless the transport uses Relay.
        /// </summary>
        private VisualElement _hostedAddressVisualElement;
        /// <summary>
        /// The note on the Relay callbacks, shown while the transport uses Relay.
        /// </summary>
        private HelpBox _relayHelpBox;
        /// <summary>
        /// The transport beside the component, whose addressing decides what is shown, or null when there is none.
        /// </summary>
        private NucleusUnityTransport _nucleusUnityTransport;

        /// <inheritdoc/>
        /// <remarks>The transport's own edits are tracked too, since its addressing decides what is shown.</remarks>
        protected override void BuildServiceSettings(VisualElement rootVisualElement)
        {
            rootVisualElement.Add(NucleusInspectorGUI.CreateHeading("Unity Transport"));
            _hostedAddressVisualElement = new PropertyField(serializedObject.FindProperty("_hostedAddress"));
            rootVisualElement.Add(_hostedAddressVisualElement);
            _relayHelpBox = new(string.Empty, HelpBoxMessageType.Info);
            rootVisualElement.Add(_relayHelpBox);

            _nucleusUnityTransport = ((UnityTransportHostMigration)target).GetComponent<NucleusUnityTransport>();

            if (_nucleusUnityTransport != null)
                _relayHelpBox.TrackSerializedObjectValue(new(_nucleusUnityTransport), OnTransportChanged);
        }

        /// <inheritdoc/>
        protected override void Refresh()
        {
            base.Refresh();
            RefreshRelay();
        }

        /// <inheritdoc/>
        /// <remarks>The Relay callbacks are set from code, so the note is read again while playing.</remarks>
        protected override void RefreshLive()
        {
            base.RefreshLive();
            RefreshRelay();
        }

        /// <summary>
        /// Shows the address, or under Relay the note on whether the Relay callbacks are set.
        /// </summary>
        private void RefreshRelay()
        {
            UnityTransportHostMigration unityTransportHostMigration = (UnityTransportHostMigration)target;

            if (unityTransportHostMigration == null)
                return;

            // A mixed selection shows the address, so nothing in use is hidden.
            bool isHostedAddressShown = serializedObject.isEditingMultipleObjects || _nucleusUnityTransport == null || _nucleusUnityTransport.Addressing is not UnityTransportAddressing.Relay;

            NucleusInspectorGUI.SetDisplayed(_hostedAddressVisualElement, isHostedAddressShown);
            NucleusInspectorGUI.SetDisplayed(_relayHelpBox, !isHostedAddressShown);

            if (isHostedAddressShown)
                return;

            bool hasRelayCallbacks = unityTransportHostMigration is { RelayAllocator: not null, RelayJoiner: not null };
            string message = hasRelayCallbacks
                ? "Under Relay a host publishes its join code, and a peer taking over or following the session uses the Relay callbacks set from code."
                : $"Under Relay set {nameof(UnityTransportHostMigration.RelayAllocator)} and {nameof(UnityTransportHostMigration.RelayJoiner)} from code, and {nameof(NucleusUnityTransport.RelayJoinCode)} on the transport when hosting, or the session cannot move.";
            HelpBoxMessageType messageType = hasRelayCallbacks ? HelpBoxMessageType.Info : HelpBoxMessageType.Warning;

            if (_relayHelpBox.text != message)
                _relayHelpBox.text = message;

            if (_relayHelpBox.messageType != messageType)
                _relayHelpBox.messageType = messageType;
        }

        /// <summary>
        /// Shows the address or the note after the transport beside the component was edited.
        /// </summary>
        /// <param name="transportSerializedObject">The transport that was edited.</param>
        private void OnTransportChanged(SerializedObject transportSerializedObject) => Refresh();
    }
}
#endif
