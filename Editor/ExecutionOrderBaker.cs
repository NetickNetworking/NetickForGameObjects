using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace Netick.Unity.Editor
{
    /// <summary>Brings Project Settings > Script Execution Order to network callbacks. The weaver numbers behaviour
    /// types from their attributes, but the window's numbers live in the scripts' import settings, which only the
    /// editor can read. This keeps the types whose number the window changes in every NetickConfig asset, as the prefab
    /// list is kept: after scripts compile, when a script's order changes, and before a build.
    ///
    /// <para>As in Unity, a script's window number is its own, not inherited, and wins over [DefaultExecutionOrder];
    /// Netick's [ExecutionOrder], [ExecuteAfter] and [ExecuteBefore] win over both.</para></summary>
    [InitializeOnLoad]
    internal static class ExecutionOrderBaker
    {
        private static readonly Dictionary<Type, int>        _window = new();
        private static readonly Dictionary<Type, int>        _orders = new();
        private static readonly List<NetickConfig.TypeOrder> _table  = new();
        private static bool                                  _warned;

        internal static int Revision { get; private set; }

        static ExecutionOrderBaker() => EditorApplication.delayCall += () => Refresh();

        private static int Woven(Type t)
            => (int)(t.GetField("__netickExecutionOrder", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)?.GetRawConstantValue() ?? 0);

        internal static int OrderOf(Type t)
        {
            if (_orders.TryGetValue(t, out int known))
                return known;
            _orders[t] = Woven(t);   // stops a loop, which the weaver has already refused
            int order;
            if (Attribute.IsDefined(t, typeof(ExecutionOrder), true))
                order = Woven(t);
            else
            {
                long after = long.MinValue, before = long.MaxValue;
                foreach (ExecuteAfter a in Attribute.GetCustomAttributes(t, typeof(ExecuteAfter), true))
                    if (a.Target != null)
                        after = Math.Max(after, (long)OrderOf(a.Target) + 1);
                foreach (ExecuteBefore b in Attribute.GetCustomAttributes(t, typeof(ExecuteBefore), true))
                    if (b.Target != null)
                        before = Math.Min(before, (long)OrderOf(b.Target) - 1);
                long relative = after != long.MinValue ? after : before;
                order = relative != long.MaxValue ? (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, relative))
                      : _window.TryGetValue(t, out int w) ? w : Woven(t);
            }

            return _orders[t] = order;
        }

        internal static bool Refresh(bool saveDirty = false)
        {
            _window.Clear();
            _orders.Clear();
            foreach (MonoScript script in MonoImporter.GetAllRuntimeMonoScripts())
            {
                int  w = script != null ? MonoImporter.GetExecutionOrder(script) : 0;
                Type t = w != 0 ? script.GetClass() : null;
                if (t != null && typeof(NetickBehaviour).IsAssignableFrom(t))
                    _window[t] = w;
            }

            _table.Clear();
            if (_window.Count > 0)
                foreach (Type t in TypeCache.GetTypesDerivedFrom<NetickBehaviour>())
                    if (!t.IsAbstract && !t.IsGenericTypeDefinition && OrderOf(t) != Woven(t))
                        _table.Add(new NetickConfig.TypeOrder { Type = t.FullName, Order = OrderOf(t) });
            _table.Sort((a, b) => string.CompareOrdinal(a.Type, b.Type));

            bool changed = false, any = false;
            foreach (NetickConfig settings in NetworkPrefabFinder.AllSettings())
            {
                any = true;
                if (Store(settings))
                {
                    changed = true;
                    if (saveDirty)
                        AssetDatabase.SaveAssetIfDirty(settings);
                }
            }

            if (!any && _table.Count > 0 && !_warned)
            {
                _warned = true;
                NetickLogger.LogWarning("[Netick] Project Settings > Script Execution Order orders network behaviour types, but the project has no " +
                                        "Netick Config asset to take it into builds, so network callbacks ignore it. Create one with Tools > Netick > Settings.");
            }

            // What the editor runs is what a build runs: the window counts only where an asset carries it.
            ExecutionOrders.Use(any ? _table : new List<NetickConfig.TypeOrder>());
            Revision++;
            return changed;
        }

        private static bool Store(NetickConfig settings)
        {
            List<NetickConfig.TypeOrder> stored = settings.TypeOrders ??= new List<NetickConfig.TypeOrder>();
            bool                         same   = stored.Count == _table.Count;
            for (int i = 0; same && i < stored.Count; i++)
                same = stored[i].Type == _table[i].Type && stored[i].Order == _table[i].Order;
            if (same)
                return false;
            stored.Clear();
            stored.AddRange(_table);
            EditorUtility.SetDirty(settings);
            return true;
        }

        private sealed class Postprocessor : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                foreach (string path in imported)
                {
                    if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        var  script = AssetDatabase.LoadAssetAtPath<MonoScript>(path);
                        Type t      = script != null ? script.GetClass() : null;
                        if (t == null || !typeof(NetickBehaviour).IsAssignableFrom(t))
                            continue;
                        if (MonoImporter.GetExecutionOrder(script) == (_window.TryGetValue(t, out int w) ? w : 0))
                            continue;
                    }
                    else if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) || AssetDatabase.GetMainAssetTypeAtPath(path) != typeof(NetickConfig))
                        continue;

                    Refresh();
                    return;
                }
            }
        }

        /// <summary>A build ships the table as it is saved: make it current and write it first.</summary>
        private sealed class BeforeBuild : IPreprocessBuildWithReport
        {
            public int callbackOrder => -100;

            public void OnPreprocessBuild(BuildReport report) => Refresh(saveDirty: true);
        }
    }
}
