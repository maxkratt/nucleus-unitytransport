#if NUCLEUS_UNITY_TRANSPORT
using Nucleus.Integrations.Unity.Editor;
using UnityEditor;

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
        /// <inheritdoc/>
        protected override void DrawServiceSettings()
        {
            UnityTransportHostMigration unityTransportHostMigration = (UnityTransportHostMigration)target;
            NucleusUnityTransport nucleusUnityTransport = unityTransportHostMigration.GetComponent<NucleusUnityTransport>();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Unity Transport", EditorStyles.boldLabel);

            // A mixed selection shows the address, so nothing in use is hidden.
            if (serializedObject.isEditingMultipleObjects || nucleusUnityTransport == null || nucleusUnityTransport.Addressing is not UnityTransportAddressing.Relay)
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty("_hostedAddress"));

                return;
            }

            bool hasRelayCallbacks = unityTransportHostMigration.RelayAllocator is not null && unityTransportHostMigration.RelayJoiner is not null;
            string message = hasRelayCallbacks
                ? "Under Relay a host publishes its join code, and a peer taking over or following the session uses the Relay callbacks set from code."
                : $"Under Relay set {nameof(UnityTransportHostMigration.RelayAllocator)} and {nameof(UnityTransportHostMigration.RelayJoiner)} from code, and {nameof(NucleusUnityTransport.RelayJoinCode)} on the transport when hosting, or the session cannot move.";

            EditorGUILayout.HelpBox(message, hasRelayCallbacks ? MessageType.Info : MessageType.Warning);
        }
    }
}
#endif
