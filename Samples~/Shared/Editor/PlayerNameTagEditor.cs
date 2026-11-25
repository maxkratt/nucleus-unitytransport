using UnityEditor;

namespace Nucleus.Integrations.UnityTransport.Samples.Editor
{
    /// <summary>
    /// Inspector presentation for <see cref="PlayerNameTag"/>: the skin and the height above the object.
    /// </summary>
    [CustomEditor(typeof(PlayerNameTag))]
    public class PlayerNameTagEditor : UnityEditor.Editor
    {
        /// <inheritdoc/>
        public override void OnInspectorGUI()
        {
            // Drawn here rather than by Nucleus, whose script row adds a second help button that ignores this component's HelpURL.
            using (new EditorGUI.DisabledScope(true))
                EditorGUILayout.PropertyField(serializedObject.FindProperty("m_Script"));

            serializedObject.Update();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_guiSkin"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_heightOffset"));
            serializedObject.ApplyModifiedProperties();
        }
    }
}
