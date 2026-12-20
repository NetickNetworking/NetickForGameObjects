#if NETICK_ADDRESSABLES
using System;
using System.Collections.Generic;
using Netick.Unity;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;
using UnityEngine.Serialization;

namespace Netick.Samples
{
    /// <summary>A scene handler that extends the scene catalog with Addressables scenes. Build-settings scenes keep
    /// their indices, and each key in SceneKeys follows them, in the same order on every peer. Compiled only when the
    /// Addressables package is installed.</summary>
    [AddComponentMenu("Netick/Samples/Addressable Scene Handler")]
    public sealed class AddressableSceneHandler : NetworkSceneHandler
    {
        [Tooltip("Addressables scene keys, appended to the catalog after the build-settings scenes.")]
        [FormerlySerializedAs("AddressableScenes")]
        public string[] SceneKeys = Array.Empty<string>();

        private readonly Dictionary<Scene, SceneInstance> _instances = new();

        private int BuildCount => base.SceneCount;

        public override int SceneCount => BuildCount + SceneKeys.Length;

        public override string GetSceneName(int sceneIndex)
            => sceneIndex < BuildCount ? base.GetSceneName(sceneIndex) : SceneKeys[sceneIndex - BuildCount];

        public override int GetSceneIndex(Scene scene)
        {
            if (scene.buildIndex >= 0) return scene.buildIndex;
            int key = Array.FindIndex(SceneKeys, k => System.IO.Path.GetFileNameWithoutExtension(k) == scene.name);   // a key may be a path
            return key < 0 ? -1 : BuildCount + key;
        }

        public override ISceneOperation LoadSceneAsync(int sceneIndex, LoadSceneParameters parameters)
        {
            if (sceneIndex < BuildCount) return base.LoadSceneAsync(sceneIndex, parameters);
            var handle = Addressables.LoadSceneAsync(SceneKeys[sceneIndex - BuildCount], parameters);
            handle.Completed += h =>
            {
                if (h.Status == AsyncOperationStatus.Succeeded) _instances[h.Result.Scene] = h.Result;
            };
            return new Operation(handle, default);
        }

        public override ISceneOperation UnloadSceneAsync(Scene scene)
        {
            if (!_instances.TryGetValue(scene, out var instance)) return base.UnloadSceneAsync(scene);
            _instances.Remove(scene);
            return new Operation(Addressables.UnloadSceneAsync(instance), scene);
        }

        private sealed class Operation : ISceneOperation
        {
            private readonly AsyncOperationHandle<SceneInstance> _handle;
            private readonly Scene _unloading;

            public Operation(AsyncOperationHandle<SceneInstance> handle, Scene unloading)
            {
                _handle    = handle;
                _unloading = unloading;
            }

            public bool  IsDone   => !_handle.IsValid() || _handle.IsDone;
            public float Progress => _handle.IsValid() ? _handle.PercentComplete : 1f;
            public Scene Scene    => _unloading.IsValid() ? _unloading
                                   : _handle.IsValid() && _handle.Status == AsyncOperationStatus.Succeeded ? _handle.Result.Scene : default;
        }
    }
}
#endif
