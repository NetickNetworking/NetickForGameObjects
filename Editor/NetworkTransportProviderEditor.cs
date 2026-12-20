using UnityEditor;

namespace Netick.Unity.Editor
{
    /// <summary>The inspector of transport assets: each setting with its help.</summary>
    [CustomEditor(typeof(NetworkTransportProvider), true)]
    public sealed class NetworkTransportProviderEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var it = serializedObject.GetIterator();
            for (bool enter = true; it.NextVisible(enter); enter = false)
                if (it.name != "m_Script")
                    NetickEditorGUI.Field(target, it, it.displayName);
            serializedObject.ApplyModifiedProperties();
        }
    }
}
