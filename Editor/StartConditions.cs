using System;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    [InitializeOnLoad]
    internal static class StartConditions
    {
        [Serializable]
        private sealed class Saved
        {
            public NetworkConditions Conditions = new();
            public bool              Servers;   // servers and hosts take them too
        }

        private static readonly Saved _saved = new();

        static StartConditions()
        {
            string json = EditorPrefs.GetString(Key, "");
            if (!string.IsNullOrEmpty(json))
                JsonUtility.FromJsonOverwrite(json, _saved);
            _saved.Conditions ??= new NetworkConditions();
            Apply();
        }

        private static string Key => "Netick.StartConditions." + PlayerSettings.productGUID;

        internal static NetworkConditions Conditions => _saved.Conditions;

        internal static bool Servers
        {
            get => _saved.Servers;
            set => _saved.Servers = value;
        }

        internal static void Save()
        {
            EditorPrefs.SetString(Key, JsonUtility.ToJson(_saved));
            Apply();
        }

        // Not in a headless editor, such as a test run on a build machine: what a window holds is for play.
        private static void Apply()
        {
            Network.EditorStartConditions           = Application.isBatchMode || _saved.Conditions.IsPerfect ? null : _saved.Conditions;
            Network.EditorStartConditionsForServers = _saved.Servers;
        }
    }
}
