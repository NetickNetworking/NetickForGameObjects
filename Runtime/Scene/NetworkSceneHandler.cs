using UnityEngine;
using UnityEngine.SceneManagement;

namespace Netick.Unity
{
    /// <summary>An in-progress scene load or unload started by a <see cref="NetworkSceneHandler"/>.</summary>
    public interface ISceneOperation
    {
        bool  IsDone   { get; }
        float Progress { get; }
        /// <summary>The scene being loaded (valid once <see cref="IsDone"/>) or unloaded.</summary>
        Scene Scene    { get; }
    }

    /// <summary>A build-settings scene load or unload through <see cref="SceneManager"/>.</summary>
    public sealed class BuildSceneOperation : ISceneOperation
    {
        private readonly AsyncOperation _op;
        private BuildSceneOperation(AsyncOperation op, Scene scene)
        {
            _op   = op;
            Scene = scene;
        }
        public bool  IsDone   => _op == null || _op.isDone;
        public float Progress => _op == null ? 1f : _op.progress;
        public Scene Scene    { get; }

        /// <summary>Unity lists a loading scene as soon as the load starts, so the scene is captured
        /// here even when several loads start in one frame.</summary>
        public static BuildSceneOperation Load(int buildIndex, LoadSceneParameters parameters) => Began(SceneManager.LoadSceneAsync(buildIndex, parameters));

        /// <summary>A scene by its path, such as one in a loaded AssetBundle.</summary>
        public static BuildSceneOperation Load(string scenePath, LoadSceneParameters parameters) => Began(SceneManager.LoadSceneAsync(scenePath, parameters));

        private static BuildSceneOperation Began(AsyncOperation op)
            => new BuildSceneOperation(op, op != null ? SceneManager.GetSceneAt(SceneManager.sceneCount - 1) : default);

        public static BuildSceneOperation Unload(Scene scene)
            => new BuildSceneOperation(scene.IsValid() && scene.isLoaded ? SceneManager.UnloadSceneAsync(scene) : null, scene);
    }

    /// <summary>Loads a sandbox's networked scenes. Add a subclass to the sandbox prefab to load from
    /// another source (Addressables, asset bundles) by extending the catalog past the build scenes;
    /// <see cref="DefaultSceneHandler"/> serves the build settings list otherwise.
    ///
    /// <para>Its catalog numbers the scenes from 0 to <see cref="SceneCount"/> - 1, and each number must mean the same
    /// scene on every peer.</para></summary>
    public abstract class NetworkSceneHandler : MonoBehaviour
    {
        private static string[] _buildNames;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetBuildNames() => _buildNames = null;

        public NetworkSandbox Sandbox { get; internal set; }

        /// <summary>Number of scenes in the catalog.</summary>
        public virtual int SceneCount => SceneManager.sceneCountInBuildSettings;

        public virtual string GetSceneName(int sceneIndex) => BuildSceneName(sceneIndex);

        /// <summary>Catalog index of a loaded scene, or -1. Identifies scenes loaded outside Netick.</summary>
        public virtual int GetSceneIndex(Scene scene) => scene.buildIndex;

        /// <summary>Load a catalog scene. <paramref name="parameters"/> is always additive.</summary>
        public virtual ISceneOperation LoadSceneAsync(int sceneIndex, LoadSceneParameters parameters)
            => BuildSceneOperation.Load(sceneIndex, parameters);

        public virtual ISceneOperation UnloadSceneAsync(Scene scene) => BuildSceneOperation.Unload(scene);

        /// <summary>Catalog index of the first scene with this name, or -1.</summary>
        public int FindScene(string name)
        {
            for (int i = 0, n = SceneCount; i < n; i++)
                if (GetSceneName(i) == name)
                    return i;
            return -1;
        }

        /// <summary>File name of a build-settings scene, or null.</summary>
        public static string BuildSceneName(int buildIndex)
        {
            int n = SceneManager.sceneCountInBuildSettings;
            if (_buildNames == null || _buildNames.Length != n)
            {
                _buildNames = new string[n];
                for (int i = 0; i < n; i++)
                    _buildNames[i] = System.IO.Path.GetFileNameWithoutExtension(SceneUtility.GetScenePathByBuildIndex(i));
            }

            return buildIndex >= 0 && buildIndex < n ? _buildNames[buildIndex] : null;
        }
    }

    /// <summary>Loads build-settings scenes through <see cref="SceneManager"/>.</summary>
    [AddComponentMenu("Netick/Default Scene Handler")]
    public sealed class DefaultSceneHandler : NetworkSceneHandler { }

    /// <summary>A networked scene load or unload reported by the sandbox's scene callbacks.</summary>
    public readonly struct NetworkSceneOperation
    {
        private readonly ISceneOperation _op;

        /// <summary>The loaded scene (valid when a load is done) or the unloading scene.</summary>
        public Scene  Scene      { get; }
        /// <summary>Catalog index; -1 when the scene could not be loaded by index.</summary>
        public int    SceneIndex { get; }
        public string SceneName  { get; }
        /// <summary>False for a scene switch, which replaces the sandbox's main scene.</summary>
        public bool   IsAdditive { get; }
        public bool   IsLoad     { get; }
        public bool   IsUnload   => !IsLoad;
        public float  Progress   => _op == null ? 1f : _op.Progress;
        public bool   IsDone     => _op == null || _op.IsDone;

        internal NetworkSceneOperation(ISceneOperation op, Scene scene, int sceneIndex, string sceneName, bool additive, bool load)
        {
            _op        = op;
            Scene      = scene;
            SceneIndex = sceneIndex;
            SceneName  = sceneName;
            IsAdditive = additive;
            IsLoad     = load;
        }
    }
}
