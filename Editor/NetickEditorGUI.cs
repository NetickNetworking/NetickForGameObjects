using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    internal static class NetickEditorGUI
    {
        private static string   _open = "";
        private static GUIStyle _help;

        private static GUIStyle HelpStyle => _help ??= new GUIStyle(EditorStyles.helpBox)
        {
            richText = true,
            wordWrap = true,
            fontSize = 12,
            padding  = new RectOffset(10, 10, 10, 10),
        };

        public static void Field(Object inspected, SerializedProperty property, string label) => Field(inspected, property, label, property.tooltip);

        public static void Field(Object inspected, SerializedProperty property, string label, string help)
        {
            string key = Begin(inspected, property, label, help);
            if (property.propertyType == SerializedPropertyType.Generic)
                GUILayout.Space(12f);
            EditorGUILayout.PropertyField(property, new GUIContent(label), true);
            End(key, help);
        }

        public static void Label(Object inspected, string label, string text, string help)
        {
            string key = Begin(inspected, null, label, help);
            EditorGUILayout.LabelField(label, text);
            End(key, help);
        }

        public static int Mask(Object inspected, string label, int mask, string[] names, string help)
        {
            string key = Begin(inspected, null, label, help);
            int    now = EditorGUILayout.MaskField(label, mask, names);
            End(key, help);
            return now;
        }

        public static bool Toggle(Object inspected, string label, bool value, string help)
        {
            string key = Begin(inspected, null, label, help);
            bool   now = EditorGUILayout.Toggle(label, value);
            End(key, help);
            return now;
        }

        public static int IntSlider(Object inspected, string label, int value, int min, int max, string help)
        {
            string key = Begin(inspected, null, label, help);
            int    now = EditorGUILayout.IntSlider(label, value, min, max);
            End(key, help);
            return now;
        }

        public static float Slider(Object inspected, string label, float value, float min, float max, string help)
        {
            string key = Begin(inspected, null, label, help);
            float  now = EditorGUILayout.Slider(label, value, min, max);
            End(key, help);
            return now;
        }

        public static int Popup(Object inspected, string label, int index, string[] names, string help)
        {
            string key = Begin(inspected, null, label, help);
            int    now = EditorGUILayout.Popup(label, index, names);
            End(key, help);
            return now;
        }

        public static void IntSlider(Object inspected, SerializedProperty property, string label, int min, int max, string help)
        {
            string key = Begin(inspected, property, label, help);
            EditorGUILayout.IntSlider(property, min, max, new GUIContent(label));
            End(key, help);
        }

        private static GUIStyle _header;

        // A foldout drawn as a section header. Not a foldout header group: those cannot hold a list.
        private static GUIStyle HeaderStyle => _header ??= new GUIStyle(EditorStyles.foldout) { fontStyle = FontStyle.Bold };

        public static bool Section(string id, string title, bool open = true)
        {
            string key = "Netick.Section." + id;
            bool   now = EditorGUILayout.Foldout(SessionState.GetBool(key, open), title, true, HeaderStyle);
            SessionState.SetBool(key, now);
            return now;
        }

        public static void EndSection() => EditorGUILayout.Space(3f);

        // Unity 6.4 identifies objects by EntityId instead of an int instance id.
#if UNITY_6000_4_OR_NEWER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string IdOf(Object inspected) => inspected.GetEntityId().ToString();
#else
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string IdOf(Object inspected) => inspected.GetInstanceID().ToString();
#endif

        // A help is keyed by a serialized field's path, else by its label and text: labels repeat ("Enable" in several
        // sections, "What is this?" on two tabs), and a key they shared would open all their helps at once.
        private static string Begin(Object inspected, SerializedProperty property, string label, string help)
        {
            string key  = IdOf(inspected) + "/" + (property != null ? property.propertyPath : label + "\n" + help);
            bool   open = _open == key;
            EditorGUILayout.BeginHorizontal();
            bool enabled = GUI.enabled;
            GUI.enabled = !string.IsNullOrEmpty(help);   // readable while the setting itself is locked
            if (GUILayout.Button(open ? "▼" : "?", GUILayout.Width(17f), GUILayout.Height(17f)))
                _open = open ? "" : key;
            GUI.enabled = enabled;
            return key;
        }

        private static void End(string key, string help)
        {
            EditorGUILayout.EndHorizontal();
            if (_open == key)
                GUILayout.Label(help, HelpStyle);
        }
    }
}
