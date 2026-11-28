#if NUCLEUS_UNITY_TRANSPORT && NUCLEUS_SAMPLES_MULTIPLAYER_SERVICES
using UnityEditor;

namespace Nucleus.Integrations.UnityTransport.Samples.LobbyHostMigration.Editor
{
    /// <summary>
    /// Inspector presentation for <see cref="LobbyHostMigrationPanel"/>: the transport manager, transport and spawner it drives, the
    /// skin, the player limit and the promotion timeout.
    /// </summary>
    [CustomEditor(typeof(LobbyHostMigrationPanel))]
    public class LobbyHostMigrationPanelEditor : UnityEditor.Editor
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
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_networkPlayerSpawner"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_guiSkin"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_maximumPlayers"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_promotionTimeoutSeconds"));
            serializedObject.ApplyModifiedProperties();
        }
    }
}
#endif
