using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Netick.Unity.Editor
{
    internal readonly struct SetupProblem
    {
        public readonly string      Text;
        public readonly MessageType Kind;

        public SetupProblem(string text, MessageType kind)
        {
            Text = text;
            Kind = kind;
        }

        public override string ToString() => Text;
    }

    internal static class SetupChecks
    {
        internal const string AreaOff  = "The AreaOfInterest filter needs Area Of Interest on in the Netick Config, under Interest Management. Without it this object reaches everyone.";
        internal const string NoObject = "No NetworkObject on this GameObject or above it, so this behaviour is never networked.";

        internal static string NoLayer(int layer, int layers)         => $"AoI Layer {layer} does not exist: the Netick Config has {layers}, so the nearest is used.";
        internal static string NoGroup(int group, int count)          => $"Interest Group {group} does not exist, so this object reaches everyone: Custom Interest Group Count in the Netick " +
                                                                            $"Settings is {count}, and they are numbered from 0.";
        internal static string Unlisted(bool searched)                => searched
            ? "Not in the prefab list: Auto Get Prefabs does not search its folder, so it cannot be spawned. Copies placed in a scene are still networked."
            : "Not in the prefab list of the Netick Config, so it cannot be spawned. Copies placed in a scene are still networked.";
        internal static string BodyWithoutNetworkRigidbody(bool twoD) => $"This GameObject has a {(twoD ? "Rigidbody2D" : "Rigidbody")}. On peers that do not simulate it, " +
                                                                            $"NetworkTransform moves it while its physics moves it too: use {(twoD ? "NetworkRigidbody2D" : "NetworkRigidbody")}.";

        internal static void Check(NetworkObject no, NetickConfig settings, List<SetupProblem> into)
        {
            bool areaOn = settings != null && settings.EnableAreaOfInterest;
            int  layers = areaOn && settings.AoICellSizes != null ? settings.AoICellSizes.Length : 0;
            if (no.BroadPhaseFilter == BroadPhaseFilter.AreaOfInterest)
            {
                if (settings != null && !areaOn)
                    into.Add(new SetupProblem(AreaOff, MessageType.Warning));
                else if (layers > 0 && (no.AoILayer < 0 || no.AoILayer >= layers))
                    into.Add(new SetupProblem(NoLayer(no.AoILayer, layers), MessageType.Warning));
            }
            else if (settings != null && no.BroadPhaseFilter == BroadPhaseFilter.Custom && (uint)no.InterestGroup >= (uint)Mathf.Max(0, settings.CustomInterestGroupCount))
                into.Add(new SetupProblem(NoGroup(no.InterestGroup, settings.CustomInterestGroupCount), MessageType.Warning));
        }

        internal static void CheckListed(NetworkObject prefab, NetickConfig settings, List<SetupProblem> into)
        {
            if (prefab == null || settings == null || prefab.transform.parent != null)
                return;
            if (prefab.AddToPrefabList && !settings.Prefabs.Contains(prefab))
                into.Add(new SetupProblem(Unlisted(settings.AutoGetPrefabs), MessageType.Info));
        }

        internal static void CheckBehaviour(NetworkBehaviour behaviour, List<SetupProblem> into)
        {
            if (behaviour.GetComponentInParent<NetworkObject>(true) != null || behaviour.GetComponentInParent<NetworkSandbox>(true) != null)
                return;
            into.Add(new SetupProblem(NoObject, MessageType.Warning));
        }

        internal static void CheckTransform(NetworkTransform transform, List<SetupProblem> into)
        {
            if (transform is NetworkRigidbody || transform is NetworkRigidbody2D)
                return;
            if (transform.TryGetComponent(out Rigidbody body) && !body.isKinematic)
                into.Add(new SetupProblem(BodyWithoutNetworkRigidbody(false), MessageType.Warning));
            else if (transform.TryGetComponent(out Rigidbody2D body2D) && body2D.bodyType == RigidbodyType2D.Dynamic)
                into.Add(new SetupProblem(BodyWithoutNetworkRigidbody(true), MessageType.Warning));
        }

        internal static NetworkObject PrefabAssetOf(NetworkObject no)
        {
            if (EditorUtility.IsPersistent(no))
                return no.transform.parent == null ? no : null;
            PrefabStage stage = PrefabStageUtility.GetPrefabStage(no.gameObject);
            return stage != null && stage.prefabContentsRoot == no.gameObject ? AssetDatabase.LoadAssetAtPath<NetworkObject>(stage.assetPath) : null;
        }

        internal static void Draw(List<SetupProblem> problems, NetworkObject prefab = null, NetickConfig settings = null)
        {
            foreach (SetupProblem p in problems)
            {
                EditorGUILayout.HelpBox(p.Text, p.Kind);
                if (prefab == null || settings == null || p.Text != Unlisted(settings.AutoGetPrefabs))
                    continue;
                if (!settings.AutoGetPrefabs && GUILayout.Button("Add to Prefab List"))
                    AddToList(settings, prefab);
                else if (settings.AutoGetPrefabs && GUILayout.Button("Search Its Folder"))
                    AddFolder(settings, prefab);
            }

            problems.Clear();
        }

        private static void AddToList(NetickConfig settings, NetworkObject prefab)
        {
            Undo.RecordObject(settings, "Add to Prefab List");
            settings.Prefabs.Add(prefab);
            EditorUtility.SetDirty(settings);
        }

        private static void AddFolder(NetickConfig settings, NetworkObject prefab)
        {
            string folder = Path.GetDirectoryName(AssetDatabase.GetAssetPath(prefab))?.Replace('\\', '/');
            if (string.IsNullOrEmpty(folder))
                return;
            Undo.RecordObject(settings, "Search Prefab Folder");
            var folders = new List<string>(settings.PrefabFolders ?? System.Array.Empty<string>()) { folder };
            settings.PrefabFolders = folders.ToArray();
            EditorUtility.SetDirty(settings);
            NetworkPrefabFinder.Refresh(settings);
        }
    }
}
