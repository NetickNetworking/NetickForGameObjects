using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Netick.Unity
{
    internal sealed class NetworkObjectPool
    {
        private readonly NetworkObject        _prefab;
        private readonly Stack<NetworkObject> _free = new();

        internal bool UsePool;
        internal bool HideUnspawned = true;

        internal readonly int    Type;
        internal readonly string Key;    // what it was registered as; null for one of the prefab list

        internal NetworkObjectPool(NetworkObject prefab, int type, string key)
        {
            _prefab = prefab;
            Type    = type;
            Key     = key;
        }

        internal NetworkObject Prefab => _prefab;

        internal void Preload(int count)
        {
            for (int i = 0; i < count; i++)
                _free.Push(Create());
        }

        internal NetworkObject Get(Vector3 pos, Quaternion rot, bool applyTransform)
        {
            NetworkObject no = null;
            while (UsePool && !no && _free.Count > 0)
                no = _free.Pop();   // Unity may have destroyed a free instance with its scene
            // A fresh instance is created at its pose: moved after, its colliders and character controller would stay
            // at the prefab's pose until the physics scene next syncs transforms. A recycled one is inactive until below.
            if (!no)
                no = applyTransform ? Instantiate(pos, rot) : Instantiate();
            else if (applyTransform)
                no.transform.SetPositionAndRotation(pos, rot);
            no.hideFlags = HideFlags.None;
            no.gameObject.SetActive(true);
            return no;
        }

        internal void Release(NetworkObject no)
        {
            if (no == null)
                return;
            if (!UsePool)
            {
                Object.Destroy(no.gameObject);
                return;
            }

            no.InvokeNetworkReset();
            if (no.Nested != null)
                foreach (NetworkObject child in no.Nested)
                    child.InvokeNetworkReset();
            no.gameObject.SetActive(false);
            no.hideFlags = HideUnspawned ? HideFlags.HideInHierarchy : HideFlags.None;
            _free.Push(no);
        }

        internal void MoveFreeInto(UnityEngine.SceneManagement.Scene target, List<SandboxScene> from)
        {
            foreach (var no in _free)
            {
                if (!no || no.transform.parent != null || no.gameObject.scene == target)
                    continue;
                var scene = no.gameObject.scene;
                for (int i = 0; i < from.Count; i++)
                    if (from[i].Scene == scene)
                    {
                        UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(no.gameObject, target);
                        break;
                    }
            }
        }

        internal void DestroyFree()
        {
            while (_free.Count > 0)
            {
                var no = _free.Pop();
                if (no)
                    Object.Destroy(no.gameObject);
            }
        }

        private NetworkObject Create()
        {
            var no = Instantiate();
            no.hideFlags = HideUnspawned ? HideFlags.HideInHierarchy : HideFlags.None;
            no.gameObject.SetActive(false);
            return no;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NetworkObject Instantiate() => Prepared(Object.Instantiate(_prefab));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NetworkObject Instantiate(Vector3 pos, Quaternion rot) => Prepared(Object.Instantiate(_prefab, pos, rot));

        // A template placed in a scene carries a scene identity; its clones are prefab instances.
        private NetworkObject Prepared(NetworkObject no)
        {
            no.ClearSceneIdentity();
            foreach (NetworkObject child in no.GatherNested())
                child.ClearSceneIdentity();
            no.PrefabTypeId = Type;
            return no;
        }
    }
}
