#if NETICK_ADDRESSABLES
using System;
using System.Collections.Generic;
using Netick.Unity;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Netick.Samples
{
    /// <summary>Network prefabs from Addressables: loads each key as the sandbox starts and registers the prefab under
    /// it. Put it on the sandbox prefab, with the same keys on every peer, and turn off Add To Prefab List on those
    /// prefabs. Compiled only when the Addressables package is installed.</summary>
    [AddComponentMenu("Netick/Samples/Addressable Prefabs")]
    public sealed class AddressablePrefabs : NetworkEventsListener
    {
        [Tooltip("The Addressables keys of the network prefabs.")]
        public string[] Keys = Array.Empty<string>();

        private readonly List<AsyncOperationHandle<GameObject>> _handles = new();

        public override void OnStartup(NetworkSandbox sandbox)
        {
            foreach (string key in Keys)
            {
                AsyncOperationHandle<GameObject> handle = Addressables.LoadAssetAsync<GameObject>(key);
                _handles.Add(handle);
                handle.Completed += loaded =>
                {
                    if (loaded.Status == AsyncOperationStatus.Succeeded && sandbox != null && sandbox.IsRunning)
                        sandbox.RegisterPrefab(loaded.Result, key);
                };
            }
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            foreach (AsyncOperationHandle<GameObject> handle in _handles)
                Addressables.Release(handle);
        }
    }
}
#endif
