using System.Collections.Generic;
using Netick.Unity;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Netick.Unity.Editor
{
    /// <summary>Gives every NetworkObject placed in a scene a scene object id unique within that scene, on hierarchy
    /// changes and before saving: a duplicated object gets a fresh id, and the original keeps its own.</summary>
    [InitializeOnLoad]
    public static class SceneObjectIds
    {
        static SceneObjectIds()
        {
            ObjectChangeEvents.changesPublished += OnChanges;
            EditorSceneManager.sceneSaving      += (scene, _) => Assign(scene);
        }

        [MenuItem("Tools/Netick/Register Scene Objects")]
        public static void AssignOpenScenes()
        {
            int changed = 0;
            for (int i = 0; i < SceneManager.sceneCount; i++)
                changed += Assign(SceneManager.GetSceneAt(i));
            NetickLogger.Log($"[Netick] Scene objects registered ({changed} id(s) assigned).");
        }

        private static readonly List<NetworkObject> _scratch = new();

        private static void OnChanges(ref ObjectChangeEventStream stream)
        {
            if (Application.isPlaying)
                return;
            HashSet<Scene> dirty = null;
            for (int i = 0; i < stream.length; i++)
            {
                Scene scene;
#if UNITY_6000_4_OR_NEWER
                EntityId id;
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                        stream.GetCreateGameObjectHierarchyEvent(i, out var create);
                        scene = create.scene;
                        id    = create.entityId;
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                        stream.GetChangeGameObjectStructureHierarchyEvent(i, out var hier);
                        scene = hier.scene;
                        id    = hier.entityId;
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        stream.GetChangeGameObjectStructureEvent(i, out var structure);
                        scene = structure.scene;
                        id    = structure.entityId;
                        break;
                    default:
                        continue;
                }
#else
                int id;
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                        stream.GetCreateGameObjectHierarchyEvent(i, out var create);
                        scene = create.scene;
                        id    = create.instanceId;
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                        stream.GetChangeGameObjectStructureHierarchyEvent(i, out var hier);
                        scene = hier.scene;
                        id    = hier.instanceId;
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        stream.GetChangeGameObjectStructureEvent(i, out var structure);
                        scene = structure.scene;
                        id    = structure.instanceId;
                        break;
                    default:
                        continue;
                }
#endif

                if (dirty != null && dirty.Contains(scene))
                    continue;
                if (!HasNetworkObject(id))
                    continue;
                (dirty ??= new HashSet<Scene>()).Add(scene);
            }

            if (dirty != null)
                foreach (var scene in dirty)
                    Assign(scene);
        }

#if UNITY_6000_4_OR_NEWER
        internal static bool HasNetworkObject(EntityId entityId)
            => EditorUtility.EntityIdToObject(entityId) is GameObject go && HasNetworkObject(go);
#else
        internal static bool HasNetworkObject(int instanceId)
            => EditorUtility.InstanceIDToObject(instanceId) is GameObject go && HasNetworkObject(go);
#endif

        private static bool HasNetworkObject(GameObject go)
        {
            _scratch.Clear();
            go.GetComponentsInChildren(true, _scratch);
            bool any = _scratch.Count > 0;
            _scratch.Clear();
            return any;
        }

        /// <summary>Give the scene's NetworkObjects unique positive ids; returns how many changed.</summary>
        public static int Assign(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene))
                return 0;
            var used    = new HashSet<int>();
            var pending = new List<NetworkObject>();
            var roots   = scene.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++)
            {
                _scratch.Clear();
                roots[r].GetComponentsInChildren(true, _scratch);
                for (int i = 0; i < _scratch.Count; i++)
                {
                    var no = _scratch[i];
                    if (no.SceneId > 0 && used.Add(no.SceneId))
                        continue;
                    pending.Add(no);
                }
            }

            _scratch.Clear();

            foreach (var no in pending)
            {
                int id;
                do
                    id = Random.Range(1, int.MaxValue);   // positive: a non-positive id reads as unassigned, and -1 as none
                while (!used.Add(id));
                var so = new SerializedObject(no);
                so.FindProperty("_sceneObjectId").intValue = id;
                so.ApplyModifiedPropertiesWithoutUndo();
                if (PrefabUtility.IsPartOfPrefabInstance(no))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(no);
            }

            if (pending.Count > 0)
                EditorSceneManager.MarkSceneDirty(scene);
            return pending.Count;
        }

        /// <summary>A NetworkObject without an id, or with one an earlier object holds, takes one from its place in the hierarchy: every build
        /// of the scene gives it the same. Not saved; returns how many changed.</summary>
        internal static int AssignFromHierarchy(Scene scene)
        {
            var used    = new HashSet<int>();
            var pending = new List<(NetworkObject no, uint place)>();
            var roots   = scene.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++)
                Collect(roots[r].transform, Mix(2166136261u, r), used, pending);
            foreach (var (no, place) in pending)
            {
                int id = (int)(place & int.MaxValue);
                while (id == 0 || !used.Add(id))
                    id = id == int.MaxValue ? 1 : id + 1;
                no.SetSceneIdentity(id);
            }

            return pending.Count;
        }

        // Depth first, in hierarchy order; a place is the FNV-1a hash of the sibling indexes down to it.
        private static void Collect(Transform t, uint place, HashSet<int> used, List<(NetworkObject, uint)> pending)
        {
            if (t.TryGetComponent(out NetworkObject no) && !(no.SceneId > 0 && used.Add(no.SceneId)))
                pending.Add((no, place));
            for (int i = 0; i < t.childCount; i++)
                Collect(t.GetChild(i), Mix(place, i), used, pending);
        }

        private static uint Mix(uint hash, int index)
        {
            for (int b = 0; b < 32; b += 8)
                hash = (hash ^ (byte)(index >> b)) * 16777619u;
            return hash;
        }
    }

    /// <summary>Gives ids from the hierarchy to the network objects of a scene that goes into a build without them.
    /// A scene that loads in Play Mode without them takes them the same way.</summary>
    internal sealed class SceneObjectIdsInBuilds : IProcessSceneWithReport
    {
        public int callbackOrder => 0;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            int given = SceneObjectIds.AssignFromHierarchy(scene);
            if (given > 0 && report != null)
                NetickLogger.LogWarning($"[Netick] {given} network object(s) in scene '{scene.name}' had no scene object id: this build gives them ids " +
                                        "from the hierarchy. Open and save the scene to keep ids of its own.");
        }
    }
}
