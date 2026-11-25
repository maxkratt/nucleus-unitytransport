#if NUCLEUS_UNITY_TRANSPORT && NUCLEUS_SAMPLES_MULTIPLAYER_SERVICES
using UnityEditor;

namespace Nucleus.Integrations.UnityTransport.Samples.Relay.Editor
{
    /// <summary>
    /// Inspector presentation for <see cref="RelayPanel"/>: the transport manager and transport it drives, the skin and the player limit.
    /// </summary>
    [CustomEditor(typeof(RelayPanel))]
    public class RelayPanelEditor : UnityEditor.Editor
    {
        /// <inheritdoc/>
        public override void OnInspectorGUI()
        {
            // Drawn here rather than by Nucleus, whose script row adds a second help button that ignores this component's HelpURL.
            using (new EditorGUI.DisabledScope(true))
                EditorGUILayout.PropertyField(serializedObject.FindProperty("m_Script"));

            serializedObject.Update();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_unityTransportManager"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_nucleusUnityTransport"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_guiSkin"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_maximumPlayers"));
            serializedObject.ApplyModifiedProperties();
        }
    }
}
#endif
