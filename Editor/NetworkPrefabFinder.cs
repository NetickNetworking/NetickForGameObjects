using System;
using System.Collections.Generic;
using Netick.Unity;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>Keeps the prefab list of every NetickConfig asset that asks for it: each prefab under its folders with
    /// a NetworkObject at its root, ordered by asset GUID, so every machine arrives at the same list whatever order the
    /// prefabs were made in.</summary>
    public static class NetworkPrefabFinder
    {
        // Only prefabs that depend on the NetworkObject script are loaded, so a project full of ordinary prefabs costs
        // one dependency lookup each. After the first search the list follows the assets as they are imported, moved
        // and deleted; nothing is polled.

        private static string                                             _scriptPath;
        private static readonly List<(string guid, NetworkObject prefab)> _found = new();

        private static string ScriptPath
        {
            get
            {
                if (!string.IsNullOrEmpty(_scriptPath))
                    return _scriptPath;
                // Through the scripts Unity knows, so it is found in source or inside a compiled assembly.
                MonoScript[] scripts = MonoImporter.GetAllRuntimeMonoScripts();
                foreach (MonoScript script in scripts)
                    if (script != null && script.name == nameof(NetworkObject) && script.GetClass() == typeof(NetworkObject))
                        return _scriptPath = AssetDatabase.GetAssetPath(script);
                foreach (MonoScript script in scripts)
                    if (script != null && script.GetClass() == typeof(NetworkObject))
                        return _scriptPath = AssetDatabase.GetAssetPath(script);
                return null;
            }
        }

        /// <summary>The network prefab at a path, or null: one whose root has a NetworkObject that asks to be listed. The
        /// prefab is loaded only if it depends on the NetworkObject script at all, directly or through
        /// the prefab it is a variant of.</summary>
        public static NetworkObject PrefabAt(string path)
        {
            string script = ScriptPath;
            if (script == null || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                return null;
            // The recursive lookup is the cheap one: Unity answers it from its dependency records.
            // Asking for direct dependencies only, or reading the file, both measured slower.
            if (Array.IndexOf(AssetDatabase.GetDependencies(path, true), script) < 0)
                return null;
            var root = AssetDatabase.LoadMainAssetAtPath(path) as GameObject;
            return root != null && root.TryGetComponent(out NetworkObject prefab) && prefab.AddToPrefabList ? prefab : null;
        }

        private static bool Within(string path, string[] folders)
        {
            if (folders == null)
                return false;
            foreach (string folder in folders)
            {
                if (string.IsNullOrEmpty(folder))
                    continue;
                string f = folder.TrimEnd('/');
                if (path.Length > f.Length && path[f.Length] == '/' && path.StartsWith(f, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static string[] Existing(string[] folders)
        {
            var valid = new List<string>();
            if (folders != null)
                foreach (string folder in folders)
                    if (!string.IsNullOrEmpty(folder) && AssetDatabase.IsValidFolder(folder.TrimEnd('/')))
                        valid.Add(folder.TrimEnd('/'));
            return valid.ToArray();
        }

        /// <summary>Every network prefab under the folders, ordered by GUID.</summary>
        public static void Find(string[] folders, List<NetworkObject> results)
        {
            results.Clear();
            _found.Clear();
            string[] searched = Existing(folders);
            if (searched.Length > 0)
                foreach (string guid in AssetDatabase.FindAssets("t:Prefab", searched))
                {
                    NetworkObject prefab = PrefabAt(AssetDatabase.GUIDToAssetPath(guid));
                    if (prefab != null)
                        _found.Add((guid, prefab));
                }

            Sort(results);
        }

        private static void Sort(List<NetworkObject> results)
        {
            _found.Sort((a, b) => string.CompareOrdinal(a.guid, b.guid));
            for (int i = 0; i < _found.Count; i++)
                if (i == 0 || _found[i].guid != _found[i - 1].guid)
                    results.Add(_found[i].prefab);
            _found.Clear();
        }

        private static bool Same(List<NetworkObject> a, List<NetworkObject> b)
        {
            if (a.Count != b.Count)
                return false;
            for (int i = 0; i < a.Count; i++)
                if (!ReferenceEquals(a[i], b[i]))
                    return false;
            return true;
        }

        private static readonly List<NetworkObject> _scratch = new();

        private static bool Store(NetickConfig settings)
        {
            if (Same(settings.Prefabs, _scratch))
                return false;
            Undo.RecordObject(settings, "Find Network Prefabs");
            settings.Prefabs.Clear();
            settings.Prefabs.AddRange(_scratch);
            EditorUtility.SetDirty(settings);
            return true;
        }

        /// <summary>Search the settings' folders again. True if its list changed.</summary>
        public static bool Refresh(NetickConfig settings)
        {
            if (settings == null || !settings.AutoGetPrefabs)
                return false;
            Find(settings.PrefabFolders, _scratch);
            return Store(settings);
        }

        private static bool Follow(NetickConfig settings, string[] changed)
        {
            _found.Clear();
            foreach (NetworkObject prefab in settings.Prefabs)
            {
                if (prefab == null || !prefab.AddToPrefabList)
                    continue;
                string path = AssetDatabase.GetAssetPath(prefab);
                if (prefab.transform.parent != null || !Within(path, settings.PrefabFolders))
                    continue;
                _found.Add((AssetDatabase.AssetPathToGUID(path), prefab));
            }

            foreach (string path in changed)
                if (Within(path, settings.PrefabFolders))
                {
                    NetworkObject prefab = PrefabAt(path);
                    if (prefab != null)
                        _found.Add((AssetDatabase.AssetPathToGUID(path), prefab));
                }

            _scratch.Clear();
            Sort(_scratch);
            return Store(settings);
        }

        internal static IEnumerable<NetickConfig> AllSettings()
        {
            foreach (string guid in AssetDatabase.FindAssets("t:NetickConfig"))
            {
                var settings = AssetDatabase.LoadAssetAtPath<NetickConfig>(AssetDatabase.GUIDToAssetPath(guid));
                if (settings != null)
                    yield return settings;
            }
        }

        [MenuItem("Tools/Netick/Find Network Prefabs")]
        public static void RefreshAll()
        {
            int changed = 0, lists = 0;
            foreach (NetickConfig settings in AllSettings())
                if (settings.AutoGetPrefabs)
                {
                    lists++;
                    if (Refresh(settings))
                        changed++;
                }

            NetickLogger.Log($"[Netick] Searched for network prefabs ({lists} settings asset(s), {changed} changed).");
        }

        private sealed class Postprocessor : AssetPostprocessor
        {
            private static readonly List<string> _prefabs = new();

            private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                _prefabs.Clear();
                bool lost = false;
                foreach (string path in imported)
                    if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        _prefabs.Add(path);
                    else if (path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) && AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(NetickConfig))
                    {
                        var created = AssetDatabase.LoadAssetAtPath<NetickConfig>(path);
                        if (created != null && created.AutoGetPrefabs && created.Prefabs.Count == 0)
                            Refresh(created);
                    }

                foreach (string path in moved)
                    if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        _prefabs.Add(path);
                foreach (string path in deleted)
                    lost |= path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
                if (_prefabs.Count == 0 && !lost)
                    return;
                string[] changed = _prefabs.ToArray();
                foreach (NetickConfig settings in AllSettings())
                    if (settings.AutoGetPrefabs)
                        Follow(settings, changed);
            }
        }

        /// <summary>A build ships the list as it is saved: make it current and write it first.</summary>
        private sealed class BeforeBuild : IPreprocessBuildWithReport
        {
            public int callbackOrder => -100;

            public void OnPreprocessBuild(BuildReport report)
            {
                foreach (NetickConfig settings in AllSettings())
                    if (Refresh(settings))
                        AssetDatabase.SaveAssetIfDirty(settings);
            }
        }
    }
}
