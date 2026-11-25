using UnityEditor;

namespace Nucleus.Integrations.UnityTransport.Samples.Editor
{
    /// <summary>
    /// Inspector presentation for <see cref="PlayerColor"/>: the tinted renderer.
    /// </summary>
    [CustomEditor(typeof(PlayerColor))]
    public class PlayerColorEditor : UnityEditor.Editor
    {
        /// <inheritdoc/>
        public override void OnInspectorGUI()
        {
            // Drawn here rather than by Nucleus, whose script row adds a second help button that ignores this component's HelpURL.
            using (new EditorGUI.DisabledScope(true))
                EditorGUILayout.PropertyField(serializedObject.FindProperty("m_Script"));

            serializedObject.Update();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_bodyRenderer"));
            serializedObject.ApplyModifiedProperties();
        }
    }
}
