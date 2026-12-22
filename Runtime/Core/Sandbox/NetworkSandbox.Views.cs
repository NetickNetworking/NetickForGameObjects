using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.SceneManagement;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    // Several sandboxes in one process: visibility (restoring only what it changed), input focus, placement,
    // scene-scoped lookups, logging.
    public sealed partial class NetworkSandbox
    {
        private bool                                  _visible       = true;
        private readonly HiddenViews                  _hidden        = new();
        private readonly List<GameObject>             _roots         = new();
        private readonly List<GameObject>             _sceneRoots    = new();
        private static readonly List<NetickBehaviour> _attachScratch = new();

        private List<GameObject> LoadedRoots()
        {
            _roots.Clear();
            if (_scenes != null)
                foreach (SandboxScene s in _scenes.All)
                    if (s.Scene.IsValid() && s.Scene.isLoaded)
                    {
                        s.Scene.GetRootGameObjects(_sceneRoots);
                        for (int i = 0; i < _sceneRoots.Count; i++)
                            if (_sceneRoots[i] != null)   // Unity 6.6 still lists a root for a few frames after it is destroyed
                                _roots.Add(_sceneRoots[i]);
                    }

            return _roots;
        }

        /// <summary>Whether this sandbox is rendered and heard (usually one; <see cref="Network.Focus"/>). Hiding keeps components' settings.</summary>
        public bool IsVisible
        {
            get => _visible;
            set
            {
                if (_visible == value || !IsRunning)
                    return;
                _visible = value;
                if (value)
                    _hidden.ShowAll();
                else
                {
                    foreach (GameObject root in LoadedRoots())
                        HideHierarchy(root);
                    HideHierarchy(gameObject);
                }

                Events.VisibilityChanged();
            }
        }

        /// <summary>Whether this sandbox raises OnInput. While false, it submits neutral (zeroed) input.</summary>
        public bool InputEnabled { get; set; } = true;

        /// <summary>Focus sets <see cref="InputEnabled"/>. Turn it off for a sandbox not fed by local devices (a bot) so it always samples input.</summary>
        public bool InputFollowsFocus { get; set; } = true;

        internal void SetFocused(bool focused)
        {
            IsVisible    = focused;
            InputEnabled = InputFollowsFocus ? focused : InputEnabled;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void HideHierarchy(GameObject go)
        {
            if (!_visible)
                _hidden.Hide(go);
        }

        /// <summary>Enable or disable a component as this sandbox shows it: cameras, lights, canvases and listeners of a hidden one change when
        /// shown; other components at once.</summary>
        public void SetComponentEnabled(Component component, bool enabled)
        {
            switch (component)
            {
                case null:
                    throw new ArgumentNullException(nameof(component));
                case Behaviour view and (Camera or Light or AudioListener or Canvas) when !_visible:
                    _hidden.SetEnabledWhenShown(view, enabled);
                    view.enabled = false;
                    break;
                case Behaviour b:
                    b.enabled = enabled;
                    break;
                case Renderer r:
                    r.enabled = enabled;
                    break;
                case Collider c:
                    c.enabled = enabled;
                    break;
                default:
                    throw new ArgumentException($"A {component.GetType().Name} cannot be turned on or off.", nameof(component));
            }
        }

        public void EnableComponent(Component component)  => SetComponentEnabled(component, true);
        public void DisableComponent(Component component) => SetComponentEnabled(component, false);

        internal void OnObjectIdentified(NetworkObject no)
        {
            if ((no.Id = IdOf(no.NetId)) < 0)
                return;
            Objects.Add(no);
            _sim.ParentArrived(no.Id);
        }

        internal int IdOf(NetId id) => id.LocalIndex == 0 ? -1 : (int)(id.BirthPeer * _idStride + id.LocalIndex);

        internal NetId NetIdOf(uint id, uint generation)
            => id == 0 ? default : new NetId { BirthPeer = id / _idStride, LocalIndex = id % _idStride, Generation = generation };

        internal void PlaceInSandbox(GameObject go)
        {
            var main = Scene;
            if (go.transform.parent == null && main.IsValid() && main.isLoaded && go.scene != main)
                SceneManager.MoveGameObjectToScene(go, main);
        }

        internal void OnObjectBound(NetworkObject no)
        {
            OnObjectIdentified(no);
            TrackInputOwner(no, NetworkPlayerId.Invalid, no.InputOwner);
            LocalBodies.AttachOf(no);
            InterestManagement.Track(no);
            _behavioursByType.Add(no);
            for (int i = 0; i < no.Listeners.Length; i++)
                Events.Subscribe(no.Listeners[i]);
            HideHierarchy(no.gameObject);
            _sim.QueueParentChecks(no);
        }

        internal void OnObjectUnbound(NetworkObject no)
        {
            Objects.Remove(no);
            no.Id = -1;
            TrackInputOwner(no, no.PlayerOf, NetworkPlayerId.Invalid);
            LocalBodies.DetachOf(no);
            _sim.ForgetParent(no);
            InterestManagement.Untrack(no);
            _behavioursByType.Remove(no);
            for (int i = 0; i < no.Listeners.Length; i++)
                Events.Unsubscribe(no.Listeners[i]);
            if (!_visible && no != null)
                _hidden.Show(no.gameObject);
        }

        /// <summary>Instantiate a non-networked prefab into this sandbox's main scene.</summary>
        public GameObject LocalInstantiate(GameObject prefab, Vector3 position, Quaternion rotation)
        {
            var go = Instantiate(prefab, position, rotation);
            AttachGameObject(go);
            return go;
        }

        /// <summary>Make a game-made GameObject part of this sandbox, as <see cref="LocalInstantiate(GameObject)"/> does: a scene root moves to
        /// the main scene, it shows with the sandbox, and its rigidbodies and behaviours are attached.</summary>
        public void AttachGameObject(GameObject gameObject)
        {
            if (gameObject == null)
                throw new ArgumentNullException(nameof(gameObject));
            PlaceInSandbox(gameObject);
            HideHierarchy(gameObject);
            AttachBehavioursOf(gameObject);
            LocalBodies.AttachOf(gameObject);
        }

        /// <summary>Undo <see cref="AttachGameObject"/>: detached, it shows regardless of the sandbox and stays in its scene.</summary>
        public void DetachGameObject(GameObject gameObject)
        {
            if (gameObject == null)
                throw new ArgumentNullException(nameof(gameObject));
            gameObject.GetComponentsInChildren(true, _attachScratch);
            for (int i = 0; i < _attachScratch.Count; i++)
                DetachBehaviour(_attachScratch[i]);
            _attachScratch.Clear();
            LocalBodies.DetachOf(gameObject);
            _hidden.Show(gameObject);
        }

        internal void AttachBehavioursOf(GameObject go, bool activeOnly = false)
        {
            go.GetComponentsInChildren(true, _attachScratch);
            for (int i = 0; i < _attachScratch.Count; i++)
            {
                NetickBehaviour b = _attachScratch[i];
                if (!(b is NetworkBehaviour) && b.GetComponentInParent<NetworkObject>(true) == null && (!activeOnly || b.gameObject.activeInHierarchy))
                    AttachBehaviour(b);
            }

            _attachScratch.Clear();
        }

        internal void DetachBehavioursOf(GameObject go)
        {
            go.GetComponentsInChildren(true, _attachScratch);
            for (int i = 0; i < _attachScratch.Count; i++)
            {
                NetickBehaviour b = _attachScratch[i];
                if (!(b is NetworkBehaviour) && b.GetComponentInParent<NetworkObject>(true) == null)
                    DetachBehaviour(b);
            }

            _attachScratch.Clear();
        }

        public GameObject LocalInstantiate(GameObject prefab) => LocalInstantiate(prefab, prefab.transform.position, prefab.transform.rotation);

        public T LocalInstantiate<T>(T prefab, Vector3 position, Quaternion rotation) where T : Component
            => LocalInstantiate(prefab.gameObject, position, rotation).GetComponent<T>();

        public T LocalInstantiate<T>(T prefab) where T : Component => LocalInstantiate(prefab.gameObject).GetComponent<T>();

        /// <summary>The sandbox whose scenes (or sandbox GameObject) contain <paramref name="go"/>, or null.</summary>
        public static NetworkSandbox FindSandboxOf(GameObject go)
        {
            if (go == null)
                return null;
            var inScene = FindSandboxOf(go.scene);
            if (inScene != null)
                return inScene;
            var own = go.GetComponentInParent<NetworkSandbox>(true);
            return own != null && own.IsRunning ? own : null;
        }

        /// <summary>The running sandbox that owns <paramref name="scene"/>, or null.</summary>
        public static NetworkSandbox FindSandboxOf(Scene scene)
        {
            var sandboxes = Network.Sandboxes;
            for (int i = 0; i < sandboxes.Count; i++)
                if (sandboxes[i].OwnsScene(scene))
                    return sandboxes[i];
            return null;
        }

        public static NetworkSandbox FindSandboxOf(Component component) => component == null ? null : FindSandboxOf(component.gameObject);

        /// <summary>First <typeparamref name="T"/> (an interface too) in this sandbox's scenes; inactive objects are searched only with <paramref name="includeInactive"/>.</summary>
        public new T FindObjectOfType<T>(bool includeInactive = false) where T : class
        {
            foreach (GameObject root in LoadedRoots())
            {
                if (!includeInactive && !root.activeSelf)
                    continue;   // Unity searches an inactive object itself even when told to skip inactive ones
                var found = root.GetComponentInChildren<T>(includeInactive);
                if (found != null)
                    return found;
            }

            return null;
        }

        /// <summary>Every <typeparamref name="T"/> in this sandbox's scenes, into <paramref name="results"/>, which it returns.</summary>
        public List<T> FindObjectsOfType<T>(List<T> results, bool includeInactive = false) where T : class
        {
            results.Clear();
            var buffer = Scratch<T>.List;
            foreach (GameObject root in LoadedRoots())
                if (includeInactive || root.activeSelf)
                {
                    root.GetComponentsInChildren(includeInactive, buffer);
                    results.AddRange(buffer);
                }

            buffer.Clear();
            return results;
        }

        /// <summary>The same into a new list. This one allocates: pass your own list to avoid it.</summary>
        public new List<T> FindObjectsOfType<T>(bool includeInactive = false) where T : class => FindObjectsOfType(new List<T>(), includeInactive);

        /// <summary>First GameObject with <paramref name="tag"/> in this sandbox's scenes.</summary>
        public GameObject FindGameObjectWithTag(string tag, bool includeInactive = false)
        {
            foreach (GameObject root in LoadedRoots())
            {
                var found = FindTagged(root.transform, tag, includeInactive);
                if (found != null)
                    return found;
            }

            return null;
        }

        /// <summary>Every GameObject tagged <paramref name="tag"/> in this sandbox's scenes, into <paramref name="results"/>, which it returns.</summary>
        public List<GameObject> FindGameObjectsWithTag(string tag, List<GameObject> results, bool includeInactive = false)
        {
            results.Clear();
            foreach (GameObject root in LoadedRoots())
                CollectTagged(root.transform, tag, results, includeInactive);
            return results;
        }

        /// <summary>The same into a new list. This one allocates: pass your own list to avoid it.</summary>
        public List<GameObject> FindGameObjectsWithTag(string tag, bool includeInactive = false) => FindGameObjectsWithTag(tag, new List<GameObject>(), includeInactive);

        // Through NetickLogger, named for this sandbox; the context, which the console selects on click, defaults to this sandbox.

        public void Log(object message, UnityEngine.Object context = null)        => Write(LogType.Log, message, context);
        public void LogWarning(object message, UnityEngine.Object context = null) => Write(LogType.Warning, message, context);
        public void LogError(object message, UnityEngine.Object context = null)   => Write(LogType.Error, message, context);

        /// <summary>The exception as thrown: unlike the other levels, it carries no sandbox name.</summary>
        public void LogException(Exception exception, UnityEngine.Object context = null)
        {
            UnityEngine.Object about = context != null ? context : this;
#if UNITY_EDITOR
            Remember(LogType.Exception, $"{exception.GetType().Name}: {exception.Message}", about);
#endif
            NetickLogger.LogException(exception, about);
        }

        internal static void LogBehaviourException(Exception exception, NetickBehaviour behaviour)
        {
            NetworkSandbox sandbox = behaviour != null ? behaviour.Sandbox : null;
            if (sandbox != null)
                sandbox.LogException(exception, behaviour);
            else
                NetickLogger.LogException(exception, behaviour);
        }

        private void Write(LogType type, object message, UnityEngine.Object context)
        {
            UnityEngine.Object about = context != null ? context : this;
            string             text  = message?.ToString() ?? "";
#if UNITY_EDITOR
            Remember(type, text, about);
#endif
            string line = $"[{Name}] {text}";
            if (type == LogType.Log)
                NetickLogger.Log(line, about);
            else if (type == LogType.Warning)
                NetickLogger.LogWarning(line, about);
            else
                NetickLogger.LogError(line, about);
        }

        internal struct LogLine
        {
            public LogType            Type;
            public string             Text;
            public DateTime           Time;
            public UnityEngine.Object Context;
        }

        internal const int LogLinesKept = 50;

#if UNITY_EDITOR
        private readonly LogLine[] _logLines = new LogLine[LogLinesKept];
        private int                _logLineCount, _logLineNext;

        internal int LogLineCount
        {
            get
            {
                lock (_logLines)
                    return _logLineCount;
            }
        }

        internal LogLine LogLineAt(int i)
        {
            lock (_logLines)
                return (uint)i < (uint)_logLineCount ? _logLines[(_logLineNext - _logLineCount + i + LogLinesKept) % LogLinesKept] : default;
        }

        internal void ClearLogLines()
        {
            lock (_logLines)
                _logLineCount = 0;
        }

        private void Remember(LogType type, string text, UnityEngine.Object context)
        {
            lock (_logLines)
            {
                _logLines[_logLineNext] = new LogLine { Type = type, Text = text, Time = DateTime.Now, Context = context };
                _logLineNext            = (_logLineNext + 1) % LogLinesKept;
                _logLineCount           = Math.Min(_logLineCount + 1, LogLinesKept);
            }
        }
#endif

        /// <summary>Log this sandbox's lifecycle (start, stop, peers, recordings, migration). Warnings and errors log regardless; a null
        /// <see cref="NetickLogger.Logger"/> drops everything.</summary>
        public bool EnableLogging { get; set; } = true;

        internal void LogLifecycle(string message)
        {
            if (EnableLogging)
                Log(message);
        }
    }

    /// <summary>What hiding hierarchies turned off (renderers, audio, and cameras, lights, listeners and canvases), so showing them
    /// restores exactly that and keeps the game's own settings. Process-wide <see cref="SingleInstanceEnforcer"/> objects never hide.</summary>
    internal sealed class HiddenViews
    {
        private readonly HashSet<Renderer>    _renderers = new();
        private readonly HashSet<Behaviour>   _views     = new();
        private readonly HashSet<AudioSource> _audio     = new();

        internal void Hide(GameObject go)
        {
            if (go != null && go.GetComponentInParent<SingleInstanceEnforcer>(true) == null)
                Hide(go.transform);
        }

        private void Hide(Transform t)
        {
            List<Component> components = Scratch<Component>.List;
            t.GetComponents(components);
            for (int i = 0; i < components.Count; i++)
                switch (components[i])
                {
                    case Renderer r when !r.forceRenderingOff:
                        r.forceRenderingOff = true;
                        _renderers.Add(r);
                        break;
                    case AudioSource a when !a.mute:
                        a.mute = true;
                        _audio.Add(a);
                        break;
                    case Behaviour b and (Camera or Light or AudioListener or Canvas) when b.enabled:
                        b.enabled = false;
                        _views.Add(b);
                        break;
                }

            components.Clear();
            for (int i = 0; i < t.childCount; i++)
                if (t.GetChild(i) is var child && !child.TryGetComponent(out SingleInstanceEnforcer _))
                    Hide(child);
        }

        internal void Show(GameObject go)
        {
            if (go == null)
                return;
            List<Component> components = Scratch<Component>.List;
            go.GetComponentsInChildren(true, components);
            for (int i = 0; i < components.Count; i++)
                switch (components[i])
                {
                    case Renderer r when _renderers.Remove(r):
                        r.forceRenderingOff = false;
                        break;
                    case AudioSource a when _audio.Remove(a):
                        a.mute = false;
                        break;
                    case Behaviour b when _views.Remove(b):
                        b.enabled = true;
                        break;
                }

            components.Clear();
        }

        internal void ShowAll()
        {
            foreach (var r in _renderers)
                if (r != null)
                    r.forceRenderingOff = false;
            foreach (var a in _audio)
                if (a != null)
                    a.mute = false;
            foreach (var b in _views)
                if (b != null)
                    b.enabled = true;
            _renderers.Clear();
            _audio.Clear();
            _views.Clear();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetEnabledWhenShown(Behaviour view, bool enabled) => _ = enabled ? _views.Add(view) : _views.Remove(view);
    }
}
