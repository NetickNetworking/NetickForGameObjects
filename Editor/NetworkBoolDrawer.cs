using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>Draws a NetworkBool as a checkbox, as Unity draws a bool.</summary>
    [CustomPropertyDrawer(typeof(NetworkBool))]
    internal sealed class NetworkBoolDrawer : PropertyDrawer
    {
        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            SerializedProperty raw = property.FindPropertyRelative(nameof(NetworkBool.RawValue));
            label                    = EditorGUI.BeginProperty(position, label, property);
            EditorGUI.showMixedValue = raw.hasMultipleDifferentValues;
            EditorGUI.BeginChangeCheck();
            bool on = EditorGUI.Toggle(position, label, raw.intValue != 0);
            if (EditorGUI.EndChangeCheck())
                raw.intValue = on ? 1 : 0;
            EditorGUI.showMixedValue = false;
            EditorGUI.EndProperty();
        }

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label) => EditorGUIUtility.singleLineHeight;
    }
}
