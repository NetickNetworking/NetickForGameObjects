using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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
        // Only prefabs that depend on the NetworkObject script (directly or through a base prefab) are loaded, so a
        // project full of ordinary prefabs never loads them and never walks materials, textures, meshes or other
        // non-prefab dependencies. After a scan the list follows prefabs as they are imported, moved and deleted.

        private const double ProgressDelayMs = 250.0;
        private const double ProgressStepMs  = 50.0;

        private static string                                             _scriptPath;
        private static readonly List<(string guid, NetworkObject prefab)> _found   = new();
        private static readonly Dictionary<string, bool>                  _depMemo = new(StringComparer.Ordinal);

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
        /// prefab is loaded only if it depends on the NetworkObject script, directly or through a base prefab.</summary>
        public static NetworkObject PrefabAt(string path)
        {
            _depMemo.Clear();
            try
            { return PrefabAt(path, _depMemo); }
            finally { _depMemo.Clear(); }
        }

        private static NetworkObject PrefabAt(string path, Dictionary<string, bool> memo)
        {
            string script = ScriptPath;
            if (script == null || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!DependsOnScript(path, script, memo))
                return null;
            var root = AssetDatabase.LoadMainAssetAtPath(path) as GameObject;
            return root != null && root.TryGetComponent(out NetworkObject prefab) && prefab.AddToPrefabList ? prefab : null;
        }

        // Direct dependencies only, recursing solely into other prefabs (for variants) with per-scan memoization.
        // Avoids AssetDatabase.GetDependencies(path, true), which walks every material, texture, mesh and audio asset.
        private static bool DependsOnScript(string path, string script, Dictionary<string, bool> memo)
        {
            if (memo.TryGetValue(path, out bool cached))
                return cached;
            memo[path] = false;
            string[] deps = AssetDatabase.GetDependencies(path, false);
            for (int i = 0; i < deps.Length; i++)
                if (deps[i] == script)
                    return memo[path] = true;
            for (int i = 0; i < deps.Length; i++)
            {
                string dep = deps[i];
                if (dep.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && DependsOnScript(dep, script, memo))
                    return memo[path] = true;
            }

            return false;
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
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Find(string[] folders, List<NetworkObject> results) => Find(folders, results, showProgress: false);

        /// <summary>Every network prefab under the folders, ordered by GUID. When <paramref name="showProgress"/> is
        /// true in an interactive editor, displays a cancelable progress bar; returns false without modifying
        /// <paramref name="results"/> if canceled.</summary>
        public static bool Find(string[] folders, List<NetworkObject> results, bool showProgress)
        {
            _found.Clear();
            _depMemo.Clear();
            bool      interactive   = showProgress && !Application.isBatchMode;
            bool      progressShown = false;
            Stopwatch watch         = interactive ? Stopwatch.StartNew() : null;
            double    nextUpdateMs  = ProgressDelayMs;
            try
            {
                string[] searched = Existing(folders);
                if (searched.Length > 0)
                {
                    string[] guids = AssetDatabase.FindAssets("t:Prefab", searched);
                    for (int i = 0; i < guids.Length; i++)
                    {
                        if (interactive && watch.Elapsed.TotalMilliseconds >= nextUpdateMs)
                        {
                            progressShown = true;
                            nextUpdateMs  = watch.Elapsed.TotalMilliseconds + ProgressStepMs;
                            if (EditorUtility.DisplayCancelableProgressBar("Netick: Finding Network Prefabs", $"Scanning prefabs ({i + 1} / {guids.Length})...", (float)i / guids.Length))
                                return false;
                        }

                        NetworkObject prefab = PrefabAt(AssetDatabase.GUIDToAssetPath(guids[i]), _depMemo);
                        if (prefab != null)
                            _found.Add((guids[i], prefab));
                    }
                }

                results.Clear();
                Sort(results);
                return true;
            }
            finally
            {
                _found.Clear();
                _depMemo.Clear();
                if (progressShown)
                    EditorUtility.ClearProgressBar();
            }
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

        /// <summary>Search the settings' folders again. True if its list changed; false if unchanged or canceled.</summary>
        public static bool Refresh(NetickConfig settings)
        {
            if (settings == null || !settings.AutoGetPrefabs)
                return false;
            if (!Find(settings.PrefabFolders, _scratch, showProgress: true))
                return false;
            return Store(settings);
        }

        private static bool Follow(NetickConfig settings, string[] changed)
        {
            _found.Clear();
            _depMemo.Clear();
            try
            {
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
                        NetworkObject prefab = PrefabAt(path, _depMemo);
                        if (prefab != null)
                            _found.Add((AssetDatabase.AssetPathToGUID(path), prefab));
                    }

                _scratch.Clear();
                Sort(_scratch);
                return Store(settings);
            }
            finally
            {
                _found.Clear();
                _depMemo.Clear();
            }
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
